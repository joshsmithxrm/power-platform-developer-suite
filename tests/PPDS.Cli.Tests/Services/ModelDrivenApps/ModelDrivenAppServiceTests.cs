using Microsoft.Xrm.Sdk.Messages;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Services.ModelDrivenApps;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Models;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Services.ModelDrivenApps;

/// <summary>
/// Behavioral unit tests for <see cref="ModelDrivenAppService"/>.
/// These exercise the real sitemap XDocument manipulation (add-table / remove-table)
/// and the component-option validation logic, with Dataverse I/O mocked via
/// <see cref="IDataverseConnectionPool"/> / <see cref="IPooledClient"/> following the
/// established <c>FormServiceTests</c> / <c>ViewServiceTests</c> pattern.
///
/// Constitution: assertions cover D4 (PpdsException + ErrorCode) and the sitemap XML
/// outputs written through UpdateAsync. No live Dataverse calls — fully deterministic.
/// </summary>
public class ModelDrivenAppServiceTests
{
    private const string LocalizedSitemap = "<SiteMap><Area Id='area_main'><Titles><Title LCID='1036' Title='Principal'/><Title LCID='1033' Title='Main'/></Titles><Group Id='group_sales'><Titles><Title LCID='1036' Title='Ventes'/><Title LCID='1033' Title='Sales'/></Titles><SubArea Id='sub_account' Entity='account'><Titles><Title LCID='1033' Title='Accounts'/></Titles></SubArea></Group></Area></SiteMap>";

    [Theory]
    [InlineData("Main", "Sales")]
    [InlineData("Principal", "Ventes")]
    [InlineData("area_main", "group_sales")]
    [Trait("Category", "Unit")]
    public async Task LocalizedSitemap_InspectAndMatchPreserveTranslations(string area, string group)
    {
        var h = new Harness();
        h.Setup(LocalizedSitemap, DefaultEntities);
        var service = h.Build();
        var sitemap = await service.GetSitemapAsync(AppName, true, CancellationToken.None);
        sitemap.Areas[0].Title.Should().Be("Main");
        sitemap.Areas[0].Groups[0].Title.Should().Be("Sales");
        sitemap.Areas[0].Groups[0].SubAreas[0].Title.Should().Be("Accounts");
        await service.AddTableAsync(AppName, ["contact"], new AddTableOptions(group, area, null, null, false), null, CancellationToken.None);
        var written = XDocument.Parse(h.WrittenSitemapXml!);
        written.Descendants("Area").Should().ContainSingle();
        written.Descendants("Group").Should().ContainSingle();
        var before = XDocument.Parse(LocalizedSitemap).Descendants("Titles").ToList();
        written.Descendants("Titles").Zip(before).Should().OnlyContain(pair => XNode.DeepEquals(pair.First, pair.Second));
        written.Descendants("SubArea").Should().Contain(s => (string?)s.Attribute("Entity") == "contact");
    }

    [Fact]
    public async Task SetSitemap_VersionReadFaultReportsGetFailedBeforeUpdate()
    {
        var h = new Harness();
        h.Setup(SitemapWithAccount, DefaultEntities);
        var service = h.Build();
        var fault = new System.ServiceModel.FaultException<OrganizationServiceFault>(new OrganizationServiceFault());
        h.Client.Setup(c => c.RetrieveMultipleAsync(It.Is<QueryExpression>(q => q.EntityName == "sitemap"
                && q.ColumnSet.Columns.Single() == "versionnumber" && Equals(q.Criteria.Conditions.Single().Values.Single(), SitemapId)),
            It.IsAny<CancellationToken>())).ThrowsAsync(fault);

        var error = await Assert.ThrowsAsync<PpdsException>(() => service.SetSitemapXmlAsync(AppName, SitemapWithAccount, new(null, false), null, default));

        Assert.Equal(ModelDrivenAppErrorCodes.GetFailed, error.ErrorCode);
        Assert.Same(fault, error.InnerException);
        h.Client.Verify(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Client.Verify(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetSitemapRefusesStaleOrMissingVersion(bool missing)
    {
        var h = new Harness { PublishedVersion = missing ? null : "444" };
        h.Setup(SitemapWithAccount, DefaultEntities);
        var service = h.Build();
        h.Client.Setup(c => c.ExecuteAsync(It.Is<UpdateRequest>(r => r.Target.Id == SitemapId && r.Target.RowVersion == "444"
                && r.ConcurrencyBehavior == ConcurrencyBehavior.IfRowVersionMatches), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new System.ServiceModel.FaultException<OrganizationServiceFault>(new OrganizationServiceFault { ErrorCode = -2147088254 }));
        var error = await Assert.ThrowsAsync<PpdsException>(() => service.SetSitemapXmlAsync(AppName, SitemapWithAccount, new("solution", true), null, default));
        Assert.Equal(ModelDrivenAppErrorCodes.StaleDraft, error.ErrorCode);
        Assert.Contains("Nothing was written", error.Message);
        h.Client.Verify(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()), Times.Exactly(missing ? 0 : 1));
        Assert.DoesNotContain(h.ExecutedRequests, r => r is AddSolutionComponentRequest or PublishXmlRequest);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LocalizedSitemap_PrefersCurrentLanguageThenFallback()
    {
        var prior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");
            var h = new Harness();
            h.Setup(LocalizedSitemap, DefaultEntities);
            (await h.Build().GetSitemapAsync(AppName, true, CancellationToken.None)).Areas[0].Title.Should().Be("Principal");
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
            h.Setup(LocalizedSitemap.Replace("LCID='1033'", "LCID='1040'"), DefaultEntities);
            (await h.Build().GetSitemapAsync(AppName, true, CancellationToken.None)).Areas[0].Title.Should().Be("Principal");
        }
        finally { System.Globalization.CultureInfo.CurrentUICulture = prior; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Unit")]
    public async Task LocalizedSitemap_AmbiguousTitle_DoesNotWrite(bool duplicateGroup)
    {
        var doc = XDocument.Parse(LocalizedSitemap);
        var original = duplicateGroup ? doc.Descendants("Group").First() : doc.Root!.Element("Area")!;
        var copy = new XElement(original);
        copy.SetAttributeValue("Id", "other");
        original.Parent!.Add(copy);
        var h = new Harness();
        h.Setup(doc.ToString(), DefaultEntities);
        var ex = await FluentActions.Awaiting(() => h.Build().AddTableAsync(AppName, ["contact"],
                new AddTableOptions("Sales", duplicateGroup ? "area_main" : "Main", null, null, false), null, CancellationToken.None))
            .Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(ModelDrivenAppErrorCodes.SitemapNodeAmbiguous);
        ex.Which.Message.Should().Contain("other");
        h.WrittenSitemapXml.Should().BeNull();
        SelectionWrites(h).Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LocalizedSitemap_IdWinsOverAnotherNodesTitle()
    {
        var h = new Harness();
        h.Setup(LocalizedSitemap.Replace("</SiteMap>", "<Area Id='area_other' Title='area_main'><Group Id='other_group'/></Area></SiteMap>"), DefaultEntities);
        await h.Build().AddTableAsync(AppName, ["contact"], new AddTableOptions("group_sales", "area_main", null, null, false), null, CancellationToken.None);
        XDocument.Parse(h.WrittenSitemapXml!).Root!.Elements("Area").First().Descendants("SubArea")
            .Should().Contain(s => (string?)s.Attribute("Entity") == "contact");
    }

    private static readonly Guid SelectionA = new("11111111-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid SelectionB = new("22222222-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private static (string Table, string Key, int Type) SelectionKind(string kind) => kind switch
    {
        "forms" => ("systemform", "formid", 60),
        "views" => ("savedquery", "savedqueryid", 26),
        _ => ("savedqueryvisualization", "savedqueryvisualizationid", 59)
    };

    private static Harness SelectionHarness(string kind, bool duplicateNames = false)
    {
        var h = new Harness();
        h.Setup(SitemapWithAccount, DefaultEntities);
        var (table, key, type) = SelectionKind(kind);
        h.Client.Setup(c => c.RetrieveMultipleAsync(It.Is<QueryExpression>(q => q.EntityName == table), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection([
                new Entity(table) { [key] = SelectionA, ["name"] = "Baseline" },
                new Entity(table) { [key] = SelectionB, ["name"] = duplicateNames ? "Baseline" : "Replacement" }
            ]));
        h.Client.Setup(c => c.RetrieveMultipleAsync(It.Is<QueryExpression>(q => q.EntityName == "appmodulecomponent" &&
                q.Criteria.Conditions.Any(c => c.AttributeName == "componenttype" && Convert.ToInt32(c.Values[0]) == type)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection([new Entity("appmodulecomponent") { ["objectid"] = SelectionA }]));
        return h;
    }

    private static Task SetSelection(ModelDrivenAppService service, string kind, params string[] names)
    {
        var options = new ComponentSelectionOptions(names.Length == 0, names, null, false);
        return kind switch
        {
            "forms" => service.SetFormsAsync(AppName, "account", options, null, CancellationToken.None),
            "views" => service.SetViewsAsync(AppName, "account", options, null, CancellationToken.None),
            _ => service.SetChartsAsync(AppName, "account", options, null, CancellationToken.None)
        };
    }

    private static List<OrganizationRequest> SelectionWrites(Harness h) => h.ExecutedRequests
        .Where(r => r.RequestName is "AddAppComponents" or "RemoveAppComponents").ToList();

    [Theory]
    [InlineData("forms")]
    [InlineData("views")]
    [InlineData("charts")]
    [Trait("Category", "Unit")]
    public async Task Replacement_InvalidInput_DoesNotWrite(string kind)
    {
        var h = SelectionHarness(kind);
        var ex = await FluentActions.Awaiting(() => SetSelection(h.Build(), kind, "Replacement", "Missing"))
            .Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(ModelDrivenAppErrorCodes.ComponentNotFound);
        SelectionWrites(h).Should().BeEmpty();
    }

    [Theory]
    [InlineData("forms")]
    [InlineData("views")]
    [InlineData("charts")]
    [Trait("Category", "Unit")]
    public async Task Replacement_AmbiguousName_ListsCandidates(string kind)
    {
        var h = SelectionHarness(kind, duplicateNames: true);
        var ex = await FluentActions.Awaiting(() => SetSelection(h.Build(), kind, "baseline"))
            .Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(ModelDrivenAppErrorCodes.ComponentAmbiguous);
        ex.Which.Message.Should().Contain(SelectionA.ToString()).And.Contain(SelectionB.ToString());
        SelectionWrites(h).Should().BeEmpty();
    }

    [Theory]
    [InlineData("forms")]
    [InlineData("views")]
    [InlineData("charts")]
    [Trait("Category", "Unit")]
    public async Task Replacement_ExplicitId_SelectsCandidate(string kind)
    {
        var h = SelectionHarness(kind, duplicateNames: true);
        await SetSelection(h.Build(), kind, "{" + SelectionB + "}", SelectionB.ToString());
        var writes = SelectionWrites(h);
        writes.Select(r => r.RequestName).Should().Equal("AddAppComponents", "RemoveAppComponents");
        ((EntityReferenceCollection)writes[0]["Components"]).Should().ContainSingle(c => c.Id == SelectionB);
        ((EntityReferenceCollection)writes[1]["Components"]).Should().ContainSingle(c => c.Id == SelectionA);
    }

    [Theory]
    [InlineData("forms")]
    [InlineData("views")]
    [InlineData("charts")]
    [Trait("Category", "Unit")]
    public async Task Replacement_UnknownId_DoesNotWrite(string kind)
    {
        var h = SelectionHarness(kind);
        await FluentActions.Awaiting(() => SetSelection(h.Build(), kind, Guid.Empty.ToString()))
            .Should().ThrowAsync<PpdsException>();
        SelectionWrites(h).Should().BeEmpty();
    }

    [Theory]
    [InlineData("forms")]
    [InlineData("views")]
    [InlineData("charts")]
    [Trait("Category", "Unit")]
    public async Task Replacement_ExistingSelection_DoesNotRewriteRetainedComponents(string kind)
    {
        var h = SelectionHarness(kind);
        await SetSelection(h.Build(), kind, "Baseline", "Baseline");
        SelectionWrites(h).Should().BeEmpty();
        await SetSelection(h.Build(), kind);
        SelectionWrites(h).Select(r => r.RequestName).Should().Equal("RemoveAppComponents");
    }

    [Theory]
    [InlineData("forms")]
    [InlineData("views")]
    [InlineData("charts")]
    [Trait("Category", "Unit")]
    public async Task Replacement_AddFailure_DoesNotRemove(string kind)
    {
        var h = SelectionHarness(kind);
        h.Client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r.RequestName == "AddAppComponents"), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Server rejected addition"));
        var ex = await FluentActions.Awaiting(() => SetSelection(h.Build(), kind, "Replacement"))
            .Should().ThrowAsync<PpdsException>();
        ex.Which.Message.Should().Contain("Inspect the app draft");
        h.Client.Verify(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r.RequestName == "RemoveAppComponents"), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("forms")]
    [InlineData("views")]
    [InlineData("charts")]
    [Trait("Category", "Unit")]
    public async Task Replacement_RemoveFailure_ReportsPossiblePartialState(string kind)
    {
        var h = SelectionHarness(kind);
        h.Client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r.RequestName == "RemoveAppComponents"), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Server rejected removal"));
        var ex = await FluentActions.Awaiting(() => SetSelection(h.Build(), kind, "Replacement"))
            .Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(ModelDrivenAppErrorCodes.UpdateFailed);
        ex.Which.Message.Should().Contain("may have applied");
        SelectionWrites(h).Select(r => r.RequestName).Should().Equal("AddAppComponents");
    }

    [Theory]
    [InlineData("forms")]
    [InlineData("views")]
    [InlineData("charts")]
    [Trait("Category", "Unit")]
    public async Task Replacement_ResolutionReadFailure_DoesNotWrite(string kind)
    {
        var h = SelectionHarness(kind);
        var (table, _, _) = SelectionKind(kind);
        h.Client.Setup(c => c.RetrieveMultipleAsync(It.Is<QueryExpression>(q => q.EntityName == table), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Read failed"));
        await FluentActions.Awaiting(() => SetSelection(h.Build(), kind, "Replacement")).Should().ThrowAsync<PpdsException>();
        SelectionWrites(h).Should().BeEmpty();
    }

    private static readonly Guid AppModuleId = new("aaaaaaaa-1111-1111-1111-111111111111");
    private static readonly Guid SitemapId = new("bbbbbbbb-2222-2222-2222-222222222222");
    private static readonly Guid AccountMetadataId = new("cccccccc-3333-3333-3333-333333333333");
    private static readonly Guid ContactMetadataId = new("dddddddd-4444-4444-4444-444444444444");

    private const string AppName = "My App";
    private const string AppUniqueName = "ppds_myapp";

    // A sitemap with one Area / one Group already containing the "account" entity.
    private const string SitemapWithAccount =
        @"<SiteMap><Area Id=""Area1"" Title=""Main""><Group Id=""Group1"" Title=""Core"">"
        + @"<SubArea Id=""sub_account"" Entity=""account"" Title=""Accounts"" /></Group></Area></SiteMap>";

    // An empty sitemap — no areas at all.
    private const string EmptySitemap = "<SiteMap />";

    // ── Mock harness ──────────────────────────────────────────────────────────


    private sealed class Harness
    {
        public Mock<IDataverseConnectionPool> Pool { get; } = new();
        public Mock<IPooledClient> Client { get; } = new();
        public Mock<ICachedMetadataProvider> Metadata { get; } = new();

        /// <summary>
        /// The environment type the environment has saved. Defaults to
        /// Sandbox (Development protection) so write operations are not blocked. Flip to Production to
        /// exercise the #1195 write guard.
        /// </summary>
        public EnvironmentType EnvType { get; set; } = EnvironmentType.Sandbox;

        /// <summary>The XML written by the last UpdateAsync on the sitemap record, if any.</summary>
        public string? WrittenSitemapXml { get; private set; }

        /// <summary>False when the component query cannot see the app, as for an app that was never published.</summary>
        public bool TableComponentVisible { get; init; } = true;

        /// <summary>The sitemapxml passed to CreateAsync when a new sitemap was created, if any.</summary>
        public string? CreatedSitemapXml { get; private set; }

        /// <summary>The sitemapnameunique passed to CreateAsync when a new sitemap was created, if any.</summary>
        public string? CreatedSitemapName { get; private set; }

        /// <summary>The sitemapname passed to CreateAsync when a new sitemap was created, if any.</summary>
        public string? CreatedSitemapDisplayName { get; private set; }

        /// <summary>The sitemapname of the sitemap that <see cref="Setup"/> supplies.</summary>
        public string? ExistingSitemapDisplayName { get; init; }

        /// <summary>The sitemapname written by the last update of the sitemap record, if any.</summary>
        public string? WrittenSitemapDisplayName { get; private set; }

        /// <summary>All organization requests passed to ExecuteAsync (for Add/RemoveAppComponents assertions).</summary>
        public List<OrganizationRequest> ExecutedRequests { get; } = new();

        public IShakedownGuard Shakedown { get; set; } = new InactiveFakeShakedownGuard();

        private IEnvironmentConfirmationService? _confirmation;

        /// <summary>The real check, over <see cref="EnvType"/> and <see cref="Shakedown"/> as they are at its first use.</summary>
        public IEnvironmentConfirmationService Confirmation => _confirmation ??= TestEnvironmentConfirmation.Create(EnvType, Shakedown);

        public string? PublishedVersion { get; set; } = "444";

        public ModelDrivenAppService Build()
        {
            Client.Setup(c => c.RetrieveMultipleAsync(It.Is<QueryExpression>(q => q.EntityName == "sitemap" && q.ColumnSet.Columns.Single() == "versionnumber"),
                It.IsAny<CancellationToken>())).ReturnsAsync(() => new EntityCollection([new Entity("sitemap", SitemapId) { RowVersion = PublishedVersion }]));
            return new ModelDrivenAppService(
                Pool.Object,
                Metadata.Object,
                new SitemapXmlValidator(new SitemapSchemaResources()),
                new NullLogger<ModelDrivenAppService>(),
                Confirmation);
        }

        /// <summary>
        /// Wires the pool/client/metadata mocks for an add-table or remove-table flow
        /// against the supplied starting sitemap XML and entity metadata.
        /// </summary>
        public void Setup(string sitemapXml, IReadOnlyList<EntitySummary> entities)
        {
            Client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
            Client.Setup(c => c.Dispose());

            Pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(Client.Object);

            Metadata.Setup(m => m.GetEntitiesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(entities);

            // ResolveAppAsync → appmodule query.
            Client.Setup(c => c.RetrieveMultipleAsync(
                    It.Is<QueryExpression>(qe => qe.EntityName == "appmodule"),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new EntityCollection(new List<Entity>
                {
                    new("appmodule")
                    {
                        ["appmoduleid"] = AppModuleId,
                        ["uniquename"] = AppUniqueName,
                        ["name"] = AppName
                    }
                }));

            // GetSitemapIdAsync / GetExplicitEntityComponentsAsync → appmodulecomponent query.
            // The sitemap lookup needs objectid == SitemapId; component lookups return empty
            // (no explicit forms/views/charts) so remove-table focuses on the entity component.
            Client.Setup(c => c.RetrieveMultipleAsync(
                    It.Is<QueryExpression>(qe => qe.EntityName == "appmodulecomponent"),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync((QueryBase q, CancellationToken _) =>
                {
                    var qe = (QueryExpression)q;
                    var isSitemapLookup = qe.Criteria.Conditions.Any(c =>
                        c.AttributeName == "componenttype"
                        && c.Values.Count == 1
                        && Convert.ToInt32(c.Values[0]) == 62);

                    if (TableComponentVisible
                        && qe.Criteria.Conditions.Any(c => c.AttributeName == "componenttype" && Equals(c.Values.Single(), 1))
                        && qe.Criteria.Conditions.Any(c => c.AttributeName == "objectid" && Equals(c.Values.Single(), AccountMetadataId))
                        && qe.LinkEntities.Any(l => l.LinkToEntityName == "appmodule" &&
                            l.LinkCriteria.Conditions.Any(c => c.AttributeName == "appmoduleid" && Equals(c.Values.Single(), AppModuleId))))
                        return new EntityCollection([new Entity("appmodulecomponent") { ["objectid"] = AccountMetadataId }]);

                    if (isSitemapLookup)
                    {
                        return new EntityCollection(new List<Entity>
                        {
                            new("appmodulecomponent") { ["objectid"] = SitemapId }
                        });
                    }

                    return new EntityCollection(new List<Entity>());
                });

            // ResolveAppAsync → RetrieveUnpublishedMultiple on appmodule.
            // FetchSitemapXmlByIdAsync → RetrieveUnpublishedMultiple on sitemap.
            // Route by EntityName so each call gets the right response.
            Client.Setup(c => c.ExecuteAsync(
                    It.IsAny<OrganizationRequest>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync((OrganizationRequest req, CancellationToken _) =>
                {
                    ExecutedRequests.Add(req);

                    if (req is RetrieveUnpublishedMultipleRequest unpubReq)
                    {
                        var qe = (QueryExpression)unpubReq.Query;
                        if (qe.EntityName == "appmodule")
                        {
                            return new RetrieveUnpublishedMultipleResponse
                            {
                                Results =
                                {
                                    ["EntityCollection"] = new EntityCollection(new List<Entity>
                                    {
                                        new("appmodule")
                                        {
                                            ["appmoduleid"] = AppModuleId,
                                            ["uniquename"] = AppUniqueName,
                                            ["name"] = AppName
                                        }
                                    })
                                }
                            };
                        }

                        return new RetrieveUnpublishedMultipleResponse
                        {
                            Results =
                            {
                                ["EntityCollection"] = new EntityCollection(new List<Entity>
                                {
                                    new("sitemap")
                                    {
                                        RowVersion = "418",
                                        ["sitemapid"] = SitemapId,
                                        ["sitemapxml"] = WrittenSitemapXml ?? sitemapXml,
                                        ["sitemapname"] = ExistingSitemapDisplayName
                                    }
                                })
                            }
                        };
                    }

                    return new OrganizationResponse();
                });

            // PatchSitemapAsync → capture the written XML.
            Client.Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()))
                .Callback<OrganizationRequest, CancellationToken>((request, _) =>
                {
                    var e = ((UpdateRequest)request).Target;
                    WrittenSitemapDisplayName = e.GetAttributeValue<string>("sitemapname");
                    if (e.LogicalName == "sitemap" && e.Contains("sitemapxml"))
                    {
                        WrittenSitemapXml = (string)e["sitemapxml"];
                    }
                })
                .ReturnsAsync(new UpdateResponse());
        }

        /// <summary>
        /// Like Setup but simulates a draft app: appmodulecomponent has no sitemap entry
        /// (componenttype=62). AddTableAsync will build the full XML first then create the
        /// sitemap record via CreateAsync (captured in CreatedSitemapXml).
        /// </summary>
        public void SetupDraftApp(IReadOnlyList<EntitySummary> entities)
        {
            Client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
            Client.Setup(c => c.Dispose());
            Pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(Client.Object);
            Metadata.Setup(m => m.GetEntitiesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(entities);

            // appmodulecomponent returns empty — TryGetSitemapIdAsync returns null.
            Client.Setup(c => c.RetrieveMultipleAsync(
                    It.Is<QueryExpression>(qe => qe.EntityName == "appmodulecomponent"),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new EntityCollection(new List<Entity>()));

            // RetrieveUnpublishedMultiple: appmodule (ResolveAppAsync + Tier 2 uniquename resolve)
            // returns the app; sitemap (Tier 2 lookup-by-uniquename) returns nothing, so PPDS falls
            // through to creating the sitemap via CreateAsync.
            Client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((OrganizationRequest req, CancellationToken _) =>
                {
                    ExecutedRequests.Add(req);

                    if (req is RetrieveUnpublishedMultipleRequest unpubReq)
                    {
                        var qe = (QueryExpression)unpubReq.Query;
                        if (qe.EntityName == "appmodule")
                        {
                            return new RetrieveUnpublishedMultipleResponse
                            {
                                Results =
                                {
                                    ["EntityCollection"] = new EntityCollection(new List<Entity>
                                    {
                                        new("appmodule")
                                        {
                                            ["appmoduleid"] = AppModuleId,
                                            ["uniquename"] = AppUniqueName,
                                            ["name"] = AppName
                                        }
                                    })
                                }
                            };
                        }

                        // sitemap lookup-by-uniquename: no existing sitemap for this draft app.
                        return new RetrieveUnpublishedMultipleResponse
                        {
                            Results = { ["EntityCollection"] = new EntityCollection(new List<Entity>()) }
                        };
                    }

                    return new OrganizationResponse();
                });

            // CreateAsync captures the sitemapxml and unique name so tests can verify them.
            Client.Setup(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()))
                .Callback<Entity, CancellationToken>((e, _) =>
                {
                    if (e.LogicalName == "sitemap" && e.Contains("sitemapxml"))
                        CreatedSitemapXml = (string)e["sitemapxml"];
                    if (e.LogicalName == "sitemap" && e.Contains("sitemapnameunique"))
                        CreatedSitemapName = (string)e["sitemapnameunique"];
                    CreatedSitemapDisplayName = e.GetAttributeValue<string>("sitemapname");
                })
                .ReturnsAsync(SitemapId);
        }

        /// <summary>
        /// Simulates a maker-created draft app: appmodulecomponent has no sitemap entry (Tier 1
        /// misses), but a sitemap exists whose sitemapnameunique equals the app's uniquename. Tier 2
        /// must find it by shared unique name and patch it via UpdateAsync rather than creating a
        /// duplicate.
        /// </summary>
        public void SetupMakerDraftApp(string sitemapXml, IReadOnlyList<EntitySummary> entities)
        {
            Client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
            Client.Setup(c => c.Dispose());
            Pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(Client.Object);
            Metadata.Setup(m => m.GetEntitiesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(entities);

            // Tier 1: appmodulecomponent returns empty — the draft sitemap is not a component yet.
            Client.Setup(c => c.RetrieveMultipleAsync(
                    It.Is<QueryExpression>(qe => qe.EntityName == "appmodulecomponent"),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new EntityCollection(new List<Entity>()));

            // RetrieveUnpublishedMultiple: appmodule → app (with uniquename); sitemap → the existing
            // maker sitemap (serves both the Tier 2 lookup-by-uniquename and FetchSitemapXmlByIdAsync).
            Client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((OrganizationRequest req, CancellationToken _) =>
                {
                    ExecutedRequests.Add(req);

                    if (req is RetrieveUnpublishedMultipleRequest unpubReq)
                    {
                        var qe = (QueryExpression)unpubReq.Query;
                        if (qe.EntityName == "appmodule")
                        {
                            return new RetrieveUnpublishedMultipleResponse
                            {
                                Results =
                                {
                                    ["EntityCollection"] = new EntityCollection(new List<Entity>
                                    {
                                        new("appmodule")
                                        {
                                            ["appmoduleid"] = AppModuleId,
                                            ["uniquename"] = AppUniqueName,
                                            ["name"] = AppName
                                        }
                                    })
                                }
                            };
                        }

                        if (qe.EntityName == "sitemap")
                        {
                            return new RetrieveUnpublishedMultipleResponse
                            {
                                Results =
                                {
                                    ["EntityCollection"] = new EntityCollection(new List<Entity>
                                    {
                                        new("sitemap")
                                        {
                                            RowVersion = "418",
                                            ["sitemapid"] = SitemapId,
                                            ["sitemapxml"] = sitemapXml
                                        }
                                    })
                                }
                            };
                        }
                    }

                    return new OrganizationResponse();
                });

            // PatchSitemapAsync → capture the written XML.
            Client.Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()))
                .Callback<OrganizationRequest, CancellationToken>((request, _) =>
                {
                    var e = ((UpdateRequest)request).Target;
                    if (e.LogicalName == "sitemap" && e.Contains("sitemapxml"))
                        WrittenSitemapXml = (string)e["sitemapxml"];
                })
                .ReturnsAsync(new UpdateResponse());
        }
    }

    private static EntitySummary Entity(string logical, string display, Guid metadataId) => new()
    {
        LogicalName = logical,
        DisplayName = display,
        SchemaName = logical,
        MetadataId = metadataId
    };

    private static readonly IReadOnlyList<EntitySummary> DefaultEntities = new[]
    {
        Entity("account", "Accounts", AccountMetadataId),
        Entity("contact", "Contacts", ContactMetadataId)
    };

    // ── add-table: append SubArea to an existing group ─────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddTable_ExistingGroup_AddsSubAreaWithDisplayName()
    {
        var h = new Harness();
        h.Setup(SitemapWithAccount, DefaultEntities);
        var service = h.Build();

        await service.AddTableAsync(
            AppName,
            new[] { "contact" },
            new AddTableOptions(Group: null, Area: null, Title: null, Solution: null, Publish: false),
            progress: null,
            CancellationToken.None);

        h.WrittenSitemapXml.Should().NotBeNull();
        var doc = XDocument.Parse(h.WrittenSitemapXml!);

        // Existing account SubArea is preserved; contact is appended to the same group.
        var subAreas = doc.Descendants("SubArea").ToList();
        subAreas.Should().HaveCount(2);

        var contactSub = subAreas.Single(s => (string?)s.Attribute("Entity") == "contact");
        contactSub.Attribute("Title")!.Value.Should().Be("Contacts"); // display name
        // Appended to the pre-existing group, not a new one.
        doc.Descendants("Group").Should().HaveCount(1);
        contactSub.Parent!.Attribute("Id")!.Value.Should().Be("Group1");
    }

    // ── add-table: create area + group when sitemap is empty ───────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddTable_EmptySitemap_CreatesAreaAndGroup()
    {
        var h = new Harness();
        h.Setup(EmptySitemap, DefaultEntities);
        var service = h.Build();

        await service.AddTableAsync(
            AppName,
            new[] { "account" },
            new AddTableOptions(Group: null, Area: null, Title: null, Solution: null, Publish: false),
            progress: null,
            CancellationToken.None);

        var doc = XDocument.Parse(h.WrittenSitemapXml!);
        doc.Descendants("Area").Should().HaveCount(1);
        doc.Descendants("Group").Should().HaveCount(1);
        var sub = doc.Descendants("SubArea").Single();
        sub.Attribute("Entity")!.Value.Should().Be("account");
        sub.Attribute("Title")!.Value.Should().Be("Accounts");
    }

    // ── add-table: named Group/Area is created when absent ─────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddTable_NamedGroupAndArea_CreatesThemWhenAbsent()
    {
        var h = new Harness();
        h.Setup(EmptySitemap, DefaultEntities);
        var service = h.Build();

        await service.AddTableAsync(
            AppName,
            new[] { "account" },
            new AddTableOptions(Group: "Sales", Area: "CRM", Title: null, Solution: null, Publish: false),
            progress: null,
            CancellationToken.None);

        var doc = XDocument.Parse(h.WrittenSitemapXml!);
        var area = doc.Descendants("Area").Single();
        area.Attribute("Title")!.Value.Should().Be("CRM");
        var group = area.Descendants("Group").Single();
        group.Attribute("Title")!.Value.Should().Be("Sales");
        group.Descendants("SubArea").Single().Attribute("Entity")!.Value.Should().Be("account");
    }

    // ── add-table: --title applies to FIRST entity only (fix d) ────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddTable_TitleAppliesToFirstEntityOnly()
    {
        var h = new Harness();
        h.Setup(EmptySitemap, DefaultEntities);
        var service = h.Build();

        await service.AddTableAsync(
            AppName,
            new[] { "account", "contact" },
            new AddTableOptions(Group: null, Area: null, Title: "Custom Title", Solution: null, Publish: false),
            progress: null,
            CancellationToken.None);

        var doc = XDocument.Parse(h.WrittenSitemapXml!);
        var subs = doc.Descendants("SubArea").ToDictionary(
            s => (string)s.Attribute("Entity")!,
            s => (string)s.Attribute("Title")!);

        subs["account"].Should().Be("Custom Title");   // first entity → --title
        subs["contact"].Should().Be("Contacts");        // subsequent → display name
    }

    // ── add-table: XML-injection safety — special chars are escaped (fix a) ────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddTable_TitleWithXmlSpecialChars_IsEscaped()
    {
        var h = new Harness();
        h.Setup(EmptySitemap, DefaultEntities);
        var service = h.Build();

        await service.AddTableAsync(
            AppName,
            new[] { "account" },
            new AddTableOptions(Group: null, Area: null, Title: "A & B <\"injected\"/>", Solution: null, Publish: false),
            progress: null,
            CancellationToken.None);

        // Raw written XML must contain escaped entities, never a raw injected element.
        h.WrittenSitemapXml.Should().NotContain("<\"injected\"");
        // Round-trips back to the exact literal value (proves attribute auto-escaping).
        var doc = XDocument.Parse(h.WrittenSitemapXml!);
        doc.Descendants("SubArea").Single().Attribute("Title")!.Value
            .Should().Be("A & B <\"injected\"/>");
    }

    // ── add-table: entity component (type 1) registered via AddAppComponents ─────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddTable_RegistersEntityComponentViaAddAppComponents()
    {
        var h = new Harness();
        h.Setup(EmptySitemap, DefaultEntities);
        var service = h.Build();

        await service.AddTableAsync(
            AppName,
            new[] { "contact" },
            new AddTableOptions(Group: null, Area: null, Title: null, Solution: null, Publish: false),
            progress: null,
            CancellationToken.None);

        // An AddAppComponents request must target the table component by the table's OWN logical
        // name (not the literal "entity", which is itself a real table) and its metadata ID, with
        // AppId typed as Guid (not EntityReference — see #1183).
        var addReq = h.ExecutedRequests.Single(r => r.RequestName == "AddAppComponents");

        addReq["AppId"].Should().BeOfType<Guid>()
            .Which.Should().Be(AppModuleId);

        addReq["Components"].Should().BeOfType<EntityReferenceCollection>()
            .Which.Should().ContainSingle(er => er.LogicalName == "contact" && er.Id == ContactMetadataId);
    }

    // ── add-table: duplicate entity throws EntityAlreadyInApp ──────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddTable_EntityAlreadyInApp_ThrowsPpdsException()
    {
        var h = new Harness();
        h.Setup(SitemapWithAccount, DefaultEntities); // account already present
        var service = h.Build();

        var act = async () => await service.AddTableAsync(
            AppName,
            new[] { "account" },
            new AddTableOptions(Group: null, Area: null, Title: null, Solution: null, Publish: false),
            progress: null,
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(ModelDrivenAppErrorCodes.EntityAlreadyInApp);
    }

    // ── add-table: unknown entity throws EntityNotFound ────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddTable_UnknownEntity_ThrowsEntityNotFound()
    {
        var h = new Harness();
        h.Setup(EmptySitemap, DefaultEntities);
        var service = h.Build();

        var act = async () => await service.AddTableAsync(
            AppName,
            new[] { "does_not_exist" },
            new AddTableOptions(Group: null, Area: null, Title: null, Solution: null, Publish: false),
            progress: null,
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(ModelDrivenAppErrorCodes.EntityNotFound);
    }

    // ── remove-table: SubArea removed from sitemap XML ─────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTable_RemovesSubAreaFromSitemap()
    {
        var h = new Harness();
        h.Setup(SitemapWithAccount, DefaultEntities);
        var service = h.Build();

        await service.RemoveTableAsync(
            AppName,
            "account",
            new ModifyOptions(Solution: null, Publish: false),
            progress: null,
            CancellationToken.None);

        var doc = XDocument.Parse(h.WrittenSitemapXml!);
        doc.Descendants("SubArea")
            .Any(s => string.Equals((string?)s.Attribute("Entity"), "account", StringComparison.OrdinalIgnoreCase))
            .Should().BeFalse();
    }

    // ── remove-table: entity component (type 1) removed via RemoveAppComponents (fix c) ──

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTable_ListedInTwoAreas_RemovesEveryEntry()
    {
        var h = new Harness();
        h.Setup("<SiteMap><Area Id='sales' Title='Sales'><Group Id='g1' Title='Core'><SubArea Id='s1' Entity='account' Title='Accounts'/>"
            + "<SubArea Id='s2' Entity='contact' Title='Contacts'/></Group></Area>"
            + "<Area Id='service' Title='Service'><Group Id='g2' Title='Core'><SubArea Id='s3' Entity='account' Title='Customers'/></Group></Area></SiteMap>",
            DefaultEntities);

        await h.Build().RemoveTableAsync(AppName, "account", new(null, false), null, default);

        var left = Assert.Single(XDocument.Parse(h.WrittenSitemapXml!).Descendants("SubArea"));
        Assert.Equal("s2", (string?)left.Attribute("Id"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTable_RemovesEntityComponentViaRemoveAppComponents()
    {
        var h = new Harness();
        h.Setup(SitemapWithAccount, DefaultEntities);
        var service = h.Build();

        await service.RemoveTableAsync(
            AppName,
            "account",
            new ModifyOptions(Solution: null, Publish: false),
            progress: null,
            CancellationToken.None);

        // A RemoveAppComponents request must target the table component by the table's OWN logical
        // name (not the literal "entity") and its metadata ID.
        var removeReqs = h.ExecutedRequests
            .Where(r => r.RequestName == "RemoveAppComponents")
            .ToList();
        removeReqs.Should().NotBeEmpty();

        var entityRefRemoved = removeReqs
            .Select(r => r["Components"] as EntityReferenceCollection)
            .Where(c => c != null)
            .SelectMany(c => c!)
            .Any(er => er.LogicalName == "account" && er.Id == AccountMetadataId);

        entityRefRemoved.Should().BeTrue();
    }

    [Fact]
    public async Task RemoveTable_RefusedSitemapSaveDoesNotRemoveComponents()
    {
        var h = new Harness();
        h.Setup(SitemapWithAccount, DefaultEntities);
        h.Client.Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new System.ServiceModel.FaultException<OrganizationServiceFault>(new OrganizationServiceFault { ErrorCode = -2147088254 }));

        var error = await Assert.ThrowsAsync<PpdsException>(() => h.Build().RemoveTableAsync(AppName, "account", new(null, false), null, default));

        Assert.Equal(ModelDrivenAppErrorCodes.StaleDraft, error.ErrorCode);
        Assert.DoesNotContain(h.ExecutedRequests, r => r.RequestName == "RemoveAppComponents");
    }

    [Fact]
    public async Task RemoveTable_RetryAfterComponentFailureFinishesWithoutAnotherSitemapWrite()
    {
        var h = new Harness();
        h.Setup(SitemapWithAccount, DefaultEntities);
        var service = h.Build();
        var attempts = 0;
        h.Client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r.RequestName == "RemoveAppComponents"), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest r, CancellationToken _) =>
            {
                Assert.Equal(AppModuleId, r["AppId"]);
                var table = Assert.Single((EntityReferenceCollection)r["Components"]);
                Assert.Equal(AccountMetadataId, table.Id);
                Assert.Equal("account", table.LogicalName);
                if (++attempts == 1) throw new InvalidOperationException("Component removal failed.");
                return new OrganizationResponse();
            });
        var options = new ModifyOptions("solution", true);
        var error = await Assert.ThrowsAsync<PpdsException>(() => service.RemoveTableAsync(AppName, "account", options, null, default));

        Assert.Equal(ModelDrivenAppErrorCodes.UpdateFailed, error.ErrorCode);
        Assert.Contains("no longer in the sitemap", error.Message);
        Assert.Contains("components may still be in app", error.Message);
        Assert.Contains("Run the command again", error.Message);
        Assert.DoesNotContain(XDocument.Parse(h.WrittenSitemapXml!).Descendants("SubArea"), s => (string?)s.Attribute("Entity") == "account");
        Assert.DoesNotContain(h.ExecutedRequests, r => r is AddSolutionComponentRequest or PublishXmlRequest);

        await service.RemoveTableAsync(AppName, "account", options, null, default);

        h.Client.Verify(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(2, attempts);
        Assert.Contains(h.ExecutedRequests, r => r is AddSolutionComponentRequest);
        Assert.Contains(h.ExecutedRequests, r => r is PublishXmlRequest);
    }

    // ── remove-table: entity not in app throws EntityNotInApp ──────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTable_EntityNotInApp_ThrowsPpdsException()
    {
        var h = new Harness();
        h.Setup(SitemapWithAccount, DefaultEntities);
        var service = h.Build();

        var act = async () => await service.RemoveTableAsync(
            AppName,
            "contact", // not present in SitemapWithAccount
            new ModifyOptions(Solution: null, Publish: false),
            progress: null,
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(ModelDrivenAppErrorCodes.EntityNotInApp);
        Assert.DoesNotContain(h.ExecutedRequests, r => r is UpdateRequest);
    }

    [Fact]
    public async Task RemoveTable_AppNeverPublished_StillRemovesTheTableComponent()
    {
        var h = new Harness { TableComponentVisible = false };
        h.Setup(SitemapWithAccount, DefaultEntities);

        await h.Build().RemoveTableAsync(AppName, "account", new(null, false), null, default);

        var removed = Assert.Single(h.ExecutedRequests, r => r.RequestName == "RemoveAppComponents");
        Assert.Equal(AccountMetadataId, Assert.Single((EntityReferenceCollection)removed["Components"]).Id);
    }

    // ── set-forms/views/charts: --all XOR named component validation (fix e) ───

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SetForms_AllAndNamedComponent_ThrowsInvalidArguments()
    {
        var h = new Harness();
        h.Setup(SitemapWithAccount, DefaultEntities);
        var service = h.Build();

        var options = new ComponentSelectionOptions(
            All: true,
            ComponentNames: new[] { "Main Form" },
            Solution: null,
            Publish: false);

        var act = async () => await service.SetFormsAsync(
            AppName, "account", options, progress: null, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(ModelDrivenAppErrorCodes.InvalidArguments);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SetViews_NeitherAllNorNamed_ThrowsInvalidArguments()
    {
        var h = new Harness();
        h.Setup(SitemapWithAccount, DefaultEntities);
        var service = h.Build();

        var options = new ComponentSelectionOptions(
            All: false,
            ComponentNames: Array.Empty<string>(),
            Solution: null,
            Publish: false);

        var act = async () => await service.SetViewsAsync(
            AppName, "account", options, progress: null, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(ModelDrivenAppErrorCodes.InvalidArguments);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SetCharts_AllAndNamedComponent_ThrowsInvalidArguments()
    {
        var h = new Harness();
        h.Setup(SitemapWithAccount, DefaultEntities);
        var service = h.Build();

        var options = new ComponentSelectionOptions(
            All: true,
            ComponentNames: new[] { "By Owner" },
            Solution: null,
            Publish: false);

        var act = async () => await service.SetChartsAsync(
            AppName, "account", options, progress: null, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(ModelDrivenAppErrorCodes.InvalidArguments);
    }

    // ── set-views: AddAppComponents passes AppId as Guid, not EntityReference (#1183) ──

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SetViews_NamedView_AddAppComponentsPassesAppIdAsGuid()
    {
        var h = new Harness();
        h.Setup(SitemapWithAccount, DefaultEntities);

        var viewId = new Guid("eeeeeeee-5555-5555-5555-555555555555");
        const string viewName = "Active Accounts";

        // ResolveViewIdsAsync → savedquery lookup returns the named view to add.
        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "savedquery"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity>
            {
                new("savedquery") { RowVersion = "418", ["savedqueryid"] = viewId, ["name"] = viewName }
            }));

        var service = h.Build();

        // Explicit named view (NOT --all) — this is the only path that hits the add helper.
        var options = new ComponentSelectionOptions(
            All: false,
            ComponentNames: new[] { viewName },
            Solution: null,
            Publish: false);

        await service.SetViewsAsync(
            AppName, "account", options, progress: null, CancellationToken.None);

        // The AddAppComponents message must type AppId as the appmodule Guid. Passing an
        // EntityReference triggers Dataverse's "Input field type 'EntityReference' does not
        // match expected type 'Guid' for field 'AppId'" — the #1183 regression.
        var addReq = h.ExecutedRequests.Single(r => r.RequestName == "AddAppComponents");

        addReq["AppId"].Should().BeOfType<Guid>()
            .Which.Should().Be(AppModuleId);

        // The components themselves are still EntityReferences to the savedquery rows.
        addReq["Components"].Should().BeOfType<EntityReferenceCollection>()
            .Which.Should().ContainSingle(er => er.LogicalName == "savedquery" && er.Id == viewId);
    }

    // ── ResolveAppAsync: draft app resolved via RetrieveUnpublishedMultiple ────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddTable_DraftApp_ResolvedViaUnpublishedMultiple()
    {
        // Draft apps are not returned by RetrieveMultiple. ResolveAppAsync must use
        // RetrieveUnpublishedMultiple so both draft and published apps are found.
        // The harness's Setup() routes ExecuteAsync/appmodule to the app entity, so
        // this test verifies the full flow succeeds without any RetrieveMultiple on appmodule.
        var h = new Harness();
        h.Setup(EmptySitemap, DefaultEntities);
        var service = h.Build();

        // Should not throw AppNotFound even though no RetrieveMultiple mock for appmodule is set.
        await service.AddTableAsync(
            AppName,
            new[] { "contact" },
            new AddTableOptions(Group: null, Area: null, Title: null, Solution: null, Publish: false),
            progress: null,
            CancellationToken.None);

        h.WrittenSitemapXml.Should().NotBeNull();
    }

    // ── add-table: draft app — sitemap created when appmodulecomponent is empty ────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddTable_DraftApp_FallsBackToSitemapDirectQuery()
    {
        // Draft/brand-new app: appmodulecomponent has no sitemap entry (componenttype=62).
        // AddTableAsync must build the full XML first, then create the sitemap record via
        // CreateAsync with that content (no dummy structure left behind).
        var h = new Harness();
        h.SetupDraftApp(DefaultEntities);
        var service = h.Build();

        await service.AddTableAsync(
            AppName,
            new[] { "contact" },
            new AddTableOptions(Group: null, Area: null, Title: null, Solution: null, Publish: false),
            progress: null,
            CancellationToken.None);

        // Sitemap must have been CREATED (not patched) with the entity already in it.
        h.CreatedSitemapXml.Should().NotBeNull();
        var doc = XDocument.Parse(h.CreatedSitemapXml!);
        doc.Descendants("SubArea")
            .Should().ContainSingle(s => (string?)s.Attribute("Entity") == "contact");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddTable_BrandNewDraftApp_CreatesSitemap()
    {
        // Brand-new draft app: AddTableAsync must create the sitemap via CreateAsync and
        // register it via AddAppComponents so subsequent calls find it in appmodulecomponent.
        var h = new Harness();
        h.SetupDraftApp(DefaultEntities);
        var service = h.Build();

        await service.AddTableAsync(
            AppName,
            new[] { "contact" },
            new AddTableOptions(Group: null, Area: null, Title: null, Solution: null, Publish: false),
            progress: null,
            CancellationToken.None);

        // CreateAsync must have been called with a sitemap entity.
        h.Client.Verify(c => c.CreateAsync(
            It.Is<Entity>(e => e.LogicalName == "sitemap"),
            It.IsAny<CancellationToken>()), Times.Once);

        // AddAppComponents must have been called to register the new sitemap.
        var sitemapAddReq = h.ExecutedRequests
            .Where(r => r.RequestName == "AddAppComponents")
            .FirstOrDefault(r =>
            {
                var comps = r["Components"] as EntityReferenceCollection;
                return comps != null && comps.Any(er => er.LogicalName == "sitemap" && er.Id == SitemapId);
            });
        sitemapAddReq.Should().NotBeNull("an AddAppComponents call for the sitemap component was expected");

        // The contact table must be in the created sitemap XML.
        h.CreatedSitemapXml.Should().NotBeNull();
        var doc = XDocument.Parse(h.CreatedSitemapXml!);
        doc.Descendants("SubArea").Should().ContainSingle(s => (string?)s.Attribute("Entity") == "contact");

        // The created sitemap must share the app's uniquename so a later run discovers it via Tier 2
        // instead of minting a duplicate (which Dataverse rejects: "App can't have multiple site maps").
        h.CreatedSitemapName.Should().Be(AppUniqueName);
        // Without a display name, Dataverse refuses to import a solution with the app (GH #2406).
        h.CreatedSitemapDisplayName.Should().Be(AppName);
    }

    [Theory]
    [InlineData("add", null, AppName)]
    [InlineData("remove", null, AppName)]
    [InlineData("set", null, AppName)]
    [InlineData("set", "", AppName)]
    [InlineData("add", "Maker's name", null)]
    [InlineData("remove", "Maker's name", null)]
    [InlineData("set", "Maker's name", null)]
    public async Task SitemapWrite_NamesOnlyASitemapWithoutAName(string write, string? existing, string? written)
    {
        var h = new Harness { ExistingSitemapDisplayName = existing };
        h.Setup(SitemapWithAccount, DefaultEntities);
        var service = h.Build();

        await (write switch
        {
            "add" => service.AddTableAsync(AppName, ["contact"], new AddTableOptions(null, null, null, null, false), null, default),
            "remove" => service.RemoveTableAsync(AppName, "account", new(null, false), null, default),
            _ => service.SetSitemapXmlAsync(AppName, SitemapWithAccount, new(null, false), null, default)
        });

        h.WrittenSitemapXml.Should().NotBeNull();
        h.WrittenSitemapDisplayName.Should().Be(written);
    }

    // ── add-table: maker-created draft sitemap found via uniquename (Tier 2) ────

    /// <summary>
    /// Regression for the duplicate-sitemap bug: a maker-created draft app has a sitemap whose
    /// sitemapnameunique equals the app's uniquename, but it is NOT yet in appmodulecomponent
    /// (Tier 1 misses). Tier 2 must find it by shared unique name and PATCH it — never create a
    /// second sitemap, which Dataverse rejects with 0x80050111 "App can't have multiple site maps".
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddTable_MakerDraftApp_FindsSitemapByUniqueNameAndPatches()
    {
        var h = new Harness();
        h.SetupMakerDraftApp(SitemapWithAccount, DefaultEntities);
        var service = h.Build();

        await service.AddTableAsync(
            AppName,
            new[] { "contact" },
            new AddTableOptions(Group: null, Area: null, Title: null, Solution: null, Publish: false),
            progress: null,
            CancellationToken.None);

        // Existing sitemap must be UPDATED, not duplicated.
        h.WrittenSitemapXml.Should().NotBeNull("sitemap found via uniquename must be patched via UpdateAsync");
        h.Client.Verify(
            c => c.CreateAsync(It.Is<Entity>(e => e.LogicalName == "sitemap"), It.IsAny<CancellationToken>()),
            Times.Never(),
            "no new sitemap must be created when an existing one is found by shared uniquename");

        var doc = XDocument.Parse(h.WrittenSitemapXml!);
        doc.Descendants("SubArea")
            .Select(s => s.Attribute("Entity")?.Value)
            .Should().Contain("contact", "the new entity must appear in the patched sitemap XML");
    }

    // ── sitemap read: raw XML + unpublished ────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetSitemapXml_Unpublished_ReturnsRawXmlUnparsed()
    {
        // The raw read must return the sitemap XML verbatim (not a parsed structure), reading the
        // unpublished/draft record via RetrieveUnpublishedMultiple.
        var h = new Harness();
        h.Setup(SitemapWithAccount, DefaultEntities);
        var service = h.Build();

        var xml = await service.GetSitemapXmlAsync(AppName, unpublished: true, CancellationToken.None);

        xml.Should().Be(SitemapWithAccount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetSitemap_Unpublished_ParsesDraftStructure()
    {
        var h = new Harness();
        h.Setup(SitemapWithAccount, DefaultEntities);
        var service = h.Build();

        var structure = await service.GetSitemapAsync(AppName, unpublished: true, CancellationToken.None);

        structure.Areas
            .SelectMany(a => a.Groups)
            .SelectMany(g => g.SubAreas)
            .Should().Contain(s => s.Entity == "account");
    }

    // ── ResolveAppAsync: app not found throws AppNotFound (D4) ──────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTable_AppNotFound_ThrowsAppNotFound()
    {
        var h = new Harness();
        h.Setup(SitemapWithAccount, DefaultEntities);
        // Override ExecuteAsync so the RetrieveUnpublishedMultiple on appmodule returns nothing.
        h.Client.Setup(c => c.ExecuteAsync(
                It.IsAny<OrganizationRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest req, CancellationToken _) =>
            {
                h.ExecutedRequests.Add(req);
                if (req is RetrieveUnpublishedMultipleRequest unpubReq
                    && ((QueryExpression)unpubReq.Query).EntityName == "appmodule")
                {
                    return new RetrieveUnpublishedMultipleResponse
                    {
                        Results = { ["EntityCollection"] = new EntityCollection(new List<Entity>()) }
                    };
                }
                return new OrganizationResponse();
            });
        var service = h.Build();

        var act = async () => await service.RemoveTableAsync(
            "Ghost App",
            "account",
            new ModifyOptions(Solution: null, Publish: false),
            progress: null,
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(ModelDrivenAppErrorCodes.AppNotFound);
    }

    // ── Constructor guards ─────────────────────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public void Constructor_ThrowsOnNullPool()
    {
        var act = () => new ModelDrivenAppService(
            null!,
            new Mock<ICachedMetadataProvider>().Object,
            new SitemapXmlValidator(new SitemapSchemaResources()),
            new NullLogger<ModelDrivenAppService>(),
            TestEnvironmentConfirmation.Create());

        act.Should().Throw<ArgumentNullException>().WithParameterName("pool");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Constructor_ThrowsOnNullMetadata()
    {
        var act = () => new ModelDrivenAppService(
            new Mock<IDataverseConnectionPool>().Object,
            null!,
            new SitemapXmlValidator(new SitemapSchemaResources()),
            new NullLogger<ModelDrivenAppService>(),
            TestEnvironmentConfirmation.Create());

        act.Should().Throw<ArgumentNullException>().WithParameterName("metadata");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Constructor_ThrowsOnNullConfirmation()
    {
        var act = () => new ModelDrivenAppService(
            new Mock<IDataverseConnectionPool>().Object,
            new Mock<ICachedMetadataProvider>().Object,
            new SitemapXmlValidator(new SitemapSchemaResources()),
            new NullLogger<ModelDrivenAppService>(),
            null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("confirmation");
    }

    // ── Copilot wiring (add/remove/list) ───────────────────────────────────────

    private static readonly Guid CopilotBotId = new("eeeeeeee-6666-6666-6666-666666666666");
    private const string CopilotBotName = "Test Copilot Agent";
    private const string CopilotBotSchema = "cr8a6_test";

    // {prefix}_{appUniqueName}_schemaname_{botSchema} where prefix is the bot schema's leading segment.
    private const string ExpectedCopilotUniqueName = "cr8a6_ppds_myapp_schemaname_cr8a6_test";

    // A sitemap containing BOTH lead and opportunity — exercises the #1192 table-pair eligibility rule.
    private const string SitemapWithLeadAndOpportunity =
        @"<SiteMap><Area Id=""Area1"" Title=""Main""><Group Id=""Group1"" Title=""Sales"">"
        + @"<SubArea Id=""sub_lead"" Entity=""lead"" Title=""Leads"" />"
        + @"<SubArea Id=""sub_opp"" Entity=""opportunity"" Title=""Opportunities"" /></Group></Area></SiteMap>";

    private static void SetupCopilotCommon(Harness h, string sitemapXml = SitemapWithAccount)
    {
        h.Client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        h.Client.Setup(c => c.Dispose());
        h.Pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(h.Client.Object);

        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "bot"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity>
            {
                new("bot")
                {
                    ["botid"] = CopilotBotId,
                    ["name"] = CopilotBotName,
                    ["schemaname"] = CopilotBotSchema
                }
            }));

        // Eligibility preflight (#1192) reads the app's sitemap: appmodulecomponent (type 62) → sitemap id,
        // then RetrieveUnpublishedMultiple → sitemapxml. The default sitemap has no Lead+Opportunity pair.
        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "appmodulecomponent"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity>
            {
                new("appmodulecomponent") { ["objectid"] = SitemapId }
            }));

        // ResolveAppAsync resolves the appmodule via RetrieveUnpublishedMultiple (draft apps visible);
        // the sitemap fetch also uses RetrieveUnpublishedMultiple. Branch on the queried entity.
        h.Client.Setup(c => c.ExecuteAsync(
                It.IsAny<OrganizationRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest req, CancellationToken _) =>
            {
                h.ExecutedRequests.Add(req);
                if (req is RetrieveUnpublishedMultipleRequest unpubReq)
                {
                    var qe = (QueryExpression)unpubReq.Query;
                    if (qe.EntityName == "appmodule")
                    {
                        return new RetrieveUnpublishedMultipleResponse
                        {
                            Results =
                            {
                                ["EntityCollection"] = new EntityCollection(new List<Entity>
                                {
                                    new("appmodule") { ["appmoduleid"] = AppModuleId, ["uniquename"] = AppUniqueName, ["name"] = AppName }
                                })
                            }
                        };
                    }

                    return new RetrieveUnpublishedMultipleResponse
                    {
                        Results =
                        {
                            ["EntityCollection"] = new EntityCollection(new List<Entity>
                            {
                                new("sitemap") { RowVersion = "418", ["sitemapid"] = SitemapId, ["sitemapxml"] = sitemapXml }
                            })
                        }
                    };
                }

                return new OrganizationResponse();
            });
    }

    private static Entity BotBoundAppElement(Guid appElementId)
    {
        var entity = new Entity("appelement")
        {
            ["appelementid"] = appElementId,
            ["uniquename"] = ExpectedCopilotUniqueName,
            ["name"] = CopilotBotSchema,
            ["objectid"] = new EntityReference("bot", CopilotBotId)
        };
        // RetrieveMultiple surfaces the bot display name via FormattedValues, not EntityReference.Name.
        entity.FormattedValues["objectid"] = CopilotBotName;
        return entity;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddCopilot_NewBinding_CreatesAppElementWithBotObjectId()
    {
        var h = new Harness();
        SetupCopilotCommon(h);

        // No existing appelement (unbound row absent) and the bot is not yet wired.
        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "appelement"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity>()));

        Entity? created = null;
        var newId = new Guid("ffffffff-7777-7777-7777-777777777777");
        h.Client.Setup(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()))
            .Callback<Entity, CancellationToken>((e, _) => created = e)
            .ReturnsAsync(newId);

        var service = h.Build();
        var result = await service.AddCopilotAsync(
            AppName, CopilotBotName, new CopilotOptions(Publish: false, DryRun: false), progress: null, CancellationToken.None);

        created.Should().NotBeNull();
        created!.LogicalName.Should().Be("appelement");
        created.GetAttributeValue<string>("uniquename").Should().Be(ExpectedCopilotUniqueName);
        created.GetAttributeValue<string>("name").Should().Be(CopilotBotSchema);

        var parent = created.GetAttributeValue<EntityReference>("parentappmoduleid");
        parent.LogicalName.Should().Be("appmodule");
        parent.Id.Should().Be(AppModuleId);

        // The crux: the polymorphic objectid must be an EntityReference whose target type is "bot".
        var objectId = created.GetAttributeValue<EntityReference>("objectid");
        objectId.Should().NotBeNull();
        objectId!.LogicalName.Should().Be("bot");
        objectId.Id.Should().Be(CopilotBotId);

        result.DryRun.Should().BeFalse();
        result.AppElementId.Should().Be(newId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddCopilot_UniqueNameCollision_CreatesWithFallbackName()
    {
        var h = new Harness();
        SetupCopilotCommon(h);

        // Bot not yet wired.
        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "appelement"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity>()));

        // First create collides with a stale row on the maker-convention name; the second (suffixed)
        // create succeeds. objectid is never updated/deleted — only created.
        var created = new List<Entity>();
        var calls = 0;
        var newId = new Guid("99999999-8888-8888-8888-999999999999");
        h.Client.Setup(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()))
            .Returns<Entity, CancellationToken>((e, _) =>
            {
                created.Add(e);
                calls++;
                if (calls == 1)
                {
                    throw new InvalidOperationException(
                        "Cannot complete the creation of AppElement because it violates a database constraint. " +
                        "The violation happens on the key uniquename: " + ExpectedCopilotUniqueName);
                }

                return Task.FromResult(newId);
            });

        var service = h.Build();
        var result = await service.AddCopilotAsync(
            AppName, CopilotBotName, new CopilotOptions(Publish: false, DryRun: false), progress: null, CancellationToken.None);

        created.Should().HaveCount(2);
        created[0].GetAttributeValue<string>("uniquename").Should().Be(ExpectedCopilotUniqueName);

        // Fallback name keeps the maker-convention base but appends a unique suffix ("_" + 8 hex).
        var fallbackName = created[1].GetAttributeValue<string>("uniquename");
        fallbackName.Should().StartWith(ExpectedCopilotUniqueName + "_");
        fallbackName.Should().NotBe(ExpectedCopilotUniqueName);
        fallbackName.Length.Should().Be(ExpectedCopilotUniqueName.Length + 9);

        var objectId = created[1].GetAttributeValue<EntityReference>("objectid");
        objectId!.LogicalName.Should().Be("bot");
        objectId.Id.Should().Be(CopilotBotId);

        h.Client.Verify(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Client.Verify(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Client.Verify(c => c.DeleteAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        result.AppElementId.Should().Be(newId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddCopilot_LongNames_CapsUniqueNameAt100()
    {
        var h = new Harness();
        SetupCopilotCommon(h);

        // A long app unique name would push the maker-convention name past the 100-char limit.
        var longAppUnique = new string('a', 120);
        h.Client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest req, CancellationToken _) =>
            {
                if (req is RetrieveUnpublishedMultipleRequest unpubReq)
                {
                    var qe = (QueryExpression)unpubReq.Query;
                    if (qe.EntityName == "appmodule")
                    {
                        return new RetrieveUnpublishedMultipleResponse
                        {
                            Results =
                            {
                                ["EntityCollection"] = new EntityCollection(new List<Entity>
                                {
                                    new("appmodule")
                                    {
                                        ["appmoduleid"] = AppModuleId,
                                        ["uniquename"] = longAppUnique,
                                        ["name"] = AppName
                                    }
                                })
                            }
                        };
                    }

                    return new RetrieveUnpublishedMultipleResponse
                    {
                        Results =
                        {
                            ["EntityCollection"] = new EntityCollection(new List<Entity>
                            {
                                new("sitemap") { RowVersion = "418", ["sitemapid"] = SitemapId, ["sitemapxml"] = SitemapWithAccount }
                            })
                        }
                    };
                }
                return new OrganizationResponse();
            });
        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "appelement"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity>()));

        Entity? created = null;
        h.Client.Setup(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()))
            .Callback<Entity, CancellationToken>((e, _) => created = e)
            .ReturnsAsync(Guid.NewGuid());

        var service = h.Build();
        await service.AddCopilotAsync(
            AppName, CopilotBotName, new CopilotOptions(Publish: false, DryRun: false), progress: null, CancellationToken.None);

        created.Should().NotBeNull();
        created!.GetAttributeValue<string>("uniquename").Length.Should().BeLessThanOrEqualTo(100);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddCopilot_DryRun_DoesNotWrite()
    {
        var h = new Harness();
        SetupCopilotCommon(h);
        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "appelement"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity>()));

        var service = h.Build();
        var result = await service.AddCopilotAsync(
            AppName, CopilotBotName, new CopilotOptions(Publish: false, DryRun: true), progress: null, CancellationToken.None);

        result.DryRun.Should().BeTrue();
        result.BotId.Should().Be(CopilotBotId);
        result.UniqueName.Should().Be(ExpectedCopilotUniqueName);
        h.Client.Verify(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Client.Verify(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Client.Verify(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddCopilot_AlreadyWired_ThrowsCopilotAlreadyInApp()
    {
        var h = new Harness();
        SetupCopilotCommon(h);

        // The bot is already wired (a bot-bound appelement exists).
        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "appelement"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity> { BotBoundAppElement(Guid.NewGuid()) }));

        var service = h.Build();
        var act = async () => await service.AddCopilotAsync(
            AppName, CopilotBotName, new CopilotOptions(Publish: false, DryRun: false), progress: null, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(ModelDrivenAppErrorCodes.CopilotAlreadyInApp);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveCopilot_DeletesBoundAppElement()
    {
        var h = new Harness();
        SetupCopilotCommon(h);

        var elementId = new Guid("13131313-aaaa-bbbb-cccc-131313131313");
        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "appelement"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity> { BotBoundAppElement(elementId) }));

        (string Entity, Guid Id)? deleted = null;
        h.Client.Setup(c => c.DeleteAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback<string, Guid, CancellationToken>((n, id, _) => deleted = (n, id))
            .Returns(Task.CompletedTask);

        var service = h.Build();
        var result = await service.RemoveCopilotAsync(
            AppName, CopilotBotName, new CopilotOptions(Publish: false, DryRun: false), progress: null, CancellationToken.None);

        deleted.Should().NotBeNull();
        deleted!.Value.Entity.Should().Be("appelement");
        deleted.Value.Id.Should().Be(elementId);
        result.AppElementId.Should().Be(elementId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveCopilot_NotWired_ThrowsCopilotNotInApp()
    {
        var h = new Harness();
        SetupCopilotCommon(h);
        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "appelement"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity>()));

        var service = h.Build();
        var act = async () => await service.RemoveCopilotAsync(
            AppName, CopilotBotName, new CopilotOptions(Publish: false, DryRun: false), progress: null, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(ModelDrivenAppErrorCodes.CopilotNotInApp);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveCopilot_DryRun_DoesNotDelete()
    {
        var h = new Harness();
        SetupCopilotCommon(h);
        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "appelement"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity> { BotBoundAppElement(Guid.NewGuid()) }));

        var service = h.Build();
        var result = await service.RemoveCopilotAsync(
            AppName, CopilotBotName, new CopilotOptions(Publish: false, DryRun: true), progress: null, CancellationToken.None);

        result.DryRun.Should().BeTrue();
        h.Client.Verify(c => c.DeleteAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ListCopilots_ReturnsOnlyBotBindings()
    {
        var h = new Harness();
        SetupCopilotCommon(h);

        // Mixed objectid targets: one bot (kept), one aiskillconfig and one unbound row (filtered out).
        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "appelement"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity>
            {
                BotBoundAppElement(new Guid("14141414-aaaa-bbbb-cccc-141414141414")),
                new("appelement")
                {
                    ["appelementid"] = Guid.NewGuid(),
                    ["objectid"] = new EntityReference("aiskillconfig", Guid.NewGuid())
                },
                new("appelement") { ["appelementid"] = Guid.NewGuid() } // objectid null
            }));

        var service = h.Build();
        var copilots = await service.ListCopilotsAsync(AppName, CancellationToken.None);

        copilots.Should().HaveCount(1);
        copilots[0].BotId.Should().Be(CopilotBotId);
        copilots[0].BotName.Should().Be(CopilotBotName);
    }

    // ── #1195: production write-protection gate ────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddCopilot_ProductionWithoutConfirm_ThrowsWriteBlocked()
    {
        var h = new Harness { EnvType = EnvironmentType.Production };
        SetupCopilotCommon(h);
        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "appelement"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity>()));

        var service = h.Build();
        var act = async () => await service.AddCopilotAsync(
            AppName, CopilotBotName, new CopilotOptions(Publish: false, DryRun: false), progress: null, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(EnvironmentConfirmationErrorCodes.Required);
        h.Client.Verify(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddCopilot_ProductionWithConfirm_Proceeds()
    {
        var h = new Harness { EnvType = EnvironmentType.Production };
        SetupCopilotCommon(h);
        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "appelement"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity>()));
        var newId = new Guid("ab1d0000-0000-0000-0000-000000000001");
        h.Client.Setup(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(newId);

        await h.Confirmation.EnsureConfirmedAsync("test", TestEnvironmentConfirmation.Url);
        var service = h.Build();
        var result = await service.AddCopilotAsync(
            AppName, CopilotBotName, new CopilotOptions(Publish: false, DryRun: false),
            progress: null, CancellationToken.None);

        result.AppElementId.Should().Be(newId);
        h.Client.Verify(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddCopilot_ProductionDryRun_NotBlocked()
    {
        // A dry run performs no write, so the production guard must not block it.
        var h = new Harness { EnvType = EnvironmentType.Production };
        SetupCopilotCommon(h);
        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "appelement"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity>()));

        var service = h.Build();
        var result = await service.AddCopilotAsync(
            AppName, CopilotBotName, new CopilotOptions(Publish: false, DryRun: true), progress: null, CancellationToken.None);

        result.DryRun.Should().BeTrue();
        h.Client.Verify(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(EnvironmentType.Production, "")]
    [InlineData(EnvironmentType.Unknown, " A saved type Unknown is treated as Production.")]
    [Trait("Category", "Unit")]
    public async Task AddTable_ProductionWithoutConfirm_ThrowsWriteBlocked(EnvironmentType type, string reason)
    {
        // The gate applies to every write-capable subcommand, not just add-copilot.
        var h = new Harness { EnvType = type };
        h.Setup(SitemapWithAccount, DefaultEntities);
        var service = h.Build();

        var act = async () => await service.AddTableAsync(
            AppName,
            new[] { "contact" },
            new AddTableOptions(Group: null, Area: null, Title: null, Solution: null, Publish: false),
            progress: null,
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(EnvironmentConfirmationErrorCodes.Required);
        ex.Which.Message.Should().Contain($"--confirm-env {TestEnvironmentConfirmation.Url}").And.EndWith(reason);
        h.WrittenSitemapXml.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddTable_DuringAShakedown_IsRefused()
    {
        var h = new Harness { Shakedown = new ActiveFakeShakedownGuard() };
        h.Setup(SitemapWithAccount, DefaultEntities);

        var act = async () => await h.Build().AddTableAsync(
            AppName,
            new[] { "contact" },
            new AddTableOptions(Group: null, Area: null, Title: null, Solution: null, Publish: false),
            progress: null,
            CancellationToken.None);

        (await act.Should().ThrowAsync<PpdsException>()).Which.ErrorCode.Should().Be(ErrorCodes.Safety.ShakedownActive);
        h.WrittenSitemapXml.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddTable_ProductionWithConfirm_Proceeds()
    {
        var h = new Harness { EnvType = EnvironmentType.Production };
        h.Setup(SitemapWithAccount, DefaultEntities);
        await h.Confirmation.EnsureConfirmedAsync("test", TestEnvironmentConfirmation.Url);
        var service = h.Build();

        await service.AddTableAsync(
            AppName,
            new[] { "contact" },
            new AddTableOptions(Group: null, Area: null, Title: null, Solution: null, Publish: false),
            progress: null,
            CancellationToken.None);

        h.WrittenSitemapXml.Should().NotBeNull();
    }

    // ── #1192: app-eligibility preflight ───────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddCopilot_UnsupportedTemplateApp_ThrowsCopilotAppUnsupported()
    {
        var h = new Harness();
        SetupCopilotCommon(h);
        // Override the app to a known-unsupported first-party app (matched by display name).
        // Resolution uses RetrieveUnpublishedMultiple, so override that path (appmodule → Sales Hub;
        // sitemap → default) ahead of SetupCopilotCommon's setup.
        h.Client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest req, CancellationToken _) =>
            {
                h.ExecutedRequests.Add(req);
                if (req is RetrieveUnpublishedMultipleRequest unpubReq)
                {
                    var qe = (QueryExpression)unpubReq.Query;
                    if (qe.EntityName == "appmodule")
                    {
                        return new RetrieveUnpublishedMultipleResponse
                        {
                            Results =
                            {
                                ["EntityCollection"] = new EntityCollection(new List<Entity>
                                {
                                    new("appmodule") { ["appmoduleid"] = AppModuleId, ["uniquename"] = "msdyn_saleshub", ["name"] = "Sales Hub" }
                                })
                            }
                        };
                    }

                    return new RetrieveUnpublishedMultipleResponse
                    {
                        Results =
                        {
                            ["EntityCollection"] = new EntityCollection(new List<Entity>
                            {
                                new("sitemap") { RowVersion = "418", ["sitemapid"] = SitemapId, ["sitemapxml"] = SitemapWithAccount }
                            })
                        }
                    };
                }

                return new OrganizationResponse();
            });
        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "appelement"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity>()));

        var service = h.Build();
        var act = async () => await service.AddCopilotAsync(
            "Sales Hub", CopilotBotName, new CopilotOptions(Publish: false, DryRun: false), progress: null, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(ModelDrivenAppErrorCodes.CopilotAppUnsupported);
        h.Client.Verify(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddCopilot_LeadAndOpportunityApp_ThrowsCopilotAppUnsupported()
    {
        var h = new Harness();
        SetupCopilotCommon(h, SitemapWithLeadAndOpportunity);
        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "appelement"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity>()));

        var service = h.Build();
        var act = async () => await service.AddCopilotAsync(
            AppName, CopilotBotName, new CopilotOptions(Publish: false, DryRun: false), progress: null, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(ModelDrivenAppErrorCodes.CopilotAppUnsupported);
        // The table-pair rule is reported distinctly.
        ex.Which.Message.Should().Contain("Lead and Opportunity");
        h.Client.Verify(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddCopilot_UnsupportedApp_ForceBypass_Creates()
    {
        var h = new Harness();
        SetupCopilotCommon(h, SitemapWithLeadAndOpportunity);
        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "appelement"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity>()));
        var newId = new Guid("ab1d0000-0000-0000-0000-000000000002");
        h.Client.Setup(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(newId);

        var service = h.Build();
        var result = await service.AddCopilotAsync(
            AppName, CopilotBotName, new CopilotOptions(Publish: false, DryRun: false, Force: true),
            progress: null, CancellationToken.None);

        result.Forced.Should().BeTrue();
        result.EligibilityReason.Should().NotBeNull();
        result.AppElementId.Should().Be(newId);
        h.Client.Verify(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddCopilot_UnsupportedApp_DryRun_ReportsVerdictWithoutWriting()
    {
        var h = new Harness();
        SetupCopilotCommon(h, SitemapWithLeadAndOpportunity);
        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "appelement"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity>()));

        var service = h.Build();
        var result = await service.AddCopilotAsync(
            AppName, CopilotBotName, new CopilotOptions(Publish: false, DryRun: true), progress: null, CancellationToken.None);

        result.DryRun.Should().BeTrue();
        result.EligibilityReason.Should().Contain("Lead and Opportunity");
        result.Forced.Should().BeFalse();
        h.Client.Verify(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── inspect-app-assistant (copilot doctor) — read-only diagnostic (#1193) ─────

    private static readonly Guid SecondElementId = new("17171717-aaaa-bbbb-cccc-171717171717");

    // Wires the pool/client mocks shared by inspect tests: a single resolvable app.
    private static void SetupInspectCommon(Harness h)
    {
        h.Client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        h.Client.Setup(c => c.Dispose());
        h.Pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(h.Client.Object);

        // ResolveAppAsync resolves the appmodule via RetrieveUnpublishedMultiple (draft apps visible).
        h.Client.Setup(c => c.ExecuteAsync(
                It.IsAny<OrganizationRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest req, CancellationToken _) =>
            {
                h.ExecutedRequests.Add(req);
                if (req is RetrieveUnpublishedMultipleRequest unpubReq
                    && ((QueryExpression)unpubReq.Query).EntityName == "appmodule")
                {
                    return new RetrieveUnpublishedMultipleResponse
                    {
                        Results =
                        {
                            ["EntityCollection"] = new EntityCollection(new List<Entity>
                            {
                                new("appmodule") { ["appmoduleid"] = AppModuleId, ["uniquename"] = AppUniqueName, ["name"] = AppName }
                            })
                        }
                    };
                }

                return new OrganizationResponse();
            });
    }

    private static void SetupAppElements(Harness h, params Entity[] rows)
    {
        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "appelement"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(rows.ToList()));
    }

    private static void SetupBots(Harness h, params Entity[] bots)
    {
        h.Client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(qe => qe.EntityName == "bot"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(bots.ToList()));
    }

    private static Entity BotEntity(Guid id, string name, bool isLightweightBot) =>
        new("bot") { ["botid"] = id, ["name"] = name, ["islightweightbot"] = isLightweightBot };

    // A copilot-shaped appelement whose objectid is null (dangling, no target bot).
    private static Entity OrphanCopilotAppElement(Guid appElementId) =>
        new("appelement")
        {
            ["appelementid"] = appElementId,
            // Carries the "_schemaname_" maker-convention marker, but no objectid.
            ["uniquename"] = "cr8a6_ppds_myapp_schemaname_cr8a6_orphan"
        };

    [Fact]
    [Trait("Category", "Unit")]
    public async Task InspectAppAssistant_NotAppAssistant_FlaggedWhenIsLightweightBotFalse()
    {
        var h = new Harness();
        SetupInspectCommon(h);

        var elementId = new Guid("15151515-aaaa-bbbb-cccc-151515151515");
        SetupAppElements(h, BotBoundAppElement(elementId));
        SetupBots(h, BotEntity(CopilotBotId, CopilotBotName, isLightweightBot: false));

        var service = h.Build();
        var diag = await service.InspectAppAssistantAsync(AppName, CancellationToken.None);

        diag.IsHealthy.Should().BeFalse();
        diag.Findings.Should().ContainSingle(f => f.Kind == AppAssistantFindingKind.NotAppAssistant);
        var finding = diag.Findings.Single(f => f.Kind == AppAssistantFindingKind.NotAppAssistant);
        finding.BotId.Should().Be(CopilotBotId);
        finding.BotName.Should().Be(CopilotBotName);
        finding.IsLightweightBot.Should().BeFalse();
        finding.AppElementIds.Should().ContainSingle().Which.Should().Be(elementId);
        finding.Remediation.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task InspectAppAssistant_DuplicateBinding_Flagged()
    {
        var h = new Harness();
        SetupInspectCommon(h);

        var firstId = new Guid("16161616-aaaa-bbbb-cccc-161616161616");
        // Two appelements bind the same bot. The bot IS an app assistant, so only the
        // duplicate is flagged (not the not-app-assistant finding).
        SetupAppElements(h, BotBoundAppElement(firstId), BotBoundAppElement(SecondElementId));
        SetupBots(h, BotEntity(CopilotBotId, CopilotBotName, isLightweightBot: true));

        var service = h.Build();
        var diag = await service.InspectAppAssistantAsync(AppName, CancellationToken.None);

        diag.Findings.Should().ContainSingle();
        var finding = diag.Findings.Single();
        finding.Kind.Should().Be(AppAssistantFindingKind.DuplicateBinding);
        finding.BotId.Should().Be(CopilotBotId);
        finding.AppElementIds.Should().BeEquivalentTo(new[] { firstId, SecondElementId });
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task InspectAppAssistant_OrphanAppElement_Flagged()
    {
        var h = new Harness();
        SetupInspectCommon(h);

        var orphanId = new Guid("18181818-aaaa-bbbb-cccc-181818181818");
        // One orphan copilot-shaped row plus a null-objectid row WITHOUT the marker (ignored).
        SetupAppElements(h,
            OrphanCopilotAppElement(orphanId),
            new Entity("appelement") { ["appelementid"] = Guid.NewGuid(), ["uniquename"] = "some_other_element" });

        var service = h.Build();
        var diag = await service.InspectAppAssistantAsync(AppName, CancellationToken.None);

        diag.Findings.Should().ContainSingle();
        var finding = diag.Findings.Single();
        finding.Kind.Should().Be(AppAssistantFindingKind.OrphanAppElement);
        finding.BotId.Should().BeNull();
        finding.IsLightweightBot.Should().BeNull();
        finding.AppElementIds.Should().ContainSingle().Which.Should().Be(orphanId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task InspectAppAssistant_Healthy_NoFindings()
    {
        var h = new Harness();
        SetupInspectCommon(h);

        // A single binding to a bot that is a valid app assistant — nothing to report.
        SetupAppElements(h, BotBoundAppElement(new Guid("19191919-aaaa-bbbb-cccc-191919191919")));
        SetupBots(h, BotEntity(CopilotBotId, CopilotBotName, isLightweightBot: true));

        var service = h.Build();
        var diag = await service.InspectAppAssistantAsync(AppName, CancellationToken.None);

        diag.IsHealthy.Should().BeTrue();
        diag.Findings.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task InspectAppAssistant_UnvaluedLightweightFlag_ReportedAsUnknownAndFlagged()
    {
        var h = new Harness();
        SetupInspectCommon(h);

        // The bot row has no islightweightbot value at all (unvalued in Dataverse).
        SetupAppElements(h, BotBoundAppElement(new Guid("21212121-aaaa-bbbb-cccc-212121212121")));
        SetupBots(h, new Entity("bot") { ["botid"] = CopilotBotId, ["name"] = CopilotBotName });

        var service = h.Build();
        var diag = await service.InspectAppAssistantAsync(AppName, CancellationToken.None);

        var finding = diag.Findings.Single(f => f.Kind == AppAssistantFindingKind.NotAppAssistant);
        // Unvalued must read as "unknown" (null), not be forced to false.
        finding.IsLightweightBot.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task InspectAppAssistant_IsReadOnly_NoMutatingSdkCall()
    {
        var h = new Harness();
        SetupInspectCommon(h);

        // A scenario with findings, to exercise the full diagnostic path.
        SetupAppElements(h, BotBoundAppElement(new Guid("20202020-aaaa-bbbb-cccc-202020202020")));
        SetupBots(h, BotEntity(CopilotBotId, CopilotBotName, isLightweightBot: false));

        var service = h.Build();
        await service.InspectAppAssistantAsync(AppName, CancellationToken.None);

        // The diagnostic is read-only: no create/update/delete, and the only Execute is the
        // read-only RetrieveUnpublishedMultiple used to resolve the app — never a mutating message.
        h.Client.Verify(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Client.Verify(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Client.Verify(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Client.Verify(c => c.DeleteAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Client.Verify(c => c.ExecuteAsync(
            It.Is<OrganizationRequest>(r => r.GetType() != typeof(RetrieveUnpublishedMultipleRequest)), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── --app names one app: unique name first, an ambiguous display name is refused ──

    private static readonly Guid SecondAppId = new("aaaaaaaa-1111-1111-1111-222222222222");
    private static readonly Guid ThirdAppId = new("aaaaaaaa-1111-1111-1111-333333333333");

    private static void SetupMatchingApps(Harness h, params (Guid Id, string Name, string UniqueName)[] apps)
        => h.Client.Setup(c => c.ExecuteAsync(
                It.Is<OrganizationRequest>(r => r is RetrieveUnpublishedMultipleRequest
                    && ((QueryExpression)((RetrieveUnpublishedMultipleRequest)r).Query).EntityName == "appmodule"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest request, CancellationToken _) =>
            {
                var limit = ((QueryExpression)((RetrieveUnpublishedMultipleRequest)request).Query).TopCount ?? int.MaxValue;
                var rows = apps.Take(limit).Select(a => new Entity("appmodule")
                {
                    ["appmoduleid"] = a.Id, ["name"] = a.Name, ["uniquename"] = a.UniqueName
                });
                return new RetrieveUnpublishedMultipleResponse { Results = { ["EntityCollection"] = new EntityCollection(rows.ToList()) } };
            });

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTable_TwoAppsWithTheDisplayName_IsRefusedAndNamesThem()
    {
        var h = new Harness();
        h.Setup(SitemapWithAccount, DefaultEntities);
        SetupMatchingApps(h, (AppModuleId, "Sales", "new_Sales"), (SecondAppId, "Sales", "contoso_Sales"));

        var act = () => h.Build().RemoveTableAsync("Sales", "account", new(null, false), null, default);

        var error = (await act.Should().ThrowAsync<PpdsException>()).Which;
        error.ErrorCode.Should().Be("ModelDrivenApp.AppAmbiguous");
        error.UserMessage.Should().Contain("new_Sales").And.Contain("contoso_Sales");
        h.WrittenSitemapXml.Should().BeNull();
        h.ExecutedRequests.Should().NotContain(r => r.RequestName == "RemoveAppComponents");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTable_UniqueNameWinsOverOtherAppsDisplayName()
    {
        var h = new Harness();
        h.Setup(SitemapWithAccount, DefaultEntities);
        SetupMatchingApps(h, (AppModuleId, "contoso_Sales", "new_Sales"), (SecondAppId, "contoso_Sales", "new_Sales2"),
            (ThirdAppId, "Sales Hub", "contoso_Sales"));

        await h.Build().RemoveTableAsync("contoso_Sales", "account", new(null, false), null, default);

        var removed = Assert.Single(h.ExecutedRequests, r => r.RequestName == "RemoveAppComponents");
        Assert.Equal(ThirdAppId, removed["AppId"]);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAppAsync_AppThatWasNeverPublished_IsFound()
    {
        var h = new Harness();
        h.Setup(SitemapWithAccount, DefaultEntities);
        var publisherId = Guid.NewGuid();
        // As Dataverse does for an app that was never published: the published read returns nothing.
        h.Client.Setup(c => c.RetrieveMultipleAsync(It.Is<QueryExpression>(q => q.EntityName == "appmodule"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection());
        h.Client.Setup(c => c.RetrieveMultipleAsync(It.Is<QueryExpression>(q => q.EntityName == "publisher"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity> { new("publisher") { ["friendlyname"] = "Contoso" } }));
        h.Client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r is RetrieveUnpublishedMultipleRequest), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RetrieveUnpublishedMultipleResponse
            {
                Results =
                {
                    ["EntityCollection"] = new EntityCollection(new List<Entity>
                    {
                        new("appmodule")
                        {
                            ["appmoduleid"] = AppModuleId,
                            ["uniquename"] = AppUniqueName,
                            ["name"] = AppName,
                            ["description"] = "Draft",
                            ["publisherid"] = new EntityReference("publisher", publisherId)
                        }
                    })
                }
            });

        var app = await h.Build().GetAppAsync(AppName, default);

        Assert.Equal(AppModuleId, app.AppModuleId);
        Assert.Equal("Draft", app.Description);
        Assert.Equal("Contoso", app.PublisherName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Unit")]
    public async Task ComponentCounts_IncludeEveryPage(bool list)
    {
        var h = new Harness();
        h.Setup(SitemapWithAccount, DefaultEntities);
        var rows = Enumerable.Range(0, 7000).Select(_ => new Entity("appmodulecomponent")
        {
            ["componenttype"] = new OptionSetValue(1),
            ["am.appmoduleid"] = new AliasedValue("appmodule", "appmoduleid", AppModuleId)
        }).ToList();
        h.Client.Setup(c => c.RetrieveMultipleAsync(It.Is<QueryExpression>(q => q.EntityName == "appmodulecomponent"), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase query, CancellationToken _) =>
            {
                // As Dataverse does: at most 5,000 rows, with MoreRecords when there are others.
                var skip = Math.Max(((QueryExpression)query).PageInfo?.PageNumber ?? 1, 1) * 5000 - 5000;
                return new EntityCollection(rows.Skip(skip).Take(5000).ToList()) { MoreRecords = rows.Count > skip + 5000, PagingCookie = "cookie" };
            });

        var count = list
            ? Assert.Single(await h.Build().ListAppsAsync(default)).ComponentCount
            : (await h.Build().GetAppAsync(AppName, default)).EntityCount;

        Assert.Equal(7000, count);
    }

    [Theory]
    [InlineData("add-table")]
    [InlineData("remove-table")]
    [InlineData("set-sitemap-xml")]
    [Trait("Category", "Unit")]
    public async Task SitemapChange_AppWithACustomPage_KeepsThePage(string command)
    {
        const string xml = "<SiteMap><Area Id='main'><Group Id='g1'><SubArea Id='s1' Entity='account' Title='Accounts'/>"
            + "<SubArea Id='s2' Page='new_overview_1a2b3'><IsVisible settings='new_ShowOverview' defaultValue='true'/>"
            + "<Titles><Title LCID='1033' Title='Overview'/></Titles></SubArea></Group></Area></SiteMap>";
        var h = new Harness();
        h.Setup(xml, DefaultEntities);
        var service = h.Build();

        await (command switch
        {
            "add-table" => service.AddTableAsync(AppName, ["contact"], new(null, null, null, null, false), null, default),
            "remove-table" => service.RemoveTableAsync(AppName, "account", new(null, false), null, default),
            _ => service.SetSitemapXmlAsync(AppName, xml, new(null, false), null, default)
        });

        var before = XDocument.Parse(xml).Descendants("SubArea").Single(s => (string?)s.Attribute("Id") == "s2");
        var after = XDocument.Parse(h.WrittenSitemapXml!).Descendants("SubArea").ToList();
        Assert.True(XNode.DeepEquals(before, after.Single(s => (string?)s.Attribute("Id") == "s2")));
        string[] tables = command switch { "add-table" => ["account", "contact"], "remove-table" => [], _ => ["account"] };
        Assert.Equal(tables, after.Select(s => (string?)s.Attribute("Entity")).OfType<string>());
    }
}
