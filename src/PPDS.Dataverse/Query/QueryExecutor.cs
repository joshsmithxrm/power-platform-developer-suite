using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security;
using System.ServiceModel;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Query.Execution;

namespace PPDS.Dataverse.Query;

/// <summary>
/// Executes FetchXML queries against Dataverse using the connection pool.
/// </summary>
internal class QueryExecutor : IQueryExecutor
{
    /// <summary>
    /// Backstop validator for Dataverse entity logical names: lowercase letter start,
    /// followed by lowercase letters/digits/underscores. Applied before any FetchXML
    /// string interpolation as defense-in-depth (primary defense is SecurityElement.Escape).
    /// </summary>
    private static readonly Regex EntityLogicalNameRegex = new(
        "^[a-z][a-z0-9_]*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// The most rows Dataverse returns in one page of a FetchXML query.
    /// </summary>
    private const int MaxPageSize = 5000;

    private readonly IDataverseConnectionPool _connectionPool;
    private readonly ILogger<QueryExecutor>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="QueryExecutor"/> class.
    /// </summary>
    /// <param name="connectionPool">The connection pool.</param>
    /// <param name="logger">Optional logger.</param>
    public QueryExecutor(
        IDataverseConnectionPool connectionPool,
        ILogger<QueryExecutor>? logger = null)
    {
        _connectionPool = connectionPool ?? throw new ArgumentNullException(nameof(connectionPool));
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<QueryResult> ExecuteFetchXmlAsync(
        string fetchXml,
        int? pageNumber = null,
        string? pagingCookie = null,
        bool includeCount = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fetchXml);

        var stopwatch = Stopwatch.StartNew();

        // Parse the FetchXML to extract metadata and apply paging
        var fetchDoc = XDocument.Parse(fetchXml);
        var fetchElement = fetchDoc.Root
            ?? throw new ArgumentException("Invalid FetchXML: missing root element", nameof(fetchXml));

        var entityElement = fetchElement.Element("entity")
            ?? throw new ArgumentException("Invalid FetchXML: missing entity element", nameof(fetchXml));

        var entityLogicalName = entityElement.Attribute("name")?.Value
            ?? throw new ArgumentException("Invalid FetchXML: entity missing name attribute", nameof(fetchXml));

        var isAggregate = string.Equals(fetchElement.Attribute("aggregate")?.Value, "true", StringComparison.OrdinalIgnoreCase);

        // Extract column metadata before execution
        NameJoinedTables(entityElement, isAggregate);
        var columns = ExtractColumns(entityElement, isAggregate);

        // Resolve top/page conflict: Dataverse rejects FetchXML with both top and page attributes.
        // If top is present and we're about to add paging, convert top to count.
        var topAttr = fetchElement.Attribute("top");
        if (topAttr != null && (pageNumber.HasValue || !string.IsNullOrEmpty(pagingCookie)))
        {
            if (int.TryParse(topAttr.Value, out var topInt))
            {
                topAttr.Remove();
                fetchElement.SetAttributeValue("count", Math.Min(topInt, 5000).ToString());
            }
        }

        // Apply paging if specified
        var effectivePageNumber = pageNumber ?? 1;
        var (cookieLeftOut, pageAsked, cookieWorks) = await LeaveCookieOutAsync(fetchElement, pageNumber, pagingCookie, cancellationToken).ConfigureAwait(false);
        if (cookieLeftOut != null)
        {
            pagingCookie = null;
        }

        if (pageNumber.HasValue || !string.IsNullOrEmpty(pagingCookie))
        {
            fetchElement.SetAttributeValue("page", effectivePageNumber.ToString());
            if (!string.IsNullOrEmpty(pagingCookie))
            {
                fetchElement.SetAttributeValue("paging-cookie", pagingCookie);
            }
        }

        // Add return-total-count if requested
        if (includeCount)
        {
            fetchElement.SetAttributeValue("returntotalrecordcount", "true");
        }

        var modifiedFetchXml = fetchDoc.ToString(SaveOptions.DisableFormatting);

        _logger?.LogDebug("Executing FetchXML query for entity {Entity}, page {Page}",
            entityLogicalName, effectivePageNumber);

        // Execute the query
        await using var client = await _connectionPool.GetClientAsync(cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var fetchExpression = new FetchExpression(modifiedFetchXml);
        EntityCollection entityCollection;
        try
        {
            entityCollection = await client.RetrieveMultipleAsync(fetchExpression, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (FaultException<OrganizationServiceFault> fault) when (cookieLeftOut != null && pageAsked > 1)
        {
            throw PageWithoutCookieRefused(entityLogicalName, pageAsked, cookieLeftOut, fault);
        }

        stopwatch.Stop();

        var moreRecords = MoreRowsWhenPagedByNumber(fetchElement, entityLogicalName, pageAsked, cookieWorks, entityCollection);

        // Map results
        var records = MapRecords(entityCollection, columns, entityElement);
        AddColumnsFromRecords(columns, records, entityElement);

        _logger?.LogInformation("Query returned {Count} records in {ElapsedMs}ms (moreRecords: {MoreRecords})",
            entityCollection.Entities.Count, stopwatch.ElapsedMilliseconds, entityCollection.MoreRecords);

        return new QueryResult
        {
            EntityLogicalName = entityLogicalName,
            Columns = columns,
            Records = records,
            Count = records.Count,
            TotalCount = entityCollection.TotalRecordCount > 0 ? entityCollection.TotalRecordCount : null,
            MoreRecords = moreRecords,
            // No cookie for a query that is read without one: a caller that sees none pages by the number, and the
            // checks for a distinct query without an order, which rely on there being none, apply.
            PagingCookie = cookieLeftOut != null ? null : entityCollection.PagingCookie,
            PageNumber = effectivePageNumber,
            ExecutionTimeMs = stopwatch.ElapsedMilliseconds,
            ExecutedFetchXml = modifiedFetchXml,
            IsAggregate = isAggregate,
            PagedByNumberOnly = cookieLeftOut != null
        };
    }

    /// <inheritdoc />
    public async Task<QueryResult> ExecuteFetchXmlAsync(
        string fetchXml,
        int? pageNumber,
        string? pagingCookie,
        bool includeCount,
        QueryExecutionOptions? executionOptions,
        CancellationToken cancellationToken = default)
    {
        // When no execution options are active, delegate to the standard path
        if (executionOptions is not { BypassPlugins: true } and not { BypassFlows: true })
        {
            return await ExecuteFetchXmlAsync(fetchXml, pageNumber, pagingCookie, includeCount, cancellationToken)
                .ConfigureAwait(false);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(fetchXml);

        var stopwatch = Stopwatch.StartNew();

        // Parse the FetchXML to extract metadata and apply paging
        var fetchDoc = XDocument.Parse(fetchXml);
        var fetchElement = fetchDoc.Root
            ?? throw new ArgumentException("Invalid FetchXML: missing root element", nameof(fetchXml));

        var entityElement = fetchElement.Element("entity")
            ?? throw new ArgumentException("Invalid FetchXML: missing entity element", nameof(fetchXml));

        var entityLogicalName = entityElement.Attribute("name")?.Value
            ?? throw new ArgumentException("Invalid FetchXML: entity missing name attribute", nameof(fetchXml));

        var isAggregate = string.Equals(fetchElement.Attribute("aggregate")?.Value, "true", StringComparison.OrdinalIgnoreCase);

        NameJoinedTables(entityElement, isAggregate);
        var columns = ExtractColumns(entityElement, isAggregate);

        // Resolve top/page conflict
        var topAttr = fetchElement.Attribute("top");
        if (topAttr != null && (pageNumber.HasValue || !string.IsNullOrEmpty(pagingCookie)))
        {
            if (int.TryParse(topAttr.Value, out var topInt))
            {
                topAttr.Remove();
                fetchElement.SetAttributeValue("count", Math.Min(topInt, 5000).ToString());
            }
        }

        // Apply paging if specified
        var effectivePageNumber = pageNumber ?? 1;
        var (cookieLeftOut, pageAsked, cookieWorks) = await LeaveCookieOutAsync(fetchElement, pageNumber, pagingCookie, cancellationToken).ConfigureAwait(false);
        if (cookieLeftOut != null)
        {
            pagingCookie = null;
        }

        if (pageNumber.HasValue || !string.IsNullOrEmpty(pagingCookie))
        {
            fetchElement.SetAttributeValue("page", effectivePageNumber.ToString());
            if (!string.IsNullOrEmpty(pagingCookie))
            {
                fetchElement.SetAttributeValue("paging-cookie", pagingCookie);
            }
        }

        if (includeCount)
        {
            fetchElement.SetAttributeValue("returntotalrecordcount", "true");
        }

        var modifiedFetchXml = fetchDoc.ToString(SaveOptions.DisableFormatting);

        _logger?.LogDebug("Executing FetchXML with execution options for entity {Entity}, page {Page} (BypassPlugins={BypassPlugins}, BypassFlows={BypassFlows})",
            entityLogicalName, effectivePageNumber, executionOptions.BypassPlugins, executionOptions.BypassFlows);

        // Execute via RetrieveMultipleRequest to attach bypass parameters
        await using var client = await _connectionPool.GetClientAsync(cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var request = new RetrieveMultipleRequest
        {
            Query = new FetchExpression(modifiedFetchXml)
        };

        if (executionOptions.BypassPlugins)
        {
            request.Parameters["BypassCustomPluginExecution"] = true;
        }

        if (executionOptions.BypassFlows)
        {
            request.Parameters["SuppressCallbackRegistrationExpanderJob"] = true;
        }

        EntityCollection entityCollection;
        try
        {
            entityCollection = ((RetrieveMultipleResponse)await client.ExecuteAsync(request, cancellationToken)
                .ConfigureAwait(false)).EntityCollection;
        }
        catch (FaultException<OrganizationServiceFault> fault) when (cookieLeftOut != null && pageAsked > 1)
        {
            throw PageWithoutCookieRefused(entityLogicalName, pageAsked, cookieLeftOut, fault);
        }

        stopwatch.Stop();

        var moreRecords = MoreRowsWhenPagedByNumber(fetchElement, entityLogicalName, pageAsked, cookieWorks, entityCollection);

        // Map results (same logic as base method)
        var records = MapRecords(entityCollection, columns, entityElement);
        AddColumnsFromRecords(columns, records, entityElement);

        _logger?.LogInformation("Query returned {Count} records in {ElapsedMs}ms (moreRecords: {MoreRecords})",
            entityCollection.Entities.Count, stopwatch.ElapsedMilliseconds, entityCollection.MoreRecords);

        return new QueryResult
        {
            EntityLogicalName = entityLogicalName,
            Columns = columns,
            Records = records,
            Count = records.Count,
            TotalCount = entityCollection.TotalRecordCount > 0 ? entityCollection.TotalRecordCount : null,
            MoreRecords = moreRecords,
            // No cookie for a query that is read without one: a caller that sees none pages by the number, and the
            // checks for a distinct query without an order, which rely on there being none, apply.
            PagingCookie = cookieLeftOut != null ? null : entityCollection.PagingCookie,
            PageNumber = effectivePageNumber,
            ExecutionTimeMs = stopwatch.ElapsedMilliseconds,
            ExecutedFetchXml = modifiedFetchXml,
            IsAggregate = isAggregate,
            PagedByNumberOnly = cookieLeftOut != null
        };
    }

    /// <inheritdoc />
    public Task<QueryResult> ExecuteFetchXmlAllPagesAsync(
        string fetchXml,
        int? maxRecords = null,
        CancellationToken cancellationToken = default)
        => ExecuteFetchXmlAllPagesAsync(fetchXml, maxRecords, executionOptions: null, cancellationToken);

    /// <inheritdoc />
    public async Task<QueryResult> ExecuteFetchXmlAllPagesAsync(
        string fetchXml,
        int? maxRecords,
        QueryExecutionOptions? executionOptions,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fetchXml);
        if (maxRecords is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxRecords), maxRecords, "maxRecords must be greater than zero, or null to read every page.");
        }

        // A query with top is its own limit. Up to one page (5000 rows), send it once, unpaged, as written.
        // Above that the server returns one page of 5000 and says more exist, so read it in pages
        // (ExecuteFetchXmlAsync rewrites top as a 5000-row page size) and trim to top below.
        // A top that is not a whole number is sent once as written and the server's answer is reported.
        var fetchDocument = XDocument.Parse(fetchXml);
        var topAttribute = fetchDocument.Root?.Attribute("top");
        int? top = topAttribute != null && int.TryParse(topAttribute.Value, out var parsedTop) ? parsedTop : null;
        var sendOnce = topAttribute != null && (top is null || top <= MaxPageSize);

        // The read starts at page 1, so a paging cookie left in the query from an earlier read must not be sent: it
        // could start the read partway through, and the result would still be reported as complete.
        if (!sendOnce && fetchDocument.Root?.Attribute("paging-cookie") is { } leftoverCookie)
        {
            leftoverCookie.Remove();
            fetchXml = fetchDocument.ToString(SaveOptions.DisableFormatting);
        }

        // The most rows to return: the caller's cap, or top when that is lower.
        var limit = top.HasValue && (!maxRecords.HasValue || top.Value < maxRecords.Value) ? top : maxRecords;

        var allRecords = new List<IReadOnlyDictionary<string, QueryValue>>();
        IReadOnlyList<QueryColumn>? columns = null;
        var columnNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var laterPageAddsColumns = false;
        var seenCookies = new HashSet<string>(StringComparer.Ordinal);
        string? entityLogicalName = null;
        var isAggregate = false;
        string? executedFetchXml = null;
        var stopwatch = Stopwatch.StartNew();

        int? pageNumber = sendOnce ? null : 1;
        string? pagingCookie = null;
        QueryResult lastPage;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            lastPage = await ExecuteFetchXmlAsync(
                fetchXml,
                pageNumber,
                pagingCookie,
                includeCount: false,
                executionOptions,
                cancellationToken
            ).ConfigureAwait(false);

            // Columns named in the query are the same on every page. Columns inferred from the rows are not: Dataverse
            // omits empty values, so a column can first appear on a later page.
            var isFirstPage = columns is null;
            columns ??= lastPage.Columns;
            foreach (var column in lastPage.Columns)
            {
                laterPageAddsColumns |= columnNames.Add(column.EffectiveName) && !isFirstPage;
            }

            entityLogicalName ??= lastPage.EntityLogicalName;
            isAggregate = lastPage.IsAggregate;
            executedFetchXml ??= lastPage.ExecutedFetchXml;

            allRecords.AddRange(lastPage.Records);

            if (sendOnce || !lastPage.MoreRecords)
            {
                break;
            }

            // A page that says more rows follow must make progress; otherwise a read with no cap
            // would never end, or would collect the same rows again until memory runs out. Checked
            // before the cap: a page that repeats rows must not fill the result up to it.
            if (lastPage.Records.Count == 0)
            {
                throw new QueryExecutionException(
                    QueryErrorCode.ExecutionFailed,
                    $"Paging stopped: page {pageNumber} of the {entityLogicalName} query returned no rows but reported that more rows follow.");
            }

            // Not when the cookie is left out anyway: it is not sent, so what it holds cannot repeat a page.
            if (!lastPage.PagedByNumberOnly && !string.IsNullOrEmpty(lastPage.PagingCookie) && !seenCookies.Add(lastPage.PagingCookie))
            {
                throw new QueryExecutionException(
                    QueryErrorCode.ExecutionFailed,
                    $"Paging stopped: page {pageNumber} of the {entityLogicalName} query returned the same paging cookie as an earlier page, so the next page would repeat rows.");
            }

            // Stop at the cap: Dataverse pages hold up to 5000 rows, so a caller asking for 100
            // would otherwise receive the whole first page. The overshoot is trimmed below.
            if (allRecords.Count >= limit)
            {
                break;
            }

            // Dataverse sends no cookie for distinct and grouped queries, and then reads the next page by its number
            // alone. Without an order, such pages were seen to repeat rows and miss others, with the right total (#2413).
            if (string.IsNullOrEmpty(lastPage.PagingCookie)
                && (IsTrue(fetchDocument.Root?.Attribute("distinct")) || IsTrue(fetchDocument.Root?.Attribute("aggregate")))
                // In the query as it was sent: an order that was added for a link counts.
                && XDocument.Parse(lastPage.ExecutedFetchXml ?? fetchXml).Descendants("order").FirstOrDefault() == null)
            {
                throw new QueryExecutionException(
                    QueryErrorCode.ExecutionFailed,
                    $"The {entityLogicalName} query has more than one page of rows. A distinct or grouped query needs an order for that: without one, rows can come twice or be missing. {OrderToAdd(fetchDocument)}");
            }

            pagingCookie = lastPage.PagingCookie;
            pageNumber++;
        }

        if (laterPageAddsColumns)
        {
            // The query as it was sent, because that names every joined table.
            var entityElement = XDocument.Parse(executedFetchXml!).Root!.Element("entity")!;
            var allColumns = ExtractColumns(entityElement, isAggregate);
            AddColumnsFromRecords(allColumns, allRecords, entityElement);
            columns = allColumns;
        }

        // Trim to the cap or top when the last page overshot it.
        var trimmed = false;
        if (limit.HasValue && allRecords.Count > limit.Value)
        {
            allRecords = allRecords.Take(limit.Value).ToList();
            trimmed = true;
        }

        // Never report a short read as complete (Constitution I4). A top query is complete once it holds
        // top rows; short of that, rows remain if any were dropped or the server says more exist.
        var moreRecords = (!top.HasValue || allRecords.Count < top.Value) && (trimmed || lastPage.MoreRecords);

        stopwatch.Stop();

        return new QueryResult
        {
            EntityLogicalName = entityLogicalName ?? "",
            Columns = columns ?? [],
            Records = allRecords,
            Count = allRecords.Count,
            TotalCount = null,
            MoreRecords = moreRecords,
            // The last page's cookie continues the read only if none of its rows were dropped, and never
            // for a top query: continuing page by page would not stop at top. An empty cookie is no cookie.
            PagingCookie = moreRecords && !trimmed && topAttribute == null && !string.IsNullOrEmpty(lastPage.PagingCookie)
                ? lastPage.PagingCookie
                : null,
            PageNumber = pageNumber ?? 1,
            ExecutionTimeMs = stopwatch.ElapsedMilliseconds,
            ExecutedFetchXml = executedFetchXml,
            IsAggregate = isAggregate
        };
    }

    /// <inheritdoc />
    public async Task<long?> GetTotalRecordCountAsync(
        string entityLogicalName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityLogicalName);

        await using var client = await _connectionPool.GetClientAsync(
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var request = new RetrieveTotalRecordCountRequest
        {
            EntityNames = new[] { entityLogicalName }
        };

        var response = (RetrieveTotalRecordCountResponse)await client.ExecuteAsync(
            request, cancellationToken).ConfigureAwait(false);

        if (response.EntityRecordCountCollection != null
            && response.EntityRecordCountCollection.TryGetValue(entityLogicalName, out var count))
        {
            return count;
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<(DateTime? Min, DateTime? Max)> GetMinMaxCreatedOnAsync(
        string entityLogicalName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityLogicalName);

        // Backstop validation: reject anything that does not match a valid Dataverse
        // logical name. SecurityElement.Escape below is the primary defense against
        // FetchXML injection; this regex catches obviously malformed input first.
        if (!EntityLogicalNameRegex.IsMatch(entityLogicalName))
        {
            throw new ArgumentException(
                $"'{entityLogicalName}' is not a valid Dataverse entity logical name. " +
                "Expected lowercase letter start followed by lowercase letters, digits, or underscores.",
                nameof(entityLogicalName));
        }

        // Defense-in-depth: escape any XML-sensitive characters before interpolating into
        // a FetchXML string literal, even though the regex above already rejects them.
        var safeEntityName = SecurityElement.Escape(entityLogicalName);

        // Use sorted top-1 queries instead of aggregate MIN/MAX to avoid the
        // Dataverse 50K AggregateQueryRecordLimit. Two simple queries with
        // ascending/descending sort on the indexed createdon column are fast
        // and never hit the aggregate limit.
        var minFetchXml = $"<fetch top='1'><entity name='{safeEntityName}'>" +
            "<attribute name='createdon' />" +
            "<order attribute='createdon' descending='false' />" +
            "</entity></fetch>";

        var maxFetchXml = $"<fetch top='1'><entity name='{safeEntityName}'>" +
            "<attribute name='createdon' />" +
            "<order attribute='createdon' descending='true' />" +
            "</entity></fetch>";

        var minTask = ExecuteFetchXmlAsync(minFetchXml, cancellationToken: cancellationToken);
        var maxTask = ExecuteFetchXmlAsync(maxFetchXml, cancellationToken: cancellationToken);
        await Task.WhenAll(minTask, maxTask).ConfigureAwait(false);

        var minResult = await minTask.ConfigureAwait(false);
        var maxResult = await maxTask.ConfigureAwait(false);

        DateTime? min = null, max = null;
        if (minResult.Records.Count > 0)
        {
            var row = minResult.Records[0];
            if (row.TryGetValue("createdon", out var minVal) && minVal.Value is DateTime minDt)
                min = minDt;
        }

        if (maxResult.Records.Count > 0)
        {
            var row = maxResult.Records[0];
            if (row.TryGetValue("createdon", out var maxVal) && maxVal.Value is DateTime maxDt)
                max = maxDt;
        }

        return (min, max);
    }

    /// <summary>
    /// Names the element that orders the rows: by a column, or by the alias of a grouped column. Rows that are equal in
    /// one column still have no order between them, so the other columns need one too.
    /// </summary>
    private static string OrderToAdd(XDocument fetch)
    {
        var isAggregate = IsTrue(fetch.Root?.Attribute("aggregate"));
        var columns = fetch.Descendants("attribute").Where(a => !isAggregate || IsTrue(a.Attribute("groupby"))).ToList();
        // Dataverse refuses an order on a column that holds a table's name, such as returnedtypecode.
        var column = columns.FirstOrDefault(a => a.Attribute("name")?.Value.EndsWith("typecode", StringComparison.OrdinalIgnoreCase) != true)
            ?? columns.FirstOrDefault();
        var by = isAggregate ? "alias" : "attribute";
        var name = column?.Attribute(isAggregate ? "alias" : "name")?.Value;

        var add = name is null
            ? $"Add <order {by}=\"...\" /> to the FetchXML for each column."
            : $"Add <order {by}=\"{name}\" /> after <attribute name=\"{column!.Attribute("name")?.Value}\" ... /> in the FetchXML, and one for each other column that rows with the same '{name}' can differ in.";

        return int.TryParse(fetch.Root?.Attribute("count")?.Value, out var pageSize) && pageSize < 5000
            ? $"{add} Or remove count=\"{pageSize}\", if all the rows fit on one page of 5,000."
            : add;
    }

    /// <summary>
    /// Says why a page after the first must be read by its number alone, or null when the cookie can be sent; then
    /// the cookie written in the query is removed too, and the caller drops the one it was given.
    /// Dataverse sorts a choice column by its labels, and <c>useraworderby</c> by its numbers, but the cookie holds
    /// the number of a value that has no label. Paged with the cookie, such a query loses rows between the pages and
    /// still says that no more follow: 22,301 of 26,771 solution components sorted by component type. A second
    /// order by the id does not help. Read by the page number, every row comes back.
    /// </summary>
    private async Task<(string? Reason, int Page, bool CookieWorks)> LeaveCookieOutAsync(
        XElement fetchElement, int? pageNumber, string? pagingCookie, CancellationToken cancellationToken)
    {
        // What would be sent: the caller's page and cookie, or else those written in the query.
        var writtenCookie = fetchElement.Attribute("paging-cookie");
        var page = pageNumber
            ?? (string.IsNullOrEmpty(pagingCookie) && int.TryParse(fetchElement.Attribute("page")?.Value, out var written) ? written : 1);

        // A query that links to several rows is read by the page number on every page, the first included: a cookie
        // of an earlier version, given or written, would start the loss again.
        var reason = await OrderLinkedRowsAsync(fetchElement, page, cancellationToken).ConfigureAwait(false);
        var cookieWorks = false;
        if (reason is null && page > 1)
        {
            // The first page starts at the top either way. A later page is checked also when no cookie came with it:
            // the result of such a query carries none, so that is how its next page is asked for.
            reason = await CookieLosesRowsAsync(fetchElement, cancellationToken).ConfigureAwait(false);

            // Dataverse gives a cookie for such a query, and for one that is read with its cookie.
            cookieWorks = reason != null || !string.IsNullOrEmpty(pagingCookie) || writtenCookie != null;
        }

        if (reason != null)
        {
            writtenCookie?.Remove();
        }

        return (reason, page, cookieWorks);
    }

    /// <summary>The most rows that Dataverse reads of a query that it pages by the page number alone.</summary>
    private const int RowsByPageNumber = 50_000;

    /// <summary>
    /// Whether more rows may follow the page. Dataverse reads at most 50,000 rows of a query that is sorted by a
    /// column of a linked table, for which it gives no paging cookie: the page that holds the 50,000th row says
    /// that no more follow, and the next page is empty (seen: 50,000 of 56,278 solutions with their components, no
    /// error, also for components with their solution sorted by a column of the solution). That is every query to
    /// which the linked rows' id was added as an order. A result of exactly 50,000 rows looks the same, so the page that reaches that row reports that more
    /// may follow, and the empty page after it is an error and not the end of the result.
    /// </summary>
    /// <remarks>
    /// Not for a query without such an order, also where it is read by the page number: sorted by a choice column, or
    /// distinct and sorted by its own id, all 56,278 rows came in 12 pages.
    /// </remarks>
    private static bool MoreRowsWhenPagedByNumber(XElement fetchElement, string table, int page, bool cookieWorks, EntityCollection rows)
    {
        if (rows.MoreRecords || page <= 1 || cookieWorks || !string.IsNullOrEmpty(rows.PagingCookie) || !IsSortedByALink(fetchElement))
        {
            return rows.MoreRecords;
        }

        // Rows before this page. A query without count gets 5,000 a page.
        var pageSize = int.TryParse(fetchElement.Attribute("count")?.Value, out var count) && count > 0 ? count : MaxPageSize;
        var before = (long)(page - 1) * pageSize;
        if (rows.Entities.Count > 0)
        {
            return before + rows.Entities.Count >= RowsByPageNumber;
        }

        if (before < RowsByPageNumber)
        {
            return false;
        }

        throw new QueryExecutionException(
            QueryErrorCode.ExecutionFailed,
            $"Page {page} of the {table} query starts after row 50,000 and came back empty. Dataverse reads at most 50,000 rows of a query that is " +
            "sorted by a column of a linked table, and a query that links to several rows of another table is always sorted by the linked rows' id. " +
            "So rows after the 50,000th may be missing from what was read, without a sign from Dataverse. To read all rows, start the query from " +
            "the linked table and sort by its own columns only, or narrow the query with a filter so that it returns fewer than 50,000 rows.");
    }

    /// <summary>Whether an order of the query belongs to a link: it stands in one, or names one from the main table.</summary>
    private static bool IsSortedByALink(XElement fetchElement)
        => fetchElement.Descendants("order").Any(order => order.Parent?.Name.LocalName == "link-entity" || order.Attribute("entityname") != null);

    private async Task<string?> CookieLosesRowsAsync(XElement fetchElement, CancellationToken cancellationToken)
    {
        if (IsTrue(fetchElement.Attribute("useraworderby")))
        {
            return "the query uses useraworderby";
        }

        if (IsTrue(fetchElement.Attribute("aggregate")))
        {
            return null; // grouped rows are ordered by their aliases and get no cookie
        }

        foreach (var order in fetchElement.Descendants("order"))
        {
            var column = order.Attribute("attribute")?.Value;
            if (string.IsNullOrWhiteSpace(column))
            {
                continue;
            }

            // An order on the main table can name a joined one by its alias.
            var owner = order.Parent;
            if (order.Attribute("entityname")?.Value.Trim() is { Length: > 0 } alias)
            {
                owner = fetchElement.Descendants("link-entity").FirstOrDefault(link =>
                    string.Equals(link.Attribute("alias")?.Value.Trim(), alias, StringComparison.OrdinalIgnoreCase));
                if (owner is null)
                {
                    return $"it cannot be told which table the order by {column.Trim()} of '{alias}' means";
                }
            }

            var table = owner?.Attribute("name")?.Value;
            if (string.IsNullOrWhiteSpace(table))
            {
                continue;
            }

            switch (await IsChoiceColumnAsync(table.Trim(), column.Trim(), cancellationToken).ConfigureAwait(false))
            {
                case true:
                    return $"the query sorts by the choice column {column.Trim()} of {table.Trim()}";
                case null:
                    return $"Dataverse did not say whether the column {column.Trim()} of {table.Trim()}, which the query sorts by, is a choice";
            }
        }

        return null;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _choiceColumns = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the column is a choice, a status or a status reason; null when Dataverse refuses to say. Then the caller
    /// must not trust the cookie. Asked once for each column that it answers for.
    /// </summary>
    private async Task<bool?> IsChoiceColumnAsync(string table, string column, CancellationToken cancellationToken)
    {
        var key = table + "." + column;
        if (_choiceColumns.TryGetValue(key, out var known))
        {
            return known;
        }

        bool isChoice;
        try
        {
            await using var client = await _connectionPool.GetClientAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            var response = (RetrieveAttributeResponse)await client.ExecuteAsync(
                // Logical names are lower case; FetchXML is read without regard to case, a metadata request is not.
                new RetrieveAttributeRequest { EntityLogicalName = table.ToLowerInvariant(), LogicalName = column.ToLowerInvariant() }, cancellationToken)
                .ConfigureAwait(false);
            isChoice = response.AttributeMetadata is PicklistAttributeMetadata or StateAttributeMetadata or StatusAttributeMetadata;
        }
        catch (FaultException<OrganizationServiceFault>)
        {
            return null; // a missing right, or no such column: not knowing is no reason to send the cookie
        }

        _choiceColumns[key] = isChoice;
        return isChoice;
    }

    /// <summary>
    /// Adds, as the last order inside each link that can give several rows for one row of its parent, the id of the
    /// linked rows, and says why such a query is read without the paging cookie; null for every other query.
    /// Without the order Dataverse loses rows of such a query between the pages and still says that no more follow,
    /// whatever the order: 5,000 of 26,769 for solutions with their components, 23,935 of 25,650 for messages with
    /// their steps. With it, Dataverse gives no paging cookie, reads the pages by their number, and every row comes
    /// exactly once. The order has to be there from the first page on. It goes after the orders that the query has
    /// in that link. Where the query has an order in a later or deeper link, which the added id would overrule,
    /// every order of a link goes to the main table instead, named by its link, and the ids follow them there.
    /// The id of the main table is never added: it changes nothing, and it would come before the orders of every link.
    /// </summary>
    /// <remarks>
    /// <para>A <c>distinct</c> query is read without the cookie too, with which it loses rows when the ids are among
    /// its columns (23,935 of 25,650). It gets the order only for a link that returns its id.</para>
    /// <para>Left as they are, because they are complete and the added order is refused: grouped queries, links of a
    /// type other than inner, outer and natural (<c>exists</c>, <c>in</c>, <c>any</c>, <c>matchfirstrowusingcrossapply</c>
    /// and the like) with everything below them, and a link to a single record, which is one that is joined by the
    /// id of the linked table.</para>
    /// <para>When Dataverse does not describe a linked table, the first page is sent as written, so that a query of
    /// one page works as before; a later page is refused.</para>
    /// </remarks>
    private async Task<string?> OrderLinkedRowsAsync(XElement fetchElement, int page, CancellationToken cancellationToken)
    {
        if (IsTrue(fetchElement.Attribute("aggregate")))
        {
            return null;
        }

        var toMany = new List<(XElement Link, string Table, string Id)>();
        foreach (var link in fetchElement.Descendants("link-entity"))
        {
            // Dataverse refuses an order inside an exists link, also on a link nested in it.
            if (!link.AncestorsAndSelf("link-entity").All(GivesRows))
            {
                continue;
            }

            var table = link.Attribute("name")?.Value.Trim();
            if (string.IsNullOrEmpty(table))
            {
                continue; // not a link that Dataverse accepts; its answer says so
            }

            var (id, refusal) = await PrimaryIdAsync(table, cancellationToken).ConfigureAwait(false);
            if (id is null)
            {
                if (page <= 1)
                {
                    return null;
                }

                throw new QueryExecutionException(
                    QueryErrorCode.ExecutionFailed,
                    $"{refusal} Without its id column the rows of a query with such a link cannot be read completely over several pages, so page {page} was not read.");
            }

            // Without from, Dataverse joins by the linked table's id (seen), so that is a link to a single record too.
            var joinedBy = link.Attribute("from")?.Value.Trim();
            if (!string.IsNullOrEmpty(joinedBy) && !id.Equals(joinedBy, StringComparison.OrdinalIgnoreCase))
            {
                toMany.Add((link, table, id));
            }
        }

        if (toMany.Count == 0)
        {
            return null;
        }

        // A distinct query takes the order only where the id is among the link's columns: there it loses rows without
        // it, also by the page number (25,611 different rows of 25,650 at 500 a page). Where it is not, the order
        // would add the id to what makes rows different (25,650 rows instead of 2,688).
        var distinct = IsTrue(fetchElement.Attribute("distinct"));
        var toOrder = toMany
            .Where(link => !IsOrderedBy(fetchElement, link.Link, link.Id) && (!distinct || Selects(link.Link, link.Id)))
            .ToList();

        // Dataverse sorts by the orders of the main table, then by those of each link in the order of the document.
        // An id added to a link would so come before an order that the query has in a later or deeper link, and
        // overrule it (seen: 401 breaks in assembly > type > step sorted by the step's rank).
        var links = fetchElement.Descendants("link-entity").ToList();
        var overrules = toOrder.Any(added =>
            links.Skip(links.IndexOf(added.Link) + 1).Any(later => later.Elements("order").Any()));
        if (!overrules)
        {
            foreach (var (link, _, id) in toOrder)
            {
                link.Add(new XElement("order", new XAttribute("attribute", id)));
            }
        }
        else if (fetchElement.Element("entity") is { } entity)
        {
            // Then every order goes to the main table, named by its link's alias: the query's own in the sequence
            // that Dataverse uses, and the ids after them.
            foreach (var link in links.Where(link => link.AncestorsAndSelf("link-entity").All(GivesRows)))
            {
                foreach (var order in link.Elements("order").Where(order => order.Attribute("entityname") is null).ToList())
                {
                    order.Remove();
                    order.SetAttributeValue("entityname", AliasOf(entity, link));
                    entity.Add(order);
                }
            }

            foreach (var (link, _, id) in toOrder)
            {
                entity.Add(new XElement("order", new XAttribute("entityname", AliasOf(entity, link)), new XAttribute("attribute", id)));
            }
        }

        return distinct
            ? $"the query is distinct and links to several rows of {toMany[0].Table}"
            : $"the query links to several rows of {toMany[0].Table}";
    }

    /// <summary>Whether the link returns that column: named, or with all of its columns.</summary>
    private static bool Selects(XElement link, string column)
        => link.Element("all-attributes") != null
            || link.Elements("attribute").Any(a => string.Equals(a.Attribute("name")?.Value.Trim(), column, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The name for the link in an order of the main table: its alias, or without one its table. Where the table names
    /// more than one link, it gets the alias that Dataverse would make up for it, as in <see cref="NameJoinedTables"/>.
    /// </summary>
    private static string AliasOf(XElement entityElement, XElement link)
    {
        if (link.Attribute("alias")?.Value is { Length: > 0 } alias)
        {
            return alias;
        }

        // A link without an alias is named by its table, as long as that names one link only. Giving it an alias
        // would break an order or a condition of the query that names it by its table.
        var table = link.Attribute("name")?.Value.Trim() ?? "";
        var sameTable = entityElement.Descendants("link-entity")
            .Count(other => string.Equals(other.Attribute("name")?.Value.Trim(), table, StringComparison.OrdinalIgnoreCase));
        if (sameTable == 1 && !string.Equals(entityElement.Attribute("name")?.Value.Trim(), table, StringComparison.OrdinalIgnoreCase))
        {
            return table;
        }

        var joined = JoinedTables(entityElement).ToList();
        var used = joined.Select(other => other.Attribute("alias")?.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var number = joined.IndexOf(link) + 1;
        while (!used.Add($"{link.Attribute("name")?.Value}{number}"))
        {
            number++;
        }

        alias = $"{link.Attribute("name")?.Value}{number}";
        link.SetAttributeValue("alias", alias);
        return alias;
    }

    private static bool GivesRows(XElement link)
        => link.Attribute("link-type")?.Value.Trim() is not { Length: > 0 } type
            || type.Equals("inner", StringComparison.OrdinalIgnoreCase)
            || type.Equals("outer", StringComparison.OrdinalIgnoreCase)
            || type.Equals("natural", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the query orders the link's rows by that column, inside the link or from the main table by the link's alias.</summary>
    private static bool IsOrderedBy(XElement fetchElement, XElement link, string column)
    {
        static bool Names(XElement order, string column)
            => string.Equals(order.Attribute("attribute")?.Value.Trim(), column, StringComparison.OrdinalIgnoreCase);

        if (link.Elements("order").Any(order => order.Attribute("entityname") is null && Names(order, column)))
        {
            return true;
        }

        // An order of the main table names a link by its alias or by its table (seen: Dataverse refuses the id a
        // second time for either). The table counts also when the link has an alias, because a link that returns
        // columns has been given one by now, which the query as written did not have.
        var alias = link.Attribute("alias")?.Value.Trim();
        var table = link.Attribute("name")?.Value.Trim();
        return (fetchElement.Element("entity")?.Elements("order") ?? []).Any(order =>
            order.Attribute("entityname")?.Value.Trim() is { Length: > 0 } named
            && (named.Equals(alias, StringComparison.OrdinalIgnoreCase) || named.Equals(table, StringComparison.OrdinalIgnoreCase))
            && Names(order, column));
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _primaryIds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The name of the table's id column, asked once for each table that has an answer; else why there is none.</summary>
    private async Task<(string? Id, string? Refusal)> PrimaryIdAsync(string table, CancellationToken cancellationToken)
    {
        if (_primaryIds.TryGetValue(table, out var known))
        {
            return (known, null);
        }

        try
        {
            await using var client = await _connectionPool.GetClientAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            var response = (RetrieveEntityResponse)await client.ExecuteAsync(
                // Logical names are lower case; FetchXML is read without regard to case, a metadata request is not.
                new RetrieveEntityRequest { LogicalName = table.ToLowerInvariant(), EntityFilters = EntityFilters.Entity }, cancellationToken)
                .ConfigureAwait(false);
            var id = response.EntityMetadata.PrimaryIdAttribute;
            if (string.IsNullOrEmpty(id))
            {
                return (null, $"Dataverse names no id column for the table {table} that the query links to.");
            }

            _primaryIds[table] = id;
            return (id, null);
        }
        catch (FaultException<OrganizationServiceFault> fault)
        {
            return (null, $"Dataverse did not describe the table {table} that the query links to: {fault.Message}");
        }
    }

    private static QueryExecutionException PageWithoutCookieRefused(
        string table, int pageNumber, string reason, FaultException<OrganizationServiceFault> fault)
        => new(
            QueryErrorCode.ExecutionFailed,
            $"Dataverse refused page {pageNumber} of the {table} query: {fault.Message} The page was asked for by its number, without the paging cookie, " +
            $"because {reason}, and with the cookie Dataverse leaves rows out of such a query. The rows from page {pageNumber} on were not read. " +
            (reason.Contains("links to several rows", StringComparison.Ordinal)
                ? "Narrow the query with a filter, or write it from the side of the linked table."
                : "Sort by another column, or narrow the query with a filter."),
            fault);

    private static bool IsTrue(XAttribute? attribute)
        => attribute?.Value.Trim() is { } value && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Extracts column metadata from the FetchXML entity element.
    /// </summary>
    private static List<QueryColumn> ExtractColumns(
        XElement entityElement,
        bool isAggregate)
    {
        var columns = new List<QueryColumn>();

        // Check for all-attributes
        var hasAllAttributes = entityElement.Element("all-attributes") != null;

        if (hasAllAttributes)
        {
            // With all-attributes, we can't know columns until we get results
            // Return empty list; columns will be inferred from first record
            return columns;
        }

        // Process explicit attribute elements
        foreach (var attr in entityElement.Elements("attribute"))
        {
            var column = ParseAttributeElement(attr, null, null, isAggregate);
            if (column != null)
            {
                columns.Add(column);
            }
        }

        // Process link-entity elements recursively
        ProcessLinkEntities(entityElement, columns, isAggregate);

        return columns;
    }

    /// <summary>
    /// Gives a joined table without an alias one, because its columns come back as <c>alias.column</c>. Dataverse would
    /// make the alias up: the table's name and its place among the joined tables, as in <c>contact1</c>. This is the
    /// same alias, so a condition or an order that names it still works, and sending it means the values are found
    /// (#2456). A joined table that returns no such column is left as written, and so is a grouped query, where every
    /// column has an alias of its own.
    /// </summary>
    private static void NameJoinedTables(XElement entityElement, bool isAggregate)
    {
        if (isAggregate)
        {
            return;
        }

        // Links inside a filter return nothing and are not counted.
        var links = JoinedTables(entityElement).ToList();
        var used = links.Select(link => link.Attribute("alias")?.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < links.Count; i++)
        {
            var link = links[i];
            var returnsColumns = link.Element("all-attributes") != null
                || link.Elements("attribute").Any(a => string.IsNullOrEmpty(a.Attribute("alias")?.Value));

            if (!returnsColumns || !string.IsNullOrEmpty(link.Attribute("alias")?.Value))
            {
                continue;
            }

            var number = i + 1;
            while (!used.Add($"{link.Attribute("name")?.Value}{number}"))
            {
                number++;
            }

            link.SetAttributeValue("alias", $"{link.Attribute("name")?.Value}{number}");
        }
    }

    /// <summary>Every joined table, each before the tables joined to it, as Dataverse counts them.</summary>
    private static IEnumerable<XElement> JoinedTables(XElement parentElement)
        => parentElement.Elements("link-entity").SelectMany(link => JoinedTables(link).Prepend(link));

    /// <summary>The joined tables whose columns the query does not name, because it asks for all of them.</summary>
    private static List<XElement> TablesWithAllColumns(XElement entityElement)
        => JoinedTables(entityElement).Where(link => link.Element("all-attributes") != null).ToList();

    private static bool IsColumnOf(XElement link, string key)
        => key.StartsWith($"{link.Attribute("alias")?.Value}.", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Adds the columns that the query asks for with all-attributes, in the main table or in a joined one. They are known
    /// only from the records, and from all of them, because Dataverse omits empty values.
    /// </summary>
    private static void AddColumnsFromRecords(
        List<QueryColumn> columns,
        IReadOnlyList<IReadOnlyDictionary<string, QueryValue>> records,
        XElement entityElement)
    {
        var everything = columns.Count == 0;
        var links = everything ? [] : TablesWithAllColumns(entityElement);
        if (!everything && links.Count == 0)
        {
            return;
        }

        var keys = records.SelectMany(record => record.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
        keys.ExceptWith(columns.Select(column => column.EffectiveName).ToList());

        // Sort alphabetically for consistent output, but put common ID columns first
        foreach (var key in keys
            .OrderBy(k => k.EndsWith("id", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            var link = links.Find(l => IsColumnOf(l, key));
            if (link != null)
            {
                var alias = link.Attribute("alias")!.Value;
                columns.Add(new QueryColumn
                {
                    LogicalName = key[(alias.Length + 1)..],
                    LinkedEntityAlias = alias,
                    LinkedEntityName = link.Attribute("name")?.Value
                });
            }
            else if (everything)
            {
                columns.Add(new QueryColumn { LogicalName = key });
            }
        }
    }

    /// <summary>
    /// Recursively processes link-entity elements to extract their attributes.
    /// </summary>
    private static void ProcessLinkEntities(
        XElement parentElement,
        List<QueryColumn> columns,
        bool isAggregate)
    {
        foreach (var linkEntity in parentElement.Elements("link-entity"))
        {
            var linkAlias = linkEntity.Attribute("alias")?.Value;
            var linkName = linkEntity.Attribute("name")?.Value;

            // Only a joined table whose columns all have an alias of their own is still without one here.
            var effectiveAlias = string.IsNullOrEmpty(linkAlias) ? linkName : linkAlias;

            foreach (var attr in linkEntity.Elements("attribute"))
            {
                var column = ParseAttributeElement(attr, effectiveAlias, linkName, isAggregate);
                if (column != null)
                {
                    columns.Add(column);
                }
            }

            // Recurse into nested link-entities
            ProcessLinkEntities(linkEntity, columns, isAggregate);
        }
    }

    /// <summary>
    /// Parses an attribute element into a QueryColumn.
    /// </summary>
    private static QueryColumn? ParseAttributeElement(
        XElement attr,
        string? linkedEntityAlias,
        string? linkedEntityName,
        bool isAggregate)
    {
        var name = attr.Attribute("name")?.Value;
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        // Dataverse treats an empty alias as none.
        var alias = attr.Attribute("alias")?.Value is { Length: > 0 } given ? given : null;
        var aggregate = attr.Attribute("aggregate")?.Value;

        return new QueryColumn
        {
            LogicalName = name,
            Alias = alias,
            LinkedEntityAlias = linkedEntityAlias,
            LinkedEntityName = linkedEntityName,
            IsAggregate = !string.IsNullOrEmpty(aggregate),
            AggregateFunction = aggregate
        };
    }

    /// <summary>
    /// Maps EntityCollection records to QueryResult records.
    /// </summary>
    private static List<IReadOnlyDictionary<string, QueryValue>> MapRecords(
        EntityCollection entityCollection,
        List<QueryColumn> columns,
        XElement entityElement)
    {
        var records = new List<IReadOnlyDictionary<string, QueryValue>>();
        var links = TablesWithAllColumns(entityElement);

        foreach (var entity in entityCollection.Entities)
        {
            var record = MapRecord(entity, columns, links);
            records.Add(record);
        }

        return records;
    }

    /// <summary>
    /// Maps a single Entity to a record dictionary.
    /// </summary>
    private static Dictionary<string, QueryValue> MapRecord(
        Entity entity,
        List<QueryColumn> columns,
        List<XElement> tablesWithAllColumns)
    {
        var record = new Dictionary<string, QueryValue>(StringComparer.OrdinalIgnoreCase);

        // If we have explicit columns, map each one
        if (columns.Count > 0)
        {
            foreach (var column in columns)
            {
                record[column.EffectiveName] = GetAttributeValue(entity, column);
            }

            foreach (var attr in entity.Attributes)
            {
                if (!record.ContainsKey(attr.Key) && tablesWithAllColumns.Exists(link => IsColumnOf(link, attr.Key)))
                {
                    record[attr.Key] = MapAttributeValue(attr.Value, entity, attr.Key);
                }
            }
        }
        else
        {
            // No explicit columns (all-attributes or empty) - map all attributes from entity
            foreach (var attr in entity.Attributes)
            {
                var value = MapAttributeValue(attr.Value, entity, attr.Key);
                record[attr.Key] = value;
            }
        }

        // Always include the primary ID if present and not already included
        if (!record.ContainsKey(entity.LogicalName + "id") && entity.Id != Guid.Empty)
        {
            record[entity.LogicalName + "id"] = QueryValue.Simple(entity.Id);
        }

        return record;
    }

    /// <summary>
    /// Gets the value for a specific column from an entity.
    /// </summary>
    private static QueryValue GetAttributeValue(Entity entity, QueryColumn column)
        => entity.Attributes.TryGetValue(column.EffectiveName, out var value)
            ? MapAttributeValue(value, entity, column.EffectiveName)
            : QueryValue.Null;

    /// <summary>
    /// Maps an SDK attribute value to a QueryValue.
    /// </summary>
    private static QueryValue MapAttributeValue(object? value, Entity entity, string attributeKey)
    {
        if (value == null)
        {
            return QueryValue.Null;
        }

        // Get formatted value if available
        var formattedValue = entity.FormattedValues.TryGetValue(attributeKey, out var formatted)
            ? formatted
            : null;

        return value switch
        {
            // Aliased values from aggregates or link-entities
            AliasedValue aliased => MapAttributeValue(aliased.Value, entity, attributeKey),

            // Entity references (lookups)
            EntityReference entityRef => QueryValue.Lookup(
                entityRef.Id,
                entityRef.LogicalName,
                entityRef.Name ?? formattedValue),

            // Option set values
            OptionSetValue optionSet => QueryValue.WithFormatting(
                optionSet.Value,
                formattedValue),

            // Multi-select option set
            OptionSetValueCollection optionSetCollection => QueryValue.WithFormatting(
                optionSetCollection.Select(o => o.Value).ToArray(),
                formattedValue),

            // Money values
            Money money => QueryValue.WithFormatting(
                money.Value,
                formattedValue),

            // Boolean with formatted value
            bool boolValue => QueryValue.WithFormatting(
                boolValue,
                formattedValue),

            // DateTime - preserve as is, add formatted if available
            DateTime dateTime => QueryValue.WithFormatting(
                dateTime,
                formattedValue),

            // Guid
            Guid guid => QueryValue.Simple(guid),

            // Primitive types (string, int, decimal, double, etc.)
            _ => formattedValue != null
                ? QueryValue.WithFormatting(value, formattedValue)
                : QueryValue.Simple(value)
        };
    }
}
