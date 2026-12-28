using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.WebResources;
using PPDS.Dataverse.Models;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Cli.Tests.Services.WebResources;

public class WebResourceSyncServiceTests : IDisposable
{
    private readonly string _folder;
    private readonly FakeWebResourceService _fake;
    private readonly WebResourceSyncService _service;

    public WebResourceSyncServiceTests()
    {
        _folder = Path.Combine(Path.GetTempPath(), "ppds-sync-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        _fake = new FakeWebResourceService();
        _service = new WebResourceSyncService(_fake, NullLogger<WebResourceSyncService>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch { /* best effort */ }
    }

    private PullOptions PullOpts(
        bool stripPrefix = false,
        bool force = false,
        int[]? typeCodes = null,
        string? namePattern = null,
        Guid? solutionId = null,
        string? solutionName = null,
        string envUrl = "https://org.crm.dynamics.com")
        => new(_folder, envUrl, solutionId, solutionName, typeCodes, namePattern, stripPrefix, force);

    private PushOptions PushOpts(
        bool overwriteConflicts = false,
        bool allowOtherEnvironment = false,
        bool dryRun = false,
        bool publish = false,
        string envUrl = "https://org.crm.dynamics.com")
        => new(_folder, envUrl, overwriteConflicts, allowOtherEnvironment, dryRun, publish);

    /// <summary>AC-WR-34: pull writes files preserving hierarchical path structure.</summary>
    [Fact]
    public async Task PullCreatesDirectoryStructure()
    {
        _fake.AddText("new_/scripts/app.js", "alert(1);");
        _fake.AddText("new_/styles/site.css", "body { color: red; }");

        var result = await _service.PullAsync(PullOpts(), null);

        result.Pulled.Should().HaveCount(2);
        File.Exists(Path.Combine(_folder, "new_", "scripts", "app.js")).Should().BeTrue();
        File.Exists(Path.Combine(_folder, "new_", "styles", "site.css")).Should().BeTrue();
        result.TotalServerCount.Should().Be(2);
    }

    /// <summary>AC-WR-35: tracking file is written with version, environmentUrl, solution, resources.</summary>
    [Fact]
    public async Task PullCreatesTrackingFile()
    {
        _fake.AddText("new_/scripts/app.js", "x");

        await _service.PullAsync(PullOpts(solutionName: "core"), null);

        var tracking = await WebResourceTrackingFile.ReadAsync(_folder);
        tracking.Should().NotBeNull();
        tracking!.Version.Should().Be(1);
        tracking.EnvironmentUrl.Should().Be("https://org.crm.dynamics.com");
        tracking.Solution.Should().Be("core");
        tracking.Resources.Should().ContainKey("new_/scripts/app.js");
    }

    /// <summary>
    /// #2084: with any service implementation, a text resource returned without content is a pull error (exit 1),
    /// not a "no content" skip or an empty file; the local file and its tracking entry stay as they were.
    /// </summary>
    [Fact]
    public async Task Pull_TextResourceReturnedWithoutContent_IsAnError_AndOverwritesNothing()
    {
        const string name = "new_/scripts/app.js";
        _fake.AddText(name, "alert(1);");
        (await _service.PullAsync(PullOpts(), null)).Pulled.Should().ContainSingle();
        var localFile = Path.Combine(_folder, "new_", "scripts", "app.js");
        var trackedBefore = (await WebResourceTrackingFile.ReadAsync(_folder))!.Resources[name];

        _fake.UpdateText(name, null!);
        var result = await _service.PullAsync(PullOpts(force: true), null);

        result.Errors.Should().ContainSingle(e => e.Name == name && e.Error.Contains("without its content"));
        result.Skipped.Should().BeEmpty();
        result.Pulled.Should().BeEmpty();
        (await File.ReadAllTextAsync(localFile)).Should().Be("alert(1);");
        (await WebResourceTrackingFile.ReadAsync(_folder))!.Resources[name].Should().Be(trackedBefore);
    }

    /// <summary>#2084: valid empty text is pulled as an empty file.</summary>
    [Fact]
    public async Task Pull_EmptyTextResource_IsPulledAsAnEmptyFile()
    {
        _fake.AddText("new_/scripts/empty.js", string.Empty);

        var result = await _service.PullAsync(PullOpts(), null);

        result.Errors.Should().BeEmpty();
        result.Pulled.Should().ContainSingle(p => p.Name == "new_/scripts/empty.js");
        (await File.ReadAllTextAsync(Path.Combine(_folder, "new_", "scripts", "empty.js"))).Should().BeEmpty();
    }

    /// <summary>AC-WR-37: strip-prefix removes publisher prefix from local paths.</summary>
    [Fact]
    public async Task StripPrefixRemovesPublisherPrefix()
    {
        _fake.AddText("new_/scripts/app.js", "x");

        var result = await _service.PullAsync(PullOpts(stripPrefix: true), null);

        result.Pulled.Should().ContainSingle();
        result.Pulled[0].LocalPath.Should().Be(Path.Combine("scripts", "app.js"));
        File.Exists(Path.Combine(_folder, "scripts", "app.js")).Should().BeTrue();
        File.Exists(Path.Combine(_folder, "new_", "scripts", "app.js")).Should().BeFalse();
    }

    /// <summary>AC-WR-38: parallel downloads — multiple GetContentAsync calls observed concurrently.</summary>
    // The fake holds every download until a second one is in flight, so overlap is certain when the
    // service downloads in parallel and impossible when it is serial; no latency window decides it.
    [Fact]
    public async Task PullDownloadsInParallel()
    {
        for (int i = 0; i < 6; i++)
        {
            _fake.AddText($"new_/file{i}.js", $"// file {i}");
        }
        _fake.TrackConcurrency = true;
        _fake.HoldContentUntilInFlight = 2;
        var progress = new RecordingOperationProgress();

        try
        {
            var pull = _service.PullAsync(PullOpts(), progress);
            await HangBackstop.WaitAsync(_fake.ContentInFlightReached, "a second download to start while the first is in flight");
            await HangBackstop.WaitAsync(pull, "the pull to finish");
        }
        finally { _fake.ReleaseHeldContent(); } // Releases a serial service's held download after a failure.

        _fake.PeakConcurrency.Should().BeGreaterThan(1);
        _fake.GetContentCallCount.Should().Be(6);
        // Progress reporting (AC-WR-38): one ReportProgress call per resource,
        // current values cover 1..6, total is 6 for every call.
        progress.ProgressCalls.Should().HaveCount(6);
        progress.ProgressCalls.Select(c => c.Current).OrderBy(c => c).Should().Equal(1, 2, 3, 4, 5, 6);
        progress.ProgressCalls.Should().OnlyContain(c => c.Total == 6);
    }

    /// <summary>AC-WR-39: pull without --overwrite skips files with local hash drift.</summary>
    [Fact]
    public async Task PullSkipsLocallyModifiedFiles()
    {
        _fake.AddText("new_/scripts/app.js", "alert('original');");
        await _service.PullAsync(PullOpts(), null);

        var localFile = Path.Combine(_folder, "new_", "scripts", "app.js");
        await File.WriteAllTextAsync(localFile, "alert('modified locally');");
        // Update server with new content (would otherwise overwrite)
        _fake.UpdateText("new_/scripts/app.js", "alert('updated on server');");

        var result = await _service.PullAsync(PullOpts(), null);

        result.Skipped.Should().ContainSingle(s => s.Name == "new_/scripts/app.js" && s.Reason == "locally modified");
        (await File.ReadAllTextAsync(localFile)).Should().Be("alert('modified locally');");
    }

    /// <summary>AC-WR-40: --overwrite overwrites locally modified files.</summary>
    [Fact]
    public async Task PullForceOverwritesModifiedFiles()
    {
        _fake.AddText("new_/scripts/app.js", "original");
        await _service.PullAsync(PullOpts(), null);

        var localFile = Path.Combine(_folder, "new_", "scripts", "app.js");
        await File.WriteAllTextAsync(localFile, "modified locally");
        _fake.UpdateText("new_/scripts/app.js", "server-side update");

        var result = await _service.PullAsync(PullOpts(force: true), null);

        result.Pulled.Should().ContainSingle(p => p.Name == "new_/scripts/app.js");
        (await File.ReadAllTextAsync(localFile)).Should().Be("server-side update");
    }

    /// <summary>AC-WR-41: type-code filter applies in the service (Constitution A1).</summary>
    [Fact]
    public async Task PullFiltersByTypeCode()
    {
        _fake.AddText("new_/scripts/app.js", "x");      // type 3
        _fake.AddText("new_/scripts/util.js", "x");     // type 3
        _fake.AddText("new_/styles/site.css", "x", type: 2);

        var result = await _service.PullAsync(PullOpts(typeCodes: [3]), null);

        result.Pulled.Should().HaveCount(2);
        result.Pulled.Should().OnlyContain(p => p.Name.EndsWith(".js"));
    }

    /// <summary>AC-WR-41: name-pattern filter applies in the service (Constitution A1).</summary>
    [Fact]
    public async Task PullFiltersByNamePattern()
    {
        _fake.AddText("new_/scripts/app.js", "x");
        _fake.AddText("new_/scripts/util.js", "x");
        _fake.AddText("new_/styles/site.css", "x", type: 2);

        var result = await _service.PullAsync(PullOpts(namePattern: "util"), null);

        result.Pulled.Should().ContainSingle(p => p.Name == "new_/scripts/util.js");
    }

    /// <summary>AC-WR-51: resources whose computed path escapes the workspace are rejected.</summary>
    [Fact]
    public async Task PullRejectsPathTraversal()
    {
        _fake.AddText("../../etc/passwd", "x");

        var result = await _service.PullAsync(PullOpts(), null);

        result.Errors.Should().ContainSingle(e => e.Name == "../../etc/passwd");
        result.Errors[0].Error.Should().Be("name resolves outside target folder");
    }

    /// <summary>AC-WR-37 follow-up: --strip-prefix collisions across publishers do not silently overwrite — second-and-later claimants are reported as errors.</summary>
    [Fact]
    public async Task PullRejectsStripPrefixCollisions()
    {
        _fake.AddText("new_/scripts/app.js", "from-new");
        _fake.AddText("dev_/scripts/app.js", "from-dev");

        var result = await _service.PullAsync(PullOpts(stripPrefix: true), null);

        // First wins, second errors. We don't assert which is "first" because
        // it depends on enumeration order, but exactly one must succeed and one error.
        result.Pulled.Should().HaveCount(1);
        result.Errors.Should().HaveCount(1);
        result.Errors[0].Error.Should().Contain("collides with");
    }

    /// <summary>Without its publisher prefix, a web resource must not land among the files of Git or another tool.</summary>
    [Theory]
    [InlineData("new_/.tool/settings.json", true)]
    [InlineData("new_/.settings.js", true)]
    [InlineData("new_/../.tool/settings.json", false)]
    public async Task PullRefusesATopLevelNameWithALeadingDot(string name, bool stripPrefix)
    {
        _fake.AddText(name, "x");
        _fake.AddText("new_/scripts/app.js", "y");

        var result = await _service.PullAsync(PullOpts(stripPrefix), null);

        result.Errors.Should().ContainSingle(e => e.Name == name && e.Error.Contains("start with a dot"));
        result.Pulled.Should().ContainSingle(p => p.Name == "new_/scripts/app.js");
        Directory.EnumerateFileSystemEntries(_folder).Select(Path.GetFileName).Should().NotContain(e => e!.StartsWith('.') && e != ".ppds");
    }

    /// <summary>A file that an earlier version wrote to such a path is still updated; only a new one is an error.</summary>
    [Theory]
    [InlineData("new_/.config/app.js", ".config/app.js", true)]
    [InlineData("new_/.config/app.js", "other/app.js", false)]
    [InlineData("new_/.ppds/app.js", ".ppds/app.js", false)]
    public async Task PullUpdatesATopLevelDotPathOnlyWhenItIsAlreadyTrackedThere(string name, string trackedPath, bool updated)
    {
        _fake.AddText("new_/scripts/app.js", "y");
        await _service.PullAsync(PullOpts(stripPrefix: true), null);
        var local = Path.Combine(_folder, trackedPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        await File.WriteAllTextAsync(local, "old");
        var tracking = (await WebResourceTrackingFile.ReadAsync(_folder))!;
        var resources = new Dictionary<string, TrackedResource>(tracking.Resources);
        resources[name] = resources["new_/scripts/app.js"] with
        {
            LocalPath = trackedPath,
            Hash = await WebResourceTrackingFile.ComputeHashAsync(local, CancellationToken.None)
        };
        await WebResourceTrackingFile.WriteAsync(_folder, tracking with { Resources = resources });
        _fake.AddText(name, "new");

        var result = await _service.PullAsync(PullOpts(stripPrefix: true), null);

        result.Errors.Select(e => e.Name).Should().Equal(updated ? [] : [name]);
        (await File.ReadAllTextAsync(local)).Should().Be(updated ? "new" : "old");
    }

    /// <summary>With its prefix the same web resource has a folder of its own, and is pulled as before.</summary>
    [Fact]
    public async Task PullKeepsADottedFolderBelowThePublisherPrefix()
    {
        _fake.AddText("new_/.tool/settings.json", "x");

        var result = await _service.PullAsync(PullOpts(), null);

        result.Errors.Should().BeEmpty();
        File.Exists(Path.Combine(_folder, "new_", ".tool", "settings.json")).Should().BeTrue();
    }

    /// <summary>Push sends only files of its own folder, whatever the tracking file says, and then sends nothing at all.</summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task PushRefusesATrackingFileThatNamesAFileOutsideTheFolder(bool fullPath, bool dryRun, bool overwriteConflicts)
    {
        const string name = "new_/scripts/app.js";
        _fake.AddText(name, "original");
        _fake.AddText("new_/scripts/other.js", "original");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "scripts", "other.js"), "edited");
        // A sibling whose name starts with the folder's name: a comparison without the separator would accept it.
        var outside = _folder + "-outside.txt";
        await File.WriteAllTextAsync(outside, "not for upload");
        try
        {
            var tracking = (await WebResourceTrackingFile.ReadAsync(_folder))!;
            var resources = new Dictionary<string, TrackedResource>(tracking.Resources);
            resources[name] = resources[name] with { LocalPath = fullPath ? outside : Path.Combine("..", Path.GetFileName(outside)) };
            await WebResourceTrackingFile.WriteAsync(_folder, tracking with { Resources = resources });

            var refused = await Assert.ThrowsAsync<PpdsException>(
                () => _service.PushAsync(PushOpts(dryRun: dryRun, overwriteConflicts: overwriteConflicts), null));

            refused.ErrorCode.Should().Be(ErrorCodes.Validation.SchemaInvalid);
            refused.UserMessage.Should().Contain(name).And.NotContain("other.js").And.Contain("Nothing was pushed");
            _fake.UpdateContentCallCount.Should().Be(0);
        }
        finally
        {
            File.Delete(outside);
        }
    }

    /// <summary>Push sends nothing when a link takes a tracked file out of the folder, on the file or on a folder above it.</summary>
    [Theory]
    [InlineData("file", false, false)]
    [InlineData("file", true, false)]
    [InlineData("file", false, true)]
    [InlineData("folder", false, false)]
    [InlineData("chain", false, false)]
    [InlineData("circle", false, false)]
    public async Task PushRefusesAFileThatALinkTakesOutOfTheFolder(string kind, bool dryRun, bool overwriteConflicts)
    {
        const string name = "new_/scripts/app.js";
        _fake.AddText(name, "original");
        _fake.AddText("new_/other.js", "original");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "other.js"), "edited");
        var scripts = Path.Combine(_folder, "new_", "scripts");
        var file = Path.Combine(scripts, "app.js");
        // A sibling whose name starts with the folder's name: a comparison without the separator would accept it.
        var outside = Directory.CreateDirectory(_folder + "-outside").FullName;
        await File.WriteAllTextAsync(Path.Combine(outside, "app.js"), "not for upload");
        try
        {
            File.Delete(file);
            switch (kind)
            {
                case "file":
                    if (!TryLink(() => File.CreateSymbolicLink(file, Path.Combine(outside, "app.js")))) return;
                    break;
                case "folder":
                    Directory.Delete(scripts);
                    if (!TryLink(() => Directory.CreateSymbolicLink(scripts, outside))) return;
                    break;
                case "chain":
                    // Out of the folder only in the second step, and with a relative target.
                    if (!TryLink(() => Directory.CreateSymbolicLink(Path.Combine(_folder, "hop"), Path.Combine("..", Path.GetFileName(outside))))) return;
                    File.CreateSymbolicLink(file, Path.Combine("..", "..", "hop", "app.js"));
                    break;
                case "circle":
                    if (!TryLink(() => File.CreateSymbolicLink(file, "app.js"))) return;
                    break;
            }

            var refused = await Assert.ThrowsAsync<PpdsException>(
                () => _service.PushAsync(PushOpts(dryRun: dryRun, overwriteConflicts: overwriteConflicts), null));

            refused.ErrorCode.Should().Be(ErrorCodes.Validation.PathOutsideWorkspace);
            refused.UserMessage.Should().Contain(name).And.NotContain("other.js").And.Contain("Nothing was pushed");
            _fake.UpdateContentCallCount.Should().Be(0);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    /// <summary>A junction needs no special rights, so it is the link that a Windows user makes most often.</summary>
    [WindowsOnlyFact]
    public async Task PushRefusesAFileBelowAJunctionOutOfTheFolder()
    {
        _fake.AddText("new_/scripts/app.js", "original");
        await _service.PullAsync(PullOpts(), null);
        var scripts = Path.Combine(_folder, "new_", "scripts");
        Directory.Delete(scripts, recursive: true);
        var outside = Directory.CreateDirectory(_folder + "-outside").FullName;
        await File.WriteAllTextAsync(Path.Combine(outside, "app.js"), "not for upload");
        try
        {
            using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                Path.Combine(System.Environment.SystemDirectory, "cmd.exe"), $"/c mklink /J \"{scripts}\" \"{outside}\"") { UseShellExecute = false })!)
            {
                await mklink.WaitForExitAsync();
                mklink.ExitCode.Should().Be(0);
            }

            var refused = await Assert.ThrowsAsync<PpdsException>(() => _service.PushAsync(PushOpts(), null));

            refused.ErrorCode.Should().Be(ErrorCodes.Validation.PathOutsideWorkspace);
            _fake.UpdateContentCallCount.Should().Be(0);
        }
        finally
        {
            if (Directory.Exists(scripts)) Directory.Delete(scripts);
            Directory.Delete(outside, recursive: true);
        }
    }

    /// <summary>The folder itself may be a link, and so may a file or folder in it that stays in it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PushSendsAFileThatLinksKeepInTheFolder(bool absoluteTarget)
    {
        const string name = "new_/scripts/app.js";
        _fake.AddText(name, "original");
        await _service.PullAsync(PullOpts(), null);
        var file = Path.Combine(_folder, "new_", "scripts", "app.js");
        File.Delete(file);
        Directory.CreateDirectory(Path.Combine(_folder, "dist"));
        await File.WriteAllTextAsync(Path.Combine(_folder, "dist", "app.js"), "built");
        var alias = _folder + "-alias";
        if (!TryLink(() => Directory.CreateSymbolicLink(alias, _folder))) return;
        try
        {
            File.CreateSymbolicLink(file, absoluteTarget ? Path.Combine(alias, "dist", "app.js") : Path.Combine("..", "..", "dist", "app.js"));

            foreach (var folder in new[] { alias, _folder })
            {
                var result = await _service.PushAsync(PushOpts(dryRun: true) with { Folder = folder }, null);

                result.Pushed.Should().ContainSingle(p => p.Name == name);
            }
        }
        finally
        {
            Directory.Delete(alias);
        }
    }

    /// <summary>Pull writes nothing through a link out of the folder, or to the files of a tool in it. The rest is pulled.</summary>
    [Theory]
    [InlineData("folder", false)]
    [InlineData("new file", false)]
    [InlineData("tracked file", false)]
    [InlineData("tracked file", true)]
    [InlineData("tool folder", false)]
    public async Task PullWritesNothingThroughALinkThatLeadsAway(string kind, bool force)
    {
        const string name = "new_/scripts/app.js";
        _fake.AddText(name, "original");
        _fake.AddText("new_/other.js", "original");
        var scripts = Path.Combine(_folder, "new_", "scripts");
        var file = Path.Combine(scripts, "app.js");
        // A sibling whose name starts with the folder's name: a comparison without the separator would accept it.
        var outside = Directory.CreateDirectory(_folder + "-outside").FullName;
        var target = Path.Combine(outside, "app.js");
        try
        {
            switch (kind)
            {
                case "folder":
                    Directory.CreateDirectory(Path.Combine(_folder, "new_"));
                    if (!TryLink(() => Directory.CreateSymbolicLink(scripts, outside))) return;
                    break;
                case "new file":
                    Directory.CreateDirectory(scripts);
                    if (!TryLink(() => File.CreateSymbolicLink(file, target))) return;
                    break;
                case "tracked file":
                    // The recorded hash is that of the outside file, so it doesn't count as edited.
                    await _service.PullAsync(PullOpts(), null);
                    File.Move(file, target);
                    if (!TryLink(() => File.CreateSymbolicLink(file, target))) return;
                    _fake.AddText(name, "changed");
                    break;
                case "tool folder":
                    target = Path.Combine(Directory.CreateDirectory(Path.Combine(_folder, ".tool")).FullName, "app.js");
                    Directory.CreateDirectory(Path.Combine(_folder, "new_"));
                    if (!TryLink(() => Directory.CreateSymbolicLink(scripts, Path.Combine("..", ".tool")))) return;
                    break;
            }

            var result = await _service.PullAsync(PullOpts() with { Force = force }, null);

            result.Errors.Should().ContainSingle(e => e.Name == name && e.Error.Contains("a link leads"));
            File.ReadAllText(Path.Combine(_folder, "new_", "other.js")).Should().Be("original");
            if (kind == "tracked file")
                File.ReadAllText(target).Should().Be("original");
            else
                File.Exists(target).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    /// <summary>The folder itself may be a link, and so may a folder in it that stays in it.</summary>
    [Fact]
    public async Task PullWritesThroughLinksThatStayInTheFolder()
    {
        _fake.AddText("new_/scripts/app.js", "original");
        Directory.CreateDirectory(Path.Combine(_folder, "src"));
        Directory.CreateDirectory(Path.Combine(_folder, "new_"));
        var alias = _folder + "-alias";
        if (!TryLink(() => Directory.CreateSymbolicLink(alias, _folder))) return;
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_folder, "new_", "scripts"), Path.Combine("..", "src"));

            var result = await _service.PullAsync(PullOpts() with { Folder = alias }, null);

            result.Errors.Should().BeEmpty();
            File.ReadAllText(Path.Combine(_folder, "src", "app.js")).Should().Be("original");
        }
        finally
        {
            Directory.Delete(alias);
        }
    }

    /// <summary>The same for a junction, which needs no special rights on Windows.</summary>
    [WindowsOnlyFact]
    public async Task PullWritesNothingThroughAJunctionOutOfTheFolder()
    {
        const string name = "new_/scripts/app.js";
        _fake.AddText(name, "original");
        var scripts = Path.Combine(_folder, "new_", "scripts");
        Directory.CreateDirectory(Path.Combine(_folder, "new_"));
        var outside = Directory.CreateDirectory(_folder + "-outside").FullName;
        try
        {
            using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                Path.Combine(System.Environment.SystemDirectory, "cmd.exe"), $"/c mklink /J \"{scripts}\" \"{outside}\"") { UseShellExecute = false })!)
            {
                await mklink.WaitForExitAsync();
                mklink.ExitCode.Should().Be(0);
            }

            var result = await _service.PullAsync(PullOpts(), null);

            result.Errors.Should().ContainSingle(e => e.Name == name && e.Error.Contains("a link leads"));
            Directory.GetFiles(outside).Should().BeEmpty();
        }
        finally
        {
            if (Directory.Exists(scripts)) Directory.Delete(scripts);
            Directory.Delete(outside, recursive: true);
        }
    }

    /// <summary>PPDS's own files are not written through a link either.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheTrackingFileIsNotWrittenThroughALink(bool wholeFolder)
    {
        _fake.AddText("new_/app.js", "original");
        var outside = Directory.CreateDirectory(_folder + "-outside").FullName;
        var target = Path.Combine(outside, "webresources.json.tmp");
        await File.WriteAllTextAsync(target, "keep");
        var own = Path.Combine(_folder, ".ppds");
        try
        {
            if (wholeFolder)
            {
                Directory.CreateDirectory(_folder);
                if (!TryLink(() => Directory.CreateSymbolicLink(own, outside))) return;

                var refusals = new[]
                {
                    await Assert.ThrowsAsync<PpdsException>(() => _service.PullAsync(PullOpts(), null)),
                    await Assert.ThrowsAsync<PpdsException>(() => _service.PushAsync(PushOpts(), null))
                };
                refusals.Should().OnlyContain(r => r.ErrorCode == ErrorCodes.Validation.PathOutsideWorkspace);
                Directory.GetFiles(outside).Should().Equal(target);
            }
            else
            {
                Directory.CreateDirectory(own);
                if (!TryLink(() => File.CreateSymbolicLink(Path.Combine(own, "webresources.json.tmp"), target))) return;

                await _service.PullAsync(PullOpts(), null);

                (await WebResourceTrackingFile.ReadAsync(_folder))!.Resources.Should().ContainKey("new_/app.js");
            }

            File.ReadAllText(target).Should().Be("keep");
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    /// <summary>A changed tracking file, or a link, must not make push send a file of Git or another tool.</summary>
    [Theory]
    [InlineData(".git/config", false)]
    [InlineData("sub/.env", false)]
    [InlineData(".git/config", true)]
    public async Task PushRefusesAToolFileThatTheWebResourceIsNotNamedAfter(string toolFile, bool byLink)
    {
        const string name = "new_/app.js";
        _fake.AddText(name, "original");
        await _service.PullAsync(PullOpts(), null);
        var path = Path.Combine(_folder, toolFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "not for upload");
        if (byLink)
        {
            var file = Path.Combine(_folder, "new_", "app.js");
            File.Delete(file);
            if (!TryLink(() => File.CreateSymbolicLink(file, path))) return;
        }
        else
        {
            var tracking = (await WebResourceTrackingFile.ReadAsync(_folder))!;
            await WebResourceTrackingFile.WriteAsync(_folder, tracking with
            {
                Resources = new Dictionary<string, TrackedResource> { [name] = tracking.Resources[name] with { LocalPath = toolFile } }
            });
        }

        var refused = await Assert.ThrowsAsync<PpdsException>(() => _service.PushAsync(PushOpts(), null));

        refused.ErrorCode.Should().Be(ErrorCodes.Validation.SchemaInvalid);
        refused.UserMessage.Should().Contain(name).And.Contain("Nothing was pushed");
        _fake.UpdateContentCallCount.Should().Be(0);
    }

    /// <summary>The tracking file must not make a dot file its own by naming the web resource after it.</summary>
    [Fact]
    public async Task PushRefusesADotFileThatDataverseKnowsByAnotherName()
    {
        const string name = "new_/app.js";
        _fake.AddText(name, "original");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(Path.Combine(_folder, ".env"), "not for upload");
        var tracking = (await WebResourceTrackingFile.ReadAsync(_folder))!;
        await WebResourceTrackingFile.WriteAsync(_folder, tracking with
        {
            Resources = new Dictionary<string, TrackedResource> { [".env"] = tracking.Resources[name] with { LocalPath = ".env" } }
        });

        var refused = await Assert.ThrowsAsync<PpdsException>(() => _service.PushAsync(PushOpts(overwriteConflicts: true), null));

        refused.UserMessage.Should().Contain("Nothing was pushed").And.Contain(name);
        _fake.UpdateContentCallCount.Should().Be(0);
    }

    /// <summary>When Dataverse can't say the name, nothing is sent and the error says why.</summary>
    [Fact]
    public async Task PushSendsNoDotFileWhenItsNameCannotBeRead()
    {
        const string name = "new_/lib/.config/app.js";
        _fake.AddText(name, "original");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "lib", ".config", "app.js"), "edited");
        _fake.GetFault = new TimeoutException("raw text");

        var refused = await Assert.ThrowsAsync<PpdsException>(() => _service.PushAsync(PushOpts(overwriteConflicts: true), null));

        refused.ErrorCode.Should().Be(ErrorCodes.Connection.Timeout);
        _fake.UpdateContentCallCount.Should().Be(0);
    }

    /// <summary>Windows opens .git also as GIT~1.</summary>
    [Theory]
    [InlineData(".git", false, true)]
    [InlineData("GIT~1", true, true)]
    [InlineData("ENV~12.X", true, true)]
    [InlineData("GIT~1", false, false)]
    [InlineData("backup~", true, false)]
    [InlineData("app.js", true, false)]
    public void AShortWindowsNameCountsAsADotName(string part, bool windows, bool expected)
        => WebResourceSyncService.IsDotName(part, windows).Should().Be(expected);

    /// <summary>A link that stays in the folder does not hide that the dot name is the web resource's own.</summary>
    [Fact]
    public async Task PushSendsADotPathBelowALinkThatStaysInTheFolder()
    {
        const string name = "new_/lib/.config/app.js";
        _fake.AddText(name, "original");
        Directory.CreateDirectory(Path.Combine(_folder, "shared"));
        Directory.CreateDirectory(Path.Combine(_folder, "new_"));
        if (!TryLink(() => Directory.CreateSymbolicLink(Path.Combine(_folder, "new_", "lib"), Path.Combine("..", "shared")))) return;
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(Path.Combine(_folder, "shared", ".config", "app.js"), "edited");

        var result = await _service.PushAsync(PushOpts(dryRun: true), null);

        result.Pushed.Should().ContainSingle(p => p.Name == name);
    }

    /// <summary>A link that appears while the text is downloaded is not followed either.</summary>
    [Fact]
    public async Task PullDoesNotFollowALinkPutThereDuringTheDownload()
    {
        const string name = "new_/scripts/app.js";
        _fake.AddText(name, "original");
        var scripts = Path.Combine(_folder, "new_", "scripts");
        var outside = Directory.CreateDirectory(_folder + "-outside").FullName;
        try
        {
            var linked = true;
            _fake.ContentReadFault = _ =>
            {
                Directory.CreateDirectory(Path.Combine(_folder, "new_"));
                linked = TryLink(() => Directory.CreateSymbolicLink(scripts, outside));
                return null;
            };

            var result = await _service.PullAsync(PullOpts(), null);

            if (!linked) return;
            result.Errors.Should().ContainSingle(e => e.Name == name && e.Error.Contains("a link leads"));
            Directory.GetFiles(outside).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    /// <summary>A web resource that is itself named with a dot is still pushed, with and without its prefix.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PushSendsADotPathThatIsTheWebResourcesOwn(bool stripPrefix)
    {
        const string name = "new_/lib/.config/app.js";
        _fake.AddText(name, "original");
        await _service.PullAsync(PullOpts(stripPrefix), null);
        await File.WriteAllTextAsync(Path.Combine(_folder, stripPrefix ? "" : "new_", "lib", ".config", "app.js"), "edited");

        var result = await _service.PushAsync(PushOpts(dryRun: true), null);

        result.Pushed.Should().ContainSingle(p => p.Name == name);
    }

    private sealed class WindowsOnlyFactAttribute : FactAttribute
    {
        public WindowsOnlyFactAttribute()
        {
            if (!OperatingSystem.IsWindows())
                Skip = "Junctions exist on Windows only.";
        }
    }

    // On Windows, making a symbolic link needs developer mode or administrator rights.
    private static bool TryLink(Action create)
    {
        try
        {
            create();
            return true;
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>AC-WR-55: tracking-file merge retains skipped entries and prunes resources removed from server.</summary>
    [Fact]
    public async Task PullMergesTrackingFile()
    {
        _fake.AddText("new_/a.js", "a-original");
        _fake.AddText("new_/b.js", "b-original");
        _fake.AddText("new_/c.js", "c-original");
        await _service.PullAsync(PullOpts(), null);

        // Modify a.js locally so it gets skipped on next pull; remove c from the server
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "a.js"), "a-modified-locally");
        _fake.UpdateText("new_/a.js", "a-server-update");
        _fake.Remove("new_/c.js");

        var result = await _service.PullAsync(PullOpts(), null);
        var tracking = await WebResourceTrackingFile.ReadAsync(_folder);

        tracking.Should().NotBeNull();
        // a.js: skipped, retains its prior tracking entry
        tracking!.Resources.Should().ContainKey("new_/a.js");
        // b.js: still on server, refreshed
        tracking.Resources.Should().ContainKey("new_/b.js");
        // c.js: pruned (no longer on server)
        tracking.Resources.Should().NotContainKey("new_/c.js");
        result.Skipped.Should().Contain(s => s.Name == "new_/a.js");
    }

    /// <summary>AC-WR-50: round-trip pull → edit → push leaves tracking entry consistent.</summary>
    [Fact]
    public async Task RoundTripPullEditPush()
    {
        _fake.AddText("new_/scripts/app.js", "alert('v1');");
        await _service.PullAsync(PullOpts(), null);

        var localFile = Path.Combine(_folder, "new_", "scripts", "app.js");
        await File.WriteAllTextAsync(localFile, "alert('v2');");

        var pushResult = await _service.PushAsync(PushOpts(), null);

        pushResult.Pushed.Should().ContainSingle(p => p.Name == "new_/scripts/app.js");
        pushResult.Conflicts.Should().BeEmpty();
        _fake.GetContent("new_/scripts/app.js").Should().Be("alert('v2');");
    }

    /// <summary>AC-WR-43: push skips files whose hash matches the tracked baseline.</summary>
    [Fact]
    public async Task PushSkipsUnchangedFiles()
    {
        _fake.AddText("new_/scripts/app.js", "x");
        await _service.PullAsync(PullOpts(), null);
        // No local edits

        var result = await _service.PushAsync(PushOpts(), null);

        result.Pushed.Should().BeEmpty();
        result.Skipped.Should().ContainSingle(s => s.Name == "new_/scripts/app.js" && s.Reason == "unchanged");
        _fake.UpdateContentCallCount.Should().Be(0);
    }

    /// <summary>
    /// A file in an old Windows encoding was stored with replacement characters, and the push reported success (#2527).
    /// Now nothing is sent, also not the good files, and also with <c>--overwrite-conflicts</c> or <c>--dry-run</c>.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PushRefusesDamagedFilesBeforeItSendsAnything(bool overwriteConflicts, bool dryRun)
    {
        foreach (var name in new[] { "new_/a.js", "new_/b.js", "new_/c.js" }) _fake.AddText(name, "v1");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "a.js"), "alert('Größe');");
        await File.WriteAllBytesAsync(Path.Combine(_folder, "new_", "b.js"), Encoding.Latin1.GetBytes("alert('Größe');"));
        await File.WriteAllBytesAsync(Path.Combine(_folder, "new_", "c.js"), Encoding.Latin1.GetBytes("alert('Maß');"));

        var push = () => _service.PushAsync(PushOpts(overwriteConflicts: overwriteConflicts, dryRun: dryRun), null);

        var error = (await push.Should().ThrowAsync<PpdsException>()).Which;
        error.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
        error.UserMessage.Should().Be("Nothing was pushed, because 2 changed file(s) are not valid UTF-8 text: new_/b.js, new_/c.js. Save them as UTF-8 and push again.");
        _fake.UpdateContentCallCount.Should().Be(0);
        _fake.GetContent("new_/a.js").Should().Be("v1");
    }

    /// <summary>
    /// #2534: a folder pulled by an older version holds replacement characters as valid UTF-8. The server still holds the
    /// original, and its time is the recorded one, so nothing else stops the push. The other file is still pushed.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PushRefusesAFileThatAnOlderPullDamaged(bool overwriteConflicts, bool dryRun)
    {
        _fake.AddText("new_/old.js", "alert('Gr\uFFFD\uFFFDe');");
        _fake.AddText("new_/good.js", "v1");
        await _service.PullAsync(PullOpts(), null);
        _fake.ContentReadFault = name => name == "new_/old.js" ? new PpdsException(ErrorCodes.WebResource.NotEditable, "not valid UTF-8") : null;
        await File.AppendAllTextAsync(Path.Combine(_folder, "new_", "old.js"), "// edited");
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "good.js"), "v2");

        var result = await _service.PushAsync(PushOpts(overwriteConflicts: overwriteConflicts, dryRun: dryRun), null);

        var error = result.Errors.Should().ContainSingle().Which;
        error.Name.Should().Be("new_/old.js");
        error.Error.Should().Contain("Put the right characters back into the file and push again");
        result.Pushed.Should().ContainSingle(p => p.Name == "new_/good.js");
        _fake.UpdateContentCallCount.Should().Be(dryRun ? 0 : 1);
    }

    /// <summary>#2534: once its characters are put back, the file is pushed, although the server's text still cannot be read before.</summary>
    [Fact]
    public async Task PushAcceptsTheRepairedFile()
    {
        _fake.AddText("new_/old.js", "alert('Gr\uFFFD\uFFFDe');");
        await _service.PullAsync(PullOpts(), null);
        _fake.ContentReadFault = _ => _fake.UpdateContentCallCount == 0 ? new PpdsException(ErrorCodes.WebResource.NotEditable, "not valid UTF-8") : null;
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "old.js"), "alert('Größe');");

        var result = await _service.PushAsync(PushOpts(), null);

        result.Errors.Should().BeEmpty();
        _fake.GetContent("new_/old.js").Should().Be("alert('Größe');");
    }

    /// <summary>#2534: a script may contain the replacement character on purpose. Without a readable draft that is not known, so nothing is sent.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PushSendsAReplacementCharacterOnlyWhenTheServersTextCanBeRead(bool readable)
    {
        _fake.AddText("new_/a.js", "text.replace('\uFFFD', '')");
        await _service.PullAsync(PullOpts(), null);
        if (!readable) _fake.ContentReadFault = _ => new PpdsException(ErrorCodes.Connection.Throttled, "Too many requests.");
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "a.js"), "text.replace('\uFFFD', '?')");

        var result = await _service.PushAsync(PushOpts(), null);

        _fake.UpdateContentCallCount.Should().Be(readable ? 1 : 0);
        if (readable) result.Errors.Should().BeEmpty();
        else result.Errors.Should().ContainSingle().Which.Error.Should().Contain("Too many requests.");
    }

    /// <summary>AC-WR-44: server-side change detected as conflict; no upload occurs.</summary>
    [Fact]
    public async Task PushDetectsServerConflict()
    {
        _fake.AddText("new_/scripts/app.js", "v1");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "scripts", "app.js"), "v2-local");
        // Bump server modifiedOn behind our back
        _fake.BumpModifiedOn("new_/scripts/app.js");

        var result = await _service.PushAsync(PushOpts(), null);

        result.Conflicts.Should().ContainSingle(c => c.Name == "new_/scripts/app.js");
        result.Pushed.Should().BeEmpty();
        _fake.UpdateContentCallCount.Should().Be(0);
    }

    /// <summary>AC-WR-45: --overwrite-conflicts bypasses conflict detection and uploads anyway.</summary>
    [Fact]
    public async Task PushOverwriteConflictsSkipsConflictCheck()
    {
        _fake.AddText("new_/scripts/app.js", "v1");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "scripts", "app.js"), "v2-local");
        _fake.BumpModifiedOn("new_/scripts/app.js");

        var result = await _service.PushAsync(PushOpts(overwriteConflicts: true), null);

        result.Conflicts.Should().BeEmpty();
        result.Pushed.Should().ContainSingle();
        _fake.UpdateContentCallCount.Should().Be(1);
        Assert.Null(_fake.LastExpectedVersion);
    }

    /// <summary>#1716: allowing another environment does not skip conflict detection.</summary>
    [Fact]
    public async Task PushAllowOtherEnvironment_DoesNotSkipConflictCheck()
    {
        _fake.AddText("new_/scripts/app.js", "v1");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "scripts", "app.js"), "v2-local");
        _fake.BumpModifiedOn("new_/scripts/app.js");

        var result = await _service.PushAsync(PushOpts(allowOtherEnvironment: true), null);

        result.Conflicts.Should().ContainSingle(c => c.Name == "new_/scripts/app.js");
        result.Pushed.Should().BeEmpty();
        _fake.UpdateContentCallCount.Should().Be(0);
    }

    /// <summary>AC-WR-46: --dry-run reports planned uploads without mutation.</summary>
    [Fact]
    public async Task PushDryRunNoMutation()
    {
        _fake.AddText("new_/scripts/app.js", "v1");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "scripts", "app.js"), "v2-local");

        var result = await _service.PushAsync(PushOpts(dryRun: true), null);

        result.DryRun.Should().BeTrue();
        result.Pushed.Should().ContainSingle(p => p.Name == "new_/scripts/app.js");
        _fake.UpdateContentCallCount.Should().Be(0);
        _fake.GetContent("new_/scripts/app.js").Should().Be("v1");
    }

    [Fact]
    public async Task MissingVersionReportsAnErrorBeforeUpload()
    {
        _fake.AddText("new_/a.js", "v1");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "a.js"), "v2");
        _fake.RowVersion = null;

        var result = await _service.PushAsync(PushOpts(), null);

        Assert.Contains("no row version", Assert.Single(result.Errors).Error);
        Assert.Empty(result.Conflicts);
        Assert.Empty(result.Pushed);
        Assert.Equal(0, _fake.UpdateContentCallCount);
    }

    [Fact]
    public async Task ConcurrentEditDuringUploadRestoresTrackingAndPublishesOnlySuccessfulUpload()
    {
        _fake.AddText("new_/a.js", "v1");
        _fake.AddText("new_/b.js", "v1");
        await _service.PullAsync(PullOpts(), null);
        var before = (await WebResourceTrackingFile.ReadAsync(_folder))!;
        foreach (var file in new[] { "a.js", "b.js" })
            await File.WriteAllTextAsync(Path.Combine(_folder, "new_", file), "v2");
        _fake.UpdateFault = name => name == "new_/b.js" ? new PpdsException(ErrorCodes.WebResource.Conflict, "Concurrent edit") : null;

        var result = await _service.PushAsync(PushOpts(publish: true), null);

        Assert.Equal("412", _fake.LastExpectedVersion);
        Assert.Equal("new_/a.js", Assert.Single(result.Pushed).Name);
        Assert.Equal("new_/b.js", Assert.Single(result.Conflicts).Name);
        Assert.Empty(result.Errors);
        Assert.Equal(_fake.IdOf("new_/a.js"), Assert.Single(Assert.Single(_fake.PublishCalls)));
        var after = (await WebResourceTrackingFile.ReadAsync(_folder))!;
        Assert.Equal(before.Resources["new_/b.js"], after.Resources["new_/b.js"]);
    }

    /// <summary>AC-WR-47: --publish only publishes successfully uploaded resources.</summary>
    [Fact]
    public async Task PushWithPublishCallsPublishAsync()
    {
        _fake.AddText("new_/a.js", "v1");
        _fake.AddText("new_/b.js", "v1");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "a.js"), "v2");
        // b.js unchanged → should not be in publish set

        var result = await _service.PushAsync(PushOpts(publish: true), null);

        // Make precision-loss bugs in tracking-file ModifiedOn round-trip fail visibly:
        // if any conflict were spuriously detected, the affected resource would not be uploaded
        // and the publish counts below would silently disagree with intent.
        result.Conflicts.Should().BeEmpty();
        result.PublishedCount.Should().Be(1);
        _fake.PublishCalls.Should().ContainSingle();
        _fake.PublishCalls[0].Should().HaveCount(1);
        _fake.PublishCalls[0][0].Should().Be(_fake.IdOf("new_/a.js"));
    }

    /// <summary>AC-WR-48: tracking file is updated with new modifiedOn and hash after upload.</summary>
    [Fact]
    public async Task PushUpdatesTrackingFile()
    {
        _fake.AddText("new_/scripts/app.js", "v1");
        await _service.PullAsync(PullOpts(), null);

        var trackingBefore = await WebResourceTrackingFile.ReadAsync(_folder);
        var hashBefore = trackingBefore!.Resources["new_/scripts/app.js"].Hash;

        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "scripts", "app.js"), "v2-changed");
        _fake.SetNextWriteModifiedOn("new_/scripts/app.js", new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc));

        await _service.PushAsync(PushOpts(), null);

        var trackingAfter = await WebResourceTrackingFile.ReadAsync(_folder);
        var entry = trackingAfter!.Resources["new_/scripts/app.js"];
        entry.Hash.Should().NotBe(hashBefore);
        entry.ModifiedOn.Should().Be(new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc));
    }

    /// <summary>AC-WR-53: push skips binary types (read-only) with warning reason.</summary>
    [Fact]
    public async Task PushSkipsBinaryTypes()
    {
        _fake.AddBinary("new_/images/logo.png", type: 5);
        await _service.PullAsync(PullOpts(), null);

        var result = await _service.PushAsync(PushOpts(), null);

        result.Skipped.Should().ContainSingle(s => s.Name == "new_/images/logo.png" && s.Reason == "binary type (read-only)");
        _fake.UpdateContentCallCount.Should().Be(0);
    }

    /// <summary>AC-WR-54: tracked files missing from disk are warned and skipped, not deleted.</summary>
    [Fact]
    public async Task PushSkipsDeletedFiles()
    {
        _fake.AddText("new_/scripts/app.js", "v1");
        await _service.PullAsync(PullOpts(), null);

        File.Delete(Path.Combine(_folder, "new_", "scripts", "app.js"));

        var result = await _service.PushAsync(PushOpts(), null);

        result.Skipped.Should().ContainSingle(s => s.Name == "new_/scripts/app.js" && s.Reason == "file deleted");
        _fake.UpdateContentCallCount.Should().Be(0);
    }

    [Fact]
    public async Task PushErrorsOnEnvironmentMismatch_WhenNotAllowed()
    {
        _fake.AddText("new_/scripts/app.js", "v1");
        await _service.PullAsync(PullOpts(envUrl: "https://org-A.crm.dynamics.com"), null);

        var act = async () => await _service.PushAsync(PushOpts(envUrl: "https://org-B.crm.dynamics.com"), null);

        await act.Should().ThrowAsync<PPDS.Cli.Infrastructure.Errors.PpdsException>()
            .Where(ex => ex.ErrorCode == PPDS.Cli.Infrastructure.Errors.ErrorCodes.Connection.InvalidEnvironmentUrl
                && ex.Message.Contains("--allow-other-environment")
                && ex.Message.Contains("pulled from 'https://org-A.crm.dynamics.com'. Connect to the environment the folder was pulled from, or use --allow-other-environment")
                && ex.Message.Contains("The conflict check still runs against the connected environment")
                && !ex.Message.Contains("--overwrite-conflicts")
                && !ex.Message.Contains("--overwrite"));
    }

    /// <summary>#1716 review: a tracking file without an environment URL is refused with wording that says so.</summary>
    [Fact]
    public async Task PushErrorsOnEnvironmentMismatch_WhenTrackingRecordsNoEnvironment()
    {
        _fake.AddText("new_/scripts/app.js", "v1");
        await _service.PullAsync(PullOpts(envUrl: ""), null);
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "scripts", "app.js"), "v2-local");

        var act = async () => await _service.PushAsync(PushOpts(envUrl: "https://org-B.crm.dynamics.com"), null);

        await act.Should().ThrowAsync<PPDS.Cli.Infrastructure.Errors.PpdsException>()
            .Where(ex => ex.ErrorCode == PPDS.Cli.Infrastructure.Errors.ErrorCodes.Connection.InvalidEnvironmentUrl
                && ex.Message.Contains("the tracking file does not record the environment the folder was pulled from")
                && ex.Message.Contains("Pull into a new folder from the environment you mean to push to")
                && !ex.Message.Contains("Pull the folder again")
                && !ex.Message.Contains("Connect to the environment the folder was pulled from")
                && !ex.Message.Contains("''")
                && ex.Message.Contains("--allow-other-environment")
                && !ex.Message.Contains("--overwrite-conflicts"));
        _fake.UpdateContentCallCount.Should().Be(0);
    }

    /// <summary>#1716: overwriting conflicts does not also allow a push to another environment.</summary>
    [Fact]
    public async Task PushEnvironmentMismatch_OverwriteConflictsAlone_IsRefused()
    {
        _fake.AddText("new_/scripts/app.js", "v1");
        await _service.PullAsync(PullOpts(envUrl: "https://org-A.crm.dynamics.com"), null);
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "scripts", "app.js"), "v2-local");

        var act = async () => await _service.PushAsync(
            PushOpts(overwriteConflicts: true, envUrl: "https://org-B.crm.dynamics.com"), null);

        // The refusal must not claim a conflict check will protect a push that has turned it off.
        await act.Should().ThrowAsync<PPDS.Cli.Infrastructure.Errors.PpdsException>()
            .Where(ex => ex.ErrorCode == PPDS.Cli.Infrastructure.Errors.ErrorCodes.Connection.InvalidEnvironmentUrl
                && ex.Message.Contains("--allow-other-environment")
                && !ex.Message.Contains("conflict check still runs")
                && !ex.Message.Contains("--overwrite-conflicts"));
        _fake.UpdateContentCallCount.Should().Be(0);
    }

    /// <summary>#1716: the environment check is lifted only by AllowOtherEnvironment.</summary>
    [Fact]
    public async Task PushEnvironmentMismatch_AllowOtherEnvironment_Pushes()
    {
        _fake.AddText("new_/scripts/app.js", "v1");
        await _service.PullAsync(PullOpts(envUrl: "https://org-A.crm.dynamics.com"), null);
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "scripts", "app.js"), "v2-local");

        var result = await _service.PushAsync(
            PushOpts(allowOtherEnvironment: true, envUrl: "https://org-B.crm.dynamics.com"), null);

        result.Pushed.Should().ContainSingle();
        _fake.UpdateContentCallCount.Should().Be(1);
    }

    /// <summary>#2020: a push to another environment changes nothing the tracking file records.</summary>
    [Fact]
    public async Task PushToOtherEnvironment_LeavesTrackingFileUnchanged()
    {
        _fake.AddText("new_/scripts/app.js", "v1");
        await _service.PullAsync(PullOpts(envUrl: "https://org-A.crm.dynamics.com"), null);
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "scripts", "app.js"), "v2-local");
        var trackingPath = Path.Combine(_folder, WebResourceTrackingFile.TrackingFileRelativePath);
        var before = await File.ReadAllBytesAsync(trackingPath);
        _fake.SetNextWriteModifiedOn("new_/scripts/app.js", new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc));

        var result = await _service.PushAsync(
            PushOpts(overwriteConflicts: true, allowOtherEnvironment: true, envUrl: "https://org-B.crm.dynamics.com"), null);

        result.Pushed.Should().ContainSingle();
        (await File.ReadAllBytesAsync(trackingPath)).Should().Equal(before);
        _fake.GetModifiedOnCallCount.Should().Be(0);
    }

    /// <summary>#2020: the same environment, however the URL is written, is still recorded, with or without the option.</summary>
    [Theory]
    [InlineData("https://org-A.crm.dynamics.com", false)]
    [InlineData("https://org-A.crm.dynamics.com", true)]
    [InlineData("https://ORG-a.crm.dynamics.com/", true)]
    [InlineData("http://org-A.crm.dynamics.com", false)]
    public async Task PushToRecordedEnvironment_UpdatesTrackingFile(string connectedUrl, bool allowOtherEnvironment)
    {
        _fake.AddText("new_/scripts/app.js", "v1");
        await _service.PullAsync(PullOpts(envUrl: "https://org-A.crm.dynamics.com"), null);
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "scripts", "app.js"), "v2-local");
        var stamp = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        _fake.SetNextWriteModifiedOn("new_/scripts/app.js", stamp);

        await _service.PushAsync(PushOpts(allowOtherEnvironment: allowOtherEnvironment, envUrl: connectedUrl), null);

        var tracking = await WebResourceTrackingFile.ReadAsync(_folder);
        tracking!.EnvironmentUrl.Should().Be("https://org-A.crm.dynamics.com");
        tracking.Resources["new_/scripts/app.js"].ModifiedOn.Should().Be(stamp);
        tracking.Resources["new_/scripts/app.js"].Hash.Should().Be(
            await WebResourceTrackingFile.ComputeHashAsync(Path.Combine(_folder, "new_", "scripts", "app.js")));
    }

    [Fact]
    public async Task PushErrorsOnMissingTrackingFile()
    {
        // No pull performed → no tracking file
        var act = async () => await _service.PushAsync(PushOpts(), null);

        await act.Should().ThrowAsync<PPDS.Cli.Infrastructure.Errors.PpdsException>()
            .Where(ex => ex.ErrorCode == PPDS.Cli.Infrastructure.Errors.ErrorCodes.Validation.FileNotFound);
    }

    /// <summary>R2: PullAsync threads CancellationToken through the call chain — pre-cancelled token aborts.</summary>
    [Fact]
    public async Task PullAsyncRespectsCancellationToken()
    {
        _fake.AddText("new_/scripts/app.js", "x");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = async () => await _service.PullAsync(PullOpts(), null, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>R2: PushAsync threads CancellationToken through the call chain — pre-cancelled token aborts.</summary>
    [Fact]
    public async Task PushAsyncRespectsCancellationToken()
    {
        _fake.AddText("new_/scripts/app.js", "v1");
        await _service.PullAsync(PullOpts(), null);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = async () => await _service.PushAsync(PushOpts(), null, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ─── Pull into a folder tracked for another environment ─────────────────────

    private const string App = "new_/scripts/app.js";
    private const string EnvA = "https://org-a.crm.dynamics.com";
    private const string EnvB = "https://org-b.crm.dynamics.com";

    private string AppPath => Path.Combine(_folder, "new_", "scripts", "app.js");
    private string TrackingPath => Path.Combine(_folder, WebResourceTrackingFile.TrackingFileRelativePath);

    private async Task<TrackedResource> TrackedAppAsync() => (await WebResourceTrackingFile.ReadAsync(_folder))!.Resources[App];

    private static PpdsException Unavailable() => new(ErrorCodes.External.ServiceUnavailable, "Dataverse is unavailable.");

    private static string HashOf(byte[] bytes) => WebResourceTrackingFile.ComputeHash(bytes);

    private static string HashOf(string text) => WebResourceTrackingFile.ComputeHash(Encoding.UTF8.GetBytes(text));

    [Theory]
    [InlineData(false, null, null)]   // full pull
    [InlineData(false, "app", null)]  // filtered by name
    [InlineData(false, null, 3)]      // filtered by type
    [InlineData(true, null, null)]    // forced
    [InlineData(true, "app", 3)]      // forced and filtered
    public async Task Pull_FolderTrackedForAnotherEnvironment_IsRefused_BeforeAnyServerCall(bool force, string? namePattern, int? type)
    {
        _fake.AddText(App, "v1");
        await _service.PullAsync(PullOpts(envUrl: EnvA), null);
        await File.WriteAllTextAsync(AppPath, "local edit");
        _fake.UpdateText(App, "server v2");
        var trackingBefore = await File.ReadAllBytesAsync(TrackingPath);
        var lists = _fake.ListCallCount;
        var reads = _fake.GetContentCallCount;

        var act = () => _service.PullAsync(
            PullOpts(force: force, namePattern: namePattern, typeCodes: type is { } t ? new[] { t } : null, envUrl: EnvB), null);

        await act.Should().ThrowAsync<PpdsException>()
            .Where(ex => ex.ErrorCode == ErrorCodes.Connection.InvalidEnvironmentUrl
                && ex.Message.Contains(EnvA) && ex.Message.Contains(EnvB)
                && ex.Message.Contains("pull into a new folder"));
        _fake.ListCallCount.Should().Be(lists);
        _fake.GetContentCallCount.Should().Be(reads);
        (await File.ReadAllBytesAsync(TrackingPath)).Should().Equal(trackingBefore);
        (await File.ReadAllTextAsync(AppPath)).Should().Be("local edit");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pull_LegacyTrackingWithEntriesButNoEnvironment_IsRefused_BeforeAnyServerCall(bool force)
    {
        _fake.AddText(App, "server");
        Directory.CreateDirectory(Path.GetDirectoryName(AppPath)!);
        await File.WriteAllTextAsync(AppPath, "legacy");
        await WebResourceTrackingFile.WriteAsync(_folder, new WebResourceTrackingFile(
            1, EnvironmentUrl: "", null, false, DateTime.UtcNow,
            new Dictionary<string, TrackedResource>
            {
                [App] = new(_fake.IdOf(App), DateTime.UtcNow, HashOf("legacy"), Path.Combine("new_", "scripts", "app.js"), 3),
            }));
        var trackingBefore = await File.ReadAllBytesAsync(TrackingPath);

        var act = () => _service.PullAsync(PullOpts(force: force, envUrl: EnvA), null);

        await act.Should().ThrowAsync<PpdsException>()
            .Where(ex => ex.ErrorCode == ErrorCodes.Connection.InvalidEnvironmentUrl
                && ex.Message.Contains("Pull into a new folder") && !ex.Message.Contains("''"));
        _fake.ListCallCount.Should().Be(0);
        _fake.GetContentCallCount.Should().Be(0);
        (await File.ReadAllBytesAsync(TrackingPath)).Should().Equal(trackingBefore);
        (await File.ReadAllTextAsync(AppPath)).Should().Be("legacy");
    }

    /// <summary>A folder without a tracking file keeps the existing policy: existing files are skipped, not refused.</summary>
    [Fact]
    public async Task Pull_EmptyLegacyTracking_InterruptedAfterWritingFile_RefusesOtherEnvironmentBeforeListing()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(TrackingPath)!);
        await File.WriteAllTextAsync(TrackingPath, """{"version":1,"resources":{}}""");
        _fake.AddText(App, "environment A");
        using var cancellation = new CancellationTokenSource();
        var progress = new Mock<IOperationProgress>();
        progress.Setup(p => p.ReportProgress(1, 1, App)).Callback(cancellation.Cancel);

        var first = () => _service.PullAsync(PullOpts(envUrl: EnvA), progress.Object, cancellation.Token);
        await first.Should().ThrowAsync<OperationCanceledException>();
        (await File.ReadAllTextAsync(AppPath)).Should().Be("environment A");
        var interruptedTracking = await File.ReadAllBytesAsync(TrackingPath);

        var otherOrg = new FakeWebResourceService();
        otherOrg.AddText(App, "environment B");
        var otherService = new WebResourceSyncService(otherOrg, NullLogger<WebResourceSyncService>.Instance);
        var second = () => otherService.PullAsync(PullOpts(envUrl: EnvB, force: true), null);
        await second.Should().ThrowAsync<PpdsException>().Where(ex => ex.ErrorCode == ErrorCodes.Connection.InvalidEnvironmentUrl);
        otherOrg.ListCallCount.Should().Be(0);
        otherOrg.GetContentCallCount.Should().Be(0);
        (await File.ReadAllTextAsync(AppPath)).Should().Be("environment A");
        (await File.ReadAllBytesAsync(TrackingPath)).Should().Equal(interruptedTracking);
        var marker = await WebResourceTrackingFile.ReadAsync(_folder);
        marker!.EnvironmentUrl.Should().Be(EnvA);
        marker.Resources.Should().BeEmpty();

        var retry = await _service.PullAsync(PullOpts(envUrl: EnvA, force: true), null);
        retry.Pulled.Should().ContainSingle(r => r.Name == App);
        (await WebResourceTrackingFile.ReadAsync(_folder))!.Resources.Should().ContainKey(App);
    }

    [Fact]
    public async Task Pull_UntrackedFolder_SkipsExistingFiles_AndRecordsTheEnvironment()
    {
        _fake.AddText(App, "server");
        _fake.AddText("new_/scripts/other.js", "other");
        Directory.CreateDirectory(Path.GetDirectoryName(AppPath)!);
        await File.WriteAllTextAsync(AppPath, "mine");

        var result = await _service.PullAsync(PullOpts(envUrl: EnvA), null);

        result.Skipped.Should().ContainSingle(s => s.Name == App && s.Reason == "untracked local file exists");
        result.Pulled.Should().ContainSingle(p => p.Name == "new_/scripts/other.js");
        (await File.ReadAllTextAsync(AppPath)).Should().Be("mine");
        (await WebResourceTrackingFile.ReadAsync(_folder))!.EnvironmentUrl.Should().Be(EnvA);
    }

    [Fact]
    public async Task Pull_InterruptedFirstPull_RecordsTheEnvironment_SoARetryWorks_AndAnotherEnvironmentIsRefused()
    {
        _fake.AddText(App, "v1");
        _fake.TrackConcurrency = true;
        _fake.HoldContentUntilInFlight = 2; // one resource: its download waits until the pull is cancelled
        using var cts = new CancellationTokenSource();

        var pull = _service.PullAsync(PullOpts(envUrl: EnvA), null, cts.Token);
        await WaitUntilAsync(() => Volatile.Read(ref _fake.GetContentCallCount) > 0, "the first download to start");
        cts.Cancel();
        await FluentActions.Awaiting(() => pull).Should().ThrowAsync<OperationCanceledException>();

        var interrupted = await WebResourceTrackingFile.ReadAsync(_folder);
        interrupted!.EnvironmentUrl.Should().Be(EnvA);
        interrupted.Resources.Should().BeEmpty();
        File.Exists(AppPath).Should().BeFalse();

        var other = () => _service.PullAsync(PullOpts(envUrl: EnvB), null);
        await other.Should().ThrowAsync<PpdsException>()
            .Where(ex => ex.ErrorCode == ErrorCodes.Connection.InvalidEnvironmentUrl);

        _fake.HoldContentUntilInFlight = 0;
        var retry = await _service.PullAsync(PullOpts(envUrl: EnvA), null);

        retry.Pulled.Should().ContainSingle(p => p.Name == App);
        (await TrackedAppAsync()).Hash.Should().Be(HashOf("v1"));
    }

    // ─── Unconfirmed pushes (pending writes) ─────────────────────────────────────

    /// <summary>Pull v1, replace the file with <paramref name="edited"/>, and push while the read-back fails.</summary>
    private async Task PushWithFailedReadBackAsync(byte[] edited)
    {
        _fake.AddText(App, "v1");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllBytesAsync(AppPath, edited);

        _fake.ContentReadFault = _ => Unavailable();
        var result = await _service.PushAsync(PushOpts(), null);
        _fake.ContentReadFault = null;

        result.Pushed.Should().ContainSingle(p => p.Name == App);
        result.Errors.Should().ContainSingle(e => e.Name == App && e.Error.Contains("not confirmed"));
        _fake.UpdateContentCallCount.Should().Be(1);
    }

    private Task PushWithFailedReadBackAsync(string edited = "v2-local") => PushWithFailedReadBackAsync(Encoding.UTF8.GetBytes(edited));

    [Fact]
    public async Task Push_ReadBackFails_KeepsThePendingWrite_ThenSendsNothingMore_AndANewEditSendsExactlyOne()
    {
        await PushWithFailedReadBackAsync();

        var pending = await TrackedAppAsync();
        pending.Pending.Should().Be(new PendingWrite(HashOf("v2-local"), HashOf("v2-local")));
        pending.Hash.Should().Be(HashOf("v1"), "the baseline stays at the last verified state");
        (await File.ReadAllTextAsync(TrackingPath)).Should().Contain($"\"version\": {WebResourceTrackingFile.PendingWriteVersion}");

        var again = await _service.PushAsync(PushOpts(), null);

        again.Errors.Should().BeEmpty();
        again.Conflicts.Should().BeEmpty();
        again.Pushed.Should().BeEmpty();
        again.Skipped.Should().ContainSingle(s => s.Name == App && s.Reason == "unchanged");
        _fake.UpdateContentCallCount.Should().Be(1);
        var reconciled = await TrackedAppAsync();
        reconciled.Pending.Should().BeNull();
        reconciled.Hash.Should().Be(HashOf("v2-local"));
        (await File.ReadAllTextAsync(TrackingPath)).Should().Contain($"\"version\": {WebResourceTrackingFile.CurrentVersion}");

        await File.WriteAllTextAsync(AppPath, "v3-local");
        var third = await _service.PushAsync(PushOpts(), null);

        third.Pushed.Should().ContainSingle(p => p.Name == App);
        third.Errors.Should().BeEmpty();
        _fake.UpdateContentCallCount.Should().Be(2);
        _fake.GetContent(App).Should().Be("v3-local");
    }

    [Fact]
    public async Task Push_ConflictAfterConfirmingEarlierUpload_KeepsReconciledBaseline()
    {
        var confirmedAt = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        _fake.SetNextWriteModifiedOn(App, confirmedAt);
        await PushWithFailedReadBackAsync();
        var before = await TrackedAppAsync();
        Assert.NotNull(before.Pending);
        Assert.Equal(HashOf("v1"), before.Hash);

        await File.WriteAllTextAsync(AppPath, "v3-local");
        _fake.UpdateFault = _ => new PpdsException(ErrorCodes.WebResource.Conflict, "Concurrent edit");
        var result = await _service.PushAsync(PushOpts(), null);

        Assert.True(Assert.Single(result.Conflicts).ChangedDuringUpload);
        Assert.Empty(result.Errors);
        Assert.Empty(result.Pushed);
        Assert.Equal(2, _fake.UpdateContentCallCount);
        var after = await TrackedAppAsync();
        Assert.Equal(before with { Pending = null, Hash = HashOf("v2-local"), ContentHash = HashOf("v2-local"), ModifiedOn = confirmedAt }, after);
    }

    [Fact]
    public async Task Push_PendingWithTheLocalFileRevertedToTheOldBaseline_UploadsIt()
    {
        await PushWithFailedReadBackAsync();
        await File.WriteAllTextAsync(AppPath, "v1");

        var result = await _service.PushAsync(PushOpts(), null);

        result.Pushed.Should().ContainSingle(p => p.Name == App);
        result.Errors.Should().BeEmpty();
        _fake.UpdateContentCallCount.Should().Be(2);
        _fake.GetContent(App).Should().Be("v1");
        (await TrackedAppAsync()).Should().Match<TrackedResource>(t => t.Pending == null && t.Hash == HashOf("v1"));
    }

    /// <summary>A byte-order mark is dropped from the text sent, so the file hash and the sent text are compared separately.</summary>
    [Fact]
    public async Task Push_PendingBomFile_IsConfirmedAgainstTheSentText_AndNothingIsUploadedAgain()
    {
        var bom = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("alert('bom');")).ToArray();
        await PushWithFailedReadBackAsync(bom);
        _fake.GetContent(App).Should().Be("alert('bom');");
        (await TrackedAppAsync()).Pending.Should().Be(new PendingWrite(HashOf(bom), HashOf("alert('bom');")));

        var again = await _service.PushAsync(PushOpts(), null);

        again.Errors.Should().BeEmpty();
        again.Pushed.Should().BeEmpty();
        _fake.UpdateContentCallCount.Should().Be(1);
        (await TrackedAppAsync()).Hash.Should().Be(HashOf(bom));
    }

    /// <summary>Valid empty text is a confirmed upload, not a missing or failed read.</summary>
    [Fact]
    public async Task Push_PendingEmptyText_IsConfirmedAsEmptyContent()
    {
        await PushWithFailedReadBackAsync(string.Empty);
        _fake.GetContent(App).Should().BeEmpty();

        var again = await _service.PushAsync(PushOpts(), null);

        again.Errors.Should().BeEmpty();
        again.Conflicts.Should().BeEmpty();
        _fake.UpdateContentCallCount.Should().Be(1);
        (await TrackedAppAsync()).Pending.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Push_PendingWhoseDraftCannotBeRead_UploadsNothing_EvenANewEdit_AndKeepsThePendingWrite(bool overwriteConflicts)
    {
        await PushWithFailedReadBackAsync();
        await File.WriteAllTextAsync(AppPath, "v3-local");
        var trackingBefore = await File.ReadAllBytesAsync(TrackingPath);
        _fake.ContentReadFault = _ => Unavailable();

        var result = await _service.PushAsync(PushOpts(overwriteConflicts: overwriteConflicts), null);

        result.Errors.Should().ContainSingle(e => e.Name == App && e.Error.Contains("not confirmed") && e.Error.Contains("Dataverse is unavailable."));
        result.Pushed.Should().BeEmpty();
        result.Conflicts.Should().BeEmpty();
        _fake.UpdateContentCallCount.Should().Be(1);
        (await File.ReadAllBytesAsync(TrackingPath)).Should().Equal(trackingBefore);
    }

    /// <summary>Absent, unavailable and empty stay distinct: a draft without content is an error, not empty text or a deletion.</summary>
    [Fact]
    public async Task Push_PendingWhoseDraftComesBackWithoutContent_IsAnError()
    {
        await PushWithFailedReadBackAsync();
        _fake.UpdateText(App, null!);
        var trackingBefore = await File.ReadAllBytesAsync(TrackingPath);

        var result = await _service.PushAsync(PushOpts(overwriteConflicts: true), null);

        result.Errors.Should().ContainSingle(e => e.Name == App && e.Error.Contains("without the content"));
        result.Conflicts.Should().BeEmpty();
        result.Pushed.Should().BeEmpty();
        _fake.UpdateContentCallCount.Should().Be(1);
        (await File.ReadAllBytesAsync(TrackingPath)).Should().Equal(trackingBefore);
    }

    [Fact]
    public async Task Push_PendingResourceGoneFromServer_IsAConflict_EvenWithOverwrite_AndPullKeepsTheEntry()
    {
        await PushWithFailedReadBackAsync();
        _fake.Remove(App);

        var result = await _service.PushAsync(PushOpts(overwriteConflicts: true), null);

        result.Conflicts.Should().ContainSingle(c => c.Name == App && c.ServerModifiedOn == null);
        result.Pushed.Should().BeEmpty();
        _fake.UpdateContentCallCount.Should().Be(1);

        await _service.PullAsync(PullOpts(), null);
        (await TrackedAppAsync()).Pending.Should().NotBeNull();
    }

    [Fact]
    public async Task Push_SomeoneElseWritesBetweenTheUploadAndItsReadBack_IsReported_ThenAConflict_AndPullKeepsTheLocalFile()
    {
        _fake.AddText(App, "v1");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(AppPath, "v2-local");
        _fake.AfterUpdate = name =>
        {
            _fake.AfterUpdate = null;
            _fake.EditOnServer(name, "someone else", DateTime.UtcNow.AddMinutes(10));
        };

        var first = await _service.PushAsync(PushOpts(), null);

        first.Errors.Should().ContainSingle(e => e.Name == App && e.Error.Contains("does not hold the text that was sent"));
        (await TrackedAppAsync()).Pending.Should().NotBeNull();

        var second = await _service.PushAsync(PushOpts(), null);

        second.Conflicts.Should().ContainSingle(c => c.Name == App);
        second.Pushed.Should().BeEmpty();
        _fake.UpdateContentCallCount.Should().Be(1);
        _fake.GetContent(App).Should().Be("someone else");

        // The local file is the only copy of the unconfirmed upload: an unforced pull does not replace it.
        var pull = await _service.PullAsync(PullOpts(), null);

        pull.Skipped.Should().ContainSingle(s => s.Name == App && s.Reason == "locally modified");
        (await File.ReadAllTextAsync(AppPath)).Should().Be("v2-local");
        (await TrackedAppAsync()).Pending.Should().NotBeNull();
    }

    [Fact]
    public async Task Pull_PendingConfirmedByTheDraft_RefreshesTheFile_AndClearsThePendingWrite()
    {
        await PushWithFailedReadBackAsync();

        var pull = await _service.PullAsync(PullOpts(), null);

        pull.Pulled.Should().ContainSingle(p => p.Name == App);
        (await File.ReadAllTextAsync(AppPath)).Should().Be("v2-local");
        (await TrackedAppAsync()).Pending.Should().BeNull();
    }

    [Fact]
    public async Task Push_FileEditedDuringTheUpload_RecordsTheBytesSent_AndTheEditIsPushedNext()
    {
        _fake.AddText(App, "v1");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(AppPath, "v2-local");
        _fake.AfterUpdate = _ =>
        {
            _fake.AfterUpdate = null;
            File.WriteAllText(AppPath, "v3-during-upload");
        };

        var first = await _service.PushAsync(PushOpts(), null);

        first.Errors.Should().BeEmpty();
        _fake.GetContent(App).Should().Be("v2-local");
        (await TrackedAppAsync()).Hash.Should().Be(HashOf("v2-local"));

        var second = await _service.PushAsync(PushOpts(), null);

        second.Pushed.Should().ContainSingle(p => p.Name == App);
        _fake.UpdateContentCallCount.Should().Be(2);
        _fake.GetContent(App).Should().Be("v3-during-upload");
    }

    [Fact]
    public async Task Push_CancelledDuringPublish_KeepsThePendingWrite_AndTheNextPushConfirmsItWithoutUploading()
    {
        _fake.AddText(App, "v1");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(AppPath, "v2-local");
        using var cts = new CancellationTokenSource();
        _fake.OnPublish = cts.Cancel;

        var act = () => _service.PushAsync(PushOpts(publish: true), null, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _fake.OnPublish = null;
        var afterCancel = await TrackedAppAsync();
        afterCancel.Pending.Should().NotBeNull();
        afterCancel.Hash.Should().Be(HashOf("v1"));

        var next = await _service.PushAsync(PushOpts(), null);

        next.Pushed.Should().BeEmpty();
        next.Errors.Should().BeEmpty();
        _fake.UpdateContentCallCount.Should().Be(1);
        // On the server, but still to be published.
        (await TrackedAppAsync()).Should().Match<TrackedResource>(t => t.Pending!.Publish && t.Hash == HashOf("v2-local"));
    }

    /// <summary>An upload that did not land leaves the draft at the baseline's modified time; the retry uploads normally.</summary>
    [Fact]
    public async Task Push_UploadFails_ThenTheRetryUploads()
    {
        _fake.AddText(App, "v1");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(AppPath, "v2-local");
        _fake.UpdateFault = _ => Unavailable();

        var first = await _service.PushAsync(PushOpts(), null);

        first.Pushed.Should().BeEmpty();
        first.Errors.Should().ContainSingle(e => e.Name == App);
        (await TrackedAppAsync()).Pending.Should().NotBeNull();
        _fake.GetContent(App).Should().Be("v1");

        _fake.UpdateFault = null;
        var retry = await _service.PushAsync(PushOpts(), null);

        retry.Pushed.Should().ContainSingle(p => p.Name == App);
        retry.Errors.Should().BeEmpty();
        retry.Conflicts.Should().BeEmpty();
        _fake.GetContent(App).Should().Be("v2-local");
        (await TrackedAppAsync()).Should().Match<TrackedResource>(t => t.Pending == null && t.Hash == HashOf("v2-local"));
    }

    /// <summary>GH #2098: a request that gets no answer in time ends as a cancelled task, which stopped the whole push.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Push_OneUploadTimesOut_TheOtherIsPushedPublishedAndRecorded(bool sent)
    {
        const string other = "new_/scripts/other.js";
        _fake.AddText(App, "v1");
        _fake.AddText(other, "v1");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(AppPath, "v2-local");
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "scripts", "other.js"), "v2-other");
        var timeout = new TaskCanceledException();
        // The pooled client sets this on a write that was sent and not answered.
        if (sent) timeout.Data[ExceptionMapper.WriteNotAnsweredKey] = true;
        _fake.UpdateFault = name => name == App ? timeout : null;

        var result = await _service.PushAsync(PushOpts(publish: true), null);

        result.Pushed.Should().ContainSingle(p => p.Name == other);
        result.PublishedCount.Should().Be(1);
        _fake.PublishCalls.Should().ContainSingle().Which.Should().Equal(_fake.IdOf(other));
        var error = result.Errors.Should().ContainSingle(e => e.Name == App).Which;
        error.NotAnswered.Should().Be(sent);
        error.Error.Contains("may have been made", StringComparison.Ordinal).Should().Be(sent);
        var tracked = (await WebResourceTrackingFile.ReadAsync(_folder))!.Resources;
        tracked[other].Should().Match<TrackedResource>(t => t.Pending == null && t.Hash == HashOf("v2-other"));
        tracked[App].Should().Match<TrackedResource>(t => t.Pending != null && t.Hash == HashOf("v1"));
    }

    [Fact]
    public async Task Push_StoppedDuringAnUpload_Stops()
    {
        _fake.AddText(App, "v1");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(AppPath, "v2-local");
        using var stop = new CancellationTokenSource();
        _fake.UpdateFault = _ =>
        {
            stop.Cancel();
            return new TaskCanceledException { Data = { [ExceptionMapper.WriteNotAnsweredKey] = true } };
        };

        var act = () => _service.PushAsync(PushOpts(publish: true), null, stop.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _fake.PublishCalls.Should().BeEmpty();
        (await TrackedAppAsync()).Pending.Should().NotBeNull();
    }

    /// <summary>Review of #2517: the next push took a file that had arrived for unchanged, and nothing ever published it.</summary>
    [Theory]
    [InlineData("answer lost")]
    [InlineData("stopped")]
    [InlineData("publish failed")]
    public async Task Push_AfterAnUploadThatWasNotPublished_TheNextPushWithPublishPublishesIt(string first)
    {
        _fake.AddText(App, "v1");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(AppPath, "v2-local");
        using var stop = new CancellationTokenSource();
        if (first == "publish failed") _fake.OnPublish = () => throw Unavailable();
        else _fake.AfterUpdate = _ =>
        {
            if (first == "stopped") stop.Cancel();
            throw new TaskCanceledException { Data = { [ExceptionMapper.WriteNotAnsweredKey] = true } };
        };
        try
        {
            var result = await _service.PushAsync(PushOpts(publish: true), null, stop.Token);
            result.PublishedCount.Should().Be(0);
            result.Errors.Should().ContainSingle();
            if (first == "publish failed") result.Errors[0].Error.Should().Contain(App).And.Contain("next push with --publish");
        }
        catch (OperationCanceledException) when (first == "stopped") { }
        _fake.GetContent(App).Should().Be("v2-local");
        _fake.AfterUpdate = null;

        // A publish that fails must not make the file count as done.
        _fake.PublishCalls.Clear();
        _fake.OnPublish = () => throw Unavailable();
        (await _service.PushAsync(PushOpts(publish: true), null)).Errors.Should().ContainSingle(e => e.Name == "(publish)");
        _fake.OnPublish = null;
        // Neither does a push without --publish, or a pull.
        (await _service.PushAsync(PushOpts(), null)).Skipped.Should().ContainSingle(s => s.Name == App && s.Reason == "unchanged, publish still pending");
        (await _service.PullAsync(PullOpts(), null)).Pulled.Should().ContainSingle(p => p.Name == App);
        var next = await _service.PushAsync(PushOpts(publish: true), null);

        next.Errors.Should().BeEmpty();
        next.Pushed.Should().BeEmpty();
        next.PublishedCount.Should().Be(1);
        _fake.PublishCalls.Should().HaveCount(2).And.AllSatisfy(ids => ids.Should().Equal(_fake.IdOf(App)));
        _fake.UpdateContentCallCount.Should().Be(1);
        (await TrackedAppAsync()).Should().Match<TrackedResource>(t => t.Pending == null && t.Hash == HashOf("v2-local"));

        // Now it is done: nothing is published a second time.
        (await _service.PushAsync(PushOpts(publish: true), null)).PublishedCount.Should().Be(0);
        _fake.PublishCalls.Should().HaveCount(2);

        // The publish changed the modified time, which is no change by somebody else.
        await File.WriteAllTextAsync(AppPath, "v3-local");
        var edited = await _service.PushAsync(PushOpts(publish: true), null);
        edited.Conflicts.Should().BeEmpty();
        edited.PublishedCount.Should().Be(1);
        _fake.GetContent(App).Should().Be("v3-local");
    }

    [Fact]
    public async Task Push_EditedAfterAFailedPublish_IsUploadedWithoutPublish_AndPublishedByTheNextPushThatPublishes()
    {
        _fake.AddText(App, "v1");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(AppPath, "v2-local");
        _fake.OnPublish = () => throw Unavailable();
        await _service.PushAsync(PushOpts(publish: true), null);
        _fake.OnPublish = null;
        await File.WriteAllTextAsync(AppPath, "v3-local");

        var upload = await _service.PushAsync(PushOpts(), null);
        var publish = await _service.PushAsync(PushOpts(publish: true), null);

        upload.Pushed.Should().ContainSingle(p => p.Name == App);
        upload.PublishedCount.Should().Be(0);
        publish.Pushed.Should().BeEmpty();
        publish.PublishedCount.Should().Be(1);
        (await TrackedAppAsync()).Should().Match<TrackedResource>(t => t.Pending == null && t.Hash == HashOf("v3-local"));
    }

    // ─── "Did not land" needs the baseline's text as well as its time ──────────

    /// <summary>Pull v1, edit to v2-local, and push while the upload fails: the server keeps v1, the write stays pending.</summary>
    private async Task<DateTime> PushWithFailedUploadAsync()
    {
        _fake.AddText(App, "v1");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(AppPath, "v2-local");
        _fake.UpdateFault = _ => Unavailable();

        var first = await _service.PushAsync(PushOpts(), null);

        _fake.UpdateFault = null;
        first.Pushed.Should().BeEmpty();
        _fake.UpdateContentCallCount.Should().Be(1);
        _fake.GetContent(App).Should().Be("v1");
        var tracked = await TrackedAppAsync();
        tracked.Pending.Should().NotBeNull();
        tracked.ContentHash.Should().Be(HashOf("v1"), "pull records the baseline text with its time");
        return tracked.ModifiedOn!.Value;
    }

    /// <summary>The progress counts a file whose upload failed too, so it does not look as if the push had stopped (#2622).</summary>
    [Fact]
    public async Task Push_WhenAnUploadFails_ProgressStillReachesTheTotal()
    {
        const string other = "new_/scripts/other.js";
        _fake.AddText(App, "v1");
        _fake.AddText(other, "v1");
        await _service.PullAsync(PullOpts(), null);
        await File.WriteAllTextAsync(AppPath, "v2");
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(AppPath)!, "other.js"), "v2");
        var failed = 0;
        _fake.UpdateFault = _ => Interlocked.Increment(ref failed) == 1 ? Unavailable() : null;
        var progress = new RecordingOperationProgress();

        var result = await _service.PushAsync(PushOpts(), progress);

        result.Pushed.Should().ContainSingle();
        result.Errors.Should().ContainSingle();
        progress.ProgressCalls.Select(call => (call.Current, call.Total)).Should().Equal((1, 2), (2, 2));
    }

    [Fact]
    public async Task Pull_LeavesTheSummaryToTheCommand()
    {
        _fake.AddText(App, "v1");
        var progress = new RecordingOperationProgress();

        await _service.PullAsync(PullOpts(), progress);

        progress.CompleteMessages.Should().BeEmpty();
    }

    /// <summary>A draft that still holds the baseline's text with the baseline's time: the upload did not land and is retried.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Push_PendingThatDidNotLand_DraftHoldsTheBaselineTextAndTime_IsRetried(bool overwriteConflicts)
    {
        await PushWithFailedUploadAsync();

        var retry = await _service.PushAsync(PushOpts(overwriteConflicts: overwriteConflicts), null);

        retry.Pushed.Should().ContainSingle(p => p.Name == App);
        retry.Conflicts.Should().BeEmpty();
        retry.Errors.Should().BeEmpty();
        _fake.UpdateContentCallCount.Should().Be(2);
        _fake.GetContent(App).Should().Be("v2-local");
        (await TrackedAppAsync()).Should().Match<TrackedResource>(t =>
            t.Pending == null && t.Hash == HashOf("v2-local") && t.ContentHash == HashOf("v2-local"));
    }

    /// <summary>Someone else's text with the baseline's time is not the baseline: a conflict, never a retry over it.</summary>
    [Fact]
    public async Task Push_PendingWhoseDraftHasTheBaselineTimeButThirdPartyText_IsAConflict_NotARetry()
    {
        var baselineTime = await PushWithFailedUploadAsync();
        _fake.EditOnServer(App, "someone else", baselineTime);
        var trackingBefore = await File.ReadAllBytesAsync(TrackingPath);

        var result = await _service.PushAsync(PushOpts(), null);

        result.Conflicts.Should().ContainSingle(c => c.Name == App);
        result.Pushed.Should().BeEmpty();
        result.Errors.Should().BeEmpty();
        _fake.UpdateContentCallCount.Should().Be(1);
        _fake.GetContent(App).Should().Be("someone else");
        (await File.ReadAllBytesAsync(TrackingPath)).Should().Equal(trackingBefore, "the pending write is kept, not restored");
    }

    /// <summary>--overwrite-conflicts still overwrites an existing draft read with its text and an actual time.</summary>
    [Fact]
    public async Task Push_PendingWhoseDraftHasTheBaselineTimeButThirdPartyText_WithOverwriteConflicts_UploadsTheLocalFile()
    {
        var baselineTime = await PushWithFailedUploadAsync();
        _fake.EditOnServer(App, "someone else", baselineTime);

        var result = await _service.PushAsync(PushOpts(overwriteConflicts: true), null);

        result.Pushed.Should().ContainSingle(p => p.Name == App);
        result.Conflicts.Should().BeEmpty();
        result.Errors.Should().BeEmpty();
        _fake.UpdateContentCallCount.Should().Be(2);
        _fake.GetContent(App).Should().Be("v2-local");
        (await TrackedAppAsync()).Should().Match<TrackedResource>(t =>
            t.Pending == null && t.Hash == HashOf("v2-local") && t.ContentHash == HashOf("v2-local"));
    }

    /// <summary>
    /// A draft without a modified time is not a known state: a conflict whatever it holds, also with
    /// --overwrite-conflicts; nothing is restored or uploaded and the pending write is kept.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Push_PendingWhoseDraftHasNoModifiedTime_IsAConflict_EvenWithOverwrite(bool overwriteConflicts, bool thirdPartyText)
    {
        await PushWithFailedUploadAsync();
        if (thirdPartyText)
        {
            _fake.EditOnServer(App, "someone else", DateTime.UtcNow.AddMinutes(10));
        }
        _fake.DraftWithoutModifiedOn = true;
        var trackingBefore = await File.ReadAllBytesAsync(TrackingPath);

        var result = await _service.PushAsync(PushOpts(overwriteConflicts: overwriteConflicts), null);

        result.Conflicts.Should().ContainSingle(c => c.Name == App && c.ServerModifiedOn == null);
        result.Pushed.Should().BeEmpty();
        _fake.UpdateContentCallCount.Should().Be(1);
        _fake.GetContent(App).Should().Be(thirdPartyText ? "someone else" : "v1");
        (await File.ReadAllBytesAsync(TrackingPath)).Should().Equal(trackingBefore);
    }

    /// <summary>
    /// An entry that does not record the baseline text (written before it was recorded) or the baseline time cannot
    /// prove the draft is the baseline, even when the draft really is: a conflict, not a retry. Only an explicit
    /// --overwrite-conflicts uploads, because the draft exists and was read with an actual time.
    /// </summary>
    [Theory]
    [InlineData("no baseline text", false)]
    [InlineData("no baseline text", true)]
    [InlineData("no baseline time", false)]
    [InlineData("no baseline time", true)]
    public async Task Push_PendingWhoseBaselineIsUnknown_IsAConflict_UnlessOverwriteConflicts(string unknown, bool overwriteConflicts)
    {
        await PushWithFailedUploadAsync();
        var tracking = (await WebResourceTrackingFile.ReadAsync(_folder))!;
        var entry = tracking.Resources[App];
        var legacy = unknown == "no baseline text" ? entry with { ContentHash = null } : entry with { ModifiedOn = null };
        await WebResourceTrackingFile.WriteAsync(_folder, tracking with
        {
            Resources = new Dictionary<string, TrackedResource>(tracking.Resources, StringComparer.OrdinalIgnoreCase) { [App] = legacy },
        });
        var trackingBefore = await File.ReadAllBytesAsync(TrackingPath);

        var result = await _service.PushAsync(PushOpts(overwriteConflicts: overwriteConflicts), null);

        result.Errors.Should().BeEmpty();
        if (overwriteConflicts)
        {
            result.Pushed.Should().ContainSingle(p => p.Name == App);
            result.Conflicts.Should().BeEmpty();
            _fake.UpdateContentCallCount.Should().Be(2);
            _fake.GetContent(App).Should().Be("v2-local");
            (await TrackedAppAsync()).Should().Match<TrackedResource>(t =>
                t.Pending == null && t.Hash == HashOf("v2-local") && t.ContentHash == HashOf("v2-local"));
        }
        else
        {
            result.Conflicts.Should().ContainSingle(c => c.Name == App);
            result.Pushed.Should().BeEmpty();
            _fake.UpdateContentCallCount.Should().Be(1);
            _fake.GetContent(App).Should().Be("v1");
            (await File.ReadAllBytesAsync(TrackingPath)).Should().Equal(trackingBefore);
        }
    }

    [Fact]
    public async Task Push_DryRunWithAPendingWrite_ReconcilesInMemoryOnly()
    {
        await PushWithFailedReadBackAsync();
        await File.WriteAllTextAsync(AppPath, "v3-local");
        var trackingBefore = await File.ReadAllBytesAsync(TrackingPath);

        var result = await _service.PushAsync(PushOpts(dryRun: true), null);

        result.DryRun.Should().BeTrue();
        result.Pushed.Should().ContainSingle(p => p.Name == App);
        _fake.UpdateContentCallCount.Should().Be(1);
        (await File.ReadAllBytesAsync(TrackingPath)).Should().Equal(trackingBefore);
    }

    [Fact]
    public async Task Push_ToAnotherEnvironmentWithAPendingWrite_LeavesTheTrackingFileByteIdentical_AndDoesNotReconcile()
    {
        await PushWithFailedReadBackAsync();
        var trackingBefore = await File.ReadAllBytesAsync(TrackingPath);
        var reads = _fake.GetContentCallCount;

        var result = await _service.PushAsync(
            PushOpts(overwriteConflicts: true, allowOtherEnvironment: true, envUrl: EnvB), null);

        result.OtherEnvironment.Should().BeTrue();
        result.Pushed.Should().ContainSingle(p => p.Name == App);
        result.Errors.Should().BeEmpty();
        _fake.GetContentCallCount.Should().Be(reads);
        (await File.ReadAllBytesAsync(TrackingPath)).Should().Equal(trackingBefore);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {what}.");
            }
            await Task.Delay(10);
        }
    }
}

/// <summary>
/// Test double for IWebResourceService that holds an in-memory map of resources.
/// </summary>
internal sealed class FakeWebResourceService : IWebResourceService
{
    private readonly Dictionary<string, ResourceState> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, string> _idToName = [];
    private int _currentParallel;
    private int _peak;
    private readonly Dictionary<string, DateTime> _nextWriteModifiedOn = new(StringComparer.OrdinalIgnoreCase);

    public int GetContentCallCount;
    public int UpdateContentCallCount;
    public int GetModifiedOnCallCount;
    public int ListCallCount;
    /// <summary>When it returns an exception for a resource name, the content read of that resource throws it.</summary>
    public Func<string, Exception?>? ContentReadFault;
    public Exception? GetFault;
    /// <summary>When it returns an exception for a resource name, the update throws it before anything is written.</summary>
    public string? RowVersion { get; set; } = "412";
    public string? LastExpectedVersion { get; private set; }
    public Func<string, Exception?>? UpdateFault;
    /// <summary>Runs after an update has been applied (another user's write, a local edit during the upload).</summary>
    public Action<string>? AfterUpdate;
    /// <summary>Runs when publish is called, before the cancellation token is checked.</summary>
    public Action? OnPublish;
    /// <summary>When set, content reads return the draft without its modified time (an unknown timestamp).</summary>
    public bool DraftWithoutModifiedOn;
    public int PeakConcurrency => _peak;
    public bool TrackConcurrency;
    // With TrackConcurrency, GetContentAsync waits until this many calls are in flight (0: no hold).
    public int HoldContentUntilInFlight;
    private readonly TaskCompletionSource _contentInFlight = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task ContentInFlightReached => _contentInFlight.Task;
    public void ReleaseHeldContent() => _contentInFlight.TrySetResult();
    public List<IReadOnlyList<Guid>> PublishCalls { get; } = new();

    public void AddText(string name, string content, int type = 3) => AddText(name, content, Guid.NewGuid(), type);

    /// <summary>Adds a text resource with a given id, as when the same resource exists in two environments.</summary>
    public void AddText(string name, string content, Guid id, int type = 3)
    {
        _byName[name] = new ResourceState
        {
            Id = id,
            Name = name,
            Type = type,
            Content = content,
            ModifiedOn = DateTime.UtcNow,
        };
        _idToName[id] = name;
    }

    public void AddBinary(string name, int type)
    {
        var id = Guid.NewGuid();
        _byName[name] = new ResourceState
        {
            Id = id,
            Name = name,
            Type = type,
            Content = null,
            ModifiedOn = DateTime.UtcNow,
        };
        _idToName[id] = name;
    }

    public void UpdateText(string name, string content)
    {
        _byName[name].Content = content;
        _byName[name].ModifiedOn = DateTime.UtcNow.AddSeconds(1);
    }

    public void Remove(string name)
    {
        if (_byName.Remove(name, out var state))
        {
            _idToName.Remove(state.Id);
        }
    }

    public void BumpModifiedOn(string name)
    {
        _byName[name].ModifiedOn = DateTime.UtcNow.AddMinutes(5);
    }

    /// <summary>Changes the content on the server side, as another user would, stamping the given time.</summary>
    public void EditOnServer(string name, string content, DateTime modifiedOn)
    {
        _byName[name].Content = content;
        _byName[name].ModifiedOn = modifiedOn;
    }

    public void SetNextWriteModifiedOn(string name, DateTime modifiedOn)
    {
        _nextWriteModifiedOn[name] = modifiedOn;
    }

    public Guid IdOf(string name) => _byName[name].Id;

    public string? GetContent(string name) => _byName.TryGetValue(name, out var s) ? s.Content : null;

    public Task<ListResult<WebResourceInfo>> ListAsync(Guid? solutionId = null, bool textOnly = false, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref ListCallCount);
        var items = _byName.Values
            .Select(s => new WebResourceInfo(s.Id, s.Name, null, s.Type, false, null, DateTime.UtcNow, null, s.ModifiedOn))
            .Where(i => !textOnly || i.IsTextType)
            .ToList();
        return Task.FromResult(new ListResult<WebResourceInfo>
        {
            Items = items,
            TotalCount = items.Count,
            FiltersApplied = [],
        });
    }

    public Task<WebResourceInfo?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (GetFault is not null) throw GetFault;
        if (!_idToName.TryGetValue(id, out var name)) return Task.FromResult<WebResourceInfo?>(null);
        var s = _byName[name];
        return Task.FromResult<WebResourceInfo?>(new WebResourceInfo(s.Id, s.Name, null, s.Type, false, null, DateTime.UtcNow, null, s.ModifiedOn));
    }

    public async Task<WebResourceContent?> GetContentAsync(Guid id, bool published = false, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref GetContentCallCount);
        if (TrackConcurrency)
        {
            var current = Interlocked.Increment(ref _currentParallel);
            int oldPeak;
            do { oldPeak = _peak; } while (current > oldPeak && Interlocked.CompareExchange(ref _peak, current, oldPeak) != oldPeak);
        }
        try
        {
            if (TrackConcurrency && HoldContentUntilInFlight > 0)
            {
                if (Volatile.Read(ref _currentParallel) >= HoldContentUntilInFlight) _contentInFlight.TrySetResult();
                await _contentInFlight.Task.WaitAsync(cancellationToken);
            }
            if (!_idToName.TryGetValue(id, out var name)) return null;
            if (ContentReadFault?.Invoke(name) is { } fault) throw fault;
            var s = _byName[name];
            return new WebResourceContent(s.Id, s.Name, s.Type, s.Content, DraftWithoutModifiedOn ? null : s.ModifiedOn);
        }
        finally
        {
            if (TrackConcurrency) Interlocked.Decrement(ref _currentParallel);
        }
    }

    public Task<WebResourceVersion?> GetModifiedOnAsync(Guid id, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref GetModifiedOnCallCount);
        if (!_idToName.TryGetValue(id, out var name)) return Task.FromResult<WebResourceVersion?>(null);
        return Task.FromResult<WebResourceVersion?>(new WebResourceVersion(_byName[name].ModifiedOn, RowVersion));
    }

    public Task<WebResourceInfo?> GetByNameAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = _byName.TryGetValue(name, out var s)
            ? new WebResourceInfo(s.Id, s.Name, null, s.Type, false, null, DateTime.UtcNow, null, s.ModifiedOn)
            : null;
        return Task.FromResult(info);
    }

    public Task<CreateWebResourceResult> CreateAsync(CreateWebResourceRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AddText(request.Name, System.Text.Encoding.UTF8.GetString(request.Content), request.WebResourceType);
        return Task.FromResult(new CreateWebResourceResult(IdOf(request.Name), []));
    }

    public Task UpdateContentAsync(Guid id, byte[] content, CancellationToken cancellationToken = default, string? expectedRowVersion = null) =>
        UpdateContentAsync(id, System.Text.Encoding.UTF8.GetString(content), cancellationToken, expectedRowVersion);

    public Task UpdateContentAsync(Guid id, string content, CancellationToken cancellationToken = default, string? expectedRowVersion = null)
    {
        LastExpectedVersion = expectedRowVersion;
        Interlocked.Increment(ref UpdateContentCallCount);
        if (!_idToName.TryGetValue(id, out var name)) throw new KeyNotFoundException(id.ToString());
        if (UpdateFault?.Invoke(name) is { } fault) throw fault;
        var s = _byName[name];
        s.Content = content;
        s.ModifiedOn = _nextWriteModifiedOn.TryGetValue(name, out var stamp) ? stamp : DateTime.UtcNow;
        AfterUpdate?.Invoke(name);
        return Task.CompletedTask;
    }

    public Task<int> PublishAsync(IReadOnlyList<Guid> ids, CancellationToken cancellationToken = default)
    {
        PublishCalls.Add(ids.ToList());
        OnPublish?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        // As Dataverse does: publishing changes the modified time of the draft too.
        foreach (var id in ids) _byName[_idToName[id]].ModifiedOn = _byName[_idToName[id]].ModifiedOn.AddSeconds(35);
        return Task.FromResult(ids.Count);
    }

    public Task PublishAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    private sealed class ResourceState
    {
        public Guid Id { get; set; }
        public required string Name { get; set; }
        public int Type { get; set; }
        public string? Content { get; set; }
        public DateTime ModifiedOn { get; set; }
    }
}

internal sealed class RecordingOperationProgress : IOperationProgress
{
    public List<string> StatusMessages { get; } = new();
    public List<string> CompleteMessages { get; } = new();
    public List<(int Current, int Total, string? Message)> ProgressCalls { get; } = new();
    private readonly object _lock = new();

    public void ReportStatus(string message)
    {
        lock (_lock) { StatusMessages.Add(message); }
    }

    public void ReportProgress(int current, int total, string? message = null)
    {
        lock (_lock) { ProgressCalls.Add((current, total, message)); }
    }

    public void ReportProgress(double fraction, string? message = null) { }
    public void ReportComplete(string message)
    {
        lock (_lock) { CompleteMessages.Add(message); }
    }

    public void ReportError(string message) { }
}
