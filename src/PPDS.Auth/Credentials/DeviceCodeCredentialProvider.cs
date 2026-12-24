using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.PowerPlatform.Dataverse.Client.Model;
using PPDS.Auth.Cloud;
using PPDS.Auth.Profiles;
using PPDS.Internal;

namespace PPDS.Auth.Credentials;

/// <summary>
/// Provides authentication using device code flow.
/// User visits a URL and enters a code to authenticate.
/// </summary>
public sealed class DeviceCodeCredentialProvider : ICredentialProvider
{
    private readonly CloudEnvironment _cloud;
    private readonly string? _tenantId;
    private ExpectedAccount ProfileAccount { get; init; }
    private readonly Action<DeviceCodeInfo>? _deviceCodeCallback;

    private IPublicClientApplication? _msalClient;
    private MsalCacheHelper? _cacheHelper;
    // volatile ensures cross-thread visibility: AccessTokenProviderFunctionAsync runs on a
    // background thread; without a memory barrier the background thread can observe stale null
    // after the main thread writes the post-auth result (Bug B fix — same pattern as InteractiveBrowserCredentialProvider).
    private volatile AuthenticationResult? _cachedResult;
    private volatile string? _cachedResultUrl;
    private bool _disposed;

    /// <summary>The account to sign in with: the profile's, or the one that this provider has signed in with.</summary>
    private ExpectedAccount Account => ProfileAccount.Or(_cachedResult);

    /// <inheritdoc />
    public AuthMethod AuthMethod => AuthMethod.DeviceCode;

    /// <inheritdoc />
    public string? Identity => _cachedResult?.Account?.Username;

    /// <inheritdoc />
    public DateTimeOffset? TokenExpiresAt => _cachedResult?.ExpiresOn;

    /// <inheritdoc />
    public string? TenantId => _cachedResult?.TenantId;

    /// <inheritdoc />
    public string? ObjectId => _cachedResult?.UniqueId;

    /// <inheritdoc />
    public string? HomeAccountId => _cachedResult?.Account?.HomeAccountId?.Identifier;

    /// <inheritdoc />
    public string? AccessToken => _cachedResult?.AccessToken;

    /// <inheritdoc />
    public System.Security.Claims.ClaimsPrincipal? IdTokenClaims => _cachedResult?.ClaimsPrincipal;

    /// <summary>
    /// Creates a new device code credential provider.
    /// </summary>
    /// <param name="cloud">The cloud environment.</param>
    /// <param name="tenantId">Optional tenant ID (defaults to "organizations" for multi-tenant).</param>
    /// <param name="username">Optional username. Only this user's account is used, and a sign-in as another user is refused.</param>
    /// <param name="homeAccountId">Optional MSAL home account identifier for precise account lookup.</param>
    /// <param name="deviceCodeCallback">Optional callback for displaying device code (defaults to console output).</param>
    public DeviceCodeCredentialProvider(
        CloudEnvironment cloud = CloudEnvironment.Public,
        string? tenantId = null,
        string? username = null,
        string? homeAccountId = null,
        Action<DeviceCodeInfo>? deviceCodeCallback = null)
    {
        _cloud = cloud;
        _tenantId = tenantId;
        ProfileAccount = new ExpectedAccount(homeAccountId, tenantId, username);
        _deviceCodeCallback = deviceCodeCallback;
    }

    /// <summary>
    /// Creates a provider from an auth profile.
    /// </summary>
    /// <param name="profile">The auth profile.</param>
    /// <param name="deviceCodeCallback">Optional callback for displaying device code.</param>
    /// <returns>A new provider instance.</returns>
    public static DeviceCodeCredentialProvider FromProfile(
        AuthProfile profile,
        Action<DeviceCodeInfo>? deviceCodeCallback = null)
    {
        return new DeviceCodeCredentialProvider(
            profile.Cloud,
            profile.TenantId,
            profile.Username,
            profile.HomeAccountId,
            deviceCodeCallback)
        {
            ProfileAccount = ExpectedAccount.Of(profile)
        };
    }

    /// <inheritdoc />
    public async Task<ServiceClient> CreateServiceClientAsync(
        string environmentUrl,
        CancellationToken cancellationToken = default,
        bool forceInteractive = false)
    {
        if (string.IsNullOrWhiteSpace(environmentUrl))
            throw new ArgumentNullException(nameof(environmentUrl));

        // Normalize URL
        environmentUrl = EnvironmentAddress.Secure(environmentUrl).TrimEnd('/');

        // Ensure MSAL client is initialized
        await EnsureMsalClientInitializedAsync(forceInteractive).ConfigureAwait(false);

        // Get token and prime the cache (may prompt user for device code auth)
        await GetTokenAsync(environmentUrl, forceInteractive, cancellationToken).ConfigureAwait(false);

        // Create ServiceClient using ConnectionOptions.
        // The provider function uses cached tokens and refreshes silently when needed.
        var options = new ConnectionOptions
        {
            ServiceUri = new Uri(environmentUrl),
            AccessTokenProviderFunctionAsync = _ => GetTokenAsync(environmentUrl, forceInteractive: false, CancellationToken.None)
        };
        var client = new ServiceClient(options);

        try
        {
            // Force org metadata discovery before client is cloned by pool.
            // ServiceClient uses lazy initialization - properties like ConnectedOrgFriendlyName
            // are only populated when first accessed. The connection pool clones clients before
            // properties are accessed, so clones would have empty metadata.
            // Skip for globaldisco - it's the discovery service, not an actual org.
            if (!environmentUrl.Contains("globaldisco", StringComparison.OrdinalIgnoreCase))
            {
                _ = client.ConnectedOrgFriendlyName;
            }

            if (!client.IsReady)
            {
                var error = client.LastError ?? "Unknown error";
                throw new AuthenticationException($"Failed to connect to Dataverse: {error}");
            }

            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Gets an access token for the specified Dataverse URL.
    /// </summary>
    /// <param name="environmentUrl">The environment URL.</param>
    /// <param name="forceInteractive">If true, skip silent auth and prompt user directly.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    private async Task<string> GetTokenAsync(string environmentUrl, bool forceInteractive, CancellationToken cancellationToken)
    {
        var scopes = new[] { $"{environmentUrl}/.default" };
        AuthDebugLog.WriteLine($"[DeviceCode] GetTokenAsync: url={environmentUrl}, forceInteractive={forceInteractive}");

        // For profile creation, skip silent auth and go straight to device code
        if (!forceInteractive)
        {
            // Try to get token silently from cache first (must match target URL to avoid scope mismatch)
            if (_cachedResult != null
                && _cachedResult.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5)
                && string.Equals(_cachedResultUrl, environmentUrl, StringComparison.OrdinalIgnoreCase))
            {
                AuthDebugLog.WriteLine("  Using in-memory cached token (expires " + _cachedResult.ExpiresOn.ToString("HH:mm:ss") + ")");
                return _cachedResult.AccessToken;
            }

            AuthDebugLog.WriteLine("  In-memory cache miss or expired, attempting silent acquisition...");

            // Try to find the correct account for silent acquisition
            var account = await FindAccountAsync().ConfigureAwait(false);

            if (account != null)
            {
                AuthDebugLog.WriteLine($"  Found account for silent auth: upn={LogIdentityHelper.HashIdentifier(account.Username)}");
                try
                {
                    _cachedResult = await _msalClient!
                        .AcquireTokenSilent(scopes, account)
                        .ExecuteAsync(cancellationToken)
                        .ConfigureAwait(false);
                    _cachedResultUrl = environmentUrl;
                    AuthDebugLog.WriteLine("  Silent acquisition SUCCEEDED");
                    return _cachedResult.AccessToken;
                }
                catch (MsalUiRequiredException ex)
                {
                    // Silent acquisition failed, need interactive
                    AuthDebugLog.WriteLine($"  Silent acquisition FAILED: MsalUiRequiredException - {ex.Message}");
                }
            }
            else
            {
                MsalClientBuilder.CheckSavedCache(_cacheHelper);
                AuthDebugLog.WriteLine("  No account found for silent auth - skipping to device code");
            }
        }

        // Fall back to device code flow
        using var prompt = Pooling.ConnectionAttempt.BeginPrompt();
        InteractiveSignInGuard.ThrowIfBlocked("device code");
        AuthDebugLog.WriteLine("  Starting device code authentication...");
        _cachedResult = MsalAccountHelper.RequireAccount(await _msalClient!
            .AcquireTokenWithDeviceCode(scopes, deviceCodeResult =>
            {
                if (_deviceCodeCallback != null)
                {
                    _deviceCodeCallback(new DeviceCodeInfo(
                        deviceCodeResult.UserCode,
                        deviceCodeResult.VerificationUrl,
                        deviceCodeResult.Message));
                }
                else
                {
                    // Default output via AuthenticationOutput (can be redirected or suppressed)
                    AuthenticationOutput.WriteLine();
                    AuthenticationOutput.WriteLine("To sign in, use a web browser to open the page:");
                    AuthenticationOutput.WriteLine($"  {deviceCodeResult.VerificationUrl}");
                    AuthenticationOutput.WriteLine();
                    AuthenticationOutput.WriteLine("Enter the code:");
                    AuthenticationOutput.WriteLine($"  {deviceCodeResult.UserCode}");
                    AuthenticationOutput.WriteLine();
                    AuthenticationOutput.WriteLine("Waiting for authentication...");
                }
                return Task.CompletedTask;
            })
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false), Account);
        _cachedResultUrl = environmentUrl;

        if (_deviceCodeCallback == null)
        {
            // User-facing confirmation — displaying the full username is
            // intentional here (they just completed the sign-in).
            AuthenticationOutput.WriteLine($"Authenticated as: {_cachedResult.Account.Username}");
            AuthenticationOutput.WriteLine();
        }
        AuthDebugLog.WriteLine($"  Device code authentication succeeded: upn={LogIdentityHelper.HashIdentifier(_cachedResult.Account?.Username)}");

        return _cachedResult.AccessToken;
    }

    /// <summary>
    /// Finds the correct cached account for this profile.
    /// </summary>
    private Task<IAccount?> FindAccountAsync()
        => MsalAccountHelper.FindAccountAsync(_msalClient!, Account);

    /// <summary>
    /// Ensures the MSAL client is initialized with token cache.
    /// </summary>
    private async Task EnsureMsalClientInitializedAsync(bool forceInteractive = false)
    {
        if (_msalClient != null)
            return;

        var client = MsalClientBuilder.CreateClient(_cloud, _tenantId, MsalClientBuilder.RedirectUriOption.Default);
        _cacheHelper = await MsalClientBuilder.CreateAndRegisterCacheAsync(client, forceInteractive: forceInteractive).ConfigureAwait(false);
        _msalClient = client;
    }

    /// <inheritdoc />
    public async Task<CachedTokenInfo?> GetCachedTokenInfoAsync(
        string environmentUrl,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(environmentUrl))
            return null;

        environmentUrl = EnvironmentAddress.Secure(environmentUrl).TrimEnd('/');
        var scopes = new[] { $"{environmentUrl}/.default" };

        AuthDebugLog.WriteLine($"[DeviceCode] GetCachedTokenInfoAsync: url={environmentUrl}");

        // Initialize MSAL client to load persistent cache
        await EnsureMsalClientInitializedAsync().ConfigureAwait(false);

        // Check in-memory cache first (must match target URL)
        if (_cachedResult != null
            && string.Equals(_cachedResultUrl, environmentUrl, StringComparison.OrdinalIgnoreCase))
        {
            AuthDebugLog.WriteLine($"  In-memory cache has token expiring at {_cachedResult.ExpiresOn:HH:mm:ss}");
            return CachedTokenInfo.Create(_cachedResult.ExpiresOn, _cachedResult.Account?.Username);
        }

        // Try to find account in persistent cache
        var account = await FindAccountAsync().ConfigureAwait(false);
        if (account == null)
        {
            AuthDebugLog.WriteLine("  No cached account found");
            return null;
        }

        AuthDebugLog.WriteLine($"  Found cached account: upn={LogIdentityHelper.HashIdentifier(account.Username)}");

        try
        {
            var result = await _msalClient!
                .AcquireTokenSilent(scopes, account)
                .WithForceRefresh(false)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);

            // Update in-memory cache
            _cachedResult = result;
            _cachedResultUrl = environmentUrl;

            AuthDebugLog.WriteLine($"  Silent acquisition returned token expiring at {result.ExpiresOn:HH:mm:ss}");
            return CachedTokenInfo.Create(result.ExpiresOn, result.Account?.Username);
        }
        catch (MsalUiRequiredException ex)
        {
            AuthDebugLog.WriteLine($"  Token requires re-authentication: {ex.Message}");
            return null;
        }
        catch (MsalServiceException ex)
        {
            AuthDebugLog.WriteLine($"  Service error checking token: {ex.Message}");
            return null;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;

        MsalClientBuilder.UnregisterCache(_cacheHelper, _msalClient);
        _disposed = true;
    }
}

/// <summary>
/// Information about a device code for authentication.
/// </summary>
public sealed class DeviceCodeInfo
{
    /// <summary>
    /// Gets the user code to enter at the verification URL.
    /// </summary>
    public string UserCode { get; }

    /// <summary>
    /// Gets the verification URL to open in a browser.
    /// </summary>
    public string VerificationUrl { get; }

    /// <summary>
    /// Gets the full message to display to the user.
    /// </summary>
    public string Message { get; }

    /// <summary>
    /// Creates a new DeviceCodeInfo.
    /// </summary>
    public DeviceCodeInfo(string userCode, string verificationUrl, string message)
    {
        UserCode = userCode;
        VerificationUrl = verificationUrl;
        Message = message;
    }
}
