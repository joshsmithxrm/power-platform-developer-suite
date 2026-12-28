namespace PPDS.Cli.Services.UpdateCheck;

/// <summary>
/// Finds out whether nuget.org has a warning (a deprecation or known vulnerabilities) for the running version,
/// and keeps the last answer. It only informs: nothing here throws because of the network or the stored answer.
/// </summary>
public interface IVersionWarningService
{
    /// <summary>
    /// The last known warning for the running version, however old, or null when there is none. Reads one small file and
    /// never uses the network.
    /// </summary>
    VersionWarning? GetLastKnown();

    /// <summary>
    /// Asks nuget.org now and keeps the answer. <c>Checked</c> is false when it could not be asked;
    /// the last known answer then stays.
    /// </summary>
    Task<(bool Checked, VersionWarning? Warning)> CheckAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks nuget.org when the last answer is older than a day. Returns the warning when it asked and there is one, otherwise null.
    /// </summary>
    Task<VersionWarning?> RefreshIfStaleAsync(CancellationToken cancellationToken = default);
}
