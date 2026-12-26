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
using PPDS.Cli.Services.Flows;
using PPDS.Cli.Services.Flows.Utilities;
using PPDS.Cli.Services.Solutions;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Models;
using PPDS.Dataverse.Pooling;

namespace PPDS.Cli.Services.ConnectionReferences;

/// <summary>
/// Service for connection reference operations in Dataverse.
/// </summary>
public class ConnectionReferenceService : IConnectionReferenceService
{
    private readonly IShakedownGuard _guard;
    private readonly IDataverseConnectionPool _pool;
    private readonly IFlowService _flowService;
    private readonly ILogger<ConnectionReferenceService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ConnectionReferenceService"/> class.
    /// </summary>
    /// <param name="guard">Refuses writes during a shakedown.</param>
    /// <param name="pool">The connection pool.</param>
    /// <param name="flowService">The flow service for relationship analysis.</param>
    /// <param name="logger">The logger.</param>
    public ConnectionReferenceService(
        IShakedownGuard guard,
        IDataverseConnectionPool pool,
        IFlowService flowService,
        ILogger<ConnectionReferenceService> logger)
    {
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _flowService = flowService ?? throw new ArgumentNullException(nameof(flowService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<ListResult<ConnectionReferenceInfo>> ListAsync(
        string? solutionName = null,
        bool unboundOnly = false,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        var query = new QueryExpression(ConnectionReference.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                ConnectionReference.Fields.ConnectionReferenceId,
                ConnectionReference.Fields.ConnectionReferenceLogicalName,
                ConnectionReference.Fields.ConnectionReferenceDisplayName,
                ConnectionReference.Fields.Description,
                ConnectionReference.Fields.ConnectionId,
                ConnectionReference.Fields.ConnectorId,
                ConnectionReference.Fields.IsManaged,
                ConnectionReference.Fields.StateCode,
                ConnectionReference.Fields.CreatedOn,
                ConnectionReference.Fields.ModifiedOn),
            Orders = { new OrderExpression(ConnectionReference.Fields.ConnectionReferenceLogicalName, OrderType.Ascending) }
        };

        var filtersApplied = new List<string>();

        if (!includeInactive)
        {
            // Only active connection references
            query.Criteria.AddCondition(ConnectionReference.Fields.StateCode, ConditionOperator.Equal, 0);
            filtersApplied.Add("active only");
        }

        // Filter to unbound only if specified
        if (unboundOnly)
        {
            query.Criteria.AddCondition(ConnectionReference.Fields.ConnectionId, ConditionOperator.Null);
            filtersApplied.Add("unbound only");
        }

        // Filter by solution if specified
        if (!string.IsNullOrEmpty(solutionName))
        {
            var solutionId = await SolutionReference.RequireIdAsync(client, solutionName, cancellationToken);
            var solutionLink = query.AddLink(
                SolutionComponent.EntityLogicalName,
                ConnectionReference.Fields.ConnectionReferenceId,
                SolutionComponent.Fields.ObjectId);
            solutionLink.EntityAlias = "sc";
            solutionLink.LinkCriteria.AddCondition(
                SolutionComponent.Fields.SolutionId, ConditionOperator.Equal, solutionId);
        }

        _logger.LogDebug("Querying connection references");
        var results = await client.RetrieveMultipleAsync(query, cancellationToken);

        var connectionRefs = results.Entities.Select(MapToInfo).ToList();
        _logger.LogDebug("Found {Count} connection references", connectionRefs.Count);

        return new ListResult<ConnectionReferenceInfo>
        {
            Items = connectionRefs,
            TotalCount = connectionRefs.Count,
            FiltersApplied = filtersApplied
        };
    }

    /// <inheritdoc />
    public async Task<ConnectionReferenceInfo?> GetAsync(
        string logicalName,
        CancellationToken cancellationToken = default)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        // Logical name is unique; do not filter by state — the panel's "All"
        // toggle surfaces inactive refs and Bind must still resolve their Id.
        var query = new QueryExpression(ConnectionReference.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(true),
            TopCount = 1
        };
        query.Criteria.AddCondition(
            ConnectionReference.Fields.ConnectionReferenceLogicalName,
            ConditionOperator.Equal,
            logicalName);

        var results = await client.RetrieveMultipleAsync(query, cancellationToken);

        if (results.Entities.Count == 0)
        {
            return null;
        }

        return MapToInfo(results.Entities[0]);
    }

    /// <inheritdoc />
    public async Task<ConnectionReferenceInfo?> GetByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        try
        {
            var entity = await client.RetrieveAsync(
                ConnectionReference.EntityLogicalName,
                id,
                new ColumnSet(true),
                cancellationToken);

            return MapToInfo(entity);
        }
        catch (Exception ex) when (MissingRecord.IsReportedBy(ex))
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<List<FlowInfo>> GetFlowsUsingAsync(
        string logicalName,
        CancellationToken cancellationToken = default)
    {
        // Get all flows and filter by those referencing this connection reference
        var allFlowsResult = await _flowService.ListAsync(cancellationToken: cancellationToken);

        // Case-insensitive comparison for connection reference names
        return allFlowsResult.Items
            .Where(f => f.ConnectionReferenceLogicalNames
                .Any(cr => string.Equals(cr, logicalName, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<FlowConnectionAnalysis> AnalyzeAsync(
        string? solutionName = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Analyzing flow-connection reference relationships");

        // Get all connection references and flows in the solution
        var connectionRefsResult = await ListAsync(solutionName, cancellationToken: cancellationToken);
        var flowsResult = await _flowService.ListAsync(solutionName, cancellationToken: cancellationToken);

        var connectionRefs = connectionRefsResult.Items;
        var flows = flowsResult.Items;

        // Build case-insensitive lookup for connection references
        var crLookup = connectionRefs.ToDictionary(
            cr => cr.LogicalName,
            cr => cr,
            StringComparer.OrdinalIgnoreCase);

        // Track which CRs are used by at least one flow
        var usedCrLogicalNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var relationships = new List<FlowConnectionRelationship>();

        // Process each flow's connection reference dependencies
        foreach (var flow in flows)
        {
            foreach (var crName in flow.ConnectionReferenceLogicalNames)
            {
                if (crLookup.TryGetValue(crName, out var cr))
                {
                    // Valid relationship: flow uses existing CR
                    relationships.Add(new FlowConnectionRelationship
                    {
                        Type = RelationshipType.FlowToConnectionReference,
                        FlowUniqueName = flow.UniqueName,
                        FlowDisplayName = flow.DisplayName,
                        ConnectionReferenceLogicalName = cr.LogicalName,
                        ConnectionReferenceDisplayName = cr.DisplayName,
                        ConnectorId = cr.ConnectorId,
                        IsBound = cr.IsBound
                    });
                    usedCrLogicalNames.Add(cr.LogicalName);
                }
                else
                {
                    // Orphaned flow: references CR that doesn't exist
                    relationships.Add(new FlowConnectionRelationship
                    {
                        Type = RelationshipType.OrphanedFlow,
                        FlowUniqueName = flow.UniqueName,
                        FlowDisplayName = flow.DisplayName,
                        ConnectionReferenceLogicalName = crName, // The missing CR name
                        ConnectionReferenceDisplayName = null,
                        ConnectorId = null,
                        IsBound = null
                    });
                }
            }
        }

        // Find orphaned connection references (exist but not used by any flow)
        foreach (var cr in connectionRefs)
        {
            if (!usedCrLogicalNames.Contains(cr.LogicalName))
            {
                relationships.Add(new FlowConnectionRelationship
                {
                    Type = RelationshipType.OrphanedConnectionReference,
                    FlowUniqueName = null,
                    FlowDisplayName = null,
                    ConnectionReferenceLogicalName = cr.LogicalName,
                    ConnectionReferenceDisplayName = cr.DisplayName,
                    ConnectorId = cr.ConnectorId,
                    IsBound = cr.IsBound
                });
            }
        }

        var analysis = new FlowConnectionAnalysis
        {
            Relationships = relationships,
            ConnectionReferenceCount = connectionRefs.Count,
            FlowCount = flows.Count
        };

        _logger.LogDebug(
            "Analysis complete: {Valid} valid, {OrphanedFlows} orphaned flows, {OrphanedCRs} orphaned CRs",
            analysis.ValidCount,
            analysis.OrphanedFlowCount,
            analysis.OrphanedConnectionReferenceCount);

        return analysis;
    }

    /// <inheritdoc />
    public async Task<ConnectionReferenceInfo> BindAsync(
        string logicalName,
        string? connectionId,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("connectionreferences.bind");

        if (string.IsNullOrWhiteSpace(logicalName))
        {
            throw new PpdsException(ErrorCodes.Validation.RequiredField, "Connection reference logical name is required.");
        }

        // Look up the connection reference by logical name to get its Guid.
        var existing = await GetAsync(logicalName, cancellationToken)
            ?? throw new PpdsException(
                ErrorCodes.Operation.NotFound,
                $"Connection reference '{logicalName}' not found.");

        var normalized = string.IsNullOrWhiteSpace(connectionId) ? null : connectionId.Trim();

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        // Update only the connectionid attribute; let Dataverse keep everything else.
        var update = new Entity(ConnectionReference.EntityLogicalName, existing.Id)
        {
            [ConnectionReference.Fields.ConnectionId] = normalized
        };

        try
        {
            await client.UpdateAsync(update, cancellationToken);
        }
        // Only Dataverse's own answer goes into the message; an unexpected error's text can hold anything (#2418).
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not PpdsException && DataverseRefusal.Find(ex) is { } fault)
        {
            _logger.LogError(ex, "Failed to bind connection '{ConnectionId}' to connection reference '{LogicalName}'", normalized, logicalName);
            throw new PpdsException(
                ErrorCodes.External.ServiceUnavailable,
                $"Failed to bind connection to '{logicalName}': {fault.Message}",
                ex);
        }

        _logger.LogInformation(
            "Bound connection '{ConnectionId}' to connection reference '{LogicalName}'",
            normalized ?? "(cleared)",
            logicalName);

        // Re-read by Id so callers get the freshly persisted state without a second logical-name query.
        return await GetByIdAsync(existing.Id, cancellationToken)
            ?? throw new PpdsException(
                ErrorCodes.Operation.NotFound,
                $"Connection reference '{logicalName}' disappeared after update.");
    }

    private static ConnectionReferenceInfo MapToInfo(Entity entity)
    {
        return new ConnectionReferenceInfo
        {
            Id = entity.Id,
            LogicalName = entity.GetAttributeValue<string>(ConnectionReference.Fields.ConnectionReferenceLogicalName) ?? string.Empty,
            DisplayName = entity.GetAttributeValue<string>(ConnectionReference.Fields.ConnectionReferenceDisplayName),
            Description = entity.GetAttributeValue<string>(ConnectionReference.Fields.Description),
            ConnectionId = entity.GetAttributeValue<string>(ConnectionReference.Fields.ConnectionId),
            ConnectorId = entity.GetAttributeValue<string>(ConnectionReference.Fields.ConnectorId),
            IsManaged = entity.GetAttributeValue<bool>(ConnectionReference.Fields.IsManaged),
            IsActive = entity.GetAttributeValue<OptionSetValue>(ConnectionReference.Fields.StateCode) is { } state
                ? state.Value == 0 : null,
            CreatedOn = entity.GetAttributeValue<DateTime?>(ConnectionReference.Fields.CreatedOn),
            ModifiedOn = entity.GetAttributeValue<DateTime?>(ConnectionReference.Fields.ModifiedOn)
        };
    }
}
