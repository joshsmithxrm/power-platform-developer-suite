using System.Xml.Linq;
using FluentAssertions;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Data;
using Xunit;

namespace PPDS.Cli.Tests.Services.Data;

/// <summary>
/// The truth table of <c>data schema --filter</c> (#1923): every filter either becomes exactly this FetchXML or is
/// refused, naming the part that cannot be stored.
/// </summary>
public class FilterTranspilerTests
{
    private static string C(string attribute, string op, string value) =>
        $"<condition attribute=\"{attribute}\" operator=\"{op}\" value=\"{value}\" />";

    private static string C(string attribute, string op) =>
        $"<condition attribute=\"{attribute}\" operator=\"{op}\" />";

    private static string CV(string attribute, string op, params string[] values) =>
        $"<condition attribute=\"{attribute}\" operator=\"{op}\">" +
        string.Concat(values.Select(v => $"<value>{v}</value>")) + "</condition>";

    private static string NN(string attribute) => C(attribute, "not-null");

    private static string And(params string[] parts) => $"<filter type=\"and\">{string.Concat(parts)}</filter>";

    private static string Or(params string[] parts) => $"<filter type=\"or\">{string.Concat(parts)}</filter>";

    public static TheoryData<string, string> Admitted => new()
    {
        // Comparisons
        { "statecode = 0", And(C("statecode", "eq", "0")) },
        { "statecode=0", And(C("statecode", "eq", "0")) },
        { "statecode <> 0", And(C("statecode", "ne", "0"), NN("statecode")) },
        { "statecode != 0", And(C("statecode", "ne", "0"), NN("statecode")) },
        { "revenue < 10", And(C("revenue", "lt", "10")) },
        { "revenue <= 10", And(C("revenue", "le", "10")) },
        { "revenue > 10", And(C("revenue", "gt", "10")) },
        { "revenue >= 10", And(C("revenue", "ge", "10")) },
        { "revenue > -5", And(C("revenue", "gt", "-5")) },
        { "revenue = 10.25", And(C("revenue", "eq", "10.25")) },
        { "revenue = -10.25", And(C("revenue", "eq", "-10.25")) },
        { "name = 'x'", And(C("name", "eq", "x")) },
        { "name = N'Zoë'", And(C("name", "eq", "Zoë")) },
        { "name = 'O''Brien'", And(C("name", "eq", "O'Brien")) },
        { "name = 'a AND b OR NOT c IS NULL'", And(C("name", "eq", "a AND b OR NOT c IS NULL")) },
        { "name = '<b> & \"q\" = 1 OR 1=1'", And(C("name", "eq", "&lt;b&gt; &amp; &quot;q&quot; = 1 OR 1=1")) },
        { "name = '2024 annual'", And(C("name", "eq", "2024 annual")) },
        { "[name] = 'x'", And(C("name", "eq", "x")) },
        { "NAME = 'x'", And(C("name", "eq", "x")) },
        { "\"name\" = 'x'", And(C("name", "eq", "x")) },

        // Null tests
        { "name IS NULL", And(C("name", "null")) },
        { "name IS NOT NULL", And(C("name", "not-null")) },
        { "NOT (name IS NULL)", And(C("name", "not-null")) },
        { "NOT (name IS NOT NULL)", And(C("name", "null")) },

        // IN
        { "statecode IN (0, 1)", And(CV("statecode", "in", "0", "1")) },
        { "statecode NOT IN (0, 1)", And(CV("statecode", "not-in", "0", "1"), NN("statecode")) },
        { "NOT (statecode IN (0, 1))", And(CV("statecode", "not-in", "0", "1"), NN("statecode")) },
        { "NOT (statecode NOT IN (0, 1))", And(CV("statecode", "in", "0", "1")) },
        { "name IN ('a', 'b,c')", And(CV("name", "in", "a", "b,c")) },

        // LIKE: the whole pattern is sent with like / not-like, never begins-with or ends-with
        { "name LIKE '%test%'", And(C("name", "like", "%test%")) },
        { "name LIKE 'abc%'", And(C("name", "like", "abc%")) },
        { "name LIKE '%abc'", And(C("name", "like", "%abc")) },
        { "name LIKE 'a_c'", And(C("name", "like", "a_c")) },
        { "name LIKE 'a%b_c%'", And(C("name", "like", "a%b_c%")) },
        { "name LIKE N'%ü%'", And(C("name", "like", "%ü%")) },
        { "name NOT LIKE 'abc%'", And(C("name", "not-like", "abc%"), NN("name")) },
        { "NOT (name LIKE 'a%')", And(C("name", "not-like", "a%"), NN("name")) },
        { "NOT (name NOT LIKE 'a%')", And(C("name", "like", "a%")) },

        // BETWEEN
        { "revenue BETWEEN 1 AND 10", And(CV("revenue", "between", "1", "10")) },
        { "revenue NOT BETWEEN 1 AND 10", And(CV("revenue", "not-between", "1", "10"), NN("revenue")) },
        { "NOT (revenue BETWEEN 1 AND 10)", And(CV("revenue", "not-between", "1", "10"), NN("revenue")) },
        { "NOT (revenue NOT BETWEEN 1 AND 10)", And(CV("revenue", "between", "1", "10")) },

        // Connectives and grouping
        { "a = 1 AND b = 2", And(C("a", "eq", "1"), C("b", "eq", "2")) },
        { "a = 1 OR b = 2", Or(C("a", "eq", "1"), C("b", "eq", "2")) },
        { "a = 1 AND b = 2 AND c = 3", And(C("a", "eq", "1"), C("b", "eq", "2"), C("c", "eq", "3")) },
        { "a = 1 OR b = 2 OR c = 3", Or(C("a", "eq", "1"), C("b", "eq", "2"), C("c", "eq", "3")) },
        { "a = 1 AND (b = 2 OR c = 3)", And(C("a", "eq", "1"), Or(C("b", "eq", "2"), C("c", "eq", "3"))) },
        { "a = 1 OR b = 2 AND c = 3", Or(C("a", "eq", "1"), And(C("b", "eq", "2"), C("c", "eq", "3"))) },
        {
            "(a = 1 OR b = 2) AND (c = 3 OR d = 4)",
            And(Or(C("a", "eq", "1"), C("b", "eq", "2")), Or(C("c", "eq", "3"), C("d", "eq", "4")))
        },
        { "((a = 1))", And(C("a", "eq", "1")) },
        {
            "statecode = 0 and NAME like 'a%' Or revenue Is Null",
            Or(And(C("statecode", "eq", "0"), C("name", "like", "a%")), C("revenue", "null"))
        },

        // NOT is pushed down exactly (De Morgan, negated operators)
        { "NOT (statecode = 0)", And(C("statecode", "ne", "0"), NN("statecode")) },
        { "NOT statecode = 0", And(C("statecode", "ne", "0"), NN("statecode")) },
        { "NOT (statecode <> 0)", And(C("statecode", "eq", "0")) },
        { "NOT (revenue < 10)", And(C("revenue", "ge", "10")) },
        { "NOT (revenue <= 10)", And(C("revenue", "gt", "10")) },
        { "NOT (revenue > 10)", And(C("revenue", "le", "10")) },
        { "NOT (revenue >= 10)", And(C("revenue", "lt", "10")) },
        { "NOT NOT (a = 1)", And(C("a", "eq", "1")) },
        {
            "NOT (a = 1 AND b = 2)",
            Or(And(C("a", "ne", "1"), NN("a")), And(C("b", "ne", "2"), NN("b")))
        },
        {
            "NOT (a = 1 OR b = 2)",
            And(C("a", "ne", "1"), NN("a"), C("b", "ne", "2"), NN("b"))
        },
        {
            "NOT (a = 1 AND NOT (b IS NULL))",
            Or(And(C("a", "ne", "1"), NN("a")), C("b", "null"))
        },
        {
            "statecode = 0 AND NOT (name LIKE '%x%' OR revenue IN (1, 2))",
            And(C("statecode", "eq", "0"), C("name", "not-like", "%x%"), NN("name"),
                CV("revenue", "not-in", "1", "2"), NN("revenue"))
        },

        // Dates: only a UTC date and time
        { "createdon > '2024-01-01T00:00:00Z'", And(C("createdon", "gt", "2024-01-01T00:00:00Z")) },
        { "createdon > '2024-01-01T00:00:00.1234567Z'", And(C("createdon", "gt", "2024-01-01T00:00:00.1234567Z")) },

        // Text that is not a date stays accepted, as typed, on every machine
        { "name = 'May'", And(C("name", "eq", "May")) },
        { "name = 'may'", And(C("name", "eq", "may")) },
        { "name = 'May 5th shipment'", And(C("name", "eq", "May 5th shipment")) },
        { "name = 'Order 12 March'", And(C("name", "eq", "Order 12 March")) },
        { "accountnumber = '12345'", And(C("accountnumber", "eq", "12345")) },
        { "accountnumber = '12345678'", And(C("accountnumber", "eq", "12345678")) },
        { "accountnumber = '123456789'", And(C("accountnumber", "eq", "123456789")) },
        { "name = '1.5'", And(C("name", "eq", "1.5")) },
        { "name = '1,5'", And(C("name", "eq", "1,5")) },
        { "name = '10.0.1'", And(C("name", "eq", "10.0.1")) },
        { "name = 'Mayfield 2024'", And(C("name", "eq", "Mayfield 2024")) },
        { "name = ' x '", And(C("name", "eq", " x ")) },
        {
            "createdon BETWEEN '2024-01-01T00:00:00Z' AND '2024-02-01T00:00:00.5Z'",
            And(CV("createdon", "between", "2024-01-01T00:00:00Z", "2024-02-01T00:00:00.5Z"))
        },
    };

    [Theory]
    [MemberData(nameof(Admitted))]
    public void Admitted_filter_is_stored_exactly(string filter, string expected)
    {
        var result = FilterTranspiler.TranspileToFetchXmlFilter("account", filter);

        XNode.DeepEquals(XElement.Parse(result), XElement.Parse(expected))
            .Should().BeTrue($"'{filter}' should be stored as {expected} but was {result}");
    }

    public static TheoryData<string, string> Refused => new()
    {
        // The issue's examples and their neighbours: a part the old generator dropped
        { "statecode = 0 AND UPPER(name) = 'X'", "A function call on the left of a comparison is not supported, in: UPPER(name) = 'X'" },
        { "statecode = 0 AND 1 = 0", "This literal on the left of a comparison is not supported, in: 1 = 0" },
        { "statecode = 0 OR 1 = 1", "in: 1 = 1" },
        { "statecode = 0 OR LEN(name) = 3", "A function call on the left of a comparison is not supported, in: LEN(name) = 3" },
        { "NOT (UPPER(name) = 'X')", "A function call on the left" },
        { "revenue > numberofemployees", "A comparison of a column with another column" },
        { "revenue * 2 > 100", "Arithmetic or text concatenation on the left" },
        { "name = 'a' + 'b'", "Arithmetic or text concatenation as a value" },
        { "0 = statecode", "Write the column first" },
        { "account.name = 'x'", "A qualified or special column name" },
        { "name = @p", "A variable as a value" },
        { "EXISTS (SELECT 1 FROM contact)", "EXISTS is not supported" },
        { "CASE WHEN statecode = 0 THEN 1 ELSE 0 END = 1", "CASE on the left" },
        { "revenue = CAST('1' AS int)", "CAST or CONVERT as a value" },
        { "(SELECT COUNT(*) FROM contact) > 0", "A subquery on the left" },
        { "revenue = (5)", "A parenthesised value as a value" },
        { "revenue = +5", "A signed or negated expression as a value" },
        { "CONTAINS(name, 'x')", "full-text" },
        { "name = 'x' COLLATE Latin1_General_CS_AS", "COLLATE is not supported" },
        { "name COLLATE Latin1_General_CS_AS = 'x'", "COLLATE is not supported" },
        { "statecode IS DISTINCT FROM 0", "is not supported" },

        // Null forms
        { "name = NULL", "A comparison with NULL" },
        { "name <> NULL", "A comparison with NULL" },
        { "name IN ('a', NULL)", "NULL in an IN list" },

        // IN and LIKE shapes
        { "accountid IN (SELECT accountid FROM account)", "IN with a subquery" },
        { "name LIKE '[a]%'", "A LIKE pattern with [ or ]" },
        { "name LIKE '%[%]%'", "A LIKE pattern with [ or ]" },
        { "name LIKE 'a!%%' ESCAPE '!'", "LIKE with ESCAPE" },
        { "name LIKE othercolumn", "A LIKE pattern that is not quoted text" },

        // Literal types
        { "revenue = 1e5", "A floating-point number (such as 1e5)" },
        { "revenue = $5", "A money literal (such as $5)" },
        { "name = 0x01", "A binary literal (such as 0x01)" },
        { "name = ''", "Empty text" },
        { "name = 'a\tb'", "control character" },

        // Dates without a time zone are read in the user's time zone
        { "createdon > '2024-01-01'", "A date that is not a UTC date and time" },
        { "createdon > '2024-01-01T00:00:00'", "A date that is not a UTC date and time" },
        { "createdon > '2024-01-01 00:00:00Z'", "A date that is not a UTC date and time" },
        { "createdon > '2024-01-01T00:00:00+02:00'", "A date that is not a UTC date and time" },
        { "createdon > '01/02/2024'", "A date that is not a UTC date and time" },
        { "createdon IN ('2024-01-01')", "A date that is not a UTC date and time" },
        { "createdon BETWEEN '2024-01-01' AND '2024-02-01'", "A date that is not a UTC date and time" },
        { "createdon > '2024-13-45T00:00:00Z'", "A date that is not a UTC date and time" },
        { "createdon > '2024/01/01'", "A date that is not a UTC date and time" },
        { "createdon > '2024.01.01'", "A date that is not a UTC date and time" },
        { "createdon > '20240101'", "A date that is not a UTC date and time" },
        { "createdon > 'Jan 1 2024'", "A date that is not a UTC date and time" },
        { "createdon > 'jan 1, 2024'", "A date that is not a UTC date and time" },
        { "createdon > '1 January 2024'", "A date that is not a UTC date and time" },
        { "createdon > '1 January 2024 10:00'", "A date that is not a UTC date and time" },
        { "createdon IN ('20240101', '2024-01-02T00:00:00Z')", "A date that is not a UTC date and time" },

        // Comments: the parser drops them, so their text would be ignored
        { "a = 1 -- OR b = 2", "A comment (-- or /* */) is not supported (line 1, column 7)" },
        { "a = 1 /* OR b = 2 */", "A comment (-- or /* */) is not supported (line 1, column 7)" },
        { "/* note */ a = 1", "A comment (-- or /* */) is not supported (line 1, column 1)" },

        // Operators the old generator turned into eq
        { "a !< 1", "The comparison operator" },
        { "a !> 1", "The comparison operator" },

        // Text that cannot be stored or whose meaning is not known
        { "name = ' '", "Text of spaces only" },
        { "name = '   '", "Text of spaces only" },
        { "name = 'a￾b'", "a character that XML cannot carry" },
        { "name LIKE '%￾%'", "a character that XML cannot carry" },

        // Messages that name the part exactly
        { "flag = true", "The word true as a value" },
        { "flag <> FALSE", "The word FALSE as a value" },
    };

    [Fact]
    public void Exists_refusal_quotes_the_predicate_from_its_keyword()
    {
        var act = () => FilterTranspiler.TranspileToFetchXmlFilter("account", "a = 1 AND EXISTS (SELECT 1 FROM contact)");

        act.Should().Throw<PpdsException>().Which.UserMessage
            .Should().Contain("in: EXISTS (SELECT 1 FROM contact) (line 1, column 11)");
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void Unsupported_part_is_refused_and_named(string filter, string expectedMessagePart)
    {
        var act = () => FilterTranspiler.TranspileToFetchXmlFilter("account", filter);

        var ex = act.Should().Throw<PpdsException>().Which;
        ex.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
        ex.UserMessage.Should().Contain(expectedMessagePart);
        ex.UserMessage.Should().Contain("The filter for 'account' cannot be stored exactly as FetchXML.");
        ex.UserMessage.Should().Contain("Nothing was read or written.");
    }

    [Theory]
    [InlineData("statecode = 0; DELETE FROM account")]
    [InlineData("statecode = 0 ORDER BY name")]
    [InlineData("statecode = 0 UNION SELECT 1")]
    [InlineData("statecode = 0) OR (1 = 1")]
    [InlineData("NOT VALID SQL %%% !!!")]
    [InlineData("= = =")]
    public void Text_that_is_not_one_condition_is_a_parse_error(string filter)
    {
        var act = () => FilterTranspiler.TranspileToFetchXmlFilter("account", filter);

        var ex = act.Should().Throw<PpdsException>().Which;
        ex.ErrorCode.Should().Be(ErrorCodes.Query.ParseError);
        ex.UserMessage.Should().Contain("Failed to parse the filter for 'account'");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_filter_is_refused(string filter)
    {
        var act = () => FilterTranspiler.TranspileToFetchXmlFilter("account", filter);

        act.Should().Throw<PpdsException>()
            .Which.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
    }

    [Fact]
    public void Invalid_entity_name_is_refused()
    {
        var act = () => FilterTranspiler.TranspileToFetchXmlFilter("invalid entity!", "statecode = 0");

        act.Should().Throw<PpdsException>()
            .Which.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
    }

    /// <summary>
    /// Every condition of the filter is in the FetchXML: the count of SQL predicates equals the count of FetchXML
    /// conditions, less each <c>not-null</c> partner of a negative operator.
    /// </summary>
    [Theory]
    [InlineData("a = 1 AND b = 2 AND c = 3 AND d = 4", 4)]
    [InlineData("a = 1 OR (b = 2 AND (c = 3 OR d IS NULL)) OR e LIKE 'x%'", 5)]
    [InlineData("NOT (a = 1 OR b IN (1, 2) OR c BETWEEN 1 AND 2)", 3)]
    public void No_condition_is_left_out(string filter, int predicates)
    {
        var result = XElement.Parse(FilterTranspiler.TranspileToFetchXmlFilter("account", filter));

        var conditions = result.Descendants("condition").ToList();
        var partners = conditions.Count(c => (string?)c.Attribute("operator") == "not-null");
        (conditions.Count - partners).Should().Be(predicates);
    }
}
