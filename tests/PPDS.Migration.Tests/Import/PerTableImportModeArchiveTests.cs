using System.IO.Compression;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Analysis;
using PPDS.Migration.Export;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Migration.Tests.Import;

/// <summary>
/// A table's import mode in the schema file reaches the import through the data archive (#1950). Runs the path that
/// <c>data copy</c>, <c>data export</c> then <c>data import</c>, and the TUI migration screen take: the real exporter
/// reads a schema file and writes the archive with the real CMT writer, then the real importer reads that archive
/// and writes through the real bulk executor to an in-process fake that records every request.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PerTableImportModeArchiveTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ppds-1950-" + Guid.NewGuid().ToString("N"));

    public PerTableImportModeArchiveTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public async Task ExportThenImport_TableMarkedSkip_SendsNoWriteForThatTable()
    {
        var schema = Schema(("skiptable", ImportMode.Skip), ("plaintable", null));
        var archive = await ExportAsync(schema, Rows("skiptable", 3).Concat(Rows("plaintable", 2)));

        var fake = new FakeBulkDataverse();
        var result = await CreateImporter(fake).ImportAsync(archive, Options(ImportMode.Upsert));

        result.Success.Should().BeTrue();
        var writes = fake.Requests.Where(IsWrite).ToList();
        writes.Should().NotBeEmpty("the table without a mode is still imported");
        writes.Should().OnlyContain(r => Targets(r).All(t => t == "plaintable"),
            "a table marked skip in the schema file must not be written");
        fake.Requests.Select(FakeBulkDataverse.Describe).Should().NotContain(d => d.Contains("skiptable"));
        var skipped = result.EntityResults.Should().ContainSingle(e => e.EntityLogicalName == "skiptable").Which;
        skipped.TableSkipped.Should().BeTrue();
        skipped.SkippedCount.Should().Be(3);
        skipped.RecordCount.Should().Be(0);
        skipped.SuccessCount.Should().Be(0);
        skipped.FailureCount.Should().Be(0);
        result.RecordsImported.Should().Be(2);
    }

    [Fact]
    public async Task ExportThenImport_TableModes_OverrideTheImportMode()
    {
        // The global mode is Upsert; the schema file asks for Create on one table and Update on another.
        var schema = Schema(("createtable", ImportMode.Create), ("updatetable", ImportMode.Update), ("plaintable", null));
        var archive = await ExportAsync(schema,
            Rows("createtable", 2).Concat(Rows("updatetable", 2)).Concat(Rows("plaintable", 2)));

        var fake = new FakeBulkDataverse();
        var result = await CreateImporter(fake).ImportAsync(archive, Options(ImportMode.Upsert));

        result.Success.Should().BeTrue();
        var writes = fake.Requests.Where(IsWrite).ToList();
        writes.Where(r => Targets(r).Contains("createtable")).Should().NotBeEmpty()
            .And.OnlyContain(r => r is CreateMultipleRequest || r is CreateRequest);
        writes.Where(r => Targets(r).Contains("updatetable")).Should().NotBeEmpty()
            .And.OnlyContain(r => r is UpdateMultipleRequest || r is UpdateRequest);
        writes.Where(r => Targets(r).Contains("plaintable")).Should().NotBeEmpty()
            .And.OnlyContain(r => r is UpsertMultipleRequest || r is UpsertRequest);
    }

    [Fact]
    public async Task Export_WritesEachTableModeIntoTheArchiveSchema_AndKeepsTheRecords()
    {
        var schema = Schema(("skiptable", ImportMode.Skip), ("createtable", ImportMode.Create), ("plaintable", null));
        var archive = await ExportAsync(schema,
            Rows("skiptable", 3).Concat(Rows("createtable", 1)).Concat(Rows("plaintable", 1)));

        using var zip = ZipFile.OpenRead(archive);
        using var stream = zip.GetEntry("data_schema.xml")!.Open();
        var entities = XDocument.Load(stream).Descendants("entity")
            .ToDictionary(e => (string)e.Attribute("name")!, e => (string?)e.Attribute("importMode"));

        entities.Should().Equal(new Dictionary<string, string?>
        {
            ["skiptable"] = "skip",
            ["createtable"] = "create",
            ["plaintable"] = null
        });

        // The export keeps the records of a table marked skip; the import leaves them out.
        var data = await new CmtDataReader(new CmtSchemaReader()).ReadAsync(archive);
        data.EntityData["skiptable"].Should().HaveCount(3);
    }

    [Theory]
    [InlineData(ImportMode.Upsert)]
    [InlineData(ImportMode.Create)]
    public async Task Import_ArchiveWithoutModes_UsesTheImportMode(ImportMode globalMode)
    {
        // An archive written before #1950 carries no importMode: every table takes the import's own mode, as before.
        var schema = Schema(("plaintable", null));
        var archive = await ExportAsync(schema, Rows("plaintable", 2));
        using (var zip = ZipFile.OpenRead(archive))
        using (var stream = zip.GetEntry("data_schema.xml")!.Open())
        {
            XDocument.Load(stream).Descendants("entity").Should().OnlyContain(e => e.Attribute("importMode") == null);
        }

        var fake = new FakeBulkDataverse();
        var result = await CreateImporter(fake).ImportAsync(archive, Options(globalMode));

        result.Success.Should().BeTrue();
        var writes = fake.Requests.Where(IsWrite).ToList();
        writes.Should().NotBeEmpty();
        if (globalMode == ImportMode.Create)
        {
            writes.Should().OnlyContain(r => r is CreateMultipleRequest || r is CreateRequest);
        }
        else
        {
            writes.Should().OnlyContain(r => r is UpsertMultipleRequest || r is UpsertRequest);
        }
    }

    private static ImportOptions Options(ImportMode mode) => new()
    {
        Mode = mode,
        RespectDisablePluginsSetting = false
    };

    private static MigrationSchema Schema(params (string Name, ImportMode? Mode)[] tables) => new()
    {
        Entities = tables.Select(t => new EntitySchema
        {
            LogicalName = t.Name,
            DisplayName = t.Name,
            PrimaryIdField = t.Name + "id",
            PrimaryNameField = "name",
            ImportMode = t.Mode,
            Fields = new List<FieldSchema>
            {
                new() { LogicalName = t.Name + "id", Type = "guid", IsPrimaryKey = true },
                new() { LogicalName = "name", Type = "string" }
            }
        }).ToList()
    };

    private static IEnumerable<Entity> Rows(string table, int count) =>
        Enumerable.Range(0, count).Select(i =>
        {
            var id = Guid.NewGuid();
            return new Entity(table, id) { [table + "id"] = id, ["name"] = $"{table}-{i}" };
        });

    /// <summary>Writes the schema file, then runs the real exporter against a source fake serving the rows.</summary>
    private async Task<string> ExportAsync(MigrationSchema schema, IEnumerable<Entity> rows)
    {
        var schemaPath = Path.Combine(_dir, "schema.xml");
        var archivePath = Path.Combine(_dir, "data.zip");
        await new CmtSchemaWriter().WriteAsync(schema, schemaPath);

        var byTable = rows.GroupBy(r => r.LogicalName).ToDictionary(g => g.Key, g => g.ToList());
        EntityCollection Answer(QueryBase query)
        {
            var fetch = XDocument.Parse(((FetchExpression)query).Query).Root!;
            var table = (string)fetch.Element("entity")!.Attribute("name")!;
            byTable.TryGetValue(table, out var tableRows);
            tableRows ??= new List<Entity>();
            if ((string?)fetch.Attribute("aggregate") == "true")
            {
                var count = new Entity(table) { ["cnt"] = new AliasedValue(table, table + "id", tableRows.Count) };
                return new EntityCollection(new List<Entity> { count });
            }

            return new EntityCollection(tableRows.ToList()) { EntityName = table, MoreRecords = false };
        }

        var client = new Mock<IPooledClient>();
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>()))
            .ReturnsAsync((QueryBase q) => Answer(q));
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase q, CancellationToken _) => Answer(q));
        client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => client.Object);

        var exporter = new ParallelExporter(pool.Object, new CmtSchemaReader(), new CmtDataWriter());
        var result = await exporter.ExportAsync(schemaPath, archivePath, new ExportOptions { DegreeOfParallelism = 1 });
        result.Success.Should().BeTrue();
        return archivePath;
    }

    private static bool IsWrite(OrganizationRequest r) =>
        r is CreateMultipleRequest or UpdateMultipleRequest or UpsertMultipleRequest or ExecuteMultipleRequest
            or CreateRequest or UpdateRequest or UpsertRequest or DeleteRequest or AssociateRequest
        || r.RequestName is "DeleteMultiple" or "SetState";

    private static IReadOnlyList<string> Targets(OrganizationRequest r) => r switch
    {
        CreateMultipleRequest c => new[] { c.Targets.EntityName },
        UpdateMultipleRequest u => new[] { u.Targets.EntityName },
        UpsertMultipleRequest u => new[] { u.Targets.EntityName },
        CreateRequest c => new[] { c.Target.LogicalName },
        UpdateRequest u => new[] { u.Target.LogicalName },
        UpsertRequest u => new[] { u.Target.LogicalName },
        ExecuteMultipleRequest m => m.Requests.SelectMany(Targets).ToList(),
        _ => new[] { FakeBulkDataverse.Describe(r) }
    };

    /// <summary>The real importer: real archive reader, plan builder, bulk executor and prober over the fake.</summary>
    [Theory]
    [InlineData("xml")]
    [InlineData("impersonate")]
    [InlineData("default")]
    [InlineData("current")]
    [InlineData("optional")]
    public async Task ArchiveUserLookup_SendsMappedReviewer(string scenario)
    {
        var schema = Schema(("account", null));
        const string field = "new_reviewerid";
        schema.Entities[0].Fields = schema.Entities[0].Fields.Append(new FieldSchema
        {
            LogicalName = field, Type = "lookup", LookupEntity = "systemuser"
        }).ToArray();
        var source = Guid.NewGuid();
        var target = Guid.NewGuid();
        var row = Rows("account", 1).Single();
        row[field] = new EntityReference("systemuser", source);
        var archive = await ExportAsync(schema, new[] { row });
        var file = Path.Combine(_dir, "user-mapping.xml");
        File.WriteAllText(file, $"<usermappings><mapping sourceId='{source}' targetId='{target}'/></usermappings>");
        var options = new ImportOptions
        {
            ContinueOnError = true,
            ImpersonateOwners = scenario == "impersonate",
            SkipUnresolvedLookups = scenario == "optional",
            CurrentUserId = target,
            UserMappings = scenario switch
            {
                "default" => new UserMappingCollection { DefaultUserId = target },
                "current" => new UserMappingCollection { UseCurrentUserAsDefault = true },
                _ => await new UserMappingReader().ReadAsync(file)
            }
        };
        var fake = new FakeBulkDataverse();
        var result = await CreateImporter(fake).ImportAsync(archive, options);
        Assert.True(result.Success);
        var submitted = Assert.Single(Assert.Single(fake.Requests.OfType<UpsertMultipleRequest>()).Targets.Entities);
        Assert.Equal(row.Id, submitted.Id);
        // An unmapped user is left out, never replaced by the importing user (#2521).
        Assert.Equal(scenario == "current" ? null : target, submitted.GetAttributeValue<EntityReference>(field)?.Id);
        Assert.Equal(scenario != "current", submitted.Contains(field));
    }

    /// <summary>A package written by hand or by another tool, with the field names as they stand in its files.</summary>
    private async Task<string> WriteArchiveAsync(string schemaXml, string dataXml)
    {
        var path = Path.Combine(_dir, "package.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in new[] { ("data_schema.xml", schemaXml), ("data.xml", dataXml) })
        {
            await using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            await writer.WriteAsync(content);
        }

        return path;
    }

    [Theory]
    [InlineData(ImportMode.Upsert, "protected, updated")]
    [InlineData(ImportMode.Create, "updated")] // creates only, but one table has its own mode
    public async Task Import_TablesMarkedDoNotUpdateExistingRecords_AreNamedInAWarningBeforeTheFirstWrite(ImportMode mode, string named)
    {
        static string Table(string name, string settings) =>
            $"<entity name='{name}' primaryidfield='{name}id' {settings}><fields><field name='name' type='string'/></fields></entity>";
        static string Data(string name) =>
            $"<entity name='{name}'><records><record id='{Guid.NewGuid()}'><field name='name' value='x'/></record></records></entity>";
        var archive = await WriteArchiveAsync(
            "<entities>" + Table("protected", "skipupdate='true'") + Table("updated", "skipupdate='true' importMode='update'") +
            Table("skipped", "skipupdate='true' importMode='skip'") + Table("plain", "skipupdate='false'") + "</entities>",
            "<entities>" + Data("protected") + Data("updated") + Data("skipped") + Data("plain") + "</entities>");

        var fake = new FakeBulkDataverse();
        var notices = new List<(string Message, int Writes)>();
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.IsAny<ProgressEventArgs>()))
            .Callback((ProgressEventArgs e) => notices.Add((e.Message ?? "", fake.Requests.Count(IsWrite))));
        var result = await CreateImporter(fake).ImportAsync(archive, Options(mode), progress.Object);

        result.Success.Should().BeTrue("the setting changes nothing but the warning");
        var warning = result.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.SkipUpdateIgnored).Which;
        warning.Message.Should().EndWith($"will be updated in: {named}.");
        notices.Should().ContainSingle(n => n.Message == $"Warning: {warning.Message}").Which.Writes.Should().Be(0);
    }

    [Fact]
    public async Task Export_KeepsTheSettingDoNotUpdateExistingRecords()
    {
        var schema = Schema(("protected", null), ("plain", null));
        schema.Entities[0].SkipUpdate = true;
        var archive = await ExportAsync(schema, Rows("protected", 1).Concat(Rows("plain", 1)));

        var result = await CreateImporter(new FakeBulkDataverse()).ImportAsync(archive, Options(ImportMode.Upsert));

        result.Warnings.Should().ContainSingle().Which.Message.Should().EndWith("will be updated in: protected.");
    }

    [Theory]
    [InlineData("new_Code", "new_code")]
    [InlineData("new_code", "new_Code")]
    [InlineData("New_Code", "New_Code")]
    public async Task Import_FieldNamesInAnotherCase_AreSentAsTheLogicalNames(string schemaName, string dataName)
    {
        // Dataverse drops a value sent under another spelling without an error.
        var archive = await WriteArchiveAsync(
            $"<entities><entity name='account' primaryidfield='accountid'><fields><field name='{schemaName}' type='number'/></fields></entity></entities>",
            $"<entities><entity name='account'><records><record id='{Guid.NewGuid()}'><field name='{dataName}' value='7'/></record></records></entity></entities>");

        var fake = new FakeBulkDataverse();
        var result = await CreateImporter(fake).ImportAsync(archive, Options(ImportMode.Upsert));

        result.Success.Should().BeTrue();
        var sent = fake.Requests.OfType<UpsertMultipleRequest>().Should().ContainSingle().Which.Targets.Entities.Should().ContainSingle().Which;
        sent.Attributes.Where(a => a.Value is int).Select(a => a.Key).Should().Equal("new_code");
    }

    private static TieredImporter CreateImporter(FakeBulkDataverse fake)
    {
        var executor = fake.CreateExecutor();
        var prober = new BulkOperationProber(executor);

        var schemaValidator = new Mock<ISchemaValidator>();
        schemaValidator
            .Setup(v => v.LoadTargetFieldMetadataAsync(
                It.IsAny<IEnumerable<string>>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FieldMetadataCollection(new Dictionary<string, Dictionary<string, FieldValidity>>()));
        schemaValidator
            .Setup(v => v.DetectMissingColumns(It.IsAny<MigrationData>(), It.IsAny<FieldMetadataCollection>()))
            .Returns(new SchemaMismatchResult(new Dictionary<string, List<string>>()));
        schemaValidator
            .Setup(v => v.ShouldIncludeField(
                It.IsAny<string>(), It.IsAny<ImportMode>(),
                It.IsAny<IReadOnlyDictionary<string, FieldValidity>?>(), out It.Ref<string?>.IsAny))
            .Returns(true);

        return new TieredImporter(
            fake.Pool.Object,
            executor,
            new CmtDataReader(new CmtSchemaReader()),
            new DependencyGraphBuilder(),
            new ExecutionPlanBuilder(),
            schemaValidator.Object,
            new DeferredFieldProcessor(fake.Pool.Object, prober),
            new RelationshipProcessor(fake.Pool.Object),
            prober,
            migrationOptions: null,
            pluginStepManager: new Mock<IPluginStepManager>().Object,
            logger: null);
    }
}
