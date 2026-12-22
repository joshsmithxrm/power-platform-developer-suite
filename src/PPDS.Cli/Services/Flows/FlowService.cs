using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Cli.Services.Solutions;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Models;
using PPDS.Dataverse.Pooling;
using PPDS.Cli.Services.Flows.Utilities;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Services.Flows;

/// <summary>
/// Service for cloud flow (Power Automate) operations.
/// </summary>
public class FlowService : IFlowService
{
    private readonly IDataverseConnectionPool _pool;
    private readonly ILogger<FlowService> _logger;

    // Category values for cloud flows
    private const int ModernFlowCategory = 5;
    private const int DesktopFlowCategory = 6;

    /// <summary>
    /// Initializes a new instance of the <see cref="FlowService"/> class.
    /// </summary>
    /// <param name="pool">The connection pool.</param>
    /// <param name="logger">The logger.</param>
    public FlowService(
        IDataverseConnectionPool pool,
        ILogger<FlowService> logger)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<ListResult<FlowInfo>> ListAsync(
        string? solutionName = null,
        FlowState? state = null,
        bool includeClassic = false,
        CancellationToken cancellationToken = default)
    {
        var query = new QueryExpression(Workflow.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                Workflow.Fields.WorkflowId,
                Workflow.Fields.UniqueName,
                Workflow.Fields.Name,
                Workflow.Fields.Description,
                Workflow.Fields.StateCode,
                Workflow.Fields.Category,
                Workflow.Fields.Type,
                Workflow.Fields.IsManaged,
                Workflow.Fields.ClientData,
                Workflow.Fields.CreatedOn,
                Workflow.Fields.ModifiedOn,
                Workflow.Fields.OwnerId),
            Orders = { new OrderExpression(Workflow.Fields.WorkflowId, OrderType.Ascending) },
            PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 }
        };

        var filtersApplied = new List<string>();

        if (!includeClassic)
        {
            // Filter to only cloud flows (ModernFlow=5 or DesktopFlow=6) — excludes classic workflows
            var categoryFilter = new FilterExpression(LogicalOperator.Or);
            categoryFilter.AddCondition(Workflow.Fields.Category, ConditionOperator.Equal, ModernFlowCategory);
            categoryFilter.AddCondition(Workflow.Fields.Category, ConditionOperator.Equal, DesktopFlowCategory);
            query.Criteria.AddFilter(categoryFilter);
            filtersApplied.Add("cloud flows only");
        }

        // Filter by state if specified
        if (state.HasValue)
        {
            query.Criteria.AddCondition(Workflow.Fields.StateCode, ConditionOperator.Equal, (int)state.Value);
        }

        // Filter by solution if specified
        if (!string.IsNullOrEmpty(solutionName))
        {
            Guid solutionId;
            await using (var client = await _pool.GetClientAsync(cancellationToken: cancellationToken))
                solutionId = await SolutionReference.RequireIdAsync(client, solutionName, cancellationToken);
            var solutionLink = query.AddLink(
                SolutionComponent.EntityLogicalName,
                Workflow.Fields.WorkflowId,
                SolutionComponent.Fields.ObjectId);
            solutionLink.EntityAlias = "sc";
            solutionLink.LinkCriteria.AddCondition(SolutionComponent.Fields.ComponentType, ConditionOperator.Equal, 29);
            solutionLink.LinkCriteria.AddCondition(
                SolutionComponent.Fields.SolutionId, ConditionOperator.Equal, solutionId);
        }

        _logger.LogDebug("Querying cloud flows");
        var byId = new Dictionary<Guid, FlowInfo>();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EntityCollection results;
            await using (var client = await _pool.GetClientAsync(cancellationToken: cancellationToken))
                results = await client.RetrieveMultipleAsync(query, cancellationToken);
            foreach (var entity in results.Entities)
                byId[entity.Id] = MapToFlowInfo(entity);
            if (!results.MoreRecords) break;
            query.PageInfo.PageNumber++;
            query.PageInfo.PagingCookie = results.PagingCookie;
        }
        var flows = byId.Values.OrderBy(f => f.DisplayName ?? f.UniqueName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.Id).ToList();
        _logger.LogDebug("Found {Count} cloud flows", flows.Count);

        return new ListResult<FlowInfo>
        {
            Items = flows,
            TotalCount = flows.Count,
            FiltersApplied = filtersApplied
        };
    }

    /// <inheritdoc />
    public async Task<FlowInfo?> GetAsync(
        string uniqueName,
        CancellationToken cancellationToken = default)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        var query = new QueryExpression(Workflow.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(true),
            TopCount = 2
        };

        // Filter by unique name
        query.Criteria.AddCondition(Workflow.Fields.UniqueName, ConditionOperator.Equal, uniqueName);

        // Filter to only cloud flows
        var categoryFilter = new FilterExpression(LogicalOperator.Or);
        categoryFilter.AddCondition(Workflow.Fields.Category, ConditionOperator.Equal, ModernFlowCategory);
        categoryFilter.AddCondition(Workflow.Fields.Category, ConditionOperator.Equal, DesktopFlowCategory);
        query.Criteria.AddFilter(categoryFilter);

        var results = await client.RetrieveMultipleAsync(query, cancellationToken);

        if (results.Entities.Count == 0)
        {
            return null;
        }

        if (results.Entities.Count > 1)
            throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                $"Flow name '{uniqueName}' is ambiguous. Select an ID: {string.Join(", ", results.Entities.Select(e => e.Id))}.");

        return MapToFlowInfo(results.Entities[0]);
    }

    /// <inheritdoc />
    public async Task<FlowInfo?> GetByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        try
        {
            var entity = await client.RetrieveAsync(
                Workflow.EntityLogicalName,
                id,
                new ColumnSet(true),
                cancellationToken);

            // Verify it's a cloud flow
            var category = entity.GetAttributeValue<OptionSetValue>(Workflow.Fields.Category)?.Value;
            if (category != ModernFlowCategory && category != DesktopFlowCategory)
            {
                return null;
            }

            return MapToFlowInfo(entity);
        }
        catch (Exception ex) when (ex.Message.Contains("does not exist"))
        {
            return null;
        }
    }

    private static FlowInfo MapToFlowInfo(Entity entity)
    {
        var stateValue = entity.GetAttributeValue<OptionSetValue>(Workflow.Fields.StateCode)?.Value ?? -1;
        var categoryValue = entity.GetAttributeValue<OptionSetValue>(Workflow.Fields.Category)?.Value ?? -1;
        var clientData = entity.GetAttributeValue<string>(Workflow.Fields.ClientData);
        var ownerRef = entity.GetAttributeValue<EntityReference>(Workflow.Fields.OwnerId);
        var dependencies = FlowClientDataParser.ParseForActivation(clientData);

        return new FlowInfo
        {
            Id = entity.Id,
            UniqueName = entity.GetAttributeValue<string>(Workflow.Fields.UniqueName) ?? string.Empty,
            DisplayName = entity.GetAttributeValue<string>(Workflow.Fields.Name),
            Description = entity.GetAttributeValue<string>(Workflow.Fields.Description),
            State = (FlowState)stateValue,
            Category = (FlowCategory)categoryValue,
            DefinitionType = entity.GetAttributeValue<OptionSetValue>(Workflow.Fields.Type)?.Value,
            ConnectionReferencesVerified = dependencies.Verified,
            ConnectionReferenceParseError = dependencies.Error,
            IsManaged = entity.GetAttributeValue<bool>(Workflow.Fields.IsManaged),
            ConnectionReferenceLogicalNames = dependencies.Verified ? dependencies.Names
                : FlowClientDataParser.ExtractConnectionReferenceLogicalNames(clientData),
            CreatedOn = entity.GetAttributeValue<DateTime?>(Workflow.Fields.CreatedOn),
            ModifiedOn = entity.GetAttributeValue<DateTime?>(Workflow.Fields.ModifiedOn),
            OwnerId = ownerRef?.Id,
            OwnerName = ownerRef?.Name
        };
    }
}
