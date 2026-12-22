using System.CommandLine;
using System.Text.RegularExpressions;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.InputRules;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure.InputRules;

/// <summary>
/// #1792: a command or option that 2.0 removed or renamed is refused with what to use instead, through the real command
/// tree, and the upgrade guide lists the same ones.
/// </summary>
[Trait("Category", "Unit")]
[Collection(EnvironmentVariableMutatingCollection.Name)]
public sealed partial class OldSpellingsTests
{
    private static readonly RootCommand Root = Program.CreateRootCommand(includeInternal: false);

    public static TheoryData<string, string> Spellings()
    {
        var data = new TheoryData<string, string>();
        foreach (var old in OldSpellings.All)
            foreach (var name in old.Names)
                data.Add(old.Command, name);
        return data;
    }

    [Theory]
    [MemberData(nameof(Spellings))]
    public async Task AnOldSpelling_IsRefusedWithWhatToUseInstead_AndNothingElse(string command, string name)
    {
        var old = OldSpellings.All.Single(o => o.Command == command && o.Names.Contains(name));
        string[] path = command.Length == 0 ? [] : command.Split(' ');
        Assert.True(Resolve(path) is { } found && !Has(found, name), $"'{command}' has '{name}', so it is not old");

        // A value that follows may be a secret, so no message repeats it.
        foreach (var args in new string[][] { [.. path, name], [.. path, name, "typed-value"] })
        {
            var (exit, stdout, stderr) = await RunAsync(args);

            Assert.Equal(ExitCodes.InvalidArguments, exit);
            Assert.Equal("", stdout);
            Assert.StartsWith($"Error: {OldSpellings.Message(old, name)}. The command action did not run.", stderr);
            Assert.DoesNotContain("typed-value", stderr);
            Assert.DoesNotContain("Unrecognized", stderr);
        }
    }

    [Theory]
    [InlineData("webresources", "push", "folder", "--force=true")]
    [InlineData("webresources", "push", "folder", "--overwrite-conflicts", "--force:false")]
    public async Task AnOldOptionWithItsValue_IsRefusedTheSameWay(params string[] args)
    {
        var (exit, _, stderr) = await RunAsync(args);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains("'--force' is no longer an option of 'ppds webresources push'", stderr);
    }

    [Fact]
    public async Task TheSameNameOnAnotherCommand_IsNotAnOldSpelling()
    {
        var (_, _, stderr) = await RunAsync(["query", "fetch", "<fetch/>", "--tds"]);

        Assert.Contains("'--tds' is not an option of this command", stderr);
        Assert.DoesNotContain(OldSpellings.GuideUrl, stderr);
    }

    // skills/captured-help is the help of the last released CLI, so what is in it and not in the command tree was removed.
    [Fact]
    public void EverythingRemovedSinceTheLastRelease_IsInTheTable()
    {
        var missing = new List<string>();
        var files = Directory.GetFiles(Path.Combine(PathHelpers.RepoRoot(), "skills", "captured-help"), "ppds_*.txt");
        Assert.True(files.Length > 200, $"only {files.Length} help files found");
        foreach (var file in files.OrderBy(f => f, StringComparer.Ordinal))
        {
            var path = Path.GetFileNameWithoutExtension(file).Split('_')[1..];
            var command = Resolve(path);
            if (command is null)
            {
                // Listed once, for the first part that is gone.
                var known = Enumerable.Range(0, path.Length).First(length => Resolve(path[..(length + 1)]) is null);
                if (!IsListed(string.Join(' ', path[..known]), path[known])) missing.Add(string.Join(' ', path));
                continue;
            }

            foreach (var name in OptionsIn(File.ReadAllText(file)))
            {
                if (!Has(command, name) && !IsListed(string.Join(' ', path), name)) missing.Add($"{string.Join(' ', path)} {name}");
            }
        }

        Assert.True(missing.Count == 0, "Add what replaces them to OldSpellings.All:\n" + string.Join('\n', missing));
    }

    [Fact]
    public void TheUpgradeGuide_HasTheSameTable()
    {
        const string start = "<!-- old-spellings:start -->";
        const string end = "<!-- old-spellings:end -->";
        var guide = File.ReadAllText(Path.Combine(PathHelpers.RepoRoot(), "website", "docs", "guides", "upgrade-to-2.0.md")).ReplaceLineEndings("\n");
        var table = guide[(guide.IndexOf(start, StringComparison.Ordinal) + start.Length)..guide.IndexOf(end, StringComparison.Ordinal)].Trim();

        Assert.True(OldSpellings.ToMarkdown() == table, "Replace the table in website/docs/guides/upgrade-to-2.0.md with:\n" + OldSpellings.ToMarkdown());
    }

    private static bool IsListed(string command, string name) =>
        OldSpellings.All.Any(old => old.Command == command && old.Names.Contains(name));

    private static Command? Resolve(string[] path)
    {
        Command? command = Root;
        foreach (var name in path)
            command = command?.Subcommands.FirstOrDefault(child => child.Name == name || child.Aliases.Contains(name));
        return command;
    }

    private static bool Has(Command command, string name) =>
        command.Options.Concat(Root.Options).Any(option => option.Name == name || option.Aliases.Contains(name)) ||
        command.Subcommands.Any(child => child.Name == name || child.Aliases.Contains(name));

    private static IEnumerable<string> OptionsIn(string help)
    {
        var options = help.ReplaceLineEndings("\n").Split("\nOptions:\n", 2);
        if (options.Length < 2) yield break;
        foreach (Match line in OptionLine().Matches(options[1].Split("\n\n", 2)[0]))
            foreach (var name in line.Groups["names"].Value.Split(", "))
                yield return name;
    }

    [GeneratedRegex(@"^  (?<names>-[^\s,]+(, -[^\s,]+)*)", RegexOptions.Multiline)]
    private static partial Regex OptionLine();

    private static async Task<(int Exit, string Stdout, string Stderr)> RunAsync(string[] args)
    {
        var (originalOut, originalError) = (Console.Out, Console.Error);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var exit = await Program.InvokeAsync(Program.Parse(Root, args));
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }
}
