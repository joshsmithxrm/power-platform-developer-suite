using System.Collections.Concurrent;
using System.ServiceModel;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Progress;
using PPDS.Migration.Analysis;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Import.Handlers;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Migration.Tests.Import;

/// <summary>
/// An active record arrives with the status reason it has in the source. The target keeps states as Dataverse does: a new
/// record gets 0/1, and only a write that carries the state or the status reason, or a SetState, changes them.
/// </summary>
[Trait("Category", "Unit")]
public class ActiveStatusReasonTests
{
    private const string Table = "new_project";
    private const int Approved = 100000001, Review = 100000002;

    private readonly ConcurrentDictionary<Guid, (int State, int Reason)> _target = new();
    private readonly ConcurrentQueue<QueryExpression> _reads = new();
    private readonly ConcurrentQueue<Entity> _reasonUpdates = new();
    private readonly ConcurrentQueue<BulkOperationOptions> _bulkUpdateOptions = new();
    private readonly ConcurrentQueue<UpdateRequest> _singleUpdates = new();
    private readonly HashSet<Guid> _refuseReason = new();
    private readonly HashSet<Guid> _refuseWrite = new();
    private readonly List<MigrationError> _callback = new();
    private readonly List<string> _messages = new();
    private MigrationResult? _completed;
    private ImportResult? _interrupted;
    private Func<string?>? _readFailure;
    private bool _noBulkUpdate;
    private bool _shortAnswer;
    private Action? _onBulkUpdate;

    [Theory]
    [InlineData(Table, 1, 2)]        // an inactive record still arrives through the state change
    [InlineData(Table, 0, Approved)]
    [InlineData("incident", 0, 2)]   // an open case that is on hold: its handler plans nothing for it
    public async Task NewRecord_ArrivesWithTheStatusReasonOfTheSource(string table, int state, int reason)
    {
        var row = Row(state, reason, table: table);

        var result = await ImportAsync([row], table: table);

        _target[row.Id].Should().Be((state, reason));
        result.Success.Should().BeTrue();
        result.Warnings.Should().BeEmpty();
        result.RecordsImported.Should().Be(1);
        result.RecordsUpdated.Should().Be(0, "that counts deferred lookups");
    }

    [Theory]
    [InlineData(Approved)]
    [InlineData(1)] // the source has the default reason, the target another one
    public async Task ActiveTargetRecordWithAnotherReason_GetsTheReasonOfTheSource_AndNothingElse(int reason)
    {
        var row = Row(0, reason);
        _target[row.Id] = (0, Review);

        var result = await ImportAsync([row]);

        _target[row.Id].Should().Be((0, reason));
        _reasonUpdates.Should().ContainSingle().Which.Attributes.Keys.Should().Equal("statuscode");
        result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task InactiveTargetRecord_StaysInactive_AndTheImportSaysSo()
    {
        var inactive = Row(0, Approved);
        var rows = new[] { inactive, Row(0, Approved), Row(0, 1), Row(1, 2) };
        _target[inactive.Id] = (1, 2);

        var result = await ImportAsync(rows);

        _target[inactive.Id].Should().Be((1, 2));
        _target[rows[1].Id].Should().Be((0, Approved));
        _reasonUpdates.Should().ContainSingle().Which.Id.Should().Be(rows[1].Id);
        result.Success.Should().BeTrue();
        result.Errors.Should().BeEmpty();
        result.Warnings.Should().HaveCount(2).And.OnlyContain(w => w.Code == ImportWarningCodes.InactiveInTarget && w.Entity == Table);
        result.Warnings[0].Message.Should().StartWith("1 of 3 record(s) that are active in the source are not active in the target.");
        result.Warnings[1].Message.Should().Contain(inactive.Id.ToString());
        _messages.Should().ContainSingle(m => m.StartsWith($"Warning: {Table}: 1 of 3 record(s)"));
    }

    [Theory]
    [InlineData("quote", 1, 2, "Active")]
    [InlineData("salesorder", 1, 3, "Submitted or Invoiced")]
    [InlineData("salesorder", 4, 100003, "Submitted or Invoiced")]
    public async Task StateThatTheHandlerDoesNotSet_IsCountedInOneWarning(string table, int state, int reason, string named)
    {
        var rows = new[] { Row(state, reason, table: table), Row(0, 1, table: table), Row(state, reason, table: table), Row(state, reason, table: table) };
        _refuseWrite.Add(rows[3].Id);

        var result = await ImportAsync(rows, new ImportOptions { ContinueOnError = true }, table: table);

        _target[rows[0].Id].State.Should().Be(0);
        var warning = result.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.StateNotSet).Subject;
        warning.Entity.Should().Be(table);
        warning.Message.Should().StartWith($"2 of 3 written record(s) have a state in the source that the import does not set ({named}).");
        _messages.Should().ContainSingle(m => m == $"Warning: {table}: {warning.Message}");
    }

    [Theory]
    [InlineData("quote", 0, 1)]
    [InlineData("salesorder", 0, 1)]
    [InlineData("salesorder", 3, 100001)] // fulfilled: its handler sends a request
    public async Task StateThatNeedsNothingOrIsSet_GivesNoWarning(string table, int state, int reason)
    {
        var result = await ImportAsync([Row(state, reason, table: table)], table: table);

        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task ReasonThatMatchesAlready_SendsNoUpdate()
    {
        var row = Row(0, Approved);
        _target[row.Id] = (0, Approved);

        var result = await ImportAsync([row]);

        _reads.Should().ContainSingle();
        _bulkUpdateOptions.Should().BeEmpty();
        _singleUpdates.Should().BeEmpty();
        result.Success.Should().BeTrue();
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task MoreThan500Records_AreReadInTwoQueries_ByTheKeyColumnOfTheSchema()
    {
        var rows = Enumerable.Range(0, 501).Select(i => Row(0, i % 2 == 0 ? Approved : 1)).ToArray();

        var result = await ImportAsync(rows, key: "activityid");

        _reads.Select(read => read.Criteria.Conditions.Single().Values.Count).Should().BeEquivalentTo([500, 1]);
        _reads.Should().OnlyContain(read => read.Criteria.Conditions.Single().AttributeName == "activityid");
        _reasonUpdates.Should().HaveCount(251);
        rows.Should().OnlyContain(row => _target[row.Id].Reason == row.GetAttributeValue<OptionSetValue>("statuscode").Value);
        result.Success.Should().BeTrue();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)] // one by one
    public async Task RefusedReason_CostsOnlyTheReasonOfThatRecord(bool continueOnError, bool useBulkApis)
    {
        var rows = new[] { Row(0, Approved), Row(0, Approved), Row(0, Approved), Row(1, 2) };
        _refuseReason.Add(rows[1].Id);

        var result = await ImportAsync(rows, new ImportOptions { ContinueOnError = continueOnError, UseBulkApis = useBulkApis });

        rows.Select(row => _target[row.Id]).Should().Equal((0, Approved), (0, 1), (0, Approved), (1, 2));
        result.Success.Should().BeFalse();
        result.RecordsImported.Should().Be(4, "the record itself was written");
        result.RecordsIncomplete.Should().Be(1);
        result.EntityResults.Single().FailureCount.Should().Be(0);
        var error = result.Errors.Should().ContainSingle().Subject;
        error.RecordId.Should().Be(rows[1].Id);
        error.EntityLogicalName.Should().Be(Table);
        error.Phase.Should().Be(MigrationPhase.ProcessingStateTransitions);
        error.ErrorCode.Should().Be(-2147187704);
        error.Message.Should().Be($"Status reason {Approved} was not set: not a valid status code");
        _callback.Should().Equal(error);
        _completed!.FailureCount.Should().Be(1);
        _bulkUpdateOptions.Should().OnlyContain(options => options.ContinueOnError,
            "a refused batch is sent again one record at a time, so that the others get their reason");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)] // the table does not support UpdateMultiple
    [InlineData(false, false)]
    public async Task BypassOptions_ApplyToTheUpdate(bool useBulkApis, bool noBulkUpdate)
    {
        _noBulkUpdate = noBulkUpdate;
        var row = Row(0, Approved);

        await ImportAsync([row], new ImportOptions
        {
            UseBulkApis = useBulkApis, BypassCustomPlugins = CustomLogicBypass.All, BypassPowerAutomateFlows = true
        });

        _target[row.Id].Should().Be((0, Approved));
        if (useBulkApis)
            _bulkUpdateOptions.Should().ContainSingle().Which.Should().Match<BulkOperationOptions>(options =>
                options.BypassCustomLogic == CustomLogicBypass.All && options.BypassPowerAutomateFlows);
        if (useBulkApis && !noBulkUpdate)
        {
            _singleUpdates.Should().BeEmpty();
            return;
        }
        var update = _singleUpdates.Should().ContainSingle().Subject;
        update.Parameters["BypassBusinessLogicExecution"].Should().Be("CustomSync,CustomAsync");
        update.Parameters["SuppressCallbackRegistrationExpanderJob"].Should().Be(true);
    }

    [Fact]
    public async Task QueryThatFails_IsAnErrorForEachOfItsRecords_AndTheOthersGoOn()
    {
        var rows = Enumerable.Range(0, 501).Select(_ => Row(0, Approved)).ToArray();
        _readFailure = () => _reads.Count == 1 ? "no privilege. Password=do-not-print;" : null;

        var result = await ImportAsync(rows);

        result.Errors.Should().HaveCount(500).And.OnlyContain(e => e.Message.Contains("could not be read: no privilege") && !e.Message.Contains("do-not-print"));
        result.RecordsIncomplete.Should().Be(500);
        _reasonUpdates.Should().ContainSingle();
    }

    [Fact]
    public async Task ShortBulkAnswer_IsReportedAsUnconfirmed()
    {
        _shortAnswer = true;

        var result = await ImportAsync([Row(0, Approved), Row(0, Approved), Row(0, Approved)]);

        result.Success.Should().BeFalse();
        var error = result.Errors.Should().ContainSingle().Subject;
        error.IsUnconfirmed.Should().BeTrue();
        error.Message.Should().StartWith("Dataverse did not answer for the status reason of 1 of 3 record(s).");
    }

    [Fact]
    public async Task RecordThatWasNotWritten_IsNotTouched()
    {
        var rows = new[] { Row(0, Approved), Row(0, Approved) };
        _refuseWrite.Add(rows[0].Id);
        _target[rows[0].Id] = (0, Review);

        await ImportAsync(rows, new ImportOptions { ContinueOnError = true });

        _target[rows[0].Id].Should().Be((0, Review));
        _reads.Single().Criteria.Conditions.Single().Values.Should().Equal(rows[1].Id);
    }

    [Theory]
    [InlineData("duplicaterule", 0, 0)] // state 0 is unpublished
    [InlineData("quote", 1, 2)]         // the handler plans nothing for an activated quote
    [InlineData("product", 2, 2)]       // nor for a draft product
    public async Task OtherStatesOfTablesWithTheirOwnRules_AreNotRead(string table, int state, int reason)
    {
        var row = Row(state, reason, table: table);
        _target[row.Id] = (1, 3);

        var result = await ImportAsync([row], table: table);

        _reads.Should().BeEmpty();
        _target[row.Id].Should().Be((1, 3));
        result.Warnings.Select(w => w.Code).Should().Equal(table == "quote" ? [ImportWarningCodes.StateNotSet] : Array.Empty<string>());
    }

    [Fact]
    public async Task CancelledDuringTheUpdate_SaysWhatIsLeft_AndKeepsTheWarning()
    {
        using var stop = new CancellationTokenSource();
        var rows = new[] { Row(0, Approved), Row(0, Approved), Row(0, 1), Row(0, Approved), Row(1, 2) };
        _target[rows[3].Id] = (1, 2);
        // The probe is answered. The call for the other record is not.
        _onBulkUpdate = () =>
        {
            if (_bulkUpdateOptions.Count < 2)
                return;
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ImportAsync(rows, cancellationToken: stop.Token));

        _interrupted!.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.LaterPhasesSkipped).Which.Message.Should()
            .Contain("Not attempted: 1 state or status change(s).").And.Contain("Sent, but not confirmed: 1 status reason(s) of active records.");
        _interrupted.Warnings.Should().Contain(w => w.Message.StartsWith("1 of 4 record(s)"));
    }

    private static Entity Row(int state, int reason, string table = Table) => new(table, Guid.NewGuid())
    {
        ["name"] = "A", ["statecode"] = new OptionSetValue(state), ["statuscode"] = new OptionSetValue(reason)
    };

    private void Write(Entity row)
    {
        var now = _target.GetOrAdd(row.Id, (0, 1));
        _target[row.Id] = (row.GetAttributeValue<OptionSetValue>("statecode")?.Value ?? now.State,
            row.GetAttributeValue<OptionSetValue>("statuscode")?.Value ?? now.Reason);
    }

    private OrganizationResponse Execute(OrganizationRequest request)
    {
        switch (request)
        {
            case RetrieveAllEntitiesRequest:
                return new RetrieveAllEntitiesResponse { Results = { ["EntityMetadata"] = Array.Empty<Microsoft.Xrm.Sdk.Metadata.EntityMetadata>() } };
            case RetrieveMultipleRequest { Query: QueryExpression query }:
                _reads.Enqueue(query);
                if (_readFailure?.Invoke() is { } why)
                    throw Fault(why);
                return new RetrieveMultipleResponse
                {
                    Results =
                    {
                        ["EntityCollection"] = new EntityCollection(query.Criteria.Conditions.Single().Values.Cast<Guid>()
                            .Where(_target.ContainsKey).Select(id => WithState(query.EntityName, id)).ToList())
                    }
                };
            case RetrieveRequest read:
                return new RetrieveResponse { Results = { ["Entity"] = WithState(read.Target.LogicalName, read.Target.Id) } };
            case UpsertRequest upsert:
                Write(upsert.Target);
                return new UpsertResponse { Results = { ["Target"] = upsert.Target.ToEntityReference(), ["RecordCreated"] = true } };
            case UpdateRequest update:
                _singleUpdates.Enqueue(update);
                if (_refuseReason.Contains(update.Target.Id))
                    throw Fault("not a valid status code");
                Write(update.Target);
                return new UpdateResponse();
        }

        if (request.RequestName == "SetState")
            _target[((EntityReference)request["EntityMoniker"]).Id] = (((OptionSetValue)request["State"]).Value, ((OptionSetValue)request["Status"]).Value);
        return new OrganizationResponse();
    }

    private Entity WithState(string table, Guid id) => new(table, id)
    {
        ["statecode"] = new OptionSetValue(_target[id].State), ["statuscode"] = new OptionSetValue(_target[id].Reason)
    };

    private static FaultException<OrganizationServiceFault> Fault(string message) =>
        new(new OrganizationServiceFault { ErrorCode = -2147187704, Message = message }, new FaultReason(message));

    private BulkOperationResult Bulk(IEnumerable<Entity> rows, HashSet<Guid> refused)
    {
        var list = rows.ToList();
        var errors = list.Select((row, index) => (row, index)).Where(item => refused.Contains(item.row.Id)).Select(item => new BulkOperationError
        {
            Index = item.index, RecordId = item.row.Id, ErrorCode = -2147187704, Message = "not a valid status code"
        }).ToList();
        list.Where(row => !refused.Contains(row.Id)).ToList().ForEach(Write);
        return new BulkOperationResult { SuccessCount = list.Count - errors.Count, FailureCount = errors.Count, Errors = errors };
    }

    private BulkOperationResult BulkUpdate(IEnumerable<Entity> rows, BulkOperationOptions options)
    {
        var list = rows.ToList();
        _bulkUpdateOptions.Enqueue(options);
        _onBulkUpdate?.Invoke();
        if (_noBulkUpdate)
            return new BulkOperationResult
            {
                FailureCount = list.Count,
                Errors = [new BulkOperationError { RecordId = list[0].Id, Message = "UpdateMultiple is not supported for this table" }]
            };
        list.ForEach(_reasonUpdates.Enqueue);
        var result = Bulk(list, _refuseReason);
        return _shortAnswer && list.Count > 1 ? result with { SuccessCount = result.SuccessCount - 1 } : result;
    }

    private async Task<ImportResult> ImportAsync(
        IReadOnlyList<Entity> rows, ImportOptions? options = null, string table = Table, string? key = null, CancellationToken cancellationToken = default)
    {
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest request, CancellationToken _) => Execute(request));
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>())).ReturnsAsync((OrganizationRequest request) => Execute(request));
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.Statistics).Returns(new PoolStatistics());
        pool.Setup(p => p.GetTotalRecommendedParallelism()).Returns(1);
        pool.Setup(p => p.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest request, CancellationToken _) => Execute(request));
        pool.AnswerTableTypes();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(client.Object);

        var bulk = new Mock<IBulkOperationExecutor>();
        bulk.Setup(x => x.UpsertMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> r, BulkOperationOptions _, DataverseClientOptions _, IProgress<ProgressSnapshot> _, CancellationToken _) => Bulk(r, _refuseWrite));
        bulk.Setup(x => x.UpdateMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> r, BulkOperationOptions o, DataverseClientOptions _, IProgress<ProgressSnapshot> _, CancellationToken _) => BulkUpdate(r, o));

        key ??= table + "id";
        var fields = new[] { "name", "statecode", "statuscode", key }
            .ToDictionary(f => f, _ => new FieldValidity(true, true), StringComparer.OrdinalIgnoreCase);
        var validator = new Mock<ISchemaValidator>();
        validator.Setup(v => v.LoadTargetFieldMetadataAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FieldMetadataCollection(new Dictionary<string, Dictionary<string, FieldValidity>> { [table] = fields }));
        validator.Setup(v => v.DetectMissingColumns(It.IsAny<MigrationData>(), It.IsAny<FieldMetadataCollection>()))
            .Returns(new SchemaMismatchResult(new Dictionary<string, List<string>>()));
        validator.Setup(v => v.ShouldIncludeField(It.IsAny<string>(), It.IsAny<ImportMode>(), It.IsAny<IReadOnlyDictionary<string, FieldValidity>?>(), out It.Ref<string?>.IsAny)).Returns(true);

        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.IsAny<ProgressEventArgs>())).Callback<ProgressEventArgs>(e => _messages.Add(e.Message ?? ""));
        progress.Setup(p => p.Complete(It.IsAny<MigrationResult>())).Callback<MigrationResult>(r => _completed = r);
        progress.As<IProgress<ImportResult>>().Setup(p => p.Report(It.IsAny<ImportResult>())).Callback<ImportResult>(r => _interrupted = r);

        var prober = new BulkOperationProber(bulk.Object);
        var importer = new TieredImporter(pool.Object, bulk.Object, Mock.Of<ICmtDataReader>(), Mock.Of<IDependencyGraphBuilder>(),
            Mock.Of<IExecutionPlanBuilder>(), validator.Object, new DeferredFieldProcessor(pool.Object, prober),
            new RelationshipProcessor(pool.Object), prober,
            stateTransitionHandlers: [new IncidentHandler(), new QuoteHandler(), new SalesOrderHandler(), new ProductHandler()],
            stateTransitionProcessor: new StateTransitionProcessor(pool.Object));

        var data = new MigrationData
        {
            Schema = new MigrationSchema { Entities = [new EntitySchema { LogicalName = table, DisplayName = table, PrimaryIdField = key }] },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>> { [table] = rows }
        };
        options ??= new ImportOptions();
        options.ErrorCallback = _callback.Add;
        return await importer.ImportAsync(data, new ExecutionPlan { Tiers = [new ImportTier { TierNumber = 0, Entities = [table] }] },
            options, progress.Object, cancellationToken);
    }
}
