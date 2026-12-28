using System.ComponentModel;
using System.Runtime.InteropServices;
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
/// The program <see cref="CommandCancellationTests"/> starts and sends signals to: <c>data delete</c> or
/// <c>data create</c> as ppds runs it, over a stand-in for Dataverse whose second delete request, or first create, takes the
/// given number of seconds. The test runner doesn't use it.
/// </summary>
internal static class SignalTestProcess
{
    /// <summary>Written to stderr when the slow request is under way.</summary>
    public const string UnderWay = "SLOW REQUEST UNDER WAY";

    public static Task<int> Main(string[] args)
    {
        if (OperatingSystem.IsWindows()) PressCtrlCForEachLine();
        var slow = TimeSpan.FromSeconds(int.Parse(args[0], System.Globalization.CultureInfo.InvariantCulture));
        var fake = new FakeBulkDataverse();
        var writes = 0;
        fake.BeforeAnswer = async (request, _) =>
        {
            if (request is not CreateMultipleRequest && (request is not ExecuteMultipleRequest || Interlocked.Increment(ref writes) != 2)) return;
            await Task.Delay(500); // By then Program listens for signals.
            Console.Error.WriteLine(UnderWay);
            await Task.Delay(slow);
        };

        var metadata = new Mock<IMetadataQueryService>();
        metadata.Setup(m => m.GetEntityAsync("account", false, false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityMetadataDto { LogicalName = "account", SchemaName = "Account", DisplayName = "Account", PrimaryIdAttribute = "accountid" });
        var values = new Mock<IDataUpdateValueService>();
        values.Setup(v => v.ConvertNewRecordValuesAsync("account", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, object?> { ["name"] = "Contoso" });
        Task<ServiceProvider> Provider(string? profile, string? environment, GlobalOptionValues options, CancellationToken ct) => Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation()
            .AddSingleton(Mock.Of<IDataQueryService>())
            .AddSingleton<IShakedownGuard>(new InactiveFakeShakedownGuard())
            .AddSingleton<IBulkOperationExecutor>(fake.CreateExecutor())
            .AddSingleton(values.Object)
            .AddSingleton<IRecordIdFileService>(new RecordIdFileService(metadata.Object, NullLogger<RecordIdFileService>.Instance))
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "synthetic-only" }, EnvironmentUrl = "https://fixture.example.test" })
            .BuildServiceProvider());
        var command = args[1] == "create" ? CreateCommand.Create(Provider) : DeleteCommand.Create(Provider);
        return Program.InvokeAsync(command.Parse(args[2..]));
    }

    /// <summary>
    /// Windows can't send Ctrl+C to one process, only to all of a console. This process has a console of its own, so it sends
    /// the event itself for every line it is given.
    /// </summary>
    private static void PressCtrlCForEachLine()
    {
        // A process can inherit that it ignores Ctrl+C.
        if (!SetConsoleCtrlHandler(IntPtr.Zero, add: false)) throw new Win32Exception();
        new Thread(() =>
        {
            using var lines = new StreamReader(Console.OpenStandardInput());
            while (lines.ReadLine() is not null)
            {
                if (!GenerateConsoleCtrlEvent(CtrlC, processGroup: 0)) Console.Error.WriteLine($"Ctrl+C was not sent: {new Win32Exception().Message}");
            }
        }) { IsBackground = true }.Start();
    }

    private const uint CtrlC = 0;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GenerateConsoleCtrlEvent(uint controlEvent, uint processGroup);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleCtrlHandler(IntPtr handler, [MarshalAs(UnmanagedType.Bool)] bool add);
}
