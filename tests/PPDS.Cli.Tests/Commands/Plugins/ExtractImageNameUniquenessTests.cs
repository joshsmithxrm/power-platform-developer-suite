using System.CommandLine;
using System.Text.Json;
using PPDS.Cli.Commands.Plugins;
using PPDS.Cli.Tests.Plugins;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Plugins;

/// <summary>
/// #1753: <c>plugins extract</c> rejects image names that are equal ignoring case on one step on every
/// path (first extract, <c>--overwrite</c>, JSON output, <c>--stdout</c>, merge), with the message deploy and diff give, so it
/// never writes a registration file those commands refuse. Runs the real command against plugin
/// assemblies compiled at test time; no Dataverse connection is involved.
/// </summary>
// The command writes status and errors to the process console, so the class swaps Console.Out/Error.
[Collection(nameof(ConsoleCaptureCollection))]
[Trait("Category", "Unit")]
public sealed class ExtractImageNameUniquenessTests : IDisposable
{
    private const string CollidingImages = """
        [PluginImage(ImageType = PluginImageType.PreImage, Name = "PreImage")]
        [PluginImage(ImageType = PluginImageType.PostImage, Name = "preimage")]
        """;

    private const string DistinctImages = """
        [PluginImage(ImageType = PluginImageType.PreImage, Name = "PreImage")]
        [PluginImage(ImageType = PluginImageType.PostImage, Name = "PostImage")]
        """;

    private const string ExistingFile = """
        {"version":"1.0","assemblies":[{"name":"Contoso.ImagePlugins","type":"Assembly","path":"Contoso.ImagePlugins.dll",
        "types":[{"typeName":"Contoso.Plugins.AccountPlugin","steps":[{"message":"Update","entity":"account",
        "stage":"PostOperation","images":[{"name":"PreImage","imageType":"PreImage"}]}]}]}]}
        """;

    private readonly string _scratch = Path.Combine(Path.GetTempPath(), $"ppds-extract-images-{Guid.NewGuid():N}");

    public ExtractImageNameUniquenessTests() => Directory.CreateDirectory(_scratch);

    public void Dispose()
    {
        try { Directory.Delete(_scratch, recursive: true); } catch { /* best effort */ }
    }

    [Theory]
    [InlineData("first")]
    [InlineData("force")]
    [InlineData("merge")]
    public async Task TextMode_CollidingImageNames_RefusedWithoutWritingTheFile(string path)
    {
        var dll = CompileDll(CollidingImages);
        var output = Path.Combine(_scratch, "registrations.json");
        if (path != "first") await File.WriteAllTextAsync(output, ExistingFile);
        string[] args = path == "force" ? ["--input", dll, "--output", output, "--overwrite"] : ["--input", dll, "--output", output];

        var (exit, stdout, stderr) = await InvokeAsync(args);

        Assert.Equal(3, exit);
        Assert.Equal("", stdout);
        AssertCollisionMessage(stderr);
        if (path == "first") Assert.False(File.Exists(output));
        else Assert.Equal(ExistingFile, await File.ReadAllTextAsync(output));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JsonMode_CollidingImageNames_ReportsTheErrorInsteadOfTheConfiguration(bool existingFile)
    {
        var dll = CompileDll(CollidingImages);
        var output = Path.Combine(_scratch, "registrations.json");
        if (existingFile) await File.WriteAllTextAsync(output, ExistingFile);

        var (exit, stdout, _) = await InvokeAsync(["--input", dll, "--output", output, "--output-format", "json"]);

        Assert.Equal(3, exit);
        using var document = JsonDocument.Parse(stdout);
        Assert.False(document.RootElement.GetProperty("success").GetBoolean());
        var error = document.RootElement.GetProperty("error");
        Assert.Equal("Validation.InvalidValue", error.GetProperty("code").GetString());
        AssertCollisionMessage(error.GetProperty("message").GetString()!);
        Assert.DoesNotContain("\"assemblies\"", stdout);
        if (existingFile) Assert.Equal(ExistingFile, await File.ReadAllTextAsync(output));
        else Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task Package_CollidingImageNames_RefusedOnFirstExtract()
    {
        var nupkg = PluginPackageTestFixture.Create(_scratch, "Contoso.ImagePlugins.1.0.0.nupkg", "Contoso.ImagePlugins",
            Assembly(CollidingImages, includeInPackage: true));
        var output = Path.Combine(_scratch, "registrations.json");

        var (exit, _, stderr) = await InvokeAsync(["--input", nupkg, "--output", output]);

        Assert.Equal(3, exit);
        AssertCollisionMessage(stderr);
        Assert.False(File.Exists(output));
    }

    [Theory]
    [InlineData("first")]
    [InlineData("force")]
    [InlineData("merge")]
    [InlineData("json")]
    [InlineData("stdout")]
    public async Task DistinctImageNames_StillExtract(string path)
    {
        var dll = CompileDll(DistinctImages);
        var output = Path.Combine(_scratch, "registrations.json");
        if (path is "force" or "merge") await File.WriteAllTextAsync(output, ExistingFile);
        string[] args = path switch
        {
            "force" => ["--input", dll, "--output", output, "--overwrite"],
            "json" => ["--input", dll, "--output", output, "--output-format", "json"],
            "stdout" => ["--input", dll, "--output", output, "--stdout"],
            _ => ["--input", dll, "--output", output]
        };

        var (exit, stdout, stderr) = await InvokeAsync(args);

        Assert.True(exit == 0, stderr + stdout);
        var written = path == "stdout" ? stdout : await File.ReadAllTextAsync(output);
        Assert.Contains("\"PreImage\"", written);
        Assert.Contains("\"PostImage\"", written);
    }

    private static void AssertCollisionMessage(string text)
    {
        Assert.Contains("[PluginImage] attributes", text);
        Assert.Contains("equal ignoring case, accents and trailing spaces", text);
        Assert.Contains("'PreImage', 'preimage'", text);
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

    private string CompileDll(string images)
    {
        // Not included in the package, so the fixture writes the compiled assembly into the scratch directory.
        PluginPackageTestFixture.Create(_scratch, "unused.nupkg", "Unused", Assembly(images, includeInPackage: false));
        File.Copy(typeof(PPDS.Plugins.PluginStepAttribute).Assembly.Location, Path.Combine(_scratch, "PPDS.Plugins.dll"), overwrite: true);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "TestAssets", "Microsoft.Xrm.Sdk.net462.dll"),
            Path.Combine(_scratch, "Microsoft.Xrm.Sdk.dll"), overwrite: true);
        return Path.Combine(_scratch, "Contoso.ImagePlugins.dll");
    }

    private static TestPackageAssembly Assembly(string images, bool includeInPackage) => new(
        "Contoso.ImagePlugins",
        "Contoso.ImagePlugins.dll",
        $$"""
        using System;
        using Microsoft.Xrm.Sdk;
        using PPDS.Plugins;
        namespace Contoso.Plugins
        {
            [PluginStep(Message = "Update", EntityLogicalName = "account", Stage = PluginStage.PostOperation)]
            {{images}}
            public sealed class AccountPlugin : IPlugin
            {
                public void Execute(IServiceProvider serviceProvider) { }
            }
        }
        """,
        ReferencesSdk: true,
        ReferencesPpdsPlugins: true,
        IncludeInPackage: includeInPackage);
}
