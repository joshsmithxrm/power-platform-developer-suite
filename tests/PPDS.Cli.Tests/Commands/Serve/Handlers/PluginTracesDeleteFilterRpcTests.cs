using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.PluginTraces;
using PPDS.Cli.Tests.Services.PluginTraces;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Serve.Handlers;

/// <summary>
/// Issues 1939 and 1823: <c>pluginTraces/delete</c> with a filter. A filter value that cannot be read
/// refuses the request naming the field (it used to be dropped, leaving an empty filter that deleted
/// every trace); a filter that restricts nothing is refused; a date must carry <c>Z</c> or an offset,
/// and the instant written is the one queried. The daemon's service is the real trace service over a
/// faked trace table: no network, nothing signed in.
/// </summary>
[Trait("Category", "Unit")]
public sealed partial class PluginTracesDeleteFilterRpcTests
{
    private const string Url = "https://offline.invalid";

    // ─── A value that cannot be read: refused before connecting, naming the field ──

    [Theory]
    [InlineData("startDate", "yesterday")]
    [InlineData("startDate", "2026-11-25T10:00:00")]        // no offset
    [InlineData("startDate", "2026-11-25")]                 // a date only
    [InlineData("startDate", "2026-11-25T10:00:00+0530")]   // offset without its colon
    [InlineData("startDate", "25/11/2026 10:00:00Z")]
    [InlineData("endDate", "not a date")]
    [InlineData("endDate", "2026-11-25T10:00:00")]          // no offset
    [InlineData("endDate", "2026-11-25")]                   // a date only
    [InlineData("endDate", "2026-13-45T10:00:00Z")]
    [InlineData("startDate", "2026-11-25T04:00Z")]                  // no seconds
    [InlineData("startDate", " 2026-11-25T04:00:00Z")]              // nothing around it
    [InlineData("startDate", "2026-11-25T04:00:00Z ")]
    [InlineData("startDate", "2026-11-25T04:00:00Z\n")]
    [InlineData("startDate", "2026-11-25t04:00:00z")]               // lower-case T and Z
    [InlineData("startDate", "2026-11-25 04:00:00Z")]               // a space for the T
    [InlineData("startDate", "2026-11-25T04:00:00.12345678Z")]      // more than 7 fraction digits
    [InlineData("startDate", "2026-11-25T04:00:00+05")]             // offset without minutes
    [InlineData("startDate", "2026-11-25T04:00:00+15:00")]          // offset out of range
    [InlineData("startDate", "٢٠٢٦-11-25T04:00:00Z")] // Arabic-Indic digits
    [InlineData("startDate", "01/02/2026")]                         // read differently by culture
    [InlineData("startDate", "2026-02-30T04:00:00Z")]               // no such day
    [InlineData("endDate", "Wed, 25 Nov 2026 04:00:00 GMT")]
    [InlineData("correlationId", "not-a-guid")]
    [InlineData("correlationId", "7d5b0f7e")]
    [InlineData("correlationId", "7d5b0f7e0d5c4bb19a7e0c7f1f9d2a11")]       // 32 digits, no hyphens
    [InlineData("correlationId", "(7d5b0f7e-0d5c-4bb1-9a7e-0c7f1f9d2a11)")]
    [InlineData("correlationId", " 7d5b0f7e-0d5c-4bb1-9a7e-0c7f1f9d2a11")]
    [InlineData("correlationId", "+d5b0f7e-0d5c-4bb1-9a7e-0c7f1f9d2a11")]   // .NET reads + as a digit
    [InlineData("correlationId", "00000000-0000-0000-0000-000000000000")]
    [InlineData("mode", "Sideways")]
    [InlineData("mode", "5")]
    [InlineData("mode", "0")]
    [InlineData("mode", " Async")]
    [InlineData("mode", "Async ")]
    [InlineData("typeName", "")]
    [InlineData("typeName", "  ")]
    [InlineData("messageName", "")]
    [InlineData("messageName", "\t")]
    [InlineData("primaryEntity", "")]
    [InlineData("primaryEntity", " ")]
    public async Task Delete_AFilterValueThatCannotBeRead_IsRefusedNamingTheField_AndNothingIsDeleted(string field, string value)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var act = () => rpc.Handler.PluginTracesDeleteAsync(filter: Dto(field, value));

        var ex = (await act.Should().ThrowAsync<RpcException>()).Which;
        ex.StructuredErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
        ex.ErrorData.Should().BeOfType<RpcErrorData>()
            .Which.ValidationErrors.Should().ContainSingle()
            .Which.Field.Should().Be("filter." + field);
        ex.Message.Should().Contain(field);
        rpc.AssertNothingReadOrDeleted();
    }

    [Theory]
    [InlineData("startDate", "garbage")]
    [InlineData("endDate", "2026-11-25")]
    [InlineData("correlationId", "nope")]
    [InlineData("mode", "Sideways")]
    [InlineData("messageName", " ")]     // used to be dropped, widening the delete to every Contoso trace
    [InlineData("primaryEntity", "")]
    public async Task Delete_AnUnreadableValueBesideAValidOne_IsStillRefused(string field, string value)
    {
        using var rpc = await RpcFixture.CreateAsync();
        var filter = Dto(field, value);
        filter.TypeName = "Contoso";

        var act = () => rpc.Handler.PluginTracesDeleteAsync(filter: filter);

        (await act.Should().ThrowAsync<RpcException>()).Which.ErrorData.Should().BeOfType<RpcErrorData>()
            .Which.ValidationErrors.Should().ContainSingle().Which.Field.Should().Be("filter." + field);
        rpc.AssertNothingReadOrDeleted();
    }

    // ─── A filter that restricts nothing ────────────────────────────────────────

    public static TheoryData<string> EmptyFilters() => new()
    {
        "{}",
        "minimum duration 0",
        "minimum duration -1",
        "end date in the future",
    };

    private static TraceDeleteFilterDto EmptyFilter(string name) => name switch
    {
        "{}" => new TraceDeleteFilterDto(),
        "minimum duration 0" => new TraceDeleteFilterDto { MinDurationMs = 0 },
        "minimum duration -1" => new TraceDeleteFilterDto { MinDurationMs = -1 },
        "end date in the future" => new TraceDeleteFilterDto { EndDate = "2099-01-01T00:00:00Z" },
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [MemberData(nameof(EmptyFilters))]
    public async Task Delete_AFilterThatRestrictsNothing_IsRefused_AndNothingIsDeleted(string filter)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var act = () => rpc.Handler.PluginTracesDeleteAsync(filter: EmptyFilter(filter));

        var ex = (await act.Should().ThrowAsync<RpcException>()).Which;
        ex.StructuredErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
        ex.ErrorData.Should().BeOfType<RpcErrorData>()
            .Which.ValidationErrors.Should().ContainSingle().Which.Field.Should().Be("filter");
        rpc.AssertNothingReadOrDeleted();
    }

    [Theory]
    [InlineData("%", null, "filter.typeName")]
    [InlineData(null, "_", "filter.messageName")]
    [InlineData("\u0421\u0447\u0435\u0442", null, "filter.typeName")]
    public async Task Delete_ANameWithoutALetterFromAToZOrADigit_IsRefusedNamingItAsTyped(string? typeName, string? messageName, string field)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var act = () => rpc.Handler.PluginTracesDeleteAsync(
            filter: new TraceDeleteFilterDto { TypeName = typeName, MessageName = messageName });

        var ex = (await act.Should().ThrowAsync<RpcException>()).Which;
        ex.StructuredErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
        ex.ErrorData.Should().BeOfType<RpcErrorData>()
            .Which.ValidationErrors.Should().ContainSingle().Which.Field.Should().Be(field);
        rpc.AssertNothingReadOrDeleted();
    }

    [Fact]
    public async Task Delete_BlankTextValuesAlone_AreRefusedNamingTheFirstField()
    {
        using var rpc = await RpcFixture.CreateAsync();

        var act = () => rpc.Handler.PluginTracesDeleteAsync(
            filter: new TraceDeleteFilterDto { TypeName = "", MessageName = "  ", PrimaryEntity = "\t" });

        var ex = (await act.Should().ThrowAsync<RpcException>()).Which;
        ex.StructuredErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
        ex.ErrorData.Should().BeOfType<RpcErrorData>()
            .Which.ValidationErrors.Should().ContainSingle().Which.Field.Should().Be("filter.typeName");
        rpc.AssertNothingReadOrDeleted();
    }

    [Fact]
    public async Task Delete_BlankTypedCriteriaAlone_AreRefusedNamingTheFirstField()
    {
        using var rpc = await RpcFixture.CreateAsync();

        var act = () => rpc.Handler.PluginTracesDeleteAsync(
            filter: new TraceDeleteFilterDto { Mode = " ", StartDate = "", EndDate = " ", CorrelationId = "" });

        (await act.Should().ThrowAsync<RpcException>()).Which.ErrorData.Should().BeOfType<RpcErrorData>()
            .Which.ValidationErrors.Should().ContainSingle().Which.Field.Should().Be("filter.mode");
        rpc.AssertNothingReadOrDeleted();
    }

    [Fact]
    public async Task Delete_InvalidSecondId_IsRefusedBeforeConnecting()
    {
        using var rpc = await RpcFixture.CreateAsync();

        var act = () => rpc.Handler.PluginTracesDeleteAsync(ids: [Guid.NewGuid().ToString(), Guid.Empty.ToString()]);

        (await act.Should().ThrowAsync<RpcException>()).Which.ErrorData.Should().BeOfType<RpcErrorData>()
            .Which.ValidationErrors.Should().ContainSingle().Which.Field.Should().Be("ids");
        rpc.AssertNothingReadOrDeleted();
    }

    [Fact]
    public async Task Delete_EmptyIdsWithAnEmptyFilter_IsRefused()
    {
        using var rpc = await RpcFixture.CreateAsync();

        var act = () => rpc.Handler.PluginTracesDeleteAsync(ids: [], filter: new TraceDeleteFilterDto());

        (await act.Should().ThrowAsync<RpcException>()).Which.StructuredErrorCode
            .Should().Be(ErrorCodes.Validation.InvalidValue);
        rpc.AssertNothingReadOrDeleted();
    }

    // ─── A filter that restricts: deletes only what matches ─────────────────────

    [Theory]
    [InlineData(null, "Contoso.Plugins.AccountCreate", "Contoso.Plugins.AccountCreate")]
    [InlineData(null, "Contoso")] // a part of a name matches nothing (#2364)
    [InlineData("Async", null, "Contoso.Plugins.ContactUpdate", "Fabrikam.Sync")]
    [InlineData("asynchronous", null, "Contoso.Plugins.ContactUpdate", "Fabrikam.Sync")]
    [InlineData("Sync", null, "Contoso.Plugins.AccountCreate", "Fabrikam.Audit")]
    [InlineData("Synchronous", "Fabrikam.Audit", "Fabrikam.Audit")]
    public async Task Delete_AFilterThatRestricts_DeletesOnlyTheMatchingTraces(string? mode, string? typeName, params string[] deleted)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await rpc.Handler.PluginTracesDeleteAsync(filter: new TraceDeleteFilterDto { Mode = mode, TypeName = typeName });

        response.DeletedCount.Should().Be(deleted.Length);
        rpc.DeletedTypeNames().Should().BeEquivalentTo(deleted);
        rpc.Table.OtherClientCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task Delete_ACorrelationId_DeletesOnlyThatCorrelation()
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await rpc.Handler.PluginTracesDeleteAsync(
            filter: new TraceDeleteFilterDto { CorrelationId = PluginTraceDeleteFilterGuardTests.Correlation.ToString() });

        response.DeletedCount.Should().Be(1);
        rpc.DeletedTypeNames().Should().BeEquivalentTo("Contoso.Plugins.ContactUpdate");
    }

    [Theory]
    [InlineData("{7d5b0f7e-0d5c-4bb1-9a7e-0c7f1f9d2a11}")]
    [InlineData("7D5B0F7E-0D5C-4BB1-9A7E-0C7F1F9D2A11")]
    public async Task Delete_ACorrelationIdInBracesOrUpperCase_DeletesOnlyThatCorrelation(string correlationId)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await rpc.Handler.PluginTracesDeleteAsync(filter: new TraceDeleteFilterDto { CorrelationId = correlationId });

        response.DeletedCount.Should().Be(1);
        rpc.DeletedTypeNames().Should().BeEquivalentTo("Contoso.Plugins.ContactUpdate");
    }

    [Fact]
    public async Task Delete_AModeInAnyLetterCase_DeletesOnlyThatMode()
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await rpc.Handler.PluginTracesDeleteAsync(filter: new TraceDeleteFilterDto { Mode = "ASYNC" });

        rpc.DeletedTypeNames().Should().BeEquivalentTo("Contoso.Plugins.ContactUpdate", "Fabrikam.Sync");
        response.DeletedCount.Should().Be(2);
    }

    [Theory]
    [InlineData(true, "Contoso.Plugins.ContactUpdate", "Fabrikam.Sync")]
    [InlineData(false, "Contoso.Plugins.AccountCreate", "Fabrikam.Audit")]
    public async Task Delete_HasExceptionAlone_DeletesOnlyThoseTraces(bool hasException, params string[] deleted)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await rpc.Handler.PluginTracesDeleteAsync(filter: new TraceDeleteFilterDto { HasException = hasException });

        response.DeletedCount.Should().Be(deleted.Length);
        rpc.DeletedTypeNames().Should().BeEquivalentTo(deleted);
    }

    [Fact]
    public async Task Delete_AMinimumDurationAlone_DeletesOnlyTheLongerTraces()
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await rpc.Handler.PluginTracesDeleteAsync(filter: new TraceDeleteFilterDto { MinDurationMs = 100 });

        response.DeletedCount.Should().Be(1);
        rpc.DeletedTypeNames().Should().BeEquivalentTo("Contoso.Plugins.ContactUpdate");
    }

    // ─── Dates: one form, read the same whatever the process's culture ──────────

    [Theory]
    [InlineData("en-US")]
    [InlineData("en-GB")]
    [InlineData("th-TH")]     // Buddhist calendar: a culture-sensitive read put the year 543 years earlier
    [InlineData("ar-SA")]     // Hijri calendar
    [InlineData("fa-IR")]     // Persian calendar
    public async Task Delete_AStartDate_IsReadTheSameUnderEveryCulture(string culture)
    {
        var saved = (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture);
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo(culture);
            System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo(culture);
            using var rpc = await RpcFixture.CreateAsync();

            var response = await rpc.Handler.PluginTracesDeleteAsync(
                filter: new TraceDeleteFilterDto { StartDate = "2026-11-25T09:30:00+05:30" });

            var sent = rpc.Table.CreatedOnConditions.Should().ContainSingle().Which.Values[0].Should().BeOfType<DateTime>().Which;
            sent.Kind.Should().Be(DateTimeKind.Utc);
            sent.Ticks.Should().Be(new DateTime(2026, 11, 25, 4, 0, 0, DateTimeKind.Utc).Ticks);
            response.DeletedCount.Should().Be(2);
            rpc.DeletedTypeNames().Should().BeEquivalentTo("Contoso.Plugins.ContactUpdate", "Fabrikam.Audit");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = saved.CurrentCulture;
            System.Globalization.CultureInfo.CurrentUICulture = saved.CurrentUICulture;
        }
    }

    [Theory]
    [InlineData("th-TH")]
    [InlineData("en-GB")]
    public async Task Delete_ADateInTheCulturesOwnForm_IsRefusedUnderThatCulture(string culture)
    {
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            var info = new System.Globalization.CultureInfo(culture);
            System.Globalization.CultureInfo.CurrentCulture = info;
            using var rpc = await RpcFixture.CreateAsync();
            var local = new DateTime(2026, 11, 25, 4, 0, 0).ToString(info);

            var act = () => rpc.Handler.PluginTracesDeleteAsync(filter: new TraceDeleteFilterDto { StartDate = local });

            (await act.Should().ThrowAsync<RpcException>()).Which.ErrorData.Should().BeOfType<RpcErrorData>()
                .Which.ValidationErrors.Should().ContainSingle().Which.Field.Should().Be("filter.startDate");
            rpc.AssertNothingReadOrDeleted();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = saved;
        }
    }

    // ─── Dates: the instant written is the instant queried ──────────────────────

    // The traces were created at 03:38, 04:38 and 05:08 UTC on 2026-11-25, and ten days earlier.
    [Theory]
    [InlineData("2026-11-25T04:00:00Z")]
    [InlineData("2026-11-25T09:30:00+05:30")]
    [InlineData("2026-11-24T20:00:00-08:00")]
    [InlineData("2026-11-25T04:00:00.000+00:00")]
    public async Task Delete_AStartDateWithZOrAnOffset_QueriesThatExactUtcInstant(string startDate)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await rpc.Handler.PluginTracesDeleteAsync(filter: new TraceDeleteFilterDto { StartDate = startDate });

        var condition = rpc.Table.CreatedOnConditions.Should().ContainSingle().Which;
        condition.Operator.Should().Be(ConditionOperator.GreaterEqual);
        var sent = condition.Values[0].Should().BeOfType<DateTime>().Which;
        sent.Kind.Should().Be(DateTimeKind.Utc);
        sent.Should().Be(new DateTime(2026, 11, 25, 4, 0, 0, DateTimeKind.Utc));
        response.DeletedCount.Should().Be(2);
        rpc.DeletedTypeNames().Should().BeEquivalentTo("Contoso.Plugins.ContactUpdate", "Fabrikam.Audit");
    }

    [Theory]
    [InlineData("2026-11-25T04:00:00Z")]
    [InlineData("2026-11-25T09:30:00+05:30")]
    [InlineData("2026-11-24T20:00:00-08:00")]
    public async Task Delete_AnEndDateWithZOrAnOffset_QueriesThatExactUtcInstant(string endDate)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await rpc.Handler.PluginTracesDeleteAsync(filter: new TraceDeleteFilterDto { EndDate = endDate });

        var condition = rpc.Table.CreatedOnConditions.Should().ContainSingle().Which;
        condition.Operator.Should().Be(ConditionOperator.LessThan);
        var sent = condition.Values[0].Should().BeOfType<DateTime>().Which;
        sent.Kind.Should().Be(DateTimeKind.Utc);
        sent.Should().Be(new DateTime(2026, 11, 25, 4, 0, 0, DateTimeKind.Utc));
        response.DeletedCount.Should().Be(2);
        rpc.DeletedTypeNames().Should().BeEquivalentTo("Contoso.Plugins.AccountCreate", "Fabrikam.Sync");
    }

    // ─── Helpers ────────────────────────────────────────────────────────────────

    private static TraceDeleteFilterDto Dto(string field, string value) => field switch
    {
        "startDate" => new TraceDeleteFilterDto { StartDate = value },
        "endDate" => new TraceDeleteFilterDto { EndDate = value },
        "correlationId" => new TraceDeleteFilterDto { CorrelationId = value },
        "mode" => new TraceDeleteFilterDto { Mode = value },
        "typeName" => new TraceDeleteFilterDto { TypeName = value },
        "messageName" => new TraceDeleteFilterDto { MessageName = value },
        "primaryEntity" => new TraceDeleteFilterDto { PrimaryEntity = value },
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    private sealed class RpcFixture : IDisposable
    {
        private readonly string _path;
        private readonly ServiceProvider _auth;
        private readonly ServiceProvider _services;
        private readonly IReadOnlyCollection<FakeTraceRow> _initial;
        private int _connects;

        internal RpcMethodHandler Handler { get; }
        internal PluginTraceTableFake Table { get; }

        private RpcFixture(string path, ProfileStore store, IEnumerable<FakeTraceRow> rows)
        {
            _path = path;
            Table = new PluginTraceTableFake(rows);
            _initial = Table.Rows;
            _auth = new ServiceCollection().AddSingleton(store).AddUnprotectedEnvironments().BuildServiceProvider();
            _services = new ServiceCollection()
                .AddSingleton<IPluginTraceService>(Table.CreateService(new TestClock(PluginTraceDeleteFilterGuardTests.Now)))
                .BuildServiceProvider();
            var daemon = new Mock<IDaemonConnectionPoolManager>(MockBehavior.Strict);
            daemon.Setup(p => p.GetOrCreateCurrentServiceProviderAsync(It.Is<AuthProfile>(profile => profile.Name == "offline"), Url,
                    It.IsAny<Action<DeviceCodeInfo>?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    Interlocked.Increment(ref _connects);
                    return _services;
                });
            Handler = new RpcMethodHandler(daemon.Object, _auth);
        }

        public static async Task<RpcFixture> CreateAsync(params FakeTraceRow[] rows)
        {
            var path = Path.Combine(Path.GetTempPath(), "ppds-rpc-traces-" + Guid.NewGuid().ToString("N") + ".json");
            var store = new ProfileStore(path);
            var profiles = await store.LoadAsync(); // The file is absent; this initializes only the cached collection.
            profiles.Add(new AuthProfile { Name = "offline", Environment = new PPDS.Auth.Profiles.EnvironmentInfo { Url = Url } }, setAsActive: true);
            return new RpcFixture(path, store, rows.Length > 0 ? rows : PluginTraceDeleteFilterGuardTests.FourTraces());
        }

        public IEnumerable<string> DeletedTypeNames()
            => _initial.Where(r => Table.Deleted.Contains(r.Id)).Select(r => r.TypeName);

        /// <summary>Refused before connecting: no connection, no read, no delete of any kind.</summary>
        public void AssertNothingReadOrDeleted()
        {
            _connects.Should().Be(0);
            Table.ClientsTaken.Should().Be(0);
            Table.DeleteRequests.Should().Be(0);
            Table.OtherClientCalls.Should().BeEmpty();
            Table.Remaining.Should().Be(4);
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
