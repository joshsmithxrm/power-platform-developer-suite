using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Query.Execution;

namespace PPDS.Dataverse.Query;

/// <summary>
/// Executes FetchXML queries against Dataverse using the connection pool.
/// </summary>
public class QueryExecutor : IQueryExecutor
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
        var columns = ExtractColumns(entityElement, entityLogicalName, isAggregate);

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
        var entityCollection = await client.RetrieveMultipleAsync(fetchExpression, cancellationToken)
            .ConfigureAwait(false);

        stopwatch.Stop();

        // Map results
        var records = MapRecords(entityCollection, columns, isAggregate);

        // For all-attributes, infer columns from all records (attributes with null values are omitted from responses)
        if (columns.Count == 0 && records.Count > 0)
        {
            columns = InferColumnsFromRecords(records);
        }

        _logger?.LogInformation("Query returned {Count} records in {ElapsedMs}ms (moreRecords: {MoreRecords})",
            entityCollection.Entities.Count, stopwatch.ElapsedMilliseconds, entityCollection.MoreRecords);

        return new QueryResult
        {
            EntityLogicalName = entityLogicalName,
            Columns = columns,
            Records = records,
            Count = records.Count,
            TotalCount = entityCollection.TotalRecordCount > 0 ? entityCollection.TotalRecordCount : null,
            MoreRecords = entityCollection.MoreRecords,
            PagingCookie = entityCollection.PagingCookie,
            PageNumber = effectivePageNumber,
            ExecutionTimeMs = stopwatch.ElapsedMilliseconds,
            ExecutedFetchXml = modifiedFetchXml,
            IsAggregate = isAggregate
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

        var columns = ExtractColumns(entityElement, entityLogicalName, isAggregate);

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

        var response = (RetrieveMultipleResponse)await client.ExecuteAsync(request, cancellationToken)
            .ConfigureAwait(false);

        var entityCollection = response.EntityCollection;

        stopwatch.Stop();

        // Map results (same logic as base method)
        var records = MapRecords(entityCollection, columns, isAggregate);

        if (columns.Count == 0 && records.Count > 0)
        {
            columns = InferColumnsFromRecords(records);
        }

        _logger?.LogInformation("Query returned {Count} records in {ElapsedMs}ms (moreRecords: {MoreRecords})",
            entityCollection.Entities.Count, stopwatch.ElapsedMilliseconds, entityCollection.MoreRecords);

        return new QueryResult
        {
            EntityLogicalName = entityLogicalName,
            Columns = columns,
            Records = records,
            Count = records.Count,
            TotalCount = entityCollection.TotalRecordCount > 0 ? entityCollection.TotalRecordCount : null,
            MoreRecords = entityCollection.MoreRecords,
            PagingCookie = entityCollection.PagingCookie,
            PageNumber = effectivePageNumber,
            ExecutionTimeMs = stopwatch.ElapsedMilliseconds,
            ExecutedFetchXml = modifiedFetchXml,
            IsAggregate = isAggregate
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
                laterPageAddsColumns |= columnNames.Add(column.Alias ?? column.LogicalName) && !isFirstPage;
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

            if (!string.IsNullOrEmpty(lastPage.PagingCookie) && !seenCookies.Add(lastPage.PagingCookie))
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
                && fetchDocument.Descendants("order").FirstOrDefault() == null)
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
            columns = InferColumnsFromRecords(allRecords);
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

    private static bool IsTrue(XAttribute? attribute)
        => attribute?.Value.Trim() is { } value && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Extracts column metadata from the FetchXML entity element.
    /// </summary>
    private static List<QueryColumn> ExtractColumns(
        XElement entityElement,
        string entityLogicalName,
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
    /// Infers column metadata from all records when using all-attributes.
    /// Scans all records because Dataverse omits null attributes from responses.
    /// </summary>
    private static List<QueryColumn> InferColumnsFromRecords(
        IReadOnlyList<IReadOnlyDictionary<string, QueryValue>> records)
    {
        // Collect all unique keys across all records
        var allKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            foreach (var key in record.Keys)
            {
                allKeys.Add(key);
            }
        }

        // Sort alphabetically for consistent output, but put common ID columns first
        return allKeys
            .OrderBy(k => k.EndsWith("id", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(k => k, StringComparer.OrdinalIgnoreCase)
            .Select(key => new QueryColumn
            {
                LogicalName = key,
                DataType = QueryColumnType.Unknown
            })
            .ToList();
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

            // Generate alias if not specified (Dataverse uses entity name + index)
            var effectiveAlias = linkAlias ?? linkName;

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

        var alias = attr.Attribute("alias")?.Value;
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
        bool isAggregate)
    {
        var records = new List<IReadOnlyDictionary<string, QueryValue>>();

        foreach (var entity in entityCollection.Entities)
        {
            var record = MapRecord(entity, columns, isAggregate);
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
        bool isAggregate)
    {
        var record = new Dictionary<string, QueryValue>(StringComparer.OrdinalIgnoreCase);

        // If we have explicit columns, map each one
        if (columns.Count > 0)
        {
            foreach (var column in columns)
            {
                var key = column.Alias ?? column.QualifiedName;
                var value = GetAttributeValue(entity, column, isAggregate);
                record[key] = value;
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
    private static QueryValue GetAttributeValue(Entity entity, QueryColumn column, bool isAggregate)
    {
        // Determine the key to look up in the entity
        string lookupKey;
        if (!string.IsNullOrEmpty(column.Alias))
        {
            lookupKey = column.Alias;
        }
        else if (!string.IsNullOrEmpty(column.LinkedEntityAlias))
        {
            lookupKey = $"{column.LinkedEntityAlias}.{column.LogicalName}";
        }
        else
        {
            lookupKey = column.LogicalName;
        }

        if (!entity.Attributes.TryGetValue(lookupKey, out var value))
        {
            return QueryValue.Null;
        }

        return MapAttributeValue(value, entity, lookupKey);
    }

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
