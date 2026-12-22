using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Query;
using Xunit;

namespace PPDS.Dataverse.Tests.Query;

/// <summary>
/// <see cref="QueryExecutor.ExecuteFetchXmlAllPagesAsync(string, int?, QueryExecutionOptions?, CancellationToken)"/>
/// applies the execution options to every page it requests (#1736).
/// </summary>
[Trait("Category", "PlanUnit")]
public class QueryExecutorAllPagesOptionsTests
{
    private const string ValidFetchXml =
        "<fetch><entity name=\"account\"><attribute name=\"name\" /></entity></fetch>";

    private static EntityCollection BuildPage(int count, bool moreRecords, string? pagingCookie)
    {
        var entities = new List<Entity>(count);
        for (var i = 0; i < count; i++)
        {
            var e = new Entity("account", Guid.NewGuid());
            e["name"] = $"row-{i}";
            entities.Add(e);
        }

        return new EntityCollection(entities)
        {
            EntityName = "account",
            MoreRecords = moreRecords,
            PagingCookie = pagingCookie ?? string.Empty
        };
    }

    [Fact]
    public async Task ExecuteFetchXmlAllPagesAsync_AppliesExecutionOptions_ToEveryPage()
    {
        var pages = new[]
        {
            BuildPage(5000, moreRecords: true, pagingCookie: "cookie-1"),
            BuildPage(3, moreRecords: false, pagingCookie: null)
        };
        var requests = new List<RetrieveMultipleRequest>();
        var mockClient = new Mock<IPooledClient>();
        mockClient
            .Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Returns<OrganizationRequest, CancellationToken>((r, _) =>
            {
                var request = (RetrieveMultipleRequest)r;
                var response = new RetrieveMultipleResponse();
                response.Results["EntityCollection"] = pages[requests.Count];
                requests.Add(request);
                return Task.FromResult<OrganizationResponse>(response);
            });
        var mockPool = new Mock<IDataverseConnectionPool>();
        mockPool
            .Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockClient.Object);
        var executor = new QueryExecutor(mockPool.Object);

        var result = await executor.ExecuteFetchXmlAllPagesAsync(
            ValidFetchXml,
            maxRecords: null,
            new QueryExecutionOptions { BypassPlugins = true, BypassFlows = true });

        Assert.Equal(5003, result.Count);
        Assert.False(result.MoreRecords);
        Assert.Equal(2, requests.Count);
        Assert.All(requests, r =>
        {
            Assert.Equal(true, r.Parameters["BypassCustomPluginExecution"]);
            Assert.Equal(true, r.Parameters["SuppressCallbackRegistrationExpanderJob"]);
        });
        Assert.Contains("paging-cookie=\"cookie-1\"", ((FetchExpression)requests[1].Query).Query);
        mockClient.Verify(
            c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public void ExecuteFetchXmlAllPagesAsync_WithExecutionOptions_HasNoDefaultImplementation()
    {
        // As for the ExecuteFetchXmlAsync options overload (#1741): a default body that dropped the
        // options would silently undo BypassPlugins and BypassFlows for a custom implementation.
        var method = typeof(IQueryExecutor).GetMethod(
            nameof(IQueryExecutor.ExecuteFetchXmlAllPagesAsync),
            new[] { typeof(string), typeof(int?), typeof(QueryExecutionOptions), typeof(CancellationToken) });

        Assert.NotNull(method);
        Assert.True(method!.IsAbstract, "IQueryExecutor must supply no default implementation of the options overload.");
    }
}
