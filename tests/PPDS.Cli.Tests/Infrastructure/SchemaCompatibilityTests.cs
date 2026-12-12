using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using PPDS.Cli.CsvLoader;
using PPDS.Cli.Services.Plugins;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure;

/// <summary>
/// Compatibility of the published schemas under docs/VERSIONING.md 3.7 and 3.8 (#1747). The documents in this
/// class are frozen examples of the file formats, written by hand for these tests. Never edit or remove one.
/// Add a new document when a format gains a value. A change that makes one of them fail to load or to validate
/// is not additive. They guard only the values they contain.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SchemaCompatibilityTests
{
    // The form that releases before the major schemas wrote, with the root URL and version 1.0.
    private const string Registration10RootSchema = """
        {
          "$schema": "https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/main/schemas/plugin-registration.schema.json",
          "version": "1.0",
          "generatedAt": "2026-01-15T09:30:00Z",
          "assemblies": [
            {
              "name": "Contoso.Plugins",
              "type": "Assembly",
              "path": "bin/Contoso.Plugins.dll",
              "solution": "ContosoSolution",
              "allTypeNames": ["Contoso.Plugins.AccountPlugin"],
              "types": [
                {
                  "typeName": "Contoso.Plugins.AccountPlugin",
                  "steps": [
                    {
                      "name": "Account update",
                      "message": "Update",
                      "entity": "account",
                      "stage": "PostOperation",
                      "mode": "Asynchronous",
                      "executionOrder": 1,
                      "filteringAttributes": "name,telephone1",
                      "unsecureConfiguration": "region=emea",
                      "deployment": "ServerOnly",
                      "runAsUser": "CallingUser",
                      "description": "Copies the account name",
                      "asyncAutoDelete": true,
                      "stepId": "account-update",
                      "images": [
                        {
                          "name": "PreImage",
                          "imageType": "PreImage",
                          "attributes": "name",
                          "entityAlias": "PreImage"
                        }
                      ]
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

    private const string Registration10NoSchema = """
        {
          "version": "1.0",
          "teamNote": "version 1.0 allows additional properties",
          "assemblies": [
            {
              "name": "Contoso.Plugins",
              "type": "Nuget",
              "packagePath": "bin/Contoso.Plugins.1.0.0.nupkg",
              "packageContentSha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
              "solution": "ContosoSolution",
              "types": [
                {
                  "typeName": "Contoso.Plugins.AccountPlugin",
                  "steps": [
                    { "message": "Update", "entity": "account", "stage": "PreValidation" }
                  ]
                }
              ]
            }
          ]
        }
        """;

    private const string RegistrationNoVersionRootSchema = """
        {
          "$schema": "https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/main/schemas/plugin-registration.schema.json",
          "assemblies": [
            {
              "name": "Contoso.Plugins",
              "types": [
                {
                  "typeName": "Contoso.Plugins.AccountPlugin",
                  "steps": [
                    { "message": "Update", "entity": "account", "stage": "PreOperation", "mode": "Synchronous" }
                  ]
                }
              ]
            }
          ]
        }
        """;

    private const string RegistrationNoVersionNoSchema = """
        {
          "assemblies": [
            {
              "name": "Contoso.Plugins",
              "types": [
                {
                  "typeName": "Contoso.Plugins.AccountPlugin",
                  "steps": [
                    { "message": "Update", "entity": "account", "stage": "PostOperation" }
                  ]
                }
              ]
            }
          ]
        }
        """;

    private const string Registration20RootSchema = """
        {
          "$schema": "https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/main/schemas/plugin-registration.schema.json",
          "version": "2.0",
          "generatedAt": "2026-01-15T09:30:00Z",
          "assemblies": [
            {
              "name": "Contoso.Plugins",
              "type": "Assembly",
              "path": "bin/Contoso.Plugins.dll",
              "solution": "ContosoSolution",
              "allTypeNames": ["Contoso.Plugins.AccountPlugin"],
              "types": [
                {
                  "typeName": "Contoso.Plugins.AccountPlugin",
                  "steps": [
                    {
                      "message": "Update",
                      "entity": "account",
                      "stage": "PostOperation",
                      "mode": "Asynchronous",
                      "executionOrder": 10,
                      "filteringAttributes": "name",
                      "unsecureConfiguration": null,
                      "deployment": "Both",
                      "asyncAutoDelete": false,
                      "canBeBypassed": false,
                      "canUseReadOnlyConnection": true,
                      "invocationSource": "Child",
                      "enabled": true,
                      "resetFields": ["description"],
                      "images": [
                        {
                          "name": "Image",
                          "imageType": "Both",
                          "attributes": "name",
                          "messagePropertyName": "Target",
                          "resetFields": ["description"]
                        }
                      ]
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

    private const string Registration20NoSchema = """
        {
          "version": "2.0",
          "assemblies": [
            {
              "name": "Contoso.Plugins",
              "types": [
                {
                  "typeName": "Contoso.Plugins.AccountPlugin",
                  "steps": [
                    { "message": "Update", "entity": "account", "stage": "PostOperation", "images": [] }
                  ]
                }
              ]
            }
          ]
        }
        """;

    // "plugins extract" writes null for a step attribute property that the plugin source sets to null.
    private const string Registration10Nulls = """
        {
          "$schema": "https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/main/schemas/v1/plugin-registration.schema.json",
          "version": "1.0",
          "assemblies": [
            {
              "name": "Contoso.Plugins",
              "types": [
                {
                  "typeName": "Contoso.Plugins.AccountPlugin",
                  "steps": [
                    {
                      "message": "Update",
                      "entity": "account",
                      "secondaryEntity": null,
                      "stage": "PostOperation",
                      "stepId": null
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

    private const string Registration20Nulls = """
        {
          "$schema": "https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/main/schemas/v2/plugin-registration.schema.json",
          "version": "2.0",
          "assemblies": [
            {
              "name": "Contoso.Plugins",
              "types": [
                {
                  "typeName": "Contoso.Plugins.AccountPlugin",
                  "steps": [
                    {
                      "message": "Update",
                      "entity": "account",
                      "secondaryEntity": null,
                      "stage": "PostOperation",
                      "stepId": null
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

    // The form that releases before the major schemas wrote, with the root URL and version 1.0.
    private const string Mapping10RootSchema = """
        {
          "$schema": "https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/main/schemas/csv-mapping.schema.json",
          "version": "1.0",
          "entity": "account",
          "generatedAt": "2026-01-15T09:30:00Z",
          "columns": {
            "Name": {
              "field": "name",
              "skip": false,
              "_status": "auto-matched",
              "_note": "Remove this entry if auto-match is correct",
              "_csvSample": ["Contoso"]
            },
            "Contact": {
              "field": "primarycontactid",
              "lookup": {
                "entity": "contact",
                "matchBy": "field",
                "keyField": "fullname",
                "_options": ["matchBy: 'guid' - CSV values must be GUIDs"]
              }
            },
            "Industry": {
              "field": "industrycode",
              "optionsetMap": { "Accounting": 1 },
              "_optionsetValues": { "Accounting": 1, "Consulting": 7 }
            },
            "Opened": { "field": "createdon", "dateFormat": "MM/dd/yyyy" },
            "Unused": { "skip": true, "_status": "needs-configuration", "_similarAttributes": ["name"] }
          },
          "defaults": { "statecode": 0, "description": "Imported" }
        }
        """;

    private const string Mapping10NoSchema = """
        {
          "version": "1.0",
          "entity": "account",
          "columns": {
            "Name": { "field": "name" },
            "Contact": { "field": "primarycontactid", "lookup": { "entity": "contact", "matchBy": "field", "keyField": "fullname" } }
          }
        }
        """;

    // Unset values as null, the way "data load --generate-mapping" writes them. Written by hand from the mapping
    // model, the generator and the serializer options, whose source is the same at Cli-v1.4.2. It is not the
    // output of a run of that release.
    private const string Mapping10NullsRootSchema = """
        {
          "$schema": "https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/main/schemas/csv-mapping.schema.json",
          "version": "1.0",
          "entity": "account",
          "generatedAt": "2026-01-15T09:30:00Z",
          "columns": {
            "Name": {
              "field": "name",
              "skip": false,
              "lookup": null,
              "dateFormat": null,
              "optionsetMap": null,
              "_status": "auto-matched",
              "_note": "Remove this entry if auto-match is correct",
              "_csvSample": null,
              "_optionsetValues": null,
              "_similarAttributes": null
            },
            "Contact": {
              "field": "primarycontactid",
              "skip": false,
              "lookup": {
                "entity": "contact",
                "matchBy": "guid",
                "keyField": null,
                "_options": ["matchBy: 'guid' - CSV values must be GUIDs"]
              },
              "dateFormat": null,
              "optionsetMap": null,
              "_status": "needs-configuration",
              "_note": "Lookup field - configure resolution below",
              "_csvSample": ["Ana Example"],
              "_optionsetValues": null,
              "_similarAttributes": null
            },
            "Industry": {
              "field": "industrycode",
              "skip": false,
              "lookup": null,
              "dateFormat": null,
              "optionsetMap": null,
              "_status": "auto-matched",
              "_note": "OptionSet field - add optionsetMap if CSV has labels instead of values",
              "_csvSample": ["Accounting"],
              "_optionsetValues": { "Accounting": 1, "Consulting": 7 },
              "_similarAttributes": null
            },
            "Unmatched": {
              "field": null,
              "skip": false,
              "lookup": null,
              "dateFormat": null,
              "optionsetMap": null,
              "_status": "needs-configuration",
              "_note": "No matching attribute found. Set 'field' to map to an attribute, or set 'skip: true' to ignore this column.",
              "_csvSample": ["x"],
              "_optionsetValues": null,
              "_similarAttributes": ["name"]
            }
          },
          "defaults": null
        }
        """;

    // The CLI reads a newer minor of major 1 with a warning, so the v1 schema accepts it too.
    private const string Mapping11 = """
        {
          "version": "1.1",
          "entity": "account",
          "columns": {
            "Name": { "field": "name", "addedInAMinor": true },
            "Contact": { "field": "primarycontactid", "lookup": { "entity": "contact", "matchBy": "field", "keyField": "fullname" } }
          }
        }
        """;

    private static string Frozen(string name) => name switch
    {
        nameof(Registration10RootSchema) => Registration10RootSchema,
        nameof(Registration10NoSchema) => Registration10NoSchema,
        nameof(RegistrationNoVersionRootSchema) => RegistrationNoVersionRootSchema,
        nameof(RegistrationNoVersionNoSchema) => RegistrationNoVersionNoSchema,
        nameof(Registration20RootSchema) => Registration20RootSchema,
        nameof(Registration20NoSchema) => Registration20NoSchema,
        nameof(Registration10Nulls) => Registration10Nulls,
        nameof(Registration20Nulls) => Registration20Nulls,
        nameof(Mapping10RootSchema) => Mapping10RootSchema,
        nameof(Mapping10NoSchema) => Mapping10NoSchema,
        nameof(Mapping10NullsRootSchema) => Mapping10NullsRootSchema,
        nameof(Mapping11) => Mapping11,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "No frozen document has this name.")
    };

    [Theory]
    [InlineData(nameof(Registration10RootSchema), "1.0", PublishedSchemaFiles.PluginRegistrationV1)]
    [InlineData(nameof(Registration10NoSchema), "1.0", PublishedSchemaFiles.PluginRegistrationV1)]
    [InlineData(nameof(RegistrationNoVersionRootSchema), "1.0", PublishedSchemaFiles.PluginRegistrationV1)]
    [InlineData(nameof(RegistrationNoVersionNoSchema), "1.0", PublishedSchemaFiles.PluginRegistrationV1)]
    [InlineData(nameof(Registration20RootSchema), "2.0", PublishedSchemaFiles.PluginRegistrationV2)]
    [InlineData(nameof(Registration20NoSchema), "2.0", PublishedSchemaFiles.PluginRegistrationV2)]
    [InlineData(nameof(Registration10Nulls), "1.0", PublishedSchemaFiles.PluginRegistrationV1)]
    [InlineData(nameof(Registration20Nulls), "2.0", PublishedSchemaFiles.PluginRegistrationV2)]
    public void FrozenRegistrationFile_LoadsAndValidatesAgainstItsMajorAndTheRoot(string name, string version, string majorSchema)
    {
        var json = Frozen(name);

        var config = PluginRegistrationJson.Deserialize(json);

        Assert.Equal(version, config.Version);
        var assembly = Assert.Single(config.Assemblies);
        Assert.Equal("Contoso.Plugins", assembly.Name);
        Assert.Equal("Update", Assert.Single(Assert.Single(assembly.Types).Steps).Message);
        PublishedSchemaFiles.AssertValid(majorSchema, json);
        PublishedSchemaFiles.AssertValid(PublishedSchemaFiles.PluginRegistrationRoot, json);
    }

    [Theory]
    [InlineData(nameof(Mapping10RootSchema), "1.0")]
    [InlineData(nameof(Mapping10NoSchema), "1.0")]
    [InlineData(nameof(Mapping10NullsRootSchema), "1.0")]
    [InlineData(nameof(Mapping11), "1.1")]
    public void FrozenMappingFile_LoadsAndValidatesAgainstItsMajorAndTheRoot(string name, string version)
    {
        var json = Frozen(name);

        var config = JsonSerializer.Deserialize<CsvMappingConfig>(json)!;
        CsvMappingSchema.ValidateVersion(config.Version);

        Assert.Equal(version, config.Version);
        Assert.Equal("name", config.Columns["Name"].Field);
        Assert.Equal("contact", config.Columns["Contact"].Lookup!.Entity);
        PublishedSchemaFiles.AssertValid(PublishedSchemaFiles.CsvMappingV1, json);
        PublishedSchemaFiles.AssertValid(PublishedSchemaFiles.CsvMappingRoot, json);
    }

    [Theory]
    [InlineData(nameof(Registration20RootSchema), PublishedSchemaFiles.PluginRegistrationV1, "/version enum ")]
    [InlineData(nameof(Registration20NoSchema), PublishedSchemaFiles.PluginRegistrationV1, "/version enum ")]
    [InlineData(nameof(Registration10RootSchema), PublishedSchemaFiles.PluginRegistrationV2, "/version enum ")]
    [InlineData(nameof(Registration10NoSchema), PublishedSchemaFiles.PluginRegistrationV2, "/version enum ")]
    [InlineData(nameof(RegistrationNoVersionRootSchema), PublishedSchemaFiles.PluginRegistrationV2, " required ")]
    [InlineData(nameof(RegistrationNoVersionNoSchema), PublishedSchemaFiles.PluginRegistrationV2, " required ")]
    public void RegistrationFileOfAnotherMajor_IsRefusedForItsVersion(string name, string schemaFile, string expectedError) =>
        PublishedSchemaFiles.AssertInvalid(schemaFile, Frozen(name), expectedError);

    [Fact]
    public void MappingFileOfAnotherMajor_IsRefusedForItsVersionByTheSchemaAndTheCli()
    {
        var json = Change(Mapping10NoSchema, "\"version\": \"1.0\"", "\"version\": \"2.0\"");

        PublishedSchemaFiles.AssertInvalid(PublishedSchemaFiles.CsvMappingV1, json, "/version pattern ");
        Assert.Throws<SchemaVersionException>(() =>
            CsvMappingSchema.ValidateVersion(JsonSerializer.Deserialize<CsvMappingConfig>(json)!.Version));
    }

    // The changed value is only constrained inside a $defs subtree, so a validator that skipped the references
    // would accept every one of these documents.
    [Theory]
    [InlineData(nameof(Registration10RootSchema), PublishedSchemaFiles.PluginRegistrationRoot)]
    [InlineData(nameof(Registration10RootSchema), PublishedSchemaFiles.PluginRegistrationV1)]
    [InlineData(nameof(Registration20RootSchema), PublishedSchemaFiles.PluginRegistrationRoot)]
    [InlineData(nameof(Registration20RootSchema), PublishedSchemaFiles.PluginRegistrationV2)]
    public void RegistrationFileWithAnInvalidStage_IsRefusedAtTheStage(string name, string schemaFile) =>
        PublishedSchemaFiles.AssertInvalid(
            schemaFile,
            Change(Frozen(name), "\"stage\": \"PostOperation\"", "\"stage\": \"DuringOperation\""),
            "/assemblies/0/types/0/steps/0/stage enum ");

    // A step's secondaryEntity and stepId accept null and text only, and its message and entity still refuse null.
    [Theory]
    [InlineData("\"secondaryEntity\": null", "\"secondaryEntity\": 5", "secondaryEntity")]
    [InlineData("\"secondaryEntity\": null", "\"secondaryEntity\": [\"contact\"]", "secondaryEntity")]
    [InlineData("\"stepId\": null", "\"stepId\": 5", "stepId")]
    [InlineData("\"stepId\": null", "\"stepId\": false", "stepId")]
    [InlineData("\"message\": \"Update\"", "\"message\": null", "message")]
    [InlineData("\"entity\": \"account\"", "\"entity\": null", "entity")]
    public void RegistrationStepWithAValueOfTheWrongType_IsRefusedByTheMajorAndTheRoot(
        string oldValue, string newValue, string property)
    {
        var expectedError = $"/assemblies/0/types/0/steps/0/{property} type ";
        var version1 = Change(Registration10Nulls, oldValue, newValue);
        var version2 = Change(Registration20Nulls, oldValue, newValue);

        PublishedSchemaFiles.AssertInvalid(PublishedSchemaFiles.PluginRegistrationV1, version1, expectedError);
        PublishedSchemaFiles.AssertInvalid(PublishedSchemaFiles.PluginRegistrationRoot, version1, expectedError);
        PublishedSchemaFiles.AssertInvalid(PublishedSchemaFiles.PluginRegistrationV2, version2, expectedError);
        PublishedSchemaFiles.AssertInvalid(PublishedSchemaFiles.PluginRegistrationRoot, version2, expectedError);
    }

    [Theory]
    [InlineData(PublishedSchemaFiles.CsvMappingRoot)]
    [InlineData(PublishedSchemaFiles.CsvMappingV1)]
    public void MappingFileWithAnInvalidLookup_IsRefusedAtTheLookup(string schemaFile) =>
        PublishedSchemaFiles.AssertInvalid(
            schemaFile,
            Change(Mapping10RootSchema, "\"matchBy\": \"field\"", "\"matchBy\": \"guess\""),
            "/columns/Contact/lookup/matchBy enum ");

    // Null is accepted only where the CLI writes it, and a value of another type is still refused there.
    [Theory]
    [InlineData("\"version\": \"1.0\"", "\"version\": null", "/version type ")]
    [InlineData("\"Name\": { \"field\": \"name\" }", "\"Name\": null", "/columns/Name type ")]
    [InlineData("\"field\": \"name\"", "\"field\": 5", "/columns/Name/field type ")]
    [InlineData("\"field\": \"name\"", "\"field\": \"name\", \"skip\": null", "/columns/Name/skip type ")]
    [InlineData("\"field\": \"name\"", "\"field\": \"name\", \"_csvSample\": [null]", "/columns/Name/_csvSample/0 type ")]
    [InlineData("\"field\": \"name\"", "\"field\": \"name\", \"optionsetMap\": { \"A\": null }", "/columns/Name/optionsetMap/A type ")]
    [InlineData("\"entity\": \"contact\"", "\"entity\": null", "/columns/Contact/lookup/entity type ")]
    [InlineData("\"entity\": \"contact\", ", "", "/columns/Contact/lookup required ")]
    [InlineData("\"matchBy\": \"field\"", "\"matchBy\": null", "/columns/Contact/lookup/matchBy type ")]
    [InlineData("\"keyField\": \"fullname\"", "\"keyField\": 5", "/columns/Contact/lookup/keyField type ")]
    [InlineData(
        "\"lookup\": { \"entity\": \"contact\", \"matchBy\": \"field\", \"keyField\": \"fullname\" }",
        "\"lookup\": \"contact\"",
        "/columns/Contact/lookup type ")]
    public void MalformedMappingFile_IsRefusedByTheMajorAndTheRoot(string oldValue, string newValue, string expectedError)
    {
        var json = Change(Mapping10NoSchema, oldValue, newValue);

        PublishedSchemaFiles.AssertInvalid(PublishedSchemaFiles.CsvMappingV1, json, expectedError);
        PublishedSchemaFiles.AssertInvalid(PublishedSchemaFiles.CsvMappingRoot, json, expectedError);
    }

    [Fact]
    public void RegistrationV2Schema_DefaultsTheVersionToItsOwnMajor()
    {
        var schema = JsonNode.Parse(File.ReadAllText(PublishedSchemaFiles.PathOf(PublishedSchemaFiles.PluginRegistrationV2)))!;

        Assert.Equal("2.0", schema["properties"]!["version"]!["default"]!.GetValue<string>());
        Assert.Equal("2.0", schema["allOf"]![0]!["then"]!["properties"]!["version"]!["default"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(PublishedSchemaFiles.PluginRegistrationRoot)]
    [InlineData(PublishedSchemaFiles.PluginRegistrationV2)]
    public void Registration20FileWithAnUnknownStepProperty_IsRefusedAtTheStep(string schemaFile) =>
        PublishedSchemaFiles.AssertInvalid(
            schemaFile,
            Change(Registration20RootSchema, "\"message\": \"Update\"", "\"message\": \"Update\", \"unknownProperty\": true"),
            "/assemblies/0/types/0/steps/0");

    private static string Change(string json, string oldValue, string newValue)
    {
        Assert.Contains(oldValue, json);
        return json.Replace(oldValue, newValue, StringComparison.Ordinal);
    }
}

/// <summary>
/// The schema files under <c>schemas/</c> and their offline draft-07 evaluation. Each evaluation registers only the
/// schema under test and never fetches, so a reference to another document fails the test.
/// </summary>
internal static class PublishedSchemaFiles
{
    internal const string PluginRegistrationRoot = "plugin-registration.schema.json";
    internal const string PluginRegistrationV1 = "v1/plugin-registration.schema.json";
    internal const string PluginRegistrationV2 = "v2/plugin-registration.schema.json";
    internal const string CsvMappingRoot = "csv-mapping.schema.json";
    internal const string CsvMappingV1 = "v1/csv-mapping.schema.json";

    internal static string PathOf(string schemaFile) =>
        Path.Combine([PathHelpers.RepoRoot(), "schemas", .. schemaFile.Split('/')]);

    internal static string IdOf(string schemaFile) =>
        JsonNode.Parse(File.ReadAllText(PathOf(schemaFile)))!["$id"]!.GetValue<string>();

    internal static void AssertValid(string schemaFile, string json)
    {
        var errors = Evaluate(schemaFile, json);
        Assert.True(errors.Count == 0, $"{schemaFile} refused the document.\n{string.Join("\n", errors)}\n{json}");
    }

    /// <param name="schemaFile">Schema file, relative to <c>schemas/</c>.</param>
    /// <param name="json">Document to evaluate.</param>
    /// <param name="expectedError">Start of one expected error, as instance location, keyword and message.</param>
    internal static void AssertInvalid(string schemaFile, string json, string expectedError)
    {
        var errors = Evaluate(schemaFile, json);
        Assert.True(
            errors.Any(error => error.StartsWith(expectedError, StringComparison.Ordinal)),
            $"{schemaFile} did not report '{expectedError}'.\n{string.Join("\n", errors)}\n{json}");
    }

    private static List<string> Evaluate(string schemaFile, string json)
    {
        var options = new EvaluationOptions { EvaluateAs = SpecVersion.Draft7, OutputFormat = OutputFormat.List };
        options.SchemaRegistry.Fetch = delegate { return null; };
        var schema = JsonSchema.FromText(File.ReadAllText(PathOf(schemaFile)));
        options.SchemaRegistry.Register(new Uri(IdOf(schemaFile)), schema);

        var results = schema.Evaluate(JsonNode.Parse(json), options);
        if (results.IsValid) return [];

        return results.Details.Append(results)
            .Where(node => !node.IsValid && node.Errors is not null)
            .SelectMany(node => node.Errors!.Select(error => $"{node.InstanceLocation} {error.Key} {error.Value}"))
            .DefaultIfEmpty("The document is invalid and the validator reported no error.")
            .ToList();
    }
}
