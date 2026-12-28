using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using Nerdbank.Streams;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Services;
using PPDS.Cli.Services.ConnectionReferences;
using PPDS.Cli.Services.DeploymentSettings;
using PPDS.Cli.Services.EnvironmentVariables;
using PPDS.Cli.Services.Flows;
using PPDS.Dataverse.Pooling;
using PPDS.Tests.Shared;
using StreamJsonRpc;
using Xunit;
using IEnvironmentVariableService = PPDS.Cli.Services.EnvironmentVariables.IEnvironmentVariableService;

namespace PPDS.Cli.Tests.Commands.Serve.Handlers;

/// <summary>
/// #2295: the Connection References and Environment Variables panels send a solution's id. The services compared it
/// with the unique name, so the lists were empty and a settings sync removed every entry from the file.
/// These run the daemon's real methods and services over a small table that holds one solution.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SolutionFilterRpcTests : IDisposable
{
    private const string Url = "https://offline.invalid";
    private const string SolutionName = "test_solution";
    private static readonly Guid SolutionId = new("0aaaaaaa-1111-2222-3333-444444444444");
    private static readonly Guid UnknownId = new("bbbbbbbb-1111-2222-3333-444444444444");

    // The daemon only writes below the folder it was started in.
    private readonly string _file = RpcMethodHandler.ResolveWorkspacePath(
        "ppds-2295-" + Guid.NewGuid().ToString("N") + ".json", "filePath");

    public void Dispose() => File.Delete(_file);

    public static TheoryData<string> KnownSolution => new() { SolutionId.ToString(), SolutionId.ToString().ToUpperInvariant(), SolutionName };
    // The last is a damaged id, which .NET's GUID parser reads as SolutionId (#1949).
    public static TheoryData<string> UnknownSolution => new() { UnknownId.ToString(), "no_such_solution", "+aaaaaaa-1111-2222-3333-444444444444" };

    [Theory]
    [MemberData(nameof(KnownSolution))]
    public async Task ListsHoldOnlyWhatTheChosenSolutionContains(string solution)
    {
        var references = await SendAsync("connectionReferences/list", new() { ["solutionId"] = solution });
        var variables = await SendAsync("environmentVariables/list", new() { ["solutionId"] = solution });

        Assert.Equal(["test_reference"], Names(references, "references", "logicalName"));
        Assert.Equal(["test_typed", "test_new"], Names(variables, "variables", "schemaName"));
    }

    [Theory]
    [MemberData(nameof(KnownSolution))]
    public async Task ASync_KeepsValuesTypedByHand_AndRemovesOnlyWhatTheSolutionLacks(string solution)
    {
        await WriteFileAsync();

        var result = await SyncAsync(solution);

        var file = await ReadFileAsync();
        Assert.Equal(new Dictionary<string, string> { ["test_new"] = "from environment", ["test_typed"] = "typed by hand" }, file.Variables);
        Assert.Equal(new Dictionary<string, string> { ["test_reference"] = "chosen by hand" }, file.Connections);
        var counts = result.GetProperty("environmentVariables");
        Assert.Equal((1, 1, 1), (counts.GetProperty("preserved").GetInt32(), counts.GetProperty("added").GetInt32(), counts.GetProperty("removed").GetInt32()));
    }

    [Theory]
    [MemberData(nameof(UnknownSolution))]
    public async Task ASync_WithASolutionThatDoesNotExist_IsRefused_AndLeavesTheFileAlone(string solution)
    {
        await WriteFileAsync();
        var before = await File.ReadAllBytesAsync(_file);

        var error = await Assert.ThrowsAsync<RemoteInvocationException>(() => SyncAsync(solution));

        Assert.Equal($"Solution '{solution}' not found.", error.Message);
        Assert.Equal(before, await File.ReadAllBytesAsync(_file));
    }

    [Fact]
    public async Task ASync_OfAFileWithNothingFromTheSolution_IsRefused_AndLeavesTheFileAlone()
    {
        await File.WriteAllTextAsync(_file, """{ "EnvironmentVariables": [ { "SchemaName": "test_elsewhere", "Value": "typed by hand" } ] }""");
        var before = await File.ReadAllBytesAsync(_file);

        var error = await Assert.ThrowsAsync<RemoteInvocationException>(() => SyncAsync(SolutionName));

        Assert.StartsWith("The settings file was not changed: nothing in it is in the chosen solution", error.Message, StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllBytesAsync(_file));
    }

    [Theory]
    [MemberData(nameof(UnknownSolution))]
    public async Task AList_WithASolutionThatDoesNotExist_IsRefused(string solution)
    {
        foreach (var method in new[] { "connectionReferences/list", "environmentVariables/list" })
        {
            var error = await Assert.ThrowsAsync<RemoteInvocationException>(
                () => SendAsync(method, new() { ["solutionId"] = solution }));
            Assert.Equal($"Solution '{solution}' not found.", error.Message);
        }
    }

    [Fact]
    public async Task WithoutASolution_EverythingIsListed()
    {
        Assert.Equal(2, (await SendAsync("connectionReferences/list", new())).GetProperty("totalCount").GetInt32());
        Assert.Equal(3, (await SendAsync("environmentVariables/list", new())).GetProperty("totalCount").GetInt32());
    }

    private static string?[] Names(JsonElement response, string list, string name)
        => response.GetProperty(list).EnumerateArray().Select(e => e.GetProperty(name).GetString()).ToArray();

    private Task WriteFileAsync() => File.WriteAllTextAsync(_file, """
        {
          "EnvironmentVariables": [
            { "SchemaName": "test_typed", "Value": "typed by hand" },
            { "SchemaName": "test_elsewhere", "Value": "not in this solution" }
          ],
          "ConnectionReferences": [
            { "LogicalName": "test_reference", "ConnectionId": "chosen by hand", "ConnectorId": "shared_test" }
          ]
        }
        """);

    private async Task<(Dictionary<string, string?> Variables, Dictionary<string, string?> Connections)> ReadFileAsync()
    {
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(_file));
        Dictionary<string, string?> Read(string list, string key, string value) => json.RootElement.GetProperty(list)
            .EnumerateArray().ToDictionary(e => e.GetProperty(key).GetString()!, e => e.GetProperty(value).GetString());
        return (Read("EnvironmentVariables", "SchemaName", "Value"), Read("ConnectionReferences", "LogicalName", "ConnectionId"));
    }

    private Task<JsonElement> SyncAsync(string solution) => SendAsync("environmentVariables/syncDeploymentSettings",
        new() { ["solutionId"] = solution, ["filePath"] = _file });

    private static async Task<JsonElement> SendAsync(string method, Dictionary<string, object?> request)
    {
        request["environmentUrl"] = Url;
        var path = Path.Combine(Path.GetTempPath(), "ppds-rpc-2295-" + Guid.NewGuid().ToString("N") + ".json");
        var store = new ProfileStore(path);
        var profiles = await store.LoadAsync(); // The file is absent; this only fills the cached collection.
        profiles.Add(new AuthProfile { Name = "offline", Environment = new PPDS.Auth.Profiles.EnvironmentInfo { Url = Url } }, setAsActive: true);
        using var auth = new ServiceCollection().AddSingleton(store).BuildServiceProvider();

        var dataverse = new Mock<IPooledClient>(MockBehavior.Strict);
        dataverse.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        dataverse.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase query, CancellationToken _) => new EntityCollection(Rows((QueryExpression)query).ToList()));
        var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
        pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(dataverse.Object);
        var variables = new EnvironmentVariableService(pool.Object, Mock.Of<IShakedownGuard>(), NullLogger<EnvironmentVariableService>.Instance);
        var references = new ConnectionReferenceService(Mock.Of<IShakedownGuard>(), pool.Object, Mock.Of<IFlowService>(), NullLogger<ConnectionReferenceService>.Instance);
        using var services = new ServiceCollection()
            .AddSingleton<IEnvironmentVariableService>(variables)
            .AddSingleton<IConnectionReferenceService>(references)
            .AddSingleton<IDeploymentSettingsService>(new DeploymentSettingsService(variables, references, NullLogger<DeploymentSettingsService>.Instance))
            .BuildServiceProvider();
        var pools = new Mock<IDaemonConnectionPoolManager>(MockBehavior.Strict);
        pools.Setup(p => p.GetOrCreateCurrentServiceProviderAsync(It.Is<AuthProfile>(profile => profile.Name == "offline"), Url,
            It.IsAny<Action<DeviceCodeInfo>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(services);
        using var handler = new RpcMethodHandler(pools.Object, auth)
        {
            // No environment id is known here, so the lists come without connection status and nothing signs in.
            ConnectionTargetResolver = new ConnectionTargetResolver(
                (_, _) => Task.FromResult<IReadOnlyList<DiscoveredEnvironmentId>>([]),
                (_, _, _, _) => throw new InvalidOperationException("No connection service in this test."))
        };

        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var server = new JsonRpc(new HeaderDelimitedMessageHandler(serverStream, serverStream, new SystemTextJsonFormatter()));
        server.AddLocalRpcTarget(handler);
        server.StartListening();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, new SystemTextJsonFormatter()));
        client.StartListening();
        return await HangBackstop.WaitAsync(
            token => client.InvokeWithParameterObjectAsync<JsonElement>(method, request, token),
            $"the JSON-RPC response to '{method}'");
    }

    /// <summary>
    /// Answers a query as Dataverse would for one solution that holds one reference and two variables, in an
    /// environment that has one more of each. It understands a filter on the component's solution id and one on the
    /// joined solution, so the comparison with the unique name gives its real, empty answer.
    /// </summary>
    private static IEnumerable<Entity> Rows(QueryExpression query)
    {
        if (query.EntityName == "solution")
            return Matches(query.Criteria) ? [new Entity("solution", SolutionId)] : [];
        if (query.EntityName == "environmentvariablevalue")
            return [];

        var inSolution = query.LinkEntities.Count == 0 ? (bool?)null
            : query.LinkEntities.All(component => Matches(component.LinkCriteria)
                && component.LinkEntities.All(solution => Matches(solution.LinkCriteria)));
        (string Name, bool InSolution)[] rows = query.EntityName == "connectionreference"
            ? [("test_reference", true), ("test_other_reference", false)]
            : [("test_typed", true), ("test_new", true), ("test_elsewhere", false)];
        return rows.Where(r => inSolution is null || (inSolution.Value && r.InSolution)).Select(r => query.EntityName == "connectionreference"
            ? new Entity("connectionreference", Guid.NewGuid())
            {
                ["connectionreferencelogicalname"] = r.Name, ["connectionid"] = "from environment", ["connectorid"] = "shared_test"
            }
            : new Entity("environmentvariabledefinition", Guid.NewGuid())
            {
                ["schemaname"] = r.Name, ["defaultvalue"] = "from environment", ["type"] = new OptionSetValue(100000000)
            });
    }

    private static bool Matches(FilterExpression filter) => filter.Conditions.All(c => c.AttributeName switch
    {
        "solutionid" => Equals(c.Values.Single(), SolutionId),
        "uniquename" => string.Equals(c.Values.Single() as string, SolutionName, StringComparison.OrdinalIgnoreCase),
        _ => throw new InvalidOperationException($"This table has no answer for a filter on '{c.AttributeName}'.")
    });
}
