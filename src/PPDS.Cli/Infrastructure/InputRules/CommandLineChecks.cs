using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using System.Text.RegularExpressions;

namespace PPDS.Cli.Infrastructure.InputRules;

/// <summary>
/// Checks made on every command line, whatever the command. They look at the shape of an option or argument, so a new
/// command is covered without declaring anything:
/// <list type="bullet">
/// <item>text that looks like an option is not taken as a value (#2121, #2238);</item>
/// <item>an option that names a profile or an environment is not blank (#2062);</item>
/// <item>an option or argument typed as an enum is one member name, not a number or a list (#1947).</item>
/// </list>
/// Without them the command runs with something other than what was typed: a misspelled <c>--environment</c> or a blank
/// one leaves the saved environment as the target. <see cref="OptionValueRules.Refusal"/> reports what they find.
/// </summary>
internal static partial class CommandLineChecks
{
    /// <summary>The options that name the profile or environment a command acts on.</summary>
    internal static readonly IReadOnlySet<string> TargetOptions = new HashSet<string>(StringComparer.Ordinal)
    {
        "--environment", "--source-env", "--target-env", "--profile", "--source-profile", "--target-profile"
    };

    // One or more dashes (also the typographic ones a word processor puts in their place), then a name without spaces,
    // then the end or a value after '=' or ':'. "-- a comment" and "- text" are not options.
    [GeneratedRegex(@"\A(?<name>[-\u2010-\u2015\u2212]+[^\s=:\-\u2010-\u2015\u2212][^\s=:]*)(?:[=:].*)?\z", RegexOptions.Singleline)]
    private static partial Regex OptionLike();

    /// <summary>
    /// What is wrong with the values given to <paramref name="child"/>, one message each. <paramref name="literals"/>
    /// holds the tokens typed after <c>--</c>, which are values whatever they look like.
    /// </summary>
    public static IEnumerable<string> Problems(ParseResult parseResult, SymbolResult child, IReadOnlySet<Token> literals)
    {
        switch (child)
        {
            case OptionResult option:
                foreach (var problem in OptionProblems(parseResult, option, literals))
                {
                    yield return problem;
                }

                break;
            case ArgumentResult argument:
                foreach (var problem in UnknownOptions(argument.Tokens, literals))
                {
                    yield return problem;
                }

                foreach (var problem in NotAMemberName(parseResult, argument, $"<{argument.Argument.Name}>", argument.Argument.ValueType))
                {
                    yield return problem;
                }

                break;
        }
    }

    private static IEnumerable<string> OptionProblems(ParseResult parseResult, OptionResult result, IReadOnlySet<Token> literals)
    {
        var option = result.Option;

        // An option that takes one value leaves a second one over, which the parser reports. One that takes several
        // after a single name would take the misspelled option and its value as two more.
        if (option.AllowMultipleArgumentsPerToken)
        {
            foreach (var problem in UnknownOptions(result.Tokens, literals))
            {
                yield return problem;
            }
        }

        if (TargetOptions.Contains(option.Name) && result.Tokens.Any(token => string.IsNullOrWhiteSpace(token.Value)))
        {
            yield return $"{option.Name} was given without a value. Name the target, or leave the option out to use the saved one";
        }

        foreach (var problem in NotAMemberName(parseResult, result, option.Name, option.ValueType))
        {
            yield return problem;
        }
    }

    private static IEnumerable<string> UnknownOptions(IEnumerable<Token> tokens, IReadOnlySet<Token> literals)
    {
        foreach (var token in tokens)
        {
            if (!literals.Contains(token) && OptionName(token.Value) is { } name)
            {
                // Only the name: what follows '=' may be a secret typed after a misspelled option.
                yield return $"{OptionValueRules.Quote(name)} is not an option of this command. " +
                    "Check its spelling, or put '--' before it if it is a value";
            }
        }
    }

    /// <summary>The option name <paramref name="text"/> starts with when it looks like an option; otherwise null.</summary>
    internal static string? OptionName(string text)
    {
        var match = OptionLike().Match(text);
        return match.Success && !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
            ? match.Groups["name"].Value
            : null;
    }

    private static IEnumerable<string> NotAMemberName(ParseResult parseResult, SymbolResult result, string name, Type valueType)
    {
        var type = valueType.IsArray ? valueType.GetElementType()! : valueType;
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (!type.IsEnum)
        {
            yield break;
        }

        var members = Enum.GetNames(type);
        var wrong = result.Tokens.Where(token => !members.Contains(token.Value, StringComparer.OrdinalIgnoreCase)).ToList();
        if (wrong.Count == 0)
        {
            yield break;
        }

        // An option with its own parser says it better, for example that only some members apply.
        var own = parseResult.Errors.Where(error => error.SymbolResult == result || error.SymbolResult?.Parent == result).ToList();
        if (own.Count > 0)
        {
            foreach (var error in own)
            {
                yield return error.Message;
            }

            yield break;
        }

        foreach (var token in wrong)
        {
            yield return $"{name}: {OptionValueRules.Quote(token.Value)} is not one of {string.Join(", ", members)}";
        }
    }
}
