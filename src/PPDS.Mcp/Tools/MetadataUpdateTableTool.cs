using System.ComponentModel;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Mcp.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Mcp.Tools;

/// <summary>
/// MCP tool that updates an existing Dataverse table (entity).
/// </summary>
[McpServerToolType]
public sealed class MetadataUpdateTableTool : McpToolBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MetadataUpdateTableTool"/> class.
    /// </summary>
    /// <param name="context">The MCP tool context.</param>
    public MetadataUpdateTableTool(McpToolContext context) : base(context) { }

    /// <summary>
    /// Updates an existing Dataverse table (entity) in the specified solution.
    /// </summary>
    /// <param name="solution">The unique name of the solution containing the table.</param>
    /// <param name="entityName">The logical name of the entity to update.</param>
    /// <param name="displayName">The updated display name.</param>
    /// <param name="pluralName">The updated plural display name.</param>
    /// <param name="description">The updated description.</param>
    /// <param name="dryRun">If true, validates the request without persisting changes.</param>
    /// <param name="confirmEnvironment">URL of the session's environment, acknowledging a protected target (#1720).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result indicating success.</returns>
    [McpServerTool(Name = "ppds_metadata_update_table")]
    [Description("Updates an existing Dataverse table (entity). Only the provided optional fields are changed; omitted fields remain unchanged. Supports dry-run mode.")]
    public async Task<MetadataUpdateTableResult> ExecuteAsync(
        [Description("Unique name of the solution containing the table.")] string solution,
        [Description("Logical name of the entity to update.")] string entityName,
        [Description("Updated display name (optional; in the organization's base language).")] string? displayName = null,
        [Description("Updated plural display name (optional; in the organization's base language).")] string? pluralName = null,
        [Description("Updated description (optional; in the organization's base language).")] string? description = null,
        [Description("If true, validates without persisting changes.")] bool dryRun = false,
        [Description(ConfirmEnvironmentDescription)] string? confirmEnvironment = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (Context.IsReadOnly)
                throw ReadOnlyRefusal("Cannot modify metadata: this MCP session is read-only.");

            await using var serviceProvider = await CreateScopeAsync(cancellationToken,
                (nameof(solution), solution),
                (nameof(entityName), entityName)).ConfigureAwait(false);

            await ConfirmEnvironmentAsync(serviceProvider, "ppds_metadata_update_table", confirmEnvironment, dryRun, cancellationToken).ConfigureAwait(false);

            var service = serviceProvider.GetRequiredService<IMetadataAuthoringService>();

            var labelResult = await service.UpdateTableAsync(new UpdateTableRequest
            {
                SolutionUniqueName = solution,
                EntityLogicalName = entityName,
                DisplayName = displayName,
                PluralDisplayName = pluralName,
                Description = description,
                DryRun = dryRun
            }, ct: cancellationToken).ConfigureAwait(false);

            return new MetadataUpdateTableResult
            {
                Success = true,
                WasDryRun = dryRun,
                ValidationMessages = (labelResult?.ValidationMessages ?? [])
                    .Select(v => new ValidationMessageDto { Field = v.Field, Rule = v.Rule, Message = v.Message }).ToList()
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
/// Result of the metadata_update_table tool.
/// </summary>
public sealed class MetadataUpdateTableResult
{
    /// <summary>Whether the operation succeeded.</summary>
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    /// <summary>Whether the operation was a dry run.</summary>
    [JsonPropertyName("wasDryRun")]
    public bool WasDryRun { get; set; }

    /// <summary>Notices such as only the base-language label being written while a stored translation is shown; empty when there are none.</summary>
    [JsonPropertyName("validationMessages")]
    public List<ValidationMessageDto> ValidationMessages { get; set; } = [];
}
