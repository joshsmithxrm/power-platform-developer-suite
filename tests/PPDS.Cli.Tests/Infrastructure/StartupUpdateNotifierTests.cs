using PPDS.Cli.Infrastructure;
using PPDS.Cli.Services.UpdateCheck;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure;

public sealed class StartupUpdateNotifierTests
{
    [Theory]
    [InlineData("serve", "--quiet", true)]
    [InlineData("serve", "-q", true)]
    [InlineData("serve", "--unrecognized", false)]
    [InlineData("query", "--quiet", false)]
    public void QuietDaemon_RequiresExplicitCommandAndQuietFlag(string command, string flag, bool expected)
    {
        Assert.Equal(expected, StartupUpdateNotifier.IsQuietDaemon(new[] { command, flag }));
    }

    [Fact]
    public void QuietDaemon_DoesNotMatchServeInsideOtherArguments()
    {
        Assert.False(StartupUpdateNotifier.IsQuietDaemon(new[] { "query", "sql", "serve", "--quiet" }));
        Assert.False(StartupUpdateNotifier.IsQuietDaemon(Array.Empty<string>()));
        Assert.False(StartupUpdateNotifier.IsQuietDaemon(new[] { "serve" }));
    }

    #region FormatNotification

    [Fact]
    public void FormatNotification_NullResult_ReturnsNull()
    {
        Assert.Null(StartupUpdateNotifier.FormatNotification(null));
    }

    [Fact]
    public void FormatNotification_NoUpdateAvailable_ReturnsNull()
    {
        var result = MakeResult(stableUpdate: false, preReleaseUpdate: false);
        Assert.Null(StartupUpdateNotifier.FormatNotification(result));
    }

    [Fact]
    public void FormatNotification_StableOnlyUpdate_ReturnsSingleLine()
    {
        var result = MakeResult(
            currentVersion: "0.4.0", // stable track
            stableUpdate: true,
            preReleaseUpdate: false,
            latestStable: "0.6.0",
            updateCommand: "dotnet tool update PPDS.Cli -g");

        var message = StartupUpdateNotifier.FormatNotification(result);

        Assert.NotNull(message);
        Assert.Contains("0.6.0", message);
        Assert.Contains("dotnet tool update PPDS.Cli -g", message);
        Assert.DoesNotContain("\n", message!.Trim());
    }

    [Fact]
    public void FormatNotification_StableUser_HidesPreRelease()
    {
        // Stable user (no pre-release label) should only see stable in startup notification
        var result = MakeResult(
            currentVersion: "0.4.0", // no pre-release label = stable track
            stableUpdate: true,
            preReleaseUpdate: true,
            latestStable: "0.6.0",
            latestPreRelease: "0.7.0-alpha.1",
            updateCommand: "dotnet tool update PPDS.Cli -g",
            preReleaseUpdateCommand: "dotnet tool update PPDS.Cli -g --prerelease");

        var message = StartupUpdateNotifier.FormatNotification(result);

        Assert.NotNull(message);
        Assert.Contains("0.6.0", message);
        // Stable user should NOT see pre-release in startup notification
        Assert.DoesNotContain("0.7.0-alpha.1", message);
        Assert.DoesNotContain("\n", message!.Trim());
    }

    [Fact]
    public void FormatNotification_PreReleaseUser_BothUpdatesAvailable_ReturnsTwoLines()
    {
        // Pre-release user (pre-release label) should see both
        var result = MakeResult(
            currentVersion: "0.5.0-beta.1", // pre-release label = pre-release track
            stableUpdate: true,
            preReleaseUpdate: true,
            latestStable: "0.6.0",
            latestPreRelease: "0.7.0-alpha.1",
            updateCommand: "dotnet tool update PPDS.Cli -g",
            preReleaseUpdateCommand: "dotnet tool update PPDS.Cli -g --prerelease");

        var message = StartupUpdateNotifier.FormatNotification(result);

        Assert.NotNull(message);
        var lines = message!.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Contains("0.6.0", lines[0]);
        Assert.Contains("0.7.0-alpha.1", lines[1]);
    }

    [Fact]
    public void FormatNotification_PreReleaseOnlyUpdate_ReturnsSingleLine()
    {
        var result = MakeResult(
            currentVersion: "0.5.0-beta.1",
            stableUpdate: false,
            preReleaseUpdate: true,
            latestPreRelease: "0.7.0-alpha.1",
            updateCommand: "dotnet tool update PPDS.Cli -g --prerelease");

        var message = StartupUpdateNotifier.FormatNotification(result);

        Assert.NotNull(message);
        Assert.Contains("0.7.0-alpha.1", message);
        Assert.DoesNotContain("\n", message!.Trim());
    }

    // #1744: the notice's track follows the installed version's SemVer label, not minor parity.
    // Each result comes from UpdateCheckService.CheckAsync over a fake NuGet index.

    [Theory]
    // Stable odd minor with a newer stable and a higher rc: stable line only (old rule: two lines).
    [InlineData("1.3.0", "1.3.0,1.4.0,2.0.0-rc.1", "Update available: 1.4.0 (run in your home folder: dotnet tool update PPDS.Cli -g)")]
    // Stable odd minor, only an rc is newer: no notice (old rule: offers the rc).
    [InlineData("1.3.0", "1.3.0,2.0.0-rc.1", null)]
    // Stable even minor, only an rc is newer: no notice (old code fell through and offered the rc).
    [InlineData("1.4.0", "1.4.0,2.0.0-rc.1", null)]
    // Stable even minor with a newer stable and an rc: stable line only (control: same under both rules).
    [InlineData("1.4.0", "1.4.0,1.6.0,2.0.0-rc.1", "Update available: 1.6.0 (run in your home folder: dotnet tool update PPDS.Cli -g)")]
    // Unknown installed version: stable-track fallback, the rc is not offered.
    [InlineData("not-a-version", "2.0.0-rc.1", null)]
    public async Task FormatNotification_StableInstall_NeverOffersPreRelease(
        string installed, string feed, string? expected)
    {
        var result = await CheckFromFeedAsync(installed, feed);

        Assert.Equal(expected, StartupUpdateNotifier.FormatNotification(result));
    }

    [Theory]
    // Pre-release even minor: both lines (old rule: stable track, stable line only).
    [InlineData("2.0.0-rc.1", "2.0.0-rc.1,2.0.0,2.2.0-rc.1", "2.0.0", "2.2.0-rc.1")]
    // Pre-release odd minor: both lines (control: same under both rules).
    [InlineData("1.5.0-rc.1", "1.5.0-rc.1,1.6.0,1.7.0-rc.1", "1.6.0", "1.7.0-rc.1")]
    public async Task FormatNotification_PreReleaseInstall_ShowsBothTracks(
        string installed, string feed, string stable, string preRelease)
    {
        var result = await CheckFromFeedAsync(installed, feed);

        var message = StartupUpdateNotifier.FormatNotification(result);

        Assert.Equal(
            $"Update available: {stable} (run in your home folder: dotnet tool update PPDS.Cli -g)\n"
            + $"Pre-release available: {preRelease} (run in your home folder: dotnet tool update PPDS.Cli -g --prerelease)",
            message);
    }

    [Theory]
    [InlineData("2.0.0-rc.1", "2.0.0-rc.1,2.0.0-rc.2", "2.0.0-rc.2")]
    [InlineData("1.5.0-rc.1", "1.5.0-rc.1,1.5.0-rc.2", "1.5.0-rc.2")]
    public async Task FormatNotification_PreReleaseInstall_OnlyPreReleaseNewer_OffersIt(
        string installed, string feed, string preRelease)
    {
        var result = await CheckFromFeedAsync(installed, feed);

        Assert.Equal(
            $"Update available: {preRelease} (run in your home folder: dotnet tool update PPDS.Cli -g --prerelease)",
            StartupUpdateNotifier.FormatNotification(result));
    }

    #endregion

    #region ShouldShow

    [Fact]
    public void ShouldShow_EmptyArgs_ReturnsTrue()
    {
        Assert.True(StartupUpdateNotifier.ShouldShow(Array.Empty<string>()));
    }

    [Fact]
    public void ShouldShow_NormalArgs_ReturnsTrue()
    {
        Assert.True(StartupUpdateNotifier.ShouldShow(new[] { "query", "sql" }));
    }

    [Fact]
    public void ShouldShow_QuietLong_ReturnsFalse()
    {
        Assert.False(StartupUpdateNotifier.ShouldShow(new[] { "--quiet" }));
    }

    [Fact]
    public void ShouldShow_QuietShort_ReturnsFalse()
    {
        Assert.False(StartupUpdateNotifier.ShouldShow(new[] { "-q" }));
    }

    [Fact]
    public void ShouldShow_HelpFlag_ReturnsTrue()
    {
        // --help suppression handled by Program.cs SkipVersionHeaderArgs, not ShouldShow
        Assert.True(StartupUpdateNotifier.ShouldShow(new[] { "--help" }));
    }

    [Fact]
    public void ShouldShow_QuietAmongOtherArgs_ReturnsFalse()
    {
        Assert.False(StartupUpdateNotifier.ShouldShow(new[] { "query", "sql", "--quiet" }));
    }

    #endregion

    #region Helpers

    /// <summary>Runs <see cref="UpdateCheckService.CheckAsync"/> against a fake NuGet index; no network.</summary>
    private static async Task<UpdateCheckResult?> CheckFromFeedAsync(string installed, string feed)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ppds-notifier-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var json = System.Text.Json.JsonSerializer.Serialize(new { versions = feed.Split(',') });
            using var handler = new FakeNuGetIndexHandler(json);
            var svc = new UpdateCheckService(handler, Path.Combine(dir, "update-check.json"));
            return await svc.CheckAsync(installed);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    private sealed class FakeNuGetIndexHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(CreateResponse());

        // Returned to HttpClient: the caller (UpdateCheckService) owns and disposes the response.
        private HttpResponseMessage CreateResponse() =>
            new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
    }

    private static UpdateCheckResult MakeResult(
        string currentVersion = "0.5.0-beta.1",
        bool stableUpdate = false,
        bool preReleaseUpdate = false,
        string? latestStable = null,
        string? latestPreRelease = null,
        string? updateCommand = null,
        string? preReleaseUpdateCommand = null)
    {
        return new UpdateCheckResult
        {
            CurrentVersion = currentVersion,
            LatestStableVersion = latestStable,
            LatestPreReleaseVersion = latestPreRelease,
            StableUpdateAvailable = stableUpdate,
            PreReleaseUpdateAvailable = preReleaseUpdate,
            UpdateCommand = updateCommand,
            PreReleaseUpdateCommand = preReleaseUpdateCommand,
            CheckedAt = DateTimeOffset.UtcNow
        };
    }

    #endregion
}
