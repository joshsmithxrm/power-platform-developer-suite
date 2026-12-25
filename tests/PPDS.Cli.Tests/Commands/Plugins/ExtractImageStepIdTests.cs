using System.CommandLine;
using System.Text.Json;
using PPDS.Cli.Commands.Plugins;
using PPDS.Cli.Services.Plugins;
using PPDS.Cli.Tests.Plugins;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Plugins;

/// <summary>
/// <c>plugins extract</c> leaves out an image whose StepId is not the one of a step, and says so on stderr.
/// Runs the real command on an assembly compiled at test time; no Dataverse connection is involved.
/// </summary>
// The command writes status and errors to the process console, so the class swaps Console.Out/Error.
[Collection(nameof(ConsoleCaptureCollection))]
[Trait("Category", "Unit")]
public sealed class ExtractImageStepIdTests : IDisposable
{
    private readonly string _scratch = Path.Combine(Path.GetTempPath(), $"ppds-extract-stepid-{Guid.NewGuid():N}");

    public ExtractImageStepIdTests() => Directory.CreateDirectory(_scratch);

    public void Dispose()
    {
        try { Directory.Delete(_scratch, recursive: true); } catch { /* best effort */ }
    }

    [Theory]
    [InlineData("upd", false)]
    [InlineData("Update", false)] // differs in case only
    [InlineData("upd", true)]
    public async Task ImageWhoseStepIdMatchesNoStep_IsNamedInAWarning(string stepId, bool package)
    {
        var (exit, stdout, stderr, images) = await ExtractAsync($", StepId = \"{stepId}\"", package);

        Assert.True(exit == 0, stderr + stdout);
        Assert.Equal(0, images);
        var warning = Assert.Single(stderr.Split('\n'), line => line.StartsWith("Warning:", StringComparison.Ordinal));
        Assert.Contains("'Snapshot'", warning);
        Assert.Contains("Contoso.AccountPlugin", warning);
        Assert.Contains($"StepId '{stepId}'", warning);
        // stdout carries only data.
        using var document = JsonDocument.Parse(stdout);
        Assert.True(document.RootElement.GetProperty("success").GetBoolean());
        Assert.DoesNotContain("Snapshot", stdout);
    }

    [Theory]
    [InlineData(", StepId = \"update\"", 1)]
    [InlineData("", 2)] // without a StepId it belongs to every step
    public async Task ImageThatMatchesAStep_IsExtractedWithoutAWarning(string stepId, int expectedImages)
    {
        var (exit, stdout, stderr, images) = await ExtractAsync(stepId, package: false);

        Assert.True(exit == 0, stderr + stdout);
        Assert.Equal(expectedImages, images);
        Assert.DoesNotContain("Warning:", stderr);
    }

    private async Task<(int Exit, string Stdout, string Stderr, int Images)> ExtractAsync(string imageStepId, bool package)
    {
        var nupkg = PluginPackageTestFixture.Create(_scratch, "Contoso.Steps.1.0.0.nupkg", "Contoso.Steps", new TestPackageAssembly(
            "Contoso.Steps", "Contoso.Steps.dll", $$"""
            using System;
            using Microsoft.Xrm.Sdk;
            using PPDS.Plugins;
            namespace Contoso
            {
                [PluginStep(Message = "Create", EntityLogicalName = "account", Stage = PluginStage.PostOperation, StepId = "create")]
                [PluginStep(Message = "Update", EntityLogicalName = "account", Stage = PluginStage.PostOperation, StepId = "update")]
                [PluginImage(ImageType = PluginImageType.PostImage, Name = "Snapshot", Attributes = "name"{{imageStepId}})]
                public sealed class AccountPlugin : IPlugin { public void Execute(IServiceProvider serviceProvider) { } }
            }
            """, ReferencesSdk: true, ReferencesPpdsPlugins: true, IncludeInPackage: package));
        if (!package)
        {
            File.Copy(typeof(PPDS.Plugins.PluginStepAttribute).Assembly.Location, Path.Combine(_scratch, "PPDS.Plugins.dll"), overwrite: true);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "TestAssets", "Microsoft.Xrm.Sdk.net462.dll"),
                Path.Combine(_scratch, "Microsoft.Xrm.Sdk.dll"), overwrite: true);
        }

        var output = Path.Combine(_scratch, "registrations.json");
        var (previousOut, previousError) = (Console.Out, Console.Error);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exit;
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            exit = await ExtractCommand.Create().Parse(["--input", package ? nupkg : Path.Combine(_scratch, "Contoso.Steps.dll"),
                "--output", output, "--output-format", "json"]).InvokeAsync();
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }

        var images = File.Exists(output)
            ? PluginRegistrationJson.Deserialize(await File.ReadAllTextAsync(output))!.Assemblies[0].Types[0].Steps.Sum(s => s.Images.Count)
            : 0;
        return (exit, stdout.ToString(), stderr.ToString(), images);
    }
}
