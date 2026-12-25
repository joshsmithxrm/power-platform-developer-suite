using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using PPDS.Auth;
using PPDS.Auth.Credentials;
using PPDS.Auth.Pooling;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services;
using PPDS.Cli.Services.Environment;
using PPDS.Dataverse.Configuration;
using PPDS.Dataverse.DependencyInjection;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Resilience;
using PPDS.Migration.DependencyInjection;
using PPDS.Migration.Progress;

namespace PPDS.Cli.Infrastructure;

/// <summary>
/// Information about the resolved connection used by commands to display connection headers.
/// </summary>
public sealed class ResolvedConnectionInfo
{
    /// <summary>
    /// Gets the authenticated profile.
    /// </summary>
    public required AuthProfile Profile { get; init; }

    /// <summary>The client secret of the sign-in variables, which no credential store holds.</summary>
    internal string? ClientSecret { get; init; }

    // Older callers, including daemon providers, supply only Profile.
    internal IReadOnlyList<AuthProfile> PoolProfiles { get; init; } = [];

    internal IEnvironmentConfirmationContext CreateConfirmationContext()
    {
        var context = EnvironmentConfirmationContext.FromProfile(Profile, EnvironmentUrl);
        if (PoolProfiles.Count <= 1)
            return context;

        var members = PoolProfiles.Select(p =>
            EnvironmentConfirmationContext.FromProfile(p, EnvironmentUrl, context.SessionId).ProfileIdentity);
        return context with { ProfileIdentity = System.Text.Json.JsonSerializer.Serialize(members) };
    }

    /// <summary>
    /// Gets the resolved environment URL.
    /// </summary>
    public required string EnvironmentUrl { get; init; }

    /// <summary>
    /// Gets the environment display name if available.
    /// </summary>
    public string? EnvironmentDisplayName { get; init; }

    /// <summary>
    /// Gets the Power Platform environment ID if available, never blank.
    /// Required for Power Apps Admin API operations.
    /// </summary>
    public string? EnvironmentId
    {
        get => _environmentId;
        init => _environmentId = string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private readonly string? _environmentId;

    /// <summary>Why a Maker portal link cannot be given when <see cref="EnvironmentId"/> is not known.</summary>
    internal const string EnvironmentIdNotKnown =
        "Environment ID is not available, so there is no Maker link. Re-select the environment with 'ppds env select' to populate the environment ID.";

    /// <summary>The environment ID, for a command that cannot do its work without it.</summary>
    /// <exception cref="PpdsException">The environment ID is not known.</exception>
    internal string RequireEnvironmentId() => EnvironmentId
        ?? throw new PpdsException(ErrorCodes.Validation.RequiredField, EnvironmentIdNotKnown);
}

/// <summary>
/// Factory for creating service providers from authentication profiles.
/// </summary>
public static class ProfileServiceFactory
{
    /// <summary>
    /// Creates a lightweight service provider with auth and CLI application services (no Dataverse connection).
    /// Use for commands that need ProfileStore, EnvironmentConfigStore, or NativeCredentialStore
    /// but don't connect to a Dataverse environment.
    /// </summary>
    public static ServiceProvider CreateLocalProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCliApplicationServices();
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Creates a service provider using a single profile.
    /// </summary>
    /// <param name="profileName">Profile name (null for active profile).</param>
    /// <param name="environmentOverride">Environment override - accepts URL, friendly name, unique name, or ID.</param>
    /// <param name="verbose">Enable verbose logging.</param>
    /// <param name="debug">Enable debug logging.</param>
    /// <param name="deviceCodeCallback">Callback for device code display.</param>
    /// <param name="beforeInteractiveAuth">Callback invoked before browser opens for interactive auth.
    /// Returns the user's choice (OpenBrowser, UseDeviceCode, or Cancel).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A configured service provider.</returns>
    public static Task<ServiceProvider> CreateFromProfileAsync(
        string? profileName,
        string? environmentOverride,
        bool verbose = false,
        bool debug = false,
        Action<DeviceCodeInfo>? deviceCodeCallback = null,
        Func<Action<DeviceCodeInfo>?, PreAuthDialogResult>? beforeInteractiveAuth = null,
        CancellationToken cancellationToken = default)
        => CreateBoundProviderAsync(
            profileName, allowList: false,
            environmentOverride, verbose, debug, deviceCodeCallback, beforeInteractiveAuth, cancellationToken);

    /// <summary>
    /// Resolves an environment identifier to a URL, display name, and environment ID.
    /// </summary>
    private static async Task<(string Url, string? DisplayName, string? EnvironmentId)> ResolveEnvironmentAsync(
        AuthProfile profile,
        string? environmentOverride,
        CancellationToken cancellationToken)
    {
        // No override - use profile's saved environment
        if (environmentOverride is null)
        {
            if (string.IsNullOrWhiteSpace(profile.Environment?.Url))
            {
                throw new ProfileBindingException(
                    $"Profile '{profile.DisplayIdentifier}' has no environment selected.\n\n" +
                    "To fix this, either:\n" +
                    "  1. Select an environment: ppds env select <name>\n" +
                    "  2. Specify on command: --environment <url>");
            }
            EnvironmentAddress.AnnounceSaved(profile.Environment, profile.DisplayIdentifier);
            return (profile.Environment.Url, profile.Environment.DisplayName, profile.Environment.EnvironmentId);
        }

        environmentOverride = EnvironmentResolverHelper.HostToUrl(profile, environmentOverride);

        // Check if it's already a URL
        if (Uri.TryCreate(environmentOverride, UriKind.Absolute, out var uri) &&
            (uri.Scheme == "https" || uri.Scheme == "http"))
        {
            // A URL carries no environment ID, but the profile has the ID of its own saved environment.
            var saved = profile.Environment;
            var isSaved = !string.IsNullOrWhiteSpace(saved?.Url)
                && EnvironmentConfirmationService.NormalizeOrganizationUrl(saved.Url) is { } savedUrl
                && savedUrl == EnvironmentConfirmationService.NormalizeOrganizationUrl(environmentOverride);
            return (EnvironmentAddress.Accept(environmentOverride).TrimEnd('/'), uri.Host, isSaved ? saved!.EnvironmentId : null);
        }

        // Resolve name/ID to URL using GlobalDiscoveryService
        var resolved = await EnvironmentResolverHelper.ResolveAsync(
            profile, environmentOverride, cancellationToken).ConfigureAwait(false);

        return (resolved.Url, resolved.DisplayName, resolved.EnvironmentId);
    }

    /// <summary>
    /// Creates a service provider using multiple profiles for pooling.
    /// </summary>
    /// <param name="profileNames">Comma-separated profile names.</param>
    /// <param name="environmentOverride">Environment override - accepts URL, friendly name, unique name, or ID.</param>
    /// <param name="verbose">Enable verbose logging.</param>
    /// <param name="debug">Enable debug logging.</param>
    /// <param name="deviceCodeCallback">Callback for device code display.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A configured service provider.</returns>
    public static Task<ServiceProvider> CreateFromProfilesAsync(
        string? profileNames,
        string? environmentOverride,
        bool verbose = false,
        bool debug = false,
        Action<DeviceCodeInfo>? deviceCodeCallback = null,
        CancellationToken cancellationToken = default)
        => CreateBoundProviderAsync(
            profileNames, allowList: true, environmentOverride, verbose, debug,
            deviceCodeCallback, beforeInteractiveAuth: null, cancellationToken);

    private static string NormalizeBindingUrl(string url)
    {
        try
        {
            return EnvironmentConfirmationService.NormalizeUrl(url);
        }
        catch (PpdsException ex) when (ex.ErrorCode == EnvironmentConfirmationErrorCodes.InvalidUrl)
        {
            throw new ProfileBindingException(ErrorCodes.Validation.InvalidArguments, ex.UserMessage, ex);
        }
    }

    /// <summary>
    /// Returns the profile a single-profile command names with --profile, or the active profile (null if there is none)
    /// when the option is not given.
    /// </summary>
    internal static AuthProfile? SelectProfileOrActive(
        ProfileCollection collection, string? selector, string profileOption = "--profile")
    {
        var names = ParseSelectors(selector, allowList: false, profileOption);
        return names.Length == 0 ? collection.ActiveProfile : SelectProfile(collection, names[0], profileOption);
    }

    private static AuthProfile SelectProfile(ProfileCollection collection, string name, string profileOption)
    {
        var byName = collection.GetByName(name);
        var profile = collection.GetByNameOrIndex(name) ?? byName;
        // "[N] name": the lookup finds nothing when profile N exists under another name.
        var bracketEnd = name.StartsWith('[') ? name.IndexOf(']') : -1;
        if (byName is null && bracketEnd > 0 && bracketEnd < name.Length - 1 &&
            (profile ?? collection.GetByNameOrIndex(name[..(bracketEnd + 1)])) is { } indexed &&
            !string.Equals(name, indexed.DisplayIdentifier, StringComparison.OrdinalIgnoreCase))
            throw new ProfileBindingException($"{profileOption} index and display name do not match.");
        if (profile is null)
            throw new ProfileBindingException(ErrorCodes.Auth.ProfileNotFound, $"Profile '{name}' not found.");
        if (byName != null && byName.Index != profile.Index)
            throw new ProfileBindingException($"Ambiguous {profileOption} selector '{name}'. Use a bracketed index.");
        return profile;
    }

    private static string[] ParseSelectors(string? value, bool allowList, string profileOption)
    {
        if (value is null)
            return [];

        if (!allowList && value.Contains(','))
            throw new ProfileBindingException($"{profileOption} requires a single selector on this command.");

        var names = allowList ? value.Split(',', StringSplitOptions.TrimEntries) : new[] { value.Trim() };
        if (Array.Exists(names, string.IsNullOrWhiteSpace))
            throw new ProfileBindingException($"{profileOption} contains an empty selector.");
        return names;
    }

    internal static async Task<ServiceProvider> CreateBoundProviderAsync(
        string? selectors, bool allowList, string? environmentOverride, bool verbose, bool debug,
        Action<DeviceCodeInfo>? deviceCodeCallback,
        Func<Action<DeviceCodeInfo>?, PreAuthDialogResult>? beforeInteractiveAuth,
        CancellationToken cancellationToken, string profileOption = "--profile", string environmentOption = "--environment")
    {
        var names = ParseSelectors(selectors, allowList, profileOption);
        cancellationToken.ThrowIfCancellationRequested();
        (AuthProfile Profile, string ClientSecret)? ambient;
        try
        {
            ambient = EnvironmentVariableAuth.TryCreateProfile();
        }
        catch (AuthenticationException ex) when (ex.ErrorCode != null)
        {
            throw new ProfileBindingException(ex.ErrorCode, ex.Message, ex);
        }

        var profiles = new List<AuthProfile>();
        if (names.Length == 0 && ambient is { } unattended)
        {
            profiles.Add(unattended.Profile);
        }
        else
        {
            using var store = new ProfileStore();
            var collection = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
            foreach (var name in names)
                profiles.Add(SelectProfile(collection, name, profileOption));

            if (profiles.Count == 0)
                profiles.Add(collection.ActiveProfile ?? throw new ProfileBindingException(ErrorCodes.Auth.NoActiveProfile,
                    "No active profile. Use 'ppds auth create' to create a profile, or 'ppds auth select' to select one."));
        }

        foreach (var profile in profiles)
        {
            try
            {
                profile.Validate();
            }
            catch (InvalidOperationException ex)
            {
                throw new ProfileBindingException(ErrorCodes.Validation.InvalidArguments,
                    $"Profile '{profile.DisplayIdentifier}' is invalid. {ex.Message}", ex);
            }
            if (ambient is not { } auth)
                continue;

            string? conflictingVariable = null;
            if (profile.AuthMethod != AuthMethod.ClientSecret)
                conflictingVariable = EnvironmentVariableAuth.ClientSecretVar;
            else if (profile.Cloud != auth.Profile.Cloud)
                conflictingVariable = EnvironmentVariableAuth.CloudVar;
            else if (!string.Equals(profile.TenantId, auth.Profile.TenantId, StringComparison.OrdinalIgnoreCase))
                conflictingVariable = EnvironmentVariableAuth.TenantIdVar;
            else if (!string.Equals(profile.ApplicationId, auth.Profile.ApplicationId, StringComparison.OrdinalIgnoreCase))
                conflictingVariable = EnvironmentVariableAuth.ClientIdVar;

            if (conflictingVariable != null)
                throw new ProfileBindingException(
                    $"{profileOption} '{profile.DisplayIdentifier}' conflicts with {conflictingVariable}.");
        }

        var unattendedUrl = ambient is { } configured ? NormalizeBindingUrl(configured.Profile.Environment!.Url) : null;
        // Blank is not the same as absent: falling back to the saved environment would act on one nobody named (#2062).
        if (environmentOverride is not null && string.IsNullOrWhiteSpace(environmentOverride))
            throw new ProfileBindingException(ErrorCodes.Validation.InvalidArguments,
                $"{environmentOption} was given without a value. Name the environment, or leave the option out to use the saved one.");
        bool explicitTarget = environmentOverride is not null;
        if (unattendedUrl != null && explicitTarget &&
            (!Uri.TryCreate(environmentOverride, UriKind.Absolute, out var explicitUri) ||
             (explicitUri.Scheme != Uri.UriSchemeHttps && explicitUri.Scheme != Uri.UriSchemeHttp)))
            throw new ProfileBindingException(
                $"{environmentOption} '{environmentOverride}' cannot be verified before discovery. " +
                $"Pass the full URL from PPDS_ENVIRONMENT_URL ('{unattendedUrl}'), or clear the unattended sign-in variables.");

        var (url, displayName, id) = await ResolveEnvironmentAsync(
            profiles[0], environmentOverride, cancellationToken).ConfigureAwait(false);
        url = NormalizeBindingUrl(url);
        if (unattendedUrl != null && unattendedUrl != url)
        {
            var selectedBy = explicitTarget ? environmentOption : $"the saved environment of {profileOption} '{profiles[0].DisplayIdentifier}'";
            throw new ProfileBindingException(
                $"PPDS_ENVIRONMENT_URL '{unattendedUrl}' conflicts with {selectedBy} '{url}'.");
        }

        foreach (var profile in profiles.Skip(1))
        {
            if (!explicitTarget && (string.IsNullOrWhiteSpace(profile.Environment?.Url) ||
                NormalizeBindingUrl(profile.Environment.Url) != url))
                throw new ProfileBindingException(
                    $"The saved environment of '{profile.DisplayIdentifier}' ({profile.Environment?.Url ?? "none"}) differs from " +
                    $"'{profiles[0].DisplayIdentifier}' ({url}). Use {environmentOption} to specify a common target.");
        }

        if (profiles.Count > 1 && profiles.Select(p => p.IdentityDisplay)
            .Distinct(StringComparer.OrdinalIgnoreCase).Count() != profiles.Count)
            throw new ProfileBindingException($"The {profileOption} pool contains indistinguishable connection source names.");

        var credentialStore = new NativeCredentialStore();
        var info = new ResolvedConnectionInfo
        {
            Profile = profiles[0],
            ClientSecret = ambient?.ClientSecret,
            PoolProfiles = profiles.AsReadOnly(),
            EnvironmentUrl = url,
            EnvironmentDisplayName = string.IsNullOrWhiteSpace(displayName) ? url : displayName,
            EnvironmentId = id
        };
        var sources = profiles.Select(p => new ProfileConnectionSourceAdapter(new ProfileConnectionSource(
            p, url, 52, deviceCodeCallback, beforeInteractiveAuth, info.EnvironmentDisplayName, credentialStore,
            ambient?.ClientSecret, profiles.Count == 1 && (names.Length > 0 || !ambient.HasValue) ? OnProfileUpdated : null))).ToArray();
        return CreateProviderFromSources(sources, info, credentialStore, verbose, debug);

        // Callback to persist HomeAccountId and LastUsedAt after authentication
        // This enables token cache reuse across sessions and tracks usage
        static void OnProfileUpdated(AuthProfile p)
        {
            // Fire-and-forget with error swallowing - don't fail connection if persist fails
            _ = Task.Run(async () =>
            {
                try
                {
                    // Only the profile this command loaded: if another process deleted it or gave its index to another
                    // profile meanwhile, the store refuses and nothing is written (#1828).
                    using var store = new ProfileStore();
                    await store.UpdateProfileAsync(p, profile =>
                    {
                        profile.HomeAccountId = p.HomeAccountId;
                        profile.LastUsedAt = DateTimeOffset.UtcNow;
                    }).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Swallow - profile update is best-effort
                    // Log for diagnostics but don't fail the connection
                    System.Diagnostics.Debug.WriteLine($"Profile update failed: {ex.Message}");
                }
            });
        }

    }

    /// <summary>
    /// Creates service providers for source and target environments (for copy command).
    /// </summary>
    /// <param name="profileName">Profile name (null for active profile).</param>
    /// <param name="sourceProfile">Source-specific profile override.</param>
    /// <param name="targetProfile">Target-specific profile override.</param>
    /// <param name="sourceEnv">Source environment.</param>
    /// <param name="targetEnv">Target environment.</param>
    /// <param name="verbose">Enable verbose logging.</param>
    /// <param name="debug">Enable debug logging.</param>
    /// <param name="deviceCodeCallback">Callback for device code display.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Tuple of (source provider, target provider).</returns>
    public static async Task<(ServiceProvider Source, ServiceProvider Target)> CreateForCopyAsync(
        string? profileName,
        string? sourceProfile,
        string? targetProfile,
        string sourceEnv,
        string targetEnv,
        bool verbose = false,
        bool debug = false,
        Action<DeviceCodeInfo>? deviceCodeCallback = null,
        CancellationToken cancellationToken = default)
    {
        var sourceProfileName = sourceProfile ?? profileName;
        var targetProfileName = targetProfile ?? profileName;

        var sourceProvider = await CreateBoundProviderAsync(
            sourceProfileName, allowList: false, sourceEnv, verbose, debug, deviceCodeCallback,
            beforeInteractiveAuth: null, cancellationToken, sourceProfile == null ? "--profile" : "--source-profile", "--source-env")
            .ConfigureAwait(false);

        try
        {
            var targetProvider = await CreateBoundProviderAsync(
                targetProfileName, allowList: false, targetEnv, verbose, debug, deviceCodeCallback,
                beforeInteractiveAuth: null, cancellationToken, targetProfile == null ? "--profile" : "--target-profile", "--target-env")
                .ConfigureAwait(false);

            return (sourceProvider, targetProvider);
        }
        catch
        {
            await sourceProvider.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Creates a service provider from connection sources.
    /// </summary>
    private static ServiceProvider CreateProviderFromSources(
        IConnectionSource[] sources,
        ResolvedConnectionInfo connectionInfo,
        ISecureCredentialStore credentialStore,
        bool verbose,
        bool debug)
    {
        var services = new ServiceCollection();
        ConfigureLogging(services, verbose, debug);

        services.AddSingleton(connectionInfo);

        // Register credential store for disposal with service provider
        services.AddSingleton<ISecureCredentialStore>(credentialStore);

        var dataverseOptions = new DataverseOptions();
        services.AddSingleton<IOptions<DataverseOptions>>(new OptionsWrapper<DataverseOptions>(dataverseOptions));

        var poolOptions = new ConnectionPoolOptions
        {
            Enabled = true,
            DisableAffinityCookie = true
        };

        // Register shared services (IThrottleTracker, IBulkOperationExecutor, IMetadataQueryService)
        // This method is shared with PPDS.Dataverse to prevent DI registration divergence
        services.RegisterDataverseServices();

        // Register CLI application services (ISqlQueryService, etc.)
        services.AddCliApplicationServices();

        // Connection pool - CLI uses factory delegate because it gets IConnectionSource[] from auth profiles
        // (Library uses direct type registration from configuration)
        services.AddSingleton<IDataverseConnectionPool>(sp =>
            new DataverseConnectionPool(
                sources,
                sp.GetRequiredService<IThrottleTracker>(),
                poolOptions,
                sp.GetRequiredService<ILogger<DataverseConnectionPool>>()));

        services.AddDataverseMigration();

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Configures logging for a service collection.
    /// </summary>
    private static void ConfigureLogging(IServiceCollection services, bool verbose, bool debug)
    {
        services.AddLogging(builder =>
        {
            if (debug)
            {
                builder.SetMinimumLevel(LogLevel.Debug);
            }
            else if (verbose)
            {
                builder.SetMinimumLevel(LogLevel.Information);
            }
            else
            {
                builder.SetMinimumLevel(LogLevel.Warning);
            }

            // The elapsed-time stamp reads OperationClock; Program.Main starts it, and a host that
            // does not go through Main (tests, embedders) gets it started here (#2028).
            if (OperationClock.Elapsed == TimeSpan.Zero)
            {
                OperationClock.Start();
            }

            // Use elapsed time formatter to match ConsoleProgressReporter's [+HH:mm:ss.fff] format.
            // Every log line goes to stderr: stdout carries only the command's data (#2028).
            builder.AddConsole(options =>
            {
                options.FormatterName = ElapsedTimeConsoleFormatter.FormatterName;
                options.LogToStandardErrorThreshold = LogLevel.Trace;
            });

            // A logged exception's stack trace is written only at debug level (#2028).
            builder.AddConsoleFormatter<ElapsedTimeConsoleFormatter, ElapsedTimeConsoleFormatterOptions>(
                options => options.IncludeStackTrace = debug);
        });
    }

    /// <summary>
    /// Default device code callback that writes to console.
    /// </summary>
    public static void DefaultDeviceCodeCallback(DeviceCodeInfo info)
    {
        Console.Error.WriteLine();
        Console.Error.WriteLine(info.Message);
        Console.Error.WriteLine();
    }
}
