using System.CommandLine;

namespace PPDS.DocsGen.Cli.Tests.FixtureCli.Commands.Query;

// A group inside a group. It has the shape and the name of a top-level group, but its commands are only reachable below
// 'query'. It also runs by itself, with an argument that its subcommands do not take.
public static class HistoryCommandGroup
{
    public static Command Create()
    {
        var command = new Command("history", "Show one past query, or clear them all.")
        {
            new Argument<int>("number") { Description = "Number of the past query." },
        };
        command.SetAction(_ => 0);
        command.Subcommands.Add(new Command("clear", "Clear all past queries."));
        return command;
    }
}
