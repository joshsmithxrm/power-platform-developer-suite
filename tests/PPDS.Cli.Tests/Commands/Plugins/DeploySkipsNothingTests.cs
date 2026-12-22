using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.Plugins;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Infrastructure.Progress;
using PPDS.Cli.Plugins.Models;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Services;
using PPDS.Cli.Tests.Plugins;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Plugins;

/// <summary>
/// GH #1517, #2286: a deployment, and its preview, must not end in success when part of the file was not
/// deployed, and the preview must fail where the deployment would.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DeploySkipsNothingTests : IDisposable
{
    private const string Name = "Contoso.Plugins";
    private const string Handler = "Contoso.Plugins.Handler";
    private const string ApiHandler = "Contoso.Plugins.ApiHandler";
    private static readonly Guid AssemblyId = Guid.NewGuid();
    private static readonly Guid HandlerId = Guid.NewGuid();
    private static readonly Guid ApiHandlerId = Guid.NewGuid();

    private readonly string _directory = Directory.CreateTempSubdirectory("ppds-deploy-").FullName;
    private readonly Mock<IPluginRegistrationService> _registration = new();
    private readonly Mock<ICustomApiService> _customApis = new();
    private bool _connected;

    public DeploySkipsNothingTests()
    {
        File.WriteAllBytes(Path.Combine(_directory, "plugins.dll"), PluginPackageTestFixture.CreateAssembly(Name));
        _registration.Setup(s => s.UpsertAssemblyAsync(Name, It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(AssemblyId);
        _registration.Setup(s => s.GetAssemblyByNameAsync(Name, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginAssemblyInfo { Id = AssemblyId, Name = Name });
        _registration.Setup(s => s.ListTypesForAssemblyAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _registration.Setup(s => s.UpsertPluginTypeAsync(AssemblyId, Handler, It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(HandlerId);
        _registration.Setup(s => s.UpsertPluginTypeAsync(AssemblyId, ApiHandler, It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(ApiHandlerId);
        _customApis.Setup(s => s.RegisterAsync(It.IsAny<CustomApiRegistration>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Guid.NewGuid());
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StepWithAnUnknownMessage_Fails(bool dryRun)
    {
        var assembly = Assembly();
        assembly.Types = [new PluginTypeConfig
        {
            TypeName = Handler,
            Steps = [new PluginStepConfig { Name = "Misspelled", Message = "Updaet", Entity = "account", Stage = "PostOperation", Mode = "Synchronous" }]
        }];

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [assembly] }, dryRun);

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Contains("Dataverse has no message named", output);
        Assert.Contains("Updaet", output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileOfAnotherAssembly_IsRefusedBeforeConnecting(bool dryRun)
    {
        File.WriteAllBytes(Path.Combine(_directory, "plugins.dll"), PluginPackageTestFixture.CreateAssembly("Contoso.Other"));

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [Assembly()] }, dryRun);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains("Contoso.Other", output);
        Assert.False(_connected);
    }

    // A type that only handles a Custom API has no step, so it is not among the file's types.
    [Fact]
    public async Task NestedApi_RegistersItsTypeInTheSameSolution()
    {
        var assembly = Assembly();
        assembly.Solution = "contoso";
        assembly.CustomApis = [Api(ApiHandler)];

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [assembly] }, dryRun: false);

        Assert.True(exit == ExitCodes.Success, output);
        _registration.Verify(s => s.UpsertPluginTypeAsync(AssemblyId, ApiHandler, "contoso", It.IsAny<CancellationToken>()), Times.Once);
        VerifyRegistered(ApiHandlerId, Times.Once());
    }

    [Fact]
    public async Task NestedApi_PreviewWritesNothing()
    {
        var assembly = Assembly();
        assembly.CustomApis = [Api(ApiHandler)];

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [assembly] }, dryRun: true);

        Assert.True(exit == ExitCodes.Success, output);
        VerifyNoWrites();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RootApiWhoseTypeIsNotRegistered_Fails(bool dryRun)
    {
        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [Assembly()], CustomApis = [Api(ApiHandler)] }, dryRun);

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Equal(ErrorCodes.CustomApi.PluginTypeNotFound, ErrorCode(output));
        VerifyRegistered(null, Times.Never());
    }

    // The preview must not refuse a root-level API whose type the same deployment registers first.
    [Fact]
    public async Task RootApi_PreviewAcceptsATypeThisDeploymentRegisters()
    {
        var assembly = Assembly();
        assembly.Types = [new PluginTypeConfig { TypeName = Handler }];

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [assembly], CustomApis = [Api(Handler)] }, dryRun: true);

        Assert.True(exit == ExitCodes.Success, output);
        VerifyNoWrites();
    }

    [Fact]
    public async Task ExistingApi_PreviewFailsAsTheDeploymentWould()
    {
        _customApis.Setup(s => s.GetAsync("contoso_Api", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomApiInfo { Id = Guid.NewGuid(), UniqueName = "contoso_Api" });
        var assembly = Assembly();
        assembly.CustomApis = [Api(ApiHandler)];

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [assembly] }, dryRun: true);

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Equal(ErrorCodes.CustomApi.NameInUse, ErrorCode(output));
        VerifyNoWrites();
    }

    private static PluginAssemblyConfig Assembly() => new() { Name = Name, Type = "Assembly", Path = "plugins.dll" };

    private static CustomApiConfig Api(string typeName) => new() { UniqueName = "contoso_Api", DisplayName = "Api", PluginTypeName = typeName };

    private static string? ErrorCode(string output)
    {
        using var json = JsonDocument.Parse(output);
        return json.RootElement.GetProperty("error").GetProperty("code").GetString();
    }

    private void VerifyRegistered(Guid? typeId, Times times) => _customApis.Verify(s => s.RegisterAsync(
        It.Is<CustomApiRegistration>(r => typeId == null || r.PluginTypeId == typeId), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()), times);

    private void VerifyNoWrites()
    {
        VerifyRegistered(null, Times.Never());
        Assert.DoesNotContain(_registration.Invocations, call => call.Method.Name.StartsWith("Upsert", StringComparison.Ordinal));
    }

    private async Task<(int Exit, string Output)> DeployAsync(PluginRegistrationConfig config, bool dryRun)
    {
        var path = Path.Combine(_directory, "registrations.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(config));
        using var output = new StringWriter();
        var exit = await DeployCommand.ExecuteAsync(new FileInfo(path), null, null, null, clean: false, dryRun,
            new GlobalOptionValues { OutputFormat = OutputFormat.Json }, CancellationToken.None,
            _ =>
            {
                _connected = true;
                return Task.FromResult(new ServiceCollection().AddSingleton(_registration.Object)
                    .AddSingleton(_customApis.Object).BuildServiceProvider());
            },
            outputWriter: new JsonOutputWriter(output));
        return (exit, output.ToString());
    }
}
