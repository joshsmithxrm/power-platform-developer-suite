using Microsoft.Extensions.DependencyInjection;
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

    // GH #2018: plugins/registerAssembly selects the assembly to update by name, so a name shared by two
    // registered assemblies (side-by-side versions) is refused before the upload instead of overwriting one.
    [Fact]
    public async Task Rpc_RegisterAssembly_NameMatchingTwoAssemblies_IsRefusedBeforeAnyWrite()
    {
        var first = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
        var second = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
        var client = new Mock<PPDS.Dataverse.Pooling.IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<Microsoft.Xrm.Sdk.Query.QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new Microsoft.Xrm.Sdk.EntityCollection(new List<Microsoft.Xrm.Sdk.Entity>
            {
                new PPDS.Dataverse.Generated.PluginAssembly { Id = second, Name = "Contoso.Plugins", Version = "2.0.0.0" },
                new PPDS.Dataverse.Generated.PluginAssembly { Id = first, Name = "Contoso.Plugins", Version = "1.0.0.0" }
            }));
        var pool = new Mock<PPDS.Dataverse.Pooling.IDataverseConnectionPool>(MockBehavior.Strict);
        pool.Setup(p => p.GetClientAsync(It.IsAny<PPDS.Dataverse.Client.DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        var registration = new PluginRegistrationService(pool.Object, new PPDS.Cli.Tests.Services.Shared.InactiveFakeShakedownGuard(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginRegistrationService>.Instance);
        using var fixture = await RpcFixture.CreateAsync(registration);

        var ex = await Assert.ThrowsAsync<RpcException>(() =>
            fixture.Handler.PluginsRegisterAssemblyAsync("Contoso.Plugins", Convert.ToBase64String(PluginPackageTestFixture.CreateAssembly("Contoso.Plugins"))));

        Assert.Equal(ErrorCodes.Validation.InvalidValue, ex.StructuredErrorCode);
        Assert.Contains($"{first} (version 1.0.0.0)", ex.Message);
        Assert.Contains($"{second} (version 2.0.0.0)", ex.Message);
        Assert.All(client.Invocations.Select(i => i.Method.Name),
            name => Assert.Contains(name, new[] { "RetrieveMultipleAsync", "DisposeAsync", "Dispose" }));
    }

    // GH #2018: one match is updated in place; no match is created.
    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public async Task Rpc_RegisterAssembly_NameMatchingOneOrNoAssembly_UpdatesItOrCreatesOne(int matches)
    {
        var existing = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
        var created = Guid.Parse("aaaaaaaa-0000-0000-0000-0000000000cc");
        var rows = matches == 1
            ? new List<Microsoft.Xrm.Sdk.Entity> { new PPDS.Dataverse.Generated.PluginAssembly { Id = existing, Name = "Contoso.Plugins", Version = "1.0.0.0" } }
            : new List<Microsoft.Xrm.Sdk.Entity>();
        var client = new Mock<PPDS.Dataverse.Pooling.IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<Microsoft.Xrm.Sdk.Query.QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new Microsoft.Xrm.Sdk.EntityCollection(rows));
        client.Setup(c => c.CreateAsync(It.IsAny<Microsoft.Xrm.Sdk.Entity>(), It.IsAny<CancellationToken>())).ReturnsAsync(created);
        var pool = new Mock<PPDS.Dataverse.Pooling.IDataverseConnectionPool>(MockBehavior.Strict);
        pool.Setup(p => p.GetClientAsync(It.IsAny<PPDS.Dataverse.Client.DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        var registration = new PluginRegistrationService(pool.Object, new PPDS.Cli.Tests.Services.Shared.InactiveFakeShakedownGuard(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginRegistrationService>.Instance);
        using var fixture = await RpcFixture.CreateAsync(registration);

        var response = await fixture.Handler.PluginsRegisterAssemblyAsync("Contoso.Plugins", Convert.ToBase64String(PluginPackageTestFixture.CreateAssembly("Contoso.Plugins")));

        if (matches == 1)
        {
            Assert.Equal(existing.ToString(), response.Id);
            client.Verify(c => c.UpdateAsync(It.Is<Microsoft.Xrm.Sdk.Entity>(e => e.Id == existing), It.IsAny<CancellationToken>()), Times.Once);
            client.Verify(c => c.CreateAsync(It.IsAny<Microsoft.Xrm.Sdk.Entity>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        else
        {
            Assert.Equal(created.ToString(), response.Id);
            client.Verify(c => c.UpdateAsync(It.IsAny<Microsoft.Xrm.Sdk.Entity>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    // GH #2018: plugins/registerStep looks an existing step up by name on its plugin type; a name two steps
    // there share is refused with its code and candidates, not the daemon's redacted internal error.
    [Fact]
    public async Task Rpc_RegisterStep_NameSharedByTwoStepsOnTheType_IsRefusedWithCandidatesBeforeAnyWrite()
    {
        var typeId = Guid.Parse("dddddddd-0000-0000-0000-000000000001");
        var first = Guid.Parse("eeeeeeee-0000-0000-0000-000000000001");
        var second = Guid.Parse("eeeeeeee-0000-0000-0000-000000000002");
        var client = new Mock<PPDS.Dataverse.Pooling.IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<Microsoft.Xrm.Sdk.Query.QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Microsoft.Xrm.Sdk.Query.QueryBase q, CancellationToken _) =>
                ((Microsoft.Xrm.Sdk.Query.QueryExpression)q).EntityName switch
                {
                    PPDS.Dataverse.Generated.SdkMessageProcessingStep.EntityLogicalName => new Microsoft.Xrm.Sdk.EntityCollection(new List<Microsoft.Xrm.Sdk.Entity>
                    {
                        new(PPDS.Dataverse.Generated.SdkMessageProcessingStep.EntityLogicalName, first),
                        new(PPDS.Dataverse.Generated.SdkMessageProcessingStep.EntityLogicalName, second)
                    }),
                    var other => new Microsoft.Xrm.Sdk.EntityCollection(new List<Microsoft.Xrm.Sdk.Entity> { new(other, Guid.NewGuid()) })
                });
        var pool = new Mock<PPDS.Dataverse.Pooling.IDataverseConnectionPool>(MockBehavior.Strict);
        pool.Setup(p => p.GetClientAsync(It.IsAny<PPDS.Dataverse.Client.DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        var registration = new PluginRegistrationService(pool.Object, new PPDS.Cli.Tests.Services.Shared.InactiveFakeShakedownGuard(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginRegistrationService>.Instance);
        using var fixture = await RpcFixture.CreateAsync(registration);

        var ex = await Assert.ThrowsAsync<RpcException>(() =>
            fixture.Handler.PluginsRegisterStepAsync(typeId.ToString(), "Update", "account", "PostOperation", name: "Shared step"));

        Assert.Equal(ErrorCodes.Validation.InvalidValue, ex.StructuredErrorCode);
        Assert.Contains(first.ToString(), ex.Message);
        Assert.Contains(second.ToString(), ex.Message);
        Assert.All(client.Invocations.Select(i => i.Method.Name),
            name => Assert.Contains(name, new[] { "RetrieveMultipleAsync", "DisposeAsync", "Dispose" }));
    }

    // GH #2267: registering never changes an existing step, whether its name was given or generated.
    [Theory]
    [InlineData(null, "Update of account")]
    [InlineData(" ", "Update of account")]
    [InlineData("Mine", "Mine")]
    public async Task Rpc_RegisterStep_NameThatExists_IsRefusedWithItsCodeBeforeAnyWrite(string? name, string taken)
    {
        using var fixture = await RpcFixture.CreateAsync(_service);

        var ex = await Assert.ThrowsAsync<RpcException>(() =>
            fixture.Handler.PluginsRegisterStepAsync(Guid.NewGuid().ToString(), "Update", "account", "PostOperation", name: name, secureConfiguration: "synthetic"));

        Assert.Equal(ErrorCodes.Operation.Duplicate, ex.StructuredErrorCode);
        Assert.Contains($"'{taken}' already exists", ex.Message);
        Assert.Contains(_existing.Id.ToString(), ex.Message);
        Assert.Empty(_writes);
        _client.Verify(c => c.CreateAsync(It.IsAny<Microsoft.Xrm.Sdk.Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Rpc_RegisterImage_NameThatExists_IsRefusedWithItsCodeBeforeAnyWrite()
    {
        using var fixture = await RpcFixture.CreateAsync(_service);

        var ex = await Assert.ThrowsAsync<RpcException>(() =>
            fixture.Handler.PluginsRegisterImageAsync(Guid.NewGuid().ToString(), "pre", "PostImage", messageName: "Update"));

        Assert.Equal(ErrorCodes.Operation.Duplicate, ex.StructuredErrorCode);
        Assert.Contains("'pre' already exists on this step", ex.Message);
        Assert.Contains(_existing.Id.ToString(), ex.Message);
        Assert.Empty(_writes);
        _client.Verify(c => c.CreateAsync(It.IsAny<Microsoft.Xrm.Sdk.Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // GH #2239, GH #2131: the refusals reach the caller with their code and message.
    [Fact]
    public async Task Rpc_ServiceEndpointAndDataProviderRefusals_KeepTheirCodeAndMessage()
    {
        var client = new Mock<PPDS.Dataverse.Pooling.IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<Microsoft.Xrm.Sdk.Query.QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Microsoft.Xrm.Sdk.Query.QueryBase q, CancellationToken _) =>
            {
                var entity = ((Microsoft.Xrm.Sdk.Query.QueryExpression)q).EntityName;
                return new Microsoft.Xrm.Sdk.EntityCollection(new List<Microsoft.Xrm.Sdk.Entity> { new(entity, Guid.NewGuid()), new(entity, Guid.NewGuid()) });
            });
        var pool = new Mock<PPDS.Dataverse.Pooling.IDataverseConnectionPool>(MockBehavior.Strict);
        pool.Setup(p => p.GetClientAsync(It.IsAny<PPDS.Dataverse.Client.DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        var guard = new PPDS.Cli.Tests.Services.Shared.InactiveFakeShakedownGuard();
        PPDS.Cli.Services.IServiceEndpointService endpoints = new PPDS.Cli.Services.ServiceEndpointService(pool.Object, guard,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PPDS.Cli.Services.ServiceEndpointService>.Instance);
        PPDS.Cli.Services.IDataProviderService providers = new PPDS.Cli.Services.DataProviderService(pool.Object, guard,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PPDS.Cli.Services.DataProviderService>.Instance);
        using var fixture = await RpcFixture.CreateAsync(_service, configure: s => s.AddSingleton(endpoints).AddSingleton(providers));
        var handler = fixture.Handler;
        var id = Guid.NewGuid().ToString();

        var calls = new (Func<Task> Call, string Code, string Text)[]
        {
            (() => handler.ServiceEndpointsRegisterAsync("n", "Quue", namespaceAddress: "sb://x", path: "p", authType: "SASKey"), ErrorCodes.ServiceEndpoint.ValidationFailed, "'Quue'"),
            (() => handler.ServiceEndpointsRegisterAsync("n", "Webhook", url: "https://example.com", authType: "Key"), ErrorCodes.ServiceEndpoint.ValidationFailed, "'Key'"),
            (() => handler.ServiceEndpointsUpdateAsync(id, authType: "Key"), ErrorCodes.ServiceEndpoint.ValidationFailed, "'Key'"),
            (() => handler.DataProvidersGetAsync("shared"), ErrorCodes.Validation.InvalidValue, "ambiguous"),
            (() => handler.DataSourcesGetAsync("shared"), ErrorCodes.Validation.InvalidValue, "ambiguous"),
            (() => handler.DataSourcesUnregisterAsync(id, force: true), ErrorCodes.DataSource.HasDependents, "Nothing was deleted")
        };
        foreach (var (call, code, text) in calls)
        {
            var ex = await Assert.ThrowsAsync<RpcException>(call);
            Assert.Equal(code, ex.StructuredErrorCode);
            Assert.Contains(text, ex.Message);
        }
        Assert.All(client.Invocations.Select(i => i.Method.Name),
            method => Assert.Contains(method, new[] { "RetrieveMultipleAsync", "DisposeAsync", "Dispose" }));
    }

    // GH #2018: customApis/setPlugin passes the service's ambiguity refusal on with its code and
    // candidate ids rather than the daemon's redacted internal error.
    [Fact]
    public async Task Rpc_SetPlugin_AmbiguousPluginTypeName_IsReportedWithItsCodeAndCandidates()
    {
        var apiId = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
        var first = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
        var second = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
        var refusal = PluginNameAmbiguity.Create("Plugin type", "Contoso.Plugins.Handler",
            [(first, first.ToString()), (second, second.ToString())], moreRecords: false);
        var customApis = new Mock<PPDS.Cli.Services.ICustomApiService>(MockBehavior.Strict);
        customApis.Setup(s => s.GetAsync("contoso_Run", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PPDS.Cli.Services.CustomApiInfo { Id = apiId, UniqueName = "contoso_Run" });
        customApis.Setup(s => s.SetPluginTypeAsync(apiId, "Contoso.Plugins.Handler", null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(refusal);
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        using var fixture = await RpcFixture.CreateAsync(registration.Object, customApis: customApis.Object);

        var ex = await Assert.ThrowsAsync<RpcException>(() =>
            fixture.Handler.CustomApisSetPluginAsync("contoso_Run", "Contoso.Plugins.Handler"));

        Assert.Equal(ErrorCodes.Validation.InvalidValue, ex.StructuredErrorCode);
        Assert.Contains(first.ToString(), ex.Message);
        Assert.Contains(second.ToString(), ex.Message);
    }
}
