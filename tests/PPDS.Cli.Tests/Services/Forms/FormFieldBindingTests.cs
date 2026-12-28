using Microsoft.Xrm.Sdk.Query;
using Microsoft.Xrm.Sdk.Messages;
using System.Xml.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Moq;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Services.Forms;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Models;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Services.Forms;

public sealed class FormFieldBindingTests
{
    [Theory]
    [InlineData("new_canonicalfield")]
    [InlineData("NEW_CANONICALFIELD")]
    [InlineData("new_CanonicalField")]
    public async Task Add_UsesMetadataLogicalName(string requested)
    {
        var h = new FormFieldBindingHarness();
        await h.Service.AddFieldAsync(new("account", "Fixture", "General", [requested]));
        var doc = h.WrittenDocument();
        var control = doc.Descendants("control").Last();
        Assert.Equal(FormFieldBindingHarness.Canonical, (string?)control.Attribute("datafieldname"));
        Assert.Equal(FormFieldBindingHarness.Canonical, (string?)control.Attribute("id"));
        Assert.Equal("Canonical display label", (string?)control.Parent!.Element("labels")!.Element("label")!.Attribute("description"));
        control.Parent!.Parent!.Remove();
        Assert.True(XNode.DeepEquals(XDocument.Parse(h.Original), doc));
    }

    [Fact]
    public async Task Add_ExistingCaseVariantsAreUnchanged()
    {
        var h = new FormFieldBindingHarness();
        await h.Service.AddFieldAsync(new("account", "Fixture", "General", ["NAME", "name"]));
        h.AssertNoWrites();
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unsupported")]
    [InlineData("")]
    public async Task InvalidFields_DoNotWrite(string field)
    {
        var h = new FormFieldBindingHarness();
        string[] fields = field.Length == 0 ? [] : ["name", field];
        var error = await Record.ExceptionAsync(() =>
            h.Service.AddFieldAsync(new("account", "Fixture", "General", fields, "solution", true)));
        Assert.IsAssignableFrom<PpdsException>(error);
        h.AssertNoWrites();
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unsupported")]
    public async Task Add_RowlessSection_InvalidField_DoesNotWrite(string field)
    {
        var h = new FormFieldBindingHarness(rowless: true);
        var error = await Record.ExceptionAsync(() =>
            h.Service.AddFieldAsync(new("account", "Fixture", "General", [field], "solution", true)));
        Assert.IsAssignableFrom<PpdsException>(error);
        h.AssertNoWrites();
    }

    [Fact]
    public async Task Add_RowlessSection_ValidField_CreatesRowsAndAddsTheControl()
    {
        var h = new FormFieldBindingHarness(rowless: true);
        Assert.Empty(XDocument.Parse(h.Original).Descendants("rows"));
        await h.Service.AddFieldAsync(new("account", "Fixture", "General", ["NEW_CANONICALFIELD"]));
        var control = Assert.Single(h.WrittenDocument().Descendants("rows").Single().Descendants("control"));
        Assert.Equal(FormFieldBindingHarness.Canonical, (string?)control.Attribute("datafieldname"));
    }

    // A quick view form control carries the name of its lookup column in datafieldname, but it is not the lookup.
    private const string QuickViewCell = """
        <cell id="{33333333-3333-3333-3333-333333333333}"><control id="contactquickform" classid="{5C5600E0-1D6E-4205-A272-BE80DA87FD42}" datafieldname="primarycontactid">
          <parameters><QuickForms>&lt;QuickFormIds /&gt;</QuickForms><ControlMode>Edit</ControlMode></parameters></control></cell>
        """;
    private const string LookupCell = """
        <cell id="{34444444-4444-4444-4444-444444444444}"><control id="primarycontactid" classid="{270BD3DB-D9AF-4782-9025-509E298DEC0A}" datafieldname="primarycontactid" /></cell>
        """;
    private const string NameCell = """
        <cell id="{35555555-5555-5555-5555-555555555555}"><control id="name" classid="{4273EDBD-AC1D-40d3-9FB2-095C621B552D}" datafieldname="name" /></cell>
        """;

    private static FormFieldBindingHarness QuickViewHarness(params string[] detailCells)
    {
        static string Section(string label, char id, IEnumerable<string> cells) => $$"""
            <section name="{{label}}" id="{2{{id}}111111-1111-1111-1111-111111111111}" columns="1">
              <labels><label description="{{label}}" languagecode="1036" /></labels>
              <rows>{{string.Concat(cells.Select(cell => $"<row>{cell}</row>"))}}</rows></section>
            """;
        var h = new FormFieldBindingHarness(originalXml: $$"""
            <form><tabs><tab name="tab" id="{11111111-1111-1111-1111-111111111111}">
              <labels><label description="Tab" languagecode="1036" /></labels>
              <columns><column width="100%"><sections>{{Section("Other", '1', [])}}{{Section("Details", '2', detailCells)}}</sections></column></columns>
            </tab></tabs></form>
            """);
        h.Attributes.Add(new AttributeMetadataDto { LogicalName = "primarycontactid", SchemaName = "PrimaryContactId", DisplayName = "Primary Contact", AttributeType = "Lookup" });
        return h;
    }

    private static string?[] ControlIds(XDocument doc, string section) => doc.Descendants("section")
        .Single(s => (string?)s.Attribute("name") == section).Descendants("control").Select(c => (string?)c.Attribute("id")).ToArray();

    [Fact]
    public async Task Add_SectionHoldsOnlyTheLookupsQuickView_AddsTheLookup()
    {
        var h = QuickViewHarness(QuickViewCell);
        var result = await h.Service.AddFieldsWithResultAsync(new("account", "Fixture", "Details", ["primarycontactid"]));
        Assert.Equal(["primarycontactid"], result.AddedFields!);
        Assert.Equal(["contactquickform", "primarycontactid"], ControlIds(h.WrittenDocument(), "Details"));
    }

    [Fact]
    public async Task Remove_FromSection_RemovesTheLookupNotItsQuickView()
    {
        var h = QuickViewHarness(QuickViewCell, LookupCell);
        await h.Service.RemoveFieldAsync(new("account", "Fixture", "primarycontactid", "Details"));
        Assert.Equal(["contactquickform"], ControlIds(h.WrittenDocument(), "Details"));
    }

    [Fact]
    public async Task Move_LookupNextToItsQuickView_MovesOnlyTheLookup()
    {
        var h = QuickViewHarness(LookupCell, QuickViewCell);
        await h.Service.MoveFieldAsync(new("account", "Fixture", "primarycontactid", "Details", "Other"));
        var written = h.WrittenDocument();
        Assert.Equal(["primarycontactid"], ControlIds(written, "Other"));
        Assert.Equal(["contactquickform"], ControlIds(written, "Details"));
    }

    [Fact]
    public async Task ReorderStrict_LookupNextToItsQuickView_LeavesTheQuickViewInPlace()
    {
        var h = QuickViewHarness(LookupCell, QuickViewCell, NameCell);
        await h.Service.ReorderFieldsStrictAsync(new("account", "Fixture", "Details", ["name", "primarycontactid"]));
        Assert.Equal(["name", "contactquickform", "primarycontactid"], ControlIds(h.WrittenDocument(), "Details"));
    }
}

internal sealed class FormFieldBindingHarness
{
    internal const string Canonical = "new_CanonicalField";
    internal string Original { get; }
    internal List<Entity> Writes { get; } = [];
    internal List<OrganizationRequest> Requests { get; } = [];
    internal List<AttributeMetadataDto> Attributes { get; } = [];
    internal FormService Service { get; }
    internal Mock<IEnvironmentConfirmationService> Confirmation { get; } = new();

    internal FormFieldBindingHarness(bool rowless = false, string? originalXml = null)
    {
        var doc = XDocument.Parse(originalXml ?? TimelineFormFixture.Xml);
        if (originalXml is null)
        {
            var existing = doc.Descendants("control").First();
            existing.SetAttributeValue("id", "existing_custom_control_id");
            existing.SetAttributeValue("disabled", "true");
            doc.Root!.Add(new XElement("controlDescriptions",
                new XElement("controlDescription", new XAttribute("forControl", "existing_custom_control_id"))));
            FormXmlEditor.AddField(doc, "General", "telephone1", ClassIdResolver.ResolveForField("String"), "Existing phone label", 1033);
        }
        if (rowless) doc.Descendants("rows").Single().Remove();
        Original = doc.ToString(SaveOptions.DisableFormatting);
        var formId = Guid.NewGuid();
        var state = new Entity("systemform", formId)
        {
            RowVersion = "418",
            ["formid"] = formId, ["name"] = "Fixture", ["type"] = new OptionSetValue(2),
            ["ismanaged"] = false, ["iscustomizable"] = new BooleanManagedProperty(true), ["formxml"] = Original
        };
        var client = new Mock<IPooledClient>(MockBehavior.Strict);
        client.Setup(c => c.RetrieveMultipleAsync(It.Is<QueryExpression>(q => q.ColumnSet.Columns.Contains("versionnumber")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection());
        client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Callback<OrganizationRequest, CancellationToken>((r, _) => Requests.Add(r))
            .ReturnsAsync((OrganizationRequest r, CancellationToken _) => r is RetrieveUnpublishedMultipleRequest
                ? new RetrieveUnpublishedMultipleResponse { Results = new ParameterCollection { ["EntityCollection"] = new EntityCollection([state]) } }
                : new OrganizationResponse());
        client.Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()))
            .Callback<OrganizationRequest, CancellationToken>((request, _) => Writes.Add(((UpdateRequest)request).Target)).ReturnsAsync(new UpdateResponse());
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(client.Object);
        foreach (var name in new[] { "name", "telephone1", Canonical, "unsupported" })
            Attributes.Add(new AttributeMetadataDto { LogicalName = name, SchemaName = "Schema_" + name,
                DisplayName = "Canonical display label", AttributeType = name == "unsupported" ? "BigInt" : "String" });
        var metadata = new Mock<IMetadataQueryService>();
        metadata.Setup(m => m.GetAttributesAsync("account", null, It.IsAny<CancellationToken>())).ReturnsAsync(() => Attributes);
        Confirmation.Setup(c => c.EnsureConfirmedAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        Service = new FormService(pool.Object, metadata.Object, NullLogger<FormService>.Instance, Confirmation.Object, baseLanguage: new FixedOrganizationBaseLanguage(1036));
    }

    internal XDocument WrittenDocument()
    {
        var write = Assert.Single(Writes);
        Assert.Equal(new[] { "formxml" }, write.Attributes.Keys);
        return XDocument.Parse(write.GetAttributeValue<string>("formxml"));
    }

    internal ServiceProvider CreateProvider() => new ServiceCollection()
        .AddSingleton<IFormService>(Service).AddSingleton(Confirmation.Object).BuildServiceProvider();

    internal void AssertNoWrites()
    {
        Assert.Empty(Writes);
        Assert.DoesNotContain(Requests, r => r is PublishXmlRequest or AddSolutionComponentRequest);
    }
}
