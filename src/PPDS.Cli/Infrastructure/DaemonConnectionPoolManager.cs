using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Environment;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
/// Manages cached connection pools for the daemon, keyed by the authentication identity of each
/// profile plus the environment URL. Pools are long-lived and reused across RPC calls.
/// </summary>
/// <remarks>
/// A profile's name and index are aliases, not identity: a name can be deleted and re-created for
/// another principal, and an index can be reused. Every name-addressed request therefore resolves
/// the profile from the profile file as it is now, keys the pool by that profile's identity, and
/// disposes any cached pool whose identity no longer belongs to a stored profile.
/// </remarks>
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

    private readonly object _cacheGate = new();
    // Serialize observation and publication, never authentication or use of a rented client.
    private readonly SemaphoreSlim _selectionGate = new(1, 1);
    private readonly HashSet<PoolSlot> _pools = new();
    private readonly List<Task> _disposalTasks = new();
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
    /// Default profile loader using ProfileStore. A new store is used on each call so the profile
    /// file is read as it is now, including changes made by another process (CLI or TUI).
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
    public async Task<IServiceProvider> GetOrCreateCurrentServiceProviderAsync(
        AuthProfile profileSnapshot, string environmentUrl,
        Action<DeviceCodeInfo>? deviceCodeCallback = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profileSnapshot);
        var snapshot = profileSnapshot.Clone();
        var entry = await GetOrCreateEntryAsync([snapshot.Name ?? snapshot.DisplayIdentifier], environmentUrl,
            deviceCodeCallback, cancellationToken, [snapshot], verifyCurrent: true).ConfigureAwait(false);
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
        var entry = await GetOrCreateEntryAsync(new[] { snapshot.Name ?? snapshot.DisplayIdentifier }, environmentUrl,
            deviceCodeCallback, cancellationToken, new[] { snapshot }).ConfigureAwait(false);
        return entry.ServiceProvider;
    }

    /// <summary>
    /// Core implementation that gets or creates a cached pool entry, shared by the public methods.
    /// </summary>
    /// <remarks>
    /// Without <paramref name="profileSnapshots"/>, the profiles are resolved by name or index from the
    /// profile file as it is now, and cached pools whose identity no longer belongs to any stored profile
    /// are disposed first. The pool is keyed by, and built from, exactly the resolved snapshots, so a
    /// profile changing while its pool is being built cannot put the new identity's key on the old pool.
    /// </remarks>
    private async Task<CachedPoolEntry> GetOrCreateEntryAsync(
        IReadOnlyList<string> profileNames,
        string environmentUrl,
        Action<DeviceCodeInfo>? deviceCodeCallback,
        CancellationToken cancellationToken,
        IReadOnlyList<AuthProfile>? profileSnapshots = null, bool verifyCurrent = false)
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

        // Add timeout wrapper to prevent indefinite blocking (e.g., device code flow)
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_poolCreationTimeout);

        string? cacheKey = null;
        PoolSlot? slot = null;
        try
        {
            bool observeStore = profileSnapshots is null || verifyCurrent;
            if (observeStore)
                await _selectionGate.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            try
            {
                ProfileCollection? current = null;
                if (observeStore)
                    current = await _loadProfilesAsync(timeoutCts.Token).ConfigureAwait(false);

                var observed = (current?.All ?? profileSnapshots!)
                    .SelectMany(GetAcceptedFingerprints).ToLookup(member => member.Accepted);
                lock (_cacheGate)
                {
                    ObjectDisposedException.ThrowIf(_disposed != 0, this);
                    timeoutCts.Token.ThrowIfCancellationRequested();
                    RefreshPools(observed, retireMissing: observeStore);

                    var profiles = profileSnapshots ?? profileNames.Select(name =>
                        current!.GetByNameOrIndex(name)?.Clone()
                            ?? throw new InvalidOperationException($"Profile '{name}' not found.")).ToArray();
                    if (verifyCurrent)
                    {
                        var matches = observed[CreateConnectionFingerprint(profiles[0])].Take(2).ToArray();
                        if (matches.Length != 1)
                            throw new RpcException(ErrorCodes.Auth.ProfileNotFound,
                                "The selected profile changed or is ambiguous. Resolve the profile again.");

                        // Preserve the caller's environment snapshot while binding authentication to the recorded account.
                        profiles[0].HomeAccountId = matches[0].HomeAccountId;
                    }
                    var fingerprints = profiles.Select(CreateConnectionFingerprint).ToArray();

                    cacheKey = GenerateCacheKey(fingerprints, environmentUrl);
                    slot = _pools.FirstOrDefault(existing => existing.Key == cacheKey);
                    if (slot is null)
                    {
                        slot = new PoolSlot(fingerprints, cacheKey, environmentUrl,
                            Task.Run(() => CreatePoolEntry(profiles, environmentUrl, deviceCodeCallback)));
                        _pools.Add(slot);
                    }

                    slot.AddAliases(profileNames);
                    foreach (var profile in profiles)
                        slot.AddAliases([profile.Name ?? profile.DisplayIdentifier,
                            profile.Index.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
                }
            }
            finally
            {
                if (observeStore) _selectionGate.Release();
            }

            var entry = await slot.Entry.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            lock (_cacheGate)
            {
                if (!_pools.Contains(slot))
                    throw new RpcException(ErrorCodes.Auth.ProfileNotFound,
                        "The pool was retired while the request was waiting. Resolve the profile again.");
            }
            return entry;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Our timeout fired, not caller's cancellation
            // Remove failed entry so next caller can retry
            RemoveSlot(slot);
            throw new TimeoutException($"Pool creation timed out after {_poolCreationTimeout.TotalSeconds} seconds for key: {cacheKey ?? "(profiles not loaded)"}");
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Pool creation failed - remove the failed entry so next caller can retry
            RemoveSlot(slot);
            throw;
        }
    }

    /// <summary>
    /// Removes exactly the given slot (not a newer one that replaced it under the same key).
    /// </summary>
    private void RemoveSlot(PoolSlot? slot)
    {
        if (slot is not null)
        {
            lock (_cacheGate) RemoveAndDispose(slot);
        }
    }

    /// <summary>
    /// Disposes every cached pool built for an identity that no stored profile has any more: the
    /// profile was deleted (here or by another process), re-created, or its identity changed.
    /// </summary>
    private void RefreshPools(ILookup<string, ObservedMember> observed, bool retireMissing)
    {
        foreach (var slot in _pools.ToArray())
        {
            for (int i = 0; i < slot.Fingerprints.Length; i++)
            {
                var prior = slot.Fingerprints[i];
                var matches = observed[prior];
                if (matches.Any(member => member.Current == prior))
                    continue;

                var replacements = matches.Select(member => member.Current).Distinct().Take(2).ToArray();
                if (replacements.Length == 1)
                    slot.RecordIdentity(i, replacements[0]);
                else if (retireMissing)
                {
                    RemoveAndDispose(slot);
                    break;
                }
            }
        }
    }

    private void RemoveAndDispose(PoolSlot slot)
    {
        if (_pools.Remove(slot))
        {
            // Track disposal task for awaiting on shutdown
            _disposalTasks.RemoveAll(task => task.IsCompleted);
            _disposalTasks.Add(Task.Run(() => DisposeEntryAsync(slot.Entry)));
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

        lock (_cacheGate)
        {
            foreach (var slot in _pools.ToArray())
                if (slot.HasAlias(profileName))
                    RemoveAndDispose(slot);
        }
    }

    /// <inheritdoc/>
    public void InvalidateEnvironment(string environmentUrl)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var normalizedUrl = EnvironmentConfirmationService.NormalizeOrganizationUrl(environmentUrl);
        if (normalizedUrl is null) return;

        lock (_cacheGate)
        {
            foreach (var slot in _pools.ToArray())
                if (slot.EnvironmentUrl == normalizedUrl)
                    RemoveAndDispose(slot);
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        Task[] pending;
        lock (_cacheGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            foreach (var slot in _pools.ToArray())
                RemoveAndDispose(slot);
            pending = _disposalTasks.ToArray();
        }
        await Task.WhenAll(pending).ConfigureAwait(false);
    }

    /// <summary>
    /// Generates a cache key from profile connection fingerprints and environment URL.
    /// Fingerprints are sorted for consistent keying regardless of order.
    /// </summary>
    /// <param name="profileFingerprints">The fingerprints (see <see cref="CreateConnectionFingerprint"/>) to include in the key.</param>
    /// <param name="environmentUrl">The environment URL to include in the key.</param>
    /// <returns>A normalized cache key.</returns>
    internal static string GenerateCacheKey(IReadOnlyList<string> profileFingerprints, string environmentUrl)
    {
        var sortedProfiles = string.Join(",", profileFingerprints.OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
        var normalizedUrl = EnvironmentConfirmationService.NormalizeConnectionUrl(environmentUrl);
        return $"{sortedProfiles}|{normalizedUrl}";
    }

    /// <summary>
    /// Returns an opaque, non-secret fingerprint of everything in a profile that decides which
    /// principal a pool authenticates as: the authentication identity (method, cloud, tenant, user,
    /// object, application, account and creation time) and the certificate reference. Name and index
    /// are excluded because they are aliases that can be reused by another principal; secrets and
    /// tokens are never read or hashed.
    /// </summary>
    internal static string CreateConnectionFingerprint(AuthProfile profile)
        => Fingerprint(profile, RpcProfileIdentity.Create(profile));

    private sealed record ObservedMember(string? HomeAccountId, string Accepted, string Current);

    internal static string? MatchConnectionFingerprint(AuthProfile profile, string fingerprint)
        => GetAcceptedFingerprints(profile).FirstOrDefault(member => member.Accepted == fingerprint)?.Current;

    private static IEnumerable<ObservedMember> GetAcceptedFingerprints(AuthProfile profile)
    {
        string? current = null;
        foreach (var identity in RpcProfileIdentity.AcceptedIdentities(profile))
        {
            var fingerprint = Fingerprint(profile, identity);
            current ??= fingerprint;
            yield return new ObservedMember(profile.HomeAccountId, fingerprint, current);
        }
    }

    private static string Fingerprint(AuthProfile profile, string identity)
    {
        var fields = new[]
        {
            identity,
            profile.CertificatePath, profile.CertificateThumbprint,
            profile.CertificateStoreName, profile.CertificateStoreLocation
        };
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(fields))))
            .ToLowerInvariant();
    }

    /// <summary>
    /// Creates a new pool entry for the given resolved profiles and environment.
    /// </summary>
    private CachedPoolEntry CreatePoolEntry(
        IReadOnlyList<AuthProfile> resolvedProfiles,
        string environmentUrl,
        Action<DeviceCodeInfo>? deviceCodeCallback)
    {
        var credentialStore = new NativeCredentialStore();

        // Create connection sources for each profile
        var sources = new List<IConnectionSource>();
        try
        {
            AuthProfile? firstProfile = null;
            foreach (var profile in resolvedProfiles)
            {
                firstProfile ??= profile;

                var source = CreateConnectionSource(profile, environmentUrl, deviceCodeCallback, credentialStore);

                var adapter = new ProfileConnectionSourceAdapter(source);
                sources.Add(adapter);
            }

            // Guard: resolvedProfiles is always non-empty (validated by caller), but be explicit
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

        // Connection service — Power Apps Admin API, addressed by environment ID. Overrides the
        // AddCliApplicationServices registration that requires ResolvedConnectionInfo. The saved ID
        // belongs to the saved URL only, so a provider for any other URL (or a saved environment
        // without an ID) holds no connection service and can never read another environment's
        // connections (#1827). The daemon's connection methods do not use this registration: they
        // resolve the ID for the call's URL on every call (ConnectionTargetResolver).
        // RemoveAll is called fully qualified to keep this change out of the file's using block.
        var savedEnvironment = profile.Environment;
        var environmentId = savedEnvironment is not null && !string.IsNullOrWhiteSpace(savedEnvironment.Url)
            && EnvironmentConfirmationService.NormalizeOrganizationUrl(savedEnvironment.Url)
                == EnvironmentConfirmationService.NormalizeConnectionUrl(environmentUrl)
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
    /// Disposes a retired entry when its construction finishes.
    /// </summary>
    private static async Task DisposeEntryAsync(Task<CachedPoolEntry> creation)
    {
        try
        {
            var entry = await creation.ConfigureAwait(false);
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
        public required string EnvironmentUrl { get; init; }
        public required ISecureCredentialStore CredentialStore { get; init; }
        public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

        public async ValueTask DisposeAsync()
        {
            await ServiceProvider.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A cache slot: the pool being (or already) built, the identities it was built for, and the
    /// names and indexes it has been requested under (used only to find it for invalidation).
    /// </summary>
    private sealed class PoolSlot
    {
        private readonly HashSet<string> _aliases = new(StringComparer.OrdinalIgnoreCase);

        public PoolSlot(string[] fingerprints, string key, string environmentUrl, Task<CachedPoolEntry> entry)
        {
            EnvironmentUrl = EnvironmentConfirmationService.NormalizeConnectionUrl(environmentUrl);
            Key = key;
            Fingerprints = fingerprints;
            Entry = entry;
        }

        public string[] Fingerprints { get; }
        public string EnvironmentUrl { get; }
        public string Key { get; private set; }

        public void RecordIdentity(int index, string identity)
        {
            Fingerprints[index] = identity;
            Key = GenerateCacheKey(Fingerprints, EnvironmentUrl);
        }

        public Task<CachedPoolEntry> Entry { get; }

        public void AddAliases(IEnumerable<string> aliases)
        {
            foreach (var alias in aliases)
            {
                if (!string.IsNullOrWhiteSpace(alias))
                {
                    _aliases.Add(alias);
                }
            }
        }

        public bool HasAlias(string alias) => _aliases.Contains(alias);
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
