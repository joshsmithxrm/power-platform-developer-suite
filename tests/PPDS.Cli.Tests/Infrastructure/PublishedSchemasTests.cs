using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Xrm.Sdk.Metadata;
using PPDS.Cli.CsvLoader;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Services.Plugins;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure;

/// <summary>
/// #1747: the schemas' <c>$id</c> and the <c>$schema</c> value the CLI writes name the schema at the CLI
/// release tag, not the newest file on <c>main</c>; files that name the old <c>main</c> URL are still read.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PublishedSchemasTests
{
    private const string OldPluginRegistrationUrl =
        "https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/main/schemas/plugin-registration.schema.json";

    private const string OldCsvMappingUrl =
        "https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/main/schemas/csv-mapping.schema.json";

    [Theory]
    [InlineData("plugin-registration.schema.json", PublishedSchemas.PluginRegistrationUrl)]
    [InlineData("csv-mapping.schema.json", PublishedSchemas.CsvMappingUrl)]
    public void SchemaFileId_IsTheUrlTheCliWrites(string fileName, string expectedUrl)
    {
        var path = Path.Combine(PathHelpers.RepoRoot(), "schemas", fileName);
        using var document = JsonDocument.Parse(File.ReadAllText(path));

        Assert.Equal(expectedUrl, document.RootElement.GetProperty("$id").GetString());
    }

    [Fact]
    public void ReleaseTag_IsTheLatestDatedCliChangelogVersion()
    {
        var changelog = File.ReadAllLines(Path.Combine(PathHelpers.RepoRoot(), "src", "PPDS.Cli", "CHANGELOG.md"));
        var heading = new Regex(@"^## \[(?<version>\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?)\] - \d{4}-\d{2}-\d{2}\s*$");
        var latest = changelog.Select(line => heading.Match(line)).First(match => match.Success).Groups["version"].Value;

        Assert.True(
            PublishedSchemas.ReleaseTag == "Cli-v" + latest,
            $"PublishedSchemas.ReleaseTag is '{PublishedSchemas.ReleaseTag}' but the latest dated heading in src/PPDS.Cli/CHANGELOG.md is " +
            $"'{latest}'. A commit that dates a CLI release must set ReleaseTag to 'Cli-v{latest}' and the \"$id\" of both files under " +
            "schemas/ to match, so the release tag serves schemas whose $id is the URL they are served at.");
    }

    [Theory]
    [InlineData(PublishedSchemas.PluginRegistrationUrl, "plugin-registration.schema.json")]
    [InlineData(PublishedSchemas.CsvMappingUrl, "csv-mapping.schema.json")]
    public void SchemaUrls_AreAtTheReleaseTag(string url, string fileName)
    {
        Assert.Equal(
            $"https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/{PublishedSchemas.ReleaseTag}/schemas/{fileName}",
            url);
        Assert.DoesNotContain("/main/", url);
        Assert.Equal(PublishedSchemas.CsvMappingUrl, CsvMappingSchema.SchemaUrl);
        Assert.Equal(PublishedSchemas.CsvMappingUrl, CsvMappingConfig.SchemaUrl);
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
    public async Task GeneratedMappingFile_NamesTheSchemaAtTheReleaseTag()
    {
        var csv = Path.Combine(Path.GetTempPath(), $"ppds-mapping-{Guid.NewGuid():N}.csv");
        await File.WriteAllTextAsync(csv, "Name\nContoso\n");
        try
        {
            var config = await new MappingGenerator().GenerateAsync(csv, new EntityMetadata { LogicalName = "account" });

            Assert.Equal(PublishedSchemas.CsvMappingUrl, config.Schema);
        }
        finally
        {
            File.Delete(csv);
        }
    }
}
