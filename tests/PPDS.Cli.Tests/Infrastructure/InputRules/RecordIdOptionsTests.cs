using System.CommandLine;
using System.CommandLine.Invocation;
using System.CommandLine.Parsing;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Commands.Flows;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.InputRules;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure.InputRules;

/// <summary>
/// Every CLI option and argument that takes a record id, through the real command tree and the CLI's own run path
/// (<see cref="Program.InvokeAsync"/>): a damaged id is refused with exit code 3 and a message on stderr that names the
/// option and the value, and the command's action never runs, so nothing is read, written or prompted for (#1949).
/// </summary>
[Trait("Category", "Unit")]
[Collection(EnvironmentVariableMutatingCollection.Name)]
public sealed class RecordIdOptionsTests : IDisposable
{
    private const string Value = "@";

    // Building the whole command tree takes a noticeable time; one tree serves every parse (parsing does not change it).
    private static readonly Lazy<RootCommand> Root = new(() => Program.CreateRootCommand(includeInternal: false));

    // The configuration directory points at an empty folder, so an action that ran by mistake could find no profile.
    private readonly string _configDir = Path.Combine(Path.GetTempPath(), "ppds-recordid-" + Guid.NewGuid().ToString("N"));
    private readonly string? _previousConfigDir = Environment.GetEnvironmentVariable("PPDS_CONFIG_DIR");

    public RecordIdOptionsTests()
    {
        Directory.CreateDirectory(_configDir);
        Environment.SetEnvironmentVariable("PPDS_CONFIG_DIR", _configDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("PPDS_CONFIG_DIR", _previousConfigDir);
        try
        {
            Directory.Delete(_configDir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort clean-up of this test's own uniquely named temporary folder.
        }
    }

    /// <summary>Options and arguments whose value must be exactly one record id. <c>@</c> marks the value.</summary>
    public static readonly string[][] IdOnly =
    [
        ["--id", "data update --entity account --set name=x --id @"],
        ["--id", "data delete --entity account --force --id @"],
        ["--id", "flows enable --solution s --id @"],
        ["--id", "flows disable --solution s --id @"],
        ["--default-view", "forms add-subgrid --entity account --form Main --section s --label l --target-entity contact --default-view @"],
        ["<id>", "import-jobs get @"],
        ["<id>", "import-jobs url @"],
        ["<id>", "import-jobs wait @"],
        ["<id>", "import-jobs data @"],
        ["<trace-id>", "plugin-traces get @"],
        ["<trace-id>", "plugin-traces related @"],
        ["--correlation-id", "plugin-traces related --correlation-id @"],
        ["<trace-id>", "plugin-traces timeline @"],
        ["--correlation-id", "plugin-traces timeline --correlation-id @"],
        ["--correlation-id", "plugin-traces list --correlation-id @"],
        ["--request-id", "plugin-traces list --request-id @"],
        ["--step-id", "plugin-traces list --step-id @"],
        ["<trace-id>", "plugin-traces delete --force @"],
        ["--ids", "plugin-traces delete --force --ids @"],
    ];

    /// <summary>Options and arguments that take a record id or a name. <c>@</c> marks the value.</summary>
    public static readonly string[][] IdOrName =
    [
        ["<name>", "flows get @"],
        ["<name>", "flows url @"],
        ["<role>", "roles assign @ --user u"],
        ["--user", "roles assign r --user @"],
        ["<role>", "roles remove @ --user u"],
        ["--user", "roles remove r --user @"],
        ["<role>", "roles show @"],
        ["<user>", "users show @"],
        ["<user>", "users roles @"],
        ["<name-or-id>", "plugins get step @"],
        ["<name-or-id>", "plugins download assembly @"],
        ["<name-or-id>", "plugins download package @"],
        ["<name-or-id>", "plugins unregister assembly @"],
        ["<step-name-or-id>", "plugins enable @"],
        ["<step-name-or-id>", "plugins disable @"],
        ["<name-or-id>", "plugins update step @"],
        ["<name-or-id>", "plugins update image @"],
        ["<name>", "plugins update package @ p.nupkg"],
        ["<step>", "plugins register image @ --name i --type pre"],
        ["<name-or-id>", "service-endpoints get @"],
        ["<name-or-id>", "service-endpoints update @"],
        ["<name-or-id>", "service-endpoints unregister @"],
        ["<name>", "webresources get @"],
        ["<name>", "webresources url @"],
        ["<name>", "webresources update @"],
        ["<names>", "webresources publish @"],
        ["<names>", "publish @"],
        ["<unique-name-or-id>", "custom-apis get @"],
        ["<unique-name-or-id>", "custom-apis update @"],
        ["<unique-name-or-id>", "custom-apis unregister @"],
        ["<unique-name-or-id>", "custom-apis set-plugin @"],
        ["<api-name>", "custom-apis add-parameter @"],
        ["<api-name>", "custom-apis update-parameter @"],
        ["<api-name>", "custom-apis remove-parameter @"],
        ["<name-or-id>", "data-providers get @"],
        ["<name-or-id>", "data-providers update @"],
        ["--retrieve", "data-providers update p --retrieve @"],
        ["--retrieve-multiple", "data-providers update p --retrieve-multiple @"],
        ["--create", "data-providers update p --create @"],
        ["--update", "data-providers update p --update @"],
        ["--delete", "data-providers update p --delete @"],
        ["<name-or-id>", "data-providers unregister @"],
        ["--data-source", "data-providers list --data-source @"],
        ["--data-source", "data-providers register --data-source @"],
        ["--retrieve", "data-providers register --retrieve @"],
        ["--retrieve-multiple", "data-providers register --retrieve-multiple @"],
        ["--create", "data-providers register --create @"],
        ["--update", "data-providers register --update @"],
        ["--delete", "data-providers register --delete @"],
        ["<name-or-id>", "data-sources get @"],
        ["<name-or-id>", "data-sources unregister @"],
        ["--view", "views get --view @"],
        ["--view", "views add-column --view @"],
        ["--view", "views remove-column --view @"],
        ["--view", "views update-column --view @"],
        ["--view", "views reorder-columns --view @"],
        ["--view", "views set-sort --view @"],
        ["--view", "views clear-sort --view @"],
        ["--view", "views set-filter --view @"],
        ["--view", "views clear-filter --view @"],
        ["--view", "views set-fetchxml --view @"],
        ["--form", "forms get --form @"],
        ["--form", "forms find-tab --form @"],
        ["--label", "forms find-tab --label @"],
        ["--form", "forms find-section --form @"],
        ["--label", "forms find-section --label @"],
        ["--form", "forms set-xml --form @"],
        ["--form", "forms add-tab --form @"],
        ["--form", "forms update-tab --form @"],
        ["--tab", "forms update-tab --tab @"],
        ["--form", "forms remove-tab --form @"],
        ["--tab", "forms remove-tab --tab @"],
        ["--form", "forms add-section --form @"],
        ["--tab", "forms add-section --tab @"],
        ["--form", "forms update-section --form @"],
        ["--section", "forms update-section --section @"],
        ["--form", "forms remove-section --form @"],
        ["--section", "forms remove-section --section @"],
        ["--form", "forms add-field --form @"],
        ["--section", "forms add-field --section @"],
        ["--form", "forms remove-field --form @"],
        ["--section", "forms remove-field --section @"],
        ["--form", "forms reorder-fields-strict --form @"],
        ["--section", "forms reorder-fields-strict --section @"],
        ["--form", "forms move-field --form @"],
        ["--from-section", "forms move-field --from-section @"],
        ["--to-section", "forms move-field --to-section @"],
        ["--form", "forms add-subgrid --form @"],
        ["--section", "forms add-subgrid --section @"],
        ["--form", "forms remove-subgrid --form @"],
        ["--form", "forms repair-bindings --form @"],
        ["--bot", "model-driven-app add-copilot --bot @"],
        ["--bot", "model-driven-app remove-copilot --bot @"],
        ["--form", "model-driven-app set-forms --form @"],
        ["--view", "model-driven-app set-views --view @"],
        ["--chart", "model-driven-app set-charts --chart @"],
    ];

    /// <summary>
    /// Damaged ids: each is read by .NET's GUID parser (and so, before this change, by the command-line library's GUID
    /// conversion and the commands' own <c>Guid.TryParse</c>), several of them as a different id.
    /// </summary>
    public static readonly string[] Damaged =
    [
        "+ccccccc-0000-0000-0000-000000000001",
        "0xcccccc-0000-0000-0000-000000000001",
        "0Xcccccc-0000-0000-0000-000000000001",
        "cccccccc-0x12-0000-0000-000000000001",
        "cccccccc-0000-0000-0000-+00000000001",
        "cccccccc000000000000000000000001",
        "(cccccccc-0000-0000-0000-000000000001)",
        " cccccccc-0000-0000-0000-000000000001",
        "cccccccc-0000-0000-0000-000000000001 ",
        "{0xcccccccc,0x0000,0x0000,{0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x01}}",
        "00000000-0000-0000-0000-000000000000",
    ];

    /// <summary>The exact spellings: accepted everywhere.</summary>
    public static readonly string[] Exact =
    [
        "cccccccc-0000-0000-0000-000000000001",
        "CCCCCCCC-0000-0000-0000-000000000001",
        "{cccccccc-0000-0000-0000-000000000001}",
    ];

    public static TheoryData<string, string, string> DamagedCases()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var entry in IdOnly.Concat(IdOrName))
        {
            foreach (var value in Damaged)
            {
                data.Add(entry[0], entry[1], value);
            }
        }

        // Name-or-id lookups trim braces from the ends before parsing, so these were read as ids too.
        foreach (var entry in IdOrName)
        {
            data.Add(entry[0], entry[1], "{{cccccccc-0000-0000-0000-000000000001}}");
            data.Add(entry[0], entry[1], "cccccccc-0000-0000-0000-000000000001}");
        }

        // A list of ids: every entry must be exact, separated by commas only.
        foreach (var list in new[]
                 {
                     "cccccccc-0000-0000-0000-000000000001,+ccccccc-0000-0000-0000-000000000002",
                     "cccccccc-0000-0000-0000-000000000001, cccccccc-0000-0000-0000-000000000002",
                     "cccccccc-0000-0000-0000-000000000001,,cccccccc-0000-0000-0000-000000000002",
                     "cccccccc-0000-0000-0000-000000000001,",
                     "cccccccc-0000-0000-0000-000000000001,not-an-id",
                 })
        {
            data.Add("--ids", "plugin-traces delete --force --ids @", list);
        }

        return data;
    }

    public static TheoryData<string, string, string> ExactCases()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var entry in IdOnly.Concat(IdOrName))
        {
            foreach (var value in Exact)
            {
                data.Add(entry[0], entry[1], value);
            }
        }

        foreach (var entry in IdOrName)
        {
            data.Add(entry[0], entry[1], "Contoso Main");
            data.Add(entry[0], entry[1], "new_contoso.Plugins.AccountPlugin: Create of account");
        }

        data.Add("--ids", "plugin-traces delete --force --ids @",
            "cccccccc-0000-0000-0000-000000000001,{CCCCCCCC-0000-0000-0000-000000000002}");
        return data;
    }

    [Theory]
    [MemberData(nameof(DamagedCases))]
    public async Task DamagedId_IsRefusedWithExit3_BeforeTheCommandRuns(string symbol, string template, string value)
    {
        var parsed = Root.Value.Parse(Arguments(template, value));

        // The command's own action is not what runs: nothing is read, written or prompted for.
        Assert.IsType<ParseErrorAction>(parsed.Action);

        var (exit, stdout, stderr) = await Capture(() => Program.InvokeAsync(parsed));

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Equal(string.Empty, stdout);
        Assert.Contains($"{symbol}: ", stderr, StringComparison.Ordinal);
        var shown = symbol == "--ids" ? value.Split(',').First(v => !RecordIdText.TryParse(v, out _)) : value;
        Assert.Contains(OptionValueRules.Quote(shown), stderr, StringComparison.Ordinal);
        Assert.Contains("Nothing was read or written.", stderr, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(ExactCases))]
    public void ExactIdOrName_IsAcceptedByTheRule(string symbol, string template, string value)
    {
        var parsed = Root.Value.Parse(Arguments(template, value));

        SymbolResult bound = Assert.Single(parsed.CommandResult.Children, child => child switch
        {
            OptionResult optionResult => !object.ReferenceEquals(optionResult.Option, GlobalOptions.CorrelationId) && optionResult.Option.Name == symbol,
            ArgumentResult argumentResult => $"<{argumentResult.Argument.Name}>" == symbol,
            _ => false,
        });
        Token token = Assert.Single(bound.Tokens);
        Assert.Equal(value, token.Value);

        // Other options of the command may be missing here; only the record id rule is under test.
        Assert.DoesNotContain(parsed.Errors, e => e.Message.StartsWith($"{symbol}: ", StringComparison.Ordinal));
        Assert.Null(OptionValueRules.Refusal(parsed));
    }

    [Fact]
    public void IdOnlyValues_AreReadAsTheSameId()
    {
        var root = Program.CreateRootCommand(includeInternal: false);
        var parsed = root.Parse(["plugin-traces", "list", "--correlation-id", "{CCCCCCCC-0000-0000-0000-000000000001}"]);
        // The command also carries the global --correlation-id (a logging id); the filter option is the one given the value.
        var option = (Option<string?>)parsed.CommandResult.Command.Options
            .Single(o => o.Name == "--correlation-id" && parsed.GetResult(o)?.Tokens.Count > 0);
        Assert.NotSame(GlobalOptions.CorrelationId, option);

        Assert.Equal(Guid.Parse("cccccccc-0000-0000-0000-000000000001"), RecordIdValues.Read(parsed, option));
    }

    [Fact]
    public void NoCommandOptionOrArgument_IsTypedAsAGuid()
    {
        // The command-line library's GUID conversion reads a damaged id as a different id, so a record id is taken as
        // text under the record id rule (RecordIdValues), never as a Guid-typed option or argument.
        var guidTyped = new List<string>();
        Walk(Program.CreateRootCommand(includeInternal: true), "ppds", guidTyped);

        Assert.Empty(guidTyped);
    }

    [Theory]
    [InlineData("+2345678-1234-4234-8234-123456789abc")]
    [InlineData("0x345678-1234-4234-8234-123456789abc")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task FlowsEnable_DamagedId_NeverReachesTheProvider(string value)
    {
        // A write command with a provider seam: the damaged id is refused and no connection is made.
        var providers = 0;
        var command = StateCommand.Create(enable: true, (_, _, _, _) =>
        {
            providers++;
            return Task.FromResult(new ServiceCollection().BuildServiceProvider());
        });

        var parsed = command.Parse(["--solution", "s", "--id", value, "--confirm-env", "https://example.invalid"]);
        var (exit, stdout, stderr) = await Capture(() => Program.InvokeAsync(parsed));

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Equal(0, providers);
        Assert.Equal(string.Empty, stdout);
        Assert.Contains($"--id: '{value}' is not a record id", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OtherParseErrors_KeepTheirExitCode()
    {
        // Only a refusal by a value rule changes the exit code; any other parse error is unchanged.
        var parsed = Program.CreateRootCommand(includeInternal: false).Parse(["plugin-traces", "list", "--top", "many"]);

        Assert.Null(OptionValueRules.Refusal(parsed));
        var (exit, _, _) = await Capture(() => Program.InvokeAsync(parsed));
        Assert.NotEqual(ExitCodes.InvalidArguments, exit);
        Assert.NotEqual(ExitCodes.Success, exit);
    }

    [Fact]
    public void CustomParsers_AreOnlyTheKnownOnes()
    {
        // A custom parser can turn text into a Guid without the option being typed as one, which the test above cannot
        // see. Only the known parsers exist; a new one must take a record id through RecordIdValues, not a GUID parser.
        var customParsed = new List<string>();
        Walk(Program.CreateRootCommand(includeInternal: true), "ppds", [], customParsed);

        Assert.Contains("--output-format", customParsed); // the walk sees custom parsers at all
        Assert.All(customParsed, name => Assert.Equal("--output-format", name));
    }

    [Fact]
    public void IdOrNameRefusal_TellsANameToGiveTheExactId()
    {
        var parsed = Root.Value.Parse(["roles", "show", "cccccccc00000000000000000000000a"]);

        var error = Assert.Single(parsed.Errors, e => e.Message.Contains("cccccccc00000000000000000000000a", StringComparison.Ordinal));
        Assert.Contains("would be read as a different record id", error.Message, StringComparison.Ordinal);
        Assert.Contains("If this is a name, give the record's exact id instead", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DataUpdateIdHelp_StatesTheRule()
    {
        var option = Root.Value.Subcommands.Single(c => c.Name == "data").Subcommands.Single(c => c.Name == "update")
            .Options.Single(o => o.Name == "--id");

        Assert.Contains(RecordIdText.Rule, option.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Quote_ShowsInvisibleCharacters()
    {
        Assert.Equal("' a\\u000A\\u00A0\\uFF43'", OptionValueRules.Quote(" a\n ｃ"));
    }

    private static string[] Arguments(string template, string value)
        => template.Split(' ').Select(token => token == Value ? value : token).ToArray();

    private static void Walk(Command command, string path, List<string> guidTyped, List<string>? customParsed = null)
    {
        foreach (var option in command.Options)
        {
            if (IsGuid(option.ValueType))
            {
                guidTyped.Add($"{path} {option.Name}");
            }

            if (HasCustomParser(option))
            {
                customParsed?.Add(option.Name);
            }
        }

        foreach (var argument in command.Arguments)
        {
            if (IsGuid(argument.ValueType))
            {
                guidTyped.Add($"{path} <{argument.Name}>");
            }

            if (HasCustomParser(argument))
            {
                customParsed?.Add($"<{argument.Name}>");
            }
        }

        foreach (var sub in command.Subcommands)
        {
            Walk(sub, $"{path} {sub.Name}", guidTyped, customParsed);
        }
    }

    private static bool HasCustomParser(Symbol symbol)
        => symbol.GetType().GetProperty("CustomParser")?.GetValue(symbol) is not null;

    private static bool IsGuid(Type type)
    {
        var element = type.IsArray ? type.GetElementType()! : type;
        return (Nullable.GetUnderlyingType(element) ?? element) == typeof(Guid)
            || (element.IsGenericType && element.GetGenericArguments().Any(a => (Nullable.GetUnderlyingType(a) ?? a) == typeof(Guid)));
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> Capture(Func<Task<int>> run)
    {
        var previousOut = Console.Out;
        var previousError = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var exit = await run();
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }
}
