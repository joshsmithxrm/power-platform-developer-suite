using System.IO.Compression;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Moq;
using PPDS.Migration.Analysis;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Migration.Tests.Import;

/// <summary>An import with an elastic table, or with one whose type the target does not give, writes nothing (#45).</summary>
public sealed class ElasticTableRefusalTests : IDisposable
{
    private readonly FakeBulkDataverse _target = new();
    private readonly string _archive = Path.Combine(Path.GetTempPath(), $"ppds-45-{Guid.NewGuid():N}.zip");

    public void Dispose() => File.Delete(_archive);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnElasticTableInTheLastTier_StopsTheImportBeforeTheFirstTable(bool fromArchive)
    {
        _target.Pool.AnswerTableTypes(table => table == "new_reading" ? "Elastic" : "Standard");

        var refusal = await Refused(fromArchive);

        refusal.Reason.Should().Be("ElasticTable");
        refusal.Message.Should().Contain("target environment: new_reading.").And.NotContain("account");
        refusal.Message.Should().Contain("importMode=\"skip\"");
        _target.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "")]
    public async Task ATableWhoseTypeTheTargetDoesNotGive_StopsTheImport(bool fromArchive, string? type)
    {
        _target.Pool.AnswerTableTypes(table => table == "new_reading" ? type : "Standard");

        var refusal = await Refused(fromArchive);

        refusal.Reason.Should().Be("TableTypeUnknown");
        refusal.Message.Should().Contain("new_reading").And.NotContain("account");
        _target.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task WhenTheTypesCannotBeRead_NothingIsWritten()
    {
        _target.Pool.AnswerTableTypes(_ => throw new InvalidOperationException("No access to metadata."));

        var import = () => Importer().ImportAsync(Data(), Plan());

        (await import.Should().ThrowAsync<InvalidOperationException>()).WithMessage("No access to metadata.");
        _target.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandardTables_AreImported(bool fromArchive)
    {
        var result = await Import(fromArchive);

        result.Success.Should().BeTrue();
        _target.WrittenNames.Should().BeEquivalentTo("a", "r");
    }

    [Fact]
    public async Task AnElasticTableThatIsSkipped_DoesNotStopTheOthers()
    {
        _target.Pool.AnswerTableTypes(table => table == "new_reading" ? "Elastic" : "Standard");

        var result = await Importer().ImportAsync(Data(ImportMode.Skip), Plan());

        result.Success.Should().BeTrue();
        _target.WrittenNames.Should().BeEquivalentTo("a");
    }

    private async Task<ImportRefusedException> Refused(bool fromArchive)
    {
        var import = () => Import(fromArchive);
        return (await import.Should().ThrowAsync<ImportRefusedException>()).Which;
    }

    private Task<ImportResult> Import(bool fromArchive)
    {
        if (!fromArchive)
            return Importer().ImportAsync(Data(), Plan());

        // No archive says that a table is elastic, so only the target can.
        using (var zip = ZipFile.Open(_archive, ZipArchiveMode.Create))
        {
            Write(zip, "data_schema.xml", """
                <entities>
                  <entity name="account" displayname="Account" etc="1" primaryidfield="accountid" primarynamefield="name">
                    <fields><field name="name" displayname="Name" type="string" /></fields>
                  </entity>
                  <entity name="new_reading" displayname="Reading" etc="10001" primaryidfield="new_readingid" primarynamefield="name">
                    <fields><field name="name" displayname="Name" type="string" /></fields>
                  </entity>
                </entities>
                """);
            Write(zip, "data.xml", $"""
                <entities>
                  <entity name="account" displayname="Account"><records>
                    <record id="{Guid.NewGuid()}"><field name="name" value="a" /></record></records></entity>
                  <entity name="new_reading" displayname="Reading"><records>
                    <record id="{Guid.NewGuid()}"><field name="name" value="r" /></record></records></entity>
                </entities>
                """);
        }
        return Importer().ImportAsync(_archive);
    }

    private static void Write(ZipArchive zip, string name, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open());
        writer.Write(text);
    }

    private static MigrationData Data(ImportMode? readings = null) => new()
    {
        Schema = new MigrationSchema { Entities = [Table("account"), Table("new_reading", readings)] },
        EntityData = new Dictionary<string, IReadOnlyList<Entity>>
        {
            ["account"] = [new Entity("account", Guid.NewGuid()) { ["name"] = "a" }],
            ["new_reading"] = [new Entity("new_reading", Guid.NewGuid()) { ["name"] = "r" }]
        }
    };

    private static EntitySchema Table(string name, ImportMode? mode = null) => new()
    {
        LogicalName = name, PrimaryIdField = name + "id", ImportMode = mode, Fields = [new FieldSchema { LogicalName = "name", Type = "string" }]
    };

    private static ExecutionPlan Plan() => new()
    {
        Tiers = [new ImportTier { TierNumber = 0, Entities = ["account"] }, new ImportTier { TierNumber = 1, Entities = ["new_reading"] }],
        DeferredFields = new Dictionary<string, IReadOnlyList<string>>()
    };

    private TieredImporter Importer()
    {
        var validator = new Mock<ISchemaValidator>();
        validator.Setup(v => v.LoadTargetFieldMetadataAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FieldMetadataCollection(new Dictionary<string, Dictionary<string, FieldValidity>>()));
        validator.Setup(v => v.DetectMissingColumns(It.IsAny<MigrationData>(), It.IsAny<FieldMetadataCollection>()))
            .Returns(new SchemaMismatchResult(new Dictionary<string, List<string>>()));
        validator.Setup(v => v.ShouldIncludeField(It.IsAny<string>(), It.IsAny<ImportMode>(),
                It.IsAny<IReadOnlyDictionary<string, FieldValidity>?>(), out It.Ref<string?>.IsAny)).Returns(true);

        var executor = _target.CreateExecutor();
        var prober = new BulkOperationProber(executor);
        return new TieredImporter(_target.Pool.Object, executor, new CmtDataReader(new CmtSchemaReader()),
            new DependencyGraphBuilder(), new ExecutionPlanBuilder(), validator.Object,
            new DeferredFieldProcessor(_target.Pool.Object, prober), new RelationshipProcessor(_target.Pool.Object), prober);
    }
}
