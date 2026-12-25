using Microsoft.Xrm.Sdk.Query;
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
using Moq;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Services.Views;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Models;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Services.Views;

[Trait("Category", "Unit")]
public class ViewMetadataCorrectnessTests
{
    [Fact]
    public async Task SetFetchXml_VersionReadFaultReportsGetFailedBeforeUpdate()
    {
        var h = new Harness();
        var service = h.Build();
        var fault = new System.ServiceModel.FaultException<OrganizationServiceFault>(new OrganizationServiceFault());
        h.Client.Setup(c => c.RetrieveMultipleAsync(It.Is<QueryExpression>(q => q.EntityName == "savedquery"
                && q.ColumnSet.Columns.Single() == "versionnumber" && Equals(q.Criteria.Conditions.Single().Values.Single(), h.State.Id)),
            It.IsAny<CancellationToken>())).ThrowsAsync(fault);

        var error = await Assert.ThrowsAsync<PpdsException>(() => service.SetFetchXmlAsync("account", "View", Fetch));

        Assert.Equal(ErrorCodes.View.GetFailed, error.ErrorCode);
        Assert.Same(fault, error.InnerException);
        h.Client.Verify(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Client.Verify(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetFetchXmlRefusesStaleOrMissingVersion(bool missing)
    {
        var h = new Harness();
        var service = h.Build();
        h.Client.Setup(c => c.RetrieveMultipleAsync(It.Is<QueryExpression>(q => q.EntityName == "savedquery"
                && q.ColumnSet.Columns.Single() == "versionnumber" && Equals(q.Criteria.Conditions.Single().Values.Single(), h.State.Id)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection([new Entity("savedquery", h.State.Id) { RowVersion = missing ? null : "444" }]));
        h.Client.Setup(c => c.ExecuteAsync(It.Is<UpdateRequest>(r => r.Target.RowVersion == "444" && r.Target.Id == h.State.Id
                && r.ConcurrencyBehavior == ConcurrencyBehavior.IfRowVersionMatches), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new System.ServiceModel.FaultException<OrganizationServiceFault>(new OrganizationServiceFault { ErrorCode = -2147088254 }));
        var error = await Assert.ThrowsAsync<PpdsException>(() => service.SetFetchXmlAsync("account", "View", Fetch, publish: true, solution: "solution"));
        Assert.Equal(ErrorCodes.View.StaleDraft, error.ErrorCode);
        h.Client.Verify(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()), Times.Exactly(missing ? 0 : 1));
        h.Client.Verify(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r is PublishXmlRequest || r is AddSolutionComponentRequest), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void ParseLayoutXml_DirectColumnDoesNotInheritUnaliasedLinkMetadata()
    {
        var columns = ViewService.ParseLayoutXml(Layout, Fetch.Replace(" alias='contact'", ""));
        columns[0].IsRelated.Should().BeFalse();
        columns[0].RelationshipAttribute.Should().BeNull();
        columns[0].RelatedEntityName.Should().BeNull();
        columns[0].RelatedEntityPrimaryKeyName.Should().BeNull();
    }

    private const string Fetch = "<fetch><entity name='account'><attribute name='accountid'/><attribute name='name'/><order attribute='name'/><filter><condition attribute='statecode' operator='eq' value='0'/></filter><link-entity name='contact' from='contactid' to='primarycontactid' alias='contact'><attribute name='fullname' alias='contact_name'/></link-entity></entity></fetch>";
    private const string Layout = "<grid><row id='accountid'><cell name='name' width='200'/></row></grid>";

    private sealed class Harness
    {
        public Entity State { get; } = new("savedquery", Guid.NewGuid())
        {
            RowVersion = "418",
            ["layoutxml"] = Layout,
            ["fetchxml"] = Fetch,
            ["returnedtypecode"] = "account",
            ["ismanaged"] = false
        };
        public Mock<IPooledClient> Client { get; } = new();
        public string[] CustomerTables { get; init; } = ["account", "contact"];
        public Action<Entity>? AfterWrite { get; set; }
        public Func<EntityCollection>? ReadBack { get; set; }
        public int ReadBackCount { get; private set; }
        public bool Written { get; private set; }

        public ViewService Build()
        {
            State["savedqueryid"] = State.Id;
            Client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        Client.Setup(c => c.RetrieveMultipleAsync(It.Is<QueryExpression>(q => q.ColumnSet.Columns.Contains("versionnumber")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection());
            Client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveUnpublishedMultipleRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    if (Written) ReadBackCount++;
                    return new RetrieveUnpublishedMultipleResponse
                    {
                        Results = new ParameterCollection
                        {
                            ["EntityCollection"] = Written && ReadBack != null ? ReadBack() : new EntityCollection([State])
                        }
                    };
                });
            Client.Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()))
                .Callback<OrganizationRequest, CancellationToken>((request, _) =>
                {
                    var update = ((UpdateRequest)request).Target;
                    foreach (var attribute in update.Attributes) State[attribute.Key] = attribute.Value;
                    Written = true;
                    AfterWrite?.Invoke(State);
                }).ReturnsAsync(new UpdateResponse());
            var pool = new Mock<IDataverseConnectionPool>();
            pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(Client.Object);
            var metadata = new Mock<ICachedMetadataProvider>();
            metadata.Setup(m => m.GetEntitiesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([
                new EntitySummary { LogicalName = "account", SchemaName = "Account", DisplayName = "Account", ObjectTypeCode = 1 }
            ]);
            metadata.Setup(m => m.GetRelationshipsAsync("account", It.IsAny<CancellationToken>())).ReturnsAsync(new EntityRelationshipsDto
            {
                EntityLogicalName = "account",
                ManyToOne = new[] { ("parentaccountid", "account"), ("otherparentid", "account"), ("ownerid", "owner") }
                    .Concat(CustomerTables.Select(table => ("customerid", table)))
                    .Select(lookup => new RelationshipMetadataDto
                    {
                        ReferencingAttribute = lookup.Item1,
                        ReferencedEntity = lookup.Item2,
                        ReferencedAttribute = lookup.Item2 + "id",
                        ReferencingEntity = "account",
                        SchemaName = $"{lookup.Item2}_{lookup.Item1}",
                        RelationshipType = "ManyToOne"
                    }).ToList()
            });
            return new ViewService(pool.Object, metadata.Object, Mock.Of<IShakedownGuard>(), NullLogger<ViewService>.Instance, ViewConfirmationCoverageTests.DevelopmentConfirmation());
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AddDirectColumn_RepairsProjection(bool inLayout, bool allAttributes)
    {
        var h = new Harness();
        if (inLayout) h.State["layoutxml"] = Layout.Replace("</row>", "<cell name='telephone1' width='150'/></row>");
        if (allAttributes) h.State["fetchxml"] = Fetch.Replace("<attribute name='name'/>", "<all-attributes/>");
        var before = XDocument.Parse(h.State.GetAttributeValue<string>("fetchxml"));
        var service = h.Build();
        await service.AddColumnAsync("account", "Test", [new ColumnSpec("telephone1")]);
        await service.AddColumnAsync("account", "Test", [new ColumnSpec("telephone1")]);
        var after = XDocument.Parse(h.State.GetAttributeValue<string>("fetchxml"));
        var added = after.Root!.Element("entity")!.Elements("attribute").Where(a => (string?)a.Attribute("name") == "telephone1").ToList();
        added.Should().HaveCount(allAttributes ? 0 : 1);
        added.Remove();
        XNode.DeepEquals(before, after).Should().BeTrue("other query structure must survive");
        ViewService.ParseLayoutXml(h.State.GetAttributeValue<string>("layoutxml")).Count(c => c.AttributeName == "telephone1").Should().Be(1);
    }

    [Fact]
    public async Task RelatedColumns_RoundTripDistinctIdentities()
    {
        var h = new Harness();
        var service = h.Build();
        foreach (var lookup in new[] { "parentaccountid", "otherparentid" })
            await service.AddColumnAsync("account", "Test", [new ColumnSpec("name"), new ColumnSpec("telephone1")], lookup);
        await service.AddColumnAsync("account", "Test", [new ColumnSpec("name")], "parentaccountid");
        var detail = ViewService.ParseLayoutXml(h.State.GetAttributeValue<string>("layoutxml"), h.State.GetAttributeValue<string>("fetchxml"));
        detail.Select(c => c.AttributeName).Should().Equal("name", "parentaccountid.name", "parentaccountid.telephone1", "otherparentid.name", "otherparentid.telephone1");
        detail[1].IsRelated.Should().BeTrue();
        detail[1].RelationshipAttribute.Should().Be("parentaccountid");
        detail[1].RelatedEntityName.Should().Be("account");
        detail[1].RelatedEntityPrimaryKeyName.Should().Be("accountid");
        XDocument.Parse(h.State.GetAttributeValue<string>("layoutxml")).Descendants("cell")
            .SelectMany(c => c.Attributes()).Select(a => a.Name.LocalName).Distinct().Should().BeEquivalentTo("name", "width");
        await service.UpdateColumnAsync("account", "Test", "PARENTACCOUNTID.NAME", 321);
        await service.ReorderColumnsAsync("account", "Test",
            ["otherparentid.name", "parentaccountid.name", "name", "parentaccountid.telephone1", "otherparentid.telephone1"]);
        await service.RemoveColumnAsync("account", "Test", "otherparentid.name");
        var remaining = ViewService.ParseLayoutXml(h.State.GetAttributeValue<string>("layoutxml"));
        remaining.Select(c => c.AttributeName).Should().Equal("parentaccountid.name", "name", "parentaccountid.telephone1", "otherparentid.telephone1");
        remaining[0].Width.Should().Be(321);
    }

    [Theory]
    [InlineData("account", "contact")]
    [InlineData("contact", "account")]
    public async Task RelatedColumn_LookupToSeveralTables_AsksForTheTable(string first, string second)
    {
        var h = new Harness { CustomerTables = [first, second] };
        var error = await Assert.ThrowsAsync<PpdsException>(() => h.Build().AddColumnAsync("account", "Test", [new ColumnSpec("emailaddress1")], "customerid"));
        error.ErrorCode.Should().Be(ErrorCodes.Validation.RequiredField);
        error.UserMessage.Should().Contain("account, contact").And.Contain("--related-entity");
        h.Written.Should().BeFalse();
    }

    [Theory]
    [InlineData("customerid", "contact", "contact")]
    [InlineData("customerid", "Account", "account")]
    [InlineData("parentaccountid", "account", "account")]
    [InlineData("ownerid", null, "owner")]
    public async Task RelatedColumn_JoinsTheNamedOrOnlyTable(string lookup, string? relatedEntity, string expected)
    {
        var h = new Harness();
        await h.Build().AddColumnAsync("account", "Test", [new ColumnSpec("createdby")], lookup, relatedEntity);
        var link = XDocument.Parse(h.State.GetAttributeValue<string>("fetchxml")).Descendants("link-entity")
            .Single(l => (string?)l.Attribute("alias") == lookup);
        ((string?)link.Attribute("name"), (string?)link.Attribute("from")).Should().Be((expected, expected + "id"));
    }

    [Theory]
    [InlineData("customerid", "lead", ErrorCodes.View.RelationshipNotFound)]
    [InlineData(null, "contact", ErrorCodes.Validation.InvalidArguments)]
    public async Task RelatedColumn_TableThatDoesNotFit_DoesNotWrite(string? lookup, string relatedEntity, string expected)
    {
        var h = new Harness();
        var error = await Assert.ThrowsAsync<PpdsException>(() => h.Build().AddColumnAsync("account", "Test", [new ColumnSpec("name")], lookup, relatedEntity));
        error.ErrorCode.Should().Be(expected);
        h.Written.Should().BeFalse();
    }

    [Fact]
    public async Task RelatedColumn_ConflictingAlias_DoesNotWrite()
    {
        var h = new Harness();
        h.State["fetchxml"] = Fetch.Replace("alias='contact'", "alias='parentaccountid'");
        await FluentActions.Awaiting(() => h.Build().AddColumnAsync("account", "Test", [new ColumnSpec("name")], "parentaccountid"))
            .Should().ThrowAsync<PpdsException>();
        h.Written.Should().BeFalse();
    }

    [Theory]
    [InlineData("unrelated")]
    [InlineData("missing")]
    [InlineData("partial")]
    [InlineData("noop-missing")]
    public async Task WriteVerification_RejectsIncorrectState(string mode)
    {
        var h = new Harness();
        h.AfterWrite = state =>
        {
            if (mode == "unrelated") state["fetchxml"] = Fetch.Replace("name='name'", "name='createdon'");
            if (mode == "partial") state["fetchxml"] = Fetch;
        };
        if (mode is "missing" or "noop-missing") h.ReadBack = () => new EntityCollection();
        var service = h.Build();
        Func<Task> action = mode == "noop-missing"
            ? () => service.SetFetchXmlAsync("account", "Test", Fetch)
            : () => service.AddColumnAsync("account", "Test", [new ColumnSpec("telephone1")]);
        (await action.Should().ThrowAsync<PpdsException>()).Which.ErrorCode.Should().Be(ErrorCodes.View.UpdateNotPersisted);
        h.ReadBackCount.Should().Be(3);
    }

    [Fact]
    public async Task WriteVerification_NormalizesPlatformAnnotation()
    {
        var h = new Harness();
        h.AfterWrite = state => state["fetchxml"] = Fetch.Replace("<fetch>", $"<fetch savedqueryid='{state.Id}'>");
        await h.Build().SetFetchXmlAsync("account", "Test", Fetch);
        h.ReadBackCount.Should().Be(1);
    }

    [Fact]
    public async Task WriteVerification_RetriesLagAndNormalizesAttributeOrder()
    {
        var h = new Harness();
        h.ReadBack = () => new EntityCollection([new Entity("savedquery")
        {
            RowVersion = "418",
            ["fetchxml"] = h.ReadBackCount == 1 ? Fetch : "<fetch><entity name='account'><attribute name='telephone1' alias='phone'/></entity></fetch>"
        }]);
        await h.Build().SetFetchXmlAsync("account", "Test", "<fetch> <entity name='account'><attribute alias='phone' name='telephone1'/></entity> </fetch>");
        h.ReadBackCount.Should().Be(2);
    }

    [Fact]
    public async Task WriteVerification_UnavailableReadIsExplicit()
    {
        var h = new Harness { ReadBack = () => throw new InvalidOperationException("Read denied") };
        (await FluentActions.Awaiting(() => h.Build().SetFetchXmlAsync("account", "Test", Fetch))
            .Should().ThrowAsync<PpdsException>()).Which.ErrorCode.Should().Be(ErrorCodes.View.VerificationFailed);
        h.ReadBackCount.Should().Be(3);
    }

    [Fact]
    public async Task WriteVerification_CancellationPropagates()
    {
        var h = new Harness { ReadBack = () => throw new OperationCanceledException() };
        await FluentActions.Awaiting(() => h.Build().SetFetchXmlAsync("account", "Test", Fetch))
            .Should().ThrowAsync<OperationCanceledException>();
        h.ReadBackCount.Should().Be(1);
    }
}
