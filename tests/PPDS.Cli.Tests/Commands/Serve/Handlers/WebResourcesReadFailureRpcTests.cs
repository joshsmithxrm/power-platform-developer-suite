using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Solutions;
using PPDS.Cli.Services.WebResources;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Cli.Tests.Services.WebResources;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Serve.Handlers;

/// <summary>
/// #2010 over RPC, the path the extension's web resource editor uses: a failed read reaches the client with its own
/// code (it used to be <c>{ resource: null }</c> for the unpublished read, which opened an empty editor, or
/// <c>Operation.Internal</c>), and only a resource that does not exist is <c>{ resource: null }</c>.
/// Runs the real handler and the real <see cref="WebResourceService"/> over a fake pooled client.
/// </summary>
[Trait("Category", "Unit")]
public sealed class WebResourcesReadFailureRpcTests
{
    private const string Url = "https://offline.invalid";
    private const string Id = "55555555-5555-5555-5555-555555555555";

    public static TheoryData<string, string> Kinds => new()
    {
        { "throttled: number of requests", ErrorCodes.Connection.Throttled },
        { "missing privilege (raw fault)", ErrorCodes.Auth.InsufficientPermissions },
        { "missing privilege (PrivilegeDenied fault)", ErrorCodes.Auth.InsufficientPermissions },
        { "throttled: HTTP 429", ErrorCodes.Connection.Throttled },
        { "sign-in expired (pooled client)", ErrorCodes.Auth.Expired },
        { "connection: HTTP request failed", ErrorCodes.Connection.Failed },
        { "timeout", ErrorCodes.Connection.Timeout },
        { "other Dataverse fault", ErrorCodes.External.ServiceUnavailable },
    };

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Get_Unpublished_ReadFailure_IsAnRpcErrorWithItsCode(string kind, string expectedCode)
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(WebResourceContentReadFailureTests.Make(kind));
        using var rpc = await RpcFixture.CreateAsync(client);

        var ex = await Assert.ThrowsAsync<RpcException>(() => rpc.Handler.WebResourcesGetAsync(Id, published: false));

        Assert.Equal(expectedCode, ex.StructuredErrorCode);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Get_Published_ReadFailure_IsAnRpcErrorWithItsCode(string kind, string expectedCode)
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(WebResourceContentReadFailureTests.Make(kind));
        using var rpc = await RpcFixture.CreateAsync(client);

        var ex = await Assert.ThrowsAsync<RpcException>(() => rpc.Handler.WebResourcesGetAsync(Id, published: true));

        Assert.Equal(expectedCode, ex.StructuredErrorCode);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task GetModifiedOn_ReadFailure_IsAnRpcErrorWithItsCode(string kind, string expectedCode)
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(WebResourceContentReadFailureTests.Make(kind));
        using var rpc = await RpcFixture.CreateAsync(client);

        var ex = await Assert.ThrowsAsync<RpcException>(() => rpc.Handler.WebResourcesGetModifiedOnAsync(Id));

        Assert.Equal(expectedCode, ex.StructuredErrorCode);
    }

    [Fact]
    public async Task Get_Unpublished_DoesNotExist_IsResourceNull()
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(WebResourceContentReadFailureTests.DoesNotExist());
        using var rpc = await RpcFixture.CreateAsync(client);

        var response = await rpc.Handler.WebResourcesGetAsync(Id, published: false);

        Assert.Null(response.Resource);
    }

    [Fact]
    public async Task Get_Unpublished_Success_ReturnsTheDraft()
    {
        var draft = new Entity(WebResource.EntityLogicalName, Guid.Parse(Id))
        {
            [WebResource.Fields.Content] = Convert.ToBase64String("draft();"u8.ToArray()),
            [WebResource.Fields.Name] = "new_/app.js",
            [WebResource.Fields.WebResourceType] = new OptionSetValue(3),
        };
        var retrieved = new RetrieveUnpublishedResponse();
        retrieved.Results["Entity"] = draft;
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(retrieved);
        using var rpc = await RpcFixture.CreateAsync(client);

        var response = await rpc.Handler.WebResourcesGetAsync(Id, published: false);

        Assert.Equal("draft();", response.Resource?.Content);
    }

    [Fact]
    public async Task Update_UnknownId_StaysWebResourceNotFound_AndBinaryStaysNotEditable()
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection());
        using (var rpc = await RpcFixture.CreateAsync(client))
        {
            var missing = await Assert.ThrowsAsync<RpcException>(() => rpc.Handler.WebResourcesUpdateAsync(Id, "x"));
            Assert.Equal(ErrorCodes.WebResource.NotFound, missing.StructuredErrorCode);
        }

        var png = new Entity(WebResource.EntityLogicalName, Guid.Parse(Id))
        {
            [WebResource.Fields.Name] = "new_/logo.png",
            [WebResource.Fields.WebResourceType] = new OptionSetValue(5),
        };
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection([png]));
        using (var rpc = await RpcFixture.CreateAsync(client))
        {
            var binary = await Assert.ThrowsAsync<RpcException>(() => rpc.Handler.WebResourcesUpdateAsync(Id, "x"));
            Assert.Equal(ErrorCodes.WebResource.NotEditable, binary.StructuredErrorCode);
        }

        client.Verify(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private sealed class RpcFixture : IDisposable
    {
        private readonly string _path;
        private readonly ServiceProvider _auth;
        private readonly ServiceProvider _services;
        internal RpcMethodHandler Handler { get; }

        private RpcFixture(string path, ProfileStore store, Mock<IPooledClient> client)
        {
            _path = path;
            _auth = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
            var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
            pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(client.Object);
            var service = new WebResourceService(pool.Object, new Mock<ISolutionService>().Object,
                new InactiveFakeShakedownGuard(), NullLogger<WebResourceService>.Instance);
            _services = new ServiceCollection().AddSingleton<IWebResourceService>(service).BuildServiceProvider();
            var daemon = new Mock<IDaemonConnectionPoolManager>(MockBehavior.Strict);
            daemon.Setup(p => p.GetOrCreateServiceProviderAsync(It.IsAny<IReadOnlyList<string>>(), Url,
                It.IsAny<Action<DeviceCodeInfo>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(_services);
            Handler = new RpcMethodHandler(daemon.Object, _auth);
        }

        public static async Task<RpcFixture> CreateAsync(Mock<IPooledClient> client)
        {
            var path = Path.Combine(Path.GetTempPath(), "ppds-rpc-2010-" + Guid.NewGuid().ToString("N") + ".json");
            var store = new ProfileStore(path);
            var profiles = await store.LoadAsync(); // The file is absent; this initializes only the cached collection.
            profiles.Add(new AuthProfile { Name = "offline", Environment = new PPDS.Auth.Profiles.EnvironmentInfo { Url = Url } }, setAsActive: true);
            return new RpcFixture(path, store, client);
        }

        public void Dispose()
        {
            Assert.False(File.Exists(_path));
            Handler.Dispose();
            _services.Dispose();
            _auth.Dispose();
        }
    }
}
