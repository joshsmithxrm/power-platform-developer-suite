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
        return new EntityCollection([new Entity("solution", Guid.NewGuid())]) { EntityName = "solution", MoreRecords = _sent.Count < _pages, PagingCookie = "<cookie from=\"dataverse\" />" };
    }

    /// <summary>The orders of the query as sent, each as <c>table: column</c>, in the order of the document.</summary>
    private static string[] Orders(string fetchXml)
        => XDocument.Parse(fetchXml).Descendants("order")
            .Select(o => $"{o.Parent!.Attribute("name")!.Value}: {(o.Attribute("entityname") is { } of ? of.Value + "." : "")}{o.Attribute("attribute")!.Value}{(o.Attribute("descending")?.Value == "true" ? " desc" : "")}")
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
            ["dependency: dependencyid", "solutioncomponent: solutioncomponentid", "publisheraddress: publisheraddressid"], // as they stand in the document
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

    /// <summary>These are complete as they are, and Dataverse refuses the added order.</summary>
    [Theory]
    [InlineData("aggregate='true'", "")]
    [InlineData("", "link-type='exists'")]
    [InlineData("", "link-type='in'")]
    [InlineData("", "link-type='any'")]
    [InlineData("", "link-type='not any'")]
    [InlineData("", "link-type='matchfirstrowusingcrossapply'")]
    public async Task OtherKindsOfQueriesAndLinks_AreSentAsWritten_WithTheirCookie(string ofFetch, string ofLink)
    {
        var query = Fetch($"<link-entity name='solutioncomponent' from='solutionid' to='solutionid' {ofLink}/>", ofFetch);

        await _executor.ExecuteFetchXmlAsync(query, pageNumber: 2, pagingCookie: "<cookie />");

        Assert.Empty(Orders(Assert.Single(_sent)));
        Assert.Equal("<cookie />", XDocument.Parse(_sent[0]).Root!.Attribute("paging-cookie")?.Value);
        Assert.Empty(_tablesAsked);
    }

    /// <summary>Dataverse refuses an order inside an exists link, also on an inner link nested in it.</summary>
    [Theory]
    [InlineData("exists")]
    [InlineData("any")]
    public async Task ALinkBelowALinkThatGivesNoRows_GetsNoOrder(string type)
    {
        await _executor.ExecuteFetchXmlAsync(Fetch(
            $"<link-entity name='solutioncomponent' from='solutionid' to='solutionid' link-type='{type}'>" +
            "<link-entity name='dependency' from='dependentcomponentobjectid' to='objectid'/></link-entity>"));

        Assert.Empty(Orders(Assert.Single(_sent)));
        Assert.Empty(_tablesAsked);
    }

    /// <summary>
    /// A distinct query gets no order, which would change its rows, but with the ids among its columns it loses rows
    /// with the cookie as well (seen: 23,935 of 25,650). It is read by the page number.
    /// </summary>
    [Theory]
    [InlineData("distinct='true'")]
    [InlineData("distinct='1'")]
    public async Task ADistinctQueryWithSuchALink_GetsNoOrder_AndIsReadWithoutTheCookie(string distinct)
    {
        var query = Fetch("<order attribute='uniquename'/>" + Components, distinct + " page='2' paging-cookie='&lt;cookie written=&quot;1&quot; /&gt;'");

        var result = await _executor.ExecuteFetchXmlAsync(query, pageNumber: 2, pagingCookie: "<cookie given=\"1\" />");

        var sent = XDocument.Parse(Assert.Single(_sent)).Root!;
        Assert.Equal(["solution: uniquename"], Orders(_sent[0]));
        Assert.Equal("2", sent.Attribute("page")?.Value);
        Assert.Null(sent.Attribute("paging-cookie"));
        Assert.Equal(2, result.PageNumber);
    }

    [Fact]
    public async Task ADistinctQueryWithALinkToOneRecord_KeepsItsCookie()
    {
        var query = Fetch("<link-entity name='publisher' from='publisherid' to='publisherid'/>", "distinct='true'");

        await _executor.ExecuteFetchXmlAsync(query, pageNumber: 2, pagingCookie: "<cookie />");

        Assert.Equal("<cookie />", XDocument.Parse(Assert.Single(_sent)).Root!.Attribute("paging-cookie")?.Value);
    }

    /// <summary>A cookie from an earlier version, given or written in the query, would start the loss again.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task AGivenOrWrittenCookie_IsNotSentBesideTheOrder(int page)
    {
        var query = Fetch(Components, "paging-cookie='&lt;cookie written=&quot;1&quot; /&gt;'");

        await _executor.ExecuteFetchXmlAsync(query, page, "<cookie given=\"1\" />");

        var sent = XDocument.Parse(Assert.Single(_sent)).Root!;
        Assert.Null(sent.Attribute("paging-cookie"));
        Assert.Equal(page.ToString(), sent.Attribute("page")?.Value);
        Assert.Equal(["solutioncomponent: solutioncomponentid"], Orders(_sent[0]));
    }

    [Fact]
    public async Task AllPages_DoNotPassOnTheCookieThatAStandInReturns()
    {
        _pages = 3;

        await _executor.ExecuteFetchXmlAllPagesAsync(Fetch(Components), maxRecords: null);

        Assert.Equal(["1", "2", "3"], _sent.Select(sent => XDocument.Parse(sent).Root!.Attribute("page")?.Value));
        Assert.All(_sent, sent => Assert.Null(XDocument.Parse(sent).Root!.Attribute("paging-cookie")));
    }

    /// <summary>Without from, Dataverse joins by the linked table's own id (seen), so there is one record for each row.</summary>
    [Fact]
    public async Task ALinkWithoutFrom_IsALinkToOneRecord_AndALinkWithoutTo_IsOrdered()
    {
        await _executor.ExecuteFetchXmlAsync(Fetch("<link-entity name='publisher' to='publisherid'/>"));
        await _executor.ExecuteFetchXmlAsync(Fetch("<link-entity name='solutioncomponent' from='solutionid'/>"));

        Assert.Empty(Orders(_sent[0]));
        Assert.Equal(["solutioncomponent: solutioncomponentid"], Orders(_sent[1]));
    }

    /// <summary>A natural link loses rows like an inner one and takes the order (seen).</summary>
    [Fact]
    public async Task ANaturalLink_IsOrderedLikeAnInnerOne()
    {
        await _executor.ExecuteFetchXmlAsync(Fetch("<link-entity name='solutioncomponent' from='solutionid' to='solutionid' link-type='natural'/>"));

        Assert.Equal(["solutioncomponent: solutioncomponentid"], Orders(Assert.Single(_sent)));
    }

    /// <summary>
    /// Dataverse sorts by the orders of the main table, then by those of each link as they stand in the query. An id
    /// added to an outer link would come before the order of an inner one and overrule it (seen: 401 breaks in
    /// assembly, type, step sorted by the step's rank). Then all orders go to the main table, the query's own first.
    /// </summary>
    [Fact]
    public async Task AnOrderInADeeperLink_StaysAheadOfTheAddedIds()
    {
        await _executor.ExecuteFetchXmlAsync(
            "<fetch><entity name='pluginassembly'><order attribute='name'/>" +
            "<link-entity name='plugintype' from='pluginassemblyid' to='pluginassemblyid'><attribute name='typename'/>" +
            "<link-entity name='sdkmessageprocessingstep' from='plugintypeid' to='plugintypeid' alias='s'><order attribute='rank' descending='true'/></link-entity>" +
            "</link-entity></entity></fetch>");

        // plugintype1: named so before, because the link returns a column.
        Assert.Equal(
            ["pluginassembly: name", "pluginassembly: s.rank desc", "pluginassembly: plugintype1.plugintypeid", "pluginassembly: s.sdkmessageprocessingstepid"],
            Orders(Assert.Single(_sent)));
    }

    [Fact]
    public async Task AnOrderInALaterLinkSideBySide_StaysAheadOfTheAddedIds_AndALinkWithoutAliasIsNamedByItsTable()
    {
        await _executor.ExecuteFetchXmlAsync(Fetch(
            "<link-entity name='solutioncomponent' from='solutionid' to='solutionid'><order attribute='componenttype'/></link-entity>" +
            "<link-entity name='dependency' from='x' to='solutionid'/>" +
            "<link-entity name='publisher' from='publisherid' to='publisherid' alias='p'><order attribute='friendlyname'/></link-entity>"));

        var sent = Assert.Single(_sent);
        Assert.Equal(
            ["solution: solutioncomponent.componenttype", "solution: p.friendlyname", "solution: solutioncomponent.solutioncomponentid", "solution: dependency.dependencyid"],
            Orders(sent));
        Assert.Equal(
            [null, null, "p"],
            XDocument.Parse(sent).Descendants("link-entity").Select(link => link.Attribute("alias")?.Value));
    }

    [Fact]
    public async Task TwoLinksToOneTableWithoutAlias_GetTheAliasDataverseWouldGiveThem()
    {
        await _executor.ExecuteFetchXmlAsync(Fetch(
            "<link-entity name='solutioncomponent' from='solutionid' to='solutionid'/>" +
            "<link-entity name='solutioncomponent' from='rootsolutioncomponentid' to='solutionid'><order attribute='componenttype'/></link-entity>"));

        Assert.Equal(
            ["solution: solutioncomponent2.componenttype", "solution: solutioncomponent1.solutioncomponentid", "solution: solutioncomponent2.solutioncomponentid"],
            Orders(Assert.Single(_sent)));
    }

    /// <summary>Seen: with the id in the link as well, Dataverse refuses the query ("specified more than once in the order by list").</summary>
    [Fact]
    public async Task AnOrderByThatIdFromTheMainTable_ByTheTableOfALinkWithoutAlias_CountsAsOrdered()
    {
        await _executor.ExecuteFetchXmlAsync(Fetch(
            "<order entityname='solutioncomponent' attribute='solutioncomponentid'/><link-entity name='solutioncomponent' from='solutionid' to='solutionid'/>"));
        // A link that returns a column is given the alias solutioncomponent1 before it is sent; the table still names it.
        await _executor.ExecuteFetchXmlAsync(Fetch(
            "<order entityname='solutioncomponent' attribute='solutioncomponentid'/>" +
            "<link-entity name='solutioncomponent' from='solutionid' to='solutionid'><attribute name='objectid'/></link-entity>"));

        Assert.Equal(["solution: solutioncomponent.solutioncomponentid"], Orders(_sent[0]));
        Assert.Equal(["solution: solutioncomponent.solutioncomponentid"], Orders(_sent[1]));
        Assert.Equal("solutioncomponent1", XDocument.Parse(_sent[1]).Descendants("link-entity").Single().Attribute("alias")?.Value);
    }

    [Fact]
    public async Task AnOrderInAnEarlierLink_StaysWhereItIs()
    {
        await _executor.ExecuteFetchXmlAsync(Fetch(
            "<link-entity name='publisher' from='publisherid' to='publisherid'><order attribute='friendlyname'/></link-entity>" + Components));

        Assert.Equal(["publisher: friendlyname", "solutioncomponent: solutioncomponentid"], Orders(Assert.Single(_sent)));
    }

    /// <summary>
    /// With the linked id among its columns a distinct query loses rows by the page number too (25,611 different rows
    /// of 25,650 at 500 a page) and is complete with the order, which changes nothing about which rows are different.
    /// </summary>
    [Theory]
    [InlineData("<attribute name='SolutionComponentId'/>")]
    [InlineData("<all-attributes/>")]
    public async Task ADistinctQueryThatReturnsTheLinkedId_GetsTheOrder(string columns)
    {
        await _executor.ExecuteFetchXmlAsync(
            Fetch($"<link-entity name='solutioncomponent' from='solutionid' to='solutionid' alias='c'>{columns}</link-entity>", "distinct='true'"),
            pageNumber: 2, pagingCookie: "<cookie />");

        var sent = Assert.Single(_sent);
        Assert.Equal(["solutioncomponent: solutioncomponentid"], Orders(sent));
        Assert.Null(XDocument.Parse(sent).Root!.Attribute("paging-cookie"));
    }

    [Fact]
    public async Task AnOrderByThatIdFromTheMainTable_ByTheLinksAlias_CountsAsOrdered()
    {
        await _executor.ExecuteFetchXmlAsync(Fetch("<order entityname='C' attribute='SolutionComponentId'/>" + Components));

        Assert.Equal(["solution: C.SolutionComponentId"], Orders(Assert.Single(_sent)));
    }

    /// <summary>The stand-in returns a cookie on every page, as Dataverse does for a distinct query that got no order.</summary>
    [Fact]
    public async Task TheResult_HasNoCookie_WhenTheQueryIsReadWithoutOne()
    {
        _pages = 2;

        var linked = await _executor.ExecuteFetchXmlAsync(Fetch(Components));
        var oneRecord = await _executor.ExecuteFetchXmlAsync(Fetch("<link-entity name='publisher' from='publisherid' to='publisherid'/>"));

        Assert.True(linked.MoreRecords);
        Assert.Null(linked.PagingCookie);
        Assert.NotNull(oneRecord.PagingCookie);
    }

    /// <summary>Read by the page number, a distinct query without an order can repeat rows and miss others (#2413).</summary>
    [Fact]
    public async Task AllPages_OfADistinctQueryWithSuchALinkAndNoOrder_AreRefusedAfterTheFirst()
    {
        _pages = 3;

        var refusal = await Assert.ThrowsAsync<QueryExecutionException>(
            () => _executor.ExecuteFetchXmlAllPagesAsync(Fetch(Components, "distinct='true'"), maxRecords: null));

        Assert.Contains("A distinct or grouped query needs an order", refusal.Message);
        Assert.Single(_sent);
    }

    /// <summary>The order that was added is an order to page by: the read must not stop and ask for one.</summary>
    [Fact]
    public async Task AllPages_OfADistinctQueryThatReturnsTheLinkedId_AreRead_ThoughTheQueryAsWrittenHasNoOrder()
    {
        _pages = 3;

        var result = await _executor.ExecuteFetchXmlAllPagesAsync(
            Fetch("<link-entity name='solutioncomponent' from='solutionid' to='solutionid'><attribute name='solutioncomponentid'/></link-entity>", "distinct='true'"),
            maxRecords: null);

        Assert.Equal(3, _sent.Count);
        Assert.False(result.MoreRecords);
    }

    /// <summary>The result names the query as it was sent, so that a caller can see that it has an order to page by.</summary>
    [Fact]
    public async Task TheResult_NamesTheQueryWithItsAddedOrder()
    {
        var result = await _executor.ExecuteFetchXmlAsync(Fetch(Components));

        Assert.Equal(["solutioncomponent: solutioncomponentid"], Orders(result.ExecutedFetchXml!));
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

    /// <summary>Someone with few rights must not lose a query of one page, or a top query, that is complete today.</summary>
    [Theory]
    [InlineData(null, "")]
    [InlineData(1, "")]
    [InlineData(null, "top='1'")]
    public async Task ATableThatDataverseDoesNotDescribe_LeavesTheFirstPageAsWritten(int? page, string ofFetch)
    {
        var query = Fetch("<link-entity name='refused' from='solutionid' to='solutionid'/>", ofFetch);

        await _executor.ExecuteFetchXmlAsync(query, page);

        Assert.Empty(Orders(Assert.Single(_sent)));
    }

    [Fact]
    public async Task ATableThatDataverseDoesNotDescribe_StopsALaterPage_InsteadOfSendingItWithoutTheOrder()
    {
        var refusal = await Assert.ThrowsAsync<QueryExecutionException>(() => _executor.ExecuteFetchXmlAsync(
            Fetch("<link-entity name='refused' from='solutionid' to='solutionid'/>"), pageNumber: 2));

        Assert.Equal(QueryErrorCode.ExecutionFailed, refusal.ErrorCode);
        Assert.Contains("Dataverse did not describe the table refused that the query links to: Missing prvReadEntity.", refusal.Message);
        Assert.Contains("so page 2 was not read", refusal.Message);
        Assert.Empty(_sent);
    }
}
