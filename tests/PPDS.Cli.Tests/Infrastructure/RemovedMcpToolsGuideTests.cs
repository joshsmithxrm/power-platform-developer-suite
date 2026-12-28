using System.CommandLine;
using System.Text.RegularExpressions;
using FluentAssertions;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure;

/// <summary>
/// The upgrade guide says which CLI command replaces a removed MCP tool. The MCP server says the same: its own test
/// compares the two tables. Here every command named in the table must exist.
/// </summary>
[Trait("Category", "Unit")]
public sealed partial class RemovedMcpToolsGuideTests
{
    [Fact]
    public void EveryCommandNamedForARemovedTool_Exists()
    {
        const string start = "<!-- removed-tools:start -->", end = "<!-- removed-tools:end -->";
        var text = File.ReadAllText(Path.Combine(PathHelpers.RepoRoot(), "website", "docs", "guides", "upgrade-to-2.0.md"));
        var table = text[text.IndexOf(start, StringComparison.Ordinal)..text.IndexOf(end, StringComparison.Ordinal)];
        var commands = CommandPattern().Matches(table).Select(m => m.Groups[1].Value).ToList();
        commands.Should().HaveCountGreaterThan(20);

        foreach (var command in commands)
        {
            Command at = Program.CreateRootCommand(includeInternal: false);
            foreach (var word in command.Split(' '))
            {
                at = at.Subcommands.FirstOrDefault(c => c.Name == word)
                    ?? throw new Xunit.Sdk.XunitException($"'ppds {command}' does not exist: '{word}' is not a command of '{at.Name}'.");
            }
            at.Subcommands.Should().BeEmpty($"'ppds {command}' must be a command that runs, not a group");
        }
    }

    [GeneratedRegex("`ppds ([a-z -]+)`")]
    private static partial Regex CommandPattern();
}
