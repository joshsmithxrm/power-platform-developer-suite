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
using PPDS.Query.Intellisense;
using PPDS.Query.Parsing;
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
    /// Maps to: ppds plugintraces list --json
    /// </summary>
    [JsonRpcMethod("pluginTraces/list")]
    public async Task<PluginTracesListResponse> PluginTracesListAsync(
        TraceFilterDto? filter = null,
        int top = 100,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var traceService = sp.GetRequiredService<IPluginTraceService>();
            var serviceFilter = MapTraceFilterFromDto(filter);
            var result = await traceService.ListAsync(serviceFilter, top, ct);

            return new PluginTracesListResponse
            {
                TotalCount = result.TotalCount,
                Traces = result.Items.Select(MapTraceInfoToDto).ToList()
            };
        }, cancellationToken);
    }

    /// <summary>
    /// Gets a single plugin trace with full details.
    /// Maps to: ppds plugintraces get --json
    /// </summary>
    [JsonRpcMethod("pluginTraces/get")]
    public async Task<PluginTracesGetResponse> PluginTracesGetAsync(
        string id,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id) || !Guid.TryParse(id, out var traceId))
        {
            throw new RpcException(
                ErrorCodes.Validation.RequiredField,
                "The 'id' parameter must be a valid GUID");
        }

        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var traceService = sp.GetRequiredService<IPluginTraceService>();
            var trace = await traceService.GetAsync(traceId, ct)
                ?? throw new RpcException(
                    ErrorCodes.Operation.NotFound,
                    $"Plugin trace '{id}' not found");

            return new PluginTracesGetResponse
            {
                Trace = MapTraceDetailToDto(trace)
            };
        }, cancellationToken);
    }

    /// <summary>
    /// Builds a timeline hierarchy from traces with the given correlation ID.
    /// Maps to: ppds plugintraces timeline --json
    /// </summary>
    [JsonRpcMethod("pluginTraces/timeline")]
    public async Task<PluginTracesTimelineResponse> PluginTracesTimelineAsync(
        string correlationId,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(correlationId) || !Guid.TryParse(correlationId, out var corrId))
        {
            throw new RpcException(
                ErrorCodes.Validation.RequiredField,
                "The 'correlationId' parameter must be a valid GUID");
        }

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
    /// Maps to: ppds plugintraces delete --json
    /// </summary>
    [JsonRpcMethod("pluginTraces/delete")]
    public async Task<PluginTracesDeleteResponse> PluginTracesDeleteAsync(
        string[]? ids = null,
        int? olderThanDays = null,
        TraceDeleteFilterDto? filter = null,
        string? environmentUrl = null,
        string? profileName = null,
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
        PluginTraceFilter? deleteFilter = null;
        try
        {
            if (olderThanDays != null)
            {
                olderThan = PluginTraceAge.FromDays(olderThanDays.Value);
            }

            // A filter value that cannot be read, or a filter that restricts nothing, is refused
            // before connecting, naming the field; nothing is deleted.
            if (filter != null)
            {
                deleteFilter = MapTraceFilterForDelete(filter);
                PluginTraceDeleteFilter.EnsureRestricts(deleteFilter, DateTime.UtcNow);
            }
        }
        catch (PpdsException ex)
        {
            throw MapPpdsToRpcException(ex);
        }

        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var traceService = sp.GetRequiredService<IPluginTraceService>();
            int deletedCount;

            if (ids != null && ids.Length > 0)
            {
                var guids = new List<Guid>(ids.Length);
                foreach (var idStr in ids)
                {
                    if (!Guid.TryParse(idStr, out var guid))
                    {
                        throw new RpcException(
                            ErrorCodes.Validation.InvalidValue,
                            $"The ID '{idStr}' is not a valid GUID");
                    }
                    guids.Add(guid);
                }

                deletedCount = await traceService.DeleteByIdsAsync(guids, cancellationToken: ct);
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
    /// Maps to: ppds plugintraces tracelevel --json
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
    /// Maps to: ppds plugintraces settracelevel --json
    /// </summary>
    [JsonRpcMethod("pluginTraces/setTraceLevel")]
    public async Task<PluginTracesSetTraceLevelResponse> PluginTracesSetTraceLevelAsync(
        string level,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(level))
        {
            throw new RpcException(
                ErrorCodes.Validation.RequiredField,
                "The 'level' parameter is required");
        }

        if (!Enum.TryParse<PluginTraceLogSetting>(level, ignoreCase: true, out var setting))
        {
            throw new RpcException(
                ErrorCodes.Validation.InvalidValue,
                $"Invalid trace level '{level}'. Valid values are: Off, Exception, All");
        }

        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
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

    private static PluginTraceFilter? MapTraceFilterFromDto(TraceFilterDto? dto)
    {
        if (dto == null) return null;

        PluginTraceMode? mode = null;
        if (dto.Mode != null && Enum.TryParse<PluginTraceMode>(dto.Mode, ignoreCase: true, out var parsedMode))
        {
            mode = parsedMode;
        }

        return new PluginTraceFilter
        {
            TypeName = dto.TypeName,
            MessageName = dto.MessageName,
            PrimaryEntity = dto.PrimaryEntity,
            Mode = mode,
            HasException = dto.HasException,
            CorrelationId = dto.CorrelationId != null && Guid.TryParse(dto.CorrelationId, out var corrId) ? corrId : null,
            MinDurationMs = dto.MinDurationMs,
            CreatedAfter = dto.StartDate != null && DateTime.TryParse(dto.StartDate, null, System.Globalization.DateTimeStyles.RoundtripKind, out var startDate) ? startDate : null,
            CreatedBefore = dto.EndDate != null && DateTime.TryParse(dto.EndDate, null, System.Globalization.DateTimeStyles.RoundtripKind, out var endDate) ? endDate : null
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
            DurationMs = trace.DurationMs,
            HasException = trace.HasException,
            CorrelationId = trace.CorrelationId?.ToString()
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
            Stage = detail.OperationType.ToString(),
            ConstructorStartTime = detail.ConstructorStartTime?.ToString("o"),
            IsSystemCreated = detail.IsSystemCreated,
            CreatedById = detail.CreatedById?.ToString(),
            CreatedOnBehalfById = detail.CreatedOnBehalfById?.ToString(),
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
}

public class PluginTraceDetailDto : PluginTraceInfoDto
{
    [JsonPropertyName("constructorDurationMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ConstructorDurationMs { get; set; }

    [JsonPropertyName("executionStartTime")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExecutionStartTime { get; set; }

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
    [JsonPropertyName("stage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Stage { get; set; }

    [JsonPropertyName("constructorStartTime")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConstructorStartTime { get; set; }

    [JsonPropertyName("isSystemCreated")]
    public bool IsSystemCreated { get; set; }

    [JsonPropertyName("createdById")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CreatedById { get; set; }

    [JsonPropertyName("createdOnBehalfById")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CreatedOnBehalfById { get; set; }

    [JsonPropertyName("pluginStepId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PluginStepId { get; set; }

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
/// The filter of <c>pluginTraces/delete</c>: the same properties as <see cref="TraceFilterDto"/>, plus
/// every property it does not declare, kept so the delete can refuse it naming it (a misspelt
/// criterion would otherwise be discarded and the delete would be broader than asked).
/// <c>pluginTraces/list</c> keeps <see cref="TraceFilterDto"/>, which ignores them. It is read by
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
