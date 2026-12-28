using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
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
/// Dataverse fills a choice or yes/no column that has a default in a new record that comes without a value. A record whose
/// empty columns the file marks is created with explicit empty values, and never cleared if it exists. For the others the
/// import warns and sends the record as it is.
/// </summary>
[Trait("Category", "Unit")]
public class CreateDefaultWarningTests
{
    private const string Table = "account";

    private readonly Mock<IDataverseConnectionPool> _pool = new();
    private readonly Mock<IPooledClient> _client = new();
    private readonly Mock<IBulkOperationExecutor> _bulk = new();
    private readonly ConcurrentQueue<Entity> _sent = new();
    private readonly ConcurrentQueue<string> _messages = new();
    private readonly HashSet<Guid> _existing = [];
    private readonly HashSet<Guid> _refused = [];
    private readonly Dictionary<Entity, IReadOnlyList<string>> _marked = [];
    private readonly ConcurrentQueue<QueryExpression> _queries = new();
    private readonly ConcurrentDictionary<Guid, string> _sentAs = new();
    private bool _splitKnown = true;
    private bool _queryFails;

    public CreateDefaultWarningTests()
    {
        _pool.Setup(p => p.Statistics).Returns(new PoolStatistics());
        _pool.AnswerTableTypes();
        _pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_client.Object);
        _client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveEntityRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest r, CancellationToken _) => Metadata(((RetrieveEntityRequest)r).LogicalName));

        _pool.Setup(p => p.ExecuteAsync(It.IsAny<RetrieveMultipleRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest r, CancellationToken _) =>
            {
                var query = (QueryExpression)((RetrieveMultipleRequest)r).Query;
                _queries.Enqueue(query);
                if (_queryFails) throw new InvalidOperationException("No answer");
                var rows = query.Criteria.Conditions.Single().Values.Cast<Guid>().Where(_existing.Contains).Select(id => new Entity(Table, id));
                return new RetrieveMultipleResponse { Results = { ["EntityCollection"] = new EntityCollection(rows.ToList()) } };
            });

        _bulk.Setup(x => x.UpsertMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> r, BulkOperationOptions _, DataverseClientOptions _, IProgress<ProgressSnapshot> _, CancellationToken _) => Write(r, "Upsert"));
        _bulk.Setup(x => x.CreateMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> r, BulkOperationOptions _, DataverseClientOptions _, IProgress<ProgressSnapshot> _, CancellationToken _) => Write(r, "Create"));
        _bulk.Setup(x => x.UpdateMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> r, BulkOperationOptions _, DataverseClientOptions _, IProgress<ProgressSnapshot> _, CancellationToken _) => Write(r, "Update"));
    }

    [Theory]
    [InlineData(ImportMode.Upsert, true)]
    [InlineData(ImportMode.Upsert, false)] // Dataverse did not say how many it created
    [InlineData(ImportMode.Create, true)]
    public async Task EmptyColumnsWithADefault_AreCountedAndNamedInOneWarning(ImportMode mode, bool splitKnown)
    {
        _splitKnown = splitKnown;
        var rows = new[]
        {
            Row(("choice", new OptionSetValue(4711)), ("flag", true)),
            Row(("choice", new OptionSetValue(4711))),
            Row(("plainchoice", new OptionSetValue(4711))),
            Row()
        };

        var result = await ImportAsync(mode, null, rows);

        result.Success.Should().BeTrue();
        var warning = result.Warnings.Should().ContainSingle().Subject;
        warning.Code.Should().Be("DEFAULT_ON_CREATE");
        warning.Entity.Should().Be(Table);
        warning.Message.Should().Be("3 of 4 written record(s) have no value for one or more of choice, flag. " +
            "A record that is created gets the columns' defaults there.");
        _messages.Should().ContainSingle(m => m == $"Warning: {Table}: {warning.Message}");
        _sent.Single(e => e.Id == rows[3].Id).Attributes.Keys.Should().Equal("accountid", "name"); // sent as before
        _client.Verify(c => c.ExecuteAsync(It.IsAny<RetrieveEntityRequest>(), It.IsAny<CancellationToken>()), Times.Once,
            "the defaults come with the columns that the import reads anyway");
    }

    [Fact]
    public async Task OnlyTheColumnThatIsEmpty_IsNamed()
    {
        var result = await ImportAsync(ImportMode.Upsert, null, Row(("choice", new OptionSetValue(1))));

        result.Warnings.Should().ContainSingle().Which.Message.Should()
            .Be("1 of 1 written record(s) have no value for flag. A record that is created gets the column's default there.");
    }

    [Fact]
    public async Task RefusedRecord_IsNotCounted()
    {
        var refused = Row();
        _refused.Add(refused.Id);

        var result = await ImportAsync(ImportMode.Upsert, null, Row(), refused, Full());

        result.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.DefaultOnCreate)
            .Which.Message.Should().StartWith("1 of 2 written record(s)");
    }

    [Fact]
    public async Task TableWithItsOwnMode_FollowsThatMode()
    {
        var result = await ImportAsync(ImportMode.Update, ImportMode.Create, Row());

        result.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.DefaultOnCreate);
    }

    [Theory]
    [InlineData(ImportMode.Update, null)]
    [InlineData(ImportMode.Upsert, ImportMode.Update)]
    [InlineData(ImportMode.Upsert, ImportMode.Skip)]
    public async Task ModeThatCreatesNothing_GivesNoWarning(ImportMode mode, ImportMode? tableMode)
    {
        var result = await ImportAsync(mode, tableMode, Row());

        _sent.Should().HaveCount(tableMode == ImportMode.Skip ? 0 : 1);
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task EveryRecordHasTheValues_GivesNoWarning()
    {
        // Choices without a default, a yes/no column that a new record cannot take, and the state are empty in each record.
        var result = await ImportAsync(ImportMode.Upsert, null, Full(), Full());

        _sent.Should().HaveCount(2);
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task ColumnThatThePackageDoesNotList_GivesNoWarning()
    {
        var result = await ImportAsync(ImportMode.Upsert, null, ["name", "choice"], Row(("choice", new OptionSetValue(1))));

        _sent.Should().ContainSingle();
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task UpsertThatOnlyUpdated_GivesNoWarning_UntilOneRecordIsNew()
    {
        var existing = Row();
        _existing.Add(existing.Id);

        (await ImportAsync(ImportMode.Upsert, null, existing)).Warnings.Should().BeEmpty();
        (await ImportAsync(ImportMode.Upsert, null, existing, Row())).Warnings.Should().ContainSingle()
            .Which.Message.Should().StartWith("2 of 2 written record(s)");
    }

    [Fact]
    public async Task RecordThatAFilterSkips_IsNotCounted()
    {
        var skipped = Row();
        var filter = new Mock<IRecordFilter>();
        filter.Setup(f => f.CanHandle(Table)).Returns(true);
        filter.Setup(f => f.ShouldSkip(It.IsAny<Entity>(), It.IsAny<ImportContext>())).Returns((Entity e, ImportContext _) => e.Id == skipped.Id);

        var result = await ImportAsync(ImportMode.Upsert, null, AllColumns, [filter.Object], skipped, Full());

        _sent.Should().ContainSingle();
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task MarkedColumns_AreSentAsEmpty_OnlyInRecordsThatAreNew()
    {
        var added = Marked(Row(), "choice", "flag");
        var existing = Marked(Row(), "choice", "flag");
        _existing.Add(existing.Id);

        var result = await ImportAsync(ImportMode.Upsert, null, added, existing);

        result.Success.Should().BeTrue();
        result.Warnings.Should().BeEmpty("nothing was filled in either record");
        result.RecordsImported.Should().Be(2);
        result.EntityResults.Should().ContainSingle().Which.Should().Match<EntityImportResult>(r => r.CreatedCount == 1 && r.UpdatedCount == 1);
        Sent(added).Should().Contain("choice", null).And.Contain("flag", null);
        Sent(existing).Keys.Should().Equal("accountid", "name");
        // An upsert would clear a record that someone added since the query. A create is refused.
        _sentAs[added.Id].Should().Be("Create");
        _sentAs[existing.Id].Should().Be("Upsert");
    }

    [Fact]
    public async Task CreateMode_SendsMarkedColumnsWithoutAsking()
    {
        var row = Marked(Row(), "choice", "flag");

        var result = await ImportAsync(ImportMode.Create, null, row);

        result.Warnings.Should().BeEmpty();
        Sent(row).Should().Contain("choice", null).And.Contain("flag", null);
        _queries.Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateMode_NeverClears()
    {
        var row = Marked(Row(), "choice", "flag");

        await ImportAsync(ImportMode.Update, null, row);

        Sent(row).Keys.Should().Equal("accountid", "name");
        _queries.Should().BeEmpty();
    }

    [Theory]
    [InlineData("plainchoice")] // no default
    [InlineData("nonechoice")]
    [InlineData("readonlyflag")] // not valid for create
    [InlineData("systemflag")] // Dataverse refuses an empty value
    [InlineData("securedflag")] // needs a permission of its own
    [InlineData("gone")] // not in the target
    public async Task MarkedColumnThatCannotOrNeedNotBeSent_IsLeftOut(string column)
    {
        var row = Marked(Full(), column);

        await ImportAsync(ImportMode.Upsert, null, row);
        await ImportAsync(ImportMode.Create, null, row);

        _sent.Should().HaveCount(2).And.OnlyContain(e => !e.Contains(column));
        _queries.Should().BeEmpty();
    }

    [Fact]
    public async Task TargetThatDoesNotAnswer_LeavesTheRecordAsBefore_WithTheWarning()
    {
        _queryFails = true;
        var row = Marked(Row(), "choice", "flag");

        var result = await ImportAsync(ImportMode.Upsert, null, row);

        result.Success.Should().BeTrue();
        Sent(row).Keys.Should().Equal("accountid", "name");
        _sentAs[row.Id].Should().Be("Upsert");
        result.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.DefaultOnCreate);
    }

    [Fact]
    public async Task RecordThatTheFileHasTwice_IsNotCreated()
    {
        var first = Marked(Row(), "choice", "flag");
        var second = Row(("choice", new OptionSetValue(1)), ("flag", true));
        second.Id = first.Id;

        await ImportAsync(ImportMode.Upsert, null, first, second, Marked(Row(), "flag"));

        _sent.Where(e => e.Id == first.Id).Should().HaveCount(2).And.OnlyContain(e => e.Attributes.Values.All(value => value != null));
        _sentAs[first.Id].Should().Be("Upsert");
    }

    [Fact]
    public async Task ManyMarkedRecords_AreAskedForInParts()
    {
        var rows = Enumerable.Range(0, 501).Select(_ => Marked(Row(), "choice", "flag")).ToArray();

        await ImportAsync(ImportMode.Upsert, null, rows);

        _queries.Select(q => q.Criteria.Conditions.Single().Values.Count).Should().BeEquivalentTo([500, 1]);
        _sentAs.Values.Should().HaveCount(501).And.OnlyContain(mode => mode == "Create");
    }

    [Fact]
    public async Task RefusedNewRecord_KeepsItsPositionInTheFile()
    {
        var refused = Marked(Row(), "flag");
        _refused.Add(refused.Id);

        var result = await ImportAsync(ImportMode.Upsert, null, Marked(Row(), "flag"), refused, Full());

        result.Errors.Should().ContainSingle().Which.Should().Match<MigrationError>(e => e.RecordIndex == 1 && e.RecordId == refused.Id);
        result.EntityResults.Should().ContainSingle().Which.Should().Match<EntityImportResult>(r => r.SuccessCount == 2 && r.FailureCount == 1);
    }

    [Fact]
    public async Task TeamThatIsNotImported_IsStillReportedOnceForTheTable()
    {
        var team = new EntityReference("team", Guid.NewGuid()) { Name = "Sales" };
        var existing = Marked(Row(("teamref", team)), "flag");
        _existing.Add(existing.Id);

        var result = await ImportAsync(ImportMode.Upsert, null, Marked(Row(("teamref", team)), "flag"), existing);

        _sentAs.Values.Should().BeEquivalentTo("Create", "Upsert");
        result.Warnings.Should().ContainSingle(w => w.Message.Contains("Sales"))
            .Which.Message.Should().StartWith("2 record(s)").And.Contain("teamref; 2 record(s)");
    }

    private Entity Marked(Entity row, params string[] empty)
    {
        _marked[row] = empty;
        return row;
    }

    private AttributeCollection Sent(Entity row) => _sent.Single(e => e.Id == row.Id).Attributes;

    private static readonly string[] AllColumns =
        ["name", "plainchoice", "nonechoice", "choice", "flag", "readonlyflag", "statecode", "statuscode", "gone"];

    private Task<ImportResult> ImportAsync(ImportMode mode, ImportMode? tableMode, params Entity[] rows) =>
        ImportAsync(mode, tableMode, AllColumns, rows);

    private Task<ImportResult> ImportAsync(ImportMode mode, ImportMode? tableMode, string[] columns, params Entity[] rows) =>
        ImportAsync(mode, tableMode, columns, [], rows);

    private Task<ImportResult> ImportAsync(
        ImportMode mode, ImportMode? tableMode, string[] columns, IRecordFilter[] filters, params Entity[] rows)
    {
        var prober = new BulkOperationProber(_bulk.Object);
        var importer = new TieredImporter(_pool.Object, _bulk.Object, Mock.Of<ICmtDataReader>(), Mock.Of<IDependencyGraphBuilder>(),
            Mock.Of<IExecutionPlanBuilder>(), new SchemaValidator(_pool.Object),
            new DeferredFieldProcessor(_pool.Object, prober), new RelationshipProcessor(_pool.Object), prober, recordFilters: filters);
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.IsAny<ProgressEventArgs>())).Callback((ProgressEventArgs e) => _messages.Enqueue(e.Message ?? ""));
        var data = new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities =
                [
                    new EntitySchema
                    {
                        LogicalName = Table, DisplayName = Table, PrimaryIdField = "accountid", ImportMode = tableMode,
                        Fields = columns.Select(c => new FieldSchema { LogicalName = c }).ToList()
                    }
                ]
            },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>> { [Table] = rows },
            EmptyColumns = _marked
        };
        return importer.ImportAsync(data, new ExecutionPlan { Tiers = [new ImportTier { TierNumber = 0, Entities = [Table] }] },
            new ImportOptions { Mode = mode, ContinueOnError = true }, progress.Object);
    }

    private BulkOperationResult Write(IEnumerable<Entity> records, string mode)
    {
        var upsert = mode == "Upsert";
        var rows = records.ToList();
        var written = rows.Where(r => !_refused.Contains(r.Id)).ToList();
        written.ForEach(_sent.Enqueue);
        written.ForEach(r => _sentAs[r.Id] = mode);
        var updated = written.Count(r => _existing.Contains(r.Id));
        return new BulkOperationResult
        {
            SuccessCount = written.Count,
            FailureCount = rows.Count - written.Count,
            CreatedCount = upsert && _splitKnown ? written.Count - updated : null,
            UpdatedCount = upsert && _splitKnown ? updated : null,
            Errors = rows.Select((row, index) => (row, index)).Where(x => _refused.Contains(x.row.Id))
                .Select(x => new BulkOperationError { Index = x.index, RecordId = x.row.Id, Message = "Refused" }).ToList()
        };
    }

    private static Entity Row(params (string Column, object Value)[] values)
    {
        var row = new Entity(Table, Guid.NewGuid()) { ["name"] = "x" };
        foreach (var (column, value) in values)
            row[column] = value;
        return row;
    }

    private static Entity Full() => Row(("choice", new OptionSetValue(1)), ("flag", false));

    private static RetrieveEntityResponse Metadata(string table)
    {
        AttributeMetadata[] columns =
        [
            Writable(new StringAttributeMetadata { LogicalName = "name" }),
            Writable(new LookupAttributeMetadata { LogicalName = "teamref", Targets = ["team"] }),
            Writable(new PicklistAttributeMetadata { LogicalName = "plainchoice" }),
            Writable(new PicklistAttributeMetadata { LogicalName = "nonechoice", DefaultFormValue = -1 }),
            Writable(new PicklistAttributeMetadata { LogicalName = "choice", DefaultFormValue = 4712 }),
            Writable(new BooleanAttributeMetadata { LogicalName = "flag", DefaultValue = false }),
            Writable(new BooleanAttributeMetadata { LogicalName = "readonlyflag", DefaultValue = true }, create: false),
            Writable(new BooleanAttributeMetadata { LogicalName = "systemflag", DefaultValue = true, RequiredLevel = new(AttributeRequiredLevel.SystemRequired) }),
            Secured(new BooleanAttributeMetadata { LogicalName = "securedflag", DefaultValue = true }),
            Writable(new StateAttributeMetadata { LogicalName = "statecode", DefaultFormValue = 0 }),
            Writable(new StatusAttributeMetadata { LogicalName = "statuscode", DefaultFormValue = 1 })
        ];
        var metadata = new EntityMetadata { LogicalName = table };
        Set(metadata, nameof(metadata.Attributes), columns);
        return new RetrieveEntityResponse { Results = new ParameterCollection { ["EntityMetadata"] = metadata } };
    }

    private static T Writable<T>(T column, bool create = true) where T : AttributeMetadata
    {
        Set(column, nameof(column.IsValidForCreate), create);
        Set(column, nameof(column.IsValidForUpdate), true);
        return column;
    }

    private static AttributeMetadata Secured(AttributeMetadata column)
    {
        column.IsSecured = true;
        return Writable(column);
    }

    private static void Set(object target, string property, object value) => target.GetType().GetProperty(property)!.SetValue(target, value);
}
