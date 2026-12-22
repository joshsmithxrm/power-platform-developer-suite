using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.PluginTraces;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.PluginTraces;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Services.PluginTraces;

/// <summary>
/// Issues 1823 and 1939: a filter delete whose filter adds no condition that can restrict which traces
/// match would delete every plug-in trace. The service refuses it with a validation error before
/// anything is read; deleting every trace stays the separate <see cref="IPluginTraceService.DeleteAllAsync"/>.
/// Faked trace table, injected clock, no network.
/// </summary>
[Trait("Category", "Unit")]
public class PluginTraceDeleteFilterGuardTests
{
    internal static readonly DateTime Now = new(2026, 11, 25, 5, 38, 27, DateTimeKind.Utc);
    internal static readonly Guid Correlation = new("7d5b0f7e-0d5c-4bb1-9a7e-0c7f1f9d2a11");

    /// <summary>
    /// Four traces: two Contoso, two Fabrikam; two synchronous, two asynchronous. Of the two without an exception,
    /// one has null and one the empty string that Dataverse stores (#2364).
    /// </summary>
    internal static FakeTraceRow[] FourTraces() =>
    [
        new("Contoso.Plugins.AccountCreate", Now.AddHours(-2), "Create", "account", Mode: 0, DurationMs: 50),
        new("Contoso.Plugins.ContactUpdate", Now.AddHours(-1), "Update", "contact", Mode: 1, DurationMs: 500,
            ExceptionDetails: "boom", CorrelationId: Correlation),
        new("Fabrikam.Audit", Now.AddMinutes(-30), "Create", "account", Mode: 0, DurationMs: 5, ExceptionDetails: ""),
        new("Fabrikam.Sync", Now.AddDays(-10), "Delete", "lead", Mode: 1, ExceptionDetails: "err"),
    ];

    public static TheoryData<string> FiltersThatRestrictNothing() => new()
    {
        "no value",
        "empty type name",
        "whitespace type name",
        "tab message name",
        "whitespace primary entity",
        "every text value blank",
        "an order and nothing else",
        "a minimum duration of 0",
        "a minimum duration below 0",
        "a minimum depth of 1",
        "an end date in the future",
        "an end date at the current time",
    };

    private static PluginTraceFilter Filter(string name) => name switch
    {
        "no value" => new PluginTraceFilter(),
        "empty type name" => new PluginTraceFilter { TypeName = "" },
        "whitespace type name" => new PluginTraceFilter { TypeName = "   " },
        "tab message name" => new PluginTraceFilter { MessageName = "\t" },
        "whitespace primary entity" => new PluginTraceFilter { PrimaryEntity = " " },
        "every text value blank" => new PluginTraceFilter { TypeName = "", MessageName = " ", PrimaryEntity = "\n" },
        "an order and nothing else" => new PluginTraceFilter { OrderBy = "createdon asc" },
        "a minimum duration of 0" => new PluginTraceFilter { MinDurationMs = 0 },
        "a minimum duration below 0" => new PluginTraceFilter { MinDurationMs = -1 },
        "a minimum depth of 1" => new PluginTraceFilter { MinDepth = 1 },
        "an end date in the future" => new PluginTraceFilter { CreatedBefore = Now.AddDays(1) },
        "an end date at the current time" => new PluginTraceFilter { CreatedBefore = Now },
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [MemberData(nameof(FiltersThatRestrictNothing))]
    public async Task DeleteByFilterAsync_AFilterThatRestrictsNothing_IsRefused_AndNothingIsReadOrDeleted(string filter)
    {
        var table = new PluginTraceTableFake(FourTraces());
        var service = table.CreateService(new TestClock(Now));

        var act = () => service.DeleteByFilterAsync(Filter(filter));

        var ex = (await act.Should().ThrowAsync<PpdsValidationException>()).Which;
        ex.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
        ex.Errors.Should().ContainSingle().Which.Field.Should().Be("filter");
        ex.UserMessage.Should().Contain("restrict");
        table.ClientsTaken.Should().Be(0);
        table.DeleteRequests.Should().Be(0);
        table.OtherClientCalls.Should().BeEmpty();
        table.Remaining.Should().Be(4);
    }

    /// <summary>Wildcards, characters Dataverse ignores (U+FEFF, Ethiopic, Khmer), and letters it compares (Cyrillic).</summary>
    [Theory]
    [MemberData(nameof(NamesThatMayNotCount))]
    public async Task DeleteByFilterAsync_ANameWithoutALetterFromAToZOrADigit_IsRefusedNamingItAndTheWayOut(
        string field, string value, bool besideAnotherFilter)
    {
        var filter = new PluginTraceFilter
        {
            HasException = besideAnotherFilter ? true : null,
            TypeName = field == "typeName" ? value : null,
            MessageName = field == "messageName" ? value : null,
            PrimaryEntity = field == "primaryEntity" ? value : null,
        };
        var table = new PluginTraceTableFake(FourTraces());

        var act = () => table.CreateService(new TestClock(Now)).DeleteByFilterAsync(filter);

        var ex = (await act.Should().ThrowAsync<PpdsValidationException>()).Which;
        ex.Errors.Should().ContainSingle().Which.Field.Should().Be(field);
        ex.UserMessage.Should().Contain($"'{field}' needs at least one letter from A to Z or a digit")
            .And.Contain(field == "typeName" ? "the whole type text that the trace list shows" : "by their IDs");
        table.ClientsTaken.Should().Be(0);
        table.Remaining.Should().Be(4);
    }

    public static TheoryData<string, string, bool> NamesThatMayNotCount()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var field in new[] { "typeName", "messageName", "primaryEntity" })
            foreach (var value in new[] { "%", "_", "% _ %", "\uFEFF\u2060", "\u1200\u1780", "\u041A\u043E\u043D\u0442.\u0421\u0447\u0435\u0442" })
                foreach (var beside in new[] { false, true })
                    data.Add(field, value, beside);
        return data;
    }

    [Theory]
    [InlineData("\u041A\u043E\u043D\u0442.\u0421\u0447\u0435\u0442, \u041A\u043E\u043D\u0442, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null")]
    [InlineData("\u041A\u043E\u043D\u0442.\u0421\u0447\u0435\u04422")]
    public async Task DeleteByFilterAsync_ANameWithOneSuchCharacter_IsAccepted(string typeName)
    {
        var table = new PluginTraceTableFake([.. FourTraces(), new(typeName, Now.AddHours(-3))]);

        var deleted = await table.CreateService(new TestClock(Now)).DeleteByFilterAsync(new PluginTraceFilter { TypeName = typeName });

        deleted.Should().Be(1);
        table.Remaining.Should().Be(4);
    }

    [Theory]
    [InlineData("CreatedAfter", DateTimeKind.Unspecified)]
    [InlineData("CreatedAfter", DateTimeKind.Local)]
    [InlineData("CreatedBefore", DateTimeKind.Unspecified)]
    [InlineData("CreatedBefore", DateTimeKind.Local)]
    public async Task DeleteByFilterAsync_ADateThatIsNotUtc_IsRefusedNamingTheField(string field, DateTimeKind kind)
    {
        var table = new PluginTraceTableFake(FourTraces());
        var service = table.CreateService(new TestClock(Now));
        var date = DateTime.SpecifyKind(Now.AddHours(-3), kind);
        var filter = field == "CreatedAfter"
            ? new PluginTraceFilter { TypeName = "Contoso", CreatedAfter = date }
            : new PluginTraceFilter { TypeName = "Contoso", CreatedBefore = date };

        var act = () => service.DeleteByFilterAsync(filter);

        var ex = (await act.Should().ThrowAsync<PpdsValidationException>()).Which;
        ex.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
        ex.Errors.Should().ContainSingle().Which.Field.Should().Be(field);
        table.ClientsTaken.Should().Be(0);
        table.DeleteRequests.Should().Be(0);
        table.Remaining.Should().Be(4);
    }

    public static TheoryData<string, string[]> FiltersThatRestrict() => new()
    {
        { "type name", ["Contoso.Plugins.AccountCreate"] },
        { "empty type name with a mode", ["Contoso.Plugins.AccountCreate", "Fabrikam.Audit"] },
        { "asynchronous mode", ["Contoso.Plugins.ContactUpdate", "Fabrikam.Sync"] },
        { "with an exception", ["Contoso.Plugins.ContactUpdate", "Fabrikam.Sync"] },
        { "without an exception", ["Contoso.Plugins.AccountCreate", "Fabrikam.Audit"] },
        { "correlation id", ["Contoso.Plugins.ContactUpdate"] },
        { "minimum duration of 100", ["Contoso.Plugins.ContactUpdate"] },
        { "end date a day ago", ["Fabrikam.Sync"] },
        { "start date 90 minutes ago", ["Contoso.Plugins.ContactUpdate", "Fabrikam.Audit"] },
    };

    private static PluginTraceFilter Restricting(string name) => name switch
    {
        "type name" => new PluginTraceFilter { TypeName = "Contoso.Plugins.AccountCreate" },
        "empty type name with a mode" => new PluginTraceFilter { TypeName = "", Mode = PluginTraceMode.Synchronous },
        "asynchronous mode" => new PluginTraceFilter { Mode = PluginTraceMode.Asynchronous },
        "with an exception" => new PluginTraceFilter { HasException = true },
        "without an exception" => new PluginTraceFilter { HasException = false },
        "correlation id" => new PluginTraceFilter { CorrelationId = Correlation },
        "minimum duration of 100" => new PluginTraceFilter { MinDurationMs = 100 },
        "end date a day ago" => new PluginTraceFilter { CreatedBefore = Now.AddDays(-1) },
        "start date 90 minutes ago" => new PluginTraceFilter { CreatedAfter = Now.AddMinutes(-90) },
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [MemberData(nameof(FiltersThatRestrict))]
    public async Task DeleteByFilterAsync_AFilterThatRestricts_DeletesOnlyTheMatchingTraces(string filter, string[] deleted)
    {
        var table = new PluginTraceTableFake(FourTraces());
        var service = table.CreateService(new TestClock(Now));
        var before = table.Rows;

        var count = await service.DeleteByFilterAsync(Restricting(filter));

        count.Should().Be(deleted.Length);
        before.Where(r => table.Deleted.Contains(r.Id)).Select(r => r.TypeName)
            .Should().BeEquivalentTo(deleted);
        table.Remaining.Should().Be(4 - deleted.Length);
        table.OtherClientCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteAllAsync_TheExplicitDeleteAll_StillDeletesEveryTrace()
    {
        var table = new PluginTraceTableFake(FourTraces());
        var service = table.CreateService(new TestClock(Now));

        var count = await service.DeleteAllAsync();

        count.Should().Be(4);
        table.Remaining.Should().Be(0);
        table.OtherClientCalls.Should().BeEmpty();
    }
}

/// <summary>
/// The CLI's explicit delete-all (<c>plugintraces delete --all --force</c>) is unchanged by the filter
/// guard: it still deletes every trace. The console is captured.
/// </summary>
[Collection(nameof(ConsoleCaptureCollection))]
[Trait("Category", "Unit")]
public sealed class DeleteCommandAllTests
{
    [Fact]
    public async Task AllWithForce_StillDeletesEveryTrace()
    {
        var table = new PluginTraceTableFake(PluginTraceDeleteFilterGuardTests.FourTraces());
        var service = table.CreateService(new TestClock(PluginTraceDeleteFilterGuardTests.Now));
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var oldOut = Console.Out;
        var oldErr = Console.Error;
        Console.SetOut(stdout);
        Console.SetError(stderr);
        int exit;
        try
        {
            exit = await DeleteCommand.ExecuteAsync(
                traceId: null, ids: null, olderThan: null, all: true, dryRun: false, force: true,
                profile: null, environment: null,
                new GlobalOptionValues { OutputFormat = OutputFormat.Json },
                CancellationToken.None,
                connect: _ => Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation()
                    .AddSingleton<IPluginTraceService>(service)
                    .AddSingleton(new ResolvedConnectionInfo
                    {
                        Profile = new AuthProfile { Name = "test" },
                        EnvironmentUrl = "https://example.invalid",
                    })
                    .BuildServiceProvider()),
                clock: new TestClock(PluginTraceDeleteFilterGuardTests.Now),
                inputRedirected: true,
                readLine: () => throw new InvalidOperationException("no answer expected"));
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
        }

        exit.Should().Be(ExitCodes.Success, stderr.ToString());
        table.Remaining.Should().Be(0);
        table.DeleteRequests.Should().Be(4);
        table.OtherClientCalls.Should().BeEmpty();
    }
}
