using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using PPDS.Dataverse.Query;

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

    /// <summary>True when the query itself says how many rows to read, or which page.</summary>
    public static bool AsksForAPart(string fetchXml)
    {
        var start = fetchXml.IndexOf("<fetch", StringComparison.OrdinalIgnoreCase);
        var end = start < 0 ? -1 : fetchXml.IndexOf('>', start);
        return (end >= 0 && OwnLimit().IsMatch(fetchXml[start..end])) || NamesItsOwnPage(fetchXml);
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

    /// <summary>
    /// True when there are more rows, but pages read by their number alone could repeat rows and miss others: a distinct or
    /// grouped query, for which Dataverse sends no paging cookie, without an order (#2413).
    /// </summary>
    public static bool NeedsOrderToPage(QueryResult result)
        => result.MoreRecords
            && string.IsNullOrEmpty(result.PagingCookie)
            && !string.IsNullOrEmpty(result.ExecutedFetchXml)
            && XDocument.Parse(result.ExecutedFetchXml).Root is { } fetch
            && (IsTrue(fetch.Attribute("distinct")) || IsTrue(fetch.Attribute("aggregate")))
            && !fetch.Descendants("order").Any();

    private static bool IsTrue(XAttribute? attribute)
        => attribute?.Value.Trim() is { } value && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"\s(top|count)\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OwnLimit();
}
