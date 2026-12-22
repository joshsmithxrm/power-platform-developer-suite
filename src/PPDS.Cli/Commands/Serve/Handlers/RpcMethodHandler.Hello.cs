using System.Text.Json.Serialization;
using PPDS.Cli.Infrastructure.Errors;
using StreamJsonRpc;

namespace PPDS.Cli.Commands.Serve.Handlers;

public partial class RpcMethodHandler
{
    /// <summary>
    /// The RPC protocol version this daemon speaks. Raise it by one whenever a change to a method, a parameter or a
    /// response would make an older client or an older daemon behave differently from what the other side expects
    /// (for example a new safety field that an older daemon would ignore). The VS Code extension carries the same
    /// number (<c>DAEMON_PROTOCOL_VERSION</c> in <c>src/PPDS.Extension/src/daemonProtocol.ts</c>); the two must be
    /// raised together. The rule is in <c>docs/design/daemon-protocol.md</c>, "Protocol version and handshake".
    /// </summary>
    public const int DaemonProtocolVersion = 2;

    /// <summary>
    /// Named features this daemon supports, reported by <c>daemon/hello</c> so a client can check for a feature by
    /// name instead of inferring it from a missing field. Add a name when a feature is added; never reuse one.
    /// </summary>
    internal static readonly IReadOnlyList<string> DaemonCapabilities =
    [
        "query.dmlSafety",
        "query.profileIdentity",
        "env.confirmLowerProtection",
    ];

    /// <summary>
    /// The daemon's informational version (for example <c>2.0.0-beta.1+abc1234</c>), not the assembly version,
    /// which the build fixes at <c>{major}.0.0.0</c>. Reported by <c>daemon/hello</c> and <c>_heartbeat</c>.
    /// </summary>
    internal static string DaemonInformationalVersion => ErrorOutput.Version;

    /// <summary>
    /// The protocol rule, kept in one place: a client is accepted only when it states the same protocol version as
    /// this daemon. A lower, higher or missing version is refused.
    /// </summary>
    /// <param name="clientProtocolVersion">The version the client stated, or <see langword="null"/> when it stated none.</param>
    internal static bool IsClientProtocolAccepted(int? clientProtocolVersion)
        => clientProtocolVersion == DaemonProtocolVersion;

    /// <summary>
    /// Start-up handshake. The client states the protocol version it speaks; the daemon answers with its own
    /// protocol version, capabilities and informational version, or refuses with
    /// <see cref="ErrorCodes.Operation.ProtocolMismatch"/> when the versions differ or the client stated none.
    /// </summary>
    /// <param name="protocolVersion">The protocol version the client speaks.</param>
    [JsonRpcMethod("daemon/hello")]
    public Task<DaemonHelloResponse> DaemonHelloAsync(int? protocolVersion = null)
    {
        return SafeExecuteAsync("daemon/hello", () =>
        {
            if (!IsClientProtocolAccepted(protocolVersion))
            {
                throw new RpcException(ErrorCodes.Operation.ProtocolMismatch, DescribeProtocolMismatch(protocolVersion));
            }

            return Task.FromResult(new DaemonHelloResponse
            {
                ProtocolVersion = DaemonProtocolVersion,
                Capabilities = DaemonCapabilities.ToList(),
                DaemonVersion = DaemonInformationalVersion,
            });
        });
    }

    private static string DescribeProtocolMismatch(int? clientProtocolVersion)
    {
        if (clientProtocolVersion is null)
        {
            return $"The client did not state an RPC protocol version. This daemon ({DaemonInformationalVersion}) speaks protocol {DaemonProtocolVersion}; update the client.";
        }

        return clientProtocolVersion < DaemonProtocolVersion
            ? $"The client speaks RPC protocol {clientProtocolVersion}, older than this daemon's protocol {DaemonProtocolVersion} (daemon {DaemonInformationalVersion}). Update the client to match the daemon."
            : $"The client speaks RPC protocol {clientProtocolVersion}, newer than this daemon's protocol {DaemonProtocolVersion} (daemon {DaemonInformationalVersion}). Update the daemon (ppds) to match the client.";
    }

    /// <summary>
    /// Response payload for <c>daemon/hello</c>.
    /// </summary>
    public sealed class DaemonHelloResponse
    {
        /// <summary>The RPC protocol version this daemon speaks.</summary>
        [JsonPropertyName("protocolVersion")]
        public int ProtocolVersion { get; set; }

        /// <summary>Named features this daemon supports.</summary>
        [JsonPropertyName("capabilities")]
        public List<string> Capabilities { get; set; } = [];

        /// <summary>The daemon's informational version, for messages and logs.</summary>
        [JsonPropertyName("daemonVersion")]
        public string DaemonVersion { get; set; } = string.Empty;
    }
}
