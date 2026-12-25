using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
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
/// Only records the entity phase proved written receive the later phases' writes (deferred
/// fields, state, many-to-many, file data). A record that failed (in Create mode, one that already
/// exists in the target), one a record filter left out, and every record of a table with
/// <c>importMode="skip"</c> get nothing more (#1914 review MF1, MF2, MF4). Every request sent, in
/// every phase, is recorded.
/// </summary>
[Trait("Category", "Unit")]
public class TieredImporterLaterPhaseTests
{
    private readonly Mock<IDataverseConnectionPool> _pool = new();
    private readonly Mock<IPooledClient> _client = new();
    private readonly Mock<IBulkOperationExecutor> _bulk = new();
    private readonly Mock<ISchemaValidator> _validator = new();

    /// <summary>Every write: (what, the ids it touched).</summary>
    private readonly ConcurrentQueue<(string What, Guid[] Ids)> _writes = new();

    /// <summary>Ids that already exist in the target: a create of one fails.</summary>
    private readonly HashSet<Guid> _existing = new();

    /// <summary>Ids whose create fails although they are not in the target (a failure for another reason).</summary>
    private readonly HashSet<Guid> _failing = new();

    /// <summary>Every entity sent in an UpdateMultiple (the deferred phase), to read the lookups it carries.</summary>
    private readonly ConcurrentQueue<Entity> _updates = new();

    /// <summary>Every entity sent in a CreateMultiple, to read the lookups it carries.</summary>
    private readonly ConcurrentQueue<Entity> _creates = new();

    /// <summary>Ids created during this run: a second create fails (a duplicate in the file).</summary>
    private readonly ConcurrentDictionary<Guid, byte> _created = new();

    /// <summary>When set, the existence query throws (a privilege or service failure).</summary>
    private bool _existenceQueryFails;

    /// <summary>The tables asked about by the existence check.</summary>
    private readonly ConcurrentQueue<string> _existenceQueries = new();

    /// <summary>When set, a failed create is reported without its record id.</summary>
    private bool _failuresWithoutRecordId;

    /// <summary>
    /// When set, a bulk upsert reports half its records as succeeded and none as failed, with no
    /// errors: what the executor returns for a batch whose request throws a task-cancelled exception
    /// while the caller's token is not cancelled, or for an upsert response without results.
    /// </summary>
    private bool _shortUpsertResult;

    /// <summary>Requests of these names are refused by the target.</summary>
    private readonly HashSet<string> _rejectedRequests = new();

    /// <summary>Runs before a request is answered, with its name and how many of that name were sent.</summary>
    private Action<string, int>? _onRequest;

    /// <summary>When set, the next state that is read is already the wanted one.</summary>
    private bool _nextStateIsSet;

    private const string RejectionReason = "Refused by a rule. Password=do-not-print;";

    public TieredImporterLaterPhaseTests()
    {
        _pool.Setup(p => p.Statistics).Returns(new PoolStatistics());
        _pool.AnswerTableTypes();
        _pool.Setup(p => p.GetTotalRecommendedParallelism()).Returns(1);
        _pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_client.Object);

        _validator.Setup(v => v.LoadTargetFieldMetadataAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FieldMetadataCollection(new Dictionary<string, Dictionary<string, FieldValidity>>()));
        _validator.Setup(v => v.DetectMissingColumns(It.IsAny<MigrationData>(), It.IsAny<FieldMetadataCollection>()))
            .Returns(new SchemaMismatchResult(new Dictionary<string, List<string>>()));
        _validator.Setup(v => v.ShouldIncludeField(It.IsAny<string>(), It.IsAny<ImportMode>(), It.IsAny<IReadOnlyDictionary<string, FieldValidity>?>(), out It.Ref<string?>.IsAny))
            .Returns(true);

        _bulk.Setup(x => x.CreateMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string e, IEnumerable<Entity> r, BulkOperationOptions _, DataverseClientOptions _, IProgress<ProgressSnapshot> _, CancellationToken _) => BulkCreate(e, r.ToList()));
        _bulk.Setup(x => x.UpdateMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string e, IEnumerable<Entity> r, BulkOperationOptions _, DataverseClientOptions _, IProgress<ProgressSnapshot> _, CancellationToken _) => BulkSucceed("UpdateMultiple " + e, r.ToList()));
        _bulk.Setup(x => x.UpsertMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string e, IEnumerable<Entity> r, BulkOperationOptions _, DataverseClientOptions _, IProgress<ProgressSnapshot> _, CancellationToken _) =>
            {
                var list = r.ToList();
                var result = BulkSucceed("UpsertMultiple " + e, list);
                return _shortUpsertResult
                    ? new BulkOperationResult { SuccessCount = list.Count / 2, FailureCount = 0, Errors = Array.Empty<BulkOperationError>() }
                    : result;
            });

        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest request, CancellationToken _) => Execute(request));
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>()))
            .ReturnsAsync((OrganizationRequest request) => Execute(request));

        // The existence check (#1934 r2 MF2): a query by primary key answers with the ids in the target.
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<Microsoft.Xrm.Sdk.Query.QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Microsoft.Xrm.Sdk.Query.QueryBase query, CancellationToken _) =>
            {
                var q = (Microsoft.Xrm.Sdk.Query.QueryExpression)query;
                _existenceQueries.Enqueue(q.EntityName);
                if (_existenceQueryFails)
                {
                    throw new System.ServiceModel.FaultException<OrganizationServiceFault>(new OrganizationServiceFault { Message = "Principal user is missing prvReadAccount" });
                }
                var asked = q.Criteria.Conditions.Single().Values.Cast<Guid>();
                return new EntityCollection(asked.Where(id => _existing.Contains(id) || _created.ContainsKey(id))
                    .Select(id => new Entity(q.EntityName, id)).ToList());
            });
    }

    private bool TryCreate(Guid id) => !_existing.Contains(id) && !_failing.Contains(id) && _created.TryAdd(id, 0);

    private BulkOperationResult BulkCreate(string entity, List<Entity> records)
    {
        _writes.Enqueue(("CreateMultiple " + entity, records.Select(r => r.Id).ToArray()));
        foreach (var r in records) _creates.Enqueue(r);
        var errors = new List<BulkOperationError>();
        for (var i = 0; i < records.Count; i++)
        {
            if (!TryCreate(records[i].Id))
            {
                errors.Add(new BulkOperationError
                {
                    Index = i,
                    RecordId = _failuresWithoutRecordId ? null : records[i].Id,
                    ErrorCode = -2147220937,
                    Message = "A record with matching key values already exists."
                });
            }
        }

        return new BulkOperationResult { SuccessCount = records.Count - errors.Count, FailureCount = errors.Count, Errors = errors };
    }

    private BulkOperationResult BulkSucceed(string what, List<Entity> records)
    {
        if (what.StartsWith("UpdateMultiple"))
        {
            foreach (var r in records) _updates.Enqueue(r);
        }
        _writes.Enqueue((what, records.Select(r => r.Id).ToArray()));
        return new BulkOperationResult { SuccessCount = records.Count, Errors = Array.Empty<BulkOperationError>() };
    }

    private OrganizationResponse Execute(OrganizationRequest request)
    {
        switch (request)
        {
            case RetrieveAllEntitiesRequest:
                return new RetrieveAllEntitiesResponse { Results = { ["EntityMetadata"] = Array.Empty<Microsoft.Xrm.Sdk.Metadata.EntityMetadata>() } };
            case RetrieveRequest retrieve:
                // The state phase reads the current state: every record is active.
                if (_nextStateIsSet)
                {
                    _nextStateIsSet = false;
                    return new RetrieveResponse
                    {
                        Results = { ["Entity"] = new Entity(retrieve.Target.LogicalName, retrieve.Target.Id) { ["statecode"] = new OptionSetValue(1), ["statuscode"] = new OptionSetValue(2) } }
                    };
                }
                return new RetrieveResponse
                {
                    Results = { ["Entity"] = new Entity(retrieve.Target.LogicalName, retrieve.Target.Id) { ["statecode"] = new OptionSetValue(0), ["statuscode"] = new OptionSetValue(1) } }
                };
        }

        _writes.Enqueue((request.RequestName, IdsIn(request).ToArray()));
        _onRequest?.Invoke(request.RequestName, _writes.Count(w => w.What == request.RequestName));
        if (_rejectedRequests.Contains(request.RequestName))
        {
            throw new System.ServiceModel.FaultException<OrganizationServiceFault>(
                new OrganizationServiceFault { ErrorCode = -2147220891, Message = RejectionReason }, new System.ServiceModel.FaultReason(RejectionReason));
        }

        switch (request)
        {
            case CreateRequest create:
                if (!TryCreate(create.Target.Id))
                {
                    throw new System.ServiceModel.FaultException<OrganizationServiceFault>(
                        new OrganizationServiceFault { Message = "A record with matching key values already exists." });
                }
                return new CreateResponse { Results = { ["id"] = create.Target.Id } };
            case UpsertRequest upsert:
                return new UpsertResponse { Results = { ["Target"] = upsert.Target.ToEntityReference(), ["RecordCreated"] = false } };
            default:
                return request.RequestName == "InitializeFileBlocksUpload"
                    ? new OrganizationResponse { Results = { ["FileContinuationToken"] = "token" } }
                    : new OrganizationResponse();
        }
    }

    private static IEnumerable<Guid> IdsIn(OrganizationRequest request)
    {
        foreach (var value in request.Parameters.Values)
        {
            switch (value)
            {
                case Entity e: yield return e.Id; break;
                case EntityReference r: yield return r.Id; break;
                case EntityReferenceCollection c:
                    foreach (var r in c) yield return r.Id;
                    break;
            }
        }
    }

    private List<(string What, Guid[] Ids)> WritesTo(Guid id) => _writes.Where(w => w.Ids.Contains(id)).ToList();

    /// <summary>Runs after the state phase and keeps the import context, to read what was handed to it.</summary>
    private sealed class ContextProbe : IPostImportHandler
    {
        public ImportContext? Context { get; private set; }
        public bool CanHandle(string entityLogicalName) => true;
        public Task ExecuteAsync(string entityLogicalName, ImportContext context, CancellationToken cancellationToken)
        {
            Context = context;
            return Task.CompletedTask;
        }
    }

    private TieredImporter CreateImporter(IEnumerable<IRecordFilter>? filters = null, IPostImportHandler? probe = null)
    {
        var prober = new BulkOperationProber(_bulk.Object);
        return new TieredImporter(
            _pool.Object, _bulk.Object, Mock.Of<ICmtDataReader>(), Mock.Of<IDependencyGraphBuilder>(), Mock.Of<IExecutionPlanBuilder>(), _validator.Object,
            new DeferredFieldProcessor(_pool.Object, prober), new RelationshipProcessor(_pool.Object), prober,
            recordFilters: filters,
            postImportHandlers: probe != null ? new[] { probe } : null,
            stateTransitionProcessor: new StateTransitionProcessor(_pool.Object),
            fileColumnProcessor: new FileColumnProcessor(new FileColumnTransferHelper(_pool.Object)));
    }

    /// <summary>An inactive account with a deferred parent lookup to <paramref name="parent"/>.</summary>
    private static Entity InactiveAccount(Guid id, Guid parent) => new("account")
    {
        Id = id,
        ["name"] = "Account",
        ["parentaccountid"] = new EntityReference("account", parent),
        ["statecode"] = new OptionSetValue(1),
        ["statuscode"] = new OptionSetValue(2)
    };

    private static MigrationData AccountData(IReadOnlyList<Entity> accounts, ImportMode? tableMode = null) => new()
    {
        Schema = new MigrationSchema { Entities = new List<EntitySchema> { new() { LogicalName = "account", PrimaryIdField = "accountid", DisplayName = "Account", ImportMode = tableMode } } },
        EntityData = new Dictionary<string, IReadOnlyList<Entity>> { ["account"] = accounts }
    };

    private static ExecutionPlan Plan(Dictionary<string, IReadOnlyList<string>>? deferred = null, params string[] tables) => new()
    {
        Tiers = new List<ImportTier> { new() { TierNumber = 0, Entities = tables.ToList() } },
        DeferredFields = deferred ?? new Dictionary<string, IReadOnlyList<string>> { ["account"] = new List<string> { "parentaccountid" } }
    };

    #region P1: Create mode never changes a record that already exists

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateMode_ExistingRecord_GetsNothingButTheFailedCreate(bool useBulkApis)
    {
        var parent = Guid.NewGuid();
        var newAccount = Guid.NewGuid();
        var existing = Guid.NewGuid();
        _existing.Add(existing);
        var data = AccountData(new[]
        {
            new Entity("account") { Id = parent, ["name"] = "Parent" },
            InactiveAccount(newAccount, parent),
            InactiveAccount(existing, parent)
        });

        var result = await CreateImporter().ImportAsync(data, Plan(tables: "account"),
            new ImportOptions { Mode = ImportMode.Create, ContinueOnError = true, UseBulkApis = useBulkApis });

        var toExisting = WritesTo(existing);
        toExisting.Should().ContainSingle("only the create is sent to the record that already exists")
            .Which.What.Should().StartWith(useBulkApis ? "CreateMultiple" : "Create");
        WritesTo(newAccount).Select(w => w.What).Should().Contain(w => w.StartsWith("UpdateMultiple") || w == "Update")
            .And.Contain("SetState", "the new record still gets its deferred lookup and state");
        result.EntityResults.Single().FailureCount.Should().Be(1);
        result.EntityResults.Single().CreatedCount.Should().Be(2);
    }

    [Fact]
    public async Task CreateMode_FailedRecord_HasNoStateTransitionHandedToTheStatePhase()
    {
        // The state phase also refuses an unmapped record; this pins the entity phase on its own.
        var existing = Guid.NewGuid();
        var written = Guid.NewGuid();
        _existing.Add(existing);
        var parent = Guid.NewGuid();
        var data = AccountData(new[] { new Entity("account") { Id = parent, ["name"] = "Parent" }, InactiveAccount(written, parent), InactiveAccount(existing, parent) });
        var probe = new ContextProbe();

        await CreateImporter(probe: probe).ImportAsync(data, Plan(tables: "account"), new ImportOptions { Mode = ImportMode.Create, ContinueOnError = true });

        var transitions = probe.Context!.StateTransitions.GetTransitions("account").Select(t => t.RecordId).ToList();
        transitions.Should().Equal(written);
    }

    [Fact]
    public async Task CreateMode_DuplicateInTheFile_SecondCreateFails_AndTheIdGetsNoLaterWrites()
    {
        var parent = Guid.NewGuid();
        var duplicate = Guid.NewGuid();
        var data = AccountData(new[]
        {
            new Entity("account") { Id = parent, ["name"] = "Parent" },
            InactiveAccount(duplicate, parent),
            InactiveAccount(duplicate, parent)
        });

        var result = await CreateImporter().ImportAsync(data, Plan(tables: "account"),
            new ImportOptions { Mode = ImportMode.Create, ContinueOnError = true });

        WritesTo(duplicate).Should().OnlyContain(w => w.What.StartsWith("CreateMultiple"),
            "a failed id is not mapped, whichever occurrence failed");
        result.EntityResults.Single().FailureCount.Should().Be(1);
    }

    [Fact]
    public async Task MixedBatch_OnlyTheFailedRecordIsLeftOut()
    {
        var parent = Guid.NewGuid();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        _existing.Add(b);
        var data = AccountData(new[] { new Entity("account") { Id = parent, ["name"] = "Parent" }, InactiveAccount(a, parent), InactiveAccount(b, parent), InactiveAccount(c, parent) });

        await CreateImporter().ImportAsync(data, Plan(tables: "account"), new ImportOptions { Mode = ImportMode.Create, ContinueOnError = true });

        WritesTo(b).Should().OnlyContain(w => w.What.StartsWith("CreateMultiple"));
        foreach (var written in new[] { a, c })
        {
            WritesTo(written).Select(w => w.What).Should().Contain(w => w.StartsWith("UpdateMultiple")).And.Contain("SetState");
        }
    }

    [Fact]
    public async Task ResultThatDoesNotNameTheFailedRecord_RunsNoLaterPhaseForTheTable_AndSaysSo()
    {
        _failuresWithoutRecordId = true;
        var parent = Guid.NewGuid();
        var a = Guid.NewGuid();
        var existing = Guid.NewGuid();
        _existing.Add(existing);
        var data = AccountData(new[] { new Entity("account") { Id = parent, ["name"] = "Parent" }, InactiveAccount(a, parent), InactiveAccount(existing, parent) });

        var result = await CreateImporter().ImportAsync(data, Plan(tables: "account"), new ImportOptions { Mode = ImportMode.Create, ContinueOnError = true });

        _writes.Should().OnlyContain(w => w.What.StartsWith("CreateMultiple"), "no later phase runs for a table whose written records are not known");
        result.Warnings.Should().Contain(w => w.Code == ImportWarningCodes.LaterPhasesSkipped && w.Entity == "account");
        result.EntityResults.Single().LaterPhasesSkipped.Should().BeTrue();
        result.EntityResults.Single().Success.Should().BeFalse();
    }

    [Theory]
    [InlineData(1, 1, 1, true)]   // counts add up and the error names a record sent
    [InlineData(0, 1, 1, false)]  // fewer results than records: the write stopped part-way
    [InlineData(1, 0, 1, false)]  // an error for a record counted as a success
    [InlineData(1, 1, 0, false)]  // a failure without an error
    public void ProvenWrittenRecords_ProvesOnlyWhatTheResultSays(int success, int failure, int errorCount, bool proven)
    {
        var ok = new Entity("account", Guid.NewGuid());
        var bad = new Entity("account", Guid.NewGuid());
        var result = new BulkOperationResult
        {
            SuccessCount = success,
            FailureCount = failure,
            Errors = Enumerable.Range(0, errorCount).Select(_ => new BulkOperationError { RecordId = bad.Id }).ToList()
        };

        var written = new WrittenRecordSet();
        written.MarkWritten("account", new[] { ok, bad }, result);
        written.Contains("account", ok.Id).Should().Be(proven);
        written.Contains("account", bad.Id).Should().BeFalse();
        written.IsUnknown("account", ok.Id).Should().Be(!proven);
    }

    [Fact]
    public void ProvenWrittenRecords_ErrorListNamingTheSameRecordTwice_IsNotProof()
    {
        // #1934 r2 MF4: sent a, b, c; 1 succeeded, 2 failed, errors [a, a]: b and c cannot both be written.
        var a = new Entity("account", Guid.NewGuid());
        var b = new Entity("account", Guid.NewGuid());
        var c = new Entity("account", Guid.NewGuid());
        var result = new BulkOperationResult
        {
            SuccessCount = 1,
            FailureCount = 2,
            Errors = new[] { new BulkOperationError { RecordId = a.Id }, new BulkOperationError { RecordId = a.Id } }
        };

        var written = new WrittenRecordSet();
        written.MarkWritten("account", new[] { a, b, c }, result);
        written.Contains("account", b.Id).Should().BeFalse();
        written.Contains("account", c.Id).Should().BeFalse();
        written.IsUnknown("account", b.Id).Should().BeTrue();
    }

    [Theory]
    [InlineData(0, 1, 2, true, true, false)]   // stopped at the first row: the others were not written
    [InlineData(1, 1, 1, true, true, true)]    // one of the others was written, but not which one
    [InlineData(0, 1, 1, true, false, true)]   // one row has no outcome
    [InlineData(0, 1, 2, false, false, true)]  // the rejected row is not named
    public void RowsThatNeverRan_AreNotAnUncertainOutcome(
        int success, int failure, int notAttempted, bool named, bool accountedFor, bool othersUnknown)
    {
        var rows = Enumerable.Range(0, 3).Select(_ => new Entity("account", Guid.NewGuid())).ToArray();
        var result = new BulkOperationResult
        {
            SuccessCount = success, FailureCount = failure, NotAttemptedCount = notAttempted,
            Errors = new[] { new BulkOperationError { RecordId = named ? rows[0].Id : null } }
        };

        var written = new WrittenRecordSet();
        written.MarkWritten("account", rows, result).Should().Be(accountedFor);
        foreach (var other in rows.Skip(1))
        {
            written.Contains("account", other.Id).Should().BeFalse();
            written.IsUnknown("account", other.Id).Should().Be(othersUnknown);
            written.HasUnconfirmedAttempt("account", other.Id).Should().BeTrue("a lookup to it is not safe to send");
        }
    }

    [Fact]
    public async Task UnaccountedRecords_MakeTheImportNotASuccess_AndSaySo()
    {
        // A short response leaves no usable evidence for the missing records.
        _shortUpsertResult = true;
        var parent = Guid.NewGuid();
        var data = AccountData(new[]
        {
            new Entity("account") { Id = parent, ["name"] = "Parent" },
            InactiveAccount(Guid.NewGuid(), parent), InactiveAccount(Guid.NewGuid(), parent), InactiveAccount(Guid.NewGuid(), parent)
        });

        var result = await CreateImporter().ImportAsync(data, Plan(tables: "account"), new ImportOptions { Mode = ImportMode.Upsert, UseBulkApis = true });

        result.Success.Should().BeFalse();
        result.EntityResults.Single().SuccessCount.Should().Be(1);
        result.Warnings.Should().Contain(w => w.Code == ImportWarningCodes.LaterPhasesSkipped && w.Entity == "account");
        result.EntityResults.Single().LaterPhasesSkipped.Should().BeTrue();
        result.EntityResults.Single().Success.Should().BeFalse("the table is not [OK]: its records are unaccounted for");
        result.RecordsUnconfirmed.Should().Be(3, "one response was received for four submitted records");
        result.RecordsNotAttempted.Should().Be(0);
        _writes.Should().OnlyContain(w => w.What.StartsWith("UpsertMultiple"));
    }

    /// <summary>
    /// #1934 r3 MF-2: records by letter (a duplicate letter is a duplicate id in the file), the
    /// result's counts and the ids its errors name; whether the result proves which were written.
    /// </summary>
    [Theory]
    [InlineData("P a a b c", 3, 2, "b b", false)] // the file's duplicate a hides that one of a, a, c was not written
    [InlineData("P a a b", 3, 1, "b", true)]      // a legitimate duplicate: both copies of a succeeded
    [InlineData("P a a", 2, 1, "a", true)]        // Create: the second copy of a failed; a is left unmapped
    [InlineData("a a", 2, 0, "", true)]           // Upsert: both copies succeeded
    public void ProvenWrittenRecords_CountsOccurrences_NotDistinctIds(string file, int success, int failure, string errors, bool proven)
    {
        var ids = new Dictionary<char, Guid>();
        Guid Id(char c) => ids.TryGetValue(c, out var g) ? g : ids[c] = Guid.NewGuid();
        var records = file.Split(' ').Select(x => new Entity("account", Id(x[0]))).ToList();
        var result = new BulkOperationResult
        {
            SuccessCount = success,
            FailureCount = failure,
            Errors = errors.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(x => new BulkOperationError { RecordId = Id(x[0]) }).ToList()
        };

        var written = new WrittenRecordSet();
        written.MarkWritten("account", records, result);
        foreach (var id in ids.Values)
        {
            var failed = result.Errors.Any(error => error.RecordId == id);
            written.Contains("account", id).Should().Be(proven && !failed);
            if (!failed) written.IsUnknown("account", id).Should().Be(!proven);
        }
    }

    [Fact]
    public void ProvenWrittenRecords_ErrorNamingARecordNotSent_IsNotProof()
    {
        var sent = new Entity("account", Guid.NewGuid());
        var result = new BulkOperationResult
        {
            SuccessCount = 0,
            FailureCount = 1,
            Errors = new[] { new BulkOperationError { Index = 0, RecordId = Guid.NewGuid() } }
        };

        var written = new WrittenRecordSet();
        written.MarkWritten("account", new[] { sent }, result);
        written.Contains("account", sent.Id).Should().BeFalse();
        written.IsUnknown("account", sent.Id).Should().BeTrue();
    }

    #endregion

    #region P2: a record a filter left out receives no later write

    private sealed class LeaveOut(Guid id) : IRecordFilter
    {
        public bool CanHandle(string entityLogicalName) => true;
        public bool ShouldSkip(Entity record, ImportContext context) => record.Id == id;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FilteredRecord_ReceivesNoWriteInAnyPhase(bool useBulkApis)
    {
        var parent = Guid.NewGuid();
        var a = Guid.NewGuid();
        var filtered = Guid.NewGuid();
        var data = AccountData(new[] { new Entity("account") { Id = parent, ["name"] = "Parent" }, InactiveAccount(a, parent), InactiveAccount(filtered, parent) });

        var result = await CreateImporter(new[] { new LeaveOut(filtered) }).ImportAsync(data, Plan(tables: "account"),
            new ImportOptions { Mode = ImportMode.Upsert, UseBulkApis = useBulkApis });

        WritesTo(filtered).Should().BeEmpty();
        WritesTo(a).Should().NotBeEmpty();
        result.EntityResults.Sum(e => e.SkippedCount).Should().Be(1);
    }

    #endregion

    #region #1934 r2 MF2: a reference to a record of the file that was not written

    private sealed class ExcludeMarkedOccurrence : IRecordFilter
    {
        public bool CanHandle(string entityLogicalName) => entityLogicalName == "account";
        public bool ShouldSkip(Entity record, ImportContext context) =>
            record.GetAttributeValue<string>("name") == "Excluded";
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ExcludedDuplicate_CannotBorrowConfirmedSiblingForLaterEffects(bool filtered, bool excludedFirst)
    {
        var (parent, duplicate, contact) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var data = AccountsAndContact(parent, duplicate, contact, association: true);
        var omitted = InactiveAccount(duplicate, parent);
        omitted["name"] = "Excluded";
        var missing = Guid.NewGuid();
        if (!filtered)
        {
            data.Schema.Entities = data.Schema.Entities.Append(new EntitySchema { LogicalName = "team" }).ToArray();
            _failing.Add(missing);
            omitted["missingid"] = new EntityReference("team", missing);
        }
        var accepted = new Entity("account", duplicate) { ["name"] = "Accepted" };
        var siblingRows = excludedFirst ? new[] { omitted, accepted } : new[] { accepted, omitted };
        var referencingDuplicate = new Entity("contact", Guid.NewGuid()) { ["parentcustomerid"] = accepted.ToEntityReference() };
        data.EntityData = new Dictionary<string, IReadOnlyList<Entity>>
        {
            ["account"] = new[] { data.EntityData["account"][0] }.Concat(siblingRows).ToList(),
            ["contact"] = data.EntityData["contact"].Append(referencingDuplicate).ToList(),
            ["team"] = new[] { new Entity("team", missing) }
        };
        data.RelationshipData["contact"][0].TargetIds = new List<Guid> { duplicate };
        data.FileData = new Dictionary<string, IReadOnlyList<FileColumnData>>
        {
            ["account"] = new[] { new FileColumnData
            {
                RecordId = duplicate, FieldName = "new_document", FileName = "synthetic.txt",
                MimeType = "text/plain", Data = new byte[] { 1 }
            } }
        };
        var plan = TwoTiers();
        if (!filtered)
            plan.Tiers = new[] { new ImportTier { Entities = new[] { "team" } } }.Concat(plan.Tiers).ToList();
        var result = await CreateImporter(filtered ? new[] { new ExcludeMarkedOccurrence() } : null)
            .ImportAsync(data, plan, new ImportOptions { Mode = ImportMode.Create, ContinueOnError = true });

        var table = result.EntityResults.Single(e => e.EntityLogicalName == "account");
        table.SuccessCount.Should().Be(2, "both the parent and accepted sibling were created");
        table.SkippedCount.Should().Be(filtered ? 1 : 0);
        table.FailureCount.Should().Be(filtered ? 0 : 1);
        if (filtered)
            _creates.Should().Contain(e => e.Id == referencingDuplicate.Id);
        else
            result.Errors.Should().ContainSingle(e => e.RecordId == referencingDuplicate.Id && e.Message.Contains("parentcustomerid"));
        WritesTo(duplicate).Should().ContainSingle().Which.What.Should().StartWith("Create");
        result.RelationshipsSkipped.Should().Be(1);
        result.Warnings.Should().Contain(w => w.Entity == "account" && w.Code == ImportWarningCodes.LaterPhasesSkipped);
    }

    private static MigrationData AccountsAndContact(Guid parent, Guid child, Guid contact, bool association) => new()
    {
        Schema = new MigrationSchema
        {
            Entities = new List<EntitySchema>
            {
                new() { LogicalName = "account", PrimaryIdField = "accountid", DisplayName = "Account" },
                new() { LogicalName = "contact", PrimaryIdField = "contactid", DisplayName = "Contact" }
            }
        },
        EntityData = new Dictionary<string, IReadOnlyList<Entity>>
        {
            // child has a DEFERRED lookup to parent; the contact (a later tier) a NON-DEFERRED one.
            ["account"] = new[] { new Entity("account") { Id = parent, ["name"] = "P" }, new Entity("account") { Id = child, ["name"] = "C", ["parentaccountid"] = new EntityReference("account", parent) } },
            ["contact"] = new[] { new Entity("contact") { Id = contact, ["lastname"] = "X", ["parentcustomerid"] = new EntityReference("account", parent) } }
        },
        RelationshipData = association
            ? new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>
            {
                ["contact"] = new[] { new ManyToManyRelationshipData { RelationshipName = "contact_account", SourceEntityName = "contact", SourceId = contact, TargetEntityName = "account", TargetIds = new List<Guid> { parent } } }
            }
            : new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>()
    };

    private static ExecutionPlan TwoTiers() => new()
    {
        Tiers = new List<ImportTier> { new() { TierNumber = 0, Entities = new List<string> { "account" } }, new() { TierNumber = 1, Entities = new List<string> { "contact" } } },
        DeferredFields = new Dictionary<string, IReadOnlyList<string>> { ["account"] = new List<string> { "parentaccountid" } }
    };

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task UnwrittenParent_DefaultPolicyWithholdsLookupAndReportsFailure(bool bulk, bool exists)
    {
        var (parent, child, contact) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        (exists ? _existing : _failing).Add(parent);
        var result = await CreateImporter().ImportAsync(AccountsAndContact(parent, child, contact, association: true),
            TwoTiers(), new ImportOptions { Mode = ImportMode.Create, ContinueOnError = true, UseBulkApis = bulk });

        result.Success.Should().BeFalse();
        _existenceQueries.Should().BeEmpty();
        WritesTo(contact).Should().BeEmpty("the default policy must withhold a row with an unresolved reference");
        _updates.Should().NotContain(e => e.Contains("parentaccountid"));
        _writes.Should().NotContain(w => w.What == "Associate");
        result.Errors.Should().ContainSingle(e => e.EntityLogicalName == "contact" && e.RecordId == contact &&
            e.Pattern == UnresolvedLookupException.ErrorPattern);
        result.RelationshipsSkipped.Should().Be(1);
    }

    [Fact]
    public async Task CircularPlan_ImmediateReferenceToPendingTableIsSent()
    {
        var account = Guid.NewGuid();
        var contact = Guid.NewGuid();
        var data = AccountsAndContact(account, Guid.NewGuid(), contact, association: false);
        data.Schema.Entities[0].Fields = new[] { new FieldSchema { LogicalName = "primarycontactid", Type = "lookup", LookupEntity = "contact" } };
        data.Schema.Entities[1].Fields = new[] { new FieldSchema { LogicalName = "parentcustomerid", Type = "lookup", LookupEntity = "account" } };
        data.EntityData["account"][0]["primarycontactid"] = new EntityReference("contact", contact);
        // An SDK caller's plan can write a table before the one it refers to without deferring the lookup.
        var plan = new ExecutionPlan
        {
            Tiers = new List<ImportTier> { new() { TierNumber = 0, Entities = new[] { "contact", "account" } } },
            DeferredFields = new Dictionary<string, IReadOnlyList<string>> { ["account"] = new[] { "primarycontactid" } }
        };

        var result = await CreateImporter().ImportAsync(data, plan,
            new ImportOptions { Mode = ImportMode.Create, MaxParallelEntities = 1 });
        result.Success.Should().BeTrue();
        _creates.First().Id.Should().Be(contact);
        _creates.First().GetAttributeValue<EntityReference>("parentcustomerid").Id.Should().Be(account);
    }

    [Theory]
    [InlineData("SetState")]
    [InlineData("Associate")]
    public async Task RejectedLaterWrite_FailsTheImportAndIsInEveryReport(string request)
    {
        // Every record is written. The state change or the link is then refused.
        _rejectedRequests.Add(request);
        var account = Guid.NewGuid();
        var contact = Guid.NewGuid();
        var data = AccountsAndContact(account, Guid.NewGuid(), contact, association: request == "Associate");
        if (request == "SetState")
        {
            data.EntityData["account"][0]["statecode"] = new OptionSetValue(1);
            data.EntityData["account"][0]["statuscode"] = new OptionSetValue(2);
        }
        var expectedPhase = request == "SetState" ? MigrationPhase.ProcessingStateTransitions : MigrationPhase.ProcessingRelationships;
        MigrationResult? completed = null;
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Complete(It.IsAny<MigrationResult>())).Callback<MigrationResult>(r => completed = r);
        var dir = Directory.CreateTempSubdirectory("ppds-later-phase-");
        try
        {
            using var output = new ImportOutputManager(Path.Combine(dir.FullName, "run"));
            var result = await CreateImporter().ImportAsync(data, TwoTiers(), new ImportOptions
            {
                Mode = ImportMode.Create, ContinueOnError = true, OutputManager = output, ErrorCallback = output.LogError
            }, progress.Object);
            await output.WriteSummaryAsync(result, null, null);

            result.Success.Should().BeFalse();
            result.RecordsImported.Should().Be(3, "every record was written");
            var error = result.Errors.Should().ContainSingle().Subject;
            error.Phase.Should().Be(expectedPhase);
            error.RecordId.Should().NotBeNull();
            error.EntityLogicalName.Should().NotBeNullOrEmpty();
            error.Message.Should().Contain("Refused by a rule").And.NotContain("do-not-print");
            if (request == "Associate")
            {
                error.Message.Should().Contain("contact_account").And.Contain(account.ToString());
                error.RecordId.Should().Be(contact);
            }
            else
            {
                error.RecordId.Should().Be(account);
            }

            output.Dispose();
            var line = File.ReadAllLines(Path.Combine(dir.FullName, "run.errors.jsonl")).Should().ContainSingle().Subject;
            line.Should().Contain(error.RecordId.ToString()).And.Contain("Refused by a rule").And.NotContain("do-not-print");
            using var summary = System.Text.Json.JsonDocument.Parse(File.ReadAllText(output.SummaryPath));
            summary.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
            // Every record was written. One without its state is incomplete. A rejected link has its own count.
            summary.RootElement.GetProperty("recordsFailed").GetInt32().Should().Be(0);
            result.RecordsIncomplete.Should().Be(request == "SetState" ? 1 : 0);
            if (request == "SetState")
                summary.RootElement.GetProperty("recordsIncomplete").GetInt32().Should().Be(1);
            line.Should().Contain($"\"phase\":\"{expectedPhase}\"");
            completed!.FailureCount.Should().Be(request == "SetState" ? 1 : 0);
            (completed.RelationshipsFailed ?? 0).Should().Be(request == "Associate" ? 1 : 0);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    public enum FailingStep { Lookup, File, State, Publication, Association }

    public static IEnumerable<object[]> FailingSteps() =>
        from step in Enum.GetValues<FailingStep>()
        from continueOnError in new[] { true, false }
        select new object[] { step, continueOnError };

    private static readonly DateTime Due = new(2026, 3, 2, 9, 30, 0, DateTimeKind.Utc);

    /// <summary>An archive with a due date and an unmarked date in two tables, written and read back (#2082).</summary>
    private static async Task<MigrationData> DatedArchive(DateMode mode, DateTime exportedAt, ImportMode? tableMode = null, DateTime? due = null)
    {
        EntitySchema Table(string name) => new()
        {
            LogicalName = name, DisplayName = name, PrimaryIdField = name + "id", PrimaryNameField = "name", ImportMode = tableMode,
            Fields = new[]
            {
                new FieldSchema { LogicalName = "due", DisplayName = "Due", Type = "datetime", DateMode = mode },
                new FieldSchema { LogicalName = "born", DisplayName = "Born", Type = "datetime" }
            }
        };
        Entity Row(string name) => new(name, Guid.NewGuid()) { ["due"] = due ?? Due, ["born"] = Due };
        using var stream = new MemoryStream();
        await new CmtDataWriter().WriteAsync(new MigrationData
        {
            Schema = new MigrationSchema { Entities = new[] { Table("account"), Table("contact") } },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>> { ["account"] = new[] { Row("account") }, ["contact"] = new[] { Row("contact") } },
            ExportedAt = exportedAt
        }, stream);
        stream.Position = 0;
        return await new CmtDataReader(new CmtSchemaReader()).ReadAsync(stream);
    }

    private static readonly ImportOptions CreateRows = new() { Mode = ImportMode.Create, UseBulkApis = true };

    [Theory]
    [InlineData(DateMode.Absolute, 0)]
    [InlineData(DateMode.Relative, 21 * 24)]
    [InlineData(DateMode.RelativeDaily, 18 * 24)]
    [InlineData(DateMode.RelativeExact, 17 * 24 + 14)]
    public async Task AgedArchive_MovesTheMarkedDates_ByTheTimeSinceTheExport_AlikeInEveryTable(DateMode mode, int hours)
    {
        var data = await DatedArchive(mode, DateTime.UtcNow.AddDays(-17).AddHours(-14));

        var result = await CreateImporter().ImportAsync(data, Plan(tables: new[] { "account", "contact" }), CreateRows);

        result.Success.Should().BeTrue();
        _creates.Should().HaveCount(2);
        var dates = _creates.Select(row => row.GetAttributeValue<DateTime>("due")).Distinct().ToList();
        dates.Should().ContainSingle("every table moves by the same amount")
            .Which.Should().BeCloseTo(Due.AddHours(hours), TimeSpan.FromMinutes(5));
        _creates.Should().OnlyContain(row => row.GetAttributeValue<DateTime>("born") == Due);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RelativeDates_WithoutAUsableExportTime_AreRefusedBeforeAnyWrite(bool inTheFuture)
    {
        var data = await DatedArchive(DateMode.Relative, DateTime.UtcNow.AddDays(-30));
        data.ExportedAt = inTheFuture ? DateTime.UtcNow.AddDays(2) : default;

        var act = () => CreateImporter().ImportAsync(data, Plan(tables: new[] { "account", "contact" }), CreateRows);

        var refusal = (await act.Should().ThrowAsync<ImportRefusedException>()).Which;
        refusal.Reason.Should().Be("ExportTimeUnknown");
        refusal.Message.Should().Contain("account.due").And.Contain("contact.due").And.Contain("Nothing was imported").And.NotContain("born");
        _writes.Should().BeEmpty();
    }

    [Theory]
    [InlineData(DateMode.Absolute, null)]
    [InlineData(DateMode.Relative, ImportMode.Skip)]
    public async Task NoExportTime_IsAccepted_WhenNoTableToImportMovesDates(DateMode mode, ImportMode? tableMode)
    {
        var data = await DatedArchive(mode, DateTime.UtcNow, tableMode);
        data.ExportedAt = default;

        var result = await CreateImporter().ImportAsync(data, Plan(tables: new[] { "account", "contact" }), CreateRows);

        result.Success.Should().BeTrue();
        _creates.Should().OnlyContain(row => row.GetAttributeValue<DateTime>("due") == Due);
    }

    [Fact]
    public async Task ExportClockSlightlyAhead_MovesNothing()
    {
        var data = await DatedArchive(DateMode.RelativeExact, DateTime.UtcNow.AddMinutes(10));

        await CreateImporter().ImportAsync(data, Plan(tables: new[] { "account", "contact" }), CreateRows);

        _creates.Should().HaveCount(2).And.OnlyContain(row => row.GetAttributeValue<DateTime>("due") == Due);
    }

    [Fact]
    public async Task DateThatWouldPassTheLastPossibleYear_IsRefusedBeforeAnyWrite()
    {
        var data = await DatedArchive(DateMode.Relative, DateTime.UtcNow.AddDays(-30), due: new DateTime(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc));

        var act = () => CreateImporter().ImportAsync(data, Plan(tables: new[] { "account", "contact" }), CreateRows);

        var refusal = (await act.Should().ThrowAsync<ImportRefusedException>()).Which;
        refusal.Reason.Should().Be("DateOutOfRange");
        refusal.Message.Should().Contain("account.due");
        _writes.Should().BeEmpty();
    }

    [Theory]
    [InlineData(ImportMode.Create, "task", "activityid", "activityid")]
    [InlineData(ImportMode.Update, "task", "activityid", "activityid")]
    [InlineData(ImportMode.Upsert, "task", "activityid", "activityid")]
    [InlineData(ImportMode.Upsert, "account", "accountid", "accountid")]
    [InlineData(ImportMode.Upsert, "account", "", "accountid")]
    public async Task RecordId_IsSentInTheTablesOwnKeyColumn(ImportMode mode, string table, string schemaKey, string expected)
    {
        // An activity has no "taskid": Dataverse refuses the whole request when it is sent (#2447).
        var upserts = new List<Entity>();
        _bulk.Setup(x => x.UpsertMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> r, BulkOperationOptions _, DataverseClientOptions _, IProgress<ProgressSnapshot> _, CancellationToken _) =>
            {
                upserts.AddRange(r);
                return new BulkOperationResult { SuccessCount = 1, Errors = Array.Empty<BulkOperationError>() };
            });
        var id = Guid.NewGuid();
        var data = new MigrationData
        {
            Schema = new MigrationSchema { Entities = new[] { new EntitySchema { LogicalName = table, PrimaryIdField = schemaKey } } },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>> { [table] = new[] { new Entity(table, id) { ["subject"] = "S" } } }
        };

        await CreateImporter().ImportAsync(data, Plan(tables: table), new ImportOptions { Mode = mode, UseBulkApis = true });

        var written = _creates.Concat(_updates).Concat(upserts).Should().ContainSingle().Subject;
        written.Attributes.Keys.Should().BeEquivalentTo(expected, "subject");
        written[expected].Should().Be(id);
    }

    [Theory]
    [InlineData(ImportMode.Create)]
    [InlineData(ImportMode.Upsert)]
    public async Task DuplicateRule_IsWrittenWithItsTableNamesAndNotWithTheSourcesTypeCodes(ImportMode mode)
    {
        // The type code of a custom table differs between environments. The column rules are those Dataverse reports.
        var fields = new Dictionary<string, FieldValidity>(StringComparer.OrdinalIgnoreCase)
        {
            ["name"] = new(true, false), ["baseentityname"] = new(true, false), ["matchingentityname"] = new(true, false),
            ["baseentitytypecode"] = new(false, false), ["matchingentitytypecode"] = new(false, false)
        };
        _validator.Setup(v => v.LoadTargetFieldMetadataAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FieldMetadataCollection(new Dictionary<string, Dictionary<string, FieldValidity>> { ["duplicaterule"] = fields }));
        var rules = new SchemaValidator(_pool.Object);
        _validator.Setup(v => v.ShouldIncludeField(It.IsAny<string>(), It.IsAny<ImportMode>(), It.IsAny<IReadOnlyDictionary<string, FieldValidity>?>(), out It.Ref<string?>.IsAny))
            .Returns((string field, ImportMode m, IReadOnlyDictionary<string, FieldValidity>? metadata, out string? reason) => rules.ShouldIncludeField(field, m, metadata, out reason));
        var sent = new List<Entity>();
        _bulk.Setup(x => x.UpsertMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> r, BulkOperationOptions _, DataverseClientOptions _, IProgress<ProgressSnapshot> _, CancellationToken _) =>
            {
                sent.AddRange(r);
                return new BulkOperationResult { SuccessCount = sent.Count, Errors = Array.Empty<BulkOperationError>() };
            });
        var rule = new Entity("duplicaterule", Guid.NewGuid())
        {
            ["name"] = "R", ["baseentityname"] = "new_city", ["matchingentityname"] = "new_state",
            ["baseentitytypecode"] = new OptionSetValue(10840), ["matchingentitytypecode"] = new OptionSetValue(10841)
        };
        var data = new MigrationData
        {
            Schema = new MigrationSchema { Entities = new[] { new EntitySchema { LogicalName = "duplicaterule", PrimaryIdField = "duplicateruleid" } } },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>> { ["duplicaterule"] = new[] { rule } }
        };

        var result = await CreateImporter(probe: new DuplicateRuleHandler(_pool.Object)).ImportAsync(
            data, Plan(tables: "duplicaterule"), new ImportOptions { Mode = mode });

        result.Success.Should().BeTrue();
        var written = (mode == ImportMode.Create ? _creates : sent.AsEnumerable()).Should().ContainSingle().Subject;
        written.GetAttributeValue<string>("baseentityname").Should().Be("new_city");
        written.GetAttributeValue<string>("matchingentityname").Should().Be("new_state");
        written.Attributes.Keys.Should().NotContain(new[] { "baseentitytypecode", "matchingentitytypecode" });
        _writes.Should().ContainSingle(w => w.What == "PublishDuplicateRule");
    }

    [Theory]
    [MemberData(nameof(FailingSteps))]
    public async Task FailedLaterStep_FailsTheImportAndNamesTableRecordAndPhase(FailingStep step, bool continueOnError)
    {
        // Every record is written, and has something to do in every later step. One step is then refused.
        var (parent, child, contact, rule) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var data = EveryLaterStep(parent, child, contact, rule);
        if (step == FailingStep.Lookup)
            RejectLookupsOf(child);
        else
            _rejectedRequests.Add(RequestOf(step));
        var (table, record, phase) = step switch
        {
            FailingStep.Lookup => ("account", child, MigrationPhase.ProcessingDeferredFields),
            FailingStep.File => ("account", child, MigrationPhase.ProcessingFiles),
            FailingStep.State => ("account", child, MigrationPhase.ProcessingStateTransitions),
            FailingStep.Publication => ("duplicaterule", rule, MigrationPhase.ProcessingStateTransitions),
            _ => ("contact", contact, MigrationPhase.ProcessingRelationships)
        };
        var logged = new List<MigrationError>();
        MigrationResult? completed = null;
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Complete(It.IsAny<MigrationResult>())).Callback<MigrationResult>(r => completed = r);

        var result = await CreateImporter(probe: new DuplicateRuleHandler(_pool.Object)).ImportAsync(data, EveryStepPlan(),
            new ImportOptions { Mode = ImportMode.Create, ContinueOnError = continueOnError, ErrorCallback = logged.Add }, progress.Object);

        result.Success.Should().BeFalse();
        result.RecordsImported.Should().Be(4, "every record was written");
        var error = result.Errors.Should().ContainSingle().Subject;
        (error.EntityLogicalName, error.RecordId, error.Phase).Should().Be((table, record, phase));
        error.Message.Should().Contain("Refused by a rule").And.NotContain("do-not-print");
        logged.Should().ContainSingle().Which.Should().BeSameAs(error);
        result.RecordsIncomplete.Should().Be(step == FailingStep.Association ? 0 : 1);
        result.RelationshipsFailed.Should().Be(step == FailingStep.Association ? 1 : 0);

        // A lookup rejected in bulk, a state change and a rule publication go on to the next step in both modes, as before.
        var stops = !continueOnError && (step is FailingStep.File or FailingStep.Association);
        foreach (var later in Enum.GetValues<FailingStep>().Where(s => s > step))
            _writes.Any(w => w.What == RequestOf(later)).Should().Be(!stops, "{0} follows {1}", later, step);
        var skipped = result.Warnings.Where(w => w.Code == ImportWarningCodes.LaterPhasesSkipped).ToList();
        if (stops && step != FailingStep.Association)
        {
            var message = skipped.Should().ContainSingle().Subject.Message;
            message.Should().Contain("1 state or status change(s), 1 duplicate rule publication(s), 1 many-to-many association(s)")
                .And.EndWith("import all of the data again in Upsert mode.");
        }
        else
        {
            skipped.Should().BeEmpty();
        }

        if (stops)
        {
            completed.Should().BeNull();
            progress.Verify(p => p.Error(It.Is<Exception>(e => e.Message.StartsWith($"{table} {record}: ")), It.IsAny<string?>()), Times.Once);
        }
        else
        {
            completed!.Success.Should().BeFalse();
            completed.RecordsIncomplete.Should().Be(step == FailingStep.Association ? null : 1);
            completed.FailureCount.Should().Be(step == FailingStep.Association ? 0 : 1);
        }
    }

    [Fact]
    public async Task RecordThatMissedTwoSteps_IsOneIncompleteRecord()
    {
        var child = Guid.NewGuid();
        _rejectedRequests.UnionWith(new[] { RequestOf(FailingStep.File), RequestOf(FailingStep.State) });
        MigrationResult? completed = null;
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Complete(It.IsAny<MigrationResult>())).Callback<MigrationResult>(r => completed = r);

        var result = await CreateImporter(probe: new DuplicateRuleHandler(_pool.Object)).ImportAsync(
            EveryLaterStep(Guid.NewGuid(), child, Guid.NewGuid(), Guid.NewGuid()), EveryStepPlan(),
            new ImportOptions { Mode = ImportMode.Create, ContinueOnError = true }, progress.Object);

        result.Errors.Should().HaveCount(2).And.OnlyContain(e => e.RecordId == child);
        result.RecordsIncomplete.Should().Be(1);
        completed!.FailureCount.Should().Be(2, "it counts operations");
        completed.RecordsIncomplete.Should().Be(1);
        completed.EntityFailureCount.Should().Be(0);
    }

    [Fact]
    public async Task CancelledBetweenSteps_SaysWhichStepsTheWrittenRecordsDidNotGet()
    {
        using var stop = new CancellationTokenSource();
        var child = Guid.NewGuid();
        _bulk.Setup(x => x.UpdateMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string e, IEnumerable<Entity> r, BulkOperationOptions _, DataverseClientOptions _, IProgress<ProgressSnapshot> _, CancellationToken _) =>
            {
                stop.Cancel();
                return BulkSucceed("UpdateMultiple " + e, r.ToList());
            });
        ImportResult? receipt = null;
        var messages = new List<string>();
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.IsAny<ProgressEventArgs>())).Callback<ProgressEventArgs>(e => messages.Add(e.Message ?? ""));
        progress.As<IProgress<ImportResult>>().Setup(p => p.Report(It.IsAny<ImportResult>())).Callback<ImportResult>(r => receipt = r);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateImporter(probe: new DuplicateRuleHandler(_pool.Object)).ImportAsync(
            EveryLaterStep(Guid.NewGuid(), child, Guid.NewGuid(), Guid.NewGuid()), EveryStepPlan(),
            new ImportOptions { Mode = ImportMode.Create }, progress.Object, stop.Token));

        var warning = receipt!.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.LaterPhasesSkipped).Subject.Message;
        warning.Should().Contain("1 state or status change(s)").And.Contain("1 many-to-many association(s)")
            .And.EndWith("To finish, import all of the data again in Upsert mode.");
        messages.Should().Contain("Warning: " + warning);
        receipt.Success.Should().BeFalse();
    }

    public enum StateStop { Cancelled, TimedOut, ReporterFailed }

    [Theory]
    [InlineData(StateStop.Cancelled, 2)]
    [InlineData(StateStop.TimedOut, 2)]
    [InlineData(StateStop.ReporterFailed, 50)]
    public async Task StoppedDuringTheStateChanges_KeepsTheRefusedOnes(StateStop how, int stopAt)
    {
        // The first state change is refused. The import then stops at a later one, before the step returns.
        var accounts = Enumerable.Range(0, 60).Select(i => new Entity("account", Guid.NewGuid())
        {
            ["name"] = $"A{i}", ["statecode"] = new OptionSetValue(1), ["statuscode"] = new OptionSetValue(2)
        }).ToList();
        using var stop = new CancellationTokenSource();
        _onRequest = (name, number) =>
        {
            if (name != "SetState")
                return;
            if (number == 1)
                throw LinkFaults.Fault(-2147220891, RejectionReason);
            if (number == stopAt && how == StateStop.Cancelled)
                stop.Cancel();
            if (number == stopAt && how != StateStop.ReporterFailed)
                throw new TaskCanceledException("No answer");
        };
        ImportResult? receipt = null;
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Phase == MigrationPhase.ProcessingStateTransitions && e.Current == 50)))
            .Throws(new InvalidOperationException("reporter failed"));
        progress.As<IProgress<ImportResult>>().Setup(p => p.Report(It.IsAny<ImportResult>())).Callback<ImportResult>(r => receipt = r);

        try
        {
            receipt = await CreateImporter().ImportAsync(AccountData(accounts), Plan(tables: "account"),
                new ImportOptions { Mode = ImportMode.Create, ContinueOnError = true }, progress.Object, stop.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException)
        {
        }

        _writes.Count(w => w.What == "SetState").Should().Be(stopAt);
        receipt!.Success.Should().BeFalse();
        receipt.RecordsImported.Should().Be(60);
        receipt.RecordsIncomplete.Should().Be(1);
        var error = receipt.Errors.Should().ContainSingle(e => e.RecordId != null).Subject;
        error.RecordId.Should().Be(_writes.First(w => w.What == "SetState").Ids.Single(), "the first change was refused");
        error.EntityLogicalName.Should().Be("account");
        error.Phase.Should().Be(MigrationPhase.ProcessingStateTransitions);
        error.Message.Should().Contain("Refused by a rule").And.NotContain("do-not-print");
        receipt.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.LaterPhasesSkipped)
            .Which.Message.Should().Contain($"Not attempted: {60 - stopAt} state or status change(s).");
    }

    // Four accounts with a file and a state change each, four rules to publish, and four contacts with a link each.
    private static MigrationData FourOfEverything()
    {
        Entity[] Four(string table, Action<Entity>? fill = null) => Enumerable.Range(0, 4).Select(_ =>
        {
            var row = new Entity(table, Guid.NewGuid()) { ["name"] = "N" };
            fill?.Invoke(row);
            return row;
        }).ToArray();
        var accounts = Four("account", row =>
        {
            row["statecode"] = new OptionSetValue(1);
            row["statuscode"] = new OptionSetValue(2);
        });
        var contacts = Four("contact");
        return new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities = new[] { "account", "contact", "duplicaterule" }
                    .Select(table => new EntitySchema { LogicalName = table, PrimaryIdField = table + "id" }).ToList()
            },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>
            {
                ["account"] = accounts, ["contact"] = contacts, ["duplicaterule"] = Four("duplicaterule")
            },
            RelationshipData = new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>
            {
                ["contact"] = contacts.Select((contact, i) => new ManyToManyRelationshipData
                {
                    RelationshipName = "contact_account", SourceEntityName = "contact", SourceId = contact.Id,
                    TargetEntityName = "account", TargetIds = new List<Guid> { accounts[i].Id }
                }).ToList()
            },
            FileData = new Dictionary<string, IReadOnlyList<FileColumnData>>
            {
                ["account"] = accounts.Select(account => new FileColumnData
                {
                    RecordId = account.Id, FieldName = "new_document", FileName = "synthetic.txt", MimeType = "text/plain", Data = new byte[] { 1 }
                }).ToList()
            }
        };
    }

    private const string Links = "many-to-many association(s)", Rules = "duplicate rule publication(s)",
        States = "state or status change(s)", Files = "file upload(s)";

    [Theory]
    [InlineData(FailingStep.File, true, $"Not attempted: 2 {Files}, 4 {States}, 4 {Rules}, 4 {Links}. Sent, but not confirmed: 1 {Files}. To finish, ")]
    [InlineData(FailingStep.State, true, $"Not attempted: 2 {States}, 4 {Rules}, 4 {Links}. Sent, but not confirmed: 1 {States}. To finish, ")]
    [InlineData(FailingStep.Publication, true, $"Not attempted: 2 {Rules}, 4 {Links}. Sent, but not confirmed: 1 {Rules}. To finish, ")]
    // A link request is always waited for.
    [InlineData(FailingStep.Association, true, $"Not attempted: 2 {Links}. To finish, ")]
    // Without cancellation, a refused file or link stops the import.
    [InlineData(FailingStep.File, false, $"Not attempted: 2 {Files}, 4 {States}, 4 {Rules}, 4 {Links}. Correct the error, then ")]
    [InlineData(FailingStep.Association, false, $"Not attempted: 2 {Links}. Correct the error, then ")]
    public async Task StoppedAtTheSecondItemOfAStep_SaysWhatIsLeftOfThatStepAndTheLaterOnes(FailingStep step, bool cancel, string expected)
    {
        using var stop = new CancellationTokenSource();
        _onRequest = (name, number) =>
        {
            if (name != RequestOf(step) || number != 2)
                return;
            if (!cancel)
                throw LinkFaults.Fault(-2147220891, RejectionReason);
            stop.Cancel();
            if (step != FailingStep.Association)
                throw new OperationCanceledException(stop.Token);
        };
        ImportResult? receipt = null;
        var progress = new Mock<IProgressReporter>();
        progress.As<IProgress<ImportResult>>().Setup(p => p.Report(It.IsAny<ImportResult>())).Callback<ImportResult>(r => receipt = r);

        try
        {
            receipt = await CreateImporter(probe: new DuplicateRuleHandler(_pool.Object)).ImportAsync(FourOfEverything(), EveryStepPlan(),
                new ImportOptions { Mode = ImportMode.Create, ContinueOnError = cancel }, progress.Object, stop.Token);
        }
        catch (OperationCanceledException) when (cancel)
        {
        }

        _writes.Count(w => w.What == RequestOf(step)).Should().Be(2);
        receipt!.RecordsImported.Should().Be(12);
        receipt.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.LaterPhasesSkipped).Which.Message.Should().Be(
            $"The import stopped after the records were written. {expected}import all of the data again in Upsert mode.");
    }

    private async Task<ImportResult> StopFourOfEverythingAsync(
        MigrationData data, CancellationTokenSource stop, IPostImportHandler? handler = null, Action<ProgressEventArgs>? onProgress = null)
    {
        ImportResult? receipt = null;
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.IsAny<ProgressEventArgs>())).Callback<ProgressEventArgs>(e => onProgress?.Invoke(e));
        progress.As<IProgress<ImportResult>>().Setup(p => p.Report(It.IsAny<ImportResult>())).Callback<ImportResult>(r => receipt = r);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateImporter(probe: handler).ImportAsync(
            data, EveryStepPlan(), new ImportOptions { Mode = ImportMode.Create, ContinueOnError = true }, progress.Object, stop.Token));
        return receipt!;
    }

    private static string LeftUndone(ImportResult result) =>
        result.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.LaterPhasesSkipped).Subject.Message;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstStateChangeIsNotNeededOrFailsBeforeItIsSent_IsNotAmongTheOnesNotAttempted(bool notNeeded)
    {
        // The first change needs no request, or its connection can't be opened. The first request then gets no answer.
        _nextStateIsSet = notNeeded;
        var failAcquire = false;
        _pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (!failAcquire)
                    return Task.FromResult(_client.Object);
                failAcquire = false;
                throw new InvalidOperationException("no connection");
            });
        using var stop = new CancellationTokenSource();
        _onRequest = (name, _) =>
        {
            if (name != "SetState")
                return;
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        };

        var result = await StopFourOfEverythingAsync(FourOfEverything(), stop,
            onProgress: e => failAcquire |= !notNeeded && e.Phase == MigrationPhase.ProcessingStateTransitions);

        _writes.Count(w => w.What == "SetState").Should().Be(1);
        LeftUndone(result).Should().Contain($"Not attempted: 2 {States}").And.Contain($"Sent, but not confirmed: 1 {States}.");
        // The one that failed is reported as a failure, with its record.
        if (notNeeded)
            result.Errors.Should().BeEmpty();
        else
            result.Errors.Should().ContainSingle(e => e.RecordId != null).Which.Message.Should().Contain("State change failed: no connection");
        result.RecordsIncomplete.Should().Be(notNeeded ? 0 : 1);
    }

    [Fact]
    public async Task RuleThatIsUnpublishedInTheFile_IsNotAmongTheOnesNotAttempted()
    {
        var data = FourOfEverything();
        data.EntityData["duplicaterule"][0]["statecode"] = new OptionSetValue(0);
        data.EntityData["duplicaterule"][0]["statuscode"] = new OptionSetValue(0);
        using var stop = new CancellationTokenSource();
        _onRequest = (name, _) =>
        {
            if (name == "SetState")
                stop.Cancel();
        };

        var result = await StopFourOfEverythingAsync(data, stop, new DuplicateRuleHandler(_pool.Object));

        LeftUndone(result).Should().Contain("3 duplicate rule publication(s)");
    }

    [Fact]
    public async Task LinkWithheldBecauseItsTargetWasNotWritten_IsNotAmongTheOnesNotAttempted()
    {
        // The first contact's account is refused, so that link is withheld with its own warning. The import then stops at the second.
        var data = FourOfEverything();
        _failing.Add(data.EntityData["account"][0].Id);
        using var stop = new CancellationTokenSource();
        _onRequest = (name, _) =>
        {
            if (name == "Associate")
                stop.Cancel();
        };

        var result = await StopFourOfEverythingAsync(data, stop);

        _writes.Count(w => w.What == "Associate").Should().Be(1);
        result.RelationshipsSkipped.Should().Be(1);
        LeftUndone(result).Should().Contain($"Not attempted: 2 {Links}. To finish");
    }

    /// <summary>Handles accounts, then contacts, and gets no answer for the first contact.</summary>
    private sealed class TwoTableHandler(CancellationTokenSource stop) : IPostImportHandler
    {
        public bool CanHandle(string entityLogicalName) => entityLogicalName is "account" or "contact";

        public Task ExecuteAsync(string entityLogicalName, ImportContext context, CancellationToken cancellationToken)
        {
            foreach (var _ in context.Data.EntityData[entityLogicalName])
            {
                context.Publications.Start();
                if (entityLogicalName == "contact")
                {
                    stop.Cancel();
                    throw new OperationCanceledException(stop.Token);
                }
                context.Publications.Settle();
            }
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task StoppedAtTheSecondTableOfAHandler_CountsOnlyThatTable()
    {
        using var stop = new CancellationTokenSource();

        var result = await StopFourOfEverythingAsync(FourOfEverything(), stop, new TwoTableHandler(stop));

        LeftUndone(result).Should().Contain($"Not attempted: 3 {Rules}, 4 {Links}. Sent, but not confirmed: 1 {Rules}.");
    }

    [Fact]
    public async Task HandlerThatCannotSayWhatItHandles_DoesNotReplaceTheErrorThatStoppedTheImport()
    {
        // A refused file stops the import. The message about the steps that are left then asks the handler for its tables.
        _rejectedRequests.Add(RequestOf(FailingStep.File));
        var asked = 0;
        var handler = new Mock<IPostImportHandler>();
        handler.Setup(h => h.CanHandle(It.IsAny<string>())).Callback(() => asked++).Throws(new InvalidOperationException("handler broke"));

        var result = await CreateImporter(probe: handler.Object).ImportAsync(FourOfEverything(), EveryStepPlan(),
            new ImportOptions { Mode = ImportMode.Create, ContinueOnError = false });

        asked.Should().BePositive();
        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Message.Should().Contain("Refused by a rule");
        LeftUndone(result).Should().Contain($"Not attempted: 3 {Files}, 4 {States}, 4 {Links}.");
    }

    public enum LookupStop { BulkReturnsCancelled, BulkThrowsWithPartial, BulkThrowsWithoutPartial, OneByOneCancelled, ReporterFails }

    [Theory]
    [InlineData(LookupStop.BulkReturnsCancelled, 2, 5, 1)]
    [InlineData(LookupStop.BulkThrowsWithPartial, 2, 5, 1)]
    [InlineData(LookupStop.BulkThrowsWithoutPartial, 1, 4, 3)]
    [InlineData(LookupStop.OneByOneCancelled, 1, 6, 1)]
    [InlineData(LookupStop.ReporterFails, 4, 4, 0)]
    public async Task StoppedDuringTheDeferredLookups_CountsTheRestOfTheTableAndTheTablesNotReached(
        LookupStop how, int updated, int notAttempted, int unconfirmed)
    {
        // Four accounts and four contacts have a deferred lookup each. The import stops while the accounts get theirs.
        Entity[] Four(string table, string lookup) => Enumerable.Range(0, 4).Select(_ => new Entity(table, Guid.NewGuid()) { ["name"] = "N", [lookup] = null }).ToArray();
        var (accounts, contacts) = (Four("account", "parentaccountid"), Four("contact", "managerid"));
        foreach (var row in accounts) row["parentaccountid"] = accounts[0].ToEntityReference();
        foreach (var row in contacts) row["managerid"] = contacts[0].ToEntityReference();
        var data = new MigrationData
        {
            Schema = new MigrationSchema { Entities = new[] { "account", "contact" }.Select(t => new EntitySchema { LogicalName = t, PrimaryIdField = t + "id" }).ToList() },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>> { ["account"] = accounts, ["contact"] = contacts }
        };
        var plan = Plan(new Dictionary<string, IReadOnlyList<string>> { ["account"] = new[] { "parentaccountid" }, ["contact"] = new[] { "managerid" } }, "account", "contact");
        using var stop = new CancellationTokenSource();
        var partial = new BulkOperationResult
        {
            SuccessCount = 1, FailureCount = 1, NotAttemptedCount = 1, WasCancelled = true,
            Errors = new[] { new BulkOperationError { Index = 1, IsUnconfirmed = true, Message = "No answer" } }
        };
        _bulk.Setup(x => x.UpdateMultipleAsync("account", It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string e, IEnumerable<Entity> r, BulkOperationOptions _, DataverseClientOptions _, IProgress<ProgressSnapshot> p, CancellationToken _) =>
            {
                var rows = r.ToList();
                if (how == LookupStop.OneByOneCancelled)
                    return new BulkOperationResult { FailureCount = 1, Errors = new[] { new BulkOperationError { Message = "UpdateMultiple is not enabled on the entity account" } } };
                if (rows.Count == 1 || how == LookupStop.ReporterFails)
                    return BulkSucceed("UpdateMultiple " + e, rows);
                stop.Cancel();
                if (how == LookupStop.BulkReturnsCancelled)
                    return partial;
                if (how == LookupStop.BulkThrowsWithPartial)
                    ((IProgress<BulkOperationResult>)p).Report(partial);
                throw new OperationCanceledException(stop.Token);
            });
        var singles = 0;
        _client.Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>())).Returns(() =>
        {
            if (++singles < 2)
                return Task.FromResult(new OrganizationResponse());
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        });
        ImportResult? receipt = null;
        var progress = new Mock<IProgressReporter>();
        if (how == LookupStop.ReporterFails)
            progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Phase == MigrationPhase.ProcessingDeferredFields && e.Entity == "contact")))
                .Throws(new InvalidOperationException("reporter failed"));
        progress.As<IProgress<ImportResult>>().Setup(p => p.Report(It.IsAny<ImportResult>())).Callback<ImportResult>(r => receipt = r);

        try
        {
            receipt = await CreateImporter().ImportAsync(data, plan, new ImportOptions { Mode = ImportMode.Create, ContinueOnError = true }, progress.Object, stop.Token);
        }
        catch (OperationCanceledException)
        {
        }

        receipt!.Success.Should().BeFalse();
        receipt.RecordsImported.Should().Be(8);
        receipt.RecordsUpdated.Should().Be(updated);
        receipt.DeferredUpdatesNotAttempted.Should().Be(notAttempted);
        receipt.DeferredUpdatesUnconfirmed.Should().Be(unconfirmed);
        const string what = "deferred lookup update(s)";
        receipt.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.LaterPhasesSkipped).Which.Message.Should().StartWith(
            $"The import stopped after the records were written. Not attempted: {notAttempted} {what}. " +
            (unconfirmed > 0 ? $"Sent, but not confirmed: {unconfirmed} {what}. " : "") +
            (how == LookupStop.ReporterFails ? "Correct the error" : "To finish"));
    }

    [Theory]
    [InlineData(FailingStep.File)]
    [InlineData(FailingStep.State)]
    [InlineData(FailingStep.Publication)]
    public async Task ReleaseFailsAfterAnAnswer_IsNoFailureAndDoesNotHideALaterItemWithoutAnAnswer(FailingStep step)
    {
        // The first of four is answered, and giving its connection back fails. The second gets no answer.
        var answered = false;
        var released = 0;
        _client.Setup(c => c.DisposeAsync()).Returns(() =>
        {
            if (!answered)
                return ValueTask.CompletedTask;
            answered = false;
            released++;
            throw new InvalidOperationException("release failed");
        });
        using var stop = new CancellationTokenSource();
        _onRequest = (name, number) =>
        {
            if (name != RequestOf(step))
                return;
            answered = number == 1;
            if (number == 1)
                return;
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        };
        ImportResult? receipt = null;
        var progress = new Mock<IProgressReporter>();
        progress.As<IProgress<ImportResult>>().Setup(p => p.Report(It.IsAny<ImportResult>())).Callback<ImportResult>(r => receipt = r);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateImporter(probe: new DuplicateRuleHandler(_pool.Object)).ImportAsync(
            FourOfEverything(), EveryStepPlan(), new ImportOptions { Mode = ImportMode.Create, ContinueOnError = true }, progress.Object, stop.Token));

        released.Should().Be(1);
        receipt!.Errors.Should().BeEmpty("the first item was made");
        receipt.RecordsIncomplete.Should().Be(0);
        var what = step switch { FailingStep.File => Files, FailingStep.State => States, _ => Rules };
        receipt.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.LaterPhasesSkipped).Which.Message.Should()
            .Contain($"Not attempted: 2 {what}").And.Contain($"Sent, but not confirmed: 1 {what}.");
    }

    [Fact]
    public async Task CancelledWhileLinksAreSentOneByOne_CountsTheOnesNotSent()
    {
        // The first request has all four links and is refused because one exists. Two are then sent alone.
        var data = FourOfEverything();
        var links = data.RelationshipData["contact"];
        links[0].TargetIds = data.EntityData["account"].Select(a => a.Id).ToList();
        data.RelationshipData = new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>> { ["contact"] = new[] { links[0] } };
        using var stop = new CancellationTokenSource();
        _onRequest = (name, number) =>
        {
            if (name == "Associate" && number == 1)
                throw LinkFaults.Exists();
            if (name == "Associate" && number == 3)
                stop.Cancel();
        };
        ImportResult? receipt = null;
        var progress = new Mock<IProgressReporter>();
        progress.As<IProgress<ImportResult>>().Setup(p => p.Report(It.IsAny<ImportResult>())).Callback<ImportResult>(r => receipt = r);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateImporter().ImportAsync(data, EveryStepPlan(),
            new ImportOptions { Mode = ImportMode.Create, ContinueOnError = true }, progress.Object, stop.Token));

        receipt!.RelationshipsProcessed.Should().Be(2);
        receipt.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.LaterPhasesSkipped)
            .Which.Message.Should().Contain($"Not attempted: 2 {Links}. To finish");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefusedRequestWithSeveralLinks_CountsEachLinkAndGivesOneError(bool continueOnError)
    {
        var data = FourOfEverything();
        var links = data.RelationshipData["contact"];
        links[0].TargetIds = data.EntityData["account"].Select(a => a.Id).ToList();
        data.RelationshipData = new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>> { ["contact"] = new[] { links[0] } };
        _rejectedRequests.Add("Associate");

        var result = await CreateImporter().ImportAsync(data, EveryStepPlan(),
            new ImportOptions { Mode = ImportMode.Create, ContinueOnError = continueOnError });

        result.Success.Should().BeFalse();
        result.RelationshipsProcessed.Should().Be(0);
        result.RelationshipsFailed.Should().Be(4);
        result.Errors.Should().ContainSingle();
        result.Warnings.Should().NotContain(w => w.Code == ImportWarningCodes.LaterPhasesSkipped, "every link was sent");
    }

    [Fact]
    public async Task HandlerThatFailsForAWholeTable_IsAnErrorButNotAnIncompleteRecord()
    {
        var handler = new Mock<IPostImportHandler>();
        handler.Setup(h => h.CanHandle("account")).Returns(true);
        handler.Setup(h => h.ExecuteAsync("account", It.IsAny<ImportContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("handler broke"));
        MigrationResult? completed = null;
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Complete(It.IsAny<MigrationResult>())).Callback<MigrationResult>(r => completed = r);

        var result = await CreateImporter(probe: handler.Object).ImportAsync(FourOfEverything(), EveryStepPlan(),
            new ImportOptions { Mode = ImportMode.Create, ContinueOnError = true }, progress.Object);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Message.Should().Contain("handler broke");
        result.RecordsIncomplete.Should().Be(0);
        completed!.RecordsIncomplete.Should().BeNull();
        completed.FailureCount.Should().Be(1);
        var dir = Directory.CreateTempSubdirectory("ppds-handler-");
        try
        {
            using var output = new ImportOutputManager(Path.Combine(dir.FullName, "run"));
            foreach (var error in result.Errors) output.LogError(error);
            await output.WriteSummaryAsync(result, null, null);
            using var summary = System.Text.Json.JsonDocument.Parse(File.ReadAllText(output.SummaryPath));
            summary.RootElement.GetProperty("recordsFailed").GetInt32().Should().Be(0);
            summary.RootElement.TryGetProperty("recordsIncomplete", out var incomplete).Should().BeFalse($"{incomplete}");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ErrorCallbackFailsOnARefusedStateChange_ListsItOnce()
    {
        var account = Guid.NewGuid();
        _rejectedRequests.Add("SetState");
        ImportResult? receipt = null;
        var progress = new Mock<IProgressReporter>();
        progress.As<IProgress<ImportResult>>().Setup(p => p.Report(It.IsAny<ImportResult>())).Callback<ImportResult>(r => receipt = r);

        try
        {
            receipt = await CreateImporter().ImportAsync(AccountData(new[] { InactiveAccount(account, account) }), Plan(tables: "account"),
                new ImportOptions { Mode = ImportMode.Create, ContinueOnError = true, ErrorCallback = _ => throw new InvalidOperationException("callback failed") },
                progress.Object);
        }
        catch (InvalidOperationException)
        {
        }

        receipt!.Errors.Should().ContainSingle(e => e.RecordId == account);
        receipt.RecordsIncomplete.Should().Be(1);
    }

    [Fact]
    public async Task EmptyAndSkippedTables_AreNamedInTheCompletion()
    {
        var data = AccountsAndContact(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), association: false);
        var rows = data.EntityData.ToDictionary(t => t.Key, t => t.Value);
        rows["contact"] = Array.Empty<Entity>();
        rows["task"] = new[] { new Entity("task", Guid.NewGuid()) };
        var schema = new MigrationSchema
        {
            Entities = data.Schema.Entities.Append(new EntitySchema { LogicalName = "task", PrimaryIdField = "activityid", ImportMode = ImportMode.Skip }).ToList()
        };
        MigrationResult? completed = null;
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Complete(It.IsAny<MigrationResult>())).Callback<MigrationResult>(r => completed = r);

        var result = await CreateImporter().ImportAsync(new MigrationData { Schema = schema, EntityData = rows }, TwoTiers(),
            new ImportOptions { Mode = ImportMode.Create }, progress.Object);

        result.Success.Should().BeTrue();
        completed!.EmptyTables.Should().Equal("contact");
        completed.SkippedTables.Should().Equal("task");
    }

    private static string RequestOf(FailingStep step) => step switch
    {
        FailingStep.Lookup => "UpdateMultiple account",
        FailingStep.File => "InitializeFileBlocksUpload",
        FailingStep.State => "SetState",
        FailingStep.Publication => "PublishDuplicateRule",
        _ => "Associate"
    };

    private void RejectLookupsOf(Guid record) =>
        _bulk.Setup(x => x.UpdateMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkOperationResult
            {
                FailureCount = 1, Errors = new[] { new BulkOperationError { Index = 0, RecordId = record, Message = RejectionReason } }
            });

    // The child account has a deferred lookup, a file and a state change, the rule is to be published, and the contact
    // has a link.
    private static MigrationData EveryLaterStep(Guid parent, Guid child, Guid contact, Guid rule)
    {
        var data = AccountsAndContact(parent, child, contact, association: true);
        data.EntityData["account"][1]["statecode"] = new OptionSetValue(1);
        data.EntityData["account"][1]["statuscode"] = new OptionSetValue(2);
        return new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities = data.Schema.Entities.Append(new EntitySchema { LogicalName = "duplicaterule", PrimaryIdField = "duplicateruleid" }).ToList()
            },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>
            {
                ["account"] = data.EntityData["account"], ["contact"] = data.EntityData["contact"],
                ["duplicaterule"] = new[] { new Entity("duplicaterule", rule) { ["name"] = "R" } }
            },
            RelationshipData = data.RelationshipData,
            FileData = new Dictionary<string, IReadOnlyList<FileColumnData>>
            {
                ["account"] = new[] { new FileColumnData { RecordId = child, FieldName = "new_document", FileName = "synthetic.txt", MimeType = "text/plain", Data = new byte[] { 1 } } }
            }
        };
    }

    private static ExecutionPlan EveryStepPlan() => new()
    {
        Tiers = new List<ImportTier>
        {
            new() { TierNumber = 0, Entities = new List<string> { "account" } },
            new() { TierNumber = 1, Entities = new List<string> { "contact", "duplicaterule" } }
        },
        DeferredFields = new Dictionary<string, IReadOnlyList<string>> { ["account"] = new List<string> { "parentaccountid" } }
    };

    [Fact]
    public async Task RefusedRow_IsNotCountedInTheTeamWarning()
    {
        // Both contacts name a team that is not in the data. The first is refused, because its parent failed.
        var parent = Guid.NewGuid();
        var team = Guid.NewGuid();
        _failing.Add(parent);
        var data = AccountsAndContact(parent, Guid.NewGuid(), Guid.NewGuid(), association: false);
        // The team comes first, so it has been read when the parent lookup refuses the row.
        var refused = new Entity("contact", Guid.NewGuid())
        {
            ["new_teamid"] = new EntityReference("team", team) { Name = "Sales" },
            ["parentcustomerid"] = new EntityReference("account", parent)
        };
        var sent = new Entity("contact", Guid.NewGuid()) { ["new_otherteamid"] = new EntityReference("team", team) { Name = "Sales" } };
        data.EntityData = new Dictionary<string, IReadOnlyList<Entity>>(data.EntityData) { ["contact"] = new[] { refused, sent } };

        var result = await CreateImporter().ImportAsync(data, TwoTiers(), new ImportOptions { Mode = ImportMode.Create, ContinueOnError = true });

        _creates.Where(e => e.LogicalName == "contact").Should().ContainSingle().Which.Id.Should().Be(sent.Id);
        var warning = result.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.TeamReferenceNotImported).Subject;
        warning.Message.Should().Contain("1 record").And.Contain("new_otherteamid").And.NotContain("new_teamid");
    }

    [Theory]
    [InlineData("systemuser")]
    [InlineData("activitypointer")]
    public async Task FilteredLookup_SendsSourceId(string table)
    {
        var target = new Entity(table, Guid.NewGuid()) { ["fullname"] = "SYSTEM" };
        var source = new Entity("contact", Guid.NewGuid()) { ["new_lookup"] = target.ToEntityReference() };
        var data = new MigrationData
        {
            Schema = new MigrationSchema { Entities = new[] { new EntitySchema { LogicalName = table }, new EntitySchema { LogicalName = "contact" } } },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>> { [table] = new[] { target }, ["contact"] = new[] { source } }
        };
        var plan = TwoTiers();
        plan.Tiers[0].Entities = new[] { table };
        var importer = CreateImporter(new IRecordFilter[] { new SystemUserHandler(), new ActivityPointerHandler() });
        var result = await importer.ImportAsync(data, plan, new ImportOptions { Mode = ImportMode.Create });

        result.EntityResults.Single(e => e.EntityLogicalName == table).SkippedCount.Should().Be(1);
        _creates.Should().ContainSingle().Subject.GetAttributeValue<EntityReference>("new_lookup").Id.Should().Be(target.Id);
        result.Success.Should().BeTrue();
        result.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithheldRoleLink_ReportsFilteredOrRejectedSource(bool filtered)
    {
        var user = new Entity("systemuser", Guid.NewGuid()) { ["fullname"] = filtered ? "SYSTEM" : "User" };
        if (!filtered) _failing.Add(user.Id);
        var data = new MigrationData
        {
            Schema = new MigrationSchema { Entities = new[] { new EntitySchema { LogicalName = "systemuser" } } },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>> { ["systemuser"] = new[] { user } },
            RelationshipData = new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>
            {
                ["systemuser"] = new[] { new ManyToManyRelationshipData { RelationshipName = "systemuserroles",
                    SourceEntityName = "systemuser", SourceId = user.Id, TargetEntityName = "role", TargetIds = new List<Guid> { Guid.NewGuid() } } }
            }
        };
        var result = await CreateImporter(new[] { new SystemUserHandler() }).ImportAsync(data,
            Plan(tables: "systemuser"), new ImportOptions { Mode = ImportMode.Create, ContinueOnError = true });

        result.Success.Should().Be(filtered);
        result.RelationshipsSkipped.Should().Be(1);
        result.RelationshipsProcessed.Should().Be(0);
        result.Warnings.Should().ContainSingle(w => w.Message.Contains(user.Id.ToString()))
            .Subject.Message.Should().Contain(filtered ? "filtered" : "not confirmed");
        _existenceQueries.Should().BeEmpty();
        _writes.Should().NotContain(w => w.What == "Associate");
    }

    [Theory]
    [InlineData("skipped", false)]
    [InlineData("skipped", true)]
    [InlineData("filtered", false)]
    [InlineData("filtered", true)]
    [InlineData("failed", false)]
    [InlineData("failed", true)]
    public async Task UnwrittenInputTarget_ReportsImmediateLookup(string outcome, bool skipLookup)
    {
        var parent = Guid.NewGuid();
        var contact = Guid.NewGuid();
        var data = AccountsAndContact(parent, Guid.NewGuid(), contact, association: true);
        data.EntityData["contact"][0]["parentcustomerid"] = new EntityReference("ACCOUNT", parent);
        // Check both directions: the unwritten account cannot own an association either.
        data.RelationshipData = new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>(data.RelationshipData)
        {
            ["account"] = new[] { new ManyToManyRelationshipData
            {
                RelationshipName = "account_contact", SourceEntityName = "account", SourceId = parent,
                TargetEntityName = "contact", TargetIds = new List<Guid> { contact }
            } }
        };
        if (outcome == "skipped") data.Schema.Entities[0].ImportMode = ImportMode.Skip;
        if (outcome == "failed") _failing.Add(parent);
        var importer = CreateImporter(outcome == "filtered" ? new[] { new LeaveOut(parent) } : null);
        var result = await importer.ImportAsync(data, TwoTiers(), new ImportOptions
        {
            Mode = ImportMode.Create, ContinueOnError = true, SkipUnresolvedLookups = skipLookup
        });

        if (outcome != "failed")
        {
            var sent = _creates.Should().ContainSingle(e => e.Id == contact).Subject;
            sent.GetAttributeValue<EntityReference>("parentcustomerid").Id.Should().Be(parent);
            result.Warnings.Should().NotContain(w => w.Code == ImportWarningCodes.UnresolvedLookupSkipped
                && w.Message.Contains("parentcustomerid"));
        }
        else if (skipLookup)
        {
            var sent = _creates.Should().ContainSingle(e => e.Id == contact).Subject;
            sent.Contains("parentcustomerid").Should().BeFalse();
            result.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.UnresolvedLookupSkipped
                && w.Message.Contains("parentcustomerid"));
        }
        else
        {
            _creates.Should().NotContain(e => e.Id == contact);
            result.Errors.Should().ContainSingle(e => e.RecordId == contact && e.Message.Contains("parentcustomerid"));
        }
        _writes.Should().NotContain(w => w.What == "Associate");
        // The child account's deferred lookup follows the same rule as the contact's.
        _updates.Count(e => e.GetAttributeValue<EntityReference>("parentaccountid")?.Id == parent)
            .Should().Be(outcome == "filtered" ? 1 : 0);
        result.RelationshipsSkipped.Should().Be(2);
        _existenceQueries.Should().BeEmpty();
        if (outcome != "failed") WritesTo(parent).Should().BeEmpty();
    }

    [Theory]
    [InlineData(ImportMode.Create)]
    [InlineData(ImportMode.Update)]
    [InlineData(ImportMode.Upsert)]
    public async Task ExternalCurrencyAndUnmappedOwner_AreSentUnchanged(ImportMode mode)
    {
        var currency = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var row = new Entity("account", Guid.NewGuid())
        {
            ["transactioncurrencyid"] = new EntityReference("transactioncurrency", currency),
            ["ownerid"] = new EntityReference("systemuser", owner)
        };
        var result = await CreateImporter().ImportAsync(AccountData(new[] { row }), Plan(tables: "account"),
            new ImportOptions { Mode = mode });
        result.Success.Should().BeTrue();
        result.Warnings.Should().BeEmpty();
        var call = _bulk.Invocations.Single(i => i.Method.Name == mode + "MultipleAsync");
        var sent = call.Arguments.OfType<IEnumerable<Entity>>().Single().Single();
        sent.Id.Should().Be(row.Id);
        sent.GetAttributeValue<EntityReference>("transactioncurrencyid").Id.Should().Be(currency);
        sent.GetAttributeValue<EntityReference>("ownerid").Id.Should().Be(owner);
        _existenceQueries.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(false, true)]
    [InlineData(true, false, true)]
    public async Task ExternalRole_IsAssociatedOnlyWhenFound(bool exists, bool readFails = false, bool skippedTable = false)
    {
        var role = Guid.NewGuid();
        var source = Guid.NewGuid();
        _existenceQueryFails = readFails;
        if (exists) _existing.Add(role);
        var data = AccountData(new[] { new Entity("account", source) });
        data.RelationshipData = new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>
        {
            ["account"] = new[]
            {
                new ManyToManyRelationshipData
                {
                    SourceEntityName = "account", SourceId = source, TargetEntityName = "role",
                    TargetIds = new List<Guid> { role }, RelationshipName = "account_role"
                }
            }
        };
        if (skippedTable)
        {
            data.Schema.Entities = data.Schema.Entities.Append(new EntitySchema { LogicalName = "role", ImportMode = ImportMode.Skip }).ToArray();
            data.EntityData = new Dictionary<string, IReadOnlyList<Entity>>(data.EntityData) { ["role"] = new[] { new Entity("role", role) } };
        }
        var result = await CreateImporter().ImportAsync(data, Plan(tables: data.Schema.Entities.Select(e => e.LogicalName).ToArray()), new ImportOptions());
        _existenceQueries.Should().Equal("role");
        var links = _client.Invocations.SelectMany(i => i.Arguments).OfType<AssociateRequest>().ToList();
        if (exists)
        {
            result.Success.Should().BeTrue();
            var link = links.Should().ContainSingle().Subject;
            link.Target.Id.Should().Be(source);
            link.RelatedEntities.Single().Id.Should().Be(role);
            result.Warnings.Should().NotContain(w => w.Code == ImportWarningCodes.RoleMappingSkipped);
        }
        else
        {
            links.Should().BeEmpty();
            result.RelationshipsSkipped.Should().Be(1);
            var warning = result.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.RoleMappingSkipped).Subject;
            warning.Message.Should().Contain(role.ToString()).And.Contain(readFails ? "lookup failed" : "not found");
        }
    }

    #endregion

    #region MF4: a table with importMode="skip" receives nothing in any phase

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task SkippedTable_WithDeferredStateManyToManyAndFiles_ReceivesNothingInAnyPhase(bool useBulkApis, bool continueOnError)
    {
        var parent = Guid.NewGuid();
        var skipped = Guid.NewGuid();
        var contact = Guid.NewGuid();
        var data = new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities = new List<EntitySchema>
                {
                    new() { LogicalName = "account", PrimaryIdField = "accountid", DisplayName = "Account", ImportMode = ImportMode.Skip },
                    new() { LogicalName = "contact", PrimaryIdField = "contactid", DisplayName = "Contact" }
                }
            },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>
            {
                ["account"] = new[] { new Entity("account") { Id = parent, ["name"] = "Parent" }, InactiveAccount(skipped, parent) },
                ["contact"] = new[] { new Entity("contact") { Id = contact, ["lastname"] = "Contact" } }
            },
            RelationshipData = new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>
            {
                ["account"] = new[] { new ManyToManyRelationshipData { RelationshipName = "account_contact", SourceEntityName = "account", SourceId = skipped, TargetEntityName = "contact", TargetIds = new List<Guid> { contact } } }
            },
            FileData = new Dictionary<string, IReadOnlyList<FileColumnData>>
            {
                ["account"] = new[] { new FileColumnData { RecordId = skipped, FieldName = "new_document", FileName = "a.txt", MimeType = "text/plain", Data = new byte[] { 1 } } }
            }
        };

        var result = await CreateImporter().ImportAsync(data, Plan(tables: new[] { "account", "contact" }),
            new ImportOptions { Mode = ImportMode.Create, UseBulkApis = useBulkApis, ContinueOnError = continueOnError });

        WritesTo(skipped).Should().BeEmpty();
        WritesTo(parent).Should().BeEmpty();
        WritesTo(contact).Should().NotBeEmpty("the other table is imported");
        result.EntityResults.Sum(e => e.SkippedCount).Should().Be(2);
        result.Success.Should().BeTrue();
        result.RelationshipsSkipped.Should().Be(1);
    }

    #endregion
    // No external reference permission is configured. Exercise both dispatch paths.
    [Theory]
    [InlineData("skipped",true)]
    [InlineData("skipped",false)]
    [InlineData("failed",true)]
    [InlineData("failed",false)]
    [InlineData("filtered",true)]
    [InlineData("filtered",false)]
    [InlineData("unknown",true)]
    [InlineData("short",true)]
    [InlineData("skipAbsent",true)]
    [InlineData("skipAbsent",false)]
    [InlineData("confirmed",true)]
    [InlineData("confirmed",false)]
    public async Task OnlyConfirmedParentsReceiveLookupsAndLinks(string scenario, bool bulk)
    {
        var parent=Guid.NewGuid(); var child=Guid.NewGuid(); var contact=Guid.NewGuid();
        var data=AccountsAndContact(parent, child, contact, association:true);
        var omit=scenario=="skipAbsent";
        if (scenario=="skipped" || omit) data.Schema.Entities[0].ImportMode=ImportMode.Skip;
        if (omit) data.EntityData=data.EntityData.Where(k=>k.Key!="account").ToDictionary(k=>k.Key,k=>k.Value);
        if (scenario!="confirmed" && !omit) _existing.Add(parent);
        _failuresWithoutRecordId=scenario=="unknown";
        if(scenario=="short"){data.Schema.Entities[0].ImportMode=ImportMode.Upsert; _shortUpsertResult=true;}
        var importer=CreateImporter(scenario=="filtered"?new[]{new LeaveOut(parent)}:null);
        var result=await importer.ImportAsync(data,TwoTiers(),new ImportOptions{Mode=ImportMode.Create, ContinueOnError=true,SkipUnresolvedLookups=true,UseBulkApis=bulk});
        var direct=_client.Invocations.SelectMany(x=>x.Arguments).OfType<OrganizationRequest>()
            .SelectMany(x=>x.Parameters.Values.OfType<Entity>()).ToList();
        var immediate=_creates.Concat(direct).Any(e=>e.Id==contact && e.GetAttributeValue<EntityReference>("parentcustomerid")?.Id==parent);
        var deferred=_updates.Concat(direct).Any(e=>e.Id==child && e.GetAttributeValue<EntityReference>("parentaccountid")?.Id==parent);
        var link=_writes.Any(w=>w.What=="Associate" && w.Ids.Contains(parent) && w.Ids.Contains(contact));
        var queried=_existenceQueries.Contains("account");
        var attempted=_writes.Any(w=>w.What.StartsWith("Create") && w.Ids.Contains(contact));
        var unresolved=result.Warnings.Any(w=>w.Code==ImportWarningCodes.LaterPhasesSkipped);
        var line=$"{scenario} unresolved={unresolved} bulk={bulk} sentContact={attempted} immediate={immediate} deferred={deferred} link={link} queried={queried} success={result.Success}";
        var expected=scenario=="confirmed";
        Assert.False(queried);
        Assert.Equal(expected ? 0 : 1, result.RelationshipsSkipped);
        Assert.True(attempted && unresolved==(scenario=="unknown"||scenario=="short") && immediate==(expected || omit || scenario is "filtered" or "skipped") && deferred==(expected || scenario=="filtered") && link==expected,line);
    }

    [Theory]
    [InlineData("skipped")]
    [InlineData("filtered")]
    [InlineData("failed")]
    [InlineData("unknown")]
    [InlineData("confirmed")]
    public async Task OnlyConfirmedRowsStartFileUpload(string scenario)
    {
        var id=Guid.NewGuid();var other=Guid.NewGuid();
        var data=AccountData(new[]{new Entity("account"){Id=id},new Entity("account"){Id=other}},scenario=="skipped"?ImportMode.Skip:null);
        data.FileData=new Dictionary<string,IReadOnlyList<FileColumnData>>{["account"]=new[]{new FileColumnData { RecordId=id, FieldName="new_document",FileName="synthetic.txt",MimeType="text/plain",Data=new byte[]{1} }}};
        if (scenario=="failed") _existing.Add(id);
        _shortUpsertResult=scenario=="unknown";
        var result=await CreateImporter(scenario=="filtered"?new[]{new LeaveOut(id)}:null).ImportAsync(data, Plan(tables:"account"),new ImportOptions{Mode=_shortUpsertResult?ImportMode.Upsert:ImportMode.Create,ContinueOnError=true,UseBulkApis=true});
        var init=WritesTo(id).Any(w=>w.What=="InitializeFileBlocksUpload");
        var line=$"file {scenario} init={init} success={result.Success}";
        Assert.True(init==(scenario=="confirmed"),line);
    }

}
