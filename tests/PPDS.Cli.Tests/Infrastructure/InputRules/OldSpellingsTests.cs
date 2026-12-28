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

    // An option that kept its short name but gave it to another option runs something else than before, without a refusal.
    [Fact]
    public void AShortOptionThatNowBelongsToAnotherOption_IsInTheTable()
    {
        var missing = new List<string>();
        foreach (var file in Directory.GetFiles(Path.Combine(PathHelpers.RepoRoot(), "skills", "captured-help"), "ppds_*.txt").Order(StringComparer.Ordinal))
        {
            var path = Path.GetFileNameWithoutExtension(file).Split('_')[1..];
            if (Resolve(path) is not { } command) continue;
            // The old help lists a short name twice where two options had it. The first one got it.
            var before = OptionLinesIn(File.ReadAllText(file))
                .SelectMany(names => names.Where(name => name.Length == 2).Select(alias => (Alias: alias, Names: names))).DistinctBy(option => option.Alias);
            foreach (var (alias, names) in before)
            {
                var now = command.Options.Concat(Root.Options).FirstOrDefault(option => option.Name == alias || option.Aliases.Contains(alias));
                if (now is null || names.Any(name => name != alias && (now.Name == name || now.Aliases.Contains(name)))) continue;
                var said = OldSpellings.All.Any(old => old.Command == string.Join(' ', path) && old.Names.Intersect(names).Any() &&
                    old.Instead.Contains($"`{alias}` is now short for `{now.Name}`", StringComparison.Ordinal)) ||
                    OldSpellings.ShortOptions.Any(old => old.Name == alias && names.Contains(old.Was) && old.Now == now.Name && old.Commands.Contains(string.Join(' ', path)));
                if (!said) missing.Add($"{string.Join(' ', path)} {alias}: was {string.Join(", ", names)}, now {now.Name}");
            }
        }

        Assert.True(missing.Count == 0, "Say in OldSpellings.All what the short option means now:\n" + string.Join('\n', missing));
    }

    // A later rename must not leave the table pointing at a name that is gone.
    [Fact]
    public void WhatTheTablePointsTo_Exists()
    {
        var missing = new List<string>();
        foreach (var old in OldSpellings.All)
        {
            var named = QuotedText().Matches(old.Instead).Select(match => match.Groups[1].Value.Split(' ')).ToList();
            var targets = named.Select(words => Resolve(words[0] == "ppds" ? words[1..] : words[..^words.Count(word => word.StartsWith('-'))]))
                .OfType<Command>().Prepend(Resolve(old.Command.Split(' ', StringSplitOptions.RemoveEmptyEntries))!).ToList();
            foreach (var words in named.Where(words => char.IsAsciiLetterLower(words[0][0])))
            {
                if (Resolve((words[0] == "ppds" ? words[1..] : words).TakeWhile(word => !word.StartsWith('-')).ToArray()) is null) missing.Add($"{old.Command}: {string.Join(' ', words)}");
            }

            missing.AddRange(named.SelectMany(words => words).Where(word => word.StartsWith('-') && !targets.Any(target => Has(target, word)))
                .Select(option => $"{old.Command}: {option}"));
        }

        Assert.True(missing.Count == 0, "These are named as the replacement and do not exist:\n" + string.Join('\n', missing));
    }

    [GeneratedRegex("`([^`]+)`")]
    private static partial Regex QuotedText();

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
        OldSpellings.All.Any(old => old.Command == command && old.Names.Contains(name)) ||
        OldSpellings.ShortOptions.Any(old => old.Commands.Contains(command) && old.Name == name);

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

    private static IEnumerable<string> OptionsIn(string help) => OptionLinesIn(help).SelectMany(names => names);

    private static IEnumerable<string[]> OptionLinesIn(string help)
    {
        var options = help.ReplaceLineEndings("\n").Split("\nOptions:\n", 2);
        if (options.Length < 2) yield break;
        foreach (Match line in OptionLine().Matches(options[1].Split("\n\n", 2)[0]))
            yield return line.Groups["names"].Value.Split(", ");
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
