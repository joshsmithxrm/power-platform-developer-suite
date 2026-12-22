using System.ComponentModel;
using System.Text.Json.Serialization;
using ModelContextProtocol.Server;
using PPDS.Auth;
using PPDS.Mcp.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Mcp.Tools;

/// <summary>
/// MCP tool that selects a Dataverse environment.
/// </summary>
[McpServerToolType]
public sealed class EnvSelectTool : McpToolBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="EnvSelectTool"/> class.
    /// </summary>
    /// <param name="context">The MCP tool context.</param>
    public EnvSelectTool(McpToolContext context) : base(context) { }

    /// <summary>
    /// Selects a Dataverse environment for subsequent queries.
    /// </summary>
    /// <param name="environment">Environment URL, display name, or unique name to select.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Details of the selected environment.</returns>
    [McpServerTool(Name = "ppds_env_select")]
    [Description("Select a Dataverse environment for subsequent queries. Name the environment exactly (any case) by URL (e.g., 'https://contoso.crm.dynamics.com'), host, display name (e.g., 'Contoso Production'), unique name, URL name or ID; part of a name or URL is refused, and so is a name more than one environment carries. All subsequent ppds tools will use this environment.")]
    public async Task<EnvSelectResult> ExecuteAsync(
        [Description("Exact environment URL, host, display name, unique name, URL name or ID")]
        string environment,
        CancellationToken cancellationToken = default)
    {
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(environment);

            var result = await Context.ResolveEnvironmentSelectionAsync(environment, cancellationToken).ConfigureAwait(false);

            if (!result.Success)
            {
                // No environment matches the name: reported with the code the daemon uses for it (#1719).
                if (result.ErrorCode == AuthErrorCodes.EnvironmentNotFound)
                    throw new PpdsException(ErrorCodes.Connection.EnvironmentNotFound, result.ErrorMessage!);
                if (result.ErrorCode == AuthErrorCodes.EnvironmentAmbiguous)
                    throw new PpdsException(ErrorCodes.Connection.AmbiguousEnvironment, result.ErrorMessage!);

                // The connection failed. Its message can carry the server's own text, which stays out of the answer.
                throw new PpdsException(ErrorCodes.Connection.Failed,
                    $"Could not connect to '{environment.Trim()}' with this session's profile, so the environment was not changed. " +
                    "Check the URL, and that the profile's user or application has access to that environment.");
            }

            var resolved = result.Environment!;

            await Context.SwitchEnvironmentAsync(resolved, cancellationToken).ConfigureAwait(false);

            return new EnvSelectResult
            {
                Url = resolved.Url,
                DisplayName = resolved.DisplayName,
                UniqueName = resolved.UniqueName,
                EnvironmentId = resolved.EnvironmentId,
                ResolutionMethod = result.Method.ToString()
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
/// Result of the env_select tool.
/// </summary>
public sealed class EnvSelectResult
{
    /// <summary>
    /// Dataverse API URL of the selected environment.
    /// </summary>
    [JsonPropertyName("url")]
    public string Url { get; set; } = "";

    /// <summary>
    /// Human-readable display name.
    /// </summary>
    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = "";

    /// <summary>
    /// Unique technical name.
    /// </summary>
    [JsonPropertyName("uniqueName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UniqueName { get; set; }

    /// <summary>
    /// Power Platform environment ID.
    /// </summary>
    [JsonPropertyName("environmentId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EnvironmentId { get; set; }

    /// <summary>
    /// How the environment was resolved (Direct, Discovery, Api).
    /// </summary>
    [JsonPropertyName("resolutionMethod")]
    public string ResolutionMethod { get; set; } = "";
}
