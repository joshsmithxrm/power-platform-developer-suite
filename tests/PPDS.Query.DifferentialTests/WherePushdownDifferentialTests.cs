using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Query.Planning;
using PPDS.Dataverse.Query.Planning.Nodes;
using PPDS.Query.DifferentialTests.Harness;
using PPDS.Query.Parsing;
using PPDS.Query.Planning;
using PPDS.Query.Transpilation;
using Xunit;
using Xunit.Abstractions;

namespace PPDS.Query.DifferentialTests;

/// <summary>
/// Which rows a WHERE clause selects, on SQL Server and through the engine's plan (#1615 <c>NOT (...)</c>, #1617 an
/// expression comparison inside OR). SQL Server runs the statement itself over a table of rows covering NULL, equal and
/// unequal values. The engine plans the same statement (the plan a SELECT, UPDATE or DELETE uses): the FetchXML filter it
/// sends is run on the same server under Dataverse's operator semantics (below), and the engine's client-side filter runs
/// over the rows that come back. The two row sets must be equal.
/// </summary>
/// <remarks>
/// Dataverse's operator semantics, as the November 2026 live audit observed them (R1, R2 of the offline fake's
/// <c>FetchXmlEvaluator</c>): <c>ne</c>, <c>not-in</c>, <c>not-like</c>, <c>not-begin-with</c> and <c>not-end-with</c> are
/// true for a NULL column; every other operator except <c>null</c> is false for NULL. Names differ only in case here: the
/// client-side string comparison's handling of trailing spaces and accents is #1622, not under test.
/// </remarks>
[Collection(ReferenceServerCollection.Name)]
[Trait("Category", "SqlDifferential")]
public sealed class WherePushdownDifferentialTests(ReferenceDatabase database, ITestOutputHelper output)
{
    private const string Table = "whererows";

    /// <summary>The WHERE clauses: the audit's cases (by audit id) and further shapes of the same two rules.</summary>
    public static readonly IReadOnlyList<(string Id, string Where)> Wheres =
    [
        ("W09", "NOT (num = 5)"),
        ("W10", "NOT num = 5"),
        ("W11", "NOT (num > 5)"),
        ("W12", "NOT (num <> 5)"),
        ("W29", "NOT (name IS NULL)"),
        ("W31", "NOT (name IS NOT NULL)"),
        ("W44", "NOT (num = 5 AND name = 'dup')"),
        ("W45", "NOT (num = 5 OR num = 10)"),
        ("W46", "NOT (num IN (5, 10))"),
        ("W47", "num = 5 AND NOT (name = 'dup')"),
        ("W48", "NOT (num > 0 AND num2 > 0)"),
        ("W89", "num = num2 OR name = 'Beta'"),
        ("W90", "NOT (num = num2)"),
        ("W138", "num2 IS NULL OR num = num2"),
        ("N01", "NOT (NOT (num = 5))"),
        ("N02", "NOT (num BETWEEN 0 AND 7)"),
        ("N03", "NOT (num NOT BETWEEN 0 AND 7)"),
        ("N04", "NOT (num NOT IN (5, 10))"),
        ("N05", "NOT (num IN (5, NULL))"),
        ("N06", "NOT (num NOT IN (5, NULL))"),
        ("N07", "NOT (num = NULL)"),
        ("N08", "NOT (num >= 5)"),
        ("N09", "NOT (num <= 5)"),
        ("N10", "NOT (num < 5)"),
        ("N11", "NOT (5 = num)"),
        ("N12", "NOT (num = 5 OR (num2 = 7 AND NOT name IS NULL))"),
        ("N13", "NOT (num = num2 AND name = 'dup')"),
        ("N14", "NOT (num = num2 OR num2 IS NULL)"),
        ("N15", "NOT (num > 0 OR num = num2)"),
        ("N16", "num = 5 AND (num = num2 OR name = 'Beta')"),
        ("N17", "(num = num2 OR name = 'Beta') OR k = 3"),
        ("N18", "k > 90 OR (k < 30 AND num = num2)"),
        ("N19", "NOT (num + 1 = 6)"),
        ("N20", "NOT (name LIKE 'b%')"),
        ("N21", "NOT (name NOT LIKE 'b%')"),
        ("N22", "NOT (name LIKE '%u%')"),
        ("N23", "NOT (num !< 5)"),
        ("N24", "NOT (num !> 5)"),
        ("N25", "NOT (num = 5 AND num2 = num)"),
        ("N26", "NOT (num2 BETWEEN num AND 7)"),
    ];

    /// <summary>
    /// A NOT beside or over a condition that is not sent exactly keeps the whole WHERE clause in its previous form
    /// (review 6 of #2249); these statements are therefore not expected to match SQL Server yet (#1615, #1622).
    /// </summary>
    private static readonly HashSet<string> KeptAsBefore = ["W90", "N13", "N14", "N15", "N19", "N25", "N26"];

    public static TheoryData<string> Ids()
    {
        var data = new TheoryData<string>();
        foreach (var (id, _) in Wheres)
            if (!KeptAsBefore.Contains(id))
                data.Add(id);
        return data;
    }

    private static readonly int?[] Nums = [null, -1, 0, 5, 7, 10];
    private static readonly int?[] Num2s = [null, 0, 5, 7];
    private static readonly string?[] Names = [null, "dup", "Beta", "beta", "x", "Dup"];

    private void EnsureTable()
    {
        var sql = new StringBuilder($"IF OBJECT_ID(N'dbo.{Table}') IS NULL BEGIN CREATE TABLE dbo.{Table} (k int NOT NULL PRIMARY KEY, name nvarchar(100) NULL, num int NULL, num2 int NULL); INSERT INTO dbo.{Table} (k, name, num, num2) VALUES ");
        var k = 0;
        var rows = new List<string>();
        foreach (var num in Nums)
            foreach (var num2 in Num2s)
                foreach (var name in Names)
                    rows.Add($"({++k}, {Literal(name)}, {Literal(num)}, {Literal(num2)})");
        sql.Append(string.Join(", ", rows)).Append("; END;");
        using var command = new SqlCommand(sql.ToString(), database.Connection);
        command.ExecuteNonQuery();
    }

    private static string Literal(object? value) => value switch
    {
        null => "NULL",
        string s => "N'" + s.Replace("'", "''") + "'",
        int i => i.ToString(CultureInfo.InvariantCulture),
        _ => throw new HarnessException($"no literal for {value.GetType().Name}")
    };

    private List<int> Keys(string sql, bool sort = true)
    {
        var keys = new List<int>();
        using var command = new SqlCommand(sql, database.Connection);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            keys.Add(reader.GetInt32(0));
        if (sort)
            keys.Sort();
        return keys;
    }

    [ReferenceServerTheory]
    [MemberData(nameof(Ids))]
    public async Task Select_and_delete_select_the_rows_SQL_Server_selects(string id)
    {
        EnsureTable();
        var where = Wheres.Single(w => w.Id == id).Where;
        var reference = Keys($"SELECT k FROM dbo.{Table} WHERE {where}");

        var builder = new ExecutionPlanBuilder(new FetchXmlGeneratorService());
        var executor = new DataverseSemanticsExecutor(database.Connection);

        var select = builder.Plan(new QueryParser().ParseStatement($"SELECT k FROM {Table} WHERE {where}"), new QueryPlanOptions());
        var selected = new List<int>();
        await foreach (var row in select.RootNode.ExecuteAsync(new QueryPlanContext(executor), CancellationToken.None))
            selected.Add(Convert.ToInt32(row.Values["k"].Value, CultureInfo.InvariantCulture));
        selected.Sort();

        var delete = builder.Plan(new QueryParser().ParseStatement($"DELETE FROM {Table} WHERE {where}"), new QueryPlanOptions());
        var dml = Assert.IsType<DmlExecuteNode>(delete.RootNode);
        var targeted = new List<int>();
        await foreach (var row in dml.SourceNode!.ExecuteAsync(new QueryPlanContext(executor), CancellationToken.None))
            targeted.Add(Convert.ToInt32(row.Values[Table + "id"].Value, CultureInfo.InvariantCulture));
        targeted.Sort();

        output.WriteLine($"{id}: WHERE {where}");
        output.WriteLine($"  SQL Server: {reference.Count} rows; engine SELECT: {selected.Count}; engine DELETE targets: {targeted.Count}");
        output.WriteLine($"  sent: {string.Join(" | ", executor.SentWhere)}");

        Assert.Equal(reference, selected);
        Assert.Equal(reference, targeted);
    }

    /// <summary>
    /// A row limit over a WHERE that is filtered client-side counts the rows the filter accepts (#2249 review M2): the
    /// query's TOP, and a caller's row cap (MaxRows: --top, the extension's default top). ORDER BY k makes the first rows
    /// well defined.
    /// </summary>
    [ReferenceServerTheory]
    [InlineData("W89", 3, false)]
    [InlineData("W89", 3, true)]
    [InlineData("W138", 5, false)]
    [InlineData("W138", 5, true)]
    [InlineData("N17", 6, true)]
    public async Task Top_and_row_cap_return_the_first_rows_SQL_Server_returns(string id, int limit, bool asRowCap)
    {
        EnsureTable();
        var where = Wheres.Single(w => w.Id == id).Where;
        var reference = Keys($"SELECT TOP {limit} k FROM dbo.{Table} WHERE {where} ORDER BY k", sort: false);
        Assert.Equal(limit, reference.Count); // more rows match than the limit

        var builder = new ExecutionPlanBuilder(new FetchXmlGeneratorService());
        var executor = new DataverseSemanticsExecutor(database.Connection);
        var sql = asRowCap
            ? $"SELECT k FROM {Table} WHERE {where} ORDER BY k"
            : $"SELECT TOP {limit} k FROM {Table} WHERE {where} ORDER BY k";
        var plan = builder.Plan(new QueryParser().ParseStatement(sql), new QueryPlanOptions { MaxRows = asRowCap ? limit : null });

        var selected = new List<int>();
        await foreach (var row in plan.RootNode.ExecuteAsync(new QueryPlanContext(executor), CancellationToken.None))
            selected.Add(Convert.ToInt32(row.Values["k"].Value, CultureInfo.InvariantCulture));

        output.WriteLine($"{id}: {sql} (row cap: {asRowCap})");
        output.WriteLine($"  sent: {string.Join(" | ", executor.SentWhere)}");
        Assert.Equal(reference, selected);
    }

    /// <summary>
    /// Runs a FetchXML request on the reference server under Dataverse's operator semantics: the filter becomes a SQL WHERE
    /// clause, and every row it keeps comes back with all of the table's columns (and the primary id column). The fetch's
    /// <c>top</c> or <c>count</c> (one page; paging is not modelled) and its orders are applied as Dataverse would.
    /// </summary>
    private sealed class DataverseSemanticsExecutor(SqlConnection connection) : IQueryExecutor
    {
        public List<string> SentWhere { get; } = [];

        public Task<QueryResult> ExecuteFetchXmlAsync(string fetchXml, int? pageNumber = null, string? pagingCookie = null,
            bool includeCount = false, CancellationToken cancellationToken = default)
            => Task.FromResult(Run(fetchXml));

        public Task<QueryResult> ExecuteFetchXmlAsync(string fetchXml, int? pageNumber, string? pagingCookie, bool includeCount,
            QueryExecutionOptions? executionOptions, CancellationToken cancellationToken = default)
            => Task.FromResult(Run(fetchXml));

        public Task<QueryResult> ExecuteFetchXmlAllPagesAsync(string fetchXml, int maxRecords = 5000, CancellationToken cancellationToken = default)
            => Task.FromResult(Run(fetchXml));

        private QueryResult Run(string fetchXml)
        {
            var entity = XElement.Parse(fetchXml).Element("entity") ?? throw new HarnessException("no entity in " + fetchXml);
            if (entity.Elements("link-entity").Any())
                throw new HarnessException("link-entity is not modelled: " + fetchXml);
            var filters = entity.Elements("filter").ToList();
            var where = filters.Count == 0 ? "1 = 1" : string.Join(" AND ", filters.Select(Filter));
            var fetch = XElement.Parse(fetchXml);
            var limit = (string?)fetch.Attribute("top") ?? (string?)fetch.Attribute("count");
            var top = limit is null ? "" : $"TOP {int.Parse(limit, CultureInfo.InvariantCulture)} ";
            var orders = entity.Elements("order").Select(o =>
            {
                var column = (string?)o.Attribute("attribute") ?? throw new HarnessException("order without attribute");
                if (column is not ("k" or "name" or "num" or "num2"))
                    throw new HarnessException($"unknown order attribute {column}");
                return column + ((string?)o.Attribute("descending") == "true" ? " DESC" : "");
            }).ToList();
            var orderBy = orders.Count == 0 ? "" : " ORDER BY " + string.Join(", ", orders);
            SentWhere.Add((filters.Count == 0 ? "(no filter)" : where) + (top.Length > 0 ? $" [{top.Trim()}]" : ""));

            var records = new List<IReadOnlyDictionary<string, QueryValue>>();
            using (var command = new SqlCommand($"SELECT {top}k, name, num, num2 FROM dbo.{Table} WHERE {where}{orderBy}", connection))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    records.Add(new Dictionary<string, QueryValue>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["k"] = QueryValue.Simple(reader.GetInt32(0)),
                        [Table + "id"] = QueryValue.Simple(reader.GetInt32(0)),
                        ["name"] = QueryValue.Simple(reader.IsDBNull(1) ? null : reader.GetString(1)),
                        ["num"] = QueryValue.Simple(reader.IsDBNull(2) ? null : reader.GetInt32(2)),
                        ["num2"] = QueryValue.Simple(reader.IsDBNull(3) ? null : reader.GetInt32(3)),
                    });
                }
            }

            return new QueryResult
            {
                EntityLogicalName = Table,
                Columns = new[] { "k", Table + "id", "name", "num", "num2" }.Select(c => new QueryColumn { LogicalName = c }).ToList(),
                Records = records,
                Count = records.Count,
                MoreRecords = false,
            };
        }

        private static string Filter(XElement filter)
        {
            var type = (string?)filter.Attribute("type") ?? "and";
            var parts = filter.Elements().Select(e => e.Name.LocalName switch
            {
                "condition" => Condition(e),
                "filter" => Filter(e),
                var other => throw new HarnessException($"<{other}> in a filter is not modelled")
            }).ToList();
            if (parts.Count == 0)
                throw new HarnessException("an empty filter is not modelled (Dataverse behaviour not observed)");
            return "(" + string.Join(type == "or" ? " OR " : " AND ", parts) + ")";
        }

        private static string Condition(XElement condition)
        {
            var column = (string?)condition.Attribute("attribute") ?? throw new HarnessException("condition without attribute");
            if (column is not ("k" or "name" or "num" or "num2"))
                throw new HarnessException($"unknown attribute {column}");
            var op = (string)condition.Attribute("operator")!;
            var values = condition.Attribute("value") is { } v
                ? [Value(column, v.Value)]
                : condition.Elements("value").Select(x => Value(column, x.Value)).ToList();
            string OrNull(string sql) => $"({sql} OR {column} IS NULL)"; // R1: true for a NULL column
            return op switch
            {
                "null" => $"{column} IS NULL",
                "not-null" => $"{column} IS NOT NULL",
                "eq" => $"{column} = {values[0]}",
                "ne" => OrNull($"{column} <> {values[0]}"),
                "lt" => $"{column} < {values[0]}",
                "gt" => $"{column} > {values[0]}",
                "le" => $"{column} <= {values[0]}",
                "ge" => $"{column} >= {values[0]}",
                "in" => $"{column} IN ({string.Join(", ", values)})",
                "not-in" => OrNull($"{column} NOT IN ({string.Join(", ", values)})"),
                "between" => $"{column} BETWEEN {values[0]} AND {values[1]}",
                "not-between" => $"{column} NOT BETWEEN {values[0]} AND {values[1]}",
                "like" => $"{column} LIKE {values[0]}",
                "not-like" => OrNull($"{column} NOT LIKE {values[0]}"),
                "begins-with" => $"{column} LIKE {values[0]} + N'%'",
                "not-begin-with" => OrNull($"{column} NOT LIKE {values[0]} + N'%'"),
                "ends-with" => $"{column} LIKE N'%' + {values[0]}",
                "not-end-with" => OrNull($"{column} NOT LIKE N'%' + {values[0]}"),
                _ => throw new HarnessException($"operator {op} is not modelled")
            };
        }

        private static string Value(string column, string text)
        {
            if (column == "name")
                return "N'" + text.Replace("'", "''") + "'";
            if (!int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
                throw new HarnessException($"value '{text}' on whole-number column {column} is not modelled");
            return number.ToString(CultureInfo.InvariantCulture);
        }
    }
}
