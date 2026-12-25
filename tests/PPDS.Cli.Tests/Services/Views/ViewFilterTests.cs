using System.Xml.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Views;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Models;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Services.Views;

/// <summary>Which filters of a view the filter commands replace, remove, refuse and show.</summary>
[Trait("Category", "Unit")]
public sealed class ViewFilterTests
{
    private const int Standard = 0;
    private const int QuickFind = 4;

    private const string ActiveOnly = """<filter type="and"><condition attribute="statecode" operator="eq" value="0" /></filter>""";
    private const string InactiveOnly = """<filter type="and"><condition attribute="statecode" operator="eq" value="1" /></filter>""";
    private const string FindName = """<filter type="or" isquickfindfields="1"><condition attribute="name" operator="like" value="{0}" /></filter>""";
    private const string FindPhone = """<filter type="or" isquickfindfields="1"><condition attribute="telephone1" operator="like" value="{0}" /></filter>""";
    private const string NestedOrdinary = """<filter type="and"><condition attribute="statecode" operator="eq" value="0" /><filter type="or"><condition attribute="name" operator="not-null" /></filter></filter>""";
    private const string FindNestedInOrdinary = """<filter type="and"><condition attribute="statecode" operator="eq" value="0" />""" + FindName + "</filter>";
    private const string Link = """<link-entity name="contact" from="contactid" to="primarycontactid" alias="pc">""" + ActiveOnly + "</link-entity>";
    private const string LinkWithFindColumns = """<link-entity name="contact" from="contactid" to="primarycontactid" alias="pc">""" + FindName + "</link-entity>";

    // The shape of the Quick Find view that Dataverse creates with a table: active rows only, then the find columns.
    private const string StockQuickFind = ActiveOnly + FindName;

    // ─── set-filter ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(ActiveOnly)]
    [InlineData(NestedOrdinary)]
    [InlineData("")]
    public async Task SetFilter_OrdinaryView_HoldsOnlyTheNewFilter(string filters)
    {
        var view = new View(Standard, filters);

        await view.Service.SetFilterAsync("account", "View", InactiveOnly);

        Assert.Equal([InactiveOnly], view.Filters);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SetFilter_OrdinaryOnQuickFindView_KeepsTheFindColumns(int times)
    {
        var view = new View(QuickFind, StockQuickFind);

        for (var i = 0; i < times; i++)
            Assert.Equal(new ViewFilterSummary(FindColumns: true, Ordinary: true, Related: false),
                await view.Service.SetFilterAsync("account", "View", InactiveOnly));

        Assert.Equal([InactiveOnly, FindName], view.Filters);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SetFilter_FindColumns_ReplaceTheFindColumnsAndKeepTheActiveOnlyFilter(int times)
    {
        var view = new View(QuickFind, StockQuickFind);

        for (var i = 0; i < times; i++)
            await view.Service.SetFilterAsync("account", "View", FindPhone);

        Assert.Equal([ActiveOnly, FindPhone], view.Filters);
    }

    [Theory]
    [InlineData(FindName + ActiveOnly, InactiveOnly, FindName + InactiveOnly)]
    [InlineData(FindName + ActiveOnly, FindPhone, FindPhone + ActiveOnly)]
    [InlineData(FindName, InactiveOnly, InactiveOnly + FindName)]
    [InlineData(ActiveOnly, FindPhone, ActiveOnly + FindPhone)]
    [InlineData(ActiveOnly + FindName + NestedOrdinary, InactiveOnly, InactiveOnly + FindName)]
    // A view that lost its active-only filter and has two sets of find columns gets one set again.
    [InlineData(FindName + FindName, FindPhone, FindPhone)]
    public async Task SetFilter_TakesThePlaceOfTheFilterOfItsKind(string before, string filter, string after)
    {
        var view = new View(QuickFind, before);

        await view.Service.SetFilterAsync("account", "View", filter);

        Assert.Equal(after, string.Concat(view.Filters));
    }

    [Fact]
    public async Task SetFilter_FindColumnsMarkedTrue_AreFindColumns()
    {
        var view = new View(QuickFind, ActiveOnly + FindName.Replace("\"1\"", "\"true\""));

        await view.Service.SetFilterAsync("account", "View", FindPhone);

        Assert.Equal([ActiveOnly, FindPhone], view.Filters);
    }

    [Theory]
    [InlineData(Link)]
    [InlineData(LinkWithFindColumns)]
    public async Task SetFilter_Ordinary_LeavesFiltersOfRelatedTables(string link)
    {
        var view = new View(QuickFind, link + StockQuickFind);

        await view.Service.SetFilterAsync("account", "View", InactiveOnly);

        Assert.Equal([InactiveOnly, FindName], view.Filters);
        Assert.Equal(link, view.Link);
    }

    // ─── Refusals ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(QuickFind, FindNestedInOrdinary, InactiveOnly, ErrorCodes.View.FilterKindsMixed)]
    [InlineData(QuickFind, FindNestedInOrdinary, FindPhone, ErrorCodes.View.FilterKindsMixed)]
    [InlineData(QuickFind, ActiveOnly + LinkWithFindColumns, FindPhone, ErrorCodes.View.FilterKindsMixed)]
    [InlineData(QuickFind, StockQuickFind, FindNestedInOrdinary, ErrorCodes.Validation.InvalidValue)]
    [InlineData(Standard, ActiveOnly, FindPhone, ErrorCodes.View.NotQuickFind)]
    public async Task SetFilter_KindsCannotBeSeparated_StopsBeforeWriting(int queryType, string filters, string filter, string code)
    {
        var view = new View(queryType, filters);

        var error = await Assert.ThrowsAsync<PpdsException>(() =>
            view.Service.SetFilterAsync("account", "View", filter, publish: true, solution: "fixture"));

        Assert.Equal(code, error.ErrorCode);
        Assert.Contains("set-fetchxml", error.UserMessage);
        Assert.Empty(view.Writes);
    }

    [Fact]
    public async Task ClearFilter_FindColumnsNestedInAnOrdinaryFilter_StopsBeforeWriting()
    {
        var view = new View(QuickFind, FindNestedInOrdinary);

        var error = await Assert.ThrowsAsync<PpdsException>(() =>
            view.Service.ClearFilterAsync("account", "View", publish: true, solution: "fixture"));

        Assert.Equal(ErrorCodes.View.FilterKindsMixed, error.ErrorCode);
        Assert.Contains("set-fetchxml", error.UserMessage);
        Assert.Empty(view.Writes);
    }

    // ─── clear-filter ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData("")]
    [InlineData(ActiveOnly)]
    [InlineData(NestedOrdinary)]
    [InlineData(ActiveOnly + InactiveOnly)]
    public async Task ClearFilter_OrdinaryView_RemovesEveryFilterOfItsOwnTable(string filters)
    {
        var view = new View(Standard, filters + Link);

        var before = await view.Service.ClearFilterAsync("account", "View");

        Assert.Empty(view.Filters);
        Assert.Equal(Link, view.Link);
        Assert.True(before.Related);
        Assert.False(before.FindColumns);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ClearFilter_QuickFindView_KeepsTheFindColumns(int times)
    {
        var view = new View(QuickFind, StockQuickFind);

        for (var i = 0; i < times; i++)
            Assert.True((await view.Service.ClearFilterAsync("account", "View")).FindColumns);

        Assert.Equal([FindName], view.Filters);
    }

    // ─── get ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Get_ListsEveryFilterAndLeavesTheActiveFilterAsItWas()
    {
        var view = new View(QuickFind, StockQuickFind + Link);

        var detail = await view.Service.GetAsync("account", "View");

        Assert.Equal(ActiveOnly, detail.ActiveFilter!.FetchXmlFragment);
        Assert.Equal(
            [
                new ViewFilterEntry(ViewFilterKind.Ordinary, ActiveOnly),
                new ViewFilterEntry(ViewFilterKind.FindColumns, FindName),
                new ViewFilterEntry(ViewFilterKind.Ordinary, ActiveOnly, "contact", "pc")
            ],
            detail.Filters!);
    }

    [Fact]
    public async Task Get_NestedFilter_IsOneEntry()
    {
        var detail = await new View(Standard, NestedOrdinary).Service.GetAsync("account", "View");

        Assert.Equal([new ViewFilterEntry(ViewFilterKind.Ordinary, NestedOrdinary)], detail.Filters!);
    }

    [Fact]
    public async Task Get_FindColumnsNestedInAnOrdinaryFilter_AreLabelledMixed()
    {
        var detail = await new View(QuickFind, FindNestedInOrdinary).Service.GetAsync("account", "View");

        Assert.Equal([new ViewFilterEntry(ViewFilterKind.Mixed, FindNestedInOrdinary)], detail.Filters!);
    }

    [Fact]
    public async Task Get_NoFilter_ListsNone()
    {
        var detail = await new View(Standard, "").Service.GetAsync("account", "View");

        Assert.Null(detail.ActiveFilter);
        Assert.Empty(detail.Filters!);
    }

    /// <summary>A stored view that answers only the columns it is asked for and takes updates.</summary>
    private sealed class View
    {
        private readonly Entity _state;

        public View(int queryType, string filters)
        {
            _state = new Entity("savedquery", Guid.NewGuid())
            {
                RowVersion = "1",
                ["name"] = "View",
                ["querytype"] = queryType,
                ["layoutxml"] = "<grid><row id='accountid'><cell name='name' width='200'/></row></grid>",
                ["fetchxml"] = "<fetch version='1.0' mapping='logical'><entity name='account'><attribute name='accountid'/><attribute name='name'/>"
                    + "<order attribute='name' descending='false'/>" + filters + "</entity></fetch>",
                ["ismanaged"] = false,
                ["returnedtypecode"] = "account"
            };
            _state["savedqueryid"] = _state.Id;

            var client = new Mock<IPooledClient>();
            client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((QueryBase query, CancellationToken _) => Read(query));
            client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((OrganizationRequest request, CancellationToken _) =>
                {
                    if (request is RetrieveUnpublishedMultipleRequest read)
                        return new RetrieveUnpublishedMultipleResponse { Results = { ["EntityCollection"] = Read(read.Query) } };

                    Writes.Add(request.RequestName);
                    if (request is UpdateRequest update)
                        foreach (var pair in update.Target.Attributes) _state[pair.Key] = pair.Value;
                    return new UpdateResponse();
                });
            var pool = new Mock<IDataverseConnectionPool>();
            pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(client.Object);
            var metadata = new Mock<ICachedMetadataProvider>();
            metadata.Setup(m => m.GetEntitiesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
                [new EntitySummary { LogicalName = "account", SchemaName = "Account", DisplayName = "Account", ObjectTypeCode = 1 }]);
            Service = new ViewService(pool.Object, metadata.Object, new InactiveFakeShakedownGuard(),
                NullLogger<ViewService>.Instance, ViewConfirmationCoverageTests.DevelopmentConfirmation());
        }

        public ViewService Service { get; }

        public List<string> Writes { get; } = [];

        public IEnumerable<string> Filters => Children("filter");

        public string Link => Assert.Single(Children("link-entity"));

        private IEnumerable<string> Children(string name) => XDocument.Parse((string)_state["fetchxml"]).Root!.Element("entity")!
            .Elements(name).Select(element => element.ToString(SaveOptions.DisableFormatting));

        private EntityCollection Read(QueryBase query)
        {
            var row = new Entity(_state.LogicalName, _state.Id) { RowVersion = _state.RowVersion };
            foreach (var column in ((QueryExpression)query).ColumnSet.Columns.Where(_state.Contains))
                row[column] = _state[column];
            return new EntityCollection([row]);
        }
    }
}
