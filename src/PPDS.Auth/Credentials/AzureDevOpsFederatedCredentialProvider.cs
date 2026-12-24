using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Azure.Identity;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.PowerPlatform.Dataverse.Client.Model;
using PPDS.Auth.Cloud;
using PPDS.Auth.Profiles;

namespace PPDS.Auth.Credentials;

/// <summary>
/// Provides authentication using Azure DevOps OIDC (workload identity federation).
/// For use in Azure DevOps CI/CD pipelines.
/// </summary>
public sealed class AzureDevOpsFederatedCredentialProvider : ICredentialProvider
{
    private readonly string _applicationId;
    private readonly string _tenantId;
    private readonly CloudEnvironment _cloud;

    private TokenCredential? _credential;
    private AccessToken? _cachedToken;
    private bool _disposed;

    /// <inheritdoc />
    public AuthMethod AuthMethod => AuthMethod.AzureDevOpsFederated;

    /// <inheritdoc />
    public string? Identity => _applicationId;

    /// <inheritdoc />
    public DateTimeOffset? TokenExpiresAt => _cachedToken?.ExpiresOn;

    /// <inheritdoc />
    public string? TenantId => _tenantId;

    /// <inheritdoc />
    public string? ObjectId => null; // Not available for federated auth without additional calls

    /// <inheritdoc />
    public string? HomeAccountId => null; // Federated auth doesn't use MSAL user cache

    /// <inheritdoc />
    public string? AccessToken => _cachedToken?.Token;

    /// <inheritdoc />
    public System.Security.Claims.ClaimsPrincipal? IdTokenClaims => null;

    /// <summary>
    /// Creates a new Azure DevOps federated credential provider.
    /// </summary>
    /// <param name="applicationId">The application (client) ID.</param>
    /// <param name="tenantId">The tenant ID.</param>
    /// <param name="cloud">The cloud environment.</param>
    public AzureDevOpsFederatedCredentialProvider(
        string applicationId,
        string tenantId,
        CloudEnvironment cloud = CloudEnvironment.Public)
    {
        if (string.IsNullOrWhiteSpace(applicationId))
            throw new ArgumentException("ApplicationId is required and cannot be empty.", nameof(applicationId));
        if (string.IsNullOrWhiteSpace(tenantId))
            throw new ArgumentException("TenantId is required and cannot be empty.", nameof(tenantId));

        _applicationId = applicationId;
        _tenantId = tenantId;
        _cloud = cloud;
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

        EnsureCredentialInitialized();

        // Get token and prime the cache (uses cancellationToken for cancellable first request)
        await GetTokenAsync(environmentUrl, cancellationToken).ConfigureAwait(false);

        // Create ServiceClient using ConnectionOptions.
        // The provider function uses cached tokens and refreshes when needed.
        var options = new ConnectionOptions
        {
            ServiceUri = new Uri(environmentUrl),
            AccessTokenProviderFunctionAsync = _ => GetTokenAsync(environmentUrl, CancellationToken.None)
        };
        var client = new ServiceClient(options);

        // Force org metadata discovery before client is cloned by pool.
        // ServiceClient uses lazy initialization - properties like ConnectedOrgFriendlyName
        // are only populated when first accessed. The connection pool clones clients before
        // properties are accessed, so clones would have empty metadata.
        _ = client.ConnectedOrgFriendlyName;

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
        var scopes = new[] { $"{environmentUrl}/.default" };
        var context = new TokenRequestContext(scopes);

        try
        {
            _cachedToken = await _credential!.GetTokenAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (AuthenticationFailedException ex)
        {
            throw new AuthenticationException(
                $"Azure DevOps federated authentication failed. Ensure SYSTEM_ACCESSTOKEN is available and the service connection is configured: {SignInFailure.Describe(ex)}", ex);
        }

        return _cachedToken.Value.Token;
    }

    /// <summary>The credential, for callers that need a token for another resource. Fails outside a pipeline.</summary>
    internal TokenCredential GetCredential()
    {
        EnsureCredentialInitialized();
        return _credential!;
    }

    private void EnsureCredentialInitialized()
    {
        if (_credential != null)
            return;

        // Azure DevOps sets these environment variables
        var requestUri = Environment.GetEnvironmentVariable("SYSTEM_OIDCREQUESTURI");
        var accessToken = Environment.GetEnvironmentVariable("SYSTEM_ACCESSTOKEN");

        if (string.IsNullOrEmpty(requestUri) || string.IsNullOrEmpty(accessToken))
        {
            throw new AuthenticationException(
                "Azure DevOps pipeline environment not detected. " +
                "Ensure the pipeline has access to SYSTEM_ACCESSTOKEN and uses a workload identity federation service connection.");
        }

        var serviceConnectionId = Environment.GetEnvironmentVariable("AZURESUBSCRIPTION_SERVICE_CONNECTION_ID");
        if (string.IsNullOrWhiteSpace(serviceConnectionId))
        {
            throw new AuthenticationException(
                "AZURESUBSCRIPTION_SERVICE_CONNECTION_ID is not set. " +
                "Set it to the ID of the pipeline's workload identity federation service connection.");
        }

        var authorityHost = CloudEndpoints.GetAuthorityHost(_cloud);

        // AzurePipelinesCredential reads SYSTEM_OIDCREQUESTURI itself, and signs its request with the access token.
        _credential = new AzurePipelinesCredential(
            _tenantId,
            _applicationId,
            serviceConnectionId,
            accessToken,
            new AzurePipelinesCredentialOptions { AuthorityHost = authorityHost });
    }

    /// <inheritdoc />
    public Task<CachedTokenInfo?> GetCachedTokenInfoAsync(
        string environmentUrl,
        CancellationToken cancellationToken = default)
    {
        // Return cached token info if we have one
        if (_cachedToken.HasValue)
        {
            return Task.FromResult<CachedTokenInfo?>(
                CachedTokenInfo.Create(_cachedToken.Value.ExpiresOn, _applicationId));
        }

        return Task.FromResult<CachedTokenInfo?>(null);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
    }
}
