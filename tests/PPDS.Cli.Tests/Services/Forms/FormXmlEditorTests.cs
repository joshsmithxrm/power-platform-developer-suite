using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using FluentAssertions;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Forms;
using Xunit;

namespace PPDS.Cli.Tests.Services.Forms;

public class FormXmlEditorTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LegacyGuidNameRemainsSelectable_WhenStableIdDiffersOrIsMissing(bool hasId)
    {
        var selector = Guid.NewGuid();
        var section = new XElement("section", new XAttribute("name", "{" + selector + "}"));
        if (hasId) section.SetAttributeValue("id", Guid.NewGuid());
        var doc = new XDocument(new XElement("form", section));
        FormXmlEditor.RequireSection(doc, selector.ToString(), 1033).Should().BeSameAs(section);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RenameKeepsTranslations(bool hasFrench)
    {
        var doc = BuildFormXml(tabLabel: "English");
        var labels = doc.Descendants("tab").Single().Element("labels")!;
        if (hasFrench) labels.Add(new XElement("label", new XAttribute("languagecode", 1036), new XAttribute("description", "Ancien")));
        FormXmlEditor.UpdateTab(doc, new("account", "Main", hasFrench ? "Ancien" : "English", NewLabel: "Nouveau"), 1036);
        Assert.Equal(new[] { "1033:English", "1036:Nouveau" }, labels.Elements("label")
            .Select(l => $"{(string?)l.Attribute("languagecode")}:{(string?)l.Attribute("description")}"));
    }

    [Fact]
    public void DuplicateLabelCandidatesUseTheBaseLanguage()
    {
        var doc = XDocument.Parse("""
            <form>
              <tab id="one"><labels><label languagecode="1033" description="English"/><label languagecode="1036" description="Nouveau"/></labels></tab>
              <tab id="two"><labels><label languagecode="1033" description="English"/><label languagecode="1036" description="Autre"/></labels></tab>
            </form>
            """);
        Assert.Null(FormXmlEditor.FindElement(doc, "tab", "English", 1036));
        Assert.Equal("one", (string?)FormXmlEditor.FindElement(doc, "tab", "Nouveau", 1036)!.Attribute("id"));
        FormXmlEditor.UpdateTab(doc, new("account", "Main", "Autre", NewLabel: "Nouveau"), 1036);

        var error = Assert.Throws<PpdsException>(() => FormXmlEditor.FindElement(doc, "tab", "Nouveau", 1036));
        Assert.Equal("Forms.AmbiguousElement", error.ErrorCode);
        Assert.Contains("Nouveau (one)", error.Message);
        Assert.Contains("Nouveau (two)", error.Message);
        Assert.DoesNotContain("English", error.Message);
    }

    [Fact]
    public void AddedLabelsUseBaseLanguage()
    {
        var doc = BuildFormXml();
        FormXmlEditor.AddTab(doc, new("account", "Main", "Onglet"), 1036);
        FormXmlEditor.AddSection(doc, new("account", "Main", "Onglet", "Champs"), 1036);
        FormXmlEditor.AddField(doc, "Champs", "name", ClassIdResolver.ResolveForField("String"), "Nom", 1036);
        FormXmlEditor.AddSubgrid(doc, new("account", "Main", "Champs", "Contacts", "contact", Guid.NewGuid()), 1036);
        var added = doc.Descendants("tab").Last().Descendants("label").ToArray();
        Assert.Equal(4, added.Length);
        Assert.All(added, label => Assert.Equal("1036", (string?)label.Attribute("languagecode")));
    }

    [Fact]
    public void StableIdWinsOverLegacyGuidName_AndDuplicateIdsFailClosed()
    {
        var id = Guid.NewGuid();
        var nameMatch = new XElement("section", new XAttribute("name", id));
        var idMatch = new XElement("section", new XAttribute("name", "different"), new XAttribute("id", id));
        var doc = new XDocument(new XElement("form", nameMatch, idMatch));
        FormXmlEditor.RequireSection(doc, id.ToString(), 1033).Should().BeSameAs(idMatch);
        doc.Root!.Add(new XElement(idMatch));
        var act = () => FormXmlEditor.RequireSection(doc, id.ToString(), 1033);
        act.Should().Throw<PpdsException>().Which.ErrorCode.Should().Be("Forms.AmbiguousElement");
    }

    [Fact]
    public void DuplicateLegacyNamesOrLabels_FailClosed()
    {
        var doc = new XDocument(new XElement("form", new XElement("section", new XAttribute("name", "duplicate")),
            new XElement("section", new XAttribute("name", "duplicate"))));
        var act = () => FormXmlEditor.RequireSection(doc, "duplicate", 1033);
        act.Should().Throw<PpdsException>().Which.ErrorCode.Should().Be("Forms.AmbiguousElement");
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static string NewBraceGuid() => $"{{{Guid.NewGuid():D}}}";

    /// <summary>
    /// Builds a minimal valid formxml document with one tab containing one section.
    /// All GUIDs are in brace format as required by Dataverse.
    /// </summary>
    private static XDocument BuildFormXml(
        string tabLabel = "General",
        string sectionLabel = "General",
        string? tabId = null,
        string? tabLabelId = null,
        string? sectionId = null,
        string? sectionLabelId = null)
    {
        tabId ??= NewBraceGuid();
        tabLabelId ??= NewBraceGuid();
        sectionId ??= NewBraceGuid();
        sectionLabelId ??= NewBraceGuid();

        return XDocument.Parse($@"<form>
  <tabs>
    <tab name=""{tabId}"" id=""{tabId}"" IsUserDefined=""0"" locklevel=""0"" showlabel=""1"" expanded=""1"" visible=""1"" availableforphone=""1"" labelid=""{tabLabelId}"">
      <labels><label description=""{tabLabel}"" languagecode=""1033"" /></labels>
      <columns>
        <column width=""100%"">
          <sections>
            <section name=""{sectionId}"" id=""{sectionId}"" IsUserDefined=""0"" locklevel=""0"" showlabel=""1"" visible=""1"" availableforphone=""1"" columns=""1"" labelid=""{sectionLabelId}"">
              <labels><label description=""{sectionLabel}"" languagecode=""1033"" /></labels>
              <rows />
            </section>
          </sections>
        </column>
      </columns>
    </tab>
  </tabs>
</form>");
    }

    // ── Tab tests ─────────────────────────────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public void UpdateTab_NewLabel_RenamesTab()
    {
        // Arrange — AC-09b: UpdateTab with NewLabel renames the label attribute
        var formXml = BuildFormXml(tabLabel: "Original Tab");
        var request = new UpdateTabRequest(
            EntityLogicalName: "account",
            FormName: "Main Form",
            TabLabel: "Original Tab",
            NewLabel: "Renamed Tab");

        // Act
        var result = FormXmlEditor.UpdateTab(formXml, request, 1033);

        // Assert
        var label = (string?)result.Descendants("tab")
            .Single()
            .Element("labels")?.Element("label")
            ?.Attribute("description");

        label.Should().Be("Renamed Tab");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RemoveTab_RemovesTabAndChildren()
    {
        // Arrange — AC-10: Removing a tab removes it and all child elements
        var formXml = BuildFormXml(tabLabel: "Tab To Remove");

        // Verify setup: one tab with one section before removal
        formXml.Descendants("tab").Should().HaveCount(1);
        formXml.Descendants("section").Should().HaveCount(1);

        // Act
        var result = FormXmlEditor.RemoveTab(formXml, "Tab To Remove", 1033);

        // Assert
        result.Descendants("tab").Should().BeEmpty();
        result.Descendants("section").Should().BeEmpty();
    }

    // ── Section tests ─────────────────────────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public void UpdateSection_NewLabel_RenamesSection()
    {
        // Arrange — AC-13b: UpdateSection with NewLabel renames the section label attribute
        var formXml = BuildFormXml(sectionLabel: "Original Section");
        var request = new UpdateSectionRequest(
            EntityLogicalName: "account",
            FormName: "Main Form",
            SectionLabel: "Original Section",
            NewLabel: "Renamed Section");

        // Act
        var result = FormXmlEditor.UpdateSection(formXml, request, 1033);

        // Assert
        var label = (string?)result.Descendants("section")
            .Single()
            .Element("labels")?.Element("label")
            ?.Attribute("description");

        label.Should().Be("Renamed Section");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RemoveSection_RemovesSectionAndChildren()
    {
        // Arrange — AC-14: Removing a section removes it and any child cells
        var formXml = BuildFormXml(sectionLabel: "Section To Remove");

        // Add a field so there is a child cell to verify is also removed
        FormXmlEditor.AddField(
            formXml,
            sectionLabel: "Section To Remove",
            fieldLogicalName: "name",
            classId: "{4273EDBD-AC1D-40d3-9FB2-095C621B552D}",
            displayName: "Name", 1033);

        formXml.Descendants("section").Should().HaveCount(1);
        formXml.Descendants("cell").Should().HaveCount(1);

        // Act
        var result = FormXmlEditor.RemoveSection(formXml, "Section To Remove", 1033);

        // Assert
        result.Descendants("section").Should().BeEmpty();
        result.Descendants("cell").Should().BeEmpty();
    }

    // ── Field tests ───────────────────────────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public void AddField_MultipleFields_AppendsInOrder()
    {
        // Arrange — AC-16: AddField appends cells in the order they are added
        var formXml = BuildFormXml(sectionLabel: "Details");
        const string classId = "{4273EDBD-AC1D-40d3-9FB2-095C621B552D}";

        // Act
        FormXmlEditor.AddField(formXml, "Details", "field1", classId, "Field One", 1033);
        FormXmlEditor.AddField(formXml, "Details", "field2", classId, "Field Two", 1033);

        // Assert
        var controls = formXml.Descendants("control")
            .Where(c => c.Attribute("datafieldname") is not null)
            .ToList();

        controls.Should().HaveCount(2);
        ((string?)controls[0].Attribute("datafieldname")).Should().Be("field1");
        ((string?)controls[1].Attribute("datafieldname")).Should().Be("field2");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RemoveField_ExistingField_RemovesFirstOccurrence()
    {
        // Arrange — AC-19: RemoveField removes the first cell for the given logical name
        var formXml = BuildFormXml(sectionLabel: "Details");
        const string classId = "{4273EDBD-AC1D-40d3-9FB2-095C621B552D}";

        FormXmlEditor.AddField(formXml, "Details", "name", classId, "Name", 1033);

        // Confirm the field was added
        formXml.Descendants("control")
            .Where(c => (string?)c.Attribute("datafieldname") == "name")
            .Should().HaveCount(1);

        // Act
        var result = FormXmlEditor.RemoveField(formXml, "name");

        // Assert
        result.Descendants("control")
            .Where(c => (string?)c.Attribute("datafieldname") == "name")
            .Should().BeEmpty();
    }

    // ── Sub-grid tests ────────────────────────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public void AddSubgrid_DefaultProperties_GeneratesCorrectXml()
    {
        // Arrange — AC-21: AddSubgrid with defaults produces a cell with the correct classid,
        // RecordsPerPage=5 (max-rows default), and EnableViewPicker=false.
        var formXml = BuildFormXml(sectionLabel: "Related");
        var viewId = new Guid("00000000-0000-0000-0000-000000000001");

        var request = new AddSubgridRequest(
            EntityLogicalName: "account",
            FormName: "Main Form",
            SectionLabel: "Related",
            Label: "My Subgrid",
            TargetEntity: "contact",
            DefaultViewId: viewId);

        // Act
        var result = FormXmlEditor.AddSubgrid(formXml, request, 1033);

        // Assert
        var control = result.Descendants("control")
            .Single(c => (string?)c.Attribute("classid") == ClassIdResolver.SubgridClassId);

        ((string?)control.Attribute("classid")).Should().Be("{E7A81278-8635-4d9e-8D4D-59480B391C5B}");

        var parameters = control.Element("parameters");
        parameters.Should().NotBeNull();
        ((string?)parameters!.Element("RecordsPerPage")).Should().Be("5");
        ((string?)parameters.Element("EnableViewPicker")).Should().Be("false");

        var cell = control.Parent!;
        var labelDescription = (string?)cell.Element("labels")?.Element("label")?.Attribute("description");
        labelDescription.Should().Be("My Subgrid", "the --label value must be written verbatim into the form XML");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AddSubgrid_TwoSubgridsInSameSection_EachHasItsOwnLabel()
    {
        // Regression: a subgrid was once written with the wrong label when multiple
        // subgrids existed in the same section (e.g. "Pet Owners" instead of "Vet Appointments").
        var formXml = BuildFormXml(sectionLabel: "Related");
        var viewId1 = new Guid("00000000-0000-0000-0000-000000000010");
        var viewId2 = new Guid("00000000-0000-0000-0000-000000000011");

        FormXmlEditor.AddSubgrid(formXml, new AddSubgridRequest(
            EntityLogicalName: "hsl_pet",
            FormName: "Information",
            SectionLabel: "Related",
            Label: "Pet Owners",
            TargetEntity: "hsl_petowner",
            DefaultViewId: viewId1), 1033);

        FormXmlEditor.AddSubgrid(formXml, new AddSubgridRequest(
            EntityLogicalName: "hsl_pet",
            FormName: "Information",
            SectionLabel: "Related",
            Label: "Vet Appointments",
            TargetEntity: "hsl_vetappointment",
            DefaultViewId: viewId2), 1033);

        var subgridCells = formXml.Descendants("control")
            .Where(c => (string?)c.Attribute("classid") == ClassIdResolver.SubgridClassId)
            .Select(c => (string?)c.Parent?.Element("labels")?.Element("label")?.Attribute("description"))
            .ToList();

        subgridCells.Should().HaveCount(2);
        subgridCells.Should().Contain("Pet Owners");
        subgridCells.Should().Contain("Vet Appointments");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(true, "false")]
    [InlineData(false, "true")]
    public void AddSubgrid_HideSearchBox_InvertsEnableQuickFind(bool hideSearchBox, string expectedEnableQuickFind)
    {
        // Arrange — AC-21: HideSearchBox maps to the sub-grid's EnableQuickFind
        // element with INVERTED logic (hide => "false", show => "true"). This is the
        // headline design decision for --hide-search-box and must be asserted at the
        // generated-XML level.
        var formXml = BuildFormXml(sectionLabel: "Related");
        var viewId = new Guid("00000000-0000-0000-0000-000000000003");

        var request = new AddSubgridRequest(
            EntityLogicalName: "account",
            FormName: "Main Form",
            SectionLabel: "Related",
            Label: "My Subgrid",
            TargetEntity: "contact",
            DefaultViewId: viewId,
            HideSearchBox: hideSearchBox);

        // Act
        var result = FormXmlEditor.AddSubgrid(formXml, request, 1033);

        // Assert
        var parameters = result.Descendants("control")
            .Single(c => (string?)c.Attribute("classid") == ClassIdResolver.SubgridClassId)
            .Element("parameters");

        parameters.Should().NotBeNull();
        ((string?)parameters!.Element("EnableQuickFind")).Should().Be(expectedEnableQuickFind,
            "HideSearchBox={0} must invert to EnableQuickFind={1}", hideSearchBox, expectedEnableQuickFind);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RemoveSubgrid_ExistingLabel_RemovesControl()
    {
        // Arrange — AC-25: RemoveSubgrid by label removes the subgrid cell from the form.
        var formXml = BuildFormXml(sectionLabel: "Related");
        var viewId = new Guid("00000000-0000-0000-0000-000000000002");

        var request = new AddSubgridRequest(
            EntityLogicalName: "account",
            FormName: "Main Form",
            SectionLabel: "Related",
            Label: "Contacts",
            TargetEntity: "contact",
            DefaultViewId: viewId);

        FormXmlEditor.AddSubgrid(formXml, request, 1033);

        // Confirm the subgrid cell exists before removal
        formXml.Descendants("control")
            .Where(c => (string?)c.Attribute("classid") == ClassIdResolver.SubgridClassId)
            .Should().HaveCount(1);

        // Act
        var result = FormXmlEditor.RemoveSubgrid(formXml, "Contacts", 1033);

        // Assert — the subgrid control cell must be gone
        result.Descendants("control")
            .Where(c => (string?)c.Attribute("classid") == ClassIdResolver.SubgridClassId)
            .Should().BeEmpty();
    }

    // ── Data-loss regression tests (Gemini review #1174) ───────────────────────

    /// <summary>
    /// Builds a section ("Details") whose single row contains two field cells,
    /// modelling a multi-column section layout that set-xml or a pre-existing
    /// form can produce.
    /// </summary>
    private static XDocument BuildFormWithTwoCellRow()
    {
        const string classId = "{4273EDBD-AC1D-40d3-9FB2-095C621B552D}";
        var doc = BuildFormXml(sectionLabel: "Details");
        var rows = doc.Descendants("section").Single().Element("rows")!;
        rows.Add(new XElement("row",
            new XElement("cell",
                new XAttribute("id", NewBraceGuid()),
                new XElement("control",
                    new XAttribute("id", "field_a"),
                    new XAttribute("classid", classId),
                    new XAttribute("datafieldname", "field_a"))),
            new XElement("cell",
                new XAttribute("id", NewBraceGuid()),
                new XElement("control",
                    new XAttribute("id", "field_b"),
                    new XAttribute("classid", classId),
                    new XAttribute("datafieldname", "field_b")))));
        return doc;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RemoveField_MultiCellRow_PreservesSiblingCell()
    {
        // AC-19 regression: removing one field from a two-cell row must keep the sibling.
        var formXml = BuildFormWithTwoCellRow();

        var result = FormXmlEditor.RemoveField(formXml, "field_a");

        var remaining = result.Descendants("control")
            .Select(c => (string?)c.Attribute("datafieldname"))
            .Where(n => n is not null)
            .ToList();
        remaining.Should().ContainSingle().Which.Should().Be("field_b");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RemoveSubgrid_MultiCellRow_PreservesSiblingField()
    {
        // AC-25 regression: a subgrid sharing a row with a field cell must not take
        // the field down with it.
        var formXml = BuildFormXml(sectionLabel: "Related");
        var rows = formXml.Descendants("section").Single().Element("rows")!;
        rows.Add(new XElement("row",
            new XElement("cell",
                new XAttribute("id", NewBraceGuid()),
                new XElement("control",
                    new XAttribute("id", "name"),
                    new XAttribute("classid", "{4273EDBD-AC1D-40d3-9FB2-095C621B552D}"),
                    new XAttribute("datafieldname", "name"))),
            new XElement("cell",
                new XAttribute("id", NewBraceGuid()),
                new XElement("labels", new XElement("label",
                    new XAttribute("description", "Grid"), new XAttribute("languagecode", "1033"))),
                new XElement("control",
                    new XAttribute("id", NewBraceGuid()),
                    new XAttribute("classid", ClassIdResolver.SubgridClassId)))));

        var result = FormXmlEditor.RemoveSubgrid(formXml, "Grid", 1033);

        result.Descendants("control")
            .Where(c => (string?)c.Attribute("classid") == ClassIdResolver.SubgridClassId)
            .Should().BeEmpty("the subgrid is removed");
        result.Descendants("control")
            .Where(c => (string?)c.Attribute("datafieldname") == "name")
            .Should().ContainSingle("the sibling field cell is preserved");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void UpdateTab_ColumnChange_PreservesSectionsFromAllColumns()
    {
        // AC-09 regression: increasing/decreasing tab columns must not drop sections
        // authored in columns 2 or 3.
        var formXml = BuildFormXml(tabLabel: "Main");
        var columns = formXml.Descendants("tab").Single().Element("columns")!;
        // Add a second column holding its own section.
        columns.Add(new XElement("column",
            new XAttribute("width", "50%"),
            new XElement("sections",
                new XElement("section",
                    new XAttribute("id", NewBraceGuid()),
                    new XAttribute("name", "col2section"),
                    new XElement("labels", new XElement("label",
                        new XAttribute("description", "Second Column Section"),
                        new XAttribute("languagecode", "1033"))),
                    new XElement("rows")))));

        var request = new UpdateTabRequest(
            EntityLogicalName: "account",
            FormName: "Main Form",
            TabLabel: "Main",
            Columns: 1);

        var result = FormXmlEditor.UpdateTab(formXml, request, 1033);

        var sectionLabels = result.Descendants("section")
            .Select(s => (string?)s.Element("labels")?.Element("label")?.Attribute("description"))
            .ToList();
        sectionLabels.Should().Contain("Second Column Section",
            "sections in non-first columns must survive a column-count change");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void UpdateTab_SameColumnCount_KeepsSectionsAndWidths()
    {
        var formXml = BuildFormXml(tabLabel: "Main");
        var columns = formXml.Descendants("columns").Single();
        columns.Element("column")!.SetAttributeValue("width", "67%");
        columns.Add(new XElement("column",
            new XAttribute("width", "33%"),
            new XElement("sections",
                new XElement("section",
                    new XAttribute("id", NewBraceGuid()),
                    new XAttribute("name", "col2section"),
                    new XElement("rows")))));
        var before = new XElement(columns);

        var result = FormXmlEditor.UpdateTab(formXml, new("account", "Main Form", "Main", Columns: 2), 1033);

        XNode.DeepEquals(before, result.Descendants("columns").Single()).Should().BeTrue("the tab already has two columns");
    }

    // ── Name-based lookup tests ───────────────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    public void ElementMatches_MatchesByLabel()
    {
        var element = new XElement("tab",
            new XAttribute("name", "tab_budget"),
            new XAttribute("id", $"{{{Guid.NewGuid():D}}}"),
            new XElement("labels", new XElement("label",
                new XAttribute("description", "Budget"),
                new XAttribute("languagecode", "1033"))));

        FormXmlEditor.ElementMatches(element, "budget", 1033).Should().BeTrue("case-insensitive label match");
        FormXmlEditor.ElementMatches(element, "Finance", 1033).Should().BeFalse("non-matching label returns false");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ElementMatches_MatchesByNameAttribute()
    {
        // Matching by name attribute works for both readable names (PPDS-generated)
        // and GUID-valued names (Dataverse-generated legacy forms).
        var guidName = $"{{{Guid.NewGuid():D}}}";
        var element = new XElement("tab",
            new XAttribute("name", "tab_general"),
            new XAttribute("id", guidName),
            new XElement("labels", new XElement("label",
                new XAttribute("description", "General"),
                new XAttribute("languagecode", "1033"))));

        FormXmlEditor.ElementMatches(element, "tab_general", 1033).Should().BeTrue("readable name match");
        FormXmlEditor.ElementMatches(element, "TAB_GENERAL", 1033).Should().BeTrue("name match is case-insensitive");
        FormXmlEditor.ElementMatches(element, "tab_other", 1033).Should().BeFalse("non-matching name returns false");

        // Legacy: Dataverse-generated forms have GUID-valued name attributes
        var legacyElement = new XElement("section",
            new XAttribute("name", guidName),
            new XAttribute("id", guidName),
            new XElement("labels", new XElement("label",
                new XAttribute("description", "Details"),
                new XAttribute("languagecode", "1033"))));

        FormXmlEditor.ElementMatches(legacyElement, guidName, 1033).Should().BeTrue("GUID-valued name attribute matches");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AddTab_GeneratesReadableName()
    {
        var formXml = BuildFormXml(tabLabel: "General");
        var request = new AddTabRequest(
            EntityLogicalName: "account",
            FormName: "Main Form",
            Label: "Financial Details");

        var result = FormXmlEditor.AddTab(formXml, request, 1033);

        var addedTab = result.Descendants("tab")
            .First(t => (string?)t.Element("labels")?.Element("label")?.Attribute("description") == "Financial Details");
        addedTab.Attribute("name")!.Value.Should().Be("tab_financial_details");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AddSection_GeneratesReadableName()
    {
        var formXml = BuildFormXml(tabLabel: "General", sectionLabel: "Info");
        var request = new AddSectionRequest(
            EntityLogicalName: "account",
            FormName: "Main Form",
            TabLabel: "General",
            Label: "Budget Details");

        var result = FormXmlEditor.AddSection(formXml, request, 1033);

        var addedSection = result.Descendants("section")
            .First(s => (string?)s.Element("labels")?.Element("label")?.Attribute("description") == "Budget Details");
        addedSection.Attribute("name")!.Value.Should().Be("section_budget_details");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AddSubgrid_GeneratesReadableName()
    {
        var formXml = BuildFormXml(sectionLabel: "Related");
        var request = new AddSubgridRequest(
            EntityLogicalName: "account",
            FormName: "Main Form",
            SectionLabel: "Related",
            Label: "Active Contacts",
            TargetEntity: "contact",
            DefaultViewId: Guid.NewGuid());

        var result = FormXmlEditor.AddSubgrid(formXml, request, 1033);

        var control = result.Descendants("control")
            .Single(c => (string?)c.Attribute("classid") == ClassIdResolver.SubgridClassId);
        control.Attribute("id")!.Value.Should().Be("subgrid_active_contacts");
        control.Attribute("uniqueid").Should().NotBeNull("uniqueid GUID is set for Dataverse use");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AddTab_DuplicateName_Throws()
    {
        // BuildFormXml uses a GUID-valued name (legacy); the first AddTab creates tab_financial.
        // The second AddTab with the same label must detect the collision and throw.
        var formXml = BuildFormXml(tabLabel: "General");
        FormXmlEditor.AddTab(formXml, new AddTabRequest(
            EntityLogicalName: "account", FormName: "Main Form", Label: "Financial"), 1033);

        var action = () => FormXmlEditor.AddTab(formXml, new AddTabRequest(
            EntityLogicalName: "account", FormName: "Main Form", Label: "Financial"), 1033);

        action.Should().Throw<PpdsException>()
            .Which.ErrorCode.Should().Be(FormErrorCodes.DuplicateTabName);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AddSection_DuplicateName_Throws()
    {
        var formXml = BuildFormXml(tabLabel: "General", sectionLabel: "Info");
        FormXmlEditor.AddSection(formXml, new AddSectionRequest(
            EntityLogicalName: "account", FormName: "Main Form",
            TabLabel: "General", Label: "Budget Details"), 1033);

        var action = () => FormXmlEditor.AddSection(formXml, new AddSectionRequest(
            EntityLogicalName: "account", FormName: "Main Form",
            TabLabel: "General", Label: "Budget Details"), 1033);

        action.Should().Throw<PpdsException>()
            .Which.ErrorCode.Should().Be(FormErrorCodes.DuplicateSectionName);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AddSubgrid_DuplicateName_Throws()
    {
        var formXml = BuildFormXml(sectionLabel: "Related");
        var request = new AddSubgridRequest(
            EntityLogicalName: "account", FormName: "Main Form",
            SectionLabel: "Related", Label: "Contacts",
            TargetEntity: "contact", DefaultViewId: Guid.NewGuid());
        FormXmlEditor.AddSubgrid(formXml, request, 1033);

        var action = () => FormXmlEditor.AddSubgrid(formXml, request, 1033);

        action.Should().Throw<PpdsException>()
            .Which.ErrorCode.Should().Be(FormErrorCodes.DuplicateSubgridName);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RemoveSubgrid_ByName_RemovesControl()
    {
        var formXml = BuildFormXml(sectionLabel: "Related");
        var request = new AddSubgridRequest(
            EntityLogicalName: "account", FormName: "Main Form",
            SectionLabel: "Related", Label: "Contacts",
            TargetEntity: "contact", DefaultViewId: Guid.NewGuid());
        FormXmlEditor.AddSubgrid(formXml, request, 1033);

        // Act — remove by generated control name
        var result = FormXmlEditor.RemoveSubgrid(formXml, "subgrid_contacts", 1033);

        result.Descendants("control")
            .Where(c => (string?)c.Attribute("classid") == ClassIdResolver.SubgridClassId)
            .Should().BeEmpty("subgrid removed by control name");
    }

    private static XDocument BuildFormWithTwoSubgrids(string secondName, string secondLabel)
    {
        static string Row(string name, string label) => $"<row><cell><labels><label description='{label}' languagecode='1033'/></labels>"
            + $"<control id='{name}' classid='{ClassIdResolver.SubgridClassId}'/></cell></row>";
        return XDocument.Parse("<form><tabs><tab><columns><column><sections><section><rows>"
            + Row("PrimaryContacts", "Contacts") + Row(secondName, secondLabel) + "</rows></section></sections></column></columns></tab></tabs></form>");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RemoveSubgrid_LabelOnTwoSubgrids_IsRefusedAndNamesThem()
    {
        var formXml = BuildFormWithTwoSubgrids("BillingContacts", "Contacts");

        var act = () => FormXmlEditor.RemoveSubgrid(formXml, "Contacts", 1033);

        var error = act.Should().Throw<PpdsException>().Which;
        error.ErrorCode.Should().Be("Forms.AmbiguousElement");
        error.UserMessage.Should().Contain("PrimaryContacts").And.Contain("BillingContacts");
        formXml.Descendants("control").Should().HaveCount(2);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RemoveSubgrid_NameWinsOverAnotherSubgridsLabel()
    {
        var formXml = BuildFormWithTwoSubgrids("Contacts", "People");

        FormXmlEditor.RemoveSubgrid(formXml, "Contacts", 1033);

        formXml.Descendants("control").Should().ContainSingle().Which.Attribute("id")!.Value.Should().Be("PrimaryContacts");
    }
}
