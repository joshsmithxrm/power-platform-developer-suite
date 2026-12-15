using System.Globalization;
using FluentAssertions;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Data;
using PPDS.Dataverse.Metadata.Models;
using Xunit;

namespace PPDS.Cli.Tests.Services.Data;

/// <summary>
/// The check of a <c>data schema --filter</c> value against a number column (#2029): the value must be a number whose
/// meaning does not depend on anyone's number format, read the same way whatever the culture of the machine.
/// </summary>
public class FilterNumberColumnTests
{
    private static AttributeMetadataDto Column(string name, string type) => new()
    {
        LogicalName = name,
        DisplayName = name,
        SchemaName = name,
        AttributeType = type,
    };

    private static readonly AttributeMetadataDto[] Columns =
    {
        Column("name", "String"),
        Column("numberofemployees", "Integer"),
        Column("versionnumber", "BigInt"),
        Column("price", "Decimal"),
        Column("ratio", "Double"),
        Column("revenue", "Money"),
    };

    /// <summary>Each number column, with its type and whether it takes a decimal point.</summary>
    private static readonly (string Column, string Type, bool Fraction)[] NumberColumns =
    {
        ("numberofemployees", "Integer", false),
        ("versionnumber", "BigInt", false),
        ("price", "Decimal", true),
        ("ratio", "Double", true),
        ("revenue", "Money", true),
    };

    public static TheoryData<string, string> EveryNumberColumn()
    {
        var data = new TheoryData<string, string>();
        foreach (var (column, type, _) in NumberColumns)
            data.Add(column, type);
        return data;
    }

    private static string Store(string filter)
    {
        var stored = FilterTranspiler.TranspileToFetchXmlFilter("account", filter);
        FilterTranspiler.CheckColumns("account", stored, Columns);
        return stored;
    }

    /// <summary>Every form refused on every number column: none is a plain number in the invariant form.</summary>
    public static readonly string[] NotANumber =
    {
        "1,5", "1 000", "1.000,5", "1,000.5", "1’000", "1_000", "1e5", "1E5", "1.5e3",
        "$5", "€5", "5 €", "5$", "+5", " 5", "5 ", "5.", ".5", "0x10", "5-", "−5",
        "١٥", "۱۵", "１５", "NaN", "Infinity", "five", "1/2", "5%",
    };

    [Theory]
    [MemberData(nameof(EveryNumberColumn))]
    public void Text_that_is_not_a_plain_number_is_refused_naming_the_column_and_the_form(string column, string type)
    {
        foreach (var value in NotANumber)
        {
            var act = () => Store($"{column} = '{value}'");

            var ex = act.Should().Throw<PpdsException>($"'{value}' on the {type} column {column}").Which;
            ex.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
            ex.UserMessage.Should().Contain($"column '{column}' with '{value}'")
                .And.Contain("in digits, with an optional minus sign")
                .And.Contain($"for example {column} = ")
                .And.Contain("the schema file was not written");
        }
    }

    [Theory]
    [MemberData(nameof(EveryNumberColumn))]
    public void Unquoted_exponent_and_currency_literals_are_refused(string column, string _)
    {
        foreach (var filter in new[] { $"{column} = 1e5", $"{column} = $5", $"{column} = .5", $"{column} = 5." })
        {
            var act = () => Store(filter);

            act.Should().Throw<PpdsException>(filter).Which.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
        }
    }

    [Theory]
    [MemberData(nameof(EveryNumberColumn))]
    public void Plain_whole_numbers_are_stored_exactly(string column, string _)
    {
        Store($"{column} = 1500").Should().Contain("value=\"1500\"");
        Store($"{column} = '1500'").Should().Contain("value=\"1500\"");
        Store($"{column} > -3").Should().Contain("value=\"-3\"");
        Store($"{column} = '-3'").Should().Contain("value=\"-3\"");
        Store($"{column} = 0").Should().Contain("value=\"0\"");
        Store($"{column} IN (1, 2)").Should().Contain("<value>1</value><value>2</value>");
        Store($"{column} BETWEEN 1 AND 10").Should().Contain("operator=\"between\"");
        Store($"NOT ({column} = 5)").Should().Contain("operator=\"ne\" value=\"5\"");
        Store($"{column} IS NULL").Should().Contain("operator=\"null\"");
        Store($"{column} IS NOT NULL").Should().Contain("operator=\"not-null\"");
    }

    [Theory]
    [InlineData("price")]
    [InlineData("ratio")]
    [InlineData("revenue")]
    public void Decimal_points_are_stored_exactly_on_decimal_floating_point_and_currency_columns(string column)
    {
        Store($"{column} = 1.5").Should().Contain("value=\"1.5\"");
        Store($"{column} = '1.5'").Should().Contain("value=\"1.5\"");
        Store($"{column} < -0.25").Should().Contain("value=\"-0.25\"");
        // Read as one, in the invariant form, whatever the culture (#2029: never as one thousand).
        Store($"{column} = '1.000'").Should().Contain("value=\"1.000\"");
        Store($"{column} BETWEEN 0.5 AND '10.75'").Should().Contain("<value>0.5</value><value>10.75</value>");
    }

    [Theory]
    [InlineData("numberofemployees", "1.5")]
    [InlineData("numberofemployees", "'1.000'")]
    [InlineData("numberofemployees", "1.0")]
    [InlineData("versionnumber", "1.5")]
    [InlineData("versionnumber", "'1.000'")]
    public void A_decimal_point_is_refused_on_a_whole_number_column(string column, string value)
    {
        var act = () => Store($"{column} = {value}");

        act.Should().Throw<PpdsException>().Which.UserMessage
            .Should().Contain($"column '{column}'").And.Contain("no decimal point");
    }

    [Theory]
    [MemberData(nameof(EveryNumberColumn))]
    public void One_bad_value_in_a_list_or_a_range_is_refused(string column, string _)
    {
        var inList = () => Store($"{column} IN (1, '1,5', 2)");
        var range = () => Store($"{column} BETWEEN 1 AND '1 000'");
        var negated = () => Store($"NOT ({column} NOT IN (1, '1,5'))");
        var orBranch = () => Store($"name = 'x' OR {column} > '1,5'");

        inList.Should().Throw<PpdsException>().Which.UserMessage.Should().Contain("'1,5'");
        range.Should().Throw<PpdsException>().Which.UserMessage.Should().Contain("'1 000'");
        negated.Should().Throw<PpdsException>().Which.UserMessage.Should().Contain("'1,5'");
        orBranch.Should().Throw<PpdsException>().Which.UserMessage.Should().Contain("'1,5'");
    }

    [Theory]
    [MemberData(nameof(EveryNumberColumn))]
    public void Like_on_a_number_column_is_refused(string column, string _)
    {
        var act = () => Store($"{column} LIKE '15%'");

        act.Should().Throw<PpdsException>().Which.UserMessage
            .Should().Contain($"uses LIKE on the").And.Contain($"column '{column}'");
    }

    [Theory]
    [MemberData(nameof(EveryNumberColumn))]
    public void Not_like_and_either_range_endpoint_are_refused_at_any_negation(string column, string _)
    {
        foreach (var filter in new[]
                 {
                     $"{column} NOT LIKE 'zq7%'", $"NOT ({column} LIKE 'zq7%')", $"NOT (NOT ({column} NOT LIKE 'zq7%'))",
                 })
        {
            var act = () => Store(filter);

            var ex = act.Should().Throw<PpdsException>(filter).Which;
            ex.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
            ex.UserMessage.Should().Contain("uses LIKE on the").And.Contain($"column '{column}'")
                .And.NotContain("zq7", "the pattern is not repeated");
        }

        foreach (var filter in new[]
                 {
                     $"{column} BETWEEN '+7' AND 10", $"{column} BETWEEN 1 AND '+7'",
                     $"{column} NOT BETWEEN '+7' AND 10", $"NOT (NOT ({column} NOT BETWEEN 1 AND '+7'))",
                 })
        {
            var act = () => Store(filter);

            var ex = act.Should().Throw<PpdsException>(filter).Which;
            ex.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
            ex.UserMessage.Should().Contain($"column '{column}' with '+7'");
        }
    }

    /// <summary>The whole stored filter, so that the number check cannot change what an accepted filter stores.</summary>
    [Theory]
    [InlineData("numberofemployees = '1500'", """<condition attribute="numberofemployees" operator="eq" value="1500" />""")]
    // The check is lexical: a value beyond the column's range is stored as typed.
    [InlineData("versionnumber = '-99999999999999999999'", """<condition attribute="versionnumber" operator="eq" value="-99999999999999999999" />""")]
    [InlineData("price < '-0.250'", """<condition attribute="price" operator="lt" value="-0.250" />""")]
    [InlineData("ratio >= '1.5'", """<condition attribute="ratio" operator="ge" value="1.5" />""")]
    [InlineData("revenue = '1.000'", """<condition attribute="revenue" operator="eq" value="1.000" />""")]
    // Two values, not a decimal comma
    [InlineData("numberofemployees IN (1,5)", """<condition attribute="numberofemployees" operator="in"><value>1</value><value>5</value></condition>""")]
    [InlineData("price BETWEEN '0.50' AND 10", """<condition attribute="price" operator="between"><value>0.50</value><value>10</value></condition>""")]
    [InlineData("revenue IS NULL", """<condition attribute="revenue" operator="null" />""")]
    [InlineData("NOT (versionnumber IS NULL)", """<condition attribute="versionnumber" operator="not-null" />""")]
    [InlineData("name = '+5'", """<condition attribute="name" operator="eq" value="+5" />""")]
    [InlineData("name LIKE '+5%'", """<condition attribute="name" operator="like" value="+5%" />""")]
    [InlineData("NOT (NOT (ratio <> '1.5'))", """<condition attribute="ratio" operator="ne" value="1.5" /><condition attribute="ratio" operator="not-null" />""")]
    [InlineData("NOT (price = 1.5 OR NOT (revenue NOT BETWEEN '1' AND '2'))", """<condition attribute="price" operator="ne" value="1.5" /><condition attribute="price" operator="not-null" /><condition attribute="revenue" operator="not-between"><value>1</value><value>2</value></condition><condition attribute="revenue" operator="not-null" />""")]
    public void Accepted_filter_is_stored_as_this_exact_xml(string filter, string conditions)
    {
        Store(filter).Should().Be($"<filter type=\"and\">{conditions}</filter>");
    }

    /// <summary>Refused by the translation itself, which has no column types: before connecting.</summary>
    [Theory]
    [InlineData("price = 1,5", "Query.ParseError")]
    [InlineData("price = 1 000", "Query.ParseError")]
    [InlineData("price BETWEEN 1,5 AND 10", "Query.ParseError")]
    [InlineData("numberofemployees IN (1,5", "Query.ParseError")]
    [InlineData("price = +5", "Validation.InvalidValue")]
    [InlineData("name = +5", "Validation.InvalidValue")]
    [InlineData("price = NULL", "Validation.InvalidValue")]
    [InlineData("price IN (1, NULL)", "Validation.InvalidValue")]
    public void Malformed_or_unsupported_syntax_is_refused_without_metadata(string filter, string errorCode)
    {
        var act = () => FilterTranspiler.TranspileToFetchXmlFilter("account", filter);

        act.Should().Throw<PpdsException>().Which.ErrorCode.Should().Be(errorCode);
    }

    [Fact]
    public void Number_like_text_on_a_text_column_is_still_stored_as_typed()
    {
        Store("name = '1,5'").Should().Contain("value=\"1,5\"");
        Store("name = '1 000'").Should().Contain("value=\"1 000\"");
        Store("name LIKE '15%'").Should().Contain("value=\"15%\"");
    }

    /// <summary>
    /// The same input is read the same way whatever the regional settings of the machine: what is stored, and what is
    /// refused, does not change with the current culture, including cultures whose decimal separator is a comma, whose
    /// minus sign or digits differ, or whose casing rules differ.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("en-US")]
    [InlineData("de-DE")]
    [InlineData("fr-FR")]
    [InlineData("sv-SE")]
    [InlineData("tr-TR")]
    [InlineData("ar-SA")]
    [InlineData("fa-IR")]
    [InlineData("hi-IN")]
    public void Every_culture_reads_the_same_input_the_same_way(string culture)
    {
        var cases = new List<string>();
        foreach (var (column, _, fraction) in NumberColumns)
        {
            cases.Add($"{column} = 1500");
            cases.Add($"{column} = -3");
            cases.Add($"{column} = '1,5'");
            cases.Add($"{column} = '1.000'");
            cases.Add($"{column} = '1 000'");
            cases.Add($"{column} = '−3'");
            cases.Add($"{column} = '١٥'");
            if (fraction)
                cases.Add($"{column} = 1.5");
        }

        var invariant = Outcomes(cases, CultureInfo.InvariantCulture);
        var underCulture = Outcomes(cases, CultureInfo.GetCultureInfo(culture));

        underCulture.Should().Equal(invariant);
        invariant["revenue = '1,5'"].Should().StartWith("refused");
        invariant["revenue = '1.000'"].Should().Contain("value=\"1.000\"");
        invariant["revenue = 1.5"].Should().Contain("value=\"1.5\"");
        invariant["numberofemployees = '1.000'"].Should().StartWith("refused");
    }

    [Fact]
    public void The_culture_test_runs_with_a_comma_decimal_separator()
    {
        // Guards Every_culture_reads_the_same_input_the_same_way against a runtime without culture data, where every
        // culture would behave as the invariant one and the test would prove nothing.
        CultureInfo.GetCultureInfo("de-DE").NumberFormat.NumberDecimalSeparator.Should().Be(",");
        CultureInfo.GetCultureInfo("fr-FR").NumberFormat.NumberGroupSeparator.Should().NotBe(",");
    }

    private static Dictionary<string, string> Outcomes(IEnumerable<string> filters, CultureInfo culture)
    {
        var priorCulture = CultureInfo.CurrentCulture;
        var priorUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;

            var outcomes = new Dictionary<string, string>();
            foreach (var filter in filters)
            {
                try
                {
                    outcomes[filter] = "stored " + Store(filter);
                }
                catch (PpdsException ex)
                {
                    outcomes[filter] = $"refused {ex.ErrorCode}: {ex.UserMessage}";
                }
            }

            return outcomes;
        }
        finally
        {
            CultureInfo.CurrentCulture = priorCulture;
            CultureInfo.CurrentUICulture = priorUiCulture;
        }
    }
}
