using PPDS.Cli.Services.Query;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Query.Execution;
using PPDS.Dataverse.Query.Planning;
using PPDS.Dataverse.Query.Planning.Nodes;
using PPDS.Dataverse.Sql.Transpilation;
using Xunit;

namespace PPDS.Cli.Tests.Services.Query.Faithful;

/// <summary>
/// #2112: a query whose TOP (or a FetchXML <c>top</c> run by the engine's scan) is satisfied is complete. Through the real engine and executor against
/// <see cref="FakeDataverse"/>, which answers a <c>count</c>/<c>page</c> request like Dataverse (MoreRecords and a cookie
/// when rows remain), the result reports no more records, no paging cookie and the page it read, after one request.
/// </summary>
[Trait("Category", "Unit")]
public class TopCompletenessTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the TUI's prefetching scan
    public async Task SqlTopBelowThePageSize_OneRequest_ReportsComplete(bool prefetch)
    {
        var dataverse = SelectFixture.Create();
        var service = dataverse.CreateSqlQueryService();

        var result = (await service.ExecuteAsync(new SqlQueryRequest
        {
            Sql = "SELECT TOP 1 accountnumber FROM account ORDER BY accountnumber",
            EnablePrefetch = prefetch
        })).Result;

        Assert.Equal(new object?[] { "k1" }, FaithfulSelect.Column(result, "accountnumber"));
        Assert.Single(dataverse.FetchXml);
        Assert.Contains("count=\"1\"", dataverse.FetchXml[0]);
        Assert.Contains("page=\"1\"", dataverse.FetchXml[0]);
        Assert.False(result.MoreRecords);
        Assert.Null(result.PagingCookie);
        Assert.Equal(1, result.PageNumber);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the TUI's prefetching scan
    public async Task SqlTopBelowTheMatchingRows_ReturnsTheFirstRowOfTheSameQueryWithoutTop(bool prefetch)
    {
        // Control: the same statement without TOP matches exactly two rows, k8 and k10 (text order: k10 first).
        var controlDataverse = SelectFixture.Create();
        var control = (await controlDataverse.CreateSqlQueryService().ExecuteAsync(new SqlQueryRequest
        {
            Sql = "SELECT accountnumber FROM account WHERE numberofemployees > 10 ORDER BY accountnumber",
            EnablePrefetch = prefetch
        })).Result;

        Assert.Equal(new object?[] { "k10", "k8" }, FaithfulSelect.Column(control, "accountnumber"));
        Assert.Single(controlDataverse.FetchXml);
        Assert.False(control.MoreRecords);
        Assert.Null(control.PagingCookie);
        Assert.Equal(1, control.PageNumber);

        // TOP 1 leaves a matching row unread, and the query is still complete.
        var topDataverse = SelectFixture.Create();
        var top = (await topDataverse.CreateSqlQueryService().ExecuteAsync(new SqlQueryRequest
        {
            Sql = "SELECT TOP 1 accountnumber FROM account WHERE numberofemployees > 10 ORDER BY accountnumber",
            EnablePrefetch = prefetch
        })).Result;

        Assert.Equal(new object?[] { "k10" }, FaithfulSelect.Column(top, "accountnumber"));
        Assert.Single(topDataverse.FetchXml);
        Assert.Contains("count=\"1\"", topDataverse.FetchXml[0]);
        Assert.Contains("page=\"1\"", topDataverse.FetchXml[0]);
        Assert.DoesNotContain(" top=", topDataverse.FetchXml[0]);
        Assert.False(top.MoreRecords);
        Assert.Null(top.PagingCookie);
        Assert.Equal(1, top.PageNumber);
    }

    [Fact]
    public async Task SqlTopAboveTheMatchingRows_OneRequest_ReportsComplete()
    {
        var dataverse = SelectFixture.Create();

        var result = (await dataverse.CreateSqlQueryService().ExecuteAsync(new SqlQueryRequest
        {
            Sql = "SELECT TOP 3 accountnumber FROM account WHERE numberofemployees > 10"
        })).Result;

        Assert.Equal(2, result.Count); // k8 and k10
        Assert.Single(dataverse.FetchXml);
        Assert.False(result.MoreRecords);
        Assert.Null(result.PagingCookie);
        Assert.Equal(1, result.PageNumber);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the TUI's prefetching scan
    public async Task FetchXmlTopBelowThePageSize_ThroughTheEngineScan_OneRequest_ReportsComplete(bool prefetch)
    {
        // A FetchXML top run by the query engine: the scan sends it as count with page 1, which Dataverse answers with
        // MoreRecords and a cookie while rows remain. The executor here is the product's QueryExecutor over the fake.
        const string fetchXml = "<fetch top=\"1\"><entity name=\"account\"><attribute name=\"accountnumber\" /><order attribute=\"accountnumber\" /></entity></fetch>";
        var dataverse = SelectFixture.Create();
        IQueryPlanNode root = new FetchXmlScanNode(fetchXml, "account", maxRows: 1);
        if (prefetch)
            root = new PrefetchScanNode(root);
        var plan = new QueryPlanResult
        {
            RootNode = root,
            FetchXml = fetchXml,
            VirtualColumns = new Dictionary<string, VirtualColumnInfo>(),
            EntityLogicalName = "account"
        };

        var result = await new PlanExecutor().ExecuteAsync(plan, new QueryPlanContext(dataverse.CreateQueryExecutor()));

        Assert.Equal(new object?[] { "k1" }, FaithfulSelect.Column(result, "accountnumber"));
        Assert.Single(dataverse.FetchXml);
        Assert.Contains("count=\"1\"", dataverse.FetchXml[0]);
        Assert.Contains("page=\"1\"", dataverse.FetchXml[0]);
        Assert.False(result.MoreRecords);
        Assert.Null(result.PagingCookie);
        Assert.Equal(1, result.PageNumber);
    }
}
