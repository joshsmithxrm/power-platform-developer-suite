using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;
using Microsoft.PowerPlatform.Dataverse.Client;
using PPDS.Auth.Cloud;
using PPDS.Auth.Profiles;

namespace PPDS.Auth.Credentials;

/// <summary>
/// Provides authentication using username and password (ROPC flow).
/// </summary>
public sealed class UsernamePasswordCredentialProvider : ICredentialProvider
{
    private readonly CloudEnvironment _cloud;
    private readonly string? _tenantId;
    private readonly string _username;
    private readonly string _password;

    private IPublicClientApplication? _msalClient;
    private MsalCacheHelper? _cacheHelper;
    private AuthenticationResult? _cachedResult;
    private string? _cachedResultUrl;
    private bool _disposed;

    /// <inheritdoc />
    public AuthMethod AuthMethod => AuthMethod.UsernamePassword;

    /// <inheritdoc />
    public string? Identity => _cachedResult?.Account?.Username ?? _username;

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
    /// Creates a new username/password credential provider.
    /// </summary>
    /// <param name="username">The username.</param>
    /// <param name="password">The password.</param>
    /// <param name="cloud">The cloud environment.</param>
    /// <param name="tenantId">Optional tenant ID.</param>
    public UsernamePasswordCredentialProvider(
        string username,
        string password,
        CloudEnvironment cloud = CloudEnvironment.Public,
        string? tenantId = null)
    {
        _username = username ?? throw new ArgumentNullException(nameof(username));
        _password = password ?? throw new ArgumentNullException(nameof(password));
        _cloud = cloud;
        _tenantId = tenantId;
    }

    /// <inheritdoc />
    public async Task<ServiceClient> CreateServiceClientAsync(
        string environmentUrl,
        CancellationToken cancellationToken = default,
        bool forceInteractive = false)
    {
        if (string.IsNullOrWhiteSpace(environmentUrl))
            throw new ArgumentNullException(nameof(environmentUrl));

        environmentUrl = EnvironmentAddress.Secure(environmentUrl).TrimEnd('/');

        await EnsureMsalClientInitializedAsync().ConfigureAwait(false);

        var token = await GetTokenAsync(environmentUrl, cancellationToken).ConfigureAwait(false);

        var client = new ServiceClient(
            new Uri(environmentUrl),
            _ => Task.FromResult(token),
            useUniqueInstance: true);

        if (!client.IsReady)
        {
            var error = client.LastError ?? "Unknown error";
            client.Dispose();
            throw new AuthenticationException($"Failed to connect to Dataverse: {error}");
        }

        return client;
    }

    private async Task<string> GetTokenAsync(string environmentUrl, CancellationToken cancellationToken)
    {
        _cachedResult = await SignInAsync([$"{environmentUrl}/.default"], cancellationToken).ConfigureAwait(false);
        _cachedResultUrl = environmentUrl;
        return _cachedResult.AccessToken;
    }

    private async Task<AuthenticationResult> SignInAsync(string[] scopes, CancellationToken cancellationToken)
    {
        try
        {
            // ROPC flow is deprecated but still functional. PPDS intentionally supports
            // username/password auth for environments where interactive auth isn't viable.
            // Revisit if Microsoft announces removal: https://aka.ms/msal-ropc-migration
#pragma warning disable CS0618 // AcquireTokenByUsernamePassword is obsolete
            // CodeQL [cs/call-to-obsolete-method] ROPC is the only auth flow for non-interactive username/password scenarios
            return await _msalClient!
                .AcquireTokenByUsernamePassword(scopes, _username, _password)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);
#pragma warning restore CS0618
        }
        catch (MsalUiRequiredException ex)
        {
            throw new AuthenticationException(
                "Username/password authentication failed. This may be due to MFA requirements or conditional access policies.", ex);
        }
        catch (MsalServiceException ex)
        {
            throw new AuthenticationException(
                $"Authentication failed: {SensitiveValueRedactor.Redact(ex.Message)}", ex);
        }
    }

    /// <summary>The user's sign-in as a credential, for callers that need a token for another resource.</summary>
    internal TokenCredential Credential => new PasswordCredential(async (scopes, cancellationToken) =>
    {
        await EnsureMsalClientInitializedAsync().ConfigureAwait(false);
        var result = await SignInAsync(scopes, cancellationToken).ConfigureAwait(false);
        return new AccessToken(result.AccessToken, result.ExpiresOn);
    });

    /// <summary>Signs in again only when the token for the requested scopes has less than five minutes left.</summary>
    internal sealed class PasswordCredential(Func<string[], CancellationToken, Task<AccessToken>> signIn) : TokenCredential
    {
        private readonly ConcurrentDictionary<string, AccessToken> _tokens = new(StringComparer.OrdinalIgnoreCase);

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Use GetTokenAsync.");

        public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            var key = string.Join(' ', requestContext.Scopes);
            if (_tokens.TryGetValue(key, out var token) && token.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5))
                return token;

            return _tokens[key] = await signIn(requestContext.Scopes, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task EnsureMsalClientInitializedAsync()
    {
        if (_msalClient != null)
            return;

        _msalClient = MsalClientBuilder.CreateClient(_cloud, _tenantId, MsalClientBuilder.RedirectUriOption.None);
        _cacheHelper = await MsalClientBuilder.CreateAndRegisterCacheAsync(_msalClient, warnOnFailure: false).ConfigureAwait(false);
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

        AuthDebugLog.WriteLine($"[UsernamePassword] GetCachedTokenInfoAsync: url={environmentUrl}");

        await EnsureMsalClientInitializedAsync().ConfigureAwait(false);

        // Check in-memory cache first (must match target URL to avoid scope mismatch)
        if (_cachedResult != null
            && string.Equals(_cachedResultUrl, environmentUrl, StringComparison.OrdinalIgnoreCase))
        {
            AuthDebugLog.WriteLine($"  In-memory cache has token expiring at {_cachedResult.ExpiresOn:HH:mm:ss}");
            return CachedTokenInfo.Create(_cachedResult.ExpiresOn, _cachedResult.Account?.Username ?? _username);
        }

        // Try to find account in persistent cache
        var accounts = await _msalClient!.GetAccountsAsync().ConfigureAwait(false);
        var account = accounts.FirstOrDefault(a =>
            string.Equals(a.Username, _username, StringComparison.OrdinalIgnoreCase));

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

            _cachedResult = result;
            _cachedResultUrl = environmentUrl;

            AuthDebugLog.WriteLine($"  Silent acquisition returned token expiring at {result.ExpiresOn:HH:mm:ss}");
            return CachedTokenInfo.Create(result.ExpiresOn, result.Account?.Username ?? _username);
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
