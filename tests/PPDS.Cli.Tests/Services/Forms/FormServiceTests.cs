using Microsoft.Xrm.Sdk.Messages;
using System;
using System.Collections.Generic;
using System.ServiceModel;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Progress;
using PPDS.Cli.Services.Forms;
using PPDS.Cli.Services.Environment;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Services.Forms;

public class FormServiceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RenameThenFindAndGetUseTheBaseLanguage(bool hasFrench)
    {
        var doc = XDocument.Parse(SimpleTabFormXml);
        foreach (var labels in doc.Descendants("labels"))
        {
            labels.Element("label")!.SetAttributeValue("description", "English");
            if (hasFrench)
                labels.Add(new XElement("label", new XAttribute("description", "Ancien"), new XAttribute("languagecode", 1036)));
        }
        var (pool, client) = CreateMocks();
        var state = BuildFormEntity(doc.ToString());
        SetupFormFetch(client, state);
        client.Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()))
            .Callback<OrganizationRequest, CancellationToken>((request, _) => state["formxml"] = ((UpdateRequest)request).Target["formxml"])
            .ReturnsAsync(new UpdateResponse());
        var service = CreateService(pool.Object);
        var originalLabel = hasFrench ? "Ancien" : "English";
        Assert.Equal(TestTabId, (await service.FindTabAsync(new("account", "Test Form", originalLabel)))?.TabId);
        await service.UpdateTabAsync(new("account", "Test Form", originalLabel, NewLabel: "Nouveau"));
        await service.UpdateSectionAsync(new("account", "Test Form", originalLabel, NewLabel: "Nouvelle"));

        Assert.Null(await service.FindTabAsync(new("account", "Test Form", "English")));
        Assert.Null(await service.FindSectionAsync(new("account", "Test Form", "English")));
        Assert.Equal("Nouveau", (await service.FindTabAsync(new("account", "Test Form", "Nouveau")))?.TabLabel);
        var section = await service.FindSectionAsync(new("account", "Test Form", "Nouvelle"));
        Assert.Equal("Nouvelle", section?.SectionLabel);
        Assert.Equal("Nouveau", section?.TabLabel);
        var detail = await service.GetAsync("account", "Test Form", unpublished: true);
        var tab = Assert.Single(detail!.Tabs);
        Assert.Equal("Nouveau", tab.Label);
        Assert.Equal("Nouvelle", Assert.Single(tab.Sections).Label);
    }

    [Fact]
    public async Task SetXml_VersionReadFault_IsNotCalledInvalidFormXml()
    {
        var (pool, client) = CreateMocks();
        SetupFormFetch(client, BuildFormEntity(TimelineFormFixture.Xml));
        var fault = new FaultException<OrganizationServiceFault>(new OrganizationServiceFault());
        client.Setup(c => c.RetrieveMultipleAsync(It.Is<QueryExpression>(q => q.EntityName == "systemform"
                && q.ColumnSet.Columns.Single() == "versionnumber" && Equals(q.Criteria.Conditions.Single().Values.Single(), TestFormId)),
            It.IsAny<CancellationToken>())).ThrowsAsync(fault);

        var error = await Assert.ThrowsAsync<PpdsException>(() => CreateService(pool.Object).SetFormXmlAsync(
            new("account", "Test Form", TimelineFormFixture.Xml)));

        Assert.Equal(ErrorCodes.External.DataverseRefused, error.ErrorCode);
        Assert.Same(fault, error.InnerException);
        client.Verify(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task FailedBaseLanguageReadStopsRenameBeforeWrite()
    {
        var (pool, client) = CreateMocks();
        SetupFormFetch(client, BuildFormEntity(TimelineFormFixture.Xml));
        var language = new Mock<IOrganizationBaseLanguageProvider>();
        language.Setup(p => p.GetBaseLanguageAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PpdsException("Metadata.ReadFailed", "Base language unavailable."));
        var service = CreateService(pool.Object, baseLanguage: language.Object);

        var error = await Assert.ThrowsAsync<PpdsException>(() => service.UpdateTabAsync(
            new("account", "Test Form", "My Tab", NewLabel: "Renamed", Publish: true, SolutionUniqueName: "solution")));
        Assert.Equal("Metadata.ReadFailed", error.ErrorCode);
        client.Verify(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r is UpdateRequest || r is AddSolutionComponentRequest || r is PublishXmlRequest),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, "444")]
    [InlineData(false, "418")]
    public async Task NamedFormEditsTheDraftReadAfterTheVersionCheck(bool publishedExists, string expectedVersion)
    {
        var (pool, client) = CreateMocks();
        var reads = new List<string>();
        client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveUnpublishedMultipleRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest request, CancellationToken _) =>
            {
                var query = (QueryExpression)((RetrieveUnpublishedMultipleRequest)request).Query;
                bool byId = query.Criteria.Conditions.Any(c => c.AttributeName == "formid" && Equals(c.Values.Single(), TestFormId));
                bool versionOnly = query.ColumnSet.Columns.SequenceEqual(["versionnumber"]);
                if (versionOnly) Assert.True(byId);
                reads.Add(versionOnly ? "draft version" : byId ? "draft by ID" : "resolve name");
                var draft = BuildFormEntity(byId ? TimelineFormFixture.Xml : "<form />");
                return new RetrieveUnpublishedMultipleResponse { Results = { ["EntityCollection"] = new EntityCollection([draft]) } };
            });
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryExpression>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                reads.Add("normal version");
                return publishedExists ? new EntityCollection([new Entity("systemform", TestFormId) { RowVersion = "444" }]) : new EntityCollection();
            });

        await CreateService(pool.Object).UpdateTabAsync(new("account", "Test Form", "My Tab", Visible: false));

        Assert.Equal(new[] { "resolve name", "normal version", "draft by ID", "normal version", "draft version" }, reads);
        client.Verify(c => c.ExecuteAsync(It.Is<UpdateRequest>(r => r.Target.Id == TestFormId && r.Target.RowVersion == expectedVersion
            && r.ConcurrencyBehavior == ConcurrencyBehavior.IfRowVersionMatches), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PublishBetweenVersionReadsStopsSetXml()
    {
        var (pool, client) = CreateMocks();
        SetupFormFetch(client, BuildFormEntity(TimelineFormFixture.Xml));
        client.SetupSequence(c => c.RetrieveMultipleAsync(It.IsAny<QueryExpression>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection([new Entity("systemform", TestFormId) { RowVersion = "444" }]))
            .ReturnsAsync(new EntityCollection([new Entity("systemform", TestFormId) { RowVersion = "446" }]));
        var error = await Assert.ThrowsAsync<PpdsException>(() => CreateService(pool.Object).SetFormXmlAsync(
            new("account", "Test Form", TimelineFormFixture.Xml, "solution", true)));
        Assert.Equal(FormErrorCodes.StaleDraft, error.ErrorCode);
        Assert.Contains("Nothing was written", error.Message);
        client.Verify(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r is UpdateRequest || r is PublishXmlRequest || r is AddSolutionComponentRequest),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConditionalSaveRefusesStaleOrMissingVersion(bool setXml, bool missing)
    {
        var (pool, client) = CreateMocks();
        SetupFormFetch(client, BuildFormEntity(TimelineFormFixture.Xml));
        client.Setup(c => c.RetrieveMultipleAsync(It.Is<QueryExpression>(q => q.EntityName == "systemform"
                && q.ColumnSet.Columns.Single() == "versionnumber"
                && Equals(q.Criteria.Conditions.Single().Values.Single(), TestFormId)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection([new Entity("systemform", TestFormId) { RowVersion = missing ? null : "444" }]));
        client.Setup(c => c.ExecuteAsync(It.Is<UpdateRequest>(r => r.ConcurrencyBehavior == ConcurrencyBehavior.IfRowVersionMatches
                && r.Target.RowVersion == "444" && r.Target.Id == TestFormId), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FaultException<OrganizationServiceFault>(new OrganizationServiceFault { ErrorCode = -2147088254 }));
        var service = CreateService(pool.Object);
        var error = await Assert.ThrowsAsync<PpdsException>(() => setXml
            ? service.SetFormXmlAsync(new("account", "Test Form", TimelineFormFixture.Xml, "solution", true))
            : service.UpdateTabAsync(new("account", "Test Form", "My Tab", Visible: false, Publish: true, SolutionUniqueName: "solution")));
        Assert.Equal(FormErrorCodes.StaleDraft, error.ErrorCode);
        Assert.Contains("Nothing was written", error.Message);
        client.Verify(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()), Times.Exactly(missing ? 0 : 1));
        client.Verify(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r is PublishXmlRequest || r is AddSolutionComponentRequest), It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SetFormXml_TimelineConfiguration_PreservesXml()
    {
        var (poolMock, clientMock) = CreateMocks();
        SetupFormFetch(clientMock, BuildFormEntity(TimelineFormFixture.Xml));
        clientMock.Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResponse());
        var service = CreateService(poolMock.Object);

        await service.SetFormXmlAsync(new SetFormXmlRequest("account", "Test Form", TimelineFormFixture.Xml));

        clientMock.Verify(c => c.ExecuteAsync(It.Is<UpdateRequest>(r =>
            r.Target.LogicalName == "systemform" && r.Target.Id == TestFormId &&
            (string)r.Target["formxml"] == TimelineFormFixture.Xml), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateTab_TimelineConfiguration_PreservesControl()
    {
        var (poolMock, clientMock) = CreateMocks();
        SetupFormFetch(clientMock, BuildFormEntity(TimelineFormFixture.Xml));
        Entity? written = null;
        clientMock.Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()))
            .Callback<OrganizationRequest, CancellationToken>((request, _) => written = ((UpdateRequest)request).Target)
            .ReturnsAsync(new UpdateResponse());
        var service = CreateService(poolMock.Object);

        await service.UpdateTabAsync(new UpdateTabRequest("account", "Test Form", "My Tab", Visible: false));

        written.Should().NotBeNull();
        written!.Id.Should().Be(TestFormId);
        var actual = XDocument.Parse((string)written["formxml"]);
        var expected = XDocument.Parse(TimelineFormFixture.Xml);
        expected.Descendants("tab").Single().SetAttributeValue("visible", "0");
        XNode.DeepEquals(actual, expected).Should().BeTrue("only the requested tab visibility should change");
        clientMock.Verify(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SetFormXml_MalformedXml_DoesNotWrite()
    {
        var (poolMock, clientMock) = CreateMocks();
        SetupFormFetch(clientMock, BuildFormEntity(TimelineFormFixture.Xml));
        var service = CreateService(poolMock.Object);
        var malformed = TimelineFormFixture.Xml.Replace("</parameters>", "</mismatched>");

        var act = () => service.SetFormXmlAsync(new SetFormXmlRequest("account", "Test Form", malformed));

        (await act.Should().ThrowAsync<PpdsException>()).Which.ErrorCode.Should().Be(FormErrorCodes.InvalidFormXml);
        clientMock.Verify(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        clientMock.Verify(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SetFormXml_EntityExpansionLimit_DoesNotWrite()
    {
        var (poolMock, clientMock) = CreateMocks();
        SetupFormFetch(clientMock, BuildFormEntity(TimelineFormFixture.Xml));
        var service = CreateService(poolMock.Object);
        // Exceeds XDocument.Parse's default entity expansion limit without any I/O.
        var dtd = new System.Text.StringBuilder("<!DOCTYPE form [<!ENTITY e0 '0123456789'>");
        for (var i = 1; i <= 7; i++)
            dtd.Append($"<!ENTITY e{i} '{string.Concat(Enumerable.Repeat($"&e{i - 1};", 10))}'>");
        dtd.Append("]>");
        var doc = XDocument.Parse(TimelineFormFixture.Xml);
        doc.Descendants("UClientActivitiesConfigurationJSON").Single().Value = "ENTITY_PLACEHOLDER";
        var xml = dtd + doc.ToString().Replace("ENTITY_PLACEHOLDER", "&e7;");

        var act = () => service.SetFormXmlAsync(new SetFormXmlRequest("account", "Test Form", xml));

        var exception = (await act.Should().ThrowAsync<PpdsException>()).Which;
        exception.ErrorCode.Should().Be(FormErrorCodes.InvalidFormXml);
        exception.InnerException.Should().BeOfType<System.Xml.XmlException>()
            .Which.Message.Should().Contain("MaxCharactersFromEntities");
        clientMock.Verify(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        clientMock.Verify(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Guids used across tests ───────────────────────────────────────────

    private static readonly Guid TestFormId = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TestTabId = new("22222222-2222-2222-2222-222222222222");
    private static readonly Guid TestTabLabelId = new("33333333-3333-3333-3333-333333333333");
    private static readonly Guid TestSectionId = new("44444444-4444-4444-4444-444444444444");
    private static readonly Guid TestSectionLabelId = new("55555555-5555-5555-5555-555555555555");

    // A minimal, schema-valid form XML with one tab ("My Tab") and one section
    // ("General"). All GUIDs use brace format as required by the validator and
    // the structure conforms to the bundled FormXml.xsd.
    private static readonly string SimpleTabFormXml = $@"<form>
  <tabs>
    <tab name=""{{{TestTabId}}}"" id=""{{{TestTabId}}}"" IsUserDefined=""0"" locklevel=""0"" showlabel=""1"" expanded=""1"" visible=""1"" availableforphone=""1"" labelid=""{{{TestTabLabelId}}}"">
      <labels><label description=""My Tab"" languagecode=""1033"" /></labels>
      <columns>
        <column width=""100%"">
          <sections>
            <section name=""{{{TestSectionId}}}"" id=""{{{TestSectionId}}}"" IsUserDefined=""0"" locklevel=""0"" showlabel=""1"" visible=""1"" availableforphone=""1"" columns=""1"" labelid=""{{{TestSectionLabelId}}}"">
              <labels><label description=""General"" languagecode=""1033"" /></labels>
              <rows />
            </section>
          </sections>
        </column>
      </columns>
    </tab>
  </tabs>
</form>";

    // A minimal empty form XML for AddTab (no tabs yet).
    private static readonly string EmptyFormXml = "<form />";

    // ── Mock factory ──────────────────────────────────────────────────────

    private static (Mock<IDataverseConnectionPool> poolMock, Mock<IPooledClient> clientMock) CreateMocks()
    {
        var clientMock = new Mock<IPooledClient>();
        clientMock.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        clientMock.Setup(c => c.RetrieveMultipleAsync(It.Is<QueryExpression>(q => q.ColumnSet.Columns.Contains("versionnumber")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection());
        clientMock.Setup(c => c.Dispose());

        var poolMock = new Mock<IDataverseConnectionPool>();
        poolMock
            .Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(clientMock.Object);

        return (poolMock, clientMock);
    }

    // systemform is a publishable entity; FetchFormRecordAsync now uses RetrieveUnpublishedMultiple
    // so that pending draft changes are visible and not silently overwritten.
    private static void SetupFormFetch(Mock<IPooledClient> clientMock, Entity formEntity)
    {
        clientMock
            .Setup(c => c.ExecuteAsync(
                It.IsAny<RetrieveUnpublishedMultipleRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest _, CancellationToken __) =>
            {
                var response = new RetrieveUnpublishedMultipleResponse();
                response.Results["EntityCollection"] = new EntityCollection(new List<Entity> { formEntity });
                return response;
            });
    }

    private static Entity BuildFormEntity(string formXml, int formType = 2, bool isCustomizable = true)
        => new Entity("systemform")
        {
            RowVersion = "418",
            ["formid"] = TestFormId,
            ["name"] = "Test Form",
            ["type"] = new OptionSetValue(formType),
            ["ismanaged"] = false,
            ["iscustomizable"] = new BooleanManagedProperty(isCustomizable),
            ["formxml"] = formXml,
            ["description"] = null
        };

    private static FormService CreateService(IDataverseConnectionPool pool, IMetadataQueryService? metadata = null,
        IOrganizationBaseLanguageProvider? baseLanguage = null)
    {
        var metaMock = new Mock<IMetadataQueryService>();
        var confirmation = new Mock<IEnvironmentConfirmationService>();
        confirmation.Setup(c => c.EnsureConfirmedAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        return new FormService(
            pool,
            metadata ?? metaMock.Object,
            new NullLogger<FormService>(),
            confirmation.Object, baseLanguage: baseLanguage ?? new FixedOrganizationBaseLanguage(1036));
    }

    // ── GetAsync read-default: published unless --unpublished (parity with views/web-resource) ──

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAsync_DefaultsToPublishedRead()
    {
        var (poolMock, clientMock) = CreateMocks();
        clientMock
            .Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(q => q.EntityName == "systemform"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection(new List<Entity> { BuildFormEntity(SimpleTabFormXml) }));
        var service = CreateService(poolMock.Object);

        var detail = await service.GetAsync("contact", "Test Form");

        detail.Should().NotBeNull();
        clientMock.Verify(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()), Times.Once);
        clientMock.Verify(c => c.ExecuteAsync(It.IsAny<RetrieveUnpublishedMultipleRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAsync_Unpublished_ReadsDraft()
    {
        var (poolMock, clientMock) = CreateMocks();
        SetupFormFetch(clientMock, BuildFormEntity(SimpleTabFormXml));
        var service = CreateService(poolMock.Object);

        var detail = await service.GetAsync("contact", "Test Form", unpublished: true);

        detail.Should().NotBeNull();
        clientMock.Verify(c => c.ExecuteAsync(It.IsAny<RetrieveUnpublishedMultipleRequest>(), It.IsAny<CancellationToken>()), Times.Once);
        clientMock.Verify(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Constructor tests ─────────────────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public void Constructor_ThrowsOnNullPool()
    {
        // Arrange
        var meta = new Mock<IMetadataQueryService>().Object;
        var logger = new NullLogger<FormService>();

        // Act
        var act = () => new FormService(null!, meta, logger);

        // Assert
        act.Should().Throw<ArgumentNullException>()
            .And.ParamName.Should().Be("pool");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Constructor_ThrowsOnNullMetadataService()
    {
        // Arrange
        var pool = new Mock<IDataverseConnectionPool>().Object;
        var logger = new NullLogger<FormService>();

        // Act
        var act = () => new FormService(pool, null!, logger);

        // Assert
        act.Should().Throw<ArgumentNullException>()
            .And.ParamName.Should().Be("metadataService");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Constructor_ThrowsOnNullLogger()
    {
        // Arrange
        var pool = new Mock<IDataverseConnectionPool>().Object;
        var meta = new Mock<IMetadataQueryService>().Object;

        // Act
        var act = () => new FormService(pool, meta, null!);

        // Assert
        act.Should().Throw<ArgumentNullException>()
            .And.ParamName.Should().Be("logger");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Constructor_CreatesInstance()
    {
        // Arrange
        var pool = new Mock<IDataverseConnectionPool>().Object;
        var meta = new Mock<IMetadataQueryService>().Object;
        var logger = new NullLogger<FormService>();

        // Act
        var service = new FormService(pool, meta, logger);

        // Assert
        service.Should().NotBeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ListAsync_ReadsEveryPageInTheOrderOfTheFormId()
    {
        var (poolMock, clientMock) = CreateMocks();
        var queries = new List<(int Page, string? Cookie, string[] Orders)>();
        var forms = new[] { new Entity("systemform", Guid.NewGuid()) { ["name"] = "One" }, new Entity("systemform", Guid.NewGuid()) { ["name"] = "Two" } };
        clientMock.Setup(c => c.RetrieveMultipleAsync(It.Is<QueryExpression>(q => q.EntityName == "systemform" && q.PageInfo != null), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase q, CancellationToken _) =>
            {
                var query = (QueryExpression)q;
                queries.Add((query.PageInfo.PageNumber, query.PageInfo.PagingCookie, query.Orders.Select(o => o.AttributeName).ToArray()));
                var page = query.PageInfo.PageNumber;
                return new EntityCollection([forms[page - 1]]) { MoreRecords = page < forms.Length, PagingCookie = $"cookie{page}" };
            });

        var result = await CreateService(poolMock.Object).ListAsync("account");

        result.Items.Select(f => f.Name).Should().Equal("One", "Two");
        queries.Select(q => (q.Page, q.Cookie)).Should().Equal((1, null), (2, "cookie1"));
        queries.Should().OnlyContain(q => q.Orders.SequenceEqual(new[] { "formid" }),
            "pages of a query without an order can overlap and miss a form");
    }

    // ── AC-31: Exception wrapping ─────────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ListAsync_WhenDataverseFails_ThrowsPpdsException()
    {
        // Arrange — pool.GetClientAsync throws a raw SDK exception
        var poolMock = new Mock<IDataverseConnectionPool>();
        poolMock
            .Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Dataverse is unavailable"));

        var service = CreateService(poolMock.Object);

        // Act
        var act = async () => await service.ListAsync("account");

        // Assert — raw exception is wrapped in PpdsException (AC-31)
        await act.Should().ThrowAsync<PpdsException>();
    }

    // ── AC-32: CancellationToken ──────────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ListAsync_CancelledToken_ThrowsOperationCanceled()
    {
        // Arrange — pre-cancelled token
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var (poolMock, clientMock) = CreateMocks();
        clientMock
            .Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var service = CreateService(poolMock.Object);

        // Act
        Func<Task> act = () => service.ListAsync("account", cts.Token);

        // Assert — either OperationCanceledException propagates directly or is wrapped in PpdsException
        (await act.Should().ThrowAsync<Exception>())
            .Which.Should().Match<Exception>(e => e is OperationCanceledException || e is PpdsException);
    }

    // ── AC-33: Progress reporter ──────────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SetFormXmlAsync_ReportsPhases()
    {
        // Arrange
        var (poolMock, clientMock) = CreateMocks();

        SetupFormFetch(clientMock, BuildFormEntity(SimpleTabFormXml));

        clientMock
            .Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResponse());

        var reporterMock = new Mock<IProgressReporter>();
        var service = CreateService(poolMock.Object);

        var request = new SetFormXmlRequest(
            EntityLogicalName: "account",
            FormName: "Test Form",
            FormXml: SimpleTabFormXml);

        // Act
        await service.SetFormXmlAsync(request, reporter: reporterMock.Object);

        // Assert — at least 2 phases reported (Retrieving + Validating + Writing = 3)
        reporterMock.Verify(
            r => r.ReportPhase(It.IsAny<string>(), It.IsAny<string?>()),
            Times.AtLeast(2));
    }

    // ── AC-08: AddTab defaults ────────────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddTab_DefaultProperties_GeneratesCorrectXml()
    {
        // Arrange
        var (poolMock, clientMock) = CreateMocks();

        SetupFormFetch(clientMock, BuildFormEntity(EmptyFormXml));

        Entity? updatedEntity = null;
        clientMock
            .Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()))
            .Callback<OrganizationRequest, CancellationToken>((request, _) => updatedEntity = ((UpdateRequest)request).Target)
            .ReturnsAsync(new UpdateResponse());

        var service = CreateService(poolMock.Object);

        var request = new AddTabRequest(
            EntityLogicalName: "account",
            FormName: "Test Form",
            Label: "New Tab");

        // Act
        await service.AddTabAsync(request);

        // Assert — default values are written to the XML (AC-08)
        updatedEntity.Should().NotBeNull();
        var xml = (string)updatedEntity!["formxml"];
        xml.Should().Contain("expanded=\"1\"");
        xml.Should().Contain("showlabel=\"1\"");
        xml.Should().Contain("visible=\"1\"");
    }

    // ── AC-09: UpdateTab partial update ───────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateTab_PartialUpdate_ChangesOnlyProvidedProperties()
    {
        // Arrange — form has a tab with expanded=1; only Visible=false is provided
        var (poolMock, clientMock) = CreateMocks();

        SetupFormFetch(clientMock, BuildFormEntity(SimpleTabFormXml));

        Entity? updatedEntity = null;
        clientMock
            .Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()))
            .Callback<OrganizationRequest, CancellationToken>((request, _) => updatedEntity = ((UpdateRequest)request).Target)
            .ReturnsAsync(new UpdateResponse());

        var service = CreateService(poolMock.Object);

        var request = new UpdateTabRequest(
            EntityLogicalName: "account",
            FormName: "Test Form",
            TabLabel: "My Tab",
            Visible: false);

        // Act
        await service.UpdateTabAsync(request);

        // Assert — visible is set to 0, expanded is still 1 (AC-09: partial update)
        updatedEntity.Should().NotBeNull();
        var xml = (string)updatedEntity!["formxml"];
        xml.Should().Contain("visible=\"0\"");
        xml.Should().Contain("expanded=\"1\"");
    }

    // ── AC-11: FindTab ────────────────────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FindTab_ExistingLabel_ReturnsIdAndPosition()
    {
        // Arrange
        var (poolMock, clientMock) = CreateMocks();

        SetupFormFetch(clientMock, BuildFormEntity(SimpleTabFormXml));

        var service = CreateService(poolMock.Object);

        var request = new FindTabRequest(
            EntityLogicalName: "account",
            FormName: "Test Form",
            TabLabel: "My Tab");

        // Act
        var result = await service.FindTabAsync(request);

        // Assert — tab found at position 0 (AC-11)
        result.Should().NotBeNull();
        result!.Position.Should().Be(0);
        result.TabLabel.Should().Be("My Tab");
    }

    // ── AC-12: AddSection ─────────────────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddSection_AllProperties_GeneratesCorrectXml()
    {
        // Arrange
        var (poolMock, clientMock) = CreateMocks();

        SetupFormFetch(clientMock, BuildFormEntity(SimpleTabFormXml));

        Entity? updatedEntity = null;
        clientMock
            .Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()))
            .Callback<OrganizationRequest, CancellationToken>((request, _) => updatedEntity = ((UpdateRequest)request).Target)
            .ReturnsAsync(new UpdateResponse());

        var service = CreateService(poolMock.Object);

        var request = new AddSectionRequest(
            EntityLogicalName: "account",
            FormName: "Test Form",
            TabLabel: "My Tab",
            Label: "New Section",
            Columns: 2);

        // Act
        var result = await service.AddSectionAsync(request);

        // Assert — new section element created with correct label (AC-12)
        result.Should().NotBeNull();
        result.SectionLabel.Should().Be("New Section");
        updatedEntity.Should().NotBeNull();
        var xml = (string)updatedEntity!["formxml"];
        xml.Should().Contain("New Section");
        xml.Should().Contain("columns=\"11\"");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("</section></sections></column></columns></tab><tab name='details' id='{66666666-6666-6666-6666-666666666666}' IsUserDefined='0'><labels><label description='Details' languagecode='1033'/></labels><columns><column width='100%'><sections>")]
    [InlineData("</section></sections></column><column width='50%'><sections>")]
    public async Task AddSection_BeforeOtherSections_ReturnsTheIdOfTheNewSection(string between)
    {
        var (poolMock, clientMock) = CreateMocks();
        SetupFormFetch(clientMock, BuildFormEntity("<form><tabs><tab name='general' id='{22222222-2222-2222-2222-222222222222}' IsUserDefined='0'><labels><label description='My Tab' languagecode='1033'/></labels>"
            + "<columns><column width='50%'><sections><section name='first' id='{44444444-4444-4444-4444-444444444444}' IsUserDefined='0'><rows/>" + between
            + "<section name='last' id='{77777777-7777-7777-7777-777777777777}' IsUserDefined='0'><rows/></section></sections></column></columns></tab></tabs></form>"));
        Entity? updated = null;
        clientMock.Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()))
            .Callback<OrganizationRequest, CancellationToken>((request, _) => updated = ((UpdateRequest)request).Target)
            .ReturnsAsync(new UpdateResponse());

        var result = await CreateService(poolMock.Object).AddSectionAsync(new("account", "Test Form", "My Tab", "Extra"));

        var added = Assert.Single(XDocument.Parse((string)updated!["formxml"]).Descendants("section"), s => (string?)s.Attribute("name") == "section_extra");
        Assert.Equal(Guid.Parse((string)added.Attribute("id")!), result.SectionId);
    }

    // ── AC-13: UpdateSection partial ──────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateSection_PartialUpdate_ChangesOnlyProvidedProperties()
    {
        // Arrange — form has a section with visible=1; only Visible=false is provided
        var (poolMock, clientMock) = CreateMocks();

        SetupFormFetch(clientMock, BuildFormEntity(SimpleTabFormXml));

        Entity? updatedEntity = null;
        clientMock
            .Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()))
            .Callback<OrganizationRequest, CancellationToken>((request, _) => updatedEntity = ((UpdateRequest)request).Target)
            .ReturnsAsync(new UpdateResponse());

        var service = CreateService(poolMock.Object);

        var request = new UpdateSectionRequest(
            EntityLogicalName: "account",
            FormName: "Test Form",
            SectionLabel: "General",
            Visible: false);

        // Act
        await service.UpdateSectionAsync(request);

        // Assert — visible toggled to 0, showlabel unchanged at 1 (AC-13: partial update)
        updatedEntity.Should().NotBeNull();
        var xml = (string)updatedEntity!["formxml"];
        xml.Should().Contain("visible=\"0\"");
        xml.Should().Contain("showlabel=\"1\"");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(1, "1")]
    [InlineData(2, "11")]
    [InlineData(4, "1111")]
    public async Task UpdateSection_Columns_WritesOneDigitPerColumn(int columns, string expected)
    {
        var (poolMock, clientMock) = CreateMocks();
        SetupFormFetch(clientMock, BuildFormEntity(SimpleTabFormXml));
        Entity? updated = null;
        clientMock.Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()))
            .Callback<OrganizationRequest, CancellationToken>((request, _) => updated = ((UpdateRequest)request).Target)
            .ReturnsAsync(new UpdateResponse());

        await CreateService(poolMock.Object).UpdateSectionAsync(new("account", "Test Form", "General", Columns: columns));

        var section = Assert.Single(XDocument.Parse((string)updated!["formxml"]).Descendants("section"));
        Assert.Equal(expected, (string?)section.Attribute("columns"));
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(0)]
    [InlineData(5)]
    public async Task SectionColumns_OutsideOneToFour_AreRefusedBeforeWriting(int columns)
    {
        var (poolMock, clientMock) = CreateMocks();
        SetupFormFetch(clientMock, BuildFormEntity(SimpleTabFormXml));
        var service = CreateService(poolMock.Object);

        foreach (var action in new Func<Task>[]
        {
            () => service.AddSectionAsync(new("account", "Test Form", "My Tab", "Extra", Columns: columns)),
            () => service.UpdateSectionAsync(new("account", "Test Form", "General", Columns: columns))
        })
        {
            var error = await Assert.ThrowsAsync<PpdsException>(action);
            Assert.Equal(ErrorCodes.Validation.InvalidValue, error.ErrorCode);
        }
        clientMock.Verify(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── AC-15: FindSection ────────────────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FindSection_ExistingLabel_ReturnsIdAndParentTab()
    {
        // Arrange
        var (poolMock, clientMock) = CreateMocks();

        SetupFormFetch(clientMock, BuildFormEntity(SimpleTabFormXml));

        var service = CreateService(poolMock.Object);

        var request = new FindSectionRequest(
            EntityLogicalName: "account",
            FormName: "Test Form",
            SectionLabel: "General");

        // Act
        var result = await service.FindSectionAsync(request);

        // Assert — section found with correct parent tab label (AC-15)
        result.Should().NotBeNull();
        result!.SectionLabel.Should().Be("General");
        result.TabLabel.Should().Be("My Tab");
    }

    // ── AC-23: AddSubgrid — view not found ────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddSubgrid_InvalidViewId_ThrowsViewNotFound()
    {
        // Arrange
        var (poolMock, clientMock) = CreateMocks();

        // FetchFormRecordAsync returns a valid form
        SetupFormFetch(clientMock, BuildFormEntity(SimpleTabFormXml));

        // savedquery lookup returns empty (view not found)
        clientMock
            .Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryExpression>(q => q.EntityName == "savedquery"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection());

        var service = CreateService(poolMock.Object);

        var request = new AddSubgridRequest(
            EntityLogicalName: "account",
            FormName: "Test Form",
            SectionLabel: "General",
            Label: "Contacts",
            TargetEntity: "contact",
            DefaultViewId: Guid.NewGuid(),
            MaxRows: 5);

        // Act
        var act = async () => await service.AddSubgridAsync(request);

        // Assert — PpdsException with ViewNotFound error code (AC-23)
        var ex = await act.Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(FormErrorCodes.ViewNotFound);
    }

    // ── AC-24: AddSubgrid — MaxRows validation ────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddSubgrid_MaxRowsTooLow_ThrowsInvalidMaxRows()
    {
        // Arrange — MaxRows=1 is below minimum of 2
        var (poolMock, _) = CreateMocks();
        var service = CreateService(poolMock.Object);

        var request = new AddSubgridRequest(
            EntityLogicalName: "account",
            FormName: "Test Form",
            SectionLabel: "General",
            Label: "Contacts",
            TargetEntity: "contact",
            DefaultViewId: Guid.NewGuid(),
            MaxRows: 1);

        // Act
        var act = async () => await service.AddSubgridAsync(request);

        // Assert — PpdsException with InvalidMaxRows error code (AC-24)
        var ex = await act.Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(FormErrorCodes.InvalidMaxRows);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddSubgrid_MaxRowsTooHigh_ThrowsInvalidMaxRows()
    {
        // Arrange — MaxRows=251 exceeds maximum of 250
        var (poolMock, _) = CreateMocks();
        var service = CreateService(poolMock.Object);

        var request = new AddSubgridRequest(
            EntityLogicalName: "account",
            FormName: "Test Form",
            SectionLabel: "General",
            Label: "Contacts",
            TargetEntity: "contact",
            DefaultViewId: Guid.NewGuid(),
            MaxRows: 251);

        // Act
        var act = async () => await service.AddSubgridAsync(request);

        // Assert — PpdsException with InvalidMaxRows error code (AC-24)
        var ex = await act.Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(FormErrorCodes.InvalidMaxRows);
    }

    // ── AC-55: FormNotCustomizable guard ─────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddSubgrid_NonCustomizableForm_ThrowsFormNotCustomizable()
    {
        // Arrange — iscustomizable=false; Dataverse silently ignores UpdateAsync on such forms
        var (poolMock, clientMock) = CreateMocks();

        SetupFormFetch(clientMock, BuildFormEntity(SimpleTabFormXml, isCustomizable: false));

        var service = CreateService(poolMock.Object);

        var request = new AddSubgridRequest(
            EntityLogicalName: "account",
            FormName: "Test Form",
            SectionLabel: "General",
            Label: "Contacts",
            TargetEntity: "contact",
            DefaultViewId: Guid.NewGuid(),
            MaxRows: 5);

        // Act
        var act = async () => await service.AddSubgridAsync(request);

        // Assert — early failure with FormNotCustomizable rather than silent no-op (AC-55)
        var ex = await act.Should().ThrowAsync<PpdsException>();
        ex.Which.ErrorCode.Should().Be(FormErrorCodes.FormNotCustomizable);
    }

    // ── AC-26: Publish calls ExecuteAsync with PublishXmlRequest ─────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SetFormXml_WithPublish_CallsPublishXmlRequest()
    {
        // Arrange
        var (poolMock, clientMock) = CreateMocks();

        clientMock
            .Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResponse());

        clientMock
            .Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OrganizationResponse());

        // SetupFormFetch registered after the broad ExecuteAsync so it wins for RetrieveUnpublishedMultipleRequest.
        SetupFormFetch(clientMock, BuildFormEntity(SimpleTabFormXml));

        clientMock.SetupGet(c => c.ConnectedOrgUniqueName).Returns("testorg");

        var service = CreateService(poolMock.Object);

        var request = new SetFormXmlRequest(
            EntityLogicalName: "account",
            FormName: "Test Form",
            FormXml: SimpleTabFormXml,
            Publish: true);

        // Act
        await service.SetFormXmlAsync(request);

        // Assert — ExecuteAsync called with PublishXmlRequest (AC-26)
        clientMock.Verify(
            c => c.ExecuteAsync(
                It.Is<OrganizationRequest>(r => r.GetType().Name == "PublishXmlRequest"),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // ── AC-27: Solution add ───────────────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SetFormXml_WithSolution_AddsSolutionComponent()
    {
        // Arrange
        var (poolMock, clientMock) = CreateMocks();

        clientMock
            .Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResponse());

        clientMock
            .Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OrganizationResponse());

        // SetupFormFetch registered after the broad ExecuteAsync so it wins for RetrieveUnpublishedMultipleRequest.
        SetupFormFetch(clientMock, BuildFormEntity(SimpleTabFormXml));

        var service = CreateService(poolMock.Object);

        var request = new SetFormXmlRequest(
            EntityLogicalName: "account",
            FormName: "Test Form",
            FormXml: SimpleTabFormXml,
            SolutionUniqueName: "MySolution");

        // Act
        await service.SetFormXmlAsync(request);

        // Assert — AddSolutionComponentRequest was executed (AC-27)
        clientMock.Verify(
            c => c.ExecuteAsync(
                It.Is<OrganizationRequest>(r => r is AddSolutionComponentRequest),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SetFormXml_FormAlreadyInSolution_SwallowsFault()
    {
        // Arrange — AddSolutionComponentRequest throws fault with error code -2147159998 (already in solution)
        var (poolMock, clientMock) = CreateMocks();

        SetupFormFetch(clientMock, BuildFormEntity(SimpleTabFormXml));

        clientMock
            .Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResponse());

        var fault = new OrganizationServiceFault { ErrorCode = -2147159998 };
        clientMock
            .Setup(c => c.ExecuteAsync(
                It.Is<OrganizationRequest>(r => r is AddSolutionComponentRequest),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FaultException<OrganizationServiceFault>(fault, new FaultReason("Component already exists in solution")));

        var service = CreateService(poolMock.Object);

        var request = new SetFormXmlRequest(
            EntityLogicalName: "account",
            FormName: "Test Form",
            FormXml: SimpleTabFormXml,
            SolutionUniqueName: "MySolution");

        // Act — should NOT throw; the fault is swallowed as a no-op (AC-27: idempotent)
        var act = async () => await service.SetFormXmlAsync(request);

        await act.Should().NotThrowAsync();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("1", 1)]
    [InlineData("2", 2)]
    [InlineData("11", 2)]
    [InlineData("111", 3)]
    [InlineData("1111", 4)]
    public async Task GetAsync_CountsSectionColumns(string stored, int expected)
    {
        var (poolMock, clientMock) = CreateMocks();
        var doc = XDocument.Parse(SimpleTabFormXml);
        var section = doc.Root!.Element("tabs")!.Element("tab")!.Element("columns")!.Element("column")!.Element("sections")!.Element("section")!;
        section.SetAttributeValue("columns", stored);
        for (var i = 0; i <= expected; i++)
            section.Element("rows")!.Add(XElement.Parse($"<row><cell><control datafieldname='field{i}'/></cell></row>"));
        SetupFormFetch(clientMock, BuildFormEntity(doc.ToString()));

        var detail = await CreateService(poolMock.Object).GetAsync("account", "Test Form", unpublished: true);

        var parsed = Assert.Single(Assert.Single(detail!.Tabs).Sections);
        Assert.Equal(expected, parsed.Columns);
        var last = parsed.Fields[^1];
        Assert.Equal((0, 1), (last.ColumnNumber, last.RowNumber));
    }

    [Theory]
    [InlineData("get")]
    [InlineData("find-tab")]
    [InlineData("find-section")]
    [InlineData("add-subgrid")]
    [InlineData("remove-subgrid")]
    public async Task LostConnection_IsAConnectionFailure(string command)
    {
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new System.Net.Http.HttpRequestException("Connection reset by peer"));
        var service = CreateService(pool.Object);

        var error = await Assert.ThrowsAsync<PpdsException>(() => command switch
        {
            "get" => service.GetAsync("account", "Main"),
            "find-tab" => service.FindTabAsync(new("account", "Main", "General")),
            "find-section" => service.FindSectionAsync(new("account", "Main", "Details")),
            "add-subgrid" => service.AddSubgridAsync(new("account", "Main", "Details", "Contacts", "contact", Guid.NewGuid())),
            _ => service.RemoveSubgridAsync(new("account", "Main", "Contacts"))
        });

        Assert.Equal(ErrorCodes.Connection.Failed, error.ErrorCode);
        Assert.Equal(ExitCodes.ConnectionError, ExceptionMapper.ToExitCode(error));
        Assert.Contains("Connection reset by peer", error.Message);
    }
}
