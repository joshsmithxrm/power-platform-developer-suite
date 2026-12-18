using System.Xml.Linq;
using PPDS.Cli.Services.Query;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Query.Execution;
using PPDS.Dataverse.Query.Planning;
using PPDS.Dataverse.Query.Planning.Nodes;
using PPDS.Dataverse.Sql.Transpilation;
using Xunit;

namespace PPDS.Cli.Tests.Services.Query.Faithful;

/// <summary>
/// #2112: a scan that read TOP rows is complete only if those rows are returned. When a client-side filter rejects some of
/// them, the result keeps the continuation of the page that was read, without a further request. Runs the real engine and
/// executor against <see cref="FakeDataverse"/>.
/// </summary>
[Trait("Category", "Unit")]
public class TopContinuationTests
{
    private const string FirstPageCookie = "<cookie page=\"1\" />";

    /// <summary>Five accounts, stored out of accountnumber order. The first two by accountnumber have two-letter names.</summary>
    private static FakeDataverse CreateDataverse() => new FakeDataverse().Add(new FakeTable("account")
        .Column("accountnumber", FakeColumnType.String)
        .Column("name", FakeColumnType.String)
        .Column("numberofemployees", FakeColumnType.Integer)
        .Row(("accountnumber", "k3"), ("name", "ccc"), ("numberofemployees", 11))
        .Row(("accountnumber", "k1"), ("name", "aa"), ("numberofemployees", 1))
        .Row(("accountnumber", "k5"), ("name", "eeeee"), ("numberofemployees", 13))
        .Row(("accountnumber", "k2"), ("name", "bb"), ("numberofemployees", 2))
        .Row(("accountnumber", "k4"), ("name", "dddd"), ("numberofemployees", 12)));

    private static async Task<QueryResult> RunAsync(FakeDataverse dataverse, SqlQueryRequest request)
        => (await dataverse.CreateSqlQueryService().ExecuteAsync(request)).Result;

    private static string? FetchAttribute(string fetchXml, string name) => (string?)XElement.Parse(fetchXml).Attribute(name);

    private static void AssertComplete(QueryResult result, int pageNumber = 1)
    {
        Assert.False(result.MoreRecords);
        Assert.Null(result.PagingCookie);
        Assert.Equal(pageNumber, result.PageNumber);
    }

    private static void AssertContinuesAfterPageOne(QueryResult result)
    {
        Assert.True(result.MoreRecords);
        Assert.Equal(FirstPageCookie, result.PagingCookie);
        Assert.Equal(1, result.PageNumber);
    }

    [Fact]
    public async Task ExplicitPage_FilterRejectsTheTopRows_TheCookieReachesTheLaterMatches()
    {
        const string sql = "SELECT TOP 2 name FROM account WHERE LEN(name) > 2 ORDER BY accountnumber";
        var dataverse = CreateDataverse();

        var first = await RunAsync(dataverse, new SqlQueryRequest { Sql = sql, PageNumber = 1 });

        Assert.Empty(first.Records); // aa and bb were read and rejected
        AssertContinuesAfterPageOne(first);
        var firstRequest = Assert.Single(dataverse.FetchXml);
        Assert.Equal("2", FetchAttribute(firstRequest, "count"));
        Assert.Equal("1", FetchAttribute(firstRequest, "page"));

        var second = await RunAsync(dataverse, new SqlQueryRequest { Sql = sql, PageNumber = 2, PagingCookie = first.PagingCookie });

        // The TOP is satisfied on this page, so it is complete although Dataverse still has k5.
        Assert.Equal(new object?[] { "ccc", "dddd" }, FaithfulSelect.Column(second, "name"));
        AssertComplete(second, pageNumber: 2);
        Assert.Equal(2, dataverse.FetchXml.Count);
        Assert.Equal("2", FetchAttribute(dataverse.FetchXml[1], "count"));
        Assert.Equal("2", FetchAttribute(dataverse.FetchXml[1], "page"));
        Assert.Equal(FirstPageCookie, FetchAttribute(dataverse.FetchXml[1], "paging-cookie"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the TUI's prefetching scan
    public async Task NoPageRequested_FilterRejectsSomeRows_TopCountsTheRowsTheFilterAccepts(bool prefetch)
    {
        // Without a caller page, the TOP is applied after the client-side filter (#1619, #2249): the read is not
        // limited to three rows, and the result is complete.
        var dataverse = CreateDataverse();

        var result = await RunAsync(dataverse, new SqlQueryRequest
        {
            Sql = "SELECT TOP 3 name FROM account WHERE LEN(name) > 2 ORDER BY accountnumber",
            EnablePrefetch = prefetch
        });

        Assert.Equal(new object?[] { "ccc", "dddd", "eeeee" }, FaithfulSelect.Column(result, "name"));
        var request = Assert.Single(dataverse.FetchXml);
        Assert.Null(FetchAttribute(request, "top"));
        Assert.Null(FetchAttribute(request, "count"));
        AssertComplete(result);
    }

    [Fact]
    public async Task NoPageRequested_Prefetch_TopFilledOnTheFirstPage_NoFurtherRequest()
    {
        // The TUI's prefetching read must not request pages past the last row returned (#2249 review S3).
        var accounts = new FakeTable("account").Column("accountnumber", FakeColumnType.String).Column("name", FakeColumnType.String);
        for (var i = 1; i <= 12000; i++)
            accounts.Row(("accountnumber", $"k{i:D5}"), ("name", "nnn"));
        var dataverse = new FakeDataverse().Add(accounts);

        var result = await RunAsync(dataverse, new SqlQueryRequest
        {
            Sql = "SELECT TOP 3 name FROM account WHERE LEN(name) > 2 ORDER BY accountnumber",
            EnablePrefetch = true
        });
        await Task.Delay(200); // a background reader, if any, would request the next page now

        Assert.Equal(3, result.Count);
        Assert.Single(dataverse.FetchXml);
        AssertComplete(result);
    }

    [Theory]
    [InlineData("LEN(name) > 1", "aa", "bb")] // filtered by the engine, which keeps both rows
    [InlineData("numberofemployees > 10", "ccc", "dddd")] // filtered by Dataverse
    public async Task FilterLeavesTopRows_OneRequest_ReportsComplete(string where, string firstName, string secondName)
    {
        var dataverse = CreateDataverse();

        var result = await RunAsync(dataverse, new SqlQueryRequest
        {
            Sql = $"SELECT TOP 2 name FROM account WHERE {where} ORDER BY accountnumber",
            PageNumber = 1
        });

        Assert.Equal(new object?[] { firstName, secondName }, FaithfulSelect.Column(result, "name"));
        Assert.Single(dataverse.FetchXml);
        AssertComplete(result);
    }

    [Fact]
    public async Task CallerCapWithoutTop_FilledAtThePageEnd_OneRequest_KeepsTheContinuation()
    {
        // One row more than a Dataverse page, and a cap of exactly one page.
        var accounts = new FakeTable("account").Column("accountnumber", FakeColumnType.String);
        for (var i = 1; i <= 5001; i++)
            accounts.Row(("accountnumber", $"k{i:D4}"));
        var dataverse = new FakeDataverse().Add(accounts);

        var result = await RunAsync(dataverse, new SqlQueryRequest
        {
            Sql = "SELECT accountnumber FROM account ORDER BY accountnumber",
            TopOverride = 5000
        });

        Assert.Equal(5000, result.Count);
        Assert.Equal("k5000", FaithfulSelect.Column(result, "accountnumber")[^1]);
        Assert.Single(dataverse.FetchXml);
        AssertContinuesAfterPageOne(result);
    }

    [Fact]
    public async Task FilteredTopScansInsideAConcatenation_DoNotReportOneInputsContinuation()
    {
        // The last scan's cookie continues that scan only, not the combined result.
        const string fetchXml = "<fetch top=\"2\"><entity name=\"account\"><attribute name=\"name\" /><order attribute=\"accountnumber\" /></entity></fetch>";
        static IQueryPlanNode RejectAll() => new ClientFilterNode(new FetchXmlScanNode(fetchXml, "account", maxRows: 2), _ => false, "none");
        var dataverse = CreateDataverse();
        var plan = new QueryPlanResult
        {
            RootNode = new ConcatenateNode(new[] { RejectAll(), RejectAll() }),
            FetchXml = fetchXml,
            VirtualColumns = new Dictionary<string, VirtualColumnInfo>(),
            EntityLogicalName = "account"
        };

        var result = await new PlanExecutor().ExecuteAsync(plan, new QueryPlanContext(dataverse.CreateQueryExecutor()));

        Assert.Empty(result.Records);
        Assert.Equal(2, dataverse.FetchXml.Count);
        AssertComplete(result);
    }

    [Fact]
    public async Task RawFetchXmlTop_WithoutPageOrCookie_IsSentUnchangedAndReportsComplete()
    {
        const string fetchXml = "<fetch top=\"1\"><entity name=\"account\"><attribute name=\"accountnumber\" /><order attribute=\"accountnumber\" /></entity></fetch>";
        var dataverse = CreateDataverse();
        IQueryExecutor executor = dataverse.CreateQueryExecutor();

        var result = await executor.ExecuteFetchXmlAsync(fetchXml);

        Assert.Equal(fetchXml, Assert.Single(dataverse.FetchXml));
        var row = Assert.Single(result.Records);
        Assert.Equal("k1", row["accountnumber"].Value);
        Assert.Equal(FakeTable.DeterministicId("account", 2), row["accountid"].Value); // k1 is the second row stored
        Assert.Equal(1, result.Count);
        AssertComplete(result);
    }
}
