using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Metadata;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Metadata.Authoring;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Metadata;

/// <summary>
/// #1761: a label write that was committed is reported by its own code and the service's message on every surface that
/// reports a table or column label write: the CLI (text and JSON, exit 2) and the daemon RPC methods the extension calls.
/// A committed write is never shown as a plain cancellation (Operation.Cancelled).
/// The CLI cases characterise behaviour #1761 did not change (the CLI already passed any coded error through; the
/// service is mocked here) and pin that the new codes keep reaching the user. The RPC case guards the #1761 fix: before
/// it, the daemon turned these errors into a redacted Operation.Internal.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class CommittedLabelWriteOutcomeSurfaceTests
{
    private const string Url = "https://offline.invalid";

    private static readonly PpdsException PublishCancelled = new(MetadataErrorCodes.PublishNotCompleted,
        "Column 'statuscode' was updated on 'new_table'. Its labels were confirmed. The change is saved, but publication (--publish) was cancelled, " +
        "so whether it is published is unknown. Run 'ppds metadata publish new_table' to publish it.",
        new OperationCanceledException());

    private static readonly PpdsException ConfirmationNotRun = new(MetadataErrorCodes.WriteNotConfirmed,
        "Table 'new_table' was updated. Its display name could not be confirmed: the operation was cancelled before the confirmation read was sent, " +
        "so the confirmation did not run. Check the table before re-running the command.",
        new OperationCanceledException());

    public static TheoryData<string, string> Commands => new()
    {
        { "table update --solution Sol --entity new_table --display-name Renamed --publish", MetadataErrorCodes.PublishNotCompleted },
        { "attribute update --solution Sol --entity new_table --column statuscode --display-name Renamed --publish", MetadataErrorCodes.PublishNotCompleted },
        { "entity update --solution Sol --entity new_table --display-name Renamed --publish", MetadataErrorCodes.PublishNotCompleted },
        { "table update --solution Sol --entity new_table --display-name Renamed", MetadataErrorCodes.WriteNotConfirmed },
        { "column update --solution Sol --entity new_table --column statuscode --display-name Renamed", MetadataErrorCodes.WriteNotConfirmed },
    };

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task Cli_Json_ReportsTheCommittedWriteByItsCode(string command, string code)
    {
        var failure = code == MetadataErrorCodes.PublishNotCompleted ? PublishCancelled : ConfirmationNotRun;
        var (exit, stdout, _) = await InvokeCli(command + " --output-format json", failure);

        Assert.Equal(ExitCodes.Failure, exit);
        using var doc = JsonDocument.Parse(stdout);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal(code, error.GetProperty("code").GetString());
        Assert.Equal(failure.UserMessage, error.GetProperty("message").GetString());
        Assert.DoesNotContain(ErrorCodes.Operation.Cancelled, stdout);
    }

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task Cli_Text_ShowsTheServiceMessage(string command, string code)
    {
        var failure = code == MetadataErrorCodes.PublishNotCompleted ? PublishCancelled : ConfirmationNotRun;
        var (exit, _, stderr) = await InvokeCli(command, failure);

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Contains(failure.UserMessage, stderr);
        // The text output names the environment the change was written to before the outcome.
        Assert.Contains("fixture.example.test", stderr);
    }

    [Fact]
    public async Task Rpc_UpdateColumnAndUpdateTable_ReportTheConfirmationThatDidNotRun()
    {
        var service = new Mock<IMetadataAuthoringService>(MockBehavior.Strict);
        service.Setup(s => s.UpdateColumnAsync(It.IsAny<UpdateColumnRequest>(), It.IsAny<IMetadataAuthoringProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(ConfirmationNotRun);
        service.Setup(s => s.UpdateTableAsync(It.IsAny<UpdateTableRequest>(), It.IsAny<IMetadataAuthoringProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(ConfirmationNotRun);
        using var rpc = await RpcFixture.CreateAsync(service.Object);

        var column = (await ((Func<Task>)(() => rpc.Handler.MetadataUpdateColumnAsync("Sol", "new_table", "statuscode", displayName: "Renamed")))
            .Should().ThrowAsync<RpcException>()).Which;
        column.StructuredErrorCode.Should().Be(MetadataErrorCodes.WriteNotConfirmed);
        column.Message.Should().Contain("the operation was cancelled before the confirmation read was sent");

        var table = (await ((Func<Task>)(() => rpc.Handler.MetadataUpdateTableAsync("Sol", "new_table", displayName: "Renamed")))
            .Should().ThrowAsync<RpcException>()).Which;
        table.StructuredErrorCode.Should().Be(MetadataErrorCodes.WriteNotConfirmed);
        table.Message.Should().Contain("Table 'new_table' was updated.");
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> InvokeCli(string command, Exception failure)
    {
        var service = new Mock<IMetadataAuthoringService>(MockBehavior.Strict);
        service.Setup(s => s.UpdateTableAsync(It.IsAny<UpdateTableRequest>(), It.IsAny<IMetadataAuthoringProgressReporter?>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        service.Setup(s => s.UpdateColumnAsync(It.IsAny<UpdateColumnRequest>(), It.IsAny<IMetadataAuthoringProgressReporter?>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);

        Task<ServiceProvider> Provider(CancellationToken _) => Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation()
            .AddSingleton(service.Object)
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "synthetic-only" }, EnvironmentUrl = "https://fixture.example.test" })
            .BuildServiceProvider());

        using var stdout = new StringWriter(); using var stderr = new StringWriter();
        var oldOut = Console.Out; var oldError = Console.Error;
        try
        {
            Console.SetOut(stdout); Console.SetError(stderr);
            var parsed = MetadataCommandGroup.Create(Provider).Parse(command.Split(' '));
            Assert.Empty(parsed.Errors);
            var exit = await parsed.InvokeAsync();
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally { Console.SetOut(oldOut); Console.SetError(oldError); }
    }

    private sealed class RpcFixture : IDisposable
    {
        private readonly string _path;
        private readonly ServiceProvider _auth;
        private readonly ServiceProvider _services;
        internal RpcMethodHandler Handler { get; }

        private RpcFixture(string path, ProfileStore store, IMetadataAuthoringService authoring)
        {
            _path = path;
            _auth = new ServiceCollection().AddEnvironmentConfirmation().AddSingleton(store).BuildServiceProvider();
            _services = new ServiceCollection().AddEnvironmentConfirmation().AddSingleton(authoring).BuildServiceProvider();
            var daemon = new Mock<IDaemonConnectionPoolManager>(MockBehavior.Strict);
            daemon.Setup(p => p.GetOrCreateCurrentServiceProviderAsync(It.IsAny<PPDS.Auth.Profiles.AuthProfile>(), Url,
                It.IsAny<Action<DeviceCodeInfo>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(_services);
            Handler = new RpcMethodHandler(daemon.Object, _auth);
        }

        public static async Task<RpcFixture> CreateAsync(IMetadataAuthoringService authoring)
        {
            var path = Path.Combine(Path.GetTempPath(), "ppds-rpc-label-outcome-" + Guid.NewGuid().ToString("N") + ".json");
            var store = new ProfileStore(path);
            var profiles = await store.LoadAsync(); // The file is absent; this initializes only the cached collection.
            profiles.Add(new AuthProfile { Name = "offline", Environment = new PPDS.Auth.Profiles.EnvironmentInfo { Url = Url } }, setAsActive: true);
            return new RpcFixture(path, store, authoring);
        }

        public void Dispose()
        {
            Assert.False(File.Exists(_path));
            Handler.Dispose();
            _services.Dispose();
            _auth.Dispose();
        }
    }
}
