using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PPDS.Cli.Services.Query.Parsing;
using Xunit;

namespace PPDS.Cli.Tests.Services.Query.Parsing;

/// <summary>
/// A SQL text is read whole or refused (#1955). ScriptDom takes U+FFFF outside a literal for the end of the text and
/// reports no error, so a DELETE or UPDATE lost the conditions after it and acted on more records.
/// </summary>
[Trait("Category", "Unit")]
public class QueryParserReadWholeTests
{
    private readonly QueryParser _parser = new();

    [Theory]
    [InlineData("DELETE FROM account WHERE name = 'a' \uFFFF AND revenue = 1", 38)]
    [InlineData("UPDATE account SET name = 'b' WHERE name = 'a' \uFFFF AND revenue = 1", 48)]
    [InlineData("SELECT name FROM account WHERE name = 'a' \uFFFF AND revenue = 1", 43)]
    [InlineData("SELECT name FROM account; \uFFFF DELETE FROM account WHERE name = 'a'", 27)]
    [InlineData("SELECT name FROM account -- \uFFFF\nWHERE name = 'a'", 29)]
    [InlineData("SELECT name FROM account\nGO\n\uFFFFDELETE FROM account", 29)]
    [InlineData("\uFFFFDELETE FROM account", 1)]
    [InlineData("SELECT name FROM account\uFFFF", 25)]
    public void TextThatIsNotReadToItsEnd_IsRefused(string sql, int position)
    {
        var refusal = FluentActions.Invoking(() => _parser.Parse(sql)).Should().Throw<QueryParseException>().Which;
        refusal.Message.Should().Contain("U+FFFF").And.Contain($"position {position}");
        refusal.Errors.Should().ContainSingle().Which.Offset.Should().Be(position - 1);

        _parser.TryParse(sql, out var fragment, out var errors).Should().BeFalse();
        fragment.Should().BeNull();
        errors.Should().ContainSingle();
        FluentActions.Invoking(() => _parser.ParseStatement(sql)).Should().Throw<QueryParseException>();
        FluentActions.Invoking(() => _parser.ParseBatch(sql)).Should().Throw<QueryParseException>();
    }

    [Fact]
    public void CharacterBetweenTwoConditions_IsRefusedOrKeepsBoth()
    {
        var lost = new List<string>();
        foreach (var character in Separators())
        {
            if (!_parser.TryParse($"DELETE FROM account WHERE name = 'a' {character} AND revenue = 1", out var fragment, out _))
                continue;

            var statement = ((TSqlScript)fragment!).Batches.SelectMany(b => b.Statements).Single();
            if (((DeleteStatement)statement).DeleteSpecification.WhereClause.SearchCondition is not BooleanBinaryExpression
                { BinaryExpressionType: BooleanBinaryExpressionType.And })
            {
                lost.Add($"U+{(int)character:X4}");
            }
        }

        lost.Should().BeEmpty();
    }

    /// <summary>
    /// Characters that could separate two conditions: no letters, surrogates or private-use characters, which are part of a
    /// name. The whole range was run once for #1955 through the SQL parser; only U+FFFF was read as the end of the text.
    /// </summary>
    private static IEnumerable<char> Separators() => Enumerable.Range(0, char.MaxValue + 1).Select(unit => (char)unit)
        .Where(c => !char.IsLetter(c) && !char.IsSurrogate(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.PrivateUse);
}
