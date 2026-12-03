using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Services.Export;
using PPDS.Cli.Services.History;
using PPDS.Cli.Services.Profile;
using PPDS.Cli.Services.Query;
using PPDS.Cli.Services.Settings;
using PPDS.Cli.Tui.Infrastructure;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Pooling;

namespace PPDS.Cli.Tui;

/// <summary>
/// Manages the interactive session state including connection pool lifecycle.
/// The pool is lazily created on first use and reused across all queries in the session.
/// </summary>
/// <remarks>
/// This class ensures that:
/// - Connection pool is created once and reused for all queries (faster subsequent queries)
/// - DOP detection happens once per session
/// - Throttle state is preserved across queries
/// - Environment changes trigger pool recreation
/// </remarks>
internal sealed class InteractiveSession : IAsyncDisposable
{
    /// <summary>
    /// Timeout for service provider disposal to prevent hanging on exit.
    /// </summary>
    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(2);

    private string _profileName;

    // The default profile's name and the identity shown for it, replaced together so a new tab never pairs one
    // profile's name with another's identity (#1824).
    private volatile TabProfile _defaultProfile;
    private readonly Action<DeviceCodeInfo>? _deviceCodeCallback;
    private readonly Func<Action<DeviceCodeInfo>?, PreAuthDialogResult>? _beforeInteractiveAuth;
    private readonly ProfileStore _profileStore;
    private readonly IServiceProviderFactory _serviceProviderFactory;
    private readonly SemaphoreSlim _lock = new(1, 1);

    // Keyed by the profile's sign-in identity and the environment URL, never by the profile name: a name can
    // be deleted and given to another account, or renamed (#1825).
    private readonly ConcurrentDictionary<string, CachedProvider> _providers = new(StringComparer.OrdinalIgnoreCase);
    private string? _activeEnvironmentUrl;
    private string? _activeEnvironmentDisplayName;
    private string? _displayedProfileName;
    private string? _displayedProfileIdentity;
    private bool _disposed;
    private readonly EnvironmentConfigStore _envConfigStore;
    private readonly EnvironmentConfigService _envConfigService;
    private readonly TuiStateStore _tuiStateStore;
    private bool _queryProfileLoaded;
    private readonly Lazy<ITuiErrorService> _errorService;
    private readonly Lazy<IHotkeyRegistry> _hotkeyRegistry;
    private readonly Lazy<IProfileService> _profileService;
    private readonly Lazy<IEnvironmentService> _environmentService;
    private readonly Lazy<ITuiThemeService> _themeService;
    private readonly Lazy<IQueryHistoryService> _queryHistoryService;
    private readonly Lazy<IExportService> _exportService;

    /// <summary>
    /// Event raised when the environment changes (either via initialization or explicit switch).
    /// </summary>
    public event Action<string?, string?>? EnvironmentChanged;

    /// <summary>
    /// Event raised when the active profile changes.
    /// </summary>
    public event Action<string?>? ProfileChanged;

    /// <summary>
    /// Event raised when environment configuration (label, type, color) is saved.
    /// </summary>
    public event Action? ConfigChanged;

    /// <summary>
    /// Gets the current environment URL, or null if no connection has been established.
    /// </summary>
    public string? CurrentEnvironmentUrl => _activeEnvironmentUrl;

    /// <summary>
    /// Gets the current environment display name, or null if not set.
    /// </summary>
    public string? CurrentEnvironmentDisplayName => _activeEnvironmentDisplayName;

    /// <summary>
    /// Gets the currently displayed profile name (reflects the active tab's profile).
    /// Falls back to the session default profile if no tab-specific override is set.
    /// </summary>
    public string? CurrentProfileName =>
        !string.IsNullOrEmpty(_displayedProfileName) ? _displayedProfileName :
        !string.IsNullOrEmpty(_profileName) ? _profileName : null;

    /// <summary>
    /// Gets the session default profile name, used for creating new tabs.
    /// </summary>
    public string? DefaultProfileName => string.IsNullOrEmpty(_profileName) ? null : _profileName;

    /// <summary>
    /// The session default profile for new tabs: its name and the identity (username or app ID) shown for it,
    /// read together.
    /// </summary>
    internal TabProfile DefaultProfile => _defaultProfile;

    /// <summary>
    /// Gets the identity for the currently displayed profile (username or app ID), or null if unavailable.
    /// </summary>
    public string? CurrentProfileIdentity => _displayedProfileIdentity;

    /// <summary>
    /// Gets the environment configuration service for label, type, and color resolution.
    /// </summary>
    public IEnvironmentConfigService EnvironmentConfigService => _envConfigService;

    /// <summary>
    /// Creates a new interactive session for the specified profile.
    /// </summary>
    /// <param name="profileName">The profile name (null for active profile).</param>
    /// <param name="profileStore">Shared profile store instance.</param>
    /// <param name="envConfigStore">Shared environment config store instance.</param>
    /// <param name="tuiStateStore">Shared TUI state store for persisting screen filter state.</param>
    /// <param name="serviceProviderFactory">Factory for creating service providers (null for default).</param>
    /// <param name="deviceCodeCallback">Callback for device code display.</param>
    /// <param name="beforeInteractiveAuth">Callback invoked before browser opens for interactive auth.
    /// Returns the user's choice (OpenBrowser, UseDeviceCode, or Cancel).</param>
    public InteractiveSession(
        string? profileName,
        ProfileStore profileStore,
        EnvironmentConfigStore envConfigStore,
        TuiStateStore tuiStateStore,
        IServiceProviderFactory? serviceProviderFactory = null,
        Action<DeviceCodeInfo>? deviceCodeCallback = null,
        Func<Action<DeviceCodeInfo>?, PreAuthDialogResult>? beforeInteractiveAuth = null)
    {
        _profileName = profileName ?? string.Empty;
        _defaultProfile = new TabProfile(string.IsNullOrEmpty(profileName) ? null : profileName, null);
        _profileStore =profileStore ?? throw new ArgumentNullException(nameof(profileStore));
        _envConfigStore = envConfigStore ?? throw new ArgumentNullException(nameof(envConfigStore));
        _tuiStateStore = tuiStateStore ?? throw new ArgumentNullException(nameof(tuiStateStore));
        _serviceProviderFactory = serviceProviderFactory ?? new ProfileBasedServiceProviderFactory();
        _deviceCodeCallback = deviceCodeCallback;
        _beforeInteractiveAuth = beforeInteractiveAuth;
        _envConfigService = new EnvironmentConfigService(_envConfigStore);

        // Initialize lazy service instances (thread-safe by default)
        _profileService = new Lazy<IProfileService>(() => new ProfileService(_profileStore, NullLogger<ProfileService>.Instance, envConfigStore: _envConfigStore));
        _environmentService = new Lazy<IEnvironmentService>(() => new EnvironmentService(_profileStore, NullLogger<EnvironmentService>.Instance));
        _themeService = new Lazy<ITuiThemeService>(() => new TuiThemeService(_envConfigService));
        _errorService = new Lazy<ITuiErrorService>(() => new TuiErrorService());
        _hotkeyRegistry = new Lazy<IHotkeyRegistry>(() => new HotkeyRegistry());
        _queryHistoryService = new Lazy<IQueryHistoryService>(() => new QueryHistoryService(NullLogger<QueryHistoryService>.Instance));
        _exportService = new Lazy<IExportService>(() => new ExportService(NullLogger<ExportService>.Instance));
    }

    /// <summary>
    /// Initializes the session by loading the active profile and warming the connection pool.
    /// Call this early (e.g., during TUI startup) so the connection is ready when needed.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        TuiDebugLog.Log($"Initializing session with profile filter: '{_profileName}'");

        // Pre-load environment config for display (labels, colours). Protection decisions read the file per query.
        _ = await _envConfigStore.LoadAsync(cancellationToken).ConfigureAwait(false);

        var collection = await _profileStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var profile = string.IsNullOrEmpty(_profileName)
            ? collection.ActiveProfile
            : collection.GetByNameOrIndex(_profileName);

        TuiDebugLog.Log($"Loaded profile: {profile?.DisplayIdentifier ?? "(none)"}, AuthMethod: {profile?.AuthMethod}");

        if (profile == null)
        {
            TuiDebugLog.Log("No active profile — skipping initialization. User will select a profile.");
            return;
        }

        // Cross-environment queries ([LABEL].entity syntax) are wired only when there is a profile that can run
        // queries. The labels and protection are read from the file for each query (GetSqlQueryServiceAsync), not
        // from this startup snapshot (#1829).
        _queryProfileLoaded = true;

        // Set the identity for status bar display
        _displayedProfileIdentity = profile.IdentityDisplay;

        // If using active profile (no explicit name specified), update _profileName
        // so CurrentProfileName returns the actual profile name instead of null
        if (string.IsNullOrEmpty(_profileName))
        {
            _profileName = profile.Name ?? collection.ActiveProfileName ?? $"[{profile.Index}]";
            TuiDebugLog.Log($"Using active profile: {_profileName}");
        }

        _defaultProfile = TabProfile.For(_profileName, profile);

        if (profile.Environment?.Url != null)
        {
            _activeEnvironmentUrl = profile.Environment.Url;
            _activeEnvironmentDisplayName = profile.Environment.DisplayName;
            TuiDebugLog.Log($"Environment configured: {profile.Environment.DisplayName} ({profile.Environment.Url}) - will connect on first query");

            // Notify listeners of initial environment (but don't connect yet - lazy loading)
            // Connection/auth will happen when user runs their first query
            EnvironmentChanged?.Invoke(profile.Environment.Url, profile.Environment.DisplayName);
        }
        else
        {
            TuiDebugLog.Log("No environment configured - user will select environment manually");
        }
    }

    /// <summary>
    /// Updates the displayed environment without persisting to profile or pre-warming providers.
    /// Use this when switching tabs to sync the status bar with the active tab's environment.
    /// </summary>
    /// <param name="environmentUrl">The environment URL to display.</param>
    /// <param name="displayName">The display name for the environment.</param>
    public void UpdateDisplayedEnvironment(string? environmentUrl, string? displayName)
    {
        if (_activeEnvironmentUrl == environmentUrl && _activeEnvironmentDisplayName == displayName)
            return;

        _activeEnvironmentUrl = environmentUrl;
        _activeEnvironmentDisplayName = displayName;
        EnvironmentChanged?.Invoke(environmentUrl, displayName);
    }

    /// <summary>
    /// Updates the displayed profile without changing the session default.
    /// Use this when switching tabs to sync the status bar with the active tab's profile.
    /// </summary>
    /// <param name="profileName">The profile name to display.</param>
    /// <param name="profileIdentity">The profile identity (username or app ID) to display.</param>
    public void UpdateDisplayedProfile(string? profileName, string? profileIdentity)
    {
        if (_displayedProfileName == profileName && _displayedProfileIdentity == profileIdentity)
            return;

        _displayedProfileName = profileName;
        _displayedProfileIdentity = profileIdentity;
        ProfileChanged?.Invoke(profileName);
    }

    /// <summary>
    /// Notifies listeners that environment configuration has changed.
    /// </summary>
    public void NotifyConfigChanged() => ConfigChanged?.Invoke();

    private static string ProviderKey(string identity, string environmentUrl) =>
        $"{identity}\0{environmentUrl}";

    /// <summary>
    /// Switches to a new environment, updating the profile and warming the new connection.
    /// </summary>
    /// <param name="environmentUrl">The new environment URL.</param>
    /// <param name="displayName">The display name for the environment.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task SetEnvironmentAsync(
        string environmentUrl,
        string? displayName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentUrl);

        TuiDebugLog.Log($"Switching active environment to {displayName ?? environmentUrl}");

        var profileService = GetProfileService();
        var profileName = string.IsNullOrEmpty(_profileName) ? null : _profileName;
        await profileService.SetEnvironmentAsync(profileName, environmentUrl, displayName, cancellationToken)
            .ConfigureAwait(false);

        // Update active environment (for status bar display)
        // Do NOT invalidate — other tabs may still be using old environment's provider
        _activeEnvironmentUrl = environmentUrl;
        _activeEnvironmentDisplayName = displayName;

        // Pre-warm the new environment's provider
        GetErrorService().FireAndForget(
            GetServiceProviderAsync(environmentUrl, cancellationToken),
            "WarmNewEnvironment");

        EnvironmentChanged?.Invoke(environmentUrl, displayName);
    }

    /// <summary>
    /// Gets or creates a service provider for the specified environment using the session's default profile.
    /// </summary>
    /// <param name="environmentUrl">The environment URL to connect to.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The service provider with connection pool.</returns>
    public Task<ServiceProvider> GetServiceProviderAsync(
        string environmentUrl,
        CancellationToken cancellationToken = default)
    {
        return GetServiceProviderAsync(environmentUrl, (string?)null, cancellationToken);
    }

    /// <summary>
    /// Gets or creates a service provider for the specified profile and environment.
    /// Providers are cached by the profile's sign-in identity and the environment, not by the profile name, so a
    /// name deleted and re-created for another account gets a new provider.
    /// </summary>
    /// <param name="environmentUrl">The environment URL to connect to.</param>
    /// <param name="profileName">Profile name (null to use the session's default profile).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The service provider with connection pool.</returns>
    /// <exception cref="PpdsException">The named profile no longer exists (<see cref="ErrorCodes.Auth.ProfileNotFound"/>).</exception>
    public Task<ServiceProvider> GetServiceProviderAsync(
        string environmentUrl,
        string? profileName,
        CancellationToken cancellationToken)
    {
        return GetServiceProviderAsync(environmentUrl, new ProfileBinding(profileName), cancellationToken);
    }

    /// <summary>
    /// Gets or creates a service provider for a tab's profile binding and the environment. The first connection
    /// binds the profile's sign-in identity; after that the binding is served only with that identity.
    /// </summary>
    /// <exception cref="PpdsException">The bound profile was deleted or its name now belongs to another
    /// sign-in identity (<see cref="ErrorCodes.Auth.ProfileNotFound"/>).</exception>
    internal async Task<ServiceProvider> GetServiceProviderAsync(
        string environmentUrl,
        ProfileBinding binding,
        CancellationToken cancellationToken)
    {
        var (provider, _) = await GetProviderCoreAsync(environmentUrl, binding, cancellationToken).ConfigureAwait(false);
        return provider;
    }

    private async Task<(ServiceProvider Provider, ResolvedProfile Profile)> GetProviderCoreAsync(
        string environmentUrl,
        ProfileBinding binding,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(binding);

        var resolved = await ResolveProfileAsync(binding, cancellationToken).ConfigureAwait(false);
        var cacheKey = ProviderKey(resolved.Identity, environmentUrl);

        // Fast path: already cached
        if (_providers.TryGetValue(cacheKey, out var existing))
        {
            existing.AddAlias(resolved.RequestedName);
            TuiDebugLog.Log($"Reusing existing provider for {environmentUrl} (profile={resolved.RequestedName})");
            return (existing.Provider, resolved);
        }

        // Slow path: create new provider (serialized to prevent duplicate creation)
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Double-check after lock
            if (_providers.TryGetValue(cacheKey, out existing))
            {
                existing.AddAlias(resolved.RequestedName);
                return (existing.Provider, resolved);
            }

            TuiDebugLog.Log($"Creating new provider for {environmentUrl}, profile={resolved.RequestedName}");

            var provider = await _serviceProviderFactory.CreateAsync(
                resolved.FactoryProfileName,
                environmentUrl,
                _deviceCodeCallback,
                _beforeInteractiveAuth,
                cancellationToken).ConfigureAwait(false);

            // The factory loads the profile again from the file. If another process changed it since the session's
            // store read it, the provider signs in as an account the identity key does not describe: refuse it.
            if (!FactoryUsedResolvedAccount(provider, resolved))
            {
                await provider.DisposeAsync().ConfigureAwait(false);
                throw new PpdsException(
                    ErrorCodes.Auth.ProfileNotFound,
                    $"Profile '{resolved.RequestedName}' was changed outside this TUI since it was loaded. " +
                    "Restart the TUI to use the profile as it is now.");
            }

            var entry = new CachedProvider(provider, resolved.Identity, environmentUrl);
            entry.AddAlias(resolved.RequestedName);
            _providers[cacheKey] = entry;
            TuiDebugLog.Log($"Provider created successfully for {environmentUrl} (profile={resolved.RequestedName})");

            // Fire-and-forget metadata preload so IntelliSense has entity names ready
            var cachedMetadata = provider.GetService<ICachedMetadataProvider>();
            if (cachedMetadata != null)
            {
                TuiDebugLog.Log($"Starting metadata preload for {environmentUrl}");
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await cachedMetadata.PreloadAsync(cancellationToken).ConfigureAwait(false);
                        TuiDebugLog.Log($"Metadata preload completed for {environmentUrl}");
                    }
                    catch (OperationCanceledException)
                    {
                        TuiDebugLog.Log($"Metadata preload cancelled for {environmentUrl}");
                    }
                    catch (Exception ex)
                    {
                        TuiDebugLog.Log($"Metadata preload failed for {environmentUrl}: {ex.Message}");
                    }
                }, cancellationToken);
            }

            return (provider, resolved);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Whether the provider the factory built signs in with the profile the session resolved. The factory loads the
    /// profile again by name from the file, so a change made by another process since the session's store read the
    /// file shows up here. A HomeAccountId only one side has is ignored: signing in fills it in for the same account.
    /// </summary>
    private static bool FactoryUsedResolvedAccount(ServiceProvider provider, ResolvedProfile resolved)
    {
        var built = provider.GetService<ResolvedConnectionInfo>()?.Profile;
        if (built is null || resolved.Profile is null)
        {
            // Nothing to compare: a factory that does not report its profile, or no profile at all.
            return true;
        }

        if (string.Equals(RpcProfileIdentity.Create(built), resolved.Identity, StringComparison.Ordinal))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(built.HomeAccountId) && !string.IsNullOrEmpty(resolved.Profile.HomeAccountId))
        {
            return false;
        }

        var builtWithout = built.Clone();
        builtWithout.HomeAccountId = null;
        var resolvedWithout = resolved.Profile.Clone();
        resolvedWithout.HomeAccountId = null;
        return string.Equals(
            RpcProfileIdentity.Create(builtWithout),
            RpcProfileIdentity.Create(resolvedWithout),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The profile a name or index leads to now, as a new tab for it is bound: its display identity and its sign-in
    /// identity from one read of the session's store (both null when there is no such profile). Two tabs with the
    /// same sign-in identity sign in as the same account, whatever name or index they were given.
    /// </summary>
    internal async Task<TabProfile> GetTabProfileAsync(string profileName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        var collection = await _profileStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        return TabProfile.For(profileName, collection.GetByNameOrIndex(profileName));
    }

    /// <summary>
    /// Resolves the profile a binding stands for, from the session's profile store, to the sign-in identity that
    /// keys its provider. A tab's binding is bound when the tab is created (<see cref="ProfileBinding.ForTab"/>);
    /// a binding created by name alone is bound at its first connection.
    /// </summary>
    /// <remarks>
    /// A bound binding is served only with its identity: if its name now leads to no profile or to another
    /// identity, the profile that still has the bound identity is used (it was renamed); if there is none, the
    /// binding is refused. The session's store does not see changes another process makes to the profiles file
    /// (#1828); when building a new provider, the factory reads the file, and a provider for an account other than
    /// the resolved one is refused rather than used. Providers already built keep the account they were built for.
    /// </remarks>
    private async Task<ResolvedProfile> ResolveProfileAsync(ProfileBinding binding, CancellationToken cancellationToken)
    {
        var requested = binding.ProfileName ?? (string.IsNullOrEmpty(_profileName) ? null : _profileName);
        var collection = await _profileStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var profile = requested is null ? collection.ActiveProfile : collection.GetByNameOrIndex(requested);

        if (profile is null && requested is null)
        {
            // No profile at all: there is no identity to keep apart, and the factory reports the missing profile.
            return new ResolvedProfile(string.Empty, string.Empty, null, null, null);
        }

        if (binding.OpenedWithoutAccount)
        {
            // The tab showed no account when it was created; it never takes one on later (#1824).
            throw new PpdsException(
                ErrorCodes.Auth.ProfileNotFound,
                "This tab was opened when its profile could not be read, so it has no account to run as. " +
                "Open a new tab to choose a profile.");
        }

        var identity = profile is null ? null : RpcProfileIdentity.Create(profile);
        var bound = binding.ProfileName is null
            ? null
            : identity is null ? binding.Identity : binding.Bind(identity);

        if (bound is null || string.Equals(bound, identity, StringComparison.Ordinal))
        {
            if (profile is null)
            {
                throw new PpdsException(
                    ErrorCodes.Auth.ProfileNotFound,
                    $"Profile '{requested}' no longer exists. Open a new tab to choose a profile.");
            }

            return new ResolvedProfile(identity!, requested ?? string.Empty, requested, profile.DisplayIdentifier, profile);
        }

        // The name no longer leads to the identity this binding connected as. Follow a rename; never another account.
        var renamed = collection.All
            .Where(p => string.Equals(RpcProfileIdentity.Create(p), bound, StringComparison.Ordinal))
            .Take(2)
            .ToList();
        if (renamed.Count == 1)
        {
            return new ResolvedProfile(
                bound, requested!, renamed[0].DisplayIdentifier, renamed[0].DisplayIdentifier, renamed[0]);
        }

        throw new PpdsException(
            ErrorCodes.Auth.ProfileNotFound,
            $"Profile '{requested}' was deleted, replaced, or its sign-in details changed since this tab was opened. " +
            "Open a new tab to choose a profile.");
    }

    /// <summary>
    /// Gets the SQL query service for the specified environment using the session's default profile.
    /// </summary>
    public Task<ISqlQueryService> GetSqlQueryServiceAsync(
        string environmentUrl,
        CancellationToken cancellationToken = default)
    {
        return GetSqlQueryServiceAsync(environmentUrl, (string?)null, cancellationToken);
    }

    /// <summary>
    /// Gets the SQL query service for the specified profile and environment.
    /// The underlying connection pool is reused across calls.
    /// </summary>
    /// <param name="environmentUrl">The environment URL to connect to.</param>
    /// <param name="profileName">Profile name (null to use the session's default profile).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The SQL query service.</returns>
    public Task<ISqlQueryService> GetSqlQueryServiceAsync(
        string environmentUrl,
        string? profileName,
        CancellationToken cancellationToken)
    {
        return GetSqlQueryServiceAsync(environmentUrl, new ProfileBinding(profileName), cancellationToken);
    }

    /// <summary>
    /// Gets the SQL query service for a tab's profile binding and the environment (see
    /// <see cref="GetServiceProviderAsync(string, ProfileBinding, CancellationToken)"/>).
    /// </summary>
    internal async Task<ISqlQueryService> GetSqlQueryServiceAsync(
        string environmentUrl,
        ProfileBinding binding,
        CancellationToken cancellationToken)
    {
        var (provider, resolved) = await GetProviderCoreAsync(environmentUrl, binding, cancellationToken).ConfigureAwait(false);
        var service = provider.GetRequiredService<ISqlQueryService>();

        // Wire cross-environment support: [LABEL].entity resolves via profile labels
        if (service is SqlQueryService concrete && _queryProfileLoaded)
        {
            // Every protection decision of this query is made from the file as it is now, not from what the session
            // read at startup: the CLI, the extension's daemon or this TUI's own Environment Config dialog may have
            // raised an environment since (#1829). That covers SQL DML on this environment and the target of a
            // cross-environment write.
            var envConfigs = await _envConfigStore.ReloadAsync(cancellationToken).ConfigureAwait(false);
            var resolver = new ProfileResolutionService(envConfigs.Environments);
            // The other environment is reached as the same account as this query, even if the session's default
            // profile changes or the name is given to another account meanwhile.
            var remoteBinding = binding;
            if (binding.ProfileName is null && resolved.BindName is not null)
            {
                remoteBinding = new ProfileBinding(resolved.BindName);
                remoteBinding.Bind(resolved.Identity);
            }
            concrete.RemoteExecutorFactory = label =>
            {
                var config = resolver.ResolveByLabel(label);
                if (config?.Url == null) return null;
#pragma warning disable PPDS012 // Planner is synchronous; provider cache makes this effectively instant
                var remoteProvider = GetServiceProviderAsync(config.Url, remoteBinding, CancellationToken.None).GetAwaiter().GetResult();
#pragma warning restore PPDS012
                return remoteProvider.GetRequiredService<IQueryExecutor>();
            };

            // Wire environment-specific DML safety settings. Always set, so an entry removed since the last query (no
            // entry: Production) does not keep the level the service had before.
            concrete.ProfileResolver = resolver;
            var normalized = EnvironmentConfig.NormalizeUrl(environmentUrl);
            var envConfig = envConfigs.Environments.FirstOrDefault(e => EnvironmentConfig.NormalizeUrl(e.Url) == normalized);
            concrete.EnvironmentSafetySettings = envConfig?.SafetySettings;
            concrete.EnvironmentProtectionLevel = WriteProtectionResolver.ResolveForSqlDml(envConfig);
        }

        return service;
    }

    /// <summary>
    /// Gets the connection pool for the specified environment.
    /// </summary>
    /// <param name="environmentUrl">The environment URL to connect to.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The connection pool.</returns>
    public async Task<IDataverseConnectionPool> GetConnectionPoolAsync(
        string environmentUrl,
        CancellationToken cancellationToken = default)
    {
        var provider = await GetServiceProviderAsync(environmentUrl, cancellationToken).ConfigureAwait(false);
        return provider.GetRequiredService<IDataverseConnectionPool>();
    }

    /// <summary>
    /// Gets the cached metadata provider for the specified environment.
    /// The provider caches entity, attribute, and relationship metadata for IntelliSense.
    /// </summary>
    /// <param name="environmentUrl">The environment URL to connect to.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The cached metadata provider.</returns>
    public async Task<ICachedMetadataProvider> GetCachedMetadataProviderAsync(
        string environmentUrl,
        CancellationToken cancellationToken = default)
    {
        var provider = await GetServiceProviderAsync(environmentUrl, cancellationToken).ConfigureAwait(false);
        return provider.GetRequiredService<ICachedMetadataProvider>();
    }

    /// <summary>
    /// Gets the query history service for the specified environment.
    /// </summary>
    /// <param name="environmentUrl">The environment URL to connect to.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The query history service.</returns>
    public async Task<IQueryHistoryService> GetQueryHistoryServiceAsync(
        string environmentUrl,
        CancellationToken cancellationToken = default)
    {
        var provider = await GetServiceProviderAsync(environmentUrl, cancellationToken).ConfigureAwait(false);
        return provider.GetRequiredService<IQueryHistoryService>();
    }

    /// <summary>
    /// Gets the export service for the specified environment.
    /// </summary>
    /// <param name="environmentUrl">The environment URL to connect to.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The export service.</returns>
    public async Task<IExportService> GetExportServiceAsync(
        string environmentUrl,
        CancellationToken cancellationToken = default)
    {
        var provider = await GetServiceProviderAsync(environmentUrl, cancellationToken).ConfigureAwait(false);
        return provider.GetRequiredService<IExportService>();
    }

    /// <summary>
    /// Invalidates cached providers. Supports filtering by environment URL, profile name, or both.
    /// If neither is specified, all providers are disposed.
    /// </summary>
    /// <param name="environmentUrl">Optional URL to filter by environment.</param>
    /// <param name="profileName">Optional profile name to filter by profile: the providers requested under that name.</param>
    /// <param name="caller">Automatically populated with caller method name.</param>
    /// <param name="filePath">Automatically populated with caller file path.</param>
    /// <param name="lineNumber">Automatically populated with caller line number.</param>
    public Task InvalidateAsync(
        string? environmentUrl = null,
        string? profileName = null,
        [CallerMemberName] string? caller = null,
        [CallerFilePath] string? filePath = null,
        [CallerLineNumber] int lineNumber = 0)
    {
        return RemoveProvidersAsync(
            entry => (profileName == null || entry.HasAlias(profileName)) &&
                (environmentUrl == null || string.Equals(entry.EnvironmentUrl, environmentUrl, StringComparison.OrdinalIgnoreCase)),
            caller, filePath, lineNumber);
    }

    /// <summary>
    /// Disposes the cached providers of every sign-in identity that no stored profile has any more, so a deleted
    /// profile's connections are closed at once. Call after profiles are deleted or cleared. Tabs bound to such a
    /// profile are refused at their next request (see <see cref="ProfileBinding"/>); an operation still running
    /// on a disposed provider fails and is not retried.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task ReleaseProvidersOfRemovedProfilesAsync(CancellationToken cancellationToken = default)
    {
        var collection = await _profileStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var liveIdentities = collection.All
            .Select(RpcProfileIdentity.Create)
            .ToHashSet(StringComparer.Ordinal);

        await RemoveProvidersAsync(
            entry => entry.Identity.Length > 0 && !liveIdentities.Contains(entry.Identity)).ConfigureAwait(false);
    }

    private async Task RemoveProvidersAsync(
        Func<CachedProvider, bool> shouldRemove,
        [CallerMemberName] string? caller = null,
        [CallerFilePath] string? filePath = null,
        [CallerLineNumber] int lineNumber = 0)
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            var fileName = filePath != null ? Path.GetFileName(filePath) : "unknown";

            foreach (var (key, entry) in _providers.ToArray())
            {
                if (!shouldRemove(entry) ||
                    !_providers.TryRemove(new KeyValuePair<string, CachedProvider>(key, entry)))
                {
                    continue;
                }

                TuiDebugLog.Log($"Invalidating provider for {entry.EnvironmentUrl} (from {caller} at {fileName}:{lineNumber})");
                try
                {
                    await entry.Provider.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    TuiDebugLog.Log($"Error disposing provider for {entry.EnvironmentUrl}: {ex.Message}");
                }
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Invalidates the current session and re-authenticates, creating a fresh connection.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Use this method when the current authentication token has expired (401 errors).
    /// This will:
    /// </para>
    /// <list type="number">
    /// <item>Dispose the current service provider (invalidating the connection pool)</item>
    /// <item>Create a new service provider with fresh authentication</item>
    /// </list>
    /// <para>
    /// The authentication flow (browser, device code) will be triggered as needed.
    /// </para>
    /// </remarks>
    /// <param name="profileName">Profile name to re-authenticate (null for session default).</param>
    /// <param name="environmentUrl">Environment URL to re-authenticate (null for displayed environment).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">Thrown if no environment is currently configured.</exception>
    public Task InvalidateAndReauthenticateAsync(
        string? profileName = null,
        string? environmentUrl = null,
        CancellationToken cancellationToken = default)
    {
        return InvalidateAndReauthenticateAsync(new ProfileBinding(profileName), environmentUrl, cancellationToken);
    }

    /// <summary>
    /// Re-authenticates a tab's profile binding on the environment (see
    /// <see cref="InvalidateAndReauthenticateAsync(string?, string?, CancellationToken)"/>). A binding whose profile
    /// was deleted or now signs in as another account is refused before anything is disposed or signed in.
    /// </summary>
    internal async Task InvalidateAndReauthenticateAsync(
        ProfileBinding binding,
        string? environmentUrl,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(binding);

        var resolvedEnv = environmentUrl ?? _activeEnvironmentUrl;
        if (string.IsNullOrEmpty(resolvedEnv))
        {
            throw new InvalidOperationException("Cannot re-authenticate: no environment is currently configured.");
        }

        var resolved = await ResolveProfileAsync(binding, cancellationToken).ConfigureAwait(false);

        TuiDebugLog.Log($"Re-authenticating for {resolvedEnv} (profile={resolved.RequestedName})...");

        // Invalidate the provider of this identity on this environment
        await RemoveProvidersAsync(entry =>
            string.Equals(entry.Identity, resolved.Identity, StringComparison.Ordinal) &&
            string.Equals(entry.EnvironmentUrl, resolvedEnv, StringComparison.OrdinalIgnoreCase)).ConfigureAwait(false);

        // Create a new service provider - this will trigger authentication
        await GetServiceProviderAsync(resolvedEnv, binding, cancellationToken).ConfigureAwait(false);

        TuiDebugLog.Log("Re-authentication complete");
    }

    /// <summary>
    /// Switches to a different profile. Updates the session default and the displayed profile.
    /// Providers are cached per (sign-in identity, environment) so no invalidation is needed.
    /// </summary>
    /// <param name="profileName">The new profile name.</param>
    /// <param name="environmentUrl">The environment URL for re-warming (optional).</param>
    /// <param name="environmentDisplayName">The environment display name.</param>
    /// <param name="updateDisplay">Whether to show the profile and environment in the status bar. Pass false while
    /// a tab is open: the status bar shows the active tab's profile and environment, and a tab keeps its own (#1824).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task SetActiveProfileAsync(
        string profileName,
        string? environmentUrl,
        string? environmentDisplayName = null,
        bool updateDisplay = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);

        TuiDebugLog.Log($"Switching to profile: {profileName}");

        // Load profile to get identity for status bar display
        var collection = await _profileStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var profile = collection.GetByNameOrIndex(profileName);
        var identity = profile?.IdentityDisplay;

        // Update the session default profile for future tabs, with the identity shown for it and the one they sign in as
        _profileName = profileName;
        _defaultProfile = TabProfile.For(profileName, profile);

        // Update displayed profile (for status bar)
        if (updateDisplay)
        {
            _displayedProfileName = profileName;
            _displayedProfileIdentity = identity;
        }

        // Persist environment selection to profile if provided
        if (!string.IsNullOrWhiteSpace(environmentUrl))
        {
            var profileService = GetProfileService();
            await profileService.SetEnvironmentAsync(profileName, environmentUrl, environmentDisplayName, cancellationToken)
                .ConfigureAwait(false);
        }

        if (updateDisplay)
        {
            // Notify listeners of profile change
            ProfileChanged?.Invoke(_profileName);

            // Update display name if provided
            if (environmentDisplayName != null)
            {
                _activeEnvironmentDisplayName = environmentDisplayName;
            }
        }

        // Pre-warm with new profile credentials if environment is known
        if (!string.IsNullOrWhiteSpace(environmentUrl))
        {
            TuiDebugLog.Log($"Pre-warming connection for {environmentDisplayName ?? environmentUrl} (profile={profileName})");

            if (updateDisplay)
            {
                _activeEnvironmentUrl = environmentUrl;
                EnvironmentChanged?.Invoke(environmentUrl, environmentDisplayName);
            }

            GetErrorService().FireAndForget(
                GetServiceProviderAsync(environmentUrl, profileName, cancellationToken),
                "WarmAfterProfileSwitch");
        }
    }

    #region Local Services (no Dataverse connection required)

    /// <summary>
    /// Gets the profile service for profile management operations.
    /// This service uses local file storage and does not require a Dataverse connection.
    /// </summary>
    /// <returns>The profile service.</returns>
    public IProfileService GetProfileService()
    {
        return _profileService.Value;
    }

    /// <summary>
    /// Gets the environment service for environment discovery and selection.
    /// This service uses local file storage and does not require a Dataverse connection.
    /// </summary>
    /// <returns>The environment service.</returns>
    public IEnvironmentService GetEnvironmentService()
    {
        return _environmentService.Value;
    }

    /// <summary>
    /// Gets the shared profile store for direct profile collection access.
    /// Prefer using <see cref="GetProfileService"/> for business operations.
    /// </summary>
    /// <returns>The shared profile store.</returns>
    public ProfileStore GetProfileStore()
    {
        return _profileStore;
    }

    /// <summary>
    /// Gets the theme service for color scheme and environment detection.
    /// </summary>
    /// <returns>The theme service.</returns>
    public ITuiThemeService GetThemeService()
    {
        return _themeService.Value;
    }

    /// <summary>
    /// Gets the error service for centralized error handling.
    /// The service is lazily created and shared across the session lifetime.
    /// </summary>
    /// <returns>The error service.</returns>
    public ITuiErrorService GetErrorService()
    {
        return _errorService.Value;
    }

    /// <summary>
    /// Gets the hotkey registry for centralized keyboard shortcut management.
    /// The registry is lazily created and shared across the session lifetime.
    /// </summary>
    /// <returns>The hotkey registry.</returns>
    public IHotkeyRegistry GetHotkeyRegistry()
    {
        return _hotkeyRegistry.Value;
    }

    /// <summary>
    /// Gets the query history service for local history operations.
    /// This service uses local file storage and does not require a Dataverse connection.
    /// </summary>
    /// <returns>The query history service.</returns>
    public IQueryHistoryService GetQueryHistoryService()
    {
        return _queryHistoryService.Value;
    }

    /// <summary>
    /// Gets the export service for local export operations.
    /// This service uses local file storage and does not require a Dataverse connection.
    /// </summary>
    /// <returns>The export service.</returns>
    public IExportService GetExportService()
    {
        return _exportService.Value;
    }

    /// <summary>
    /// Gets the TUI state store for persisting screen filter selections across sessions.
    /// </summary>
    /// <returns>The shared TUI state store.</returns>
    public TuiStateStore GetTuiStateStore()
    {
        return _tuiStateStore;
    }

    #endregion

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;

        TuiDebugLog.Log("Disposing InteractiveSession...");
        _disposed = true;

        if (_providers.Count > 0)
        {
            TuiDebugLog.Log($"Disposing {_providers.Count} ServiceProviders...");
            foreach (var entry in _providers.Values)
            {
                try
                {
                    using var cts = new CancellationTokenSource(DisposeTimeout);
                    var disposeTask = entry.Provider.DisposeAsync().AsTask();
                    var completed = await Task.WhenAny(disposeTask, Task.Delay(Timeout.Infinite, cts.Token))
                        .ConfigureAwait(false);

                    if (completed == disposeTask)
                    {
                        await disposeTask.ConfigureAwait(false);
                        TuiDebugLog.Log($"Provider for {entry.EnvironmentUrl} disposed");
                    }
                    else
                    {
                        TuiDebugLog.Log($"Provider for {entry.EnvironmentUrl} disposal timed out - abandoning");
                    }
                }
                catch (OperationCanceledException)
                {
                    TuiDebugLog.Log($"Provider for {entry.EnvironmentUrl} disposal timed out - abandoning");
                }
                catch (Exception ex)
                {
                    TuiDebugLog.Log($"Provider for {entry.EnvironmentUrl} disposal error: {ex.Message}");
                }
            }
            _providers.Clear();
        }

        _envConfigStore.Dispose();
        _tuiStateStore.Dispose();
        _lock.Dispose();
        TuiDebugLog.Log("InteractiveSession disposed");
    }

    /// <summary>
    /// A profile resolved for a request: the sign-in identity that keys its provider (empty when there is no
    /// profile at all), the name it was requested under (empty for the session default), the name or index the
    /// provider factory loads it by (null for the active profile), its display identifier (null when none), and the
    /// profile as the session's store holds it (null when none).
    /// </summary>
    private readonly record struct ResolvedProfile(
        string Identity,
        string RequestedName,
        string? FactoryProfileName,
        string? BindName,
        AuthProfile? Profile);

    /// <summary>
    /// A cached provider: the identity and environment it was built for, and the profile names it has been
    /// requested under (used only to find it for <see cref="InvalidateAsync"/>, never to select it).
    /// </summary>
    private sealed class CachedProvider
    {
        private readonly ConcurrentDictionary<string, byte> _aliases = new(StringComparer.OrdinalIgnoreCase);

        public CachedProvider(ServiceProvider provider, string identity, string environmentUrl)
        {
            Provider = provider;
            Identity = identity;
            EnvironmentUrl = environmentUrl;
        }

        public ServiceProvider Provider { get; }

        public string Identity { get; }

        public string EnvironmentUrl { get; }

        public void AddAlias(string alias) => _aliases.TryAdd(alias, 0);

        public bool HasAlias(string alias) => _aliases.ContainsKey(alias);
    }
}

/// <summary>
/// A profile as a tab is bound to it: its name (null when there is none), the identity (username or app ID) the tab
/// and status bar show for it, and the sign-in identity the tab connects as (both null when the profile could not be
/// read). All three come from one read of the same profile, so a tab shows the account it runs as (#1824).
/// </summary>
internal sealed record TabProfile(string? Name, string? IdentityDisplay, string? SignInIdentity = null)
{
    /// <summary>The profile as the session's store holds it, under the name a tab is bound by.</summary>
    public static TabProfile For(string? name, AuthProfile? profile) =>
        new(name, profile?.IdentityDisplay, profile is null ? null : RpcProfileIdentity.Create(profile));
}
