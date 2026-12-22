using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Query.Parsing;

namespace PPDS.Cli.Services.Query;

/// <summary>
/// Admits SQL text: exactly one SELECT, which Dataverse then runs.
/// </summary>
/// <remarks>
/// Nothing is translated or evaluated here; the only text ever added is a row limit. The text is parsed to refuse
/// what is not one read-only statement before it is sent; whether Dataverse supports the rest of the statement is Dataverse's answer to give.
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

    private readonly string _sql;
    private readonly SelectStatement _select;

    private NativeSqlStatement(string sql, TSqlFragment fragment, SelectStatement select)
    {
        _sql = sql;
        _select = select;
        Fragment = fragment;
        LimitsItsRows = HasRowLimit(select.QueryExpression);
    }

    /// <summary>The parsed text.</summary>
    private TSqlFragment Fragment { get; }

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
        CheckLength(sql);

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

        if (FindMoreThanReading(fragment.ScriptTokenStream) is { } part)
        {
            throw Refuse($"SQL is read-only here, and {part} can do more than read. Nothing was run.");
        }

        return new NativeSqlStatement(sql, fragment, select);
    }

    /// <summary>
    /// The text with a row limit that Dataverse applies itself, or null when the text needs no change
    /// for that: it already asks for no more rows, or it limits them in a way that is not a plain number.
    /// </summary>
    /// <remarks>
    /// Stopping a query part-way is not an alternative: Dataverse was seen to refuse new SQL connections for about
    /// 30 seconds after a query was cancelled, however short the query was (#1799).
    /// </remarks>
    /// <param name="rows">The most rows to return.</param>
    internal string? WithServerRowLimit(int rows)
    {
        var query = _select.QueryExpression;
        if (rows < 0 || query.ForClause != null)
        {
            return null;
        }

        var limit = rows.ToString(CultureInfo.InvariantCulture);

        if (LimitsItsRows)
        {
            return LowerOwnLimit(query, rows);
        }

        if (query.OffsetClause != null)
        {
            return InsertAfter(query.OffsetClause.LastTokenIndex, $" FETCH NEXT {limit} ROWS ONLY");
        }

        if (query is QuerySpecification)
        {
            return InsertAfter(FindSelectKeyword(query), $" TOP {limit} ");
        }

        // A UNION, or a SELECT in parentheses: a TOP would limit only one part of it. FETCH needs an ORDER BY; without
        // one the statement asks for no order, so ordering by the first column is as good as any.
        return query.OrderByClause != null
            ? InsertAfter(query.OrderByClause.LastTokenIndex, $" OFFSET 0 ROWS FETCH NEXT {limit} ROWS ONLY")
            : InsertAfter(query.LastTokenIndex, $" ORDER BY 1 OFFSET 0 ROWS FETCH NEXT {limit} ROWS ONLY");
    }

    /// <summary>
    /// Lowers the number in the statement's own TOP or FETCH, so that Dataverse does not go on sending rows nobody reads.
    /// The rows kept are the first of the same result, because TOP and FETCH apply after the same ORDER BY.
    /// </summary>
    private string? LowerOwnLimit(QueryExpression query, int rows)
    {
        while (query is QueryParenthesisExpression { OffsetClause: null } parenthesis)
        {
            if (parenthesis.OrderByClause != null)
            {
                // The order outside the parentheses applies to every row the inner limit lets through.
                return null;
            }

            query = parenthesis.QueryExpression;
        }

        var own = query.OffsetClause?.FetchExpression
            ?? (query is QuerySpecification { TopRowFilter: { Percent: false, WithTies: false } top } ? top.Expression : null);
        while (own is ParenthesisExpression inner)
        {
            own = inner.Expression;
        }

        // A number that does not fit an int is a numeric literal.
        if (own is not (IntegerLiteral or NumericLiteral)
            || own is not Literal number
            || !number.Value.All(char.IsAsciiDigit)
            || (long.TryParse(number.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var asked) && asked <= rows))
        {
            return null;
        }

        var token = Fragment.ScriptTokenStream[number.FirstTokenIndex];
        return _sql.Remove(token.Offset, token.Text.Length)
            .Insert(token.Offset, rows.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Finds the token TOP follows: SELECT, or its DISTINCT or ALL.</summary>
    private int FindSelectKeyword(TSqlFragment query)
    {
        var tokens = Fragment.ScriptTokenStream;
        for (var i = query.FirstTokenIndex + 1; i <= query.LastTokenIndex; i++)
        {
            if (!IsSpace(tokens[i]))
            {
                return tokens[i].TokenType is TSqlTokenType.Distinct or TSqlTokenType.All ? i : query.FirstTokenIndex;
            }
        }

        return query.FirstTokenIndex;
    }

    private string InsertAfter(int tokenIndex, string text)
    {
        var token = Fragment.ScriptTokenStream[tokenIndex];
        return _sql.Insert(token.Offset + token.Text.Length, text);
    }

    private static bool IsSpace(TSqlParserToken token) => token.TokenType
        is TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment;

    /// <summary>
    /// Names the part of a SELECT that can do more than read this environment, or null: OPENQUERY, OPENROWSET and
    /// OPENDATASOURCE run a query elsewhere, given as text that is not checked; NEXT VALUE FOR advances a sequence.
    /// </summary>
    private static string? FindMoreThanReading(IList<TSqlParserToken> tokens)
    {
        var words = tokens.Where(token => !IsSpace(token)).ToList();
        for (var i = 0; i < words.Count; i++)
        {
            if (words[i].TokenType is TSqlTokenType.OpenQuery or TSqlTokenType.OpenRowSet or TSqlTokenType.OpenDataSource)
            {
                return words[i].Text.ToUpperInvariant();
            }

            if (i + 2 < words.Count
                && words[i].Text.Equals("NEXT", StringComparison.OrdinalIgnoreCase)
                && words[i + 1].Text.Equals("VALUE", StringComparison.OrdinalIgnoreCase)
                && words[i + 2].TokenType == TSqlTokenType.For)
            {
                return "NEXT VALUE FOR";
            }
        }

        return null;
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

    private static void CheckLength(string sql)
    {
        if (sql.Length > MaxLength)
        {
            throw Refuse($"The SQL text is too long ({sql.Length:N0} characters; the limit is {MaxLength:N0}).");
        }
    }

    private static Task<TSqlFragment> ParseAsync(string sql) => OnParserThreadAsync(() =>
    {
        TSqlFragment fragment;
        try
        {
            fragment = new QueryParser().Parse(sql);
        }
        catch (QueryParseException ex)
        {
            throw new PpdsException(ErrorCodes.Query.ParseError, ex.Message, ex);
        }

        // The parser takes some characters (U+FFFF) for the end of the text and reports no error, while the whole
        // text would be sent. What was not read was not checked, so it is refused.
        var read = fragment.ScriptTokenStream.Sum(token => token.Text?.Length ?? 0);
        if (read != sql.Length)
        {
            throw Refuse($"The SQL text holds a character that cannot be read, at position {read + 1:N0}. Nothing was run.");
        }

        return fragment;
    });

    private static Task<T> OnParserThreadAsync<T>(Func<T> read)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(
            () =>
            {
                try
                {
                    completion.SetResult(read());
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
