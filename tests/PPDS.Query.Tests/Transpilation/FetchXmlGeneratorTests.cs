using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PPDS.Query.Parsing;
using PPDS.Query.Transpilation;
using Xunit;

namespace PPDS.Query.Tests.Transpilation;

[Trait("Category", "Unit")]
public class FetchXmlGeneratorTests
{
    private readonly QueryParser _parser = new();

    private string GenerateFetchXml(string sql)
    {
        var fragment = _parser.ParseStatement(sql);
        var generator = new FetchXmlGenerator();
        return generator.Generate(fragment);
    }

    private TranspileResult GenerateWithVirtualColumns(string sql)
    {
        var fragment = _parser.ParseStatement(sql);
        var generator = new FetchXmlGenerator();
        return generator.GenerateWithVirtualColumns(fragment);
    }

    // ────────────────────────────────────────────
    //  Simple SELECT: specific attributes
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_SimpleSelectColumns_ContainsEntityAndAttributes()
    {
        var fetchXml = GenerateFetchXml("SELECT name, revenue FROM account");

        fetchXml.Should().Contain("<entity name=\"account\">");
        fetchXml.Should().Contain("<attribute name=\"name\"");
        fetchXml.Should().Contain("<attribute name=\"revenue\"");
        fetchXml.Should().Contain("</entity>");
        fetchXml.Should().Contain("</fetch>");
    }

    // ────────────────────────────────────────────
    //  Wildcard: generates all-attributes
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_SelectStar_ContainsAllAttributes()
    {
        var fetchXml = GenerateFetchXml("SELECT * FROM account");

        fetchXml.Should().Contain("<all-attributes />");
    }

    // ────────────────────────────────────────────
    //  WHERE: eq operator
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_WhereEquals_ContainsEqCondition()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT name FROM account WHERE statecode = 0");

        fetchXml.Should().Contain("operator=\"eq\"");
        fetchXml.Should().Contain("attribute=\"statecode\"");
        fetchXml.Should().Contain("value=\"0\"");
    }

    // ────────────────────────────────────────────
    //  WHERE: ne operator
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_WhereNotEquals_ContainsNeCondition()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT name FROM account WHERE statecode <> 1");

        fetchXml.Should().Contain("operator=\"ne\"");
    }

    // ────────────────────────────────────────────
    //  WHERE: gt operator
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_WhereGreaterThan_ContainsGtCondition()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT name FROM account WHERE revenue > 1000");

        fetchXml.Should().Contain("operator=\"gt\"");
        fetchXml.Should().Contain("attribute=\"revenue\"");
    }

    // ────────────────────────────────────────────
    //  WHERE: lt operator
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_WhereLessThan_ContainsLtCondition()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT name FROM account WHERE revenue < 5000");

        fetchXml.Should().Contain("operator=\"lt\"");
    }

    // ────────────────────────────────────────────
    //  WHERE: LIKE with begins-with pattern
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_WhereLikeBeginsWith_ContainsBeginsWithOperator()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT name FROM account WHERE name LIKE 'Contoso%'");

        fetchXml.Should().Contain("operator=\"begins-with\"");
        fetchXml.Should().Contain("value=\"Contoso\"");
    }

    // ────────────────────────────────────────────
    //  WHERE: LIKE with ends-with pattern
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_WhereLikeEndsWith_ContainsEndsWithOperator()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT name FROM account WHERE name LIKE '%Inc'");

        fetchXml.Should().Contain("operator=\"ends-with\"");
        fetchXml.Should().Contain("value=\"Inc\"");
    }

    // ────────────────────────────────────────────
    //  WHERE: LIKE with contains pattern
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_WhereLikeContains_ContainsLikeOperator()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT name FROM account WHERE name LIKE '%fabrikam%'");

        fetchXml.Should().Contain("operator=\"like\"");
    }

    // ────────────────────────────────────────────
    //  WHERE: IN operator
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_WhereIn_ContainsInCondition()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT name FROM account WHERE statecode IN (0, 1)");

        fetchXml.Should().Contain("operator=\"in\"");
        fetchXml.Should().Contain("<value>0</value>");
        fetchXml.Should().Contain("<value>1</value>");
    }

    // ────────────────────────────────────────────
    //  WHERE: IS NULL
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_WhereIsNull_ContainsNullOperator()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT name FROM account WHERE revenue IS NULL");

        fetchXml.Should().Contain("operator=\"null\"");
        fetchXml.Should().Contain("attribute=\"revenue\"");
    }

    // ────────────────────────────────────────────
    //  WHERE: IS NOT NULL
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_WhereIsNotNull_ContainsNotNullOperator()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT name FROM account WHERE revenue IS NOT NULL");

        fetchXml.Should().Contain("operator=\"not-null\"");
    }

    // ────────────────────────────────────────────
    //  WHERE: BETWEEN
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_WhereBetween_ContainsBetweenCondition()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT name FROM account WHERE revenue BETWEEN 1000 AND 5000");

        fetchXml.Should().Contain("operator=\"between\"");
        fetchXml.Should().Contain("<value>1000</value>");
        fetchXml.Should().Contain("<value>5000</value>");
    }

    [Fact]
    public void Generate_WhereExists_ThrowsNotSupportedException()
    {
        var act = () => GenerateFetchXml(
            "SELECT name FROM account WHERE EXISTS (SELECT 1 FROM contact)");

        act.Should().Throw<NotSupportedException>()
            .WithMessage("*EXISTS*");
    }

    [Fact]
    public void Generate_WhereInSubquery_ThrowsNotSupportedException()
    {
        var act = () => GenerateFetchXml(
            "SELECT name FROM account WHERE accountid IN (SELECT parentcustomerid FROM contact)");

        act.Should().Throw<NotSupportedException>()
            .WithMessage("*IN (SELECT*");
    }

    [Fact]
    public void Generate_WhereNotInSubquery_ThrowsNotSupportedException()
    {
        var act = () => GenerateFetchXml(
            "SELECT name FROM account WHERE accountid NOT IN (SELECT parentcustomerid FROM contact)");

        act.Should().Throw<NotSupportedException>()
            .WithMessage("*IN (SELECT*");
    }

    // ────────────────────────────────────────────
    //  WHERE: NOT (...) is pushed into the conditions (#1615)
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_WhereNotEquals_SendsNeGuardedByNotNull()
    {
        var fetchXml = GenerateFetchXml("SELECT name FROM account WHERE NOT (revenue = 5)");

        // T-SQL: NOT (NULL = 5) is unknown, so NULL rows are excluded; FetchXML's ne alone would include them.
        fetchXml.Should().Contain("<condition attribute=\"revenue\" operator=\"ne\" value=\"5\" />");
        fetchXml.Should().Contain("<condition attribute=\"revenue\" operator=\"not-null\" />");
        fetchXml.Should().NotContain("operator=\"eq\"");
    }

    [Fact]
    public void Generate_WhereNotAnd_SendsTheDeMorganOr()
    {
        var fetchXml = GenerateFetchXml("SELECT name FROM account WHERE NOT (revenue > 5 AND numberofemployees > 0)");

        fetchXml.Should().Contain("<filter type=\"or\">");
        fetchXml.Should().Contain("<condition attribute=\"revenue\" operator=\"le\" value=\"5\" />");
        fetchXml.Should().Contain("<condition attribute=\"numberofemployees\" operator=\"le\" value=\"0\" />");
    }

    [Fact]
    public void Generate_WhereNotIsNull_SendsNotNull()
    {
        var fetchXml = GenerateFetchXml("SELECT name FROM account WHERE NOT (revenue IS NULL)");

        fetchXml.Should().Contain("<condition attribute=\"revenue\" operator=\"not-null\" />");
        fetchXml.Should().NotContain("operator=\"null\"");
    }

    [Fact]
    public void Generate_WhereNotExists_StillThrowsNotSupportedException()
    {
        var act = () => GenerateFetchXml(
            "SELECT name FROM account WHERE NOT EXISTS (SELECT 1 FROM contact)");

        act.Should().Throw<NotSupportedException>()
            .WithMessage("*EXISTS*");
    }

    // ────────────────────────────────────────────
    //  WHERE: an OR holding a condition that cannot be sent (#1617)
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_OrWithColumnComparison_WhenCallerEvaluatesClientSide_SendsNoFilterForTheOr()
    {
        var fragment = _parser.ParseStatement(
            "SELECT name FROM account WHERE revenue = numberofemployees OR name = 'Beta'");
        var fetchXml = new FetchXmlGenerator { ClientEvaluatesUnsentConditions = true }.Generate(fragment);

        fetchXml.Should().NotContain("<filter");
        // Every column the client-side OR reads is fetched.
        fetchXml.Should().Contain("<attribute name=\"revenue\" />");
        fetchXml.Should().Contain("<attribute name=\"numberofemployees\" />");
        fetchXml.Should().Contain("<attribute name=\"name\" />");
    }

    [Fact]
    public void Generate_OrWithColumnComparison_InsideAnd_WhenCallerEvaluatesClientSide_SendsTheOtherConjunct()
    {
        var fragment = _parser.ParseStatement(
            "SELECT name FROM account WHERE statecode = 0 AND (revenue = numberofemployees OR name = 'Beta')");
        var fetchXml = new FetchXmlGenerator { ClientEvaluatesUnsentConditions = true }.Generate(fragment);

        fetchXml.Should().Contain("<condition attribute=\"statecode\" operator=\"eq\" value=\"0\" />");
        fetchXml.Should().NotContain("value=\"Beta\"");
        fetchXml.Should().NotContain("type=\"or\"");
    }

    [Fact]
    public void Generate_OrWithColumnComparison_ByDefault_SendsTheOrWithoutTheComparison()
    {
        // A caller that runs the FetchXML as it is (no client filter) gets the same FetchXML as before.
        var fetchXml = GenerateFetchXml(
            "SELECT name FROM account WHERE revenue = numberofemployees OR name = 'Beta'");

        fetchXml.Should().Contain("<filter type=\"or\">");
        fetchXml.Should().Contain("<condition attribute=\"name\" operator=\"eq\" value=\"Beta\" />");
    }

    // ────────────────────────────────────────────
    //  WHERE: NOT over a condition that cannot be sent, without a client filter (#2249 review M1)
    // ────────────────────────────────────────────

    /// <summary>
    /// A caller without a client filter (data delete/update --filter, MCP, Show FetchXML, export) gets for a NOT over a
    /// condition that cannot be sent exactly the FetchXML it got before the NOT rewrite: byte for byte, as generated by
    /// the previous release's generator. A fully sendable NOT is still pushed down.
    /// </summary>
    [Theory]
    [InlineData(
        "SELECT accountid FROM account WHERE NOT (statecode = 1 AND modifiedon = createdon)",
        "<fetch>\n  <entity name=\"account\">\n    <attribute name=\"accountid\" />\n    <attribute name=\"modifiedon\" />\n    <attribute name=\"createdon\" />\n    <filter type=\"and\">\n      <condition attribute=\"statecode\" operator=\"eq\" value=\"1\" />\n    </filter>\n  </entity>\n</fetch>")]
    [InlineData(
        "SELECT ppds_key FROM ppds_sqlp WHERE NOT ((ppds_num = 5 OR ppds_num = ppds_num2) AND ppds_name = 'Beta')",
        "<fetch>\n  <entity name=\"ppds_sqlp\">\n    <attribute name=\"ppds_key\" />\n    <attribute name=\"ppds_num\" />\n    <attribute name=\"ppds_num2\" />\n    <filter type=\"and\">\n      <filter type=\"or\">\n        <condition attribute=\"ppds_num\" operator=\"eq\" value=\"5\" />\n      </filter>\n      <condition attribute=\"ppds_name\" operator=\"eq\" value=\"Beta\" />\n    </filter>\n  </entity>\n</fetch>")]
    [InlineData(
        "SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num = 5 OR (ppds_num2 = ppds_num AND NOT ppds_name IS NULL))",
        "<fetch>\n  <entity name=\"ppds_sqlp\">\n    <attribute name=\"ppds_key\" />\n    <attribute name=\"ppds_num2\" />\n    <attribute name=\"ppds_num\" />\n    <filter type=\"or\">\n      <condition attribute=\"ppds_num\" operator=\"eq\" value=\"5\" />\n      <filter type=\"and\">\n        <filter>\n          <condition attribute=\"ppds_name\" operator=\"not-null\" />\n        </filter>\n      </filter>\n    </filter>\n  </entity>\n</fetch>")]
    public void Generate_NotOverAnUnsendableCondition_ByDefault_IsGeneratedAsBefore(string sql, string previousFetchXml)
    {
        GenerateFetchXml(sql).ReplaceLineEndings("\n").Should().Be(previousFetchXml);
    }

    /// <summary>
    /// Without a client filter, a WHERE clause that holds any condition the generator cannot send exactly is generated
    /// byte for byte as the previous release generated it, including a NOT that could be sent on its own (review 2 M1:
    /// <c>NOT (statecode = 1) AND modifiedon = createdon</c> must not become <c>statecode ne 1</c> while the comparison is
    /// dropped). Checked over every statement in <see cref="PreviousGeneratorOutput"/>.
    /// </summary>
    [Fact]
    public void Generate_ByDefault_AnyUnsendableConditionInTheWhere_GeneratesTheWholeWhereAsBefore()
    {
        var entries = PreviousGeneratorOutput.Text.ReplaceLineEndings("\n")
            .Split("### ", StringSplitOptions.RemoveEmptyEntries)
            .Select(e => (Sql: e[..e.IndexOf('\n')], Previous: e[(e.IndexOf('\n') + 1)..].TrimEnd('\n')))
            .ToList();
        entries.Should().HaveCountGreaterThan(80);

        var asBefore = 0;
        var pushed = 0;
        foreach (var (sql, previous) in entries)
        {
            var select = (SelectStatement)_parser.ParseStatement(sql);
            var querySpec = (QuerySpecification)select.QueryExpression;
            string now;
            try { now = GenerateFetchXml(sql).ReplaceLineEndings("\n"); }
            catch (Exception ex) { now = "THROWS " + ex.Message; }

            if (WherePushdown.KeepsWhereAsBefore(querySpec, noClientFilter: true))
            {
                asBefore++;
                now.Should().Be(previous, $"the WHERE of \"{sql}\" holds a condition that cannot be sent exactly, or the statement joins");
            }
            else
            {
                pushed++;
                if (now != previous)
                    sql.Should().Contain("NOT", $"only a NOT rewrite may change \"{sql}\"");
            }
        }

        asBefore.Should().BeGreaterThan(30);
        pushed.Should().BeGreaterThan(30);
    }

    /// <summary>
    /// Review 3: a NOT over a joined table's column (written on the root entity, #1614), a NOT over LIKE ... ESCAPE (ESCAPE
    /// is not sent), and an OR holding a NOT kept as before (with a nested OR holding a column comparison) are generated
    /// exactly as before, with and without a client filter.
    /// </summary>
    [Theory]
    [InlineData("SELECT a.accountid FROM account a JOIN contact c ON c.parentcustomerid = a.accountid WHERE NOT (c.statecode = 1)", false)]
    [InlineData("SELECT a.accountid FROM account a JOIN contact c ON c.parentcustomerid = a.accountid WHERE NOT (c.statecode = 1)", true)]
    [InlineData("SELECT a.accountid FROM account a JOIN contact c ON c.parentcustomerid = a.accountid WHERE NOT (a.statecode = 1) AND c.statecode = 0", true)]
    [InlineData("SELECT accountid FROM account WHERE NOT (name LIKE 'a!%%' ESCAPE '!')", false)]
    [InlineData("SELECT accountid FROM account WHERE NOT (name LIKE 'a!%%' ESCAPE '!')", true)]
    [InlineData("SELECT accountid FROM account WHERE NOT (name LIKE 'a!%%' ESCAPE '!') AND statecode = 0", true)]
    [InlineData("SELECT accountid FROM account WHERE statecode = 1 OR revenue = numberofemployees OR NOT (statuscode IN (1, 1 + 1))", true)]
    [InlineData("SELECT accountid FROM account WHERE (statecode = 1 OR revenue = numberofemployees OR NOT (name IN ('x', 'y' + 'z'))) AND statuscode = 2", true)]
    public void Generate_ShapesKeptAsBefore_AreGeneratedAsBefore(string sql, bool clientFilter)
    {
        var previous = PreviousFetchXml(sql);
        var now = new FetchXmlGenerator { ClientEvaluatesUnsentConditions = clientFilter }
            .Generate(_parser.ParseStatement(sql)).ReplaceLineEndings("\n");

        now.Should().Be(previous);
    }

    /// <summary>
    /// Review 4: a NOT over an outer table's column inside an IN or EXISTS subquery, and a statement with a JOIN, are
    /// planned exactly as before (every scan's FetchXML and every client filter), for DELETE, UPDATE and SELECT. Only the
    /// statement's own top-level single-table WHERE without a subquery gets the NOT rewrite.
    /// </summary>
    [Fact]
    public void Plan_SubqueryAndJoinStatements_ArePlannedAsBefore()
    {
        var entries = PlanEntries(PreviousGeneratorOutput.Plans);
        entries.Should().HaveCount(25);

        foreach (var (sql, previous) in entries)
        {
            var plan = new PPDS.Query.Planning.ExecutionPlanBuilder(new FetchXmlGeneratorService())
                .Plan(_parser.ParseStatement(sql), new PPDS.Dataverse.Query.Planning.QueryPlanOptions());
            var lines = new List<string>();
            Dump(plan.RootNode, lines, new HashSet<object>());
            string.Join("\n", lines).Should().Be(previous, sql);
        }
    }

    /// <summary>
    /// Review 6: an UPDATE or DELETE with no FROM clause (or a FROM that is exactly its target table, without an alias)
    /// reads its own target and gets the NOT rewrite. One whose target is not its FROM table is pinned as before in
    /// <see cref="Plan_SubqueryAndJoinStatements_ArePlannedAsBefore"/>.
    /// </summary>
    [Fact]
    public void Plan_DmlReadingItsOwnTarget_GetsTheNotRewrite()
    {
        var entries = PlanEntries(PreviousGeneratorOutput.RewrittenPlans);
        entries.Should().HaveCount(2);

        foreach (var (sql, expected) in entries)
        {
            var plan = new PPDS.Query.Planning.ExecutionPlanBuilder(new FetchXmlGeneratorService())
                .Plan(_parser.ParseStatement(sql), new PPDS.Dataverse.Query.Planning.QueryPlanOptions());
            var lines = new List<string>();
            Dump(plan.RootNode, lines, new HashSet<object>());
            string.Join("\n", lines).Should().Be(expected, sql);
            expected.Should().Contain("operator=\"ne\"");
        }
    }

    private static List<(string Sql, string Previous)> PlanEntries(string text) => text.ReplaceLineEndings("\n")
        .Split("### ", StringSplitOptions.RemoveEmptyEntries)
        .Select(e => (Sql: e[..e.IndexOf('\n')], Previous: e[(e.IndexOf('\n') + 1)..].TrimEnd('\n')))
        .ToList();

    private static void Dump(PPDS.Dataverse.Query.Planning.IQueryPlanNode node, List<string> lines, HashSet<object> seen)
    {
        if (!seen.Add(node)) return;
        if (node is PPDS.Dataverse.Query.Planning.Nodes.FetchXmlScanNode scan)
            lines.Add(scan.FetchXml.Replace("\r", "").Replace("\n", "").Replace("  ", ""));
        if (node is PPDS.Dataverse.Query.Planning.Nodes.ClientFilterNode filter)
            lines.Add("CLIENT " + filter.PredicateDescription);
        foreach (var child in node.Children) Dump(child, lines, seen);
        foreach (var property in node.GetType().GetProperties())
            if (typeof(PPDS.Dataverse.Query.Planning.IQueryPlanNode).IsAssignableFrom(property.PropertyType)
                && property.GetValue(node) is PPDS.Dataverse.Query.Planning.IQueryPlanNode inner)
                Dump(inner, lines, seen);
    }

    private static string PreviousFetchXml(string sql)
    {
        var text = PreviousGeneratorOutput.Text.ReplaceLineEndings("\n");
        var start = text.IndexOf("### " + sql + "\n", StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, $"no previous output for {sql}");
        start += 5 + sql.Length;
        var end = text.IndexOf("\n### ", start, StringComparison.Ordinal);
        return (end < 0 ? text[start..] : text[start..end]).TrimEnd('\n');
    }

    [Theory]
    [InlineData("SELECT accountid FROM account WHERE NOT (statecode = 1) AND modifiedon = createdon")]
    [InlineData("SELECT accountid FROM account WHERE (NOT (statecode = 1) AND modifiedon = createdon) OR name = 'x'")]
    public void Generate_ByDefault_SendableNotBesideADroppedComparison_IsNotPushedDown(string sql)
    {
        var fetchXml = GenerateFetchXml(sql);

        fetchXml.Should().Contain("<condition attribute=\"statecode\" operator=\"eq\" value=\"1\" />"); // as before
        fetchXml.Should().NotContain("operator=\"ne\"");
        fetchXml.Should().NotContain("operator=\"not-null\"");
    }

    [Fact]
    public void Generate_ByDefault_WhereSentExactly_PushesTheNotDown()
    {
        var fetchXml = GenerateFetchXml("SELECT accountid FROM account WHERE NOT (statecode = 1) AND statuscode = 2");

        fetchXml.Should().Contain("<condition attribute=\"statecode\" operator=\"ne\" value=\"1\" />");
        fetchXml.Should().Contain("<condition attribute=\"statecode\" operator=\"not-null\" />");
    }

    [Fact]
    public void Generate_NotOverAVariable_IsGeneratedAsBefore_EvenWithAClientFilter()
    {
        // A variable is sent as its name (#1618): negating it would select every row with a value.
        var script = (TSqlScript)_parser.Parse(
            "DECLARE @n nvarchar(10) = 'Beta'; SELECT name FROM account WHERE NOT (name = @n)");
        var select = script.Batches[0].Statements.OfType<SelectStatement>().Single();
        var fetchXml = new FetchXmlGenerator { ClientEvaluatesUnsentConditions = true }.Generate(select);

        fetchXml.Should().NotContain("operator=\"ne\"");
        fetchXml.Should().NotContain("operator=\"not-null\"");
    }

    [Fact]
    public void Generate_AggregateQuery_WithAClientFilter_SendsTheOrAsBefore()
    {
        // Dataverse aggregates the rows, so no client filter evaluates the OR over them: it is sent as before.
        var fragment = _parser.ParseStatement(
            "SELECT COUNT(*) AS n FROM account WHERE revenue = numberofemployees OR name = 'Beta'");
        var fetchXml = new FetchXmlGenerator { ClientEvaluatesUnsentConditions = true }.Generate(fragment);

        fetchXml.Should().Contain("<filter type=\"or\">");
        fetchXml.Should().Contain("<condition attribute=\"name\" operator=\"eq\" value=\"Beta\" />");
    }

    // ────────────────────────────────────────────
    //  JOIN generates link-entity
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_InnerJoin_ContainsLinkEntity()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT a.name, c.fullname FROM account a " +
            "INNER JOIN contact c ON c.parentcustomerid = a.accountid");

        fetchXml.Should().Contain("<link-entity name=\"contact\"");
        fetchXml.Should().Contain("link-type=\"inner\"");
        fetchXml.Should().Contain("from=\"parentcustomerid\"");
        fetchXml.Should().Contain("to=\"accountid\"");
    }

    [Fact]
    public void Generate_LeftJoin_ContainsOuterLinkEntity()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT a.name, c.fullname FROM account a " +
            "LEFT JOIN contact c ON c.parentcustomerid = a.accountid");

        fetchXml.Should().Contain("link-type=\"outer\"");
    }

    // ────────────────────────────────────────────
    //  TOP generates fetch/@top
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_Top_ContainsFetchTopAttribute()
    {
        var fetchXml = GenerateFetchXml("SELECT TOP 10 name FROM account");

        fetchXml.Should().Contain("top=\"10\"");
    }

    // ────────────────────────────────────────────
    //  DISTINCT generates fetch/@distinct
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_Distinct_ContainsFetchDistinctAttribute()
    {
        var fetchXml = GenerateFetchXml("SELECT DISTINCT name FROM account");

        fetchXml.Should().Contain("distinct=\"true\"");
    }

    // ────────────────────────────────────────────
    //  Aggregate: COUNT
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_CountStar_ContainsAggregateCountAttribute()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT COUNT(*) AS cnt FROM account");

        fetchXml.Should().Contain("aggregate=\"true\"");
        fetchXml.Should().Contain("aggregate=\"count\"");
        fetchXml.Should().Contain("alias=\"cnt\"");
    }

    // ────────────────────────────────────────────
    //  Aggregate: SUM with GROUP BY
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_SumWithGroupBy_ContainsAggregateAndGroupBy()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT statecode, SUM(revenue) AS total_revenue FROM account GROUP BY statecode");

        fetchXml.Should().Contain("aggregate=\"true\"");
        fetchXml.Should().Contain("aggregate=\"sum\"");
        fetchXml.Should().Contain("alias=\"total_revenue\"");
        fetchXml.Should().Contain("groupby=\"true\"");
    }

    // ────────────────────────────────────────────
    //  Aggregate: AVG
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_Avg_ContainsAggregateAvg()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT AVG(revenue) AS avg_revenue FROM account");

        fetchXml.Should().Contain("aggregate=\"avg\"");
        fetchXml.Should().Contain("alias=\"avg_revenue\"");
    }

    // ────────────────────────────────────────────
    //  ORDER BY generates order elements
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_OrderByAsc_ContainsOrderElement()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT name FROM account ORDER BY name ASC");

        fetchXml.Should().Contain("<order attribute=\"name\" descending=\"false\"");
    }

    [Fact]
    public void Generate_OrderByDesc_ContainsDescendingOrder()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT name FROM account ORDER BY name DESC");

        fetchXml.Should().Contain("<order attribute=\"name\" descending=\"true\"");
    }

    // ────────────────────────────────────────────
    //  Virtual column detection
    // ────────────────────────────────────────────

    [Fact]
    public void GenerateWithVirtualColumns_OwneridName_DetectedAsVirtual()
    {
        var result = GenerateWithVirtualColumns(
            "SELECT ownerid, owneridname FROM account");

        result.VirtualColumns.Should().ContainKey("owneridname");
        result.VirtualColumns["owneridname"].BaseColumnName.Should().Be("ownerid");
        result.VirtualColumns["owneridname"].BaseColumnExplicitlyQueried.Should().BeTrue();
    }

    [Fact]
    public void GenerateWithVirtualColumns_StatecodeName_DetectedAsVirtual()
    {
        var result = GenerateWithVirtualColumns(
            "SELECT statecodename FROM account");

        result.VirtualColumns.Should().ContainKey("statecodename");
        result.VirtualColumns["statecodename"].BaseColumnName.Should().Be("statecode");
    }

    // ────────────────────────────────────────────
    //  Entity/attribute names normalized to lowercase
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_MixedCaseNames_NormalizedToLowercase()
    {
        var fetchXml = GenerateFetchXml("SELECT Name FROM Account");

        fetchXml.Should().Contain("<entity name=\"account\">");
        fetchXml.Should().Contain("name=\"name\"");
    }

    // ────────────────────────────────────────────
    //  WHERE: AND / OR
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_WhereWithAnd_ContainsAndFilter()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT name FROM account WHERE statecode = 0 AND revenue > 1000");

        fetchXml.Should().Contain("filter type=\"and\"");
    }

    [Fact]
    public void Generate_WhereWithOr_ContainsOrFilter()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT name FROM account WHERE statecode = 0 OR statecode = 1");

        fetchXml.Should().Contain("filter type=\"or\"");
    }

    // ────────────────────────────────────────────
    //  String value XML-escaping
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_StringWithSpecialChars_EscapedInFetchXml()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT name FROM account WHERE name = 'A&B'");

        fetchXml.Should().Contain("A&amp;B");
    }

    // ────────────────────────────────────────────
    //  JOIN columns from linked entity
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_JoinWithColumns_ContainsLinkEntityAttributes()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT a.name, c.fullname FROM account a " +
            "INNER JOIN contact c ON c.parentcustomerid = a.accountid");

        fetchXml.Should().Contain("<attribute name=\"fullname\"");
    }

    // ────────────────────────────────────────────
    //  ge / le operators
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_WhereGreaterThanOrEqual_ContainsGeCondition()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT name FROM account WHERE revenue >= 1000");

        fetchXml.Should().Contain("operator=\"ge\"");
    }

    [Fact]
    public void Generate_WhereLessThanOrEqual_ContainsLeCondition()
    {
        var fetchXml = GenerateFetchXml(
            "SELECT name FROM account WHERE revenue <= 5000");

        fetchXml.Should().Contain("operator=\"le\"");
    }

    // ────────────────────────────────────────────
    //  JOIN type rejection: RIGHT and FULL OUTER
    // ────────────────────────────────────────────

    [Fact]
    public void Generate_RightJoin_ThrowsNotSupportedException()
    {
        var sql = "SELECT a.name, c.fullname FROM account a RIGHT JOIN contact c ON a.accountid = c.parentcustomerid";
        var act = () => GenerateFetchXml(sql);
        act.Should().Throw<NotSupportedException>()
            .WithMessage("*RIGHT*client-side*");
    }

    [Fact]
    public void Generate_FullOuterJoin_ThrowsNotSupportedException()
    {
        var sql = "SELECT a.name, c.fullname FROM account a FULL OUTER JOIN contact c ON a.accountid = c.parentcustomerid";
        var act = () => GenerateFetchXml(sql);
        act.Should().Throw<NotSupportedException>()
            .WithMessage("*FULL OUTER*client-side*");
    }

    // ────────────────────────────────────────────
    //  Aggregate: STDEV, STDEVP, VAR, VARP, COUNT_BIG
    // ────────────────────────────────────────────

    [Theory]
    [InlineData("STDEV", "stdev")]
    [InlineData("VARP", "varp")]
    [InlineData("COUNT_BIG", "count")]
    public void Generate_ExtendedAggregate_RecognizedAsAggregate(string sqlFunc, string _)
    {
        var fetchXml = GenerateFetchXml(
            $"SELECT {sqlFunc}(revenue) AS agg_result FROM account");

        fetchXml.Should().Contain("aggregate=\"true\"",
            because: $"{sqlFunc} should be recognized as an aggregate function");
    }
}
