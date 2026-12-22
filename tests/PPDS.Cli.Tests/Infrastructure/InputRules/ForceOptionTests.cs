using System.CommandLine;
using PPDS.Cli.Infrastructure.InputRules;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure.InputRules;

/// <summary>#1710: <c>--force</c> skips the confirmation and does nothing else, on every command that has it.</summary>
[Trait("Category", "Unit")]
[Collection(EnvironmentVariableMutatingCollection.Name)]
public sealed class ForceOptionTests
{
    private static readonly RootCommand Root = Program.CreateRootCommand(includeInternal: true);

    [Fact]
    public void Force_OnlySkipsTheConfirmation()
    {
        var found = Commands(Root)
            .SelectMany(command => command.Options.Where(option => option.Name == "--force").Select(option => (command, option))).ToList();

        Assert.True(found.Count >= 15, $"only {found.Count} found");
        var other = found.Where(f => f.option.Description?.StartsWith("Skip confirmation prompt", StringComparison.Ordinal) != true)
            .Select(f => $"{f.command.Name}: {f.option.Description}").ToList();
        Assert.True(other.Count == 0, "Give an option that does more than skip the confirmation its own name:\n" + string.Join('\n', other));
    }

    // -f was short for --force on these. It is short for --output-format now, which needs a value, so nothing runs.
    [Theory]
    [InlineData("custom-apis unregister sample")]
    [InlineData("plugins download assembly Sample")]
    [InlineData("plugins download package Sample")]
    [InlineData("plugins extract --input sample.dll")]
    [InlineData("plugins unregister step Sample")]
    [InlineData("service-endpoints unregister sample")]
    public void TheOldShortForm_IsRefused(string command)
    {
        foreach (var args in new[] { $"{command} -f", command.Insert(command.IndexOf(' ', command.IndexOf(' ') + 1), " -f") })
        {
            Assert.True(Program.Parse(Root, args.Split(' ')).Errors.Count > 0, args);
        }
    }

    private static IEnumerable<Command> Commands(Command command) =>
        command.Subcommands.SelectMany(Commands).Prepend(command);
}
