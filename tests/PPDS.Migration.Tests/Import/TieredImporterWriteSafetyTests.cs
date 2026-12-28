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
/// Import mode and shared registration safeguards (#1914, #1921), adapted from #1934.
/// </summary>
[Trait("Category", "Unit")]
public class TieredImporterWriteSafetyTests
{
    private readonly Mock<IDataverseConnectionPool> _pool = new();
    private readonly Mock<IPooledClient> _client = new();
    private readonly Mock<IBulkOperationExecutor> _bulk = new();
    private readonly Mock<ICmtDataReader> _reader = new();
    private readonly Mock<IDependencyGraphBuilder> _graph = new();
    private readonly Mock<IExecutionPlanBuilder> _planBuilder = new();
    private readonly Mock<ISchemaValidator> _validator = new();
    private readonly List<(string Operation, string Entity, int Count)> _bulkCalls = new();
    private readonly List<OrganizationRequest> _individualRequests = new();

    public TieredImporterWriteSafetyTests()
    {
        _pool.Setup(p => p.Statistics).Returns(new PoolStatistics());
        _pool.AnswerTableTypes();
        _pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_client.Object);

        _validator.Setup(v => v.LoadTargetFieldMetadataAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FieldMetadataCollection(new Dictionary<string, Dictionary<string, FieldValidity>>()));
        _validator.Setup(v => v.DetectMissingColumns(It.IsAny<MigrationData>(), It.IsAny<FieldMetadataCollection>()))
            .Returns(new SchemaMismatchResult(new Dictionary<string, List<string>>()));
        _validator.Setup(v => v.ShouldIncludeField(It.IsAny<string>(), It.IsAny<ImportMode>(), It.IsAny<IReadOnlyDictionary<string, FieldValidity>?>(), out It.Ref<string?>.IsAny))
            .Returns(true);

        RecordBulk(nameof(IBulkOperationExecutor.CreateMultipleAsync));
        RecordBulk(nameof(IBulkOperationExecutor.UpdateMultipleAsync));
        RecordBulk(nameof(IBulkOperationExecutor.UpsertMultipleAsync));
    }

    private void RecordBulk(string operation)
    {
        BulkOperationResult Record(string entity, IEnumerable<Entity> records)
        {
            var count = records.Count();
            lock (_bulkCalls) _bulkCalls.Add((operation, entity, count));
            return new BulkOperationResult { SuccessCount = count, Errors = Array.Empty<BulkOperationError>() };
        }

        switch (operation)
        {
            case nameof(IBulkOperationExecutor.CreateMultipleAsync):
                _bulk.Setup(x => x.CreateMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((string e, IEnumerable<Entity> r, BulkOperationOptions _, DataverseClientOptions _, IProgress<ProgressSnapshot> _, CancellationToken _) => Record(e, r));
                break;
            case nameof(IBulkOperationExecutor.UpdateMultipleAsync):
                _bulk.Setup(x => x.UpdateMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((string e, IEnumerable<Entity> r, BulkOperationOptions _, DataverseClientOptions _, IProgress<ProgressSnapshot> _, CancellationToken _) => Record(e, r));
                break;
            default:
                _bulk.Setup(x => x.UpsertMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((string e, IEnumerable<Entity> r, BulkOperationOptions _, DataverseClientOptions _, IProgress<ProgressSnapshot> _, CancellationToken _) => Record(e, r));
                break;
        }
    }

    private TieredImporter CreateImporter(IPluginStepManager? pluginStepManager = null, IEnumerable<IRecordFilter>? filters = null)
    {
        var prober = new BulkOperationProber(_bulk.Object);
        return new TieredImporter(
            _pool.Object, _bulk.Object, _reader.Object, _graph.Object, _planBuilder.Object, _validator.Object,
            new DeferredFieldProcessor(_pool.Object, prober), new RelationshipProcessor(_pool.Object), prober,
            recordFilters: filters, pluginStepManager: pluginStepManager);
    }

    private void RecordIndividualRequests(Func<OrganizationRequest, OrganizationResponse>? respond = null)
    {
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest request, CancellationToken _) =>
            {
                lock (_individualRequests) _individualRequests.Add(request);
                return respond?.Invoke(request) ?? request switch
                {
                    CreateRequest c => new CreateResponse { Results = { ["id"] = c.Target.Id } },
                    UpsertRequest u => new UpsertResponse { Results = { ["Target"] = u.Target.ToEntityReference(), ["RecordCreated"] = false } },
                    _ => new UpdateResponse()
                };
            });
    }

    private static List<Entity> Accounts(int count) =>
        Enumerable.Range(0, count).Select(i => new Entity("account") { Id = Guid.NewGuid(), ["name"] = $"Account {i}" }).ToList();

    private static MigrationData Data(params (EntitySchema Schema, List<Entity> Records)[] tables) => new()
    {
        Schema = new MigrationSchema { Entities = tables.Select(t => t.Schema).ToList() },
        EntityData = tables.ToDictionary(t => t.Schema.LogicalName, t => (IReadOnlyList<Entity>)t.Records)
    };

    private static EntitySchema Table(string name, ImportMode? mode = null, bool disablePlugins = false, int? sourceCode = null) => new()
    {
        LogicalName = name,
        PrimaryIdField = $"{name}id",
        DisplayName = name,
        ImportMode = mode,
        DisablePlugins = disablePlugins,
        ObjectTypeCode = sourceCode
    };

    private static ExecutionPlan Plan(params string[] entities) => new()
    {
        Tiers = new List<ImportTier> { new() { TierNumber = 0, Entities = entities.ToList() } },
        DeferredFields = new Dictionary<string, IReadOnlyList<string>>()
    };


    private void AssertNoTargetActivity()
    {
        _bulkCalls.Should().BeEmpty();
        _individualRequests.Should().BeEmpty();
        _validator.VerifyNoOtherCalls();
        _pool.VerifyNoOtherCalls();
        _bulk.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GlobalSkip_IsRefused_AndNothingIsReadOrWritten(bool useBulkApis)
    {
        var pluginSteps = new Mock<IPluginStepManager>(MockBehavior.Strict);
        var importer = CreateImporter(pluginSteps.Object);
        var data = Data((Table("account"), Accounts(3)));
        var options = new ImportOptions { Mode = ImportMode.Skip, UseBulkApis = useBulkApis };

        var refusal = await Assert.ThrowsAsync<ImportRefusedException>(() =>
            importer.ImportAsync(data, Plan("account"), options));

        Assert.Equal("SkipIsPerTable", refusal.Reason);
        AssertNoTargetActivity();
        pluginSteps.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(ImportMode.Skip, "SkipIsPerTable")]
    [InlineData((ImportMode)42, "ModeNotImplemented")]
    public async Task GlobalMode_FromAFile_IsRefusedBeforeTheFileIsRead(ImportMode mode, string reason)
    {
        var importer = CreateImporter();
        var refusal = await Assert.ThrowsAsync<ImportRefusedException>(() =>
            importer.ImportAsync("data.zip", new ImportOptions { Mode = mode }));

        Assert.Equal(reason, refusal.Reason);
        _reader.VerifyNoOtherCalls();
        AssertNoTargetActivity();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UndefinedMode_IsRefusedBeforeAnyTableWrites(bool global)
    {
        var importer = CreateImporter();
        var unknown = (ImportMode)42;
        var options = new ImportOptions { Mode = global ? unknown : ImportMode.Upsert };
        var data = Data((Table("account", global ? null : unknown), Accounts(1)));

        var refusal = await Assert.ThrowsAsync<ImportRefusedException>(() =>
            importer.ImportAsync(data, Plan("account"), options));

        Assert.Equal("ModeNotImplemented", refusal.Reason);
        AssertNoTargetActivity();
    }

    [Theory]
    [InlineData(ImportMode.Create, nameof(BulkOperationType.Create))]
    [InlineData(ImportMode.Update, nameof(BulkOperationType.Update))]
    [InlineData(ImportMode.Upsert, nameof(BulkOperationType.Upsert))]
    public void ToBulkOperationType_MapsEachWritingMode(ImportMode mode, string expected)
    {
        TieredImporter.ToBulkOperationType(mode).ToString().Should().Be(expected);
    }

    [Theory]
    [InlineData(ImportMode.Skip)]
    [InlineData((ImportMode)42)]
    public void ToBulkOperationType_NonWritingMode_NeverFallsThroughToUpsert(ImportMode mode)
    {
        Assert.ThrowsAny<InvalidOperationException>(() => TieredImporter.ToBulkOperationType(mode));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PerTableSkip_WritesOnlyTheOtherTable_AndReportsTheSkippedCount(bool useBulkApis)
    {
        var pluginSteps = new Mock<IPluginStepManager>(MockBehavior.Strict);
        var importer = CreateImporter(pluginSteps.Object);
        var contacts = Enumerable.Range(0, 2).Select(_ => new Entity("contact", Guid.NewGuid())).ToList();
        var data = Data((Table("account", ImportMode.Skip, disablePlugins: true), Accounts(3)), (Table("contact"), contacts));
        RecordIndividualRequests();
        var progress = new Mock<IProgressReporter>();
        var options = new ImportOptions { Mode = ImportMode.Create, UseBulkApis = useBulkApis };

        var result = await importer.ImportAsync(data, Plan("account", "contact"), options, progress.Object);

        Assert.True(result.Success);
        Assert.Equal(5, result.SourceRecordCount);
        var skipped = result.EntityResults.Single(e => e.EntityLogicalName == "account");
        Assert.True(skipped.TableSkipped);
        Assert.Equal(3, skipped.SkippedCount);
        Assert.Equal(0, skipped.RecordCount);
        Assert.Equal(0, skipped.SuccessCount);
        Assert.Equal(0, skipped.FailureCount);
        Assert.Equal(2, result.RecordsImported);
        if (useBulkApis)
        {
            Assert.All(_bulkCalls, call => Assert.Equal(("CreateMultipleAsync", "contact"), (call.Operation, call.Entity)));
            Assert.Equal(2, _bulkCalls.Sum(c => c.Count));
            Assert.Empty(_individualRequests);
        }
        else
        {
            Assert.Empty(_bulkCalls);
            _individualRequests.Select(r => Assert.IsType<CreateRequest>(r).Target.Id)
                .Should().Equal(contacts.Select(c => c.Id));
        }
        progress.Verify(p => p.Complete(It.Is<MigrationResult>(r => r.SkippedRecordCount == 3)), Times.Once);
        pluginSteps.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(true, 0)]
    [InlineData(true, 10050)]
    [InlineData(false, 10050)]
    public async Task SharedRegistrationChange_RefusedBeforeEvenTheFirstTable(bool withManager, int? sourceCode)
    {
        var steps = new Mock<IPluginStepManager>(MockBehavior.Strict);
        var importer = CreateImporter(withManager ? steps.Object : null);
        var data = Data((Table("account"), Accounts(1)),
            (Table("new_widget", disablePlugins: true, sourceCode: sourceCode), new List<Entity> { new("new_widget", Guid.NewGuid()) }));

        var refusal = await Assert.ThrowsAsync<ImportRefusedException>(() =>
            importer.ImportAsync(data, Plan("account", "new_widget"), new ImportOptions()));

        Assert.Equal("SharedPluginDisable", refusal.Reason);
        Assert.Contains("disableplugins=true", refusal.Message);
        Assert.Contains("new_widget", refusal.Message);
        AssertNoTargetActivity();
        steps.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitlyIgnoringDisablePlugins_WritesDataWithoutRegistrationCalls(bool useBulkApis)
    {
        var steps = new Mock<IPluginStepManager>(MockBehavior.Strict);
        var importer = CreateImporter(steps.Object);
        var data = Data((Table("account", disablePlugins: true, sourceCode: 1), Accounts(1)));
        RecordIndividualRequests();
        var options = new ImportOptions
        {
            RespectDisablePluginsSetting = false, UseBulkApis = useBulkApis, Mode = ImportMode.Create
        };

        var result = await importer.ImportAsync(data, Plan("account"), options);

        Assert.True(result.Success);
        Assert.Equal(1, result.RecordsImported);
        Assert.Equal(useBulkApis ? 1 : 0, _bulkCalls.Sum(call => call.Count));
        Assert.Equal(useBulkApis ? 0 : 1, _individualRequests.OfType<CreateRequest>().Count());
        steps.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ConflictingSdkTableInstructions_PreventAllWrites(bool duplicateSchema, bool reversed)
    {
        var data = Data((Table("account"), Accounts(1)));
        if (duplicateSchema)
        {
            var tables = new[] { Table("account", ImportMode.Create), Table("Account", ImportMode.Skip) };
            data.Schema.Entities = reversed ? new[] { tables[1], tables[0] } : tables;
        }
        var plan = duplicateSchema ? Plan("account") : Plan("account", "Account");
        var refusal = await Assert.ThrowsAsync<ImportRefusedException>(() =>
            CreateImporter().ImportAsync(data, plan, new ImportOptions()));
        Assert.Equal("DuplicateTable", refusal.Reason);
        AssertNoTargetActivity();
    }

    [Fact]
    public async Task MissingTable_IsRefusedBeforeOtherTablesCanWrite()
    {
        var data = Data((Table("account"), Accounts(1)));
        data.Schema.Entities = new[] { Table("account"), Table("contact") };

        var refusal = await Assert.ThrowsAsync<ImportRefusedException>(() =>
            CreateImporter().ImportAsync(data, Plan("account", "contact"), new ImportOptions()));

        Assert.Equal("MissingTable", refusal.Reason);
        Assert.Contains("contact", refusal.Message);
        AssertNoTargetActivity();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyOrExplicitlySkippedTable_IsAnIntentionalNoOp(bool skip)
    {
        var data = Data((Table("account"), Accounts(1)), (Table("contact"), new List<Entity>()));
        if (skip)
        {
            data.Schema.Entities = new[] { Table("account"), Table("contact", ImportMode.Skip) };
            data.EntityData = data.EntityData.Where(e => e.Key != "contact").ToDictionary(e => e.Key, e => e.Value);
        }

        var result = await CreateImporter().ImportAsync(data, Plan("account", "contact"), new ImportOptions());

        Assert.True(result.Success);
        Assert.Equal(1, result.RecordsImported);
        var table = result.EntityResults.Single(e => e.EntityLogicalName == "contact");
        Assert.Equal(skip, table.TableSkipped);
        Assert.Equal(0, table.RecordCount);
        Assert.Equal(0, table.SkippedCount);
        _bulkCalls.Select(c => c.Entity).Should().Equal("account");
    }

    [Theory]
    [InlineData(ImportMode.Create, nameof(IBulkOperationExecutor.CreateMultipleAsync), 3, 0)]
    [InlineData(ImportMode.Update, nameof(IBulkOperationExecutor.UpdateMultipleAsync), 0, 3)]
    public async Task CreateAndUpdate_SendTheirOwnOperation_AndReportCreatedAndUpdated(
        ImportMode mode, string operation, int created, int updated)
    {
        var sut = CreateImporter();
        var data = Data((Table("account"), Accounts(3)));

        var result = await sut.ImportAsync(data, Plan("account"), new ImportOptions { Mode = mode });

        _bulkCalls.Select(c => c.Operation).Distinct().Should().Equal(operation);
        _bulkCalls.Sum(c => c.Count).Should().Be(3);
        result.EntityResults.Single().CreatedCount.Should().Be(created);
        result.EntityResults.Single().UpdatedCount.Should().Be(updated);
        result.EntityResults.Single().SkippedCount.Should().Be(0);
    }

    [Theory]
    [InlineData(ImportMode.Create, typeof(CreateRequest), 3, 0)]
    [InlineData(ImportMode.Update, typeof(UpdateRequest), 0, 3)]
    public async Task IndividualPath_SendsTheModesRequest_AndReportsCreatedAndUpdated(
        ImportMode mode, Type requestType, int created, int updated)
    {
        var sut = CreateImporter();
        var data = Data((Table("account"), Accounts(3)));
        RecordIndividualRequests();

        var result = await sut.ImportAsync(data, Plan("account"), new ImportOptions { Mode = mode, UseBulkApis = false });

        _individualRequests.Should().HaveCount(3).And.AllSatisfy(r => r.Should().BeOfType(requestType));
        result.EntityResults.Single().CreatedCount.Should().Be(created);
        result.EntityResults.Single().UpdatedCount.Should().Be(updated);
    }

    [Fact]
    public async Task IndividualUpsert_ReportsCreatedAndUpdatedFromTheResponses()
    {
        var sut = CreateImporter();
        var records = Accounts(3);
        var data = Data((Table("account"), records));
        RecordIndividualRequests(request =>
        {
            var target = ((UpsertRequest)request).Target;
            return new UpsertResponse { Results = { ["Target"] = target.ToEntityReference(), ["RecordCreated"] = target.Id == records[0].Id } };
        });

        var result = await sut.ImportAsync(data, Plan("account"), new ImportOptions { Mode = ImportMode.Upsert, UseBulkApis = false });

        result.EntityResults.Single().CreatedCount.Should().Be(1);
        result.EntityResults.Single().UpdatedCount.Should().Be(2);
    }

    private sealed class SkipFirstRecordFilter(Guid skip) : IRecordFilter
    {
        public bool CanHandle(string entityLogicalName) => entityLogicalName == "account";
        public bool ShouldSkip(Entity record, ImportContext context) => record.Id == skip;
    }

    [Fact]
    public async Task RecordsLeftOutByAFilter_AreReportedAsSkipped()
    {
        var records = Accounts(3);
        var sut = CreateImporter(filters: new[] { new SkipFirstRecordFilter(records[0].Id) });
        var data = Data((Table("account"), records));

        var result = await sut.ImportAsync(data, Plan("account"), new ImportOptions { Mode = ImportMode.Create });

        _bulkCalls.Sum(c => c.Count).Should().Be(2);
        result.EntityResults.Single().SkippedCount.Should().Be(1);
        result.EntityResults.Single().CreatedCount.Should().Be(2);
    }
}
