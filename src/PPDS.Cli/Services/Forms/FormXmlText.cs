using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace PPDS.Cli.Services.Forms;

/// <summary>
/// Reads and writes a stored form so that everything an edit does not touch keeps its value (#1653).
/// </summary>
/// <remarks>
/// Values are kept, not every character: the XML declaration is left out, a CRLF is written as LF, and quotes and
/// character references are written in one style. An XML reader sees no difference in any of these. For a change of
/// single attribute values, <see cref="FormXmlEditor.PlanBindingRepair"/> keeps the text itself.
/// A document read here must not be given to <see cref="FormXmlValidator"/>: the schema refuses the line breaks of an
/// indented form inside an element that has to be empty. Validate <c>XDocument.Parse</c> of the text instead.
/// </remarks>
internal static class FormXmlText
{
    /// <summary>Reads a form to edit it. Without PreserveWhitespace, a value that consists only of spaces is lost.</summary>
    internal static XDocument ReadForEdit(string formXml) => XDocument.Parse(formXml, LoadOptions.PreserveWhitespace);

    /// <summary>
    /// The text to store. <c>XDocument.ToString</c> writes a line break as that of the computer it runs on, and a carriage
    /// return in a value as a line break; here both stay what they are.
    /// </summary>
    internal static string Write(XDocument form)
    {
        var text = new StringBuilder();
        using (var writer = XmlWriter.Create(text, new XmlWriterSettings { OmitXmlDeclaration = true, NewLineHandling = NewLineHandling.Entitize }))
            form.WriteTo(writer);
        return text.ToString();
    }
}
