using System.IO.Compression;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using PPDS.Migration.Formats;
using PPDS.Migration.Models;
using Xunit;

namespace PPDS.Migration.Tests.Formats;

public class CmtDataReaderTests
{
    [Fact]
    public void Constructor_RequiresSchemaReader()
    {
        var act = () => new CmtDataReader(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task ReadAsync_ThrowsWhenPathIsNull()
    {
        var schemaReader = new CmtSchemaReader();
        var reader = new CmtDataReader(schemaReader);

        var act = async () => await reader.ReadAsync((string)null!);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task ReadAsync_ThrowsWhenPathIsEmpty()
    {
        var schemaReader = new CmtSchemaReader();
        var reader = new CmtDataReader(schemaReader);

        var act = async () => await reader.ReadAsync(string.Empty);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task ReadAsync_ThrowsWhenFileNotFound()
    {
        var schemaReader = new CmtSchemaReader();
        var reader = new CmtDataReader(schemaReader);

        var act = async () => await reader.ReadAsync("nonexistent.zip");

        await act.Should().ThrowAsync<FileNotFoundException>();
    }

    [Fact]
    public async Task ReadAsync_RoundTripPreservesExplicitEmptyTableAlongsidePopulatedAndAbsentTables()
    {
        var id = Guid.NewGuid();
        var data = new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities = new[]
                {
                    new EntitySchema { LogicalName = "account", PrimaryIdField = "accountid" },
                    new EntitySchema { LogicalName = "contact", PrimaryIdField = "contactid" },
                    new EntitySchema { LogicalName = "lead", PrimaryIdField = "leadid" }
                }
            },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>
            {
                ["account"] = new[] { new Entity("account", id) },
                ["contact"] = Array.Empty<Entity>()
            }
        };
        using var archive = new MemoryStream();
        await new CmtDataWriter().WriteAsync(data, archive);
        archive.Position = 0;

        var result = await new CmtDataReader(new CmtSchemaReader()).ReadAsync(archive);

        result.Schema.Entities.Should().HaveCount(3);
        result.EntityData["account"].Should().ContainSingle().Which.Id.Should().Be(id);
        result.EntityData["CONTACT"].Should().BeEmpty();
        result.EntityData.Should().NotContainKey("lead");
        result.TotalRecordCount.Should().Be(1);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("<m2mrelationships/>", false)]
    [InlineData("<records/>", true)]
    [InlineData("<records>  <!-- no rows -->  </records>", true)]
    public async Task ReadAsync_OnlyExplicitRecordsProveEmptyTable(string contents, bool present)
    {
        using var archive = CreateTestArchive(
            "<entities><entity name='contact'/></entities>",
            $"<entities><entity name='contact'>{contents}</entity></entities>");

        var result = await new CmtDataReader(new CmtSchemaReader()).ReadAsync(archive);

        result.EntityData.ContainsKey("contact").Should().Be(present);
        result.TotalRecordCount.Should().Be(0);
    }

    [Theory]
    [InlineData("<records><record/></records>")]
    [InlineData("<records><record id='bad-id'/></records>")]
    [InlineData("<records><record id='00000000-0000-0000-0000-000000000000'/></records>")]
    [InlineData("<records><row/></records>")]
    [InlineData("<records>unexpected</records>")]
    [InlineData("<records/><record id='11111111-1111-1111-1111-111111111111'/>")]
    [InlineData("<records><record id='11111111-1111-1111-1111-111111111111'/><record id='bad-id'/></records>")]
    [InlineData("<records><record id='bad-id'/><record id='11111111-1111-1111-1111-111111111111'/></records>")]
    public async Task ReadAsync_RejectsMalformedRecordsInsteadOfReturningEmptyOrPartialData(string contents)
    {
        using var archive = CreateTestArchive(
            "<entities><entity name='account'/><entity name='contact'/></entities>",
            "<entities><entity name='account'><records><record id='22222222-2222-2222-2222-222222222222'/></records></entity>" +
            $"<entity name='contact'>{contents}</entity></entities>");

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new CmtDataReader(new CmtSchemaReader()).ReadAsync(archive));

        failure.Message.Should().Contain("contact").And.Contain("data.xml").And.Contain("Re-export");
        failure.Message.Should().NotContain("bad-id");
    }

    [Fact]
    public async Task ReadAsync_RejectsDuplicateDataInsteadOfOverwritingPopulatedTableWithEmptyTable()
    {
        using var archive = CreateTestArchive(
            "<entities><entity name='account'/></entities>",
            "<entities><entity name='account'><records><record id='22222222-2222-2222-2222-222222222222'/></records></entity>" +
            "<entity name='ACCOUNT'><records/></entity></entities>");

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new CmtDataReader(new CmtSchemaReader()).ReadAsync(archive));

        failure.Message.Should().Contain("Duplicate").And.Contain("ACCOUNT");
    }

    [Theory]
    [InlineData("lookup", "lookupentity='account' value='bad-id'/>")]
    [InlineData("customer", "lookupentity='account'>bad-id</field>")]
    [InlineData("entityreference", "lookupentity='account' id='bad-id'/>")]
    [InlineData("owner", "lookupentity='systemuser' value='00000000-0000-0000-0000-000000000000'/>")]
    [InlineData("lookup", "value='22222222-2222-2222-2222-222222222222'/>")]
    [InlineData("lookup", "lookupentity=' ' value='22222222-2222-2222-2222-222222222222'/>")]
    [InlineData("lookup", "type='string' lookupentity='account' value='bad-id'/>")]
    public async Task ReadAsync_MalformedRequiredLookupRejectsArchiveWithoutExposingValue(string type, string field)
    {
        using var archive = CreateLookupArchive(type, "isrequired='true'", $"<field name='parentid' {field}");

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new CmtDataReader(new CmtSchemaReader()).ReadAsync(archive));

        failure.Message.Should().Contain("contact.parentid").And.Contain("record 2").And.Contain("data.xml");
        failure.Message.Should().NotContain("bad-id").And.NotContain("22222222");
    }

    [Theory]
    [InlineData("lookup", "isrequired='true'", "")]
    [InlineData("lookup", "isrequired='true'", "<field name='parentid'/>")]
    [InlineData("lookup", "isrequired='true'", "<field name='parentid' value='' lookupentity='account'/>")]
    [InlineData("lookup", "", "<field name='parentid' lookupentity='account' value='bad-id'/>")]
    [InlineData("lookup", "isrequired='false'", "<field name='parentid'/>")]
    [InlineData("partylist", "isrequired='true'", "<field name='parentid' value='bad-id'/>")]
    public async Task ReadAsync_PartialUpdatesAndLegacyLookupsPreserveOmission(string type, string required, string field)
    {
        using var archive = CreateLookupArchive(type, required, field);

        var result = await new CmtDataReader(new CmtSchemaReader()).ReadAsync(archive);

        result.EntityData["contact"].Should().HaveCount(2);
        result.EntityData["contact"][1].Contains("parentid").Should().BeFalse();
    }

    [Theory]
    [InlineData("value='22222222-2222-2222-2222-222222222222'/>")]
    [InlineData("id='22222222-2222-2222-2222-222222222222'/>")]
    [InlineData(">22222222-2222-2222-2222-222222222222</field>")]
    public async Task ReadAsync_SuppliedRequiredLookupReachesImporterAsReference(string field)
    {
        using var archive = CreateLookupArchive("customer", "isrequired='true'",
            $"<field name='parentid' lookupentity='account' {field}");

        var result = await new CmtDataReader(new CmtSchemaReader()).ReadAsync(archive);

        var reference = Assert.IsType<EntityReference>(result.EntityData["contact"][1]["parentid"]);
        reference.LogicalName.Should().Be("account");
        reference.Id.Should().Be(Guid.Parse("22222222-2222-2222-2222-222222222222"));
    }

    private static MemoryStream CreateLookupArchive(string type, string required, string field) =>
        CreateTestArchive(
            "<entities><entity name='contact' importMode='update'><fields>" +
            $"<field name='parentid' type='{type}' {required}/></fields></entity></entities>",
            "<entities><entity name='contact'><records>" +
            "<record id='11111111-1111-1111-1111-111111111111'/>" +
            $"<record id='33333333-3333-3333-3333-333333333333'>{field}</record>" +
            "</records></entity></entities>");

    [Theory]
    [InlineData("int", "42")]
    [InlineData("integer", "42")]
    [InlineData("number", "42")] // CMT alias for integer
    public async Task ReadAsync_ParsesIntegerTypes(string type, string value)
    {
        // Arrange
        var stream = CreateTestArchive(
            schemaXml: $@"<entities><entity name=""test"" displayname=""Test""><fields><field name=""testfield"" type=""{type}"" displayname=""Test Field"" /></fields></entity></entities>",
            dataXml: $@"<entities><entity name=""test""><records><record id=""11111111-1111-1111-1111-111111111111""><field name=""testfield"" value=""{value}"" /></record></records></entity></entities>"
        );

        var schemaReader = new CmtSchemaReader();
        var reader = new CmtDataReader(schemaReader);

        // Act
        var result = await reader.ReadAsync(stream);

        // Assert
        result.EntityData.Should().ContainKey("test");
        var record = result.EntityData["test"].First();
        record["testfield"].Should().Be(42);
        record["testfield"].Should().BeOfType<int>();
    }

    [Fact]
    public async Task ReadAsync_ParsesBigIntType()
    {
        // Arrange
        var bigValue = "9223372036854775807"; // long.MaxValue
        var stream = CreateTestArchive(
            schemaXml: @"<entities><entity name=""test"" displayname=""Test""><fields><field name=""testfield"" type=""bigint"" displayname=""Test Field"" /></fields></entity></entities>",
            dataXml: $@"<entities><entity name=""test""><records><record id=""11111111-1111-1111-1111-111111111111""><field name=""testfield"" value=""{bigValue}"" /></record></records></entity></entities>"
        );

        var schemaReader = new CmtSchemaReader();
        var reader = new CmtDataReader(schemaReader);

        // Act
        var result = await reader.ReadAsync(stream);

        // Assert
        result.EntityData.Should().ContainKey("test");
        var record = result.EntityData["test"].First();
        record["testfield"].Should().Be(long.MaxValue);
        record["testfield"].Should().BeOfType<long>();
    }

    [Theory]
    [InlineData("lookup")]
    [InlineData("entityreference")]
    [InlineData("customer")]
    [InlineData("owner")]
    [InlineData("partylist")] // CMT email participant type
    public async Task ReadAsync_ParsesLookupTypes(string type)
    {
        // Arrange
        var targetId = "22222222-2222-2222-2222-222222222222";
        var stream = CreateTestArchive(
            schemaXml: $@"<entities><entity name=""test"" displayname=""Test""><fields><field name=""testfield"" type=""{type}"" displayname=""Test Field"" /></fields></entity></entities>",
            dataXml: $@"<entities><entity name=""test""><records><record id=""11111111-1111-1111-1111-111111111111""><field name=""testfield"" lookupentity=""account"">{targetId}</field></record></records></entity></entities>"
        );

        var schemaReader = new CmtSchemaReader();
        var reader = new CmtDataReader(schemaReader);

        // Act
        var result = await reader.ReadAsync(stream);

        // Assert
        result.EntityData.Should().ContainKey("test");
        var record = result.EntityData["test"].First();
        record["testfield"].Should().BeOfType<EntityReference>();
        var entityRef = (EntityReference)record["testfield"];
        entityRef.LogicalName.Should().Be("account");
        entityRef.Id.Should().Be(new Guid(targetId));
    }

    [Fact]
    public async Task ReadAsync_InfersLookupTypeFromLookupEntityAttribute()
    {
        // Arrange - simulates transactioncurrencyid: has lookupentity but no type and not in schema
        var targetId = "aadd107e-684d-e911-a958-000d3a34eaec";
        var stream = CreateTestArchive(
            schemaXml: @"<entities><entity name=""et_promocode"" displayname=""Promo Code""><fields><field name=""et_name"" type=""string"" displayname=""Name"" /></fields></entity></entities>",
            dataXml: $@"<entities><entity name=""et_promocode""><records><record id=""11111111-1111-1111-1111-111111111111""><field name=""transactioncurrencyid"" value=""{targetId}"" lookupentity=""transactioncurrency"" lookupentityname=""US Dollar"" /></record></records></entity></entities>"
        );

        var schemaReader = new CmtSchemaReader();
        var reader = new CmtDataReader(schemaReader);

        // Act
        var result = await reader.ReadAsync(stream);

        // Assert
        result.EntityData.Should().ContainKey("et_promocode");
        var record = result.EntityData["et_promocode"].First();
        record["transactioncurrencyid"].Should().BeOfType<EntityReference>();
        var entityRef = (EntityReference)record["transactioncurrencyid"];
        entityRef.LogicalName.Should().Be("transactioncurrency");
        entityRef.Id.Should().Be(new Guid(targetId));
        entityRef.Name.Should().Be("US Dollar");
    }

    [Theory]
    [InlineData("optionset", "100000000")]
    [InlineData("optionsetvalue", "100000001")] // CMT format
    [InlineData("picklist", "100000002")]
    public async Task ReadAsync_ParsesOptionSetTypes(string type, string value)
    {
        // Arrange
        var stream = CreateTestArchive(
            schemaXml: $@"<entities><entity name=""test"" displayname=""Test""><fields><field name=""testfield"" type=""{type}"" displayname=""Test Field"" /></fields></entity></entities>",
            dataXml: $@"<entities><entity name=""test""><records><record id=""11111111-1111-1111-1111-111111111111""><field name=""testfield"" value=""{value}"" /></record></records></entity></entities>"
        );

        var schemaReader = new CmtSchemaReader();
        var reader = new CmtDataReader(schemaReader);

        // Act
        var result = await reader.ReadAsync(stream);

        // Assert
        result.EntityData.Should().ContainKey("test");
        var record = result.EntityData["test"].First();
        record["testfield"].Should().BeOfType<OptionSetValue>();
        var osv = (OptionSetValue)record["testfield"];
        osv.Value.Should().Be(int.Parse(value));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReadAsync_FileColumnData_PopulatesFileData()
    {
        // Arrange — create ZIP with data.xml containing file column field + files/ entry
        var recordId = Guid.NewGuid();
        var fileBytes = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };

        var stream = CreateTestArchiveWithFiles(
            schemaXml: @"<entities><entity name=""account"" displayname=""Account""><fields>
                <field name=""accountid"" type=""guid"" displayname=""ID"" primaryKey=""true"" />
                <field name=""cr_document"" type=""file"" displayname=""Document"" />
            </fields></entity></entities>",
            dataXml: $@"<entities><entity name=""account""><records>
                <record id=""{recordId}"">
                    <field name=""cr_document"" value=""files/account/{recordId}_cr_document.bin"" type=""file"" filename=""report.pdf"" mimetype=""application/pdf"" />
                </record>
            </records><m2mrelationships /></entity></entities>",
            files: new Dictionary<string, byte[]>
            {
                { $"files/account/{recordId}_cr_document.bin", fileBytes }
            }
        );

        var schemaReader = new CmtSchemaReader();
        var reader = new CmtDataReader(schemaReader);

        // Act
        var result = await reader.ReadAsync(stream);

        // Assert — file data populated from ZIP
        result.FileData.Should().ContainKey("account");
        result.FileData["account"].Should().HaveCount(1);
        var file = result.FileData["account"][0];
        file.RecordId.Should().Be(recordId);
        file.FieldName.Should().Be("cr_document");
        file.FileName.Should().Be("report.pdf");
        file.MimeType.Should().Be("application/pdf");
        file.Data.Should().Equal(fileBytes);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReadAsync_NoFilesDirectory_FileDataEmpty()
    {
        var stream = CreateTestArchive(
            schemaXml: @"<entities><entity name=""account"" displayname=""Account""><fields><field name=""name"" type=""string"" displayname=""Name"" /></fields></entity></entities>",
            dataXml: @"<entities><entity name=""account""><records><record id=""11111111-1111-1111-1111-111111111111""><field name=""name"" value=""Test"" /></record></records><m2mrelationships /></entity></entities>"
        );

        var schemaReader = new CmtSchemaReader();
        var reader = new CmtDataReader(schemaReader);

        var result = await reader.ReadAsync(stream);

        result.FileData.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReadAsync_FileColumnData_StripsFileColumnMarkersFromEntityAttributes()
    {
        // Arrange — file column fields should not remain as FileColumnValue in entity attributes
        // after reading, because they would leak into Dataverse requests during import
        var recordId = Guid.NewGuid();
        var fileBytes = new byte[] { 0x01, 0x02 };

        var stream = CreateTestArchiveWithFiles(
            schemaXml: @"<entities><entity name=""account"" displayname=""Account""><fields>
                <field name=""accountid"" type=""guid"" displayname=""ID"" primaryKey=""true"" />
                <field name=""cr_document"" type=""file"" displayname=""Document"" />
            </fields></entity></entities>",
            dataXml: $@"<entities><entity name=""account""><records>
                <record id=""{recordId}"">
                    <field name=""cr_document"" value=""files/account/{recordId}_cr_document.bin"" type=""file"" filename=""doc.pdf"" mimetype=""application/pdf"" />
                </record>
            </records><m2mrelationships /></entity></entities>",
            files: new Dictionary<string, byte[]>
            {
                { $"files/account/{recordId}_cr_document.bin", fileBytes }
            }
        );

        var schemaReader = new CmtSchemaReader();
        var reader = new CmtDataReader(schemaReader);

        // Act
        var result = await reader.ReadAsync(stream);

        // Assert — FileColumnValue markers stripped from entity attributes
        var record = result.EntityData["account"].First();
        record.Contains("cr_document").Should().BeFalse(
            "file column markers must be stripped so they don't leak into Dataverse import requests");

        // File data should still be in FileData collection
        result.FileData["account"].Should().HaveCount(1);
    }

    private static MemoryStream CreateTestArchive(string schemaXml, string dataXml)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var schemaEntry = archive.CreateEntry("data_schema.xml");
            using (var writer = new StreamWriter(schemaEntry.Open()))
            {
                writer.Write(schemaXml);
            }

            var dataEntry = archive.CreateEntry("data.xml");
            using (var writer = new StreamWriter(dataEntry.Open()))
            {
                writer.Write(dataXml);
            }
        }

        stream.Position = 0;
        return stream;
    }

    private static MemoryStream CreateTestArchiveWithFiles(string schemaXml, string dataXml, Dictionary<string, byte[]> files)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var schemaEntry = archive.CreateEntry("data_schema.xml");
            using (var writer = new StreamWriter(schemaEntry.Open()))
            {
                writer.Write(schemaXml);
            }

            var dataEntry = archive.CreateEntry("data.xml");
            using (var writer = new StreamWriter(dataEntry.Open()))
            {
                writer.Write(dataXml);
            }

            foreach (var (path, data) in files)
            {
                var fileEntry = archive.CreateEntry(path);
                using var fileStream = fileEntry.Open();
                fileStream.Write(data, 0, data.Length);
            }
        }

        stream.Position = 0;
        return stream;
    }
}
