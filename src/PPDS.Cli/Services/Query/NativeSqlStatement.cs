using Microsoft.SqlServer.TransactSql.ScriptDom;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Query.Parsing;

namespace PPDS.Cli.Services.Query;

/// <summary>
/// Admits SQL text to the native route: exactly one SELECT, which Dataverse then runs as it was typed.
/// </summary>
/// <remarks>
/// Nothing is translated or evaluated here. The text is parsed only to refuse what is not one read-only statement
/// before it is sent; whether Dataverse supports the rest of the statement is Dataverse's answer to give.
/// </remarks>
internal sealed class NativeSqlStatement
{
    /// <summary>
    /// The longest text that is parsed. The parser calls itself once per level of nesting, and a stack overflow ends
    /// the process, so the text is bounded and parsed on a thread whose stack fits it: at most 2,640 bytes of stack
    /// for one token, the worst case measured for #1952, and at least one character for a token.
    /// </summary>
    internal const int MaxLength = 200_000;

    private const int ParserStackBytes = 640 * 1024 * 1024;

    private NativeSqlStatement(TSqlFragment fragment, bool limitsItsRows)
    {
        Fragment = fragment;
        LimitsItsRows = limitsItsRows;
    }

    /// <summary>The parsed text, for reading query hints.</summary>
    internal TSqlFragment Fragment { get; }

    /// <summary>
    /// True when the statement itself says how many rows it returns (TOP, or OFFSET with FETCH), so a caller's
    /// default row limit must not cut it short.
    /// </summary>
    internal bool LimitsItsRows { get; }

    /// <summary>
    /// Reads the text, or refuses it.
    /// </summary>
    /// <exception cref="PpdsException">
    /// The text does not parse (<see cref="ErrorCodes.Query.ParseError"/>), or is not one SELECT
    /// (<see cref="ErrorCodes.Query.TdsIncompatible"/>).
    /// </exception>
    internal static async Task<NativeSqlStatement> ReadAsync(string sql)
    {
        if (sql.Length > MaxLength)
        {
            throw Refuse($"The SQL text is too long ({sql.Length:N0} characters; the limit is {MaxLength:N0}).");
        }

        var fragment = await ParseAsync(sql).ConfigureAwait(false);

        var statements = fragment is TSqlScript script
            ? script.Batches.SelectMany(batch => batch.Statements).ToList()
            : [];

        if (statements.Count == 0)
        {
            throw new PpdsException(ErrorCodes.Query.ParseError, "SQL text does not contain any statements.");
        }

        if (statements.FirstOrDefault(statement => statement is not SelectStatement) is { } other)
        {
            throw Refuse($"SQL is read-only here, and this text contains {Describe(other)}. Nothing was run. " +
                "To change records, use the 'ppds data' commands.");
        }

        if (statements.Count > 1)
        {
            throw Refuse($"Only one SELECT can run at a time, and this text contains {statements.Count}. Nothing was run.");
        }

        var select = (SelectStatement)statements[0];
        if (select.Into != null)
        {
            throw Refuse("SQL is read-only here, and SELECT INTO creates a table. Nothing was run.");
        }

        return new NativeSqlStatement(fragment, HasRowLimit(select.QueryExpression));
    }

    private static bool HasRowLimit(QueryExpression? query)
    {
        while (query is QueryParenthesisExpression { OffsetClause: null } parenthesis)
        {
            query = parenthesis.QueryExpression;
        }

        return query?.OffsetClause?.FetchExpression != null
            || query is QuerySpecification { TopRowFilter: not null };
    }

    /// <summary>Names a statement by the keyword it starts with, such as "UPDATE".</summary>
    private static string Describe(TSqlStatement statement)
    {
        var tokens = statement.ScriptTokenStream;
        var first = statement.FirstTokenIndex;
        var keyword = tokens != null && first >= 0 && first < tokens.Count ? tokens[first].Text : null;

        return !string.IsNullOrEmpty(keyword) && keyword.All(char.IsAsciiLetter)
            ? $"another kind of statement ({keyword.ToUpperInvariant()})"
            : "a statement that is not a SELECT";
    }

    private static PpdsException Refuse(string message) => new(ErrorCodes.Query.TdsIncompatible, message);

    private static Task<TSqlFragment> ParseAsync(string sql)
    {
        var completion = new TaskCompletionSource<TSqlFragment>(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(
            () =>
            {
                try
                {
                    completion.SetResult(new QueryParser().Parse(sql));
                }
                catch (QueryParseException ex)
                {
                    completion.SetException(new PpdsException(ErrorCodes.Query.ParseError, ex.Message, ex));
                }
                catch (Exception ex)
                {
                    completion.SetException(ex);
                }
            },
            ParserStackBytes)
        {
            IsBackground = true,
            Name = "PPDS SQL parser"
        };
        thread.Start();

        return completion.Task;
    }
}
