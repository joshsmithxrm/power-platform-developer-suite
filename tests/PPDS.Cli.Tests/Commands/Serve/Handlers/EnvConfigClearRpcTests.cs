using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Services.Environment;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Serve.Handlers;

/// <summary>How env/config/set removes a saved label or color, and that a field left out stays.</summary>
[Trait("Category", "Unit")]
public sealed class EnvConfigClearRpcTests : IDisposable
{
    private const string Url = "https://org.crm.dynamics.com";
    private readonly string _dir = Directory.CreateTempSubdirectory("ppds-envclear-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData("", true, null, null)]
    [InlineData(null, true, "Old name", null)]
    [InlineData("", false, null, "Red")]
    [InlineData(null, false, "Old name", "Red")]
    public async Task Set_RemovesOnlyWhatItIsAskedTo(string? label, bool clearColor, string? labelAfter, string? colorAfter)
    {
        using var store = new EnvironmentConfigStore(Path.Combine(_dir, "environments.json"));
        await store.SaveConfigAsync(Url, label: "Old name", type: EnvironmentType.Sandbox, color: EnvironmentColor.Red);
        using var auth = new ServiceCollection().AddSingleton(store)
            .AddSingleton<IEnvironmentConfigService>(new EnvironmentConfigService(store)).BuildServiceProvider();
        using var handler = new RpcMethodHandler(new Mock<IDaemonConnectionPoolManager>().Object, auth);

        await handler.EnvConfigSetAsync(Url, label: label, type: "Sandbox", clearColor: clearColor);

        var saved = await store.GetConfigAsync(Url);
        Assert.Equal((labelAfter, colorAfter), (saved!.Label, saved.Color?.ToString()));
    }
}
