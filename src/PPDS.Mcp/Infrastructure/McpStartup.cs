using Microsoft.Extensions.Logging;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Mcp.Infrastructure;

/// <summary>
/// The server's start-up decision, taken from the process arguments before the host is
/// built and before a single protocol message is read: print the version or the help and
/// exit, refuse the arguments and exit, or run with the parsed session options.
/// </summary>
internal sealed class McpStartup
{
    /// <summary>
    /// Exit code when the arguments are refused; the CLI's code for invalid arguments.
    /// </summary>
    public const int InvalidArgumentsExitCode = ExitCodes.InvalidArguments;

    private const string Help =
        "ppds-mcp-server: the PPDS MCP server for Microsoft Dataverse, over standard input and output. " +
        "An MCP client starts it. Accepted arguments: " + McpSessionOptions.AcceptedArguments + ".";

    private McpStartup(int? exitCode, McpSessionOptions? sessionOptions, LogLevel logLevel)
    {
        ExitCode = exitCode;
        SessionOptions = sessionOptions;
        LogLevel = logLevel;
    }

    /// <summary>
    /// When set, the process exits with this code without starting the server.
    /// </summary>
    public int? ExitCode { get; }

    /// <summary>
    /// The session options to run with; set exactly when <see cref="ExitCode"/> is null.
    /// </summary>
    public McpSessionOptions? SessionOptions { get; }

    /// <summary>
    /// The minimum log level: <c>--log-level</c>, else <c>PPDS_MCP_LOG_LEVEL</c>, else Warning.
    /// </summary>
    public LogLevel LogLevel { get; }

    /// <summary>
    /// Decides how the server starts. <c>--version</c> anywhere prints the version to
    /// <paramref name="stdout"/> and exits 0, and <c>--help</c> does the same with the accepted arguments. Otherwise every argument must be accepted by
    /// <see cref="McpSessionOptions.TryParse"/>; a refusal is written to
    /// <paramref name="stderr"/> only (stdout is reserved for the protocol) and exits with
    /// <see cref="InvalidArgumentsExitCode"/>.
    /// </summary>
    /// <param name="args">The process arguments.</param>
    /// <param name="logLevelVariable">The value of <c>PPDS_MCP_LOG_LEVEL</c>, or null.</param>
    /// <param name="stdout">Where the version or the help goes.</param>
    /// <param name="stderr">Where a refusal goes.</param>
    public static McpStartup Decide(string[] args, string? logLevelVariable, TextWriter stdout, TextWriter stderr)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        if (McpSessionOptions.IsVersionRequested(args))
        {
            stdout.WriteLine(ServerVersion.Resolve(typeof(ServerVersion).Assembly));
            return new McpStartup(0, null, LogLevel.Warning);
        }

        if (McpSessionOptions.IsHelpRequested(args))
        {
            stdout.WriteLine(Help);
            return new McpStartup(0, null, LogLevel.Warning);
        }

        if (!McpSessionOptions.TryParse(args, out var options, out var error))
        {
            stderr.WriteLine(error);
            return new McpStartup(InvalidArgumentsExitCode, null, LogLevel.Warning);
        }

        var logLevel = options.MinimumLogLevel
            ?? (!string.IsNullOrWhiteSpace(logLevelVariable)
                && McpSessionOptions.TryParseLogLevel(logLevelVariable, out var fromVariable)
                    ? fromVariable
                    : LogLevel.Warning);

        return new McpStartup(null, options, logLevel);
    }
}
