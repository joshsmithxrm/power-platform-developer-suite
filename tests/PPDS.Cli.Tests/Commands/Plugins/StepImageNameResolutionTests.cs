using PPDS.Cli.Tests.TestHelpers;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.Plugins;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Plugins.Models;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Plugins;

/// <summary>
/// GH #1714: every CLI command that takes a step or image by name acts only on a name that matches
/// exactly one record. Several matches are refused (exit 3, <c>Validation.InvalidValue</c>) with the
/// candidate ids before any write; one match and no match keep their existing behaviour.
/// </summary>
[Trait("Category", "Unit")]
public sealed class StepImageNameResolutionTests
{
    private static readonly Guid StepA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid StepB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid ImageA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid ImageB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    public static TheoryData<string> StepCommands => new()
    {
        "enable", "disable", "unregister step", "update step", "register image", "get step"
    };

    public static TheoryData<string> ImageCommands => new()
    {
        "unregister image", "update image", "get image"
    };

    [Theory]
    [MemberData(nameof(StepCommands))]
    public async Task StepNameMatchingTwoSteps_IsRefusedWithBothIds_AndNothingIsWritten(string command)
    {
        var client = ClientReturning(Step(StepB, "Contoso.PluginB"), Step(StepA, "Contoso.PluginA"));
        using var output = new StringWriter();

        var exit = await RunAsync(command, "Shared step", RealService(client), output);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        var message = AssertError(output, ErrorCodes.Validation.InvalidValue);
        Assert.Contains("Step name 'Shared step' is ambiguous: it matches 2 steps, so none was selected.", message);
        Assert.Contains($"{StepA} (Update of account, plugin type Contoso.PluginA)", message);
        Assert.Contains($"{StepB} (Update of account, plugin type Contoso.PluginB)", message);
        AssertOnlyReads(client);
    }

    [Theory]
    [MemberData(nameof(ImageCommands))]
    public async Task ImageNameMatchingImagesOnTwoSteps_IsRefusedWithIdsAndParentSteps_AndNothingIsWritten(string command)
    {
        // Dataverse compares names ignoring case, so "preimage" is a match for "PreImage" too.
        var client = ClientReturning(Image(ImageB, "preimage", StepB, "Update of contact"), Image(ImageA, "PreImage", StepA, "Update of account"));
        using var output = new StringWriter();

        var exit = await RunAsync(command, "PreImage", RealService(client), output);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        var message = AssertError(output, ErrorCodes.Validation.InvalidValue);
        Assert.Contains("Image name 'PreImage' is ambiguous: it matches 2 images, so none was selected.", message);
        Assert.Contains($"{ImageA} (step 'Update of account' {StepA})", message);
        Assert.Contains($"{ImageB} (step 'Update of contact' {StepB})", message);
        AssertOnlyReads(client);
    }

    [Theory]
    [MemberData(nameof(StepCommands))]
    public async Task StepNameMatchingOneStep_ActsOnThatStep(string command)
    {
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.GetStepByNameOrIdAsync("Only step", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginStepInfo { Id = StepA, Name = "Only step", Message = "Update" });
        registration.Setup(s => s.EnableStepAsync(StepA, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        registration.Setup(s => s.DisableStepAsync(StepA, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        registration.Setup(s => s.UnregisterStepAsync(StepA, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UnregisterResult { EntityName = "Only step", EntityType = "Step" });
        registration.Setup(s => s.UpdateStepAsync(StepA, It.Is<StepUpdateRequest>(r => r.Rank == 2), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        registration.Setup(s => s.UpsertImageAsync(StepA, It.Is<PluginImageConfig>(c => c.Name == "PreImage"), "Update", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ImageA);
        registration.Setup(s => s.ListImagesForStepAsync(StepA, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PluginImageInfo>());
        using var output = new StringWriter();

        var exit = await RunAsync(command, "Only step", registration.Object, output);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(2, registration.Invocations.Count); // The lookup and the one operation on StepA.
    }

    [Theory]
    [MemberData(nameof(ImageCommands))]
    public async Task ImageNameMatchingOneImage_ActsOnThatImage(string command)
    {
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.GetImageByNameOrIdAsync("PreImage", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginImageInfo { Id = ImageA, Name = "PreImage", StepId = StepA });
        registration.Setup(s => s.UnregisterImageAsync(ImageA, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UnregisterResult { EntityName = "PreImage", EntityType = "Image" });
        registration.Setup(s => s.UpdateImageAsync(ImageA, It.Is<ImageUpdateRequest>(r => r.Name == "Renamed"), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        using var output = new StringWriter();

        var exit = await RunAsync(command, "PreImage", registration.Object, output);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(command == "get image" ? 1 : 2, registration.Invocations.Count);
    }

    [Theory]
    [MemberData(nameof(StepCommands))]
    public async Task StepNameMatchingNothing_IsNotFound(string command)
    {
        var client = ClientReturning();
        using var output = new StringWriter();

        var exit = await RunAsync(command, "Missing step", RealService(client), output);

        Assert.Equal(ExitCodes.NotFoundError, exit);
        AssertOnlyReads(client);
    }

    [Theory]
    [MemberData(nameof(ImageCommands))]
    public async Task ImageNameMatchingNothing_IsNotFound(string command)
    {
        var client = ClientReturning();
        using var output = new StringWriter();

        var exit = await RunAsync(command, "Missing image", RealService(client), output);

        Assert.Equal(ExitCodes.NotFoundError, exit);
        AssertOnlyReads(client);
    }

    [Fact]
    public async Task RegisterImage_AcceptsAStepId_SoAnAmbiguousNameCanBeRetried()
    {
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.GetStepByNameOrIdAsync(StepB.ToString(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginStepInfo { Id = StepB, Name = "Shared step", Message = "Update" });
        registration.Setup(s => s.UpsertImageAsync(StepB, It.IsAny<PluginImageConfig>(), "Update", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ImageB);
        using var output = new StringWriter();

        var exit = await RunAsync("register image", StepB.ToString(), registration.Object, output);

        Assert.Equal(ExitCodes.Success, exit);
        registration.VerifyAll();
    }

    private static Task<int> RunAsync(string command, string nameOrId, IPluginRegistrationService service, StringWriter output)
    {
        var options = new GlobalOptionValues { OutputFormat = OutputFormat.Json };
        var token = CancellationToken.None;
        Func<CancellationToken, Task<ServiceProvider>> provider = _ =>
            Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation().AddSingleton(service).BuildServiceProvider());
        var writer = new JsonOutputWriter(output);

        return command switch
        {
            "enable" => EnableCommand.ExecuteAsync(nameOrId, null, null, options, token, provider, writer),
            "disable" => DisableCommand.ExecuteAsync(nameOrId, null, null, options, token, provider, writer),
            "unregister step" => UnregisterCommand.ExecuteAsync("step", nameOrId, true, null, null, options, token, provider, writer),
            "unregister image" => UnregisterCommand.ExecuteAsync("image", nameOrId, false, null, null, options, token, provider, writer),
            "update step" => UpdateCommand.ExecuteStepUpdateAsync(nameOrId, null, null, 2, null, null, null, null, null, null, null, null, options, token, provider, writer),
            "update image" => UpdateCommand.ExecuteImageUpdateAsync(nameOrId, null, "Renamed", null, null, null, null, options, token, provider, writer),
            "register image" => RegisterCommand.ExecuteImageAsync(nameOrId, "PreImage", "pre", null, null, null, options, token, provider, writer),
            "get step" => GetCommand.ExecuteAsync("step", nameOrId, null, null, options, token, provider, writer),
            "get image" => GetCommand.ExecuteAsync("image", nameOrId, null, null, options, token, provider, writer),
            _ => throw new InvalidOperationException(command)
        };
    }

    private static string AssertError(StringWriter output, string expectedCode)
    {
        using var json = JsonDocument.Parse(output.ToString());
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        var error = json.RootElement.GetProperty("error");
        Assert.Equal(expectedCode, error.GetProperty("code").GetString());
        return error.GetProperty("message").GetString()!;
    }

    private static PluginRegistrationService RealService(Mock<IPooledClient> client)
    {
        var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        return new PluginRegistrationService(pool.Object, new InactiveFakeShakedownGuard(),
            NullLogger<PluginRegistrationService>.Instance);
    }

    private static Mock<IPooledClient> ClientReturning(params Entity[] rows)
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new EntityCollection(rows.ToList()));
        return client;
    }

    // The name lookup may read; it must not create, update, delete or execute anything.
    private static void AssertOnlyReads(Mock<IPooledClient> client)
    {
        var calls = client.Invocations.Select(i => i.Method.Name).ToList();
        Assert.Contains(nameof(IPooledClient.RetrieveMultipleAsync), calls);
        Assert.All(calls, name => Assert.Contains(name, new[] { "RetrieveMultipleAsync", "DisposeAsync", "Dispose" }));
    }

    private static Entity Step(Guid id, string pluginType)
    {
        var step = new SdkMessageProcessingStep
        {
            Id = id,
            Name = "Shared step",
            Stage = sdkmessageprocessingstep_stage.Preoperation,
            Mode = sdkmessageprocessingstep_mode.Synchronous,
            StateCode = sdkmessageprocessingstep_statecode.Enabled
        };
        step["message.name"] = new AliasedValue(SdkMessage.EntityLogicalName, SdkMessage.Fields.Name, "Update");
        step["filter.primaryobjecttypecode"] = new AliasedValue(SdkMessageFilter.EntityLogicalName, SdkMessageFilter.Fields.PrimaryObjectTypeCode, "account");
        step["plugintype.typename"] = new AliasedValue(PluginType.EntityLogicalName, PluginType.Fields.TypeName, pluginType);
        return step;
    }

    private static Entity Image(Guid id, string name, Guid stepId, string stepName)
    {
        var image = new SdkMessageProcessingStepImage
        {
            Id = id,
            Name = name,
            ImageType = sdkmessageprocessingstepimage_imagetype.PreImage,
            SdkMessageProcessingStepId = new EntityReference(SdkMessageProcessingStep.EntityLogicalName, stepId)
        };
        image["step.name"] = new AliasedValue(SdkMessageProcessingStep.EntityLogicalName, SdkMessageProcessingStep.Fields.Name, stepName);
        return image;
    }
}
