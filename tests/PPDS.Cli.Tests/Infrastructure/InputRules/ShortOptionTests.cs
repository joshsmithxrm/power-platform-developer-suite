using System.CommandLine;
using System.CommandLine.Completions;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.InputRules;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure.InputRules;

/// <summary>
/// #1536, #1671: a short option means the same on every command, and a command line that uses one with the meaning it had
/// before 2.0 is refused, never run against something else.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class ShortOptionTests
{
    private const string Target = "https://fixture.example.test";
    private static readonly RootCommand Root = Program.CreateRootCommand(includeInternal: true);

    [Fact]
    public void AShortOption_HasOneMeaningOnEveryCommand()
    {
        var meanings = Commands(Root).SelectMany(c => c.Command.Options)
            .SelectMany(option => Names(option).Where(IsShort).Select(name => (Short: name, Long: LongName(option))))
            .GroupBy(use => use.Short, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(use => use.Long).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());

        Assert.True(meanings.Count > 20, $"only {meanings.Count} found");
        var several = meanings.Where(meaning => meaning.Value.Length > 1).Select(meaning => $"{meaning.Key}: {string.Join(", ", meaning.Value)}").ToList();
        Assert.True(several.Count == 0, "Leave the short form out where it has another meaning elsewhere:\n" + string.Join('\n', several));
    }

    [Fact]
    public void EveryEnvironmentOption_HasTheSameShortForms()
    {
        var options = Commands(Root).SelectMany(c => c.Command.Options.Where(option => option.Name == "--environment").Select(option => (c.Path, Option: option))).ToList();

        Assert.True(options.Count > 100, $"only {options.Count} found");
        Assert.Empty(options.Where(o => !o.Option.Aliases.Order(StringComparer.Ordinal).SequenceEqual(["-e", "-env"])).Select(o => o.Path));
    }

    [Theory]
    [InlineData("data delete --entity account --id 11111111-1111-1111-1111-111111111111")]
    [InlineData("metadata attribute delete --solution S --entity account --column new_x")]
    [InlineData("metadata entity update account --solution S --display-name X")]
    [InlineData("views list --entity account")]
    [InlineData("solutions list")]
    public void MinusE_NamesTheEnvironment(string line)
    {
        foreach (var name in new[] { "-e", "-env", "--environment" })
        {
            var parsed = Program.Parse(Root, [.. line.Split(' '), name, Target]);

            Assert.Empty(parsed.Errors);
            Assert.Equal(Target, parsed.GetValue(Assert.IsType<Option<string?>>(parsed.CommandResult.Command.Options.Single(o => o.Name == "--environment"))));
        }
    }

    public static TheoryData<string, string> OldUses()
    {
        var data = new TheoryData<string, string>();
        foreach (var old in OldSpellings.ShortOptions)
            foreach (var command in old.Commands)
                data.Add(command, old.Name);
        return data;
    }

    [Theory]
    [MemberData(nameof(OldUses))]
    public void AnOldUse_IsRefusedWithTheLongOption(string command, string name)
    {
        var old = OldSpellings.ShortOptions.Single(o => o.Name == name && o.Commands.Contains(command));
        Assert.Contains(Find(command).Options, o => o.Name == old.Was);
        Assert.Equal(old.Now, Find(command).Options.SingleOrDefault(o => Names(o).Contains(name))?.Name);

        var (exit, stdout, stderr) = Check([.. command.Split(' '), name, "typed-value"]);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Equal("", stdout);
        Assert.Contains($"Use '{old.Was}' (see {OldSpellings.GuideUrl})", stderr, StringComparison.Ordinal);
        // What follows a short option that is gone may be a secret ('auth create -p').
        if (old.Now is null) Assert.DoesNotContain("typed-value", stderr, StringComparison.Ordinal);
    }

    public static TheoryData<string, string> MovedUses()
    {
        var data = new TheoryData<string, string>();
        foreach (var old in OldSpellings.ShortOptions.Where(o => o.Now is not null))
            foreach (var command in old.Commands)
                data.Add(command, old.Name);
        return data;
    }

    // The danger is a line that was complete before: with the short option it must not run with another environment or format.
    [Theory]
    [MemberData(nameof(MovedUses))]
    public void ALineThatWasComplete_IsRefused_WhereTheShortOptionStandsForSomethingElseNow(string command, string name)
    {
        var old = OldSpellings.ShortOptions.Single(o => o.Name == name && o.Commands.Contains(command));
        var line = CompleteLine(command, old.Was);
        Assert.True(Program.Parse(Root, line).Errors.Count == 0, "The line must be right with the long option: " +
            string.Join(' ', line) + "\n" + string.Join('\n', Program.Parse(Root, line).Errors.Select(e => e.Message)));

        var (exit, _, stderr) = Check(line.Select(text => text == old.Was ? name : text).ToArray());

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains($"'{name}' is short for '{old.Now}' now, not for '{old.Was}'. Use '{old.Was}'", stderr, StringComparison.Ordinal);

        // Scripts mostly name the environment too.
        string[] both = [.. line.Select(text => text == old.Was ? name : text), old.Now!, .. old.Now switch { "--environment" => new[] { Target }, "--output-format" => ["Json"], _ => [] }];
        foreach (var args in new[] { both, [.. command.Split(' '), .. both[both.ToList().IndexOf(old.Now!)..], .. both[command.Split(' ').Length..both.ToList().IndexOf(old.Now!)]] })
        {
            (exit, _, stderr) = Check(args);
            Assert.Equal(ExitCodes.InvalidArguments, exit);
            Assert.Contains($"not for '{old.Was}'. Use '{old.Was}'", stderr, StringComparison.Ordinal);
        }
    }

    // It was complete without -e, so nothing is missing now.
    [Theory]
    [InlineData("metadata entity update account -e Account --solution S --display-name X")]
    [InlineData("metadata entity account update -e account --solution S --display-name X")]
    public void ATableNamedTwice_IsRefused(string line)
    {
        var (exit, _, stderr) = Check(line.Split(' '));

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains("'-e' is short for '--environment' now, not for '--entity'", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void TheUpgradeGuide_HasTheSameShortOptions()
    {
        const string start = "<!-- old-short-options:start -->";
        const string end = "<!-- old-short-options:end -->";
        var guide = File.ReadAllText(Path.Combine(PathHelpers.RepoRoot(), "website", "docs", "guides", "upgrade-to-2.0.md")).ReplaceLineEndings("\n");
        var table = guide[(guide.IndexOf(start, StringComparison.Ordinal) + start.Length)..guide.IndexOf(end, StringComparison.Ordinal)].Trim();

        Assert.True(OldSpellings.ShortOptionsToMarkdown() == table,
            "Replace the table in website/docs/guides/upgrade-to-2.0.md with:\n" + OldSpellings.ShortOptionsToMarkdown());
    }

    [Fact]
    public void TheInternalGroup_IsThereOnlyWhenAskedFor()
    {
        Assert.Contains(Root.Subcommands, c => c.Name == "internal");
        Assert.DoesNotContain(Program.CreateRootCommand(includeInternal: false).Subcommands, c => c.Name == "internal");
    }

    // What a command needs besides its required options.
    private static readonly Dictionary<string, string[]> AlsoNeeded = new(StringComparer.Ordinal)
    {
        ["data delete"] = ["--id", "11111111-1111-1111-1111-111111111111"],
        ["data update"] = ["--id", "11111111-1111-1111-1111-111111111111", "--set", "name=x"],
    };

    private static string[] CompleteLine(string path, string was)
    {
        var command = Find(path);
        var line = path.Split(' ').ToList();
        if (AlsoNeeded.TryGetValue(path, out var more)) line.AddRange(more);
        foreach (var option in command.Options.Where(option => option.Name == was || (option.Description?.StartsWith("[Required]", StringComparison.Ordinal) == true && !line.Contains(option.Name))))
        {
            line.Add(option.Name);
            if (option.ValueType != typeof(bool)) line.Add(Sample(option));
        }

        return [.. line];
    }

    private static string Sample(Option option) =>
        option.ValueType == typeof(FileInfo) ? typeof(Program).Assembly.Location
        : option.ValueType == typeof(int) || option.ValueType == typeof(int?) ? "1"
        : option.GetCompletions(CompletionContext.Empty).FirstOrDefault()?.Label ?? "account";

    private static Command Find(string path) =>
        path.Split(' ').Aggregate((Command)Root, (command, name) => command.Subcommands.Single(child => child.Name == name));

    private static bool IsShort(string name) => name.Length > 1 && name[0] == '-' && name[1] != '-';

    private static IEnumerable<string> Names(Option option) => option.Aliases.Append(option.Name).Distinct(StringComparer.Ordinal);

    private static string LongName(Option option) => Names(option).First(name => name.StartsWith("--", StringComparison.Ordinal));

    private static IEnumerable<(string Path, Command Command)> Commands(Command command, string path = "") =>
        command.Subcommands.SelectMany(child => Commands(child, $"{path} {child.Name}".Trim())).Prepend((path, command));

    private static (int Exit, string Stdout, string Stderr) Check(string[] args)
    {
        var (originalOut, originalError) = (Console.Out, Console.Error);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            // Only the check, never the command: a line that is not refused must not run from a test.
            var exit = OptionValueRules.Refusal(Program.Parse(Root, args)) ?? -1;
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }
}
