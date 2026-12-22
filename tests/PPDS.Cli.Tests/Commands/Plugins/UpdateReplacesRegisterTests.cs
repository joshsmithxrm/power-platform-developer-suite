using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.Plugins;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Plugins.Registration;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Plugins;

// GH #2267: registering no longer changes an existing step or image, so the update commands take over what
// registering twice could do: reset fields, and change an image's type.
public class UpdateReplacesRegisterTests
{
    private static readonly Guid Id = Guid.Parse("eeeeeeee-0000-0000-0000-000000000001");
    private static readonly GlobalOptionValues Json = new() { OutputFormat = OutputFormat.Json };

    [Fact]
    public async Task UpdateStep_ResetFieldsAlone_IsAChange()
    {
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.GetStepByNameOrIdAsync("step", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginStepInfo { Id = Id, Name = "step", Message = "Update" });
        StepUpdateRequest? sent = null;
        registration.Setup(s => s.UpdateStepAsync(Id, It.IsAny<StepUpdateRequest>(), It.IsAny<CancellationToken>()))
            .Callback((Guid _, StepUpdateRequest request, CancellationToken _) => sent = request).Returns(Task.CompletedTask);
        using var output = new StringWriter();

        var exit = await UpdateCommand.ExecuteStepUpdateAsync("step", null, null, null, null, null, null, null, null,
            ["filteringAttributes"], null, null, Json, CancellationToken.None, Provider(registration), new JsonOutputWriter(output));

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(["filteringAttributes"], sent!.ResetFields!);
        Assert.Contains("filteringAttributes reset", output.ToString());
    }

    [Fact]
    public async Task UpdateImage_ChangesTheTypeAndResetsFields()
    {
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.GetImageByNameOrIdAsync("pre", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginImageInfo { Id = Id, Name = "pre", StepId = Guid.NewGuid() });
        ImageUpdateRequest? sent = null;
        registration.Setup(s => s.UpdateImageAsync(Id, It.IsAny<ImageUpdateRequest>(), It.IsAny<CancellationToken>()))
            .Callback((Guid _, ImageUpdateRequest request, CancellationToken _) => sent = request).Returns(Task.CompletedTask);
        using var output = new StringWriter();

        var exit = await UpdateCommand.ExecuteImageUpdateAsync("pre", null, null, "post", ["attributes"], null, null, Json,
            CancellationToken.None, Provider(registration), new JsonOutputWriter(output));

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("PostImage", sent!.ImageType);
        Assert.Equal(["attributes"], sent.ResetFields!);
        Assert.Null(sent.Attributes);
    }

    [Theory]
    [InlineData("step")]
    [InlineData("image")]
    public async Task WithoutAnyChange_NothingIsSent(string kind)
    {
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.GetStepByNameOrIdAsync("x", It.IsAny<CancellationToken>())).ReturnsAsync(new PluginStepInfo { Id = Id, Name = "x" });
        registration.Setup(s => s.GetImageByNameOrIdAsync("x", It.IsAny<CancellationToken>())).ReturnsAsync(new PluginImageInfo { Id = Id, Name = "x" });
        using var output = new StringWriter();

        var exit = kind == "step"
            ? await UpdateCommand.ExecuteStepUpdateAsync("x", null, null, null, null, null, null, null, null, [], null, null, Json,
                CancellationToken.None, Provider(registration), new JsonOutputWriter(output))
            : await UpdateCommand.ExecuteImageUpdateAsync("x", null, null, null, [], null, null, Json,
                CancellationToken.None, Provider(registration), new JsonOutputWriter(output));

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains("--reset-fields", output.ToString());
    }

    [Theory]
    [InlineData("step x --reset-fields filteringAttributes description")]
    [InlineData("image x --type post --reset-fields attributes")]
    public void TheOptionsParse(string line) => Assert.Empty(UpdateCommand.Create().Parse(line).Errors);

    [Fact]
    public void RegisterImage_RefusesASolution_WhichAnImageDoesNotHave()
    {
        const string line = "image x --name pre --type pre";
        Assert.Empty(RegisterCommand.Create().Parse(line).Errors);
        Assert.NotEmpty(RegisterCommand.Create().Parse(line + " --solution s").Errors);
    }

    private static Func<CancellationToken, Task<ServiceProvider>> Provider(Mock<IPluginRegistrationService> registration) =>
        _ => Task.FromResult(new ServiceCollection().AddSingleton(registration.Object).BuildServiceProvider());
}
