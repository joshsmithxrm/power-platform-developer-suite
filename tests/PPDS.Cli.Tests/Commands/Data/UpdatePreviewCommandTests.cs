using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Services.Data;
using PPDS.Cli.Tests.Services.Data;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Metadata.Models;
using PPDS.Dataverse.Progress;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Data;

/// <summary>
/// Issue 2367: before <c>data update</c> writes, and with <c>--dry-run</c>, a sample of the records shows each column's
/// current and new value, with the total number of records.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class UpdatePreviewCommandTests
{
    private readonly FakeFetchXmlDataverse _fake = new("account");
    private readonly List<Guid> _written = [];

    [Fact]
    public async Task DryRun_Text_ShowsCurrentAndNewValues()
    {
        var parent = new EntityReference("contact", Guid.NewGuid()) { Name = "Kim" };
        var newParent = Guid.NewGuid();
        var id = _fake.Add("a",
            ("name", "Contoso"), ("description", "one\r\ntwo\u202e"), ("industrycode", new OptionSetValue(1)),
            ("revenue", new Money(1.5000m)), ("price", 2.2500m), ("primarycontactid", parent),
            ("birthdate", new DateTime(2024, 1, 15)), ("createdon", new DateTime(2024, 1, 15, 9, 30, 0, DateTimeKind.Utc)));

        var (exit, _, stderr) = await RunAsync(null, "--id", id.ToString(), "--dry-run", "--set",
            "name=Contoso Ltd,description=null,accountnumber=A1,industrycode=2,revenue=2.5,price=2.25," +
            $"primarycontactid={newParent},birthdate=2024-02-01,createdon=2024-01-15T10:30:00Z,donotemail=true");

        exit.Should().Be(ExitCodes.Success);
        stderr.Should().Contain("Records to update: 1").And.Contain($"  Contoso ({id})");
        Lines(stderr).Should().Contain([
            "name: \"Contoso\" -> \"Contoso Ltd\"",
            "description: \"one\\r\\ntwo\\u202E\" -> (empty)",
            "accountnumber: (empty) -> \"A1\"",
            "industrycode: Retail (1) -> Finance (2)",
            "revenue: 1.5 -> 2.5",
            "price: 2.25 (unchanged)",
            $"primarycontactid: Kim ({parent.Id}) -> {newParent}",
            "birthdate: 2024-01-15 -> 2024-02-01",
            "createdon: 2024-01-15T09:30:00Z -> 2024-01-15T10:30:00Z",
            "donotemail: (empty) -> true"
        ]);
        _written.Should().BeEmpty();
    }

    [Fact]
    public async Task DryRun_ShowsTheTableOfALookupToSeveralTables()
    {
        // The two records have the same id, so only the table tells that the value changes.
        var target = Guid.NewGuid();
        var id = _fake.Add("a", ("name", "Contoso"), ("customerid", new EntityReference("account", target) { Name = "Kim" }));
        string[] args = ["--id", id.ToString(), "--dry-run", "--set", $"customerid=contact:{target}"];

        var (exit, _, stderr) = await RunAsync(null, args);

        exit.Should().Be(ExitCodes.Success);
        Lines(stderr).Should().Contain($"customerid: Kim (account:{target}) -> contact:{target}");

        var (_, stdout, _) = await RunAsync(null, [.. args, "--output-format", "json"]);
        using var output = JsonDocument.Parse(stdout);
        var change = output.RootElement.GetProperty("data").GetProperty("records")[0].GetProperty("changes")[0];
        change.GetProperty("currentTable").GetString().Should().Be("account");
        change.GetProperty("newTable").GetString().Should().Be("contact");
        change.GetProperty("newValue").GetString().Should().Be(target.ToString());
    }

    [Fact]
    public async Task DryRun_Json_GivesBothValuesOfEveryRecord()
    {
        for (var i = 0; i < 12; i++)
            _fake.Add($"r{i}", ("name", $"Account {i}"), ("numberofemployees", 0), ("industrycode", new OptionSetValue(1)));

        var (exit, stdout, _) = await RunAsync(null, "--filter", "numberofemployees = 0", "--set", "industrycode=2,description=null",
            "--dry-run", "--output-format", "json");

        exit.Should().Be(ExitCodes.Success);
        using var output = JsonDocument.Parse(stdout);
        output.RootElement.GetProperty("data").GetProperty("recordCount").GetInt32().Should().Be(12);
        output.RootElement.GetProperty("data").GetProperty("recordIds").GetArrayLength().Should().Be(12);
        var records = output.RootElement.GetProperty("data").GetProperty("records");
        records.EnumerateArray().Select(r => r.GetProperty("name").GetString()).Should().Equal(Enumerable.Range(0, 12).Select(i => $"Account {i}"));
        records[0].GetProperty("name").GetString().Should().Be("Account 0");
        records[0].GetProperty("found").GetBoolean().Should().BeTrue();
        var change = records[0].GetProperty("changes")[0];
        change.GetProperty("field").GetString().Should().Be("industrycode");
        change.GetProperty("currentValue").GetString().Should().Be("1");
        change.GetProperty("currentLabel").GetString().Should().Be("Retail");
        change.GetProperty("newValue").GetString().Should().Be("2");
        change.GetProperty("newLabel").GetString().Should().Be("Finance");
        records[0].GetProperty("changes")[1].TryGetProperty("newValue", out _).Should().BeFalse();
        records[11].GetProperty("changes")[0].GetProperty("currentValue").GetString().Should().Be("1");
    }

    [Fact]
    public async Task Confirmation_ComesAfterTheValues_AndTheUpdateIsWritten()
    {
        for (var i = 0; i < 11; i++) _fake.Add($"r{i}", ("name", $"Old {i}"), ("numberofemployees", 0));
        var error = new StringWriter();
        var shown = "";

        var (exit, _, stderr) = await RunAsync(new Confirmation("update 11", () => shown = error.ToString(), error),
            "--filter", "numberofemployees = 0", "--set", "name=New");

        exit.Should().Be(ExitCodes.Success);
        shown.Should().Contain("Records to update: 11").And.Contain("(showing first 5 of 11)")
            .And.Contain("name: \"Old 0\" -> \"New\"").And.Contain("name: \"Old 4\" -> \"New\"")
            .And.NotContain("Old 5").And.EndWith("to confirm, or Ctrl+C to cancel: ");
        stderr.Should().Contain("Updated: 11");
        _written.Should().HaveCount(11);
    }

    [Fact]
    public async Task ValuesDataverseMayHaveWithheld_AreNotShownAsEmpty()
    {
        var id = _fake.Add("a", ("name", "Contoso"));

        var (_, _, stderr) = await RunAsync(null, "--id", id.ToString(), "--dry-run", "--set", "secret=x,writeonly=y,code=z");

        Lines(stderr).Should().Contain(["secret: (empty or not readable) -> \"x\"", "writeonly: (empty or not readable) -> \"y\"", "code: (empty) -> \"z\""]);
    }

    [Fact]
    public async Task ClearingAColumn_ShowsWhatIsLost()
    {
        var id = _fake.Add("a", ("name", "Contoso"),
            ("interests", new OptionSetValueCollection { new(1), new(9), new(2) }), ("entityimage", new byte[] { 1, 2 }),
            ("partylist", new EntityCollection([new Entity("activityparty")])), ("morechoices", new OptionSetValueCollection()));
        string[] args = ["--id", id.ToString(), "--dry-run", "--set", "interests=null,entityimage=null,partylist=null,morechoices=null"];

        var (exit, _, stderr) = await RunAsync(null, args);

        exit.Should().Be(ExitCodes.Success);
        Lines(stderr).Should().Contain([
            "interests: Sports, 9, Music (1,9,2) -> (empty)",
            "entityimage: (a value that cannot be shown here) -> (empty)",
            "partylist: (a value that cannot be shown here) -> (empty)",
            "morechoices: (empty) (unchanged)"
        ]);

        var (_, stdout, _) = await RunAsync(null, [.. args, "--output-format", "json"]);
        using var output = JsonDocument.Parse(stdout);
        var changes = output.RootElement.GetProperty("data").GetProperty("records")[0].GetProperty("changes");
        changes[0].GetProperty("currentValue").GetString().Should().Be("1,9,2");
        changes[0].GetProperty("currentLabel").GetString().Should().Be("Sports, 9, Music");
        changes[0].GetProperty("currentValueUnknown").GetBoolean().Should().BeFalse();
        changes[1].GetProperty("currentValueUnknown").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task LongTexts_AreShownWhereTheyDiffer()
    {
        var same = new string('a', 150);
        var id = _fake.Add("a", ("name", "Contoso"), ("description", same + "OLD" + new string('b', 200)), ("accountnumber", new string('c', 120)));

        var (_, _, stderr) = await RunAsync(null, "--id", id.ToString(), "--dry-run", "--set",
            $"description={same}NEW{new string('b', 200)},accountnumber=d");

        Lines(stderr).Should().Contain([
            $"description: \"...{new string('a', 20)}OLD{new string('b', 77)}... (353 characters)\" -> \"...{new string('a', 20)}NEW{new string('b', 77)}... (353 characters)\"",
            $"accountnumber: \"{new string('c', 100)}... (120 characters)\" -> \"d\""
        ]);
    }

    [Fact]
    public async Task ARecordThatDoesNotExist_IsNamed()
    {
        var missing = Guid.NewGuid();

        var (exit, _, stderr) = await RunAsync(null, "--id", missing.ToString(), "--dry-run", "--set", "name=x");

        exit.Should().Be(ExitCodes.Success);
        Lines(stderr).Should().Contain([missing.ToString(), "This record does not exist or cannot be read. Its update will fail."]);
        stderr.Should().NotContain("(empty)");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenTheValuesCannotBeRead_NothingIsWritten(bool dryRun)
    {
        var id = _fake.Add("a", ("name", "Contoso"));
        _fake.ReadByIdFailure = new InvalidOperationException("No permission.");
        string[] extra = dryRun ? ["--dry-run"] : [];

        var (exit, _, stderr) = await RunAsync(new Confirmation("update 1"), ["--id", id.ToString(), "--set", "name=x", .. extra]);

        exit.Should().Be(ExitCodes.Failure);
        stderr.Should().Contain("there is no preview of the change: No permission. Nothing was changed.");
        _written.Should().BeEmpty();
    }

    [Fact]
    public async Task WithForce_NobodyIsAsked_SoNoValuesAreRead()
    {
        var id = _fake.Add("a", ("name", "Contoso"));

        var (exit, _, stderr) = await RunAsync(null, "--id", id.ToString(), "--set", "name=x", "--force");

        exit.Should().Be(ExitCodes.Success);
        stderr.Should().Contain($"  {id}");
        _fake.ReadsById.Should().BeEmpty();
        _written.Should().Equal(id);
    }

    private static List<string> Lines(string text) => text.Split('\n').Select(l => l.Trim()).ToList();

    private sealed class Confirmation(string answer, Action? asked = null, StringWriter? error = null) : StringReader(answer)
    {
        public StringWriter? Error => error;

        public override string? ReadLine()
        {
            asked?.Invoke();
            return base.ReadLine();
        }
    }

    private async Task<(int Exit, string Stdout, string Stderr)> RunAsync(Confirmation? confirmation, params string[] args)
    {
        var (oldOut, oldError, oldIn, oldRedirected) = (Console.Out, Console.Error, Console.In, DataCommandGroup.IsInputRedirected);
        var stdout = new StringWriter();
        var stderr = confirmation?.Error ?? new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            Console.SetIn(confirmation ?? new Confirmation(""));
            DataCommandGroup.IsInputRedirected = () => confirmation == null;
            var parsed = UpdateCommand.Create(Provider).Parse(["--entity", "account", .. args]);
            parsed.Errors.Should().BeEmpty();
            return (await parsed.InvokeAsync(), stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldError);
            Console.SetIn(oldIn);
            DataCommandGroup.IsInputRedirected = oldRedirected;
        }
    }

    private Task<ServiceProvider> Provider(string? profile, string? environment, GlobalOptionValues options, CancellationToken ct)
    {
        var bulk = new Mock<IBulkOperationExecutor>(MockBehavior.Strict);
        bulk.Setup(b => b.UpdateMultipleAsync("account", It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions?>(),
                It.IsAny<DataverseClientOptions?>(), It.IsAny<IProgress<ProgressSnapshot>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> records, BulkOperationOptions? _, DataverseClientOptions? _,
                IProgress<ProgressSnapshot>? _, CancellationToken _) =>
            {
                _written.AddRange(records.Select(r => r.Id));
                return new BulkOperationResult { SuccessCount = _written.Count };
            });

        // Columns as the preview reads them, with labels, one that is write-only and one with column-level security.
        var read = FilterTestColumns.Account().Where(c => c.LogicalName is not ("industrycode" or "interests")).Append(
                FilterTestColumns.Column("industrycode", "Picklist", b => b.Options =
                    [new OptionValueDto { Value = 1, Label = "Retail" }, new OptionValueDto { Value = 2, Label = "Finance" }]))
            .Append(FilterTestColumns.Column("writeonly", "String", b => b.IsValidForRead = false))
            .Append(FilterTestColumns.Column("interests", "MultiSelectPicklist", b => b.Options =
                [new OptionValueDto { Value = 1, Label = "Sports" }, new OptionValueDto { Value = 2, Label = "Music" }]))
            .Append(FilterTestColumns.Column("morechoices", "MultiSelectPicklist"))
            .Append(FilterTestColumns.Column("entityimage", "Image"))
            .Append(FilterTestColumns.Column("partylist", "PartyList")).ToList();
        var written = ColumnValueTestSupport.PoolWithColumns("account",
            ColumnValueTestSupport.Text("name"), ColumnValueTestSupport.Text("description"), ColumnValueTestSupport.Text("accountnumber"),
            ColumnValueTestSupport.Text("secret"), ColumnValueTestSupport.Text("writeonly"), ColumnValueTestSupport.Text("code"),
            ColumnValueTestSupport.Choice("industrycode", 1, 2), ColumnValueTestSupport.Currency("revenue", 2),
            ColumnValueTestSupport.Decimal("price", 2), ColumnValueTestSupport.Lookup("primarycontactid", "contact"),
            ColumnValueTestSupport.Lookup("customerid", "account", "contact"),
            ColumnValueTestSupport.Date("birthdate", DateTimeBehavior.DateOnly, DateTimeFormat.DateOnly),
            ColumnValueTestSupport.Date("createdon", DateTimeBehavior.UserLocal, DateTimeFormat.DateAndTime),
            ColumnValueTestSupport.YesNo("donotemail"), ColumnValueTestSupport.MultiChoice("interests"), ColumnValueTestSupport.MultiChoice("morechoices"),
            new ImageAttributeMetadata { LogicalName = "entityimage" }, new LookupAttributeMetadata { LogicalName = "partylist" });
        return Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation()
            .AddSingleton<IDataQueryService>(new DataQueryService(
                _fake.CreatePool(), FilterTestColumns.Provider(read), NullLogger<DataQueryService>.Instance))
            .AddSingleton<IDataUpdateValueService>(new DataUpdateValueService(written.Object))
            .AddSingleton(bulk.Object)
            .AddSingleton<IShakedownGuard>(new InactiveFakeShakedownGuard())
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "synthetic-only" }, EnvironmentUrl = "https://fixture.example.test" })
            .BuildServiceProvider());
    }
}
