using System.Globalization;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Query;
using PPDS.Dataverse.Query;

namespace PPDS.Cli.Infrastructure.Output;

/// <summary>
/// Provides shared formatting methods for query results.
/// Used by the <c>query sql</c>, <c>query fetch</c> and <c>query history execute</c> commands.
/// </summary>
public static class QueryResultFormatter
{
    /// <summary>
    /// Minimum width for table columns to ensure readability.
    /// </summary>
    private const int MinColumnWidth = 20;

    /// <summary>
    /// Length of the longest standard GUID text (format "X"). <see cref="Guid.TryParse(string, out Guid)"/>
    /// also accepts text padded to any length, inside or outside. A longer id is printed as it is
    /// and must not set a column's width.
    /// </summary>
    private const int MaxIdLength = 68;

    internal const string MoreRecordsHint = "More records available (for the next page, use --page with the next page number, and --paging-cookie if a cookie is shown)";

    internal const string AddOrderHint =
        "More records available. Before you use --page, add <order attribute=\"...\" /> to the FetchXML for each column (<order alias=\"...\" /> in a grouped query): without an order, rows can come twice or be missing.";

    /// <summary>The way to read the rows that follow a FetchXML result.</summary>
    internal static string PagingHint(QueryResult result)
        => FetchXmlPageSize.NeedsOrderToPage(result) ? AddOrderHint : MoreRecordsHint;

    /// <summary>
    /// Writes query results as an aligned table to stdout.
    /// Metadata (entity name, record count, timing) goes to stderr.
    /// </summary>
    /// <param name="result">The query result to display.</param>
    /// <param name="verbose">If true, displays the executed FetchXML.</param>
    /// <param name="fetchXml">The FetchXML that was executed (shown in verbose mode).</param>
    /// <param name="pagingHint">Optional custom hint for pagination continuation.</param>
    public static void WriteTableOutput(
        QueryResult result,
        bool verbose,
        string? fetchXml = null,
        string? pagingHint = null)
    {
        Console.Error.WriteLine();

        if (result.Count == 0)
        {
            Console.Error.WriteLine("No records found.");
            return;
        }

        Console.Error.WriteLine($"Entity: {result.EntityLogicalName}");
        Console.Error.WriteLine($"Records: {result.Count}");

        if (result.TotalCount.HasValue)
        {
            Console.Error.WriteLine($"Total Count: {result.TotalCount}");
        }

        if (result.MoreRecords)
        {
            Console.Error.WriteLine(pagingHint ?? PagingHint(result));
        }

        Console.Error.WriteLine($"Execution Time: {result.ExecutionTimeMs}ms");

        if (verbose && !string.IsNullOrEmpty(fetchXml))
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("Executed FetchXML:");
            Console.Error.WriteLine(fetchXml);
        }

        Console.Error.WriteLine();

        // Print table header
        var columns = result.Columns;
        var columnWidths = GetColumnWidths(result);

        // Header row
        var header = string.Join(" | ", columns.Select((c, i) =>
            c.EffectiveName.PadRight(columnWidths[i])));
        Console.WriteLine(header);
        Console.WriteLine(new string('-', header.Length));

        // Data rows
        foreach (var record in result.Records)
        {
            var row = new List<string>();
            for (var i = 0; i < columns.Count; i++)
            {
                var columnName = columns[i].EffectiveName;
                if (record.TryGetValue(columnName, out var queryValue) && queryValue != null)
                {
                    var displayValue = queryValue.FormattedValue ?? queryValue.Value?.ToString() ?? "";
                    row.Add(FormatCell(displayValue, columnWidths[i], shorten: columns.Count > 1));
                }
                else
                {
                    row.Add("".PadRight(columnWidths[i]));
                }
            }

            Console.WriteLine(string.Join(" | ", row));
        }

        if (result.MoreRecords && !string.IsNullOrEmpty(result.PagingCookie))
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("Paging cookie (for continuation):");
            Console.Error.WriteLine(result.PagingCookie);
        }
    }

    /// <summary>
    /// Writes query results as CSV to stdout, or to <paramref name="target"/>. CSV holds only rows and cannot say that more were left out. When the caller
    /// asked for a part, stderr says so; otherwise the result is refused before anything is written.
    /// </summary>
    /// <param name="result">The query result to output as CSV.</param>
    /// <param name="partRequested">Whether these are the rows, or the page, that the caller asked for.</param>
    /// <param name="pagingHint">What to say when rows were left out.</param>
    /// <param name="target">Where the rows go instead of stdout.</param>
    /// <exception cref="PpdsException"><c>Query.ResultIncomplete</c>: rows were left out that the caller did not limit.</exception>
    public static void WriteCsvOutput(QueryResult result, bool partRequested, string? pagingHint = null, TextWriter? target = null)
    {
        target ??= Console.Out;
        EnsureCsvComplete(result, partRequested, pagingHint);

        // Nothing to emit without a schema. When columns are known the header is
        // written even for zero rows, so CSV consumers still get column names
        // rather than silent zero-byte output (#1078).
        if (result.Columns.Count == 0)
        {
            return;
        }

        // Header row (emitted even when there are no records)
        var headers = result.Columns.Select(c => EscapeCsvField(c.EffectiveName));
        target.WriteLine(string.Join(",", headers));

        // Data rows
        foreach (var record in result.Records)
        {
            var values = result.Columns.Select(c =>
            {
                var key = c.EffectiveName;
                if (record.TryGetValue(key, out var qv) && qv != null)
                {
                    return EscapeCsvField(qv.FormattedValue ?? qv.Value?.ToString() ?? "");
                }
                return "";
            });
            target.WriteLine(string.Join(",", values));
        }

        if (result.MoreRecords)
        {
            Console.Error.WriteLine(pagingHint ?? PagingHint(result));
        }
    }

    /// <summary>
    /// As <see cref="WriteCsvOutput"/>, to the new file <paramref name="outputPath"/> when there is one. A result that is
    /// refused leaves no file.
    /// </summary>
    internal static async Task WriteCsvOutputAsync(
        QueryResult result, bool partRequested, string? pagingHint, string? outputPath, IOutputWriter writer, CancellationToken cancellationToken)
    {
        if (outputPath is null)
        {
            WriteCsvOutput(result, partRequested, pagingHint);
            return;
        }

        using var csv = new StringWriter();
        WriteCsvOutput(result, partRequested, pagingHint, csv);
        await OutputFile.WriteAsync(outputPath, csv.ToString(), writer, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Refuses a result that was cut without the caller having asked for that part.</summary>
    internal static void EnsureCsvComplete(QueryResult result, bool partRequested, string? pagingHint = null)
    {
        if (result.MoreRecords && !partRequested)
        {
            // Only SQL names its own hint, and only SQL can read more than one page at once.
            var higherTop = pagingHint is null ? " Dataverse sends at most 5,000 rows per request (500 for an elastic table), so a higher --top may not help." : "";
            throw new PpdsException(ErrorCodes.Query.ResultIncomplete,
                $"The query has more than the {result.Count.ToString("N0", CultureInfo.InvariantCulture)} rows that were read, so the CSV would be incomplete. " +
                $"No rows were written. {(pagingHint ?? PagingHint(result)).TrimEnd('.')}.{higherTop} To get only these rows, use --top {result.Count.ToString(CultureInfo.InvariantCulture)}.");
        }
    }

    /// <summary>
    /// Computes the width of each text table column. This is the length of the column
    /// name or <see cref="MinColumnWidth"/>, whichever is longer, widened to fit an id
    /// (a value whose text is a GUID, without surrounding white space) of up to
    /// <see cref="MaxIdLength"/> characters. Other values, including a longer id, never
    /// widen a column, so one long value does not pad every other row.
    /// </summary>
    /// <param name="result">The query result to lay out.</param>
    /// <returns>One width per column of <paramref name="result"/>.</returns>
    internal static int[] GetColumnWidths(QueryResult result)
    {
        var columns = result.Columns;
        var widths = new int[columns.Count];

        for (var i = 0; i < columns.Count; i++)
        {
            widths[i] = Math.Max(columns[i].EffectiveName.Length, MinColumnWidth);
        }

        foreach (var record in result.Records)
        {
            for (var i = 0; i < columns.Count; i++)
            {
                if (!record.TryGetValue(columns[i].EffectiveName, out var queryValue) || queryValue == null)
                {
                    continue;
                }

                var displayValue = queryValue.FormattedValue ?? queryValue.Value?.ToString() ?? "";
                var trimmed = displayValue.AsSpan().Trim();
                if (trimmed.Length > widths[i] && IsId(trimmed))
                {
                    widths[i] = trimmed.Length;
                }
            }
        }

        return widths;
    }

    /// <summary>
    /// Formats a value for a text table cell and pads it to the column width.
    /// </summary>
    /// <param name="value">The text to print.</param>
    /// <param name="width">The column width from <see cref="GetColumnWidths"/>.</param>
    /// <param name="shorten">
    /// True to fit a longer value to the width, where an id loses only its surrounding
    /// white space. An id longer than <see cref="MaxIdLength"/> is returned unchanged and
    /// makes only its own row wider. False to print every value whole, as a single-column
    /// result does.
    /// </param>
    /// <returns>The cell text.</returns>
    internal static string FormatCell(string value, int width, bool shorten)
    {
        if (!shorten || value.Length <= width)
        {
            return value.PadRight(width);
        }

        var trimmed = value.AsSpan().Trim();
        if (trimmed.Length <= width && IsId(trimmed))
        {
            return trimmed.ToString().PadRight(width);
        }

        if (trimmed.Length > MaxIdLength && Guid.TryParse(trimmed, out _))
        {
            return value;
        }

        return value[..(width - 3)] + "...";
    }

    /// <summary>
    /// Returns whether trimmed text is a GUID no longer than <see cref="MaxIdLength"/>.
    /// </summary>
    private static bool IsId(ReadOnlySpan<char> trimmed) =>
        trimmed.Length <= MaxIdLength && Guid.TryParse(trimmed, out _);

    /// <summary>
    /// Escapes a value for CSV output, quoting if necessary.
    /// </summary>
    private static string EscapeCsvField(string value)
    {
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
        {
            return $"\"{value.Replace("\"", "\"\"")}\"";
        }
        return value;
    }
}
