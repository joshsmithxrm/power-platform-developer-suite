using PPDS.Cli.Services.Query;
using PPDS.Dataverse.Query;
using Xunit;

namespace PPDS.Cli.Tests.Services.Query.Faithful;

/// <summary>
/// #2112: a query whose TOP (or FetchXML <c>top</c>) is satisfied is complete. Through the real engine and executor against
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

    [Fact]
    public async Task FetchXmlTopBelowThePageSize_OneRequest_ReportsComplete()
    {
        var dataverse = SelectFixture.Create();
        var executor = dataverse.CreateQueryExecutor();

        var result = await executor.ExecuteFetchXmlAsync(
            "<fetch top=\"1\"><entity name=\"account\"><attribute name=\"accountnumber\" /><order attribute=\"accountnumber\" /></entity></fetch>");

        Assert.Equal(new object?[] { "k1" }, FaithfulSelect.Column(result, "accountnumber"));
        Assert.Single(dataverse.FetchXml);
        Assert.Contains("top=\"1\"", dataverse.FetchXml[0]);
        Assert.False(result.MoreRecords);
        Assert.Null(result.PagingCookie);
        Assert.Equal(1, result.PageNumber);
    }
}
