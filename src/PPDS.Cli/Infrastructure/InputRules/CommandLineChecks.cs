using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using System.Text.RegularExpressions;

namespace PPDS.Cli.Infrastructure.InputRules;

/// <summary>
/// Checks made on every command line, whatever the command. They look at the shape of an option or argument, so a new
/// command is covered without declaring anything:
/// <list type="bullet">
/// <item>text that looks like an option is not taken as a value (#2121, #2238), nor is one of the command's own options
/// after <c>--</c> taken as one more name in a list; <see cref="FindUnknownOptions"/>;</item>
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

    /// <summary>
    /// The options whose value is a secret. Text that may be such a value is not repeated in a message: what stands directly
    /// behind the option without a space, and what is left over behind its value (a password with a space, without quotes).
    /// </summary>
    internal static readonly IReadOnlySet<string> SecretOptions = new HashSet<string>(StringComparer.Ordinal)
    {
        "--password", "--clientSecret", "--certificatePassword", "--auth-value", "--sas-key", "--secure-config"
    };

    // One or more dashes (also the typographic ones a word processor puts in their place), then a name without spaces,
    // then the end or a value after '=' or ':'. "-- a comment" and "- text" are not options.
    [GeneratedRegex(@"\A(?<name>[-\u2010-\u2015\u2212]+[^\s=:\-\u2010-\u2015\u2212][^\s=:]*)(?:[=:].*)?\z", RegexOptions.Singleline)]
    private static partial Regex OptionLike();

    /// <summary>
    /// The parser takes a word that starts with '@' for a file with more of the command line. Behind an option for a secret
    /// it is the secret, so the two are joined with '=', where the parser does not look for a file.
    /// </summary>
    internal static IReadOnlyList<string> KeepSecretsAsTyped(IReadOnlyList<string> args)
    {
        var kept = new List<string>(args.Count);
        var literal = false;
        foreach (var arg in args)
        {
            if (!literal && arg.StartsWith('@') && kept.Count > 0 && SecretOptions.Contains(kept[^1]))
            {
                kept[^1] += "=" + arg;
                continue;
            }

            literal |= arg == "--";
            kept.Add(arg);
        }

        return kept;
    }

    /// <summary>
    /// How a command line is read: short options are not bundled (#2121), and a file named with '@' that cannot be read is
    /// refused without its name, which may be a secret behind a misspelled option.
    /// </summary>
    internal static ParserConfiguration ParserConfiguration()
    {
        var configuration = new ParserConfiguration { EnablePosixBundling = false };
        var read = configuration.ResponseFileTokenReplacer!;
        configuration.ResponseFileTokenReplacer = (string name, out IReadOnlyList<string>? words, out string? error) =>
        {
            if (read(name, out words, out error)) return true;
            if (!string.IsNullOrWhiteSpace(error))
            {
                error = "A word that starts with '@' names a file with more of the command line, and that file cannot be read. " +
                    "The word is not shown, because it may be a secret. To use it as the value of an option, write --option=@value.";
            }

            return false;
        };
        return configuration;
    }

    /// <summary>
    /// What is wrong with the values given to <paramref name="child"/>, one message each.
    /// </summary>
    public static IEnumerable<string> Problems(ParseResult parseResult, SymbolResult child)
    {
        switch (child)
        {
            case OptionResult option:
                foreach (var problem in OptionProblems(parseResult, option))
                {
                    yield return problem;
                }

                break;
            case ArgumentResult argument:
                foreach (var problem in NotAMemberName(parseResult, argument, $"<{argument.Argument.Name}>", argument.Argument.ValueType))
                {
                    yield return problem;
                }

                break;
        }
    }

    private static IEnumerable<string> OptionProblems(ParseResult parseResult, OptionResult result)
    {
        var option = result.Option;

        if (TargetOptions.Contains(option.Name) && result.Tokens.Any(token => string.IsNullOrWhiteSpace(token.Value)))
        {
            yield return $"{option.Name} was given without a value. Name the target, or leave the option out to use the saved one";
        }

        foreach (var problem in NotAMemberName(parseResult, result, option.Name, option.ValueType))
        {
            yield return problem;
        }
    }

    /// <summary>What <see cref="FindUnknownOptions"/> found.</summary>
    /// <param name="Problems">What is wrong, one message each.</param>
    /// <param name="Withheld">
    /// Text the parser could not place and that may be the value of an unknown option, so perhaps a secret. The parser's
    /// own messages repeat it, and must not be shown.
    /// </param>
    /// <param name="IsOldCommand">Whether the command itself is one 2.0 removed, so that every other error only follows from that.</param>
    internal sealed record UnknownOptions(IReadOnlyList<string> Problems, IReadOnlySet<string> Withheld, bool IsOldCommand);

    /// <summary>
    /// Finds text that looks like an option and is none: taken as a value, or left over. Text typed after <c>--</c> is a
    /// value whatever it looks like, except the command's own options in a list of names: there <c>-- --environment X</c>
    /// would be two more names, and the command would go on against the saved environment.
    /// </summary>
    public static UnknownOptions FindUnknownOptions(ParseResult parseResult)
    {
        var command = parseResult.CommandResult;
        // Reference comparison: the same text may stand both before and after '--'.
        var literals = parseResult.Tokens.SkipWhile(token => token.Type != TokenType.DoubleDash)
            .ToHashSet<Token>(ReferenceEqualityComparer.Instance);
        var arguments = new HashSet<Token>(ReferenceEqualityComparer.Instance);
        var lists = new HashSet<Token>(ReferenceEqualityComparer.Instance);
        for (SymbolResult? result = command; result is not null; result = result.Parent)
        {
            foreach (var child in (result as CommandResult)?.Children ?? [])
            {
                switch (child)
                {
                    case ArgumentResult argument:
                        arguments.UnionWith(argument.Tokens);
                        if (argument.Argument.Arity.MaximumNumberOfValues > 1) lists.UnionWith(argument.Tokens);
                        break;
                    // An option that takes one value leaves a second one over. One that takes several after a single name
                    // would take the misspelled option and its value as two more.
                    case OptionResult { Option.AllowMultipleArgumentsPerToken: true } option:
                        lists.UnionWith(option.Tokens);
                        break;
                }
            }
        }

        var leftOver = parseResult.UnmatchedTokens.ToHashSet(StringComparer.Ordinal);
        var own = OwnOptions(command).SelectMany(option => option.Aliases.Append(option.Name)).ToHashSet(StringComparer.Ordinal);
        var secret = OwnOptions(command).Where(option => SecretOptions.Contains(option.Name)).SelectMany(option => option.Aliases.Append(option.Name))
            .Concat(OldSpellings.ShortNamesOf(command, SecretOptions)).ToHashSet(StringComparer.Ordinal);
        // The secret option that was typed last, and what was left over behind it.
        string? lastSecret = null;
        var behindSecret = new HashSet<string>(StringComparer.Ordinal);
        var problems = new List<string>();
        var before = new HashSet<string>(StringComparer.Ordinal);
        var after = new HashSet<string>(StringComparer.Ordinal);
        var found = false;
        var unknownCommand = false;
        // Whether the last token was an unknown option without a value, so that the next one may be its value.
        var awaitingValue = false;
        foreach (var token in parseResult.Tokens)
        {
            var mayBeValue = awaitingValue;
            awaitingValue = false;
            if (token.Type == TokenType.Option)
            {
                lastSecret = secret.Contains(token.Value) ? token.Value : null;
            }
            else if (token.Type == TokenType.Argument && !literals.Contains(token) && token.Value.StartsWith("--", StringComparison.Ordinal) &&
                OptionName(token.Value) is not null && leftOver.Contains(token.Value))
            {
                // More likely a misspelled option than a part of the secret, so it is named below. What follows it is not.
                lastSecret = null;
            }
            else if (lastSecret is not null && token.Type == TokenType.Argument && leftOver.Contains(token.Value))
            {
                if (behindSecret.Count == 0)
                {
                    problems.Add($"The text behind the value of '{lastSecret}' is not an option of this command. It is not shown, because it may be part of a secret. Put quotes around a value with spaces");
                }

                behindSecret.Add(token.Value);
                continue;
            }

            // Never the text after '=': it may be a secret typed after a misspelled option.
            if (OptionName(token.Value) is { } name)
            {
                if (literals.Contains(token))
                {
                    if (lists.Contains(token) && own.Contains(name))
                    {
                        problems.Add($"{OptionValueRules.Quote(name)} comes after '--', so it would be taken as a name. Put the options before '--'");
                    }
                }
                else if (arguments.Contains(token) || lists.Contains(token) || (token.Type == TokenType.Argument && leftOver.Contains(token.Value)))
                {
                    found = true;
                    // Also when this text may itself be a value, and after a '=' with nothing behind it: a second mistyped
                    // option is then reported on the next run, which is better than showing a secret.
                    awaitingValue = token.Value.Length <= name.Length + 1;
                    // A secret can start with a dash, so what follows an unknown option is not named.
                    // "-password" is an option with a dash too few, not a value behind '-p'.
                    var dashTooFew = own.Contains("--" + name.TrimStart('-'));
                    if (!unknownCommand && !mayBeValue && !dashTooFew && Joined(secret, token.Value) is { } option)
                    {
                        problems.Add($"The text directly behind '{option}' is not shown, because it may be a secret. Put a space or '=' between an option and its value");
                        if (OldSpellings.Refusal(command, option) is { } moved) problems.Add(moved);
                    }
                    else if (!unknownCommand && !mayBeValue)
                    {
                        problems.Add(OldSpellings.Refusal(command, name) ??
                            $"{OptionValueRules.Quote(name)} is not an option of this command" + Closest(name, OwnOptions(command)) +
                            (arguments.Contains(token) ? ". If it is a value, put the options first, then '--' and the value" : ""));
                    }
                }
            }
            else if (!found && command.Command.Subcommands.Count > 0 && leftOver.Contains(token.Value))
            {
                // The options that follow belong to the command that was meant, so they are not reported as well.
                if (!unknownCommand && OldSpellings.Refusal(command, token.Value) is { } old)
                {
                    return new UnknownOptions([old], new HashSet<string>(), IsOldCommand: true);
                }

                unknownCommand = true;
            }

            (found ? after : before).Add(token.Value);
        }

        after.IntersectWith(leftOver);
        behindSecret.UnionWith(found ? after : []);
        return new UnknownOptions(problems, behindSecret, IsOldCommand: false);
    }

    /// <summary>The secret option that <paramref name="text"/> starts with when its value follows without a space.</summary>
    private static string? Joined(IEnumerable<string> secret, string text) =>
        secret.Where(name => text.Length > name.Length && text[name.Length] is not ('=' or ':') && text.StartsWith(name, StringComparison.OrdinalIgnoreCase))
            .MaxBy(name => name.Length);

    /// <summary>The options the command takes, also those it inherits.</summary>
    private static IEnumerable<Option> OwnOptions(CommandResult command)
    {
        for (SymbolResult? result = command; result is not null; result = result.Parent)
        {
            if (result is CommandResult { Command: var owner })
            {
                foreach (var option in owner.Options.Where(option => owner == command.Command || option.Recursive))
                {
                    yield return option;
                }
            }
        }
    }

    private static string Closest(string name, IEnumerable<Option> options)
    {
        var typed = name.TrimStart('-', '\u2010', '\u2011', '\u2012', '\u2013', '\u2014', '\u2015', '\u2212');
        var closest = options.Where(option => !option.Hidden)
            .Select(option => (option.Name, Distance: Distance(typed, option.Name.TrimStart('-'))))
            .OrderBy(candidate => candidate.Distance).FirstOrDefault();
        return closest.Name is not null && closest.Distance <= typed.Length / 3
            ? $"; the closest is '{closest.Name}'"
            : "";
    }

    /// <summary>How many letters to add, remove or replace to turn one text into the other, ignoring case.</summary>
    internal static int Distance(string first, string second)
    {
        var row = Enumerable.Range(0, second.Length + 1).ToArray();
        for (var i = 1; i <= first.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= second.Length; j++)
            {
                var replace = diagonal + (char.ToUpperInvariant(first[i - 1]) == char.ToUpperInvariant(second[j - 1]) ? 0 : 1);
                diagonal = row[j];
                row[j] = Math.Min(replace, Math.Min(row[j], row[j - 1]) + 1);
            }
        }

        return row[^1];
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
