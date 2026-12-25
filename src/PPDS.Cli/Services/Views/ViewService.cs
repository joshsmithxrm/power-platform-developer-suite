using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Progress;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Services.Environment;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Models;
using PPDS.Dataverse.Pooling;
using PPDS.Internal;

namespace PPDS.Cli.Services.Views;

/// <summary>
/// Application service for managing Dataverse savedqueries views.
/// </summary>
public class ViewService : IViewService
{
    private readonly IDataverseConnectionPool _pool;
    private readonly ICachedMetadataProvider _cachedMetadata;
    private readonly IShakedownGuard _guard;
    private readonly ILogger<ViewService> _logger;
    private readonly IEnvironmentConfirmationService _confirmation;

    /// <summary>Creates a view service with session-owned target acknowledgement for writes.</summary>
    public ViewService(
        IDataverseConnectionPool pool,
        ICachedMetadataProvider cachedMetadata,
        IShakedownGuard guard,
        ILogger<ViewService> logger,
        IEnvironmentConfirmationService confirmation)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _cachedMetadata = cachedMetadata ?? throw new ArgumentNullException(nameof(cachedMetadata));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _confirmation = confirmation ?? throw new ArgumentNullException(nameof(confirmation));
    }

    // ─── Read path ─────────────────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<ListResult<ViewInfo>> ListAsync(
        string entityLogicalName,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default)
    {
        var otc = await ResolveObjectTypeCodeAsync(entityLogicalName, cancellationToken);

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        var query = new QueryExpression("savedquery")
        {
            ColumnSet = new ColumnSet("savedqueryid", "name", "querytype", "returnedtypecode", "ismanaged", "modifiedon"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("returnedtypecode", ConditionOperator.Equal, otc)
                }
            },
            Orders = { new OrderExpression("name", OrderType.Ascending) }
        };

        EntityCollection result;
        try
        {
            result = await client.RetrieveMultipleAsync(query, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new PpdsException(ErrorCodes.View.ListFailed,
                $"Failed to list views for entity '{entityLogicalName}'.", ex);
        }

        var items = result.Entities.Select(MapToViewInfo).ToList();
        return new ListResult<ViewInfo>
        {
            Items = items,
            TotalCount = items.Count
        };
    }

    /// <inheritdoc />
    public async Task<ViewDetail> GetAsync(
        string entityLogicalName,
        string viewName,
        bool unpublished = false,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default)
    {
        var otc = await ResolveObjectTypeCodeAsync(entityLogicalName, cancellationToken);

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        var query = new QueryExpression("savedquery")
        {
            ColumnSet = new ColumnSet("savedqueryid", "name", "querytype", "returnedtypecode", "layoutxml", "fetchxml", "ismanaged", "modifiedon"),
            Criteria = new FilterExpression()
        };
        query.Criteria.AddCondition("returnedtypecode", ConditionOperator.Equal, otc);
        if (Guid.TryParse(viewName.Trim('{', '}'), out var viewGuid))
            query.Criteria.AddCondition("savedqueryid", ConditionOperator.Equal, viewGuid);
        else
            query.Criteria.AddCondition("name", ConditionOperator.Equal, viewName);

        // Read-for-display defaults to the published version; --unpublished opts into the draft so
        // callers can inspect pending (not-yet-published) edits. (Mutations always read unpublished.)
        EntityCollection result;
        try
        {
            if (unpublished)
            {
                var unpubResponse = (RetrieveUnpublishedMultipleResponse)await client.ExecuteAsync(
                    new RetrieveUnpublishedMultipleRequest { Query = query }, cancellationToken);
                result = unpubResponse.EntityCollection;
            }
            else
            {
                result = await client.RetrieveMultipleAsync(query, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new PpdsException(ErrorCodes.View.GetFailed,
                $"Failed to retrieve view '{viewName}' for entity '{entityLogicalName}'.", ex);
        }

        if (result.Entities.Count == 0)
            throw new PpdsException(ErrorCodes.View.NotFound,
                $"View '{viewName}' not found for entity '{entityLogicalName}'.");
        if (result.Entities.Count > 1)
            throw new PpdsException(ErrorCodes.View.Ambiguous,
                $"Multiple views named '{viewName}' found for entity '{entityLogicalName}'. Use a unique view name.");

        var entity = result.Entities[0];
        var id = entity.GetAttributeValue<Guid>("savedqueryid");
        var resolvedName = entity.GetAttributeValue<string>("name") ?? viewName;
        var queryType = entity.GetAttributeValue<int>("querytype");
        var queryTypeLabel = GetQueryTypeLabel(queryType);
        var layoutXml = entity.GetAttributeValue<string>("layoutxml") ?? "<grid><row /></grid>";
        var fetchXml = entity.GetAttributeValue<string>("fetchxml") ?? "<fetch><entity /></fetch>";

        IReadOnlyList<ViewColumn> columns;
        IReadOnlyList<ViewSortOrder> sorts;
        ViewFilter? filter;
        IReadOnlyList<ViewFilterEntry> filters;
        try
        {
            columns = ParseLayoutXml(layoutXml, fetchXml);
            (sorts, filter) = ParseFetchXml(fetchXml);
            filters = ListFilters(XDocument.Parse(fetchXml));
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PpdsException)
        {
            throw new PpdsException(ErrorCodes.Validation.SchemaInvalid,
                $"View '{resolvedName}' contains malformed XML in layoutxml or fetchxml.", ex);
        }

        return new ViewDetail(
            id,
            resolvedName,
            queryType,
            queryTypeLabel,
            entityLogicalName,
            columns,
            sorts,
            filter,
            fetchXml,
            layoutXml,
            filters);
    }

    // ─── Column mutations ───────────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task AddColumnAsync(
        string entityLogicalName, string viewName,
        IReadOnlyList<ColumnSpec> columns,
        string? viaRelationship = null,
        string? relatedEntity = null,
        bool publish = false, string? solution = null,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("views.add-column");
        await _confirmation.EnsureConfirmedAsync("views.add-column", cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (relatedEntity != null && viaRelationship == null)
            throw new PpdsException(ErrorCodes.Validation.InvalidArguments,
                "--related-entity needs --via-relationship with the lookup column that points to that table.");

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var (savedQueryId, entity, rowVersion) = await FetchViewRecordAsync(
            client, entityLogicalName, viewName,
            new ColumnSet("savedqueryid", "layoutxml", "fetchxml", "ismanaged", "returnedtypecode"), cancellationToken);

        var layoutXml = entity.GetAttributeValue<string>("layoutxml");
        GuardHasLayout(layoutXml, viewName);
        layoutXml ??= "<grid><row /></grid>";
        var fetchXml = entity.GetAttributeValue<string>("fetchxml") ?? "<fetch><entity /></fetch>";

        bool isRelated = viaRelationship != null;
        string? relName = null, relEntity = null, relPkName = null, relAlias = null;

        if (isRelated)
        {
            var rels = await _cachedMetadata.GetRelationshipsAsync(entityLogicalName, cancellationToken);
            var candidates = rels.ManyToOne
                .Where(r => string.Equals(r.ReferencingAttribute, viaRelationship, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (candidates.Count == 0)
                throw new PpdsException(ErrorCodes.View.RelationshipNotFound,
                    $"Relationship attribute '{viaRelationship}' not found in metadata for entity '{entityLogicalName}'.");

            // A customer or regarding lookup has one relationship for each table it can point to.
            var tables = candidates.Select(r => r.ReferencedEntity)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
            if (relatedEntity == null && tables.Count > 1)
                throw new PpdsException(ErrorCodes.Validation.RequiredField,
                    $"Lookup '{viaRelationship}' can point to several tables: {string.Join(", ", tables)}. " +
                    "Name the one that has the columns with --related-entity.");
            var rel = candidates.FirstOrDefault(r => relatedEntity == null
                    || string.Equals(r.ReferencedEntity, relatedEntity, StringComparison.OrdinalIgnoreCase))
                ?? throw new PpdsException(ErrorCodes.View.RelationshipNotFound,
                    $"Lookup '{viaRelationship}' does not point to table '{relatedEntity}'. It points to: {string.Join(", ", tables)}.");

            relName = viaRelationship;
            relEntity = rel.ReferencedEntity;
            relPkName = rel.ReferencedAttribute;
            relAlias = viaRelationship;
        }

        var layoutDoc = XDocument.Parse(layoutXml);
        AddCellsWithWarnings(layoutDoc, columns, relAlias, progressReporter);

        var fetchDoc = XDocument.Parse(fetchXml);
        if (isRelated && relName != null)
        {
            fetchDoc = AddRelatedLinkEntity(fetchDoc, relEntity!, relPkName!, viaRelationship!, relAlias!, columns);
        }
        else
        {
            var baseEntity = fetchDoc.Root?.Element("entity");
            if (baseEntity == null)
                throw new PpdsException(ErrorCodes.Validation.SchemaInvalid, "View FetchXML has no base entity.");
            EnsureAttributes(baseEntity, columns);
        }

        var update = new Entity("savedquery", savedQueryId);
        update["layoutxml"] = layoutDoc.ToString(SaveOptions.DisableFormatting);
        update["fetchxml"] = fetchDoc.ToString(SaveOptions.DisableFormatting);

        await ApplyViewWriteAsync(
            client, savedQueryId, viewName, "adding columns",
            update, entity, rowVersion, cancellationToken);

        await PostMutationAsync(client, savedQueryId, entityLogicalName, publish, solution, cancellationToken);
    }

    /// <inheritdoc />
    public async Task RemoveColumnAsync(
        string entityLogicalName, string viewName,
        string attributeName,
        bool publish = false, string? solution = null,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("views.remove-column");
        await _confirmation.EnsureConfirmedAsync("views.remove-column", cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var (savedQueryId, entity, rowVersion) = await FetchViewRecordAsync(
            client, entityLogicalName, viewName,
            new ColumnSet("savedqueryid", "layoutxml", "ismanaged", "returnedtypecode"), cancellationToken);

        var layoutXml = entity.GetAttributeValue<string>("layoutxml");
        GuardHasLayout(layoutXml, viewName);
        layoutXml ??= "<grid><row /></grid>";
        var layoutDoc = XDocument.Parse(layoutXml);
        layoutDoc = RemoveCell(layoutDoc, attributeName);

        var update = new Entity("savedquery", savedQueryId);
        update["layoutxml"] = layoutDoc.ToString(SaveOptions.DisableFormatting);

        await ApplyViewWriteAsync(
            client, savedQueryId, viewName, $"removing column '{attributeName}'",
            update, entity, rowVersion, cancellationToken);

        await PostMutationAsync(client, savedQueryId, entityLogicalName, publish, solution, cancellationToken);
    }

    /// <inheritdoc />
    public async Task UpdateColumnAsync(
        string entityLogicalName, string viewName,
        string attributeName, int width,
        bool publish = false, string? solution = null,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("views.update-column");
        await _confirmation.EnsureConfirmedAsync("views.update-column", cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var (savedQueryId, entity, rowVersion) = await FetchViewRecordAsync(
            client, entityLogicalName, viewName,
            new ColumnSet("savedqueryid", "layoutxml", "ismanaged", "returnedtypecode"), cancellationToken);

        var layoutXml = entity.GetAttributeValue<string>("layoutxml");
        GuardHasLayout(layoutXml, viewName);
        layoutXml ??= "<grid><row /></grid>";
        var layoutDoc = XDocument.Parse(layoutXml);
        layoutDoc = UpdateCellWidth(layoutDoc, attributeName, width);

        var update = new Entity("savedquery", savedQueryId);
        update["layoutxml"] = layoutDoc.ToString(SaveOptions.DisableFormatting);

        await ApplyViewWriteAsync(
            client, savedQueryId, viewName, "updating column width",
            update, entity, rowVersion, cancellationToken);

        await PostMutationAsync(client, savedQueryId, entityLogicalName, publish, solution, cancellationToken);
    }

    /// <inheritdoc />
    public async Task ReorderColumnsAsync(
        string entityLogicalName, string viewName,
        IReadOnlyList<string> orderedAttributes,
        bool publish = false, string? solution = null,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("views.reorder-columns");
        await _confirmation.EnsureConfirmedAsync("views.reorder-columns", cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var (savedQueryId, entity, rowVersion) = await FetchViewRecordAsync(
            client, entityLogicalName, viewName,
            new ColumnSet("savedqueryid", "layoutxml", "ismanaged", "returnedtypecode"), cancellationToken);

        var layoutXml = entity.GetAttributeValue<string>("layoutxml");
        GuardHasLayout(layoutXml, viewName);
        layoutXml ??= "<grid><row /></grid>";
        var layoutDoc = XDocument.Parse(layoutXml);
        layoutDoc = ReorderCells(layoutDoc, orderedAttributes);

        var update = new Entity("savedquery", savedQueryId);
        update["layoutxml"] = layoutDoc.ToString(SaveOptions.DisableFormatting);

        await ApplyViewWriteAsync(
            client, savedQueryId, viewName, "reordering columns",
            update, entity, rowVersion, cancellationToken);

        await PostMutationAsync(client, savedQueryId, entityLogicalName, publish, solution, cancellationToken);
    }

    // ─── Sort mutations ─────────────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task SetSortAsync(
        string entityLogicalName, string viewName,
        IReadOnlyList<ViewSortOrder> sorts,
        bool publish = false, string? solution = null,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("views.set-sort");
        await _confirmation.EnsureConfirmedAsync("views.set-sort", cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var (savedQueryId, entity, rowVersion) = await FetchViewRecordAsync(
            client, entityLogicalName, viewName,
            new ColumnSet("savedqueryid", "fetchxml", "ismanaged", "returnedtypecode"), cancellationToken);

        var fetchXml = entity.GetAttributeValue<string>("fetchxml") ?? "<fetch><entity /></fetch>";
        var fetchDoc = XDocument.Parse(fetchXml);
        fetchDoc = SetOrderElements(fetchDoc, sorts);

        var update = new Entity("savedquery", savedQueryId);
        update["fetchxml"] = fetchDoc.ToString(SaveOptions.DisableFormatting);

        await ApplyViewWriteAsync(
            client, savedQueryId, viewName, "setting sort",
            update, entity, rowVersion, cancellationToken);

        await PostMutationAsync(client, savedQueryId, entityLogicalName, publish, solution, cancellationToken);
    }

    /// <inheritdoc />
    public async Task ClearSortAsync(
        string entityLogicalName, string viewName,
        bool publish = false, string? solution = null,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("views.clear-sort");
        await _confirmation.EnsureConfirmedAsync("views.clear-sort", cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var (savedQueryId, entity, rowVersion) = await FetchViewRecordAsync(
            client, entityLogicalName, viewName,
            new ColumnSet("savedqueryid", "fetchxml", "ismanaged", "returnedtypecode"), cancellationToken);

        var fetchXml = entity.GetAttributeValue<string>("fetchxml") ?? "<fetch><entity /></fetch>";
        var fetchDoc = XDocument.Parse(fetchXml);
        fetchDoc = RemoveOrderElements(fetchDoc);

        var update = new Entity("savedquery", savedQueryId);
        update["fetchxml"] = fetchDoc.ToString(SaveOptions.DisableFormatting);

        await ApplyViewWriteAsync(
            client, savedQueryId, viewName, "clearing sort",
            update, entity, rowVersion, cancellationToken);

        await PostMutationAsync(client, savedQueryId, entityLogicalName, publish, solution, cancellationToken);
    }

    // ─── Filter mutations ───────────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<ViewFilterSummary> SetFilterAsync(
        string entityLogicalName, string viewName,
        string filterXmlFragment,
        bool publish = false, string? solution = null,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("views.set-filter");
        await _confirmation.EnsureConfirmedAsync("views.set-filter", cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var filterElement = XElement.Parse(filterXmlFragment);
        if (filterElement.Name.LocalName != "filter")
            throw new PpdsException(ErrorCodes.Validation.SchemaInvalid,
                "Filter XML must have <filter> as the root element.");
        var newKind = GetFilterKind(filterElement);
        if (newKind == ViewFilterKind.Mixed)
            throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                "The new filter has find columns (isquickfindfields) nested in an ordinary filter, so it cannot replace only one of the two. " +
                "Set the ordinary filter and the find columns separately, or use set-fetchxml to write the whole query. Nothing was changed.");

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var (savedQueryId, entity, rowVersion) = await FetchViewRecordAsync(
            client, entityLogicalName, viewName,
            new ColumnSet("savedqueryid", "fetchxml", "ismanaged", "returnedtypecode", "querytype"), cancellationToken);

        var fetchXml = entity.GetAttributeValue<string>("fetchxml") ?? "<fetch><entity /></fetch>";
        var fetchDoc = XDocument.Parse(fetchXml);
        var before = ListFilters(fetchDoc);
        if (newKind == ViewFilterKind.FindColumns)
            GuardCanSetFindColumns(entity.GetAttributeValue<int>("querytype"), before, viewName);
        GuardFilterKindsSeparable(before, viewName);
        fetchDoc = SetFilterElement(fetchDoc, filterElement);

        var update = new Entity("savedquery", savedQueryId);
        update["fetchxml"] = fetchDoc.ToString(SaveOptions.DisableFormatting);

        await ApplyViewWriteAsync(
            client, savedQueryId, viewName, "setting filter",
            update, entity, rowVersion, cancellationToken);

        await PostMutationAsync(client, savedQueryId, entityLogicalName, publish, solution, cancellationToken);
        return Summarize(before);
    }

    /// <inheritdoc />
    public async Task<ViewFilterSummary> ClearFilterAsync(
        string entityLogicalName, string viewName,
        bool publish = false, string? solution = null,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("views.clear-filter");
        await _confirmation.EnsureConfirmedAsync("views.clear-filter", cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var (savedQueryId, entity, rowVersion) = await FetchViewRecordAsync(
            client, entityLogicalName, viewName,
            new ColumnSet("savedqueryid", "fetchxml", "ismanaged", "returnedtypecode"), cancellationToken);

        var fetchXml = entity.GetAttributeValue<string>("fetchxml") ?? "<fetch><entity /></fetch>";
        var fetchDoc = XDocument.Parse(fetchXml);
        var before = ListFilters(fetchDoc);
        GuardFilterKindsSeparable(before, viewName);
        fetchDoc = RemoveFilterElement(fetchDoc);

        var update = new Entity("savedquery", savedQueryId);
        update["fetchxml"] = fetchDoc.ToString(SaveOptions.DisableFormatting);

        await ApplyViewWriteAsync(
            client, savedQueryId, viewName, "clearing filter",
            update, entity, rowVersion, cancellationToken);

        await PostMutationAsync(client, savedQueryId, entityLogicalName, publish, solution, cancellationToken);
        return Summarize(before);
    }

    /// <inheritdoc />
    public async Task SetFetchXmlAsync(
        string entityLogicalName, string viewName,
        string fetchXml,
        bool publish = false, string? solution = null,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("views.set-fetchxml");
        await _confirmation.EnsureConfirmedAsync("views.set-fetchxml", cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var fetchDoc = XDocument.Parse(fetchXml);
        if (fetchDoc.Root?.Name.LocalName != "fetch")
            throw new PpdsException(ErrorCodes.Validation.SchemaInvalid,
                "FetchXML must have <fetch> as the root element.");

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var (savedQueryId, entity, rowVersion) = await FetchViewRecordAsync(
            client, entityLogicalName, viewName,
            new ColumnSet("savedqueryid", "fetchxml", "ismanaged", "returnedtypecode"), cancellationToken);

        var update = new Entity("savedquery", savedQueryId);
        update["fetchxml"] = fetchXml;

        await ApplyViewWriteAsync(
            client, savedQueryId, viewName, "setting fetchxml",
            update, entity, rowVersion, cancellationToken);

        await PostMutationAsync(client, savedQueryId, entityLogicalName, publish, solution, cancellationToken);
    }

    // ─── Private helpers ────────────────────────────────────────────────────────

    /// <summary>
    /// Surfaces the underlying Dataverse fault (hex code + message) from a wrapped exception
    /// so callers see the real cause (e.g. 0x80040216) instead of an opaque wrapper message.
    /// </summary>
    private static string DescribeDataverseFault(Exception ex)
    {
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            if (current is FaultException<OrganizationServiceFault> typed && typed.Detail != null)
                return $"Dataverse error 0x{typed.Detail.ErrorCode:x8}: {typed.Detail.Message}";
        }
        return ex.Message;
    }

    /// <summary>
    /// Writes a savedquery field update, then confirms it persisted. Carries returnedtypecode so the
    /// write succeeds on managed views (#1200), surfaces the real Dataverse fault on failure (#1190),
    /// and fails loudly when the platform accepts the write but silently drops it (#1194) rather than
    /// reporting a false success.
    /// </summary>
    private async Task ApplyViewWriteAsync(
        IDataverseClient client,
        Guid savedQueryId,
        string viewName,
        string operation,
        Entity update,
        Entity source,
        string? rowVersion,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(update);

        // Carry returnedtypecode so the platform has the entity context for the write. Without it,
        // updates that change fetchxml are rejected with 0x80040216 ("An unexpected error occurred")
        // on managed views — most visibly when editing find columns on a managed Quick Find view.
        // The Power Apps maker sends it the same way (confirmed by capturing its network call). (#1200)
        if (source.Contains("returnedtypecode"))
            update["returnedtypecode"] = source["returnedtypecode"];

        var isManaged = source.GetAttributeValue<bool>("ismanaged");

        try
        {
            await ConditionalUpdate.SendAsync(client, update, rowVersion, "view", ErrorCodes.View.StaleDraft, ct);
        }
        catch (Exception ex) when (ex is not PpdsException && WriteTransport.IsUnanswered(ex))
        {
            throw new PpdsException(ErrorCodes.Operation.WriteNotConfirmed,
                $"The update of view '{viewName}' was sent and Dataverse did not answer, so it may have been made. " +
                "Look at the unpublished view before you try again. Nothing was published.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PpdsException)
        {
            var fault = DescribeDataverseFault(ex);
            // Only Dataverse can say that the managed view cannot be changed.
            if (isManaged && DataverseRefusal.Find(ex) is not null)
                throw new PpdsException(ErrorCodes.View.ManagedComponentNotEditable,
                    $"Cannot update XML on managed view '{viewName}' ({fault}). " +
                    "The managed component may be locked for this change (iscustomizable = false).", ex);
            throw new PpdsException(ErrorCodes.View.UpdateFailed,
                $"Failed to update view '{viewName}' after {operation}: {fault}", ex);
        }

        // Check all XML fields together, even for equivalent no-op writes. Another writer may have
        // changed/deleted the draft, or only one of layoutxml/fetchxml may reflect our request.
        await VerifyViewWritePersistedAsync(client, savedQueryId, viewName, update, ct);
    }

    /// <summary>
    /// Verifies the intended XML in the unpublished draft, with bounded retries for read lag.
    /// Unavailable reads are reported separately from observed mismatches; neither confirms success.
    /// </summary>
    private async Task VerifyViewWritePersistedAsync(
        IDataverseClient client, Guid savedQueryId, string viewName, Entity update, CancellationToken ct)
    {
        var fields = update.Attributes.Keys.Where(k => k is "layoutxml" or "fetchxml").ToArray();
        bool observedMismatch = false;
        Exception? readError = null;
        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var query = new QueryExpression("savedquery")
            {
                ColumnSet = new ColumnSet(fields),
                Criteria = new FilterExpression
                {
                    Conditions = { new ConditionExpression("savedqueryid", ConditionOperator.Equal, savedQueryId) }
                }
            };

            try
            {
                var response = (RetrieveUnpublishedMultipleResponse?)await client.ExecuteAsync(
                    new RetrieveUnpublishedMultipleRequest { Query = query }, ct);
                var result = response?.EntityCollection;
                if (result == null)
                    throw new InvalidOperationException("RetrieveUnpublished returned no result collection.");
                if (result.Entities.Count == 1 && fields.All(field =>
                    result.Entities[0].GetAttributeValue<string>(field) is string current &&
                    XmlEquivalent(current, update.GetAttributeValue<string>(field), field)))
                    return;
                observedMismatch = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex,
                    "Could not verify the write to savedquery {SavedQueryId} via RetrieveUnpublished.", savedQueryId);
                readError = ex;
            }
            if (attempt < maxAttempts)
                await Task.Delay(TimeSpan.FromMilliseconds(750), ct);
        }
        if (observedMismatch)
            throw new PpdsException(ErrorCodes.View.UpdateNotPersisted,
                $"Update to view '{viewName}' was accepted, but the draft does not match the requested XML " +
                "or the record is missing. A concurrent edit or platform normalization may have intervened. " +
                "Inspect the unpublished view before retrying; changes may have been partially applied.");
        throw new PpdsException(ErrorCodes.View.VerificationFailed,
            $"Update to view '{viewName}' was accepted, but its persistence could not be verified. " +
            "Inspect the unpublished view before publishing or retrying.", readError!);
    }

    /// <summary>Structural XML equality (ignores formatting); falls back to ordinal compare.</summary>
    private static bool XmlEquivalent(string a, string b, string fieldName)
    {
        if (string.Equals(a, b, StringComparison.Ordinal)) return true;
        try
        {
            var left = XDocument.Parse(a);
            var right = XDocument.Parse(b);
            if (fieldName == "fetchxml")
            {
                // Dataverse maintains this root annotation. It does not change query semantics.
                left.Root?.Attribute("savedqueryid")?.Remove();
                right.Root?.Attribute("savedqueryid")?.Remove();
            }
            NormalizeAttributeOrder(left);
            NormalizeAttributeOrder(right);
            return XNode.DeepEquals(left.Root, right.Root);
        }
        catch
        {
            return false;
        }
    }

    private static void NormalizeAttributeOrder(XDocument document)
    {
        foreach (var element in document.Descendants())
        {
            var attributes = element.Attributes().OrderBy(a => a.Name.ToString(), StringComparer.Ordinal).ToList();
            element.RemoveAttributes();
            element.Add(attributes);
        }
    }

    private async Task<int> ResolveObjectTypeCodeAsync(string entityLogicalName, CancellationToken ct)
    {
        var entities = await _cachedMetadata.GetEntitiesAsync(ct);
        var meta = entities.FirstOrDefault(e => string.Equals(e.LogicalName, entityLogicalName, StringComparison.OrdinalIgnoreCase));
        if (meta == null)
            throw new PpdsException(ErrorCodes.View.NotFound,
                $"Entity '{entityLogicalName}' not found in metadata.");
        return meta.ObjectTypeCode;
    }

    private static void GuardFilterKindsSeparable(IReadOnlyList<ViewFilterEntry> filters, string viewName)
    {
        // A filter on a related table is never written, so only the view's own filters count.
        if (filters.Any(f => !f.IsRelated && f.Kind == ViewFilterKind.Mixed))
            throw new PpdsException(ErrorCodes.View.FilterKindsMixed,
                $"View '{viewName}' has find columns (isquickfindfields) nested in an ordinary filter, so one cannot be changed without the other. " +
                "Use set-fetchxml to write the whole query. Nothing was changed.");
    }

    private static void GuardCanSetFindColumns(int queryType, IReadOnlyList<ViewFilterEntry> filters, string viewName)
    {
        if (queryType != QuickFindQueryType)
            throw new PpdsException(ErrorCodes.View.NotQuickFind,
                $"View '{viewName}' is not a Quick Find view ({GetQueryTypeLabel(queryType)}), so it has no find columns (isquickfindfields) to set. " +
                "Name the table's Quick Find view, or use set-fetchxml to write the whole query. Nothing was changed.");

        if (filters.Any(f => f.IsRelated && f.Kind != ViewFilterKind.Ordinary))
            throw new PpdsException(ErrorCodes.View.FilterKindsMixed,
                $"View '{viewName}' has find columns (isquickfindfields) on a related table, which set-filter does not replace. " +
                "Use set-fetchxml to write the whole query. Nothing was changed.");
    }

    private static void GuardHasLayout(string? layoutXml, string viewName)
    {
        if (string.IsNullOrWhiteSpace(layoutXml))
            throw new PpdsException(ErrorCodes.View.NoLayout,
                $"View '{viewName}' has no layout definition and cannot be modified. " +
                "This is typical of system-generated views (e.g. auto-created 'My' views) " +
                "that are not customizable.");
    }

    private async Task<(Guid SavedQueryId, Entity Entity, string? RowVersion)> FetchViewRecordAsync(
        IDataverseClient client,
        string entityLogicalName,
        string viewName,
        ColumnSet columnSet,
        CancellationToken ct)
    {
        var otc = await ResolveObjectTypeCodeAsync(entityLogicalName, ct);

        columnSet.AddColumn("versionnumber");
        // savedquery is a publishable entity. RetrieveMultiple returns the published version,
        // which means any pending draft changes (e.g., a prior reorder-columns without --publish)
        // would be invisible and overwritten. RetrieveUnpublishedMultiple returns the current
        // working state so mutating operations always compose correctly.
        if (!Guid.TryParse(viewName.Trim('{', '}'), out var viewGuid))
        {
            var resolved = await ReadDraftAsync("name", viewName);
            viewGuid = resolved.GetAttributeValue<Guid>("savedqueryid");
        }
        Entity? version;
        try
        {
            version = await ConditionalUpdate.ReadVersionAsync(client, "savedquery", "savedqueryid", viewGuid, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new PpdsException(ErrorCodes.View.GetFailed, "Failed to retrieve the view row version.", ex);
        }

        var entity = await ReadDraftAsync("savedqueryid", viewGuid);
        return (viewGuid, entity, version is null ? entity.RowVersion : version.RowVersion);

        async Task<Entity> ReadDraftAsync(string selector, object value)
        {
            var query = new QueryExpression("savedquery") { ColumnSet = columnSet };
            query.Criteria.AddCondition("returnedtypecode", ConditionOperator.Equal, otc);
            query.Criteria.AddCondition(selector, ConditionOperator.Equal, value);
            EntityCollection result;
            try
            {
                var unpublishedRequest = new RetrieveUnpublishedMultipleRequest { Query = query };
                var unpublishedResponse = (RetrieveUnpublishedMultipleResponse)await client.ExecuteAsync(unpublishedRequest, ct);
                result = unpublishedResponse.EntityCollection;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new PpdsException(ErrorCodes.View.GetFailed,
                    $"Failed to retrieve view '{viewName}' for entity '{entityLogicalName}'.", ex);
            }

            if (result.Entities.Count == 0)
                throw new PpdsException(ErrorCodes.View.NotFound,
                    $"View '{viewName}' not found for entity '{entityLogicalName}'.");
            if (result.Entities.Count > 1)
                throw new PpdsException(ErrorCodes.View.Ambiguous,
                    $"Multiple views named '{viewName}' found for entity '{entityLogicalName}'.");

            return result.Entities[0];
        }
    }

    private async Task PostMutationAsync(
        IDataverseClient client,
        Guid viewId,
        string entityLogicalName,
        bool publish,
        string? solution,
        CancellationToken ct)
    {
        // Solution first (AC-16: solution before publish)
        if (solution != null)
        {
            var addToSolution = new AddSolutionComponentRequest
            {
                ComponentId = viewId,
                ComponentType = 26, // savedquery
                SolutionUniqueName = solution,
                AddRequiredComponents = false
            };
            try
            {
                await client.ExecuteAsync(addToSolution, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new PpdsException(ErrorCodes.View.AddToSolutionFailed,
                    $"Failed to add view to solution '{solution}'.", ex);
            }
        }

        if (publish)
        {
            var publishXml = $"<importexportxml><entities><entity>{entityLogicalName}</entity></entities></importexportxml>";
            var publishRequest = new PublishXmlRequest { ParameterXml = publishXml };
            try
            {
                await client.ExecuteAsync(publishRequest, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new PpdsException(ErrorCodes.View.PublishFailed,
                    $"Failed to publish entity '{entityLogicalName}'.", ex);
            }
        }
    }

    private static bool AddCellsWithWarnings(
        XDocument layout,
        IReadOnlyList<ColumnSpec> columns,
        string? relAlias,
        IProgressReporter? progressReporter = null)
    {
        var row = layout.Descendants("row").FirstOrDefault();
        if (row == null) return false;

        bool changed = false;
        foreach (var col in columns)
        {
            var name = relAlias == null ? col.AttributeName : $"{relAlias}.{col.AttributeName}";
            var existing = row.Elements("cell")
                .FirstOrDefault(c => string.Equals((string?)c.Attribute("name"), name, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                progressReporter?.ReportWarning($"Column '{col.AttributeName}' already exists in view — skipping (idempotent).");
                continue;
            }

            var cell = new XElement("cell", new XAttribute("name", name), new XAttribute("width", col.Width));

            row.Add(cell);
            changed = true;
        }
        return changed;
    }

    internal static XDocument AddRelatedLinkEntity(
        XDocument fetch,
        string relEntity,
        string relPkName,
        string viaRelationship,
        string relAlias,
        IReadOnlyList<ColumnSpec> columns)
    {
        var entityElem = fetch.Descendants("entity").FirstOrDefault();
        if (entityElem == null) return fetch;

        var linkEntity = entityElem.Elements("link-entity")
            .FirstOrDefault(le => (string?)le.Attribute("alias") == relAlias);

        if (linkEntity == null)
        {
            linkEntity = new XElement("link-entity",
                new XAttribute("name", relEntity),
                new XAttribute("from", relPkName),
                new XAttribute("to", viaRelationship),
                new XAttribute("link-type", "outer"),
                new XAttribute("alias", relAlias));
            entityElem.Add(linkEntity);
        }
        else if ((string?)linkEntity.Attribute("name") != relEntity ||
                 (string?)linkEntity.Attribute("from") != relPkName ||
                 (string?)linkEntity.Attribute("to") != viaRelationship)
        {
            throw new PpdsException(ErrorCodes.Validation.SchemaInvalid,
                $"FetchXML alias '{relAlias}' is already used by another relationship. Rename that alias before adding columns.");
        }

        EnsureAttributes(linkEntity, columns);
        return fetch;
    }

    private static void EnsureAttributes(XElement entity, IReadOnlyList<ColumnSpec> columns)
    {
        if (entity.Element("all-attributes") != null) return;
        foreach (var col in columns)
        {
            var existingAttr = entity.Elements("attribute")
                .FirstOrDefault(a => (string?)a.Attribute("name") == col.AttributeName && a.Attribute("alias") == null);
            if (existingAttr == null)
            {
                entity.Add(new XElement("attribute", new XAttribute("name", col.AttributeName)));
            }
        }

    }

    // ─── Internal XML helpers (pure; testable) ──────────────────────────────────

    internal static List<ViewColumn> ParseLayoutXml(string layoutXml, string? fetchXml = null)
    {
        var doc = XDocument.Parse(layoutXml);
        var row = doc.Descendants("row").FirstOrDefault();
        if (row == null) return [];

        var links = fetchXml == null ? [] : XDocument.Parse(fetchXml).Descendants("link-entity").ToList();
        return row.Elements("cell").Select(cell =>
        {
            var name = (string?)cell.Attribute("name") ?? "";
            var width = int.TryParse((string?)cell.Attribute("width"), out var w) ? w : 150;
            var alias = name.Contains('.') ? name[..name.IndexOf('.')] : null;
            var link = alias == null ? null : links.FirstOrDefault(l => (string?)l.Attribute("alias") == alias);
            var isRelated = alias != null || cell.Attribute("RelatedEntityName") != null;
            var relAttr = (string?)link?.Attribute("to") ?? (string?)cell.Attribute("RelationshipName");
            var relEntity = (string?)link?.Attribute("name") ?? (string?)cell.Attribute("RelatedEntityName");
            var relPkName = (string?)link?.Attribute("from") ?? (string?)cell.Attribute("RelatedEntityPrimaryKeyName");
            return new ViewColumn(name, width, isRelated, relAttr, relEntity, relPkName);
        }).ToList();
    }

    internal static (List<ViewSortOrder> Sorts, ViewFilter? Filter) ParseFetchXml(string fetchXml)
    {
        var doc = XDocument.Parse(fetchXml);
        var entityElem = doc.Descendants("entity").FirstOrDefault();
        if (entityElem == null) return ([], null);

        var sorts = entityElem.Elements("order")
            .Select(o =>
            {
                var attr = (string?)o.Attribute("attribute") ?? "";
                var desc = (string?)o.Attribute("descending") == "true";
                return new ViewSortOrder(attr, desc);
            }).ToList();

        var filterElem = entityElem.Element("filter");
        ViewFilter? filter = filterElem != null
            ? new ViewFilter(filterElem.ToString(SaveOptions.DisableFormatting))
            : null;

        return (sorts, filter);
    }

    private const int QuickFindQueryType = 4;

    /// <summary>
    /// Every outermost filter of the view, in document order: those of its own table, and those of the related tables.
    /// </summary>
    internal static List<ViewFilterEntry> ListFilters(XDocument fetch)
    {
        var filters = new List<ViewFilterEntry>();
        if (fetch.Descendants("entity").FirstOrDefault() is { } entityElem)
            Collect(entityElem, null, null);
        return filters;

        void Collect(XElement table, string? relatedName, string? relatedAlias)
        {
            foreach (var child in table.Elements())
            {
                if (child.Name == "filter")
                    filters.Add(new ViewFilterEntry(GetFilterKind(child), child.ToString(SaveOptions.DisableFormatting), relatedName, relatedAlias));
                else if (child.Name == "link-entity")
                    Collect(child, (string?)child.Attribute("name") ?? "", (string?)child.Attribute("alias"));
            }
        }
    }

    private static ViewFilterKind GetFilterKind(XElement filter)
        => IsFindColumns(filter) ? ViewFilterKind.FindColumns
            : filter.Descendants("filter").Any(IsFindColumns) ? ViewFilterKind.Mixed
            : ViewFilterKind.Ordinary;

    internal static bool IsFindColumns(XElement filter)
        => ((string?)filter.Attribute("isquickfindfields"))?.Trim().ToLowerInvariant() is "1" or "true";

    private static ViewFilterSummary Summarize(IReadOnlyList<ViewFilterEntry> filters) => new(
        FindColumns: filters.Any(f => !f.IsRelated && f.Kind == ViewFilterKind.FindColumns),
        Ordinary: filters.Any(f => !f.IsRelated && f.Kind == ViewFilterKind.Ordinary),
        Related: filters.Any(f => f.IsRelated));

    internal static string GetQueryTypeLabel(int queryType) => queryType switch
    {
        0 => "Standard",
        1 => "Advanced Find Default",
        2 => "Associated",
        QuickFindQueryType => "Quick Find",
        _ => $"QueryType({queryType})"
    };

    internal static XDocument RemoveCell(XDocument layout, string attributeName)
    {
        var row = layout.Descendants("row").FirstOrDefault();
        var cell = row?.Elements("cell")
            .FirstOrDefault(c => string.Equals((string?)c.Attribute("name"), attributeName, StringComparison.OrdinalIgnoreCase));
        if (cell == null)
            throw new PpdsException(ErrorCodes.View.ColumnNotFound,
                $"Column '{attributeName}' not found in view layout.");
        cell.Remove();
        return layout;
    }

    internal static XDocument UpdateCellWidth(XDocument layout, string attributeName, int width)
    {
        var row = layout.Descendants("row").FirstOrDefault();
        var cell = row?.Elements("cell")
            .FirstOrDefault(c => string.Equals((string?)c.Attribute("name"), attributeName, StringComparison.OrdinalIgnoreCase));
        if (cell == null)
            throw new PpdsException(ErrorCodes.View.ColumnNotFound,
                $"Column '{attributeName}' not found in view layout.");
        cell.SetAttributeValue("width", width);
        return layout;
    }

    internal static XDocument ReorderCells(XDocument layout, IReadOnlyList<string> orderedAttributes)
    {
        var ordered = ValidateColumnOrder(orderedAttributes);
        var rows = layout.Descendants("row").ToList();
        if (rows.Count != 1)
            throw new PpdsException(ErrorCodes.Validation.SchemaInvalid,
                "Reordering requires a layout with exactly one row.");

        var existingCells = rows[0].Elements("cell").ToList();
        var cellsByName = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var cell in existingCells)
        {
            var name = (string?)cell.Attribute("name");
            if (string.IsNullOrWhiteSpace(name) || name != name.Trim() || !cellsByName.TryAdd(name, cell))
                throw new PpdsException(ErrorCodes.Validation.SchemaInvalid,
                    "Reordering requires nonempty, unique column names in the layout.");
        }
        if (existingCells.Count == 0)
            throw new PpdsException(ErrorCodes.Validation.SchemaInvalid,
                "Reordering requires a layout containing columns.");

        if (ordered.Count != existingCells.Count || ordered.Any(name => !cellsByName.ContainsKey(name)))
            throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                "Column order must contain every existing column exactly once. Use remove-column to remove a column.");

        // Validate the entire permutation before changing the document. Replace only cell slots,
        // retaining comments, other child nodes, and each cell's original name and metadata.
        var reordered = ordered.Select(name => new XElement(cellsByName[name])).ToList();
        for (var i = 0; i < existingCells.Count; i++)
            existingCells[i].ReplaceWith(reordered[i]);

        return layout;
    }

    internal static IReadOnlyList<string> ValidateColumnOrder(IReadOnlyList<string> orderedAttributes)
    {
        if (orderedAttributes == null || orderedAttributes.Count == 0)
            throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                "Column order must contain every existing column exactly once.");

        var ordered = new List<string>(orderedAttributes.Count);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var attribute in orderedAttributes)
        {
            if (string.IsNullOrWhiteSpace(attribute) || !names.Add(attribute.Trim()))
                throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                    "Column order cannot contain empty or duplicate names.");
            ordered.Add(attribute.Trim());
        }
        return ordered;
    }

    internal static XDocument SetOrderElements(XDocument fetch, IReadOnlyList<ViewSortOrder> sorts)
    {
        var entityElem = fetch.Descendants("entity").FirstOrDefault();
        if (entityElem == null) return fetch;

        entityElem.Elements("order").Remove();

        var filterElem = entityElem.Element("filter");
        foreach (var sort in sorts)
        {
            var orderElem = new XElement("order",
                new XAttribute("attribute", sort.AttributeName),
                new XAttribute("descending", sort.Descending ? "true" : "false"));

            if (filterElem != null)
                filterElem.AddBeforeSelf(orderElem);
            else
                entityElem.Add(orderElem);
        }

        return fetch;
    }

    internal static XDocument RemoveOrderElements(XDocument fetch)
    {
        fetch.Descendants("entity").FirstOrDefault()?.Elements("order").Remove();
        return fetch;
    }

    internal static XDocument SetFilterElement(XDocument fetch, XElement filter)
    {
        var entityElem = fetch.Descendants("entity").FirstOrDefault();
        if (entityElem == null) return fetch;

        var existing = entityElem.Elements("filter").ToList();
        var isFindColumns = IsFindColumns(filter);
        var sameKind = existing.Where(f => IsFindColumns(f) == isFindColumns).ToList();

        // The new filter takes the place of the old one, so that the order of the filters does not change.
        // Without an old one, an ordinary filter goes before the find columns, as in the view Dataverse creates.
        if (sameKind.Count > 0)
            sameKind[0].AddBeforeSelf(filter);
        else if (!isFindColumns && existing.Count > 0)
            existing[0].AddBeforeSelf(filter);
        else
            entityElem.Add(filter);

        sameKind.Remove();
        return fetch;
    }

    internal static XDocument RemoveFilterElement(XDocument fetch)
    {
        fetch.Descendants("entity").FirstOrDefault()?.Elements("filter").Where(f => !IsFindColumns(f)).Remove();
        return fetch;
    }

    private static ViewInfo MapToViewInfo(Entity entity)
    {
        var id = entity.GetAttributeValue<Guid>("savedqueryid");
        var name = entity.GetAttributeValue<string>("name") ?? "";
        var queryType = entity.GetAttributeValue<int>("querytype");
        var isManaged = entity.GetAttributeValue<bool>("ismanaged");
        var modifiedOn = entity.Contains("modifiedon")
            ? (DateTime?)entity.GetAttributeValue<DateTime>("modifiedon")
            : null;

        return new ViewInfo(id, name, queryType, GetQueryTypeLabel(queryType), isManaged, modifiedOn);
    }
}
