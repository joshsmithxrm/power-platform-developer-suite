using System.CommandLine;
using PPDS.DocsGen.Cli.Tests.FixtureCli.Commands.Auth;
using PPDS.DocsGen.Cli.Tests.FixtureCli.Commands.Env;
using PPDS.DocsGen.Cli.Tests.FixtureCli.Commands.Query;

namespace PPDS.DocsGen.Cli.Tests.FixtureCli;

/// <summary>Builds the command tree the way the CLI does. The generator finds it by its name.</summary>
public static class Program
{
    internal static RootCommand CreateRootCommand(bool includeInternal)
    {
        var root = new RootCommand("Fixture CLI");
        root.Subcommands.Add(AuthCommandGroup.Create());
        root.Subcommands.Add(EnvCommandGroup.Create());
        root.Subcommands.Add(new Command("org", "Environment management commands (alias for 'env')")
        {
            new Command("list", "List known environments."),
        });
        root.Subcommands.Add(QueryCommandGroup.Create());
        root.Subcommands.Add(CreatePublish());
        if (includeInternal)
        {
            root.Subcommands.Add(new Command("internal", "Must never appear in generated docs."));
        }

        return root;
    }

    // Runs by itself and has no subcommands, as 'ppds publish' does.
    private static Command CreatePublish()
    {
        var names = new Argument<string[]>("names")
        {
            Description = "What to publish.",
            Arity = ArgumentArity.ZeroOrMore,
        };
        var command = new Command("publish", "Publish changes.")
        {
            names,
            new Option<bool>("--all") { Description = "Publish everything." },
        };
        command.SetAction(_ => 0);
        return command;
    }
}
