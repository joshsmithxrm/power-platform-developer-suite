using PPDS.Cli.Services.UpdateCheck;

namespace PPDS.Cli.Infrastructure;

/// <summary>
/// Pure presentation logic for startup update notifications.
/// No file I/O, no cache knowledge — all data access is owned by <see cref="IUpdateCheckService"/>.
/// Track-based filtering for startup notifications happens here.
/// </summary>
public static class StartupUpdateNotifier
{
    // The artifact harness uses a command-first, explicitly quiet daemon. Guard the
    // entire startup diagnostics block before status-file/cache/network access.
    // A query argument containing "serve" must never select this special case.
    internal static bool IsQuietDaemon(string[] args) =>
        args.Length > 0 && string.Equals(args[0], "serve", StringComparison.OrdinalIgnoreCase)
        && !ShouldShow(args);

    /// <summary>
    /// Formats a human-readable update notification from a cached result.
    /// Applies track-based filtering: stable users see only stable updates at startup;
    /// pre-release users see both stable and pre-release.
    /// Returns <see langword="null"/> if no update is available or the result is null.
    /// </summary>
    public static string? FormatNotification(UpdateCheckResult? result)
    {
        if (result is null || !result.UpdateAvailable)
            return null;

        // Determine user's track from the installed version's SemVer label (shared decision)
        var isPreReleaseTrack = UpdateTrack.IsPreReleaseTrack(result.CurrentVersion);

        // Pre-release track user with both updates — two lines
        if (isPreReleaseTrack
            && result.StableUpdateAvailable && result.PreReleaseUpdateAvailable
            && result.LatestStableVersion is not null
            && result.LatestPreReleaseVersion is not null
            && result.UpdateCommand is not null
            && result.PreReleaseUpdateCommand is not null)
        {
            return $"Update available: {result.LatestStableVersion} (run: {result.UpdateCommand})\n"
                 + $"Pre-release available: {result.LatestPreReleaseVersion} (run: {result.PreReleaseUpdateCommand})";
        }

        // Stable track user: only show stable update (even if pre-release exists in data model).
        // A newer pre-release alone is never offered to a stable install.
        if (!isPreReleaseTrack)
        {
            return result.StableUpdateAvailable
                && result.LatestStableVersion is not null && result.UpdateCommand is not null
                ? $"Update available: {result.LatestStableVersion} (run: {result.UpdateCommand})"
                : null;
        }

        // Pre-release track, single update available
        if (result.StableUpdateAvailable && result.LatestStableVersion is not null
            && result.UpdateCommand is not null)
        {
            return $"Update available: {result.LatestStableVersion} (run: {result.UpdateCommand})";
        }

        if (result.PreReleaseUpdateAvailable && result.LatestPreReleaseVersion is not null)
        {
            var cmd = result.PreReleaseUpdateCommand ?? result.UpdateCommand;
            if (cmd is not null)
                return $"Update available: {result.LatestPreReleaseVersion} (run: {cmd})";
        }

        return null;
    }

    /// <summary>
    /// Returns <see langword="true"/> when the update notification should be shown.
    /// Returns <see langword="false"/> when <c>--quiet</c> or <c>-q</c> is present.
    /// Other suppression (--help, --version, version subcommand) is handled by
    /// Program.cs SkipVersionHeaderArgs — no duplication needed.
    /// </summary>
    public static bool ShouldShow(string[] args)
    {
        foreach (var arg in args)
        {
            if (string.Equals(arg, "--quiet", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "-q", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }
}
