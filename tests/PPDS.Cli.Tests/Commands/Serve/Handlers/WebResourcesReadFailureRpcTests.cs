using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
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
using PPDS.Cli.Tests.TestHelpers;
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
        { "sign-in expired (raw fault)", ErrorCodes.Auth.Expired },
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

    /// <summary>
    /// #2084, the extension's save conflict check: a modified-time reply that is null, lacks the time or is for
    /// another record is an <c>External.ServiceUnavailable</c> error, never <c>modifiedOn</c> missing ("deleted") or a
    /// time, and the read writes nothing.
    /// </summary>
    [Theory]
    [InlineData("null collection")]
    [InlineData("row without modifiedon")]
    [InlineData("row with null modifiedon")]
    [InlineData("modifiedon of the wrong kind")]
    [InlineData("row for another id")]
    [InlineData("row for another table")]
    public async Task GetModifiedOn_IncompleteReply_IsServiceUnavailable_AndWritesNothing(string kind)
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(WebResourceContentReadFailureTests.IncompleteModifiedOnReply(kind, Guid.Parse(Id))!);
        using var rpc = await RpcFixture.CreateAsync(client);

        var ex = await Assert.ThrowsAsync<RpcException>(() => rpc.Handler.WebResourcesGetModifiedOnAsync(Id));

        Assert.Equal(ErrorCodes.External.ServiceUnavailable, ex.StructuredErrorCode);
        client.Verify(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetModifiedOn_ZeroRows_IsModifiedOnNull()
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection());
        using var rpc = await RpcFixture.CreateAsync(client);

        var response = await rpc.Handler.WebResourcesGetModifiedOnAsync(Id);

        Assert.Null(response.ModifiedOn);
    }

    [Fact]
    public async Task Get_Published_DoesNotExistFault_IsServiceUnavailable_NotResourceNull()
    {
        // #2084: only the draft retrieve's missing-record fault means absence; the published query answers with rows.
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(WebResourceContentReadFailureTests.DoesNotExist());
        using var rpc = await RpcFixture.CreateAsync(client);

        var ex = await Assert.ThrowsAsync<RpcException>(() => rpc.Handler.WebResourcesGetAsync(Id, published: true));

        Assert.Equal(ErrorCodes.External.ServiceUnavailable, ex.StructuredErrorCode);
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

    // ---- #2084: an existing text resource returned without content is an error, never an empty editor ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Get_TextResourceWithoutContent_IsServiceUnavailable_NotAnEmptyEditor(bool published)
    {
        var row = WebResourceContentReadFailureTests.TextRow(null, type: 3, id: Guid.Parse(Id));
        using var rpc = await RpcFixture.CreateAsync(ClientReturning(row, published));

        var ex = await Assert.ThrowsAsync<RpcException>(() => rpc.Handler.WebResourcesGetAsync(Id, published));

        Assert.Equal(ErrorCodes.External.ServiceUnavailable, ex.StructuredErrorCode);
    }

    [Theory]
    [InlineData("null reply")]
    [InlineData("entity-less reply")]
    [InlineData("wrong reply type")]
    public async Task Get_Unpublished_MalformedReply_IsServiceUnavailable_NotResourceNull(string kind)
    {
        OrganizationResponse? reply = kind switch
        {
            "null reply" => null,
            "entity-less reply" => new RetrieveUnpublishedResponse(),
            _ => new OrganizationResponse(),
        };
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(reply!);
        using var rpc = await RpcFixture.CreateAsync(client);

        var ex = await Assert.ThrowsAsync<RpcException>(() => rpc.Handler.WebResourcesGetAsync(Id, published: false));

        Assert.Equal(ErrorCodes.External.ServiceUnavailable, ex.StructuredErrorCode);
    }

    [Fact]
    public async Task Get_Published_NoRow_IsResourceNull()
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection());
        using var rpc = await RpcFixture.CreateAsync(client);

        var response = await rpc.Handler.WebResourcesGetAsync(Id, published: true);

        Assert.Null(response.Resource);
        Assert.Equal("{}", System.Text.Json.JsonSerializer.Serialize(response));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Get_EmptyText_ReturnsEmptyContent(bool published)
    {
        var row = WebResourceContentReadFailureTests.TextRow(string.Empty, type: 3, id: Guid.Parse(Id));
        using var rpc = await RpcFixture.CreateAsync(ClientReturning(row, published));

        var response = await rpc.Handler.WebResourcesGetAsync(Id, published);

        Assert.NotNull(response.Resource);
        Assert.Equal(string.Empty, response.Resource.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Get_BinaryResourceWithoutContent_ReturnsItsMetadata(bool published)
    {
        var row = WebResourceContentReadFailureTests.TextRow(null, type: 5, id: Guid.Parse(Id));
        using var rpc = await RpcFixture.CreateAsync(ClientReturning(row, published));

        var response = await rpc.Handler.WebResourcesGetAsync(Id, published);

        Assert.NotNull(response.Resource);
        Assert.Equal(5, response.Resource.WebResourceType);
        Assert.Equal(Id, response.Resource.Id);
        Assert.Null(response.Resource.Content);
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(0, true)]
    [InlineData(5, false)]
    public async Task Get_AlternateProviderWithNullContent_FailsUnlessBinary(int type, bool fails)
    {
        var service = new Mock<IWebResourceService>(MockBehavior.Strict);
        service.Setup(s => s.GetContentAsync(Guid.Parse(Id), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebResourceContent(Guid.Parse(Id), "new_/app.js", type, null, null));
        using var rpc = await RpcFixture.CreateAsync(service.Object);

        if (fails)
        {
            var ex = await Assert.ThrowsAsync<RpcException>(() => rpc.Handler.WebResourcesGetAsync(Id));
            Assert.Equal(ErrorCodes.External.ServiceUnavailable, ex.StructuredErrorCode);
        }
        else
        {
            var response = await rpc.Handler.WebResourcesGetAsync(Id);
            Assert.NotNull(response.Resource);
            Assert.Null(response.Resource.Content);
        }
    }

    [Fact]
    public async Task Get_AlternateProviderWithNoResource_IsResourceNull()
    {
        var service = new Mock<IWebResourceService>(MockBehavior.Strict);
        service.Setup(s => s.GetContentAsync(Guid.Parse(Id), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.FromResult<WebResourceContent?>(null));
        using var rpc = await RpcFixture.CreateAsync(service.Object);

        var response = await rpc.Handler.WebResourcesGetAsync(Id);

        Assert.Null(response.Resource);
    }

    private static Mock<IPooledClient> ClientReturning(Entity row, bool published)
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        if (published)
        {
            client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new EntityCollection([row]));
        }
        else
        {
            client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(WebResourceContentReadFailureTests.DraftReply(row));
        }
        return client;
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

    // ---- #2278: the save sends the row version of its conflict check ----

    private static Entity VersionedScript() => new(WebResource.EntityLogicalName, Guid.Parse(Id))
    {
        RowVersion = "444",
        [WebResource.Fields.Name] = "new_/app.js",
        [WebResource.Fields.WebResourceType] = new OptionSetValue(3),
        [WebResource.Fields.ModifiedOn] = new DateTime(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc),
    };

    [Fact]
    public async Task Update_SendsTheRowVersionThatGetModifiedOnReturned()
    {
        var client = ClientReturning(VersionedScript(), published: true);
        using var rpc = await RpcFixture.CreateAsync(client);

        var check = await rpc.Handler.WebResourcesGetModifiedOnAsync(Id);
        await rpc.Handler.WebResourcesUpdateAsync(Id, "x", expectedRowVersion: check.RowVersion);

        Assert.Equal("444", check.RowVersion);
        client.Verify(c => c.ExecuteAsync(It.Is<UpdateRequest>(r => r.Target.RowVersion == "444"
            && r.ConcurrencyBehavior == ConcurrencyBehavior.IfRowVersionMatches), It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Update_RefusedForAnOutOfDateRowVersion_IsWebResourceConflict()
    {
        var client = ClientReturning(VersionedScript(), published: true);
        client.Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new System.ServiceModel.FaultException<OrganizationServiceFault>(
                new OrganizationServiceFault { ErrorCode = PPDS.Cli.Services.ConditionalUpdate.ConcurrencyVersionMismatch }));
        using var rpc = await RpcFixture.CreateAsync(client);

        var ex = await Assert.ThrowsAsync<RpcException>(() => rpc.Handler.WebResourcesUpdateAsync(Id, "x", expectedRowVersion: "443"));

        Assert.Equal(ErrorCodes.WebResource.Conflict, ex.StructuredErrorCode);
    }

    private sealed class RpcFixture : IDisposable
    {
        private readonly string _path;
        private readonly ServiceProvider _auth;
        private readonly ServiceProvider _services;
        internal RpcMethodHandler Handler { get; }

        private RpcFixture(string path, ProfileStore store, IWebResourceService service)
        {
            _path = path;
            _auth = new ServiceCollection().AddSingleton(store).AddUnprotectedEnvironments().BuildServiceProvider();
            _services = new ServiceCollection().AddSingleton(service).BuildServiceProvider();
            var daemon = new Mock<IDaemonConnectionPoolManager>(MockBehavior.Strict);
            daemon.Setup(p => p.GetOrCreateCurrentServiceProviderAsync(It.Is<AuthProfile>(profile => profile.Name == "offline"), Url,
                It.IsAny<Action<DeviceCodeInfo>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(_services);
            Handler = new RpcMethodHandler(daemon.Object, _auth);
        }

        public static Task<RpcFixture> CreateAsync(Mock<IPooledClient> client)
        {
            var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
            pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(client.Object);
            return CreateAsync(new WebResourceService(pool.Object, new Mock<ISolutionService>().Object,
                new InactiveFakeShakedownGuard(), NullLogger<WebResourceService>.Instance));
        }

        /// <summary>The real handler over any <see cref="IWebResourceService"/>, including an alternate provider.</summary>
        public static async Task<RpcFixture> CreateAsync(IWebResourceService service)
        {
            var path = Path.Combine(Path.GetTempPath(), "ppds-rpc-2010-" + Guid.NewGuid().ToString("N") + ".json");
            var store = new ProfileStore(path);
            var profiles = await store.LoadAsync(); // The file is absent; this initializes only the cached collection.
            profiles.Add(new AuthProfile { Name = "offline", Environment = new PPDS.Auth.Profiles.EnvironmentInfo { Url = Url } }, setAsActive: true);
            return new RpcFixture(path, store, service);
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
