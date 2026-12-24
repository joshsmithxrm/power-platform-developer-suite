using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.WebResources;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.WebResources;
using PPDS.Cli.Tests.Services.WebResources;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.WebResources;

/// <summary>
/// Issue 2020: after a folder pulled from environment A is pushed to environment B with
/// <c>--allow-other-environment</c>, the tracking file must not make a later push or pull, to
/// either environment, skip a change or miss a conflict. A push to another environment leaves the
/// tracking file unchanged, so it keeps describing A.
/// <para>
/// Each environment is an in-memory web-resource fake holding the same resource ids (as after a
/// solution import), behind the real sync service. Pushes run through the command's execute path
/// with a stand-in connection, so no sign-in can start; pulls run through the sync service.
/// </para>
/// </summary>
[Collection(nameof(ConsoleCaptureCollection))]
[Trait("Category", "Unit")]
public sealed class PushOtherEnvironmentTrackingTests : IDisposable
{
    private const string EnvA = "https://org-a.crm.dynamics.com";
    private const string EnvB = "https://org-b.crm.dynamics.com";
    private const string ResA = "new_/a.js";
    private const string ResB = "new_/b.js";
    private const string ResC = "new_/c.js";

    private static readonly DateTime PulledFromAAt = new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime BModifiedAt = new(2030, 2, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly string _folder;
    private readonly FakeWebResourceService _a = new();
    private readonly FakeWebResourceService _b = new();
    private readonly WebResourceSyncService _syncA;
    private readonly WebResourceSyncService _syncB;

    public PushOtherEnvironmentTrackingTests()
    {
        _folder = Path.Combine(Path.GetTempPath(), "ppds-push-other-env-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        _syncA = new WebResourceSyncService(_a, NullLogger<WebResourceSyncService>.Instance);
        _syncB = new WebResourceSyncService(_b, NullLogger<WebResourceSyncService>.Instance);

        foreach (var name in new[] { ResA, ResB, ResC })
        {
            var id = Guid.NewGuid();
            _a.AddText(name, "v1", id);
            _a.EditOnServer(name, "v1", PulledFromAAt);
            _b.AddText(name, "v1", id);
            _b.EditOnServer(name, "v1", BModifiedAt);
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch { /* best effort */ }
    }

    // ─── The push to B itself ───────────────────────────────────────────────────

    [Fact]
    public async Task PushToOtherEnvironment_WritesToB_AndLeavesTheTrackingFileUnchanged()
    {
        await PullFromAAsync();
        await EditLocalAsync(ResA, "a-2");
        await EditLocalAsync(ResB, "b-2");
        var before = await File.ReadAllBytesAsync(TrackingPath);

        var run = await PushAsync(EnvB, overwriteConflicts: true, allowOtherEnvironment: true);

        run.Exit.Should().Be(ExitCodes.Success, run.Output);
        _b.GetContent(ResA).Should().Be("a-2");
        _b.GetContent(ResB).Should().Be("b-2");
        _a.UpdateContentCallCount.Should().Be(0);
        (await File.ReadAllBytesAsync(TrackingPath)).Should().Equal(before);
        // No modifiedOn read is sent to B after the upload: nothing is recorded from it.
        _b.GetModifiedOnCallCount.Should().Be(0);

        var tracking = await WebResourceTrackingFile.ReadAsync(_folder);
        tracking!.EnvironmentUrl.Should().Be(EnvA);
        tracking.Resources[ResA].ModifiedOn.Should().Be(PulledFromAAt);
    }

    [Fact]
    public async Task PushToOtherEnvironment_TextMode_SaysOnStderrThatTheTrackingFileWasLeftUnchanged()
    {
        await PullFromAAsync();
        await EditLocalAsync(ResA, "a-2");

        var run = await PushAsync(EnvB, overwriteConflicts: true, allowOtherEnvironment: true);

        run.Exit.Should().Be(ExitCodes.Success, run.Output);
        run.Stderr.Should().Contain(PushCommand.OtherEnvironmentNotRecordedMessage);
        run.Stdout.Should().NotContain(PushCommand.OtherEnvironmentNotRecordedMessage);
    }

    [Fact]
    public async Task PushToOtherEnvironment_JsonMode_SetsOtherEnvironment_AndStdoutIsOnlyTheJson()
    {
        await PullFromAAsync();
        await EditLocalAsync(ResA, "a-2");

        var run = await PushAsync(EnvB, overwriteConflicts: true, allowOtherEnvironment: true, json: true);

        run.Exit.Should().Be(ExitCodes.Success, run.Output);
        run.Output.Should().NotContain(PushCommand.OtherEnvironmentNotRecordedMessage);
        using var doc = System.Text.Json.JsonDocument.Parse(run.Stdout);
        doc.RootElement.GetProperty("data").GetProperty("otherEnvironment").GetBoolean().Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PushToRecordedEnvironment_SaysNothingAboutAnotherEnvironment(bool json)
    {
        await PullFromAAsync();
        await EditLocalAsync(ResA, "a-2");

        var run = await PushAsync(EnvA, overwriteConflicts: false, allowOtherEnvironment: true, json: json);

        run.Exit.Should().Be(ExitCodes.Success, run.Output);
        run.Output.Should().NotContain(PushCommand.OtherEnvironmentNotRecordedMessage);
        if (json)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(run.Stdout);
            doc.RootElement.GetProperty("data").GetProperty("otherEnvironment").GetBoolean().Should().BeFalse();
        }
    }

    // ─── (1) edit, then push to A ───────────────────────────────────────────────

    [Fact]
    public async Task Then_EditAndPushToA_PushesEveryFileThatDiffersFromA_WithoutConflicts()
    {
        await PullFromAPushToBAsync();
        await EditLocalAsync(ResA, "a-3");
        await EditLocalAsync(ResC, "c-2");

        var run = await PushAsync(EnvA, overwriteConflicts: false, allowOtherEnvironment: false);

        run.Exit.Should().Be(ExitCodes.Success, run.Output);
        run.Output.Should().NotContain("Conflicts detected");
        // b.js was not edited after the push to B, but A never received it.
        _a.GetContent(ResA).Should().Be("a-3");
        _a.GetContent(ResB).Should().Be("b-2");
        _a.GetContent(ResC).Should().Be("c-2");
        _a.UpdateContentCallCount.Should().Be(3);

        // A push to the recorded environment is recorded: nothing is left to send.
        var again = await PushAsync(EnvA, overwriteConflicts: false, allowOtherEnvironment: false);
        again.Exit.Should().Be(ExitCodes.Success, again.Output);
        _a.UpdateContentCallCount.Should().Be(3);
    }

    // ─── (2) edit, then push to B ───────────────────────────────────────────────

    [Fact]
    public async Task Then_EditAndPushToB_ReportsBAsConflicts_AndWithOverwriteSendsEveryDifferingFile()
    {
        await PullFromAPushToBAsync();
        await EditLocalAsync(ResA, "a-3");
        var before = await File.ReadAllBytesAsync(TrackingPath);

        // The file holds no baseline for B, so B is compared with A's times: every changed file is
        // reported, none is missed, and nothing is written.
        var blocked = await PushAsync(EnvB, overwriteConflicts: false, allowOtherEnvironment: true);
        blocked.Exit.Should().Be(ExitCodes.PreconditionFailed, blocked.Output);
        blocked.Output.Should().Contain(ResA).And.Contain(ResB);
        _b.UpdateContentCallCount.Should().Be(2);

        var run = await PushAsync(EnvB, overwriteConflicts: true, allowOtherEnvironment: true);

        run.Exit.Should().Be(ExitCodes.Success, run.Output);
        _b.GetContent(ResA).Should().Be("a-3");
        _b.GetContent(ResB).Should().Be("b-2");
        _b.GetContent(ResC).Should().Be("v1");
        (await File.ReadAllBytesAsync(TrackingPath)).Should().Equal(before);
    }

    // ─── What the push says ─────────────────────────────────────────────────────

    /// <summary>#2091: B's times are compared with A's, so the message must not claim a change or suggest a pull.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConflictsInOtherEnvironment_SayWhatIsCompared_AndSuggestNoPull(bool json)
    {
        await PullFromAPushToBAsync();

        var run = await PushAsync(EnvB, overwriteConflicts: false, allowOtherEnvironment: true, json: json);

        run.Exit.Should().Be(ExitCodes.PreconditionFailed, run.Output);
        run.Output.Should()
            .Contain("2 resource(s) have another modified time in the connected environment than the one recorded for the environment this folder was pulled from")
            .And.Contain("does not mean that someone changed the resource")
            .And.Contain("including any change someone made there")
            .And.NotContain("since last pull")
            .And.NotContain("webresources pull");
    }

    /// <summary>A change that Dataverse itself reports during the upload is a real one, also in another environment.</summary>
    [Fact]
    public void ChangeDuringThePush_IsReportedAsAChange()
    {
        var (summary, guidance) = PushCommand.DescribeConflicts(
            [new ConflictResource(ResA, PulledFromAAt, null, ChangedDuringUpload: true)], otherEnvironment: true);

        summary.Should().Be("1 resource(s) were changed in the connected environment during this push.");
        guidance.Should().NotContain("does not mean that someone changed");
    }

    /// <summary>#2093: the original environment's id does not exist in B.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdNotInOtherEnvironment_SaysSo_AndSendsTheOthers(bool faultOnWrite)
    {
        await PullFromAAsync();
        await EditLocalAsync(ResA, "a-2");
        await EditLocalAsync(ResB, "b-2");
        _b.UpdateFault = name => name != ResA ? null
            : faultOnWrite
                ? new System.ServiceModel.FaultException<Microsoft.Xrm.Sdk.OrganizationServiceFault>(
                    new Microsoft.Xrm.Sdk.OrganizationServiceFault { ErrorCode = PPDS.Cli.Services.MissingRecord.ErrorCode })
                : new PpdsException(ErrorCodes.WebResource.NotFound, "Web resource not found.");

        var run = await PushAsync(EnvB, overwriteConflicts: true, allowOtherEnvironment: true);

        run.Exit.Should().Be(ExitCodes.PartialSuccess, run.Output);
        run.Stderr.Should().Contain($"{ResA}: Not uploaded: the id recorded at the pull from the original environment was not found in the connected one.")
            .And.Contain("only for resources that have the same id in both");
        _b.GetContent(ResB).Should().Be("b-2");
    }

    [Fact]
    public async Task IdNotInOtherEnvironment_WithConflictCheck_SaysSoToo()
    {
        await PullFromAAsync();
        await EditLocalAsync(ResA, "a-2");
        _b.Remove(ResA);

        var run = await PushAsync(EnvB, overwriteConflicts: false, allowOtherEnvironment: true);

        run.Exit.Should().Be(ExitCodes.PreconditionFailed, run.Output);
        run.Stderr.Should().Contain("the id recorded at the pull from the original environment was not found in the connected one");
    }

    /// <summary>#2057: one summary, no step about 0 resources, and no claim of a check that did not run. All of it on stderr.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PushText_ReportsOnlyWhatHappened(bool overwriteConflicts)
    {
        await PullFromAAsync();
        await EditLocalAsync(ResA, "a-2");

        var run = await PushAsync(EnvA, overwriteConflicts, allowOtherEnvironment: false);

        run.Exit.Should().Be(ExitCodes.Success, run.Output);
        run.Stderr.Split('\n').Count(l => l.StartsWith("Pushed ", StringComparison.Ordinal)).Should().Be(1, run.Stderr);
        run.Stderr.Should().Contain("Uploading 1 resource(s)...");
        if (overwriteConflicts)
            run.Stderr.Should().Contain("Skipping the server conflict check for 1 resource(s)").And.NotContain("Checking");
        else
            run.Stderr.Should().Contain("Checking 1 resource(s) for server conflicts...").And.NotContain("Skipping");
        run.Stdout.Should().BeEmpty();

        // Nothing is left to push.
        var again = await PushAsync(EnvA, overwriteConflicts, allowOtherEnvironment: false);
        again.Stderr.Should().Contain("Pushed 0 web resource(s) (3 skipped, 0 errors)")
            .And.NotContain("Checking").And.NotContain("Skipping").And.NotContain("Uploading");
    }

    /// <summary>Nothing follows the uploads there, so the progress line must be ended before the summary.</summary>
    [Fact]
    public async Task PushTextToOtherEnvironment_StartsTheSummaryOnItsOwnLine_AndSaysWhatTheNextPushReports()
    {
        await PullFromAAsync();
        await EditLocalAsync(ResA, "a-2");
        await EditLocalAsync(ResB, "b-2");

        var run = await PushAsync(EnvB, overwriteConflicts: true, allowOtherEnvironment: true);

        run.Exit.Should().Be(ExitCodes.Success, run.Output);
        run.Stderr.Split('\n').Where(l => l.Contains("Pushed ", StringComparison.Ordinal))
            .Should().ContainSingle().Which.Should().StartWith("Pushed 2 web resource(s)");
        run.Stderr.Should().Contain(PushCommand.OtherEnvironmentNextPushMessage);
    }

    [Fact]
    public async Task ConflictDuringThePushToOtherEnvironment_StartsItsListOnItsOwnLine()
    {
        await PullFromAAsync();
        await EditLocalAsync(ResA, "a-2");
        await EditLocalAsync(ResB, "b-2");
        _b.UpdateFault = name => name == ResA ? new PpdsException(ErrorCodes.WebResource.Conflict, "Concurrent edit") : null;

        var run = await PushAsync(EnvB, overwriteConflicts: true, allowOtherEnvironment: true);

        run.Exit.Should().Be(ExitCodes.PreconditionFailed, run.Output);
        run.Stderr.Split('\n').Select(l => l.TrimEnd('\r')).Should().Contain($"Pushed {ResB}");
    }

    [Fact]
    public async Task PushTextToOtherEnvironment_WithNothingSent_DoesNotSpeakOfSentFiles()
    {
        await PullFromAAsync();

        var run = await PushAsync(EnvB, overwriteConflicts: true, allowOtherEnvironment: true);

        run.Stderr.Should().Contain("Pushed 0 web resource(s)")
            .And.Contain(PushCommand.OtherEnvironmentNotRecordedMessage)
            .And.NotContain(PushCommand.OtherEnvironmentNextPushMessage);
    }

    [Fact]
    public async Task DryRunText_HasOneSummary()
    {
        await PullFromAAsync();
        await EditLocalAsync(ResA, "a-2");

        var run = await PushAsync(EnvA, overwriteConflicts: false, allowOtherEnvironment: false, dryRun: true);

        run.Stderr.Split('\n').Count(l => l.StartsWith("Dry run:", StringComparison.Ordinal)).Should().Be(1, run.Stderr);
    }

    // ─── (3) someone changes the resource in A, then push to A ──────────────────

    [Fact]
    public async Task Then_SomeoneChangesA_PushToA_ReportsTheConflict_AndWritesNothing()
    {
        await PullFromAPushToBAsync();
        _a.EditOnServer(ResB, "b-from-someone-in-A", PulledFromAAt.AddHours(1));
        await EditLocalAsync(ResA, "a-3");

        var run = await PushAsync(EnvA, overwriteConflicts: false, allowOtherEnvironment: false, json: true);

        run.Exit.Should().Be(ExitCodes.PreconditionFailed, run.Output);
        // Exactly the resource A changed: a.js changed only locally and is not a conflict.
        ConflictNames(run.Stdout).Should().BeEquivalentTo([ResB]);
        _a.UpdateContentCallCount.Should().Be(0);
        _a.GetContent(ResB).Should().Be("b-from-someone-in-A");
    }

    // ─── (4) someone changes the resource in B, then push to B ──────────────────

    /// <summary>
    /// Pins the chosen design rather than a defect of the earlier code: before #2020 this push sent
    /// nothing at all (b.js matched the hash recorded from B) and B kept the change, which was also
    /// safe. Now the file holds A's baseline only, so the change in B is reported as a conflict.
    /// </summary>
    [Fact]
    public async Task Then_SomeoneChangesB_PushToB_ReportsItAsAConflictAgainstTheBaselineOfA()
    {
        await PullFromAPushToBAsync();
        _b.EditOnServer(ResB, "b-from-someone-in-B", BModifiedAt.AddDays(1));
        var updatesBefore = _b.UpdateContentCallCount;

        var run = await PushAsync(EnvB, overwriteConflicts: false, allowOtherEnvironment: true, json: true);

        run.Exit.Should().Be(ExitCodes.PreconditionFailed, run.Output);
        ConflictNames(run.Stdout).Should().Contain(ResB);
        _b.UpdateContentCallCount.Should().Be(updatesBefore);
        _b.GetContent(ResB).Should().Be("b-from-someone-in-B");
    }

    // ─── (5) pull from A ────────────────────────────────────────────────────────

    [Fact]
    public async Task Then_PullFromA_KeepsTheEditsNotInA_AndThenPushToASendsThem()
    {
        await PullFromAPushToBAsync();

        var pull = await _syncA.PullAsync(PullOptionsFor(EnvA), null);

        // a.js and b.js differ from what A has; the pull must not overwrite them as if they were
        // already in A.
        pull.Skipped.Should().Contain(s => s.Name == ResA && s.Reason == "locally modified");
        pull.Skipped.Should().Contain(s => s.Name == ResB && s.Reason == "locally modified");
        (await File.ReadAllTextAsync(LocalPath(ResA))).Should().Be("a-2");
        (await File.ReadAllTextAsync(LocalPath(ResB))).Should().Be("b-2");

        var run = await PushAsync(EnvA, overwriteConflicts: false, allowOtherEnvironment: false);
        run.Exit.Should().Be(ExitCodes.Success, run.Output);
        _a.GetContent(ResA).Should().Be("a-2");
        _a.GetContent(ResB).Should().Be("b-2");
    }

    // ─── The options used above, through the real root parser ───────────────────

    [Theory]
    [InlineData("--allow-other-environment")]
    [InlineData("--overwrite-conflicts", "--allow-other-environment")]
    [InlineData()]
    public void RealRootParser_BindsThePushOptionsTheSequencesUse(params string[] options)
    {
        var root = PPDS.Cli.Program.CreateRootCommand(includeInternal: true);

        var parsed = root.Parse(new[] { "webresources", "push", _folder }.Concat(options).ToArray());

        parsed.Errors.Should().BeEmpty();
        parsed.CommandResult.Command.Name.Should().Be("push");
        parsed.GetValue(PushOption(parsed, "--allow-other-environment")).Should().Be(options.Contains("--allow-other-environment"));
        parsed.GetValue(PushOption(parsed, "--overwrite-conflicts")).Should().Be(options.Contains("--overwrite-conflicts"));
    }

    private static System.CommandLine.Option<bool> PushOption(System.CommandLine.ParseResult parsed, string name) =>
        parsed.CommandResult.Command.Options.OfType<System.CommandLine.Option<bool>>().Single(o => o.Name == name);

    // ─── Helpers ────────────────────────────────────────────────────────────────

    private string TrackingPath => Path.Combine(_folder, WebResourceTrackingFile.TrackingFileRelativePath);

    private string LocalPath(string name) => Path.Combine(_folder, name.Replace('/', Path.DirectorySeparatorChar));

    private PullOptions PullOptionsFor(string env) =>
        new(_folder, env, null, null, null, null, StripPrefix: false, Force: false);

    private async Task PullFromAAsync()
    {
        var pull = await _syncA.PullAsync(PullOptionsFor(EnvA), null);
        pull.Pulled.Should().HaveCount(3);
    }

    /// <summary>Pull from A, edit a.js and b.js, push them to B with both options.</summary>
    private async Task PullFromAPushToBAsync()
    {
        await PullFromAAsync();
        await EditLocalAsync(ResA, "a-2");
        await EditLocalAsync(ResB, "b-2");
        var run = await PushAsync(EnvB, overwriteConflicts: true, allowOtherEnvironment: true);
        run.Exit.Should().Be(ExitCodes.Success, run.Output);
        _b.UpdateContentCallCount.Should().Be(2);
    }

    private Task EditLocalAsync(string name, string content) => File.WriteAllTextAsync(LocalPath(name), content);

    private static IEnumerable<string> ConflictNames(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("data").GetProperty("conflicts").EnumerateArray()
            .Select(c => c.GetProperty("name").GetString()!)
            .ToList();
    }

    private sealed record Run(int Exit, string Stdout, string Stderr)
    {
        public string Output => Stdout + Stderr;
    }

    private async Task<Run> PushAsync(string connectedTo, bool overwriteConflicts, bool allowOtherEnvironment, bool json = false, bool dryRun = false)
    {
        var sync = connectedTo == EnvA ? _syncA : _syncB;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var oldOut = Console.Out;
        var oldErr = Console.Error;
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            var exit = await PushCommand.ExecuteAsync(
                _folder, profile: null, environment: null,
                overwriteConflicts, allowOtherEnvironment, dryRun, publish: false,
                new GlobalOptionValues { OutputFormat = json ? OutputFormat.Json : OutputFormat.Text },
                CancellationToken.None,
                connect: _ =>
                {
                    var services = new ServiceCollection().AddEnvironmentConfirmation()
                        .AddSingleton<IWebResourceSyncService>(sync)
                        .AddSingleton(new ResolvedConnectionInfo
                        {
                            Profile = new AuthProfile { Name = "test" },
                            EnvironmentUrl = connectedTo,
                        });
                    return Task.FromResult(services.BuildServiceProvider());
                });
            return new Run(exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
        }
    }
}
