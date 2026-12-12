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
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Tests.Shared;
using StreamJsonRpc;
using Xunit;
using PluginAssemblyInfo = PPDS.Cli.Plugins.Registration.PluginAssemblyInfo;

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

    public static TheoryData<string> Methods()
    {
        var data = new TheoryData<string>();
        foreach (var request in ReadRequests()) data.Add(request.Method);
        return data;
    }

    [Theory]
    [MemberData(nameof(Methods))]
    public void Handler_DeclaresEverySentParam_AndEveryRequiredParamIsSent(string method)
    {
        var request = ReadRequests().Single(r => r.Method == method);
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
            var expected = type == typeof(bool) ? new[] { JsonValueKind.True, JsonValueKind.False } : new[] { JsonValueKind.String };
            Assert.True(expected.Contains(value.ValueKind), $"{method}.{name} is sent as {value.ValueKind}, the handler takes {type.Name}");
        }
    }

    [Fact]
    public async Task RegisterAssembly_ContractRequestOverTheWire_UpdatesTheSelectedAssembly()
    {
        var request = ReadRequests().Single(r => r.Method == "plugins/registerAssembly");
        var id = Guid.Parse(request.Params["id"].GetString()!);
        var registration = AssemblyLookup(new PluginAssemblyInfo { Id = id, Name = "Contoso.Plugins" },
            new PluginAssemblyInfo { Id = id, Name = "Contoso.Plugins" });
        registration.Setup(s => s.UpsertAssemblyAsync("Contoso.Plugins",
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

    public static TheoryData<string, string> RefusedAssemblyTargets() => new()
    {
        // The selected assembly belongs to a package: the update must go through the package.
        { "package-owned", "Operation.NotSupported" },
        // Two assemblies share the name: the name-based upsert could update the other one.
        { "duplicate-name", "Validation.InvalidValue" },
        // The name resolves to another assembly than the selected one.
        { "other-assembly", "Validation.InvalidValue" },
    };

    [Theory]
    [MemberData(nameof(RefusedAssemblyTargets))]
    public async Task RegisterAssembly_WhenTheNameCouldReachAnotherAssembly_IsRefusedBeforeAnyWrite(string shape, string code)
    {
        var request = ReadRequests().Single(r => r.Method == "plugins/registerAssembly");
        var id = Guid.Parse(request.Params["id"].GetString()!);
        var selected = new PluginAssemblyInfo { Id = id, Name = "Contoso.Plugins", PackageId = shape == "package-owned" ? Guid.NewGuid() : null };
        var other = new PluginAssemblyInfo { Id = Guid.NewGuid(), Name = "Contoso.Plugins" };
        var registration = shape switch
        {
            "package-owned" => AssemblyLookup(selected),
            "duplicate-name" => AssemblyLookup(selected, other, selected),
            _ => AssemblyLookup(selected, other),
        };
        using var fixture = await RpcFixture.CreateAsync(registration.Object,
            request.Params["environmentUrl"].GetString()!, request.Params["profileName"].GetString()!);

        var response = await InvokeWireAsync(fixture.Handler, request.Method, request.Params);

        using var json = JsonDocument.Parse(response);
        Assert.True(json.RootElement.TryGetProperty("error", out var error), Encoding.UTF8.GetString(response));
        Assert.Equal(code, error.GetProperty("data").GetProperty("code").GetString());
        registration.Verify(s => s.UpsertAssemblyAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Unregister_RefusedForChildren_KeepsItsCodeOverTheWire()
    {
        // The extension words this refusal by its code; before, every refusal arrived as Operation.Internal.
        var request = ReadRequests().Single(r => r.Method == "plugins/unregister");
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.UnregisterStepAsync(Guid.Parse(request.Params["id"].GetString()!), false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UnregisterException("Cannot unregister step: S. Step has 1 image(s). Use --force to cascade delete all images.",
                "S", "Step", PPDS.Cli.Infrastructure.Errors.ErrorCodes.Plugin.HasChildren, imageCount: 1));
        using var fixture = await RpcFixture.CreateAsync(registration.Object,
            request.Params["environmentUrl"].GetString()!, request.Params["profileName"].GetString()!);

        var response = await InvokeWireAsync(fixture.Handler, request.Method, request.Params);

        using var json = JsonDocument.Parse(response);
        Assert.True(json.RootElement.TryGetProperty("error", out var error), Encoding.UTF8.GetString(response));
        Assert.Equal("Plugin.HasChildren", error.GetProperty("data").GetProperty("code").GetString());
    }

    // A strict registration service whose assembly lookups return the selected record by id and the
    // given records by name; any other call (including a write) fails the test.
    private static Mock<IPluginRegistrationService> AssemblyLookup(PluginAssemblyInfo selected, params PluginAssemblyInfo[] byName)
    {
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.GetAssemblyByIdAsync(selected.Id, It.IsAny<CancellationToken>())).ReturnsAsync(selected);
        registration.Setup(s => s.ListAssembliesAsync("Contoso.Plugins", It.Is<PluginListOptions?>(o => o != null && o.IncludeMicrosoft), It.IsAny<CancellationToken>()))
            .ReturnsAsync(byName.ToList());
        return registration;
    }

    [Fact]
    public async Task RegisterAssembly_WithoutName_IsRefusedBeforeAnyWrite()
    {
        // The shape the extension sent before #1730: content, but no name.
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

        private RpcFixture(string path, ProfileStore store, IPluginRegistrationService registration, string target, string profile)
        {
            _path = path;
            _auth = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
            _services = new ServiceCollection().AddSingleton(registration).BuildServiceProvider();
            var pool = new Mock<IDaemonConnectionPoolManager>(MockBehavior.Strict);
            pool.Setup(p => p.GetOrCreateServiceProviderAsync(It.Is<IReadOnlyList<string>>(names => names.Count == 1 && names[0] == profile),
                target, It.IsAny<Action<DeviceCodeInfo>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(_services);
            Handler = new RpcMethodHandler(pool.Object, _auth);
        }

        public static async Task<RpcFixture> CreateAsync(IPluginRegistrationService registration, string target, string profile)
        {
            var path = Path.Combine(Path.GetTempPath(), "ppds-rpc-contract-" + Guid.NewGuid().ToString("N") + ".json");
            var store = new ProfileStore(path);
            var profiles = await store.LoadAsync(); // The file is absent; this only initialises the cached collection.
            profiles.Add(new AuthProfile { Name = profile, Environment = new PPDS.Auth.Profiles.EnvironmentInfo { Url = target } }, setAsActive: true);
            return new RpcFixture(path, store, registration, target, profile);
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
