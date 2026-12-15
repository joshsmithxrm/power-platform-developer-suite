using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Invocation;
using System.CommandLine.Parsing;

namespace PPDS.Cli.Infrastructure;

/// <summary>
/// Transforms required option display from (REQUIRED) suffix to [Required] prefix.
/// The default suffix can wrap awkwardly in narrow terminals; inline prefix is more scannable.
/// </summary>
public static class HelpCustomization
{
    public static void ApplyRequiredOptionStyle(Command command)
    {
        ApplyToCommand(command);
    }

    private static void ApplyToCommand(Command command)
    {
        var requiredOptions = new List<Option>();

        foreach (var option in command.Options)
        {
            if (option.Required)
            {
                requiredOptions.Add(option);

                var originalDescription = option.Description ?? string.Empty;
                if (!originalDescription.StartsWith("[Required]"))
                {
                    option.Description = $"[Required] {originalDescription}".Trim();
                }

                // Required=false hides the default suffix; we show [Required] in description instead
                option.Required = false;
            }
        }

        // Option validators only run when the option is present on command line,
        // so we need command-level validation to catch missing required options
        if (requiredOptions.Count > 0)
        {
            command.Validators.Add(result =>
            {
                foreach (var option in requiredOptions)
                {
                    var optionResult = result.GetResult(option);
                    if (optionResult is null || optionResult.Tokens.Count == 0)
                    {
                        result.AddError($"Option '{option.Name}' is required.");
                    }
                }
            });
        }

        foreach (var subcommand in command.Subcommands)
        {
            ApplyToCommand(subcommand);
        }
    }

    /// <summary>
    /// Leaves the arguments of a command's parents out of that command's help (#2027).
    /// System.CommandLine prints each parent's arguments in a subcommand's usage line and argument list
    /// (<c>metadata optionset [&lt;name&gt;] update</c>), but in this CLI a parent's argument is a read
    /// lookup that every verb refuses before it (#1651, #2000; a unit test walks the tree to keep it so).
    /// The parent's own help is unchanged. The help option's action also renders the help shown after a
    /// parse error, so both paths are covered.
    /// </summary>
    public static void OmitParentArgumentsFromSubcommandHelp(RootCommand rootCommand)
    {
        foreach (var helpOption in rootCommand.Options.OfType<HelpOption>())
        {
            if (helpOption.Action is SynchronousCommandLineAction inner and not SubcommandHelpAction)
            {
                helpOption.Action = new SubcommandHelpAction(inner);
            }
        }
    }

    /// <summary>
    /// Wraps the built-in help action: hides the parents' arguments only while the help is written, so
    /// parsing, completion and the parent's own help still see them.
    /// </summary>
    private sealed class SubcommandHelpAction(SynchronousCommandLineAction inner) : SynchronousCommandLineAction
    {
        public override bool ClearsParseErrors => inner.ClearsParseErrors;

        public override bool Terminating => inner.Terminating;

        public override int Invoke(ParseResult parseResult)
        {
            var hidden = new List<Argument>();
            for (var parent = parseResult.CommandResult.Parent as CommandResult; parent != null; parent = parent.Parent as CommandResult)
            {
                foreach (var argument in parent.Command.Arguments)
                {
                    if (!argument.Hidden)
                    {
                        argument.Hidden = true;
                        hidden.Add(argument);
                    }
                }
            }

            try
            {
                return inner.Invoke(parseResult);
            }
            finally
            {
                foreach (var argument in hidden)
                {
                    argument.Hidden = false;
                }
            }
        }
    }
}
