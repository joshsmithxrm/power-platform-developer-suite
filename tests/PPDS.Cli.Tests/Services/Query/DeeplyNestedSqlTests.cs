using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Data;
using PPDS.Cli.Services.Query;
using PPDS.Cli.Services.Query.Intellisense;
using PPDS.Cli.Services.Query.Parsing;
using PPDS.Dataverse.Metadata.Models;
using PPDS.Dataverse.Sql.Intellisense;
using Xunit;

namespace PPDS.Cli.Tests.Services.Query;

/// <summary>
/// No SQL text can end the process with a stack overflow (#1952). An overflow would end the test run, so each call here
/// runs on a thread with a small stack, which only holds when the work itself runs elsewhere.
/// </summary>
[Trait("Category", "Unit")]
public class DeeplyNestedSqlTests
{
    private static string Repeat(string piece, int times) => string.Concat(Enumerable.Repeat(piece, times));

    /// <summary>One level of the parser's tree for each condition.</summary>
    private static readonly string Chain = "a = 1" + Repeat(" OR a = 1", 20_000);

    private static readonly string Parentheses =
        Repeat("(", SqlTextThread.MaxOpenParentheses) + "a = 1" + Repeat(")", SqlTextThread.MaxOpenParentheses);

    public static TheoryData<string> Deep => new() { "chain", "parentheses" };

    private static string Condition(string name) => name == "chain" ? Chain : Parentheses;

    [Theory]
    [MemberData(nameof(Deep))]
    public void TheSchemaFilter_TranslatesDeepNesting(string name)
    {
        var xml = OnSmallStack(() => FilterTranspiler.TranspileToFetchXmlFilter("account", Condition(name)));

        Assert.StartsWith("<filter type=", xml);
        Assert.Equal(name == "chain" ? 20_001 : 1, xml.Split("<condition ").Length - 1);
    }

    [Fact]
    public void TheDataFilter_RefusesAChainWithTooManyValues()
    {
        var ex = OnSmallStack(() => Record.Exception(() => DataFilter.Translate("account", Chain)));

        Assert.Equal(ErrorCodes.Validation.FilterNotSupported, Assert.IsType<PpdsException>(ex).ErrorCode);
        Assert.Contains("2000 values", ((PpdsException)ex).UserMessage);
    }

    /// <summary>The most values a filter may hold, each one level deeper in the FetchXML than the one before.</summary>
    [Fact]
    public void TheDataFilter_BuildsTheDeepestFilterItAdmits()
    {
        var filter = Repeat("(", 4_001) + "a = 1" + Repeat(" OR a = 1 AND (a = 1", 999) + Repeat(")", 5_000);

        var fetchXml = OnSmallStack(() => DataFilter.Translate("account", filter)
            .Bind([Column("accountid", isPrimaryId: true), Column("a", isPrimaryId: false)])
            .ToFetchXml(1, null));

        Assert.Equal(1_999, fetchXml.Split("<condition ").Length - 1);
    }

    /// <summary>IS NULL holds no value, so only the length and the parentheses limit how deep these go.</summary>
    [Theory]
    [InlineData("a IS NULL", " OR a IS NULL", 15_300, "")]
    [InlineData("a IS NULL", " OR a IS NULL AND (a IS NULL", SqlTextThread.MaxOpenParentheses, ")")]
    public void TheDataFilter_BuildsTheDeepestFilterWithoutValues(string first, string next, int times, string close)
    {
        var filter = first + Repeat(next, times) + Repeat(close, times);
        Assert.InRange(filter.Length, SqlTextThread.MaxLength / 2, SqlTextThread.MaxLength);

        var bound = OnSmallStack(() => DataFilter.Translate("account", filter)
            .Bind([Column("accountid", isPrimaryId: true), Column("a", isPrimaryId: false)]));
        var pages = OnSmallStack(() => new[] { bound.ToFetchXml(1, null), bound.ToFetchXml(2, "cookie") });

        Assert.All(pages, page => Assert.Equal(bound.ConditionCount, page.Split("<condition ").Length - 1));
        Assert.Contains(" paging-cookie=\"cookie\"><entity ", pages[1]);
    }

    [Theory]
    [MemberData(nameof(Deep))]
    public void Completion_ReadsDeepNesting(string name)
    {
        const string start = "SELECT name FROM account a WHERE a.";

        var context = OnSmallStack(() => SqlCursorContext.Analyze($"{start}name = 'x' AND {Condition(name)}", start.Length));

        Assert.Equal(SqlCompletionContextKind.Attribute, context.Kind);
        Assert.Equal("account", context.CurrentEntity);
    }

    [Theory]
    [MemberData(nameof(Deep))]
    public void Validation_ReadsDeepNesting(string name)
        => Assert.Empty(OnSmallStack(() => SqlValidator.Validate("SELECT name FROM account WHERE " + Condition(name))));

    [Theory]
    [InlineData("(")]
    [InlineData("/*")]
    [InlineData("CASE WHEN 1=1 THEN ")]
    [InlineData("NOT ")]
    public void UnfinishedNesting_IsAnErrorEverywhere(string piece)
    {
        var text = Repeat(piece, piece == "(" ? SqlTextThread.MaxOpenParentheses : 150_000 / piece.Length);

        Assert.NotEmpty(OnSmallStack(() => SqlValidator.Validate("SELECT name FROM account WHERE " + text)));
        Assert.NotNull(OnSmallStack(() => SqlCursorContext.Analyze("SELECT name FROM account WHERE " + text, 40)));
        Assert.IsType<PpdsException>(OnSmallStack(() => Record.Exception(() => DataFilter.Translate("account", text))));
        Assert.IsType<PpdsException>(OnSmallStack(() => Record.Exception(() => FilterTranspiler.TranspileToFetchXmlFilter("account", text))));
    }

    [Theory]
    [InlineData(' ', SqlTextThread.MaxLength, "too long")]
    [InlineData('(', SqlTextThread.MaxOpenParentheses + 1, "too many parentheses")]
    public void TextOverALimit_IsRefusedEverywhere(char character, int times, string reason)
    {
        var text = "a = 1" + new string(character, times);

        var data = Assert.Throws<PpdsException>(() => DataFilter.Translate("account", text)).UserMessage;
        Assert.Contains(reason, data);
        Assert.EndsWith("pass them with --file.", data);
        Assert.Contains(reason, Assert.Throws<PpdsException>(() => FilterTranspiler.TranspileToFetchXmlFilter("account", text)).UserMessage);
        Assert.EndsWith("Split it into several queries.", Assert.Throws<PpdsException>(() => NativeSqlStatement.Read(text)).UserMessage);
        Assert.Contains(reason, Assert.Single(SqlValidator.Validate(text)).Message);
        Assert.Equal(SqlCompletionContextKind.None, SqlCursorContext.Analyze(text, 0).Kind);
    }

    private static AttributeMetadataDto Column(string name, bool isPrimaryId) => new()
    {
        LogicalName = name,
        DisplayName = name,
        SchemaName = name,
        AttributeType = isPrimaryId ? "Uniqueidentifier" : "Integer",
        IsPrimaryId = isPrimaryId,
    };

    private static T OnSmallStack<T>(Func<T> read)
    {
        T result = default!;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { result = read(); }
            catch (Exception ex) { failure = ex; }
        }, 1024 * 1024);
        thread.Start();
        thread.Join();

        return failure is null ? result : throw new InvalidOperationException("The call failed.", failure);
    }
}
