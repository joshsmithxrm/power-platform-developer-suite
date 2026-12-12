using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Xrm.Sdk.Metadata;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.CsvLoader;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Services.Plugins;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure;

/// <summary>
/// #1747: the major schemas' <c>$id</c> and the <c>$schema</c> value the CLI writes are the URL on <c>main</c> that
/// serves the schema of the file's format major. Files that name the old root URL are still read.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PublishedSchemasTests
{
    private const string MainSchemasUrl =
        "https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/main/schemas/";

    private const string OldPluginRegistrationUrl = MainSchemasUrl + "plugin-registration.schema.json";

    private const string OldCsvMappingUrl = MainSchemasUrl + "csv-mapping.schema.json";

    // Parts that would tie a URL to one CLI release.
    private static readonly string[] ReleaseSpecificParts = ["Cli-v", "refs/tags"];

    [Theory]
    [InlineData(PublishedSchemaFiles.PluginRegistrationV1, PublishedSchemas.PluginRegistrationV1Url)]
    [InlineData(PublishedSchemaFiles.PluginRegistrationV2, PublishedSchemas.PluginRegistrationV2Url)]
    [InlineData(PublishedSchemaFiles.CsvMappingV1, PublishedSchemas.CsvMappingV1Url)]
    public void SchemaFileId_IsTheUrlTheCliWrites(string schemaFile, string expectedUrl)
    {
        Assert.Equal(expectedUrl, PublishedSchemaFiles.IdOf(schemaFile));
    }

    [Theory]
    [InlineData(PublishedSchemas.PluginRegistrationV1Url, "v1", "plugin-registration.schema.json")]
    [InlineData(PublishedSchemas.PluginRegistrationV2Url, "v2", "plugin-registration.schema.json")]
    [InlineData(PublishedSchemas.CsvMappingV1Url, "v1", "csv-mapping.schema.json")]
    public void SchemaUrls_AreTheMajorSchemasOnMain(string url, string folder, string fileName)
    {
        Assert.Equal(MainSchemasUrl + folder + "/" + fileName, url);
        foreach (var part in ReleaseSpecificParts) Assert.DoesNotContain(part, url, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(@"\d+\.\d+", url);

        // Raw URLs are case-sensitive and some file systems are not, so compare the names as the directory lists them.
        var schemas = Path.Combine(PathHelpers.RepoRoot(), "schemas");
        Assert.Contains(folder, Directory.GetDirectories(schemas).Select(path => Path.GetFileName(path)));
        Assert.Contains(fileName, Directory.GetFiles(Path.Combine(schemas, folder)).Select(path => Path.GetFileName(path)));
    }

    [Theory]
    [InlineData(PublishedSchemaFiles.PluginRegistrationRoot, OldPluginRegistrationUrl)]
    [InlineData(PublishedSchemaFiles.CsvMappingRoot, OldCsvMappingUrl)]
    public void RootSchemaFileId_IsStillTheUrlEarlierReleasesWrote(string schemaFile, string expectedUrl)
    {
        Assert.Equal(expectedUrl, PublishedSchemaFiles.IdOf(schemaFile));
    }

    [Fact]
    public void MappingSchemaUrl_IsTheSchemaOfTheCurrentMajor()
    {
        var major = CsvMappingSchema.ParseVersion(CsvMappingSchema.CurrentVersion).Major;

        Assert.Equal(CsvMappingSchema.SchemaUrl, $"{MainSchemasUrl}v{major}/csv-mapping.schema.json");
        Assert.Equal(PublishedSchemas.CsvMappingV1Url, CsvMappingSchema.SchemaUrl);
        Assert.Equal(PublishedSchemas.CsvMappingV1Url, CsvMappingConfig.SchemaUrl);
    }

    [Fact]
    public void RegistrationFileNamingTheOldMainUrl_IsStillRead()
    {
        var json = $$"""
            {"$schema":"{{OldPluginRegistrationUrl}}","version":"1.0","assemblies":[{"name":"Contoso.Plugins","type":"Assembly",
            "path":"Contoso.Plugins.dll","types":[{"typeName":"Contoso.Plugins.AccountPlugin","steps":[{"message":"Update",
            "entity":"account","stage":"PostOperation"}]}]}]}
            """;

        var config = PluginRegistrationJson.Deserialize(json);

        Assert.Equal(OldPluginRegistrationUrl, config.Schema);
        Assert.Equal("Contoso.Plugins", Assert.Single(config.Assemblies).Name);
    }

    [Fact]
    public void MappingFileNamingTheOldMainUrl_IsStillRead()
    {
        var json = "{\"$schema\":\"" + OldCsvMappingUrl +
            "\",\"version\":\"1.0\",\"entity\":\"account\",\"columns\":{\"Name\":{\"field\":\"name\"}}}";

        var config = JsonSerializer.Deserialize<CsvMappingConfig>(json)!;
        CsvMappingSchema.ValidateVersion(config.Version);

        Assert.Equal(OldCsvMappingUrl, config.Schema);
        Assert.Equal("name", config.Columns["Name"].Field);
    }

    [Fact]
    public async Task GeneratedMappingFile_NamesAndMatchesTheV1Schema()
    {
        var csv = Path.Combine(Path.GetTempPath(), $"ppds-mapping-{Guid.NewGuid():N}.csv");
        await File.WriteAllTextAsync(csv, "name,primarycontactid,description,Unmatched\nContoso,Ana Example,,x\n");
        try
        {
            var config = await new MappingGenerator().GenerateAsync(csv, AccountMetadata());

            Assert.Equal(PublishedSchemas.CsvMappingV1Url, config.Schema);
            Assert.Equal("name", config.Columns["name"].Field);
            Assert.Equal("contact", config.Columns["primarycontactid"].Lookup!.Entity);
            Assert.Null(config.Columns["Unmatched"].Field);

            // The command writes an unset value as null, and both schemas accept the file as written.
            var written = JsonSerializer.Serialize(config, LoadCommandJsonOptions());
            var document = JsonNode.Parse(written)!;
            var columns = document["columns"]!;
            AssertWrittenAsNull(document, "defaults");
            AssertWrittenAsNull(
                columns["name"]!, "lookup", "dateFormat", "optionsetMap", "_optionsetValues", "_similarAttributes");
            AssertWrittenAsNull(columns["primarycontactid"]!["lookup"]!, "keyField");
            AssertWrittenAsNull(columns["description"]!, "_csvSample");
            AssertWrittenAsNull(
                columns["Unmatched"]!, "field", "lookup", "dateFormat", "optionsetMap", "_optionsetValues");
            PublishedSchemaFiles.AssertValid(PublishedSchemaFiles.CsvMappingV1, written);
            PublishedSchemaFiles.AssertValid(PublishedSchemaFiles.CsvMappingRoot, written);

            // The same file stays valid when the unset values are left out.
            var json = JsonSerializer.Serialize(
                config, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
            PublishedSchemaFiles.AssertValid(PublishedSchemaFiles.CsvMappingV1, json);
            PublishedSchemaFiles.AssertValid(PublishedSchemaFiles.CsvMappingRoot, json);
        }
        finally
        {
            File.Delete(csv);
        }
    }

    // The instance that "data load --generate-mapping" serializes with, so a change to it reaches this test.
    private static JsonSerializerOptions LoadCommandJsonOptions()
    {
        var field = typeof(LoadCommand).GetField("JsonOptions", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);
        return Assert.IsType<JsonSerializerOptions>(field.GetValue(null));
    }

    private static void AssertWrittenAsNull(JsonNode node, params string[] properties)
    {
        foreach (var property in properties)
        {
            Assert.True(node.AsObject().TryGetPropertyValue(property, out var value), $"'{property}' is not written.");
            Assert.True(value is null, $"'{property}' is not null.");
        }
    }

    private static EntityMetadata AccountMetadata()
    {
        AttributeMetadata[] attributes =
        [
            new StringAttributeMetadata { LogicalName = "name" },
            new StringAttributeMetadata { LogicalName = "description" },
            new LookupAttributeMetadata { LogicalName = "primarycontactid", Targets = ["contact"] }
        ];
        // The SDK exposes these as read-only and fills them from a service response.
        foreach (var attribute in attributes)
        {
            typeof(AttributeMetadata).GetProperty(nameof(AttributeMetadata.IsValidForCreate))!.SetValue(attribute, true);
            typeof(AttributeMetadata).GetProperty(nameof(AttributeMetadata.IsValidForUpdate))!.SetValue(attribute, true);
        }
        var entity = new EntityMetadata { LogicalName = "account" };
        typeof(EntityMetadata).GetProperty(nameof(EntityMetadata.Attributes))!.SetValue(entity, attributes);
        return entity;
    }
}
