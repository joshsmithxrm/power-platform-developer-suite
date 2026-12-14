using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Query.Planning;
using PPDS.Dataverse.Query.Planning.Nodes;
using Xunit;

namespace PPDS.Dataverse.Tests.Query.Planning.Nodes;

/// <summary>
/// #2112: a scan whose row limit is filled sends no further request, and a scan whose FetchXML <c>top</c> is satisfied
/// reports no continuation (no more records, no paging cookie, the page it read).
/// </summary>
[Trait("Category", "PlanUnit")]
public class FetchXmlScanNodeTopTests
{
    private const string TopOneFetchXml = "<fetch top=\"1\"><entity name=\"systemuser\"><attribute name=\"systemuserid\" /></entity></fetch>";
    private const string NoTopFetchXml = "<fetch><entity name=\"account\"><attribute name=\"name\" /></entity></fetch>";

    private static QueryResult Page(int rows, bool moreRecords, string? cookie, int pageNumber)
    {
        var records = new List<IReadOnlyDictionary<string, QueryValue>>();
        for (var i = 0; i < rows; i++)
        {
            records.Add(new Dictionary<string, QueryValue> { ["name"] = QueryValue.Simple($"p{pageNumber}r{i}") });
        }

        return new QueryResult
        {
            EntityLogicalName = "account",
            Columns = new List<QueryColumn> { new() { LogicalName = "name" } },
            Records = records,
            Count = rows,
            MoreRecords = moreRecords,
            PagingCookie = cookie,
            PageNumber = pageNumber
        };
    }

    /// <summary>An executor that answers each request with the next page and counts the requests.</summary>
    private static (Mock<IQueryExecutor> Executor, List<int?> Pages) Executor(params QueryResult[] pages)
    {
        var requested = new List<int?>();
        var mock = new Mock<IQueryExecutor>(MockBehavior.Strict);
        mock.Setup(x => x.ExecuteFetchXmlAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, int? page, string? _, bool _, CancellationToken _) =>
            {
                requested.Add(page);
                return pages[requested.Count - 1];
            });
        return (mock, requested);
    }

    private static async Task<List<QueryRow>> RunAsync(IQueryPlanNode node, QueryPlanContext context)
    {
        var rows = new List<QueryRow>();
        await foreach (var row in node.ExecuteAsync(context))
        {
            rows.Add(row);
        }
        return rows;
    }

    [Fact]
    public async Task TopOne_FirstPageFillsTheTop_SendsOneRequestAndReportsComplete()
    {
        // top 1 goes out as count 1, page 1. Dataverse answers that page with MoreRecords and a cookie for the row it
        // returned; before the fix the scan then asked for page 2 and reported page 2's cookie and MoreRecords.
        var (executor, requested) = Executor(
            Page(1, moreRecords: true, cookie: "cookie-page-1", pageNumber: 1),
            Page(1, moreRecords: true, cookie: "cookie-page-2", pageNumber: 2));
        var node = new FetchXmlScanNode(TopOneFetchXml, "systemuser", maxRows: 1);
        var context = new QueryPlanContext(executor.Object);

        var rows = await RunAsync(node, context);

        Assert.Single(rows);
        Assert.Equal(new int?[] { 1 }, requested);
        Assert.False(context.Statistics.LastMoreRecords);
        Assert.Null(context.Statistics.LastPagingCookie);
        Assert.Equal(1, context.Statistics.LastPageNumber);
        Assert.Equal(1, context.Statistics.PagesFetched);
    }

    [Fact]
    public async Task TopOne_BehindPrefetch_SendsOneRequestAndReportsComplete()
    {
        // The TUI wraps the scan in a prefetch node, which reads the scan to its end in the background.
        var (executor, requested) = Executor(
            Page(1, moreRecords: true, cookie: "cookie-page-1", pageNumber: 1),
            Page(1, moreRecords: true, cookie: "cookie-page-2", pageNumber: 2));
        var node = new PrefetchScanNode(new FetchXmlScanNode(TopOneFetchXml, "systemuser", maxRows: 1));
        var context = new QueryPlanContext(executor.Object);

        var rows = await RunAsync(node, context);

        Assert.Single(rows);
        Assert.Equal(new int?[] { 1 }, requested);
        Assert.False(context.Statistics.LastMoreRecords);
        Assert.Null(context.Statistics.LastPagingCookie);
        Assert.Equal(1, context.Statistics.LastPageNumber);
    }

    [Fact]
    public async Task TopAboveThePageSize_SatisfiedOnTheSecondPage_ReportsThatPageAndComplete()
    {
        // top 7000 goes out as count 5000: page 1 has 5000 rows, page 2 supplies the last 2000.
        var fetchXml = "<fetch top=\"7000\"><entity name=\"account\"><attribute name=\"name\" /></entity></fetch>";
        var (executor, requested) = Executor(
            Page(5000, moreRecords: true, cookie: "cookie-page-1", pageNumber: 1),
            Page(5000, moreRecords: true, cookie: "cookie-page-2", pageNumber: 2),
            Page(5000, moreRecords: true, cookie: "cookie-page-3", pageNumber: 3));
        var node = new FetchXmlScanNode(fetchXml, "account", maxRows: 7000);
        var context = new QueryPlanContext(executor.Object);

        var rows = await RunAsync(node, context);

        Assert.Equal(7000, rows.Count);
        Assert.Equal(new int?[] { 1, 2 }, requested);
        Assert.False(context.Statistics.LastMoreRecords);
        Assert.Null(context.Statistics.LastPagingCookie);
        Assert.Equal(2, context.Statistics.LastPageNumber);
    }

    [Fact]
    public async Task TopAboveTheCallersRowLimit_SinglePageFillsTheLimit_KeepsThisPagesContinuation()
    {
        // top 7000 with a caller row limit of 5000: the page fills the limit, but 2000 rows of the top are still
        // open, so the query is not complete and the continuation of the page that was read is kept.
        var fetchXml = "<fetch top=\"7000\"><entity name=\"account\"><attribute name=\"name\" /></entity></fetch>";
        var (executor, requested) = Executor(
            Page(5000, moreRecords: true, cookie: "cookie-page-1", pageNumber: 1),
            Page(5000, moreRecords: true, cookie: "cookie-page-2", pageNumber: 2));
        var node = new FetchXmlScanNode(fetchXml, "account", autoPage: false, maxRows: 5000);
        var context = new QueryPlanContext(executor.Object);

        var rows = await RunAsync(node, context);

        Assert.Equal(5000, rows.Count);
        Assert.Equal(new int?[] { 1 }, requested);
        Assert.True(context.Statistics.LastMoreRecords);
        Assert.Equal("cookie-page-1", context.Statistics.LastPagingCookie);
        Assert.Equal(1, context.Statistics.LastPageNumber);
        Assert.Equal(1, context.Statistics.PagesFetched);
    }

    [Fact]
    public async Task TopNotReached_TableHasFewerRows_ReportsTheResponse()
    {
        var fetchXml = "<fetch top=\"5\"><entity name=\"account\"><attribute name=\"name\" /></entity></fetch>";
        var (executor, requested) = Executor(Page(3, moreRecords: false, cookie: null, pageNumber: 1));
        var node = new FetchXmlScanNode(fetchXml, "account", maxRows: 5);
        var context = new QueryPlanContext(executor.Object);

        var rows = await RunAsync(node, context);

        Assert.Equal(3, rows.Count);
        Assert.Equal(new int?[] { 1 }, requested);
        Assert.False(context.Statistics.LastMoreRecords);
        Assert.Null(context.Statistics.LastPagingCookie);
        Assert.Equal(1, context.Statistics.LastPageNumber);
    }

    [Fact]
    public async Task RowLimitWithoutTop_FilledAtThePageEnd_SendsNoFurtherRequestAndKeepsThisPagesContinuation()
    {
        // A row cap that is not the query's top (the caller's row limit) does not make the query complete: the
        // continuation of the page that was read is kept, and no page beyond the cap is requested.
        var (executor, requested) = Executor(
            Page(2, moreRecords: true, cookie: "cookie-page-1", pageNumber: 1),
            Page(2, moreRecords: true, cookie: "cookie-page-2", pageNumber: 2));
        var node = new FetchXmlScanNode(NoTopFetchXml, "account", maxRows: 2);
        var context = new QueryPlanContext(executor.Object);

        var rows = await RunAsync(node, context);

        Assert.Equal(2, rows.Count);
        Assert.Equal(new int?[] { 1 }, requested);
        Assert.True(context.Statistics.LastMoreRecords);
        Assert.Equal("cookie-page-1", context.Statistics.LastPagingCookie);
        Assert.Equal(1, context.Statistics.LastPageNumber);
    }
}
