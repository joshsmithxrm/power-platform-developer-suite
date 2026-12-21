using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Dataverse.Pooling;

namespace PPDS.Cli.Infrastructure;

/// <summary>
/// Manages cached connection pools for the daemon, keyed by each profile's authentication identity
/// plus the environment. Pools are long-lived and reused across RPC calls.
/// </summary>
public interface IDaemonConnectionPoolManager : IAsyncDisposable
{
    /// <summary>
    /// Gets or creates a connection pool for the given profiles and environment.
    /// The names are resolved against the stored profiles on every call; the pool is selected by the
    /// resolved profiles' identity, never by the name, and pools for identities no stored profile has
    /// any more are disposed.
    /// </summary>
    /// <param name="profileNames">List of profile names or indexes (for multi-profile pooling). Order does not matter.</param>
    /// <param name="environmentUrl">Environment URL (will be normalized).</param>
    /// <param name="deviceCodeCallback">Optional callback for device code flow.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A cached connection pool.</returns>
    Task<IDataverseConnectionPool> GetOrCreatePoolAsync(
        IReadOnlyList<string> profileNames,
        string environmentUrl,
        Action<DeviceCodeInfo>? deviceCodeCallback = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets or creates a cached service provider for the given profiles and environment, resolved and
    /// keyed as for <see cref="GetOrCreatePoolAsync"/>.
    /// The returned provider contains all Dataverse services (IQueryExecutor, ICachedMetadataProvider,
    /// ISolutionService, IDataverseConnectionPool, etc.) and is long-lived — do NOT dispose it.
    /// </summary>
    /// <param name="profileNames">List of profile names (for multi-profile pooling). Order does not matter.</param>
    /// <param name="environmentUrl">Environment URL (will be normalized).</param>
    /// <param name="deviceCodeCallback">Optional callback for device code flow.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A cached service provider. Caller must NOT dispose it.</returns>
    Task<IServiceProvider> GetOrCreateServiceProviderAsync(
        IReadOnlyList<string> profileNames,
        string environmentUrl,
        Action<DeviceCodeInfo>? deviceCodeCallback = null,
        CancellationToken cancellationToken = default);

    /// <summary>Verifies the selected snapshot still belongs to a stored identity before using its pool.</summary>
    Task<IServiceProvider> GetOrCreateCurrentServiceProviderAsync(
        AuthProfile profileSnapshot, string environmentUrl,
        Action<DeviceCodeInfo>? deviceCodeCallback = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("The manager cannot verify current profile membership.");

    /// <summary>
    /// Gets a provider bound to an already-resolved profile snapshot. The manager
    /// must clone it before awaiting and must not re-resolve its mutable name/index.
    /// </summary>
    Task<IServiceProvider> GetOrCreateCapturedServiceProviderAsync(
        AuthProfile profileSnapshot,
        string environmentUrl,
        Action<DeviceCodeInfo>? deviceCodeCallback = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Disposes all pools that have been requested under the specified profile name or index, or
    /// were built for a profile that had that name or index.
    /// Call after profile is modified, renamed or deleted.
    /// </summary>
    /// <param name="profileName">The profile name or index to invalidate.</param>
    void InvalidateProfile(string profileName);

    /// <summary>
    /// Invalidates all pools for a specific environment.
    /// </summary>
    /// <param name="environmentUrl">The environment URL to invalidate.</param>
    void InvalidateEnvironment(string environmentUrl);
}
