using System;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Azure.Identity;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;
using PPDS.Auth.Cloud;
using PPDS.Auth.Profiles;
using PPDS.Internal;

namespace PPDS.Auth.Credentials;

/// <summary>
/// Provides access tokens for Power Platform REST APIs using MSAL.
/// Supports every sign-in method of a profile.
/// </summary>
/// <remarks>
/// <para>
/// <strong>SPN Limitations:</strong> Service principals (client credentials) can access Power Platform
/// Admin APIs but have limited functionality compared to user-delegated tokens:
/// </para>
/// <list type="bullet">
/// <item>Connections API requires user context - SPNs cannot list or manage connections</item>
/// <item>Some flow operations require the owning user's context</item>
/// </list>
/// <para>
/// For full functionality, use interactive or device code authentication.
/// </para>
/// </remarks>
public sealed class PowerPlatformTokenProvider : IPowerPlatformTokenProvider
{
    private readonly CloudEnvironment _cloud;
    private readonly string? _tenantId;
    private readonly string? _username;
    private ExpectedAccount Account { get; init; } = new(null, null, null);

    // Client credentials for SPN auth
    private readonly string? _applicationId;
    private readonly string? _clientSecret;
    private readonly Lazy<TokenCredential>? _clientCredential;

    // The provider that the credential comes from, and that owns it
    private readonly IDisposable? _credentialProvider;

    // MSAL for user-delegated auth
    private IPublicClientApplication? _msalClient;
    private MsalCacheHelper? _cacheHelper;

    private bool _disposed;

    /// <summary>
    /// Creates a provider for user-delegated authentication (interactive/device code).
    /// </summary>
    /// <param name="cloud">The cloud environment.</param>
    /// <param name="tenantId">Optional tenant ID.</param>
    /// <param name="username">Optional username. Only this user's account is used, and a sign-in as another user is refused.</param>
    /// <param name="homeAccountId">Optional MSAL home account identifier.</param>
    public PowerPlatformTokenProvider(
        CloudEnvironment cloud = CloudEnvironment.Public,
        string? tenantId = null,
        string? username = null,
        string? homeAccountId = null)
    {
        _cloud = cloud;
        _tenantId = tenantId;
        _username = username;
        Account = new ExpectedAccount(homeAccountId, tenantId, username);
    }

    /// <summary>
    /// Creates a provider for service principal (client credentials) authentication.
    /// </summary>
    /// <param name="applicationId">The application (client) ID.</param>
    /// <param name="clientSecret">The client secret.</param>
    /// <param name="tenantId">The tenant ID.</param>
    /// <param name="cloud">The cloud environment.</param>
    /// <remarks>
    /// Service principals have limited Power Platform API access.
    /// See class remarks for details on limitations.
    /// </remarks>
    public PowerPlatformTokenProvider(
        string applicationId,
        string clientSecret,
        string tenantId,
        CloudEnvironment cloud = CloudEnvironment.Public)
    {
        _applicationId = applicationId ?? throw new ArgumentNullException(nameof(applicationId));
        _clientSecret = clientSecret ?? throw new ArgumentNullException(nameof(clientSecret));
        _tenantId = tenantId ?? throw new ArgumentNullException(nameof(tenantId));
        _cloud = cloud;

        // Create Azure.Identity credential for client credentials flow
        var options = new ClientSecretCredentialOptions
        {
            AuthorityHost = CloudEndpoints.GetAuthorityHost(cloud)
        };
        var credential = new ClientSecretCredential(tenantId, applicationId, clientSecret, options);
        _clientCredential = new Lazy<TokenCredential>(() => credential);
    }

    /// <summary>
    /// Creates a provider that uses the credential of another provider. The credential is created when the first token
    /// is requested, so a command that needs no token never opens a certificate or looks for a pipeline.
    /// </summary>
    internal PowerPlatformTokenProvider(
        AuthProfile profile,
        IDisposable? credentialProvider,
        Func<TokenCredential> createCredential)
    {
        _applicationId = profile.ApplicationId;
        _tenantId = profile.TenantId;
        _username = profile.Username;
        _cloud = profile.Cloud;
        _credentialProvider = credentialProvider;
        _clientCredential = new Lazy<TokenCredential>(createCredential);
    }

    private static ClientCertificateCredential CertificateCredential(AuthProfile profile, X509Certificate2 certificate) => new(
        profile.TenantId,
        profile.ApplicationId,
        certificate,
        new ClientCertificateCredentialOptions { AuthorityHost = CloudEndpoints.GetAuthorityHost(profile.Cloud) });

    /// <summary>
    /// Creates a provider from an auth profile of any method, reading its client secret or password from the credential
    /// store. A client secret in PPDS_SPN_SECRET goes before the stored one, as it does for connections.
    /// </summary>
    /// <param name="profile">The auth profile.</param>
    /// <param name="credentialStore">The store that holds the profile's secret, keyed by application ID or user name.</param>
    /// <param name="clientSecretOverride">Optional client secret that goes before the environment variable and the store.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A new provider instance.</returns>
    /// <exception cref="AuthenticationException">If the profile's client secret or password is missing.</exception>
    /// <remarks>
    /// Service principals have limited Power Platform API access.
    /// See class remarks for details on limitations.
    /// </remarks>
    public static async Task<PowerPlatformTokenProvider> FromProfileAsync(
        AuthProfile profile,
        ISecureCredentialStore credentialStore,
        string? clientSecretOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (profile.AuthMethod == AuthMethod.ClientSecret)
        {
            var secret = clientSecretOverride ?? CredentialProviderFactory.GetSpnSecretFromEnvironment();
            if (string.IsNullOrWhiteSpace(secret))
                secret = (await GetStoredAsync(profile.ApplicationId).ConfigureAwait(false))?.ClientSecret;
            return FromProfileWithSecret(profile, secret ?? "");
        }

        if (profile.AuthMethod == AuthMethod.CertificateFile)
        {
            var stored = await GetStoredAsync(profile.ApplicationId).ConfigureAwait(false);
            var file = CertificateFileCredentialProvider.FromProfile(profile, stored);
            return new PowerPlatformTokenProvider(profile, file, () => CertificateCredential(profile, file.GetCertificate()));
        }

        if (profile.AuthMethod == AuthMethod.UsernamePassword)
        {
            var password = (await GetStoredAsync(profile.Username).ConfigureAwait(false))?.Password;
            if (string.IsNullOrWhiteSpace(password))
                throw new AuthenticationException(
                    $"No password found for profile '{profile.DisplayIdentifier}'. " +
                    "Run 'ppds auth create' to recreate the profile with credentials.",
                    "Auth.InvalidCredentials");

            var user = new UsernamePasswordCredentialProvider(profile.Username!, password, profile.Cloud, profile.TenantId);
            return new PowerPlatformTokenProvider(profile, user, () => user.Credential);
        }

        return FromProfile(profile);

        async Task<StoredCredential?> GetStoredAsync(string? key) => string.IsNullOrWhiteSpace(key)
            ? null
            : await credentialStore.GetAsync(key, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates a provider from an auth profile that needs no stored secret. Use <see cref="FromProfileAsync"/> for any
    /// method.
    /// </summary>
    /// <param name="profile">The auth profile.</param>
    /// <returns>A new provider instance.</returns>
    /// <exception cref="AuthenticationException">If the profile needs a stored secret.</exception>
    public static PowerPlatformTokenProvider FromProfile(AuthProfile profile)
    {
        return profile.AuthMethod switch
        {
            AuthMethod.InteractiveBrowser or AuthMethod.DeviceCode =>
                new PowerPlatformTokenProvider(profile.Cloud, profile.TenantId, profile.Username, profile.HomeAccountId)
                {
                    Account = ExpectedAccount.Of(profile)
                },

            AuthMethod.CertificateStore => FromCertificateStore(profile),

            AuthMethod.ManagedIdentity => FromManagedIdentity(profile),

            AuthMethod.GitHubFederated => FromGitHub(profile),

            AuthMethod.AzureDevOpsFederated => FromAzureDevOps(profile),

            AuthMethod.CertificateFile or AuthMethod.UsernamePassword =>
                throw new AuthenticationException(
                    $"A {profile.AuthMethod} profile can have a stored password. Use FromProfileAsync().",
                    "Auth.InvalidCredentials"),

            AuthMethod.ClientSecret =>
                throw new AuthenticationException(
                    "Cannot create user-delegated token provider from ClientSecret profile. " +
                    "Use FromProfileWithSecret() for SPN authentication.",
                    "Auth.InvalidCredentials"),

            _ => throw new AuthenticationException(
                $"Auth method {profile.AuthMethod} is not supported for Power Platform API tokens.",
                "Auth.InvalidCredentials")
        };
    }

    private static PowerPlatformTokenProvider FromCertificateStore(AuthProfile profile)
    {
        var store = CertificateStoreCredentialProvider.FromProfile(profile);
        return new PowerPlatformTokenProvider(profile, store, () => CertificateCredential(profile, store.GetCertificate()));
    }

    private static PowerPlatformTokenProvider FromManagedIdentity(AuthProfile profile)
    {
        var identity = ManagedIdentityCredentialProvider.FromProfile(profile);
        return new PowerPlatformTokenProvider(profile, identity, () => identity.Credential);
    }

    private static PowerPlatformTokenProvider FromGitHub(AuthProfile profile)
    {
        var github = new GitHubFederatedCredentialProvider(profile.ApplicationId!, profile.TenantId!, profile.Cloud);
        return new PowerPlatformTokenProvider(profile, github, github.GetCredential);
    }

    private static PowerPlatformTokenProvider FromAzureDevOps(AuthProfile profile)
    {
        var devOps = new AzureDevOpsFederatedCredentialProvider(profile.ApplicationId!, profile.TenantId!, profile.Cloud);
        return new PowerPlatformTokenProvider(profile, devOps, devOps.GetCredential);
    }

    /// <summary>
    /// Creates a provider from an auth profile with client secret for SPN authentication.
    /// </summary>
    /// <param name="profile">The auth profile.</param>
    /// <param name="clientSecret">The client secret.</param>
    /// <returns>A new provider instance.</returns>
    /// <remarks>
    /// Service principals have limited Power Platform API access.
    /// See class remarks for details on limitations.
    /// </remarks>
    public static PowerPlatformTokenProvider FromProfileWithSecret(AuthProfile profile, string clientSecret)
    {
        if (profile.AuthMethod != AuthMethod.ClientSecret)
            throw new AuthenticationException(
                $"Profile auth method must be ClientSecret, got {profile.AuthMethod}.",
                "Auth.InvalidCredentials");

        if (string.IsNullOrWhiteSpace(profile.ApplicationId))
            throw new AuthenticationException(
                "Profile ApplicationId is required for ClientSecret authentication.",
                "Auth.InvalidCredentials");

        if (string.IsNullOrWhiteSpace(profile.TenantId))
            throw new AuthenticationException(
                "Profile TenantId is required for ClientSecret authentication.",
                "Auth.InvalidCredentials");

        if (string.IsNullOrWhiteSpace(clientSecret))
            throw new AuthenticationException(
                $"Client secret not found for application '{profile.ApplicationId}'. " +
                "Run 'ppds auth create' to recreate the profile with credentials.",
                "Auth.InvalidCredentials");

        return new PowerPlatformTokenProvider(profile.ApplicationId, clientSecret, profile.TenantId, profile.Cloud);
    }

    /// <inheritdoc />
    public Task<PowerPlatformToken> GetPowerAppsTokenAsync(CancellationToken cancellationToken = default)
    {
        var resource = CloudEndpoints.GetPowerAppsApiUrl(_cloud);
        return GetTokenForResourceAsync(resource, cancellationToken);
    }

    /// <inheritdoc />
    public Task<PowerPlatformToken> GetPowerAutomateTokenAsync(CancellationToken cancellationToken = default)
    {
        var resource = CloudEndpoints.GetPowerAutomateApiUrl(_cloud);
        return GetTokenForResourceAsync(resource, cancellationToken);
    }

    /// <inheritdoc />
    public Task<PowerPlatformToken> GetFlowApiTokenAsync(CancellationToken cancellationToken = default)
    {
        // The Flow API and Connections API require tokens with the service.powerapps.com scope,
        // not the api.flow.microsoft.com scope. This is a Microsoft API design quirk.
        var resource = CloudEndpoints.GetPowerAppsServiceScope(_cloud);
        return GetTokenForResourceAsync(resource, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<PowerPlatformToken> GetTokenForResourceAsync(string resource, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(resource))
            throw new ArgumentNullException(nameof(resource));

        // Use client credentials flow for SPN
        if (_clientCredential != null)
        {
            return await GetTokenWithClientCredentialsAsync(resource, cancellationToken).ConfigureAwait(false);
        }

        // Use MSAL for user-delegated auth
        return await GetTokenWithMsalAsync(resource, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The credential, or null for browser and device code sign-in. Reading it loads a certificate.</summary>
    internal TokenCredential? ClientCredential => _clientCredential?.Value;

    private async Task<PowerPlatformToken> GetTokenWithClientCredentialsAsync(string resource, CancellationToken cancellationToken)
    {
        var scopes = new[] { $"{resource}/.default" };

        try
        {
            var tokenRequest = new TokenRequestContext(scopes);
            var token = await ClientCredential!.GetTokenAsync(tokenRequest, cancellationToken).ConfigureAwait(false);

            return new PowerPlatformToken
            {
                AccessToken = token.Token,
                ExpiresOn = token.ExpiresOn,
                Resource = resource,
                Identity = _applicationId ?? _username
            };
        }
        catch (AuthenticationFailedException ex)
        {
            throw new AuthenticationException(
                $"Failed to acquire token for {resource}: {SignInFailure.Describe(ex, ClientCredential)}", ex);
        }
    }

    private async Task<PowerPlatformToken> GetTokenWithMsalAsync(string resource, CancellationToken cancellationToken)
    {
        await EnsureMsalClientInitializedAsync().ConfigureAwait(false);

        var scopes = new[] { $"{resource}/.default" };
        AuthenticationResult result;
        AuthDebugLog.WriteLine($"[PowerPlatform] GetTokenWithMsalAsync: resource={resource}");

        // Try silent acquisition first
        var account = await MsalAccountHelper.FindAccountAsync(_msalClient!, Account).ConfigureAwait(false);

        if (account != null)
        {
            AuthDebugLog.WriteLine($"  Found account for silent auth: upn={LogIdentityHelper.HashIdentifier(account.Username)}");
            try
            {
                result = await _msalClient!
                    .AcquireTokenSilent(scopes, account)
                    .ExecuteAsync(cancellationToken)
                    .ConfigureAwait(false);

                AuthDebugLog.WriteLine("  Silent acquisition SUCCEEDED");
                return new PowerPlatformToken
                {
                    AccessToken = result.AccessToken,
                    ExpiresOn = result.ExpiresOn,
                    Resource = resource,
                    Identity = result.Account?.Username
                };
            }
            catch (MsalUiRequiredException ex)
            {
                // Silent failed, need interactive
                AuthDebugLog.WriteLine($"  Silent acquisition FAILED: MsalUiRequiredException - {ex.Message}");
            }
        }
        else
        {
            MsalClientBuilder.CheckSavedCache(_cacheHelper);
            AuthDebugLog.WriteLine("  No account found for silent auth - skipping to interactive");
        }

        // Try interactive browser if available
        if (InteractiveBrowserCredentialProvider.IsAvailable())
        {
            InteractiveSignInGuard.ThrowIfBlocked("browser");
            AuthDebugLog.WriteLine("  Starting interactive browser authentication...");
            AuthenticationOutput.WriteLine();
            AuthenticationOutput.WriteLine($"Opening browser for authentication to {resource}...");

            try
            {
                var interactiveBuilder = _msalClient!
                    .AcquireTokenInteractive(scopes)
                    .WithUseEmbeddedWebView(false)
                    .WithPrompt(Prompt.SelectAccount);
                if (!string.IsNullOrWhiteSpace(Account.Username))
                    interactiveBuilder = interactiveBuilder.WithLoginHint(Account.Username);
                result = MsalAccountHelper.RequireAccount(await interactiveBuilder
                    .ExecuteAsync(cancellationToken)
                    .ConfigureAwait(false), Account);

                AuthenticationOutput.WriteLine($"Authenticated as: {result.Account?.Username}");
                AuthenticationOutput.WriteLine();

                return new PowerPlatformToken
                {
                    AccessToken = result.AccessToken,
                    ExpiresOn = result.ExpiresOn,
                    Resource = resource,
                    Identity = result.Account?.Username
                };
            }
            catch (MsalClientException ex) when (ex.ErrorCode == "authentication_canceled")
            {
                throw new OperationCanceledException("Authentication was canceled by the user.", ex);
            }
        }

        // Fall back to device code
        InteractiveSignInGuard.ThrowIfBlocked("device code");
        AuthDebugLog.WriteLine("  Starting device code authentication...");
        AuthenticationOutput.WriteLine();
        AuthenticationOutput.WriteLine($"Authentication required for {resource}");

        result = MsalAccountHelper.RequireAccount(await _msalClient!
            .AcquireTokenWithDeviceCode(scopes, deviceCodeResult =>
            {
                AuthenticationOutput.WriteLine();
                AuthenticationOutput.WriteLine("To sign in, use a web browser to open the page:");
                AuthenticationOutput.WriteLine($"  {deviceCodeResult.VerificationUrl}");
                AuthenticationOutput.WriteLine();
                AuthenticationOutput.WriteLine("Enter the code:");
                AuthenticationOutput.WriteLine($"  {deviceCodeResult.UserCode}");
                AuthenticationOutput.WriteLine();
                AuthenticationOutput.WriteLine("Waiting for authentication...");
                return Task.CompletedTask;
            })
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false), Account);

        AuthenticationOutput.WriteLine($"Authenticated as: {result.Account?.Username}");
        AuthenticationOutput.WriteLine();

        return new PowerPlatformToken
        {
            AccessToken = result.AccessToken,
            ExpiresOn = result.ExpiresOn,
            Resource = resource,
            Identity = result.Account?.Username
        };
    }

    private async Task EnsureMsalClientInitializedAsync()
    {
        if (_msalClient != null)
            return;

        var client = MsalClientBuilder.CreateClient(_cloud, _tenantId, MsalClientBuilder.RedirectUriOption.Localhost);
        _cacheHelper = await MsalClientBuilder.CreateAndRegisterCacheAsync(client).ConfigureAwait(false);
        _msalClient = client;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;

        MsalClientBuilder.UnregisterCache(_cacheHelper, _msalClient);
        _credentialProvider?.Dispose();
        _disposed = true;
    }
}
