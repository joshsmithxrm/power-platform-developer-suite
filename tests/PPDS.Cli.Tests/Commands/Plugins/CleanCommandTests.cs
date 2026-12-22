using System.CommandLine;
using System.CommandLine.Parsing;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.Plugins;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Plugins.Models;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Plugins;

[Collection(nameof(CurrentDirectoryMutatingCollection))]
public class CleanCommandTests : IDisposable
{
    private readonly Command _command;
    private readonly string _tempConfigFile;
    private readonly string _originalDir;

    public CleanCommandTests()
    {
        _command = CleanCommand.Create();

        // Create temp config file for parsing tests
        _tempConfigFile = Path.Combine(Path.GetTempPath(), $"registrations-{Guid.NewGuid()}.json");
        File.WriteAllText(_tempConfigFile, "{}");

        // Change to temp directory for relative path tests
        _originalDir = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(Path.GetTempPath());
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_originalDir);
        if (File.Exists(_tempConfigFile))
            File.Delete(_tempConfigFile);
    }

    #region Command Structure Tests

    [Fact]
    public void Create_ReturnsCommandWithCorrectName()
    {
        Assert.Equal("clean", _command.Name);
    }

    [Fact]
    public void Create_ReturnsCommandWithDescription()
    {
        Assert.Contains("Version 1.0/missing: delete orphaned steps", _command.Description);
        Assert.Contains("Version 2.0: delete only owned images not listed on configured steps", _command.Description);
        Assert.Contains("ppds plugins unregister step <step-id>", _command.Description);
    }

    [Fact]
    public void Create_HasRequiredConfigOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--config");
        Assert.NotNull(option);
        Assert.True(option.Required);
        Assert.Contains("-c", option.Aliases);
    }

    [Fact]
    public void Create_HasOptionalProfileOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--profile");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalEnvironmentOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--environment");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalDryRunOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--dry-run");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalOutputFormatOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--output-format");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    #endregion

    #region Argument Parsing Tests

    [Fact]
    public void Parse_WithRequiredConfig_Succeeds()
    {
        var result = _command.Parse($"--config \"{_tempConfigFile}\"");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithShortAliases_Succeeds()
    {
        var result = _command.Parse($"-c \"{_tempConfigFile}\"");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_MissingConfig_HasError()
    {
        var result = _command.Parse("");
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalProfile_Succeeds()
    {
        var result = _command.Parse($"-c \"{_tempConfigFile}\" --profile dev");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalEnvironment_Succeeds()
    {
        var result = _command.Parse($"-c \"{_tempConfigFile}\" --environment https://org.crm.dynamics.com");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalDryRun_Succeeds()
    {
        var result = _command.Parse($"-c \"{_tempConfigFile}\" --dry-run");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalJson_Succeeds()
    {
        var result = _command.Parse($"-c \"{_tempConfigFile}\" --output-format Json");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithAllOptions_Succeeds()
    {
        var result = _command.Parse(
            $"-c \"{_tempConfigFile}\" " +
            "--profile dev " +
            "--environment https://org.crm.dynamics.com " +
            "--dry-run " +
            "--output-format Json");
        Assert.Empty(result.Errors);
    }

    #endregion

    #region Clean Matching Tests (#1295)

    // The environment has two same-named steps differing only in stage; the config declares the
    // PostOperation one. The PreOperation step must be detected as an orphan (previously the name-set
    // check saw its name as "configured" and skipped it).
    [Fact]
    public async Task CleanAssemblyAsync_SameNamedOrphanOfDifferentStage_IsDetected()
    {
        var typeId = Guid.NewGuid();
        var postId = Guid.NewGuid();
        var preId = Guid.NewGuid();
        const string sharedName = "MyPlugin.Handler: Update of account";

        var mock = new Mock<IPluginRegistrationService>();
        mock.Setup(s => s.GetAssemblyByNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginAssemblyInfo { Id = Guid.NewGuid(), Name = "MyPlugin" });
        mock.Setup(s => s.ListTypesForAssemblyAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PluginTypeInfo> { new() { Id = typeId, TypeName = "MyPlugin.Handler" } });
        mock.Setup(s => s.ListStepsForTypeAsync(It.IsAny<Guid>(), It.IsAny<PluginListOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PluginStepInfo>
            {
                new() { Id = postId, Name = sharedName, Message = "Update", PrimaryEntity = "account", Stage = "PostOperation", Mode = "Synchronous" },
                new() { Id = preId, Name = sharedName, Message = "Update", PrimaryEntity = "account", Stage = "PreOperation", Mode = "Synchronous" }
            });

        var assemblyConfig = new PluginAssemblyConfig
        {
            Name = "MyPlugin",
            Types =
            {
                new PluginTypeConfig
                {
                    TypeName = "MyPlugin.Handler",
                    Steps =
                    {
                        new PluginStepConfig { Name = sharedName, Message = "Update", Entity = "account", Stage = "PostOperation", Mode = "Synchronous" }
                    }
                }
            }
        };

        var globalOptions = new GlobalOptionValues { OutputFormat = OutputFormat.Json };

        // Act - dry run so no real delete is issued.
        var result = await CleanCommand.CleanAssemblyAsync(
            mock.Object, assemblyConfig, dryRun: true, globalOptions, CancellationToken.None);

        // Assert - exactly the PreOperation step is flagged orphaned; the configured PostOperation is not.
        var orphan = Assert.Single(result.OrphanedSteps);
        Assert.Equal(preId, orphan.StepId);
        Assert.DoesNotContain(result.OrphanedSteps, o => o.StepId == postId);
        mock.Verify(s => s.DeleteStepAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // GH #2396: a type with a hidden step looked empty, so the dry run promised a deletion that Dataverse refuses.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_KeepsATypeWithAHiddenStep(bool dryRun)
    {
        var (exit, json, service) = await CleanOneTypeAsync(dryRun, new PluginStepInfo { Id = Guid.NewGuid(), Name = "CustomApi implementation", IsHidden = true });

        Assert.Equal(ExitCodes.Success, exit);
        var result = json.GetProperty("data")[0];
        Assert.Empty(result.GetProperty("orphanedTypes").EnumerateArray());
        Assert.Contains("CustomApi implementation", Assert.Single(result.GetProperty("warnings").EnumerateArray()).GetString());
        service.Verify(s => s.DeletePluginTypeAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        service.Verify(s => s.DeleteStepAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // GH #2273: Dataverse deletes such a type when it belongs to a package, and the data provider then points at nothing.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_KeepsATypeThatADataProviderUses(bool dryRun)
    {
        var (exit, json, service) = await CleanOneTypeAsync(dryRun, step: null, dataProvider: "\"Contoso data\"");

        Assert.Equal(ExitCodes.Success, exit);
        var result = json.GetProperty("data")[0];
        Assert.Empty(result.GetProperty("orphanedTypes").EnumerateArray());
        Assert.Contains("\"Contoso data\"", Assert.Single(result.GetProperty("warnings").EnumerateArray()).GetString());
        service.Verify(s => s.DeletePluginTypeAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // The read came after the orphaned steps were deleted, and the output then did not mention them.
    [Fact]
    public async Task CleanAssemblyAsync_DeletesNothing_WhenTheDataProvidersCannotBeRead()
    {
        var typeId = Guid.NewGuid();
        var service = new Mock<IPluginRegistrationService>();
        service.Setup(s => s.GetAssemblyByNameAsync("MyPlugin", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginAssemblyInfo { Id = Guid.NewGuid(), Name = "MyPlugin" });
        service.Setup(s => s.ListTypesForAssemblyAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Id = typeId, TypeName = "MyPlugin.Orphan" }]);
        service.Setup(s => s.ListStepsForTypeAsync(typeId, It.IsAny<PluginListOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PluginStepInfo { Id = Guid.NewGuid(), Name = "Orphan step", Message = "Update", PrimaryEntity = "account", Stage = "PostOperation", Mode = "Synchronous" }]);
        service.Setup(s => s.ListDataProvidersByPluginTypeAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PpdsException(ErrorCodes.Operation.Dependency, "The data providers could not be read."));

        await Assert.ThrowsAsync<PpdsException>(() => CleanCommand.CleanAssemblyAsync(service.Object, new PluginAssemblyConfig { Name = "MyPlugin" },
            dryRun: false, new GlobalOptionValues { OutputFormat = OutputFormat.Json }, CancellationToken.None));

        service.Verify(s => s.DeleteStepAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        service.Verify(s => s.DeletePluginTypeAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // GH #2396: it exited 0, and the JSON did not mention the failure.
    [Fact]
    public async Task ExecuteAsync_ReportsATypeItCouldNotDelete()
    {
        var (exit, json, _) = await CleanOneTypeAsync(dryRun: false, step: null, new PpdsException(ErrorCodes.Operation.Dependency, "It is in use."));

        Assert.Equal(ExitCodes.PartialSuccess, exit);
        Assert.False(json.GetProperty("success").GetBoolean());
        Assert.Equal(ErrorCodes.Operation.PartialFailure, json.GetProperty("error").GetProperty("code").GetString());
        var result = json.GetProperty("data")[0];
        Assert.Equal(0, result.GetProperty("typesDeleted").GetInt32());
        Assert.Equal(1, result.GetProperty("typesNotDeleted").GetInt32());
        Assert.Contains("It is in use.", Assert.Single(result.GetProperty("warnings").EnumerateArray()).GetString());
    }

    private static async Task<(int Exit, JsonElement Json, Mock<IPluginRegistrationService> Service)> CleanOneTypeAsync(
        bool dryRun, PluginStepInfo? step, Exception? deleteFailure = null, string? dataProvider = null)
    {
        var typeId = Guid.NewGuid();
        var service = new Mock<IPluginRegistrationService>();
        service.Setup(s => s.GetAssemblyByNameAsync("MyPlugin", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginAssemblyInfo { Id = Guid.NewGuid(), Name = "MyPlugin" });
        service.Setup(s => s.ListTypesForAssemblyAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Id = typeId, TypeName = "MyPlugin.Orphan" }]);
        // The service leaves hidden steps out unless they are asked for.
        service.Setup(s => s.ListStepsForTypeAsync(typeId, It.IsAny<PluginListOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, PluginListOptions? options, CancellationToken _) =>
                step is not null && (!step.IsHidden || options?.IncludeHidden == true) ? [step] : []);
        service.Setup(s => s.ListDataProvidersByPluginTypeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(dataProvider is null ? [] : new Dictionary<Guid, string> { [typeId] = dataProvider });
        if (deleteFailure is not null)
            service.Setup(s => s.DeletePluginTypeAsync(typeId, It.IsAny<CancellationToken>())).ThrowsAsync(deleteFailure);

        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, """{"version":"1.0","assemblies":[{"name":"MyPlugin","type":"Assembly","path":"MyPlugin.dll","types":[]}]}""");
            using var output = new StringWriter();
            var exit = await CleanCommand.ExecuteAsync(new FileInfo(file), null, null, dryRun,
                new GlobalOptionValues { OutputFormat = OutputFormat.Json }, CancellationToken.None,
                _ => Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation().AddSingleton(service.Object).BuildServiceProvider()),
                outputWriter: new JsonOutputWriter(output));
            using var document = JsonDocument.Parse(output.ToString());
            return (exit, document.RootElement.Clone(), service);
        }
        finally
        {
            File.Delete(file);
        }
    }

    // A type that only handles a Custom API has no visible step. Without allTypeNames it must still be kept.
    [Theory]
    [InlineData("nested")]
    [InlineData("root")]
    [InlineData("none")]
    public async Task CleanAssemblyAsync_KeepsTheTypeOfAConfiguredCustomApi(string configured)
    {
        var typeId = Guid.NewGuid();
        var mock = new Mock<IPluginRegistrationService>();
        mock.Setup(s => s.GetAssemblyByNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginAssemblyInfo { Id = Guid.NewGuid(), Name = "MyPlugin" });
        mock.Setup(s => s.ListTypesForAssemblyAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Id = typeId, TypeName = "MyPlugin.ApiHandler" }]);
        mock.Setup(s => s.ListStepsForTypeAsync(typeId, It.IsAny<PluginListOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        mock.Setup(s => s.ListDataProvidersByPluginTypeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<Guid, string>());
        List<CustomApiConfig> apis = [new() { UniqueName = "contoso_Api", PluginTypeName = "MyPlugin.ApiHandler" }];
        var assemblyConfig = new PluginAssemblyConfig { Name = "MyPlugin", CustomApis = configured == "nested" ? apis : null };

        var result = await CleanCommand.CleanAssemblyAsync(mock.Object, assemblyConfig, dryRun: false,
            new GlobalOptionValues { OutputFormat = OutputFormat.Json }, CancellationToken.None,
            rootCustomApis: configured == "root" ? apis : null);

        Assert.Equal(configured == "none" ? 1 : 0, result.OrphanedTypes.Count);
        mock.Verify(s => s.DeletePluginTypeAsync(typeId, It.IsAny<CancellationToken>()),
            configured == "none" ? Times.Once() : Times.Never());
    }

    #endregion
}
