using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Cloud;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services;
using PPDS.Cli.Services.ConnectionReferences;
using PPDS.Cli.Services.Flows;
using PPDS.Dataverse.Models;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Serve.Handlers;

/// <summary>
/// #1827: the connection methods answer from the environment the call names, never from the profile's saved one.
/// The saved environment is <see cref="SavedUrl"/>; calls target <see cref="TargetUrl"/>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ConnectionsTargetEnvironmentRpcTests
{
    private const string SavedUrl = "https://saved.crm.dynamics.com";
    private const string TargetUrl = "https://target.crm.dynamics.com";

    private static AuthProfile Profile() => new()
    {
        Index = 1, Name = "dev", AuthMethod = AuthMethod.DeviceCode, Cloud = CloudEnvironment.Public, TenantId = "tenant",
        Environment = new PPDS.Auth.Profiles.EnvironmentInfo
        {
            Url = SavedUrl, DisplayName = "Saved", EnvironmentId = "env-saved"
        }
    };

    private static ConnectionInfo Connection(string id) => new()
    {
        ConnectionId = id, ConnectorId = "/providers/Microsoft.PowerApps/apis/shared_x", Status = ConnectionStatus.Connected
    };

    private static ConnectionReferenceInfo Reference(string? connectionId) => new()
    {
        Id = Guid.NewGuid(), LogicalName = "cr_test", ConnectionId = connectionId
    };

    // The real pool manager builds the provider for the target URL; only the Dataverse pool is a fake.
    [Fact]
    public async Task ConnectionsList_ForAnotherEnvironment_IsRefusedWithACode()
    {
        var poolsBuilt = new List<string>();
        await using var manager = new DaemonConnectionPoolManager(
            loadProfilesAsync: _ => Task.FromResult(new ProfileCollection { Profiles = new() { Profile() } }))
        {
            PoolFactory = sources =>
            {
                var source = Assert.IsType<ProfileConnectionSourceAdapter>(Assert.Single(sources)).Source;
                lock (poolsBuilt) poolsBuilt.Add(source.EnvironmentUrl);
                return Mock.Of<IDataverseConnectionPool>();
            }
        };
        using var fixture = await Fixture.CreateAsync(manager);

        var ex = await Assert.ThrowsAsync<RpcException>(() => fixture.Handler.ConnectionsListAsync(
            connectorId: null, environmentUrl: TargetUrl, profileName: "dev"));

        Assert.Equal(ErrorCodes.Connection.EnvironmentNotFound, ex.StructuredErrorCode);
        Assert.Equal(new[] { TargetUrl }, poolsBuilt);
        var provider = await manager.GetOrCreateServiceProviderAsync(new[] { "dev" }, SavedUrl);
        Assert.Equal("env-saved", Assert.IsType<ConnectionService>(provider.GetRequiredService<IConnectionService>()).EnvironmentId);
    }

    [Fact]
    public async Task ConnectionsList_ProviderWithoutConnectionService_IsRefusedWithACode()
    {
        using var fixture = await Fixture.CreateAsync(connections: null);

        var ex = await Assert.ThrowsAsync<RpcException>(() => fixture.Handler.ConnectionsListAsync(
            connectorId: null, environmentUrl: TargetUrl));

        Assert.Equal(ErrorCodes.Connection.EnvironmentNotFound, ex.StructuredErrorCode);
    }

    [Fact]
    public async Task ConnectionsList_UsesTheTargetEnvironmentsProvider()
    {
        var connections = new Mock<IConnectionService>(MockBehavior.Strict);
        connections.Setup(c => c.ListAsync("conn-x", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ConnectionInfo> { Connection("target-1") });
        using var fixture = await Fixture.CreateAsync(connections.Object);

        var result = await fixture.Handler.ConnectionsListAsync(connectorId: "conn-x", environmentUrl: TargetUrl);

        Assert.Equal("target-1", Assert.Single(result.Connections).ConnectionId);
        fixture.Pools.Verify(p => p.GetOrCreateServiceProviderAsync(It.IsAny<IReadOnlyList<string>>(), TargetUrl,
            It.IsAny<Action<DeviceCodeInfo>?>(), It.IsAny<CancellationToken>()), Times.Once);
        fixture.Pools.Verify(p => p.GetOrCreateServiceProviderAsync(It.IsAny<IReadOnlyList<string>>(), SavedUrl,
            It.IsAny<Action<DeviceCodeInfo>?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ConnectionsList_ConnectionsApiDenied_KeepsItsCode()
    {
        var connections = new Mock<IConnectionService>();
        connections.Setup(c => c.ListAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PpdsAuthException(ErrorCodes.Auth.InsufficientPermissions, "denied"));
        using var fixture = await Fixture.CreateAsync(connections.Object);

        var ex = await Assert.ThrowsAsync<RpcException>(() => fixture.Handler.ConnectionsListAsync(environmentUrl: TargetUrl));

        Assert.Equal(ErrorCodes.Auth.InsufficientPermissions, ex.StructuredErrorCode);
    }

    [Fact]
    public async Task Bind_ConnectionNotInTargetEnvironment_IsRefusedBeforeTheWrite()
    {
        var connections = new Mock<IConnectionService>();
        connections.Setup(c => c.GetAsync("from-elsewhere", It.IsAny<CancellationToken>())).ReturnsAsync((ConnectionInfo?)null);
        using var fixture = await Fixture.CreateAsync(connections.Object);

        var ex = await Assert.ThrowsAsync<RpcException>(() => fixture.Handler.ConnectionReferencesBindAsync(
            "cr_test", "from-elsewhere", TargetUrl));

        Assert.Equal(ErrorCodes.Operation.NotFound, ex.StructuredErrorCode);
        fixture.References.Verify(r => r.BindAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Bind_ConnectionInTargetEnvironment_Binds()
    {
        var connections = new Mock<IConnectionService>();
        connections.Setup(c => c.GetAsync("target-1", It.IsAny<CancellationToken>())).ReturnsAsync(Connection("target-1"));
        using var fixture = await Fixture.CreateAsync(connections.Object);
        fixture.References.Setup(r => r.BindAsync("cr_test", "target-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Reference("target-1"));

        var result = await fixture.Handler.ConnectionReferencesBindAsync("cr_test", "target-1", TargetUrl);

        Assert.Equal("Connected", result.Reference.ConnectionStatus);
        fixture.References.Verify(r => r.BindAsync("cr_test", "target-1", It.IsAny<CancellationToken>()), Times.Once);
        connections.Verify(c => c.GetAsync("target-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Bind_Clearing_IsNotChecked(string? connectionId)
    {
        var connections = new Mock<IConnectionService>(MockBehavior.Strict);
        using var fixture = await Fixture.CreateAsync(connections.Object);
        fixture.References.Setup(r => r.BindAsync("cr_test", connectionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Reference(null));

        var result = await fixture.Handler.ConnectionReferencesBindAsync("cr_test", connectionId, TargetUrl);

        Assert.False(result.Reference.IsBound);
    }

    // Unchanged behaviour: when the target's connections cannot be read, the bind is written unchecked (spec: SPN binds).
    [Fact]
    public async Task Bind_TargetEnvironmentIdUnknown_BindsUnchecked()
    {
        using var fixture = await Fixture.CreateAsync(connections: null);
        fixture.References.Setup(r => r.BindAsync("cr_test", "typed-id", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Reference("typed-id"));

        var result = await fixture.Handler.ConnectionReferencesBindAsync("cr_test", "typed-id", TargetUrl);

        Assert.Equal("N/A", result.Reference.ConnectionStatus);
    }

    [Fact]
    public async Task Bind_ConnectionsApiDenied_BindsUnchecked()
    {
        var connections = new Mock<IConnectionService>();
        connections.Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PpdsAuthException(ErrorCodes.Auth.InsufficientPermissions, "denied"));
        using var fixture = await Fixture.CreateAsync(connections.Object);
        fixture.References.Setup(r => r.BindAsync("cr_test", "typed-id", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Reference("typed-id"));

        var result = await fixture.Handler.ConnectionReferencesBindAsync("cr_test", "typed-id", TargetUrl);

        Assert.True(result.Reference.IsBound);
    }

    // Enrichment of list and get for an environment without a connection service: status N/A, no other environment's data.
    [Fact]
    public async Task ListAndGet_WithoutTargetConnectionService_AreNotEnriched()
    {
        using var fixture = await Fixture.CreateAsync(connections: null);
        fixture.References.Setup(r => r.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<ConnectionReferenceInfo> { Items = new[] { Reference("target-1") }, TotalCount = 1 });
        fixture.References.Setup(r => r.GetAsync("cr_test", It.IsAny<CancellationToken>())).ReturnsAsync(Reference("target-1"));

        var list = await fixture.Handler.ConnectionReferencesListAsync(environmentUrl: TargetUrl);
        var get = await fixture.Handler.ConnectionReferencesGetAsync("cr_test", TargetUrl);

        Assert.Equal("N/A", Assert.Single(list.References).ConnectionStatus);
        Assert.Equal("N/A", get.Reference.ConnectionStatus);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory;
        private readonly ServiceProvider _authServices;
        private readonly ServiceProvider? _targetServices;
        public Mock<IDaemonConnectionPoolManager> Pools { get; } = new(MockBehavior.Strict);
        public Mock<IConnectionReferenceService> References { get; } = new();
        public RpcMethodHandler Handler { get; }

        private Fixture(string directory, ProfileStore store, IDaemonConnectionPoolManager? manager, IConnectionService? connections)
        {
            _directory = directory;
            _authServices = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
            if (manager is null)
            {
                References.Setup(r => r.GetFlowsUsingAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new List<FlowInfo>());
                var services = new ServiceCollection().AddSingleton(References.Object);
                if (connections is not null) services.AddSingleton(connections);
                _targetServices = services.BuildServiceProvider();
                Pools.Setup(p => p.GetOrCreateServiceProviderAsync(It.IsAny<IReadOnlyList<string>>(), TargetUrl,
                    It.IsAny<Action<DeviceCodeInfo>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(_targetServices);
            }
            Handler = new RpcMethodHandler(manager ?? Pools.Object, _authServices);
        }

        public static Task<Fixture> CreateAsync(IConnectionService? connections) => CreateAsync(null, connections);

        public static Task<Fixture> CreateAsync(IDaemonConnectionPoolManager manager) => CreateAsync(manager, null);

        private static async Task<Fixture> CreateAsync(IDaemonConnectionPoolManager? manager, IConnectionService? connections)
        {
            var directory = Path.Combine(Path.GetTempPath(), "ppds-connections-target-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var store = new ProfileStore(Path.Combine(directory, "profiles.json"));
            var collection = await store.LoadAsync();
            collection.Add(Profile(), setAsActive: true);
            return new Fixture(directory, store, manager, connections);
        }

        public void Dispose()
        {
            Handler.Dispose();
            _targetServices?.Dispose();
            _authServices.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
