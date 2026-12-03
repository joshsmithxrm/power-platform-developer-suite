using PPDS.Auth;
using PPDS.Auth.Discovery;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Commands.Serve.Handlers;

public partial class RpcMethodHandler
{
    /// <summary>
    /// The error <c>env/select</c> returns for a failed resolution: <c>Connection.AmbiguousEnvironment</c> when the
    /// identifier names more than one environment exactly, otherwise <c>Connection.EnvironmentNotFound</c> (#1834).
    /// </summary>
    internal static RpcException EnvSelectFailure(EnvironmentResolutionResult result, string environment)
        => new(
            result.ErrorCode == AuthErrorCodes.EnvironmentAmbiguous
                ? ErrorCodes.Connection.AmbiguousEnvironment
                : ErrorCodes.Connection.EnvironmentNotFound,
            result.ErrorMessage ?? $"Environment '{environment}' not found");
}
