using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using PPDS.Auth;
using PPDS.Auth.Credentials;
using PPDS.Auth.Pooling;
using PPDS.Auth.Profiles;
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
    /// Gets the Power Platform environment ID if available.
    /// Required for Power Apps Admin API operations.
    /// </summary>
    public string? EnvironmentId { get; init; }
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
            ParseSelectors(profileName, allowList: false),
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
        if (string.IsNullOrWhiteSpace(environmentOverride))
        {
            if (string.IsNullOrWhiteSpace(profile.Environment?.Url))
            {
                throw new InvalidOperationException(
                    $"Profile '{profile.DisplayIdentifier}' has no environment selected.\n\n" +
                    "To fix this, either:\n" +
                    "  1. Select an environment: ppds env select <name>\n" +
                    "  2. Specify on command: --environment <url>");
            }
            return (profile.Environment.Url, profile.Environment.DisplayName, profile.Environment.EnvironmentId);
        }

        // Check if it's already a URL
        if (Uri.TryCreate(environmentOverride, UriKind.Absolute, out var uri) &&
            (uri.Scheme == "https" || uri.Scheme == "http"))
        {
            // URL override - we don't have the environment ID
            return (environmentOverride.TrimEnd('/'), uri.Host, null);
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
            ParseSelectors(profileNames, allowList: true), environmentOverride, verbose, debug,
            deviceCodeCallback, beforeInteractiveAuth: null, cancellationToken);

    private static string[] ParseSelectors(string? value, bool allowList)
    {
        if (value is null)
            return [];

        if (!allowList && value.Contains(','))
            throw new InvalidOperationException("--profile requires a single selector on this command.");

        var names = allowList ? value.Split(',', StringSplitOptions.TrimEntries) : new[] { value.Trim() };
        if (Array.Exists(names, string.IsNullOrWhiteSpace))
            throw new InvalidOperationException("--profile contains an empty selector.");
        return names;
    }

    private static async Task<ServiceProvider> CreateBoundProviderAsync(
        IReadOnlyList<string> names, string? environmentOverride, bool verbose, bool debug,
        Action<DeviceCodeInfo>? deviceCodeCallback,
        Func<Action<DeviceCodeInfo>?, PreAuthDialogResult>? beforeInteractiveAuth,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ambient = EnvironmentVariableAuth.TryCreateProfile();
        var profiles = new List<AuthProfile>();
        if (names.Count == 0 && ambient is { } unattended)
        {
            profiles.Add(unattended.Profile);
        }
        else
        {
            using var store = new ProfileStore();
            var collection = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
            foreach (var name in names)
            {
                var byName = collection.GetByName(name);
                var profile = collection.GetByNameOrIndex(name) ?? byName
                    ?? throw new InvalidOperationException($"Profile '{name}' not found.");
                if (byName != null && byName.Index != profile.Index)
                    throw new InvalidOperationException($"Ambiguous --profile selector '{name}'. Use a bracketed index.");
                if (byName is null && name.StartsWith('[') &&
                    name != $"[{profile.Index}]" &&
                    !string.Equals(name, profile.DisplayIdentifier, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("--profile index and display name do not match.");
                profiles.Add(profile);
            }

            if (profiles.Count == 0)
                profiles.Add(collection.ActiveProfile ?? throw new InvalidOperationException(
                    "No active profile. Use 'ppds auth create' to create a profile, or 'ppds auth select' to select one."));
        }

        foreach (var profile in profiles)
        {
            profile.Validate();
            if (ambient is { } auth &&
                (profile.AuthMethod != AuthMethod.ClientSecret || profile.Cloud != auth.Profile.Cloud ||
                 !string.Equals(profile.TenantId, auth.Profile.TenantId, StringComparison.OrdinalIgnoreCase) ||
                 !string.Equals(profile.ApplicationId, auth.Profile.ApplicationId, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(
                    "--profile conflicts with PPDS_CLIENT_ID, PPDS_TENANT_ID, PPDS_CLOUD or the ambient authentication method.");
        }

        bool explicitTarget = !string.IsNullOrWhiteSpace(environmentOverride);
        if (ambient.HasValue && explicitTarget &&
            (!Uri.TryCreate(environmentOverride, UriKind.Absolute, out var explicitUri) ||
             (explicitUri.Scheme != Uri.UriSchemeHttps && explicitUri.Scheme != Uri.UriSchemeHttp)))
            throw new InvalidOperationException(
                "Use an absolute --environment URL to verify it against PPDS_ENVIRONMENT_URL.");

        var (url, displayName, id) = await ResolveEnvironmentAsync(
            profiles[0], environmentOverride, cancellationToken).ConfigureAwait(false);
        url = EnvironmentConfirmationService.NormalizeUrl(url);
        if (ambient is { } configured &&
            EnvironmentConfirmationService.NormalizeUrl(configured.Profile.Environment!.Url) != url)
            throw new InvalidOperationException(explicitTarget
                ? "--environment conflicts with PPDS_ENVIRONMENT_URL."
                : "The environment selected by --profile conflicts with PPDS_ENVIRONMENT_URL.");

        foreach (var profile in profiles.Skip(1))
        {
            if (!explicitTarget && (string.IsNullOrWhiteSpace(profile.Environment?.Url) ||
                EnvironmentConfirmationService.NormalizeUrl(profile.Environment.Url) != url))
                throw new InvalidOperationException(
                    "Every --profile member must select the same environment. Use --environment to specify a common target.");
        }

        if (profiles.Count > 1 && profiles.Select(p => p.IdentityDisplay)
            .Distinct(StringComparer.OrdinalIgnoreCase).Count() != profiles.Count)
            throw new InvalidOperationException("The --profile pool contains indistinguishable connection source names.");

        var credentialStore = new NativeCredentialStore();
        var info = new ResolvedConnectionInfo
        {
            Profile = profiles[0],
            PoolProfiles = profiles.AsReadOnly(),
            EnvironmentUrl = url,
            EnvironmentDisplayName = string.IsNullOrWhiteSpace(displayName) ? url : displayName,
            EnvironmentId = id
        };
        var sources = profiles.Select(p => new ProfileConnectionSourceAdapter(new ProfileConnectionSource(
            p, url, 52, deviceCodeCallback, beforeInteractiveAuth, info.EnvironmentDisplayName, credentialStore,
            ambient?.ClientSecret, profiles.Count == 1 && (names.Count > 0 || !ambient.HasValue) ? OnProfileUpdated : null))).ToArray();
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

        var sourceProvider = await CreateFromProfileAsync(
            sourceProfileName, sourceEnv, verbose, debug, deviceCodeCallback,
            cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        try
        {
            var targetProvider = await CreateFromProfileAsync(
                targetProfileName, targetEnv, verbose, debug, deviceCodeCallback,
                cancellationToken: cancellationToken)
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
