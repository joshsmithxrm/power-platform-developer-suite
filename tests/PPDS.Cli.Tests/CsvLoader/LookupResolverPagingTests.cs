using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.CsvLoader;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.CsvLoader;

/// <summary>
/// The records a lookup is matched against are read page by page. Without an order Dataverse promises none, so a page
/// could repeat one record and leave out another, and a record left out can hide that a key is not unique.
/// </summary>
[Trait("Category", "Unit")]
public sealed class LookupResolverPagingTests
{
    [Fact]
    public async Task PreloadLookups_ReadsEveryPageInTheOrderOfTheTablesPrimaryId()
    {
        var first = new Entity("task", Guid.NewGuid()) { ["subject"] = "same" };
        var second = new Entity("task", Guid.NewGuid()) { ["subject"] = "same" };
        var queries = new List<(int Page, string? Cookie, string[] Orders)>();
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest request, CancellationToken _) =>
            {
                var metadata = new EntityMetadata { LogicalName = ((RetrieveEntityRequest)request).LogicalName };
                typeof(EntityMetadata).GetProperty("PrimaryIdAttribute")!.SetValue(metadata, "activityid"); // not "taskid"
                return new RetrieveEntityResponse { Results = { ["EntityMetadata"] = metadata } };
            });
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase q, CancellationToken _) =>
            {
                var query = (QueryExpression)q;
                queries.Add((query.PageInfo.PageNumber, query.PageInfo.PagingCookie, query.Orders.Select(o => o.AttributeName).ToArray()));
                var page = query.PageInfo.PageNumber;
                return new EntityCollection([page == 1 ? first : second]) { MoreRecords = page == 1, PagingCookie = $"cookie{page}" };
            });
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        var config = new LookupConfig { Entity = "task", MatchBy = "field", KeyField = "subject" };
        var resolver = new LookupResolver(pool.Object);

        await resolver.PreloadLookupsAsync([("test_taskid", config)]);

        Assert.Equal([(1, null), (2, "cookie1")], queries.Select(q => (q.Page, q.Cookie)));
        Assert.All(queries, q => Assert.Equal(["activityid"], q.Orders));
    }
}
