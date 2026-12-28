using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Data;
using PPDS.Cli.Tests.Services.Data;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Metadata.Models;
using PPDS.Dataverse.Progress;
using PPDS.Dataverse.Security;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Data;

/// <summary>
/// <c>data create</c> (#2645) sends one record with the values of <c>--set</c>, returns its id, and has the questions and
/// exit codes of <c>data update</c>.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class CreateCommandTests
{
    private static readonly Guid NewId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid Target = Guid.Parse("8b0f6c2e-3c1d-4a5b-9e7f-0123456789ab");

    private readonly List<Entity> _sent = [];
    private BulkOperationOptions? _options;
    private IBulkOperationExecutor? _executor;
    private Func<BulkOperationResult> _answer = () => new BulkOperationResult { SuccessCount = 1, CreatedIds = [NewId] };

    [Fact]
    public async Task TheRecord_IsSentWithTypedValues_AndOnlyItsIdIsOnStdout()
    {
        var (exit, stdout, stderr) = await RunAsync(null, "--force", "--set",
            $"Name=\"Smith, Jr\",industrycode=2,CustomerId=contact:{Target}", "--bypass-plugins", "sync", "--bypass-flows");

        exit.Should().Be(ExitCodes.Success);
        stdout.Trim().Should().Be(NewId.ToString());
        stderr.Should().Contain("Created 1 record in 'account'.");
        var record = _sent.Should().ContainSingle().Subject;
        record.LogicalName.Should().Be("account");
        record.Id.Should().Be(Guid.Empty);
        record.Attributes.Keys.Should().Equal("name", "industrycode", "customerid");
        record["name"].Should().Be("Smith, Jr");
        record["industrycode"].Should().Be(new OptionSetValue(2));
        record["customerid"].Should().Be(new EntityReference("contact", Target));
        _options!.BypassCustomLogic.Should().Be(CustomLogicBypass.Synchronous);
        _options.BypassPowerAutomateFlows.Should().BeTrue();
    }

    [Fact]
    public async Task Json_GivesTheId()
    {
        var (exit, stdout, _) = await RunAsync(null, "--force", "--set", "name=Contoso", "--output-format", "json");

        exit.Should().Be(ExitCodes.Success);
        using var output = JsonDocument.Parse(stdout);
        output.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
        var data = output.RootElement.GetProperty("data");
        data.GetProperty("recordId").GetGuid().Should().Be(NewId);
        data.GetProperty("createdCount").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task DryRun_ShowsTheRecord_AndCreatesNothing()
    {
        string[] args = ["--dry-run", "--set", $"name=Contoso,industrycode=2,customerid=account:{Target},description=null"];

        var (exit, stdout, stderr) = await RunAsync(null, args);

        exit.Should().Be(ExitCodes.Success);
        stdout.Should().BeEmpty();
        stderr.Split('\n').Select(l => l.Trim()).Should().Contain([
            "Record to create in 'account':", "name: \"Contoso\"", "industrycode: Finance (2)", $"customerid: account:{Target}",
            "description: (empty)", "[Dry-Run] No record created."
        ]);

        var (_, json, _) = await RunAsync(null, [.. args, "--output-format", "json"]);
        using var output = JsonDocument.Parse(json);
        var data = output.RootElement.GetProperty("data");
        data.GetProperty("dryRun").GetBoolean().Should().BeTrue();
        data.GetProperty("environment").GetProperty("url").GetString().Should().NotBeNullOrEmpty();
        data.TryGetProperty("recordId", out _).Should().BeFalse();
        data.GetProperty("values")[1].GetProperty("label").GetString().Should().Be("Finance");
        data.GetProperty("values")[2].GetProperty("table").GetString().Should().Be("account");
        _sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData("create 1", 1)]
    [InlineData("create", 0)]
    [InlineData("", 0)]
    public async Task WithoutForce_TheRecordIsShownAndTheAnswerDecides(string answer, int created)
    {
        var (exit, stdout, stderr) = await RunAsync(answer, "--set", "name=Contoso");

        exit.Should().Be(ExitCodes.Success);
        stderr.Should().Contain("name: \"Contoso\"").And.Contain("Type 'create 1' to confirm");
        _sent.Should().HaveCount(created);
        stdout.Trim().Should().Be(created == 1 ? NewId.ToString() : "");
        stderr.Contains("Cancelled.").Should().Be(created == 0);
    }

    [Fact]
    public async Task WithoutForce_AndNobodyToAsk_NothingIsCreated()
    {
        var (exit, _, stderr) = await RunAsync(null, "--set", "name=Contoso");

        exit.Should().Be(ExitCodes.ConfirmationRequired);
        stderr.Should().Contain("--force");
        _sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData("nosuchcolumn=1", "'nosuchcolumn' is not a column of the table.")]
    [InlineData("name=a,customerid=8b0f6c2e-3c1d-4a5b-9e7f-0123456789ab", "customerid=account:<GUID>")]
    public async Task AValueThatIsNotExact_IsRefusedBeforeAnythingIsSent(string set, string reason)
    {
        var (exit, _, stderr) = await RunAsync(null, "--force", "--set", set);

        exit.Should().Be(ExitCodes.InvalidArguments);
        stderr.Should().Contain(reason);
        _sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, ExitCodes.PartialSuccess, "The record was not created: No.", "Data.RowRefused")]
    [InlineData(true, ExitCodes.Incomplete, "the record may exist", "Data.WriteUnconfirmed")]
    public async Task AFailure_HasTheExitCodeOfAnUpdate_AndNoId(bool unconfirmed, int expected, string text, string code)
    {
        _answer = () => new BulkOperationResult
        {
            FailureCount = 1,
            Errors = [new BulkOperationError { Message = "No.", IsUnconfirmed = unconfirmed }]
        };

        var (exit, stdout, stderr) = await RunAsync(null, "--force", "--set", "name=Contoso");
        exit.Should().Be(expected);
        stdout.Should().BeEmpty();
        stderr.Should().Contain(text);

        var (_, json, _) = await RunAsync(null, "--force", "--set", "name=Contoso", "--output-format", "json");
        using var output = JsonDocument.Parse(json);
        output.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
        var data = output.RootElement.GetProperty("data");
        data.TryGetProperty("recordId", out _).Should().BeFalse();
        data.GetProperty(unconfirmed ? "unconfirmedCount" : "failedCount").GetInt32().Should().Be(1);
        data.GetProperty("errors")[0].GetProperty("errorCode").GetString().Should().Be(code);
    }

    [Fact]
    public async Task ASuccessWithoutAnId_IsNotReportedAsCreated()
    {
        _answer = () => new BulkOperationResult { CreatedIds = [] };

        var (exit, stdout, stderr) = await RunAsync(null, "--force", "--set", "name=Contoso");

        exit.Should().Be(ErrorExitCodes.Of(ErrorCodes.Operation.WriteNotConfirmed)).And.NotBe(ExitCodes.Success);
        stdout.Should().BeEmpty();
        stderr.Should().Contain("returned no ID");
    }

    /// <summary>Such as task and team.</summary>
    [Fact]
    public async Task ATableWithoutCreateMultiple_GetsTheRecordInASingleCreate()
    {
        var fake = new FakeBulkDataverse { NoBulkMessageText = "CreateMultiple is not enabled on the entity account" };
        _executor = fake.CreateExecutor();

        var (exit, stdout, stderr) = await RunAsync(null, "--force", "--set", "name=Contoso");

        exit.Should().Be(ExitCodes.Success, stderr);
        Guid.Parse(stdout.Trim()).Should().NotBe(Guid.Empty);
        fake.WrittenNames.Should().Equal("Contoso");
    }

    [Fact]
    public async Task ACancelledCreate_IsNotReportedAsDone()
    {
        _answer = () => new BulkOperationResult { NotAttemptedCount = 1, WasCancelled = true };

        var (exit, stdout, stderr) = await RunAsync(null, "--force", "--set", "name=Contoso");

        exit.Should().Be(ExitCodes.Failure);
        stdout.Should().BeEmpty();
        stderr.Should().Contain("Create cancelled.");
    }

    [Fact]
    public async Task ALostSignIn_SaysThatNothingWasCreated()
    {
        _answer = () => throw new DataverseConnectionException("one", "Sign-in failed.", new InvalidOperationException())
        {
            PartialResult = new BulkOperationResult { NotAttemptedCount = 1 }
        };

        var (exit, _, stderr) = await RunAsync(null, "--force", "--set", "name=Contoso");

        exit.Should().NotBe(ExitCodes.Success);
        stderr.Should().Contain("Created: 0").And.Contain("Not attempted: 1");
    }

    [Theory]
    [InlineData("--entity", "account")]
    [InlineData("--set", "name=x")]
    [InlineData("--entity", "account", "--set", " ")]
    [InlineData("--entity", "my table", "--set", "name=x")]
    public void MissingInput_IsRefused(params string[] args) =>
        CreateCommand.Create().Parse(args).Errors.Should().NotBeEmpty();

    private async Task<(int Exit, string Stdout, string Stderr)> RunAsync(string? answer, params string[] args)
    {
        var (oldOut, oldError, oldIn, oldRedirected) = (Console.Out, Console.Error, Console.In, DataCommandGroup.IsInputRedirected);
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            Console.SetIn(new StringReader(answer ?? ""));
            DataCommandGroup.IsInputRedirected = () => answer == null;
            var parsed = CreateCommand.Create(Provider).Parse(["--entity", "account", .. args]);
            Assert.Empty(parsed.Errors); // Fluent Assertions writes a notice to stdout at its first use.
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
        bulk.Setup(b => b.CreateMultipleAsync("account", It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions?>(),
                It.IsAny<DataverseClientOptions?>(), It.IsAny<IProgress<ProgressSnapshot>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> records, BulkOperationOptions? sent, DataverseClientOptions? _,
                IProgress<ProgressSnapshot>? _, CancellationToken _) =>
            {
                _sent.AddRange(records);
                _options = sent;
                return _answer();
            });

        var columns = FilterTestColumns.Account().Where(c => c.LogicalName != "industrycode").Append(
            FilterTestColumns.Column("industrycode", "Picklist", b => b.Options =
                [new OptionValueDto { Value = 1, Label = "Retail" }, new OptionValueDto { Value = 2, Label = "Finance" }])).ToList();
        var pool = ColumnValueTestSupport.PoolWithColumns("account",
            ColumnValueTestSupport.Text("name"), ColumnValueTestSupport.Text("description"),
            ColumnValueTestSupport.Choice("industrycode", 1, 2), ColumnValueTestSupport.Lookup("customerid", "account", "contact"));
        return Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation()
            .AddSingleton<IDataQueryService>(new DataQueryService(
                pool.Object, FilterTestColumns.Provider(columns), NullLogger<DataQueryService>.Instance))
            .AddSingleton<IDataUpdateValueService>(new DataUpdateValueService(pool.Object))
            .AddSingleton(_executor ?? bulk.Object)
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "synthetic-only" }, EnvironmentUrl = "https://fixture.example.test" })
            .BuildServiceProvider());
    }
}
