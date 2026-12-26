using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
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
/// A query from a parent table with a link to its many side loses rows over several pages, whatever its order, and
/// Dataverse still says that no more follow (seen: 5,000 of 26,769 solutions with their components). With the linked
/// rows' id as the last order inside the link, every row comes exactly once.
/// </summary>
[Trait("Category", "PlanUnit")]
public class QueryExecutorLinkedRowsOrderTests
{
    private readonly List<string> _sent = [];
    private readonly List<string> _tablesAsked = [];
    private readonly QueryExecutor _executor;
    private int _pages = 1;

    public QueryExecutorLinkedRowsOrderTests()
    {
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase q, CancellationToken _) => Rows(((FetchExpression)q).Query));
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest r, CancellationToken _) =>
            {
                if (r is not RetrieveEntityRequest table)
                {
                    return new RetrieveMultipleResponse
                    {
                        Results = { ["EntityCollection"] = Rows(((FetchExpression)((RetrieveMultipleRequest)r).Query).Query) }
                    };
                }

                _tablesAsked.Add(table.LogicalName);
                return table.LogicalName == "refused"
                    ? throw new FaultException<OrganizationServiceFault>(new OrganizationServiceFault(), "Missing prvReadEntity.")
                    : TableDescriptions.Answer(table);
            });
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(client.Object);
        _executor = new QueryExecutor(pool.Object);
    }

    private EntityCollection Rows(string fetchXml)
    {
        _sent.Add(fetchXml);
        return new EntityCollection([new Entity("solution", Guid.NewGuid())]) { EntityName = "solution", MoreRecords = _sent.Count < _pages };
    }

    /// <summary>The orders of the query as sent, each as <c>table: column</c>, in the order of the document.</summary>
    private static string[] Orders(string fetchXml)
        => XDocument.Parse(fetchXml).Descendants("order")
            .Select(o => $"{o.Parent!.Attribute("name")!.Value}: {o.Attribute("attribute")!.Value}{(o.Attribute("descending")?.Value == "true" ? " desc" : "")}")
            .ToArray();

    private static string Fetch(string content, string attributes = "")
        => $"<fetch {attributes}><entity name='solution'><attribute name='uniquename'/>{content}</entity></fetch>";

    private const string Components = "<link-entity name='solutioncomponent' from='solutionid' to='solutionid' alias='c'><attribute name='objectid'/></link-entity>";

    [Fact]
    public async Task ALinkToManyRows_GetsTheLinkedRowsIdAsItsOrder_AndTheMainTableNone()
    {
        await _executor.ExecuteFetchXmlAsync(Fetch(Components));

        Assert.Equal(["solutioncomponent: solutioncomponentid"], Orders(Assert.Single(_sent)));
        Assert.Equal(["solutioncomponent"], _tablesAsked);
    }

    [Fact]
    public async Task TheOrdersOfTheQuery_StayFirst()
    {
        await _executor.ExecuteFetchXmlAsync(Fetch(
            "<order attribute='uniquename' descending='true'/>" +
            "<link-entity name='solutioncomponent' from='solutionid' to='solutionid'><order attribute='componenttype'/><attribute name='objectid'/></link-entity>"));

        Assert.Equal(
            ["solution: uniquename desc", "solutioncomponent: componenttype", "solutioncomponent: solutioncomponentid"],
            Orders(Assert.Single(_sent)));
    }

    [Fact]
    public async Task NestedLinksAndLinksSideBySide_EachGetTheirOwn_AndALinkToOneRecordNone()
    {
        await _executor.ExecuteFetchXmlAsync(Fetch(
            "<link-entity name='solutioncomponent' from='solutionid' to='solutionid'>" +
            "<link-entity name='dependency' from='dependentcomponentobjectid' to='objectid'/></link-entity>" +
            "<link-entity name='publisher' from='publisherid' to='publisherid'>" +
            "<link-entity name='publisheraddress' from='parentid' to='publisherid' link-type='outer'/></link-entity>"));

        Assert.Equal(
            ["dependency: dependencyid", "solutioncomponent: solutioncomponentid", "publisheraddress: publisheraddressid"],
            Orders(Assert.Single(_sent)));
    }

    [Fact]
    public async Task AnOrderByThatIdThatTheQueryHas_IsNotRepeated_AndNamesInCapitalsAreAskedInLowerCase()
    {
        await _executor.ExecuteFetchXmlAsync(Fetch(
            "<link-entity name='SolutionComponent' from='SolutionId' to='solutionid'><order attribute='SolutionComponentId' descending='true'/></link-entity>"));

        Assert.Equal(["SolutionComponent: SolutionComponentId desc"], Orders(Assert.Single(_sent)));
        Assert.Equal(["solutioncomponent"], _tablesAsked);
    }

    /// <summary>These are complete as they are; the added order makes them wrong or Dataverse refuses it.</summary>
    [Theory]
    [InlineData("distinct='true'", "")]
    [InlineData("distinct='1'", "")]
    [InlineData("aggregate='true'", "")]
    [InlineData("", "link-type='exists'")]
    [InlineData("", "link-type='in'")]
    [InlineData("", "link-type='any'")]
    [InlineData("", "link-type='not any'")]
    [InlineData("", "link-type='matchfirstrowusingcrossapply'")]
    public async Task OtherKindsOfQueriesAndLinks_AreSentAsWritten(string ofFetch, string ofLink)
    {
        var query = Fetch($"<link-entity name='solutioncomponent' from='solutionid' to='solutionid' {ofLink}/>", ofFetch);

        await _executor.ExecuteFetchXmlAsync(query);

        Assert.Empty(Orders(Assert.Single(_sent)));
        Assert.Empty(_tablesAsked);
    }

    [Fact]
    public async Task ALinkToOneRecord_GetsNoOrder()
    {
        var query = Fetch("<link-entity name='publisher' from='publisherid' to='publisherid'><attribute name='friendlyname'/></link-entity>");

        await _executor.ExecuteFetchXmlAsync(query);

        Assert.Empty(Orders(Assert.Single(_sent)));
        Assert.Equal(["publisher"], _tablesAsked);
    }

    [Fact]
    public async Task EveryPageHasTheOrder_AndTheTableIsAskedOnce()
    {
        _pages = 3;

        await _executor.ExecuteFetchXmlAllPagesAsync(Fetch(Components), maxRecords: null);

        Assert.Equal(3, _sent.Count);
        Assert.All(_sent, sent => Assert.Equal(["solutioncomponent: solutioncomponentid"], Orders(sent)));
        Assert.Equal(["solutioncomponent"], _tablesAsked);
    }

    [Fact]
    public async Task WithExecutionOptions_TheOrderIsAddedToo()
    {
        await _executor.ExecuteFetchXmlAsync(Fetch(Components), null, null, false, new QueryExecutionOptions { BypassPlugins = true });

        Assert.Equal(["solutioncomponent: solutioncomponentid"], Orders(Assert.Single(_sent)));
    }

    [Fact]
    public async Task ATableThatDataverseDoesNotDescribe_StopsTheQuery_InsteadOfSendingItWithoutTheOrder()
    {
        var refusal = await Assert.ThrowsAsync<QueryExecutionException>(() => _executor.ExecuteFetchXmlAsync(
            Fetch("<link-entity name='refused' from='solutionid' to='solutionid'/>")));

        Assert.Equal(QueryErrorCode.ExecutionFailed, refusal.ErrorCode);
        Assert.Contains("Dataverse did not describe the table refused that the query links to: Missing prvReadEntity.", refusal.Message);
        Assert.Empty(_sent);
    }
}
