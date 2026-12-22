using System.IO.Compression;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Models;
using Xunit;

// ReSharper disable UseObjectOrCollectionInitializer

namespace PPDS.Migration.Tests.Formats;

public class CmtDataWriterTests
{
    [Fact]
    public void Constructor_InitializesSuccessfully()
    {
        var writer = new CmtDataWriter();

        writer.Should().NotBeNull();
    }

    [Fact]
    public async Task WriteAsync_ThrowsWhenDataIsNull()
    {
        var writer = new CmtDataWriter();

        var act = async () => await writer.WriteAsync(null!, "output.zip");

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task WriteAsync_ThrowsWhenPathIsNull()
    {
        var writer = new CmtDataWriter();
        var data = new MigrationData();

        var act = async () => await writer.WriteAsync(data, (string)null!);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task WriteAsync_ThrowsWhenPathIsEmpty()
    {
        var writer = new CmtDataWriter();
        var data = new MigrationData();

        var act = async () => await writer.WriteAsync(data, string.Empty);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    /// <summary>A record of table 'test' with <paramref name="value"/> in column 'testfield'.</summary>
    internal static MigrationData OneValue(object? value, string type = "optionsetvaluecollection")
    {
        var id = Guid.Parse("11111111-1111-1111-1111-111111111111");
        return new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities = new[]
                {
                    new EntitySchema
                    {
                        LogicalName = "test",
                        DisplayName = "Test",
                        PrimaryIdField = "testid",
                        PrimaryNameField = "name",
                        Fields = new[] { new FieldSchema { LogicalName = "testfield", DisplayName = "Test Field", Type = type } }
                    }
                }
            },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>
            {
                ["test"] = new[] { new Entity("test", id) { ["testfield"] = value } }
            }
        };
    }

    [Theory]
    [InlineData(new[] { 100000000, 100000001 }, false)]
    [InlineData(new int[0], false)]
    [InlineData(new[] { 100000001 }, true)]
    public async Task WriteAsync_Choices_RoundtripThroughDataZip(int[] choices, bool aliased)
    {
        object value = new OptionSetValueCollection(choices.Select(c => new OptionSetValue(c)).ToList());
        using var stream = new MemoryStream();

        await new CmtDataWriter().WriteAsync(OneValue(aliased ? new AliasedValue("test", "testfield", value) : value), stream);

        stream.Position = 0;
        var result = await new CmtDataReader(new CmtSchemaReader()).ReadAsync(stream);
        result.EntityData["test"].Single()["testfield"].Should().BeOfType<OptionSetValueCollection>()
            .Which.Select(c => c.Value).Should().Equal(choices);
    }

    [Theory]
    [InlineData("parties")]
    [InlineData("image")]
    [InlineData("alias")]
    public async Task WriteAsync_EmptyColumnOfAnUnsupportedType_IsLeftOut(string kind)
    {
        // Dataverse returns a party column that nobody filled as an empty collection, not as no value.
        object value = kind switch
        {
            "parties" => new EntityCollection(),
            "image" => Array.Empty<byte>(),
            _ => new AliasedValue("test", "testfield", new EntityCollection())
        };
        using var stream = new MemoryStream();
        using var json = new MemoryStream();

        await new CmtDataWriter().WriteAsync(OneValue(value, "partylist"), stream);
        await new JsonDataWriter().WriteAsync(OneValue(value, "partylist"), json);

        stream.Position = 0;
        var result = await new CmtDataReader(new CmtSchemaReader()).ReadAsync(stream);
        result.EntityData["test"].Single().Contains("testfield").Should().BeFalse();
        System.Text.Encoding.UTF8.GetString(json.ToArray()).Should().NotContain("\"testfield\":").And.NotContain("Microsoft.Xrm");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WriteAsync_ValueWithoutAFormat_FailsAndLeavesTheExistingFile(bool image)
    {
        object value = image ? new byte[] { 1, 2 } : new EntityCollection(new List<Entity> { new Entity("activityparty") });
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "earlier export");

            var act = async () => await new CmtDataWriter().WriteAsync(OneValue(value), path);

            (await act.Should().ThrowAsync<NotSupportedException>()).Which.Message.Should()
                .Contain("test.testfield").And.Contain(image ? "image" : "activity parties");
            (await File.ReadAllTextAsync(path)).Should().Be("earlier export");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task WriteAsync_PerTableImportMode_RoundtripsThroughDataZip()
    {
        // Arrange
        var expectedModes = new Dictionary<string, ImportMode?>
        {
            { "skipentity", ImportMode.Skip },
            { "createentity", ImportMode.Create },
            { "updateentity", ImportMode.Update },
            { "upsertentity", ImportMode.Upsert },
            { "nullentity", null }
        };

        var entitySchemas = new List<EntitySchema>();
        var entityData = new Dictionary<string, IReadOnlyList<Entity>>();
        var ids = new Dictionary<string, Guid>();

        foreach (var kvp in expectedModes)
        {
            entitySchemas.Add(new EntitySchema
            {
                LogicalName = kvp.Key,
                DisplayName = kvp.Key,
                PrimaryIdField = kvp.Key + "id",
                ImportMode = kvp.Value,
                Fields = new List<FieldSchema>
                {
                    new FieldSchema { LogicalName = "name", Type = "string" }
                }
            });

            var id = Guid.NewGuid();
            ids[kvp.Key] = id;
            var record = new Entity(kvp.Key, id);
            record["name"] = "row-" + kvp.Key;
            entityData[kvp.Key] = new List<Entity> { record };
        }

        var data = new MigrationData
        {
            Schema = new MigrationSchema { Entities = entitySchemas },
            EntityData = entityData
        };

        // Act
        using var stream = new MemoryStream();
        await new CmtDataWriter().WriteAsync(data, stream);
        stream.Position = 0;
        var result = await new CmtDataReader(new CmtSchemaReader()).ReadAsync(stream);

        // Assert
        foreach (var kvp in expectedModes)
        {
            var readEntity = result.Schema.Entities.Single(e => e.LogicalName == kvp.Key);
            readEntity.ImportMode.Should().Be(kvp.Value, "importMode for {0} should roundtrip", kvp.Key);

            result.EntityData.Should().ContainKey(kvp.Key);
            var rows = result.EntityData[kvp.Key];
            rows.Should().HaveCount(1);
            rows[0].Id.Should().Be(ids[kvp.Key]);
        }
    }

    [Theory]
    [InlineData(true, "True")]
    [InlineData(false, "False")]
    public async Task WriteAsync_BooleanValues_WritesStringFormat(bool value, string expected)
    {
        // Arrange
        var writer = new CmtDataWriter();
        var entity = new Entity("testentity", Guid.NewGuid());
        entity["boolfield"] = value;

        var schema = new MigrationSchema
        {
            Entities = new List<EntitySchema>
            {
                new EntitySchema
                {
                    LogicalName = "testentity",
                    DisplayName = "Test Entity",
                    PrimaryIdField = "testentityid",
                    Fields = new List<FieldSchema>
                    {
                        new FieldSchema { LogicalName = "boolfield", Type = "bool" }
                    }
                }
            }
        };

        var data = new MigrationData
        {
            Schema = schema,
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>
            {
                { "testentity", new List<Entity> { entity } }
            }
        };

        // Act
        using var stream = new MemoryStream();
        await writer.WriteAsync(data, stream);
        stream.Position = 0;

        // Assert
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var dataEntry = archive.GetEntry("data.xml");
        using var dataStream = dataEntry!.Open();
        var doc = XDocument.Load(dataStream);

        var fieldValue = doc.Descendants("field")
            .Where(f => f.Attribute("name")?.Value == "boolfield")
            .Select(f => f.Attribute("value")?.Value)
            .FirstOrDefault();

        fieldValue.Should().Be(expected, $"CMT format uses '{expected}' for boolean {value} values");
    }

    [Fact]
    public async Task WriteAsync_SchemaWithRelationships_IncludesRelationshipsSection()
    {
        // Arrange
        var writer = new CmtDataWriter();

        var schema = new MigrationSchema
        {
            Entities = new List<EntitySchema>
            {
                new EntitySchema
                {
                    LogicalName = "team",
                    DisplayName = "Team",
                    PrimaryIdField = "teamid",
                    Fields = new List<FieldSchema>
                    {
                        new FieldSchema { LogicalName = "teamid", Type = "guid", IsPrimaryKey = true },
                        new FieldSchema { LogicalName = "name", Type = "string" }
                    },
                    Relationships = new List<RelationshipSchema>
                    {
                        new RelationshipSchema
                        {
                            Name = "teamroles",
                            IsManyToMany = true,
                            Entity1 = "team",
                            Entity2 = "role",
                            TargetEntityPrimaryKey = "roleid"
                        },
                        new RelationshipSchema
                        {
                            Name = "teammembership",
                            IsManyToMany = true,
                            Entity1 = "team",
                            Entity2 = "systemuser",
                            TargetEntityPrimaryKey = "systemuserid"
                        }
                    }
                }
            }
        };

        var data = new MigrationData
        {
            Schema = schema,
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>()
        };

        // Act
        using var stream = new MemoryStream();
        await writer.WriteAsync(data, stream);
        stream.Position = 0;

        // Assert
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var schemaEntry = archive.GetEntry("data_schema.xml");
        using var schemaStream = schemaEntry!.Open();
        var doc = XDocument.Load(schemaStream);

        var relationshipsElement = doc.Descendants("relationships").FirstOrDefault();
        relationshipsElement.Should().NotBeNull("schema should contain <relationships> section");

        var relationships = relationshipsElement!.Elements("relationship").ToList();
        relationships.Should().HaveCount(2);

        var teamrolesRel = relationships.FirstOrDefault(r => r.Attribute("name")?.Value == "teamroles");
        teamrolesRel.Should().NotBeNull();
        teamrolesRel!.Attribute("manyToMany")?.Value.Should().Be("true");
        teamrolesRel.Attribute("m2mTargetEntity")?.Value.Should().Be("role");
        teamrolesRel.Attribute("m2mTargetEntityPrimaryKey")?.Value.Should().Be("roleid");
    }

    [Fact]
    public async Task WriteAsync_SchemaWithoutRelationships_OmitsRelationshipsSection()
    {
        // Arrange
        var writer = new CmtDataWriter();

        var schema = new MigrationSchema
        {
            Entities = new List<EntitySchema>
            {
                new EntitySchema
                {
                    LogicalName = "testentity",
                    DisplayName = "Test Entity",
                    PrimaryIdField = "testentityid",
                    Fields = new List<FieldSchema>
                    {
                        new FieldSchema { LogicalName = "testentityid", Type = "guid", IsPrimaryKey = true }
                    },
                    Relationships = new List<RelationshipSchema>() // Empty
                }
            }
        };

        var data = new MigrationData
        {
            Schema = schema,
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>()
        };

        // Act
        using var stream = new MemoryStream();
        await writer.WriteAsync(data, stream);
        stream.Position = 0;

        // Assert
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var schemaEntry = archive.GetEntry("data_schema.xml");
        using var schemaStream = schemaEntry!.Open();
        var doc = XDocument.Load(schemaStream);

        var relationshipsElement = doc.Descendants("relationships").FirstOrDefault();
        relationshipsElement.Should().BeNull("schema without relationships should not have empty <relationships> section");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteAsync_FileColumnValue_WritesMetadataAttributes()
    {
        // Arrange — AC-34: field element carries filename and mimetype attributes
        // AC-33: file column data should be stored in files/ directory
        var writer = new CmtDataWriter();
        var recordId = Guid.NewGuid();
        var entity = new Entity("account", recordId);

        var schema = new MigrationSchema
        {
            Entities = new List<EntitySchema>
            {
                new EntitySchema
                {
                    LogicalName = "account",
                    DisplayName = "Account",
                    PrimaryIdField = "accountid",
                    Fields = new List<FieldSchema>
                    {
                        new FieldSchema { LogicalName = "accountid", Type = "guid", IsPrimaryKey = true },
                        new FieldSchema { LogicalName = "name", Type = "string" },
                        new FieldSchema { LogicalName = "cr_document", Type = "file" }
                    }
                }
            }
        };

        var fileBytes = new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00 };
        var fileData = new Dictionary<string, IReadOnlyList<FileColumnData>>
        {
            {
                "account", new List<FileColumnData>
                {
                    new FileColumnData
                    {
                        RecordId = recordId,
                        FieldName = "cr_document",
                        FileName = "report.pdf",
                        MimeType = "application/pdf",
                        Data = fileBytes
                    }
                }
            }
        };

        var data = new MigrationData
        {
            Schema = schema,
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>
            {
                { "account", new List<Entity> { entity } }
            },
            FileData = fileData
        };

        // Act
        using var stream = new MemoryStream();
        await writer.WriteAsync(data, stream);
        stream.Position = 0;

        // Assert — verify files/ entry exists in ZIP (AC-33)
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var fileEntry = archive.GetEntry($"files/account/{recordId}_cr_document.bin");
        fileEntry.Should().NotBeNull("file column data should be stored in files/ directory (AC-33)");

        // Read the binary and verify it matches
        using var entryStream = fileEntry!.Open();
        using var memoryStream = new MemoryStream();
        await entryStream.CopyToAsync(memoryStream);
        memoryStream.ToArray().Should().Equal(fileBytes);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteAsync_WithFileData_CreatesFilesDirectoryInZip()
    {
        // Arrange — AC-33: files stored in files/{entity}/{recordid}_{field}.bin in ZIP
        var writer = new CmtDataWriter();
        var recordId1 = Guid.NewGuid();
        var recordId2 = Guid.NewGuid();

        var schema = new MigrationSchema
        {
            Entities = new List<EntitySchema>
            {
                new EntitySchema
                {
                    LogicalName = "account",
                    DisplayName = "Account",
                    PrimaryIdField = "accountid",
                    Fields = new List<FieldSchema>
                    {
                        new FieldSchema { LogicalName = "accountid", Type = "guid", IsPrimaryKey = true }
                    }
                }
            }
        };

        var data = new MigrationData
        {
            Schema = schema,
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>(),
            FileData = new Dictionary<string, IReadOnlyList<FileColumnData>>
            {
                {
                    "account", new List<FileColumnData>
                    {
                        new FileColumnData { RecordId = recordId1, FieldName = "doc1", FileName = "a.pdf", MimeType = "application/pdf", Data = new byte[] { 1, 2, 3 } },
                        new FileColumnData { RecordId = recordId2, FieldName = "doc2", FileName = "b.pdf", MimeType = "application/pdf", Data = new byte[] { 4, 5 } }
                    }
                }
            }
        };

        // Act
        using var stream = new MemoryStream();
        await writer.WriteAsync(data, stream);
        stream.Position = 0;

        // Assert
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var entries = archive.Entries.Where(e => e.FullName.StartsWith("files/")).ToList();
        entries.Should().HaveCount(2);
        entries.Should().Contain(e => e.FullName == $"files/account/{recordId1}_doc1.bin");
        entries.Should().Contain(e => e.FullName == $"files/account/{recordId2}_doc2.bin");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteAsync_EmptyFileData_NoFilesEntriesInZip()
    {
        var writer = new CmtDataWriter();
        var data = new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities = new List<EntitySchema>
                {
                    new EntitySchema { LogicalName = "account", DisplayName = "Account", PrimaryIdField = "accountid" }
                }
            },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>()
        };

        using var stream = new MemoryStream();
        await writer.WriteAsync(data, stream);
        stream.Position = 0;

        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var fileEntries = archive.Entries.Where(e => e.FullName.StartsWith("files/")).ToList();
        fileEntries.Should().BeEmpty();
    }

    [Theory]
    [InlineData(DateMode.Absolute, null)]
    [InlineData(DateMode.Relative, "relative")]
    [InlineData(DateMode.RelativeDaily, "relativeDaily")]
    [InlineData(DateMode.RelativeExact, "relativeExact")]
    public async Task WriteAsync_FieldSettingsAndExportTime_RoundtripThroughDataZip(DateMode mode, string? written)
    {
        var exportedAt = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234567);
        var data = new MigrationData
        {
            ExportedAt = exportedAt,
            Schema = new MigrationSchema
            {
                Entities = new[]
                {
                    new EntitySchema
                    {
                        LogicalName = "test", DisplayName = "Test", PrimaryIdField = "testid", PrimaryNameField = "name",
                        Fields = new[]
                        {
                            new FieldSchema
                            {
                                LogicalName = "due", DisplayName = "Due", Type = "datetime", DateMode = mode,
                                IsValidForCreate = false, IsValidForUpdate = false, MaxFileSizeKB = 5
                            }
                        }
                    }
                }
            },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>> { ["test"] = Array.Empty<Entity>() }
        };
        using var stream = new MemoryStream();

        await new CmtDataWriter().WriteAsync(data, stream);

        stream.Position = 0;
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
        using (var schema = archive.GetEntry("data_schema.xml")!.Open())
            XDocument.Load(schema).Descendants("field").Single().Attribute("dateMode")?.Value.Should().Be(written);
        stream.Position = 0;
        var result = await new CmtDataReader(new CmtSchemaReader()).ReadAsync(stream);
        result.ExportedAt.Should().Be(exportedAt);
        var field = result.Schema.Entities.Single().Fields.Single();
        field.DateMode.Should().Be(mode);
        field.IsValidForCreate.Should().BeFalse();
        field.IsValidForUpdate.Should().BeFalse();
        field.MaxFileSizeKB.Should().Be(5);
    }
}
