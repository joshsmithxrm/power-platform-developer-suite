using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk.Messages;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Services.Data;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Models;
using PPDS.Tests.Shared;

namespace PPDS.Cli.Tests.Infrastructure;

/// <summary>
/// The program <see cref="CommandCancellationTests"/> starts and sends signals to: <c>data delete</c> as ppds runs it, over a
/// stand-in for Dataverse whose second request takes the given number of seconds. The test runner doesn't use it.
/// </summary>
internal static class SignalTestProcess
{
    /// <summary>Written to stderr when the slow request is under way.</summary>
    public const string UnderWay = "SLOW REQUEST UNDER WAY";

    public static Task<int> Main(string[] args)
    {
        var slow = TimeSpan.FromSeconds(int.Parse(args[0], System.Globalization.CultureInfo.InvariantCulture));
        var fake = new FakeBulkDataverse();
        var writes = 0;
        fake.BeforeAnswer = async (request, _) =>
        {
            if (request is not ExecuteMultipleRequest || Interlocked.Increment(ref writes) != 2) return;
            await Task.Delay(500); // By then Program listens for signals.
            Console.Error.WriteLine(UnderWay);
            await Task.Delay(slow);
        };

        var metadata = new Mock<IMetadataQueryService>();
        metadata.Setup(m => m.GetEntityAsync("account", false, false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityMetadataDto { LogicalName = "account", SchemaName = "Account", DisplayName = "Account", PrimaryIdAttribute = "accountid" });
        var command = DeleteCommand.Create((_, _, _, _) => Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation()
            .AddSingleton(Mock.Of<IDataQueryService>())
            .AddSingleton<IShakedownGuard>(new InactiveFakeShakedownGuard())
            .AddSingleton<IBulkOperationExecutor>(fake.CreateExecutor())
            .AddSingleton<IRecordIdFileService>(new RecordIdFileService(metadata.Object, NullLogger<RecordIdFileService>.Instance))
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "synthetic-only" }, EnvironmentUrl = "https://fixture.example.test" })
            .BuildServiceProvider()));
        return Program.InvokeAsync(command.Parse(args[1..]));
    }
}
