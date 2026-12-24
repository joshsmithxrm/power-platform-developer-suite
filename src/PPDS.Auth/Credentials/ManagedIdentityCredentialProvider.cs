using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Azure.Identity;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.PowerPlatform.Dataverse.Client.Model;
using PPDS.Auth.Profiles;

namespace PPDS.Auth.Credentials;

/// <summary>
/// Provides authentication using Azure Managed Identity.
/// </summary>
/// <remarks>
/// Supports both system-assigned and user-assigned managed identities.
/// Only works when running in an Azure environment (VM, App Service, Functions, AKS, etc.).
/// </remarks>
public sealed class ManagedIdentityCredentialProvider : ICredentialProvider
{
    private readonly string? _clientId;
    private readonly ManagedIdentityCredential _credential;

    private AccessToken? _cachedToken;
    private bool _disposed;

    /// <inheritdoc />
    public AuthMethod AuthMethod => AuthMethod.ManagedIdentity;

    /// <inheritdoc />
    public string? Identity => string.IsNullOrEmpty(_clientId)
        ? "(system-assigned)"
        : _clientId;

    /// <inheritdoc />
    public DateTimeOffset? TokenExpiresAt => _cachedToken?.ExpiresOn;

    /// <inheritdoc />
    public string? TenantId => null; // Managed identity doesn't expose tenant

    /// <inheritdoc />
    public string? ObjectId => null; // Managed identity doesn't expose OID

    /// <inheritdoc />
    public string? HomeAccountId => null; // Managed identity doesn't use MSAL user cache

    /// <inheritdoc />
    public string? AccessToken => _cachedToken?.Token;

    /// <inheritdoc />
    public System.Security.Claims.ClaimsPrincipal? IdTokenClaims => null;

    /// <summary>
    /// Creates a new managed identity credential provider.
    /// </summary>
    /// <param name="clientId">
    /// Optional client ID for user-assigned managed identity.
    /// Leave null for system-assigned managed identity.
    /// </param>
    public ManagedIdentityCredentialProvider(string? clientId = null)
    {
        _clientId = clientId;
        _credential = string.IsNullOrEmpty(clientId)
            ? new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned)
            : new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(clientId));
    }

    /// <summary>
    /// Creates a provider from an auth profile.
    /// </summary>
    /// <param name="profile">The auth profile.</param>
    /// <returns>A new provider instance.</returns>
    public static ManagedIdentityCredentialProvider FromProfile(AuthProfile profile)
    {
        if (profile.AuthMethod != AuthMethod.ManagedIdentity)
            throw new ArgumentException($"Profile auth method must be ManagedIdentity, got {profile.AuthMethod}", nameof(profile));

        // ApplicationId is optional - null means system-assigned identity
        return new ManagedIdentityCredentialProvider(profile.ApplicationId);
    }

    /// <inheritdoc />
    public async Task<ServiceClient> CreateServiceClientAsync(
        string environmentUrl,
        CancellationToken cancellationToken = default,
        bool forceInteractive = false) // Ignored for managed identity
    {
        if (string.IsNullOrWhiteSpace(environmentUrl))
            throw new ArgumentNullException(nameof(environmentUrl));

        // Normalize URL
        environmentUrl = EnvironmentAddress.Secure(environmentUrl).TrimEnd('/');

        // Get token and prime the cache (uses cancellationToken for cancellable first request)
        await GetTokenAsync(environmentUrl, cancellationToken).ConfigureAwait(false);

        // Create ServiceClient using ConnectionOptions.
        // The provider function uses cached tokens and refreshes when needed.
        ServiceClient client;
        try
        {
            var options = new ConnectionOptions
            {
                ServiceUri = new Uri(environmentUrl),
                AccessTokenProviderFunctionAsync = _ => GetTokenAsync(environmentUrl, CancellationToken.None)
            };
            client = new ServiceClient(options);

            // Force org metadata discovery before client is cloned by pool.
            // ServiceClient uses lazy initialization - properties like ConnectedOrgFriendlyName
            // are only populated when first accessed. The connection pool clones clients before
            // properties are accessed, so clones would have empty metadata.
            _ = client.ConnectedOrgFriendlyName;
        }
        catch (Exception ex)
        {
            throw new AuthenticationException(
                $"Failed to create ServiceClient: {SensitiveValueRedactor.Redact(ex.Message)}", ex);
        }

        if (!client.IsReady)
        {
            // Dispose client regardless of whether redaction succeeds — Redact may throw on
            // pathological input and we must not leak the underlying HTTP handler. CodeQL 1020.
            string error;
            try
            {
                error = SensitiveValueRedactor.Redact(client.LastError) ?? "Unknown error";
            }
            finally
            {
                client.Dispose();
            }
            throw new AuthenticationException($"Failed to connect to Dataverse: {error}");
        }

        return client;
    }

    /// <summary>The credential, for callers that need a token for another resource.</summary>
    internal TokenCredential Credential => _credential;

    /// <summary>
    /// Gets an access token for the Dataverse environment.
    /// </summary>
    private async Task<string> GetTokenAsync(string environmentUrl, CancellationToken cancellationToken)
    {
        // Check if we have a valid cached token
        if (_cachedToken.HasValue && _cachedToken.Value.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5))
        {
            return _cachedToken.Value.Token;
        }

        // Request new token
        var scope = $"{environmentUrl}/.default";
        var context = new TokenRequestContext(new[] { scope });

        try
        {
            _cachedToken = await _credential.GetTokenAsync(context, cancellationToken).ConfigureAwait(false);
            return _cachedToken.Value.Token;
        }
        catch (CredentialUnavailableException ex)
        {
            throw new AuthenticationException(
                "Managed identity is not available in this environment. " +
                "Managed identity only works when running in Azure (VM, App Service, Functions, AKS, etc.). " +
                $"Error: {SensitiveValueRedactor.Redact(ex.Message)}", ex);
        }
        catch (AuthenticationFailedException ex)
        {
            throw new AuthenticationException(
                $"Managed identity authentication failed: {SignInFailure.Describe(ex)}", ex);
        }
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
                CachedTokenInfo.Create(_cachedToken.Value.ExpiresOn, Identity));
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
