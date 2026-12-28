using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Moq;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Analysis;
using PPDS.Migration.Export;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Models;
using Xunit;

namespace PPDS.Migration.Tests.Formats;

/// <summary>
/// A per-table or per-field setting in a schema file or a data archive that PPDS cannot read exactly is refused when
/// the schema is read, never read as "no setting" (#2081).
/// </summary>
[Trait("Category", "Unit")]
public class SchemaAttributeRulesTests
{
    private const string DataXml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<entities>
  <entity name=""account"" displayname=""Account"">
    <records>
      <record id=""11111111-1111-1111-1111-111111111111"">
        <field name=""name"" value=""Contoso"" />
      </record>
    </records>
  </entity>
</entities>";

    private static string Schema(string entityAttributes, string fieldAttributes = "") => $@"<?xml version=""1.0"" encoding=""utf-8""?>
<entities>
  <entity name=""account"" displayname=""Account"" primaryidfield=""accountid"" primarynamefield=""name"" {entityAttributes}>
    <fields>
      <field displayname=""Account"" name=""accountid"" type=""guid"" primaryKey=""true"" />
      <field displayname=""Name"" name=""name"" type=""string"" />
      <field displayname=""Opened"" name=""openedon"" type=""datetime"" {fieldAttributes} />
    </fields>
  </entity>
</entities>";

    private static async Task<MigrationSchema> ReadSchemaAsync(string xml)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        return await new CmtSchemaReader().ReadAsync(stream);
    }

    private static MemoryStream Archive(string schemaXml, string dataXml = DataXml)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("data_schema.xml").Open()))
            {
                writer.Write(schemaXml);
            }

            using (var writer = new StreamWriter(archive.CreateEntry("data.xml").Open()))
            {
                writer.Write(dataXml);
            }
        }

        stream.Position = 0;
        return stream;
    }

    private static async Task<MigrationSchema> ReadArchiveSchemaAsync(string schemaXml)
    {
        using var stream = Archive(schemaXml);
        var data = await new CmtDataReader(new CmtSchemaReader()).ReadAsync(stream);
        return data.Schema;
    }

    private static string TwoTables(string firstMode, string secondMode, string secondName = "account") =>
        $@"<entities><entity name=""account"" {firstMode}/><entity name=""{secondName}"" {secondMode}/></entities>";

    [Theory]
    [InlineData("", "", "account")]
    [InlineData(@"importMode=""create""", @"importMode=""create""", "account")]
    [InlineData(@"importMode=""upsert""", @"importMode=""skip""", "account")]
    [InlineData(@"importMode=""skip""", @"importMode=""upsert""", "account")]
    [InlineData("", @"importMode=""skip""", "Account")]
    [InlineData(@"importMode=""skip""", "", "ACCOUNT")]
    public async Task DuplicateTables_AreRefusedInSchemaAndArchive(string firstMode, string secondMode, string secondName)
    {
        var xml = TwoTables(firstMode, secondMode, secondName);
        var standalone = await Assert.ThrowsAsync<SchemaAttributeException>(() => ReadSchemaAsync(xml));
        var archive = await Assert.ThrowsAsync<SchemaAttributeException>(() => ReadArchiveSchemaAsync(xml));

        foreach (var ex in new[] { standalone, archive })
        {
            ex.ErrorCode.Should().Be("Validation.SchemaAttributeInvalid");
            ex.AttributeName.Should().Be("name");
            ex.EntityName.Should().Be(secondName);
            ex.Message.Should().Contain($"table '{secondName}'").And.Contain("only one");
        }
        archive.ArchiveEntry.Should().Be("data_schema.xml");
    }

    [Fact]
    public async Task DistinctTables_CanUseDifferentModes()
    {
        var xml = TwoTables(@"importMode=""upsert""", @"importMode=""skip""", "contact");
        var schema = await ReadArchiveSchemaAsync(xml);
        schema.GetEntity("account")!.ImportMode.Should().Be(ImportMode.Upsert);
        schema.GetEntity("contact")!.ImportMode.Should().Be(ImportMode.Skip);
    }

    public static TheoryData<string, ImportMode> AcceptedImportModes => new()
    {
        // The rows of the issue that were read, plus the forms that plainly mean a mode
        { @"importMode=""skip""", ImportMode.Skip },
        { @"importMode=""SKIP""", ImportMode.Skip },
        { @"importMode="" skip""", ImportMode.Skip },
        { @"importMode=""Skip """, ImportMode.Skip },
        { @"importMode=""create""", ImportMode.Create },
        { @"importMode=""Update""", ImportMode.Update },
        { @"importMode=""upsert""", ImportMode.Upsert },
    };

    public static TheoryData<string, string, string?> RefusedImportModes => new()
    {
        // attribute as written, name reported, value reported
        { @"importMode=""skipp""", "importMode", "skipp" },
        { @"importMode=""""", "importMode", "" },
        { @"importMode=""   """, "importMode", "   " },
        { @"importMode=""skip update""", "importMode", "skip update" },
        { @"importMode=""1""", "importMode", "1" },
        { @"importmode=""skip""", "importmode", "skip" },
        { @"ImportMode=""skip""", "ImportMode", "skip" },
        { @"IMPORTMODE=""skip""", "IMPORTMODE", "skip" },
        { @"importMode=""skip"" importmode=""skip""", "importmode", "skip" },
    };

    [Theory]
    [MemberData(nameof(AcceptedImportModes))]
    public async Task SchemaFile_ImportModeThatPlainlyNamesAMode_IsRead(string attribute, ImportMode expected)
    {
        var schema = await ReadSchemaAsync(Schema(attribute));

        schema.Entities[0].ImportMode.Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(AcceptedImportModes))]
    public async Task Archive_ImportModeThatPlainlyNamesAMode_IsRead(string attribute, ImportMode expected)
    {
        var schema = await ReadArchiveSchemaAsync(Schema(attribute));

        schema.Entities[0].ImportMode.Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(RefusedImportModes))]
    public async Task SchemaFile_UnreadableImportMode_IsRefusedNamingTableAttributeAndValues(string attribute, string writtenName, string? value)
    {
        var act = () => ReadSchemaAsync(Schema(attribute));

        var ex = (await act.Should().ThrowAsync<SchemaAttributeException>()).Which;
        AssertImportModeRefusal(ex, writtenName, value);
    }

    [Theory]
    [MemberData(nameof(RefusedImportModes))]
    public async Task Archive_UnreadableImportMode_IsRefusedNamingTableAttributeAndValues(string attribute, string writtenName, string? value)
    {
        var act = () => ReadArchiveSchemaAsync(Schema(attribute));

        var ex = (await act.Should().ThrowAsync<SchemaAttributeException>()).Which;
        AssertImportModeRefusal(ex, writtenName, value);
    }

    private static void AssertImportModeRefusal(SchemaAttributeException ex, string writtenName, string? value)
    {
        ex.ErrorCode.Should().Be("Validation.SchemaAttributeInvalid");
        ex.EntityName.Should().Be("account");
        ex.FieldName.Should().BeNull();
        ex.AttributeName.Should().Be(writtenName);
        ex.ExpectedAttributeName.Should().Be("importMode");
        ex.Value.Should().Be(value);
        ex.AcceptedValues.Should().Equal("create", "update", "upsert", "skip");
        ex.Message.Should().Contain("table 'account'")
            .And.Contain(writtenName)
            .And.Contain("create, update, upsert, skip");
        if (writtenName == "importMode")
        {
            ex.Message.Should().Contain("Set importMode to 'skip'").And.Contain("Upsert unless overridden")
                .And.NotContain("Correct or remove");
        }
        else
        {
            ex.Message.Should().Contain("'importMode'");
        }
    }

    [Fact]
    public async Task NoImportMode_IsReadAsNoMode()
    {
        var schema = await ReadSchemaAsync(Schema(string.Empty));

        schema.Entities[0].ImportMode.Should().BeNull();
    }

    [Fact]
    public async Task UnknownAttributes_AreIgnoredAsBefore()
    {
        // CMT's own skipupdate/forcecreate, a future attribute, and an attribute in another namespace
        var schema = await ReadSchemaAsync(Schema(
            @"skipupdate=""true"" forcecreate=""maybe"" futureSetting=""anything"" xmlns:x=""urn:other"" x:importMode=""whatever"" importModes=""skipp""",
            @"updateCompare=""true"" x:dateMode=""soon"""));

        schema.Entities[0].ImportMode.Should().BeNull();
        schema.Entities[0].Fields[2].DateMode.Should().Be(DateMode.Absolute);
    }

    /// <summary>
    /// An attribute in another XML namespace is not PPDS's even when its local name differs from a known one only by
    /// case, so it is not refused as a misspelling.
    /// </summary>
    [Fact]
    public async Task NamespacedCaseVariants_AreIgnored_NotRefused()
    {
        var schema = await ReadSchemaAsync(Schema(
            @"xmlns:x=""urn:other"" x:importmode=""whatever"" x:ImportMode=""skipp"" x:DisablePlugins=""ture"" x:ETC=""1x""",
            @"x:datemode=""soon"""));

        schema.Entities[0].ImportMode.Should().BeNull();
        schema.Entities[0].DisablePlugins.Should().BeFalse();
        schema.Entities[0].ObjectTypeCode.Should().BeNull();
        schema.Entities[0].Fields[2].DateMode.Should().Be(DateMode.Absolute);
    }

    [Fact]
    public async Task SchemaFilePath_IsNamedInTheMessage()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ppds-2081-{Guid.NewGuid():N}.xml");
        try
        {
            await File.WriteAllTextAsync(path, Schema(@"importMode=""skipp"""));

            var act = () => new CmtSchemaReader().ReadAsync(path);

            var ex = (await act.Should().ThrowAsync<SchemaAttributeException>()).Which;
            ex.SchemaFile.Should().Be(path);
            ex.EntityName.Should().Be("account");
            ex.Message.Should().Contain($"the schema file '{path}'");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ArchivePath_AndEntry_AreNamedInTheMessage_ByBothArchiveReads()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ppds-2081-{Guid.NewGuid():N}.zip");
        try
        {
            using (var archive = Archive(Schema(@"importmode=""skip""")))
            {
                await File.WriteAllBytesAsync(path, archive.ToArray());
            }

            var reader = new CmtDataReader(new CmtSchemaReader());
            foreach (var act in new Func<Task>[] { () => reader.ReadAsync(path), () => reader.ReadSchemaAsync(path) })
            {
                var ex = (await act.Should().ThrowAsync<SchemaAttributeException>()).Which;
                ex.ArchiveEntry.Should().Be("data_schema.xml");
                ex.ArchiveFile.Should().Be(path);
                ex.AttributeName.Should().Be("importmode");
                ex.Message.Should().Contain($"data_schema.xml inside the data archive '{path}'")
                    .And.Contain("export again");
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ArchiveSchemaOnly_ReadsAReadableSchema()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ppds-2081-{Guid.NewGuid():N}.zip");
        try
        {
            using (var archive = Archive(Schema(@"importMode=""Skip """)))
            {
                await File.WriteAllBytesAsync(path, archive.ToArray());
            }

            var schema = await new CmtDataReader(new CmtSchemaReader()).ReadSchemaAsync(path);

            schema.Entities[0].ImportMode.Should().Be(ImportMode.Skip);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ObjectTypeCodeMessage_SaysWholeNumber_NotAnyCase()
    {
        var act = () => ReadSchemaAsync(Schema(@"etc=""1x"""));

        var ex = (await act.Should().ThrowAsync<SchemaAttributeException>()).Which;
        ex.Message.Should().Contain("which is not a whole number (surrounding spaces ignored)")
            .And.NotContain("any case");
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData(" true ", true)]
    [InlineData("1", true)]
    [InlineData("yes", true)]
    [InlineData("false", false)]
    [InlineData("False", false)]
    [InlineData("0", false)]
    [InlineData("no", false)]
    public async Task DisablePlugins_ReadableValues_AreRead(string value, bool expected)
    {
        var schema = await ReadSchemaAsync(Schema($@"disableplugins=""{value}"""));
        var archived = await ReadArchiveSchemaAsync(Schema($@"disableplugins=""{value}"""));

        schema.Entities[0].DisablePlugins.Should().Be(expected);
        archived.Entities[0].DisablePlugins.Should().Be(expected);
    }

    [Theory]
    [InlineData(@"disableplugins=""ture""", "disableplugins", "ture")]
    [InlineData(@"disableplugins=""""", "disableplugins", "")]
    [InlineData(@"disableplugins=""on""", "disableplugins", "on")]
    [InlineData(@"disablePlugins=""true""", "disablePlugins", "true")]
    [InlineData(@"DisablePlugins=""true""", "DisablePlugins", "true")]
    public async Task DisablePlugins_UnreadableValueOrName_IsRefused(string attribute, string writtenName, string value)
    {
        var act = () => ReadArchiveSchemaAsync(Schema(attribute));

        var ex = (await act.Should().ThrowAsync<SchemaAttributeException>()).Which;
        ex.EntityName.Should().Be("account");
        ex.AttributeName.Should().Be(writtenName);
        ex.ExpectedAttributeName.Should().Be("disableplugins");
        ex.Value.Should().Be(value);
        ex.Message.Should().Contain("true, false, 1, 0, yes, no");
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("0", 0)]
    [InlineData("10010", 10010)]
    [InlineData(" 1 ", 1)]
    [InlineData("\u22121", -1)]
    [InlineData("", null)]
    public async Task ObjectTypeCode_NumberOrEmpty_IsReadAsBefore(string value, int? expected)
    {
        var schema = await ReadSchemaAsync(Schema($@"etc=""{value}"""));

        schema.Entities[0].ObjectTypeCode.Should().Be(expected);
    }

    [Theory]
    [InlineData(@"etc=""1x""", "etc")]
    [InlineData(@"ETC=""1""", "ETC")]
    public async Task ObjectTypeCode_UnreadableValueOrName_IsRefused(string attribute, string writtenName)
    {
        // With disableplugins="true", a code PPDS cannot read would leave the table's plugins running during import
        var act = () => ReadSchemaAsync(Schema(@"disableplugins=""true"" " + attribute));

        var ex = (await act.Should().ThrowAsync<SchemaAttributeException>()).Which;
        ex.AttributeName.Should().Be(writtenName);
        ex.ExpectedAttributeName.Should().Be("etc");
    }

    [Theory]
    [InlineData("absolute", DateMode.Absolute)]
    [InlineData("relative", DateMode.Relative)]
    [InlineData("relativeDaily", DateMode.RelativeDaily)]
    [InlineData("relativedaily", DateMode.RelativeDaily)]
    [InlineData(" RelativeExact ", DateMode.RelativeExact)]
    public async Task DateMode_ReadableValues_AreRead(string value, DateMode expected)
    {
        var schema = await ReadSchemaAsync(Schema(string.Empty, $@"dateMode=""{value}"""));

        schema.Entities[0].Fields[2].DateMode.Should().Be(expected);
    }

    [Theory]
    [InlineData(@"dateMode=""relativ""", "dateMode", "relativ")]
    [InlineData(@"dateMode=""""", "dateMode", "")]
    [InlineData(@"datemode=""relative""", "datemode", "relative")]
    [InlineData(@"DateMode=""relative""", "DateMode", "relative")]
    public async Task DateMode_UnreadableValueOrName_IsRefusedNamingTheField(string attribute, string writtenName, string value)
    {
        var act = () => ReadArchiveSchemaAsync(Schema(string.Empty, attribute));

        var ex = (await act.Should().ThrowAsync<SchemaAttributeException>()).Which;
        ex.EntityName.Should().Be("account");
        ex.FieldName.Should().Be("openedon");
        ex.AttributeName.Should().Be(writtenName);
        ex.ExpectedAttributeName.Should().Be("dateMode");
        ex.Value.Should().Be(value);
        ex.Message.Should().Contain("field 'openedon' of table 'account'")
            .And.Contain("absolute, relative, relativeDaily, relativeExact");
    }

    /// <summary>The Configuration Migration Tool writes the date mode chosen for the whole file on the root.</summary>
    [Theory]
    [InlineData("", DateMode.RelativeDaily)]
    [InlineData(@"dateMode=""absolute""", DateMode.Absolute)]
    [InlineData(@"dateMode=""relativeExact""", DateMode.RelativeExact)]
    public async Task FileWideDateMode_AppliesToDateColumnsWithoutTheirOwn(string fieldAttributes, DateMode expected)
    {
        var xml = Schema(string.Empty, fieldAttributes).Replace("<entities>", @"<entities dateMode=""relativeDaily"">");

        var schema = await ReadSchemaAsync(xml);

        schema.Entities[0].Fields[2].DateMode.Should().Be(expected);
        schema.Entities[0].Fields[1].DateMode.Should().Be(DateMode.Absolute, "it is not a date column");
    }

    [Theory]
    [InlineData(@"dateMode=""relativ""", "dateMode")]
    [InlineData(@"DateMode=""relative""", "DateMode")]
    public async Task FileWideDateMode_UnreadableValueOrName_IsRefused(string attribute, string writtenName)
    {
        var xml = Schema(string.Empty).Replace("<entities>", $"<entities {attribute}>");

        var act = () => ReadSchemaAsync(xml);

        var ex = (await act.Should().ThrowAsync<SchemaAttributeException>()).Which;
        ex.AttributeName.Should().Be(writtenName);
        ex.ExpectedAttributeName.Should().Be("dateMode");
        ex.Message.Should().Contain("the <entities> element");
    }

    /// <summary>A schema file in the format the released writers produce reads exactly as before.</summary>
    [Fact]
    public async Task ReleasedFormatSchemaFile_ReadsAsBefore()
    {
        // As written by CmtSchemaWriter in PPDS.Migration 1.2.x
        const string released = @"<?xml version=""1.0"" encoding=""utf-8""?>
<entities>
  <entity name=""account"" displayname=""Account"" etc=""1"" primaryidfield=""accountid"" primarynamefield=""name"" disableplugins=""true"" importMode=""skip"">
    <fields>
      <field displayname=""Account"" name=""accountid"" type=""guid"" primaryKey=""true"" />
      <field displayname=""Opened"" name=""openedon"" type=""datetime"" dateMode=""relativedaily"" />
      <field displayname=""Created"" name=""createdon"" type=""datetime"" isValidForCreate=""false"" isValidForUpdate=""false"" />
    </fields>
  </entity>
  <entity name=""contact"" displayname=""Contact"" etc=""2"" primaryidfield=""contactid"" primarynamefield=""fullname"" disableplugins=""false"">
    <fields>
      <field displayname=""Contact"" name=""contactid"" type=""guid"" primaryKey=""true"" />
      <field displayname=""Account"" name=""parentcustomerid"" type=""lookup"" lookupType=""account"" />
    </fields>
    <relationships>
      <relationship name=""contact_roles"" manyToMany=""true"" relatedEntityName=""contactroles"" m2mTargetEntity=""role"" m2mTargetEntityPrimaryKey=""roleid"" />
    </relationships>
  </entity>
</entities>";

        var schema = await ReadSchemaAsync(released);

        schema.Entities.Should().HaveCount(2);
        var account = schema.Entities[0];
        account.ObjectTypeCode.Should().Be(1);
        account.DisablePlugins.Should().BeTrue();
        account.ImportMode.Should().Be(ImportMode.Skip);
        account.Fields[1].DateMode.Should().Be(DateMode.RelativeDaily);
        account.Fields[2].IsValidForCreate.Should().BeFalse();
        var contact = schema.Entities[1];
        contact.DisablePlugins.Should().BeFalse();
        contact.ImportMode.Should().BeNull();
        contact.Fields[1].DateMode.Should().Be(DateMode.Absolute);
        contact.Relationships.Should().ContainSingle(r => r.IsManyToMany);
    }

    /// <summary>A data archive in the format the released writer produces (no importMode, etc 0 for an unknown code) reads exactly as before.</summary>
    [Fact]
    public async Task ReleasedFormatArchive_ReadsAsBefore()
    {
        // data_schema.xml as written by CmtDataWriter in PPDS.Migration 1.2.x
        const string releasedArchiveSchema = @"<?xml version=""1.0"" encoding=""utf-8""?>
<entities>
  <entity name=""account"" displayname=""Account"" etc=""0"" primaryidfield=""accountid"" primarynamefield=""name"" disableplugins=""false"">
    <fields>
      <field displayname=""Account"" name=""accountid"" type=""guid"" primaryKey=""true"" />
      <field displayname=""Name"" name=""name"" type=""string"" />
      <field displayname=""Parent"" name=""parentaccountid"" type=""lookup"" lookupType=""account"" />
    </fields>
  </entity>
</entities>";

        using var stream = Archive(releasedArchiveSchema);
        var data = await new CmtDataReader(new CmtSchemaReader()).ReadAsync(stream);

        var account = data.Schema.Entities.Should().ContainSingle().Subject;
        account.ObjectTypeCode.Should().Be(0);
        account.DisablePlugins.Should().BeFalse();
        account.ImportMode.Should().BeNull();
        data.EntityData["account"].Should().ContainSingle();
    }

    /// <summary>Whatever the schema writer writes, the reader reads back.</summary>
    [Theory]
    [InlineData(ImportMode.Create, DateMode.Relative)]
    [InlineData(ImportMode.Update, DateMode.RelativeDaily)]
    [InlineData(ImportMode.Upsert, DateMode.RelativeExact)]
    [InlineData(ImportMode.Skip, DateMode.Absolute)]
    public async Task SchemaWriterOutput_RoundTrips(ImportMode mode, DateMode dateMode)
    {
        var original = new MigrationSchema
        {
            Entities = new[]
            {
                new EntitySchema
                {
                    LogicalName = "account",
                    DisplayName = "Account",
                    PrimaryIdField = "accountid",
                    PrimaryNameField = "name",
                    ObjectTypeCode = 1,
                    DisablePlugins = true,
                    ImportMode = mode,
                    Fields = new[]
                    {
                        new FieldSchema { LogicalName = "openedon", DisplayName = "Opened", Type = "datetime", DateMode = dateMode }
                    }
                }
            }
        };
        using var stream = new MemoryStream();
        await new CmtSchemaWriter().WriteAsync(original, stream);
        stream.Position = 0;

        var read = await new CmtSchemaReader().ReadAsync(stream);

        read.Entities[0].ImportMode.Should().Be(mode);
        read.Entities[0].DisablePlugins.Should().BeTrue();
        read.Entities[0].ObjectTypeCode.Should().Be(1);
        read.Entities[0].Fields[0].DateMode.Should().Be(dateMode);
    }

    [Fact]
    public async Task Import_ArchiveWithMisspelledSkip_SendsNoRequest()
    {
        var ex = await AssertRefusedBeforeRequestAsync(Schema(@"importMode=""skipp"""));
        ex.Value.Should().Be("skipp");
    }

    [Fact]
    public async Task Import_DuplicateTableWithSecondModeSkip_SendsNoRequest()
    {
        var ex = await AssertRefusedBeforeRequestAsync(TwoTables("", @"importMode=""skip"""));
        ex.AttributeName.Should().Be("name");
        ex.Message.Should().Contain("data_schema.xml");
    }

    private static async Task<SchemaAttributeException> AssertRefusedBeforeRequestAsync(string schema)
    {
        var path = Path.Combine(Path.GetTempPath(), $"ppds-2081-{Guid.NewGuid():N}.zip");
        try
        {
            using (var archive = Archive(schema))
            {
                await File.WriteAllBytesAsync(path, archive.ToArray());
            }

            var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
            var bulk = new Mock<IBulkOperationExecutor>(MockBehavior.Strict);
            var prober = new BulkOperationProber(bulk.Object);
            var importer = new TieredImporter(
                pool.Object,
                bulk.Object,
                new CmtDataReader(new CmtSchemaReader()),
                new Mock<IDependencyGraphBuilder>(MockBehavior.Strict).Object,
                new Mock<IExecutionPlanBuilder>(MockBehavior.Strict).Object,
                new Mock<ISchemaValidator>(MockBehavior.Strict).Object,
                new DeferredFieldProcessor(pool.Object, prober),
                new RelationshipProcessor(pool.Object),
                prober,
                migrationOptions: null,
                pluginStepManager: new Mock<IPluginStepManager>(MockBehavior.Strict).Object,
                logger: null);

            var act = () => importer.ImportAsync(path, new ImportOptions());

            var ex = (await act.Should().ThrowAsync<SchemaAttributeException>()).Which;
            ex.EntityName.Should().Be("account");
            pool.Invocations.Should().BeEmpty();
            bulk.Invocations.Should().BeEmpty();
            return ex;
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>End to end: export of a schema file with an unreadable mode is refused before any request or any output file.</summary>
    [Fact]
    public async Task Export_SchemaWithMisspelledSkip_ReadsNothingAndWritesNoFile()
    {
        var schemaPath = Path.Combine(Path.GetTempPath(), $"ppds-2081-{Guid.NewGuid():N}.xml");
        var outputPath = Path.Combine(Path.GetTempPath(), $"ppds-2081-{Guid.NewGuid():N}.zip");
        try
        {
            await File.WriteAllTextAsync(schemaPath, Schema(@"importmode=""skip"""));
            var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
            var writer = new Mock<ICmtDataWriter>(MockBehavior.Strict);
            var exporter = new ParallelExporter(pool.Object, new CmtSchemaReader(), writer.Object);

            var act = () => exporter.ExportAsync(schemaPath, outputPath);

            var ex = (await act.Should().ThrowAsync<SchemaAttributeException>()).Which;
            ex.AttributeName.Should().Be("importmode");
            ex.ExpectedAttributeName.Should().Be("importMode");
            pool.Invocations.Should().BeEmpty();
            writer.Invocations.Should().BeEmpty();
            File.Exists(outputPath).Should().BeFalse();
        }
        finally
        {
            File.Delete(schemaPath);
            File.Delete(outputPath);
        }
    }
}
