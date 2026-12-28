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
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Services.Data;
using PPDS.Cli.Tests.Services.Data;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Models;
using PPDS.Dataverse.Progress;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Data;

/// <summary>
/// Issue 1705: <c>data update</c> and <c>data delete</c> write only while the records are as they were in the preview: with
/// <c>--reviewed</c> and the code of a <c>--dry-run</c>, and after a typed confirmation. The records are given with a file,
/// as when a query with a join selected them.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class ReviewedChangeCommandTests : IDisposable
{
    private readonly FakeFetchXmlDataverse _fake = new("account");
    private readonly List<Guid> _written = [];
    private bool _byFilter;
    private EnvironmentType? _type = EnvironmentType.Development;
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"ppds-reviewed-{Guid.NewGuid():N}.csv");

    public ReviewedChangeCommandTests()
    {
        foreach (var label in new[] { "a", "b", "c" }) _fake.Add(label, ("name", $"Account {label}"), ("description", "old"), ("accountnumber", "before"));
        WriteFile("new", "a", "b", "c");
    }

    public void Dispose() => File.Delete(_file);

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task UnchangedRecords_AreWrittenWithTheCode_InAnyOrderOfTheFile(string verb)
    {
        var code = await CodeAsync(verb);
        WriteFile("new", "c", "a", "b");

        var (exit, _, _) = await RunAsync(verb, null, "--reviewed", code);

        exit.Should().Be(ExitCodes.Success);
        _written.Should().BeEquivalentTo([_fake.IdOf("a"), _fake.IdOf("b"), _fake.IdOf("c")]);
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task ChangedAndDeletedRecords_AreNamed_AndNothingIsWritten(string verb)
    {
        var code = await CodeAsync(verb);
        var gone = _fake.IdOf("c");
        _fake.Set("b", "accountnumber", "a column the change does not write");
        _fake.Remove("c");

        var (exit, stdout, _) = await RunAsync(verb, null, "--reviewed", code, "-f", "json");
        var (_, _, stderr) = await RunAsync(verb, null, "--reviewed", code, "--force");

        exit.Should().Be(ExitCodes.PreconditionFailed);
        _written.Should().BeEmpty();
        using var output = JsonDocument.Parse(stdout);
        output.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be(ErrorCodes.Operation.SelectionChanged);
        output.RootElement.GetProperty("data").GetProperty("changedRecords").EnumerateArray()
            .Select(r => (r.GetProperty("recordId").GetGuid(), r.TryGetProperty("name", out var name) ? name.GetString() : null, r.GetProperty("found").GetBoolean()))
            .Should().Equal((_fake.IdOf("b"), "Account b", true), (gone, null, false));
        stderr.Should().Contain("At least 2 of the record(s) of 'account' changed after the preview. Nothing was changed.")
            .And.Contain($"  Account b ({_fake.IdOf("b")})").And.Contain($"  {gone}: no longer there").And.NotContain("Account a");
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task ARecordChangedWhileThePreviewIsRead_IsNotWritten(string verb)
    {
        var (exit, _, stderr) = await RunAsync(verb, () => _fake.Set("b", "description", "someone else's text"));

        exit.Should().Be(ExitCodes.PreconditionFailed);
        stderr.Should().Contain("1 of the 3 record(s) of 'account' changed after the preview.").And.Contain($"  Account b ({_fake.IdOf("b")})");
        _written.Should().BeEmpty();
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task ARecordDeletedWhileThePreviewIsRead_IsNamed_AndNothingIsWritten(string verb)
    {
        var id = _fake.IdOf("b");

        var (exit, _, stderr) = await RunAsync(verb, () => _fake.Remove("b"));

        exit.Should().Be(ExitCodes.PreconditionFailed);
        stderr.Should().Contain($"  Account b ({id}): no longer there");
        _written.Should().BeEmpty();
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task UnchangedRecords_AreWrittenAfterTheTypedConfirmation(string verb)
    {
        var (exit, _, _) = await RunAsync(verb, () => { });

        exit.Should().Be(ExitCodes.Success);
        _written.Should().HaveCount(3);
    }

    // #1712: the cap refuses the preview and the reviewed change too, with a file and with a filter.
    [Theory]
    [InlineData("update", false)]
    [InlineData("update", true)]
    [InlineData("delete", false)]
    [InlineData("delete", true)]
    public async Task MaxAffected_AlsoCapsTheDryRunAndTheReviewedChange(string verb, bool byFilter)
    {
        _byFilter = byFilter;
        var code = await CodeAsync(verb);

        foreach (var mode in new[] { new[] { "--dry-run" }, ["--reviewed", code] })
        {
            var (exit, stdout, stderr) = await RunAsync(verb, null, ["--max-affected", "2", .. mode]);

            exit.Should().Be(ExitCodes.ValidationError);
            (stdout + stderr).Should().Contain($"more than --max-affected 2. Nothing was {verb}d.").And.NotContain("Review code:");
            _written.Should().BeEmpty();
        }

        var (previewExit, _, preview) = await RunAsync(verb, null, "--max-affected", "3", "--dry-run");
        previewExit.Should().Be(ExitCodes.Success);
        preview.Should().Contain($"Review code: {code}");
        _written.Should().BeEmpty();

        (await RunAsync(verb, null, "--max-affected", "3", "--reviewed", code)).Exit.Should().Be(ExitCodes.Success);
        _written.Should().HaveCount(3);
    }

    [Theory]
    [InlineData("other value")]
    [InlineData("other environment")]
    [InlineData("other operation")]
    public async Task ACodeOfAnotherChange_IsRefused(string difference)
    {
        var code = await CodeAsync(difference == "other operation" ? "delete" : "update");
        if (difference == "other value") WriteFile("newer", "a", "b", "c");
        if (difference == "other environment") _fake.OrganizationId = Guid.NewGuid();

        var (exit, stdout, _) = await RunAsync("update", null, "--reviewed", code, "-f", "json");

        exit.Should().Be(ExitCodes.InvalidArguments);
        stdout.Should().Contain(ErrorCodes.Validation.InvalidValue).And.Contain("The review code is for another change");
        _written.Should().BeEmpty();
    }

    [Fact]
    public async Task APreviewedValueChangedWithoutANewRowVersion_IsNotOverwritten()
    {
        var code = await CodeAsync("update");
        _fake.SetInRelatedTable("b", "description", "someone else's text");

        var (exit, stdout, _) = await RunAsync("update", null, "--reviewed", code, "-f", "json");
        (await CodeAsync("update")).Should().NotBe(code);

        exit.Should().Be(ExitCodes.PreconditionFailed);
        stdout.Should().Contain(ErrorCodes.Operation.SelectionChanged).And.Contain("Which ones differ cannot be told");
        _written.Should().BeEmpty();
    }

    [Fact]
    public async Task APreviewedValueChangedWithoutANewRowVersionWhileThePreviewIsRead_IsNamed_AndNothingIsWritten()
    {
        var (exit, _, stderr) = await RunAsync("update", () => _fake.SetInRelatedTable("b", "description", "someone else's text"));

        exit.Should().Be(ExitCodes.PreconditionFailed);
        stderr.Should().Contain("1 of the 3 record(s) of 'account' changed after the preview.").And.Contain($"  Account b ({_fake.IdOf("b")})");
        _written.Should().BeEmpty();
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task AFileWithOtherRecords_IsRefused(string verb)
    {
        var code = await CodeAsync(verb);
        WriteFile("new", "a", "b");

        var (exit, stdout, _) = await RunAsync(verb, null, "--reviewed", code, "-f", "json");

        exit.Should().Be(ExitCodes.PreconditionFailed);
        stdout.Should().Contain(ErrorCodes.Operation.SelectionChanged).And.Contain("are not the ones of the preview");
        _written.Should().BeEmpty();
    }

    [Theory]
    [InlineData("update", 0)]
    [InlineData("update", 1)]
    [InlineData("update", 3)]
    [InlineData("delete", 0)]
    [InlineData("delete", 1)]
    [InlineData("delete", 3)]
    public async Task AFilterThatSelectsOtherRecords_IsRefused_AlsoWhenItSelectsNone(string verb, int noLongerMatching)
    {
        _byFilter = true;
        var code = await CodeAsync(verb);
        foreach (var label in new[] { "a", "b", "c" }.Take(noLongerMatching)) _fake.Set(label, "accountnumber", "after");

        var (exit, stdout, _) = await RunAsync(verb, null, "--reviewed", code, "-f", "json");

        exit.Should().Be(noLongerMatching == 0 ? ExitCodes.Success : ExitCodes.PreconditionFailed);
        _written.Should().HaveCount(noLongerMatching == 0 ? 3 : 0);
        if (noLongerMatching > 0)
            stdout.Should().Contain(ErrorCodes.Operation.SelectionChanged).And.Contain("are not the ones of the preview");
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task AFilterThatSelectsNothing_DoesNotAcceptTextThatIsNoCode(string verb)
    {
        _byFilter = true;
        foreach (var label in new[] { "a", "b", "c" }) _fake.Set(label, "accountnumber", "after");

        var (exit, stdout, _) = await RunAsync(verb, null, "--reviewed", "nonsense", "-f", "json");
        var (exitWithoutCode, _, _) = await RunAsync(verb, null, "--force", "-f", "json");

        exit.Should().Be(ExitCodes.InvalidArguments);
        stdout.Should().Contain("is not a review code");
        exitWithoutCode.Should().Be(ExitCodes.Success, "without a code there is nothing to compare");
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("update-0123456789abcdef-1f")]
    public async Task TextThatIsNoCode_IsRefused(string text)
    {
        var (exit, stdout, _) = await RunAsync("update", null, "--reviewed", text, "-f", "json");

        exit.Should().Be(ExitCodes.InvalidArguments);
        stdout.Should().Contain("is not a review code");
        _written.Should().BeEmpty();
    }

    [Fact]
    public async Task WhenTheRecordsCannotBeReadAgain_NothingIsWritten()
    {
        var code = await CodeAsync("update");
        _fake.ReadByIdFailure = new InvalidOperationException("Timed out.");

        var (exit, _, stderr) = await RunAsync("update", null, "--reviewed", code);

        exit.Should().Be(ExitCodes.Failure);
        stderr.Should().Contain("it is not known whether they changed after the preview: Timed out. Nothing was changed.");
        _written.Should().BeEmpty();
    }

    [Fact]
    public async Task DeletePreview_ShowsNames_AndGivesNoCodeWhenARecordIsMissing()
    {
        var missing = Guid.NewGuid();
        File.AppendAllText(_file, $"{missing},new\n");

        var (exit, _, stderr) = await RunAsync("delete", null, "--dry-run");
        var (_, stdout, _) = await RunAsync("delete", null, "--dry-run", "-f", "json");

        exit.Should().Be(ExitCodes.Success);
        stderr.Should().Contain($"  Account a ({_fake.IdOf("a")})").And.Contain($"  {missing}: does not exist or cannot be read")
            .And.Contain("No review code: 1 of the 4 record(s) do not exist or cannot be read.");
        using var output = JsonDocument.Parse(stdout);
        output.RootElement.GetProperty("data").TryGetProperty("reviewCode", out _).Should().BeFalse();
        output.RootElement.GetProperty("data").GetProperty("noReviewCodeReason").GetString().Should().StartWith("1 of the 4");
        output.RootElement.GetProperty("data").GetProperty("records")[3].GetProperty("found").GetBoolean().Should().BeFalse();
        output.RootElement.GetProperty("data").GetProperty("records")[0].GetProperty("name").GetString().Should().Be("Account a");
    }

    [Fact]
    public async Task ATableWithoutRowVersions_GivesNoCode()
    {
        _fake.GivesVersions = false;

        var (exit, _, stderr) = await RunAsync("update", null, "--dry-run");

        exit.Should().Be(ExitCodes.Success);
        stderr.Should().Contain("No review code: Dataverse gives no row version for this table");
    }

    [Fact]
    public async Task ManyRecords_AreReadInParts_AndAllCompared()
    {
        var labels = Enumerable.Range(0, 1001).Select(i => $"r{i}").ToArray();
        foreach (var label in labels) _fake.Add(label, ("name", label), ("description", "old"));
        WriteFile("new", labels);
        var code = await CodeAsync("update");
        _fake.ReadsById.Select(ids => ids.Count).Should().Equal(500, 500, 1);
        _fake.Set("r1000", "description", "changed");

        var (_, _, stderr) = await RunAsync("update", null, "--reviewed", code);

        stderr.Should().Contain("At least 1 of the record(s)").And.Contain("  r1000 (");
        _written.Should().BeEmpty();
    }

    [Fact]
    public void TheDeleteHelp_SaysThatAValueKeptInAnotherTableIsNotCompared()
    {
        static string? Help(System.CommandLine.Command command) => command.Options.Single(o => o.Name == "--reviewed").Description;

        Help(DeleteCommand.Create()).Should().Contain("such as the address of an account");
        Help(UpdateCommand.Create()).Should().NotContain("the address of an account", "an update compares the values it writes");
    }

    [Theory]
    [InlineData("--reviewed", "x", "--dry-run")]
    [InlineData("--reviewed", "")]
    public void ReviewedWithADryRunOrWithoutACode_IsAnArgumentError(params string[] args)
    {
        UpdateCommand.Create().Parse(["--entity", "account", "--file", _file, .. args]).Errors.Should().NotBeEmpty();
        DeleteCommand.Create().Parse(["--entity", "account", "--file", _file, .. args]).Errors.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task AChangeThatNobodyCanConfirm_ExitsWithConfirmationRequired(string verb)
    {
        var (exit, stdout, _) = await RunAsync(verb, null, "-f", "json");

        exit.Should().Be(ExitCodes.ConfirmationRequired);
        stdout.Should().Contain("--force");
        _written.Should().BeEmpty();
    }

    // #1015: the dry run shows the environment next to the code, so the code confirms it. --force says nothing about it.
    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task AProtectedEnvironment_IsConfirmedByTheCodeOrItsAddress_NotByForce(string verb)
    {
        _type = null;
        var code = await CodeAsync(verb);

        var (forced, _, refusal) = await RunAsync(verb, null, "--force");
        forced.Should().Be(ExitCodes.ConfirmationRequired);
        refusal.Should().Contain($"--confirm-env {TestEnvironmentConfirmation.Url}");
        _written.Should().BeEmpty();

        (await RunAsync(verb, null, "--reviewed", code)).Exit.Should().Be(ExitCodes.Success);
        _written.Should().HaveCount(3);

        (await RunAsync(verb, null, "--force", "--confirm-env", TestEnvironmentConfirmation.Url)).Exit.Should().Be(ExitCodes.Success);
        _written.Should().HaveCount(6);
    }

    // The code counts as the confirmation before it is compared, so the comparison has to stop a code from elsewhere.
    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task ACodeOfAnotherEnvironment_DoesNotOpenAProtectedOne(string verb)
    {
        var code = await CodeAsync(verb);
        _type = EnvironmentType.Production;
        _fake.OrganizationId = Guid.NewGuid();

        var (exit, _, stderr) = await RunAsync(verb, null, "--reviewed", code);

        exit.Should().Be(ExitCodes.InvalidArguments);
        stderr.Should().Contain("The review code is for another change");
        _written.Should().BeEmpty();
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task TheCode_DoesNotOverrideAnotherConfirmedAddress(string verb)
    {
        _type = EnvironmentType.Production;
        var code = await CodeAsync(verb);

        var (exit, _, stderr) = await RunAsync(verb, null, "--reviewed", code, "--confirm-env", "https://other.crm.dynamics.com");

        exit.Should().NotBe(ExitCodes.Success);
        stderr.Should().Contain("does not match the resolved target");
        _written.Should().BeEmpty();
    }

    [Theory]
    [InlineData("update", EnvironmentType.Production, "Production", true)]
    [InlineData("delete", null, "Unknown", true)]
    [InlineData("update", EnvironmentType.Development, "Development", false)]
    public async Task ADryRun_ShowsTheEnvironmentNextToTheCode_AndWhatTheWriteNeeds(
        string verb, EnvironmentType? type, string shownType, bool protectedTarget)
    {
        _type = type;

        var (exit, _, stderr) = await RunAsync(verb, null, "--dry-run");
        var (_, stdout, _) = await RunAsync(verb, null, "--dry-run", "-f", "json");

        exit.Should().Be(ExitCodes.Success);
        stderr.Should().Contain($"Environment: {TestEnvironmentConfirmation.Url} (type: {shownType}, ");
        stderr.Contains($"--confirm-env {TestEnvironmentConfirmation.Url}", StringComparison.Ordinal).Should().Be(protectedTarget);
        using var output = JsonDocument.Parse(stdout);
        var environment = output.RootElement.GetProperty("data").GetProperty("environment");
        environment.GetProperty("url").GetString().Should().Be(TestEnvironmentConfirmation.Url);
        environment.GetProperty("type").GetString().Should().Be(shownType);
        environment.GetProperty("needsConfirmation").GetBoolean().Should().Be(protectedTarget);
        _written.Should().BeEmpty();
    }

    private void WriteFile(string value, params string[] labels) =>
        File.WriteAllLines(_file, ["accountid,description", .. labels.Select(l => $"{_fake.IdOf(l)},{value}")]);

    private async Task<string> CodeAsync(string verb)
    {
        var (exit, stdout, _) = await RunAsync(verb, null, "--dry-run", "-f", "json");
        exit.Should().Be(ExitCodes.Success);
        using var output = JsonDocument.Parse(stdout);
        return output.RootElement.GetProperty("data").GetProperty("reviewCode").GetString()!;
    }

    /// <summary>Runs the command on the file, or on a filter when <see cref="_byFilter"/> is set. With <paramref name="whileAsked"/> the person confirms, after it has run.</summary>
    private async Task<(int Exit, string Stdout, string Stderr)> RunAsync(string verb, Action? whileAsked, params string[] args)
    {
        var (oldOut, oldError, oldIn, oldRedirected) = (Console.Out, Console.Error, Console.In, DataCommandGroup.IsInputRedirected);
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            Console.SetIn(new Confirmation($"{verb} 3", whileAsked));
            DataCommandGroup.IsInputRedirected = () => whileAsked == null;
            var command = verb == "delete" ? DeleteCommand.Create(Provider) : UpdateCommand.Create(Provider);
            string[] input = !_byFilter ? ["--file", _file]
                : verb == "delete" ? ["--filter", "accountnumber = 'before'"]
                : ["--filter", "accountnumber = 'before'", "--set", "description=new"];
            var parsed = command.Parse(["--entity", "account", .. input, .. args]);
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

    private sealed class Confirmation(string answer, Action? asked) : StringReader(answer)
    {
        public override string? ReadLine()
        {
            asked?.Invoke();
            return base.ReadLine();
        }
    }

    private Task<ServiceProvider> Provider(string? profile, string? environment, GlobalOptionValues options, CancellationToken ct)
    {
        BulkOperationResult Written(IEnumerable<Guid> ids)
        {
            _written.AddRange(ids);
            return new BulkOperationResult { SuccessCount = _written.Count };
        }

        var bulk = new Mock<IBulkOperationExecutor>(MockBehavior.Strict);
        bulk.Setup(b => b.DeleteMultipleAsync("account", It.IsAny<IEnumerable<Guid>>(), It.IsAny<BulkOperationOptions?>(),
                It.IsAny<DataverseClientOptions?>(), It.IsAny<IProgress<ProgressSnapshot>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Guid> ids, BulkOperationOptions? _, DataverseClientOptions? _,
                IProgress<ProgressSnapshot>? _, CancellationToken _) => Written(ids));
        bulk.Setup(b => b.UpdateMultipleAsync("account", It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions?>(),
                It.IsAny<DataverseClientOptions?>(), It.IsAny<IProgress<ProgressSnapshot>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> records, BulkOperationOptions? _, DataverseClientOptions? _,
                IProgress<ProgressSnapshot>? _, CancellationToken _) => Written(records.Select(r => r.Id)));
        var metadata = new Mock<IMetadataQueryService>();
        metadata.Setup(m => m.GetEntityAsync("account", false, false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityMetadataDto { LogicalName = "account", SchemaName = "Account", DisplayName = "Account", PrimaryIdAttribute = "accountid" });
        return Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation(_type)
            .AddSingleton<IDataQueryService>(new DataQueryService(
                _fake.CreatePool(), FilterTestColumns.Provider(), NullLogger<DataQueryService>.Instance))
            .AddSingleton<IDataUpdateValueService>(new DataUpdateValueService(
                ColumnValueTestSupport.PoolWithColumns("account", ColumnValueTestSupport.Text("description")).Object))
            .AddSingleton<IRecordIdFileService>(new RecordIdFileService(metadata.Object, NullLogger<RecordIdFileService>.Instance))
            .AddSingleton(bulk.Object)
            .AddSingleton<IShakedownGuard>(new InactiveFakeShakedownGuard())
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "synthetic-only" }, EnvironmentUrl = "https://fixture.example.test" })
            .BuildServiceProvider());
    }
}
