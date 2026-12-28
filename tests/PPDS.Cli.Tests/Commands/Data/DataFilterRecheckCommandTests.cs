using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Moq;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Data;
using PPDS.Cli.Tests.Services.Data;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Progress;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Data;

/// <summary>
/// Issue 1705: <c>data delete --filter</c> and <c>data update --filter</c> select the records again after the typed
/// confirmation, and write nothing when they are not the records of the preview. The records come from
/// <see cref="FakeFetchXmlDataverse"/>; the bulk executor records every write.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class DataFilterRecheckCommandTests
{
    private const string Filter = "numberofemployees = 0";

    private readonly FakeFetchXmlDataverse _fake = new("account");
    private readonly List<Guid> _written = [];
    private IShakedownGuard _shakedown = new InactiveFakeShakedownGuard();

    public DataFilterRecheckCommandTests()
    {
        _fake.Add("a", ("numberofemployees", 0));
        _fake.Add("b", ("numberofemployees", 0));
    }

    private Task<ServiceProvider> Provider(string? profile, string? environment, GlobalOptionValues options, CancellationToken ct)
    {
        var bulk = new Mock<IBulkOperationExecutor>(MockBehavior.Strict);
        bulk.Setup(b => b.DeleteMultipleAsync("account", It.IsAny<IEnumerable<Guid>>(), It.IsAny<BulkOperationOptions?>(),
                It.IsAny<DataverseClientOptions?>(), It.IsAny<IProgress<ProgressSnapshot>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Guid> ids, BulkOperationOptions? _, DataverseClientOptions? _,
                IProgress<ProgressSnapshot>? _, CancellationToken _) => Written(ids));
        bulk.Setup(b => b.UpdateMultipleAsync("account", It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions?>(),
                It.IsAny<DataverseClientOptions?>(), It.IsAny<IProgress<ProgressSnapshot>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> records, BulkOperationOptions? _, DataverseClientOptions? _,
                IProgress<ProgressSnapshot>? _, CancellationToken _) =>
            {
                // --set name=123 on a text column: the text is sent, not a number guessed from it (#1917).
                records.Should().OnlyContain(r => Equals(r["name"], "123"));
                return Written(records.Select(r => r.Id));
            });
        return Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation()
            .AddSingleton<IDataQueryService>(new DataQueryService(
                _fake.CreatePool(), FilterTestColumns.Provider(), NullLogger<DataQueryService>.Instance))
            .AddSingleton<IDataUpdateValueService>(new DataUpdateValueService(
                ColumnValueTestSupport.PoolWithColumns("account", ColumnValueTestSupport.Text("name")).Object))
            .AddSingleton(bulk.Object)
            .AddSingleton(_shakedown)
            .BuildServiceProvider());
    }

    private BulkOperationResult Written(IEnumerable<Guid> ids)
    {
        var list = ids.ToList();
        _written.AddRange(list);
        return new BulkOperationResult { SuccessCount = list.Count };
    }

    /// <summary>Runs the command; <paramref name="whileWaiting"/> runs when the command reads the confirmation.</summary>
    private async Task<(int Exit, string Stdout)> RunAsync(string verb, Action? whileWaiting, params string[] extra)
    {
        var (oldOut, oldError, oldIn, oldRedirected) = (Console.Out, Console.Error, Console.In, DataCommandGroup.IsInputRedirected);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            Console.SetIn(new ConfirmingReader($"{verb} 2", whileWaiting));
            DataCommandGroup.IsInputRedirected = () => false;
            var command = verb == "delete" ? DeleteCommand.Create(Provider) : UpdateCommand.Create(Provider);
            string[] set = verb == "update" ? ["--set", "name=123"] : [];
            var parsed = command.Parse(["--entity", "account", "--filter", Filter, "--output-format", "json", .. set, .. extra]);
            parsed.Errors.Should().BeEmpty();
            return (await parsed.InvokeAsync(), stdout.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldError);
            Console.SetIn(oldIn);
            DataCommandGroup.IsInputRedirected = oldRedirected;
        }
    }

    private sealed class ConfirmingReader(string answer, Action? whileWaiting) : StringReader(answer)
    {
        public override string? ReadLine()
        {
            whileWaiting?.Invoke();
            return base.ReadLine();
        }
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("update")]
    public async Task SameRecordsAfterTheConfirmation_AreWritten(string verb)
    {
        var (exit, _) = await RunAsync(verb, whileWaiting: null);

        exit.Should().Be(ExitCodes.Success);
        _written.Should().BeEquivalentTo([_fake.IdOf("a"), _fake.IdOf("b")]);
        _fake.FetchXmls.Should().HaveCount(2, "the preview and the check after the confirmation");
    }

    [Theory]
    [InlineData("delete", true)]
    [InlineData("delete", false)]
    [InlineData("update", true)]
    [InlineData("update", false)]
    public async Task OtherRecordsAfterTheConfirmation_NothingIsWritten(string verb, bool stopsMatching)
    {
        var (exit, stdout) = await RunAsync(verb, () =>
        {
            if (stopsMatching)
                _fake.Set("b", "numberofemployees", 1);
            else
                _fake.Add("c", ("numberofemployees", 0));
        });

        exit.Should().Be(ExitCodes.PreconditionFailed);
        stdout.Should().Contain("Operation.SelectionChanged");
        _written.Should().BeEmpty();
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("update")]
    public async Task WithForce_ThereIsNoConfirmation_AndOneSelection(string verb)
    {
        var (exit, _) = await RunAsync(verb, whileWaiting: null, "--force");

        exit.Should().Be(ExitCodes.Success);
        _written.Should().HaveCount(2);
        _fake.FetchXmls.Should().HaveCount(1);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("update")]
    public async Task DryRun_WritesNothing(string verb)
    {
        var (exit, _) = await RunAsync(verb, whileWaiting: null, "--dry-run");

        exit.Should().Be(ExitCodes.Success);
        _written.Should().BeEmpty();
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("update")]
    public async Task DuringAShakedown_IsRefused_AndNothingIsWritten(string verb)
    {
        _shakedown = new ActiveFakeShakedownGuard();

        var (exit, stdout) = await RunAsync(verb, whileWaiting: null, "--force");

        exit.Should().NotBe(ExitCodes.Success);
        stdout.Should().Contain(ErrorCodes.Safety.ShakedownActive);
        _written.Should().BeEmpty();
    }
}
