using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Moq;
using Moq.Protected;
using PPDS.Cli.Services.UpdateCheck;
using Xunit;
using PPDS.Tests.Shared;

namespace PPDS.Cli.Tests.Services.UpdateCheck;

/// <summary>
/// Unit tests for <see cref="UpdateCheckService"/>.
/// </summary>
public class UpdateCheckServiceTests : IDisposable
{
    private readonly string _tempPath;
    private readonly string _cacheFile;

    public UpdateCheckServiceTests()
    {
        _tempPath = Path.Combine(Path.GetTempPath(), $"ppds-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempPath);
        _cacheFile = Path.Combine(_tempPath, "update-check.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempPath))
        {
            try { Directory.Delete(_tempPath, recursive: true); }
            catch { /* ignore cleanup errors */ }
        }
    }

    #region Helpers

    private static HttpMessageHandler BuildHandler(string responseBody, HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        var mock = new Mock<HttpMessageHandler>();
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            });
        return mock.Object;
    }

    private static HttpMessageHandler BuildThrowingHandler(Exception ex)
    {
        var mock = new Mock<HttpMessageHandler>();
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(ex);
        return mock.Object;
    }

    private static HttpMessageHandler BuildThrowingHandler()
    {
        return new ThrowingHandler();
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            throw new HttpRequestException("Simulated network error");
        }
    }

    private static string MakeVersionsJson(params string[] versions)
    {
        return JsonSerializer.Serialize(new { versions });
    }

    #endregion

    // ─── Scenario 1: CheckAsync returns latest stable and pre-release ──────────

    [Fact]
    public async Task CheckAsync_ReturnsLatestStableAndPreRelease()
    {
        var handler = BuildHandler(MakeVersionsJson(
            "0.1.0", "0.2.0", "0.3.0-alpha.1", "0.4.0", "0.5.0-beta.2"));
        var svc = new UpdateCheckService(handler: handler, cachePath: _cacheFile);

        var result = await svc.CheckAsync("0.1.0");

        result.Should().NotBeNull();
        result!.LatestStableVersion.Should().Be("0.4.0");
        result.LatestPreReleaseVersion.Should().Be("0.5.0-beta.2");
    }

    // ─── Scenario 2: Current is latest → no update available ──────────────────

    [Fact]
    public async Task CheckAsync_CurrentIsLatest_NoUpdateAvailable()
    {
        var handler = BuildHandler(MakeVersionsJson("0.4.0", "0.3.0", "0.2.0"));
        var svc = new UpdateCheckService(handler: handler, cachePath: _cacheFile);

        var result = await svc.CheckAsync("0.4.0");

        result.Should().NotBeNull();
        result!.StableUpdateAvailable.Should().BeFalse();
        result.PreReleaseUpdateAvailable.Should().BeFalse();
        result.UpdateAvailable.Should().BeFalse();
        result.UpdateCommand.Should().BeNull();
    }

    // ─── Scenario 3: Stable available → plain update command ──────────────────

    [Fact]
    public async Task CheckAsync_StableUpdateAvailable_SuggestsPlainCommand()
    {
        var handler = BuildHandler(MakeVersionsJson("0.4.0", "0.5.0", "0.6.0", "0.7.0-alpha.0"));
        var svc = new UpdateCheckService(handler: handler, cachePath: _cacheFile);

        var result = await svc.CheckAsync("0.4.0");

        result.Should().NotBeNull();
        result!.StableUpdateAvailable.Should().BeTrue();
        result.UpdateCommand.Should().Be("dotnet tool update PPDS.Cli -g");
    }

    // ─── Scenario 4: Pre-release user, no newer stable, newer pre-release → --prerelease ─

    [Fact]
    public async Task CheckAsync_PreReleaseUser_NoNewerStable_NewerPreRelease_SuggestsPrereleaseCommand()
    {
        // Current: 0.5.0-beta.1  Latest stable: 0.4.0  Latest pre-release: 0.5.0-beta.2
        var handler = BuildHandler(MakeVersionsJson(
            "0.4.0", "0.5.0-beta.1", "0.5.0-beta.2"));
        var svc = new UpdateCheckService(handler: handler, cachePath: _cacheFile);

        var result = await svc.CheckAsync("0.5.0-beta.1");

        result.Should().NotBeNull();
        result!.StableUpdateAvailable.Should().BeFalse();
        result.PreReleaseUpdateAvailable.Should().BeTrue();
        result.UpdateCommand.Should().Be("dotnet tool update PPDS.Cli -g --prerelease");
    }

    // ─── Scenario 5: Pre-release user, newer stable available → plain command (stable priority) ─

    [Fact]
    public async Task CheckAsync_PreReleaseUser_NewerStableAvailable_SuggestsPlainCommand()
    {
        // Current: 0.5.0-beta.1  Latest stable: 0.6.0  Latest pre-release: 0.5.0-beta.2
        var handler = BuildHandler(MakeVersionsJson(
            "0.4.0", "0.5.0-beta.1", "0.5.0-beta.2", "0.6.0"));
        var svc = new UpdateCheckService(handler: handler, cachePath: _cacheFile);

        var result = await svc.CheckAsync("0.5.0-beta.1");

        result.Should().NotBeNull();
        result!.StableUpdateAvailable.Should().BeTrue();
        result.UpdateCommand.Should().Be("dotnet tool update PPDS.Cli -g");
    }

    // ─── Scenario 6: CheckAsync caches result; GetCachedResult returns it ──────

    [Fact]
    public async Task CheckAsync_CachesResult_GetCachedResultReturnsIt()
    {
        var handler = BuildHandler(MakeVersionsJson("0.4.0", "0.5.0"));
        var svc = new UpdateCheckService(handler: handler, cachePath: _cacheFile) { RunningVersion = "0.4.0" };

        var checkResult = await svc.CheckAsync("0.4.0");
        var cachedResult = svc.GetCachedResult();

        cachedResult.Should().NotBeNull();
        cachedResult!.CurrentVersion.Should().Be(checkResult!.CurrentVersion);
        cachedResult.LatestStableVersion.Should().Be(checkResult.LatestStableVersion);
        cachedResult.CheckedAt.Should().Be(checkResult.CheckedAt);
    }

    // ─── Scenario 7: Expired cache returns null ────────────────────────────────

    [Fact]
    public void GetCachedResult_ExpiredCache_ReturnsNull()
    {
        // Write a cache file with a timestamp > 24 hours ago
        var staleResult = new UpdateCheckResult
        {
            CurrentVersion = "0.4.0",
            LatestStableVersion = "0.5.0",
            StableUpdateAvailable = true,
            UpdateCommand = "dotnet tool update PPDS.Cli -g",
            CheckedAt = DateTimeOffset.UtcNow.AddHours(-25)
        };
        var json = JsonSerializer.Serialize(staleResult, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        File.WriteAllText(_cacheFile, json);

        var svc = new UpdateCheckService(cachePath: _cacheFile);

        var result = svc.GetCachedResult();

        result.Should().BeNull();
    }

    // ─── Scenario 8: Network error returns null (no throw) ────────────────────

    [Fact]
    public async Task CheckAsync_NetworkError_ReturnsNull()
    {
        var handler = BuildThrowingHandler(new HttpRequestException("Network unavailable"));
        var svc = new UpdateCheckService(handler: handler, cachePath: _cacheFile);

        var result = await svc.CheckAsync("0.4.0");

        result.Should().BeNull();
    }

    // ─── Scenario 9: Non-success HTTP status returns null ─────────────────────

    [Fact]
    public async Task CheckAsync_NonSuccessHttpStatus_ReturnsNull()
    {
        var handler = BuildHandler("{\"error\":\"not found\"}", HttpStatusCode.NotFound);
        var svc = new UpdateCheckService(handler: handler, cachePath: _cacheFile);

        var result = await svc.CheckAsync("0.4.0");

        result.Should().BeNull();
    }

    // ─── Scenario 10: Corrupt cache file returns null (no throw) ──────────────

    [Fact]
    public void GetCachedResult_CorruptCache_ReturnsNull()
    {
        File.WriteAllText(_cacheFile, "this is not valid json {{{{");

        var svc = new UpdateCheckService(cachePath: _cacheFile);

        var result = svc.GetCachedResult();

        result.Should().BeNull();
    }

    // ─── Additional edge-case coverage ────────────────────────────────────────

    [Fact]
    public void GetCachedResult_NoCacheFile_ReturnsNull()
    {
        var svc = new UpdateCheckService(cachePath: _cacheFile);

        var result = svc.GetCachedResult();

        result.Should().BeNull();
    }

    [Fact]
    public void GetLastKnownResult_ExpiredCache_IsStillReturned()
    {
        File.WriteAllText(_cacheFile, JsonSerializer.Serialize(new
        {
            currentVersion = "7.1.0", latestStableVersion = "7.2.0", stableUpdateAvailable = true,
            checkedAt = DateTimeOffset.UtcNow.AddDays(-30)
        }));
        var svc = new UpdateCheckService(cachePath: _cacheFile) { RunningVersion = "7.1.0" };

        svc.GetCachedResult().Should().BeNull();
        svc.GetLastKnownResult()!.LatestStableVersion.Should().Be("7.2.0");
        PPDS.Cli.Infrastructure.StartupUpdateNotifier.FormatNotification(svc.GetLastKnownResult())
            .Should().StartWith("Update available: 7.2.0");
    }

    // ─── New GetCachedResult tests (Task 5) ───────────────────────────────────

    [Fact]
    public async Task GetCachedResult_ReturnsCachedResult_WhenCacheIsFresh()
    {
        var handler = BuildHandler(MakeVersionsJson("1.0.0", "2.0.0"));
        var svc = new UpdateCheckService(handler: handler, cachePath: _cacheFile) { RunningVersion = "1.0.0" };
        await svc.CheckAsync("1.0.0");

        var cached = svc.GetCachedResult();

        Assert.NotNull(cached);
        Assert.Equal("1.0.0", cached.CurrentVersion);
    }

    [Fact]
    public void GetCachedResult_ReturnsNull_WhenNoCacheFile()
    {
        var svc = new UpdateCheckService(cachePath: _cacheFile);
        var cached = svc.GetCachedResult();
        Assert.Null(cached);
    }

    [Fact]
    public void GetCachedResult_ReturnsNull_WhenCacheCorrupt()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_cacheFile)!);
        File.WriteAllText(_cacheFile, "not json");
        var svc = new UpdateCheckService(cachePath: _cacheFile);
        var cached = svc.GetCachedResult();
        Assert.Null(cached);
    }

    [Fact]
    public async Task CheckAsync_PopulatesCurrentVersion()
    {
        var handler = BuildHandler(MakeVersionsJson("0.4.0"));
        var svc = new UpdateCheckService(handler: handler, cachePath: _cacheFile);

        var result = await svc.CheckAsync("0.4.0");

        result.Should().NotBeNull();
        result!.CurrentVersion.Should().Be("0.4.0");
    }

    [Fact]
    public async Task CheckAsync_CheckedAt_IsRecentUtcTimestamp()
    {
        var before = DateTimeOffset.UtcNow;
        var handler = BuildHandler(MakeVersionsJson("0.4.0"));
        var svc = new UpdateCheckService(handler: handler, cachePath: _cacheFile);

        var result = await svc.CheckAsync("0.4.0");

        result.Should().NotBeNull();
        result!.CheckedAt.Should().BeOnOrAfter(before);
        result.CheckedAt.Should().BeOnOrBefore(DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task CheckAsync_VersionListWithOnlyPreReleases_LatestStableIsNull()
    {
        var handler = BuildHandler(MakeVersionsJson("0.1.0-alpha", "0.2.0-beta.1"));
        var svc = new UpdateCheckService(handler: handler, cachePath: _cacheFile);

        var result = await svc.CheckAsync("0.1.0-alpha");

        result.Should().NotBeNull();
        result!.LatestStableVersion.Should().BeNull();
        result.LatestPreReleaseVersion.Should().Be("0.2.0-beta.1");
    }

    [Fact]
    public async Task CheckAsync_EmptyVersionList_ReturnsResultWithNulls()
    {
        var handler = BuildHandler(MakeVersionsJson());
        var svc = new UpdateCheckService(handler: handler, cachePath: _cacheFile);

        var result = await svc.CheckAsync("0.4.0");

        result.Should().NotBeNull();
        result!.LatestStableVersion.Should().BeNull();
        result.LatestPreReleaseVersion.Should().BeNull();
        result.UpdateAvailable.Should().BeFalse();
        result.UpdateCommand.Should().BeNull();
    }

    [Fact]
    public async Task CheckAsync_CancellationToken_PropagatedToHttp()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var mock = new Mock<HttpMessageHandler>();
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new TaskCanceledException());
        var svc = new UpdateCheckService(handler: mock.Object, cachePath: _cacheFile);

        // Should not throw — cancelled network call returns null
        var result = await svc.CheckAsync("0.4.0", cts.Token);
        result.Should().BeNull();
    }

    // ─── RefreshCacheInBackgroundIfStale tests (Task 6) ──────────────────────

    [Fact]
    public async Task RefreshCacheInBackgroundIfStale_RefreshesWhenCacheExpired()
    {
        var clock = new TestClock();
        var oldResult = new UpdateCheckResult
        {
            CurrentVersion = "1.0.0",
            LatestStableVersion = "1.0.0",
            CheckedAt = clock.GetUtcNow().AddHours(-25)
        };
        Directory.CreateDirectory(Path.GetDirectoryName(_cacheFile)!);
        var jsonOpts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        File.WriteAllText(_cacheFile, JsonSerializer.Serialize(oldResult, jsonOpts));

        // The cache compares with the version of this build, so the newest version must stay out of its reach.
        var handler = BuildHandler(MakeVersionsJson("1.0.0", "999.0.0"));
        var svc = new UpdateCheckService(handler: handler, cachePath: _cacheFile) { Clock = clock };

        svc.RefreshCacheInBackgroundIfStale("1.0.0");
        await HangBackstop.WaitAsync(svc.BackgroundRefreshTask, "the background cache refresh");

        var cached = svc.GetCachedResult();
        Assert.NotNull(cached);
        Assert.True(cached.StableUpdateAvailable);
        Assert.Equal(clock.GetUtcNow(), cached.CheckedAt);
    }

    [Fact]
    public async Task RefreshCacheInBackgroundIfStale_SkipsWhenCacheFresh()
    {
        var clock = new TestClock();
        var handler = BuildHandler(MakeVersionsJson("1.0.0", "2.0.0"));
        var svc = new UpdateCheckService(handler: handler, cachePath: _cacheFile) { Clock = clock };
        await svc.CheckAsync("1.0.0");

        var forbidden = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        var svc2 = new UpdateCheckService(handler: forbidden.Object, cachePath: _cacheFile) { Clock = clock };
        var initialTask = svc2.BackgroundRefreshTask;

        svc2.RefreshCacheInBackgroundIfStale("1.0.0");
        Assert.Same(initialTask, svc2.BackgroundRefreshTask);
        await svc2.BackgroundRefreshTask;
        forbidden.VerifyNoOtherCalls();

        var cached = svc2.GetCachedResult();
        Assert.NotNull(cached);
    }

    [Fact]
    public async Task RefreshCacheInBackgroundIfStale_CompletionIncludesCacheWrite()
    {
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns(() => { started.TrySetResult(); return response.Task; });
        var svc = new UpdateCheckService(handler.Object, _cacheFile) { Clock = new TestClock() };

        svc.RefreshCacheInBackgroundIfStale("1.0.0");
        await HangBackstop.WaitAsync(started.Task, "the background refresh to send its request");
        Assert.False(svc.BackgroundRefreshTask.IsCompleted);
        Assert.False(File.Exists(_cacheFile));
        response.SetResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(MakeVersionsJson("2.0.0"), Encoding.UTF8, "application/json")
        });
        await HangBackstop.WaitAsync(svc.BackgroundRefreshTask, "the background cache refresh");
        Assert.Equal("2.0.0", svc.GetCachedResult()!.LatestStableVersion);
    }

    [Fact]
    public async Task RefreshCacheInBackgroundIfStale_FailureCompletesWithoutCache()
    {
        var svc = new UpdateCheckService(BuildThrowingHandler(), _cacheFile) { Clock = new TestClock() };
        svc.RefreshCacheInBackgroundIfStale("1.0.0");
        await HangBackstop.WaitAsync(svc.BackgroundRefreshTask, "the background cache refresh");
        Assert.Null(svc.GetCachedResult());
        Assert.False(File.Exists(_cacheFile));
    }

    private sealed class TestClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 10, 31, 0, 0, 0, TimeSpan.Zero);
    }

    // ─── Pre-release track logic tests (Task 7) ───────────────────────────────

    [Fact]
    public async Task CheckAsync_AlwaysPopulatesBothVersions()
    {
        // AC-19: Service always populates both versions regardless of user track
        var handler = BuildHandler(MakeVersionsJson("0.4.0", "0.6.0", "0.7.0-alpha.1"));
        var svc = new UpdateCheckService(handler: handler, cachePath: _cacheFile);

        var result = await svc.CheckAsync("0.4.0"); // stable user

        Assert.NotNull(result);
        Assert.Equal("0.6.0", result.LatestStableVersion);
        Assert.Equal("0.7.0-alpha.1", result.LatestPreReleaseVersion);
        Assert.True(result.StableUpdateAvailable);
        Assert.True(result.PreReleaseUpdateAvailable); // honestly computed
    }

    [Fact]
    public async Task CheckAsync_PreReleaseUser_BothUpdatesAvailable()
    {
        // AC-20
        var handler = BuildHandler(MakeVersionsJson("0.5.0-beta.1", "0.6.0", "0.7.0-alpha.1"));
        var svc = new UpdateCheckService(handler: handler, cachePath: _cacheFile);

        var result = await svc.CheckAsync("0.5.0-beta.1");

        Assert.NotNull(result);
        Assert.True(result.StableUpdateAvailable);
        Assert.True(result.PreReleaseUpdateAvailable);
        Assert.Equal("0.6.0", result.LatestStableVersion);
        Assert.Equal("0.7.0-alpha.1", result.LatestPreReleaseVersion);
        Assert.Equal("dotnet tool update PPDS.Cli -g", result.UpdateCommand);
        Assert.Equal("dotnet tool update PPDS.Cli -g --prerelease", result.PreReleaseUpdateCommand);
    }

    [Fact]
    public async Task CheckAsync_PreReleaseUser_OnlyStableAvailable()
    {
        // AC-21: Pre-release user, newer stable only, no newer pre-release
        var handler = BuildHandler(MakeVersionsJson("0.6.0"));
        var svc = new UpdateCheckService(handler: handler, cachePath: _cacheFile);

        var result = await svc.CheckAsync("0.5.0-beta.1");

        Assert.NotNull(result);
        Assert.True(result.StableUpdateAvailable);
        Assert.False(result.PreReleaseUpdateAvailable);
        Assert.Equal("0.6.0", result.LatestStableVersion);
        Assert.Null(result.LatestPreReleaseVersion); // No pre-release versions exist on NuGet
    }

    [Fact]
    public async Task CheckAsync_PreReleaseUser_OnlyPreReleaseAvailable()
    {
        // AC-22
        var handler = BuildHandler(MakeVersionsJson("0.5.0-beta.1", "0.4.0", "0.7.0-alpha.1"));
        var svc = new UpdateCheckService(handler: handler, cachePath: _cacheFile);

        var result = await svc.CheckAsync("0.5.0-beta.1");

        Assert.NotNull(result);
        Assert.False(result.StableUpdateAvailable);
        Assert.True(result.PreReleaseUpdateAvailable);
        Assert.Equal("0.7.0-alpha.1", result.LatestPreReleaseVersion);
        Assert.Equal("dotnet tool update PPDS.Cli -g --prerelease", result.UpdateCommand);
    }

    [Fact]
    public async Task CheckAsync_PreReleaseUpdateCommand_UsesPreReleaseFlag()
    {
        // AC-23
        var handler = BuildHandler(MakeVersionsJson("0.5.0-beta.1", "0.6.0", "0.7.0-alpha.1"));
        var svc = new UpdateCheckService(handler: handler, cachePath: _cacheFile);

        var result = await svc.CheckAsync("0.5.0-beta.1");

        Assert.NotNull(result);
        Assert.Contains("--prerelease", result!.PreReleaseUpdateCommand);
        Assert.DoesNotContain("--prerelease", result.UpdateCommand!);
    }

    // ─── #1744: update target follows the SemVer label, not minor parity ──────

    /// <summary>
    /// The target <see cref="UpdateCheckService.UpdateAsync"/> selects: the check comes from the
    /// fake NuGet index through <see cref="UpdateCheckService.CheckAsync"/> and its cache, then
    /// <see cref="UpdateCheckService.SelectUpdateTargetAsync"/> picks the target exactly as
    /// UpdateAsync does before it spawns anything. A null expected kind means "Already up to date".
    /// </summary>
    [Theory]
    // Stable odd minor: stays stable even though a higher release candidate exists (old rule: rc).
    [InlineData("1.3.0", "1.3.0,1.4.0,2.0.0-rc.1", false, "1.4.0")]
    // Stable odd minor, only a release candidate is newer: nothing to install (old rule: rc).
    [InlineData("1.3.0", "1.3.0,2.0.0-rc.1", null, null)]
    // Stable even minor, only a release candidate is newer: nothing to install (old: "update" to 1.4.0).
    [InlineData("1.4.0", "1.4.0,2.0.0-rc.1", null, null)]
    // Stable even minor with a newer stable: stable (same under both rules: control).
    [InlineData("1.4.0", "1.4.0,1.6.0,2.0.0-rc.1", false, "1.6.0")]
    // Pre-release even minor: stays on the pre-release track (old rule: stable 1.4.0, a downgrade).
    [InlineData("2.0.0-rc.1", "1.4.0,2.0.0-rc.1,2.0.0-rc.2", true, "2.0.0-rc.2")]
    // Pre-release odd minor: pre-release track (same under both rules: control).
    [InlineData("1.5.0-rc.1", "1.4.0,1.5.0-rc.1,1.5.0-rc.2", true, "1.5.0-rc.2")]
    // Pre-release whose stable has shipped: --prerelease installs the stable, and the target says so.
    [InlineData("2.0.0-rc.1", "2.0.0-rc.1,2.0.0", true, "2.0.0")]
    // Unknown installed version: existing fallback to the stable track.
    [InlineData("not-a-version", "1.4.0,2.0.0-rc.1", false, "1.4.0")]
    // Up to date.
    [InlineData("1.4.0", "1.4.0", null, null)]
    public async Task SelectUpdateTargetAsync_CurrentChannel_FollowsSemVerLabel(
        string installed, string feed, bool? expectedPreRelease, string? expectedVersion)
    {
        var svc = new UpdateCheckService(
            handler: BuildHandler(MakeVersionsJson(feed.Split(','))), cachePath: _cacheFile)
        { RunningVersion = installed };
        await svc.CheckAsync(installed);

        var (check, target) = await svc.SelectUpdateTargetAsync(UpdateChannel.Current, CancellationToken.None);

        check.CurrentVersion.Should().Be(installed, "the target comes from the cached check for the installed version");
        if (expectedPreRelease is null)
        {
            target.Should().BeNull();
        }
        else
        {
            target.Should().Be(new UpdateTarget(expectedPreRelease.Value, expectedVersion));
        }
    }

    [Theory]
    // Explicit --prerelease from a stable install still switches to the release candidate.
    [InlineData("1.4.0", "1.4.0,2.0.0-rc.1", UpdateChannel.PreRelease, true, "2.0.0-rc.1")]
    [InlineData("1.3.0", "1.3.0,1.4.0,2.0.0-rc.1", UpdateChannel.PreRelease, true, "2.0.0-rc.1")]
    // The latest pre-release is older than the stable version, which is what --prerelease installs then.
    [InlineData("1.3.0", "1.2.0-rc.6,1.3.0,1.4.2", UpdateChannel.PreRelease, true, "1.4.2")]
    // Explicit --stable from a pre-release install still switches to the latest stable.
    [InlineData("2.0.0-rc.1", "1.4.0,2.0.0-rc.1,2.0.0-rc.2", UpdateChannel.Stable, false, "1.4.0")]
    [InlineData("1.5.0-rc.1", "1.4.0,1.5.0-rc.1,1.6.0", UpdateChannel.Stable, false, "1.6.0")]
    public async Task SelectUpdateTargetAsync_ExplicitChannel_Unchanged(
        string installed, string feed, UpdateChannel channel, bool expectedPreRelease, string expectedVersion)
    {
        var svc = new UpdateCheckService(
            handler: BuildHandler(MakeVersionsJson(feed.Split(','))), cachePath: _cacheFile)
        { RunningVersion = installed };
        await svc.CheckAsync(installed);

        var (_, target) = await svc.SelectUpdateTargetAsync(channel, CancellationToken.None);

        target.Should().Be(new UpdateTarget(expectedPreRelease, expectedVersion));
    }

    /// <summary>
    /// #2358: a check that another version stored is compared with the running version, for the hint and for the update.
    /// </summary>
    [Theory]
    // The reported case: the check was stored by a build for which everything is newer.
    [InlineData("0.0.0-alpha.0", "1.4.3-alpha.0.156", "1.2.0-rc.6,1.4.2", null)]
    // Updated another way since the check: the running version is not offered again.
    [InlineData("1.4.1", "1.4.2", "1.2.0-rc.6,1.4.2", null)]
    // The track is the running version's: stored by a pre-release, running stable, and the reverse.
    [InlineData("1.5.0-rc.1", "1.4.0", "1.4.0,1.5.0-rc.2", null)]
    [InlineData("1.4.0", "1.5.0-rc.1", "1.4.0,1.5.0-rc.2", "1.5.0-rc.2")]
    // Stored as up to date by a newer version: the older running one is still offered the update.
    [InlineData("1.4.2", "1.4.1", "1.4.2", "1.4.2")]
    // A pre-release older than the stable version is not offered beside it.
    [InlineData("1.4.1-rc.1", "1.4.1-rc.1", "1.4.1-rc.2,1.4.2", "1.4.2")]
    public async Task StoredCheck_IsComparedWithTheRunningVersion(
        string storedBy, string running, string feed, string? offered)
    {
        await new UpdateCheckService(
            handler: BuildHandler(MakeVersionsJson(feed.Split(','))), cachePath: _cacheFile).CheckAsync(storedBy);
        var svc = new UpdateCheckService(cachePath: _cacheFile) { RunningVersion = running };

        var hint = PPDS.Cli.Infrastructure.StartupUpdateNotifier.FormatNotification(svc.GetCachedResult());
        var (_, target) = await svc.SelectUpdateTargetAsync(UpdateChannel.Current, CancellationToken.None);

        target?.Version.Should().Be(offered);
        if (offered is null)
        {
            hint.Should().BeNull();
            target.Should().BeNull();
        }
        else
        {
            hint.Should().StartWith($"Update available: {offered} ").And.NotContain("\n");
            target.Should().NotBeNull();
        }
    }

    [Theory]
    [InlineData("1.3.0", false)]
    [InlineData("1.4.0", false)]
    [InlineData("1.5.0-rc.1", true)]
    [InlineData("2.0.0-rc.1", true)]
    [InlineData("2.0.0-beta", true)]
    [InlineData("not-a-version", false)]
    [InlineData(null, false)]
    public void IsPreReleaseTrack_UsesSemVerLabelNotMinorParity(string? installed, bool expected)
    {
        UpdateTrack.IsPreReleaseTrack(installed).Should().Be(expected);
    }

    [Fact]
    public async Task CheckAsync_StableOddMinorUser_KeepsAvailabilityMetadata()
    {
        // The data model still reports the release candidate honestly; only the track decision changed.
        var svc = new UpdateCheckService(
            handler: BuildHandler(MakeVersionsJson("1.3.0", "2.0.0-rc.1")), cachePath: _cacheFile);

        var result = await svc.CheckAsync("1.3.0");

        result.Should().NotBeNull();
        result!.StableUpdateAvailable.Should().BeFalse();
        result.PreReleaseUpdateAvailable.Should().BeTrue();
        result.LatestPreReleaseVersion.Should().Be("2.0.0-rc.1");
        result.UpdateCommand.Should().Be("dotnet tool update PPDS.Cli -g --prerelease");
    }
}
