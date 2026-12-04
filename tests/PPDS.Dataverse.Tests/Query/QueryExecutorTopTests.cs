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
/// #2112: a FetchXML sent with <c>top</c> cannot be paged, so its result reports no continuation whatever the response
/// carries. Whether Dataverse sets MoreRecords and a cookie on a <c>top</c> response has not been observed; these tests
/// take the case where it does.
/// </summary>
[Trait("Category", "PlanUnit")]
public class QueryExecutorTopTests
{
    private const string TopOneFetchXml =
        "<fetch top=\"1\"><entity name=\"systemuser\"><attribute name=\"systemuserid\" /></entity></fetch>";

    private static EntityCollection OneRowWithContinuation()
    {
        var entity = new Entity("systemuser", Guid.NewGuid());
        entity["systemuserid"] = entity.Id;
        return new EntityCollection(new List<Entity> { entity })
        {
            EntityName = "systemuser",
            MoreRecords = true,
            PagingCookie = "<cookie page=\"1\"><systemuserid last=\"{00000000-0000-0000-0000-000000000002}\" /></cookie>"
        };
    }

    private static (QueryExecutor Executor, Mock<IPooledClient> Client, List<string> Sent) Create()
    {
        var sent = new List<string>();
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Callback<QueryBase, CancellationToken>((q, _) => sent.Add(((FetchExpression)q).Query))
            .ReturnsAsync(() => OneRowWithContinuation());
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Callback<OrganizationRequest, CancellationToken>((r, _) => sent.Add(((FetchExpression)((RetrieveMultipleRequest)r).Query).Query))
            .ReturnsAsync(() =>
            {
                var response = new RetrieveMultipleResponse();
                response.Results["EntityCollection"] = OneRowWithContinuation();
                return response;
            });

        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(client.Object);
        return (new QueryExecutor(pool.Object), client, sent);
    }

    [Fact]
    public async Task FetchWithTop_ReportsNoContinuation()
    {
        var (executor, _, sent) = Create();

        var result = await executor.ExecuteFetchXmlAsync(TopOneFetchXml);

        Assert.Single(sent);
        Assert.Contains("top=\"1\"", sent[0]);
        Assert.Single(result.Records);
        Assert.False(result.MoreRecords);
        Assert.Null(result.PagingCookie);
        Assert.Equal(1, result.PageNumber);
    }

    [Fact]
    public async Task FetchWithTop_WithExecutionOptions_ReportsNoContinuation()
    {
        var (executor, _, sent) = Create();

        var result = await executor.ExecuteFetchXmlAsync(
            TopOneFetchXml, null, null, false, new QueryExecutionOptions { BypassPlugins = true });

        Assert.Single(sent);
        Assert.Contains("top=\"1\"", sent[0]);
        Assert.False(result.MoreRecords);
        Assert.Null(result.PagingCookie);
        Assert.Equal(1, result.PageNumber);
    }

    [Fact]
    public async Task FetchWithTop_CallerPaged_IsSentWithCountAndKeepsTheResponsesContinuation()
    {
        // With a page number the top goes out as count (Dataverse rejects top with page): that request is a page of
        // the query, so its continuation is reported as Dataverse returned it.
        var (executor, _, sent) = Create();

        var result = await executor.ExecuteFetchXmlAsync(TopOneFetchXml, pageNumber: 1);

        Assert.Single(sent);
        Assert.DoesNotContain("top=", sent[0]);
        Assert.Contains("count=\"1\"", sent[0]);
        Assert.True(result.MoreRecords);
        Assert.NotNull(result.PagingCookie);
    }
}
