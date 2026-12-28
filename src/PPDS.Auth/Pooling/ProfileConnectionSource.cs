using System;
using System.Threading;
using Microsoft.PowerPlatform.Dataverse.Client;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Internal;

namespace PPDS.Auth.Pooling;

/// <summary>
/// Connection source that creates ServiceClients from an authentication profile.
/// Implements IConnectionSource pattern for use with connection pools.
/// </summary>
public sealed class ProfileConnectionSource : IDisposable
{
    /// <summary>
    /// Timeout for credential provider creation.
    /// Includes secure store lookup which may involve DPAPI/Keychain.
    /// </summary>
    private static readonly TimeSpan CredentialProviderTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Timeout for ServiceClient creation/connection to Dataverse.
    /// </summary>
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(60);

    private readonly AuthProfile _profile;
    private readonly string _environmentUrl;
    private readonly string? _environmentDisplayName;
    private readonly Action<DeviceCodeInfo>? _deviceCodeCallback;
    private readonly Func<Action<DeviceCodeInfo>?, PreAuthDialogResult>? _beforeInteractiveAuth;
    private readonly ISecureCredentialStore? _credentialStore;
    private readonly string? _clientSecretOverride;
    private readonly Action<AuthProfile>? _onProfileUpdated;
    private readonly int _maxPoolSize;

    private volatile ServiceClient? _seedClient;
    private ICredentialProvider? _provider;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private bool _disposed;

    /// <summary>
    /// Gets the unique name for this connection source.
    /// Includes identity and environment display name when available.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the maximum number of pooled connections for this source.
    /// </summary>
    public int MaxPoolSize => _maxPoolSize;

    /// <summary>
    /// Gets the authentication profile.
    /// </summary>
    public AuthProfile Profile => _profile;

    /// <summary>
    /// Gets the environment URL.
    /// </summary>
    public string EnvironmentUrl => _environmentUrl;

    /// <summary>
    /// Creates a new ProfileConnectionSource.
    /// </summary>
    /// <param name="profile">The authentication profile.</param>
    /// <param name="environmentUrl">The Dataverse environment URL.</param>
    /// <param name="maxPoolSize">Maximum pool size (default: 52 per Microsoft recommendations).</param>
    /// <param name="deviceCodeCallback">Optional callback for device code display.</param>
    /// <param name="beforeInteractiveAuth">Optional callback invoked before browser opens for interactive auth.
    /// Returns the user's choice (OpenBrowser, UseDeviceCode, or Cancel).</param>
    /// <param name="environmentDisplayName">Optional environment display name for connection naming.</param>
    /// <param name="credentialStore">Optional secure credential store for looking up secrets.</param>
    /// <param name="clientSecretOverride">Optional client secret override (bypasses env var and store lookups).</param>
    /// <param name="onProfileUpdated">Optional callback invoked when profile metadata is updated (e.g., HomeAccountId after auth).</param>
    public ProfileConnectionSource(
        AuthProfile profile,
        string environmentUrl,
        int maxPoolSize = 52,
        Action<DeviceCodeInfo>? deviceCodeCallback = null,
        Func<Action<DeviceCodeInfo>?, PreAuthDialogResult>? beforeInteractiveAuth = null,
        string? environmentDisplayName = null,
        ISecureCredentialStore? credentialStore = null,
        string? clientSecretOverride = null,
        Action<AuthProfile>? onProfileUpdated = null)
    {
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));

        if (string.IsNullOrWhiteSpace(environmentUrl))
            throw new ArgumentNullException(nameof(environmentUrl));

        _environmentUrl = EnvironmentAddress.Secure(environmentUrl).TrimEnd('/');
        _maxPoolSize = maxPoolSize;
        _deviceCodeCallback = deviceCodeCallback;
        _beforeInteractiveAuth = beforeInteractiveAuth;
        _environmentDisplayName = environmentDisplayName;
        _credentialStore = credentialStore;
        _clientSecretOverride = clientSecretOverride;
        _onProfileUpdated = onProfileUpdated;

        // Format: "identity@environment" when environment name is available
        // Token-provider-based auth doesn't populate ConnectedOrgFriendlyName,
        // so we include the environment name here rather than relying on the SDK.
        Name = string.IsNullOrEmpty(environmentDisplayName)
            ? profile.IdentityDisplay
            : $"{profile.IdentityDisplay}@{environmentDisplayName}";
    }

    /// <summary>
    /// Creates a ProfileConnectionSource from a profile, using the profile's environment.
    /// </summary>
    /// <param name="profile">The authentication profile (must have environment set).</param>
    /// <param name="maxPoolSize">Maximum pool size.</param>
    /// <param name="deviceCodeCallback">Optional callback for device code display.</param>
    /// <param name="beforeInteractiveAuth">Optional callback invoked before browser opens for interactive auth.
    /// Returns the user's choice (OpenBrowser, UseDeviceCode, or Cancel).</param>
    /// <param name="credentialStore">Optional secure credential store for looking up secrets.</param>
    /// <param name="onProfileUpdated">Optional callback invoked when profile metadata is updated (e.g., HomeAccountId after auth).</param>
    /// <returns>A new connection source.</returns>
    /// <exception cref="InvalidOperationException">If the profile has no environment.</exception>
    public static ProfileConnectionSource FromProfile(
        AuthProfile profile,
        int maxPoolSize = 52,
        Action<DeviceCodeInfo>? deviceCodeCallback = null,
        Func<Action<DeviceCodeInfo>?, PreAuthDialogResult>? beforeInteractiveAuth = null,
        ISecureCredentialStore? credentialStore = null,
        Action<AuthProfile>? onProfileUpdated = null)
    {
        if (profile == null)
            throw new ArgumentNullException(nameof(profile));

        if (!profile.HasEnvironment)
        {
            throw new InvalidOperationException(
                $"Profile '{profile.DisplayIdentifier}' has no environment selected. " +
                "Use 'ppds env select' to select an environment, or provide --environment.") { Data = { [ErrorCodeData.Key] = "Validation.RequiredField" } };
        }

        return new ProfileConnectionSource(
            profile,
            profile.Environment!.Url,
            maxPoolSize,
            deviceCodeCallback,
            beforeInteractiveAuth,
            profile.Environment.DisplayName,
            credentialStore,
            clientSecretOverride: null,
            onProfileUpdated);
    }

    /// <summary>
    /// Gets the seed ServiceClient for cloning.
    /// </summary>
    /// <returns>An authenticated, ready-to-use ServiceClient.</returns>
    public ServiceClient GetSeedClient()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(ProfileConnectionSource));

        // Fast path if already created (volatile read)
        if (_seedClient != null)
            return _seedClient;

        _lock.Wait();
        try
        {
            // Double-check after acquiring lock
            if (_seedClient != null)
                return _seedClient;

            // Create credential provider using async factory (supports secure store lookups).
            // Wrap in Task.Run to avoid deadlock in sync contexts (UI/ASP.NET)
            // by running async code on threadpool which has no sync context.
            // Add timeout to fail fast if credential store is unresponsive.
            using var credCts = new CancellationTokenSource(CredentialProviderTimeout);
            try
            {
                _provider = System.Threading.Tasks.Task.Run(() =>
                    CredentialProviderFactory.CreateAsync(_profile, _credentialStore, _deviceCodeCallback, _beforeInteractiveAuth, _clientSecretOverride, credCts.Token))
                    .WaitAsync(credCts.Token)
                    .GetAwaiter()
                    .GetResult();
            }
            catch (OperationCanceledException) when (credCts.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Credential provider creation timed out after {CredentialProviderTimeout.TotalSeconds}s for profile '{_profile.DisplayIdentifier}'. " +
                    "This may indicate credential store issues. Set PPDS_SPN_SECRET or PPDS_TEST_CLIENT_SECRET environment variable to bypass.");
            }
            // OperationCanceledException without filter match = user cancellation, propagates naturally

            // Create ServiceClient with timeout to fail fast if Dataverse is unreachable.
            using var connCts = new CancellationTokenSource(ConnectionTimeout);
            using var attempt = new ConnectionAttempt(connCts, ConnectionTimeout);
            var provider = _provider;
            try
            {
                _seedClient = System.Threading.Tasks.Task.Run(() =>
                    provider.CreateServiceClientAsync(_environmentUrl, connCts.Token))
                    .WaitAsync(connCts.Token)
                    .GetAwaiter()
                    .GetResult();

                // Persist HomeAccountId if it changed after authentication
                // This enables token cache reuse across sessions
                TryUpdateHomeAccountId();

                return _seedClient;
            }
            catch (OperationCanceledException) when (connCts.IsCancellationRequested)
            {
                _provider?.Dispose();
                _provider = null;
                if (attempt.Prompted)
                {
                    if (attempt.InPrompt)
                        throw BrowserSignIn.TimedOut();
                    var timeout = new TimeoutException("The connection timed out after interactive sign-in.");
                    timeout.Data[InteractiveSignInGuard.NoRetryKey] = true;
                    throw timeout;
                }
                throw new TimeoutException(
                    $"Connection to Dataverse timed out after {ConnectionTimeout.TotalSeconds}s for '{_environmentUrl}'. " +
                    "Check network connectivity and environment URL.");
            }
            catch (OperationCanceledException ex)
            {
                if (attempt.Prompted) ex.Data[InteractiveSignInGuard.NoRetryKey] = true;
                _provider?.Dispose();
                _provider = null;
                throw;
            }
            catch (Exception ex)
            {
                _provider?.Dispose();
                _provider = null;
                if (attempt.Prompted && !InteractiveSignInGuard.IsFinalSignInFailure(ex))
                    ex.Data[InteractiveSignInGuard.NoRetryKey] = true;
                if (InteractiveSignInGuard.IsFinalSignInFailure(ex))
                    throw;
                throw new InvalidOperationException(
                    $"Failed to create connection for profile '{_profile.DisplayIdentifier}': {ex.Message}", ex) { Data = { [ErrorCodeData.Key] = ErrorCodeOf(ex) } };
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Updates the profile's HomeAccountId if it changed and notifies that the profile was used.
    /// Called after successful connection to enable token cache reuse and track usage.
    /// </summary>
    private void TryUpdateHomeAccountId()
    {
        if (_provider == null || _onProfileUpdated == null)
            return;

        var newHomeAccountId = _provider.HomeAccountId;

        // Update HomeAccountId if it changed (and is not empty)
        if (!string.IsNullOrEmpty(newHomeAccountId) &&
            !string.Equals(_profile.HomeAccountId, newHomeAccountId, StringComparison.Ordinal))
        {
            _profile.HomeAccountId = newHomeAccountId;
        }

        // Always notify that profile was used (for LastUsedAt tracking)
        _onProfileUpdated(_profile);
    }

    /// <summary>
    /// Invalidates the cached seed client, forcing fresh authentication on next use.
    /// </summary>
    /// <remarks>
    /// Call this when a token failure is detected. The next call to GetSeedClient
    /// will create a new client with fresh authentication instead of returning the cached one.
    /// </remarks>
    public void InvalidateSeed()
    {
        _lock.Wait();
        try
        {
            if (_seedClient == null)
                return;

            _seedClient.Dispose();
            _seedClient = null;

            // Also dispose the credential provider so a fresh one is created
            _provider?.Dispose();
            _provider = null;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;

        _lock.Wait();
        try
        {
            _seedClient?.Dispose();
            _provider?.Dispose();
            _disposed = true;
        }
        finally
        {
            _lock.Release();
            _lock.Dispose();
        }
    }

    /// <summary>The code of what stopped the connection: the sign-in's own, or <c>Connection.Failed</c>.</summary>
    internal static string ErrorCodeOf(Exception ex) => ex switch
    {
        _ when NativeCredentialStore.IsKeyringLibraryMissing(ex) => "Connection.Failed",
        AuthenticationException auth => auth.ErrorCode ?? "Auth.InvalidCredentials",
        Microsoft.Identity.Client.MsalException => "Auth.InvalidCredentials",
        _ => ex.Data[ErrorCodeData.Key] as string ?? "Connection.Failed"
    };
}
