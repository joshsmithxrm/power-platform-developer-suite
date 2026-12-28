using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace PPDS.Mcp.Infrastructure;

/// <summary>Registers the MCP server: every tool of this assembly, behind the check on argument names.</summary>
internal static class McpServerRegistration
{
    /// <summary>Adds the server, its tools and its transport.</summary>
    /// <param name="services">The host's services.</param>
    /// <param name="transport">Creates the transport to serve; null for standard input and output.</param>
    /// <param name="instructions">What the client's agent is told when it connects; null for nothing.</param>
    public static IServiceCollection AddPpdsMcpServer(
        this IServiceCollection services, Func<IServiceProvider, ITransport>? transport = null, string? instructions = null)
    {
        // WithToolsFromAssembly() discovers all [McpServerToolType] classes automatically.
        // ServerInfo is set explicitly because the SDK's default falls back to the entry
        // assembly's AssemblyVersion, which MinVer leaves fixed at "{major}.0.0.0" — see
        // ServerVersion and #1273 for why that misreports the real package version.
        services.AddMcpServer(options =>
        {
            options.ServerInstructions = instructions;
            options.ServerInfo = new Implementation
            {
                Name = "ppds-mcp-server",
                // typeof(ServerVersion).Assembly is the ppds-mcp-server assembly itself, resolved
                // statically at compile time rather than via GetExecutingAssembly() inside this lambda.
                Version = ServerVersion.Resolve(typeof(ServerVersion).Assembly)
            };
        })
            .WithStdioServerTransport()
            .WithToolsFromAssembly(typeof(McpServerRegistration).Assembly);

        // The last registration is the one the server reads from, so the SDK's own transport is never created.
        transport ??= provider => new StdioServerTransport(
            provider.GetRequiredService<IOptions<McpServerOptions>>().Value, provider.GetService<ILoggerFactory>());
        services.AddSingleton<ITransport>(provider =>
            new StrictArgumentsTransport(transport(provider), provider.GetServices<McpServerTool>(),
                provider.GetService<ILogger<StrictArgumentsTransport>>()));
        return services;
    }
}
