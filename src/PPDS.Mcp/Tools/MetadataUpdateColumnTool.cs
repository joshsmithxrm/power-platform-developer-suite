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
/// MCP tool that updates an existing column (attribute) on a Dataverse table.
/// </summary>
[McpServerToolType]
public sealed class MetadataUpdateColumnTool : McpToolBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MetadataUpdateColumnTool"/> class.
    /// </summary>
    /// <param name="context">The MCP tool context.</param>
    public MetadataUpdateColumnTool(McpToolContext context) : base(context) { }

    /// <summary>
    /// Updates an existing column (attribute) on a Dataverse table.
    /// </summary>
    /// <param name="solution">The unique name of the solution containing the table.</param>
    /// <param name="entityName">The logical name of the entity containing the column.</param>
    /// <param name="columnName">The logical name of the column to update.</param>
    /// <param name="displayName">The updated display name.</param>
    /// <param name="description">The updated description.</param>
    /// <param name="requiredLevel">The updated requirement level: 'None', 'Recommended', or 'Required'.</param>
    /// <param name="dryRun">If true, validates the request without persisting changes.</param>
    /// <param name="confirmEnvironment">URL of the session's environment, acknowledging a protected target (#1720).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result indicating success.</returns>
    [McpServerTool(Name = "ppds_metadata_update_column")]
    [Description("Updates an existing column (attribute) on a Dataverse table. Only the provided optional fields are changed; omitted fields remain unchanged. Supports dry-run mode.")]
    public async Task<MetadataUpdateColumnResult> ExecuteAsync(
        [Description("Unique name of the solution containing the table.")] string solution,
        [Description("Logical name of the entity containing the column.")] string entityName,
        [Description("Logical name of the column to update.")] string columnName,
        [Description("Updated display name (optional; in the organization's base language).")] string? displayName = null,
        [Description("Updated description (optional; in the organization's base language).")] string? description = null,
        [Description("Requested level: None, Recommended, Required, ApplicationRequired or SystemRequired (optional). A change is checked after the write. File columns above None require explicit None to accept the reset.")] string? requiredLevel = null,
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
                (nameof(entityName), entityName),
                (nameof(columnName), columnName)).ConfigureAwait(false);

            await ConfirmEnvironmentAsync(serviceProvider, "ppds_metadata_update_column", confirmEnvironment, dryRun, cancellationToken).ConfigureAwait(false);

            var service = serviceProvider.GetRequiredService<IMetadataAuthoringService>();

            var labelResult = await service.UpdateColumnAsync(new UpdateColumnRequest
            {
                SolutionUniqueName = solution,
                EntityLogicalName = entityName,
                ColumnLogicalName = columnName,
                DisplayName = displayName,
                Description = description,
                RequiredLevel = requiredLevel,
                DryRun = dryRun
            }, ct: cancellationToken).ConfigureAwait(false);

            return new MetadataUpdateColumnResult
            {
                Success = true,
                WasDryRun = dryRun,
                ValidationMessages = (labelResult?.ValidationMessages ?? [])
                    .Select(v => new ValidationMessageDto { Field = v.Field, Rule = v.Rule, Message = v.Message }).ToList(),
                RequiresPublish = !dryRun,
                PublishHint = dryRun ? null : $"ppds metadata publish {entityName}"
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
/// Result of the metadata_update_column tool.
/// </summary>
public sealed class MetadataUpdateColumnResult
{
    /// <summary>Whether the operation succeeded.</summary>
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    /// <summary>Whether the operation was a dry run.</summary>
    [JsonPropertyName("wasDryRun")]
    public bool WasDryRun { get; set; }

    // Issue #1009: schema changes are not visible to consumers until publish runs.
    /// <summary>True when the change must be published before it takes effect.</summary>
    [JsonPropertyName("requiresPublish")]
    public bool RequiresPublish { get; set; }

    /// <summary>CLI command the caller should run to publish the change, if any.</summary>
    [JsonPropertyName("publishHint")]
    public string? PublishHint { get; set; }

    /// <summary>Notices such as only the base-language label being written while a stored translation is shown; empty when there are none.</summary>
    [JsonPropertyName("validationMessages")]
    public List<ValidationMessageDto> ValidationMessages { get; set; } = [];
}
