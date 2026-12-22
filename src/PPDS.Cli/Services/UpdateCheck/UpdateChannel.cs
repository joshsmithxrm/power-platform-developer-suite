namespace PPDS.Cli.Services.UpdateCheck;

/// <summary>
/// Specifies which release track to target for self-update.
/// </summary>
public enum UpdateChannel
{
    /// <summary>Stay on current track (stable→stable, pre-release→pre-release).</summary>
    Current,

    /// <summary>Force update to latest stable version.</summary>
    Stable,

    /// <summary>Force update to latest pre-release version.</summary>
    PreRelease
}

/// <summary>
/// The version a self-update installs and whether it runs with <c>--prerelease</c>.
/// </summary>
/// <param name="UsePreRelease">Whether the update runs <c>dotnet tool update</c> with <c>--prerelease</c>.</param>
/// <param name="Version">The version the update is expected to install, or <see langword="null"/> when unknown.</param>
public sealed record UpdateTarget(bool UsePreRelease, string? Version);

/// <summary>
/// The one channel decision shared by the startup notice, the <c>ppds version --update</c>
/// confirmation and <see cref="IUpdateCheckService.UpdateAsync"/>. Pure: no I/O.
/// </summary>
/// <remarks>
/// The CLI's track comes from the installed version's SemVer pre-release label, not from the
/// parity of its minor number: the odd/even minor convention applies to the VS Code extension only
/// (docs/VERSIONING.md, 1.5). A version that cannot be parsed is treated as stable.
/// </remarks>
public static class UpdateTrack
{
    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="currentVersion"/> carries a SemVer
    /// pre-release label (for example <c>2.0.0-rc.1</c>); <see langword="false"/> for a stable
    /// version or one that cannot be parsed.
    /// </summary>
    public static bool IsPreReleaseTrack(string? currentVersion) =>
        NuGetVersion.TryParse(currentVersion, out var current) && current!.IsPreRelease;

    /// <summary>
    /// Selects what a self-update on <paramref name="channel"/> installs, or returns
    /// <see langword="null"/> when there is nothing to install on that channel.
    /// </summary>
    /// <remarks>
    /// <para><see cref="UpdateChannel.Current"/> on the stable track targets only a newer stable
    /// version; a newer pre-release alone is not offered. On the pre-release track it targets the
    /// highest newer version of either kind, which is what <c>dotnet tool update --prerelease</c> installs.</para>
    /// <para><see cref="UpdateChannel.Stable"/> and <see cref="UpdateChannel.PreRelease"/> switch
    /// track explicitly whenever any update exists: to the latest stable version, or to the highest
    /// version of either kind.</para>
    /// </remarks>
    public static UpdateTarget? SelectTarget(UpdateCheckResult result, UpdateChannel channel)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (channel == UpdateChannel.PreRelease)
        {
            return result.UpdateAvailable
                ? new UpdateTarget(true, Highest(result.LatestStableVersion, result.LatestPreReleaseVersion))
                : null;
        }

        // Stable, and any value outside the enum (as before this decision was shared).
        if (channel != UpdateChannel.Current)
            return result.UpdateAvailable ? new UpdateTarget(false, result.LatestStableVersion) : null;

        if (!IsPreReleaseTrack(result.CurrentVersion))
        {
            return result.StableUpdateAvailable
                ? new UpdateTarget(false, result.LatestStableVersion)
                : null;
        }

        if (!result.UpdateAvailable)
            return null;

        var stable = result.StableUpdateAvailable ? result.LatestStableVersion : null;
        var preRelease = result.PreReleaseUpdateAvailable ? result.LatestPreReleaseVersion : null;
        return new UpdateTarget(true, Highest(stable, preRelease));
    }

    private static string? Highest(string? a, string? b)
    {
        if (a is null) return b;
        if (b is null) return a;
        if (!NuGetVersion.TryParse(a, out var va) || !NuGetVersion.TryParse(b, out var vb))
            return b;
        return vb > va ? b : a;
    }
}
