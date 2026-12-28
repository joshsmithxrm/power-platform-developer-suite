using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace PPDS.Cli.Services.Query.Parsing
{
    /// <summary>
    /// Finds text that the SQL parser left unread without reporting an error.
    /// </summary>
    /// <remarks>
    /// ScriptDom takes U+FFFF outside a literal for the end of the text. What follows is dropped, so a DELETE or UPDATE
    /// can lose a condition and act on more records (#1955). The check compares lengths and does not name the character,
    /// so it also holds for any other text a parser version leaves unread.
    /// </remarks>
    internal static class UnreadText
    {
        /// <summary>The error for the first character that was not read, or null when the text was read to its end.</summary>
        /// <param name="text">The text that was given to the parser.</param>
        /// <param name="tokens">The tokens the parser made of it.</param>
        internal static ParseError? Find(string text, IList<TSqlParserToken>? tokens)
        {
            var read = tokens?.Sum(token => token.Text?.Length ?? 0) ?? 0;
            if (read == text.Length)
                return null;

            var offset = Math.Min(read, text.Length - 1);
            var before = text.Substring(0, offset);
            var line = before.Count(c => c == '\n') + 1;
            var column = offset - (before.LastIndexOf('\n') + 1) + 1;
            return new ParseError(0, offset, line, column,
                $"The text cannot be read past the character U+{(int)text[offset]:X4} at position {offset + 1}, so the rest of it would be " +
                "left out. Remove that character. Nothing was run.");
        }
    }
}
