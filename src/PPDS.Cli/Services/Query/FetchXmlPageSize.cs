using System.Globalization;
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

    /// <summary>
    /// Returns the query with this <c>top</c> in place of its own <c>top</c> or <c>count</c>, which Dataverse refuses next to
    /// a <c>top</c>. Text that is not XML is returned unchanged: Dataverse is never asked for it.
    /// </summary>
    public static string WithTop(string fetchXml, int top)
    {
        if (Root(fetchXml) is not { } fetch)
        {
            return fetchXml;
        }

        fetch.SetAttributeValue("count", null);
        fetch.SetAttributeValue("top", top);
        return fetch.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>
    /// The number of rows the query itself asks for with <c>top</c> or else <c>count</c>; null when it names none. A number
    /// below 1 is none: Dataverse ignores such a <c>count</c> and sends a full page.
    /// </summary>
    public static int? RequestedRows(string fetchXml)
    {
        var fetch = Root(fetchXml);
        return int.TryParse((fetch?.Attribute("top") ?? fetch?.Attribute("count"))?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rows) && rows > 0
            ? rows
            : null;
    }

    /// <summary>True when the query itself says which page to read. Text that is not XML does not: Dataverse is never asked for it.</summary>
    public static bool NamesItsOwnPage(string fetchXml)
    {
        var fetch = Root(fetchXml);
        return fetch?.Attribute("page") != null || fetch?.Attribute("paging-cookie") != null;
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

    private static XElement? Root(string fetchXml)
    {
        try
        {
            return XDocument.Parse(fetchXml).Root;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static bool IsTrue(XAttribute? attribute)
        => attribute?.Value.Trim() is { } value && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"\s(top|count)\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OwnLimit();
}
