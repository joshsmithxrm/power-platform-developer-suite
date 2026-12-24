using System.Collections.Concurrent;
using System.ServiceModel;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Moq;
using PPDS.Migration.Analysis;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Import.Handlers;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using PPDS.Migration.Tests.Analysis;
using PPDS.Tests.Shared;
using Xunit;
using Xunit.Abstractions;

namespace PPDS.Migration.Tests.Import;

/// <summary>
/// Imports schemas whose tables refer to each other (#2043) in-process, through the real dependency graph, plan
/// builder, importer and bulk executor, against a fake that behaves like Dataverse for what matters here: a write
/// that refers to a record not yet written is rejected, and in create mode a second create of the same record is
/// rejected.
/// </summary>
[Trait("Category", "Unit")]
public class CycleImportTests
{
    private const int NonRetryableErrorCode = -2147220891;
    private readonly ITestOutputHelper _output;
    private bool _skipUnresolved;
    private readonly Dictionary<string, Dictionary<string, FieldValidity>> _targetFields = new();
    private bool _continueOnError = true;
    private bool _useBulkApis = true;
    private UserMappingCollection? _userMappings;
    private Guid? _currentUserId;
    private bool _stripOwnerFields;
    private readonly List<IRecordTransformer> _transformers = new();

    /// <summary>Columns the target does not accept for an operation.</summary>
    private readonly List<(string Field, ImportMode Mode)> _notWritable = new();
    private readonly Mock<IProgressReporter> _progress = new();

    public CycleImportTests(ITestOutputHelper output) => _output = output;

    [Theory]
    [InlineData(ImportMode.Upsert)]
    [InlineData(ImportMode.Create)]
    public async Task Import_SelfReferencingTableInACycle_WritesEachRecordOnceAndEveryLookupEndsSet(ImportMode mode)
    {
        // The issue's first schema: account refers to itself (parentaccountid) and to contact (primarycontactid);
        // contact refers to account through a plain lookup.
        var a1 = Guid.NewGuid();
        var a2 = Guid.NewGuid();
        var a3 = Guid.NewGuid();
        var c1 = Guid.NewGuid();
        var c2 = Guid.NewGuid();
        var accounts = new List<Entity>
        {
            Record("account", a1, "A1", ("primarycontactid", "contact", c1)),
            Record("account", a2, "A2", ("parentaccountid", "account", a1), ("primarycontactid", "contact", c2)),
            Record("account", a3, "A3", ("parentaccountid", "account", a2))
        };
        var contacts = new List<Entity>
        {
            Record("contact", c1, "C1", ("parentcustomerid", "account", a1)),
            Record("contact", c2, "C2", ("parentcustomerid", "account", a2))
        };
        var schema = CyclePlanTests.SchemaNamed("self-referencing account in a cycle with contact");
        var target = new SimulatedTarget(schema);
        var expectedLookups = SourceLookups(accounts.Concat(contacts));

        var result = await RunImportAsync(schema, target, mode, accounts, contacts);

        _output.WriteLine(target.Report(result));
        target.FirstWritesPerRecord("account").Values.Should().AllSatisfy(n => n.Should().Be(1), target.Report(result));
        target.FirstWritesPerRecord("contact").Values.Should().AllSatisfy(n => n.Should().Be(1), target.Report(result));
        target.MaxConcurrentWrites("account").Should().Be(1, target.Report(result));
        target.Rejections.Should().BeEmpty(target.Report(result));
        result.Success.Should().BeTrue(target.Report(result));
        result.RecordsImported.Should().Be(5);
        result.EntityResults.Should().HaveCount(2);
        target.FinalLookups().Should().BeEquivalentTo(expectedLookups, target.Report(result));
    }

    [Theory]
    [MemberData(nameof(CyclePlanTests.SchemaNames), MemberType = typeof(CyclePlanTests))]
    public async Task Import_EachSchemaOfTheIssue_NoRejectionAndEveryLookupEndsSet(string schemaName)
    {
        // Two records per table; each record refers, through every lookup, to the other record of the target
        // table, so every lookup into a cycle points at a record that may be written later.
        var schema = CyclePlanTests.SchemaNamed(schemaName);
        var ids = schema.Entities.ToDictionary(
            e => e.LogicalName, _ => new[] { Guid.NewGuid(), Guid.NewGuid() }, StringComparer.OrdinalIgnoreCase);
        var data = schema.Entities.Select(table => Enumerable.Range(0, 2).Select(i =>
        {
            var lookups = table.Fields
                .Select(f => (f.LogicalName, Target: f.LookupEntity!.Split('|')[^1]))
                .Where(f => ids.ContainsKey(f.Target))
                .Select(f => (f.LogicalName, f.Target, ids[f.Target][1 - i]))
                .ToArray();
            return Record(table.LogicalName, ids[table.LogicalName][i], $"{table.LogicalName}{i}", lookups);
        }).ToList()).ToArray();
        var target = new SimulatedTarget(schema);
        var expectedLookups = SourceLookups(data.SelectMany(d => d));

        var result = await RunImportAsync(schema, target, ImportMode.Create, data);

        _output.WriteLine(target.Report(result));
        target.Rejections.Should().BeEmpty(target.Report(result));
        foreach (var table in schema.Entities)
        {
            target.FirstWritesPerRecord(table.LogicalName).Should().HaveCount(2)
                .And.AllSatisfy(kv => kv.Value.Should().Be(1), target.Report(result));
        }

        result.Success.Should().BeTrue(target.Report(result));
        result.RecordsImported.Should().Be(2 * schema.Entities.Count);
        target.FinalLookups().Should().BeEquivalentTo(expectedLookups, target.Report(result));
    }

    [Theory]
    [InlineData(ImportMode.Upsert)]
    [InlineData(ImportMode.Create)]
    public async Task Import_DeferredColumnNamingARecordOutsideTheData_IsSetInTheFirstWriteOnly(ImportMode mode)
    {
        // One deferred column, two kinds of value: only the one naming a record of this import waits.
        var ax = Guid.NewGuid();
        var c1 = Guid.NewGuid();
        var c2 = Guid.NewGuid();
        var contacts = new List<Entity>
        {
            Record("contact", c1, "C1", ("parentcustomerid", "account", ax)),
            Record("contact", c2, "C2", ("parentcustomerid", "contact", c1))
        };
        var schema = CyclePlanTests.Schema(
            CyclePlanTests.Table("contact", ("parentcustomerid", "customer", "account|contact")));
        var target = new SimulatedTarget(schema, ("account", ax));

        var result = await RunImportAsync(schema, target, mode, contacts);

        _output.WriteLine(target.Report(result));
        target.FirstWriteLookups("contact", c1)["parentcustomerid"].Should().Be(ax);
        target.FirstWriteLookups("contact", c2).Should().NotContainKey("parentcustomerid", target.Report(result));
        target.DeferredUpdates().Should().Equal(c2);
        AssertCleanImport(target, result, SourceLookups(contacts), recordCount: 2);
    }

    [Theory]
    [InlineData(ImportMode.Upsert)]
    [InlineData(ImportMode.Create)]
    public async Task Import_SelfReferencingAccountInACycleWithContact_AndALookupOutsideTheFile_AllLookupsSet(ImportMode mode)
    {
        // The live scenario of the pull request: account AX exists in the target and is not in the file.
        var ax = Guid.NewGuid();
        var (a1, a2, a3) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (c1, c2, c3) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var accounts = new List<Entity>
        {
            Record("account", a1, "A1", ("primarycontactid", "contact", c1)),
            Record("account", a2, "A2", ("parentaccountid", "account", a1), ("primarycontactid", "contact", c2)),
            Record("account", a3, "A3", ("parentaccountid", "account", a2))
        };
        var contacts = new List<Entity>
        {
            Record("contact", c1, "C1", ("parentcustomerid", "account", a1)),
            Record("contact", c2, "C2", ("parentcustomerid", "contact", c1)),
            Record("contact", c3, "C3", ("parentcustomerid", "account", ax))
        };
        var schema = CyclePlanTests.SchemaNamed("self-referencing account, customer lookup from contact");
        var target = new SimulatedTarget(schema, ("account", ax));
        var expectedLookups = SourceLookups(accounts.Concat(contacts));

        var result = await RunImportAsync(schema, target, mode, accounts, contacts);

        _output.WriteLine(target.Report(result));
        target.FirstWriteLookups("contact", c3).Should().ContainKey("parentcustomerid", target.Report(result));
        target.FirstWriteLookups("contact", c1).Should().ContainKey("parentcustomerid", "A1 is written in an earlier tier");
        AssertCleanImport(target, result, expectedLookups, recordCount: 6);
    }

    [Theory]
    [InlineData("new_activity")]
    [InlineData("a_activity")] // sorts before "contact", so only the partylist rule puts contact first
    public async Task Import_PartylistInACycle_IsSentInTheFirstWrite(string activityTable)
    {
        // Review point 2: a partylist column is never deferred, because the deferred phase writes only single lookups,
        // so the table it names must be written before the table that carries it, whatever their names.
        var contactId = Guid.NewGuid();
        var activityId = Guid.NewGuid();
        var party = new Entity("activityparty") { ["partyid"] = new EntityReference("contact", contactId) };
        var activities = new List<Entity>
        {
            new Entity(activityTable, activityId) { ["name"] = "T1", ["new_parties"] = new EntityCollection(new List<Entity> { party }) }
        };
        var contacts = new List<Entity> { Record("contact", contactId, "C1", ("new_activityid", activityTable, activityId)) };
        var schema = CyclePlanTests.Schema(
            CyclePlanTests.Table(activityTable, ("new_parties", "partylist", $"{activityTable}|contact")),
            CyclePlanTests.Table("contact", ("new_activityid", "lookup", activityTable)));
        var target = new SimulatedTarget(schema);

        var result = await RunImportAsync(schema, target, ImportMode.Create, activities, contacts);

        _output.WriteLine(target.Report(result));
        target.Rejections.Should().BeEmpty(target.Report(result));
        var firstWrite = target.Fake.Requests.OfType<CreateMultipleRequest>()
            .SelectMany(r => r.Targets.Entities)
            .Single(e => e.LogicalName == activityTable);
        firstWrite.GetAttributeValue<EntityCollection>("new_parties").Entities.Should().ContainSingle()
            .Which.GetAttributeValue<EntityReference>("partyid").Id.Should().Be(contactId);
        result.Success.Should().BeTrue(target.Report(result));
    }

    [Theory]
    [InlineData(ImportMode.Upsert)]
    [InlineData(ImportMode.Create)]
    public async Task Import_DeferredColumnNamingARecordInASkippedTable_IsSetInTheFirstWriteOnly(ImportMode mode)
    {
        var a1 = Guid.NewGuid();
        var c1 = Guid.NewGuid();
        var c2 = Guid.NewGuid();
        var accounts = new List<Entity> { Record("account", a1, "A1") };
        var contacts = new List<Entity>
        {
            Record("contact", c1, "C1", ("parentcustomerid", "account", a1)),
            Record("contact", c2, "C2", ("parentcustomerid", "contact", c1))
        };
        var account = CyclePlanTests.Table("account");
        account.ImportMode = ImportMode.Skip;
        var schema = CyclePlanTests.Schema(
            account,
            CyclePlanTests.Table("contact", ("parentcustomerid", "customer", "account|contact")));
        var target = new SimulatedTarget(schema, ("account", a1));

        var result = await RunImportAsync(schema, target, mode, accounts, contacts);

        _output.WriteLine(target.Report(result));
        target.FirstWritesPerRecord("account").Should().BeEmpty("account is skipped");
        target.FirstWriteLookups("contact", c1)["parentcustomerid"].Should().Be(a1);
        target.DeferredUpdates().Should().Equal(c2);
        AssertCleanImport(target, result, SourceLookups(contacts), recordCount: 2);
    }

    [Fact]
    public async Task Import_CallersOwnPlan_WithNoFieldsInTheSchema_HoldsBackOnlyValuesNamingRecordsWrittenLater()
    {
        // Review round 2, MF1 second cause: a caller passes its own plan through the public overload, and the
        // schema lists no fields. The pending records must come from the reference's own table, not the schema.
        var ax = Guid.NewGuid();
        var (a1, a2, a3) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var accounts = new List<Entity>
        {
            Record("account", a1, "A1"),
            Record("account", a2, "A2", ("parentaccountid", "account", a1)),
            Record("account", a3, "A3", ("parentaccountid", "account", ax))
        };
        var schema = CyclePlanTests.Schema(CyclePlanTests.Table("account"));
        var plan = new ExecutionPlan
        {
            Tiers = new List<ImportTier> { new() { TierNumber = 0, Entities = new List<string> { "account" } } },
            DeferredFields = new Dictionary<string, IReadOnlyList<string>> { ["account"] = new List<string> { "parentaccountid" } }
        };
        var target = new SimulatedTarget(schema, ("account", ax));
        var expectedLookups = SourceLookups(accounts);

        var result = await RunImportAsync(schema, target, ImportMode.Create, plan, Array.Empty<IRecordFilter>(), accounts);

        _output.WriteLine(target.Report(result));
        target.FirstWriteLookups("account", a2).Should().NotContainKey("parentaccountid", target.Report(result));
        target.FirstWriteLookups("account", a3).Should().ContainKey("parentaccountid", target.Report(result));
        AssertCleanImport(target, result, expectedLookups, recordCount: 3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Import_LookupToARecordDroppedByARecordFilter_IsSentAndDataverseDecides(bool existsInTarget)
    {
        // A record filter decides when its own table is processed, so the value is held back. The record is then
        // one this import does not write, like the SYSTEM user, and a lookup to it is sent like any other.
        var c1 = Guid.NewGuid();
        var c2 = Guid.NewGuid();
        var contacts = new List<Entity>
        {
            Record("contact", c2, "C2", ("parentcustomerid", "contact", c1)),
            Record("contact", c1, "C1")
        };
        var schema = CyclePlanTests.Schema(
            CyclePlanTests.Table("contact", ("parentcustomerid", "customer", "account|contact")));
        var target = existsInTarget ? new SimulatedTarget(schema, ("contact", c1)) : new SimulatedTarget(schema);

        var result = await RunImportAsync(
            schema, target, ImportMode.Create, plan: null, new IRecordFilter[] { new DropRecordFilter("contact", c1) }, contacts);

        _output.WriteLine(target.Report(result));
        target.FirstWritesPerRecord("contact").Keys.Should().Equal(c2);
        target.FirstWriteLookups("contact", c2).Should().NotContainKey("parentcustomerid", target.Report(result));
        target.DeferredUpdates().Should().Equal(c2);
        result.UnresolvedLookupFailures.Should().Be(0);
        if (existsInTarget)
        {
            AssertCleanImport(target, result, SourceLookups(contacts), recordCount: 1);
            return;
        }

        target.Rejections.Should().ContainSingle();
        target.FinalLookups().Should().BeEmpty();
        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.RecordId == c2 && e.Phase == MigrationPhase.ProcessingDeferredFields)
            .Which.Message.Should().Contain("not yet written", "the target's reason is reported");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Import_HeldBackLookupWhoseRecordThenFailed_IsUnresolved(bool skipUnresolved)
    {
        // The contact already exists, so Create rejects it. That it exists does not make the lookup resolved.
        _skipUnresolved = skipUnresolved;
        var schema = CyclePlanTests.SchemaNamed("two-table cycle");
        var a = Guid.NewGuid();
        var c1 = Guid.NewGuid();
        var target = new SimulatedTarget(schema, ("contact", c1));
        var accounts = new List<Entity> { Record("account", a, "A", ("primarycontactid", "contact", c1)) };
        var contacts = new List<Entity> { Record("contact", c1, "C") };

        var result = await RunImportAsync(schema, target, ImportMode.Create, accounts, contacts);

        target.FirstWritesPerRecord("account")[a].Should().Be(1);
        target.DeferredUpdates().Should().BeEmpty();
        target.FinalLookups().Should().BeEmpty();
        result.Success.Should().BeFalse();
        result.UnresolvedLookupsSkipped.Should().Be(skipUnresolved ? 1 : 0);
        result.UnresolvedLookupFailures.Should().Be(skipUnresolved ? 0 : 1);
    }

    private static void AssertCleanImport(
        SimulatedTarget target, ImportResult result, Dictionary<string, Guid> expectedLookups, int recordCount)
    {
        target.Rejections.Should().BeEmpty(target.Report(result));
        result.Success.Should().BeTrue(target.Report(result));
        result.Errors.Should().BeEmpty(target.Report(result));
        result.Warnings.Should().BeEmpty(target.Report(result));
        result.RecordsImported.Should().Be(recordCount, target.Report(result));
        target.FinalLookups().Should().BeEquivalentTo(expectedLookups, target.Report(result));
    }

    private Task<ImportResult> RunImportAsync(
        MigrationSchema schema, SimulatedTarget target, ImportMode mode, params List<Entity>[] records) =>
        RunImportAsync(schema, target, mode, plan: null, filters: Array.Empty<IRecordFilter>(), records);

    /// <summary>Runs one import of the given records against the simulated target and returns its result.</summary>
    /// <param name="plan">When set, imported through the public overload that takes a caller's plan.</param>
    private async Task<ImportResult> RunImportAsync(
        MigrationSchema schema, SimulatedTarget target, ImportMode mode, ExecutionPlan? plan,
        IRecordFilter[] filters, params List<Entity>[] records) =>
        await RunImportAsync(schema, target, mode, plan, filters, CancellationToken.None, records);

    private async Task<ImportResult> RunImportAsync(
        MigrationSchema schema, SimulatedTarget target, ImportMode mode, ExecutionPlan? plan,
        IRecordFilter[] filters, CancellationToken cancellationToken, params List<Entity>[] records)
    {
        var data = new MigrationData
        {
            Schema = schema,
            EntityData = records.ToDictionary(
                r => r[0].LogicalName, r => (IReadOnlyList<Entity>)r, StringComparer.OrdinalIgnoreCase)
        };

        var dataReader = new Mock<ICmtDataReader>();
        dataReader
            .Setup(r => r.ReadAsync(It.IsAny<string>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(data);

        var executor = target.Fake.CreateExecutor();
        var prober = new BulkOperationProber(executor);
        var schemaValidator = new Mock<ISchemaValidator>();
        schemaValidator
            .Setup(v => v.LoadTargetFieldMetadataAsync(
                It.IsAny<IEnumerable<string>>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FieldMetadataCollection(_targetFields));
        schemaValidator
            .Setup(v => v.DetectMissingColumns(It.IsAny<MigrationData>(), It.IsAny<FieldMetadataCollection>()))
            .Returns(new SchemaMismatchResult(new Dictionary<string, List<string>>()));
        schemaValidator
            .Setup(v => v.ShouldIncludeField(
                It.IsAny<string>(), It.IsAny<ImportMode>(),
                It.IsAny<IReadOnlyDictionary<string, FieldValidity>?>(), out It.Ref<string?>.IsAny))
            .Returns(true);
        foreach (var (field, refusedMode) in _notWritable)
        {
            schemaValidator
                .Setup(v => v.ShouldIncludeField(field, refusedMode,
                    It.IsAny<IReadOnlyDictionary<string, FieldValidity>?>(), out It.Ref<string?>.IsAny))
                .Returns(false);
        }

        var importer = new TieredImporter(
            target.Fake.Pool.Object,
            executor,
            dataReader.Object,
            new DependencyGraphBuilder(),
            new ExecutionPlanBuilder(),
            schemaValidator.Object,
            new DeferredFieldProcessor(target.Fake.Pool.Object, prober),
            new RelationshipProcessor(target.Fake.Pool.Object),
            prober,
            recordFilters: filters,
            recordTransformers: _transformers,
            migrationOptions: null,
            pluginStepManager: new Mock<IPluginStepManager>().Object,
            logger: null);

        var options = new ImportOptions
        {
            Mode = mode,
            RespectDisablePluginsSetting = false,
            ContinueOnError = _continueOnError,
            UseBulkApis = _useBulkApis,
            UserMappings = _userMappings,
            CurrentUserId = _currentUserId,
            StripOwnerFields = _stripOwnerFields,
            SkipUnresolvedLookups = _skipUnresolved
        };

        // Both public overloads may receive objects the caller needs to retry or inspect.
        var originals = records.SelectMany(batch => batch).Select(row => new
        {
            Row = row, row.Id, row.LogicalName,
            Fields = row.Attributes.ToDictionary(a => a.Key, a => a.Value),
            Lookups = row.Attributes.Values.OfType<EntityReference>()
                .Select(r => (Reference: r, r.Id, r.LogicalName)).ToArray()
        }).ToArray();
        try
        {
            return plan == null
                ? await importer.ImportAsync("archive.zip", options, _progress.Object, cancellationToken)
                : await importer.ImportAsync(data, plan, options, _progress.Object, cancellationToken);
        }
        finally
        {
            Assert.Equal(originals.Select(o => o.Row), records.SelectMany(batch => batch));
            foreach (var original in originals)
            {
                Assert.Equal(original.Id, original.Row.Id);
                Assert.Equal(original.LogicalName, original.Row.LogicalName);
                Assert.Equal(original.Fields.Count, original.Row.Attributes.Count);
                foreach (var pair in original.Fields)
                {
                    Assert.True(original.Row.Attributes.TryGetValue(pair.Key, out var actual));
                    Assert.Same(pair.Value, actual);
                }
                foreach (var lookup in original.Lookups)
                {
                    Assert.Equal(lookup.Id, lookup.Reference.Id);
                    Assert.Equal(lookup.LogicalName, lookup.Reference.LogicalName);
                }
            }
        }
    }

    /// <summary>Marks a column as required by Dataverse in the target, whatever the archive says.</summary>
    private void RequireInTarget(string table, string field)
    {
        if (!_targetFields.TryGetValue(table, out var fields)) _targetFields[table] = fields = new();
        fields[field] = new FieldValidity(true, true) { IsSystemRequired = true };
    }

    private sealed class ReplaceLookup(Guid id, string field, EntityReference value) : IRecordTransformer
    {
        public bool CanHandle(string entityLogicalName) => entityLogicalName == value.LogicalName;

        public Entity Transform(Entity record, ImportContext context)
        {
            if (record.Id == id) record[field] = value;
            return record;
        }
    }

    private sealed class DropRecordFilter(string table, Guid id) : IRecordFilter
    {
        public bool CanHandle(string entityLogicalName) => entityLogicalName == table;

        public bool ShouldSkip(Entity record, ImportContext context) => record.Id == id;
    }

    private static Entity Record(string table, Guid id, string name, params (string Field, string Target, Guid Id)[] lookups)
    {
        var record = new Entity(table, id) { ["name"] = name };
        foreach (var (field, targetTable, targetId) in lookups)
        {
            record[field] = new EntityReference(targetTable, targetId);
        }

        return record;
    }

    private static Dictionary<string, Guid> SourceLookups(IEnumerable<Entity> records) =>
        records
            .SelectMany(r => r.Attributes
                .Where(a => a.Value is EntityReference)
                .Select(a => (Key: $"{r.LogicalName}:{r.Id}.{a.Key}", ((EntityReference)a.Value).Id)))
            .ToDictionary(x => x.Key, x => x.Id);

    /// <summary>
    /// The fake's view of the target: records written so far, each write's concurrency, and every write it
    /// rejected because the record referred to a record not yet written or (create) already existed.
    /// </summary>
    private sealed class SimulatedTarget
    {
        private readonly HashSet<string> _tables;
        private readonly ConcurrentDictionary<(string Table, Guid Id), ConcurrentDictionary<string, Guid>> _records = new();
        private readonly ConcurrentDictionary<string, int> _inFlight = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, int> _maxInFlight = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentQueue<(string Table, Guid Id)> _firstWrites = new();
        private readonly object _lock = new();

        private readonly ConcurrentDictionary<(string Table, Guid Id), Dictionary<string, Guid>> _firstWriteLookups = new();

        /// <summary>Creates the simulated target for a schema, with the records that already exist in it.</summary>
        /// <param name="schema">The import's schema.</param>
        /// <param name="existing">Records that already exist in the target and are not in the file.</param>
        public SimulatedTarget(MigrationSchema schema, params (string Table, Guid Id)[] existing)
        {
            _tables = new HashSet<string>(schema.Entities.Select(e => e.LogicalName), StringComparer.OrdinalIgnoreCase);
            foreach (var record in existing)
            {
                _tables.Add(record.Table);
                _records[record] = new ConcurrentDictionary<string, Guid>();
            }

            Fake = new FakeBulkDataverse { BeforeAnswer = AnswerAsync };
        }

        /// <summary>The lookups a record's first write carried.</summary>
        public Dictionary<string, Guid> FirstWriteLookups(string table, Guid id) =>
            _firstWriteLookups.TryGetValue((table, id), out var lookups) ? lookups : new Dictionary<string, Guid>();

        /// <summary>Records written a second time, to set the lookups their first write held back.</summary>
        public IEnumerable<Guid> DeferredUpdates() =>
            Fake.Requests.OfType<UpdateMultipleRequest>().SelectMany(r => r.Targets.Entities)
                .Where(e => !e.Contains("name")).Select(e => e.Id);

        public FakeBulkDataverse Fake { get; }

        public ConcurrentQueue<string> Rejections { get; } = new();

        public Dictionary<Guid, int> FirstWritesPerRecord(string table) =>
            _firstWrites.Where(w => w.Table == table).GroupBy(w => w.Id).ToDictionary(g => g.Key, g => g.Count());

        public int MaxConcurrentWrites(string table) => _maxInFlight.GetValueOrDefault(table);

        public Dictionary<string, Guid> FinalLookups() =>
            _records.SelectMany(r => r.Value.Select(a => (Key: $"{r.Key.Table}:{r.Key.Id}.{a.Key}", a.Value)))
                .ToDictionary(x => x.Key, x => x.Value);

        public string Report(ImportResult result)
        {
            var writes = Fake.Requests
                .Select(r => r switch
                {
                    CreateMultipleRequest c => $"CreateMultiple {c.Targets.EntityName} x{c.Targets.Entities.Count}",
                    UpsertMultipleRequest u => $"UpsertMultiple {u.Targets.EntityName} x{u.Targets.Entities.Count}",
                    UpdateMultipleRequest u => $"UpdateMultiple {u.Targets.EntityName} x{u.Targets.Entities.Count}",
                    _ => r.RequestName
                });
            var perRecord = _firstWrites.GroupBy(w => w.Table)
                .Select(g => $"{g.Key}: {string.Join(",", g.GroupBy(w => w.Id).Select(x => x.Count()))}");
            return $"requests [{string.Join("; ", writes)}]; first writes per record [{string.Join("; ", perRecord)}]; " +
                   $"max concurrent writes [{string.Join(", ", _maxInFlight.Select(m => $"{m.Key}={m.Value}"))}]; " +
                   $"rejections [{string.Join("; ", Rejections)}]; result Success={result.Success} " +
                   $"RecordsImported={result.RecordsImported} SourceRecordCount={result.SourceRecordCount} " +
                   $"RecordsUpdated={result.RecordsUpdated} Errors={result.Errors.Count} " +
                   $"EntityResults=[{string.Join(", ", result.EntityResults.Select(e => $"{e.EntityLogicalName}:{e.SuccessCount}/{e.RecordCount} failed {e.FailureCount}"))}]";
        }

        private async Task AnswerAsync(OrganizationRequest request, int attempt)
        {
            var (targets, isFirstWrite, isCreate) = request switch
            {
                CreateMultipleRequest c => (c.Targets, true, true),
                UpsertMultipleRequest u => (u.Targets, true, false),
                UpdateMultipleRequest u => (u.Targets, false, false),
                _ => (null, false, false)
            };
            if (targets == null)
            {
                return;
            }

            var table = targets.EntityName;
            var now = _inFlight.AddOrUpdate(table, 1, (_, n) => n + 1);
            _maxInFlight.AddOrUpdate(table, now, (_, n) => Math.Max(n, now));
            try
            {
                // Long enough for a second write of the same table, if one runs, to overlap this one.
                await Task.Delay(50);

                lock (_lock)
                {
                    var problems = new List<string>();
                    foreach (var record in targets.Entities)
                    {
                        if (isFirstWrite)
                        {
                            _firstWrites.Enqueue((table, record.Id));
                            _firstWriteLookups[(table, record.Id)] = record.Attributes
                                .Where(a => a.Value is EntityReference)
                                .ToDictionary(a => a.Key, a => ((EntityReference)a.Value).Id);
                            if (isCreate && _records.ContainsKey((table, record.Id)))
                            {
                                problems.Add($"{table} {record.GetAttributeValue<string>("name")} already exists");
                            }
                        }
                        else if (!_records.ContainsKey((table, record.Id)))
                        {
                            problems.Add($"{table} {record.Id} to update does not exist");
                        }

                        foreach (var attribute in record.Attributes)
                        {
                            // A partylist value names its records through the activity parties it holds.
                            var references = attribute.Value switch
                            {
                                EntityReference single => new[] { single },
                                EntityCollection parties => parties.Entities
                                    .Select(p => p.GetAttributeValue<EntityReference>("partyid"))
                                    .Where(r => r != null)
                                    .ToArray(),
                                _ => Array.Empty<EntityReference>()
                            };
                            foreach (var er in references)
                            {
                                if (_tables.Contains(er.LogicalName) && !_records.ContainsKey((er.LogicalName, er.Id)))
                                {
                                    problems.Add(
                                        $"{table} {record.GetAttributeValue<string>("name")}.{attribute.Key} refers to a {er.LogicalName} not yet written");
                                }
                            }
                        }
                    }

                    if (problems.Count > 0)
                    {
                        foreach (var problem in problems)
                        {
                            Rejections.Enqueue(problem);
                        }

                        var fault = new OrganizationServiceFault { ErrorCode = NonRetryableErrorCode, Message = problems[0] };
                        throw new FaultException<OrganizationServiceFault>(fault, new FaultReason(fault.Message));
                    }

                    foreach (var record in targets.Entities)
                    {
                        var stored = _records.GetOrAdd((table, record.Id), _ => new ConcurrentDictionary<string, Guid>());
                        foreach (var attribute in record.Attributes)
                        {
                            if (attribute.Value is EntityReference er)
                            {
                                stored[attribute.Key] = er.Id;
                            }
                            else if (attribute.Value is null)
                            {
                                stored.TryRemove(attribute.Key, out _);
                            }
                        }
                    }
                }
            }
            finally
            {
                _inFlight.AddOrUpdate(table, 0, (_, n) => n - 1);
            }
        }
    }

    [Theory]
    [InlineData(true, ImportMode.Create)]
    [InlineData(true, ImportMode.Upsert)]
    [InlineData(false, ImportMode.Create)]
    [InlineData(false, ImportMode.Upsert)]
    public async Task Import_RequiredDirectionOfCycle_IsPresentInFirstWrite(bool contactRequired, ImportMode mode)
    {
        var schema = CyclePlanTests.SchemaNamed("two-table cycle");
        // The archive names the wrong direction. Only the target's requirement counts.
        schema.Entities[0].Fields.Single().IsRequired = !contactRequired;
        schema.Entities[1].Fields.Single().IsRequired = contactRequired;
        _targetFields["account"] = new() { ["primarycontactid"] = new FieldValidity(true, true) { IsSystemRequired = contactRequired } };
        _targetFields["contact"] = new() { ["new_accountid"] = new FieldValidity(true, true) { IsSystemRequired = !contactRequired } };
        var a = Guid.NewGuid();
        var c = Guid.NewGuid();
        var target = new SimulatedTarget(schema);
        var accounts = new List<Entity> { Record("account", a, "A", ("primarycontactid", "contact", c)) };
        var contacts = new List<Entity> { Record("contact", c, "C", ("new_accountid", "account", a)) };
        var expected = SourceLookups(accounts.Concat(contacts));

        var result = await RunImportAsync(schema, target, mode, accounts, contacts);

        AssertCleanImport(target, result, expected, 2);
        target.FirstWritesPerRecord("account")[a].Should().Be(1);
        target.FirstWritesPerRecord("contact")[c].Should().Be(1);
        if (contactRequired)
        {
            target.FirstWriteLookups("account", a)["primarycontactid"].Should().Be(c);
            target.FirstWriteLookups("contact", c).Should().NotContainKey("new_accountid");
        }
        else
        {
            target.FirstWriteLookups("contact", c)["new_accountid"].Should().Be(a);
            target.FirstWriteLookups("account", a).Should().NotContainKey("primarycontactid");
        }
    }

    [Theory]
    [InlineData(ImportMode.Create, false)]
    [InlineData(ImportMode.Upsert, false)]
    [InlineData(ImportMode.Create, true)]
    [InlineData(ImportMode.Upsert, true)]
    public async Task Import_ImpossibleRequiredCycle_RefusesBeforeAnyWrite(ImportMode mode, bool suppliedPlan)
    {
        var schema = CyclePlanTests.Schema(
            CyclePlanTests.Table("earlier"),
            CyclePlanTests.Table("account", ("primarycontactid", "lookup", "contact")),
            CyclePlanTests.Table("contact", ("new_accountid", "lookup", "account")));
        RequireInTarget("account", "primarycontactid");
        RequireInTarget("contact", "new_accountid");
        var a = Guid.NewGuid();
        var c = Guid.NewGuid();
        var target = new SimulatedTarget(schema);
        var earlier = new List<Entity> { Record("earlier", Guid.NewGuid(), "Independent") };
        var accounts = new List<Entity> { Record("account", a, "A", ("primarycontactid", "contact", c)) };
        var contacts = new List<Entity> { Record("contact", c, "C", ("new_accountid", "account", a)) };
        var plan = suppliedPlan ? new ExecutionPlan
        {
            Tiers = new List<ImportTier>
            {
                new() { TierNumber = 0, Entities = new List<string> { "earlier" } },
                new() { TierNumber = 1, Entities = new List<string> { "account" } },
                new() { TierNumber = 2, Entities = new List<string> { "contact" } }
            },
            DeferredFields = new Dictionary<string, IReadOnlyList<string>>
            {
                ["account"] = new List<string> { "primarycontactid" }
            }
        } : null;

        var refusal = await Assert.ThrowsAsync<ImportRefusedException>(() =>
            RunImportAsync(schema, target, mode, plan, Array.Empty<IRecordFilter>(), earlier, accounts, contacts));

        refusal.Reason.Should().Be("RequiredLookupCycle");
        refusal.Message.Should().Contain("requires").And.Contain("cycle");
        refusal.Message.Should().Contain("account.primarycontactid").And.Contain("contact.new_accountid")
            .And.NotContain("earlier").And.NotContain(a.ToString()).And.NotContain(c.ToString());
        target.Fake.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Import_CycleOfColumnsDataverseDoesNotEnforce_IsNotRefused(bool metadataKnown, bool update)
    {
        // The archive's flag also covers business-required columns, which an SDK write can leave empty at first.
        // An update can wait as well, even for a system-required column: the record already has a value.
        var schema = CyclePlanTests.SchemaNamed("two-table cycle");
        var a = Guid.NewGuid();
        var c = Guid.NewGuid();
        foreach (var (table, field) in new[] { ("account", "primarycontactid"), ("contact", "new_accountid") })
        {
            schema.GetEntity(table)!.Fields.Single().IsRequired = true;
            if (metadataKnown)
                _targetFields[table] = new() { [field] = new FieldValidity(true, true) { IsSystemRequired = update } };
        }
        var target = update ? new SimulatedTarget(schema, ("account", a), ("contact", c)) : new SimulatedTarget(schema);
        var accounts = new List<Entity> { Record("account", a, "A", ("primarycontactid", "contact", c)) };
        var contacts = new List<Entity> { Record("contact", c, "C", ("new_accountid", "account", a)) };

        var result = await RunImportAsync(schema, target, update ? ImportMode.Update : ImportMode.Create, accounts, contacts);

        AssertCleanImport(target, result, SourceLookups(accounts.Concat(contacts)), 2);
        target.DeferredUpdates().Should().Contain(a);
    }

    [Fact]
    public async Task Import_NullRequiredLookup_IsSentAsBeforeAndNotRefused()
    {
        RequireInTarget("contact", "new_accountid");
        var schema = CyclePlanTests.Schema(CyclePlanTests.Table("account"),
            CyclePlanTests.Table("contact", ("new_accountid", "lookup", "account")));
        var target = new SimulatedTarget(schema);
        var row = Record("contact", Guid.NewGuid(), "C");
        row["new_accountid"] = null;

        var result = await RunImportAsync(schema, target, ImportMode.Create,
            new List<Entity> { Record("account", Guid.NewGuid(), "A") }, new List<Entity> { row });

        AssertCleanImport(target, result, new Dictionary<string, Guid>(), 2);
        var sent = target.Fake.Requests.OfType<CreateMultipleRequest>().SelectMany(r => r.Targets.Entities).Single(e => e.Id == row.Id);
        sent.Attributes.Should().ContainKey("new_accountid").WhoseValue.Should().BeNull();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Import_HeldBackLookup_IsCheckedAgainstTheUpdateThatSetsIt(bool createAllowed, bool updateAllowed)
    {
        if (!createAllowed) _notWritable.Add(("parentaccountid", ImportMode.Create));
        if (!updateAllowed) _notWritable.Add(("parentaccountid", ImportMode.Update));
        var schema = CyclePlanTests.Schema(CyclePlanTests.Table("account", ("parentaccountid", "lookup", "account")));
        var target = new SimulatedTarget(schema);
        var parent = Record("account", Guid.NewGuid(), "Parent");
        var child = Record("account", Guid.NewGuid(), "Child", ("parentaccountid", "account", parent.Id));

        var result = await RunImportAsync(schema, target, ImportMode.Create, new List<Entity> { child, parent });

        result.Success.Should().BeTrue(target.Report(result));
        target.FirstWriteLookups("account", child.Id).Should().BeEmpty();
        target.DeferredUpdates().Should().BeEquivalentTo(updateAllowed ? new[] { child.Id } : Array.Empty<Guid>());
        // A column that can be set only on create cannot be set here, so it is listed. One the target
        // never accepts is left out, as in a first write.
        result.Warnings.Count(w => w.Code == ImportWarningCodes.UnresolvedLookupSkipped && w.Message.Contains(child.Id.ToString()))
            .Should().Be(createAllowed ? 1 : 0);
    }

    [Theory]
    [InlineData(ImportMode.Create, false)]
    [InlineData(ImportMode.Upsert, false)]
    [InlineData(ImportMode.Update, false)]
    [InlineData(ImportMode.Upsert, true)]
    public async Task Import_NullInAColumnThatCanBeHeldBack_IsInTheFirstWrite(ImportMode mode, bool required)
    {
        var schema = CyclePlanTests.Schema(CyclePlanTests.Table("account", ("parentaccountid", "lookup", "account")));
        if (required) RequireInTarget("account", "parentaccountid");
        var cleared = Record("account", Guid.NewGuid(), "Cleared");
        cleared["parentaccountid"] = null;
        var target = new SimulatedTarget(schema, ("account", cleared.Id));
        if (mode == ImportMode.Create) target = new SimulatedTarget(schema);

        var result = await RunImportAsync(schema, target, mode, new List<Entity> { cleared });

        result.Success.Should().BeTrue(target.Report(result));
        var sent = target.Fake.Requests.SelectMany(r => r switch
        {
            CreateMultipleRequest c => c.Targets.Entities,
            UpsertMultipleRequest u => u.Targets.Entities,
            UpdateMultipleRequest u => u.Targets.Entities,
            _ => Enumerable.Empty<Entity>()
        }).Should().ContainSingle(e => e.Id == cleared.Id).Subject;
        sent.Contains("parentaccountid").Should().BeTrue("a null clears the lookup, so it must be sent");
        sent["parentaccountid"].Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Import_LookupReplacedByATransformer_IsSetToTheNewValueOnly(bool newValueWaits)
    {
        var schema = CyclePlanTests.Schema(CyclePlanTests.Table("account", ("parentaccountid", "lookup", "account")));
        var (outside, later) = (Guid.NewGuid(), Record("account", Guid.NewGuid(), "Later"));
        var (original, replaced) = newValueWaits ? (outside, later.Id) : (later.Id, outside);
        var child = Record("account", Guid.NewGuid(), "Child", ("parentaccountid", "account", original));
        _transformers.Add(new ReplaceLookup(child.Id, "parentaccountid", new EntityReference("account", replaced)));
        var target = new SimulatedTarget(schema, ("account", outside));

        var result = await RunImportAsync(schema, target, ImportMode.Create, new List<Entity> { child, later });

        result.Success.Should().BeTrue(target.Report(result));
        target.FirstWriteLookups("account", child.Id).ContainsKey("parentaccountid").Should().Be(!newValueWaits);
        target.DeferredUpdates().Should().BeEquivalentTo(newValueWaits ? new[] { child.Id } : Array.Empty<Guid>());
        target.FinalLookups()[$"account:{child.Id}.parentaccountid"].Should().Be(replaced);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Import_StrippedOwner_IsNotSetByTheDeferredPhase(bool strip)
    {
        _stripOwnerFields = strip;
        var schema = CyclePlanTests.Schema(
            CyclePlanTests.Table("account", ("ownerid", "owner", "team")),
            CyclePlanTests.Table("team", ("new_accountid", "lookup", "account")));
        RequireInTarget("team", "new_accountid");
        var target = new SimulatedTarget(schema);
        var team = Record("team", Guid.NewGuid(), "T");
        var account = Record("account", Guid.NewGuid(), "A", ("ownerid", "team", team.Id));
        team["new_accountid"] = account.ToEntityReference();

        var result = await RunImportAsync(schema, target, ImportMode.Create, new List<Entity> { account }, new List<Entity> { team });

        result.Success.Should().BeTrue(target.Report(result));
        target.FirstWriteLookups("account", account.Id).Should().BeEmpty();
        target.DeferredUpdates().Should().BeEquivalentTo(strip ? Array.Empty<Guid>() : new[] { account.Id });
        target.FinalLookups().ContainsKey($"account:{account.Id}.ownerid").Should().Be(!strip);
    }

    [Theory]
    [InlineData("mapped")]
    [InlineData("default")]
    [InlineData("defaultFiltered")]
    public async Task Import_LookupToAUserInTheData_FollowsTheUserMapping(string kind)
    {
        // A user's own mapping applies at once. A user without one is left out only when this import does not write the user.
        var manager = Record("systemuser", Guid.NewGuid(), "Manager");
        var user = Record("systemuser", Guid.NewGuid(), "User", ("parentsystemuserid", "systemuser", manager.Id));
        var other = Guid.NewGuid();
        _currentUserId = other;
        _userMappings = new UserMappingCollection { UseCurrentUserAsDefault = true };
        if (kind == "mapped")
            _userMappings.Mappings[manager.Id] = new PPDS.Migration.Models.UserMapping { SourceUserId = manager.Id, TargetUserId = other };
        var schema = CyclePlanTests.Schema(CyclePlanTests.Table("systemuser", ("parentsystemuserid", "lookup", "systemuser")));
        var target = new SimulatedTarget(schema, ("systemuser", other));
        var filters = kind == "defaultFiltered" ? new IRecordFilter[] { new DropRecordFilter("systemuser", manager.Id) } : Array.Empty<IRecordFilter>();

        var result = await RunImportAsync(schema, target, ImportMode.Create, null, filters, new List<Entity> { user, manager });

        result.Success.Should().BeTrue(target.Report(result));
        target.FirstWriteLookups("systemuser", user.Id).ContainsKey("parentsystemuserid").Should().Be(kind == "mapped");
        if (kind == "defaultFiltered")
        {
            target.FinalLookups().Should().BeEmpty();
            target.DeferredUpdates().Should().BeEmpty("the update would have nothing to set");
        }
        else
        {
            target.FinalLookups()[$"systemuser:{user.Id}.parentsystemuserid"].Should().Be(kind == "default" ? manager.Id : other);
        }
        result.Warnings.Count(w => w.Code == ImportWarningCodes.UserMappingFallback).Should().Be(kind == "defaultFiltered" ? 1 : 0);
    }

    [Theory]
    [InlineData("before", ImportMode.Create)]
    [InlineData("before", ImportMode.Upsert)]
    [InlineData("after", ImportMode.Create)]
    [InlineData("after", ImportMode.Upsert)]
    [InlineData("mapped", ImportMode.Upsert)]
    [InlineData("failed", ImportMode.Upsert)]
    public async Task Import_UserColumn_UsesAUserThisImportWrote_WhateverTheTableOrder(string kind, ImportMode mode)
    {
        // The user's table is written before or after the account. Only a confirmed write of the user counts,
        // a mapping goes first, and an owner is left out in any case.
        var user = Record("systemuser", Guid.NewGuid(), "Reviewer");
        var account = Record("account", Guid.NewGuid(), "Contoso", ("new_reviewerid", "systemuser", user.Id), ("ownerid", "systemuser", user.Id));
        var other = Guid.NewGuid();
        _currentUserId = Guid.NewGuid();
        _userMappings = new UserMappingCollection();
        if (kind == "mapped")
            _userMappings.Mappings[user.Id] = new PPDS.Migration.Models.UserMapping { SourceUserId = user.Id, TargetUserId = other };
        var schema = CyclePlanTests.Schema(
            CyclePlanTests.Table("account", ("new_reviewerid", "lookup", "systemuser"), ("ownerid", "owner", "systemuser")),
            CyclePlanTests.Table("systemuser"));
        var plan = kind != "after" ? null : new ExecutionPlan
        {
            Tiers = new List<ImportTier>
            {
                new() { TierNumber = 0, Entities = new List<string> { "account" } },
                new() { TierNumber = 1, Entities = new List<string> { "systemuser" } }
            },
            DeferredFields = new Dictionary<string, IReadOnlyList<string>> { ["account"] = new List<string> { "new_reviewerid" } }
        };
        var target = new SimulatedTarget(schema, ("systemuser", other));
        if (kind == "failed")
        {
            target.Fake.FailingNames.Add("Reviewer");
            target.Fake.SingleWriteFault = _ => new OrganizationServiceFault { ErrorCode = NonRetryableErrorCode, Message = "Refused" };
        }

        var result = await RunImportAsync(schema, target, mode, plan, Array.Empty<IRecordFilter>(),
            new List<Entity> { account }, new List<Entity> { user });

        result.Success.Should().Be(kind != "failed", target.Report(result));
        target.Rejections.Should().BeEmpty(target.Report(result));
        target.FirstWriteLookups("account", account.Id).ContainsKey("new_reviewerid").Should().Be(kind is "before" or "mapped");
        var lookups = target.FinalLookups();
        lookups.GetValueOrDefault($"account:{account.Id}.new_reviewerid")
            .Should().Be(kind == "failed" ? Guid.Empty : kind == "mapped" ? other : user.Id);
        lookups.ContainsKey($"account:{account.Id}.ownerid").Should().Be(kind == "mapped");
        var fallbacks = result.Warnings.Where(w => w.Code == ImportWarningCodes.UserMappingFallback).Select(w => w.Message).ToArray();
        fallbacks.Count(m => m.Contains("with an owner")).Should().Be(kind == "mapped" ? 0 : 1);
        fallbacks.Count(m => m.Contains("in new_reviewerid")).Should().Be(kind == "failed" ? 1 : 0);
    }

    [Fact]
    public async Task Import_UpdateOfARecordWithAnUnmappedOwner_NeverSendsTheOwner()
    {
        // The owner is a user this import writes later, so without the rule for owners the column would wait and then be set.
        var owner = Record("systemuser", Guid.NewGuid(), "Owner");
        var account = Record("account", Guid.NewGuid(), "Contoso", ("ownerid", "systemuser", owner.Id));
        owner["new_accountid"] = new EntityReference("account", account.Id);
        _currentUserId = Guid.NewGuid();
        _userMappings = new UserMappingCollection();
        var schema = CyclePlanTests.Schema(
            CyclePlanTests.Table("account", ("ownerid", "owner", "systemuser")),
            CyclePlanTests.Table("systemuser", ("new_accountid", "lookup", "account")));
        var target = new SimulatedTarget(schema, ("systemuser", owner.Id), ("account", account.Id));

        var result = await RunImportAsync(schema, target, ImportMode.Update, new List<Entity> { account }, new List<Entity> { owner });

        result.Success.Should().BeTrue(target.Report(result));
        target.FinalLookups().Should().NotContainKey($"account:{account.Id}.ownerid");
        target.FinalLookups().Should().ContainKey($"systemuser:{owner.Id}.new_accountid");
        result.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.UserMappingFallback && w.Entity == "account");
    }

    [Theory]
    [InlineData(ImportMode.Upsert, true, true)]
    [InlineData(ImportMode.Upsert, false, true)]
    [InlineData(ImportMode.Upsert, false, false)]
    [InlineData(ImportMode.Create, true, true)]
    [InlineData(ImportMode.Create, false, false)]
    public async Task Import_RefusedRecordWithoutARequiredUser_SaysThatTheColumnWasLeftOut(ImportMode mode, bool bulk, bool continueOnError)
    {
        // The fake refuses the record. What matters is that every way to send it adds the reason.
        (_useBulkApis, _continueOnError) = (bulk, continueOnError);
        RequireInTarget("account", "new_reviewerid");
        _currentUserId = Guid.NewGuid();
        _userMappings = new UserMappingCollection();
        var schema = CyclePlanTests.Schema(CyclePlanTests.Table("account", ("new_reviewerid", "lookup", "systemuser")));
        var target = new SimulatedTarget(schema);
        target.Fake.FailingNames.Add("A");
        target.Fake.SingleWriteFault = _ => new OrganizationServiceFault { ErrorCode = NonRetryableErrorCode, Message = "Value missing" };
        var account = Record("account", Guid.NewGuid(), "A", ("new_reviewerid", "systemuser", Guid.NewGuid()));

        var result = await RunImportAsync(schema, target, mode, new List<Entity> { account });

        result.RecordsImported.Should().Be(0);
        result.Errors.Should().ContainSingle(e => e.RecordId == account.Id).Which.Message.Should()
            .Contain(". The import sent no value for new_reviewerid, because the user there is not in the user mapping");
    }

    [Fact]
    public async Task Import_RequiredCycleOfUsersThatAMappingResolves_IsNotRefused()
    {
        // A mapped user is sent as the target user, so it waits for no record of this import.
        RequireInTarget("systemuser", "parentsystemuserid");
        var schema = CyclePlanTests.Schema(CyclePlanTests.Table("systemuser", ("parentsystemuserid", "lookup", "systemuser")));
        var source = Guid.NewGuid();
        var mapped = Guid.NewGuid();
        var target = new SimulatedTarget(schema, ("systemuser", mapped));
        _userMappings = new UserMappingCollection
        {
            Mappings = new Dictionary<Guid, PPDS.Migration.Models.UserMapping> { [source] = new() { SourceUserId = source, TargetUserId = mapped } }
        };

        var result = await RunImportAsync(schema, target, ImportMode.Create,
            new List<Entity> { Record("systemuser", source, "U", ("parentsystemuserid", "systemuser", source)) });

        result.Success.Should().BeTrue(target.Report(result));
        target.FirstWriteLookups("systemuser", source)["parentsystemuserid"].Should().Be(mapped);
    }

    [Theory]
    [InlineData(false, ImportMode.Create)]
    [InlineData(true, ImportMode.Create)]
    [InlineData(false, ImportMode.Upsert)]
    [InlineData(true, ImportMode.Upsert)]
    public async Task Import_RequiredSameTableChain_ConfirmsParentBeforeChild(bool childFirst, ImportMode mode)
    {
        var table = CyclePlanTests.Table("contact", ("parentcustomerid", "customer", "account|contact"));
        RequireInTarget("contact", "parentcustomerid");
        var schema = CyclePlanTests.Schema(table);
        var account = Guid.NewGuid();
        var parent = Record("contact", Guid.NewGuid(), "Parent", ("parentcustomerid", "account", account));
        var child = Record("contact", Guid.NewGuid(), "Child", ("parentcustomerid", "contact", parent.Id));
        var rows = childFirst ? new List<Entity> { child, parent } : new List<Entity> { parent, child };
        var target = new SimulatedTarget(schema, ("account", account));
        var expected = SourceLookups(rows);

        var result = await RunImportAsync(schema, target, mode, rows);

        AssertCleanImport(target, result, expected, 2);
        // The fake commits a request's targets only after checking every lookup in it.
        // Separate, non-overlapping requests distinguish confirmation from sorting a batch.
        var requests = target.Fake.Requests.Select(request => request switch
        {
            CreateMultipleRequest create => create.Targets.Entities.Single().Id,
            UpsertMultipleRequest upsert => upsert.Targets.Entities.Single().Id,
            _ => Guid.Empty
        });
        requests.Should().Equal(parent.Id, child.Id);
        target.MaxConcurrentWrites("contact").Should().Be(1);
        target.FirstWriteLookups("contact", parent.Id)["parentcustomerid"].Should().Be(account);
        target.FirstWriteLookups("contact", child.Id)["parentcustomerid"].Should().Be(parent.Id);
        result.EntityResults.Should().ContainSingle().Which.SuccessCount.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_RequiredSameTableChain_FailedParentWithholdsChild(bool timeout)
    {
        _skipUnresolved = true;
        var table = CyclePlanTests.Table("contact", ("parentcustomerid", "customer", "account|contact"));
        RequireInTarget("contact", "parentcustomerid");
        var schema = CyclePlanTests.Schema(table);
        var account = Guid.NewGuid();
        var parent = Record("contact", Guid.NewGuid(), "Parent", ("parentcustomerid", "account", account));
        var child = Record("contact", Guid.NewGuid(), "Child", ("parentcustomerid", "contact", parent.Id));
        // Create must reject the pre-existing parent. Its existence cannot authorize the child.
        var target = new SimulatedTarget(schema, ("account", account), ("contact", parent.Id));
        if (timeout) target.Fake.BeforeAnswer = (_, _) => throw new TimeoutException("Lost response");

        var result = await RunImportAsync(schema, target, ImportMode.Create, new List<Entity> { child, parent });

        result.Success.Should().BeFalse();
        result.RecordsImported.Should().Be(0);
        if (!timeout)
        {
            target.Rejections.Should().Contain(s => s.Contains("Parent already exists"));
            target.FirstWritesPerRecord("contact").Keys.Should().Equal(parent.Id);
            target.FirstWriteLookups("contact", parent.Id)["parentcustomerid"].Should().Be(account);
        }
        target.Fake.Requests.OfType<CreateMultipleRequest>().SelectMany(r => r.Targets.Entities)
            .Select(row => row.Id).Should().Equal(parent.Id);
        result.RecordsUnconfirmed.Should().Be(timeout ? 1 : 0);
        result.Errors.Should().Contain(e => e.RecordId == parent.Id && e.RecordIndex == 1 && e.IsUnconfirmed == timeout);
        result.Errors.Should().Contain(e => e.RecordId == child.Id && e.RecordIndex == 0 && e.Message.Contains("parentcustomerid"));
        result.UnresolvedLookupsSkipped.Should().Be(0);
        target.FinalLookups().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_TargetOnlyRequiredLookup_ReversesDefaultOrderOrRefusesUnsafeCallerPlan(bool suppliedPlan)
    {
        var schema = CyclePlanTests.SchemaNamed("two-table cycle");
        var defaultPlan = new ExecutionPlanBuilder().Build(new DependencyGraphBuilder().Build(schema), schema);
        defaultPlan.Tiers.SelectMany(t => t.Entities).Should().Equal("account", "contact");
        defaultPlan.DeferredFields["account"].Should().Contain("primarycontactid");
        _targetFields["account"] = new()
        {
            ["primarycontactid"] = new FieldValidity(true, true) { IsSystemRequired = true }
        };
        _targetFields["contact"] = new() { ["new_accountid"] = new FieldValidity(true, true) };
        var a = Guid.NewGuid();
        var c = Guid.NewGuid();
        var target = new SimulatedTarget(schema);
        var accounts = new List<Entity> { Record("account", a, "A", ("primarycontactid", "contact", c)) };
        var contacts = new List<Entity> { Record("contact", c, "C", ("new_accountid", "account", a)) };
        var expected = SourceLookups(accounts.Concat(contacts));

        ImportResult result;
        try
        {
            result = await RunImportAsync(schema, target, ImportMode.Create, suppliedPlan ? defaultPlan : null,
                Array.Empty<IRecordFilter>(), accounts, contacts);
        }
        catch (ImportRefusedException refusal) when (suppliedPlan)
        {
            refusal.Reason.Should().Be("RequiredLookupOrder");
            refusal.Message.Should().Contain("account.primarycontactid").And.Contain("contact records");
            target.Fake.Requests.Should().BeEmpty();
            return;
        }

        AssertCleanImport(target, result, expected, 2);
        target.Fake.Requests.OfType<CreateMultipleRequest>().Select(r => r.Targets.Entities.Single().Id)
            .Should().Equal(c, a);
        target.FirstWriteLookups("contact", c).Should().NotContainKey("new_accountid");
        target.FirstWriteLookups("account", a)["primarycontactid"].Should().Be(c);
    }

    [Fact]
    public async Task Import_RequiredSelfLink_RefusesBeforeAnyWriteEvenWithSkip()
    {
        _skipUnresolved = true;
        var table = CyclePlanTests.Table("account", ("parentaccountid", "lookup", "account"));
        RequireInTarget("account", "parentaccountid");
        var schema = CyclePlanTests.Schema(table);
        var target = new SimulatedTarget(schema);
        var id = Guid.NewGuid();
        var rows = new List<Entity> { Record("account", id, "Self", ("parentaccountid", "account", id)) };

        var refusal = await Assert.ThrowsAsync<ImportRefusedException>(() =>
            RunImportAsync(schema, target, ImportMode.Create, rows));

        refusal.Reason.Should().Be("RequiredLookupCycle");
        refusal.Message.Should().Contain("requires").And.Contain("cycle");
        refusal.Message.Should().Contain("account.parentaccountid").And.NotContain(id.ToString());
        target.Fake.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Import_RequiredPolymorphicLookup_NamingARecordOutsideTheData_BreaksTheSchemaCycle()
    {
        // The schema allows contact -> account -> contact. This contact names a lead that is not in the data,
        // so both required lookups can be in a first write.
        var schema = CyclePlanTests.Schema(
            CyclePlanTests.Table("account", ("primarycontactid", "lookup", "contact")),
            CyclePlanTests.Table("contact", ("new_parentid", "lookup", "account|contact|lead")));
        RequireInTarget("account", "primarycontactid");
        RequireInTarget("contact", "new_parentid");
        var a = Guid.NewGuid();
        var c = Guid.NewGuid();
        var lead = Guid.NewGuid();
        var target = new SimulatedTarget(schema, ("lead", lead));
        var accounts = new List<Entity> { Record("account", a, "A", ("primarycontactid", "contact", c)) };
        var contacts = new List<Entity> { Record("contact", c, "C", ("new_parentid", "lead", lead)) };

        var result = await RunImportAsync(schema, target, ImportMode.Create, accounts, contacts);

        AssertCleanImport(target, result, SourceLookups(accounts.Concat(contacts)), 2);
        target.DeferredUpdates().Should().BeEmpty();
    }

    [Theory]
    [InlineData("skipped")]
    [InlineData("filtered")]
    [InlineData("failed")]
    [InlineData("confirmed")]
    public async Task Import_RequiredEarlierParent_IsUnresolvedOnlyWhenItsWriteFailed(string kind)
    {
        RequireInTarget("contact", "new_accountid");
        var a = Guid.NewGuid();
        var c = Guid.NewGuid();
        var parent = CyclePlanTests.Table("account");
        if (kind == "skipped")
            parent.ImportMode = ImportMode.Skip;
        var schema = CyclePlanTests.Schema(parent, CyclePlanTests.Table("contact", ("new_accountid", "lookup", "account")));
        var target = kind == "confirmed" ? new SimulatedTarget(schema) : new SimulatedTarget(schema, ("account", a));
        var accounts = new List<Entity> { Record("account", a, "A") };
        var contacts = new List<Entity> { Record("contact", c, "C", ("new_accountid", "account", a)) };
        var filters = kind == "filtered" ? new IRecordFilter[] { new DropRecordFilter("account", a) } : Array.Empty<IRecordFilter>();

        var result = await RunImportAsync(schema, target, ImportMode.Create, null, filters, accounts, contacts);

        if (kind != "failed")
        {
            target.FirstWriteLookups("contact", c)["new_accountid"].Should().Be(a);
            AssertCleanImport(target, result, SourceLookups(contacts), kind == "confirmed" ? 2 : 1);
            return;
        }

        target.Rejections.Should().ContainSingle(r => r.Contains("already exists"));
        target.FirstWritesPerRecord("contact").Should().BeEmpty();
        target.FinalLookups().Should().BeEmpty();
        result.Success.Should().BeFalse();
        result.Errors.Should().Contain(e => e.RecordId == c && e.Message.Contains("new_accountid"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_RecordOutsideTheDataMissingInTheTarget_IsSentAndDataverseRejectsIt(bool skipUnresolved)
    {
        _skipUnresolved = skipUnresolved;
        var schema = CyclePlanTests.Schema(CyclePlanTests.Table("account", ("parentaccountid", "lookup", "account")));
        var target = new SimulatedTarget(schema);
        var row = Record("account", Guid.NewGuid(), "Child", ("parentaccountid", "account", Guid.NewGuid()));

        var result = await RunImportAsync(schema, target, ImportMode.Create, new List<Entity> { row });

        target.Rejections.Should().ContainSingle(r => r.Contains("parentaccountid"));
        result.Success.Should().BeFalse();
        result.UnresolvedLookupsSkipped.Should().Be(0, "the option covers lookups this import could not resolve");
        result.Errors.Should().ContainSingle(e => e.RecordId == row.Id);
    }

    // Rows are listed children first: S names R, R names Q, Q names P. P is written, Q is not.
    private static (List<Entity> Rows, Entity P, Entity Q) RequiredChain()
    {
        var p = Record("contact", Guid.NewGuid(), "P");
        var q = Record("contact", Guid.NewGuid(), "Q", ("parentcustomerid", "contact", p.Id));
        var r = Record("contact", Guid.NewGuid(), "R", ("parentcustomerid", "contact", q.Id));
        var s = Record("contact", Guid.NewGuid(), "S", ("parentcustomerid", "contact", r.Id));
        return (new List<Entity> { s, r, q, p }, p, q);
    }

    [Fact]
    public async Task Import_RequiredChain_StrictFailure_StopsTheTableAndCountsEveryRow()
    {
        _continueOnError = false;
        RequireInTarget("contact", "parentcustomerid");
        var schema = CyclePlanTests.Schema(CyclePlanTests.Table("contact", ("parentcustomerid", "customer", "account|contact")));
        var (rows, p, q) = RequiredChain();
        var target = new SimulatedTarget(schema, ("contact", q.Id));

        var result = await RunImportAsync(schema, target, ImportMode.Create, rows);

        target.Fake.Requests.OfType<CreateMultipleRequest>().SelectMany(r => r.Targets.Entities).Select(e => e.Id)
            .Should().Equal(p.Id, q.Id);
        var table = result.EntityResults.Should().ContainSingle().Which;
        (table.SuccessCount, table.FailureCount, table.NotAttemptedCount, table.UnconfirmedCount).Should().Be((1, 1, 2, 0));
        table.OutcomeUncertain.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.RecordId == q.Id).Which.RecordIndex.Should().Be(2);
        result.RecordsNotAttempted.Should().Be(2);
        result.Success.Should().BeFalse();
    }

    [Fact]
    public async Task Import_RequiredChain_CancelledInFlight_CountsEveryRow()
    {
        _useBulkApis = false;
        RequireInTarget("contact", "parentcustomerid");
        var schema = CyclePlanTests.Schema(CyclePlanTests.Table("contact", ("parentcustomerid", "customer", "account|contact")));
        var (rows, p, q) = RequiredChain();
        var target = new SimulatedTarget(schema);
        using var cancellation = new CancellationTokenSource();
        target.Fake.OtherRequests = request => new CreateResponse { Results = { ["id"] = ((CreateRequest)request).Target.Id } };
        target.Fake.BeforeAnswer = (request, _) =>
        {
            if (request is CreateRequest create && create.Target.Id == q.Id)
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            }
            return Task.CompletedTask;
        };
        ImportResult? partial = null;
        _progress.As<IProgress<ImportResult>>().Setup(o => o.Report(It.IsAny<ImportResult>())).Callback<ImportResult>(r => partial = r);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunImportAsync(
            schema, target, ImportMode.Create, null, Array.Empty<IRecordFilter>(), cancellation.Token, rows));

        target.Fake.Requests.OfType<CreateRequest>().Select(r => r.Target.Id).Should().Equal(p.Id, q.Id);
        var table = partial!.EntityResults.Should().ContainSingle().Which;
        (table.SuccessCount, table.FailureCount, table.NotAttemptedCount, table.UnconfirmedCount).Should().Be((1, 0, 2, 1));
        partial.Errors.Single(e => e.IsUnconfirmed).RecordIndex.Should().Be(2);
    }

    [Fact]
    public async Task Import_RequiredFilteredParentInSameTable_IsSentInTheFirstWrite()
    {
        RequireInTarget("contact", "parentcustomerid");
        var parent = Guid.NewGuid();
        var child = Guid.NewGuid();
        var schema = CyclePlanTests.Schema(CyclePlanTests.Table("contact", ("parentcustomerid", "customer", "account|contact")));
        var target = new SimulatedTarget(schema, ("contact", parent));
        var contacts = new List<Entity>
        {
            Record("contact", child, "Child", ("parentcustomerid", "contact", parent)),
            Record("contact", parent, "Parent")
        };

        var result = await RunImportAsync(schema, target, ImportMode.Create, null,
            new IRecordFilter[] { new DropRecordFilter("contact", parent) }, contacts);

        target.FirstWriteLookups("contact", child)["parentcustomerid"].Should().Be(parent);
        AssertCleanImport(target, result, SourceLookups(contacts), 1);
    }
}
