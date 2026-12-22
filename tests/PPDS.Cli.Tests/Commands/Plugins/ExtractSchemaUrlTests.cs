using System.CommandLine;
using System.Text.Json;
using PPDS.Cli.Commands.Plugins;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tests.Infrastructure;
using PPDS.Cli.Tests.Plugins;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Plugins;

/// <summary>
/// #1747: <c>plugins extract</c> writes the registration schema of the output's format major as <c>$schema</c>,
/// on a first extract, with <c>--overwrite</c>, in JSON output and when merging into a file that names the old
/// <c>main</c>-branch URL (that file is still read and merged). The output validates against that schema.
/// Runs the real command against a plugin assembly compiled at test time; no Dataverse connection.
/// </summary>
// The command writes status and errors to the process console, so the class swaps Console.Out/Error.
[Collection(nameof(ConsoleCaptureCollection))]
[Trait("Category", "Unit")]
public sealed class ExtractSchemaUrlTests : IDisposable
{
    private const string OldMainUrl =
        "https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/main/schemas/plugin-registration.schema.json";

    private static string ExistingFileWithOldUrl(string? version) => $$"""
        {"$schema":"{{OldMainUrl}}",{{(version == null ? "" : $"\"version\":\"{version}\",")}}"assemblies":[{"name":"Contoso.SchemaPlugins","type":"Assembly",
        "path":"Contoso.SchemaPlugins.dll","solution":"ContosoSolution","types":[{"typeName":"Contoso.Plugins.AccountPlugin",
        "steps":[{"message":"Update","entity":"account","stage":"PostOperation"}]}]}]}
        """;

    private readonly string _scratch = Path.Combine(Path.GetTempPath(), $"ppds-extract-schema-{Guid.NewGuid():N}");

    public ExtractSchemaUrlTests() => Directory.CreateDirectory(_scratch);

    public void Dispose()
    {
        try { Directory.Delete(_scratch, recursive: true); } catch { /* best effort */ }
    }

    // "force" and "merge" start from an existing file that names the old URL. A null existing version is a file
    // without a version, and a null requested version is a run without --registration-version.
    [Theory]
    [InlineData("first", null, null, "2.0")]
    [InlineData("first", null, "1.0", "1.0")]
    [InlineData("first", null, "2.0", "2.0")]
    [InlineData("force", "1.0", null, "1.0")]
    [InlineData("force", "2.0", null, "2.0")]
    [InlineData("force", null, null, "1.0")]
    [InlineData("force", "2.0", "1.0", "1.0")]
    [InlineData("force", "1.0", "2.0", "2.0")]
    [InlineData("merge", "1.0", null, "1.0")]
    [InlineData("merge", null, null, "1.0")]
    [InlineData("merge", "2.0", null, "2.0")]
    [InlineData("merge", "1.0", "2.0", "2.0")]
    [InlineData("merge", null, "2.0", "2.0")]
    [InlineData("merge", "2.0", "1.0", "1.0")]
    [InlineData("json", null, null, "2.0")]
    [InlineData("json", "2.0", null, "2.0")]
    [InlineData("stdout", null, null, "2.0")]
    [InlineData("stdout", null, "2.0", "2.0")]
    public async Task Extract_WritesAndMatchesTheSchemaOfTheOutputMajor(
        string path, string? existingVersion, string? requestedVersion, string outputVersion)
    {
        var dll = CompileDll();
        var output = Path.Combine(_scratch, "registrations.json");
        if (path is "force" or "merge" || existingVersion != null) await File.WriteAllTextAsync(output, ExistingFileWithOldUrl(existingVersion));
        List<string> args = ["--input", dll, "--output", output];
        if (path == "force") args.Add("--overwrite");
        if (path is "json" or "stdout") args.AddRange(["--output-format", "json"]);
        if (path == "stdout") args.Add("--stdout");
        if (requestedVersion != null) args.AddRange(["--registration-version", requestedVersion]);

        var (exit, stdout, stderr) = await InvokeAsync([.. args]);

        Assert.True(exit == 0, stderr + stdout);
        using var document = JsonDocument.Parse(path == "stdout" ? stdout : await File.ReadAllTextAsync(output));
        var root = path == "stdout" ? document.RootElement.GetProperty("data") : document.RootElement;
        var (url, schemaFile) = outputVersion == "2.0"
            ? (PublishedSchemas.PluginRegistrationV2Url, PublishedSchemaFiles.PluginRegistrationV2)
            : (PublishedSchemas.PluginRegistrationV1Url, PublishedSchemaFiles.PluginRegistrationV1);
        Assert.Equal(outputVersion, root.GetProperty("version").GetString());
        Assert.Equal(url, root.GetProperty("$schema").GetString());
        PublishedSchemaFiles.AssertValid(schemaFile, root.GetRawText());
        PublishedSchemaFiles.AssertValid(PublishedSchemaFiles.PluginRegistrationRoot, root.GetRawText());
        if (path == "merge") Assert.Contains("Merging with existing configuration", stderr);
        var isNew = existingVersion == null && requestedVersion == null && path is not ("force" or "merge");
        Assert.Equal(isNew, stderr.Contains("To keep them as they are in Dataverse, use --registration-version 1.0.", StringComparison.Ordinal));
        if (path == "merge" && existingVersion != "2.0" && requestedVersion == null)
        {
            // The 1.x file was read: its deployment setting survived the merge.
            Assert.Equal("ContosoSolution", root.GetProperty("assemblies")[0].GetProperty("solution").GetString());
        }
    }

    // The output format never decides what happens to the file (#1707): only --stdout does.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extract_WritesTheSameFileInEveryFormat_AndNoneWithStdout(bool force)
    {
        var dll = CompileDll();
        var output = Path.Combine(_scratch, "registrations.json");
        var existing = ExistingFileWithOldUrl("1.0");
        string[] args = force ? ["--input", dll, "--output", output, "--overwrite"] : ["--input", dll, "--output", output];

        await File.WriteAllTextAsync(output, existing);
        var text = await InvokeAsync(args);
        Assert.Equal((0, ""), (text.Exit, text.Stdout));
        var written = WithoutTime(await File.ReadAllTextAsync(output));
        Assert.Equal(!force, written.Contains("ContosoSolution", StringComparison.Ordinal));

        await File.WriteAllTextAsync(output, existing);
        var json = await InvokeAsync([.. args, "--output-format", "json"]);
        Assert.Equal(0, json.Exit);
        Assert.Equal(written, WithoutTime(await File.ReadAllTextAsync(output)));
        using var document = JsonDocument.Parse(json.Stdout);
        var data = document.RootElement.GetProperty("data");
        Assert.Equal(output, data.GetProperty("path").GetString());
        Assert.Equal((1, 1), (data.GetProperty("typeCount").GetInt32(), data.GetProperty("stepCount").GetInt32()));

        await File.WriteAllTextAsync(output, existing);
        var printed = await InvokeAsync([.. args, "--stdout"]);
        Assert.Equal((0, written), (printed.Exit, WithoutTime(printed.Stdout)));
        Assert.Equal(existing, await File.ReadAllTextAsync(output));
    }

    // Extraction reads one assembly, so a merge must not remove the others the file describes.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Extract_MergingIntoAFileWithOtherAssemblies_KeepsThem(bool fileHasTheExtractedOne)
    {
        var dll = CompileDll();
        var output = Path.Combine(_scratch, "registrations.json");
        static string Other(string name) => $$"""
            {"name":"{{name}}","type":"Assembly","path":"../{{name}}.dll","solution":"{{name}}Solution","note":"mine","types":[{"typeName":"{{name}}.Plugin",
            "steps":[{"message":"Create","entity":"contact","stage":"PreOperation","executionOrder":7}]}]}
            """;
        var extracted = fileHasTheExtractedOne
            ? """{"name":"Contoso.SchemaPlugins","type":"Assembly","path":"old.dll","solution":"ContosoSolution","types":[]},"""
            : "";
        await File.WriteAllTextAsync(output, $$"""{"version":"1.0","assemblies":[{{Other("First")}},{{extracted}}{{Other("Last")}}]}""");

        var (exit, stdout, stderr) = await InvokeAsync(["--input", dll, "--output", output, "--output-format", "json"]);

        Assert.True(exit == 0, stderr + stdout);
        using var file = JsonDocument.Parse(await File.ReadAllTextAsync(output));
        var assemblies = file.RootElement.GetProperty("assemblies").EnumerateArray().ToDictionary(a => a.GetProperty("name").GetString()!);
        string[] order = fileHasTheExtractedOne ? ["First", "Contoso.SchemaPlugins", "Last"] : ["First", "Last", "Contoso.SchemaPlugins"];
        Assert.Equal(order, file.RootElement.GetProperty("assemblies").EnumerateArray().Select(a => a.GetProperty("name").GetString()));
        Assert.Equal("Contoso.SchemaPlugins.dll", assemblies["Contoso.SchemaPlugins"].GetProperty("path").GetString());
        Assert.Single(assemblies["Contoso.SchemaPlugins"].GetProperty("types").EnumerateArray());
        foreach (var name in new[] { "First", "Last" })
        {
            Assert.Equal(($"../{name}.dll", $"{name}Solution", "mine"), (assemblies[name].GetProperty("path").GetString(),
                assemblies[name].GetProperty("solution").GetString(), assemblies[name].GetProperty("note").GetString()));
            var step = assemblies[name].GetProperty("types")[0].GetProperty("steps")[0];
            Assert.Equal(("contact", 7), (step.GetProperty("entity").GetString(), step.GetProperty("executionOrder").GetInt32()));
        }

        using var result = JsonDocument.Parse(stdout);
        Assert.Equal(["First", "Last"], result.RootElement.GetProperty("data").GetProperty("keptAssemblies").EnumerateArray().Select(a => a.GetString()));
    }

    // deploy and clean read the Custom APIs at the root of the file, and extraction never writes there.
    [Fact]
    public async Task Extract_Merging_KeepsTheRootCustomApis()
    {
        var output = Path.Combine(_scratch, "registrations.json");
        await File.WriteAllTextAsync(output, """
            {"version":"1.0","assemblies":[],"customApis":[{"uniqueName":"contoso_Approve","displayName":"Approve","pluginTypeName":"Other.Plugin"}]}
            """);

        var (exit, stdout, stderr) = await InvokeAsync(["--input", CompileDll(), "--output", output]);

        Assert.True(exit == 0, stderr + stdout);
        using var file = JsonDocument.Parse(await File.ReadAllTextAsync(output));
        var api = Assert.Single(file.RootElement.GetProperty("customApis").EnumerateArray());
        Assert.Equal(("contoso_Approve", "Approve", "Other.Plugin"), (api.GetProperty("uniqueName").GetString(),
            api.GetProperty("displayName").GetString(), api.GetProperty("pluginTypeName").GetString()));
    }

    [Theory]
    [InlineData("1.0", "2.0", true, true)]
    [InlineData("1.0", "1.0", true, false)]
    [InlineData("2.0", "2.0", true, false)]
    [InlineData("1.0", "2.0", false, false)]
    public async Task Extract_ChangingTheVersion_SaysWhatItMeansForTheKeptAssemblies(string from, string to, bool other, bool says)
    {
        var output = Path.Combine(_scratch, "registrations.json");
        var kept = other ? """{"name":"Other","type":"Assembly","path":"o.dll","types":[]}""" : "";
        await File.WriteAllTextAsync(output, $$"""{"version":"{{from}}","assemblies":[{{kept}}]}""");

        var (exit, stdout, stderr) = await InvokeAsync(["--input", CompileDll(), "--output", output, "--registration-version", to]);

        Assert.True(exit == 0, stderr + stdout);
        Assert.Equal(says, stderr.Contains("the next deploy also resets values left out for: Other"));
    }

    // The deploy refuses a name that is in the file twice, and only the entry extraction does not write can go for good.
    [Theory]
    [InlineData(null, """{"assemblies":[],"customApis":[API]}""", "at the root", "the one at the root")]
    [InlineData("json", """{"assemblies":[],"customApis":[API]}""", "at the root", "the one at the root")]
    [InlineData(null, """{"assemblies":[{"name":"Other","type":"Assembly","path":"o.dll","types":[],"customApis":[API]}]}""", "under Other", "the one under Other")]
    [InlineData(null, """{"assemblies":[{"name":"Contoso.SchemaPlugins","type":"Assembly","path":"c.dll","types":[],"customApis":[API]}]}""", null, null)]
    public async Task Extract_ThatRepeatsACustomApiOfTheFile_SaysWhichOneToDelete(string? format, string existing, string? where, string? delete)
    {
        var output = Path.Combine(_scratch, "registrations.json");
        await File.WriteAllTextAsync(output, existing.Replace("API", """{"uniqueName":"contoso_approve","displayName":"Approve","pluginTypeName":"Contoso.Plugins.AccountPlugin"}"""));
        var dll = CompileDll(classAttribute: """[CustomApi(UniqueName = "contoso_Approve", DisplayName = "Approve")]""");

        var (exit, stdout, stderr) = await InvokeAsync(["--input", dll, "--output", output, .. format == null ? Array.Empty<string>() : ["--output-format", format]]);

        Assert.True(exit == 0, stderr + stdout);
        if (where == null)
            Assert.DoesNotContain("is in the file", stderr);
        else
            Assert.Contains($"is in the file 2 times: {where} and under Contoso.SchemaPlugins. plugins deploy refuses that. " +
                $"Delete {delete}; extract writes the one under Contoso.SchemaPlugins again.", stderr);
        Assert.DoesNotContain("is in the file", stdout);
    }

    private static string WithoutTime(string json)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        Assert.True(root.Remove("generatedAt"));
        return root.ToJsonString();
    }

    [Fact]
    public async Task ToolsPluginList_ExtractRequiresForceToReplaceOldFile()
    {
        var dll = CompileDll();
        var output = Path.Combine(_scratch, "registrations.json");
        const string existing = """{"assemblies":[{"name":"Contoso.SchemaPlugins","plugins":[]}]}""";
        await File.WriteAllTextAsync(output, existing);

        var (exit, _, stderr) = await InvokeAsync(["--input", dll, "--output", output]);
        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains("--overwrite", stderr);
        Assert.Equal(existing, await File.ReadAllTextAsync(output));

        var forced = await InvokeAsync(["--input", dll, "--output", output, "--overwrite"]);
        Assert.Equal(0, forced.Exit);
        using var result = JsonDocument.Parse(await File.ReadAllTextAsync(output));
        var assembly = Assert.Single(result.RootElement.GetProperty("assemblies").EnumerateArray());
        Assert.Single(assembly.GetProperty("types").EnumerateArray());
        Assert.False(assembly.TryGetProperty("plugins", out _));
    }

    // #1666: a file that says nothing about its version cannot keep it.
    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"version":"3.0","assemblies":[]}""")]
    [InlineData("""{"version":2,"assemblies":[]}""")]
    public async Task Overwrite_OfAFileWithoutAKnownVersion_WritesANewFile(string existing)
    {
        var output = Path.Combine(_scratch, "registrations.json");
        await File.WriteAllTextAsync(output, existing);

        var (exit, _, stderr) = await InvokeAsync(["--input", CompileDll(), "--output", output, "--overwrite"]);

        Assert.True(exit == 0, stderr);
        Assert.Contains("New registration file, version 2.0", stderr);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(output));
        Assert.Equal("2.0", document.RootElement.GetProperty("version").GetString());
    }

    [Fact]
    public async Task Overwrite_ReadsTheVersionLikeAMerge()
    {
        var output = Path.Combine(_scratch, "registrations.json");
        await File.WriteAllTextAsync(output, """{"version":"1.0","Version":"2.0","assemblies":[]}""");

        var (exit, _, stderr) = await InvokeAsync(["--input", CompileDll(), "--output", output, "--overwrite"]);

        Assert.True(exit == 0, stderr);
        Assert.DoesNotContain("New registration file", stderr);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(output));
        Assert.Equal("2.0", document.RootElement.GetProperty("version").GetString());
    }

    // An attribute property set to null in the plugin source is written as null, not left out.
    [Theory]
    [InlineData("1.0", PublishedSchemaFiles.PluginRegistrationV1)]
    [InlineData("2.0", PublishedSchemaFiles.PluginRegistrationV2)]
    public async Task Extract_StepAttributeWithExplicitNulls_WritesNullsTheSchemasAccept(string version, string majorSchema)
    {
        var dll = CompileDll(", SecondaryEntityLogicalName = null, StepId = null");
        var output = Path.Combine(_scratch, "registrations.json");

        var (exit, stdout, stderr) = await InvokeAsync(
            ["--input", dll, "--output", output, "--registration-version", version]);

        Assert.True(exit == 0, stderr + stdout);
        var json = await File.ReadAllTextAsync(output);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(version, document.RootElement.GetProperty("version").GetString());
        var type = Assert.Single(document.RootElement.GetProperty("assemblies")[0].GetProperty("types").EnumerateArray());
        var step = Assert.Single(type.GetProperty("steps").EnumerateArray());
        Assert.Equal("Update", step.GetProperty("message").GetString());
        foreach (var property in new[] { "secondaryEntity", "stepId" })
        {
            Assert.True(step.TryGetProperty(property, out var value), $"'{property}' is not written.\n{json}");
            Assert.Equal(JsonValueKind.Null, value.ValueKind);
        }
        PublishedSchemaFiles.AssertValid(majorSchema, json);
        PublishedSchemaFiles.AssertValid(PublishedSchemaFiles.PluginRegistrationRoot, json);
    }

    [Theory]
    [InlineData("3.0", null)]
    [InlineData("1.0", "3.0")]
    public async Task Extract_UnknownVersion_IsRefusedAndLeavesTheFileUnchanged(string existingVersion, string? requestedVersion)
    {
        var dll = CompileDll();
        var output = Path.Combine(_scratch, "registrations.json");
        var existing = ExistingFileWithOldUrl(existingVersion);
        await File.WriteAllTextAsync(output, existing);
        List<string> args = ["--input", dll, "--output", output];
        if (requestedVersion != null) args.AddRange(["--registration-version", requestedVersion]);

        var (exit, stdout, stderr) = await InvokeAsync([.. args]);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains(
            "Unsupported registration version. Use 1.0 for legacy deployment or 2.0 for nonsecret reconciliation.",
            stderr + stdout);
        Assert.Equal(existing, await File.ReadAllTextAsync(output));
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> InvokeAsync(string[] args)
    {
        var parse = ExtractCommand.Create().Parse(args);
        Assert.Empty(parse.Errors);
        var previousOut = Console.Out;
        var previousError = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var exit = await parse.InvokeAsync();
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }

    // The extra arguments are C# source appended to the step attribute's argument list.
    private string CompileDll(string extraStepArguments = "", string classAttribute = "")
    {
        // Not included in the package, so the fixture writes the compiled assembly into the scratch directory.
        PluginPackageTestFixture.Create(_scratch, "unused.nupkg", "Unused", new TestPackageAssembly(
            "Contoso.SchemaPlugins",
            "Contoso.SchemaPlugins.dll",
            $$"""
            using System;
            using Microsoft.Xrm.Sdk;
            using PPDS.Plugins;
            namespace Contoso.Plugins
            {
                [PluginStep(Message = "Update", EntityLogicalName = "account", Stage = PluginStage.PostOperation{{extraStepArguments}})]
                {{classAttribute}}
                public sealed class AccountPlugin : IPlugin
                {
                    public void Execute(IServiceProvider serviceProvider) { }
                }
            }
            """,
            ReferencesSdk: true,
            ReferencesPpdsPlugins: true,
            IncludeInPackage: false));
        File.Copy(typeof(PPDS.Plugins.PluginStepAttribute).Assembly.Location, Path.Combine(_scratch, "PPDS.Plugins.dll"), overwrite: true);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "TestAssets", "Microsoft.Xrm.Sdk.net462.dll"),
            Path.Combine(_scratch, "Microsoft.Xrm.Sdk.dll"), overwrite: true);
        return Path.Combine(_scratch, "Contoso.SchemaPlugins.dll");
    }
}
