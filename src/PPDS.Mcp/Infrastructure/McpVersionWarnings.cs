using PPDS.Cli.Infrastructure;
using PPDS.Cli.Services.UpdateCheck;

namespace PPDS.Mcp.Infrastructure;

/// <summary>
/// Tells the user that nuget.org has a warning for the installed version of the server. stdout belongs to the protocol,
/// so the warning goes to stderr, which clients keep in a log, and in the server's instructions, which clients give to
/// their agent.
/// </summary>
internal sealed class McpVersionWarnings
{
    private const string AfterUpdate = "close the MCP client first and start it again afterwards";

    private readonly IVersionWarningService _service;
    private readonly InstallLocation _install;
    private VersionWarning? _shown;

    /// <param name="service">Finds the warning; null for the running server's version.</param>
    /// <param name="install">How the server is installed; null to find out.</param>
    public McpVersionWarnings(IVersionWarningService? service = null, InstallLocation? install = null)
    {
        _service = service
            ?? new VersionWarningService(InstallLocation.McpPackageId, ServerVersion.Resolve(typeof(ServerVersion).Assembly));
        _install = install ?? InstallLocation.Current(InstallLocation.McpPackageId);
    }

    /// <summary>Writes the last known warning to stderr and returns it for the server's instructions, or null without one.</summary>
    public string? ShowLastKnown()
    {
        _shown = _service.GetLastKnown();
        if (_shown is null)
            return null;

        VersionWarningNotice.Write(_shown, _install, AfterUpdate);
        return VersionWarningNotice.ForAgent(_shown, _install, AfterUpdate);
    }

    /// <summary>
    /// Looks for a new warning when the last check is older than a day. One found on this run goes to stderr now, and to
    /// the agent from the next start.
    /// </summary>
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (await _service.RefreshIfStaleAsync(cancellationToken).ConfigureAwait(false) is { } warning && _shown is null)
                VersionWarningNotice.Write(warning, _install, AfterUpdate);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The server stops before the check is done; the next start asks again.
        }
    }
}
