using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PPDS.Cli.Infrastructure.Progress;
using PPDS.Dataverse.Models;

namespace PPDS.Cli.Services.Views;

/// <summary>
/// Service for managing Dataverse savedqueries views.
/// </summary>
public interface IViewService
{
    Task<ListResult<ViewInfo>> ListAsync(
        string entityLogicalName,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default);

    /// <summary>Throws View.NotFound if the view does not exist; throws View.Ambiguous if name matches multiple records.</summary>
    Task<ViewDetail> GetAsync(
        string entityLogicalName,
        string viewName,
        bool unpublished = false,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds columns to a view. <paramref name="viaRelationship"/> is a lookup column whose table holds the columns; when the
    /// lookup can point to several tables, <paramref name="relatedEntity"/> names the one, and leaving it out throws.
    /// </summary>
    Task AddColumnAsync(
        string entityLogicalName, string viewName,
        IReadOnlyList<ColumnSpec> columns,
        string? viaRelationship = null,
        string? relatedEntity = null,
        bool publish = false, string? solution = null,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default);

    Task RemoveColumnAsync(
        string entityLogicalName, string viewName,
        string attributeName,
        bool publish = false, string? solution = null,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default);

    Task UpdateColumnAsync(
        string entityLogicalName, string viewName,
        string attributeName, int width,
        bool publish = false, string? solution = null,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default);

    Task ReorderColumnsAsync(
        string entityLogicalName, string viewName,
        IReadOnlyList<string> orderedAttributes,
        bool publish = false, string? solution = null,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default);

    Task SetSortAsync(
        string entityLogicalName, string viewName,
        IReadOnlyList<ViewSortOrder> sorts,
        bool publish = false, string? solution = null,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default);

    Task ClearSortAsync(
        string entityLogicalName, string viewName,
        bool publish = false, string? solution = null,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the filter of the same kind: an ordinary filter replaces the ordinary ones, and find columns
    /// (<c>isquickfindfields="1"</c>) replace the find columns. The other kind and filters on related tables stay.
    /// Throws before writing when the kinds cannot be separated, or when find columns are given for a view that is
    /// not a Quick Find view.
    /// </summary>
    /// <returns>The filters the view had before the change.</returns>
    Task<ViewFilterSummary> SetFilterAsync(
        string entityLogicalName, string viewName,
        string filterXmlFragment,
        bool publish = false, string? solution = null,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the ordinary filters. Find columns and filters on related tables stay. Throws before writing when find
    /// columns are nested in an ordinary filter.
    /// </summary>
    /// <returns>The filters the view had before the change.</returns>
    Task<ViewFilterSummary> ClearFilterAsync(
        string entityLogicalName, string viewName,
        bool publish = false, string? solution = null,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default);

    Task SetFetchXmlAsync(
        string entityLogicalName, string viewName,
        string fetchXml,
        bool publish = false, string? solution = null,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Summary information for a view in list views.
/// </summary>
public record ViewInfo(
    Guid Id,
    string Name,
    int QueryType,
    string QueryTypeLabel,
    bool IsManaged,
    DateTime? ModifiedOn);

/// <summary>
/// Full view details including columns, sort orders, and filters.
/// </summary>
/// <remarks>
/// <c>ActiveFilter</c> is only the first filter of the view's own table. <c>Filters</c> holds every filter.
/// </remarks>
public record ViewDetail(
    Guid Id,
    string Name,
    int QueryType,
    string QueryTypeLabel,
    string EntityLogicalName,
    IReadOnlyList<ViewColumn> Columns,
    IReadOnlyList<ViewSortOrder> SortOrders,
    ViewFilter? ActiveFilter,
    string? FetchXml = null,
    string? LayoutXml = null,
    IReadOnlyList<ViewFilterEntry>? Filters = null);

/// <summary>
/// A column in a view's layoutxml.
/// </summary>
public record ViewColumn(
    string AttributeName,
    int Width,
    bool IsRelated = false,
    string? RelationshipAttribute = null,
    string? RelatedEntityName = null,
    string? RelatedEntityPrimaryKeyName = null);

/// <summary>
/// A sort order entry in a view's fetchxml.
/// </summary>
public record ViewSortOrder(string AttributeName, bool Descending);

/// <summary>
/// The active filter expression from a view's fetchxml.
/// </summary>
public record ViewFilter(string FetchXmlFragment);

/// <summary>What a filter of a view is for.</summary>
public enum ViewFilterKind
{
    /// <summary>Selects the rows that the view shows.</summary>
    Ordinary,

    /// <summary>Marked with <c>isquickfindfields</c>: names the columns that the search box searches.</summary>
    FindColumns,

    /// <summary>An ordinary filter with find columns nested in it.</summary>
    Mixed
}

/// <summary>
/// One outermost filter of a view, with the filters nested in it. The related table is null for a filter on the view's
/// own table.
/// </summary>
public record ViewFilterEntry(
    ViewFilterKind Kind,
    string FetchXmlFragment,
    string? RelatedEntityName = null,
    string? RelatedEntityAlias = null)
{
    /// <summary>Whether the filter is inside a link-entity.</summary>
    public bool IsRelated => RelatedEntityName is not null;
}

/// <summary>Which filters a view holds: find columns, ordinary filters, and filters on related tables.</summary>
public readonly record struct ViewFilterSummary(bool FindColumns, bool Ordinary, bool Related);

/// <summary>
/// Specifies a column to add: attribute name and optional width.
/// </summary>
public record ColumnSpec(string AttributeName, int Width = 150);
