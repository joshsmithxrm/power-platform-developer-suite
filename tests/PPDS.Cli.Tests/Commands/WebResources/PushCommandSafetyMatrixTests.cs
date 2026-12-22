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
            overwriteConflicts, allowOtherEnvironment, forceGiven: false, dryRun: false);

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
                run.Exit.Should().Be(ExitCodes.ConnectionError, output);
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
            forceGiven: false, dryRun: false, json: true);

        run.Exit.Should().Be(ExitCodes.PreconditionFailed);
        run.Stdout.Should().Contain("--overwrite-conflicts");
        run.Stdout.Should().NotContain("--allow-other-environment").And.NotContain("--force");
        _fake.UpdateContentCallCount.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OtherEnvironment_OverwriteConflictsAlone_IsRefusedEvenInADryRun(bool dryRun)
    {
        await PullAndEditAsync(serverChanged: false);

        var run = await RunAsync(Other, overwriteConflicts: true, allowOtherEnvironment: false,
            forceGiven: false, dryRun: dryRun);

        run.Exit.Should().Be(ExitCodes.ConnectionError);
        _fake.UpdateContentCallCount.Should().Be(0);
    }

    [Theory]
    //          other env, --overwrite-conflicts, --allow-other-environment
    [InlineData(false, false, false)]
    [InlineData(true,  false, false)]
    [InlineData(true,  true,  false)]
    [InlineData(true,  false, true)]
    [InlineData(true,  true,  true)]
    public async Task RemovedForce_IsRefusedBeforeConnecting_NamingBothReplacements(
        bool otherEnvironment, bool overwriteConflicts, bool allowOtherEnvironment)
    {
        await PullAndEditAsync(serverChanged: true);

        var run = await RunAsync(otherEnvironment ? Other : PulledFrom, overwriteConflicts, allowOtherEnvironment,
            forceGiven: true, dryRun: false);

        run.Exit.Should().Be(ExitCodes.InvalidArguments);
        run.Connects.Should().Be(0);
        _fake.UpdateContentCallCount.Should().Be(0);
        run.Stderr.Should().Contain("--overwrite-conflicts").And.Contain("--allow-other-environment");
    }

    [Fact]
    public void Parse_ForceIsRecognisedButHidden()
    {
        var command = PushCommand.Create();

        var force = command.Options.Single(o => o.Name == "--force");
        force.Hidden.Should().BeTrue();
        command.Parse(new[] { "folder", "--force" }).Errors.Should().BeEmpty();
    }

    // ─── Through the real parser (webresources command group) ───────────────────
    // A folder that does not exist: every invocation stops at the folder check or the
    // --force refusal, both of which run before any connection is attempted.

    [Theory]
    [InlineData()]
    [InlineData("--overwrite-conflicts")]
    [InlineData("--allow-other-environment")]
    [InlineData("--overwrite-conflicts", "--allow-other-environment")]
    public async Task RealParser_PushWithoutForce_IsNotRefusedForForce(params string[] options)
    {
        var run = await InvokeThroughGroupAsync(options);

        run.Stderr.Should().NotContain("'--force' was removed");
        run.Stderr.Should().Contain("does not exist");
        run.Exit.Should().Be(ExitCodes.InvalidArguments);
    }

    [Theory]
    [InlineData("--force")]
    [InlineData("--force", "true")]
    [InlineData("--force", "false")]
    [InlineData("--force=false")]
    [InlineData("--force:false")]
    [InlineData("--force", "--overwrite-conflicts", "--allow-other-environment")]
    public async Task RealParser_EachSpellingOfForce_IsRefusedBeforeConnecting(params string[] options)
    {
        var run = await InvokeThroughGroupAsync(options);

        run.Exit.Should().Be(ExitCodes.InvalidArguments);
        run.Stderr.Should().Contain("'--force' was removed");
        run.Stderr.Should().NotContain("does not exist");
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
        string connectedTo, bool overwriteConflicts, bool allowOtherEnvironment, bool forceGiven, bool dryRun,
        bool json = false)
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
                overwriteConflicts, allowOtherEnvironment, forceGiven, dryRun, publish: false,
                new GlobalOptionValues { OutputFormat = json ? OutputFormat.Json : OutputFormat.Text },
                CancellationToken.None,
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
