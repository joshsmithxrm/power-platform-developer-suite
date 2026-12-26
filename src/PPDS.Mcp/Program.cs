using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PPDS.Cli.Services;
using PPDS.Dataverse.DependencyInjection;
using PPDS.Mcp.Infrastructure;

// The start-up decision runs before anything else. --version anywhere prints the resolved
// package version to stdout and exits (version output is data; stdout is only reserved for
// the protocol once the server runs; #1273/#1324). --help does the same with the accepted arguments (#2546). Any argument the server does not accept
// is refused on stderr with a non-zero exit before the host is built (#1718). The log level comes from
// --log-level, then PPDS_MCP_LOG_LEVEL, then Warning.
var startup = McpStartup.Decide(
    args, Environment.GetEnvironmentVariable("PPDS_MCP_LOG_LEVEL"), Console.Out, Console.Error);
if (startup.ExitCode is int exitCode)
{
    return exitCode;
}

var sessionOptions = startup.SessionOptions!;
var logLevel = startup.LogLevel;

// MCP servers MUST NOT write to stdout (reserved for protocol).
// Redirect all console output to stderr before any logging occurs.
Console.SetOut(Console.Error);

// A warning on nuget.org for this version goes to stderr and, in the server's instructions, to the client's agent.
var versionWarnings = new McpVersionWarnings();
var versionWarningInstructions = versionWarnings.ShowLastKnown();

// The arguments are not passed to the host builder: every argument has been accepted and
// read above, and the host's command-line configuration must not reinterpret any of them
// (for example --environment <url> as the hosting environment name).
var builder = Host.CreateApplicationBuilder();

// Configure logging to stderr only (stdout is reserved for MCP protocol messages).
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options =>
{
    options.LogToStandardErrorThreshold = LogLevel.Trace;
});
builder.Logging.SetMinimumLevel(logLevel);

// Register the MCP server and its tools, over stdio.
builder.Services.AddPpdsMcpServer(instructions: versionWarningInstructions);

// Register MCP infrastructure.
builder.Services.AddSingleton(sessionOptions);
builder.Services.AddSingleton<McpToolContext>();

// Register Dataverse infrastructure (pool-adjacent: IMetadataQueryService, IQueryExecutor,
// IBulkOperationExecutor, IThrottleTracker).
builder.Services.RegisterDataverseServices();

// Register CLI application services (domain services: IPluginTraceService, ISolutionService,
// IWebResourceService, etc., plus IShakedownGuard and friends). MCP reuses the single CLI
// registration to guarantee the same wiring across CLI / TUI / MCP surfaces (per SL2).
// AddCliApplicationServices transitively registers AddAuthServices (ProfileStore,
// EnvironmentConfigStore, ISecureCredentialStore), so we don't call it separately here.
builder.Services.AddCliApplicationServices();

// MCP-only safety policies (an agent never lowers an environment's write protection, #1829).
builder.Services.AddMcpSafetyPolicies();

using var host = builder.Build();
await host.Services.GetRequiredService<McpToolContext>().InitializeAsync();
// Not awaited, so that the server never waits for nuget.org. It handles its own failures.
_ = versionWarnings.RefreshAsync(host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
await host.RunAsync();
return 0;
