using System;
using System.Threading;
using System.Threading.Tasks;

namespace PPDS.Dataverse.Query;

/// <summary>
/// Executes FetchXML queries against Dataverse and returns structured results.
/// </summary>
public interface IQueryExecutor
{
    /// <summary>
    /// Executes a FetchXML query and returns the results.
    /// </summary>
    /// <param name="fetchXml">The FetchXML query to execute.</param>
    /// <param name="pageNumber">Optional page number for paging (1-based). If null, uses page 1.</param>
    /// <param name="pagingCookie">Optional paging cookie from a previous query result for continuation.</param>
    /// <param name="includeCount">Whether to include the total record count in the result.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The query result containing records, columns, and paging information.</returns>
    Task<QueryResult> ExecuteFetchXmlAsync(
        string fetchXml,
        int? pageNumber = null,
        string? pagingCookie = null,
        bool includeCount = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes a FetchXML query with optional execution options (bypass plugins/flows).
    /// <see cref="IQueryExecutor"/> supplies no default implementation of this overload, so a class that
    /// implements <see cref="IQueryExecutor"/> directly must implement it. An implementation should apply
    /// <paramref name="executionOptions"/> to the request it sends, or throw if it cannot.
    /// </summary>
    /// <param name="fetchXml">The FetchXML query to execute.</param>
    /// <param name="pageNumber">Optional page number for paging (1-based). If null, uses page 1.</param>
    /// <param name="pagingCookie">Optional paging cookie from a previous query result for continuation.</param>
    /// <param name="includeCount">Whether to include the total record count in the result.</param>
    /// <param name="executionOptions">Per-query options such as bypassing plugins or flows. Null means no overrides.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The query result containing records, columns, and paging information.</returns>
    Task<QueryResult> ExecuteFetchXmlAsync(
        string fetchXml,
        int? pageNumber,
        string? pagingCookie,
        bool includeCount,
        QueryExecutionOptions? executionOptions,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes a FetchXML query with automatic paging. With no <paramref name="maxRecords"/> it reads
    /// every page, so the result holds every matching row.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The whole result is held in memory. A read with no cap holds every matching row; a caller that
    /// cannot afford that passes <paramref name="maxRecords"/>, or pages itself with
    /// <see cref="ExecuteFetchXmlAsync(string, int?, string?, bool, CancellationToken)"/>.
    /// </para>
    /// <para>
    /// When <paramref name="maxRecords"/> stops the read while rows remain, the result has
    /// <see cref="QueryResult.MoreRecords"/> set to <c>true</c>. A caller must not present such a result as
    /// complete. <see cref="QueryResult.PageNumber"/> is the last page read (on any result).
    /// The read can be continued only when <see cref="QueryResult.PagingCookie"/> is not null, with
    /// <c>ExecuteFetchXmlAsync(fetchXml, result.PageNumber + 1, result.PagingCookie)</c>; that is the case
    /// when the cap fell on a page boundary. When <see cref="QueryResult.MoreRecords"/> is <c>true</c> and
    /// <see cref="QueryResult.PagingCookie"/> is null, the cap cut into a page and the read cannot be
    /// continued from this result (asking for the next page would skip the rest of the cut page): run it
    /// again with a larger cap or none.
    /// </para>
    /// <para>
    /// A page that reports more rows but returns none, or returns the same paging cookie as the page before
    /// it, stops the read with a <see cref="Execution.QueryExecutionException"/>
    /// (<see cref="Execution.QueryErrorCode.ExecutionFailed"/>); the rows read so far are not returned.
    /// </para>
    /// <para>
    /// A query with a <c>top</c> attribute returns at most <c>top</c> rows. Up to 5,000 it is sent once, as
    /// written and without paging. Above 5,000 it is read in pages of 5,000 (each page request carries a
    /// <c>count</c> of 5,000 and no <c>top</c>) and trimmed to <c>top</c>. Such a result has <see cref="QueryResult.MoreRecords"/> set to
    /// <c>false</c> only when it holds <c>top</c> rows or the server reports no more rows; it never carries
    /// a <see cref="QueryResult.PagingCookie"/>, because continuing page by page would not stop at
    /// <c>top</c>. A <c>top</c> that is not a whole number is sent once, as written, and the server's
    /// <see cref="QueryResult.MoreRecords"/> is reported unchanged.
    /// </para>
    /// </remarks>
    /// <param name="fetchXml">The FetchXML query to execute.</param>
    /// <param name="maxRecords">
    /// The most rows to return, or null (the default) to read every page. Must be greater than zero when set.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The query result containing the rows read and whether more rows exist.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxRecords"/> is zero or negative.</exception>
    /// <exception cref="Execution.QueryExecutionException">A page reported more rows but made no progress.</exception>
    Task<QueryResult> ExecuteFetchXmlAllPagesAsync(
        string fetchXml,
        int? maxRecords = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes a FetchXML query with automatic paging and execution options (bypass plugins/flows), applied
    /// to every page request. Paging, the cap and the result are as for
    /// <see cref="ExecuteFetchXmlAllPagesAsync(string, int?, CancellationToken)"/>.
    /// <see cref="IQueryExecutor"/> supplies no default implementation of this overload, so a class that
    /// implements <see cref="IQueryExecutor"/> directly must implement it. An implementation should apply
    /// <paramref name="executionOptions"/> to every request it sends, or throw if it cannot.
    /// </summary>
    /// <param name="fetchXml">The FetchXML query to execute.</param>
    /// <param name="maxRecords">The most rows to return, or null to read every page. Must be greater than zero when set.</param>
    /// <param name="executionOptions">Per-query options such as bypassing plugins or flows. Null means no overrides.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The query result containing the rows read and whether more rows exist.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxRecords"/> is zero or negative.</exception>
    /// <exception cref="Execution.QueryExecutionException">A page reported more rows but made no progress.</exception>
    Task<QueryResult> ExecuteFetchXmlAllPagesAsync(
        string fetchXml,
        int? maxRecords,
        QueryExecutionOptions? executionOptions,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the total record count for an entity using RetrieveTotalRecordCountRequest.
    /// This is a near-instant metadata read, not a full table scan.
    /// </summary>
    /// <param name="entityLogicalName">The logical name of the entity to count.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The total count, or null if not supported for this entity.</returns>
    Task<long?> GetTotalRecordCountAsync(
        string entityLogicalName,
        CancellationToken cancellationToken = default)
    {
        // Default implementation returns null (not supported) so existing
        // implementations don't break. Override in concrete classes to enable.
        return Task.FromResult<long?>(null);
    }

    /// <summary>
    /// Gets the min and max createdon dates for an entity, used for aggregate partitioning.
    /// </summary>
    /// <param name="entityLogicalName">The logical name of the entity.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A tuple of (Min, Max) DateTime values, or (null, null) if not available.</returns>
    Task<(DateTime? Min, DateTime? Max)> GetMinMaxCreatedOnAsync(
        string entityLogicalName,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult<(DateTime?, DateTime?)>((null, null));
    }
}
