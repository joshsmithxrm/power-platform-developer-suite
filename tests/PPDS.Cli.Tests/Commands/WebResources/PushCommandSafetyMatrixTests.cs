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
/// Issue 1716: <c>webresources push</c> through the command's own execute path, with the real
/// sync service over an in-memory web-resource fake and a stand-in connection, so no sign-in can
/// start. Each row is one combination of: the connected environment is the one the folder was
/// pulled from or not, the resource changed on the server since the pull or not, and each of
/// <c>--overwrite-conflicts</c> and <c>--allow-other-environment</c> given or not.
/// </summary>
[Collection(nameof(ConsoleCaptureCollection))]
[Trait("Category", "Unit")]
public sealed class PushCommandSafetyMatrixTests : IDisposable
{
    private const string PulledFrom = "https://org-a.crm.dynamics.com";
    private const string Other = "https://org-b.crm.dynamics.com";
    private const string Resource = "new_/scripts/app.js";

    private readonly string _folder;
    private readonly FakeWebResourceService _fake = new();
    private readonly WebResourceSyncService _sync;

    public PushCommandSafetyMatrixTests()
    {
        _folder = Path.Combine(Path.GetTempPath(), "ppds-push-matrix-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        _sync = new WebResourceSyncService(_fake, NullLogger<WebResourceSyncService>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch { /* best effort */ }
    }

    public enum Expect
    {
        /// <summary>The upload is sent; exit 0.</summary>
        Push,
        /// <summary>Blocked by a server conflict; exit 10; suggests only --overwrite-conflicts.</summary>
        Conflict,
        /// <summary>Refused for the environment mismatch; exit 4; suggests only --allow-other-environment.</summary>
        WrongEnvironment,
    }

    [Theory]
    //          other env, server changed, --overwrite-conflicts, --allow-other-environment, expected
    [InlineData(false, false, false, false, Expect.Push)]
    [InlineData(false, false, true,  false, Expect.Push)]
    [InlineData(false, false, false, true,  Expect.Push)]
    [InlineData(false, false, true,  true,  Expect.Push)]
    [InlineData(false, true,  false, false, Expect.Conflict)]
    [InlineData(false, true,  true,  false, Expect.Push)]
    [InlineData(false, true,  false, true,  Expect.Conflict)]
    [InlineData(false, true,  true,  true,  Expect.Push)]
    [InlineData(true,  false, false, false, Expect.WrongEnvironment)]
    [InlineData(true,  false, true,  false, Expect.WrongEnvironment)]
    [InlineData(true,  false, false, true,  Expect.Push)]
    [InlineData(true,  false, true,  true,  Expect.Push)]
    [InlineData(true,  true,  false, false, Expect.WrongEnvironment)]
    [InlineData(true,  true,  true,  false, Expect.WrongEnvironment)]
    [InlineData(true,  true,  false, true,  Expect.Conflict)]
    [InlineData(true,  true,  true,  true,  Expect.Push)]
    public async Task EachCombination_DoesWhatTheTableSays(
        bool otherEnvironment, bool serverChanged, bool overwriteConflicts, bool allowOtherEnvironment, Expect expect)
    {
        await PullAndEditAsync(serverChanged);

        var run = await RunAsync(
            connectedTo: otherEnvironment ? Other : PulledFrom,
            overwriteConflicts, allowOtherEnvironment, dryRun: false);

        run.Connects.Should().Be(1);
        var output = run.Stdout + run.Stderr;
        output.Should().NotContain("--force");
        switch (expect)
        {
            case Expect.Push:
                run.Exit.Should().Be(ExitCodes.Success, output);
                _fake.UpdateContentCallCount.Should().Be(1);
                _fake.GetContent(Resource).Should().Be("v2-local");
                break;
            case Expect.Conflict:
                run.Exit.Should().Be(ExitCodes.PreconditionFailed, output);
                _fake.UpdateContentCallCount.Should().Be(0);
                output.Should().Contain("--overwrite-conflicts").And.NotContain("--allow-other-environment");
                break;
            case Expect.WrongEnvironment:
                run.Exit.Should().Be(ExitCodes.InvalidArguments, output);
                _fake.UpdateContentCallCount.Should().Be(0);
                output.Should().Contain("--allow-other-environment").And.NotContain("--overwrite-conflicts");
                break;
        }
    }

    [Fact]
    public async Task Conflict_JsonOutput_SuggestsOnlyOverwriteConflicts()
    {
        await PullAndEditAsync(serverChanged: true);

        var run = await RunAsync(PulledFrom, overwriteConflicts: false, allowOtherEnvironment: false,
            dryRun: false, json: true);

        run.Exit.Should().Be(ExitCodes.PreconditionFailed);
        run.Stdout.Should().Contain("--overwrite-conflicts");
        run.Stdout.Should().NotContain("--allow-other-environment").And.NotContain("--force");
        _fake.UpdateContentCallCount.Should().Be(0);
    }

    /// <summary>GH #2098: the output lists what was uploaded, and the exit code says to look at the environment first.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task UploadWithoutAnAnswer_ExitsIncomplete_AndListsTheOthers(bool conflict, bool answered)
    {
        const string uploaded = "new_/scripts/uploaded.js", changed = "new_/scripts/changed.js";
        _fake.AddText(uploaded, "v1");
        _fake.AddText(changed, "v1");
        await PullAndEditAsync(serverChanged: false);
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "scripts", "uploaded.js"), "v2-uploaded");
        if (conflict) await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "scripts", "changed.js"), "v2-changed");
        var failure = new TaskCanceledException();
        if (!answered) failure.Data[ExceptionMapper.WriteNotAnsweredKey] = true;
        _fake.UpdateFault = name => name switch
        {
            Resource => failure,
            changed => new PpdsException(ErrorCodes.WebResource.Conflict, "Changed."),
            _ => null,
        };

        var run = await RunAsync(PulledFrom, overwriteConflicts: false, allowOtherEnvironment: false, dryRun: false, json: true);

        run.Exit.Should().Be(answered ? ExitCodes.PartialSuccess : ExitCodes.Incomplete, run.Stdout);
        using var json = JsonDocument.Parse(run.Stdout);
        json.RootElement.GetProperty("data").GetProperty("pushed").EnumerateArray().Select(p => p.GetProperty("name").GetString())
            .Should().Equal(uploaded);
        json.RootElement.GetProperty("data").GetProperty("conflicts").GetArrayLength().Should().Be(conflict ? 1 : 0);
        json.RootElement.TryGetProperty("error", out var error).Should().Be(!answered);
        if (answered) return;
        error.GetProperty("code").GetString().Should().Be(ErrorCodes.Operation.WriteNotConfirmed);
        error.GetProperty("message").GetString().Should().Contain(Resource).And.NotContain(uploaded);
    }

    [Fact]
    public async Task StoppedDuringAnUpload_SaysThatFilesMayHaveBeenUploaded()
    {
        await PullAndEditAsync(serverChanged: false);
        using var stop = new CancellationTokenSource();
        _fake.UpdateFault = _ => { stop.Cancel(); return new OperationCanceledException(stop.Token); };

        var run = await RunAsync(PulledFrom, overwriteConflicts: false, allowOtherEnvironment: false, dryRun: false, cancellationToken: stop.Token);

        run.Exit.Should().Be(ExitCodes.Failure);
        run.Stderr.Should().Contain("Some files may have been uploaded already. The next push checks that first.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OtherEnvironment_OverwriteConflictsAlone_IsRefusedEvenInADryRun(bool dryRun)
    {
        await PullAndEditAsync(serverChanged: false);

        var run = await RunAsync(Other, overwriteConflicts: true, allowOtherEnvironment: false,
            dryRun: dryRun);

        run.Exit.Should().Be(ExitCodes.InvalidArguments);
        _fake.UpdateContentCallCount.Should().Be(0);
    }

    // ─── Through the real parser (webresources command group) ───────────────────
    // A folder that does not exist: every invocation stops at the folder check, before any connection is attempted.
    // The refusal of the removed --force is in OldSpellingsTests.

    [Theory]
    [InlineData()]
    [InlineData("--overwrite-conflicts")]
    [InlineData("--allow-other-environment")]
    [InlineData("--overwrite-conflicts", "--allow-other-environment")]
    public async Task RealParser_EachPushOption_IsAccepted(params string[] options)
    {
        var run = await InvokeThroughGroupAsync(options);

        run.Stderr.Should().Contain("does not exist");
        run.Exit.Should().Be(ExitCodes.NotFoundError);
    }

    private async Task<Run> InvokeThroughGroupAsync(string[] options)
    {
        var missingFolder = Path.Combine(_folder, "not-pulled");
        var args = new[] { "push", missingFolder }.Concat(options).ToArray();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var oldOut = Console.Out;
        var oldErr = Console.Error;
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            var parse = WebResourcesCommandGroup.Create().Parse(args);
            parse.Errors.Should().BeEmpty();
            var exit = await parse.InvokeAsync();
            return new Run(exit, 0, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
        }
    }

    // ─── Helpers ────────────────────────────────────────────────────────────────

    private async Task PullAndEditAsync(bool serverChanged)
    {
        _fake.AddText(Resource, "v1");
        var pullOptions = new PullOptions(_folder, PulledFrom, null, null, null, null, StripPrefix: false, Force: false);
        await _sync.PullAsync(pullOptions, null);
        await File.WriteAllTextAsync(Path.Combine(_folder, "new_", "scripts", "app.js"), "v2-local");
        if (serverChanged)
        {
            _fake.BumpModifiedOn(Resource);
        }
    }

    private sealed record Run(int Exit, int Connects, string Stdout, string Stderr);

    private async Task<Run> RunAsync(
        string connectedTo, bool overwriteConflicts, bool allowOtherEnvironment, bool dryRun,
        bool json = false, CancellationToken cancellationToken = default)
    {
        var connects = 0;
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
                cancellationToken,
                connect: _ =>
                {
                    connects++;
                    var services = new ServiceCollection().AddEnvironmentConfirmation()
                        .AddSingleton<IWebResourceSyncService>(_sync)
                        .AddSingleton(new ResolvedConnectionInfo
                        {
                            Profile = new AuthProfile { Name = "test" },
                            EnvironmentUrl = connectedTo,
                        });
                    return Task.FromResult(services.BuildServiceProvider());
                });
            return new Run(exit, connects, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
        }
    }
}
