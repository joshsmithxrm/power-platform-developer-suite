using System.Reflection;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk.Organization;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using StreamJsonRpc;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Serve.Handlers;

/// <summary>
/// #1722: every request that writes to Dataverse is refused for a protected environment, before the daemon connects to
/// it, unless that request confirms the environment. The requests are found by reflection, so a new one is covered, or
/// fails here until somebody says that it does not write.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DaemonWriteConfirmationTests : IDisposable
{
    private const string Url = "https://target.crm.dynamics.com";
    private const string Id = "0ccccccc-0000-0000-0000-000000000001";

    /// <summary>
    /// Requests that change nothing in Dataverse. Some write on this computer: profiles, settings, the query history and
    /// a deployment settings file.
    /// </summary>
    private static readonly string[] WritesNothingToDataverse =
    [
        "_heartbeat", "daemon/hello",
        "auth/cancelBrowserSignIn", "auth/list", "auth/select", "auth/who",
        "profiles/create", "profiles/delete", "profiles/invalidate", "profiles/rename",
        "env/config/get", "env/config/remove", "env/config/set", "env/list", "env/select", "env/who",
        "connectionReferences/analyze", "connectionReferences/get", "connectionReferences/list", "connections/list",
        "customApis/get", "customApis/list",
        "dataProviders/get", "dataProviders/list", "dataSources/get", "dataSources/list",
        "environmentVariables/get", "environmentVariables/list", "environmentVariables/syncDeploymentSettings",
        "importJobs/get", "importJobs/list",
        "metadata/entities", "metadata/entity", "metadata/globalOptionSet", "metadata/globalOptionSets",
        "pluginTraces/get", "pluginTraces/list", "pluginTraces/timeline", "pluginTraces/traceLevel",
        "plugins/downloadBinary", "plugins/entityAttributes", "plugins/get", "plugins/list", "plugins/messages",
        "plugins/resolveNewPackage",
        "query/complete", "query/export", "query/fetch", "query/history/delete", "query/history/list", "query/sql", "query/validate",
        "serviceEndpoints/get", "serviceEndpoints/list",
        "solutions/components", "solutions/list",
        "webResources/get", "webResources/getModifiedOn", "webResources/list",
    ];

    private readonly string _directory = Directory.CreateTempSubdirectory("ppds-daemon-writes-").FullName;
    private readonly ProfileStore _profiles;
    private readonly ServiceProvider _services;
    private readonly RpcMethodHandler _daemon;
    private EnvironmentType? _savedType = EnvironmentType.Production;
    private int _connected;

    /// <summary>What the first connection gives, where the daemon asks the environment for its type.</summary>
    private ServiceProvider? _environment;

    public DaemonWriteConfirmationTests()
    {
        _profiles = new ProfileStore(Path.Combine(_directory, "profiles.json"));
        _services = new ServiceCollection().AddSingleton(_profiles).AddEnvironmentsSavedAs(_ => _savedType).BuildServiceProvider();

        // Reaching the connection is as far as these tests go: it means that the write was let through.
        var pools = new Mock<IDaemonConnectionPoolManager>(MockBehavior.Strict);
        pools.Setup(p => p.GetOrCreateCurrentServiceProviderAsync(
                It.IsAny<AuthProfile>(), Url, It.IsAny<Action<DeviceCodeInfo>?>(), It.IsAny<CancellationToken>()))
            .Returns(() => ++_connected == 1 && _environment is { } answers
                ? Task.FromResult<IServiceProvider>(answers)
                : Task.FromException<IServiceProvider>(new LetThrough()));
        _daemon = new RpcMethodHandler(pools.Object, _services);
    }

    public void Dispose()
    {
        _daemon.Dispose();
        _services.Dispose();
        _profiles.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void EveryRequest_EitherTakesAConfirmation_OrIsListedAsWritingNothing()
        => Assert.Equal(
            WritesNothingToDataverse.Order(StringComparer.Ordinal),
            Requests().Where(r => !TakesConfirmation(r.Method)).Select(r => r.Name).Order(StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AWriteToAProtectedEnvironment_IsRefusedBeforeConnecting_UnlessItConfirmsTheEnvironment(string request, bool byId)
    {
        foreach (var type in new EnvironmentType?[] { EnvironmentType.Production, EnvironmentType.Unknown })
        {
            _savedType = type;

            var refusal = await Assert.ThrowsAsync<RpcException>(() => CallAsync(request, byId));
            Assert.Equal(EnvironmentConfirmationErrorCodes.Required, refusal.StructuredErrorCode);
            Assert.Contains(request, refusal.Message);
            var asked = Assert.IsType<RpcErrorData>(refusal.ErrorData).ProtectedEnvironment!;
            Assert.Equal((Url, type == EnvironmentType.Production ? "Production" : null), (asked.Url, asked.Type));

            var other = await Assert.ThrowsAsync<RpcException>(() => CallAsync(request, byId, "https://other.crm.dynamics.com"));
            Assert.Equal(EnvironmentConfirmationErrorCodes.TargetMismatch, other.StructuredErrorCode);
            Assert.Equal(0, _connected);

            await Assert.ThrowsAsync<LetThrough>(() => CallAsync(request, byId, Url + "/"));
            Assert.Equal(1, _connected);

            // The daemon runs as long as the editor, so what was confirmed once does not cover the next request.
            var again = await Assert.ThrowsAsync<RpcException>(() => CallAsync(request, byId));
            Assert.Equal(EnvironmentConfirmationErrorCodes.Required, again.StructuredErrorCode);
            Assert.Equal(1, _connected);
            _connected = 0;
        }
    }

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AWriteToAnotherEnvironment_NeedsNoConfirmation_ButAWrongOneIsRefused(string request, bool byId)
    {
        _savedType = EnvironmentType.Sandbox;

        var other = await Assert.ThrowsAsync<RpcException>(() => CallAsync(request, byId, "https://other.crm.dynamics.com"));
        Assert.Equal(EnvironmentConfirmationErrorCodes.TargetMismatch, other.StructuredErrorCode);

        await Assert.ThrowsAsync<LetThrough>(() => CallAsync(request, byId));
        Assert.Equal(1, _connected);
    }

    /// <summary>
    /// With no saved type, the environment is asked. A sandbox is let through; anything else, and an environment that
    /// does not answer, is refused before the request itself starts.
    /// </summary>
    [Theory]
    [InlineData(OrganizationType.CustomerTest, null)]
    [InlineData(OrganizationType.Developer, null)]
    [InlineData(OrganizationType.Customer, "Production")]
    [InlineData(null, "")]
    public async Task AWriteToAnEnvironmentWithNoSavedType_GoesByTheTypeThatDataverseReports(OrganizationType? reported, string? refusedAs)
    {
        _savedType = null;
        _environment = Answering(reported);

        var write = () => CallAsync("webResources/publishAll", byId: false);

        if (refusedAs is null)
        {
            // Past the check: the second connection is the one that the write itself takes.
            await Assert.ThrowsAsync<LetThrough>(write);
            Assert.Equal(2, _connected);
            return;
        }

        var refusal = await Assert.ThrowsAsync<RpcException>(write);
        Assert.Equal(EnvironmentConfirmationErrorCodes.Required, refusal.StructuredErrorCode);
        var asked = Assert.IsType<RpcErrorData>(refusal.ErrorData).ProtectedEnvironment!;
        Assert.Equal((Url, refusedAs.Length == 0 ? null : refusedAs), (asked.Url, asked.Type));
        Assert.Equal(1, _connected);

        // Confirmed, it is not asked: the one connection is the write's.
        _connected = 0;
        _environment = null;
        await Assert.ThrowsAsync<LetThrough>(() => CallAsync("webResources/publishAll", byId: false, Url));
        Assert.Equal(1, _connected);
    }

    /// <summary>The panel uses one address, and the user saved Production under another one of the same sandbox.</summary>
    [Fact]
    public async Task AWriteToASandboxThatIsSavedAsProductionUnderAnotherAddress_IsRefused()
    {
        const string other = "https://target.api.crm.dynamics.com/";
        using var configs = new EnvironmentConfigStore(Path.Combine(_directory, "environments.json"));
        await configs.SaveConfigAsync(other, type: EnvironmentType.Production);
        using var services = new ServiceCollection().AddSingleton(_profiles)
            .AddSingleton<PPDS.Cli.Infrastructure.Safety.IShakedownGuard>(new Services.Shared.InactiveFakeShakedownGuard())
            .AddSingleton<IEnvironmentConfigService>(new EnvironmentConfigService(configs)).BuildServiceProvider();
        var client = new Mock<IPooledClient>();
        var sandbox = new OrganizationDetail { OrganizationType = OrganizationType.CustomerTest };
        sandbox.Endpoints.Add(EndpointType.WebApplication, Url + "/");
        sandbox.Endpoints.Add(EndpointType.OrganizationService, other + "XRMServices/2011/Organization.svc");
        client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveCurrentOrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RetrieveCurrentOrganizationResponse { Results = { ["Detail"] = sandbox } });
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        using var connection = new ServiceCollection().AddSingleton(pool.Object).BuildServiceProvider();
        var pools = new Mock<IDaemonConnectionPoolManager>();
        pools.Setup(p => p.GetOrCreateCurrentServiceProviderAsync(
                It.IsAny<AuthProfile>(), Url, It.IsAny<Action<DeviceCodeInfo>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(connection);
        await SaveProfileAsync();
        using var daemon = new RpcMethodHandler(pools.Object, services);

        var refusal = await Assert.ThrowsAsync<RpcException>(() => daemon.WebResourcesPublishAllAsync());

        Assert.Equal(EnvironmentConfirmationErrorCodes.Required, refusal.StructuredErrorCode);
        var asked = Assert.IsType<RpcErrorData>(refusal.ErrorData).ProtectedEnvironment!;
        Assert.Equal((Url, "Production"), (asked.Url, asked.Type));
        client.Verify(c => c.ExecuteAsync(It.Is<Microsoft.Xrm.Sdk.OrganizationRequest>(r => r is PublishAllXmlRequest), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static ServiceProvider Answering(OrganizationType? type)
    {
        var client = new Mock<IPooledClient>();
        var answer = client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveCurrentOrganizationRequest>(), It.IsAny<CancellationToken>()));
        if (type is null)
            answer.ThrowsAsync(new TimeoutException());
        else
        {
            var organization = new OrganizationDetail { OrganizationType = type.Value };
            organization.Endpoints.Add(EndpointType.WebApplication, Url + "/");
            answer.ReturnsAsync(new RetrieveCurrentOrganizationResponse { Results = { ["Detail"] = organization } });
        }
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        return new ServiceCollection().AddSingleton(pool.Object).BuildServiceProvider();
    }

    [Fact]
    public async Task ADryRun_NeedsNoConfirmation()
    {
        var checks = Requests().Where(r => TakesConfirmation(r.Method) && r.Method.GetParameters().Any(p => p.Name == "dryRun")).ToList();
        Assert.Equal(4, checks.Count);
        foreach (var (name, _) in checks)
            await Assert.ThrowsAsync<LetThrough>(() => CallAsync(name, byId: false, dryRun: true));
        Assert.Equal(checks.Count, _connected);
    }

    /// <summary>With the address left out, the target is the profile's saved environment, so that is what counts.</summary>
    [Fact]
    public async Task WithoutAnAddress_TheProfilesSavedEnvironmentIsChecked()
    {
        await SaveProfileAsync();

        var refusal = await Assert.ThrowsAsync<RpcException>(() => _daemon.WebResourcesPublishAllAsync());
        Assert.Equal(EnvironmentConfirmationErrorCodes.Required, refusal.StructuredErrorCode);

        await Assert.ThrowsAsync<LetThrough>(() => _daemon.WebResourcesPublishAllAsync(confirmEnvironment: Url));
    }

    public static TheoryData<string, bool> Writes()
    {
        var data = new TheoryData<string, bool>();
        foreach (var (name, method) in Requests().Where(r => TakesConfirmation(r.Method)))
        {
            data.Add(name, false);
            // These two find the record by its name or by its id, in separate code.
            if (name is "plugins/registerAssembly" or "plugins/registerPackage")
                data.Add(name, true);
        }

        return data;
    }

    private static IEnumerable<(string Name, MethodInfo Method)> Requests()
        => typeof(RpcMethodHandler).GetMethods()
            .Select(m => (m.GetCustomAttribute<JsonRpcMethodAttribute>()?.Name, m))
            .Where(m => m.Name is not null)!;

    private static bool TakesConfirmation(MethodInfo method) => method.GetParameters().Any(p => p.Name == "confirmEnvironment");

    private Task SaveProfileAsync() => _profiles.SaveAsync(new ProfileCollection
    {
        ActiveProfileIndex = 1,
        Profiles =
        [
            new AuthProfile
            {
                Index = 1, Name = "dev", AuthMethod = AuthMethod.DeviceCode,
                Environment = new PPDS.Auth.Profiles.EnvironmentInfo { Url = Url, DisplayName = "Target" },
            },
        ],
    });

    private async Task CallAsync(string request, bool byId, string? confirm = null, bool dryRun = false)
    {
        await SaveProfileAsync();
        var method = Requests().Single(r => r.Name == request).Method;
        var arguments = method.GetParameters().Select(p => (p.Name, p.ParameterType) switch
        {
            ("environmentUrl", _) => Url,
            ("confirmEnvironment", _) => confirm,
            ("dryRun", _) => dryRun,
            ("content", _) => "QQ==",
            ("id", _) when p.HasDefaultValue => byId ? Id : null,
            ("name", _) when p.HasDefaultValue => byId ? null : "x",
            ("ids", _) => new[] { Id },
            ("displayName", _) => "x",
            ("columnType", _) => "String",
            ("level", _) => "Off",
            (_, { } type) when type == typeof(CancellationToken) => CancellationToken.None,
            _ when p.HasDefaultValue => p.DefaultValue,
            (_, { } type) when type == typeof(string) => p.Name!.EndsWith("Id", StringComparison.Ordinal) || p.Name == "id" ? Id : "x",
            (_, { } type) when type == typeof(string[]) => new[] { "x" },
            (_, { } type) => Activator.CreateInstance(type),
        }).ToArray();
        await (Task)method.Invoke(_daemon, arguments)!;
    }

    /// <summary>The daemon passes a cancellation on as it is, so it cannot be taken for one of its own refusals.</summary>
    private sealed class LetThrough : OperationCanceledException;
}
