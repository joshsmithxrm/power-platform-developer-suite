using System.ComponentModel;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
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

    // The argument names the tool declares, exactly as spelt in its schema.
    private static readonly HashSet<string> DeclaredArguments = new(StringComparer.Ordinal)
    {
        "ids", "olderThanDays", "typeName", "messageName", "primaryEntity", "errorsOnly", "confirmEnvironment",
    };

    // A refusal that reaches the MCP client with its code, its message and the field in its context.
    private static PpdsValidationException Invalid(string field, string message)
        => new(field, message) { Context = new Dictionary<string, object> { ["field"] = field } };

    /// <summary>
    /// Deletes plugin trace logs by specific IDs, by age threshold, or by filter criteria.
    /// </summary>
    /// <param name="ids">Trace IDs to delete (array of GUID strings).</param>
    /// <param name="olderThanDays">Delete all traces older than this many days.</param>
    /// <param name="typeName">Delete traces matching this plugin type name.</param>
    /// <param name="messageName">Delete traces matching this message name.</param>
    /// <param name="primaryEntity">Delete traces matching this entity logical name.</param>
    /// <param name="errorsOnly">Delete only traces with exceptions.</param>
    /// <param name="requestContext">
    /// The MCP request, bound by the SDK and not part of the tool's schema. Its raw argument names are
    /// checked so that a name the tool does not declare is refused instead of being ignored. Null when the
    /// tool is called in-process.
    /// </param>
    /// <param name="confirmEnvironment">URL of the session's environment, acknowledging a protected target (#1720).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result with count of deleted traces.</returns>
    [McpServerTool(Name = "ppds_plugin_traces_delete")]
    [Description("Delete plugin trace logs. Provide exactly one mode: specific IDs for targeted deletion, olderThanDays for age-based cleanup, or filter parameters (typeName, messageName, primaryEntity, errorsOnly) for criteria-based deletion.")]
    public async Task<PluginTracesDeleteResult> ExecuteAsync(
        [Description("Trace IDs to delete (array of GUID strings from ppds_plugin_traces_list)")]
        string[]? ids = null,
        [Description("Delete traces created more than this many days ago (a whole number from 1 to 36500; the cut-off is now in UTC less the days). Use for bulk cleanup.")]
        int? olderThanDays = null,
        [Description("Delete traces of this plugin type: the whole class name with its namespace (e.g., 'Contoso.Plugins.AccountCreate'), not a part of it. It covers the class in every assembly and version; to choose one, give the whole type text that ppds_plugin_traces_list shows.")]
        string? typeName = null,
        [Description("Delete traces of this message: the whole name (e.g., 'Create', 'Update')")]
        string? messageName = null,
        [Description("Delete traces of this entity: the whole logical name (e.g., 'account')")]
        string? primaryEntity = null,
        [Description("Delete only traces that have exceptions")]
        bool? errorsOnly = null,
        RequestContext<CallToolRequestParams>? requestContext = null,
        [Description(ConfirmEnvironmentEveryCallDescription)]
        string? confirmEnvironment = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (Context.IsReadOnly)
            {
                throw ReadOnlyRefusal(
                    "Cannot delete plugin traces: this MCP session is read-only.");
            }

            // An argument name the tool does not declare (a misspelling, another letter case, a daemon-only
            // field such as mode or startDate, a wrapped filter) would be ignored by the binding and the
            // delete would act on more traces than the caller described: refuse it, naming it.
            if (requestContext?.Params?.Arguments is { } arguments)
            {
                var undeclared = arguments.Keys
                    .Where(k => !DeclaredArguments.Contains(k))
                    .OrderBy(k => k, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (undeclared != null)
                {
                    throw Invalid(undeclared,
                        $"'{undeclared}' is not a parameter of this tool; nothing was deleted. " +
                        "Parameters (exact spelling): ids, olderThanDays, typeName, messageName, primaryEntity, errorsOnly, confirmEnvironment.");
                }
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
                throw Invalid(blank[0],
                    $"'{blank[0]}' is empty; nothing was deleted. Leave it out to not filter by it, or give a value.");
            }

            int modeCount = (ids != null && ids.Length > 0 ? 1 : 0)
                + (olderThanDays.HasValue ? 1 : 0)
                + (hasFilter ? 1 : 0);

            if (modeCount == 0)
            {
                throw new PpdsException(ErrorCodes.Validation.RequiredField,
                    "At least one parameter is required: provide 'ids' for targeted deletion, 'olderThanDays' for age-based cleanup, or filter parameters (typeName, messageName, primaryEntity, errorsOnly) for criteria-based deletion.");
            }

            if (modeCount > 1)
            {
                throw new PpdsException(ErrorCodes.Validation.RequiredField,
                    "Only one deletion mode may be used per call: 'ids', 'olderThanDays', or filter parameters (typeName, messageName, primaryEntity, errorsOnly).");
            }

            // An empty ids array beside another mode, or an id that is not a GUID, is refused before the
            // scope (and its connection) is created.
            if (ids is { Length: 0 })
            {
                throw Invalid(nameof(ids), "The 'ids' array must contain at least one trace ID; nothing was deleted.");
            }

            var parsedIds = ids == null ? null : PluginTraceDeleteFilter.ParseIds(ids);
            PluginTraceFilter? filter = null;
            if (hasFilter)
            {
                filter = new PluginTraceFilter
                {
                    TypeName = typeName,
                    MessageName = messageName,
                    PrimaryEntity = primaryEntity,
                    HasException = errorsOnly == true ? true : null
                };
                PluginTraceDeleteFilter.EnsureRestricts(filter, DateTime.UtcNow);
            }

            // Checked before the scope (and its connection) is created.
            TimeSpan? olderThan = olderThanDays.HasValue ? PluginTraceAge.FromDays(olderThanDays.Value) : null;

            await using var serviceProvider = await CreateScopeAsync(cancellationToken).ConfigureAwait(false);
            await ConfirmEnvironmentEveryCallAsync(serviceProvider, "ppds_plugin_traces_delete", confirmEnvironment, cancellationToken).ConfigureAwait(false);
            var traceService = serviceProvider.GetRequiredService<IPluginTraceService>();

            int deletedCount;
            if (parsedIds != null)
            {
                deletedCount = await traceService.DeleteByIdsAsync(parsedIds, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else if (olderThan.HasValue)
            {
                deletedCount = await traceService.DeleteOlderThanAsync(olderThan.Value, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else
            {
                deletedCount = await traceService.DeleteByFilterAsync(filter!, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            return new PluginTracesDeleteResult { DeletedCount = deletedCount };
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
