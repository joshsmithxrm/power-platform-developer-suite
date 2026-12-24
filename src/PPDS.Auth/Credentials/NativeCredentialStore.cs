using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using PPDS.Auth.Internal.CredentialStore;
using PPDS.Auth.Internal.CredentialStore.Linux;
using PPDS.Internal;

namespace PPDS.Auth.Credentials;

/// <summary>
/// Provides secure, platform-native credential storage using OS credential managers.
/// </summary>
/// <remarks>
/// <para>
/// Uses platform-native security mechanisms via a vendored subset of Microsoft's
/// git-credential-manager (see <c>src/PPDS.Auth/Internal/CredentialStore/</c>):
/// - Windows: Windows Credential Manager (DPAPI with CurrentUser scope)
/// - macOS: Keychain Services
/// - Linux: libsecret (GNOME Keyring/KWallet), or a plaintext file when the caller asks for it
/// </para>
/// <para>
/// On Linux, the choice of the plaintext file is made once, when a secret is stored. Every store
/// finds, removes and clears such a secret, whether or not it was opened with that choice (#2490).
/// A store opened with it removes only the plaintext copy when there is one, so an earlier secret in
/// the keyring can still be found. Open the store without the choice to remove both.
/// </para>
/// <para>
/// Credentials are stored as individual entries keyed by applicationId.
/// A manifest entry tracks all stored applicationIds to support enumeration.
/// </para>
/// </remarks>
public sealed class NativeCredentialStore : ISecureCredentialStore, IDisposable
{
    /// <summary>
    /// Service name used for credential storage namespace.
    /// </summary>
    private const string ServiceName = "https://ppds.credentials";

    /// <summary>
    /// Special key used to store the manifest of all applicationIds.
    /// </summary>
    private const string ManifestKey = "_manifest";

    /// <summary>
    /// Separator for encoding certificate path and password as a single string.
    /// Uses a sequence unlikely to appear in file paths or passwords.
    /// </summary>
    private const string CertificateSeparator = "||||";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ICredentialStore _secureStore;
    private readonly ICredentialStore? _plaintextStore; // Linux only
    private readonly bool _allowCleartextFallback;

    /// <summary>
    /// Creates a new native credential store using the default settings.
    /// </summary>
    /// <param name="allowCleartextFallback">
    /// On Linux, <c>true</c> stores new secrets in a plaintext file instead of libsecret. Plaintext
    /// is never chosen because libsecret is missing. A secret that was stored this way is found
    /// without the flag. Has no effect on Windows or macOS, where secure storage is always
    /// available. This is intended for CI/CD environments without a keyring.
    /// </param>
    public NativeCredentialStore(bool allowCleartextFallback = false)
        : this(allowCleartextFallback, null)
    {
    }

    /// <summary>
    /// Creates a new native credential store with optional custom backends.
    /// </summary>
    /// <param name="allowCleartextFallback">
    /// On Linux, if true, stores new secrets in the plaintext file instead of libsecret.
    /// </param>
    /// <param name="secureStore">
    /// Optional secure backend for testing. If null, creates the backends of this OS.
    /// </param>
    /// <param name="plaintextStore">
    /// Optional plaintext backend for testing. Ignored when <paramref name="secureStore"/> is null.
    /// </param>
    internal NativeCredentialStore(
        bool allowCleartextFallback, ICredentialStore? secureStore, ICredentialStore? plaintextStore = null)
    {
        _allowCleartextFallback = allowCleartextFallback;

        if (secureStore != null)
        {
            _secureStore = secureStore;
            _plaintextStore = plaintextStore;
        }
        else
        {
            _secureStore = CredentialManager.Create(ServiceName);
            _plaintextStore = PlatformUtils.IsLinux() ? new PlaintextCredentialStore(ServiceName) : null;
        }
    }

    /// <inheritdoc />
    public bool IsCleartextCachingEnabled =>
        _allowCleartextFallback && RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

    /// <inheritdoc />
    public Task StoreAsync(StoredCredential credential, CancellationToken cancellationToken = default)
    {
        if (credential == null)
            throw new ArgumentNullException(nameof(credential));
        if (string.IsNullOrWhiteSpace(credential.ApplicationId))
            throw new ArgumentException("ApplicationId is required.", nameof(credential));

        var key = credential.ApplicationId.ToLowerInvariant();
        var json = SerializeCredential(credential);

        var target = _allowCleartextFallback && _plaintextStore != null ? _plaintextStore : _secureStore;
        try
        {
            WrapStoreCall(() => target.AddOrUpdate(ServiceName, key, json), "store");
            AddToManifest(target, key);
        }
        catch (DllNotFoundException ex) when (_plaintextStore != null)
        {
            throw KeyringLibraryMissing(ex);
        }

        // The plaintext copy is read first, so an older one would hide the secret just stored.
        if (_plaintextStore != null && target != _plaintextStore)
        {
            RemoveFrom(_plaintextStore, key);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<StoredCredential?> GetAsync(string applicationId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(applicationId))
            return Task.FromResult<StoredCredential?>(null);

        var key = applicationId.ToLowerInvariant();
        var cred = Find(key);

        if (cred == null)
            return Task.FromResult<StoredCredential?>(null);

        return Task.FromResult<StoredCredential?>(DeserializeCredential(applicationId, cred.Password));
    }

    /// <inheritdoc />
    public Task<bool> RemoveAsync(string applicationId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(applicationId))
            return Task.FromResult(false);

        var key = applicationId.ToLowerInvariant();
        var removedPlaintext = _plaintextStore != null && RemoveFrom(_plaintextStore, key);

        // A store opened with the plaintext choice takes back only what it stored itself, such as after
        // a failed sign-in. An earlier secret in the keyring stays.
        if (removedPlaintext && _allowCleartextFallback)
            return Task.FromResult(true);

        var removedSecure = false;
        try
        {
            removedSecure = RemoveFrom(_secureStore, key);
        }
        catch (DllNotFoundException) when (removedPlaintext)
        {
            // Without libsecret there is no keyring that could hold another copy.
        }
        catch (DllNotFoundException ex) when (_plaintextStore != null)
        {
            throw KeyringLibraryMissing(ex, "A secret that was saved in the keyring may still be there. If you never saved one there, there is nothing left to do. "
                + $"Otherwise {InstallKeyringLibrary}, and delete the entry for the account '{key}' from the keyring.");
        }
        catch (AuthenticationException ex) when (removedPlaintext)
        {
            throw KeyringNotChecked(ex,
                $"delete only the entry for the account '{key}'. The entries of your other profiles have the same name, '{ServiceName}'.");
        }

        return Task.FromResult(removedPlaintext || removedSecure);
    }

    /// <inheritdoc />
    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        var clearedPlaintext = _plaintextStore != null && Clear(_plaintextStore);
        try
        {
            Clear(_secureStore);
        }
        catch (DllNotFoundException) when (_plaintextStore != null)
        {
            // Linux without libsecret: there is no keyring that could hold other secrets.
        }
        catch (AuthenticationException ex) when (clearedPlaintext)
        {
            throw KeyringNotChecked(ex, $"delete every entry named '{ServiceName}'.");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<bool> ExistsAsync(string applicationId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(applicationId))
            return Task.FromResult(false);

        var key = applicationId.ToLowerInvariant();
        return Task.FromResult(Find(key) != null);
    }

    /// <summary>
    /// Finds a stored entry. The plaintext store goes first: an entry is there only because the user
    /// chose it, and then there is often no keyring to ask.
    /// </summary>
    private ICredential? Find(string key)
    {
        try
        {
            return _plaintextStore?.Get(ServiceName, key) ?? WrapStoreCall(() => _secureStore.Get(ServiceName, key), "read");
        }
        catch (DllNotFoundException ex) when (_plaintextStore != null)
        {
            throw KeyringLibraryMissing(ex);
        }
    }

    /// <summary>
    /// Removes an entry from one store and its manifest. Returns whether it was there.
    /// </summary>
    private static bool RemoveFrom(ICredentialStore store, string key)
    {
        var removed = WrapStoreCall(() => store.Remove(ServiceName, key), "remove");
        if (removed)
        {
            RemoveFromManifest(store, key);
        }

        return removed;
    }

    /// <summary>
    /// Removes every entry of one store, and its manifest. Returns whether there was any.
    /// </summary>
    private static bool Clear(ICredentialStore store)
    {
        var removedAny = false;
        foreach (var key in GetManifest(store))
        {
            removedAny |= WrapStoreCall(() => store.Remove(ServiceName, key), "remove");
        }

        WrapStoreCall(() => store.Remove(ServiceName, ManifestKey), "remove");
        return removedAny;
    }

    /// <summary>
    /// The error for a keyring that exists but refuses, such as a locked one, after the plaintext part of a removal
    /// worked. A secret may be left in it, so this must not pass for a complete removal.
    /// </summary>
    /// <param name="ex">What the keyring answered.</param>
    /// <param name="whatToDelete">What to delete by hand, as the rest of a sentence. It must not cover the secrets of
    /// profiles that stay.</param>
    private static AuthenticationException KeyringNotChecked(AuthenticationException ex, string whatToDelete)
        => new(
            "What was saved in the plain-text file was deleted, but the keyring could not be checked, so a secret may still be in it. "
                + "If you never saved a secret in the keyring on this computer, there is nothing left to do. "
                + $"Otherwise, unlock the keyring and {whatToDelete} {ex.Message}",
            CredentialStoreFailureErrorCode,
            ex);

    /// <summary>
    /// The error for Linux without libsecret. The runtime's own message lists every path it tried and not what to install (#2547).
    /// Trying again does not help, so the connection pool does not.
    /// </summary>
    /// <param name="ex">What the runtime said.</param>
    /// <param name="whatToDo">The advice, when it is not how to save or read a secret.</param>
    internal static AuthenticationException KeyringLibraryMissing(DllNotFoundException ex, string? whatToDo = null)
        => new(
            "The keyring cannot be used, because the library libsecret is not installed. " + (whatToDo
                ?? $"To use it, {InstallKeyringLibrary}. "
                + "Or create the profile with 'ppds auth create --accept-cleartext-caching', which saves its secret in a plain-text file."),
            CredentialStoreFailureErrorCode,
            ex)
        {
            Data = { [InteractiveSignInGuard.NoRetryKey] = CredentialStoreFailureErrorCode }
        };

    private const string InstallKeyringLibrary =
        "install the package libsecret-1-0 (Debian, Ubuntu) or libsecret (Fedora) and a keyring such as GNOME Keyring or KWallet";

    /// <summary>
    /// Whether this is <see cref="KeyringLibraryMissing"/>. A connection or lookup that ended with it keeps the connection's
    /// own code, as before it had a text of its own (docs/VERSIONING.md 3.6).
    /// </summary>
    internal static bool IsKeyringLibraryMissing(Exception ex)
        => ex is AuthenticationException { ErrorCode: CredentialStoreFailureErrorCode, InnerException: DllNotFoundException };

    /// <summary>
    /// Gets the list of all applicationIds in the manifest of one store.
    /// </summary>
    private static List<string> GetManifest(ICredentialStore store)
    {
        var cred = WrapStoreCall(() => store.Get(ServiceName, ManifestKey), "read");
        if (cred == null)
            return new List<string>();

        try
        {
            return JsonSerializer.Deserialize<List<string>>(cred.Password, JsonOptions)
                ?? new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    /// <summary>
    /// Adds an applicationId to the manifest of one store.
    /// </summary>
    private static void AddToManifest(ICredentialStore store, string key)
    {
        var manifest = GetManifest(store);
        if (!manifest.Contains(key))
        {
            manifest.Add(key);
            WrapStoreCall(
                () => store.AddOrUpdate(ServiceName, ManifestKey, JsonSerializer.Serialize(manifest, JsonOptions)),
                "store");
        }
    }

    /// <summary>
    /// Removes an applicationId from the manifest of one store.
    /// </summary>
    private static void RemoveFromManifest(ICredentialStore store, string key)
    {
        var manifest = GetManifest(store);
        if (manifest.Remove(key))
        {
            if (manifest.Count > 0)
            {
                WrapStoreCall(
                    () => store.AddOrUpdate(ServiceName, ManifestKey, JsonSerializer.Serialize(manifest, JsonOptions)),
                    "store");
            }
            else
            {
                WrapStoreCall(() => store.Remove(ServiceName, ManifestKey), "remove");
            }
        }
    }

    /// <summary>
    /// Wraps a call to the underlying vendored <see cref="ICredentialStore"/> and converts the
    /// internal <c>InteropException</c> into a PPDS-layer <see cref="AuthenticationException"/>
    /// carrying an <c>Auth.CredentialStoreFailure</c> error code.
    /// </summary>
    /// <remarks>
    /// Per Constitution D4, application-service exceptions must carry a PPDS error code.
    /// <c>InteropException</c> is an <c>internal</c> type inside this assembly; external
    /// callers only ever observe the wrapped <see cref="AuthenticationException"/>. We do
    /// not swallow <see cref="ArgumentException"/>, <see cref="ArgumentNullException"/>, or
    /// <see cref="PlatformNotSupportedException"/>; those propagate as-is (they indicate a
    /// caller bug, not an OS store failure).
    /// </remarks>
    private static void WrapStoreCall(Action call, string operation)
    {
        try
        {
            call();
        }
        catch (InteropException ex)
        {
            throw new AuthenticationException(
                $"Credential store {operation} failed: {SensitiveValueRedactor.Redact(ex.Message)}",
                CredentialStoreFailureErrorCode,
                ex);
        }
    }

    /// <summary>
    /// Typed variant of <see cref="WrapStoreCall(Action, string)"/> for calls that return a value.
    /// </summary>
    private static T WrapStoreCall<T>(Func<T> call, string operation)
    {
        try
        {
            return call();
        }
        catch (InteropException ex)
        {
            throw new AuthenticationException(
                $"Credential store {operation} failed: {SensitiveValueRedactor.Redact(ex.Message)}",
                CredentialStoreFailureErrorCode,
                ex);
        }
    }

    /// <summary>
    /// Error code emitted when the underlying OS credential store (Windows Credential
    /// Manager, macOS Keychain, libsecret) returns a native failure. Callers that need to
    /// differentiate OS-store failures from other authentication problems can match on this.
    /// </summary>
    private const string CredentialStoreFailureErrorCode = InteractiveSignInGuard.CredentialStoreFailureCode;

    /// <summary>
    /// Serializes a credential to a compact JSON string.
    /// </summary>
    private static string SerializeCredential(StoredCredential credential)
    {
        var data = new CredentialData();

        if (!string.IsNullOrEmpty(credential.ClientSecret))
        {
            data.Secret = credential.ClientSecret;
        }

        if (!string.IsNullOrEmpty(credential.CertificatePath))
        {
            // Combine path and optional password: "path||||password" or just "path"
            data.Certificate = string.IsNullOrEmpty(credential.CertificatePassword)
                ? credential.CertificatePath
                : $"{credential.CertificatePath}{CertificateSeparator}{credential.CertificatePassword}";
        }

        if (!string.IsNullOrEmpty(credential.Password))
        {
            data.Password = credential.Password;
        }

        return JsonSerializer.Serialize(data, JsonOptions);
    }

    /// <summary>
    /// Deserializes a credential from its stored JSON format.
    /// </summary>
    private static StoredCredential DeserializeCredential(string applicationId, string serialized)
    {
        var data = JsonSerializer.Deserialize<CredentialData>(serialized, JsonOptions)
            ?? new CredentialData();

        var credential = new StoredCredential { ApplicationId = applicationId };

        if (!string.IsNullOrEmpty(data.Secret))
        {
            credential.ClientSecret = data.Secret;
        }

        if (!string.IsNullOrEmpty(data.Certificate))
        {
            var separatorIndex = data.Certificate.IndexOf(CertificateSeparator, StringComparison.Ordinal);
            if (separatorIndex >= 0)
            {
                credential.CertificatePath = data.Certificate[..separatorIndex];
                credential.CertificatePassword = data.Certificate[(separatorIndex + CertificateSeparator.Length)..];
            }
            else
            {
                credential.CertificatePath = data.Certificate;
            }
        }

        if (!string.IsNullOrEmpty(data.Password))
        {
            credential.Password = data.Password;
        }

        return credential;
    }

    /// <summary>
    /// Disposes resources used by this credential store.
    /// </summary>
    /// <remarks>
    /// No-op. The vendored <c>ICredentialStore</c> implementations (Windows Credential
    /// Manager, macOS Keychain, libsecret, plaintext fallback) hold no managed
    /// resources requiring disposal. IDisposable is kept on the public surface for
    /// call sites that use <c>using</c> statements.
    /// </remarks>
    public void Dispose()
    {
        // No-op: vendored ICredentialStore backends hold no disposable state.
    }

    /// <summary>
    /// Internal DTO for credential serialization.
    /// </summary>
    private sealed class CredentialData
    {
        [JsonPropertyName("s")]
        public string? Secret { get; set; }

        [JsonPropertyName("c")]
        public string? Certificate { get; set; }

        [JsonPropertyName("p")]
        public string? Password { get; set; }
    }
}
