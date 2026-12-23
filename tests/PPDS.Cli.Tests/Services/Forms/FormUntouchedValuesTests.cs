using System.Xml.Linq;
using PPDS.Cli.Services.Forms;
using Xunit;

namespace PPDS.Cli.Tests.Services.Forms;

/// <summary>GH #1653: a command that edits a form keeps the value of everything it does not edit, also one of only spaces.</summary>
[Trait("Category", "Unit")]
public sealed class FormUntouchedValuesTests
{
    [Theory]
    [InlineData("add-tab")]
    [InlineData("update-tab")]
    [InlineData("add-section")]
    [InlineData("update-section")]
    [InlineData("remove-section")]
    [InlineData("add-field")]
    [InlineData("remove-field")]
    [InlineData("reorder-fields-strict")]
    [InlineData("move-field")]
    public async Task Edit_KeepsTheParametersOfOtherControls(string command)
    {
        using var cancellation = new CancellationTokenSource();
        var h = new ContributorFormHarness(cancellation.Token, rawXml: Stored());
        var service = h.Service;
        const string table = "account", form = "Fixture", general = "General", other = "Other";

        await (command switch
        {
            "add-tab" => service.AddTabAsync(new(table, form, "New"), ct: cancellation.Token),
            "update-tab" => service.UpdateTabAsync(new(table, form, "My Tab", Expanded: false), ct: cancellation.Token),
            "add-section" => service.AddSectionAsync(new(table, form, "My Tab", "New"), ct: cancellation.Token),
            "update-section" => service.UpdateSectionAsync(new(table, form, other, Visible: false), ct: cancellation.Token),
            "remove-section" => service.RemoveSectionAsync(new(table, form, other), ct: cancellation.Token),
            "add-field" => service.AddFieldAsync(new(table, form, other, [ContributorFormFixture.Priority]), ct: cancellation.Token),
            "remove-field" => service.RemoveFieldAsync(new(table, form, "telephone1"), ct: cancellation.Token),
            "reorder-fields-strict" => service.ReorderFieldsStrictAsync(new(table, form, other, ["name", "telephone1"]), ct: cancellation.Token),
            "move-field" => service.MoveFieldAsync(new(table, form, "telephone1", other, general, BeforeField: "name"), ct: cancellation.Token),
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        });

        var written = Assert.Single(h.Writes);
        Assert.NotEqual(h.Original, written);
        Assert.Contains("<Separator>   </Separator>", written);
        var before = Read(h.Original);
        var after = Read(written);
        Assert.True(XNode.DeepEquals(before.Root!.Element("controlDescriptions"), after.Root!.Element("controlDescriptions")), written);
        Assert.True(XNode.DeepEquals(Notes(before), Notes(after)), written);
    }

    [Fact]
    public async Task AddField_ChangesNothingButTheNewRow()
    {
        using var cancellation = new CancellationTokenSource();
        var h = new ContributorFormHarness(cancellation.Token, rawXml: Stored());

        await h.Service.AddFieldAsync(new("account", "Fixture", "General", [ContributorFormFixture.Priority]), ct: cancellation.Token);

        var after = Read(Assert.Single(h.Writes));
        after.Descendants("control").Single(c => (string?)c.Attribute("datafieldname") == ContributorFormFixture.Priority).Ancestors("row").First().Remove();
        Assert.True(XNode.DeepEquals(Read(h.Original).Root, after.Root), after.ToString());
    }

    [Fact]
    public async Task AddTab_ThenRemoveTab_GivesTheFormBack()
    {
        using var cancellation = new CancellationTokenSource();
        var h = new ContributorFormHarness(cancellation.Token, rawXml: Stored());

        await h.Service.AddTabAsync(new("account", "Fixture", "New"), ct: cancellation.Token);
        await h.Service.RemoveTabAsync(new("account", "Fixture", "New"), ct: cancellation.Token);

        Assert.Equal(2, h.Writes.Count);
        Assert.True(XNode.DeepEquals(Read(h.Original).Root, Read(h.Writes[1]).Root), h.Writes[1]);
    }

    [Fact]
    public void Write_IsTheSameOnEverySystem_AndKeepsACarriageReturn()
    {
        const string stored = "<?xml version='1.0'?>\r\n<form a='x&#xD;&#xA;y'>\r\n  <b>1&#xD;\n2</b><c></c><d/><e><![CDATA[ <f> ]]></e>\r\n</form>";

        var written = FormXmlText.Write(FormXmlText.ReadForEdit(stored));

        // The declaration, the quotes and the line breaks between elements change; no value does.
        Assert.Equal("\n<form a=\"x&#xD;&#xA;y\">\n  <b>1&#xD;\n2</b><c></c><d /><e><![CDATA[ <f> ]]></e>\n</form>", written);
        Assert.True(XNode.DeepEquals(Read(stored).Root, Read(written).Root));
    }

    /// <summary>A form as another tool can have stored it: indented with CRLF, and with parameters whose spaces and line breaks matter.</summary>
    private static string Stored()
    {
        var form = XDocument.Parse(ContributorFormFixture.Build("base"));
        // A second field in "Other", so that there is an order to change.
        var other = ContributorFormFixture.Section(form, "Other");
        other.Element("rows")!.Add(new XElement("row", new XElement("cell", new XAttribute("id", "{ffffffff-ffff-ffff-ffff-fffffffffff1}"),
            new XElement("control", new XAttribute("id", "name1"), new XAttribute("datafieldname", "name"),
                new XAttribute("classid", ControlTypeFixture.TypeId)))));
        form.Descendants("customControl").First(c => c.Attribute("name") is not null).Element("parameters")!.Add(
            new XElement("Separator", "@separator"), new XElement("Script", "@script"), new XElement("Empty", ""));
        var indented = form.ToString().ReplaceLineEndings("\r\n")
            .Replace("@separator", "   ", StringComparison.Ordinal)
            .Replace("@script", "first&#xD;\r\n  second", StringComparison.Ordinal);
        // The schema wants this element empty, and refuses the line break when it is kept.
        var label = "<label description=\"General\" languagecode=\"1033\" />";
        Assert.Contains(label, indented);
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" + indented.Replace(label, label.Replace(" />", ">\r\n</label>"), StringComparison.Ordinal);
    }

    private static XDocument Read(string xml) => XDocument.Parse(xml, LoadOptions.PreserveWhitespace);

    private static XElement Notes(XDocument form) => form.Descendants("control").Single(c => (string?)c.Attribute("id") == "notescontrol");
}
