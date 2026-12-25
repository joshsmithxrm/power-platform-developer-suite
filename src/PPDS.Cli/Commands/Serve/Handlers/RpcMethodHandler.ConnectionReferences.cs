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
    #region Connection References

    /// <summary>
    /// Lists connection references, optionally filtered by solution.
    /// Enriches with connection status from Power Platform API (graceful degradation for SPN).
    /// Maps to: ppds connref list --json
    /// </summary>
    [JsonRpcMethod("connectionReferences/list")]
    public async Task<ConnectionReferencesListResponse> ConnectionReferencesListAsync(
        string? solutionId = null,
        string? environmentUrl = null,
        bool includeInactive = false,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, profile, env, ct) =>
        {
            var connRefService = sp.GetRequiredService<IConnectionReferenceService>();
            var result = await connRefService.ListAsync(solutionName: solutionId, includeInactive: includeInactive, cancellationToken: ct);

            // Try to enrich with connection status from Power Platform API
            Dictionary<string, ConnectionInfo>? connectionMap = null;
            string? statusError = null;
            try
            {
                var connectionService = await ResolveTargetConnectionServiceAsync(sp, profile, env.Url, ct);
                using var disposeConnectionService = connectionService as IDisposable;
                var connections = await connectionService.ListAsync(cancellationToken: ct);
                connectionMap = connections.ToDictionary(c => c.ConnectionId, c => c);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Unable to retrieve connection status (SPN may not have access to Connections API). Continuing without connection enrichment.");
                statusError = WhyConnectionsWereNotRead(ex);
            }

            return new ConnectionReferencesListResponse
            {
                TotalCount = result.TotalCount,
                FiltersApplied = result.FiltersApplied.ToList(),
                ConnectionStatusError = statusError,
                References = result.Items.Select(r => MapConnectionReferenceToDto(r, connectionMap)).ToList()
            };
        }, cancellationToken);
    }

    /// <summary>
    /// Gets a single connection reference with dependent flows and connection details.
    /// Maps to: ppds connref get --json
    /// </summary>
    [JsonRpcMethod("connectionReferences/get")]
    public async Task<ConnectionReferencesGetResponse> ConnectionReferencesGetAsync(
        string logicalName,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(logicalName))
        {
            throw new RpcException(
                ErrorCodes.Validation.RequiredField,
                "The 'logicalName' parameter is required");
        }

        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, profile, env, ct) =>
        {
            var connRefService = sp.GetRequiredService<IConnectionReferenceService>();

            var reference = await connRefService.GetAsync(logicalName, ct)
                ?? throw new RpcException(
                    ErrorCodes.Operation.NotFound,
                    $"Connection reference '{logicalName}' not found");

            var flows = await connRefService.GetFlowsUsingAsync(logicalName, ct);

            // Try to get connection details (graceful degradation for SPN)
            ConnectionInfo? connectionInfo = null;
            string? statusError = null;
            if (!string.IsNullOrEmpty(reference.ConnectionId))
            {
                try
                {
                    var connectionService = await ResolveTargetConnectionServiceAsync(sp, profile, env.Url, ct);
                    using var disposeConnectionService = connectionService as IDisposable;
                    connectionInfo = await connectionService.GetAsync(reference.ConnectionId, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Unable to retrieve connection details for '{ConnectionId}' (SPN may not have access). Continuing without connection enrichment.", reference.ConnectionId);
                    statusError = WhyConnectionsWereNotRead(ex);
                }
            }

            return new ConnectionReferencesGetResponse
            {
                ConnectionStatusError = statusError,
                Reference = MapConnectionReferenceToDetailDto(reference, flows, connectionInfo)
            };
        }, cancellationToken);
    }

    /// <summary>
    /// Analyzes connection references for orphaned references and flows.
    /// Maps to: ppds connref analyze --json
    /// </summary>
    [JsonRpcMethod("connectionReferences/analyze")]
    public async Task<ConnectionReferencesAnalyzeResponse> ConnectionReferencesAnalyzeAsync(
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var connRefService = sp.GetRequiredService<IConnectionReferenceService>();
            var analysis = await connRefService.AnalyzeAsync(cancellationToken: ct);

            var orphanedReferences = analysis.Relationships
                .Where(r => r.Type == ConnRefRelationshipType.OrphanedConnectionReference)
                .Select(r => new OrphanedReferenceDto
                {
                    LogicalName = r.ConnectionReferenceLogicalName ?? "",
                    DisplayName = r.ConnectionReferenceDisplayName,
                    ConnectorId = r.ConnectorId
                })
                .ToList();

            var orphanedFlows = analysis.Relationships
                .Where(r => r.Type == ConnRefRelationshipType.OrphanedFlow)
                .Select(r => new OrphanedFlowDto
                {
                    UniqueName = r.FlowUniqueName ?? "",
                    DisplayName = r.FlowDisplayName,
                    MissingReference = r.ConnectionReferenceLogicalName
                })
                .ToList();

            return new ConnectionReferencesAnalyzeResponse
            {
                OrphanedReferences = orphanedReferences,
                OrphanedFlows = orphanedFlows,
                TotalReferences = analysis.Relationships.Count(r =>
                    r.Type == ConnRefRelationshipType.OrphanedConnectionReference ||
                    r.Type == ConnRefRelationshipType.FlowToConnectionReference),
                TotalFlows = analysis.Relationships.Count(r =>
                    r.Type == ConnRefRelationshipType.OrphanedFlow ||
                    r.Type == ConnRefRelationshipType.FlowToConnectionReference)
            };
        }, cancellationToken);
    }

    /// <summary>
    /// Why the status of connections is missing, for the user (#2633). Text that is not PPDS's own, such as the body of
    /// the service's answer, stays in the log.
    /// </summary>
    private static string WhyConnectionsWereNotRead(Exception ex) => ex switch
    {
        ConnectionService.ConnectionsApiDeniedException denied => denied.AsAuthException().UserMessage,
        PpdsException { ErrorCode: ErrorCodes.External.ServiceUnavailable } => "The Power Apps service answered with an error. The PPDS log has the details.",
        PpdsException refusal => refusal.UserMessage,
        _ => ExceptionMapper.ForClient(ex)?.Message ?? "The request failed. The PPDS log has the details."
    };

    private static ConnectionReferenceInfoDto MapConnectionReferenceToDto(
        ConnectionReferenceInfo r,
        Dictionary<string, ConnectionInfo>? connectionMap)
    {
        ConnectionInfo? connInfo = null;
        if (!string.IsNullOrEmpty(r.ConnectionId) && connectionMap != null)
        {
            connectionMap.TryGetValue(r.ConnectionId, out connInfo);
        }

        return new ConnectionReferenceInfoDto
        {
            LogicalName = r.LogicalName,
            DisplayName = r.DisplayName,
            ConnectorId = r.ConnectorId,
            ConnectionId = r.ConnectionId,
            IsManaged = r.IsManaged,
            ModifiedOn = r.ModifiedOn?.ToString("o"),
            ConnectionStatus = connInfo?.Status.ToString() ?? "N/A",
            ConnectorDisplayName = connInfo?.ConnectorDisplayName
        };
    }

    private static ConnectionReferenceDetailDto MapConnectionReferenceToDetailDto(
        ConnectionReferenceInfo r,
        List<FlowInfo> flows,
        ConnectionInfo? connectionInfo)
    {
        return new ConnectionReferenceDetailDto
        {
            LogicalName = r.LogicalName,
            DisplayName = r.DisplayName,
            ConnectorId = r.ConnectorId,
            ConnectionId = r.ConnectionId,
            IsManaged = r.IsManaged,
            ModifiedOn = r.ModifiedOn?.ToString("o"),
            ConnectionStatus = connectionInfo?.Status.ToString() ?? "N/A",
            ConnectorDisplayName = connectionInfo?.ConnectorDisplayName,
            Description = r.Description,
            IsBound = r.IsBound,
            CreatedOn = r.CreatedOn?.ToString("o"),
            Flows = flows.Select(f => new FlowReferenceDto
            {
                FlowId = f.Id.ToString(),
                UniqueName = f.UniqueName,
                DisplayName = f.DisplayName,
                State = f.State.ToString()
            }).ToList(),
            ConnectionOwner = connectionInfo?.CreatedBy,
            ConnectionIsShared = connectionInfo?.IsShared
        };
    }

    /// <summary>
    /// Lists Power Platform connections from the Power Apps Admin API,
    /// optionally filtered by connector ID. Used by the VS Code connection picker.
    /// </summary>
    [JsonRpcMethod("connections/list")]
    public async Task<ConnectionsListResponse> ConnectionsListAsync(
        string? connectorId = null,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, profile, env, ct) =>
        {
            List<ConnectionInfo> connections;
            try
            {
                var connectionService = await ResolveTargetConnectionServiceAsync(sp, profile, env.Url, ct);
                using var disposeConnectionService = connectionService as IDisposable;
                connections = await connectionService.ListAsync(connectorId, ct);
            }
            catch (PpdsException ex)
            {
                throw MapPpdsToRpcException(ex);
            }

            return new ConnectionsListResponse
            {
                Connections = connections.Select(c => new ConnectionDto
                {
                    ConnectionId = c.ConnectionId,
                    DisplayName = c.DisplayName,
                    ConnectorId = c.ConnectorId,
                    ConnectorDisplayName = c.ConnectorDisplayName,
                    Status = c.Status.ToString(),
                    IsShared = c.IsShared,
                    CreatedBy = c.CreatedBy,
                    ModifiedOn = c.ModifiedOn?.ToString("o")
                }).ToList()
            };
        }, cancellationToken);
    }

    /// <summary>
    /// Binds a Power Platform connection to a connection reference.
    /// Pass an empty/null connectionId to clear the binding.
    /// </summary>
    [JsonRpcMethod("connectionReferences/bind")]
    public async Task<ConnectionReferencesGetResponse> ConnectionReferencesBindAsync(
        string logicalName,
        string? connectionId = null,
        string? environmentUrl = null,
        string? profileName = null,
        string? confirmEnvironment = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(logicalName))
        {
            throw new RpcException(
                ErrorCodes.Validation.RequiredField,
                "The 'logicalName' parameter is required");
        }

        return await WithWriteTargetAsync(new(confirmEnvironment), profileName, environmentUrl, async (sp, profile, env, ct) =>
        {
            var connRefService = sp.GetRequiredService<IConnectionReferenceService>();
            ConnectionInfo? connectionInfo;
            try
            {
                connectionInfo = await RequireConnectionInTargetAsync(sp, profile, env.Url, connectionId, ct);
            }
            catch (PpdsException ex)
            {
                throw MapPpdsToRpcException(ex);
            }

            var updated = await connRefService.BindAsync(logicalName, connectionId, ct);
            var flows = await connRefService.GetFlowsUsingAsync(logicalName, ct);

            return new ConnectionReferencesGetResponse
            {
                Reference = MapConnectionReferenceToDetailDto(updated, flows, connectionInfo)
            };
        }, cancellationToken);
    }

    private ConnectionTargetResolver? _connectionTargetResolver;

    /// <summary>
    /// Resolves the connection service for the environment a call names, on every call (#1827). Tests replace it.
    /// </summary>
    internal ConnectionTargetResolver ConnectionTargetResolver
    {
        get => _connectionTargetResolver ??= new ConnectionTargetResolver(
            DiscoverEnvironmentIdsAsync,
            (profile, environmentId, logger, ct) => ConnectionTargetResolver.CreateConnectionServiceAsync(
                profile, environmentId, _authServices.GetRequiredService<ISecureCredentialStore>(), logger, ct));
        set => _connectionTargetResolver = value;
    }

    /// <summary>
    /// The connection service of the environment the call targets. The environment ID is resolved for the call's URL
    /// every time, so a later environment selection is seen at once; when it cannot be resolved the resolver throws a
    /// <see cref="PpdsException"/> and the call is never answered from another environment.
    /// </summary>
    private Task<IConnectionService> ResolveTargetConnectionServiceAsync(
        IServiceProvider sp, AuthProfile profile, string environmentUrl, CancellationToken ct)
        => ConnectionTargetResolver.ResolveAsync(
            profile,
            environmentUrl,
            sp.GetService<ILogger<ConnectionService>>() ?? NullLogger<ConnectionService>.Instance,
            ct);

    /// <summary>
    /// The environments the profile can discover: the daemon's fresh env/list result when there is one, else a new
    /// discovery. Only used to find the Power Platform ID of a requested URL.
    /// </summary>
    private async Task<IReadOnlyList<DiscoveredEnvironmentId>> DiscoverEnvironmentIdsAsync(AuthProfile profile, CancellationToken ct)
    {
        var profileKey = profile.Name ?? profile.DisplayIdentifier;
        if (ReadDiscoveredEnvironments(profileKey, profile) is { Count: > 0 } environmentsFromCache)
        {
            return environmentsFromCache.Select(e => new DiscoveredEnvironmentId(e.ApiUrl, e.EnvironmentId)).ToList();
        }

        using var gds = GlobalDiscoveryService.FromProfile(profile, DaemonDeviceCodeHandler.CreateCallback(_rpc, profileKey));
        var environments = await gds.DiscoverEnvironmentsAsync(ct);
        return environments.Select(e => new DiscoveredEnvironmentId(e.ApiUrl, e.EnvironmentId)).ToList();
    }

    /// <summary>
    /// Before a bind, looks the connection up in the target environment and refuses, before anything is written, a
    /// connection that environment does not have, so a connection from another environment is never written into
    /// this one (#1827). Clearing the binding is not checked. Every other bind must pass the check: when the target's
    /// environment ID cannot be resolved, or the Connections API fails (including a service principal it denies), the
    /// bind is refused with that error's code, because the connection cannot be shown to belong to the target.
    /// </summary>
    /// <returns>The connection found in the target environment, or null when the binding is being cleared.</returns>
    private async Task<ConnectionInfo?> RequireConnectionInTargetAsync(
        IServiceProvider sp, AuthProfile profile, string environmentUrl, string? connectionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return null;
        }

        var connectionService = await ResolveTargetConnectionServiceAsync(sp, profile, environmentUrl, ct);
        using var disposeConnectionService = connectionService as IDisposable;

        // GetAsync returns null only for the API's "not found"; every other failure throws and refuses the bind.
        // A denied caller (401/403) is reported with the code connections/list gives for the same answer.
        ConnectionInfo? found;
        try
        {
            found = await connectionService.GetAsync(connectionId, ct);
        }
        catch (ConnectionService.ConnectionsApiDeniedException ex)
        {
            throw ex.AsAuthException();
        }

        return found
            ?? throw new PpdsException(
                ErrorCodes.Operation.NotFound,
                "The chosen connection was not found in the target environment, so it was not bound. Choose a connection from this environment.");
    }

    #endregion
}

public class ConnectionReferencesListResponse
{
    [JsonPropertyName("references")]
    public List<ConnectionReferenceInfoDto> References { get; set; } = [];

    [JsonPropertyName("totalCount")]
    public int TotalCount { get; set; }

    [JsonPropertyName("filtersApplied")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? FiltersApplied { get; set; }

    /// <summary>Why no connection's status could be read. Absent when the connections were read.</summary>
    [JsonPropertyName("connectionStatusError")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConnectionStatusError { get; set; }
}

public class ConnectionReferencesGetResponse
{
    [JsonPropertyName("reference")]
    public ConnectionReferenceDetailDto Reference { get; set; } = null!;

    /// <summary>Why the connection's status could not be read. Absent when it was read or the reference has no connection.</summary>
    [JsonPropertyName("connectionStatusError")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConnectionStatusError { get; set; }
}

public class ConnectionReferencesAnalyzeResponse
{
    [JsonPropertyName("orphanedReferences")]
    public List<OrphanedReferenceDto> OrphanedReferences { get; set; } = [];

    [JsonPropertyName("orphanedFlows")]
    public List<OrphanedFlowDto> OrphanedFlows { get; set; } = [];

    [JsonPropertyName("totalReferences")]
    public int TotalReferences { get; set; }

    [JsonPropertyName("totalFlows")]
    public int TotalFlows { get; set; }
}

public class ConnectionReferenceInfoDto
{
    [JsonPropertyName("logicalName")]
    public string LogicalName { get; set; } = "";

    [JsonPropertyName("displayName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayName { get; set; }

    [JsonPropertyName("connectorId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConnectorId { get; set; }

    [JsonPropertyName("connectionId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConnectionId { get; set; }

    [JsonPropertyName("isManaged")]
    public bool IsManaged { get; set; }

    [JsonPropertyName("modifiedOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ModifiedOn { get; set; }

    [JsonPropertyName("connectionStatus")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConnectionStatus { get; set; }

    [JsonPropertyName("connectorDisplayName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConnectorDisplayName { get; set; }
}

public class ConnectionReferenceDetailDto : ConnectionReferenceInfoDto
{
    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    [JsonPropertyName("isBound")]
    public bool IsBound { get; set; }

    [JsonPropertyName("createdOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CreatedOn { get; set; }

    [JsonPropertyName("flows")]
    public List<FlowReferenceDto> Flows { get; set; } = [];

    [JsonPropertyName("connectionOwner")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConnectionOwner { get; set; }

    [JsonPropertyName("connectionIsShared")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ConnectionIsShared { get; set; }
}

public class FlowReferenceDto
{
    [JsonPropertyName("flowId")]
    public string FlowId { get; set; } = "";

    [JsonPropertyName("uniqueName")]
    public string UniqueName { get; set; } = "";

    [JsonPropertyName("displayName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayName { get; set; }

    [JsonPropertyName("state")]
    public string State { get; set; } = "";
}

public class OrphanedReferenceDto
{
    [JsonPropertyName("logicalName")]
    public string LogicalName { get; set; } = "";

    [JsonPropertyName("displayName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayName { get; set; }

    [JsonPropertyName("connectorId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConnectorId { get; set; }
}

public class OrphanedFlowDto
{
    [JsonPropertyName("uniqueName")]
    public string UniqueName { get; set; } = "";

    [JsonPropertyName("displayName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayName { get; set; }

    [JsonPropertyName("missingReference")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MissingReference { get; set; }
}

public class ConnectionsListResponse
{
    [JsonPropertyName("connections")]
    public List<ConnectionDto> Connections { get; set; } = [];
}

public class ConnectionDto
{
    [JsonPropertyName("connectionId")]
    public string ConnectionId { get; set; } = "";

    [JsonPropertyName("displayName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayName { get; set; }

    [JsonPropertyName("connectorId")]
    public string ConnectorId { get; set; } = "";

    [JsonPropertyName("connectorDisplayName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConnectorDisplayName { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = "";

    [JsonPropertyName("isShared")]
    public bool IsShared { get; set; }

    [JsonPropertyName("createdBy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CreatedBy { get; set; }

    [JsonPropertyName("modifiedOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ModifiedOn { get; set; }
}

// ── Environment Variables DTOs ─────────────────────────────────────────────────
