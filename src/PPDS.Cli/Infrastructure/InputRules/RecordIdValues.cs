using System.CommandLine;
using System.CommandLine.Parsing;

namespace PPDS.Cli.Infrastructure.InputRules;

/// <summary>
/// The record id rule (<see cref="RecordIdText"/>) on command-line options and arguments (#1949). Every option or
/// argument that takes a record id is declared as text and wrapped in one of these, never typed <see cref="Guid"/>:
/// the command-line library's GUID conversion reads a damaged id as a different id.
/// </summary>
internal static class RecordIdValues
{
    /// <summary>The value must be exactly one record id.</summary>
    public static TSymbol Id<TSymbol>(TSymbol symbol)
        where TSymbol : Symbol
        => OptionValueRules.Add(symbol, text => RecordIdText.TryParse(text, out _)
            ? null
            : $"{OptionValueRules.Quote(text)} is not a record id; {RecordIdText.Rule}");

    /// <summary>
    /// The value is a record id or a name. A value that is exactly a record id is an id; a value the GUID parser would
    /// read as some id although it is not exactly one is refused (<see cref="RecordIdText.IsDamagedId"/>); anything
    /// else is a name.
    /// </summary>
    public static TSymbol IdOrName<TSymbol>(TSymbol symbol, Func<SymbolResult, bool>? applies = null)
        where TSymbol : Symbol
        => OptionValueRules.Add(symbol, text => RecordIdText.IsDamagedId(text)
            ? $"{OptionValueRules.Quote(text)} would be read as a different record id; {RecordIdText.Rule}. " +
              "If this is a name, give the record's exact id instead"
            : null, applies);

    /// <summary>
    /// The value is a list of record ids separated by commas, with nothing else between them: each entry must be
    /// exactly one record id.
    /// </summary>
    public static TSymbol IdList<TSymbol>(TSymbol symbol)
        where TSymbol : Symbol
        => OptionValueRules.Add(symbol, text =>
        {
            var entries = text.Split(',');
            for (var i = 0; i < entries.Length; i++)
            {
                if (!RecordIdText.TryParse(entries[i], out _))
                {
                    return $"entry {i + 1}, {OptionValueRules.Quote(entries[i])}, is not a record id; ids are separated " +
                        $"by commas only, and {RecordIdText.Rule}";
                }
            }

            return null;
        });

    /// <summary>The ids of a list accepted by <see cref="IdList"/>, in order; null when any entry is not exactly an id.</summary>
    public static List<Guid>? ReadList(string text)
    {
        var ids = new List<Guid>();
        foreach (var entry in text.Split(','))
        {
            if (!RecordIdText.TryParse(entry, out var id))
            {
                return null;
            }

            ids.Add(id);
        }

        return ids;
    }

    /// <summary>The id given to an option declared with <see cref="Id"/>; null when the option was not given.</summary>
    public static Guid? Read(ParseResult parseResult, Option<string?> option)
        => RecordIdText.TryParse(parseResult.GetValue(option), out var id) ? id : null;

    /// <summary>The id given to an argument declared with <see cref="Id"/>; null when the argument was not given.</summary>
    public static Guid? Read(ParseResult parseResult, Argument<string?> argument)
        => RecordIdText.TryParse(parseResult.GetValue(argument), out var id) ? id : null;
}
