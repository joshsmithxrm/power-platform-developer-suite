using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Query.Execution;
using Xunit;

namespace PPDS.Dataverse.Tests.Query;

/// <summary>
/// <see cref="QueryExecutor.ExecuteFetchXmlAllPagesAsync(string, int?, QueryExecutionOptions?, CancellationToken)"/>
/// with a FetchXML <c>top</c>: it never returns fewer than <c>top</c> rows while reporting the read as
/// complete, unless the table holds fewer (#1736).
/// </summary>
[Trait("Category", "PlanUnit")]
public class QueryExecutorAllPagesTopTests
{
    /// <summary>
    /// A fake table that answers as observed live: an unpaged <c>top</c> up to 5,000 returns that many
    /// rows with MoreRecords false; an unpaged <c>top</c> above 5,000 returns one page of 5,000 with
    /// MoreRecords true when more rows match; a paged request returns rows by page number and page size.
    /// </summary>
    private sealed class FakeTable
    {
        private readonly int _rows;

        private readonly bool _cookies;

        /// <param name="cookies">False for a distinct or grouped query, for which Dataverse sends none.</param>
        public FakeTable(int rows, bool cookies = true) => (_rows, _cookies) = (rows, cookies);

        public List<string> Sent { get; } = new();

        public List<OrganizationRequest> Requests { get; } = new();

        public EntityCollection Answer(string fetchXml)
        {
            Sent.Add(fetchXml);
            var fetch = XDocument.Parse(fetchXml).Root!;
            var topText = fetch.Attribute("top")?.Value;
            var pageText = fetch.Attribute("page")?.Value;

            int start, end;
            bool more;
            if (pageText == null)
            {
                var top = int.Parse(topText!);
                start = 0;
                end = Math.Min(Math.Min(top, 5000), _rows);
                more = top > 5000 && _rows > 5000;
            }
            else
            {
                var page = int.Parse(pageText);
                var size = int.Parse(fetch.Attribute("count")?.Value ?? "5000");
                start = Math.Min((page - 1) * size, _rows);
                end = Math.Min(start + size, _rows);
                more = end < _rows;
            }

            var entities = new List<Entity>();
            for (var i = start; i < end; i++)
            {
                var e = new Entity("account", new Guid(i + 1, 0, 0, new byte[8]));
                e["name"] = $"row-{i}";
                entities.Add(e);
            }

            return new EntityCollection(entities)
            {
                EntityName = "account",
                MoreRecords = more,
                PagingCookie = more && _cookies ? $"cookie-after-{end - 1}" : string.Empty
            };
        }

        public QueryExecutor CreateExecutor()
        {
            var client = new Mock<IPooledClient>();
            client
                .Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
                .Returns<QueryBase, CancellationToken>((q, _) => Task.FromResult(Answer(((FetchExpression)q).Query)));
            client
                .Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
                .Returns<OrganizationRequest, CancellationToken>((r, _) =>
                {
                    if (TableDescriptions.AnswerIfAsked(r) is { } description)
                    {
                        return Task.FromResult(description);
                    }

                    Requests.Add(r);
                    var response = new RetrieveMultipleResponse();
                    response.Results["EntityCollection"] = Answer(((FetchExpression)((RetrieveMultipleRequest)r).Query).Query);
                    return Task.FromResult<OrganizationResponse>(response);
                });
            var pool = new Mock<IDataverseConnectionPool>();
            pool
                .Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(client.Object);
            return new QueryExecutor(pool.Object);
        }
    }

    private static string TopFetch(int top) =>
        $"<fetch top=\"{top}\"><entity name=\"account\"><attribute name=\"name\" /></entity></fetch>";

    private static void AssertDistinctRowsInOrder(QueryResult result)
    {
        Assert.Equal(
            Enumerable.Range(0, result.Count).Select(i => (object?)$"row-{i}"),
            result.Records.Select(r => r["name"].Value));
    }

    /// <summary>Pages of a distinct query without an order repeat rows and miss others (#2413).</summary>
    [Theory]
    [InlineData("", 5_001, null, 1, false)]
    [InlineData("", 5_000, null, 1, true)]
    [InlineData("", 12_000, 5_000, 1, true)]
    [InlineData("<order attribute=\"name\" />", 12_000, null, 3, true)]
    [InlineData("<!-- <order attribute=\"name\" /> -->", 12_000, null, 1, false)]
    public async Task WithoutAPagingCookie_ASecondPageNeedsAnOrder(string order, int rows, int? maxRecords, int requests, bool read)
    {
        var table = new FakeTable(rows, cookies: false);
        var fetch = $"<fetch distinct=\"true\"><entity name=\"account\"><attribute name=\"name\" />{order}</entity></fetch>";

        var reading = () => table.CreateExecutor().ExecuteFetchXmlAllPagesAsync(fetch, maxRecords);

        if (read)
        {
            AssertDistinctRowsInOrder(await reading());
        }
        else
        {
            var ex = await Assert.ThrowsAsync<QueryExecutionException>(reading);
            Assert.Contains("Add <order attribute=\"name\" /> after <attribute name=\"name\" ... />", ex.Message);
        }

        Assert.Equal(requests, table.Sent.Count);
    }

    [Theory]
    [InlineData("<fetch aggregate=\"true\"><entity name=\"account\"><attribute name=\"accountid\" alias=\"n\" aggregate=\"count\" /><attribute name=\"name\" alias=\"g\" groupby=\"true\" /></entity></fetch>",
        "Add <order alias=\"g\" /> after <attribute name=\"name\" ... />")]
    [InlineData("<fetch distinct=\"1\"><entity name=\"account\"><all-attributes /></entity></fetch>", "Add <order attribute=\"...\" /> to the FetchXML for each column.")]
    [InlineData("<fetch distinct=\"true\"><entity name=\"savedquery\"><attribute name=\"returnedtypecode\" /><attribute name=\"name\" /></entity></fetch>",
        "Add <order attribute=\"name\" /> after <attribute name=\"name\" ... />")]
    [InlineData("<fetch distinct=\"true\" count=\"100\"><entity name=\"account\"><attribute name=\"name\" /></entity></fetch>",
        "can differ in. Or remove count=\"100\", if all the rows fit on one page of 5,000.")]
    public async Task TheRefusalNamesTheOrderToAdd(string fetchXml, string expected)
    {
        var ex = await Assert.ThrowsAsync<QueryExecutionException>(
            () => new FakeTable(5_001, cookies: false).CreateExecutor().ExecuteFetchXmlAllPagesAsync(fetchXml));

        Assert.Contains(expected, ex.Message);
        Assert.Equal(fetchXml.Contains(" count="), ex.Message.Contains("remove count"));
    }

    [Fact]
    public async Task Top5000_IsSentOnceAsWritten_AndIsComplete()
    {
        var table = new FakeTable(20_000);

        var result = await table.CreateExecutor().ExecuteFetchXmlAllPagesAsync(TopFetch(5000));

        Assert.Equal(5000, result.Count);
        Assert.False(result.MoreRecords);
        Assert.Single(table.Sent);
        Assert.Contains("top=\"5000\"", table.Sent[0]);
        Assert.DoesNotContain("page=", table.Sent[0]);
    }

    [Theory]
    [InlineData(5001, 2)]
    [InlineData(8000, 2)]
    public async Task TopAbove5000_IsReadInPages_AndTrimmedToTop(int top, int requests)
    {
        // Sent once, the server would return 5,000 rows and say more exist.
        var table = new FakeTable(20_000);

        var result = await table.CreateExecutor().ExecuteFetchXmlAllPagesAsync(TopFetch(top));

        Assert.Equal(top, result.Count);
        Assert.False(result.MoreRecords);
        Assert.Null(result.PagingCookie);
        Assert.Equal(requests, table.Sent.Count);
        Assert.All(table.Sent, f => Assert.DoesNotContain("top=", f));
        AssertDistinctRowsInOrder(result);
    }

    [Fact]
    public async Task TopLargerThanTheTable_ReturnsEveryRow_AndIsComplete()
    {
        var table = new FakeTable(6000);

        var result = await table.CreateExecutor().ExecuteFetchXmlAllPagesAsync(TopFetch(8000));

        Assert.Equal(6000, result.Count);
        Assert.False(result.MoreRecords);
        AssertDistinctRowsInOrder(result);
    }

    [Fact]
    public async Task TopAbove5000_WithACapBelowTop_ReportsMoreRecords_WithoutACookie()
    {
        var table = new FakeTable(20_000);

        var result = await table.CreateExecutor().ExecuteFetchXmlAllPagesAsync(TopFetch(8000), maxRecords: 6000);

        Assert.Equal(6000, result.Count);
        Assert.True(result.MoreRecords);
        Assert.Null(result.PagingCookie);
    }

    [Fact]
    public async Task TopAbove5000_WithACapOnAPageBoundaryBelowTop_ReportsMoreRecords_WithoutACookie()
    {
        // Continuing page by page from a cookie would not stop at top, so none is returned.
        var table = new FakeTable(20_000);

        var result = await table.CreateExecutor().ExecuteFetchXmlAllPagesAsync(TopFetch(8000), maxRecords: 5000);

        Assert.Equal(5000, result.Count);
        Assert.True(result.MoreRecords);
        Assert.Null(result.PagingCookie);
    }

    [Fact]
    public async Task TopAbove5000_WithACapAboveTop_ReturnsTopRows_AndIsComplete()
    {
        var table = new FakeTable(20_000);

        var result = await table.CreateExecutor().ExecuteFetchXmlAllPagesAsync(TopFetch(8000), maxRecords: 9000);

        Assert.Equal(8000, result.Count);
        Assert.False(result.MoreRecords);
        AssertDistinctRowsInOrder(result);
    }

    [Fact]
    public async Task TopUpTo5000_WithACapBelowTop_ReportsMoreRecords()
    {
        var table = new FakeTable(20_000);

        var result = await table.CreateExecutor().ExecuteFetchXmlAllPagesAsync(TopFetch(10), maxRecords: 5);

        Assert.Equal(5, result.Count);
        Assert.True(result.MoreRecords);
        Assert.Null(result.PagingCookie);
        Assert.Single(table.Sent);
    }

    [Fact]
    public async Task TopUpTo5000_WithACapAboveTop_ReturnsTopRows_AndIsComplete()
    {
        var table = new FakeTable(20_000);

        var result = await table.CreateExecutor().ExecuteFetchXmlAllPagesAsync(TopFetch(10), maxRecords: 50);

        Assert.Equal(10, result.Count);
        Assert.False(result.MoreRecords);
        Assert.Single(table.Sent);
    }

    [Fact]
    public async Task TopAbove5000_WithExecutionOptions_IsReadInPages_WithTheOptionsOnEveryRequest()
    {
        var table = new FakeTable(20_000);

        var result = await table.CreateExecutor().ExecuteFetchXmlAllPagesAsync(
            TopFetch(8000), maxRecords: null, new QueryExecutionOptions { BypassPlugins = true });

        Assert.Equal(8000, result.Count);
        Assert.False(result.MoreRecords);
        Assert.Equal(2, table.Requests.Count);
        Assert.All(table.Requests, r => Assert.Equal(true, r.Parameters["BypassCustomPluginExecution"]));
        AssertDistinctRowsInOrder(result);
    }
}
