using System.Collections.Generic;
using System.Globalization;
using System.Xml.Linq;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Services.Forms;

/// <summary>
/// Pure static XML manipulation helpers for Dataverse formxml.
/// No I/O — takes XDocument, returns XDocument.
/// </summary>
/// <remarks>
/// Emits structure conforming to the bundled Dataverse FormXml.xsd:
/// <c>form &gt; tabs &gt; tab &gt; columns &gt; column &gt; sections &gt; section &gt; rows &gt; row &gt; cell &gt; control</c>.
/// GUIDs use brace format; <c>labelid</c> is an attribute (not a child element);
/// the phone-visibility attribute is <c>availableforphone</c> (lowercase).
/// </remarks>
internal static partial class FormXmlEditor
{

    // ── Tabs ──────────────────────────────────────────────────────────────

    internal static XDocument AddTab(XDocument formXml, AddTabRequest request, int languageCode)
    {
        var form = RequireForm(formXml);
        var tabs = form.Element("tabs");
        if (tabs is null)
        {
            tabs = new XElement("tabs");
            form.Add(tabs);
        }

        var tabName = $"tab_{SanitizeName(request.Label)}";
        if (formXml.Descendants("tab").Any(t => string.Equals((string?)t.Attribute("name"), tabName, StringComparison.OrdinalIgnoreCase)))
            throw new PpdsException(FormErrorCodes.DuplicateTabName,
                $"A tab with name '{tabName}' already exists. Use a label with a distinct name.");

        var tabId = NewBraceGuid();
        var labelId = NewBraceGuid();

        var tab = new XElement("tab",
            new XAttribute("name", tabName),
            new XAttribute("id", tabId),
            new XAttribute("IsUserDefined", "0"),
            new XAttribute("locklevel", "0"),
            new XAttribute("showlabel", Bool(request.ShowLabel)),
            new XAttribute("expanded", Bool(request.Expanded)),
            new XAttribute("visible", Bool(request.Visible)),
            new XAttribute("availableforphone", Bool(request.AvailableOnPhone)),
            new XAttribute("labelid", labelId),
            Labels(request.Label, languageCode),
            BuildColumns(request.Columns));

        tabs.Add(tab);
        return formXml;
    }

    internal static XDocument UpdateTab(XDocument formXml, UpdateTabRequest request, int languageCode)
    {
        var tab = RequireTab(formXml, request.TabLabel, languageCode);

        if (request.NewLabel is not null)
            SetLabel(tab, request.NewLabel, languageCode);

        if (request.ShowLabel.HasValue)
            tab.SetAttributeValue("showlabel", Bool(request.ShowLabel.Value));
        if (request.Expanded.HasValue)
            tab.SetAttributeValue("expanded", Bool(request.Expanded.Value));
        if (request.Visible.HasValue)
            tab.SetAttributeValue("visible", Bool(request.Visible.Value));
        if (request.AvailableOnPhone.HasValue)
            tab.SetAttributeValue("availableforphone", Bool(request.AvailableOnPhone.Value));
        if (request.Columns.HasValue)
        {
            // Re-balance column widths while preserving every existing section.
            // Collect sections from ALL current columns (not just the first) and
            // move them into the first column of the new layout — otherwise a tab
            // that already had sections in columns 2/3 would silently lose them.
            // The number that the tab already has changes nothing: sections and column widths stay as they are.
            var columns = tab.Element("columns");
            if (columns is not null && columns.Elements("column").Count() != request.Columns.Value)
            {
                var preserved = columns.Descendants("section")
                    .Select(s => new XElement(s))
                    .ToList();
                var newColumns = BuildColumns(request.Columns.Value);
                if (preserved.Count > 0)
                    newColumns.Element("column")!.Element("sections")!.Add(preserved);
                columns.ReplaceWith(newColumns);
            }
        }

        return formXml;
    }

    internal static XDocument RemoveTab(XDocument formXml, string tabLabel, int languageCode)
    {
        var tab = RequireTab(formXml, tabLabel, languageCode);
        tab.Remove();
        return formXml;
    }

    // ── Sections ──────────────────────────────────────────────────────────

    // XDocument-returning form of AddSectionElement, kept for the existing editor tests' fluent style.
    internal static XDocument AddSection(XDocument formXml, AddSectionRequest request, int languageCode)
    {
        AddSectionElement(formXml, request, languageCode);
        return formXml;
    }

    /// <summary>Appends a new section to the first column of the tab and returns the section.</summary>
    internal static XElement AddSectionElement(XDocument formXml, AddSectionRequest request, int languageCode)
    {
        var tab = RequireTab(formXml, request.TabLabel, languageCode);
        var column = tab.Element("columns")?.Element("column")
            ?? throw new PpdsException(FormErrorCodes.TabNotFound,
                $"Tab '{request.TabLabel}' has no column to hold sections.");

        var sections = column.Element("sections");
        if (sections is null)
        {
            sections = new XElement("sections");
            column.Add(sections);
        }

        var sectionName = $"section_{SanitizeName(request.Label)}";
        if (formXml.Descendants("section").Any(s => string.Equals((string?)s.Attribute("name"), sectionName, StringComparison.OrdinalIgnoreCase)))
            throw new PpdsException(FormErrorCodes.DuplicateSectionName,
                $"A section with name '{sectionName}' already exists. Use a label with a distinct name.");

        var sectionId = NewBraceGuid();
        var labelId = NewBraceGuid();

        var section = new XElement("section",
            new XAttribute("name", sectionName),
            new XAttribute("id", sectionId),
            new XAttribute("IsUserDefined", "0"),
            new XAttribute("locklevel", "0"),
            new XAttribute("showlabel", Bool(request.ShowLabel)),
            new XAttribute("visible", Bool(request.Visible)),
            new XAttribute("availableforphone", Bool(request.AvailableOnPhone)),
            new XAttribute("columns", SectionColumns(request.Columns)),
            new XAttribute("labelid", labelId),
            Labels(request.Label, languageCode),
            new XElement("rows"));

        sections.Add(section);
        return section;
    }

    internal static XDocument UpdateSection(XDocument formXml, UpdateSectionRequest request, int languageCode)
    {
        var section = RequireSection(formXml, request.SectionLabel, languageCode);

        if (request.NewLabel is not null)
            SetLabel(section, request.NewLabel, languageCode);

        if (request.ShowLabel.HasValue)
            section.SetAttributeValue("showlabel", Bool(request.ShowLabel.Value));
        if (request.Visible.HasValue)
            section.SetAttributeValue("visible", Bool(request.Visible.Value));
        if (request.AvailableOnPhone.HasValue)
            section.SetAttributeValue("availableforphone", Bool(request.AvailableOnPhone.Value));
        if (request.Columns.HasValue)
            section.SetAttributeValue("columns", SectionColumns(request.Columns.Value));

        return formXml;
    }

    /// <summary>The section's <c>columns</c> value as the form designer writes it: one "1" per column.</summary>
    private static string SectionColumns(int count)
        => count is >= 1 and <= 4
            ? new string('1', count)
            : throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                $"A section has 1 to 4 columns, not {count.ToString(CultureInfo.InvariantCulture)}.");

    internal static XDocument RemoveSection(XDocument formXml, string sectionLabel, int languageCode)
    {
        var section = RequireSection(formXml, sectionLabel, languageCode);
        section.Remove();
        return formXml;
    }

    // ── Fields ────────────────────────────────────────────────────────────

    internal static bool ContainsField(XElement section, string fieldLogicalName)
        => section.Descendants("control").Any(control => !IsQuickView(control) && string.Equals(
            (string?)control.Attribute("datafieldname"), fieldLogicalName, StringComparison.OrdinalIgnoreCase));

    // A quick view form control names its lookup column in datafieldname, but it is not the field.
    private static bool IsQuickView(XElement control)
        => string.Equals((string?)control.Attribute("classid"), ClassIdResolver.QuickViewClassId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns the stored <c>datafieldname</c> spelling of a control in the section bound to the field (case-insensitive).
    /// A non-canonical spelling is preferred when the section holds several controls for the column.
    /// </summary>
    internal static string? FindStoredBinding(XElement section, string fieldLogicalName)
    {
        var matches = section.Descendants("control")
            .Where(control => !IsQuickView(control))
            .Select(control => (string?)control.Attribute("datafieldname"))
            .Where(name => string.Equals(name, fieldLogicalName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return matches.FirstOrDefault(name => !string.Equals(name, fieldLogicalName, StringComparison.Ordinal)) ?? matches.FirstOrDefault();
    }

    /// <summary>
    /// Describes the label-based locations ("Tab / Section", "Header" or "Footer") of every placement of the field
    /// outside the given section, in document order. Distinct sections that share labels collapse to one entry.
    /// </summary>
    internal static IReadOnlyList<string> FindPlacementsOutside(XDocument formXml, XElement section, string fieldLogicalName, int languageCode)
    {
        var result = new List<string>();
        foreach (var other in formXml.Descendants("section"))
        {
            if (ReferenceEquals(other, section) || !ContainsField(other, fieldLogicalName)) continue;
            var tab = other.Ancestors("tab").FirstOrDefault();
            var location = tab is null ? DescribeElement(other, languageCode) : $"{DescribeElement(tab, languageCode)} / {DescribeElement(other, languageCode)}";
            if (!result.Contains(location, StringComparer.Ordinal)) result.Add(location);
        }
        // Header and footer hold rows/cells directly (no sections).
        foreach (var area in formXml.Root?.Elements() ?? [])
            if ((area.Name.LocalName is "header" or "footer") && ContainsField(area, fieldLogicalName))
                result.Add(area.Name.LocalName == "header" ? "Header" : "Footer");
        return result;
    }

    /// <summary>The preferred label of a tab or section, else its <c>name</c>, else its <c>id</c>.</summary>
    private static string DescribeElement(XElement element, int languageCode)
        => GetLabel(element, languageCode)
            is { Length: > 0 } label ? label
            : (string?)element.Attribute("name") ?? (string?)element.Attribute("id") ?? "(unnamed)";

    // XDocument-returning form of AddFieldControl, kept for the existing editor tests' fluent style; production code calls
    // AddFieldControl so it can report the assigned id.
    internal static XDocument AddField(XDocument formXml, string sectionLabel, string fieldLogicalName, string classId, string displayName, int languageCode)
    {
        AddFieldControl(formXml, sectionLabel, fieldLogicalName, classId, displayName, languageCode);
        return formXml;
    }

    /// <summary>
    /// Appends a new field cell to the section and returns the control <c>id</c> it was given
    /// (see <see cref="NextFieldControlId(ISet{string}, string, IEnumerable{string}?)"/>).
    /// <paramref name="tableColumnNames"/> are the table's column logical names; a suffixed id never takes one of them.
    /// </summary>
    internal static string AddFieldControl(XDocument formXml, string sectionLabel, string fieldLogicalName, string classId, string displayName, int languageCode,
        IEnumerable<string>? tableColumnNames = null)
    {
        var section = RequireSection(formXml, sectionLabel, languageCode);
        var controlId = NextFieldControlId(UsedControlIds(formXml), fieldLogicalName, tableColumnNames);
        EnsureRows(section).Add(new XElement("row", BuildFieldCell(controlId, fieldLogicalName, classId, displayName, languageCode)));
        return controlId;
    }

    internal static XDocument RemoveField(XDocument formXml, string fieldLogicalName, XElement? section = null)
    {
        if (section is not null)
        {
            // Scoped removal: remove the field only from the identified section.
            var control = section.Descendants("control")
                .FirstOrDefault(c => !IsQuickView(c) && string.Equals(
                    (string?)c.Attribute("datafieldname"), fieldLogicalName,
                    StringComparison.OrdinalIgnoreCase));
            RemoveCellAndPruneRow(control?.Parent);
        }
        else
        {
            // Global removal: remove every occurrence of the field from the form.
            var controls = formXml.Descendants("control")
                .Where(c => string.Equals(
                    (string?)c.Attribute("datafieldname"), fieldLogicalName,
                    StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var control in controls)
                RemoveCellAndPruneRow(control.Parent);
        }

        return formXml;
    }

    // ── Sub-grids ─────────────────────────────────────────────────────────

    internal static XDocument AddSubgrid(XDocument formXml, AddSubgridRequest request, int languageCode)
    {
        var section = RequireSection(formXml, request.SectionLabel, languageCode);
        var rows = EnsureRows(section);

        var controlName = $"subgrid_{SanitizeName(request.Label)}";
        if (formXml.Descendants("control")
            .Where(c => string.Equals((string?)c.Attribute("classid"), ClassIdResolver.SubgridClassId, StringComparison.OrdinalIgnoreCase))
            .Any(c => string.Equals((string?)c.Attribute("id"), controlName, StringComparison.OrdinalIgnoreCase)))
            throw new PpdsException(FormErrorCodes.DuplicateSubgridName,
                $"A sub-grid with name '{controlName}' already exists. Use a label with a distinct name.");
        // Control ids are unique on the form: a sub-grid must not take an id another control (e.g. a field) already uses.
        // This also covers the sub-grid check above, which is kept first only for its more specific message.
        if (UsedControlIds(formXml).Contains(controlName))
            throw new PpdsException(FormErrorCodes.DuplicateSubgridName,
                $"Another control on the form already uses the id '{controlName}'. Use a label with a distinct name.");

        var cellId = NewBraceGuid();
        var uniqueId = NewBraceGuid();

        // Parameter element names must come from the schema's allowed set
        // (FormXmlControlType/parameters). There is no MaxRowsCount/HideSearchBox;
        // row count maps to RecordsPerPage and search-box visibility to EnableQuickFind.
        var parameters = new XElement("parameters",
            new XElement("ViewId", $"{{{request.DefaultViewId:D}}}"),
            new XElement("IsUserView", "false"),
            new XElement("EnableViewPicker", "false"),
            new XElement("TargetEntityType", request.TargetEntity),
            new XElement("RecordsPerPage", request.MaxRows.ToString(CultureInfo.InvariantCulture)),
            new XElement("EnableQuickFind", request.HideSearchBox ? "false" : "true"));

        if (!string.IsNullOrEmpty(request.Relationship))
            parameters.Add(new XElement("RelationshipName", request.Relationship));

        var control = new XElement("control",
            new XAttribute("id", controlName),
            new XAttribute("uniqueid", uniqueId),
            new XAttribute("classid", ClassIdResolver.SubgridClassId),
            new XAttribute("indicationOfSubgrid", "true"),
            new XAttribute("disabled", "false"),
            parameters);

        var cell = new XElement("cell",
            new XAttribute("id", cellId),
            new XAttribute("showlabel", Bool(!request.HideLabel)),
            new XAttribute("locklevel", "0"),
            new XAttribute("availableforphone", Bool(!request.HideOnPhone)),
            Labels(request.Label, languageCode),
            control);

        rows.Add(new XElement("row", cell));
        return formXml;
    }

    internal static XDocument RemoveSubgrid(XDocument formXml, string labelOrName, int languageCode)
    {
        static string ControlName(XElement cell) => (string?)cell.Element("control")!.Attribute("id") ?? string.Empty;

        var subgrids = formXml.Descendants("cell")
            .Where(cell => string.Equals((string?)cell.Element("control")?.Attribute("classid"), ClassIdResolver.SubgridClassId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        // A control name identifies one sub-grid; labels can repeat, so they only count when no name matches.
        var matches = subgrids.Where(cell => string.Equals(ControlName(cell), labelOrName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            matches = subgrids.Where(cell => LabelMatches(cell, labelOrName, languageCode)).ToList();
        if (matches.Count > 1)
            throw new PpdsException(FormErrorCodes.AmbiguousElement,
                $"More than one sub-grid matches '{labelOrName}'. Use its name. Candidates: {string.Join(", ", matches.Select(ControlName))}.");

        // Remove only this cell; drop the row only if it becomes empty so
        // sibling cells in a multi-column row are preserved.
        if (matches.Count == 1)
            RemoveCellAndPruneRow(matches[0]);
        return formXml;
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static XElement RequireForm(XDocument formXml)
        => formXml.Root
           ?? throw new PpdsException(FormErrorCodes.InvalidFormXml, "Form XML has no root element.");

    private static XElement RequireTab(XDocument formXml, string tabLabelOrId, int languageCode)
        => RequireElement(formXml, "tab", tabLabelOrId, FormErrorCodes.TabNotFound, languageCode);

    internal static XElement RequireSection(XDocument formXml, string sectionLabelOrId, int languageCode)
        => RequireElement(formXml, "section", sectionLabelOrId, FormErrorCodes.SectionNotFound, languageCode);

    private static XElement RequireElement(XDocument formXml, string kind, string selector, string notFoundCode, int languageCode)
    {
        return FindElement(formXml, kind, selector, languageCode)
            ?? throw new PpdsException(notFoundCode, $"{kind} '{selector}' not found in form XML.");
    }

    internal static XElement? FindElement(XDocument formXml, string kind, string selector, int languageCode)
    {
        if (Guid.TryParse(selector.Trim('{', '}'), out var id))
        {
            var ids = formXml.Descendants(kind).Where(e => IdMatches(e, id)).ToList();
            if (ids.Count > 0) return UniqueElement(ids, kind, selector);
        }
        var matches = formXml.Descendants(kind)
            .Where(e => LabelMatches(e, selector, languageCode) || NameAttributeMatches(e, selector))
            .ToList();
        if (matches.Count > 1)
        {
            var candidates = matches.Select(e => $"{DescribeElement(e, languageCode)} ({(string?)e.Attribute("id")})");
            throw new PpdsException(FormErrorCodes.AmbiguousElement,
                $"More than one {kind} matches '{selector}'. Use its ID. Candidates: {string.Join(", ", candidates)}.");
        }
        return matches.SingleOrDefault();
    }

    private static XElement? UniqueElement(IReadOnlyList<XElement> matches, string kind, string selector)
        => matches.Count switch
        {
            1 => matches[0],
            0 => null,
            _ => throw new PpdsException(FormErrorCodes.AmbiguousElement, $"More than one {kind} matches '{selector}'. Use its ID.")
        };

    private static bool IdMatches(XElement element, Guid id)
        => Guid.TryParse(((string?)element.Attribute("id"))?.Trim('{', '}'), out var actualId) && id == actualId;

    // Single-element compatibility predicate; FindElement applies ID precedence across the document.
    internal static bool ElementMatches(XElement element, string selector, int languageCode)
        => (Guid.TryParse(selector.Trim('{', '}'), out var id) && IdMatches(element, id))
            || LabelMatches(element, selector, languageCode) || NameAttributeMatches(element, selector);

    private static bool NameAttributeMatches(XElement element, string name)
    {
        var nameAttr = (string?)element.Attribute("name") ?? string.Empty;
        if (Guid.TryParse(name.Trim('{', '}'), out var selectorId) && Guid.TryParse(nameAttr.Trim('{', '}'), out var nameId))
            return selectorId == nameId;
        return string.Equals(nameAttr, name, StringComparison.OrdinalIgnoreCase);
    }

    private static bool LabelMatches(XElement element, string label, int languageCode)
        => string.Equals(GetLabel(element, languageCode), label, StringComparison.OrdinalIgnoreCase);

    internal static string? GetLabel(XElement element, int languageCode)
    {
        var labels = element.Element("labels");
        var preferred = labels?.Elements("label").FirstOrDefault(l => (int?)l.Attribute("languagecode") == languageCode);
        return (string?)(preferred ?? labels?.Element("label"))?.Attribute("description");
    }

    // Produces a valid identifier segment: lowercase, alphanumeric + underscores,
    // no leading/trailing underscores, truncated to maxLength chars.
    private static string SanitizeName(string label, int maxLength = 91)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var c in label.ToLowerInvariant())
        {
            if (sb.Length >= maxLength) break;
            if (char.IsLetterOrDigit(c))
                sb.Append(c);
            else if (sb.Length > 0 && sb[sb.Length - 1] != '_')
                sb.Append('_');
        }
        while (sb.Length > 0 && sb[sb.Length - 1] == '_')
            sb.Length--;
        return sb.Length > 0 ? sb.ToString() : "item";
    }

    private static void SetLabel(XElement element, string label, int languageCode)
    {
        // Create the labels/label structure if absent so a rename never silently
        // no-ops on a tab/section that lacks an authored label.
        var labels = element.Element("labels");
        if (labels is null)
        {
            labels = new XElement("labels");
            element.AddFirst(labels);
        }

        var labelElement = labels.Elements("label").FirstOrDefault(l => (int?)l.Attribute("languagecode") == languageCode);
        if (labelElement is null)
        {
            labelElement = new XElement("label", new XAttribute("languagecode", languageCode));
            labels.Add(labelElement);
        }

        labelElement.SetAttributeValue("description", label);
    }

    /// <summary>
    /// Removes <paramref name="cell"/> from its parent row, then removes the row
    /// itself only if it has no remaining cells. Preserves sibling cells in
    /// multi-column rows.
    /// </summary>
    private static void RemoveCellAndPruneRow(XElement? cell)
    {
        if (cell is null) return;
        var row = cell.Parent;
        cell.Remove();
        if (row is not null && !row.HasElements)
            row.Remove();
    }

    private static XElement EnsureRows(XElement section)
    {
        var rows = section.Element("rows");
        if (rows is null)
        {
            rows = new XElement("rows");
            section.Add(rows);
        }
        return rows;
    }

    /// <summary>
    /// Builds a <c>&lt;columns&gt;</c> element with <paramref name="count"/> columns,
    /// each carrying a percentage width that sums to 100 and an empty
    /// <c>&lt;sections&gt;</c> container.
    /// </summary>
    private static XElement BuildColumns(int count)
    {
        if (count < 1) count = 1;
        var columns = new XElement("columns");
        var baseWidth = 100 / count;
        for (var i = 0; i < count; i++)
        {
            // Give the last column the remainder so widths sum to exactly 100.
            var width = i == count - 1 ? 100 - baseWidth * (count - 1) : baseWidth;
            columns.Add(new XElement("column",
                new XAttribute("width", $"{width.ToString(CultureInfo.InvariantCulture)}%"),
                new XElement("sections")));
        }
        return columns;
    }

    private static XElement Labels(string description, int languageCode)
        => new("labels",
            new XElement("label",
                new XAttribute("description", description),
                new XAttribute("languagecode", languageCode)));

    private static XElement BuildFieldCell(string controlId, string fieldLogicalName, string classId, string displayName, int languageCode)
        => new("cell",
            new XAttribute("id", NewBraceGuid()),
            new XAttribute("showlabel", "1"),
            new XAttribute("locklevel", "0"),
            Labels(displayName, languageCode),
            new XElement("control",
                // control id is a logical-name string (xs:string), not a GUID; see NextFieldControlId.
                new XAttribute("id", controlId),
                new XAttribute("classid", classId),
                new XAttribute("datafieldname", fieldLogicalName),
                new XAttribute("disabled", "false")));

    /// <summary>
    /// The non-empty <c>id</c> values of every <c>&lt;control&gt;</c> in the document (tabs, header, footer, nested
    /// parameter lookalikes included), case-insensitive. <c>&lt;hiddencontrols&gt;/&lt;data&gt;</c> ids are not controls
    /// and are deliberately not counted, so adding a column that is only a hidden data entry keeps its bare name.
    /// </summary>
    internal static HashSet<string> UsedControlIds(XDocument formXml)
        => new(formXml.Descendants("control")
                .Select(c => (string?)c.Attribute("id")).Where(id => !string.IsNullOrEmpty(id))!,
            StringComparer.OrdinalIgnoreCase);

    /// <summary>Convenience overload over the document's current control ids. Not used by production code; kept as the
    /// readable entry point for the id-rule tests.</summary>
    internal static string NextFieldControlId(XDocument formXml, string fieldLogicalName, IEnumerable<string>? tableColumnNames = null)
        => NextFieldControlId(UsedControlIds(formXml), fieldLogicalName, tableColumnNames);

    /// <summary>
    /// Returns the control <c>id</c> for a new placement of <paramref name="fieldLogicalName"/>: the logical name
    /// when no control uses it, otherwise <c>&lt;logicalname&gt;N</c> with the smallest N ≥ 1 that is neither a used
    /// control id nor the logical name of another column of the table (<paramref name="tableColumnNames"/>), so a
    /// suffixed placement never squats on a real column's name. FormXml documents control <c>id</c> as uniquely
    /// identifying the control on the form, and the Client API names repeated column controls <c>name</c>,
    /// <c>name1</c>, <c>name2</c>… Header controls conventionally use a <c>header_</c> prefix and so do not occupy the
    /// bare name. Existing controls are never renamed. Comparison is case-insensitive; the result is deterministic.
    /// </summary>
    internal static string NextFieldControlId(ISet<string> usedControlIds, string fieldLogicalName, IEnumerable<string>? tableColumnNames = null)
    {
        // Case-insensitivity must not depend on the caller's set: a set from UsedControlIds is used as is, any other is copied.
        if (usedControlIds is not HashSet<string> { Comparer: var comparer } || !ReferenceEquals(comparer, StringComparer.OrdinalIgnoreCase))
            usedControlIds = new HashSet<string>(usedControlIds, StringComparer.OrdinalIgnoreCase);
        if (!usedControlIds.Contains(fieldLogicalName)) return fieldLogicalName;
        var columns = new HashSet<string>(tableColumnNames ?? [], StringComparer.OrdinalIgnoreCase);
        for (var n = 1; ; n++)
        {
            var candidate = fieldLogicalName + n.ToString(CultureInfo.InvariantCulture);
            if (!usedControlIds.Contains(candidate) && !columns.Contains(candidate)) return candidate;
        }
    }

    private static string Bool(bool value) => value ? "1" : "0";

    private static string NewBraceGuid() => $"{{{Guid.NewGuid():D}}}";
}
