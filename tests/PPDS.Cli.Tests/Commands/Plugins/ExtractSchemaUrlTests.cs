using System.CommandLine;
using System.Text.Json;
using PPDS.Cli.Commands.Plugins;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Tests.Plugins;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Plugins;

/// <summary>
/// #1747: <c>plugins extract</c> writes the registration schema at the CLI release tag as <c>$schema</c>,
/// on a first extract, with <c>--force</c>, in JSON output and when merging into a file that a 1.x
/// release wrote with the old <c>main</c>-branch URL (that file is still read and merged).
/// Runs the real command against a plugin assembly compiled at test time; no Dataverse connection.
/// </summary>
// The command writes status and errors to the process console, so the class swaps Console.Out/Error.
[Collection(nameof(ConsoleCaptureCollection))]
[Trait("Category", "Unit")]
public sealed class ExtractSchemaUrlTests : IDisposable
{
    private const string OldMainUrl =
        "https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/main/schemas/plugin-registration.schema.json";

    private static readonly string ExistingFileWithOldUrl = $$"""
        {"$schema":"{{OldMainUrl}}","version":"1.0","assemblies":[{"name":"Contoso.SchemaPlugins","type":"Assembly",
        "path":"Contoso.SchemaPlugins.dll","solution":"ContosoSolution","types":[{"typeName":"Contoso.Plugins.AccountPlugin",
        "steps":[{"message":"Update","entity":"account","stage":"PostOperation"}]}]}]}
        """;

    private readonly string _scratch = Path.Combine(Path.GetTempPath(), $"ppds-extract-schema-{Guid.NewGuid():N}");

    public ExtractSchemaUrlTests() => Directory.CreateDirectory(_scratch);

    public void Dispose()
    {
        try { Directory.Delete(_scratch, recursive: true); } catch { /* best effort */ }
    }

    [Theory]
    [InlineData("first")]
    [InlineData("force")]
    [InlineData("merge")]
    [InlineData("json")]
    public async Task Extract_WritesTheSchemaAtTheReleaseTag(string path)
    {
        var dll = CompileDll();
        var output = Path.Combine(_scratch, "registrations.json");
        if (path is "force" or "merge") await File.WriteAllTextAsync(output, ExistingFileWithOldUrl);
        string[] args = path switch
        {
            "force" => ["--input", dll, "--output", output, "--force"],
            "json" => ["--input", dll, "--output", output, "--output-format", "json"],
            _ => ["--input", dll, "--output", output]
        };

        var (exit, stdout, stderr) = await InvokeAsync(args);

        Assert.True(exit == 0, stderr + stdout);
        using var document = JsonDocument.Parse(path == "json" ? stdout : await File.ReadAllTextAsync(output));
        var root = path == "json" ? document.RootElement.GetProperty("data") : document.RootElement;
        Assert.Equal(PublishedSchemas.PluginRegistrationUrl, root.GetProperty("$schema").GetString());
        if (path == "merge")
        {
            // The 1.x file was read: its deployment setting survived the merge.
            Assert.Contains("Merging with existing configuration", stderr);
            Assert.Equal("ContosoSolution", root.GetProperty("assemblies")[0].GetProperty("solution").GetString());
        }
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

    private string CompileDll()
    {
        // Not included in the package, so the fixture writes the compiled assembly into the scratch directory.
        PluginPackageTestFixture.Create(_scratch, "unused.nupkg", "Unused", new TestPackageAssembly(
            "Contoso.SchemaPlugins",
            "Contoso.SchemaPlugins.dll",
            """
            using System;
            using Microsoft.Xrm.Sdk;
            using PPDS.Plugins;
            namespace Contoso.Plugins
            {
                [PluginStep(Message = "Update", EntityLogicalName = "account", Stage = PluginStage.PostOperation)]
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
