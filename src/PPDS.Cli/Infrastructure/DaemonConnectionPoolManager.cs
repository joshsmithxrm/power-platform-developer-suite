using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PPDS.Auth.Credentials;
using PPDS.Auth.Pooling;
using PPDS.Auth.Profiles;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Services;
using PPDS.Cli.Services.Query;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Configuration;
using PPDS.Dataverse.DependencyInjection;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Query.Execution;
using PPDS.Dataverse.Resilience;

namespace PPDS.Cli.Infrastructure;

/// <summary>
/// Manages cached connection pools for the daemon, keyed by profile+environment combination.
/// Pools are long-lived and reused across RPC calls.
/// </summary>
public sealed class DaemonConnectionPoolManager : IDaemonConnectionPoolManager
{
    /// <summary>
    /// Default timeout for pool creation (5 minutes to allow for device code flow).
    /// </summary>
    private static readonly TimeSpan DefaultPoolCreationTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Maximum number of pooled connections per environment per profile.
    /// TODO: Make this configurable via DaemonOptions in a future release.
    /// </summary>
    private const int MaxPoolSizePerProfile = 52;

    private readonly ConcurrentDictionary<string, Lazy<Task<CachedPoolEntry>>> _pools = new();
    private readonly ConcurrentBag<Task> _disposalTasks = new();
    private readonly ILoggerFactory _loggerFactory;
    private readonly Func<CancellationToken, Task<ProfileCollection>> _loadProfilesAsync;
    private readonly TimeSpan _poolCreationTimeout;
    private readonly Func<Action<DeviceCodeInfo>?, PreAuthDialogResult>? _beforeInteractiveAuth;
    private int _disposed;

    // Lets cache and identity tests replace only the DataverseConnectionPool, which otherwise
    // authenticates and connects in the background. Profile resolution, the connection sources and
    // the service provider are still built by the production code; the factory receives the sources.
    internal Func<IConnectionSource[], IDataverseConnectionPool>? PoolFactory { get; init; }

    /// <summary>
    /// Initializes a new instance of the <see cref="DaemonConnectionPoolManager"/> class.
    /// </summary>
    /// <param name="loggerFactory">Optional logger factory. If null, uses NullLoggerFactory.</param>
    /// <param name="loadProfilesAsync">Optional profile loader for testability. If null, uses ProfileStore.</param>
    /// <param name="poolCreationTimeout">Optional timeout for pool creation. If null, uses 5 minutes.</param>
    public DaemonConnectionPoolManager(
        ILoggerFactory? loggerFactory = null,
        Func<CancellationToken, Task<ProfileCollection>>? loadProfilesAsync = null,
        TimeSpan? poolCreationTimeout = null)
        : this(loggerFactory, loadProfilesAsync, poolCreationTimeout, null)
    {
    }

    /// <summary>Creates a manager with an optional policy for interactive authentication.</summary>
    /// <remarks>The original three-argument constructor preserves existing source and binary behavior.</remarks>
    /// <param name="loggerFactory">Optional logger factory.</param>
    /// <param name="loadProfilesAsync">Optional profile loader; defaults to the profile store.</param>
    /// <param name="poolCreationTimeout">Optional timeout for creating a cached pool.</param>
    /// <param name="beforeInteractiveAuth">Policy for InteractiveBrowser fallback after silent authentication fails;
    /// other providers, including DeviceCode, do not use it. Null preserves the provider default.</param>
    public DaemonConnectionPoolManager(
        ILoggerFactory? loggerFactory,
        Func<CancellationToken, Task<ProfileCollection>>? loadProfilesAsync,
        TimeSpan? poolCreationTimeout,
        Func<Action<DeviceCodeInfo>?, PreAuthDialogResult>? beforeInteractiveAuth)
    {
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _loadProfilesAsync = loadProfilesAsync ?? DefaultLoadProfilesAsync;
        _poolCreationTimeout = poolCreationTimeout ?? DefaultPoolCreationTimeout;
        _beforeInteractiveAuth = beforeInteractiveAuth;
    }

    /// <summary>
    /// Default profile loader using ProfileStore.
    /// </summary>
    private static async Task<ProfileCollection> DefaultLoadProfilesAsync(CancellationToken cancellationToken)
    {
        await using var provider = ProfileServiceFactory.CreateLocalProvider();
        var store = provider.GetRequiredService<ProfileStore>();
        return await store.LoadAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The <paramref name="deviceCodeCallback"/> is captured by the first caller for a given cache key.
    /// Subsequent callers awaiting the same pool creation will use the first caller's callback.
    /// This is acceptable because all callers for the same profile+environment combination should
    /// receive identical device code notifications.
    /// </remarks>
    public async Task<IDataverseConnectionPool> GetOrCreatePoolAsync(
        IReadOnlyList<string> profileNames,
        string environmentUrl,
        Action<DeviceCodeInfo>? deviceCodeCallback = null,
        CancellationToken cancellationToken = default)
    {
        var entry = await GetOrCreateEntryAsync(profileNames, environmentUrl, deviceCodeCallback, cancellationToken)
            .ConfigureAwait(false);
        return entry.Pool;
    }

    /// <inheritdoc/>
    public async Task<IServiceProvider> GetOrCreateServiceProviderAsync(
        IReadOnlyList<string> profileNames,
        string environmentUrl,
        Action<DeviceCodeInfo>? deviceCodeCallback = null,
        CancellationToken cancellationToken = default)
    {
        var entry = await GetOrCreateEntryAsync(profileNames, environmentUrl, deviceCodeCallback, cancellationToken)
            .ConfigureAwait(false);
        return entry.ServiceProvider;
    }

    /// <inheritdoc/>
    public async Task<IServiceProvider> GetOrCreateCapturedServiceProviderAsync(
        AuthProfile profileSnapshot,
        string environmentUrl,
        Action<DeviceCodeInfo>? deviceCodeCallback = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profileSnapshot);
        var snapshot = profileSnapshot.Clone();
        // Aliases preserve normal invalidation; the identity prevents cache reuse by
        // a different principal that acquires the same name/index.
        var cacheIdentities = new[]
        {
            snapshot.Name ?? snapshot.DisplayIdentifier,
            snapshot.Index.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "identity:" + RpcProfileIdentity.Create(snapshot)
        };
        var entry = await GetOrCreateEntryAsync(cacheIdentities, environmentUrl,
            deviceCodeCallback, cancellationToken, new[] { snapshot }).ConfigureAwait(false);
        return entry.ServiceProvider;
    }

    /// <summary>
    /// Core implementation that gets or creates a cached pool entry, shared by the public methods.
    /// </summary>
    private async Task<CachedPoolEntry> GetOrCreateEntryAsync(
        IReadOnlyList<string> profileNames,
        string environmentUrl,
        Action<DeviceCodeInfo>? deviceCodeCallback,
        CancellationToken cancellationToken,
        IReadOnlyList<AuthProfile>? profileSnapshots = null)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        if (profileNames == null || profileNames.Count == 0)
        {
            throw new ArgumentException("At least one profile name is required.", nameof(profileNames));
        }

        if (string.IsNullOrWhiteSpace(environmentUrl))
        {
            throw new ArgumentException("Environment URL is required.", nameof(environmentUrl));
        }

        var cacheKey = GenerateCacheKey(profileNames, environmentUrl);

        // Use Lazy<Task<T>> pattern to prevent duplicate creation races
        // Note: CancellationToken.None is passed to CreatePoolEntryAsync because the Lazy<Task<>>
        // caches the result - we don't want the first caller's token to affect subsequent callers.
        var lazyEntry = _pools.GetOrAdd(cacheKey, _ => new Lazy<Task<CachedPoolEntry>>(
            () => CreatePoolEntryAsync(profileNames, environmentUrl, deviceCodeCallback, CancellationToken.None, profileSnapshots),
            LazyThreadSafetyMode.ExecutionAndPublication));

        // Add timeout wrapper to prevent indefinite blocking (e.g., device code flow)
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_poolCreationTimeout);

        try
        {
            return await lazyEntry.Value.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Our timeout fired, not caller's cancellation
            // Remove failed entry so next caller can retry
            _pools.TryRemove(cacheKey, out _);
            throw new TimeoutException($"Pool creation timed out after {_poolCreationTimeout.TotalSeconds} seconds for key: {cacheKey}");
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Pool creation failed - remove the failed entry so next caller can retry
            _pools.TryRemove(cacheKey, out _);
            throw;
        }
    }

    /// <inheritdoc/>
    public void InvalidateProfile(string profileName)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        if (string.IsNullOrWhiteSpace(profileName))
        {
            return;
        }

        // Snapshot keys to avoid enumeration during concurrent modification.
        // Race window is small: entries added after snapshot but before removal
        // will use old pool briefly until next invalidation. This is acceptable
        // since profile invalidation typically follows profile modification.
        var keysToRemove = _pools.Keys
            .Where(key => KeyContainsProfile(key, profileName))
            .ToList();

        foreach (var key in keysToRemove)
        {
            if (_pools.TryRemove(key, out var lazyEntry))
            {
                // Track disposal task for awaiting on shutdown
                _disposalTasks.Add(DisposeEntryAsync(lazyEntry).AsTask());
            }
        }
    }

    /// <inheritdoc/>
    public void InvalidateEnvironment(string environmentUrl)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        if (string.IsNullOrWhiteSpace(environmentUrl))
        {
            return;
        }

        var normalizedUrl = NormalizeUrl(environmentUrl);
        var keysToRemove = _pools.Keys
            .Where(key => key.EndsWith($"|{normalizedUrl}", StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var key in keysToRemove)
        {
            if (_pools.TryRemove(key, out var lazyEntry))
            {
                // Track disposal task for awaiting on shutdown
                _disposalTasks.Add(DisposeEntryAsync(lazyEntry).AsTask());
            }
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Dispose all active pools
        var entries = _pools.Values.ToList();
        _pools.Clear();

        foreach (var lazyEntry in entries)
        {
            await DisposeEntryAsync(lazyEntry).ConfigureAwait(false);
        }

        // Await any pending background disposals from invalidation calls
        var pendingDisposals = _disposalTasks.ToArray();
        if (pendingDisposals.Length > 0)
        {
            try
            {
                await Task.WhenAll(pendingDisposals).ConfigureAwait(false);
            }
            catch
            {
                // Ignore disposal errors during shutdown
            }
        }
    }

    /// <summary>
    /// Generates a cache key from profile names and environment URL.
    /// Profile names are sorted for consistent keying regardless of order.
    /// </summary>
    /// <param name="profileNames">The profile names to include in the key.</param>
    /// <param name="environmentUrl">The environment URL to include in the key.</param>
    /// <returns>A normalized cache key.</returns>
    internal static string GenerateCacheKey(IReadOnlyList<string> profileNames, string environmentUrl)
    {
        var sortedProfiles = string.Join(",", profileNames.OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
        var normalizedUrl = NormalizeUrl(environmentUrl);
        return $"{sortedProfiles}|{normalizedUrl}";
    }

    /// <summary>
    /// Normalizes a URL for consistent cache key generation.
    /// </summary>
    private static string NormalizeUrl(string url)
    {
        return url.TrimEnd('/').ToLowerInvariant();
    }

    /// <summary>
    /// Checks if a cache key contains a specific profile name.
    /// </summary>
    private static bool KeyContainsProfile(string key, string profileName)
    {
        var pipeIndex = key.IndexOf('|');
        if (pipeIndex < 0)
        {
            return false;
        }

        var profilesPart = key[..pipeIndex];
        var profiles = profilesPart.Split(',');
        return profiles.Any(p => p.Equals(profileName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Creates a new pool entry for the given profiles and environment.
    /// </summary>
    private async Task<CachedPoolEntry> CreatePoolEntryAsync(
        IReadOnlyList<string> profileNames,
        string environmentUrl,
        Action<DeviceCodeInfo>? deviceCodeCallback,
        CancellationToken cancellationToken,
        IReadOnlyList<AuthProfile>? profileSnapshots = null)
    {
        var collection = profileSnapshots is null
            ? await _loadProfilesAsync(cancellationToken).ConfigureAwait(false)
            : null;
        var credentialStore = new NativeCredentialStore();

        // Create connection sources for each profile
        var sources = new List<IConnectionSource>();
        try
        {
            AuthProfile? firstProfile = null;
            var resolvedProfiles = profileSnapshots ?? profileNames.Select(profileName =>
                collection!.GetByNameOrIndex(profileName)?.Clone()
                    ?? throw new InvalidOperationException($"Profile '{profileName}' not found.")).ToArray();
            foreach (var profile in resolvedProfiles)
            {
                firstProfile ??= profile;

                var source = CreateConnectionSource(profile, environmentUrl, deviceCodeCallback, credentialStore);

                var adapter = new ProfileConnectionSourceAdapter(source);
                sources.Add(adapter);
            }

            // Guard: profileNames is always non-empty (validated by caller), but be explicit
            if (firstProfile == null)
                throw new InvalidOperationException("No profiles provided for pool creation.");

            // Build service provider with pool
            var serviceProvider = CreateProviderFromSources(
                sources.ToArray(),
                credentialStore,
                firstProfile,
                environmentUrl);

            var pool = serviceProvider.GetRequiredService<IDataverseConnectionPool>();

            return new CachedPoolEntry
            {
                ServiceProvider = serviceProvider,
                Pool = pool,
                ProfileNames = profileNames.ToHashSet(StringComparer.OrdinalIgnoreCase),
                EnvironmentUrl = environmentUrl,
                CredentialStore = credentialStore
            };
        }
        catch
        {
            // Cleanup on failure
            foreach (var source in sources)
            {
                source.Dispose();
            }
            credentialStore.Dispose();
            throw;
        }
    }

    internal ProfileConnectionSource CreateConnectionSource(AuthProfile profile, string environmentUrl,
        Action<DeviceCodeInfo>? deviceCodeCallback, ISecureCredentialStore credentialStore)
        => new(profile, environmentUrl, maxPoolSize: MaxPoolSizePerProfile,
            deviceCodeCallback: deviceCodeCallback, beforeInteractiveAuth: _beforeInteractiveAuth,
            environmentDisplayName: null, credentialStore: credentialStore);

    /// <summary>
    /// Creates a service provider from connection sources.
    /// This is similar to ProfileServiceFactory.CreateProviderFromSources but simplified for daemon use.
    /// </summary>
    /// <remarks>Internal for testability — allows unit tests to verify DI registrations.</remarks>
    internal ServiceProvider CreateProviderFromSources(
        IConnectionSource[] sources,
        ISecureCredentialStore credentialStore,
        AuthProfile profile,
        string environmentUrl)
    {
        var services = new ServiceCollection();

        // Configure minimal logging for daemon
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Information);
            builder.AddProvider(new LoggerFactoryProvider(_loggerFactory));
        });

        // Register credential store for disposal with service provider
        services.AddSingleton<ISecureCredentialStore>(credentialStore);

        var dataverseOptions = new DataverseOptions();
        services.AddSingleton<IOptions<DataverseOptions>>(new OptionsWrapper<DataverseOptions>(dataverseOptions));

        var poolOptions = new ConnectionPoolOptions
        {
            Enabled = true,
            DisableAffinityCookie = true
        };

        // Register shared Dataverse infrastructure services (IThrottleTracker, IBulkOperationExecutor,
        // IMetadataQueryService, IQueryExecutor, ICachedMetadataProvider, SchemaValidator).
        services.RegisterDataverseServices();

        // Register CLI application services: IShakedownGuard (+ its env/fs/clock dependencies), plus
        // every domain service relocated out of PPDS.Dataverse (IPluginTraceService, ISolutionService,
        // IWebResourceService, etc.) AND the CLI-hosted services (IPluginRegistrationService,
        // IServiceEndpointService, ICustomApiService, IDataProviderService, ISqlQueryService).
        // NOTE: AddCliApplicationServices also registers ITdsQueryExecutor via a factory that reads
        // ResolvedConnectionInfo from DI; the daemon uses a different auth pathway (the `credentialStore`
        // captured in this closure), so we override that registration *after* AddCliApplicationServices
        // with the daemon-specific one below.
        services.AddCliApplicationServices();

        // TDS Endpoint executor — per-environment, uses same auth as connection pool
        // (Overrides the default registration from AddCliApplicationServices which expects
        // ResolvedConnectionInfo in DI — not available in the daemon's per-profile container.)
        services.AddSingleton<ITdsQueryExecutor>(sp =>
            TdsQueryExecutorFactory.Create(
                profile,
                environmentUrl,
                credentialStore,
                sp.GetService<ILogger<TdsQueryExecutor>>()));

        // Connection service — Power Apps Admin API for connection-reference enrichment.
        // Overrides the AddCliApplicationServices registration that requires ResolvedConnectionInfo
        // (not available in the daemon's per-profile container). Skipped when the environment ID
        // is absent (direct-URL connections or profiles set before Global Discovery); those callers
        // catch the InvalidOperationException from GetRequiredService and gracefully degrade to
        // unenriched results — see connectionReferences/list and connectionReferences/get handlers.
        // The saved environment ID belongs to the saved URL only: a provider built for any other URL
        // gets no connection service, so it never answers with another environment's connections (#1827).
        var savedEnvironment = profile.Environment;
        var environmentId = savedEnvironment is not null && !string.IsNullOrWhiteSpace(savedEnvironment.Url)
            && string.Equals(NormalizeUrl(savedEnvironment.Url), NormalizeUrl(environmentUrl), StringComparison.Ordinal)
            ? savedEnvironment.EnvironmentId
            : null;
        if (string.IsNullOrEmpty(environmentId))
        {
            // Drop the CLI registration as well, so the provider holds no connection service at all.
            Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions
                .RemoveAll<IConnectionService>(services);
        }
        else
        {
            services.AddTransient<IConnectionService>(sp =>
            {
                var logger = sp.GetRequiredService<ILogger<ConnectionService>>();
                IPowerPlatformTokenProvider tokenProvider;
                if (profile.AuthMethod == AuthMethod.ClientSecret &&
                    !string.IsNullOrEmpty(profile.ApplicationId))
                {
                    // DI factory delegates are synchronous; GetAsync is safe here because
                    // credential store uses file I/O, not network calls.
#pragma warning disable PPDS012 // Sync-over-async: DI factory cannot be async
                    var storedCredential = credentialStore.GetAsync(profile.ApplicationId).GetAwaiter().GetResult();
#pragma warning restore PPDS012
                    tokenProvider = PowerPlatformTokenProvider.FromProfileWithSecret(
                        profile, storedCredential?.ClientSecret ?? "");
                }
                else
                {
                    tokenProvider = PowerPlatformTokenProvider.FromProfile(profile);
                }
                return new ConnectionService(tokenProvider, profile.Cloud, environmentId, logger);
            });
        }

        // Connection pool with factory delegate
        services.AddSingleton<IDataverseConnectionPool>(sp =>
            PoolFactory is not null
                ? PoolFactory(sources)
                : new DataverseConnectionPool(
                    sources,
                    sp.GetRequiredService<IThrottleTracker>(),
                    poolOptions,
                    sp.GetRequiredService<ILogger<DataverseConnectionPool>>()));

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Disposes a lazy pool entry if it has been created.
    /// </summary>
    private static async ValueTask DisposeEntryAsync(Lazy<Task<CachedPoolEntry>> lazyEntry)
    {
        if (!lazyEntry.IsValueCreated)
        {
            return;
        }

        try
        {
            var entry = await lazyEntry.Value.ConfigureAwait(false);
            await entry.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore disposal errors
        }
    }

    /// <summary>
    /// Holds a cached pool entry with its associated service provider.
    /// </summary>
    private sealed class CachedPoolEntry : IAsyncDisposable
    {
        public required ServiceProvider ServiceProvider { get; init; }
        public required IDataverseConnectionPool Pool { get; init; }
        public required IReadOnlySet<string> ProfileNames { get; init; }
        public required string EnvironmentUrl { get; init; }
        public required ISecureCredentialStore CredentialStore { get; init; }
        public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

        public async ValueTask DisposeAsync()
        {
            await ServiceProvider.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Simple logger provider that wraps an existing ILoggerFactory.
    /// </summary>
    private sealed class LoggerFactoryProvider : ILoggerProvider
    {
        private readonly ILoggerFactory _factory;

        public LoggerFactoryProvider(ILoggerFactory factory)
        {
            _factory = factory;
        }

        public ILogger CreateLogger(string categoryName) => _factory.CreateLogger(categoryName);

        public void Dispose()
        {
            // Don't dispose the factory - it's owned externally
        }
    }
}
