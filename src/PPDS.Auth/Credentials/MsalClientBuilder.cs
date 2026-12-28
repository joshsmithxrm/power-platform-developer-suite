using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;
using PPDS.Auth.Cloud;
using PPDS.Auth.Profiles;

namespace PPDS.Auth.Credentials;

/// <summary>
/// Builder for creating and configuring MSAL public client applications with persistent token cache.
/// Consolidates common MSAL initialization patterns used across credential providers.
/// </summary>
internal static class MsalClientBuilder
{
    /// <summary>
    /// Guards once-per-process persistence verification (Bug D fix).
    /// After the first successful <see cref="MsalCacheHelper.VerifyPersistence"/> call we skip
    /// re-verification on every <see cref="CreateAndRegisterCacheAsync"/> invocation.
    /// Failures (MsalCachePersistenceException) are still surfaced — we only skip on success.
    /// </summary>
    private static volatile string? _verifiedStore;

    /// <summary>
    /// Microsoft's well-known public client ID for first-party apps.
    /// </summary>
    public const string MicrosoftPublicClientId = "51f81489-12ee-4a9e-aaae-a2591f45987d";

    /// <summary>
    /// Redirect URI options for different authentication flows.
    /// </summary>
    public enum RedirectUriOption
    {
        /// <summary>No redirect URI configured.</summary>
        None,

        /// <summary>Use MSAL's default redirect URI.</summary>
        Default,

        /// <summary>Use localhost for browser-based auth.</summary>
        Localhost
    }

    /// <summary>
    /// Creates and configures a public client application.
    /// </summary>
    /// <param name="cloud">The cloud environment.</param>
    /// <param name="tenantId">The tenant ID, or null for multi-tenant.</param>
    /// <param name="redirectUri">The redirect URI option for the auth flow.</param>
    /// <returns>A configured public client application.</returns>
    public static IPublicClientApplication CreateClient(
        CloudEnvironment cloud,
        string? tenantId,
        RedirectUriOption redirectUri = RedirectUriOption.None)
    {
        var cloudInstance = CloudEndpoints.GetAzureCloudInstance(cloud);
        var tenant = string.IsNullOrWhiteSpace(tenantId) ? "organizations" : tenantId;

        AuthDebugLog.WriteLine($"[MsalClient] Creating client: cloud={cloud}, tenantId={tenantId ?? "(null)"}, authority={cloudInstance}/{tenant}");

        var builder = PublicClientApplicationBuilder
            .Create(MicrosoftPublicClientId)
            .WithAuthority(cloudInstance, tenant);

        builder = redirectUri switch
        {
            RedirectUriOption.Default => builder.WithDefaultRedirectUri(),
            RedirectUriOption.Localhost => builder.WithRedirectUri("http://localhost"),
            _ => builder
        };

        return builder.Build();
    }

    /// <summary>
    /// Creates and registers a persistent token cache for the client.
    /// </summary>
    /// <param name="client">The MSAL client to register the cache with.</param>
    /// <param name="warnOnFailure">If true, writes a warning to Console.Error on cache failure.</param>
    /// <param name="forceInteractive">Allow explicit profile creation to continue without a readable cache.</param>
    /// <returns>The cache helper if successful, or null if cache persistence failed.</returns>
    public static async Task<MsalCacheHelper?> CreateAndRegisterCacheAsync(
        IPublicClientApplication client,
        bool warnOnFailure = true,
        bool forceInteractive = false)
    {
        var path = ProfilePaths.TokenCacheFile;
        try
        {
            ProfilePaths.EnsureDirectoryExists();
            var helper = await CreatePlatformCacheHelperAsync(warnOnFailure).ConfigureAwait(false);
            if (!forceInteractive)
                CheckSavedCache(helper);

            helper.RegisterCache(client.UserTokenCache);
            return helper;
        }
        catch (Exception ex) when (ex is not AuthenticationException && IsStorageFailure(ex))
        {
            if (!forceInteractive && HasSavedCache(path))
                throw CacheUnavailable(ex);

            if (warnOnFailure)
                AuthenticationOutput.WriteLine($"Warning: Token cache persistence unavailable ({ex.Message}). You may need to re-authenticate each session.");
            return null;
        }
    }

    private static bool IsStorageFailure(Exception ex) =>
        ex is MsalCachePersistenceException or IOException or UnauthorizedAccessException or DllNotFoundException
            or TypeLoadException or BadImageFormatException or CryptographicException
            or PlatformNotSupportedException || ex.InnerException != null && IsStorageFailure(ex.InnerException);

    private static bool HasSavedCache(string path)
    {
        try
        {
            // Linux creates an empty owner-only file before the first sign-in.
            if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
                throw new IOException("A directory occupies the token cache path.");
            return !OperatingSystem.IsLinux() || new FileInfo(path).Length > 0;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception ex) when (IsStorageFailure(ex)) { throw CacheUnavailable(ex); }
    }

    internal static void CheckSavedCache(MsalCacheHelper? helper)
    {
        if (!HasSavedCache(ProfilePaths.TokenCacheFile))
            return;

        // MSAL can return an empty account list after a failed cache read. Read through
        // the configured store explicitly so an unreadable cache cannot trigger a prompt.
        try
        {
            var bytes = helper?.LoadUnencryptedTokenCache();
            if (bytes == null || bytes.Length == 0)
                throw new InvalidDataException("The saved cache returned no data.");
            try
            {
                using var document = JsonDocument.Parse(bytes);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Invalid token cache format.");
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception ex) when (IsStorageFailure(ex) || ex is JsonException or InvalidDataException or MsalException)
        {
            throw CacheUnavailable(ex);
        }
    }

    private static AuthenticationException CacheUnavailable(Exception cause)
    {
        var reason = cause.GetBaseException() switch
        {
            DllNotFoundException or FileNotFoundException or TypeLoadException or BadImageFormatException => "a cache library or file is missing or could not load",
            CryptographicException => "the system credential store could not decrypt it",
            UnauthorizedAccessException => "access was denied",
            JsonException or InvalidDataException => "the cache contains unreadable data",
            _ => "cache storage failed: " + cause.GetBaseException().GetType().Name
        };
        var exception = new AuthenticationException(
            $"Cannot read the saved sign-in ({reason}). Check the cache permissions and system credential store, " +
            "or run 'ppds auth create' in your own terminal to sign in again.", "Auth.TokenCacheUnavailable", cause);
        exception.Data[PPDS.Internal.InteractiveSignInGuard.NoRetryKey] = exception.ErrorCode;
        return exception;
    }

    internal static void VerifyPersistence(string path, Action verify, string store = "file", TimeSpan? lockTimeout = null)
    {
        path = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows()) path = path.ToUpperInvariant();
        string identity = path + "|" + store;
        if (_verifiedStore == identity) return;

        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
        using var mutex = TryAcquireProbeLock(@"Global\PPDS.MsalPersistence." + digest, lockTimeout ?? TimeSpan.FromSeconds(5));

        try
        {
            if (_verifiedStore == identity) return;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    verify();
                    _verifiedStore = identity;
                    return;
                }
                catch (MsalCachePersistenceException) when (attempt < 5)
                {
                    // Older processes do not share the lock. Spread out subsequent probes.
                    Thread.Sleep(Random.Shared.Next(20, 80 * attempt));
                }
            }
        }
        finally { mutex?.ReleaseMutex(); }
    }

    // Only return a handle when this thread owns the mutex. Failing to coordinate
    // with another process says nothing about the readability of the token cache.
    private static Mutex? TryAcquireProbeLock(string name, TimeSpan timeout)
    {
        Mutex? mutex = null;
        bool owned = false;
        try
        {
            mutex = new Mutex(false, name);
            owned = mutex.WaitOne(timeout);
            return owned ? mutex : null;
        }
        catch (AbandonedMutexException)
        {
            owned = true;
            return mutex;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException
            or NotSupportedException or ArgumentException or System.Security.SecurityException)
        {
            AuthDebugLog.WriteLine($"[MsalCache] Probe lock unavailable ({ex.GetType().Name}); verifying without it.");
            return null;
        }
        finally
        {
            if (!owned) mutex?.Dispose();
        }
    }

    /// <summary>
    /// Builds a platform-appropriate <see cref="MsalCacheHelper"/>:
    /// Windows uses DPAPI (default), macOS uses the Keychain (default),
    /// Linux prefers libsecret via <c>WithLinuxKeyring</c> and only falls
    /// back to unprotected file storage when the keyring is unavailable.
    /// </summary>
    private static async Task<MsalCacheHelper> CreatePlatformCacheHelperAsync(bool warnOnFailure)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            // Prefer Secret Service / GNOME Keyring. Fall back to
            // unprotected file only when the keyring is unavailable.
            try
            {
                var helper = await MsalCacheHelper.CreateAsync(SystemStoreProperties()).ConfigureAwait(false);
                VerifyPersistence(ProfilePaths.TokenCacheFile, helper.VerifyPersistence, "keyring");
                AuthDebugLog.WriteLine("[MsalCache] Using Linux keyring (libsecret) for token cache.");
                return helper;
            }
            catch (Exception ex) when (ex is MsalCachePersistenceException or DllNotFoundException)
            {
                AuthDebugLog.WriteLine($"[MsalCache] Linux keyring unavailable ({ex.Message}); falling back to unprotected file.");
                if (warnOnFailure)
                {
                    AuthenticationOutput.WriteLine(
                        "Warning: Linux keyring (libsecret) unavailable. Token cache will be stored unprotected on disk. " +
                        "Install libsecret-1-0 / gnome-keyring to enable encrypted storage.");
                }

                var fallbackProps = new StorageCreationPropertiesBuilder(
                        ProfilePaths.TokenCacheFileName,
                        ProfilePaths.DataDirectory)
                    .WithUnprotectedFile()
                    .Build();

                // Pre-create the fallback file at 0600 BEFORE MSAL writes any
                // tokens to it. MsalCacheHelper.CreateAsync does not touch
                // disk — the first write happens on the first auth cycle.
                // Without pre-creation, the ClampLinuxFallbackFileMode call
                // below would find no file and skip, leaving first-run
                // tokens exposed at the system umask (often 0644) until a
                // second launch triggered another chmod attempt.
                EnsureLinuxFallbackFileAtTightMode(ProfilePaths.TokenCacheFile);

                var fallbackHelper = await MsalCacheHelper.CreateAsync(fallbackProps).ConfigureAwait(false);
                // Belt-and-braces: re-clamp after helper init in case MSAL
                // touched the file during initialization. No-op if mode is
                // already 0600.
                ClampLinuxFallbackFileMode(ProfilePaths.TokenCacheFile);
                VerifyPersistence(ProfilePaths.TokenCacheFile, fallbackHelper.VerifyPersistence);
                return fallbackHelper;
            }
        }

        var defaultHelper = await MsalCacheHelper.CreateAsync(SystemStoreProperties()).ConfigureAwait(false);
        VerifyPersistence(ProfilePaths.TokenCacheFile, defaultHelper.VerifyPersistence);
        return defaultHelper;
    }

    /// <summary>
    /// Where the operating system keeps the token cache: a DPAPI file on Windows, the Keychain on macOS, the keyring on
    /// Linux. MSAL uses the part for the system it runs on. The names must not change, or saved sign-ins are not found.
    /// </summary>
    private static StorageCreationProperties SystemStoreProperties()
        => new StorageCreationPropertiesBuilder(ProfilePaths.TokenCacheFileName, ProfilePaths.DataDirectory)
            // MSAL has no default for these two and refuses to create a cache on macOS without them (#2567).
            .WithMacKeyChain(serviceName: "com.ppds.tokencache", accountName: "PPDS")
            .WithLinuxKeyring(
                schemaName: "com.ppds.tokencache",
                collection: MsalCacheHelper.LinuxKeyRingDefaultCollection,
                secretLabel: "PPDS MSAL token cache",
                attribute1: new System.Collections.Generic.KeyValuePair<string, string>("Version", "1"),
                attribute2: new System.Collections.Generic.KeyValuePair<string, string>("Product", "PPDS"))
            .Build();

    /// <summary>
    /// Removes the tokens from the Keychain (macOS) or the keyring (Linux). On Windows they are only in the cache file.
    /// </summary>
    /// <exception cref="AuthenticationException">The store refused or could not be reached, so tokens may be left in it.</exception>
    internal static void ClearSystemStore()
    {
        if (OperatingSystem.IsWindows())
            return;

        try
        {
            var storage = Storage.Create(SystemStoreProperties());
            // libsecret reports no error when it skips an entry in a locked keyring. A write shows whether it is usable.
            if (OperatingSystem.IsLinux())
                VerifyPersistence(ProfilePaths.TokenCacheFile, storage.VerifyPersistence, "keyring");

            storage.Clear();
            if (storage.ReadData().Length > 0)
                throw new IOException("The entry is still there.");
        }
        catch (Exception ex) when (OperatingSystem.IsLinux() && ex.GetBaseException() is DllNotFoundException)
        {
            // Without libsecret there is no keyring that could hold tokens.
        }
        catch (Exception ex)
        {
            var store = OperatingSystem.IsMacOS() ? "Keychain" : "keyring";
            throw new AuthenticationException(
                $"The {store} could not be cleared, so saved sign-in tokens may still be in it. " +
                $"If you never signed in with a {store} on this computer, there is nothing left to do. " +
                $"Otherwise, unlock it and run 'ppds auth clear' again. ({ex.GetBaseException().Message})",
                "Auth.TokenCacheUnavailable", ex);
        }
    }

    /// <summary>
    /// Ensures the Linux fallback token-cache file exists at mode 0600 BEFORE
    /// MSAL writes any tokens to it. Creates an empty file if missing, then
    /// applies the mode. POSIX preserves file mode across truncate-writes,
    /// so MSAL's subsequent token writes inherit owner-only visibility.
    /// Best-effort — failures logged but never thrown so cache creation never
    /// fails solely due to a filesystem hiccup.
    /// </summary>
    /// <param name="path">The unprotected cache file path.</param>
    private static void EnsureLinuxFallbackFileAtTightMode(string path)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                System.IO.Directory.CreateDirectory(dir);
            }
            if (!System.IO.File.Exists(path))
            {
                // Atomic create-with-mode: FileStreamOptions.UnixCreateMode
                // (NET 7+) sets the inode permissions at creation time, so
                // there is no window where the file exists at the system
                // umask before being clamped. Closes the File.Create →
                // SetUnixFileMode race that an earlier version of this
                // code had (Gemini review #3107844xxx).
                var options = new System.IO.FileStreamOptions
                {
                    Mode = System.IO.FileMode.CreateNew,
                    Access = System.IO.FileAccess.Write,
                    UnixCreateMode = System.IO.UnixFileMode.UserRead | System.IO.UnixFileMode.UserWrite,
                };
                using (System.IO.File.Open(path, options)) { }
            }
            // Belt-and-braces clamp in case the file existed at a wider mode
            // (e.g. carried over from a previous version that used the
            // racy File.Create pattern).
            System.IO.File.SetUnixFileMode(
                path,
                System.IO.UnixFileMode.UserRead | System.IO.UnixFileMode.UserWrite);
            AuthDebugLog.WriteLine($"[MsalCache] Ensured fallback file at 0600: {path}");
        }
        catch (Exception ex)
        {
            AuthDebugLog.WriteLine($"[MsalCache] Failed to ensure fallback file mode ({ex.GetType().Name}): {ex.Message}");
        }
    }

    /// <summary>
    /// Clamps the Linux unprotected-file fallback to mode 0600 (owner read/write
    /// only). Best-effort — swallows exceptions so cache creation never fails
    /// solely due to a chmod hiccup, but logs the failure for diagnosis.
    /// </summary>
    /// <param name="path">The unprotected cache file path.</param>
    private static void ClampLinuxFallbackFileMode(string path)
    {
        // Belt-and-braces: caller already gates on Linux, but keep guard so this
        // helper is safe if reused elsewhere.
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            if (System.IO.File.Exists(path))
            {
                System.IO.File.SetUnixFileMode(
                    path,
                    System.IO.UnixFileMode.UserRead | System.IO.UnixFileMode.UserWrite);
                AuthDebugLog.WriteLine($"[MsalCache] Clamped fallback file mode to 0600: {path}");
            }
        }
        catch (Exception ex)
        {
            AuthDebugLog.WriteLine($"[MsalCache] Failed to clamp fallback file mode ({ex.GetType().Name}): {ex.Message}");
        }
    }

    /// <summary>
    /// Unregisters and cleans up the cache helper.
    /// </summary>
    /// <param name="cacheHelper">The cache helper to clean up.</param>
    /// <param name="client">The client whose cache was registered.</param>
    public static void UnregisterCache(MsalCacheHelper? cacheHelper, IPublicClientApplication? client)
    {
        if (cacheHelper != null && client != null)
        {
            try
            {
                cacheHelper.UnregisterCache(client.UserTokenCache);
            }
            catch (Exception)
            {
                // Cleanup should never throw - swallow all errors
            }
        }
    }
}
