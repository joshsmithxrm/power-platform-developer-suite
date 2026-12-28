using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Services.ConnectionReferences;
using PPDS.Cli.Services.Flows;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Dataverse.Models;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Serve.Handlers;

/// <summary>What "Analyze" in the Connection References panel gets, from the daemon's method and the real service.</summary>
[Trait("Category", "Unit")]
public sealed class ConnectionReferencesAnalyzeRpcTests : IDisposable
{
    private const string Url = "https://offline.invalid";
    private readonly string _dir = Directory.CreateTempSubdirectory("ppds-analyze-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task TotalsCountReferencesAndFlows_NotTheLinksBetweenThem()
    {
        // Two flows share "mail", the second also uses "teams" and a reference that is gone, and the third uses none.
        var response = await AnalyzeAsync(
            references: ["mail", "teams", "unused"],
            flows: [Flow("flow1", "mail"), Flow("flow2", "mail", "teams", "gone"), Flow("flow3")]);

        Assert.Equal((3, 3), (response.TotalReferences, response.TotalFlows));
        Assert.Equal("unused", Assert.Single(response.OrphanedReferences).LogicalName);
        Assert.Equal(("flow2", "gone"), (Assert.Single(response.OrphanedFlows).UniqueName, response.OrphanedFlows[0].MissingReference));
    }

    private static FlowInfo Flow(string name, params string[] references) => new()
    {
        Id = Guid.NewGuid(), UniqueName = name, State = FlowState.Activated, Category = FlowCategory.ModernFlow,
        ConnectionReferenceLogicalNames = [.. references]
    };

    private async Task<ConnectionReferencesAnalyzeResponse> AnalyzeAsync(string[] references, FlowInfo[] flows)
    {
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection([.. references.Select(name => new Entity("connectionreference", Guid.NewGuid())
            {
                ["connectionreferencelogicalname"] = name, ["statecode"] = new OptionSetValue(0)
            })]));
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(client.Object);
        var flowService = new Mock<IFlowService>();
        flowService.Setup(s => s.ListAsync(null, null, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<FlowInfo> { Items = flows, TotalCount = flows.Length });
        using var services = new ServiceCollection()
            .AddSingleton<IConnectionReferenceService>(new ConnectionReferenceService(
                new InactiveFakeShakedownGuard(), pool.Object, flowService.Object, NullLogger<ConnectionReferenceService>.Instance))
            .BuildServiceProvider();

        using var store = new ProfileStore(Path.Combine(_dir, "profiles.json"));
        (await store.LoadAsync()).Add(new AuthProfile { Name = "offline", Environment = new PPDS.Auth.Profiles.EnvironmentInfo { Url = Url } }, setAsActive: true);
        using var auth = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var pools = new Mock<IDaemonConnectionPoolManager>();
        pools.Setup(p => p.GetOrCreateCurrentServiceProviderAsync(It.IsAny<AuthProfile>(), Url,
            It.IsAny<Action<DeviceCodeInfo>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(services);
        using var handler = new RpcMethodHandler(pools.Object, auth);

        return await handler.ConnectionReferencesAnalyzeAsync(environmentUrl: Url);
    }
}
