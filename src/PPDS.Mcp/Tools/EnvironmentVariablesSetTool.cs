using System.ComponentModel;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using PPDS.Cli.Services.EnvironmentVariables;
using PPDS.Mcp.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Mcp.Tools;

/// <summary>
/// MCP tool that sets the current value of an environment variable.
/// </summary>
[McpServerToolType]
public sealed class EnvironmentVariablesSetTool : McpToolBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="EnvironmentVariablesSetTool"/> class.
    /// </summary>
    /// <param name="context">The MCP tool context.</param>
    public EnvironmentVariablesSetTool(McpToolContext context) : base(context) { }

    /// <summary>
    /// Sets the current value of an environment variable.
    /// </summary>
    /// <param name="schemaName">The schema name of the environment variable.</param>
    /// <param name="value">The new value to set.</param>
    /// <param name="confirmEnvironment">URL of the session's environment, acknowledging a protected target (#1720).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result indicating success or failure.</returns>
    [McpServerTool(Name = "ppds_environment_variables_set")]
    [Description("Set the current value of an environment variable. Creates the value record if none exists. AI agents can use this to fix misconfigurations during deployment troubleshooting.")]
    public async Task<EnvironmentVariablesSetResult> ExecuteAsync(
        [Description("Schema name of the environment variable")]
        string schemaName,
        [Description("New value to set")]
        string value,
        [Description(ConfirmEnvironmentDescription)]
        string? confirmEnvironment = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (Context.IsReadOnly)
            {
                throw ReadOnlyRefusal(
                    "Cannot set environment variable value: this MCP session is read-only.");
            }

            await using var serviceProvider = await CreateScopeAsync(cancellationToken, (nameof(schemaName), schemaName), (nameof(value), value)).ConfigureAwait(false);
            await ConfirmEnvironmentAsync(serviceProvider, "ppds_environment_variables_set", confirmEnvironment, dryRun: false, cancellationToken).ConfigureAwait(false);
            var service = serviceProvider.GetRequiredService<IEnvironmentVariableService>();

            var success = await service.SetValueAsync(schemaName, value, cancellationToken).ConfigureAwait(false);

            // A variable that does not exist is an error, with the code the CLI reports for it (#1719).
            if (!success)
                throw new PpdsException(ErrorCodes.Operation.NotFound, $"Environment variable '{schemaName}' not found.");

            return new EnvironmentVariablesSetResult
            {
                Success = true,
                SchemaName = schemaName,
                Message = $"Environment variable '{schemaName}' value updated successfully."
            };
        }
        catch (PpdsException ex)
        {
            McpToolErrorHelper.ThrowStructuredError(ex);
            throw; // unreachable — ThrowStructuredError always throws
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not ArgumentException)
        {
            McpToolErrorHelper.ThrowStructuredError(ex);
            throw; // unreachable — ThrowStructuredError always throws
        }
    }
}

/// <summary>
/// Result of the environment_variables_set tool.
/// </summary>
public sealed class EnvironmentVariablesSetResult
{
    /// <summary>
    /// Whether the operation succeeded.
    /// </summary>
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    /// <summary>
    /// The schema name of the variable that was set.
    /// </summary>
    [JsonPropertyName("schemaName")]
    public string SchemaName { get; set; } = "";

    /// <summary>
    /// Human-readable result message.
    /// </summary>
    [JsonPropertyName("message")]
    public string Message { get; set; } = "";
}
