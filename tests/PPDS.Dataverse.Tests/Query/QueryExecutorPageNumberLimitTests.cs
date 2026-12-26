using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Query.Execution;
using Xunit;

namespace PPDS.Dataverse.Tests.Query;

/// <summary>
/// Dataverse reads at most 50,000 rows of a query that is sorted by a column of a linked table, for which it gives no
/// paging cookie. The page with the 50,000th row says that no more follow and the next one is empty, without an
/// error (seen: 50,000 of 56,278 solutions with their components). That must not look like a complete result.
/// </summary>
[Trait("Category", "PlanUnit")]
public class QueryExecutorPageNumberLimitTests
{
    private const string Linked =
        "<fetch><entity name='solution'><attribute name='uniquename'/>" +
        "<link-entity name='solutioncomponent' from='solutionid' to='solutionid'><attribute name='objectid'/></link-entity></entity></fetch>";
    private const string Plain = "<fetch><entity name='solutioncomponent'><attribute name='objectid'/><order attribute='objectid'/></entity></fetch>";
    private const string ByChoice = "<fetch><entity name='solutioncomponent'><attribute name='objectid'/><order attribute='componenttype'/></entity></fetch>";

    private readonly List<string> _sent = [];
    private QueryExecutor Executor(int rows, bool cookies)
    {
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase q, CancellationToken _) => Answer(((FetchExpression)q).Query, rows, cookies));
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest r, CancellationToken _) =>
                r is Microsoft.Xrm.Sdk.Messages.RetrieveAttributeRequest { LogicalName: "componenttype" }
                    ? new Microsoft.Xrm.Sdk.Messages.RetrieveAttributeResponse { Results = { ["AttributeMetadata"] = new Microsoft.Xrm.Sdk.Metadata.PicklistAttributeMetadata() } }
                    : TableDescriptions.AnswerIfAsked(r)!);
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(client.Object);
        return new QueryExecutor(pool.Object);
    }

    /// <summary>
    /// As Dataverse was seen to answer. A query without a cookie of its own ends at row 50,000; one that has cookies is
    /// read to its end, also when the request leaves the cookie out.
    /// </summary>
    private EntityCollection Answer(string fetchXml, int rows, bool cookies)
    {
        _sent.Add(fetchXml);
        var fetch = XDocument.Parse(fetchXml).Root!;
        // Dataverse gives at most 5,000 rows a page, whatever count asks for.
        var size = int.TryParse(fetch.Attribute("count")?.Value, out var count) ? Math.Min(count, 5000) : 5000;
        var page = int.TryParse(fetch.Attribute("page")?.Value, out var number) ? number : 1;
        var readable = cookies ? rows : Math.Min(rows, 50_000);
        var from = (page - 1) * size;
        var here = Math.Clamp(readable - from, 0, size);
        return new EntityCollection(Enumerable.Range(0, here).Select(_ => new Entity("solution", Guid.NewGuid())).ToList())
        {
            EntityName = "solution",
            MoreRecords = from + here < readable,
            PagingCookie = cookies && here > 0 ? $"<cookie page=\"{page}\" />" : null
        };
    }

    [Fact]
    public async Task AllPages_OfAQueryWithoutCookies_FailAtRow50000_InsteadOfEndingShort()
    {
        var refusal = await Assert.ThrowsAsync<QueryExecutionException>(
            () => Executor(rows: 56_278, cookies: false).ExecuteFetchXmlAllPagesAsync(Linked, maxRecords: null));

        Assert.Equal(QueryErrorCode.ExecutionFailed, refusal.ErrorCode);
        Assert.Contains("Page 11 of the solution query starts after row 50,000 and came back empty.", refusal.Message);
        Assert.Contains("rows after the 50,000th may be missing", refusal.Message);
        Assert.Contains("start the query from the table with the many rows", refusal.Message);
        Assert.Contains("solutioncomponentid", _sent[0]); // the order that makes it such a query was added
        Assert.Equal(11, _sent.Count);
    }

    /// <summary>A result of exactly 50,000 rows cannot be told from a cut one, so it fails the same way.</summary>
    [Fact]
    public async Task AllPages_OfExactly50000Rows_FailToo()
    {
        await Assert.ThrowsAsync<QueryExecutionException>(
            () => Executor(rows: 50_000, cookies: false).ExecuteFetchXmlAllPagesAsync(Linked, maxRecords: null));
    }

    [Theory]
    [InlineData(49_999, 10)]
    [InlineData(12_000, 3)]
    public async Task AllPages_OfFewerRows_AreComplete(int rows, int pages)
    {
        var result = await Executor(rows, cookies: false).ExecuteFetchXmlAllPagesAsync(Linked, maxRecords: null);

        Assert.Equal(rows, result.Count);
        Assert.False(result.MoreRecords);
        Assert.Equal(pages, _sent.Count);
    }

    /// <summary>A cap that ends the read at row 50,000 must not report the result as complete.</summary>
    [Fact]
    public async Task AllPages_StoppedByACapAtRow50000_SayThatMoreMayFollow()
    {
        var result = await Executor(rows: 56_278, cookies: false).ExecuteFetchXmlAllPagesAsync(Linked, maxRecords: 50_000);

        Assert.Equal(50_000, result.Count);
        Assert.True(result.MoreRecords);
    }

    [Fact]
    public async Task ThePageWithRow50000_SaysThatMoreMayFollow_AndTheEmptyPageAfterItIsAnError()
    {
        var executor = Executor(rows: 56_278, cookies: false);

        var ninth = await executor.ExecuteFetchXmlAsync(Linked, pageNumber: 9);
        var tenth = await executor.ExecuteFetchXmlAsync(Linked, pageNumber: 10);

        Assert.True(ninth.MoreRecords);
        Assert.Equal(5_000, tenth.Count);
        Assert.True(tenth.MoreRecords);
        Assert.Null(tenth.PagingCookie);
        await Assert.ThrowsAsync<QueryExecutionException>(() => executor.ExecuteFetchXmlAsync(Linked, pageNumber: 11));
    }

    /// <summary>Page sizes that do not land on 50,000: the page that reaches it is short, and the next is empty.</summary>
    [Theory]
    [InlineData(3_000, 17, 2_000)]
    [InlineData(700, 72, 300)]
    public async Task APageSizeThatDoesNotLandOnRow50000_IsHandledTheSame(int size, int page, int rows)
    {
        var query = Linked.Replace("<fetch>", $"<fetch count='{size}'>");
        var executor = Executor(rows: 56_278, cookies: false);

        var reaches = await executor.ExecuteFetchXmlAsync(query, page);

        Assert.Equal(rows, reaches.Count);
        Assert.True(reaches.MoreRecords);
        await Assert.ThrowsAsync<QueryExecutionException>(() => executor.ExecuteFetchXmlAsync(query, page + 1));
    }

    /// <summary>Seen: components with their solution, sorted by a column of the solution, are cut too. No id is added there.</summary>
    [Fact]
    public async Task AQuerySortedByAColumnOfALinkToOneRecord_IsHandledTheSame()
    {
        const string query =
            "<fetch><entity name='solutioncomponent'><attribute name='objectid'/>" +
            "<link-entity name='solution' from='solutionid' to='solutionid'><order attribute='uniquename'/></link-entity></entity></fetch>";

        await Assert.ThrowsAsync<QueryExecutionException>(
            () => Executor(rows: 56_278, cookies: false).ExecuteFetchXmlAllPagesAsync(query, maxRecords: null));
    }

    /// <summary>Seen: a distinct query sorted by its own id is read by the page number to its end, 56,278 rows in 12 pages.</summary>
    [Fact]
    public async Task AQueryWithoutCookiesThatIsNotSortedByALink_IsReadPastRow50000()
    {
        const string query =
            "<fetch distinct='true'><entity name='solutioncomponent'><attribute name='objectid'/><order attribute='solutioncomponentid'/>" +
            "<link-entity name='solution' from='solutionid' to='solutionid'/></entity></fetch>";
        var executor = Executor(rows: 56_278, cookies: true);

        var all = await executor.ExecuteFetchXmlAllPagesAsync(query, maxRecords: null);
        var afterTheEnd = await executor.ExecuteFetchXmlAsync(query, pageNumber: 13);

        Assert.Equal(56_278, all.Count);
        Assert.False(all.MoreRecords);
        Assert.Equal(0, afterTheEnd.Count);
    }

    [Fact]
    public async Task AnEmptyPageBeforeRow50000_IsTheEndOfTheResult()
    {
        var result = await Executor(rows: 12_000, cookies: false).ExecuteFetchXmlAsync(Linked, pageNumber: 4);

        Assert.Equal(0, result.Count);
        Assert.False(result.MoreRecords);
    }

    /// <summary>
    /// Dataverse gives a cookie for these, and read by the page number they went past 50,000 rows (seen: 56,263 solution
    /// components sorted by their type). Their last page and a page after their end stay what they are.
    /// </summary>
    [Theory]
    [InlineData(Plain)]
    [InlineData(ByChoice)]
    public async Task AQueryThatHasCookies_IsReadPastRow50000(string query)
    {
        var executor = Executor(rows: 56_263, cookies: true);

        var all = await executor.ExecuteFetchXmlAllPagesAsync(query, maxRecords: null);

        Assert.Equal(56_263, all.Count);
        Assert.False(all.MoreRecords);
    }

    [Fact]
    public async Task AQuerySortedByAChoice_PastItsEnd_IsEmptyWithoutAnError()
    {
        var result = await Executor(rows: 56_263, cookies: true).ExecuteFetchXmlAsync(ByChoice, pageNumber: 13);

        Assert.Equal(0, result.Count);
        Assert.False(result.MoreRecords);
    }

    /// <summary>
    /// A query that is read by the page number for another reason, and is sorted by a column of a linked table as
    /// well, is under the limit like any other with such an order.
    /// </summary>
    [Theory]
    // A choice column of a link to one record.
    [InlineData("<fetch><entity name='solutioncomponent'><attribute name='objectid'/>" +
        "<link-entity name='solution' from='solutionid' to='solutionid'><order attribute='componenttype'/></link-entity></entity></fetch>")]
    // A choice column of the main table, then a column of the link.
    [InlineData("<fetch><entity name='solutioncomponent'><attribute name='objectid'/><order attribute='componenttype'/>" +
        "<link-entity name='solution' from='solutionid' to='solutionid'><order attribute='uniquename'/></link-entity></entity></fetch>")]
    [InlineData("<fetch useraworderby='true'><entity name='solutioncomponent'><attribute name='objectid'/>" +
        "<link-entity name='solution' from='solutionid' to='solutionid'><order attribute='uniquename'/></link-entity></entity></fetch>")]
    // The link is named by its table from the main table.
    [InlineData("<fetch><entity name='solutioncomponent'><attribute name='objectid'/><order attribute='componenttype'/>" +
        "<order entityname='solution' attribute='uniquename'/>" +
        "<link-entity name='solution' from='solutionid' to='solutionid'/></entity></fetch>")]
    public async Task AQueryReadByThePageNumberForAnotherReason_AndSortedByALink_FailsAtRow50000Too(string query)
    {
        var executor = Executor(rows: 56_278, cookies: false);

        var reaches = await executor.ExecuteFetchXmlAsync(query, pageNumber: 10);

        Assert.Equal(5_000, reaches.Count);
        Assert.True(reaches.MoreRecords);
        await Assert.ThrowsAsync<QueryExecutionException>(() => executor.ExecuteFetchXmlAsync(query, pageNumber: 11));
        await Assert.ThrowsAsync<QueryExecutionException>(() => executor.ExecuteFetchXmlAllPagesAsync(query, maxRecords: null));
    }

    /// <summary>
    /// Dataverse gives at most 5,000 rows a page. A count above that must not be taken for the page's size: page 7
    /// of 27,000 rows would then seem to start after row 50,000, and its emptiness be taken for the cut.
    /// </summary>
    [Fact]
    public async Task ACountAbove5000_IsCountedAs5000RowsAPage()
    {
        var query = Linked.Replace("<fetch>", "<fetch count='10000'>");
        var executor = Executor(rows: 27_000, cookies: false);

        var all = await executor.ExecuteFetchXmlAllPagesAsync(query, maxRecords: null);
        var afterTheEnd = await executor.ExecuteFetchXmlAsync(query, pageNumber: 7);

        Assert.Equal(27_000, all.Count);
        Assert.False(all.MoreRecords);
        Assert.Equal(0, afterTheEnd.Count);
        Assert.False(afterTheEnd.MoreRecords);
    }

    /// <summary>The advice names the table to start from in a way that holds for either direction of the link.</summary>
    [Fact]
    public async Task TheError_SaysToStartFromTheTableWithTheManyRows()
    {
        var error = await Assert.ThrowsAsync<QueryExecutionException>(
            () => Executor(rows: 56_278, cookies: false).ExecuteFetchXmlAsync(Linked, pageNumber: 11));

        Assert.Contains("start the query from the table with the many rows and sort only by that table's own columns", error.Message);
    }
}
