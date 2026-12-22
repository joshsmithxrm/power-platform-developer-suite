using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nerdbank.Streams;
using PPDS.Auth.DependencyInjection;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tests.TestHelpers;
using StreamJsonRpc;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Serve.Handlers;

/// <summary>
/// The <c>daemon/hello</c> start-up handshake (#1729): the daemon accepts only a client that states the same protocol
/// version, refuses a lower, higher or missing one with <see cref="ErrorCodes.Operation.ProtocolMismatch"/>, and
/// reports its informational version rather than the assembly version.
/// </summary>
[Trait("Category", "Unit")]
public class RpcMethodHandlerHelloTests
{
    private static RpcMethodHandler CreateHandler()
    {
        var mockPoolManager = new Mock<IDaemonConnectionPoolManager>(MockBehavior.Strict);
        var authServices = new ServiceCollection().AddAuthServices().BuildServiceProvider();
        return new RpcMethodHandler(mockPoolManager.Object, authServices);
    }

    [Fact]
    public async Task Hello_EqualProtocol_ReturnsProtocolCapabilitiesAndInformationalVersion()
    {
        using var handler = CreateHandler();

        var response = await handler.DaemonHelloAsync(RpcMethodHandler.DaemonProtocolVersion);

        Assert.Equal(RpcMethodHandler.DaemonProtocolVersion, response.ProtocolVersion);
        Assert.Contains("query.profileIdentity", response.Capabilities);
        Assert.Equal(InformationalVersion(), response.DaemonVersion);
    }

    [Fact]
    public async Task Hello_LowerProtocol_IsRefusedWithProtocolMismatch()
    {
        using var handler = CreateHandler();

        var ex = await Assert.ThrowsAsync<RpcException>(
            () => handler.DaemonHelloAsync(RpcMethodHandler.DaemonProtocolVersion - 1));

        Assert.Equal(ErrorCodes.Operation.ProtocolMismatch, ex.StructuredErrorCode);
        Assert.Contains("Update the client", ex.Message);
    }

    [Fact]
    public async Task Hello_HigherProtocol_IsRefusedAndSaysToUpdateTheDaemon()
    {
        using var handler = CreateHandler();

        var ex = await Assert.ThrowsAsync<RpcException>(
            () => handler.DaemonHelloAsync(RpcMethodHandler.DaemonProtocolVersion + 1));

        Assert.Equal(ErrorCodes.Operation.ProtocolMismatch, ex.StructuredErrorCode);
        Assert.Contains("Update the daemon", ex.Message);
    }

    [Fact]
    public async Task Hello_MissingProtocol_IsRefusedWithProtocolMismatch()
    {
        using var handler = CreateHandler();

        var ex = await Assert.ThrowsAsync<RpcException>(() => handler.DaemonHelloAsync());

        Assert.Equal(ErrorCodes.Operation.ProtocolMismatch, ex.StructuredErrorCode);
        Assert.Contains("did not state", ex.Message);
    }

    [Fact]
    public void DaemonVersion_IsTheInformationalVersion_NotTheAssemblyVersion()
    {
        var assembly = typeof(RpcMethodHandler).Assembly;
        var informational = AssemblyVersionInfo.GetInformationalVersion(assembly);
        var assemblyVersion = assembly.GetName().Version!.ToString();

        // The build fixes the assembly version at {major}.0.0.0 (four parts); the informational version is the
        // SemVer the package was built as (three parts, optionally with a pre-release and a +commit suffix).
        Assert.False(string.IsNullOrEmpty(informational));
        Assert.Matches(@"^\d+\.0\.0\.0$", assemblyVersion);
        Assert.Matches(@"^\d+\.\d+\.\d+([-+].*)?$", informational);
        Assert.NotEqual(assemblyVersion, informational);
        Assert.Equal(informational, RpcMethodHandler.DaemonInformationalVersion);
    }

    [Fact]
    public async Task Heartbeat_ReportsTheSameInformationalVersion()
    {
        using var handler = CreateHandler();

        var heartbeat = await handler.HeartbeatAsync();

        Assert.Equal(InformationalVersion(), heartbeat.DaemonVersion);
    }

    [Fact]
    public void ProtocolVersion_EqualsTheExtensionConstant()
    {
        // The extension carries the same number; docs/design/daemon-protocol.md says the two are equal in every release.
        var source = File.ReadAllText(Path.Combine(
            PathHelpers.RepoRoot(), "src", "PPDS.Extension", "src", "daemonProtocol.ts"));
        var match = System.Text.RegularExpressions.Regex.Match(
            source, @"export const DAEMON_PROTOCOL_VERSION = (\d+);");

        Assert.True(match.Success, "DAEMON_PROTOCOL_VERSION not found in daemonProtocol.ts");
        Assert.Equal(RpcMethodHandler.DaemonProtocolVersion, int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
    }

    // ── Over the daemon's wire format, with named parameters as the extension sends them ──

    [Fact]
    public async Task Wire_EqualProtocol_ReturnsCamelCaseHello()
    {
        using var handler = CreateHandler();
        using var pair = WirePair.Create(handler);

        var result = await pair.Client.InvokeWithParameterObjectAsync<JsonElement>(
            "daemon/hello", new { protocolVersion = RpcMethodHandler.DaemonProtocolVersion });

        Assert.Equal(RpcMethodHandler.DaemonProtocolVersion, result.GetProperty("protocolVersion").GetInt32());
        Assert.Equal(JsonValueKind.Array, result.GetProperty("capabilities").ValueKind);
        Assert.Equal(InformationalVersion(), result.GetProperty("daemonVersion").GetString());
    }

    [Fact]
    public async Task Wire_LowerProtocol_ReturnsStructuredProtocolMismatch()
    {
        using var handler = CreateHandler();
        using var pair = WirePair.Create(handler);

        var ex = await Assert.ThrowsAsync<RemoteInvocationException>(() =>
            pair.Client.InvokeWithParameterObjectAsync<JsonElement>(
                "daemon/hello", new { protocolVersion = RpcMethodHandler.DaemonProtocolVersion - 1 }));

        Assert.Equal(ErrorCodes.Operation.ProtocolMismatch, ErrorCode(ex));
    }

    [Fact]
    public async Task Wire_MissingProtocol_ReturnsStructuredProtocolMismatch()
    {
        using var handler = CreateHandler();
        using var pair = WirePair.Create(handler);

        var ex = await Assert.ThrowsAsync<RemoteInvocationException>(() =>
            pair.Client.InvokeWithParameterObjectAsync<JsonElement>("daemon/hello", new { }));

        Assert.Equal(ErrorCodes.Operation.ProtocolMismatch, ErrorCode(ex));
    }

    private static string InformationalVersion()
        => AssemblyVersionInfo.GetInformationalVersion(typeof(RpcMethodHandler).Assembly)!;

    private static string? ErrorCode(RemoteInvocationException ex)
    {
        var data = Assert.IsType<JsonElement>(ex.ErrorData);
        return data.GetProperty("code").GetString();
    }

    private sealed class WirePair : IDisposable
    {
        private readonly JsonRpc _server;
        public JsonRpc Client { get; }

        private WirePair(JsonRpc server, JsonRpc client)
        {
            _server = server;
            Client = client;
        }

        public static WirePair Create(RpcMethodHandler handler)
        {
            var (clientStream, serverStream) = FullDuplexStream.CreatePair();
            var server = new JsonRpc(new HeaderDelimitedMessageHandler(serverStream, serverStream, new SystemTextJsonFormatter()));
            server.AddLocalRpcTarget(handler);
            server.StartListening();
            var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, new SystemTextJsonFormatter()));
            client.StartListening();
            return new WirePair(server, client);
        }

        public void Dispose()
        {
            Client.Dispose();
            _server.Dispose();
        }
    }
}
