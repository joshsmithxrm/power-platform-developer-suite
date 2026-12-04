using Moq;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Plugins.Registration;
using Xunit;

namespace PPDS.Cli.Tests.Plugins.Registration;

// GH #1714: the daemon's step and image methods take ids only. A name never reaches the
// name lookup, so the extension's Plugins panel cannot resolve a name to the first match.
public partial class PluginReconciliationWriteTests
{
    public static TheoryData<string> RpcStepAndImageMethods => new()
    {
        "get step", "get image", "toggleStep", "updateStep", "updateImage",
        "unregister step", "unregister image", "registerImage"
    };

    [Theory]
    [MemberData(nameof(RpcStepAndImageMethods))]
    public async Task Rpc_StepOrImageName_IsRejectedBeforeAnyLookupOrWrite(string method)
    {
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        using var fixture = await RpcFixture.CreateAsync(registration.Object);
        var handler = fixture.Handler;

        Func<Task> call = method switch
        {
            "get step" => () => handler.PluginsGetAsync("step", "Shared step"),
            "get image" => () => handler.PluginsGetAsync("image", "PreImage"),
            "toggleStep" => () => handler.PluginsToggleStepAsync("Shared step", enabled: false),
            "updateStep" => () => handler.PluginsUpdateStepAsync("Shared step", rank: 2),
            "updateImage" => () => handler.PluginsUpdateImageAsync("PreImage", name: "Renamed"),
            "unregister step" => () => handler.PluginsUnregisterAsync("step", "Shared step", force: true),
            "unregister image" => () => handler.PluginsUnregisterAsync("image", "PreImage"),
            "registerImage" => () => handler.PluginsRegisterImageAsync("Shared step", "PreImage", "PreImage"),
            _ => throw new InvalidOperationException(method)
        };

        var ex = await Assert.ThrowsAsync<RpcException>(call);

        Assert.Equal(ErrorCodes.Validation.RequiredField, ex.StructuredErrorCode);
        Assert.Contains("must be a valid GUID", ex.Message);
        Assert.Empty(registration.Invocations);
    }
}
