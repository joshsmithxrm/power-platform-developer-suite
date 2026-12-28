using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Models;
using PPDS.Dataverse.Pooling;
using PPDS.Cli.Services.PluginTraces;

namespace PPDS.Cli.Services.PluginTraces;

/// <summary>
/// Service for querying and managing plugin trace logs.
/// </summary>
public class PluginTraceService : IPluginTraceService
{
    private readonly IDataverseConnectionPool _pool;
    private readonly IShakedownGuard _guard;
    private readonly ILogger<PluginTraceService> _logger;
    private readonly TimeProvider _clock;

    /// <summary>How many step IDs go into one query, well below the number of conditions Dataverse accepts.</summary>
    private const int StepsPerQuery = 250;

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginTraceService"/> class, reading the
    /// system clock.
    /// </summary>
    /// <param name="pool">The connection pool.</param>
    /// <param name="guard">The shakedown guard gating mutations.</param>
    /// <param name="logger">The logger.</param>
    public PluginTraceService(
        IDataverseConnectionPool pool,
        IShakedownGuard guard,
        ILogger<PluginTraceService> logger)
        : this(pool, guard, logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginTraceService"/> class.
    /// </summary>
    /// <param name="pool">The connection pool.</param>
    /// <param name="guard">The shakedown guard gating mutations.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="clock">The clock the age cut-off and its check read (in UTC).</param>
    public PluginTraceService(
        IDataverseConnectionPool pool,
        IShakedownGuard guard,
        ILogger<PluginTraceService> logger,
        TimeProvider clock)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <inheritdoc />
    public async Task<ListResult<PluginTraceInfo>> ListAsync(
        PluginTraceFilter? filter = null,
        int top = 100,
        CancellationToken cancellationToken = default)
    {
        // D2: the pooled client is disposed before CountAsync takes its own
        var items = await QueryAsync(BuildListQuery(filter, top), cancellationToken);

        // Wire existing CountAsync into TotalCount for I4 transparency.
        // CountAsync acquires its own pooled client — safe now that the first is disposed.
        // Intentional degradation: count query failure does not fail the entire list operation.
        // TotalCount falls back to the number of rows. Fewer rows than asked for are all there are;
        // otherwise the result says that the total is unknown. PpdsException from CountAsync is already structured;
        // we intentionally swallow it here to keep ListAsync usable. Per design 2026-04-20.
        int totalCount;
        var totalIsUnknown = false;
        try
        {
            totalCount = await CountAsync(filter, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "CountAsync failed, using items count as total");
            totalCount = items.Count;
            totalIsUnknown = items.Count >= top;
        }

        return new ListResult<PluginTraceInfo>
        {
            Items = items,
            TotalCount = totalCount,
            TotalIsUnknown = totalIsUnknown,
            WasTruncated = totalIsUnknown || items.Count < totalCount
        };
    }

    private async Task<List<PluginTraceInfo>> QueryAsync(QueryExpression query, CancellationToken cancellationToken)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        _logger.LogDebug("Querying plugin traces with top: {Top}", query.TopCount);
        try
        {
            var result = await client.RetrieveMultipleAsync(query, cancellationToken);
            return result.Entities.Select(MapToPluginTraceInfo).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new PpdsException(
                ErrorCodes.PluginTrace.ListFailed,
                "Failed to retrieve plugin trace logs from Dataverse.",
                ex);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Guid, PluginTraceStep>?> GetStepsAsync(
        IEnumerable<Guid> stepIds,
        CancellationToken cancellationToken = default)
    {
        var steps = new Dictionary<Guid, PluginTraceStep>();
        var ids = stepIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (ids.Count == 0) return steps;

        try
        {
            await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
            foreach (var chunk in ids.Chunk(StepsPerQuery))
            {
                var query = new QueryExpression(SdkMessageProcessingStep.EntityLogicalName)
                {
                    ColumnSet = new ColumnSet(
                        SdkMessageProcessingStep.Fields.Name,
                        SdkMessageProcessingStep.Fields.Stage,
                        SdkMessageProcessingStep.Fields.Rank)
                };
                query.Criteria.AddCondition(SdkMessageProcessingStep.Fields.SdkMessageProcessingStepId, ConditionOperator.In,
                    chunk.Cast<object>().ToArray());

                var result = await client.RetrieveMultipleAsync(query, cancellationToken);
                foreach (var step in result.Entities)
                {
                    steps[step.Id] = new PluginTraceStep
                    {
                        Id = step.Id,
                        Name = step.GetAttributeValue<string>(SdkMessageProcessingStep.Fields.Name),
                        Stage = step.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.Stage)?.Value,
                        Order = step.GetAttributeValue<int?>(SdkMessageProcessingStep.Fields.Rank)
                    };
                }
            }

            return steps;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Someone who may read traces need not be allowed to read steps. The caller says that they are missing.
            _logger.LogDebug(ex, "The steps of the plugin traces could not be read");
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<PluginTraceDetail?> GetAsync(
        Guid traceId,
        CancellationToken cancellationToken = default)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        try
        {
            var trace = await client.RetrieveAsync(
                PluginTraceLog.EntityLogicalName,
                traceId,
                new ColumnSet(true),
                cancellationToken);

            return MapToPluginTraceDetail(trace);
        }
        catch (Exception ex) when (MissingRecord.IsReportedBy(ex))
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<List<PluginTraceInfo>> GetRelatedAsync(
        Guid correlationId,
        int top = 1000,
        CancellationToken cancellationToken = default)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        var query = new QueryExpression(PluginTraceLog.EntityLogicalName)
        {
            ColumnSet = GetListColumnSet(),
            TopCount = top,
            Orders = { new OrderExpression(PluginTraceLog.Fields.CreatedOn, OrderType.Ascending) }
        };

        query.Criteria.AddCondition(PluginTraceLog.Fields.CorrelationId, ConditionOperator.Equal, correlationId);

        _logger.LogDebug("Getting related traces for correlation ID: {CorrelationId}", correlationId);
        var result = await client.RetrieveMultipleAsync(query, cancellationToken);

        return result.Entities.Select(MapToPluginTraceInfo).ToList();
    }

    /// <inheritdoc />
    public async Task<List<TimelineNode>> BuildTimelineAsync(
        Guid correlationId,
        CancellationToken cancellationToken = default)
    {
        var traces = await GetRelatedAsync(correlationId, 1000, cancellationToken);
        return TimelineHierarchyBuilder.BuildWithPositioning(traces);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(
        Guid traceId,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugintraces.delete");

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        try
        {
            await client.DeleteAsync(PluginTraceLog.EntityLogicalName, traceId, cancellationToken);
            _logger.LogInformation("Deleted plugin trace: {TraceId}", traceId);
            return true;
        }
        catch (Exception ex) when (MissingRecord.IsReportedBy(ex))
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<int> DeleteByIdsAsync(
        IEnumerable<Guid> traceIds,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugintraces.deleteByIds");

        var ids = traceIds.ToList();
        if (ids.Count == 0) return 0;

        int deleted = 0;

        // Use pool parallelism for efficient deletion
        var parallelism = Math.Min(_pool.GetTotalRecommendedParallelism(), ids.Count);

        await Parallel.ForEachAsync(
            ids,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = parallelism,
                CancellationToken = cancellationToken
            },
            async (traceId, ct) =>
            {
                await using var client = await _pool.GetClientAsync(cancellationToken: ct);
                try
                {
                    await client.DeleteAsync(PluginTraceLog.EntityLogicalName, traceId, ct);
                    var count = Interlocked.Increment(ref deleted);
                    progress?.Report(count);
                }
                catch (Exception ex) when (MissingRecord.IsReportedBy(ex))
                {
                    // Trace already deleted, skip
                }
            });

        _logger.LogInformation("Deleted {Count} of {Total} plugin traces", deleted, ids.Count);
        return deleted;
    }

    /// <inheritdoc />
    public async Task<int> DeleteByFilterAsync(
        PluginTraceFilter filter,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugintraces.deleteByFilter");

        // Refused before anything is read: a filter that restricts nothing would delete every trace.
        PluginTraceDeleteFilter.EnsureRestricts(filter, _clock.GetUtcNow().UtcDateTime);

        return await DeleteMatchingAsync(filter, progress, cancellationToken);
    }

    /// <summary>
    /// Deletes every trace the filter matches, page by page, matching names exactly. Callers check the filter first; an empty
    /// filter here deletes every trace, which only <see cref="DeleteAllAsync"/> asks for.
    /// </summary>
    private async Task<int> DeleteMatchingAsync(
        PluginTraceFilter filter,
        IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        int totalDeleted = 0;

        // Page through all matching records
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var page = await QueryAsync(BuildListQuery(filter, top: 5000, exactNames: true), cancellationToken);
            if (page.Count == 0)
            {
                break;
            }

            var ids = page.Select(t => t.Id).ToList();

            // Create wrapper progress that adds to total
            var batchProgress = new Progress<int>(count =>
            {
                progress?.Report(totalDeleted + count);
            });

            var batchDeleted = await DeleteByIdsAsync(ids, batchProgress, cancellationToken);
            totalDeleted += batchDeleted;

            // A full page of which nothing could be deleted would be listed again for ever.
            if (batchDeleted == 0 && page.Count >= 5000)
            {
                throw new PpdsException(
                    ErrorCodes.PluginTrace.DeleteMadeNoProgress,
                    $"Deleting plug-in traces stopped: a full page of {page.Count} matching traces was listed again " +
                    $"but none of them could be deleted. {totalDeleted} trace(s) were deleted before this.");
            }

            // If we deleted fewer than requested, we're done
            if (page.Count < 5000)
            {
                break;
            }
        }

        return totalDeleted;
    }

    /// <inheritdoc />
    public async Task<int> DeleteAllAsync(
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugintraces.deleteAll");

        // The one explicit delete of every trace: the empty filter is intended here.
        return await DeleteMatchingAsync(new PluginTraceFilter(), progress, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<int> DeleteOlderThanAsync(
        TimeSpan olderThan,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // Refused before anything is read: a zero or negative age would put the cut-off at or
        // after now, and every trace would match.
        var cutoff = PluginTraceAge.CutoffUtc(olderThan, _clock.GetUtcNow().UtcDateTime);
        return await DeleteCreatedBeforeAsync(cutoff, progress, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<int> DeleteCreatedBeforeAsync(
        DateTime cutoffUtc,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (cutoffUtc.Kind != DateTimeKind.Utc)
        {
            throw new PpdsException(
                ErrorCodes.Validation.InvalidValue,
                "The cut-off for deleting plug-in traces must be a UTC time.");
        }

        // At least the shortest age the form can express in the past: a cut-off at or just before
        // now matches (nearly) every trace.
        if (cutoffUtc > _clock.GetUtcNow().UtcDateTime - PluginTraceAge.MinAge)
        {
            throw new PpdsException(
                ErrorCodes.Validation.InvalidValue,
                "The cut-off for deleting plug-in traces must be at least one minute in the past; a cut-off at or near now matches every trace. " +
                "To delete every trace, use the separate option that deletes all traces.");
        }

        _guard.EnsureCanMutate("plugintraces.deleteOlderThan");

        // The cut-off was checked above (UTC, at least the shortest age in the past).
        var filter = new PluginTraceFilter { CreatedBefore = cutoffUtc };
        return await DeleteMatchingAsync(filter, progress, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<PluginTraceSettings> GetSettingsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        // Query the single organization record for the trace setting
        var query = new QueryExpression("organization")
        {
            ColumnSet = new ColumnSet("plugintracelogsetting"),
            TopCount = 1
        };

        EntityCollection result;
        try
        {
            result = await client.RetrieveMultipleAsync(query, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new PpdsException(
                ErrorCodes.PluginTrace.GetSettingsFailed,
                "Failed to retrieve plugin trace log settings from Dataverse.",
                ex);
        }

        var org = result.Entities.FirstOrDefault();

        var settingValue = org?.GetAttributeValue<OptionSetValue>("plugintracelogsetting")?.Value ?? 0;

        return new PluginTraceSettings
        {
            Setting = (PluginTraceLogSetting)settingValue
        };
    }

    /// <inheritdoc />
    public async Task SetSettingsAsync(
        PluginTraceLogSetting setting,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugintraces.setSettings");

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        // First get the organization ID
        var query = new QueryExpression("organization")
        {
            ColumnSet = new ColumnSet("organizationid"),
            TopCount = 1
        };

        EntityCollection result;
        try
        {
            result = await client.RetrieveMultipleAsync(query, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new PpdsException(
                ErrorCodes.PluginTrace.SetSettingsFailed,
                "Failed to retrieve the organization record needed to update plugin trace settings.",
                ex);
        }

        var org = result.Entities.FirstOrDefault()
            ?? throw new PpdsException(ErrorCodes.PluginTrace.SetSettingsFailed, "Organization record not found.");

        // Update the trace setting
        var update = new Entity("organization", org.Id)
        {
            ["plugintracelogsetting"] = new OptionSetValue((int)setting)
        };

        try
        {
            await client.UpdateAsync(update, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new PpdsException(
                ErrorCodes.PluginTrace.SetSettingsFailed,
                $"Failed to update plugin trace log settings to '{setting}' in Dataverse.",
                ex);
        }

        _logger.LogInformation("Set plugin trace log setting to: {Setting}", setting);
    }

    /// <inheritdoc />
    public async Task<int> CountAsync(
        PluginTraceFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        var fetchXml = BuildCountFetchXml(filter);
        EntityCollection result;
        try
        {
            result = await client.RetrieveMultipleAsync(new FetchExpression(fetchXml), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new PpdsException(
                ErrorCodes.PluginTrace.CountFailed,
                "Failed to count plugin trace logs in Dataverse.",
                ex);
        }

        var countEntity = result.Entities.FirstOrDefault();
        if (countEntity == null) return 0;

        var countValue = countEntity.GetAttributeValue<AliasedValue>("count");
        return countValue?.Value is int count ? count : 0;
    }

    /// <summary>
    /// A date for a FetchXML condition. A UTC value on a whole second (every age cut-off) is sent as
    /// <c>yyyy-MM-ddTHH:mm:ssZ</c>, the form observed to be read as a UTC instant; any other value keeps
    /// the round-trip form, so no instant is moved.
    /// </summary>
    private static string FetchDate(DateTime value)
        => value.Kind == DateTimeKind.Utc && value.Ticks % TimeSpan.TicksPerSecond == 0
            ? value.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture)
            : value.ToString("o", System.Globalization.CultureInfo.InvariantCulture);

    private static string BuildCountFetchXml(PluginTraceFilter? filter)
    {
        var conditions = new System.Text.StringBuilder();

        if (filter != null)
        {
            // The names match as in BuildListQuery, so that the count is that of the list.
            if (!string.IsNullOrEmpty(filter.TypeName) && filter.ExactNames)
                conditions.Append($"<filter type=\"or\"><condition attribute=\"typename\" operator=\"eq\" value=\"{EscapeXml(filter.TypeName)}\" />" +
                    $"<condition attribute=\"typename\" operator=\"like\" value=\"{EscapeXml(EscapeLike(filter.TypeName))}, %\" /></filter>");
            else if (!string.IsNullOrEmpty(filter.TypeName))
                conditions.Append($"<condition attribute=\"typename\" operator=\"like\" value=\"%{EscapeXml(filter.TypeName)}%\" />");

            if (!string.IsNullOrEmpty(filter.TypeNameContains))
                conditions.Append($"<condition attribute=\"typename\" operator=\"like\" value=\"%{EscapeXml(EscapeLike(filter.TypeNameContains))}%\" />");

            if (!string.IsNullOrEmpty(filter.MessageName))
                conditions.Append(NameCondition("messagename", filter.MessageName, filter.ExactNames));

            if (!string.IsNullOrEmpty(filter.PrimaryEntity))
                conditions.Append(NameCondition("primaryentity", filter.PrimaryEntity, filter.ExactNames));

            if (filter.Mode.HasValue)
                conditions.Append($"<condition attribute=\"mode\" operator=\"eq\" value=\"{(int)filter.Mode.Value}\" />");

            if (filter.OperationType.HasValue)
                conditions.Append($"<condition attribute=\"operationtype\" operator=\"eq\" value=\"{(int)filter.OperationType.Value}\" />");

            if (filter.MinDepth.HasValue)
                conditions.Append($"<condition attribute=\"depth\" operator=\"ge\" value=\"{filter.MinDepth.Value}\" />");

            if (filter.MaxDepth.HasValue)
                conditions.Append($"<condition attribute=\"depth\" operator=\"le\" value=\"{filter.MaxDepth.Value}\" />");

            if (filter.CreatedAfter.HasValue)
                conditions.Append($"<condition attribute=\"createdon\" operator=\"ge\" value=\"{FetchDate(filter.CreatedAfter.Value)}\" />");

            if (filter.CreatedBefore.HasValue)
                conditions.Append($"<condition attribute=\"createdon\" operator=\"lt\" value=\"{FetchDate(filter.CreatedBefore.Value)}\" />");

            if (filter.MinDurationMs.HasValue)
                conditions.Append($"<condition attribute=\"performanceexecutionduration\" operator=\"ge\" value=\"{filter.MinDurationMs.Value}\" />");

            if (filter.MaxDurationMs.HasValue)
                conditions.Append($"<condition attribute=\"performanceexecutionduration\" operator=\"le\" value=\"{filter.MaxDurationMs.Value}\" />");

            if (filter.HasException.HasValue)
            {
                // Dataverse stores an empty string, not null, for a successful run. Same rule as BuildListQuery.
                if (filter.HasException.Value)
                    conditions.Append("<condition attribute=\"exceptiondetails\" operator=\"not-null\" /><condition attribute=\"exceptiondetails\" operator=\"ne\" value=\"\" />");
                else
                    conditions.Append("<filter type=\"or\"><condition attribute=\"exceptiondetails\" operator=\"null\" /><condition attribute=\"exceptiondetails\" operator=\"eq\" value=\"\" /></filter>");
            }

            if (filter.CorrelationId.HasValue)
                conditions.Append($"<condition attribute=\"correlationid\" operator=\"eq\" value=\"{filter.CorrelationId.Value}\" />");

            if (filter.RequestId.HasValue)
                conditions.Append($"<condition attribute=\"requestid\" operator=\"eq\" value=\"{filter.RequestId.Value}\" />");

            if (filter.PluginStepId.HasValue)
                conditions.Append($"<condition attribute=\"pluginstepid\" operator=\"eq\" value=\"{filter.PluginStepId.Value}\" />");
        }

        return $@"<fetch aggregate=""true"">
  <entity name=""plugintracelog"">
    <attribute name=""plugintracelogid"" alias=""count"" aggregate=""count"" />
    <filter type=""and"">{conditions}</filter>
  </entity>
</fetch>";
    }

    private static string NameCondition(string attribute, string name, bool exact) => exact
        ? $"<condition attribute=\"{attribute}\" operator=\"eq\" value=\"{EscapeXml(name)}\" />"
        : $"<condition attribute=\"{attribute}\" operator=\"like\" value=\"%{EscapeXml(name)}%\" />";

    private static string EscapeXml(string value)
    {
        return value
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;")
            .Replace("'", "&apos;");
    }

    /// <param name="filter">The filter, or null for every trace.</param>
    /// <param name="top">The most traces to return.</param>
    /// <param name="exactNames">
    /// Whether the type, message and table names must match whole, as a delete needs, also when the filter does not ask for it.
    /// </param>
    private static QueryExpression BuildListQuery(PluginTraceFilter? filter, int top, bool exactNames = false)
    {
        var query = new QueryExpression(PluginTraceLog.EntityLogicalName)
        {
            ColumnSet = GetListColumnSet(),
            TopCount = top
        };

        // Default ordering by created date descending (most recent first)
        var orderBy = filter?.OrderBy ?? "createdon desc";
        var orderParts = orderBy.Split(' ', 2);
        var orderField = orderParts[0];
        var orderDir = orderParts.Length > 1 && orderParts[1].Equals("asc", StringComparison.OrdinalIgnoreCase)
            ? OrderType.Ascending
            : OrderType.Descending;
        query.Orders.Add(new OrderExpression(orderField, orderDir));

        if (filter == null) return query;

        exactNames |= filter.ExactNames;

        // Apply filter conditions
        if (!string.IsNullOrEmpty(filter.TypeName) && exactNames)
        {
            // Dataverse stores "Namespace.Class, Assembly, Version=..."; the class name alone is a whole name too.
            var typeName = query.Criteria.AddFilter(LogicalOperator.Or);
            typeName.AddCondition(PluginTraceLog.Fields.TypeName, ConditionOperator.Equal, filter.TypeName);
            typeName.AddCondition(PluginTraceLog.Fields.TypeName, ConditionOperator.Like, $"{EscapeLike(filter.TypeName)}, %");
        }
        else if (!string.IsNullOrEmpty(filter.TypeName))
        {
            query.Criteria.AddCondition(PluginTraceLog.Fields.TypeName, ConditionOperator.Like, $"%{filter.TypeName}%");
        }

        if (!string.IsNullOrEmpty(filter.TypeNameContains))
        {
            query.Criteria.AddCondition(PluginTraceLog.Fields.TypeName, ConditionOperator.Like, $"%{EscapeLike(filter.TypeNameContains)}%");
        }

        if (!string.IsNullOrEmpty(filter.MessageName))
        {
            AddNameCondition(PluginTraceLog.Fields.MessageName, filter.MessageName);
        }

        if (!string.IsNullOrEmpty(filter.PrimaryEntity))
        {
            AddNameCondition(PluginTraceLog.Fields.PrimaryEntity, filter.PrimaryEntity);
        }

        if (filter.Mode.HasValue)
        {
            query.Criteria.AddCondition(PluginTraceLog.Fields.Mode, ConditionOperator.Equal, (int)filter.Mode.Value);
        }

        if (filter.OperationType.HasValue)
        {
            query.Criteria.AddCondition(PluginTraceLog.Fields.OperationType, ConditionOperator.Equal, (int)filter.OperationType.Value);
        }

        if (filter.MinDepth.HasValue)
        {
            query.Criteria.AddCondition(PluginTraceLog.Fields.Depth, ConditionOperator.GreaterEqual, filter.MinDepth.Value);
        }

        if (filter.MaxDepth.HasValue)
        {
            query.Criteria.AddCondition(PluginTraceLog.Fields.Depth, ConditionOperator.LessEqual, filter.MaxDepth.Value);
        }

        if (filter.CreatedAfter.HasValue)
        {
            query.Criteria.AddCondition(PluginTraceLog.Fields.CreatedOn, ConditionOperator.GreaterEqual, filter.CreatedAfter.Value);
        }

        if (filter.CreatedBefore.HasValue)
        {
            query.Criteria.AddCondition(PluginTraceLog.Fields.CreatedOn, ConditionOperator.LessThan, filter.CreatedBefore.Value);
        }

        if (filter.MinDurationMs.HasValue)
        {
            query.Criteria.AddCondition(PluginTraceLog.Fields.PerformanceExecutionDuration, ConditionOperator.GreaterEqual, filter.MinDurationMs.Value);
        }

        if (filter.MaxDurationMs.HasValue)
        {
            query.Criteria.AddCondition(PluginTraceLog.Fields.PerformanceExecutionDuration, ConditionOperator.LessEqual, filter.MaxDurationMs.Value);
        }

        if (filter.HasException.HasValue)
        {
            // Dataverse stores an empty string, not null, for a successful run. Same rule as BuildCountFetchXml.
            if (filter.HasException.Value)
            {
                query.Criteria.AddCondition(PluginTraceLog.Fields.ExceptionDetails, ConditionOperator.NotNull);
                query.Criteria.AddCondition(PluginTraceLog.Fields.ExceptionDetails, ConditionOperator.NotEqual, string.Empty);
            }
            else
            {
                var succeeded = query.Criteria.AddFilter(LogicalOperator.Or);
                succeeded.AddCondition(PluginTraceLog.Fields.ExceptionDetails, ConditionOperator.Null);
                succeeded.AddCondition(PluginTraceLog.Fields.ExceptionDetails, ConditionOperator.Equal, string.Empty);
            }
        }

        if (filter.CorrelationId.HasValue)
        {
            query.Criteria.AddCondition(PluginTraceLog.Fields.CorrelationId, ConditionOperator.Equal, filter.CorrelationId.Value);
        }

        if (filter.RequestId.HasValue)
        {
            query.Criteria.AddCondition(PluginTraceLog.Fields.RequestId, ConditionOperator.Equal, filter.RequestId.Value);
        }

        if (filter.PluginStepId.HasValue)
        {
            query.Criteria.AddCondition(PluginTraceLog.Fields.PluginStepId, ConditionOperator.Equal, filter.PluginStepId.Value);
        }

        return query;

        void AddNameCondition(string column, string name)
        {
            if (exactNames) query.Criteria.AddCondition(column, ConditionOperator.Equal, name);
            else query.Criteria.AddCondition(column, ConditionOperator.Like, $"%{name}%");
        }
    }

    /// <summary>Text for a <c>like</c> condition in which no character is a wildcard.</summary>
    private static string EscapeLike(string value)
        => value.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");

    private static ColumnSet GetListColumnSet()
    {
        // Minimal columns for list view (excludes large text fields)
        return new ColumnSet(
            PluginTraceLog.Fields.PluginTraceLogId,
            PluginTraceLog.Fields.TypeName,
            PluginTraceLog.Fields.MessageName,
            PluginTraceLog.Fields.PrimaryEntity,
            PluginTraceLog.Fields.Mode,
            PluginTraceLog.Fields.OperationType,
            PluginTraceLog.Fields.Depth,
            PluginTraceLog.Fields.CreatedOn,
            PluginTraceLog.Fields.PerformanceExecutionStartTime,
            PluginTraceLog.Fields.PerformanceExecutionDuration,
            PluginTraceLog.Fields.ExceptionDetails, // Only read for HasException
            PluginTraceLog.Fields.CorrelationId,
            PluginTraceLog.Fields.RequestId,
            PluginTraceLog.Fields.PluginStepId);
    }

    private static PluginTraceInfo MapToPluginTraceInfo(Entity trace)
    {
        var modeValue = trace.GetAttributeValue<OptionSetValue>(PluginTraceLog.Fields.Mode);
        var opTypeValue = trace.GetAttributeValue<OptionSetValue>(PluginTraceLog.Fields.OperationType);

        return new PluginTraceInfo
        {
            Id = trace.Id,
            TypeName = trace.GetAttributeValue<string>(PluginTraceLog.Fields.TypeName) ?? string.Empty,
            MessageName = trace.GetAttributeValue<string>(PluginTraceLog.Fields.MessageName),
            PrimaryEntity = trace.GetAttributeValue<string>(PluginTraceLog.Fields.PrimaryEntity),
            Mode = modeValue != null ? (PluginTraceMode)modeValue.Value : PluginTraceMode.Synchronous,
            OperationType = opTypeValue != null ? (PluginTraceOperationType)opTypeValue.Value : PluginTraceOperationType.Unknown,
            Depth = trace.GetAttributeValue<int?>(PluginTraceLog.Fields.Depth) ?? 1,
            CreatedOn = trace.GetAttributeValue<DateTime?>(PluginTraceLog.Fields.CreatedOn) ?? DateTime.MinValue,
            ExecutionStartTime = trace.GetAttributeValue<DateTime?>(PluginTraceLog.Fields.PerformanceExecutionStartTime),
            DurationMs = trace.GetAttributeValue<int?>(PluginTraceLog.Fields.PerformanceExecutionDuration),
            HasException = !string.IsNullOrEmpty(trace.GetAttributeValue<string>(PluginTraceLog.Fields.ExceptionDetails)),
            CorrelationId = trace.GetAttributeValue<Guid?>(PluginTraceLog.Fields.CorrelationId),
            RequestId = trace.GetAttributeValue<Guid?>(PluginTraceLog.Fields.RequestId),
            PluginStepId = trace.GetAttributeValue<Guid?>(PluginTraceLog.Fields.PluginStepId)
        };
    }

    private static PluginTraceDetail MapToPluginTraceDetail(Entity trace)
    {
        var info = MapToPluginTraceInfo(trace);
        var createdBy = trace.GetAttributeValue<EntityReference>(PluginTraceLog.Fields.CreatedBy);
        var createdOnBehalfBy = trace.GetAttributeValue<EntityReference>(PluginTraceLog.Fields.CreatedOnBehalfBy);

        return new PluginTraceDetail
        {
            Id = info.Id,
            TypeName = info.TypeName,
            MessageName = info.MessageName,
            PrimaryEntity = info.PrimaryEntity,
            Mode = info.Mode,
            OperationType = info.OperationType,
            Depth = info.Depth,
            CreatedOn = info.CreatedOn,
            DurationMs = info.DurationMs,
            HasException = info.HasException,
            CorrelationId = info.CorrelationId,
            RequestId = info.RequestId,
            PluginStepId = info.PluginStepId,
            ConstructorDurationMs = trace.GetAttributeValue<int?>(PluginTraceLog.Fields.PerformanceConstructorDuration),
            ExecutionStartTime = info.ExecutionStartTime,
            ConstructorStartTime = trace.GetAttributeValue<DateTime?>(PluginTraceLog.Fields.PerformanceConstructorStartTime),
            ExceptionDetails = trace.GetAttributeValue<string>(PluginTraceLog.Fields.ExceptionDetails),
            MessageBlock = trace.GetAttributeValue<string>(PluginTraceLog.Fields.MessageBlock),
            Configuration = trace.GetAttributeValue<string>(PluginTraceLog.Fields.Configuration),
            SecureConfiguration = trace.GetAttributeValue<string>(PluginTraceLog.Fields.SecureConfiguration),
            Profile = trace.GetAttributeValue<string>(PluginTraceLog.Fields.Profile),
            OrganizationId = trace.GetAttributeValue<Guid?>(PluginTraceLog.Fields.OrganizationId),
            PersistenceKey = trace.GetAttributeValue<Guid?>(PluginTraceLog.Fields.PersistenceKey),
            IsSystemCreated = trace.GetAttributeValue<bool?>(PluginTraceLog.Fields.IsSystemCreated) ?? false,
            CreatedById = createdBy?.Id,
            CreatedByName = createdBy?.Name,
            CreatedOnBehalfById = createdOnBehalfBy?.Id,
            CreatedOnBehalfByName = createdOnBehalfBy?.Name
        };
    }
}
