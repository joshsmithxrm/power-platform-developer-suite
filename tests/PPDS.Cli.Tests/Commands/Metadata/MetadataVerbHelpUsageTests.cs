using System.CommandLine;
using System.Text.RegularExpressions;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Metadata;

/// <summary>
/// #2027: the help of a verb under a command that takes a lookup argument (<c>metadata optionset</c>,
/// <c>metadata entity</c>) printed the parent's argument before the verb (<c>optionset [&lt;name&gt;] update</c>),
/// a form every such verb refuses (#1651, #2000). Each help is rendered through the real command tree, and the
/// usage it shows is parsed back: it must be accepted, and the parent's argument must not appear.
/// The verbs are found by walking the tree, so a new parent built the same way is checked too.
/// </summary>
[Trait("Category", "Unit")]
public sealed partial class MetadataVerbHelpUsageTests
{
    private const string Sample = "sample";

    /// <summary>Every verb whose parent (or a further ancestor) takes an argument, as its command path.</summary>
    public static TheoryData<string> VerbsUnderAParentWithAnArgument()
    {
        var data = new TheoryData<string>();
        foreach (var path in VerbPaths())
            data.Add(path);
        return data;
    }

    private static List<string> VerbPaths()
    {
        var paths = new List<string>();
        foreach (var (path, command) in Walk(CreateRoot(), []))
        {
            if (command.Arguments.Count > 0 && command.Subcommands.Count > 0)
            {
                foreach (var verb in command.Subcommands)
                    paths.Add(string.Join(' ', [.. path, verb.Name]));
            }
        }

        return paths;
    }

    /// <summary>Every command that takes an argument and also has subcommands, as its command path.</summary>
    public static TheoryData<string> ParentsWithAnArgument()
    {
        var data = new TheoryData<string>();
        foreach (var (path, command) in Walk(CreateRoot(), []))
        {
            if (command.Arguments.Count > 0 && command.Subcommands.Count > 0)
                data.Add(string.Join(' ', path));
        }

        return data;
    }

    [Fact]
    public void TheWalkFindsTheOptionSetAndEntityVerbs()
    {
        var verbs = VerbPaths();

        Assert.Contains("metadata optionset update", verbs);
        Assert.Contains("metadata optionset reorder", verbs);
        Assert.Contains("metadata entity create", verbs);
        Assert.Contains("metadata entity update", verbs);
        Assert.Contains("metadata entity remove-statusreason", verbs);
    }

    [Theory]
    [MemberData(nameof(VerbsUnderAParentWithAnArgument))]
    public void VerbHelp_ShowsOnlyAFormTheParserAccepts(string commandPath)
    {
        var root = CreateRoot();
        var path = commandPath.Split(' ');
        var verb = Resolve(root, path);
        var ancestors = Ancestors(root, path);

        var (exit, help) = Render(root, [.. path, "--help"]);
        Assert.Equal(0, exit);

        AssertShowsOnlyTheVerbsOwnForm(root, path, verb, ancestors, help);
    }

    [Theory]
    [MemberData(nameof(VerbsUnderAParentWithAnArgument))]
    public void VerbHelpAfterAParseError_ShowsOnlyAFormTheParserAccepts(string commandPath)
    {
        var root = CreateRoot();
        var path = commandPath.Split(' ');
        var verb = Resolve(root, path);
        var ancestors = Ancestors(root, path);

        // The bare verb is missing a required option or argument, so the parser prints the errors and then the help.
        // Never invoke a command line that parses cleanly: that would run the verb.
        Assert.NotEmpty(root.Parse(path).Errors);
        var (exit, help) = Render(root, path);
        Assert.Equal(1, exit);

        AssertShowsOnlyTheVerbsOwnForm(root, path, verb, ancestors, help);
    }

    [Theory]
    [MemberData(nameof(ParentsWithAnArgument))]
    public void ParentHelp_StillShowsTheLookupForm(string commandPath)
    {
        var root = CreateRoot();
        var path = commandPath.Split(' ');
        var parent = Resolve(root, path);

        var (exit, help) = Render(root, [.. path, "--help"]);
        Assert.Equal(0, exit);

        var usage = UsageTokens(help);
        Assert.Equal(root.Name, usage[0]);
        Assert.Equal(path, usage.Skip(1).Take(path.Length));
        foreach (var argument in parent.Arguments)
        {
            Assert.Matches($@"^\[?<{Regex.Escape(argument.Name)}>\]?$", usage[1 + path.Length]);
            Assert.Contains(argument.Description!, help, StringComparison.Ordinal);
        }

        // The lookup form shown is one the parser accepts and routes to the parent's own action.
        var parsed = root.Parse([.. path, Sample]);
        Assert.Empty(parsed.Errors);
        Assert.Same(parent, parsed.CommandResult.Command);
    }

    private static void AssertShowsOnlyTheVerbsOwnForm(
        RootCommand root, string[] path, Command verb, IReadOnlyList<(string[] Path, Command Command)> ancestors, string help)
    {
        // The usage line names the command path with nothing between its words.
        var usage = UsageTokens(help);
        Assert.Equal(root.Name, usage[0]);
        Assert.Equal(path, usage.Skip(1).Take(path.Length));

        // No ancestor's argument appears, in the usage line or in the argument list.
        foreach (var (ancestorPath, ancestor) in ancestors)
        {
            foreach (var argument in ancestor.Arguments)
            {
                var next = path[ancestorPath.Length];
                Assert.DoesNotContain($"{ancestor.Name} <{argument.Name}> {next}", help, StringComparison.Ordinal);
                Assert.DoesNotContain($"{ancestor.Name} [<{argument.Name}>] {next}", help, StringComparison.Ordinal);
                Assert.DoesNotContain(argument.Description!, help, StringComparison.Ordinal);

                // The form left out is one the parser refuses.
                var refused = root.Parse([.. ancestorPath, Sample, .. path.Skip(ancestorPath.Length), .. RequiredOptions(help, verb)]);
                Assert.Contains(refused.Errors, e => e.Message.Contains("is not supported", StringComparison.Ordinal));
            }
        }

        // The usage shown, filled in with sample values and the options marked [Required], parses cleanly to the verb.
        var example = new List<string>();
        foreach (var token in usage.Skip(1))
        {
            if (token is "[options]" or "[command]")
                continue;
            example.Add(PlaceholderPattern().IsMatch(token) ? Sample : token);
        }

        example.AddRange(RequiredOptions(help, verb));

        var parsed = root.Parse(example);
        Assert.True(parsed.Errors.Count == 0,
            $"'{string.Join(' ', example)}' (from the usage '{string.Join(' ', usage)}') is refused: {string.Join("; ", parsed.Errors.Select(e => e.Message))}");
        Assert.Same(verb, parsed.CommandResult.Command);
    }

    /// <summary>The options the help marks [Required], each with a sample value of its type.</summary>
    private static IEnumerable<string> RequiredOptions(string help, Command verb)
    {
        foreach (var option in verb.Options)
        {
            if (option.Description is null || !option.Description.StartsWith("[Required]", StringComparison.Ordinal))
                continue;

            Assert.Contains(option.Description, help, StringComparison.Ordinal);
            yield return option.Name;

            // A value list shown in the help (--ownership <UserOwned|OrganizationOwned>) gives the sample value.
            var shownValues = Regex.Match(help, $@"{Regex.Escape(option.Name)} <([^<>|\s]+)\|[^<>\s]*>");
            if (shownValues.Success)
            {
                yield return shownValues.Groups[1].Value;
                continue;
            }

            var type = Nullable.GetUnderlyingType(option.ValueType) ?? option.ValueType;
            if (type == typeof(bool))
                continue;
            if (type.IsEnum)
                yield return Enum.GetNames(type)[0];
            else if (type == typeof(int) || type == typeof(long) || type == typeof(decimal) || type == typeof(double))
                yield return "1";
            else
                yield return Sample;
        }
    }

    private static string[] UsageTokens(string help)
    {
        var lines = help.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var index = lines.FindIndex(l => l == "Usage:");
        Assert.True(index >= 0, "The help has no usage section.");
        return lines[index + 1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    private static (int Exit, string Output) Render(RootCommand root, string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = root.Parse(args).Invoke(new InvocationConfiguration { Output = output, Error = error });
        return (exit, output.ToString());
    }

    private static RootCommand CreateRoot() => PPDS.Cli.Program.CreateRootCommand(includeInternal: true);

    private static Command Resolve(Command root, string[] path)
    {
        var command = root;
        foreach (var name in path)
            command = command.Subcommands.Single(c => c.Name == name);
        return command;
    }

    /// <summary>The commands above the target (below the root), each with its own path.</summary>
    private static List<(string[] Path, Command Command)> Ancestors(Command root, string[] path)
    {
        var result = new List<(string[], Command)>();
        for (var length = 1; length < path.Length; length++)
        {
            var ancestorPath = path[..length];
            result.Add((ancestorPath, Resolve(root, ancestorPath)));
        }

        return result;
    }

    private static IEnumerable<(string[] Path, Command Command)> Walk(Command command, string[] path)
    {
        foreach (var child in command.Subcommands)
        {
            string[] childPath = [.. path, child.Name];
            yield return (childPath, child);
            foreach (var descendant in Walk(child, childPath))
                yield return descendant;
        }
    }

    [GeneratedRegex(@"^\[?<[^>]+>(\.\.\.)?\]?$")]
    private static partial Regex PlaceholderPattern();
}
