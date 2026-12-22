using System.Text.Json;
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
/// The recovery wording of a blocked <c>webresources push</c>. A conflict whose server state is unknown (the
/// resource was not found, or an unconfirmed earlier upload whose draft is absent or has no modified time) is not
/// resolved by --overwrite-conflicts, so the guidance must not recommend it, nor another pull into the same folder,
/// nor claim the resource changed. For a genuine change it names the way that keeps both changes, and overwriting. Runs through the command's execute
/// path with the real sync service over an in-memory fake and a stand-in connection, so no sign-in can start.
/// </summary>
[Collection(nameof(ConsoleCaptureCollection))]
[Trait("Category", "Unit")]
public sealed class PushCommandConflictGuidanceTests : IDisposable
{
    private const string PulledFrom = "https://org-a.crm.dynamics.com";
    private const string Other = "https://org-b.crm.dynamics.com";
    private const string ResA = "new_/a.js";
    private const string ResB = "new_/b.js";

    private const string OverwriteRecommendation = "use --overwrite-conflicts to push anyway";
    private const string ChangedClaim = "have changed on the server";
    private const string UnknownClaim = "unknown state on the server";

    private readonly string _folder;
    private readonly FakeWebResourceService _fake = new();
    private readonly WebResourceSyncService _sync;

    public PushCommandConflictGuidanceTests()
    {
        _folder = Path.Combine(Path.GetTempPath(), "ppds-push-guidance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        _sync = new WebResourceSyncService(_fake, NullLogger<WebResourceSyncService>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch { /* best effort */ }
    }

    // ─── Genuine change: merge in a second folder, or overwrite ────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GenuineChange_RecommendsASecondFolderOrOverwrite_AndOverwriteThenPushes(bool json)
    {
        await PullAsync();
        await EditLocalAsync(ResA, "a-local");
        _fake.BumpModifiedOn(ResA);

        var blocked = await RunAsync(PulledFrom, overwriteConflicts: false, json: json);

        blocked.Exit.Should().Be(ExitCodes.PreconditionFailed, blocked.Text);
        blocked.Text.Should().Contain($"1 resource(s) {ChangedClaim} since last pull")
            .And.Contain(OverwriteRecommendation)
            .And.Contain("pull into a second, new folder")
            .And.NotContain($"ppds webresources pull {_folder}")
            .And.NotContain(UnknownClaim)
            .And.NotContain("--allow-other-environment");
        _fake.UpdateContentCallCount.Should().Be(0);

        // The recommendation holds: the same push with --overwrite-conflicts goes through.
        var overwritten = await RunAsync(PulledFrom, overwriteConflicts: true, json: json);

        overwritten.Exit.Should().Be(ExitCodes.Success, overwritten.Text);
        _fake.GetContent(ResA).Should().Be("a-local");
    }

    // #2473: the message used to advise a pull into the same folder, which keeps the edited file and changes nothing.
    [Fact]
    public async Task GenuineChange_MergedInASecondFolder_IsPushed_WhileAPullIntoTheSameFolderStaysRefused()
    {
        await PullAsync();
        await EditLocalAsync(ResA, "a-local");
        _fake.EditOnServer(ResA, "a-server", DateTime.UtcNow.AddHours(1));
        var second = Path.Combine(_folder, "second");

        (await PullIntoAsync(_folder)).Skipped.Should().ContainSingle(s => s.Name == ResA);
        (await RunAsync(PulledFrom, overwriteConflicts: false)).Exit.Should().Be(ExitCodes.PreconditionFailed);

        await PullIntoAsync(second);
        var file = Path.Combine(second, ResA.Replace('/', Path.DirectorySeparatorChar));
        await File.WriteAllTextAsync(file, await File.ReadAllTextAsync(file) + " and a-local");
        var merged = await RunAsync(PulledFrom, overwriteConflicts: false, folder: second);

        merged.Exit.Should().Be(ExitCodes.Success, merged.Text);
        _fake.GetContent(ResA).Should().Be("a-server and a-local");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentEditReportsBothOutcomes(bool json)
    {
        await PullAsync();
        await EditLocalAsync(ResA, "a-local");
        await EditLocalAsync(ResB, "b-local");
        _fake.UpdateFault = name => name == ResB ? new PpdsException(ErrorCodes.WebResource.Conflict, "Concurrent edit") : null;

        var run = await RunAsync(PulledFrom, overwriteConflicts: false, json: json);
        Assert.Equal(ExitCodes.PreconditionFailed, run.Exit);
        if (json)
        {
            using var document = JsonDocument.Parse(run.Stdout);
            var data = document.RootElement.GetProperty("data");
            Assert.Equal(ResA, Assert.Single(data.GetProperty("pushed").EnumerateArray()).GetProperty("name").GetString());
            var conflict = Assert.Single(data.GetProperty("conflicts").EnumerateArray());
            Assert.Equal(ResB, conflict.GetProperty("name").GetString());
            Assert.True(conflict.GetProperty("changedDuringUpload").GetBoolean());
        }
        else
        {
            Assert.Contains($"Pushed {ResA}", run.Stderr);
            Assert.Contains(ResB, run.Stderr);
            Assert.Contains("changed on the server during the push", run.Stderr);
            Assert.DoesNotContain("server:  unknown", run.Stderr);
            Assert.Contains(ChangedClaim, run.Stderr);
        }
    }

    // ─── Unknown server state ───────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResourceNotFound_DoesNotClaimChangedOrRecommendOverwriteOrPullIntoTheSameFolder(bool json)
    {
        await PullAsync();
        await EditLocalAsync(ResA, "a-local");
        _fake.Remove(ResA);

        var run = await RunAsync(PulledFrom, overwriteConflicts: false, json: json);

        run.Exit.Should().Be(ExitCodes.PreconditionFailed, run.Text);
        AssertUnknownGuidance(run.Text);
        if (json) Assert.DoesNotContain("changedDuringUpload", run.Stdout);
        run.Text.Should().Contain("push this folder there deliberately with --allow-other-environment");
        if (!json)
        {
            run.Stderr.Should().Contain("server:  unknown");
        }
        (await File.ReadAllTextAsync(LocalPath(ResA))).Should().Be("a-local");
    }

    /// <summary>
    /// An unconfirmed earlier upload whose draft is absent stays a conflict with --overwrite-conflicts, also in a
    /// dry run, and the draft is still read to find that out.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PendingUploadWithAbsentDraft_WithOverwriteConflicts_GivesUnknownGuidance(bool dryRun, bool json)
    {
        await PullAsync();
        await EditLocalAsync(ResA, "a-local");
        await MarkPendingAsync(ResA);
        _fake.Remove(ResA);
        var draftReadsBefore = _fake.GetContentCallCount;

        var run = await RunAsync(PulledFrom, overwriteConflicts: true, dryRun: dryRun, json: json);

        run.Exit.Should().Be(ExitCodes.PreconditionFailed, run.Text);
        AssertUnknownGuidance(run.Text);
        _fake.GetContentCallCount.Should().BeGreaterThan(draftReadsBefore);
        _fake.UpdateContentCallCount.Should().Be(0);
        (await File.ReadAllTextAsync(LocalPath(ResA))).Should().Be("a-local");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingUploadWithDraftWithoutModifiedTime_WithOverwriteConflicts_GivesUnknownGuidance(bool json)
    {
        await PullAsync();
        await EditLocalAsync(ResA, "a-local");
        await MarkPendingAsync(ResA);
        _fake.EditOnServer(ResA, "someone-else", DateTime.UtcNow.AddMinutes(10));
        _fake.DraftWithoutModifiedOn = true;

        var run = await RunAsync(PulledFrom, overwriteConflicts: true, json: json);

        run.Exit.Should().Be(ExitCodes.PreconditionFailed, run.Text);
        AssertUnknownGuidance(run.Text);
        _fake.UpdateContentCallCount.Should().Be(0);
        _fake.GetContent(ResA).Should().Be("someone-else");
    }

    /// <summary>One genuine change and one unknown: overwriting is not recommended, since it does not clear the unknown one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedAndUnknownTogether_CountsEach_AndDoesNotRecommendOverwrite(bool json)
    {
        await PullAsync();
        await EditLocalAsync(ResA, "a-local");
        await EditLocalAsync(ResB, "b-local");
        _fake.BumpModifiedOn(ResA);
        _fake.Remove(ResB);

        var run = await RunAsync(PulledFrom, overwriteConflicts: false, json: json);

        run.Exit.Should().Be(ExitCodes.PreconditionFailed, run.Text);
        run.Text.Should().Contain($"1 resource(s) {ChangedClaim} since last pull")
            .And.Contain($"1 resource(s) have an {UnknownClaim}")
            .And.NotContain(OverwriteRecommendation)
            .And.NotContain($"ppds webresources pull {_folder}")
            .And.Contain("pull into a separate, new folder");
        _fake.UpdateContentCallCount.Should().Be(0);
    }

    [Fact]
    public async Task UnknownOnAPushToAnotherEnvironment_SaysSoInsteadOfSuggestingAnotherCrossEnvironmentPush()
    {
        await PullAsync();
        await EditLocalAsync(ResA, "a-local");
        _fake.Remove(ResA);

        var run = await RunAsync(Other, overwriteConflicts: false, allowOtherEnvironment: true);

        run.Exit.Should().Be(ExitCodes.PreconditionFailed, run.Text);
        AssertUnknownGuidance(run.Text);
        run.Text.Should().Contain("This push went to an environment other than the one this folder was pulled from")
            .And.NotContain("push this folder there deliberately");
    }

    // ─── Helpers ────────────────────────────────────────────────────────────────

    private void AssertUnknownGuidance(string text)
    {
        text.Should().Contain(UnknownClaim)
            .And.Contain("--overwrite-conflicts cannot push a resource whose server state is unknown")
            .And.Contain("Keep your local changes")
            .And.Contain("pull into a separate, new folder")
            .And.NotContain(ChangedClaim)
            .And.NotContain(OverwriteRecommendation)
            .And.NotContain($"ppds webresources pull {_folder}");
    }

    private string LocalPath(string name) => Path.Combine(_folder, name.Replace('/', Path.DirectorySeparatorChar));

    private async Task PullAsync()
    {
        _fake.AddText(ResA, "v1");
        _fake.AddText(ResB, "v1");
        (await PullIntoAsync(_folder)).Pulled.Should().HaveCount(2);
    }

    private Task<PullResult> PullIntoAsync(string folder) => _sync.PullAsync(
        new PullOptions(folder, PulledFrom, null, null, null, null, StripPrefix: false, Force: false), null);

    private Task EditLocalAsync(string name, string content) => File.WriteAllTextAsync(LocalPath(name), content);

    /// <summary>Records an unconfirmed earlier upload of text that matches neither the local file nor the server.</summary>
    private async Task MarkPendingAsync(string name)
    {
        var tracking = (await WebResourceTrackingFile.ReadAsync(_folder))!;
        var resources = new Dictionary<string, TrackedResource>(tracking.Resources, StringComparer.OrdinalIgnoreCase)
        {
            [name] = tracking.Resources[name] with
            {
                Pending = new PendingWrite(
                    WebResourceTrackingFile.ComputeHash("earlier-upload"u8.ToArray()),
                    WebResourceTrackingFile.ComputeHash("earlier-upload"u8.ToArray())),
            },
        };
        await WebResourceTrackingFile.WriteAsync(_folder, tracking with { Resources = resources });
    }

    /// <summary>Stdout and stderr; in JSON mode the string values of the document, so escaping does not matter.</summary>
    private sealed record Run(int Exit, string Stdout, string Stderr, bool Json)
    {
        public string Text => Json ? string.Join("\n", StringsIn(Stdout)) + "\n" + Stderr : Stdout + Stderr;

        private static IEnumerable<string> StringsIn(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return Collect(doc.RootElement).ToList();
        }

        private static IEnumerable<string> Collect(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.String => new[] { element.GetString()! },
            JsonValueKind.Object => element.EnumerateObject().SelectMany(p => Collect(p.Value)),
            JsonValueKind.Array => element.EnumerateArray().SelectMany(Collect),
            _ => Enumerable.Empty<string>(),
        };
    }

    private async Task<Run> RunAsync(
        string connectedTo, bool overwriteConflicts, bool allowOtherEnvironment = false, bool dryRun = false, bool json = false, string? folder = null)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var oldOut = Console.Out;
        var oldErr = Console.Error;
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            var exit = await PushCommand.ExecuteAsync(
                folder ?? _folder, profile: null, environment: null,
                overwriteConflicts, allowOtherEnvironment, dryRun, publish: false,
                new GlobalOptionValues { OutputFormat = json ? OutputFormat.Json : OutputFormat.Text },
                CancellationToken.None,
                connect: _ =>
                {
                    var services = new ServiceCollection().AddEnvironmentConfirmation()
                        .AddSingleton<IWebResourceSyncService>(_sync)
                        .AddSingleton(new ResolvedConnectionInfo
                        {
                            Profile = new AuthProfile { Name = "test" },
                            EnvironmentUrl = connectedTo,
                        });
                    return Task.FromResult(services.BuildServiceProvider());
                });
            return new Run(exit, stdout.ToString(), stderr.ToString(), json);
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
        }
    }
}
