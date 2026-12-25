using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Moq.Protected;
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
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Serve.Handlers;

/// <summary>
/// #1827: the connection methods answer from the environment the call names, never from the profile's saved one.
/// The saved environment is <see cref="SavedUrl"/>; calls target <see cref="TargetUrl"/>. Discovery and the Power Apps
/// connection service are fakes; nothing leaves the process.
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

    private static readonly DiscoveredEnvironmentId[] BothDiscovered =
    {
        new(SavedUrl, "env-saved"),
        new(TargetUrl + "/", "env-target"),
    };

    // M2: an environment other than the saved one is read through its own discovered ID.
    [Fact]
    public async Task ConnectionsList_ForAnotherEnvironment_ReadsThatEnvironmentsDiscoveredId()
    {
        using var fixture = await Fixture.CreateAsync(discovered: BothDiscovered);
        fixture.Connections.Setup(c => c.ListAsync("conn-x", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ConnectionInfo> { Connection("target-1") });

        var result = await fixture.Handler.ConnectionsListAsync(connectorId: "conn-x", environmentUrl: TargetUrl);

        Assert.Equal("target-1", Assert.Single(result.Connections).ConnectionId);
        Assert.Equal(new[] { "env-target" }, fixture.CreatedFor);
    }

    /// <summary>The daemon connects over https when a request names the http address: the pool is asked for <see cref="TargetUrl"/> only.</summary>
    [Fact]
    public async Task ConnectionsList_ForAnHttpAddress_UsesTheHttpsAddress()
    {
        using var fixture = await Fixture.CreateAsync(discovered: BothDiscovered);
        fixture.Connections.Setup(c => c.ListAsync("conn-x", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ConnectionInfo> { Connection("target-1") });

        await fixture.Handler.ConnectionsListAsync(connectorId: "conn-x", environmentUrl: "http://target.crm.dynamics.com");

        fixture.Pools.Verify(p => p.GetOrCreateCurrentServiceProviderAsync(It.IsAny<AuthProfile>(), TargetUrl,
            It.IsAny<Action<DeviceCodeInfo>?>(), It.IsAny<CancellationToken>()));
        Assert.Equal(new[] { "env-target" }, fixture.CreatedFor);
    }

    [Fact]
    public async Task ConnectionsList_DiscoveryFails_IsRefusedWithDiscoveryFailed()
    {
        using var fixture = await Fixture.CreateAsync(discoveryFailure: new InvalidOperationException("offline"));

        var ex = await Assert.ThrowsAsync<RpcException>(() => fixture.Handler.ConnectionsListAsync(environmentUrl: TargetUrl));

        Assert.Equal(ErrorCodes.Connection.DiscoveryFailed, ex.StructuredErrorCode);
        Assert.Empty(fixture.CreatedFor);
    }

    [Fact]
    public async Task ConnectionsList_TargetNotDiscovered_IsRefusedWithEnvironmentNotFound()
    {
        using var fixture = await Fixture.CreateAsync(discovered: new[] { new DiscoveredEnvironmentId(SavedUrl, "env-saved") });

        var ex = await Assert.ThrowsAsync<RpcException>(() => fixture.Handler.ConnectionsListAsync(environmentUrl: TargetUrl));

        Assert.Equal(ErrorCodes.Connection.EnvironmentNotFound, ex.StructuredErrorCode);
        Assert.DoesNotContain("select", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fixture.CreatedFor);
    }

    [Fact]
    public async Task ConnectionsList_TwoDiscoveredWithTheTargetUrl_IsRefusedAsAmbiguous()
    {
        using var fixture = await Fixture.CreateAsync(discovered: new[]
        {
            new DiscoveredEnvironmentId(TargetUrl, "env-one"), new DiscoveredEnvironmentId(TargetUrl.ToUpperInvariant(), "env-two")
        });

        var ex = await Assert.ThrowsAsync<RpcException>(() => fixture.Handler.ConnectionsListAsync(environmentUrl: TargetUrl));

        Assert.Equal(ErrorCodes.Connection.AmbiguousEnvironment, ex.StructuredErrorCode);
        Assert.Empty(fixture.CreatedFor);
    }

    [Fact]
    public async Task ConnectionsList_ConnectionsApiDenied_KeepsItsCode()
    {
        using var fixture = await Fixture.CreateAsync(discovered: BothDiscovered);
        fixture.Connections.Setup(c => c.ListAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PpdsAuthException(ErrorCodes.Auth.InsufficientPermissions, "denied"));

        var ex = await Assert.ThrowsAsync<RpcException>(() => fixture.Handler.ConnectionsListAsync(environmentUrl: TargetUrl));

        Assert.Equal(ErrorCodes.Auth.InsufficientPermissions, ex.StructuredErrorCode);
    }

    // M1: the real pool manager caches the provider for the target; selecting the environment afterwards is seen at
    // once, because the ID is resolved per call and not when the cached provider was built.
    [Fact]
    public async Task ConnectionsList_EnvironmentSelectedAfterTheProviderWasBuilt_IsServedForTheNewSelection()
    {
        var poolsBuilt = new List<string>();
        var storedProfile = Profile();
        await using var manager = new DaemonConnectionPoolManager(
            loadProfilesAsync: _ => Task.FromResult(new ProfileCollection { Profiles = new() { storedProfile.Clone() } }))
        {
            PoolFactory = sources =>
            {
                var source = Assert.IsType<ProfileConnectionSourceAdapter>(Assert.Single(sources)).Source;
                lock (poolsBuilt) poolsBuilt.Add(source.EnvironmentUrl);
                return Mock.Of<IDataverseConnectionPool>();
            }
        };
        using var fixture = await Fixture.CreateAsync(manager, discoveryFailure: new InvalidOperationException("offline"), storedProfile: storedProfile);
        fixture.Connections.Setup(c => c.ListAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ConnectionInfo> { Connection("target-1") });

        var refused = await Assert.ThrowsAsync<RpcException>(() => fixture.Handler.ConnectionsListAsync(
            environmentUrl: TargetUrl, profileName: "dev"));
        Assert.DoesNotContain("select", refused.Message, StringComparison.OrdinalIgnoreCase);

        fixture.Collection.ActiveProfile!.Environment = new PPDS.Auth.Profiles.EnvironmentInfo
        {
            Url = TargetUrl, DisplayName = "Target", EnvironmentId = "env-target"
        };
        var result = await fixture.Handler.ConnectionsListAsync(environmentUrl: TargetUrl, profileName: "dev");

        Assert.Equal("target-1", Assert.Single(result.Connections).ConnectionId);
        Assert.Equal(new[] { "env-target" }, fixture.CreatedFor);
        Assert.Equal(new[] { TargetUrl }, poolsBuilt);
    }

    [Fact]
    public async Task Bind_ConnectionNotInTargetEnvironment_IsRefusedBeforeTheWrite()
    {
        using var fixture = await Fixture.CreateAsync(discovered: BothDiscovered);
        fixture.Connections.Setup(c => c.GetAsync("from-elsewhere", It.IsAny<CancellationToken>())).Returns(Task.FromResult<ConnectionInfo?>(null));

        var ex = await Assert.ThrowsAsync<RpcException>(() => fixture.Handler.ConnectionReferencesBindAsync(
            "cr_test", "from-elsewhere", TargetUrl));

        Assert.Equal(ErrorCodes.Operation.NotFound, ex.StructuredErrorCode);
        Assert.Equal(new[] { "env-target" }, fixture.CreatedFor);
        fixture.References.Verify(r => r.BindAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // M3: the target's ID cannot be resolved, so the connection cannot be checked: refused, nothing written.
    [Fact]
    public async Task Bind_TargetEnvironmentIdUnknown_IsRefusedBeforeTheWrite()
    {
        using var fixture = await Fixture.CreateAsync(discovered: Array.Empty<DiscoveredEnvironmentId>());

        var ex = await Assert.ThrowsAsync<RpcException>(() => fixture.Handler.ConnectionReferencesBindAsync(
            "cr_test", "typed-id", TargetUrl));

        Assert.Equal(ErrorCodes.Connection.EnvironmentNotFound, ex.StructuredErrorCode);
        fixture.References.Verify(r => r.BindAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // An API failure other than "not found" refuses the bind before the write, with the code connections/list gives
    // for the same answer. The real ConnectionService answers from a stubbed HTTP response.
    [Theory]
    [InlineData(HttpStatusCode.Forbidden, ErrorCodes.Auth.InsufficientPermissions)]
    [InlineData(HttpStatusCode.Unauthorized, ErrorCodes.Auth.InsufficientPermissions)]
    [InlineData(HttpStatusCode.InternalServerError, ErrorCodes.External.ServiceUnavailable)]
    public async Task Bind_ConnectionsApiFails_IsRefusedWithTheListsCodeBeforeTheWrite(HttpStatusCode status, string code)
    {
        using var fixture = await Fixture.CreateAsync(discovered: BothDiscovered);
        fixture.UseRealConnectionService(status);

        var bind = await Assert.ThrowsAsync<RpcException>(() => fixture.Handler.ConnectionReferencesBindAsync(
            "cr_test", "typed-id", TargetUrl));
        var list = await Assert.ThrowsAsync<RpcException>(() => fixture.Handler.ConnectionsListAsync(environmentUrl: TargetUrl));

        Assert.Equal(code, bind.StructuredErrorCode);
        Assert.Equal(list.StructuredErrorCode, bind.StructuredErrorCode);
        fixture.References.Verify(r => r.BindAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Bind_ConnectionInTargetEnvironment_Binds()
    {
        using var fixture = await Fixture.CreateAsync(discovered: BothDiscovered);
        fixture.Connections.Setup(c => c.GetAsync("target-1", It.IsAny<CancellationToken>())).ReturnsAsync(Connection("target-1"));
        fixture.References.Setup(r => r.BindAsync("cr_test", "target-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Reference("target-1"));

        var result = await fixture.Handler.ConnectionReferencesBindAsync("cr_test", "target-1", TargetUrl);

        Assert.Equal("Connected", result.Reference.ConnectionStatus);
        Assert.Equal(new[] { "env-target" }, fixture.CreatedFor);
        fixture.References.Verify(r => r.BindAsync("cr_test", "target-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Bind_Clearing_IsNotChecked(string? connectionId)
    {
        using var fixture = await Fixture.CreateAsync(discoveryFailure: new InvalidOperationException("must not be called"));
        fixture.References.Setup(r => r.BindAsync("cr_test", connectionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Reference(null));

        var result = await fixture.Handler.ConnectionReferencesBindAsync("cr_test", connectionId, TargetUrl);

        Assert.False(result.Reference.IsBound);
        Assert.Empty(fixture.CreatedFor);
    }

    // M2 for enrichment: list and get for another environment show that environment's status.
    [Fact]
    public async Task ListAndGet_ForAnotherEnvironment_AreEnrichedFromThatEnvironment()
    {
        using var fixture = await Fixture.CreateAsync(discovered: BothDiscovered);
        fixture.SetUpReferences();
        fixture.Connections.Setup(c => c.ListAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ConnectionInfo> { Connection("target-1") });
        fixture.Connections.Setup(c => c.GetAsync("target-1", It.IsAny<CancellationToken>())).ReturnsAsync(Connection("target-1"));

        var list = await fixture.Handler.ConnectionReferencesListAsync(environmentUrl: TargetUrl);
        var get = await fixture.Handler.ConnectionReferencesGetAsync("cr_test", TargetUrl);

        Assert.Equal("Connected", Assert.Single(list.References).ConnectionStatus);
        Assert.Equal("Connected", get.Reference.ConnectionStatus);
        Assert.Equal(new[] { "env-target", "env-target" }, fixture.CreatedFor);
    }

    [Fact]
    public async Task ListAndGet_TargetEnvironmentIdUnknown_AreNotEnriched()
    {
        using var fixture = await Fixture.CreateAsync(discovered: Array.Empty<DiscoveredEnvironmentId>());
        fixture.SetUpReferences();

        var list = await fixture.Handler.ConnectionReferencesListAsync(environmentUrl: TargetUrl);
        var get = await fixture.Handler.ConnectionReferencesGetAsync("cr_test", TargetUrl);

        Assert.Equal("N/A", Assert.Single(list.References).ConnectionStatus);
        Assert.Equal("N/A", get.Reference.ConnectionStatus);
        Assert.Empty(fixture.CreatedFor);
    }

    // #2633: the references are still listed, and the answer says that no status was read and why.
    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "Service principals have limited access")]
    [InlineData(HttpStatusCode.InternalServerError, "The Power Apps service answered with an error.")]
    public async Task ListAndGet_ConnectionsRefused_SayThatTheStatusIsMissingAndWhy(HttpStatusCode status, string reason)
    {
        using var fixture = await Fixture.CreateAsync(discovered: BothDiscovered);
        fixture.SetUpReferences();
        fixture.UseRealConnectionService(status);

        var list = await fixture.Handler.ConnectionReferencesListAsync(environmentUrl: TargetUrl);
        var get = await fixture.Handler.ConnectionReferencesGetAsync("cr_test", TargetUrl);

        Assert.Equal("N/A", Assert.Single(list.References).ConnectionStatus);
        Assert.Contains(reason, list.ConnectionStatusError);
        Assert.Equal(list.ConnectionStatusError, get.ConnectionStatusError);
    }

    [Fact]
    public async Task ListAndGet_ConnectionsRead_SayNothingAboutAMissingStatus()
    {
        using var fixture = await Fixture.CreateAsync(discovered: BothDiscovered);
        fixture.SetUpReferences();
        fixture.Connections.Setup(c => c.ListAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(new List<ConnectionInfo>());
        fixture.Connections.Setup(c => c.GetAsync("target-1", It.IsAny<CancellationToken>())).ReturnsAsync((ConnectionInfo?)null);

        Assert.Null((await fixture.Handler.ConnectionReferencesListAsync(environmentUrl: TargetUrl)).ConnectionStatusError);
        Assert.Null((await fixture.Handler.ConnectionReferencesGetAsync("cr_test", TargetUrl)).ConnectionStatusError);
    }

    /// <summary>A call that was cancelled ends. It is not a list without a status.</summary>
    [Fact]
    public async Task List_CancelledWhileConnectionsAreRead_Ends()
    {
        using var fixture = await Fixture.CreateAsync(discovered: BothDiscovered);
        fixture.SetUpReferences();
        using var cancel = new CancellationTokenSource();
        fixture.Connections.Setup(c => c.ListAsync(null, It.IsAny<CancellationToken>()))
            .Returns<string?, CancellationToken>((_, ct) => { cancel.Cancel(); return Task.FromCanceled<List<ConnectionInfo>>(cancel.Token); });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.Handler.ConnectionReferencesListAsync(environmentUrl: TargetUrl, cancellationToken: cancel.Token));
    }

    [Fact]
    public async Task DiscoveryCache_ReusedNameOnlyReadsTheCurrentIdentitysResults()
    {
        using var fixture = await Fixture.CreateAsync();
        var original = fixture.Collection.ActiveProfile!;
        var replacement = original.Clone();
        replacement.TenantId = "replacement-tenant";

        var originalId = DaemonConnectionPoolManager.CreateConnectionFingerprint(original);
        var replacementId = DaemonConnectionPoolManager.CreateConnectionFingerprint(replacement);
        fixture.Handler.CacheDiscoveredEnvironments("dev", originalId, [new() { EnvironmentId = "first" }]);
        Assert.Equal("first", Assert.Single(fixture.Handler.ReadDiscoveredEnvironments("dev", original)!).EnvironmentId);
        Assert.Null(fixture.Handler.ReadDiscoveredEnvironments("dev", replacement));

        fixture.Handler.CacheDiscoveredEnvironments("dev", replacementId, [new() { EnvironmentId = "second" }]);
        Assert.Equal("second", Assert.Single(fixture.Handler.ReadDiscoveredEnvironments("dev", replacement)!).EnvironmentId);
        Assert.Null(fixture.Handler.ReadDiscoveredEnvironments("dev", original));
    }

    [Fact]
    public async Task DiscoveryCache_FirstProvenAccountIdIsAcceptedAndPinned()
    {
        using var fixture = await Fixture.CreateAsync();
        var profile = fixture.Collection.ActiveProfile!;
        profile.ObjectId = "object";
        fixture.Handler.CacheDiscoveredEnvironments("dev", DaemonConnectionPoolManager.CreateConnectionFingerprint(profile),
            [new() { EnvironmentId = "first" }]);

        profile.HomeAccountId = "other.tenant";
        Assert.Null(fixture.Handler.ReadDiscoveredEnvironments("dev", profile));
        profile.HomeAccountId = "object.tenant";
        Assert.Equal("first", Assert.Single(fixture.Handler.ReadDiscoveredEnvironments("dev", profile)!).EnvironmentId);
        profile.HomeAccountId = "object.another-tenant";
        Assert.Null(fixture.Handler.ReadDiscoveredEnvironments("dev", profile));
        profile.HomeAccountId = null;
        Assert.Null(fixture.Handler.ReadDiscoveredEnvironments("dev", profile));
    }

    [Theory]
    [InlineData("Operation.Cancelled", 2)]
    [InlineData("Auth.SignInTimedOut", 2)]
    [InlineData("Auth.InteractiveSignInBlocked", 1)]
    public async Task EnvList_AfterASignInThatWasStopped_AsksAgain(string code, int asked)
    {
        using var fixture = await Fixture.CreateAsync();
        var calls = 0;
        fixture.Handler.DiscoverEnvironments = (_, _, _) =>
        {
            calls++;
            throw new AuthenticationException("The sign-in did not finish.", code);
        };

        await fixture.Handler.EnvListAsync();
        await fixture.Handler.EnvListAsync();

        // Any other failure is remembered for a while, so that a list does not repeat it.
        Assert.Equal(asked, calls);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory;
        private readonly ServiceProvider _authServices;
        private readonly ServiceProvider? _targetServices;
        public Mock<IDaemonConnectionPoolManager> Pools { get; } = new(MockBehavior.Strict);
        public Mock<IConnectionReferenceService> References { get; } = new();
        public Mock<IConnectionService> Connections { get; } = new();
        public List<string> CreatedFor { get; } = new();
        public ProfileCollection Collection { get; }
        public RpcMethodHandler Handler { get; }

        private Fixture(string directory, ProfileStore store, ProfileCollection collection, IDaemonConnectionPoolManager? manager,
            IReadOnlyList<DiscoveredEnvironmentId>? discovered, Exception? discoveryFailure)
        {
            _directory = directory;
            Collection = collection;
            _authServices = new ServiceCollection().AddSingleton(store)
                .AddSingleton(new EnvironmentConfigStore(Path.Combine(directory, "environments.json"))).AddUnprotectedEnvironments().BuildServiceProvider();
            if (manager is null)
            {
                References.Setup(r => r.GetFlowsUsingAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new List<FlowInfo>());
                _targetServices = new ServiceCollection().AddSingleton(References.Object).BuildServiceProvider();
                Pools.Setup(p => p.GetOrCreateCurrentServiceProviderAsync(It.Is<AuthProfile>(profile => profile.Name == "dev"), TargetUrl,
                    It.IsAny<Action<DeviceCodeInfo>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(_targetServices);
            }
            Handler = new RpcMethodHandler(manager ?? Pools.Object, _authServices)
            {
                ConnectionTargetResolver = new ConnectionTargetResolver(
                    (_, _) => discoveryFailure is null
                        ? Task.FromResult(discovered ?? Array.Empty<DiscoveredEnvironmentId>())
                        : Task.FromException<IReadOnlyList<DiscoveredEnvironmentId>>(discoveryFailure),
                    (_, environmentId, _, _) =>
                    {
                        CreatedFor.Add(environmentId);
                        return Task.FromResult(Connections.Object);
                    })
            };
        }

        /// <summary>The resolver creates the real connection service, whose HTTP calls all get <paramref name="status"/>.</summary>
        public void UseRealConnectionService(HttpStatusCode status)
        {
            var token = new Mock<IPowerPlatformTokenProvider>();
            token.Setup(t => t.GetFlowApiTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PowerPlatformToken
            {
                AccessToken = "test-token", ExpiresOn = DateTimeOffset.UtcNow.AddHours(1), Resource = "https://service.powerapps.com"
            });
            var http = new Mock<HttpMessageHandler>();
            http.Protected()
                .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync(() => new HttpResponseMessage(status) { Content = new StringContent("{}") });
            Handler.ConnectionTargetResolver = new ConnectionTargetResolver(
                (_, _) => Task.FromResult<IReadOnlyList<DiscoveredEnvironmentId>>(BothDiscovered),
                (_, environmentId, logger, _) => Task.FromResult<IConnectionService>(
                    new ConnectionService(token.Object, CloudEnvironment.Public, environmentId, logger, new HttpClient(http.Object))));
        }

        public void SetUpReferences()
        {
            References.Setup(r => r.ListAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ListResult<ConnectionReferenceInfo> { Items = new[] { Reference("target-1") }, TotalCount = 1 });
            References.Setup(r => r.GetAsync("cr_test", It.IsAny<CancellationToken>())).ReturnsAsync(Reference("target-1"));
        }

        public static async Task<Fixture> CreateAsync(
            IDaemonConnectionPoolManager? manager = null,
            IReadOnlyList<DiscoveredEnvironmentId>? discovered = null,
            Exception? discoveryFailure = null,
            AuthProfile? storedProfile = null)
        {
            var directory = Path.Combine(Path.GetTempPath(), "ppds-connections-target-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var store = new ProfileStore(Path.Combine(directory, "profiles.json"));
            var collection = await store.LoadAsync();
            collection.Add(storedProfile ?? Profile(), setAsActive: true);
            return new Fixture(directory, store, collection, manager, discovered, discoveryFailure);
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
