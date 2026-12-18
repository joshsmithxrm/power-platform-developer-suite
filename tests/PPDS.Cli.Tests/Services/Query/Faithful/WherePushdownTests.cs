using System.Globalization;
using PPDS.Cli.Services.Query;
using PPDS.Dataverse.Query.Planning;
using PPDS.Dataverse.Query.Planning.Nodes;
using PPDS.Query.Parsing;
using PPDS.Query.Planning;
using PPDS.Query.Transpilation;
using Xunit;
using Xunit.Abstractions;
using static PPDS.Cli.Tests.Services.Query.Faithful.AuditDataset;

namespace PPDS.Cli.Tests.Services.Query.Faithful;

/// <summary>
/// <c>NOT (...)</c> in WHERE (#1615) and an expression comparison inside OR (#1617), over the audit's parent table in the
/// fake that answers FetchXML like Dataverse (<see cref="FakeDataverse"/>, <see cref="AuditDataset"/>). For each statement:
/// the rows are exactly those its T-SQL predicate is TRUE for (three-valued logic, written out below over the seeded rows
/// without PPDS), the FetchXML the engine sends is pinned, and a DELETE with the same WHERE targets exactly the same rows.
/// The audit cases (W..) also match the row count the audit computed live.
/// </summary>
[Trait("Category", "Unit")]
public class WherePushdownTests(ITestOutputHelper output)
{
    // ───────────── T-SQL three-valued logic over the seeds ─────────────

    private static bool? Not(bool? x) => x is null ? null : !x;
    private static bool? And(bool? a, bool? b) => a == false || b == false ? false : a is null || b is null ? null : true;
    private static bool? Or(bool? a, bool? b) => a == true || b == true ? true : a is null || b is null ? null : false;
    private static bool? Cmp(int? a, int? b, Func<int, int, bool> op) => a is null || b is null ? null : op(a.Value, b.Value);

    /// <summary>The organisation's collation (R4): case- and accent-insensitive, trailing spaces ignored.</summary>
    private static bool? StrEq(string? a, string b)
        => a is null ? null : string.Compare(a.TrimEnd(), b.TrimEnd(), CultureInfo.InvariantCulture, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) == 0;

    private static bool? In(int? a, params int?[] list)
        => list.Aggregate((bool?)false, (acc, v) => Or(acc, Cmp(a, v, (x, y) => x == y)));

    private static bool? NotIn(int? a, params int?[] list) => Not(In(a, list));
    private static bool? Between(int? a, int lo, int hi) => And(Cmp(a, lo, (x, y) => x >= y), Cmp(a, hi, (x, y) => x <= y));

    /// <summary>Statement id, its WHERE, the T-SQL predicate, and the audit's live row count (null: not an audit case).</summary>
    private static readonly (string Id, string Where, Func<PSeed, bool?> TSql, int? AuditCount)[] Cases =
    [
        // #1615: NOT (...) — the audit's cases.
        ("W09", "NOT (ppds_num = 5)", r => Not(Cmp(r.Num, 5, (a, b) => a == b)), 26),
        ("W10", "NOT ppds_num = 5", r => Not(Cmp(r.Num, 5, (a, b) => a == b)), 26),
        ("W11", "NOT (ppds_num > 5)", r => Not(Cmp(r.Num, 5, (a, b) => a > b)), 17),
        ("W12", "NOT (ppds_num <> 5)", r => Not(Cmp(r.Num, 5, (a, b) => a != b)), 4),
        ("W29", "NOT (ppds_name IS NULL)", r => r.Name is not null, 34),
        ("W31", "NOT (ppds_name IS NOT NULL)", r => r.Name is null, 2),
        ("W44", "NOT (ppds_num = 5 AND ppds_name = 'dup')", r => Not(And(Cmp(r.Num, 5, (a, b) => a == b), StrEq(r.Name, "dup"))), 34),
        ("W45", "NOT (ppds_num = 5 OR ppds_num = 10)", r => Not(Or(Cmp(r.Num, 5, (a, b) => a == b), Cmp(r.Num, 10, (a, b) => a == b))), 24),
        ("W46", "NOT (ppds_num IN (5, 10))", r => Not(In(r.Num, 5, 10)), 24),
        ("W47", "ppds_num = 5 AND NOT (ppds_name = 'dup')", r => And(Cmp(r.Num, 5, (a, b) => a == b), Not(StrEq(r.Name, "dup"))), 2),
        ("W48", "NOT (ppds_num > 0 AND ppds_num2 > 0)", r => Not(And(Cmp(r.Num, 0, (a, b) => a > b), Cmp(r.Num2, 0, (a, b) => a > b))), 15),
        // NOT over a column-to-column comparison (audit W90, filed under #1622's two-valued NOT).
        ("W90", "NOT (ppds_num = ppds_num2)", r => Not(Cmp(r.Num, r.Num2, (a, b) => a == b)), 20),
        // #1617: an expression comparison inside OR — the audit's cases.
        ("W89", "ppds_num = ppds_num2 OR ppds_name = 'Beta'", r => Or(Cmp(r.Num, r.Num2, (a, b) => a == b), StrEq(r.Name, "Beta")), 4),
        ("W138", "ppds_num2 IS NULL OR ppds_num = ppds_num2", r => Or(r.Num2 is null, Cmp(r.Num, r.Num2, (a, b) => a == b)), 11),
        // Further shapes of the same two rules.
        ("N01", "NOT (NOT (ppds_num = 5))", r => Cmp(r.Num, 5, (a, b) => a == b), null),
        ("N02", "NOT (ppds_num BETWEEN 0 AND 10)", r => Not(Between(r.Num, 0, 10)), null),
        ("N03", "NOT (ppds_num NOT BETWEEN 0 AND 10)", r => Between(r.Num, 0, 10), null),
        ("N04", "NOT (ppds_num NOT IN (5, 10))", r => Not(NotIn(r.Num, 5, 10)), null),
        ("N05", "NOT (ppds_num IN (5, NULL))", r => Not(In(r.Num, 5, null)), null),
        ("N06", "NOT (ppds_num NOT IN (5, NULL))", r => Not(NotIn(r.Num, 5, null)), null),
        ("N07", "NOT (ppds_num = NULL)", r => Not(Cmp(r.Num, null, (a, b) => a == b)), null),
        ("N08", "NOT (ppds_num >= 5)", r => Not(Cmp(r.Num, 5, (a, b) => a >= b)), null),
        ("N09", "NOT (ppds_num <= 5)", r => Not(Cmp(r.Num, 5, (a, b) => a <= b)), null),
        ("N10", "NOT (ppds_num < 5)", r => Not(Cmp(r.Num, 5, (a, b) => a < b)), null),
        ("N11", "NOT (5 = ppds_num)", r => Not(Cmp(5, r.Num, (a, b) => a == b)), null),
        ("N12", "NOT (ppds_num = 5 OR (ppds_num2 = 7 AND NOT ppds_name IS NULL))",
            r => Not(Or(Cmp(r.Num, 5, (a, b) => a == b), And(Cmp(r.Num2, 7, (a, b) => a == b), Not(r.Name is null)))), null),
        ("N13", "NOT (ppds_num = ppds_num2 AND ppds_name = 'dup')", r => Not(And(Cmp(r.Num, r.Num2, (a, b) => a == b), StrEq(r.Name, "dup"))), null),
        ("N14", "NOT (ppds_num = ppds_num2 OR ppds_num2 IS NULL)", r => Not(Or(Cmp(r.Num, r.Num2, (a, b) => a == b), r.Num2 is null)), null),
        ("N15", "NOT (ppds_num > 0 OR ppds_num = ppds_num2)", r => Not(Or(Cmp(r.Num, 0, (a, b) => a > b), Cmp(r.Num, r.Num2, (a, b) => a == b))), null),
        ("N16", "ppds_num = 5 AND (ppds_num = ppds_num2 OR ppds_name = 'Beta')",
            r => And(Cmp(r.Num, 5, (a, b) => a == b), Or(Cmp(r.Num, r.Num2, (a, b) => a == b), StrEq(r.Name, "Beta"))), null),
        ("N17", "(ppds_num = ppds_num2 OR ppds_name = 'Beta') OR ppds_key = 36",
            r => Or(Or(Cmp(r.Num, r.Num2, (a, b) => a == b), StrEq(r.Name, "Beta")), Cmp(r.Key, 36, (a, b) => a == b)), null),
        ("N18", "ppds_key > 30 OR (ppds_key < 3 AND ppds_num = ppds_num2)",
            r => Or(Cmp(r.Key, 30, (a, b) => a > b), And(Cmp(r.Key, 3, (a, b) => a < b), Cmp(r.Num, r.Num2, (a, b) => a == b))), null),
        ("N19", "NOT (ppds_num + 1 = 6)", r => Not(Cmp(r.Num is null ? null : r.Num + 1, 6, (a, b) => a == b)), null),
    ];

    /// <summary>
    /// A NOT beside (or over) a condition that is not sent exactly (here a column comparison, evaluated client-side): the
    /// whole WHERE clause keeps the previous form (review 6), so these still return the previous rows (#1615, #1622).
    /// </summary>
    private static readonly HashSet<string> KeptAsBefore = ["W90", "N13", "N14", "N15", "N19"];

    public static IEnumerable<object[]> Ids() => Cases.Where(c => !KeptAsBefore.Contains(c.Id)).Select(c => new object[] { c.Id });

    private static (string Id, string Where, Func<PSeed, bool?> TSql, int? AuditCount) Case(string id) => Cases.Single(c => c.Id == id);

    private static List<int> TSqlKeys(string id) => ParentSeeds().Where(r => Case(id).TSql(r) == true).Select(r => r.Key).Order().ToList();

    [Theory]
    [MemberData(nameof(Ids))]
    public async Task Select_ReturnsExactlyTheRowsTheTSqlPredicateIsTrueFor(string id)
    {
        var (_, where, _, auditCount) = Case(id);
        var expected = TSqlKeys(id);
        if (auditCount is { } count)
            Assert.Equal(count, expected.Count); // the predicate written here agrees with the audit's live expectation

        var result = await AuditDataset.Dataverse.CreateSqlQueryService()
            .ExecuteAsync(new SqlQueryRequest { Sql = $"SELECT ppds_key FROM {P} WHERE {where}" });
        var actual = result.Result.Records.Select(r => Convert.ToInt32(r["ppds_key"].Value, CultureInfo.InvariantCulture)).Order().ToList();

        output.WriteLine($"{id}: {where} -> {actual.Count} rows");
        Assert.Equal(expected, actual);
    }

    /// <summary>The filter sent to Dataverse for each statement (canonical form: names as the audit writes them).</summary>
    private static readonly Dictionary<string, string> SentFilter = new()
    {
        ["W09"] = "<filter type=\"and\"><condition attribute=\"ppds_num\" operator=\"ne\" value=\"5\" /><condition attribute=\"ppds_num\" operator=\"not-null\" /></filter>",
        ["W10"] = "<filter type=\"and\"><condition attribute=\"ppds_num\" operator=\"ne\" value=\"5\" /><condition attribute=\"ppds_num\" operator=\"not-null\" /></filter>",
        ["W11"] = "<filter><condition attribute=\"ppds_num\" operator=\"le\" value=\"5\" /></filter>",
        ["W12"] = "<filter><condition attribute=\"ppds_num\" operator=\"eq\" value=\"5\" /></filter>",
        ["W29"] = "<filter><condition attribute=\"ppds_name\" operator=\"not-null\" /></filter>",
        ["W31"] = "<filter><condition attribute=\"ppds_name\" operator=\"null\" /></filter>",
        ["W44"] = "<filter type=\"or\"><filter type=\"and\"><condition attribute=\"ppds_num\" operator=\"ne\" value=\"5\" /><condition attribute=\"ppds_num\" operator=\"not-null\" /></filter><filter type=\"and\"><condition attribute=\"ppds_name\" operator=\"ne\" value=\"dup\" /><condition attribute=\"ppds_name\" operator=\"not-null\" /></filter></filter>",
        ["W45"] = "<filter type=\"and\"><filter type=\"and\"><condition attribute=\"ppds_num\" operator=\"ne\" value=\"5\" /><condition attribute=\"ppds_num\" operator=\"not-null\" /></filter><filter type=\"and\"><condition attribute=\"ppds_num\" operator=\"ne\" value=\"10\" /><condition attribute=\"ppds_num\" operator=\"not-null\" /></filter></filter>",
        ["W46"] = "<filter type=\"and\"><condition attribute=\"ppds_num\" operator=\"not-in\"><value>5</value><value>10</value></condition><condition attribute=\"ppds_num\" operator=\"not-null\" /></filter>",
        ["W47"] = "<filter type=\"and\"><condition attribute=\"ppds_num\" operator=\"eq\" value=\"5\" /><filter type=\"and\"><condition attribute=\"ppds_name\" operator=\"ne\" value=\"dup\" /><condition attribute=\"ppds_name\" operator=\"not-null\" /></filter></filter>",
        ["W48"] = "<filter type=\"or\"><condition attribute=\"ppds_num\" operator=\"le\" value=\"0\" /><condition attribute=\"ppds_num2\" operator=\"le\" value=\"0\" /></filter>",
        ["W90"] = "<filter type=\"and\"><filter type=\"and\"><condition attribute=\"ppds_num\" operator=\"not-null\" /></filter><condition attribute=\"ppds_num2\" operator=\"not-null\" /></filter>",
        ["W89"] = "",
        ["W138"] = "",
        ["N01"] = "<filter><condition attribute=\"ppds_num\" operator=\"eq\" value=\"5\" /></filter>",
        ["N02"] = "<filter type=\"or\"><condition attribute=\"ppds_num\" operator=\"lt\" value=\"0\" /><condition attribute=\"ppds_num\" operator=\"gt\" value=\"10\" /></filter>",
        ["N03"] = "<filter><condition attribute=\"ppds_num\" operator=\"between\"><value>0</value><value>10</value></condition></filter>",
        ["N04"] = "<filter><condition attribute=\"ppds_num\" operator=\"in\"><value>5</value><value>10</value></condition></filter>",
        ["N05"] = "<filter type=\"and\"><condition attribute=\"ppds_num\" operator=\"null\" /><condition attribute=\"ppds_num\" operator=\"not-null\" /></filter>",
        ["N06"] = "<filter><condition attribute=\"ppds_num\" operator=\"in\"><value>5</value></condition></filter>",
        ["N07"] = "<filter type=\"and\"><condition attribute=\"ppds_num\" operator=\"null\" /><condition attribute=\"ppds_num\" operator=\"not-null\" /></filter>",
        ["N08"] = "<filter><condition attribute=\"ppds_num\" operator=\"lt\" value=\"5\" /></filter>",
        ["N09"] = "<filter><condition attribute=\"ppds_num\" operator=\"gt\" value=\"5\" /></filter>",
        ["N10"] = "<filter><condition attribute=\"ppds_num\" operator=\"ge\" value=\"5\" /></filter>",
        ["N11"] = "<filter type=\"and\"><condition attribute=\"ppds_num\" operator=\"ne\" value=\"5\" /><condition attribute=\"ppds_num\" operator=\"not-null\" /></filter>",
        ["N12"] = "<filter type=\"and\"><filter type=\"and\"><condition attribute=\"ppds_num\" operator=\"ne\" value=\"5\" /><condition attribute=\"ppds_num\" operator=\"not-null\" /></filter><filter type=\"or\"><filter type=\"and\"><condition attribute=\"ppds_num2\" operator=\"ne\" value=\"7\" /><condition attribute=\"ppds_num2\" operator=\"not-null\" /></filter><condition attribute=\"ppds_name\" operator=\"null\" /></filter></filter>",
        ["N13"] = "",
        ["N14"] = "<filter type=\"and\"><filter type=\"and\"><filter type=\"and\"><condition attribute=\"ppds_num\" operator=\"not-null\" /></filter><condition attribute=\"ppds_num2\" operator=\"not-null\" /></filter><condition attribute=\"ppds_num2\" operator=\"not-null\" /></filter>",
        ["N15"] = "<filter type=\"and\"><condition attribute=\"ppds_num\" operator=\"le\" value=\"0\" /><filter type=\"and\"><filter type=\"and\"><condition attribute=\"ppds_num\" operator=\"not-null\" /></filter><condition attribute=\"ppds_num2\" operator=\"not-null\" /></filter></filter>",
        ["N16"] = "<filter type=\"and\"><condition attribute=\"ppds_num\" operator=\"eq\" value=\"5\" /></filter>",
        ["N17"] = "",
        ["N18"] = "",
        ["N19"] = "",
    };

    [Theory]
    [MemberData(nameof(Ids))]
    public async Task Select_SendsThePinnedFilter(string id)
    {
        var result = await AuditDataset.Dataverse.CreateSqlQueryService()
            .ExecuteAsync(new SqlQueryRequest { Sql = $"SELECT ppds_key FROM {P} WHERE {Case(id).Where}" });
        var sent = Filter(result.TranspiledFetchXml);
        output.WriteLine($"[\"{id}\"] = \"{sent.Replace("\"", "\\\"")}\",");
        Assert.True(SentFilter.TryGetValue(id, out var pinned), $"no pinned filter for {id}");
        Assert.Equal(pinned, sent);
    }

    /// <summary>
    /// UPDATE and DELETE plan their WHERE through the SELECT planner: a DELETE with the same WHERE targets exactly the rows
    /// the T-SQL predicate is TRUE for. The plan's source rows are read; nothing is deleted.
    /// </summary>
    [Theory]
    [MemberData(nameof(Ids))]
    public async Task Delete_TargetsExactlyTheRowsTheTSqlPredicateIsTrueFor(string id)
    {
        var expected = TSqlKeys(id).Select(k => AuditDataset.Id(P, k)).Order().ToList();

        var builder = new ExecutionPlanBuilder(new FetchXmlGeneratorService());
        var statement = new QueryParser().ParseStatement($"DELETE FROM {P} WHERE {Case(id).Where}");
        var plan = builder.Plan(statement, new QueryPlanOptions());
        var dml = Assert.IsType<DmlExecuteNode>(plan.RootNode);
        Assert.NotNull(dml.SourceNode);

        var context = new QueryPlanContext(AuditDataset.Dataverse.CreateQueryExecutor());
        var ids = new List<Guid>();
        await foreach (var row in dml.SourceNode!.ExecuteAsync(context, CancellationToken.None))
            ids.Add((Guid)row.Values[P + "id"].Value!);

        Assert.Equal(expected, ids.Order().ToList());
    }

    // ───────────── Callers without a client filter (#2249 review M1) ─────────────

    /// <summary>
    /// The FetchXML the previous release generated for these statements (a NOT over a condition that cannot be sent).
    /// Callers that run the generated FetchXML without a client filter (data delete/update --filter, MCP ppds_query_sql,
    /// export, Show FetchXML) must not select a row it did not select.
    /// </summary>
    public static TheoryData<string, string> NotOverUnsendable => new()
    {
        {
            "NOT (ppds_num = 1 AND ppds_num = ppds_num2)",
            "<fetch><entity name=\"ppds_sqlp\"><attribute name=\"ppds_key\" /><attribute name=\"ppds_num\" /><attribute name=\"ppds_num2\" /><filter type=\"and\"><condition attribute=\"ppds_num\" operator=\"eq\" value=\"1\" /></filter></entity></fetch>"
        },
        {
            "NOT ((ppds_num = 5 OR ppds_num = ppds_num2) AND ppds_name = 'Beta')",
            "<fetch><entity name=\"ppds_sqlp\"><attribute name=\"ppds_key\" /><attribute name=\"ppds_num\" /><attribute name=\"ppds_num2\" /><filter type=\"and\"><filter type=\"or\"><condition attribute=\"ppds_num\" operator=\"eq\" value=\"5\" /></filter><condition attribute=\"ppds_name\" operator=\"eq\" value=\"Beta\" /></filter></entity></fetch>"
        },
        {
            "NOT (ppds_num = 5 OR (ppds_num2 = ppds_num AND NOT ppds_name IS NULL))",
            "<fetch><entity name=\"ppds_sqlp\"><attribute name=\"ppds_key\" /><attribute name=\"ppds_num2\" /><attribute name=\"ppds_num\" /><filter type=\"or\"><condition attribute=\"ppds_num\" operator=\"eq\" value=\"5\" /><filter type=\"and\"><filter><condition attribute=\"ppds_name\" operator=\"not-null\" /></filter></filter></filter></entity></fetch>"
        },
    };

    [Theory]
    [MemberData(nameof(NotOverUnsendable))]
    public async Task GeneratorWithoutClientFilter_NotOverUnsendable_SelectsNoRowThePreviousReleaseDidNot(string where, string previousFetchXml)
    {
        var statement = new QueryParser().ParseStatement($"SELECT ppds_key FROM {P} WHERE {where}");
        var fetchXml = new FetchXmlGenerator().Generate(statement);

        var executor = AuditDataset.Dataverse.CreateQueryExecutor();
        var now = await Keys(executor, fetchXml);
        var before = await Keys(executor, previousFetchXml);

        output.WriteLine($"{where}: {now.Count} rows now, {before.Count} before");
        Assert.Subset(before.ToHashSet(), now.ToHashSet());
        Assert.Equal(AuditCaseReplay.CanonicalFetchXml(previousFetchXml), AuditCaseReplay.CanonicalFetchXml(fetchXml)); // sent as before
    }

    private static async Task<List<int>> Keys(PPDS.Dataverse.Query.IQueryExecutor executor, string fetchXml)
        => (await executor.ExecuteFetchXmlAsync(fetchXml)).Records
            .Select(r => Convert.ToInt32(r["ppds_key"].Value, CultureInfo.InvariantCulture)).Order().ToList();

    // ───────────── Row limits after the client filter (#2249 review M2) ─────────────

    /// <summary>
    /// TOP over a WHERE that is filtered client-side returns the first rows the T-SQL predicate is TRUE for, and the
    /// result is complete. With prefetch (the TUI) and without.
    /// </summary>
    [Theory]
    [InlineData("W89", 3, false)]
    [InlineData("W89", 3, true)]
    [InlineData("W138", 5, false)]
    [InlineData("W138", 5, true)]
    public async Task Top_CountsTheRowsTheTSqlPredicateIsTrueFor(string id, int top, bool prefetch)
    {
        var expected = TSqlKeys(id).Take(top).ToList();
        Assert.Equal(top, expected.Count); // more rows match than the TOP

        var result = (await AuditDataset.Dataverse.CreateSqlQueryService().ExecuteAsync(new SqlQueryRequest
        {
            Sql = $"SELECT TOP {top} ppds_key FROM {P} WHERE {Case(id).Where} ORDER BY ppds_key",
            EnablePrefetch = prefetch
        })).Result;

        Assert.Equal(expected, result.Records.Select(r => Convert.ToInt32(r["ppds_key"].Value, CultureInfo.InvariantCulture)).ToList());
        Assert.False(result.MoreRecords); // TOP is satisfied: the query is complete
        Assert.Null(result.PagingCookie);
    }

    /// <summary>
    /// A caller's row cap (the extension's default top, <c>--top</c>) over a WHERE filtered client-side returns the first
    /// rows the predicate is TRUE for. No paging cookie is reported when the cap stops the read (no Dataverse continuation
    /// resumes after the last row returned), and MoreRecords is set only when one more matching row exists.
    /// </summary>
    [Theory]
    [InlineData("W89", 3)]
    [InlineData("W89", 4)] // exactly the matching rows: nothing more
    [InlineData("W89", 10)]
    [InlineData("W138", 50)]
    public async Task TopOverride_CountsTheRowsTheTSqlPredicateIsTrueFor(string id, int cap)
    {
        var all = TSqlKeys(id);

        var result = (await AuditDataset.Dataverse.CreateSqlQueryService().ExecuteAsync(new SqlQueryRequest
        {
            Sql = $"SELECT ppds_key FROM {P} WHERE {Case(id).Where} ORDER BY ppds_key",
            TopOverride = cap
        })).Result;

        Assert.Equal(all.Take(cap).ToList(), result.Records.Select(r => Convert.ToInt32(r["ppds_key"].Value, CultureInfo.InvariantCulture)).ToList());
        Assert.Equal(cap < all.Count, result.MoreRecords);
        Assert.Null(result.PagingCookie);
    }

    // ───────────── Aggregates (#2249 review S2) ─────────────

    /// <summary>
    /// An aggregated query has no client filter over the rows read (-- ppds:HASH_GROUP aggregates them client-side
    /// without the WHERE clause's client part), so an OR with a comparison that cannot be sent is sent as before: the
    /// count is the one the previous release returned (the rows the OR's sendable part selects), never every row.
    /// </summary>
    [Fact]
    public async Task HashGroupCount_OverAnOrWithAnUnsendableComparison_CountsAsBefore()
    {
        const string hint = "-- ppds:HASH_GROUP\n";
        var previous = ParentSeeds().Count(r => StrEq(r.Name, "Beta") == true);
        Assert.True(previous < ParentSeeds().Count);

        var dataverse = AuditDataset.Dataverse;
        var result = (await dataverse.CreateSqlQueryService().ExecuteAsync(new SqlQueryRequest
        {
            // COUNT(column): COUNT(*) under this hint returns 0 against this fake, a separate matter.
            Sql = $"{hint}SELECT COUNT(ppds_key) AS n FROM {P} WHERE {Case("W89").Where}"
        })).Result;

        var row = Assert.Single(result.Records);
        Assert.Equal(previous, Convert.ToInt32(row["n"].Value, CultureInfo.InvariantCulture));
        Assert.Contains("value=\"Beta\"", result.ExecutedFetchXml ?? "");
    }

    /// <summary>The entity's filter element in canonical form, or "" when no filter is sent.</summary>
    private static string Filter(string? fetchXml)
    {
        var canonical = AuditCaseReplay.CanonicalFetchXml(fetchXml);
        Assert.NotNull(canonical);
        var filter = System.Xml.Linq.XElement.Parse(canonical!).Element("entity")!.Element("filter");
        return filter?.ToString(System.Xml.Linq.SaveOptions.DisableFormatting) ?? "";
    }
}
