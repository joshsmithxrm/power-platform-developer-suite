using System.CommandLine;
using System.CommandLine.Parsing;
using System.Text.RegularExpressions;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.InputRules;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure.InputRules;

/// <summary>
/// The checks made on every command line (<see cref="CommandLineChecks"/>), through the real command tree. A refusal is
/// decided by <see cref="OptionValueRules.Refusal"/> before any action runs, so these tests call that and never run one.
/// </summary>
[Trait("Category", "Unit")]
[Collection(EnvironmentVariableMutatingCollection.Name)]
public sealed class CommandLineChecksTests
{
    private static readonly Lazy<RootCommand> Root = new(() => Program.CreateRootCommand(includeInternal: false));

    private static (int? Exit, string Error) Refuse(params string[] args)
    {
        var previous = Console.Error;
        using var error = new StringWriter();
        Console.SetError(error);
        try
        {
            return (OptionValueRules.Refusal(Program.Parse(Root.Value, args)), error.ToString());
        }
        finally
        {
            Console.SetError(previous);
        }
    }

    private static IEnumerable<(string[] Path, Command Command)> Leaves(Command command, string[] path)
    {
        if (command.Action is not null)
            yield return (path, command);
        foreach (var child in command.Subcommands)
            foreach (var leaf in Leaves(child, [.. path, child.Name]))
                yield return leaf;
    }

    private static List<(string[] Path, Command Command)> Commands() => Leaves(Root.Value, []).ToList();

    private static bool IsEnum(Type type)
    {
        type = type.IsArray ? type.GetElementType()! : type;
        return (Nullable.GetUnderlyingType(type) ?? type).IsEnum;
    }

    /// <summary>A profile saved with a blank name cannot be chosen by its name (#2062).</summary>
    [Theory]
    [InlineData("auth create --name", "")]
    [InlineData("auth create --name", "  ")]
    [InlineData("auth update --index 1 --name", "")]
    [InlineData("auth name --index 1 --name", "")]
    public void ABlankProfileName_IsRefused(string line, string name)
    {
        var parsed = Program.Parse(Root.Value, [.. line.Split(' '), name]);

        Assert.Equal("Profile name cannot be blank", Assert.Single(parsed.Errors).Message);
        Assert.Empty(Program.Parse(Root.Value, [.. line.Split(' '), "Dev"]).Errors);
    }

    [Fact]
    public void UnknownOption_IsRefusedByEveryCommandWithAPositionalArgument()
    {
        var commands = Commands().Where(c => c.Command.Arguments.Count > 0).ToList();
        Assert.True(commands.Count > 60, $"only {commands.Count} commands found");
        foreach (var (path, _) in commands)
        {
            var (exit, error) = Refuse([.. path, "--no-such-option"]);
            Assert.True(exit == ExitCodes.InvalidArguments, $"{string.Join(' ', path)}: {exit}");
            Assert.Contains("'--no-such-option' is not an option of this command", error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void UnknownOption_IsRefusedByEveryOptionThatTakesSeveralValues()
    {
        var options = Commands()
            .SelectMany(c => c.Command.Options.Where(o => o.AllowMultipleArgumentsPerToken).Select(o => (c.Path, Option: o))).ToList();
        Assert.True(options.Count >= 6, $"only {options.Count} options found");
        foreach (var (path, option) in options)
        {
            var (exit, error) = Refuse([.. path, option.Name, "account", "--no-such-option", "X"]);
            Assert.True(exit == ExitCodes.InvalidArguments, $"{string.Join(' ', path)} {option.Name}: {exit}");
            Assert.Contains("'--no-such-option'", error, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("publish --type entity --enviroment X account", "--enviroment")]
    [InlineData("publish --type entity account --enviroment=X", "--enviroment")]
    [InlineData("model-driven-app add-table --app x --enviroment X account", "--enviroment")]
    [InlineData("data schema --entities account --enviroment X", "--enviroment")]
    [InlineData("metadata optionset --bogus", "--bogus")]
    [InlineData("metadata optionset -bogus", "-bogus")]
    [InlineData("solutions export --bogus", "--bogus")]
    [InlineData("query sql --bogus", "--bogus")]
    public void MisspelledOption_IsRefusedByName(string line, string name)
    {
        var (exit, error) = Refuse(line.Split(' '));

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains($"'{name}' is not an option of this command", error, StringComparison.Ordinal);
        Assert.Contains("The command action did not run.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void OptionWithATypographicDash_IsRefused()
    {
        Assert.Equal(ExitCodes.InvalidArguments, Refuse("publish", "--type", "entity", "\u2013\u2013environment", "X").Exit);
        Assert.Equal(ExitCodes.InvalidArguments, Refuse("publish", "--type", "entity", "\u2014environment", "X").Exit);
    }

    [Theory]
    [InlineData("solutions export --clientsecrt=hunter2")]
    [InlineData("solutions export --clientsecrt hunter2")]
    [InlineData("solutions export --a --clientsecrt=hunter2")]
    [InlineData("solutions export MySolution --clientsecrt hunter2")]
    [InlineData("auth create --clientsecrt=hunter2")]
    [InlineData("auth create --clientsecrt hunter2")]
    [InlineData("auth create --clientsecrt -hunter2")]
    [InlineData("auth create --clientsecrt --hunter2")]
    [InlineData("solutions export --clientsecrt -hunter2")]
    [InlineData("auth create --serviceprincpal --clientsecrt -hunter2")]
    [InlineData("auth create --a --b --clientsecrt --hunter2")]
    [InlineData("auth create --clientsecrt= -hunter2")]
    [InlineData("auth create --serviceprincpal --clientsecrt= -hunter2")]
    [InlineData("auth creat --clientsecret hunter2")]
    [InlineData("auth creat --clientsecret=hunter2")]
    [InlineData("data schema --entities account --clientsecrt hunter2")]
    public void ValueAfterAMisspelledOption_IsNotRepeated(string line)
    {
        var (exit, error) = Refuse(line.Split(' '));

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.NotEmpty(error);
        Assert.DoesNotContain("hunter2", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("auth create --name x -phunter2", "'-p'")]
    [InlineData("auth create --name x -phunter2", "Use '--password'")]
    [InlineData("auth create -cshunter2", "'-cs'")]
    [InlineData("auth create --name x -cphunter2=1", "'-cp'")]
    [InlineData("auth create -cs:x -cphunter2=1", "'-cs'")]
    [InlineData("auth create --password my -hunter2", "'--password'")]
    [InlineData("auth create --password --my hunter2", "'--password'")]
    [InlineData("auth create --password my hunter2 --bogus x", "'--bogus'")]
    [InlineData("auth create --passwordhunter2", "'--password'")]
    [InlineData("auth create --clientsecrethunter2", "'--clientSecret'")]
    [InlineData("auth create --password my hunter2", "'--password'")]
    [InlineData("auth create --password my hunter2 -hunter2", "'--password'")]
    [InlineData("auth create --password=my hunter2 --name x", "'--password'")]
    [InlineData("auth create --clientSecret my --bogus hunter2", "'--bogus'")]
    [InlineData("auth create --password my -- hunter2", "'--password'")]
    [InlineData("auth create --password my -- --hunter2", "'--password'")]
    [InlineData("auth create --pasword @hunter2", "'--pasword'")]
    [InlineData("auth create --pasword @hunter2", "--option=@value")]
    [InlineData("auth create -p @hunter2", "Use '--password'")]
    [InlineData("service-endpoints register webhook x --url https://example.test --auth-type WebhookKey --auth-value my hunter2", "'--auth-value'")]
    [InlineData("service-endpoints register webhook x --url https://example.test --auth-type WebhookKey --auth-valuehunter2", "'--auth-value'")]
    public void ASecretTypedInTheWrongPlace_IsNotRepeated(string line, string shown)
    {
        foreach (var format in new[] { "", " --output-format Json" })
        {
            var (exit, error) = Refuse((line.StartsWith("auth", StringComparison.Ordinal) ? line : line.Insert(line.IndexOf(" --", StringComparison.Ordinal), format)).Split(' '));

            Assert.Equal(ExitCodes.InvalidArguments, exit);
            Assert.Contains(shown, error, StringComparison.Ordinal);
            Assert.DoesNotContain("hunter2", error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ASecretThatStartsWithAnAt_IsTakenAsItIs()
    {
        foreach (var option in CommandLineChecks.SecretOptions)
        {
            var command = Commands().First(c => c.Command.Options.Any(o => o.Name == option));
            var target = command.Command.Options.Single(o => o.Name == option);

            var result = Program.Parse(Root.Value, [.. command.Path, option, "@hunter2", "--", option, "@hunter2"]);

            Assert.Equal("@hunter2", Assert.Single(result.GetResult(target)!.Tokens).Value);
        }
    }

    [Fact]
    public void AFileWithOptionsThatIsMissing_IsNotNamed()
    {
        var error = Assert.Single(Program.Parse(Root.Value, ["auth", "create", "--password", "my", "@hunter2"]).Errors).Message;

        Assert.Contains("--option=@value", error, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", error, StringComparison.Ordinal);
    }

    [Fact]
    public void AFileWithOptions_IsStillRead()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "--name\nfrom-file\n");
            var result = Program.Parse(Root.Value, ["auth", "create", "@" + file]);

            Assert.Empty(result.Errors);
            var name = result.CommandResult.Command.Options.OfType<Option<string>>().Single(option => option.Name == "--name");
            Assert.Equal("from-file", result.GetValue(name));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void AnOptionForASecretWithOneDash_IsNamed()
    {
        var (_, error) = Refuse("auth", "create", "-password", "hunter2");

        Assert.Contains("the closest is '--password'", error, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", error, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryOptionForASecret_IsKnown()
    {
        var looksSecret = new Regex("password|secret|auth-?value|sas-?key$|secure-?config|token|credential", RegexOptions.IgnoreCase);
        var names = Options(Program.CreateRootCommand(includeInternal: true)).Select(option => option.Name).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(CommandLineChecks.SecretOptions.Order(), names.Where(name => looksSecret.IsMatch(name)).Order());

        static IEnumerable<Option> Options(Command command) => command.Options.Concat(command.Subcommands.SelectMany(Options));
    }

    [Theory]
    [InlineData("auth create --bogus=1 --wrong")]
    [InlineData("auth create --bogus value --wrong")]
    [InlineData("auth create --bogus value --wrong=1")]
    public void EveryMisspelledOption_IsNamed(string line)
    {
        var (_, error) = Refuse(line.Split(' '));

        Assert.Contains("'--bogus'", error, StringComparison.Ordinal);
        Assert.Contains("'--wrong'", error, StringComparison.Ordinal);
    }

    [Fact]
    public void MisspelledCommand_IsTheOnlyThingReported()
    {
        var (_, error) = Refuse("auth", "creat", "--clientsecret", "hunter2");

        Assert.Contains("'creat'", error, StringComparison.Ordinal);
        Assert.DoesNotContain("is not an option", error, StringComparison.Ordinal);
    }

    [Fact]
    public void ATextLeftOverBeforeAMisspelledOption_IsStillReported()
        => Assert.Contains("'B'", Refuse("solutions", "export", "A", "B", "--bogus").Error, StringComparison.Ordinal);

    // The parser would read -environment as -e nvironment.
    [Theory]
    [InlineData("data schema --entities account -environment X")]
    [InlineData("data delete -environment=X")]
    [InlineData("data delete -environment X")]
    [InlineData("publish --type entity account -environment X")]
    public void OneDashInsteadOfTwo_IsRefused_AndTheRightOptionNamed(string line)
    {
        var (exit, error) = Refuse(line.Split(' '));

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains("'-environment' is not an option of this command; the closest is '--environment'", error, StringComparison.Ordinal);
    }

    [Fact]
    public void AValueWithOneDash_DoesNotBecomeShortOptions()
        => Assert.Equal(ExitCodes.InvalidArguments, Refuse("environment-variables", "set", "new_x", "-hunter2").Exit);

    [Theory]
    [InlineData("-env", "X")]
    [InlineData("-env=X")]
    [InlineData("--environment", "X", "-f", "json")]
    [InlineData("--environment:X", "-f=json")]
    public void ShortOptions_StillWork(params string[] options)
    {
        string[] line = ["query", "sql", "SELECT name FROM account", .. options];

        Assert.Null(Refuse(line).Exit);
        var parsed = Program.Parse(Root.Value, line);
        Assert.Empty(parsed.Errors);
        var environment = parsed.CommandResult.Command.Options.Single(option => option.Name == "--environment");
        Assert.Equal("X", parsed.GetResult(environment)!.Tokens.Single().Value);
    }

    [Theory]
    [InlineData("publish --type entity -- -x --environment Y account", "--environment")]
    [InlineData("publish --type entity -- account --environment=Y", "--environment")]
    [InlineData("publish --type entity -- account -env Y", "-env")]
    public void AnOptionOfTheCommandAfterTheSeparator_IsNotTakenAsAName(string line, string name)
    {
        var (exit, error) = Refuse(line.Split(' '));

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains($"'{name}' comes after '--', so it would be taken as a name. Put the options before '--'.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void OtherNamesAfterTheSeparator_AreAccepted()
        => Assert.Null(Refuse("publish", "--type", "entity", "--environment", "Y", "--", "-x", "account").Exit);

    [Fact]
    public void TheAdvice_SaysThatOptionsGoFirst_OnlyWhereAValueIsPossible()
    {
        Assert.Contains("If it is a value, put the options first, then '--' and the value.", Refuse("solutions", "export", "--bogus").Error, StringComparison.Ordinal);
        Assert.DoesNotContain("'--' and the value", Refuse("auth", "list", "--bogus").Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--", "--bogus")]
    [InlineData("-- a comment\nSELECT name FROM account")]
    [InlineData("--a comment\nSELECT name FROM account")]
    [InlineData("SELECT name FROM account WHERE name = '--bogus'")]
    public void LiteralValue_IsAccepted(params string[] value)
        => Assert.Null(Refuse(["query", "sql", .. value]).Exit);

    [Theory]
    [InlineData("-5")]
    [InlineData("-1.5")]
    [InlineData("-")]
    public void NegativeNumberOrDash_IsAcceptedAsAValue(string value)
        => Assert.Null(Refuse("environment-variables", "set", "new_Limit", value).Exit);

    [Fact]
    public void SameTextBeforeAndAfterTheSeparator_IsRefusedForTheFirst()
        => Assert.Equal(ExitCodes.InvalidArguments, Refuse("publish", "--type", "entity", "--x", "--", "--x").Exit);

    [Theory]
    [InlineData("metadata optionset --bogus --help")]
    [InlineData("query sql --environment= --help")]
    public void Help_IsStillShown(string line) => Assert.Null(Refuse(line.Split(' ')).Exit);

    [Fact]
    public void BlankTarget_IsRefusedByEveryCommandThatTakesIt()
    {
        var targets = Commands()
            .SelectMany(c => c.Command.Options.Where(o => CommandLineChecks.TargetOptions.Contains(o.Name)).Select(o => (c.Path, Option: o))).ToList();
        Assert.True(targets.Count > 300, $"only {targets.Count} found");
        Assert.Equal(CommandLineChecks.TargetOptions.Order(), targets.Select(t => t.Option.Name).Distinct().Order());
        foreach (var (path, option) in targets)
        {
            foreach (var blank in new[] { "", "   " })
            {
                var (exit, error) = Refuse([.. path, option.Name, blank]);
                Assert.True(exit == ExitCodes.InvalidArguments, $"{string.Join(' ', path)} {option.Name}: {exit}");
                Assert.Contains($"{option.Name} was given without a value", error, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void EveryOptionNamedAfterATarget_IsChecked()
    {
        // --confirm-env is compared with the target, so a blank one can only fail.
        var unchecked_ = Commands().SelectMany(c => c.Command.Options)
            .Where(o => o.ValueType == typeof(string) && !CommandLineChecks.TargetOptions.Contains(o.Name) &&
                (o.Name.EndsWith("-env", StringComparison.Ordinal) || o.Name.EndsWith("environment", StringComparison.Ordinal) ||
                 o.Name.EndsWith("profile", StringComparison.Ordinal)))
            .Select(o => o.Name).Distinct();
        Assert.Equal(["--confirm-env"], unchecked_);
    }

    [Fact]
    public void TargetLeftOut_IsAccepted() => Assert.Null(Refuse("query", "sql", "SELECT name FROM account").Exit);

    [Fact]
    public void EnumOption_TakesOneMemberNameOnly()
    {
        var options = Commands().SelectMany(c => c.Command.Options.Where(o => IsEnum(o.ValueType)).Select(o => (c.Path, Option: o))).ToList();
        Assert.True(options.Count > 100, $"only {options.Count} found");
        Assert.DoesNotContain(Commands().SelectMany(c => c.Command.Arguments), a => IsEnum(a.ValueType));
        foreach (var (path, option) in options)
        {
            var type = Nullable.GetUnderlyingType(option.ValueType) ?? option.ValueType;
            var names = Enum.GetNames(type);
            foreach (var value in new[] { "0", "1", "+1", "01", $"{names[0]},{names[1]}", "bogus", "" })
            {
                var (exit, error) = Refuse([.. path, option.Name, value]);
                Assert.True(exit == ExitCodes.InvalidArguments, $"{string.Join(' ', path)} {option.Name} '{value}': {exit}");
                Assert.Contains(names[0], error, StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData("query sql x --output-format JSON")]
    [InlineData("metadata attribute create --solution s --entity account --name new_x --display-name X --type choice")]
    public void EnumMemberName_IsAcceptedInAnyCase(string line) => Assert.Null(Refuse(line.Split(' ')).Exit);

    [Fact]
    public void ImportMode_KeepsItsOwnMessage_OnceAndWithoutTheGeneralOne()
    {
        var file = typeof(Program).Assembly.Location;
        var (exit, error) = Refuse("data", "import", "--data", file, "--mode", "5");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Equal("Error: Invalid --mode. Choose Create, Update or Upsert by name. The command action did not run.",
            Assert.Single(error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("Draft,Activated")]
    public async Task FlowState_IsRefusedByTheCommandItself(string state)
    {
        // --state is text, so the command checks it. An empty configuration folder keeps it from a real profile.
        var previous = Environment.GetEnvironmentVariable("PPDS_CONFIG_DIR");
        var folder = Directory.CreateTempSubdirectory("ppds-flow-state-");
        var error = Console.Error;
        using var captured = new StringWriter();
        Environment.SetEnvironmentVariable("PPDS_CONFIG_DIR", folder.FullName);
        Console.SetError(captured);
        try
        {
            Assert.Equal(ExitCodes.InvalidArguments, await Program.InvokeAsync(Program.Parse(Root.Value, ["flows", "list", "--state", state])));
        }
        finally
        {
            Console.SetError(error);
            Environment.SetEnvironmentVariable("PPDS_CONFIG_DIR", previous);
            folder.Delete(recursive: true);
        }

        Assert.Contains("Invalid state", captured.ToString(), StringComparison.Ordinal);
    }
}
