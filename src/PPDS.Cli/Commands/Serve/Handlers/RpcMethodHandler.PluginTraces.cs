using System.Diagnostics;
using System.Text.Json.Serialization;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Auth.Credentials;
using PPDS.Auth.Discovery;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Plugins.Models;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Services.History;
using PPDS.Cli.Services.Profile;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Diagnostics;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Models;
using Authoring = PPDS.Dataverse.Metadata.Authoring;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Query.Execution;
using PPDS.Dataverse.Security;
using PPDS.Cli.Services.ConnectionReferences;
using PPDS.Cli.Services.DeploymentSettings;
using PPDS.Cli.Services.EnvironmentVariables;
using PPDS.Cli.Services.Flows;
using PPDS.Cli.Services.ImportJobs;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Cli.Services.PluginTraces;
using PPDS.Cli.Services.Solutions;
using PPDS.Cli.Services.WebResources;
using PPDS.Cli.Services;
using PPDS.Cli.Services.Query;
using PPDS.Dataverse.Sql.Intellisense;
using PPDS.Cli.Services.Query.Intellisense;
using PPDS.Cli.Services.Query.Parsing;
using System.Threading;
using StreamJsonRpc;

// Aliases to disambiguate from local DTOs
using PluginTypeInfoModel = PPDS.Cli.Plugins.Registration.PluginTypeInfo;
using PluginImageInfoModel = PPDS.Cli.Plugins.Registration.PluginImageInfo;
using PluginAssemblyInfoModel = PPDS.Cli.Plugins.Registration.PluginAssemblyInfo;
using PluginPackageInfoModel = PPDS.Cli.Plugins.Registration.PluginPackageInfo;
using PluginStepInfoModel = PPDS.Cli.Plugins.Registration.PluginStepInfo;
using ConnRefRelationshipType = PPDS.Cli.Services.ConnectionReferences.RelationshipType;
using WebResourceInfoModel = PPDS.Cli.Services.WebResources.WebResourceInfo;

namespace PPDS.Cli.Commands.Serve.Handlers;

public partial class RpcMethodHandler
{
    #region Plugin Traces

    /// <summary>
    /// Lists plugin trace logs with optional filtering.
    /// Maps to: ppds plugin-traces list --json
    /// </summary>
    [JsonRpcMethod("pluginTraces/list")]
    public async Task<PluginTracesListResponse> PluginTracesListAsync(
        TraceListFilterDto? filter = null,
        int top = 100,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        // A mode or date that cannot be read is refused before connecting. Left out, it would make the
        // list hold more than was asked for, without saying so.
        PluginTraceFilter? serviceFilter;
        try
        {
            serviceFilter = MapTraceFilterFromDto(filter);
        }
        catch (PpdsException ex)
        {
            throw MapPpdsToRpcException(ex);
        }

        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var traceService = sp.GetRequiredService<IPluginTraceService>();
            var result = await traceService.ListAsync(serviceFilter, top, ct);
            var steps = await traceService.GetStepsAsync(result.Items.Select(t => t.PluginStepId).OfType<Guid>(), ct);

            return new PluginTracesListResponse
            {
                TotalCount = result.TotalCount,
                TotalIsUnknown = result.TotalIsUnknown,
                StepsRead = steps != null,
                Traces = result.Items.Select(t =>
                {
                    var dto = MapTraceInfoToDto(t);
                    dto.StepStage = StepOf(t, steps)?.Stage;
                    return dto;
                }).ToList()
            };
        }, cancellationToken);
    }

    /// <summary>
    /// Gets a single plugin trace with full details.
    /// Maps to: ppds plugin-traces get --json
    /// </summary>
    [JsonRpcMethod("pluginTraces/get")]
    public async Task<PluginTracesGetResponse> PluginTracesGetAsync(
        string id,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        var traceId = ReadRecordId(id, nameof(id));

        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var traceService = sp.GetRequiredService<IPluginTraceService>();
            var trace = await traceService.GetAsync(traceId, ct)
                ?? throw new RpcException(
                    ErrorCodes.Operation.NotFound,
                    $"Plugin trace '{id}' not found");

            var steps = await traceService.GetStepsAsync(trace.PluginStepId is { } stepId ? [stepId] : [], ct);
            var step = StepOf(trace, steps);
            var dto = MapTraceDetailToDto(trace);
            dto.StepStage = step?.Stage;
            dto.StepName = step?.Name;
            dto.StepOrder = step?.Order;
            dto.StepFound = steps == null ? null : step != null;

            return new PluginTracesGetResponse { Trace = dto };
        }, cancellationToken);
    }

    /// <summary>
    /// Builds a timeline hierarchy from traces with the given correlation ID.
    /// Maps to: ppds plugin-traces timeline --json
    /// </summary>
    [JsonRpcMethod("pluginTraces/timeline")]
    public async Task<PluginTracesTimelineResponse> PluginTracesTimelineAsync(
        string correlationId,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        var corrId = ReadRecordId(correlationId, nameof(correlationId));

        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var traceService = sp.GetRequiredService<IPluginTraceService>();
            var nodes = await traceService.BuildTimelineAsync(corrId, ct);

            return new PluginTracesTimelineResponse
            {
                Nodes = nodes.Select(MapTimelineNodeToDto).ToList()
            };
        }, cancellationToken);
    }

    /// <summary>
    /// Deletes plugin traces by IDs, by age, or by filter.
    /// Maps to: ppds plugin-traces delete --json
    /// </summary>
    [JsonRpcMethod("pluginTraces/delete")]
    public async Task<PluginTracesDeleteResponse> PluginTracesDeleteAsync(
        string[]? ids = null,
        int? olderThanDays = null,
        TraceDeleteFilterDto? filter = null,
        string? environmentUrl = null,
        string? profileName = null,
        string? confirmEnvironment = null,
        CancellationToken cancellationToken = default)
    {
        int modeCount = (ids != null && ids.Length > 0 ? 1 : 0)
            + (olderThanDays.HasValue ? 1 : 0)
            + (filter != null ? 1 : 0);
        if (modeCount == 0)
            throw new RpcException(ErrorCodes.Validation.RequiredField, "One of 'ids', 'olderThanDays', or 'filter' must be provided");
        if (modeCount > 1)
            throw new RpcException(ErrorCodes.Validation.RequiredField, "Only one of 'ids', 'olderThanDays', or 'filter' may be provided per call");

        // Checked before connecting: 0, a negative number or more than the maximum is refused with
        // Validation.InvalidValue (a value too large for a TimeSpan included).
        TimeSpan? olderThan = null;
        Guid[]? parsedIds = null;
        PluginTraceFilter? deleteFilter = null;
        try
        {
            if (olderThanDays != null)
            {
                olderThan = PluginTraceAge.FromDays(olderThanDays.Value);
            }

            if (ids is { Length: > 0 })
            {
                parsedIds = PluginTraceDeleteFilter.ParseIds(ids);
            }

            // A filter value that cannot be read, or a filter that restricts nothing, is refused
            // before connecting, naming the field; nothing is deleted.
            if (filter != null)
            {
                deleteFilter = MapTraceFilterForDelete(filter);
                PluginTraceDeleteFilter.EnsureRestricts(deleteFilter, DateTime.UtcNow, "filter.");
            }
        }
        catch (PpdsException ex)
        {
            throw MapPpdsToRpcException(ex);
        }

        return await WithWriteTargetAsync(new(confirmEnvironment), profileName, environmentUrl, async (sp, ct) =>
        {
            var traceService = sp.GetRequiredService<IPluginTraceService>();
            int deletedCount;

            if (parsedIds != null)
            {
                deletedCount = await traceService.DeleteByIdsAsync(parsedIds, cancellationToken: ct);
            }
            else if (olderThan != null)
            {
                deletedCount = await traceService.DeleteOlderThanAsync(olderThan.Value, cancellationToken: ct);
            }
            else
            {
                deletedCount = await traceService.DeleteByFilterAsync(deleteFilter!, cancellationToken: ct);
            }

            return new PluginTracesDeleteResponse
            {
                DeletedCount = deletedCount
            };
        }, cancellationToken);
    }

    /// <summary>
    /// Gets the current plugin trace logging level.
    /// Maps to: ppds plugin-traces settings get --json
    /// </summary>
    [JsonRpcMethod("pluginTraces/traceLevel")]
    public async Task<PluginTracesTraceLevelResponse> PluginTracesTraceLevelAsync(
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var traceService = sp.GetRequiredService<IPluginTraceService>();
            var settings = await traceService.GetSettingsAsync(ct);

            return new PluginTracesTraceLevelResponse
            {
                Level = settings.SettingName,
                LevelValue = (int)settings.Setting
            };
        }, cancellationToken);
    }

    /// <summary>
    /// Sets the plugin trace logging level.
    /// Maps to: ppds plugin-traces settings set --json
    /// </summary>
    [JsonRpcMethod("pluginTraces/setTraceLevel")]
    public async Task<PluginTracesSetTraceLevelResponse> PluginTracesSetTraceLevelAsync(
        string level,
        string? environmentUrl = null,
        string? profileName = null,
        string? confirmEnvironment = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(level))
        {
            throw new RpcException(
                ErrorCodes.Validation.RequiredField,
                "The 'level' parameter is required");
        }

        if (!EnumMemberName.TryParse<PluginTraceLogSetting>(level, out var setting))
        {
            throw new RpcException(
                ErrorCodes.Validation.InvalidValue,
                $"Invalid trace level '{level}'. Valid values are: Off, Exception, All");
        }

        return await WithWriteTargetAsync(new(confirmEnvironment), profileName, environmentUrl, async (sp, ct) =>
        {
            var traceService = sp.GetRequiredService<IPluginTraceService>();
            await traceService.SetSettingsAsync(setting, ct);

            return new PluginTracesSetTraceLevelResponse
            {
                Success = true
            };
        }, cancellationToken);
    }

    // ── Plugin Traces mapper helpers ────────────────────────────────────────

    /// <summary>
    /// The filter of a list. A mode or date that is present is read as for a delete, so an empty or unreadable
    /// one is refused naming the field. Empty names and properties the filter does not declare are ignored.
    /// </summary>
    private static PluginTraceFilter? MapTraceFilterFromDto(TraceListFilterDto? dto)
    {
        if (dto == null) return null;

        const string listed = PluginTraceDeleteFilter.NothingListed;

        return new PluginTraceFilter
        {
            TypeName = dto.TypeName,
            TypeNameContains = dto.TypeNameContains,
            ExactNames = dto.ExactNames,
            MessageName = dto.MessageName,
            PrimaryEntity = dto.PrimaryEntity,
            Mode = dto.Mode is { } m ? PluginTraceDeleteFilter.ParseMode(m, "filter.mode", listed) : null,
            HasException = dto.HasException,
            CorrelationId = ReadOptionalRecordId(dto.CorrelationId, "filter.correlationId"),
            MinDurationMs = dto.MinDurationMs,
            CreatedAfter = dto.StartDate is { } s ? PluginTraceDeleteFilter.ParseInstant(s, "filter.startDate", listed) : null,
            CreatedBefore = dto.EndDate is { } e ? PluginTraceDeleteFilter.ParseInstant(e, "filter.endDate", listed) : null
        };
    }

    /// <summary>
    /// The filter of a delete, read strictly; nothing the caller supplied is dropped, which would widen
    /// the delete. A property the filter does not declare, or gives more than once, is refused naming
    /// it. A string criterion
    /// (type name, message name, primary entity, mode, start date, end date, correlation id) that is
    /// present must be readable: empty, whitespace or unreadable is refused naming the field; omitted
    /// (or JSON <c>null</c>, which binds the same) is absent. Dates, mode and correlation id are read by
    /// the shared parsers in <see cref="PluginTraceDeleteFilter"/>.
    /// </summary>
    private static PluginTraceFilter MapTraceFilterForDelete(TraceDeleteFilterDto dto)
    {
        if (dto.RepeatedProperties is { Count: > 0 } repeated)
        {
            throw new PpdsValidationException(repeated.Select(k => new ValidationError("filter." + k,
                $"The filter gives filter.{k} more than once; nothing was deleted. Give each property once.")));
        }

        if (dto.UnrecognisedProperties is { Count: > 0 } unrecognised)
        {
            throw new PpdsValidationException(unrecognised.Keys
                .OrderBy(k => k, StringComparer.Ordinal)
                .Select(k => new ValidationError("filter." + k,
                    $"The filter has a property this delete does not recognise (filter.{k}); nothing was deleted. " +
                    "Recognised: typeName, messageName, primaryEntity, mode, hasException, correlationId, minDurationMs, startDate, endDate.")));
        }

        const string mode = "filter.mode", correlationId = "filter.correlationId",
            startDate = "filter.startDate", endDate = "filter.endDate";

        return new PluginTraceFilter
        {
            TypeName = Typed(dto.TypeName, "filter.typeName"),
            MessageName = Typed(dto.MessageName, "filter.messageName"),
            PrimaryEntity = Typed(dto.PrimaryEntity, "filter.primaryEntity"),
            Mode = Typed(dto.Mode, mode) is { } m ? PluginTraceDeleteFilter.ParseMode(m, mode) : null,
            HasException = dto.HasException,
            CorrelationId = Typed(dto.CorrelationId, correlationId) is { } c
                ? PluginTraceDeleteFilter.ParseCorrelationId(c, correlationId) : null,
            MinDurationMs = dto.MinDurationMs,
            CreatedAfter = Typed(dto.StartDate, startDate) is { } s ? PluginTraceDeleteFilter.ParseInstant(s, startDate) : null,
            CreatedBefore = Typed(dto.EndDate, endDate) is { } e ? PluginTraceDeleteFilter.ParseInstant(e, endDate) : null
        };

        static string? Typed(string? value, string field)
        {
            if (value == null) return null;
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new PpdsValidationException(field,
                    $"The filter's {field} is empty; nothing was deleted. Leave it out to not filter by it, or give a value.");
            }
            return value;
        }
    }

    private static PluginTraceStep? StepOf(PluginTraceInfo trace, IReadOnlyDictionary<Guid, PluginTraceStep>? steps)
        => trace.PluginStepId is { } id ? steps?.GetValueOrDefault(id) : null;

    private static PluginTraceInfoDto MapTraceInfoToDto(PluginTraceInfo trace)
    {
        return new PluginTraceInfoDto
        {
            Id = trace.Id.ToString(),
            TypeName = trace.TypeName,
            MessageName = trace.MessageName,
            PrimaryEntity = trace.PrimaryEntity,
            Mode = trace.Mode == PluginTraceMode.Synchronous ? "Sync" : "Async",
            OperationType = trace.OperationType.ToString(),
            Depth = trace.Depth,
            CreatedOn = trace.CreatedOn.ToString("o"),
            ExecutionStartTime = trace.ExecutionStartTime?.ToString("o"),
            DurationMs = trace.DurationMs,
            HasException = trace.HasException,
            CorrelationId = trace.CorrelationId?.ToString(),
            PluginStepId = trace.PluginStepId?.ToString()
        };
    }

    private static PluginTraceDetailDto MapTraceDetailToDto(PluginTraceDetail detail)
    {
        return new PluginTraceDetailDto
        {
            Id = detail.Id.ToString(),
            TypeName = detail.TypeName,
            MessageName = detail.MessageName,
            PrimaryEntity = detail.PrimaryEntity,
            Mode = detail.Mode == PluginTraceMode.Synchronous ? "Sync" : "Async",
            OperationType = detail.OperationType.ToString(),
            Depth = detail.Depth,
            CreatedOn = detail.CreatedOn.ToString("o"),
            DurationMs = detail.DurationMs,
            HasException = detail.HasException,
            CorrelationId = detail.CorrelationId?.ToString(),
            ConstructorDurationMs = detail.ConstructorDurationMs,
            ExecutionStartTime = detail.ExecutionStartTime?.ToString("o"),
            ExceptionDetails = detail.ExceptionDetails,
            MessageBlock = detail.MessageBlock,
            Configuration = detail.Configuration,
            SecureConfiguration = detail.SecureConfiguration,
            RequestId = detail.RequestId?.ToString(),
            // Additional fields (PT-01 through PT-09)
            ConstructorStartTime = detail.ConstructorStartTime?.ToString("o"),
            IsSystemCreated = detail.IsSystemCreated,
            CreatedById = detail.CreatedById?.ToString(),
            CreatedByName = detail.CreatedByName,
            CreatedOnBehalfById = detail.CreatedOnBehalfById?.ToString(),
            CreatedOnBehalfByName = detail.CreatedOnBehalfByName,
            PluginStepId = detail.PluginStepId?.ToString(),
            PersistenceKey = detail.PersistenceKey?.ToString(),
            OrganizationId = detail.OrganizationId?.ToString(),
            Profile = detail.Profile
        };
    }

    private static TimelineNodeDto MapTimelineNodeToDto(TimelineNode node)
    {
        return new TimelineNodeDto
        {
            TraceId = node.Trace.Id.ToString(),
            TypeName = node.Trace.TypeName,
            MessageName = node.Trace.MessageName,
            PrimaryEntity = node.Trace.PrimaryEntity,
            CreatedOn = node.Trace.CreatedOn.ToString("o"),
            ExecutionStartTime = node.Trace.ExecutionStartTime?.ToString("o"),
            Depth = node.Trace.Depth,
            DurationMs = node.Trace.DurationMs,
            HasException = node.Trace.HasException,
            OffsetPercent = node.OffsetPercent,
            WidthPercent = node.WidthPercent,
            HierarchyDepth = node.HierarchyDepth,
            Children = node.Children.Select(MapTimelineNodeToDto).ToList()
        };
    }

    #endregion
}

public class PluginTracesListResponse
{
    [JsonPropertyName("traces")]
    public List<PluginTraceInfoDto> Traces { get; set; } = [];

    [JsonPropertyName("totalCount")]
    public int TotalCount { get; set; }

    /// <summary>Whether Dataverse gave no count. <see cref="TotalCount"/> is then the number of traces in this answer.</summary>
    [JsonPropertyName("totalIsUnknown")]
    public bool TotalIsUnknown { get; set; }

    /// <summary>Whether the steps could be read. If so, a trace without a stage names a step that no longer exists, or none.</summary>
    [JsonPropertyName("stepsRead")]
    public bool StepsRead { get; set; }
}

public class PluginTracesGetResponse
{
    [JsonPropertyName("trace")]
    public PluginTraceDetailDto Trace { get; set; } = null!;
}

public class PluginTracesTimelineResponse
{
    [JsonPropertyName("nodes")]
    public List<TimelineNodeDto> Nodes { get; set; } = [];
}

public class PluginTracesDeleteResponse
{
    [JsonPropertyName("deletedCount")]
    public int DeletedCount { get; set; }
}

public class PluginTracesTraceLevelResponse
{
    [JsonPropertyName("level")]
    public string Level { get; set; } = "";

    [JsonPropertyName("levelValue")]
    public int LevelValue { get; set; }
}

public class PluginTracesSetTraceLevelResponse
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }
}

public class PluginTraceInfoDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("typeName")]
    public string TypeName { get; set; } = "";

    [JsonPropertyName("messageName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MessageName { get; set; }

    [JsonPropertyName("primaryEntity")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PrimaryEntity { get; set; }

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "";

    [JsonPropertyName("operationType")]
    public string OperationType { get; set; } = "";

    [JsonPropertyName("depth")]
    public int Depth { get; set; }

    [JsonPropertyName("createdOn")]
    public string CreatedOn { get; set; } = "";

    [JsonPropertyName("durationMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DurationMs { get; set; }

    [JsonPropertyName("hasException")]
    public bool HasException { get; set; }

    [JsonPropertyName("correlationId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CorrelationId { get; set; }

    /// <summary>When the plugin started, to the millisecond. <see cref="CreatedOn"/> is when the trace was written, some seconds later.</summary>
    [JsonPropertyName("executionStartTime")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExecutionStartTime { get; set; }

    [JsonPropertyName("pluginStepId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PluginStepId { get; set; }

    /// <summary>The stage of the step as it is registered now. The trace does not record one.</summary>
    [JsonPropertyName("stepStage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? StepStage { get; set; }
}

public class PluginTraceDetailDto : PluginTraceInfoDto
{
    [JsonPropertyName("constructorDurationMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ConstructorDurationMs { get; set; }

    [JsonPropertyName("exceptionDetails")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExceptionDetails { get; set; }

    [JsonPropertyName("messageBlock")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MessageBlock { get; set; }

    [JsonPropertyName("configuration")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Configuration { get; set; }

    [JsonPropertyName("secureConfiguration")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SecureConfiguration { get; set; }

    [JsonPropertyName("requestId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RequestId { get; set; }

    // Additional fields (PT-01 through PT-09)
    [JsonPropertyName("constructorStartTime")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConstructorStartTime { get; set; }

    [JsonPropertyName("isSystemCreated")]
    public bool IsSystemCreated { get; set; }

    [JsonPropertyName("createdById")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CreatedById { get; set; }

    [JsonPropertyName("createdByName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CreatedByName { get; set; }

    [JsonPropertyName("createdOnBehalfById")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CreatedOnBehalfById { get; set; }

    [JsonPropertyName("createdOnBehalfByName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CreatedOnBehalfByName { get; set; }

    /// <summary>Whether the trace's step exists now, or null when that could not be read.</summary>
    [JsonPropertyName("stepFound")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? StepFound { get; set; }

    [JsonPropertyName("stepName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StepName { get; set; }

    [JsonPropertyName("stepOrder")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? StepOrder { get; set; }

    [JsonPropertyName("persistenceKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PersistenceKey { get; set; }

    [JsonPropertyName("organizationId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OrganizationId { get; set; }

    [JsonPropertyName("profile")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Profile { get; set; }
}

public class TimelineNodeDto
{
    [JsonPropertyName("traceId")]
    public string TraceId { get; set; } = "";

    [JsonPropertyName("typeName")]
    public string TypeName { get; set; } = "";

    [JsonPropertyName("messageName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MessageName { get; set; }

    [JsonPropertyName("primaryEntity")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PrimaryEntity { get; set; }

    [JsonPropertyName("createdOn")]
    public string CreatedOn { get; set; } = "";

    [JsonPropertyName("executionStartTime")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExecutionStartTime { get; set; }

    [JsonPropertyName("depth")]
    public int Depth { get; set; }

    [JsonPropertyName("durationMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DurationMs { get; set; }

    [JsonPropertyName("hasException")]
    public bool HasException { get; set; }

    [JsonPropertyName("offsetPercent")]
    public double OffsetPercent { get; set; }

    [JsonPropertyName("widthPercent")]
    public double WidthPercent { get; set; }

    [JsonPropertyName("hierarchyDepth")]
    public int HierarchyDepth { get; set; }

    [JsonPropertyName("children")]
    public List<TimelineNodeDto> Children { get; set; } = [];
}

public class TraceFilterDto
{
    [JsonPropertyName("typeName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TypeName { get; set; }

    [JsonPropertyName("messageName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MessageName { get; set; }

    [JsonPropertyName("primaryEntity")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PrimaryEntity { get; set; }

    [JsonPropertyName("mode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Mode { get; set; }

    [JsonPropertyName("hasException")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasException { get; set; }

    [JsonPropertyName("correlationId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CorrelationId { get; set; }

    [JsonPropertyName("minDurationMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MinDurationMs { get; set; }

    [JsonPropertyName("startDate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StartDate { get; set; }

    [JsonPropertyName("endDate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EndDate { get; set; }
}

/// <summary>
/// The filter of <c>pluginTraces/list</c>. A delete always matches names whole, so it does not take the two extra properties.
/// </summary>
public class TraceListFilterDto : TraceFilterDto
{
    /// <summary>Text that the type name contains. No character in it is a wildcard.</summary>
    [JsonPropertyName("typeNameContains")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TypeNameContains { get; set; }

    /// <summary>Whether the type, message and entity names match whole, as in a delete.</summary>
    [JsonPropertyName("exactNames")]
    public bool ExactNames { get; set; }
}

/// <summary>
/// The filter of <c>pluginTraces/delete</c>: the same properties as <see cref="TraceFilterDto"/>, plus
/// every property it does not declare, kept so the delete can refuse it naming it (a misspelt
/// criterion would otherwise be discarded and the delete would be broader than asked).
/// <c>pluginTraces/list</c> takes <see cref="TraceListFilterDto"/>, which ignores them. It is read by
/// <see cref="TraceDeleteFilterDtoConverter"/>, which also records a property name given more than once
/// (JSON binding keeps only the last value, which would drop the earlier condition).
/// </summary>
[JsonConverter(typeof(TraceDeleteFilterDtoConverter))]
public class TraceDeleteFilterDto : TraceFilterDto
{
    /// <summary>Properties of the request's filter that this type does not declare.</summary>
    [JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? UnrecognisedProperties { get; set; }

    /// <summary>Property names the request's filter gives more than once, in the order first repeated.</summary>
    [JsonIgnore]
    public IReadOnlyList<string>? RepeatedProperties { get; set; }
}

/// <summary>
/// Reads the delete's filter from the raw JSON object, so that a property name given more than once is
/// seen (and refused by the handler) instead of being bound last-wins. Everything else binds exactly as
/// <see cref="TraceFilterDto"/> plus extension data would, with the same serializer options.
/// </summary>
public sealed class TraceDeleteFilterDtoConverter : JsonConverter<TraceDeleteFilterDto>
{
    /// <inheritdoc />
    public override TraceDeleteFilterDto Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options)
    {
        using var document = System.Text.Json.JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            throw new System.Text.Json.JsonException("The filter must be a JSON object.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var repeated = new List<string>();
        foreach (var property in root.EnumerateObject())
        {
            if (!seen.Add(property.Name) && !repeated.Contains(property.Name, StringComparer.Ordinal))
            {
                repeated.Add(property.Name);
            }
        }

        var shape = System.Text.Json.JsonSerializer.Deserialize<Shape>(root.GetRawText(), options)!;
        return new TraceDeleteFilterDto
        {
            TypeName = shape.TypeName,
            MessageName = shape.MessageName,
            PrimaryEntity = shape.PrimaryEntity,
            Mode = shape.Mode,
            HasException = shape.HasException,
            CorrelationId = shape.CorrelationId,
            MinDurationMs = shape.MinDurationMs,
            StartDate = shape.StartDate,
            EndDate = shape.EndDate,
            UnrecognisedProperties = shape.Unrecognised,
            RepeatedProperties = repeated.Count > 0 ? repeated : null,
        };
    }

    /// <inheritdoc />
    public override void Write(System.Text.Json.Utf8JsonWriter writer, TraceDeleteFilterDto value, System.Text.Json.JsonSerializerOptions options)
        => System.Text.Json.JsonSerializer.Serialize<TraceFilterDto>(writer, value, options);

    // The declared properties plus extension data, without this converter.
    private sealed class Shape : TraceFilterDto
    {
        [JsonExtensionData]
        public Dictionary<string, System.Text.Json.JsonElement>? Unrecognised { get; set; }
    }
}

// ── Metadata DTOs ────────────────────────────────────────────────────────
