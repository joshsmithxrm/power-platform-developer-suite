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
    private bool _writable = true;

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
    public async Task Import_VerifiedExternalTarget_IsMappedInTheFirstWrite(ImportMode mode)
    {
        // A polymorphic column can be deferred for records in the file. A verified external
        // reference must use its mapped target in the first write, even if the source ID differs.
        var verified = Guid.NewGuid();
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
        var target = new SimulatedTarget(schema, ("account", verified));
        var expectedLookups = SourceLookups(contacts);
        expectedLookups[$"contact:{c1}.parentcustomerid"] = verified;

        var result = await RunImportAsync(schema, target, mode, null,
            new IRecordFilter[] { new ExternalProof("account", ax, verified) }, contacts);

        target.FirstWriteLookups("contact", c1)["parentcustomerid"].Should().Be(verified);

        _output.WriteLine(target.Report(result));
        target.FirstWriteLookups("contact", c1).Should().ContainKey("parentcustomerid", target.Report(result));
        target.FirstWriteLookups("contact", c2).Should().NotContainKey("parentcustomerid", target.Report(result));
        AssertCleanImport(target, result, expectedLookups, recordCount: 2);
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

        var result = await RunImportAsync(schema, target, mode, null,
            new IRecordFilter[] { new ExternalProof("account", ax, ax) }, accounts, contacts);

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
    public async Task Import_SkippedTable_ExistingIdIsNotPermissionToLink(ImportMode mode)
    {
        _skipUnresolved = true;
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
        var expectedLookups = SourceLookups(contacts);

        var result = await RunImportAsync(schema, target, mode, accounts, contacts);

        _output.WriteLine(target.Report(result));
        target.FirstWritesPerRecord("account").Should().BeEmpty("account is skipped");
        target.FirstWriteLookups("contact", c1).Should().NotContainKey("parentcustomerid");
        target.FirstWriteLookups("contact", c2).Should().NotContainKey("parentcustomerid");
        expectedLookups.Remove($"contact:{c1}.parentcustomerid");
        target.FinalLookups().Should().BeEquivalentTo(expectedLookups);
        target.Rejections.Should().BeEmpty();
        result.Success.Should().BeTrue(target.Report(result));
        result.RecordsImported.Should().Be(2);
        result.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.UnresolvedLookupSkipped);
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

        var result = await RunImportAsync(schema, target, ImportMode.Create, plan,
            new IRecordFilter[] { new ExternalProof("account", ax, ax) }, accounts);

        _output.WriteLine(target.Report(result));
        target.FirstWriteLookups("account", a2).Should().NotContainKey("parentaccountid", target.Report(result));
        target.FirstWriteLookups("account", a3).Should().ContainKey("parentaccountid", target.Report(result));
        AssertCleanImport(target, result, expectedLookups, recordCount: 3);
    }

    [Fact]
    public async Task Import_LookupToARecordDroppedByARecordFilter_IsHeldBack()
    {
        // A record filter decides when its own table is processed, which for a held-back value is later (or the
        // same table's pass), so the import does not know before the first write that the record will not be
        // written. The value is held back; the deferred phase then finds the record unwritten (rule 3).
        var c1 = Guid.NewGuid();
        var c2 = Guid.NewGuid();
        var contacts = new List<Entity>
        {
            Record("contact", c2, "C2", ("parentcustomerid", "contact", c1)),
            Record("contact", c1, "C1")
        };
        var schema = CyclePlanTests.Schema(
            CyclePlanTests.Table("contact", ("parentcustomerid", "customer", "account|contact")));
        var target = new SimulatedTarget(schema);

        var result = await RunImportAsync(
            schema, target, ImportMode.Create, plan: null, new IRecordFilter[] { new DropRecordFilter("contact", c1) }, contacts);

        _output.WriteLine(target.Report(result));
        target.FirstWritesPerRecord("contact").Keys.Should().Equal(c2);
        target.FirstWriteLookups("contact", c2).Should().NotContainKey("parentcustomerid", target.Report(result));
        target.Rejections.Should().BeEmpty();
        target.FinalLookups().Should().BeEmpty();
        result.Success.Should().BeFalse();
        result.UnresolvedLookupFailures.Should().Be(1);
        result.Errors.Should().ContainSingle(e => e.RecordId == c2 && e.Message.Contains("parentcustomerid"));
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
        IRecordFilter[] filters, params List<Entity>[] records)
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
            .Returns(_writable);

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
            migrationOptions: null,
            pluginStepManager: new Mock<IPluginStepManager>().Object,
            logger: null);

        var options = new ImportOptions
        {
            Mode = mode,
            RespectDisablePluginsSetting = false,
            ContinueOnError = true,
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
                ? await importer.ImportAsync("archive.zip", options)
                : await importer.ImportAsync(data, plan, options);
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

    // Simulates independently authorized and verified evidence for this import only.
    private sealed class ExternalProof(string table, Guid source, Guid target) : IRecordFilter
    {
        public bool CanHandle(string entityLogicalName) => true;

        public bool ShouldSkip(Entity record, ImportContext context)
        {
            context.AuthorizeExternalReference(table, source, target);
            context.VerifyExternalReference(table, source, target);
            return false;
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

        public void SeedLookup(string table, Guid id, string field, Guid value) =>
            _records[(table, id)][field] = value;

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
        schema.Entities[0].Fields.Single().IsRequired = contactRequired;
        schema.Entities[1].Fields.Single().IsRequired = !contactRequired;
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
        foreach (var field in schema.Entities.SelectMany(e => e.Fields))
            field.IsRequired = true;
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
        refusal.Message.Should().ContainEquivalentOf("required").And.ContainEquivalentOf("cycle");
        refusal.Message.Should().Contain("account.primarycontactid").And.Contain("contact.new_accountid")
            .And.NotContain("earlier").And.NotContain(a.ToString()).And.NotContain(c.ToString());
        target.Fake.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Import_TargetRequiresLegacyLookup_NoSilentOmission(bool self, bool writable)
    {
        _skipUnresolved = true;
        _writable = writable;
        _targetFields["account"] = new()
        {
            ["parentaccountid"] = new FieldValidity(writable, writable) { IsRequired = true }
        };
        var table = CyclePlanTests.Table("account", ("parentaccountid", "lookup", "account"));
        var schema = CyclePlanTests.Schema(table);
        var target = new SimulatedTarget(schema);
        var id = Guid.NewGuid();
        var rows = new List<Entity> { Record("account", id, "Child", ("parentaccountid", "account", self ? id : Guid.NewGuid())) };
        if (self)
        {
            var refusal = await Assert.ThrowsAsync<ImportRefusedException>(() =>
                RunImportAsync(schema, target, ImportMode.Create, rows));
            refusal.Reason.Should().Be("RequiredLookupCycle");
        }
        else
        {
            var result = await RunImportAsync(schema, target, ImportMode.Create, rows);
            result.Errors.Should().Contain(e => e.RecordId == id && e.Message.Contains("parentaccountid"));
            result.Success.Should().BeFalse();
        }
        target.Fake.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, ImportMode.Create)]
    [InlineData(true, ImportMode.Create)]
    [InlineData(false, ImportMode.Upsert)]
    [InlineData(true, ImportMode.Upsert)]
    public async Task Import_RequiredSameTableChain_ConfirmsParentBeforeChild(bool childFirst, ImportMode mode)
    {
        var table = CyclePlanTests.Table("contact", ("parentcustomerid", "customer", "account|contact"));
        table.Fields.Single().IsRequired = true;
        var schema = CyclePlanTests.Schema(table);
        var sourceAccount = Guid.NewGuid();
        var targetAccount = Guid.NewGuid();
        var parent = Record("contact", Guid.NewGuid(), "Parent", ("parentcustomerid", "account", sourceAccount));
        var child = Record("contact", Guid.NewGuid(), "Child", ("parentcustomerid", "contact", parent.Id));
        var rows = childFirst ? new List<Entity> { child, parent } : new List<Entity> { parent, child };
        var target = new SimulatedTarget(schema, ("account", targetAccount));
        var expected = SourceLookups(rows);
        expected[$"contact:{parent.Id}.parentcustomerid"] = targetAccount;

        var result = await RunImportAsync(schema, target, mode, null,
            new IRecordFilter[] { new ExternalProof("account", sourceAccount, targetAccount) }, rows);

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
        target.FirstWriteLookups("contact", parent.Id)["parentcustomerid"].Should().Be(targetAccount);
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
        table.Fields.Single().IsRequired = true;
        var schema = CyclePlanTests.Schema(table);
        var sourceAccount = Guid.NewGuid();
        var targetAccount = Guid.NewGuid();
        var parent = Record("contact", Guid.NewGuid(), "Parent", ("parentcustomerid", "account", sourceAccount));
        var child = Record("contact", Guid.NewGuid(), "Child", ("parentcustomerid", "contact", parent.Id));
        // Create must reject the pre-existing parent. Its existence cannot authorize the child.
        var target = new SimulatedTarget(schema, ("account", targetAccount), ("contact", parent.Id));
        if (timeout) target.Fake.BeforeAnswer = (_, _) => throw new TimeoutException("Lost response");

        var result = await RunImportAsync(schema, target, ImportMode.Create, null,
            new IRecordFilter[] { new ExternalProof("account", sourceAccount, targetAccount) },
            new List<Entity> { child, parent });

        result.Success.Should().BeFalse();
        result.RecordsImported.Should().Be(0);
        if (!timeout)
        {
            target.Rejections.Should().Contain(s => s.Contains("Parent already exists"));
            target.FirstWritesPerRecord("contact").Keys.Should().Equal(parent.Id);
            target.FirstWriteLookups("contact", parent.Id)["parentcustomerid"].Should().Be(targetAccount);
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
            ["primarycontactid"] = new FieldValidity(true, true) { IsRequired = true }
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
        table.Fields.Single().IsRequired = true;
        var schema = CyclePlanTests.Schema(table);
        var target = new SimulatedTarget(schema);
        var id = Guid.NewGuid();
        var rows = new List<Entity> { Record("account", id, "Self", ("parentaccountid", "account", id)) };

        var refusal = await Assert.ThrowsAsync<ImportRefusedException>(() =>
            RunImportAsync(schema, target, ImportMode.Create, rows));

        refusal.Reason.Should().Be("RequiredLookupCycle");
        refusal.Message.Should().ContainEquivalentOf("required").And.ContainEquivalentOf("cycle");
        refusal.Message.Should().Contain("account.parentaccountid").And.NotContain(id.ToString());
        target.Fake.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Import_RequiredPolymorphicLookup_UsesVerifiedExternalTargetToBreakSchemaCycle()
    {
        // The schema allows contact -> account -> contact. This contact actually refers
        // to an independently verified external lead, so both required writes are possible.
        var account = CyclePlanTests.Table("account", ("primarycontactid", "lookup", "contact"));
        var contact = CyclePlanTests.Table("contact", ("new_parentid", "lookup", "account|contact|lead"));
        account.Fields.Single().IsRequired = true;
        contact.Fields.Single().IsRequired = true;
        var schema = CyclePlanTests.Schema(account, contact);
        var a = Guid.NewGuid();
        var c = Guid.NewGuid();
        var sourceLead = Guid.NewGuid();
        var targetLead = Guid.NewGuid();
        var target = new SimulatedTarget(schema, ("lead", targetLead));
        var accounts = new List<Entity> { Record("account", a, "A", ("primarycontactid", "contact", c)) };
        var contacts = new List<Entity> { Record("contact", c, "C", ("new_parentid", "lead", sourceLead)) };
        var expected = SourceLookups(accounts.Concat(contacts));
        expected[$"contact:{c}.new_parentid"] = targetLead;

        var result = await RunImportAsync(schema, target, ImportMode.Create, null,
            new IRecordFilter[] { new ExternalProof("lead", sourceLead, targetLead) }, accounts, contacts);

        AssertCleanImport(target, result, expected, 2);
        target.FirstWriteLookups("contact", c)["new_parentid"].Should().Be(targetLead);
        target.FirstWriteLookups("account", a)["primarycontactid"].Should().Be(c);
    }

    [Theory]
    [InlineData("skipped")]
    [InlineData("filtered")]
    [InlineData("failed")]
    [InlineData("confirmed")]
    public async Task Import_RequiredEarlierParent_MustHaveConfirmedWrite(string kind)
    {
        var a = Guid.NewGuid();
        var c = Guid.NewGuid();
        var parent = CyclePlanTests.Table("account");
        if (kind == "skipped")
            parent.ImportMode = ImportMode.Skip;
        var child = CyclePlanTests.Table("contact", ("new_accountid", "lookup", "account"));
        child.Fields.Single().IsRequired = true;
        var schema = CyclePlanTests.Schema(parent, child);
        // A pre-existing row with the same GUID must not substitute for a failed or skipped parent.
        var target = kind == "confirmed" ? new SimulatedTarget(schema) : new SimulatedTarget(schema, ("account", a));
        var accounts = new List<Entity> { Record("account", a, "A") };
        var contacts = new List<Entity> { Record("contact", c, "C", ("new_accountid", "account", a)) };
        var filters = kind == "filtered" ? new IRecordFilter[] { new DropRecordFilter("account", a) } : Array.Empty<IRecordFilter>();

        var result = await RunImportAsync(schema, target, ImportMode.Create, null, filters, accounts, contacts);

        if (kind == "confirmed")
        {
            target.FirstWriteLookups("contact", c)["new_accountid"].Should().Be(a);
            AssertCleanImport(target, result, SourceLookups(contacts), 2);
        }
        else
        {
            target.FirstWritesPerRecord("contact").Should().BeEmpty();
            target.FinalLookups().Should().BeEmpty();
            result.Success.Should().BeFalse();
            result.Errors.Should().Contain(e => e.RecordId == c && e.Message.Contains("new_accountid"));
            if (kind == "failed")
                target.Rejections.Should().Contain(s => s.Contains("already exists"));
            else
                target.FirstWritesPerRecord("account").Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Import_UnverifiedExternal_OnlyOptionalExplicitSkipMayOmit(bool required, bool skip)
    {
        _skipUnresolved = skip;
        var id = Guid.NewGuid();
        var missing = Guid.NewGuid();
        var table = CyclePlanTests.Table("account", ("parentaccountid", "lookup", "account"));
        table.Fields.Single().IsRequired = required;
        var schema = CyclePlanTests.Schema(table);
        var target = new SimulatedTarget(schema);
        var row = Record("account", id, "Child", ("parentaccountid", "account", missing));
        var first = Guid.NewGuid();
        var third = Guid.NewGuid();
        var records = required
            ? new List<Entity> { row }
            : new List<Entity> { Record("account", first, "Probe"), row, Record("account", third, "Sibling") };

        var result = await RunImportAsync(schema, target, ImportMode.Create, records);

        bool omitted = !required && skip;
        result.Success.Should().Be(omitted, target.Report(result));
        target.Rejections.Should().BeEmpty();
        var submissions = target.FirstWritesPerRecord("account");
        submissions.ContainsKey(id).Should().Be(omitted);
        target.FirstWriteLookups("account", id).Should().NotContainKey("parentaccountid");
        result.Warnings.Count(w => w.Code == ImportWarningCodes.UnresolvedLookupSkipped).Should().Be(omitted ? 1 : 0);
        if (!omitted)
            result.Errors.Should().Contain(e => e.RecordId == id && e.Message.Contains("parentaccountid"));
        if (!required)
        {
            submissions[first].Should().Be(1);
            submissions[third].Should().Be(1);
        }
        result.RecordsImported.Should().Be(required ? 0 : (skip ? 3 : 2));
    }

    [Fact]
    public async Task Import_SkippingUnverifiedLookupOnUpsert_PreservesExistingValue()
    {
        _skipUnresolved = true;
        var child = Guid.NewGuid();
        var original = Guid.NewGuid();
        var proposed = Guid.NewGuid();
        var schema = CyclePlanTests.Schema(CyclePlanTests.Table("account", ("parentaccountid", "lookup", "account")));
        var target = new SimulatedTarget(schema, ("account", child), ("account", original), ("account", proposed));
        target.SeedLookup("account", child, "parentaccountid", original);
        var rows = new List<Entity> { Record("account", child, "Child", ("parentaccountid", "account", proposed)) };

        var result = await RunImportAsync(schema, target, ImportMode.Upsert, rows);

        result.Success.Should().BeTrue(target.Report(result));
        result.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.UnresolvedLookupSkipped);
        target.FirstWritesPerRecord("account")[child].Should().Be(1);
        target.FirstWriteLookups("account", child).Should().NotContainKey("parentaccountid");
        target.FinalLookups()[$"account:{child}.parentaccountid"].Should().Be(original);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_RequiredFilteredParentInSameTable_WithholdsChild(bool skip)
    {
        _skipUnresolved = skip;
        var parent = Guid.NewGuid();
        var child = Guid.NewGuid();
        var table = CyclePlanTests.Table("contact", ("parentcustomerid", "customer", "account|contact"));
        table.Fields.Single().IsRequired = true;
        var schema = CyclePlanTests.Schema(table);
        var target = new SimulatedTarget(schema);
        var contacts = new List<Entity>
        {
            Record("contact", child, "Child", ("parentcustomerid", "contact", parent)),
            Record("contact", parent, "Parent")
        };

        var result = await RunImportAsync(schema, target, ImportMode.Create, null,
            new IRecordFilter[] { new DropRecordFilter("contact", parent) }, contacts);

        target.FirstWritesPerRecord("contact").Should().BeEmpty();
        target.FinalLookups().Should().BeEmpty();
        result.Success.Should().BeFalse();
        result.Errors.Should().Contain(e => e.RecordId == child && e.Message.Contains("parentcustomerid"));
        result.UnresolvedLookupsSkipped.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequiredField_RoundTrip_PreservesTargetAndRequirement(bool archive)
    {
        var schema = CyclePlanTests.SchemaNamed("two-table cycle");
        schema.Entities[0].Fields.Single().IsRequired = true;
        using var stream = new MemoryStream();
        if (archive)
            await new CmtDataWriter().WriteAsync(new MigrationData
            {
                Schema = schema,
                EntityData = new Dictionary<string, IReadOnlyList<Entity>>()
            }, stream);
        else
            await new CmtSchemaWriter().WriteAsync(schema, stream);
        stream.Position = 0;
        using var zip = archive ? new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Read) : null;
        using var xml = archive ? zip!.GetEntry("data_schema.xml")!.Open() : stream;

        var restored = await new CmtSchemaReader().ReadAsync(xml);

        var field = restored.Entities.Single(e => e.LogicalName == "account").Fields.Single();
        field.LogicalName.Should().Be("primarycontactid");
        field.LookupEntity.Should().Be("contact");
        field.IsRequired.Should().BeTrue();
    }
}
