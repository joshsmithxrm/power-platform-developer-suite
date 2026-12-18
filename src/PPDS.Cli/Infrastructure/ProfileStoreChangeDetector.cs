using System.Security.Cryptography;
using PPDS.Auth.Profiles;

namespace PPDS.Cli.Infrastructure;

/// <summary>
/// Lets a long-lived process (the RPC daemon) see profile changes made by another process.
/// </summary>
/// <remarks>
/// <see cref="ProfileStore"/> keeps the collection it loaded for the life of the store, so without this
/// the daemon would keep resolving profile names and default environments from the file as it was at
/// its first read, after the CLI or TUI had deleted, re-created or edited a profile. Before a request
/// resolves a profile, <see cref="RefreshIfChangedAsync"/> compares a hash of the profile file with the
/// one seen last time and clears the store's cache when the file changed, so the next load reads it again.
/// The file's content is hashed, never kept; it holds no secrets (those are in the credential store).
/// </remarks>
internal sealed class ProfileStoreChangeDetector
{
    private readonly object _gate = new();
    private bool _observed;
    private string? _lastStamp;

    /// <summary>
    /// Clears <paramref name="store"/>'s cached collection when its file changed since the last call.
    /// The first call clears it when the file exists, since the cache may predate that version.
    /// </summary>
    public async Task RefreshIfChangedAsync(ProfileStore store, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        var stamp = await ReadStampAsync(store.FilePath, cancellationToken).ConfigureAwait(false);

        lock (_gate)
        {
            var changed = _observed
                ? !string.Equals(stamp, _lastStamp, StringComparison.Ordinal)
                : stamp is not null;
            _observed = true;
            _lastStamp = stamp;
            if (!changed)
            {
                return;
            }
        }

        store.ClearCache();
    }

    private static async Task<string?> ReadStampAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            return Convert.ToHexString(SHA256.HashData(bytes));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Being written by another process, or unreadable: treat as changed so the store reloads
            // (and reports any real error) rather than serving the cached copy.
            return "unreadable:" + Guid.NewGuid().ToString("N");
        }
    }
}
