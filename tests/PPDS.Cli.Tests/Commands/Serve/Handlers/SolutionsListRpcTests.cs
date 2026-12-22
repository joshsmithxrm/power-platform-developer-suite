using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nerdbank.Streams;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Services.Solutions;
using PPDS.Dataverse.Models;
using PPDS.Tests.Shared;
using StreamJsonRpc;
using System.Text.Json;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Serve.Handlers;

/// <summary>
/// #2284: the Solutions panel's request, by name through the daemon's own binding. The daemon refused it as an
/// unknown method because <c>solutions/list</c> had no <c>includeInternal</c> parameter.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SolutionsListRpcTests
{
    private const string Url = "https://offline.invalid";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePanelsRequest_ReachesTheService_WithItsVisibilityChoice(bool includeInternal)
    {
        var service = new Mock<ISolutionService>(MockBehavior.Strict);
        service.Setup(s => s.ListAsync(null, true, includeInternal, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<SolutionInfo> { Items = [], TotalCount = 0 });

        var response = await SendAsync(service, new Dictionary<string, object?>
        {
            ["includeManaged"] = true,
            ["environmentUrl"] = Url,
            ["profileName"] = "offline",
            ["includeInternal"] = includeInternal,
        });

        Assert.Equal(0, response.GetProperty("totalCount").GetInt32());
        service.VerifyAll();
    }

    [Fact]
    public async Task WithoutTheChoice_InternalSolutionsAreLeftOut()
    {
        var service = new Mock<ISolutionService>(MockBehavior.Strict);
        service.Setup(s => s.ListAsync(null, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<SolutionInfo> { Items = [], TotalCount = 0 });

        await SendAsync(service, new Dictionary<string, object?> { ["environmentUrl"] = Url });

        service.VerifyAll();
    }

    private static async Task<JsonElement> SendAsync(Mock<ISolutionService> service, Dictionary<string, object?> request)
    {
        var path = Path.Combine(Path.GetTempPath(), "ppds-rpc-2284-" + Guid.NewGuid().ToString("N") + ".json");
        var store = new ProfileStore(path);
        var profiles = await store.LoadAsync(); // The file is absent; this only fills the cached collection.
        profiles.Add(new AuthProfile { Name = "offline", Environment = new PPDS.Auth.Profiles.EnvironmentInfo { Url = Url } }, setAsActive: true);
        using var auth = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        using var services = new ServiceCollection().AddSingleton(service.Object).BuildServiceProvider();
        var pools = new Mock<IDaemonConnectionPoolManager>(MockBehavior.Strict);
        pools.Setup(p => p.GetOrCreateCurrentServiceProviderAsync(It.Is<AuthProfile>(profile => profile.Name == "offline"), Url,
            It.IsAny<Action<DeviceCodeInfo>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(services);
        using var handler = new RpcMethodHandler(pools.Object, auth);

        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var server = new JsonRpc(new HeaderDelimitedMessageHandler(serverStream, serverStream, new SystemTextJsonFormatter()));
        server.AddLocalRpcTarget(handler);
        server.StartListening();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, new SystemTextJsonFormatter()));
        client.StartListening();
        return await HangBackstop.WaitAsync(
            token => client.InvokeWithParameterObjectAsync<JsonElement>("solutions/list", request, token),
            "the JSON-RPC response to 'solutions/list'");
    }
}
