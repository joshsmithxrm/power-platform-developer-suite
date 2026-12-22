using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace PPDS.Cli.Services.Query;

/// <summary>Limits a FetchXML query that sets no limit itself.</summary>
public static partial class FetchXmlPageSize
{
    /// <summary>
    /// Returns the query with <paramref name="rows"/> as its page size, or unchanged when it has its own <c>top</c> or
    /// <c>count</c>. A page size and not a <c>top</c>, because Dataverse reports the result of a <c>top</c> as complete:
    /// nobody could tell that there are more rows.
    /// </summary>
    public static string ApplyDefault(string fetchXml, int rows)
    {
        var start = fetchXml.IndexOf("<fetch", StringComparison.OrdinalIgnoreCase);
        var end = start < 0 ? -1 : fetchXml.IndexOf('>', start);
        if (end < 0 || OwnLimit().IsMatch(fetchXml[start..end]))
        {
            return fetchXml;
        }

        return fetchXml.Insert(start + "<fetch".Length, $" count=\"{rows}\"");
    }

    /// <summary>True when the query itself says which page to read. Text that is not XML does not: Dataverse is never asked for it.</summary>
    public static bool NamesItsOwnPage(string fetchXml)
    {
        try
        {
            var fetch = XDocument.Parse(fetchXml).Root;
            return fetch?.Attribute("page") != null || fetch?.Attribute("paging-cookie") != null;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"\s(top|count)\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OwnLimit();
}
