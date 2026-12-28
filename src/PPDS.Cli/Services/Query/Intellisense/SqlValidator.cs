using Microsoft.SqlServer.TransactSql.ScriptDom;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Query.Parsing;
using PPDS.Dataverse.Sql.Intellisense;

namespace PPDS.Cli.Services.Query.Intellisense;

/// <summary>
/// Finds the places where SQL text does not parse, for the editor to mark. It never throws, and needs no connection.
/// </summary>
public static class SqlValidator
{
    /// <summary>
    /// Validates the given SQL text and returns diagnostics.
    /// </summary>
    /// <param name="sql">The SQL text to validate.</param>
    /// <returns>List of diagnostics. Empty if the SQL parses.</returns>
    public static IReadOnlyList<SqlDiagnostic> Validate(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return [];
        }

        try
        {
            return SqlTextThread.Run(sql, "The SQL text", ErrorCodes.Query.ValidationFailed, () => FindParseErrors(sql));
        }
        catch (PpdsException ex)
        {
            return [new SqlDiagnostic(0, sql.Length, SqlDiagnosticSeverity.Error, ex.UserMessage)];
        }
        catch (Exception ex)
        {
            return [new SqlDiagnostic(0, sql.Length, SqlDiagnosticSeverity.Error, $"Unexpected error: {ex.Message}")];
        }
    }

    private static List<SqlDiagnostic> FindParseErrors(string sql)
    {
        using var reader = new StringReader(sql);
        new TSql170Parser(initialQuotedIdentifiers: true).Parse(reader, out var errors);

        return errors.Select(error =>
        {
            var offset = CalculateOffset(sql, error.Line, error.Column);
            var length = Math.Max(1, Math.Min(10, sql.Length - offset));
            return new SqlDiagnostic(offset, length, SqlDiagnosticSeverity.Error, error.Message);
        }).ToList();
    }

    /// <summary>
    /// Converts 1-based line/column from ScriptDom <see cref="ParseError"/>
    /// to a 0-based character offset in the SQL text.
    /// </summary>
    private static int CalculateOffset(string sql, int line, int column)
    {
        var offset = 0;
        var currentLine = 1;

        for (var i = 0; i < sql.Length && currentLine < line; i++)
        {
            if (sql[i] == '\n')
            {
                currentLine++;
            }
            offset = i + 1;
        }

        // column is 1-based
        offset += Math.Max(0, column - 1);

        return Math.Min(offset, sql.Length);
    }
}
