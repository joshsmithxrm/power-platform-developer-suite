using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nerdbank.Streams;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Plugins.Models;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Services;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Tests.Shared;
using StreamJsonRpc;
using Xunit;
using PluginAssemblyInfo = PPDS.Cli.Plugins.Registration.PluginAssemblyInfo;
using PluginImageInfo = PPDS.Cli.Plugins.Registration.PluginImageInfo;
using PluginStepInfo = PPDS.Cli.Plugins.Registration.PluginStepInfo;

namespace PPDS.Cli.Tests.Commands.Serve.Handlers;

/// <summary>
/// The daemon side of the extension's plugin request contract (#1730). The fixture
/// <c>tests/fixtures/rpc-contracts/extension-plugin-requests.json</c> lists the exact params the
/// extension's DaemonClient sends (checked on that side by <c>pluginRpcContract.test.ts</c>); these
/// tests check that each handler declares every one of them and receives every parameter it requires.
/// </summary>
[Trait("Category", "Unit")]
public class ExtensionRpcContractTests
{
    private static readonly string FixturePath = Path.Combine(
        PathHelpers.RepoRoot(), "tests", "fixtures", "rpc-contracts", "extension-plugin-requests.json");

    public static TheoryData<string, int> Requests()
    {
        var data = new TheoryData<string, int>();
        var requests = ReadRequests();
        for (var i = 0; i < requests.Count; i++) data.Add(requests[i].Method, i);
        return data;
    }

    [Theory]
    [MemberData(nameof(Requests))]
    public void Handler_DeclaresEverySentParam_AndEveryRequiredParamIsSent(string method, int index)
    {
        var request = ReadRequests()[index];
        var handler = typeof(RpcMethodHandler)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Single(m => m.GetCustomAttribute<JsonRpcMethodAttribute>()?.Name == method);
        var declared = handler.GetParameters()
            .Where(p => p.ParameterType != typeof(CancellationToken))
            .ToDictionary(p => p.Name!, StringComparer.Ordinal);

        var undeclared = request.Params.Keys.Where(name => !declared.ContainsKey(name)).ToList();
        var missing = declared.Values.Where(p => !p.IsOptional && !request.Params.ContainsKey(p.Name!))
            .Select(p => p.Name).ToList();

        Assert.True(undeclared.Count == 0, $"{method} is sent params its handler does not declare: {string.Join(", ", undeclared)}");
        Assert.True(missing.Count == 0, $"{method} is not sent required params: {string.Join(", ", missing)}");
        foreach (var (name, value) in request.Params)
        {
            var type = Nullable.GetUnderlyingType(declared[name].ParameterType) ?? declared[name].ParameterType;
            var expected = type == typeof(bool) ? new[] { JsonValueKind.True, JsonValueKind.False }
                : type == typeof(int) ? [JsonValueKind.Number]
                : type.IsArray ? [JsonValueKind.Array]
                : new[] { JsonValueKind.String };
            Assert.True(expected.Contains(value.ValueKind), $"{method}.{name} is sent as {value.ValueKind}, the handler takes {type.Name}");
        }
    }

    [Fact]
    public async Task RegisterAssembly_ContractRequestOverTheWire_UpdatesTheSelectedAssembly()
    {
        var request = ReadRequests().Single(r => r.Method == "plugins/registerAssembly");
        var id = Guid.Parse(request.Params["id"].GetString()!);
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.UpdateAssemblyContentAsync(id,
                It.Is<byte[]>(b => Convert.ToBase64String(b) == request.Params["content"].GetString()), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(id);
        using var fixture = await RpcFixture.CreateAsync(registration.Object,
            request.Params["environmentUrl"].GetString()!, request.Params["profileName"].GetString()!);

        var response = await InvokeWireAsync(fixture.Handler, request.Method, request.Params);

        using var json = JsonDocument.Parse(response);
        Assert.False(json.RootElement.TryGetProperty("error", out _), Encoding.UTF8.GetString(response));
        Assert.Equal(id.ToString(), json.RootElement.GetProperty("result").GetProperty("id").GetString());
        registration.VerifyAll();
    }

    [Theory]
    [InlineData("Plugin.HasChildren", null)]
    [InlineData("Plugin.HasHiddenSteps", "\"CustomApi 'new_Echo' implementation\" of Contoso.Api")]
    public async Task Unregister_Refused_KeepsItsCodeAndTheHiddenStepsOverTheWire(string code, string? inTheWay)
    {
        // The extension words this refusal by its code; before, every refusal arrived as Operation.Internal.
        var request = ReadRequests().Single(r => r.Method == "plugins/unregister");
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.UnregisterStepAsync(Guid.Parse(request.Params["id"].GetString()!), false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UnregisterException("Cannot unregister step: S. Step has 1 image(s). Use --force to cascade delete all images.",
                "S", "Step", code, imageCount: 1) { InTheWay = inTheWay });
        using var fixture = await RpcFixture.CreateAsync(registration.Object,
            request.Params["environmentUrl"].GetString()!, request.Params["profileName"].GetString()!);

        var response = await InvokeWireAsync(fixture.Handler, request.Method, request.Params);

        using var json = JsonDocument.Parse(response);
        Assert.True(json.RootElement.TryGetProperty("error", out var error), Encoding.UTF8.GetString(response));
        var data = error.GetProperty("data");
        Assert.Equal(code, data.GetProperty("code").GetString());
        Assert.Equal(inTheWay, data.TryGetProperty("target", out var target) ? target.GetString() : null);
    }

    [Fact]
    public async Task PluginsList_ReturnsTheStepsAndImagesOfServiceEndpointsAndPluginTypes()
    {
        var endpointId = Guid.NewGuid();
        var typeId = Guid.NewGuid();
        var endpointStep = new PluginStepInfo { Id = Guid.NewGuid(), Name = "Contoso: queue", Message = "Create", PrimaryEntity = "account", IsEnabled = true };
        var typeStep = new PluginStepInfo { Id = Guid.NewGuid(), Name = "Contoso: type", Message = "Update", PrimaryEntity = "contact" };
        var image = new PluginImageInfo { Id = Guid.NewGuid(), Name = "post", EntityAlias = "post", ImageType = "PostImage" };
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.ListAssembliesAsync(null, It.IsAny<PluginListOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PluginAssemblyInfo { Id = Guid.NewGuid(), Name = "Contoso" }]);
        registration.Setup(s => s.ListTypesForAssemblyAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PluginTypeInfo { Id = typeId, TypeName = "Contoso.Plugin" }]);
        registration.Setup(s => s.ListPackagesAsync(null, It.IsAny<PluginListOptions?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        registration.Setup(s => s.ListStepsForTypeAsync(endpointId, It.IsAny<PluginListOptions?>(), It.IsAny<CancellationToken>())).ReturnsAsync([endpointStep]);
        registration.Setup(s => s.ListStepsForTypeAsync(typeId, It.IsAny<PluginListOptions?>(), It.IsAny<CancellationToken>())).ReturnsAsync([typeStep]);
        registration.Setup(s => s.ListImagesForStepAsync(endpointStep.Id, It.IsAny<CancellationToken>())).ReturnsAsync([image]);
        registration.Setup(s => s.ListImagesForStepAsync(typeStep.Id, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var endpoints = new Mock<IServiceEndpointService>(MockBehavior.Strict);
        endpoints.Setup(s => s.ListAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ServiceEndpointInfo { Id = endpointId, Name = "orders", ContractType = "Queue", AuthType = "SASKey" }]);
        using var fixture = await RpcFixture.CreateAsync(registration.Object, Target, Profile, endpoints.Object);

        var response = await InvokeWireAsync(fixture.Handler, "plugins/list", OnTarget());

        using var json = JsonDocument.Parse(response);
        Assert.False(json.RootElement.TryGetProperty("error", out _), Encoding.UTF8.GetString(response));
        var result = json.RootElement.GetProperty("result");
        var endpoint = Assert.Single(result.GetProperty("serviceEndpoints").EnumerateArray());
        Assert.Equal("Queue", endpoint.GetProperty("contractType").GetString());
        var step = Assert.Single(endpoint.GetProperty("steps").EnumerateArray());
        Assert.Equal(endpointStep.Id.ToString(), step.GetProperty("id").GetString());
        Assert.Equal("account", step.GetProperty("entity").GetString());
        Assert.Equal(image.Id.ToString(), Assert.Single(step.GetProperty("images").EnumerateArray()).GetProperty("id").GetString());
        var type = result.GetProperty("assemblies")[0].GetProperty("types")[0];
        Assert.Equal(typeStep.Id.ToString(), Assert.Single(type.GetProperty("steps").EnumerateArray()).GetProperty("id").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task GetStep_ReturnsTheValuesTheEditFormNeeds_AndLeavesOutWhatTheEnvironmentDoesNotReturn(bool? value)
    {
        var step = new PluginStepInfo
        {
            Id = Guid.NewGuid(), Name = "S", CanBeBypassed = value, CanUseReadOnlyConnection = value, HasSecureConfiguration = true,
        };
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.GetStepByNameOrIdAsync(step.Id.ToString(), It.IsAny<CancellationToken>())).ReturnsAsync(step);
        using var fixture = await RpcFixture.CreateAsync(registration.Object, Target, Profile);

        var response = await InvokeWireAsync(fixture.Handler, "plugins/get", OnTarget(("type", "step"), ("id", step.Id.ToString())));

        using var json = JsonDocument.Parse(response);
        var dto = json.RootElement.GetProperty("result").GetProperty("step");
        Assert.True(dto.GetProperty("hasSecureConfiguration").GetBoolean());
        foreach (var name in new[] { "canBeBypassed", "canUseReadOnlyConnection" })
        {
            Assert.Equal(value is not null, dto.TryGetProperty(name, out var sent));
            if (value is not null) Assert.True(sent.GetBoolean());
        }
    }

    [Fact]
    public async Task GetImage_ReturnsItsDescription()
    {
        var image = new PluginImageInfo { Id = Guid.NewGuid(), Name = "I", ImageType = "PreImage", Description = "why" };
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.GetImageByNameOrIdAsync(image.Id.ToString(), It.IsAny<CancellationToken>())).ReturnsAsync(image);
        using var fixture = await RpcFixture.CreateAsync(registration.Object, Target, Profile);

        var response = await InvokeWireAsync(fixture.Handler, "plugins/get", OnTarget(("type", "image"), ("id", image.Id.ToString())));

        using var json = JsonDocument.Parse(response);
        Assert.Equal("why", json.RootElement.GetProperty("result").GetProperty("image").GetProperty("description").GetString());
    }

    [Theory]
    [InlineData("plugins/registerImage")]
    [InlineData("plugins/updateStep")]
    [InlineData("serviceEndpoints/register")]
    [InlineData("serviceEndpoints/update")]
    public async Task ARefusedFormWrite_KeepsItsCodeAndMessageOverTheWire(string method)
    {
        // The form shows this message and keeps what was typed; before, it arrived as Operation.Internal.
        var refusal = new PpdsException("Contoso.Refused", "The value is not allowed.");
        var registration = new Mock<IPluginRegistrationService>();
        registration.Setup(s => s.UpsertImageAsync(It.IsAny<Guid>(), It.IsAny<PluginImageConfig>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(refusal);
        registration.Setup(s => s.UpdateStepAsync(It.IsAny<Guid>(), It.IsAny<StepUpdateRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(refusal);
        var endpoints = new Mock<IServiceEndpointService>();
        endpoints.Setup(s => s.RegisterWebhookAsync(It.IsAny<WebhookRegistration>(), It.IsAny<CancellationToken>())).ThrowsAsync(refusal);
        endpoints.Setup(s => s.UpdateAsync(It.IsAny<Guid>(), It.IsAny<ServiceEndpointUpdateRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(refusal);
        var request = ReadRequests().First(r => r.Method == method);
        using var fixture = await RpcFixture.CreateAsync(registration.Object, Target, Profile, endpoints.Object);

        var response = await InvokeWireAsync(fixture.Handler, method, request.Params);

        using var json = JsonDocument.Parse(response);
        Assert.True(json.RootElement.TryGetProperty("error", out var error), Encoding.UTF8.GetString(response));
        Assert.Equal("Contoso.Refused", error.GetProperty("data").GetProperty("code").GetString());
        Assert.Equal("The value is not allowed.", error.GetProperty("message").GetString());
    }

    private const string Target = "https://contract.crm.dynamics.com";
    private const string Profile = "contract";

    /// <summary>Named parameters for a request to the fixture's environment and profile.</summary>
    private static Dictionary<string, object> OnTarget(params (string Name, object Value)[] parameters)
    {
        var all = parameters.ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        all["environmentUrl"] = Target;
        all["profileName"] = Profile;
        return all;
    }

    [Fact]
    public async Task RegisterAssembly_WithoutNameOrId_IsRefusedBeforeAnyWrite()
    {
        // The shape the extension sent before #2142: content, but neither a name nor an id.
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        using var fixture = await RpcFixture.CreateAsync(registration.Object, "https://contract.crm.dynamics.com", "contract");
        var oldShape = new Dictionary<string, object>
        {
            ["content"] = "TVqQAAMAAAAEAAAA",
            ["environmentUrl"] = "https://contract.crm.dynamics.com",
            ["profileName"] = "contract",
        };

        var response = await InvokeWireAsync(fixture.Handler, "plugins/registerAssembly", oldShape);

        using var json = JsonDocument.Parse(response);
        Assert.True(json.RootElement.TryGetProperty("error", out _), Encoding.UTF8.GetString(response));
        Assert.Empty(registration.Invocations);
    }

    private sealed record ContractRequest(string Method, Dictionary<string, JsonElement> Params);

    private static List<ContractRequest> ReadRequests()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(FixturePath));
        return document.RootElement.GetProperty("requests").EnumerateArray()
            .Select(r => new ContractRequest(
                r.GetProperty("method").GetString()!,
                r.GetProperty("params").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal)))
            .ToList();
    }

    // One JSON-RPC request over an in-memory, header-delimited stream (the daemon's wire format).
    private static async Task<byte[]> InvokeWireAsync(RpcMethodHandler handler, string method, object parameters)
    {
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var client = clientStream;
        using var server = serverStream;
        using var rpc = new JsonRpc(new HeaderDelimitedMessageHandler(server, server, new SystemTextJsonFormatter()));
        rpc.AddLocalRpcTarget(handler);
        rpc.StartListening();
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id = 1, method, @params = parameters });

        return await HangBackstop.WaitAsync(async token =>
        {
            await client.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {payload.Length}\r\n\r\n"), token);
            await client.WriteAsync(payload, token);
            await client.FlushAsync(token);

            var header = new StringBuilder();
            var one = new byte[1];
            while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                await client.ReadExactlyAsync(one, token);
                header.Append((char)one[0]);
                Assert.True(header.Length < 4096);
            }
            var lengthLine = header.ToString().Split("\r\n")
                .Single(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
            var length = int.Parse(lengthLine.Split(':')[1].Trim(), System.Globalization.CultureInfo.InvariantCulture);
            Assert.InRange(length, 1, 16384);
            var response = new byte[length];
            await client.ReadExactlyAsync(response, token);
            return response;
        }, $"the JSON-RPC response to '{method}'");
    }

    // A profile store at an unused temporary path (never written) and a pool that serves the mocked service.
    private sealed class RpcFixture : IDisposable
    {
        private readonly string _path;
        private readonly ServiceProvider _auth;
        private readonly ServiceProvider _services;
        public RpcMethodHandler Handler { get; }

        private RpcFixture(string path, ProfileStore store, IPluginRegistrationService registration, string target, string profile,
            IServiceEndpointService? endpoints)
        {
            _path = path;
            _auth = new ServiceCollection().AddSingleton(store).AddUnprotectedEnvironments().BuildServiceProvider();
            var customApis = new Mock<ICustomApiService>();
            customApis.Setup(s => s.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
            var dataProviders = new Mock<IDataProviderService>();
            dataProviders.Setup(s => s.ListDataSourcesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
            _services = new ServiceCollection().AddSingleton(registration)
                .AddSingleton(endpoints ?? Mock.Of<IServiceEndpointService>(MockBehavior.Strict))
                .AddSingleton(customApis.Object).AddSingleton(dataProviders.Object)
                .BuildServiceProvider();
            var pool = new Mock<IDaemonConnectionPoolManager>(MockBehavior.Strict);
            pool.Setup(p => p.GetOrCreateCurrentServiceProviderAsync(It.Is<AuthProfile>(current => current.Name == profile),
                target, It.IsAny<Action<DeviceCodeInfo>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(_services);
            Handler = new RpcMethodHandler(pool.Object, _auth);
        }

        public static async Task<RpcFixture> CreateAsync(IPluginRegistrationService registration, string target, string profile,
            IServiceEndpointService? endpoints = null)
        {
            var path = Path.Combine(Path.GetTempPath(), "ppds-rpc-contract-" + Guid.NewGuid().ToString("N") + ".json");
            var store = new ProfileStore(path);
            var profiles = await store.LoadAsync(); // The file is absent; this only initialises the cached collection.
            profiles.Add(new AuthProfile { Name = profile, Environment = new PPDS.Auth.Profiles.EnvironmentInfo { Url = target } }, setAsActive: true);
            return new RpcFixture(path, store, registration, target, profile, endpoints);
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
