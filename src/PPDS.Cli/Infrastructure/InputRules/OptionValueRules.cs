using System.CommandLine;
using System.CommandLine.Invocation;
using System.CommandLine.Parsing;
using System.Runtime.CompilerServices;
using System.Text;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Infrastructure.InputRules;

/// <summary>
/// Rules on the text of command-line option and argument values. A rule runs as a validator on its option or argument,
/// so a value it refuses is a parse error and the command's action never runs.
/// <see cref="Refusal"/> then ends the run with <see cref="ExitCodes.InvalidArguments"/> instead of the command-line
/// library's own exit code for parse errors. The record id rule is <see cref="RecordIdValues"/>; rules for other kinds of
/// value are added beside it through <see cref="Add"/>.
/// </summary>
internal static class OptionValueRules
{
    private sealed record Rule(string Name, Func<string, string?> Problem, Func<SymbolResult, bool>? Applies);

    private static readonly ConditionalWeakTable<Symbol, Rule> Rules = new();

    /// <summary>
    /// Adds a rule to <paramref name="symbol"/> (an option or an argument). <paramref name="problem"/> is called with
    /// each value given, exactly as typed, and returns null when the value is accepted, or what is wrong with it.
    /// </summary>
    /// <returns>The same symbol, so the call can wrap its declaration.</returns>
    public static TSymbol Add<TSymbol>(TSymbol symbol, Func<string, string?> problem, Func<SymbolResult, bool>? applies = null)
        where TSymbol : Symbol
    {
        Rule rule;
        switch (symbol)
        {
            case Option option:
                rule = new Rule(option.Name, problem, applies);
                option.Validators.Add(result => AddErrors(result, rule));
                break;
            case Argument argument:
                rule = new Rule($"<{argument.Name}>", problem, applies);
                argument.Validators.Add(result => AddErrors(result, rule));
                break;
            default:
                throw new ArgumentException("A value rule applies to an option or an argument.", nameof(symbol));
        }

        Rules.AddOrUpdate(symbol, rule);
        return symbol;
    }

    /// <summary>
    /// When a value rule or one of the <see cref="CommandLineChecks"/> refuses something on the command line: writes the
    /// refusals, then the other parse errors, to standard error and returns <see cref="ExitCodes.InvalidArguments"/>.
    /// Otherwise, and when help, the version or completions were asked for, returns null and the command line runs as usual.
    /// </summary>
    /// <remarks>
    /// The rules are checked here as well as in their validators, because the command-line library does not run an
    /// option's validators when the command has another error, such as a required option that is missing.
    /// </remarks>
    public static int? Refusal(ParseResult parseResult)
    {
        if (parseResult.Action is not ParseErrorAction &&
            !ReferenceEquals(parseResult.Action, parseResult.CommandResult.Command.Action))
        {
            return null;
        }

        var unknown = CommandLineChecks.FindUnknownOptions(parseResult);
        var refusals = unknown.Problems.Concat(OldSpellings.MovedShortOptions(parseResult)).Select(problem => Sentence(problem) + NotRun).ToList();
        for (SymbolResult? result = parseResult.CommandResult; result is not null; result = result.Parent)
        {
            if (result is not CommandResult command)
            {
                continue;
            }

            foreach (var child in command.Children)
            {
                Symbol? symbol = child switch
                {
                    OptionResult option => option.Option,
                    ArgumentResult argument => argument.Argument,
                    _ => null
                };
                if (symbol is not null && Rules.TryGetValue(symbol, out var rule))
                {
                    refusals.AddRange(Messages(child, rule));
                }

                refusals.AddRange(CommandLineChecks.Problems(parseResult, child)
                    .Select(problem => Sentence(problem) + NotRun));
            }
        }

        if (refusals.Count == 0 && unknown.Withheld.Count == 0)
        {
            return null;
        }

        foreach (var message in refusals.Distinct())
        {
            Console.Error.WriteLine($"Error: {message}");
        }

        foreach (var error in parseResult.Errors.Where(e => !unknown.IsOldCommand && !refusals.Contains(e.Message) &&
            !refusals.Contains(Sentence(e.Message) + NotRun) &&
            !unknown.Withheld.Any(text => e.Message.Contains($"'{text}'", StringComparison.Ordinal))))
        {
            Console.Error.WriteLine($"Error: {error.Message}");
        }

        return ExitCodes.InvalidArguments;
    }

    /// <summary>
    /// The value as shown in a refusal: in single quotes, with control characters, spaces other than the plain space,
    /// and characters outside ASCII written as <c>\uXXXX</c>, so that what was received is visible.
    /// </summary>
    public static string Quote(string value)
    {
        var builder = new StringBuilder(value.Length + 2).Append('\'');
        foreach (var c in value)
        {
            if (c is >= ' ' and <= '~')
            {
                builder.Append(c);
            }
            else
            {
                builder.Append("\\u").Append(((int)c).ToString("X4"));
            }
        }

        return builder.Append('\'').ToString();
    }

    private const string NotRun = " The command action did not run.";

    private static string Sentence(string message) => message.TrimEnd().TrimEnd('.') + ".";

    private static void AddErrors(SymbolResult result, Rule rule)
    {
        foreach (var message in Messages(result, rule))
        {
            result.AddError(message);
        }
    }

    private static IEnumerable<string> Messages(SymbolResult result, Rule rule)
    {
        if (rule.Applies?.Invoke(result) == false)
        {
            yield break;
        }

        foreach (var token in result.Tokens)
        {
            var problem = rule.Problem(token.Value);
            if (problem != null)
            {
                yield return $"{rule.Name}: {problem}.{NotRun}";
            }
        }
    }
}
