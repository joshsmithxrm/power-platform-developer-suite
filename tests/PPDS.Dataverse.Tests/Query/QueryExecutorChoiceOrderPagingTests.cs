using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Query.Execution;
using Xunit;

namespace PPDS.Dataverse.Tests.Query;

/// <summary>
/// Paged with the cookie, a query sorted by a choice column loses rows between the pages and Dataverse still says that
/// no more follow (seen: 22,301 of 26,771). Such a query is paged by the page number alone.
/// </summary>
[Trait("Category", "PlanUnit")]
public class QueryExecutorChoiceOrderPagingTests
{
    private const string ByChoice =
        "<fetch><entity name=\"solutioncomponent\"><attribute name=\"objectid\" /><order attribute=\"componenttype\" /></entity></fetch>";
    private const string ByText =
        "<fetch><entity name=\"solutioncomponent\"><attribute name=\"objectid\" /><order attribute=\"objectid\" /></entity></fetch>";
    private const string RawOrder =
        "<fetch useraworderby=\"true\"><entity name=\"solutioncomponent\"><attribute name=\"objectid\" /><order attribute=\"objectid\" /></entity></fetch>";
    // Joined by the linked table's own id, so one record each: a link to several rows is read without the cookie anyway.
    private const string ByChoiceOfJoinedTable =
        "<fetch><entity name=\"solution\"><attribute name=\"uniquename\" /><link-entity name=\"solutioncomponent\" from=\"solutioncomponentid\" to=\"x\" alias=\"c\">" +
        "<order attribute=\"componenttype\" /></link-entity></entity></fetch>";

    private const string ByChoiceOfJoinedTableFromTheMainTable =
        "<fetch><entity name=\"solution\"><attribute name=\"uniquename\" /><order entityname=\"c\" attribute=\"componenttype\" />" +
        "<link-entity name=\"solutioncomponent\" from=\"solutioncomponentid\" to=\"x\" alias=\"c\" /></entity></fetch>";

    private readonly List<string> _sent = [];
    private readonly List<string> _columnsAsked = [];
    private readonly Mock<IPooledClient> _client = new();
    private readonly QueryExecutor _executor;
    private Func<int, EntityCollection> _page = _ => Page(1, more: false);

    public QueryExecutorChoiceOrderPagingTests()
    {
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase q, CancellationToken _) =>
            {
                _sent.Add(((FetchExpression)q).Query);
                return _page(_sent.Count);
            });
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest r, CancellationToken _) =>
            {
                if (r is RetrieveEntityRequest table)
                {
                    return TableDescriptions.Answer(table);
                }

                var request = (RetrieveAttributeRequest)r;
                _columnsAsked.Add($"{request.EntityLogicalName}.{request.LogicalName}");
                if (request.LogicalName == "refused")
                {
                    throw new FaultException<OrganizationServiceFault>(new OrganizationServiceFault(), "Missing prvReadAttribute.");
                }

                AttributeMetadata column = request.LogicalName == "componenttype" ? new PicklistAttributeMetadata() : new StringAttributeMetadata();
                return new RetrieveAttributeResponse { Results = { ["AttributeMetadata"] = column } };
            });
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(_client.Object);
        _executor = new QueryExecutor(pool.Object);
    }

    private static EntityCollection Page(int rows, bool more, string cookie = "cookie")
        => new(Enumerable.Range(0, rows).Select(_ => new Entity("solutioncomponent", Guid.NewGuid()) { ["objectid"] = Guid.NewGuid() }).ToList())
        {
            EntityName = "solutioncomponent", MoreRecords = more, PagingCookie = cookie
        };

    private static (string? Page, string? Cookie) Paging(string fetchXml)
    {
        var root = XDocument.Parse(fetchXml).Root!;
        return (root.Attribute("page")?.Value, root.Attribute("paging-cookie")?.Value);
    }

    [Theory]
    [InlineData(ByChoice, "solutioncomponent.componenttype")]
    [InlineData(ByChoiceOfJoinedTable, "solutioncomponent.componenttype")]
    [InlineData("<fetch><entity name=\"SolutionComponent\"><order attribute=\"ComponentType\" /></entity></fetch>", "solutioncomponent.componenttype")]
    [InlineData(RawOrder, null)]
    // An order on the main table that names the joined table by its alias: the joined table is asked, not the main one.
    [InlineData(ByChoiceOfJoinedTableFromTheMainTable, "solutioncomponent.componenttype")]
    // An alias that no link has: nothing can be asked, and the cookie is not trusted.
    [InlineData("<fetch><entity name=\"solution\"><order entityname=\"x\" attribute=\"componenttype\" /></entity></fetch>", null)]
    // Dataverse refuses to say what the column is (a missing right, a timeout on its side): the cookie is not trusted.
    [InlineData("<fetch><entity name=\"solutioncomponent\"><order attribute=\"refused\" /></entity></fetch>", "solutioncomponent.refused")]
    public async Task ALaterPage_OfAQuerySortedByAChoice_IsAskedForByItsNumberWithoutTheCookie(string fetchXml, string? asked)
    {
        var result = await _executor.ExecuteFetchXmlAsync(fetchXml, pageNumber: 3, pagingCookie: "<cookie page=\"2\" />");

        Assert.Equal(("3", null), Paging(Assert.Single(_sent)));
        Assert.Equal(asked is null ? [] : [asked], _columnsAsked);
        Assert.Equal(3, result.PageNumber);
        Assert.Null(result.PagingCookie); // the next page is asked for by its number as well
    }

    [Fact]
    public async Task ALaterPage_OfAnyOtherQuery_KeepsTheCookie()
    {
        await _executor.ExecuteFetchXmlAsync(ByText, pageNumber: 3, pagingCookie: "<cookie page=\"2\" />");

        Assert.Equal(("3", "<cookie page=\"2\" />"), Paging(Assert.Single(_sent)));
    }

    /// <summary>The page and the cookie can also stand in the query itself; they are sent as written unless removed.</summary>
    [Theory]
    [InlineData(null, null)]
    [InlineData(3, "<cookie given=\"1\" />")] // the given cookie is dropped, and the written one must not take its place
    [InlineData(3, null)]
    public async Task ACookieWrittenInTheQuery_IsRemovedToo(int? page, string? cookie)
    {
        var written = ByChoice.Replace("<fetch>", "<fetch page=\"3\" paging-cookie=\"&lt;cookie written=&quot;1&quot; /&gt;\">");

        await _executor.ExecuteFetchXmlAsync(written, page, cookie);

        Assert.Equal(("3", null), Paging(Assert.Single(_sent)));
        Assert.Equal(["solutioncomponent.componenttype"], _columnsAsked);
    }

    [Fact]
    public async Task ACookieWrittenInAnyOtherQuery_IsSentAsWritten()
    {
        var written = ByText.Replace("<fetch>", "<fetch page=\"3\" paging-cookie=\"&lt;cookie written=&quot;1&quot; /&gt;\">");

        await _executor.ExecuteFetchXmlAsync(written);

        Assert.Equal(("3", "<cookie written=\"1\" />"), Paging(Assert.Single(_sent)));
    }

    [Fact]
    public async Task WhatDataverseRefusedToSay_IsAskedAgainTheNextTime()
    {
        const string query = "<fetch><entity name=\"solutioncomponent\"><order attribute=\"refused\" /></entity></fetch>";

        await _executor.ExecuteFetchXmlAsync(query, pageNumber: 2, pagingCookie: "<cookie />");
        await _executor.ExecuteFetchXmlAsync(query, pageNumber: 3, pagingCookie: "<cookie />");

        Assert.Equal(2, _columnsAsked.Count);
        Assert.All(_sent, sent => Assert.Null(Paging(sent).Cookie));
    }

    [Fact]
    public async Task TheFirstPage_AsksNothingAboutTheColumns()
    {
        await _executor.ExecuteFetchXmlAsync(ByChoice);
        await _executor.ExecuteFetchXmlAsync(ByChoice, pageNumber: 1);

        Assert.Empty(_columnsAsked);
    }

    [Fact]
    public async Task AllPages_OfAQuerySortedByAChoice_AreReadByNumber_AndTheColumnIsAskedOnce()
    {
        // Every page returns the same cookie: with the cookie sent that would be refused as a page that repeats rows.
        _page = n => Page(2, more: n < 3, cookie: "same");

        var result = await _executor.ExecuteFetchXmlAllPagesAsync(ByChoice, maxRecords: null);

        Assert.Equal(6, result.Count);
        Assert.False(result.MoreRecords);
        Assert.Equal([("1", null), ("2", null), ("3", null)], _sent.Select(Paging));
        Assert.Equal(["solutioncomponent.componenttype"], _columnsAsked);
    }

    [Fact]
    public async Task AllPages_OfAnyOtherQuery_KeepTheCookie()
    {
        _page = n => Page(2, more: n < 2, cookie: $"cookie{n}");

        await _executor.ExecuteFetchXmlAllPagesAsync(ByText, maxRecords: null);

        Assert.Equal([("1", null), ("2", "cookie1")], _sent.Select(Paging));
    }

    [Fact]
    public async Task APageThatDataverseRefusesWithoutTheCookie_IsAnError_NotAShortResult()
    {
        _page = n => n < 3
            ? Page(2, more: true)
            : throw new FaultException<OrganizationServiceFault>(new OrganizationServiceFault(), "Paging cookie is required.");

        var refusal = await Assert.ThrowsAsync<QueryExecutionException>(
            () => _executor.ExecuteFetchXmlAllPagesAsync(ByChoice, maxRecords: null));

        Assert.Equal(QueryErrorCode.ExecutionFailed, refusal.ErrorCode);
        Assert.Contains("Dataverse refused page 3 of the solutioncomponent query: Paging cookie is required.", refusal.Message);
        Assert.Contains("the query sorts by the choice column componenttype of solutioncomponent", refusal.Message);
        Assert.Contains("The rows from page 3 on were not read.", refusal.Message);
    }
}
