using FluentAssertions;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Data;
using Xunit;

namespace PPDS.Cli.Tests.Services.Data;

/// <summary>
/// A filter is read whole or refused (#1955). The SQL parser takes U+FFFF outside a literal for the end of the text and
/// reports no error, so the conditions after it were left out and more records were selected.
/// </summary>
[Trait("Category", "Unit")]
public class FilterReadWholeTests
{
    [Theory]
    [InlineData("numberofemployees = 0 \uFFFF AND name = 'x'", 23)]
    [InlineData("numberofemployees = 0\uFFFFAND name = 'x'", 22)]
    [InlineData("numberofemployees = 0\uFFFF", 22)]
    [InlineData("numberofemployees = 0 AND name = 'x' \uFFFF OR (", 38)]
    [InlineData("numberofemployees = 0\n\uFFFF AND name = 'x'", 23)]
    public void TextThatIsNotReadToItsEnd_IsRefused(string filter, int position)
    {
        var data = FluentActions.Invoking(() => DataFilter.Translate("account", filter)).Should().Throw<PpdsException>().Which;
        var export = FluentActions.Invoking(() => FilterTranspiler.TranspileToFetchXmlFilter("account", filter)).Should().Throw<PpdsException>().Which;

        foreach (var refusal in new[] { data, export })
        {
            refusal.ErrorCode.Should().Be(ErrorCodes.Query.ParseError);
            refusal.UserMessage.Should().Contain("U+FFFF").And.Contain($"position {position}");
        }
    }

    [Theory]
    [InlineData("\uFFFF numberofemployees = 0")]
    [InlineData("numberofemployees = \uFFFF 0")]
    [InlineData("name = 'a\uFFFFb'")]
    [InlineData("numberofemployees = 0 -- \uFFFF\n AND name = 'x'")]
    [InlineData("numberofemployees = 0 /* \uFFFF */ AND name = 'x'")]
    public void TheCharacterAnywhereElse_IsRefusedToo(string filter)
    {
        FluentActions.Invoking(() => DataFilter.Translate("account", filter)).Should().Throw<PpdsException>();
        FluentActions.Invoking(() => FilterTranspiler.TranspileToFetchXmlFilter("account", filter)).Should().Throw<PpdsException>();
    }

    [Fact]
    public void CharacterBetweenTwoConditions_IsRefusedOrKeepsBoth()
    {
        var lost = new List<string>();
        foreach (var character in Separators())
        {
            var filter = $"numberofemployees = 0 {character} AND name = 'x'";
            try
            {
                if (DataFilter.Translate("account", filter).ConditionCount != 2)
                    lost.Add($"data U+{(int)character:X4}");
            }
            catch (PpdsException)
            {
            }

            try
            {
                var xml = FilterTranspiler.TranspileToFetchXmlFilter("account", filter);
                if (!xml.Contains("numberofemployees", StringComparison.Ordinal) || !xml.Contains("\"name\"", StringComparison.Ordinal))
                    lost.Add($"export U+{(int)character:X4}");
            }
            catch (PpdsException)
            {
            }
        }

        lost.Should().BeEmpty();
    }

    /// <summary>
    /// The characters that could be taken for a space, a control or the end of the text. The SQL parser's own test,
    /// QueryParserReadWholeTests, tries many more.
    /// </summary>
    private static IEnumerable<char> Separators() => Enumerable.Range(0, char.MaxValue + 1).Select(unit => (char)unit)
        .Where(c => c < 0x100 || c is >= '\u2000' and < '\u2070' || c is '\u3000' or '\uFEFF' || c >= '\uFFF0');
}
