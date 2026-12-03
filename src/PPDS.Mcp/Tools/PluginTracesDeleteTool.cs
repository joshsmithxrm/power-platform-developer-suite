using System.ComponentModel;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using PPDS.Cli.Services.PluginTraces;
using PPDS.Mcp.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Mcp.Tools;

/// <summary>
/// MCP tool that deletes plugin trace logs.
/// </summary>
[McpServerToolType]
public sealed class PluginTracesDeleteTool : McpToolBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PluginTracesDeleteTool"/> class.
    /// </summary>
    /// <param name="context">The MCP tool context.</param>
    public PluginTracesDeleteTool(McpToolContext context) : base(context) { }

    /// <summary>
    /// Deletes plugin trace logs by specific IDs, by age threshold, or by filter criteria.
    /// </summary>
    /// <param name="ids">Trace IDs to delete (array of GUID strings).</param>
    /// <param name="olderThanDays">Delete all traces older than this many days.</param>
    /// <param name="typeName">Delete traces matching this plugin type name.</param>
    /// <param name="messageName">Delete traces matching this message name.</param>
    /// <param name="primaryEntity">Delete traces matching this entity logical name.</param>
    /// <param name="errorsOnly">Delete only traces with exceptions.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result with count of deleted traces.</returns>
    [McpServerTool(Name = "ppds_plugin_traces_delete")]
    [Description("Delete plugin trace logs. Provide exactly one mode: specific IDs for targeted deletion, olderThanDays for age-based cleanup, or filter parameters (typeName, messageName, primaryEntity, errorsOnly) for criteria-based deletion.")]
    public async Task<PluginTracesDeleteResult> ExecuteAsync(
        [Description("Trace IDs to delete (array of GUID strings from ppds_plugin_traces_list)")]
        string[]? ids = null,
        [Description("Delete traces created more than this many days ago (a whole number from 1 to 36500; the cut-off is now in UTC less the days). Use for bulk cleanup.")]
        int? olderThanDays = null,
        [Description("Delete traces matching this plugin type name")]
        string? typeName = null,
        [Description("Delete traces matching this message name (e.g., 'Create', 'Update')")]
        string? messageName = null,
        [Description("Delete traces matching this entity logical name (e.g., 'account')")]
        string? primaryEntity = null,
        [Description("Delete only traces that have exceptions")]
        bool? errorsOnly = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (Context.IsReadOnly)
            {
                throw new InvalidOperationException(
                    "Cannot delete plugin traces: this MCP session is read-only.");
            }

            // An empty or whitespace value is not a filter. Given alone, it is no mode ("at least one
            // parameter is required"); given beside anything else, it is refused naming it, so that it is
            // never dropped from a filter it was part of (which would widen the delete).
            var blank = new[] { (nameof(typeName), typeName), (nameof(messageName), messageName), (nameof(primaryEntity), primaryEntity) }
                .Where(p => p.Item2 != null && string.IsNullOrWhiteSpace(p.Item2))
                .Select(p => p.Item1)
                .ToList();
            typeName = string.IsNullOrWhiteSpace(typeName) ? null : typeName;
            messageName = string.IsNullOrWhiteSpace(messageName) ? null : messageName;
            primaryEntity = string.IsNullOrWhiteSpace(primaryEntity) ? null : primaryEntity;

            var hasFilter = typeName != null || messageName != null || primaryEntity != null || errorsOnly == true;
            var givenOtherwise = ids != null || olderThanDays.HasValue || errorsOnly.HasValue
                || typeName != null || messageName != null || primaryEntity != null;

            if (blank.Count > 0 && givenOtherwise)
            {
                throw new ArgumentException(
                    $"'{blank[0]}' is empty; nothing was deleted. Leave it out to not filter by it, or give a value.",
                    blank[0]);
            }

            int modeCount = (ids != null && ids.Length > 0 ? 1 : 0)
                + (olderThanDays.HasValue ? 1 : 0)
                + (hasFilter ? 1 : 0);

            if (modeCount == 0)
            {
                throw new ArgumentException(
                    "At least one parameter is required: provide 'ids' for targeted deletion, 'olderThanDays' for age-based cleanup, or filter parameters (typeName, messageName, primaryEntity, errorsOnly) for criteria-based deletion.");
            }

            if (modeCount > 1)
            {
                throw new ArgumentException(
                    "Only one deletion mode may be used per call: 'ids', 'olderThanDays', or filter parameters (typeName, messageName, primaryEntity, errorsOnly).");
            }

            // Checked before the scope (and its connection) is created.
            TimeSpan? olderThan = olderThanDays.HasValue ? PluginTraceAge.FromDays(olderThanDays.Value) : null;

            await using var serviceProvider = await CreateScopeAsync(cancellationToken).ConfigureAwait(false);
            var traceService = serviceProvider.GetRequiredService<IPluginTraceService>();

            if (ids != null)
            {
                return await DeleteByIdsAsync(traceService, ids, cancellationToken).ConfigureAwait(false);
            }

            if (olderThan != null)
            {
                return await DeleteOlderThanAsync(traceService, olderThan.Value, cancellationToken).ConfigureAwait(false);
            }

            return await DeleteByFilterAsync(traceService, typeName, messageName, primaryEntity, errorsOnly, cancellationToken).ConfigureAwait(false);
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

    private static async Task<PluginTracesDeleteResult> DeleteByIdsAsync(
        IPluginTraceService traceService,
        string[] ids,
        CancellationToken cancellationToken)
    {
        if (ids.Length == 0)
        {
            throw new ArgumentException("The 'ids' array must contain at least one trace ID.", nameof(ids));
        }

        var guids = new List<Guid>(ids.Length);
        foreach (var id in ids)
        {
            if (!Guid.TryParse(id, out var guid))
            {
                throw new ArgumentException($"Invalid trace ID format: '{id}'. Expected a GUID.", nameof(ids));
            }

            guids.Add(guid);
        }

        var deletedCount = await traceService.DeleteByIdsAsync(guids, progress: null, cancellationToken).ConfigureAwait(false);

        return new PluginTracesDeleteResult
        {
            DeletedCount = deletedCount
        };
    }

    private static async Task<PluginTracesDeleteResult> DeleteOlderThanAsync(
        IPluginTraceService traceService,
        TimeSpan olderThan,
        CancellationToken cancellationToken)
    {
        var deletedCount = await traceService.DeleteOlderThanAsync(olderThan, progress: null, cancellationToken).ConfigureAwait(false);

        return new PluginTracesDeleteResult
        {
            DeletedCount = deletedCount
        };
    }

    private static async Task<PluginTracesDeleteResult> DeleteByFilterAsync(
        IPluginTraceService traceService,
        string? typeName,
        string? messageName,
        string? primaryEntity,
        bool? errorsOnly,
        CancellationToken cancellationToken)
    {
        var filter = new PluginTraceFilter
        {
            TypeName = typeName,
            MessageName = messageName,
            PrimaryEntity = primaryEntity,
            HasException = errorsOnly == true ? true : null
        };

        var deletedCount = await traceService.DeleteByFilterAsync(filter, progress: null, cancellationToken).ConfigureAwait(false);

        return new PluginTracesDeleteResult
        {
            DeletedCount = deletedCount
        };
    }
}

/// <summary>
/// Result of the plugin_traces_delete tool.
/// </summary>
public sealed class PluginTracesDeleteResult
{
    /// <summary>
    /// Number of traces deleted.
    /// </summary>
    [JsonPropertyName("deletedCount")]
    public int DeletedCount { get; set; }
}
