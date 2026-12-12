using PPDS.Cli.Commands.Query;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Query;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure.Output;

/// <summary>
/// #2113: the text table of <c>query sql</c>, <c>query history execute</c> and
/// <c>query fetch</c> prints every id whole, so it can be copied into the next command.
/// The table's layout does not read the terminal width, so each case is built to fill
/// an 80- and a 120-column terminal and must print the same ids whole in both.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public class QueryResultTableIdTests
{
    public static TheoryData<int, string> TerminalWidthsAndWriters()
    {
        var data = new TheoryData<int, string>();
        foreach (var width in new[] { 80, 120 })
        {
            data.Add(width, "sql");
            data.Add(width, "fetch");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(TerminalWidthsAndWriters))]
    public void IdColumnAlone_PrintsEveryIdWhole(int terminalWidth, string writer)
    {
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var result = Result(
            [new QueryColumn { LogicalName = "systemuserid", DataType = QueryColumnType.Guid }],
            ids.Select(id => Row(("systemuserid", QueryValue.Simple(id)))).ToArray());

        var output = Render(result, writer);

        foreach (var id in ids)
        {
            Assert.Contains(id.ToString(), output);
        }

        AssertNoLineWiderThanNeeded(output, terminalWidth, idColumns: 1, textColumns: 0);
    }

    [Theory]
    [MemberData(nameof(TerminalWidthsAndWriters))]
    public void IdColumnsBesideLongTextColumns_PrintEveryIdWhole_AndShortenTheText(int terminalWidth, string writer)
    {
        // Each text value alone is as wide as the terminal, so the text columns, not the ids, give way.
        var longText = new string('x', terminalWidth);
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var ownerIds = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var result = Result(
            [
                new QueryColumn { LogicalName = "description", DataType = QueryColumnType.Memo },
                new QueryColumn { LogicalName = "accountid", DataType = QueryColumnType.Guid },
                new QueryColumn { LogicalName = "name", DataType = QueryColumnType.String },
                // An id that arrives as text (for example from the TDS endpoint) is still an id.
                new QueryColumn { LogicalName = "ownerid", Alias = "owner", DataType = QueryColumnType.String },
            ],
            Enumerable.Range(0, ids.Length).Select(i => Row(
                ("description", QueryValue.Simple(longText)),
                ("accountid", QueryValue.Simple(ids[i])),
                ("name", QueryValue.Simple(longText)),
                ("owner", QueryValue.Simple(ownerIds[i].ToString())))).ToArray());

        var output = Render(result, writer);

        foreach (var id in ids.Concat(ownerIds))
        {
            Assert.Contains(id.ToString(), output);
        }

        // Other columns keep their width and still show that they were shortened.
        Assert.DoesNotContain(longText, output);
        Assert.Contains(new string('x', 17) + "...", output);
        AssertNoLineWiderThanNeeded(output, terminalWidth, idColumns: 2, textColumns: 2);
    }

    [Theory]
    [MemberData(nameof(TerminalWidthsAndWriters))]
    public void LookupColumn_ShowsTheShortenedNameNotTheId(int terminalWidth, string writer)
    {
        // A lookup prints its record name, not its id, so the column keeps its usual width.
        var longName = new string('n', terminalWidth);
        var result = Result(
            [
                new QueryColumn { LogicalName = "parentcustomerid", DataType = QueryColumnType.Lookup },
                new QueryColumn { LogicalName = "contactid", DataType = QueryColumnType.Guid },
            ],
            [Row(
                ("parentcustomerid", QueryValue.Lookup(Guid.NewGuid(), "account", longName)),
                ("contactid", QueryValue.Simple(Guid.NewGuid())))]);

        var output = Render(result, writer);

        Assert.DoesNotContain(longName, output);
        Assert.Contains(new string('n', 17) + "...", output);
    }

    [Theory]
    [MemberData(nameof(TerminalWidthsAndWriters))]
    public void SingleColumnResult_PrintsEveryValueWhole(int terminalWidth, string writer)
    {
        var longText = new string('y', terminalWidth + 5);
        var result = Result(
            [new QueryColumn { LogicalName = "name", DataType = QueryColumnType.String }],
            [Row(("name", QueryValue.Simple(longText))), Row(("name", QueryValue.Simple("short")))]);

        var output = Render(result, writer);

        Assert.Contains(longText, output);
        Assert.DoesNotContain("...", output);
    }

    [Theory]
    [InlineData("sql")]
    [InlineData("fetch")]
    public void SingleColumnResult_OneLongValue_DoesNotWidenTheOtherLines(string writer)
    {
        var longText = new string('z', 20_000);
        var rows = new List<IReadOnlyDictionary<string, QueryValue>>
        {
            Row(("description", QueryValue.Simple(longText)))
        };
        for (var i = 0; i < 25; i++)
        {
            rows.Add(Row(("description", QueryValue.Simple("short"))));
            rows.Add(Row());
            rows.Add(Row(("description", null!)));
            rows.Add(Row(("description", QueryValue.Simple(null!))));
        }

        var result = Result(
            [new QueryColumn { LogicalName = "description", DataType = QueryColumnType.Memo }],
            rows.ToArray());

        var output = Render(result, writer);

        var lines = Lines(output);
        Assert.Contains(longText, lines);
        Assert.Equal(25, lines.Count(line => line.TrimEnd() == "short"));
        Assert.DoesNotContain("...", output);

        // Only the long value's own line is long. The header, separator and other rows keep the usual width.
        Assert.Contains(new string('-', 20), lines);
        Assert.Single(lines, line => line.Length > 40);
        AssertLengthBounded(output, longText.Length, rows.Count);
    }

    [Theory]
    [InlineData("sql")]
    [InlineData("fetch")]
    public void SingleColumnResult_PaddedIdText_IsWholeAndDoesNotWidenTheOtherLines(string writer)
    {
        var id = Guid.NewGuid();
        var padding = new string(' ', 10_000);
        var paddedId = padding + id + padding;
        var rows = new List<IReadOnlyDictionary<string, QueryValue>>
        {
            Row(("ownerid", QueryValue.Simple(paddedId)))
        };
        rows.AddRange(Enumerable.Range(0, 100).Select(_ => Row()));
        var result = Result(
            [new QueryColumn { LogicalName = "ownerid", DataType = QueryColumnType.String }],
            rows.ToArray());

        var output = Render(result, writer);

        var lines = Lines(output);
        Assert.Contains(paddedId, lines);
        Assert.Contains(new string('-', 36), lines);
        Assert.Single(lines, line => line.Length > 40);
        AssertLengthBounded(output, paddedId.Length, rows.Count);
    }

    [Theory]
    [MemberData(nameof(TerminalWidthsAndWriters))]
    public void PaddedIdTextBesideText_PrintsTheIdWhole_WithoutItsPadding(int terminalWidth, string writer)
    {
        // Guid.TryParse ignores surrounding white space of any length.
        var padding = new string(' ', 10_000);
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var result = Result(
            [
                new QueryColumn { LogicalName = "ownerid", DataType = QueryColumnType.String },
                new QueryColumn { LogicalName = "name", DataType = QueryColumnType.String },
            ],
            [
                Row(("ownerid", QueryValue.Simple(padding + ids[0] + padding)), ("name", QueryValue.Simple("first"))),
                Row(("ownerid", QueryValue.Simple(ids[1] + " ")), ("name", QueryValue.Simple("second"))),
                Row(("ownerid", QueryValue.Simple(ids[2])), ("name", QueryValue.Simple("third"))),
                Row(("name", QueryValue.Simple("fourth"))),
            ]);

        var output = Render(result, writer);

        foreach (var id in ids)
        {
            Assert.Contains($"{id} | ", output);
        }

        Assert.DoesNotContain("...", output);
        AssertNoLineWiderThanNeeded(output, terminalWidth, idColumns: 1, textColumns: 1);
    }

    [Theory]
    [MemberData(nameof(TerminalWidthsAndWriters))]
    public void IdTextPaddedInside_DoesNotWidenItsColumn(int terminalWidth, string writer)
    {
        // The "X" form also allows white space of any length between its parts.
        var paddedInside = Guid.NewGuid().ToString("X").Replace(",", "," + new string(' ', 1_000));
        Assert.True(Guid.TryParse(paddedInside, out _));
        var result = Result(
            [
                new QueryColumn { LogicalName = "ownerid", DataType = QueryColumnType.String },
                new QueryColumn { LogicalName = "name", DataType = QueryColumnType.String },
            ],
            [
                Row(("ownerid", QueryValue.Simple(paddedInside)), ("name", QueryValue.Simple("first"))),
                Row(("name", QueryValue.Simple("second"))),
            ]);

        var output = Render(result, writer);

        AssertNoLineWiderThanNeeded(output, terminalWidth, idColumns: 0, textColumns: 2);
    }

    private static string[] Lines(string output) =>
        output.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();

    private static void AssertLengthBounded(string output, int longValueLength, int rowCount)
    {
        // The long value once, then at most 40 characters for each row and each of up to 10 heading lines.
        var limit = longValueLength + ((rowCount + 10) * 40);
        Assert.True(output.Length <= limit, $"output length {output.Length}, limit {limit}");
    }

    private static void AssertNoLineWiderThanNeeded(string output, int terminalWidth, int idColumns, int textColumns)
    {
        // An id column is 36 wide (its name is shorter), a text column keeps the usual 20,
        // and columns are joined by " | ". Nothing grows to the width of the long text.
        var columns = idColumns + textColumns;
        var expected = (idColumns * 36) + (textColumns * 20) + ((columns - 1) * 3);
        var widest = output.Split('\n').Max(line => line.TrimEnd('\r').Length);
        Assert.True(expected == widest, $"widest line {widest}, expected {expected}, for a {terminalWidth}-column terminal");
    }

    private static string Render(QueryResult result, string writer)
    {
        var originalOut = Console.Out;
        var originalError = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            if (writer == "fetch")
            {
                FetchCommand.WriteTableOutput(result);
            }
            else
            {
                QueryResultFormatter.WriteTableOutput(result, verbose: false);
            }
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }

        return stdout.ToString();
    }

    private static QueryResult Result(QueryColumn[] columns, IReadOnlyDictionary<string, QueryValue>[] rows) => new()
    {
        EntityLogicalName = "account",
        Columns = columns,
        Records = rows,
        Count = rows.Length,
        MoreRecords = false
    };

    private static IReadOnlyDictionary<string, QueryValue> Row(params (string Name, QueryValue Value)[] cells) =>
        cells.ToDictionary(c => c.Name, c => c.Value);
}
