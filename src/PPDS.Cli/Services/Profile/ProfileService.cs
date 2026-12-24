using System.Text.RegularExpressions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Logging;
using PPDS.Auth.Cloud;
using PPDS.Auth.Credentials;
using PPDS.Auth.Discovery;
using PPDS.Auth.Profiles;
using PPDS.Auth;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Environment;

namespace PPDS.Cli.Services.Profile;

/// <summary>
/// Application service for managing authentication profiles.
/// </summary>
public sealed class ProfileService : IProfileService, IConfirmedProfileService
{
    /// <summary>
    /// Pattern for valid profile names.
    /// </summary>
    private static readonly Regex ProfileNamePattern = new(
        @"^[a-zA-Z0-9](?:[a-zA-Z0-9 _-]*[a-zA-Z0-9])?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly ProfileStore _store;
    private readonly ILogger<ProfileService> _logger;
    private readonly Func<ISecureCredentialStore> _credentialStoreFactory;
    private readonly EnvironmentConfigStore? _envConfigStore;
    private readonly Func<string?, Task> _clearTokenCache;

    /// <summary>
    /// Creates a new profile service.
    /// </summary>
    /// <param name="store">The profile store for reading/writing profiles.</param>
    /// <param name="logger">Logger instance.</param>
    /// <param name="credentialStoreFactory">
    /// Optional factory for creating credential stores. When null, creates
    /// <see cref="NativeCredentialStore"/> directly (production default).
    /// Pass a custom factory in tests to avoid requiring a configured GCM credential store.
    /// </param>
    /// <param name="envConfigStore">
    /// Optional environment config store for cleaning up orphaned environment configs on profile deletion.
    /// </param>
    /// <param name="clearTokenCache">Optional replacement for <see cref="TokenCacheManager.ClearAllCachesAsync"/> in tests.</param>
    public ProfileService(
        ProfileStore store,
        ILogger<ProfileService> logger,
        Func<ISecureCredentialStore>? credentialStoreFactory = null,
        EnvironmentConfigStore? envConfigStore = null,
        Func<string?, Task>? clearTokenCache = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _credentialStoreFactory = credentialStoreFactory ?? (() => new NativeCredentialStore());
        _envConfigStore = envConfigStore;
        _clearTokenCache = clearTokenCache ?? TokenCacheManager.ClearAllCachesAsync;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProfileSummary>> GetProfilesAsync(CancellationToken cancellationToken = default)
    {
        var collection = await _store.LoadAsync(cancellationToken);
        var activeIndex = collection.ActiveProfile?.Index;

        return collection.All
            .Select(p => ProfileSummary.FromAuthProfile(p, p.Index == activeIndex))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<ProfileSummary?> GetActiveProfileAsync(CancellationToken cancellationToken = default)
    {
        var collection = await _store.LoadAsync(cancellationToken);
        var active = collection.ActiveProfile;

        return active != null
            ? ProfileSummary.FromAuthProfile(active, isActive: true)
            : null;
    }

    /// <inheritdoc />
    public async Task<ProfileSummary> SetActiveProfileAsync(string nameOrIndex, CancellationToken cancellationToken = default)
    {
        var collection = await _store.LoadAsync(cancellationToken);
        var profile = collection.GetByNameOrIndex(nameOrIndex);

        if (profile == null)
        {
            throw new PpdsNotFoundException("Profile", nameOrIndex);
        }

        collection.SetActiveByIndex(profile.Index);
        await _store.SaveAsync(collection, cancellationToken);

        _logger.LogInformation("Set active profile to {ProfileIdentifier}", profile.DisplayIdentifier);

        return ProfileSummary.FromAuthProfile(profile, isActive: true);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteProfileAsync(string nameOrIndex, CancellationToken cancellationToken = default)
    {
        var collection = await _store.LoadAsync(cancellationToken);
        var profile = collection.GetByNameOrIndex(nameOrIndex);

        if (profile == null)
        {
            return false;
        }

        await DeleteAsync(collection, profile, cancellationToken);
        return true;
    }

    /// <inheritdoc />
    async Task IConfirmedProfileService.DeleteProfileAsync(ProfileSummary confirmed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(confirmed);

        var collection = await _store.LoadAsync(cancellationToken);
        await DeleteAsync(collection, GetConfirmed(collection, confirmed), cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ProfileSummary> UpdateProfileAsync(
        string nameOrIndex,
        string? newName = null,
        string? newEnvironment = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(newName) && string.IsNullOrWhiteSpace(newEnvironment))
        {
            throw new PpdsValidationException("update", "At least one update (name or environment) must be specified.");
        }

        var collection = await _store.LoadAsync(cancellationToken);
        var profile = collection.GetByNameOrIndex(nameOrIndex);

        if (profile == null)
        {
            throw new PpdsNotFoundException("Profile", nameOrIndex);
        }

        return await UpdateAsync(collection, profile, newName, newEnvironment, cancellationToken);
    }

    /// <inheritdoc />
    async Task<ProfileSummary> IConfirmedProfileService.RenameProfileAsync(
        ProfileSummary confirmed,
        string newName,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(confirmed);
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);

        var collection = await _store.LoadAsync(cancellationToken);
        return await UpdateAsync(
            collection, GetConfirmed(collection, confirmed), newName, newEnvironment: null, cancellationToken);
    }

    private async Task<ProfileSummary> UpdateAsync(
        ProfileCollection collection,
        AuthProfile profile,
        string? newName,
        string? newEnvironment,
        CancellationToken cancellationToken)
    {
        // Update name if specified
        if (!string.IsNullOrWhiteSpace(newName))
        {
            ValidateProfileName(newName);

            if (collection.IsNameInUse(newName, profile.Index))
            {
                throw new PpdsValidationException("name", $"Profile name '{newName}' is already in use.");
            }

            profile.Name = newName;
        }

        // Update environment if specified
        if (!string.IsNullOrWhiteSpace(newEnvironment))
        {
            var credentialStore = _credentialStoreFactory();
            using var credentialStoreDisposable = credentialStore as IDisposable;
            using var resolver = new EnvironmentResolutionService(profile, credentialStore: credentialStore);
            var result = await resolver.ResolveAsync(newEnvironment, cancellationToken);

            if (!result.Success)
            {
                throw ResolutionFailure(result);
            }

            profile.Environment = result.Environment;
        }

        await _store.SaveAsync(collection, cancellationToken);

        _logger.LogInformation("Updated profile {ProfileIdentifier}", profile.DisplayIdentifier);

        var isActive = collection.ActiveProfile?.Index == profile.Index;
        return ProfileSummary.FromAuthProfile(profile, isActive);
    }

    /// <inheritdoc />
    public async Task<ClearAllResult> ClearAllAsync(CancellationToken cancellationToken = default)
    {
        var hadProfiles = (await _store.LoadAsync(cancellationToken)).Count > 0;

        // The token cache next to the profiles, so that a test with its own folder leaves the user's tokens alone.
        var storeDirectory = Path.GetDirectoryName(_store.FilePath);
        var tokenCachePath = storeDirectory != null
            ? Path.Combine(storeDirectory, ProfilePaths.TokenCacheFileName)
            : null; // null = use global default
        var hadTokenCache = File.Exists(tokenCachePath ?? ProfilePaths.TokenCacheFile);

        _store.Delete();

        var tokenCacheError = await TryClearAsync(() => _clearTokenCache(tokenCachePath));
        var credentialStoreError = await TryClearAsync(async () =>
        {
            var credentialStore = _credentialStoreFactory();
            using var credentialStoreDisposable = credentialStore as IDisposable;
            await credentialStore.ClearAsync(cancellationToken);
        });

        if (tokenCacheError == null && credentialStoreError == null)
            _logger.LogInformation("Cleared all profiles and credentials");

        return new ClearAllResult(hadProfiles, hadTokenCache, tokenCacheError, credentialStoreError);
    }

    private static async Task<Exception?> TryClearAsync(Func<Task> clear)
    {
        try
        {
            await clear();
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex;
        }
    }

    /// <inheritdoc />
    public async Task SetEnvironmentAsync(
        string? nameOrIndex,
        string environmentUrl,
        string? displayName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentUrl);

        var collection = await _store.LoadAsync(cancellationToken);

        AuthProfile? profile;
        if (string.IsNullOrWhiteSpace(nameOrIndex))
        {
            profile = collection.ActiveProfile;
            if (profile == null)
            {
                throw new PpdsNotFoundException("Profile", "active profile");
            }
        }
        else
        {
            profile = collection.GetByNameOrIndex(nameOrIndex);
            if (profile == null)
            {
                throw new PpdsNotFoundException("Profile", nameOrIndex);
            }
        }

        profile.Environment = new EnvironmentInfo
        {
            Url = EnvironmentAddress.Accept(environmentUrl).TrimEnd('/'),
            DisplayName = displayName ?? ExtractEnvironmentName(environmentUrl)
        };

        await _store.SaveAsync(collection, cancellationToken);

        _logger.LogInformation("Set environment for profile {ProfileIdentifier} to {EnvironmentUrl}",
            profile.DisplayIdentifier, environmentUrl);
    }

    /// <inheritdoc />
    public async Task<ProfileSummary> CreateProfileAsync(
        ProfileCreateRequest request,
        Action<DeviceCodeInfo>? deviceCodeCallback = null,
        Func<Action<DeviceCodeInfo>?, PreAuthDialogResult>? beforeInteractiveAuth = null,
        CancellationToken cancellationToken = default)
    {
        // Validate request
        var authMethod = DetermineAuthMethod(request);
        ValidateCreateRequest(request, authMethod);
        var cloud = ParseCloud(request.Cloud);

        // Check if name is in use
        var collection = await _store.LoadAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(request.Name))
        {
            ValidateProfileName(request.Name);
            if (collection.IsNameInUse(request.Name))
            {
                throw new PpdsValidationException("name", $"Profile name '{request.Name}' is already in use.");
            }
        }

        // Check for environment variable bypass (PPDS_SPN_SECRET or PPDS_TEST_CLIENT_SECRET)
        var bypassCredentialStore = CredentialProviderFactory.ShouldBypassCredentialStore();

        NativeCredentialStore? credentialStore = null;
        string? storedCredentialKey = null;

        try
        {
            // Build profile
            var profile = new AuthProfile
            {
                Name = string.IsNullOrWhiteSpace(request.Name) ? null : request.Name,
                AuthMethod = authMethod,
                Cloud = cloud,
                TenantId = request.TenantId,
                ApplicationId = request.ApplicationId,
                CertificatePath = request.CertificatePath,
                CertificateThumbprint = request.CertificateThumbprint
            };

            // Store credentials if not bypassing
            if (!bypassCredentialStore)
            {
                credentialStore = new NativeCredentialStore(allowCleartextFallback: request.AcceptCleartextCaching);

                if (!string.IsNullOrWhiteSpace(request.ApplicationId))
                {
                    var storedCredential = new StoredCredential
                    {
                        ApplicationId = request.ApplicationId,
                        ClientSecret = request.ClientSecret,
                        CertificatePath = request.CertificatePath,
                        CertificatePassword = request.CertificatePassword
                    };
                    await credentialStore.StoreAsync(storedCredential, cancellationToken);
                    storedCredentialKey = request.ApplicationId;
                }
                else if (!string.IsNullOrWhiteSpace(request.Username) && !string.IsNullOrWhiteSpace(request.Password))
                {
                    var storedCredential = new StoredCredential
                    {
                        ApplicationId = request.Username,
                        Password = request.Password
                    };
                    await credentialStore.StoreAsync(storedCredential, cancellationToken);
                    storedCredentialKey = request.Username;
                }
            }

            // Determine target URL for authentication
            var isServicePrincipal = authMethod is AuthMethod.ClientSecret or AuthMethod.CertificateFile
                or AuthMethod.CertificateStore or AuthMethod.GitHubFederated or AuthMethod.AzureDevOpsFederated;

            string targetUrl;
            if (isServicePrincipal)
            {
                if (string.IsNullOrWhiteSpace(request.Environment))
                {
                    await CleanupStoredCredentialAsync(credentialStore, storedCredentialKey, cancellationToken);
                    throw new PpdsValidationException("environment", $"--environment is required for {authMethod} authentication.");
                }

                if (!request.Environment.Contains("://"))
                {
                    await CleanupStoredCredentialAsync(credentialStore, storedCredentialKey, cancellationToken);
                    throw new PpdsValidationException("environment",
                        "Service principals require a full environment URL (e.g., https://org.crm.dynamics.com).");
                }

                targetUrl = EnvironmentAddress.Accept(request.Environment);
            }
            else
            {
                targetUrl = "https://globaldisco.crm.dynamics.com";
            }

            // Create credential provider
            using ICredentialProvider provider = CreateCredentialProvider(request, authMethod, cloud, deviceCodeCallback, beforeInteractiveAuth);

            try
            {
                // Authenticate
                using var client = await provider.CreateServiceClientAsync(targetUrl, cancellationToken, forceInteractive: true);

                // Populate profile from auth result
                profile.Username = provider.Identity;
                profile.ObjectId = provider.ObjectId;
                profile.HomeAccountId = provider.HomeAccountId;

                if (string.IsNullOrEmpty(profile.TenantId) && !string.IsNullOrEmpty(provider.TenantId))
                {
                    profile.TenantId = provider.TenantId;
                }

                if (!string.IsNullOrEmpty(profile.TenantId))
                {
                    profile.Authority = CloudEndpoints.GetAuthorityUrl(profile.Cloud, profile.TenantId);
                }

                var claims = JwtClaimsParser.Parse(provider.IdTokenClaims, provider.AccessToken);
                if (claims != null)
                {
                    profile.Puid = claims.Puid;
                }

                // Resolve environment if specified
                if (!string.IsNullOrWhiteSpace(request.Environment))
                {
                    await ResolveEnvironmentAsync(profile, request.Environment, isServicePrincipal, provider, client, cloud, authMethod, cancellationToken);
                }
            }
            catch (AuthenticationException ex)
            {
                await CleanupStoredCredentialAsync(credentialStore, storedCredentialKey, cancellationToken);
                throw new PpdsAuthException(ex.ErrorCode ?? ErrorCodes.Auth.InvalidCredentials, $"Authentication failed: {ex.Message}", ex);
            }

            // Add to collection and set as active
            collection.Add(profile, setAsActive: true);
            await _store.SaveAsync(collection, cancellationToken);

            _logger.LogInformation("Created and activated profile {ProfileIdentifier}", profile.DisplayIdentifier);

            return ProfileSummary.FromAuthProfile(profile, isActive: true);
        }
        finally
        {
            credentialStore?.Dispose();
        }
    }

    #region Private Helpers

    /// <summary>
    /// The profile in <paramref name="collection"/> that <paramref name="confirmed"/> was made from. Refuses when it is
    /// gone or differs in index, name, creation time or any sign-in identity field. Change and save the same collection
    /// afterwards, because the store then refuses a profile replaced between this check and the save.
    /// </summary>
    private static AuthProfile GetConfirmed(ProfileCollection collection, ProfileSummary confirmed)
    {
        var profile = collection.GetByIndex(confirmed.Index);
        if (profile == null
            || confirmed.ProfileFingerprint == null
            || !string.Equals(ProfileSummary.Fingerprint(profile), confirmed.ProfileFingerprint, StringComparison.Ordinal))
        {
            throw new PpdsException(
                ErrorCodes.Profile.ChangedElsewhere,
                $"Profile {confirmed.DisplayIdentifier} changed after it was shown, so nothing was changed. " +
                "Check the profile list and try again.");
        }

        return profile;
    }

    /// <summary>
    /// Removes <paramref name="profile"/> from the collection it was read in, saves, and then cleans up what only it used.
    /// A refused save throws before any secret or environment configuration is touched.
    /// </summary>
    private async Task DeleteAsync(ProfileCollection collection, AuthProfile profile, CancellationToken cancellationToken)
    {
        collection.RemoveByIndex(profile.Index);
        await _store.SaveAsync(collection, cancellationToken);

        _logger.LogInformation("Deleted profile {ProfileIdentifier}", profile.DisplayIdentifier);

        await CleanUpDeletedProfileAsync(profile, cancellationToken);
    }

    /// <summary>
    /// Removes the stored secret and the environment configuration of a deleted profile unless a profile in the file as
    /// saved still uses them. Call only after the save that removed the profile succeeded. The caller's own collection
    /// does not decide this, because it lacks what another process saved meanwhile. When the saved file cannot be read,
    /// nothing shows what is still in use, so both are kept and a warning is logged.
    /// </summary>
    internal async Task CleanUpDeletedProfileAsync(AuthProfile deleted, CancellationToken cancellationToken)
    {
        ProfileCollection saved;
        try
        {
            saved = await _store.LoadAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is ProfileStoreException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(
                ex,
                "Profile {ProfileIdentifier} was deleted, but the saved profiles could not be read. Its stored secret and environment config were kept",
                deleted.DisplayIdentifier);
            return;
        }

        var credentialStore = _credentialStoreFactory();
        using (credentialStore as IDisposable)
        {
            await RemoveUnsharedCredentialAsync(saved.All, deleted, credentialStore, cancellationToken);
        }

        // Clean up orphaned environment configs (if no saved profile references the URL)
        var deletedEnvUrl = deleted.Environment?.Url;
        if (_envConfigStore != null && !string.IsNullOrEmpty(deletedEnvUrl))
        {
            var isUrlStillReferenced = saved.All.Any(p =>
                string.Equals(p.Environment?.Url?.TrimEnd('/'), deletedEnvUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));

            // A saved type or protection that protects the environment is the user's choice about the environment, not
            // about this profile. Removing it lowers the protection, and nobody was asked about that here.
            if (!isUrlStillReferenced && WriteProtectionResolver.FindLowering(
                    await _envConfigStore.GetConfigAsync(deletedEnvUrl, cancellationToken), after: null) is not null)
            {
                _logger.LogInformation("Kept the environment config for {Url}: it protects the environment", deletedEnvUrl);
            }
            else if (!isUrlStillReferenced)
            {
                await _envConfigStore.RemoveConfigAsync(deletedEnvUrl, cancellationToken);
                _logger.LogInformation("Cleaned up orphaned environment config for {Url}", deletedEnvUrl);
            }
        }
    }

    private static void ValidateProfileName(string name)
    {
        if (name.Length > 30)
        {
            throw new PpdsValidationException("name", "Profile name cannot exceed 30 characters.");
        }

        if (!ProfileNamePattern.IsMatch(name))
        {
            throw new PpdsValidationException("name",
                "Profile name must start with a letter or number and contain only letters, numbers, spaces, hyphens, or underscores.");
        }
    }

    internal static AuthMethod DetermineAuthMethod(ProfileCreateRequest request)
    {
        if (request.AuthMethod.HasValue)
            return request.AuthMethod.Value;

        if (request.UseGitHubFederated)
            return AuthMethod.GitHubFederated;

        if (request.UseAzureDevOpsFederated)
            return AuthMethod.AzureDevOpsFederated;

        if (request.UseManagedIdentity)
            return AuthMethod.ManagedIdentity;

        if (!string.IsNullOrWhiteSpace(request.CertificateThumbprint))
            return AuthMethod.CertificateStore;

        if (!string.IsNullOrWhiteSpace(request.CertificatePath))
            return AuthMethod.CertificateFile;

        if (!string.IsNullOrWhiteSpace(request.ClientSecret))
            return AuthMethod.ClientSecret;

        if (!string.IsNullOrWhiteSpace(request.Username) && !string.IsNullOrWhiteSpace(request.Password))
            return AuthMethod.UsernamePassword;

        if (request.UseDeviceCode)
            return AuthMethod.DeviceCode;

        return InteractiveBrowserCredentialProvider.IsAvailable()
            ? AuthMethod.InteractiveBrowser
            : AuthMethod.DeviceCode;
    }

    /// <summary>The cloud with this name. A number or an unknown name is refused: the public cloud could be the wrong one (#1947).</summary>
    private static CloudEnvironment ParseCloud(string cloud)
        => Enum.GetNames<CloudEnvironment>().Contains(cloud, StringComparer.OrdinalIgnoreCase)
            ? Enum.Parse<CloudEnvironment>(cloud, ignoreCase: true)
            : throw new PpdsValidationException("cloud",
                $"Unknown cloud '{cloud}'. Valid values: {string.Join(", ", Enum.GetNames<CloudEnvironment>())}.");

    private static void ValidateCreateRequest(ProfileCreateRequest request, AuthMethod authMethod)
    {
        var errors = new List<ValidationError>();

        switch (authMethod)
        {
            case AuthMethod.ClientSecret:
                if (string.IsNullOrWhiteSpace(request.ApplicationId))
                    errors.Add(new ValidationError("applicationId", "Application ID is required for client secret authentication."));
                if (string.IsNullOrWhiteSpace(request.ClientSecret))
                    errors.Add(new ValidationError("clientSecret", "Client secret is required."));
                if (string.IsNullOrWhiteSpace(request.TenantId))
                    errors.Add(new ValidationError("tenantId", "Tenant ID is required for client secret authentication."));
                break;

            case AuthMethod.CertificateFile:
                if (string.IsNullOrWhiteSpace(request.ApplicationId))
                    errors.Add(new ValidationError("applicationId", "Application ID is required for certificate authentication."));
                if (string.IsNullOrWhiteSpace(request.CertificatePath))
                    errors.Add(new ValidationError("certificatePath", "Certificate path is required."));
                if (string.IsNullOrWhiteSpace(request.TenantId))
                    errors.Add(new ValidationError("tenantId", "Tenant ID is required for certificate authentication."));
                if (!string.IsNullOrWhiteSpace(request.CertificatePath) && !File.Exists(request.CertificatePath))
                    errors.Add(new ValidationError("certificatePath", $"Certificate file not found: {request.CertificatePath}"));
                break;

            case AuthMethod.CertificateStore:
                if (string.IsNullOrWhiteSpace(request.ApplicationId))
                    errors.Add(new ValidationError("applicationId", "Application ID is required for certificate authentication."));
                if (string.IsNullOrWhiteSpace(request.CertificateThumbprint))
                    errors.Add(new ValidationError("certificateThumbprint", "Certificate thumbprint is required."));
                if (string.IsNullOrWhiteSpace(request.TenantId))
                    errors.Add(new ValidationError("tenantId", "Tenant ID is required for certificate authentication."));
                if (!System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
                    errors.Add(new ValidationError("certificateThumbprint", "Certificate store authentication is only supported on Windows."));
                break;

            case AuthMethod.UsernamePassword:
                if (string.IsNullOrWhiteSpace(request.Username))
                    errors.Add(new ValidationError("username", "Username is required for username/password authentication."));
                if (string.IsNullOrWhiteSpace(request.Password))
                    errors.Add(new ValidationError("password", "Password is required for username/password authentication."));
                break;

            case AuthMethod.GitHubFederated:
            case AuthMethod.AzureDevOpsFederated:
                if (string.IsNullOrWhiteSpace(request.ApplicationId))
                    errors.Add(new ValidationError("applicationId", $"Application ID is required for {authMethod} authentication."));
                if (string.IsNullOrWhiteSpace(request.TenantId))
                    errors.Add(new ValidationError("tenantId", $"Tenant ID is required for {authMethod} authentication."));
                break;
        }

        if (errors.Count > 0)
        {
            throw new PpdsValidationException(errors);
        }
    }

    private static ICredentialProvider CreateCredentialProvider(
        ProfileCreateRequest request,
        AuthMethod authMethod,
        CloudEnvironment cloud,
        Action<DeviceCodeInfo>? deviceCodeCallback,
        Func<Action<DeviceCodeInfo>?, PreAuthDialogResult>? beforeInteractiveAuth)
    {
        return authMethod switch
        {
            AuthMethod.InteractiveBrowser => new InteractiveBrowserCredentialProvider(
                cloud, request.TenantId, deviceCodeCallback: deviceCodeCallback, beforeInteractiveAuth: beforeInteractiveAuth),
            AuthMethod.DeviceCode => new DeviceCodeCredentialProvider(cloud, request.TenantId, deviceCodeCallback: deviceCodeCallback),
            AuthMethod.ClientSecret => new ClientSecretCredentialProvider(
                request.ApplicationId!, request.ClientSecret!, request.TenantId!, cloud),
            AuthMethod.CertificateFile => new CertificateFileCredentialProvider(
                request.ApplicationId!, request.CertificatePath!, request.CertificatePassword, request.TenantId!, cloud),
            AuthMethod.CertificateStore => new CertificateStoreCredentialProvider(
                request.ApplicationId!, request.CertificateThumbprint!, request.TenantId!, cloud: cloud),
            AuthMethod.ManagedIdentity => new ManagedIdentityCredentialProvider(request.ApplicationId),
            AuthMethod.GitHubFederated => new GitHubFederatedCredentialProvider(
                request.ApplicationId!, request.TenantId!, cloud),
            AuthMethod.AzureDevOpsFederated => new AzureDevOpsFederatedCredentialProvider(
                request.ApplicationId!, request.TenantId!, cloud),
            AuthMethod.UsernamePassword => new UsernamePasswordCredentialProvider(
                request.Username!, request.Password!, cloud, request.TenantId),
            _ => throw new PpdsException(ErrorCodes.Operation.NotSupported, $"Auth method {authMethod} is not supported for profile creation.")
        };
    }

    private static async Task ResolveEnvironmentAsync(
        AuthProfile profile,
        string environment,
        bool isServicePrincipal,
        ICredentialProvider provider,
        Microsoft.PowerPlatform.Dataverse.Client.ServiceClient client,
        CloudEnvironment cloud,
        AuthMethod authMethod,
        CancellationToken cancellationToken)
    {
        if (isServicePrincipal)
        {
            // For SPNs, get org info from authenticated client
            profile.Environment = new EnvironmentInfo
            {
                Url = environment.TrimEnd('/'),
                DisplayName = client.ConnectedOrgFriendlyName ?? ExtractEnvironmentName(environment),
                UniqueName = client.ConnectedOrgUniqueName,
                OrganizationId = client.ConnectedOrgId.ToString(),
                EnvironmentId = client.EnvironmentId
            };
        }
        else
        {
            // For interactive auth, use global discovery
            using var gds = new GlobalDiscoveryService(cloud, profile.TenantId, profile.HomeAccountId, authMethod);
            var environments = await gds.DiscoverEnvironmentsAsync(cancellationToken);

            var resolved = ResolveDiscovered(environments, environment);

            // Validate access
            using var validationClient = await provider.CreateServiceClientAsync(
                resolved.ApiUrl, cancellationToken, forceInteractive: false);
            await validationClient.ExecuteAsync(new WhoAmIRequest(), cancellationToken);

            profile.Environment = new EnvironmentInfo
            {
                Url = resolved.ApiUrl,
                DisplayName = resolved.FriendlyName,
                UniqueName = resolved.UniqueName,
                EnvironmentId = resolved.EnvironmentId,
                OrganizationId = resolved.Id.ToString(),
                Type = resolved.EnvironmentType,
                Region = resolved.Region
            };
        }
    }

    /// <summary>
    /// The error for a failed environment resolution: <c>Connection.AmbiguousEnvironment</c> when the identifier names
    /// more than one environment exactly (#1834), the code of a refused sign-in or lookup when the resolution has one,
    /// otherwise <c>Connection.EnvironmentNotFound</c>.
    /// </summary>
    internal static PpdsException ResolutionFailure(EnvironmentResolutionResult result)
        => new(
            result.ErrorCode switch
            {
                PPDS.Auth.AuthErrorCodes.EnvironmentAmbiguous => ErrorCodes.Connection.AmbiguousEnvironment,
                null or PPDS.Auth.AuthErrorCodes.EnvironmentNotFound => ErrorCodes.Connection.EnvironmentNotFound,
                var code => code,
            },
            result.ErrorMessage ?? "Environment not found.");

    /// <summary>
    /// Picks the environment profile creation names from the discovered list by exact match only, refusing with
    /// <c>Connection.EnvironmentNotFound</c> (near matches listed) or <c>Connection.AmbiguousEnvironment</c> (#1834).
    /// </summary>
    internal static DiscoveredEnvironment ResolveDiscovered(
        IReadOnlyList<DiscoveredEnvironment> environments, string environment)
    {
        DiscoveredEnvironment? resolved;
        try
        {
            resolved = EnvironmentResolver.Resolve(environments, environment);
        }
        catch (AmbiguousMatchException ex)
        {
            throw new PpdsException(ErrorCodes.Connection.AmbiguousEnvironment, ex.Message, ex);
        }

        return resolved ?? throw new PpdsException(
            ErrorCodes.Connection.EnvironmentNotFound,
            EnvironmentResolver.DescribeNoMatch(environments, environment));
    }

    private static string ExtractEnvironmentName(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return url;

        var parts = uri.Host.Split('.');
        return parts.Length > 0 ? parts[0] : url;
    }

    private static async Task CleanupStoredCredentialAsync(
        NativeCredentialStore? credentialStore,
        string? key,
        CancellationToken cancellationToken)
    {
        if (key != null && credentialStore != null)
        {
            await credentialStore.RemoveAsync(key, cancellationToken);
        }
    }

    /// <summary>
    /// Removes a deleted profile's stored secret unless one of <paramref name="remaining"/> uses the same credential key.
    /// Call only after the save that removed the profile succeeded, with the profiles as saved: a refused save then
    /// never leaves a profile without its secret, and a profile another process created meanwhile with the same key
    /// keeps it.
    /// </summary>
    internal static async Task RemoveUnsharedCredentialAsync(
        IEnumerable<AuthProfile> remaining,
        AuthProfile profile,
        ISecureCredentialStore credentialStore,
        CancellationToken cancellationToken)
    {
        string? credentialKey = null;

        if (!string.IsNullOrWhiteSpace(profile.ApplicationId))
        {
            credentialKey = profile.ApplicationId;
        }
        else if (profile.AuthMethod == AuthMethod.UsernamePassword && !string.IsNullOrWhiteSpace(profile.Username))
        {
            credentialKey = profile.Username;
        }

        if (credentialKey == null) return;

        // Check if any profile still in the file shares this credential
        var isShared = remaining
            .Any(p =>
            {
                if (!string.IsNullOrWhiteSpace(p.ApplicationId))
                    return string.Equals(credentialKey, p.ApplicationId, StringComparison.OrdinalIgnoreCase);
                if (p.AuthMethod == AuthMethod.UsernamePassword && !string.IsNullOrWhiteSpace(p.Username))
                    return string.Equals(credentialKey, p.Username, StringComparison.OrdinalIgnoreCase);
                return false;
            });

        if (!isShared)
        {
            await credentialStore.RemoveAsync(credentialKey, cancellationToken);
        }
    }

    #endregion
}
