using System.CommandLine;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands;

/// <summary>
/// Every command that writes to Dataverse needs a protected environment confirmed (#1015, #1704). Both tests walk the real
/// command tree, so a new command has to be in the list of readers or ask.
/// </summary>
[Trait("Category", "Unit")]
[Collection(EnvironmentVariableMutatingCollection.Name)]
public sealed class WritingCommandConfirmationTests : IDisposable
{
    private const string Url = "https://ppds-test.invalid";

    /// <summary>
    /// Commands that take an environment and change nothing in it. Some change local files or saved settings.
    /// </summary>
    private static readonly string[] Readers =
    [
        "auth create", "auth update",
        "env select", "env who",
        "org select", "org who",
        "data export", "data schema", "data users",
        "plugins diff", "plugins list", "plugins get", "plugins download assembly", "plugins download package",
        "plugin-traces list", "plugin-traces get", "plugin-traces settings get", "plugin-traces related",
        "plugin-traces timeline",
        "service-endpoints list", "service-endpoints get",
        "custom-apis list", "custom-apis get",
        "data-providers list", "data-providers get",
        "data-sources list", "data-sources get", "data-sources update",
        "metadata entities", "metadata entity", "metadata entity list-statusreasons", "metadata attributes",
        "metadata relationships", "metadata keys", "metadata optionsets", "metadata optionset",
        "schema compare",
        "query fetch", "query sql", "query history list", "query history get", "query history execute",
        "query history delete", "query history clear",
        "solutions list", "solutions get", "solutions export", "solutions components", "solutions url",
        "import-jobs list", "import-jobs get", "import-jobs data", "import-jobs wait", "import-jobs url",
        "environment-variables list", "environment-variables get", "environment-variables export",
        "environment-variables url",
        "flows list", "flows get", "flows url",
        "connections list", "connections get",
        "connection-references list", "connection-references get", "connection-references flows",
        "connection-references connections", "connection-references analyze",
        "deployment-settings generate", "deployment-settings sync", "deployment-settings validate",
        "users list", "users show", "users roles",
        "roles list", "roles show",
        "model-driven-app list", "model-driven-app get", "model-driven-app sitemap", "model-driven-app list-copilots",
        "model-driven-app inspect-app-assistant",
        "views list", "views get",
        "forms list", "forms get", "forms find-tab", "forms find-section",
        "webresources list", "webresources get", "webresources url", "webresources pull",
    ];

    /// <summary>Commands that write and do not ask yet (#1704). They change together with #1708.</summary>
    private static readonly string[] NotYet =
        ["data import", "data copy", "data load", "data update", "data delete", "data truncate"];

    private static readonly string[] Variables =
        ["PPDS_CONFIG_DIR", "PPDS_CLIENT_ID", "PPDS_CLIENT_SECRET", "PPDS_TENANT_ID", "PPDS_ENVIRONMENT_URL", "PPDS_CLOUD"];

    private readonly Dictionary<string, string?> _previous = Variables.ToDictionary(name => name, Environment.GetEnvironmentVariable);
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ppds-confirm-");
    private readonly TextWriter _originalOut = Console.Out;
    private readonly TextWriter _originalError = Console.Error;
    private readonly Func<bool> _originalRedirected = EnvironmentConfirmation.IsInputRedirected;

    public WritingCommandConfirmationTests()
    {
        // Made-up sign-in values and an address that cannot exist: a command that connected would fail with another code.
        Environment.SetEnvironmentVariable("PPDS_CONFIG_DIR", _folder.FullName);
        Environment.SetEnvironmentVariable("PPDS_CLIENT_ID", Guid.NewGuid().ToString());
        Environment.SetEnvironmentVariable("PPDS_CLIENT_SECRET", "not-a-secret");
        Environment.SetEnvironmentVariable("PPDS_TENANT_ID", Guid.NewGuid().ToString());
        Environment.SetEnvironmentVariable("PPDS_ENVIRONMENT_URL", Url);
        Environment.SetEnvironmentVariable("PPDS_CLOUD", null);
        EnvironmentConfirmation.IsInputRedirected = () => true;
        File.WriteAllText(Path.Combine(_folder.FullName, "sample.xml"), "<fetch><entity name='account'/></fetch>");
        File.WriteAllText(Path.Combine(_folder.FullName, "registrations.json"), """{"version":"1.0","assemblies":[{"name":"Sample","type":"Assembly","path":"sample.xml","types":[]}]}""");
    }

    public void Dispose()
    {
        foreach (var (name, value) in _previous) Environment.SetEnvironmentVariable(name, value);
        Console.SetOut(_originalOut);
        Console.SetError(_originalError);
        EnvironmentConfirmation.IsInputRedirected = _originalRedirected;
        _folder.Delete(recursive: true);
    }

    /// <summary>Building the tree takes most of a run, and nothing here changes it.</summary>
    private static readonly RootCommand Root = Program.CreateRootCommand(includeInternal: false);

    private static IEnumerable<(string Path, Command Command)> Commands(Command command, string path = "")
    {
        if (command.Action is not null) yield return (path, command);
        foreach (var child in command.Subcommands)
            foreach (var found in Commands(child, $"{path} {child.Name}".Trim()))
                yield return found;
    }

    private static bool Takes(Command command, string option) => command.Options.Any(o => o.Name == option);

    [Fact]
    public void ACommandThatTakesAnEnvironment_EitherOnlyReadsOrAsksForTheConfirmation()
    {
        var without = Commands(Root)
            .Where(c => (Takes(c.Command, "--environment") || Takes(c.Command, "--target-env")) && !Takes(c.Command, "--confirm-env"))
            .Select(c => c.Path).Order(StringComparer.Ordinal);

        Assert.Equal(string.Join('\n', Readers.Concat(NotYet).Order(StringComparer.Ordinal)), string.Join('\n', without));
    }

    /// <summary>
    /// The arguments of a valid call, where filling in the required ones from <see cref="Values"/> does not make one.
    /// </summary>
    private static readonly Dictionary<string, string> Arguments = new()
    {
        ["plugin-traces settings set"] = "all",
        ["plugin-traces delete"] = "{id}",
        ["plugins unregister"] = "step sample",
        ["publish"] = "--all",
        ["metadata publish"] = "account",
        ["webresources publish"] = "sample",
        ["webresources push"] = "{folder}",
    };

    /// <summary>What a valid call needs as well as the arguments and the required options.</summary>
    private static readonly Dictionary<string, string> Extra = new()
    {
        ["api request"] = "--method DELETE",
        ["custom-apis set-plugin"] = "--none",
        ["custom-apis update"] = "--description sample",
        ["custom-apis update-parameter"] = "--direction input --description sample",
        ["data-providers update"] = "--create sample",
        ["flows disable"] = "--id {id} --solution sample",
        ["flows enable"] = "--id {id} --solution sample",
        ["forms add-field"] = "--field sample",
        ["metadata attribute add-option"] = "--solution sample",
        ["metadata attribute remove-option"] = "--solution sample --value 1",
        ["metadata attribute update-option"] = "--solution sample --value 1 --new-label sample",
        ["metadata entity add-statusreason"] = "--state-code 0 --solution sample",
        ["metadata entity remove-statusreason"] = "--value 1 --solution sample",
        ["metadata entity update-statusreason"] = "--value 1 --new-label sample --solution sample",
        ["metadata optionset remove-option"] = "--value 1",
        ["metadata optionset update-option"] = "--value 1 --new-label sample",
        ["metadata relationship update"] = "--cascade-delete Restrict",
        ["model-driven-app set-charts"] = "--all",
        ["model-driven-app set-forms"] = "--all",
        ["model-driven-app set-views"] = "--all",
        ["service-endpoints update"] = "--description sample",
        ["views set-filter"] = "--condition name:eq:sample",
    };

    /// <summary>A valid value for an argument or a required option. Anything else is given as "sample".</summary>
    private static readonly Dictionary<string, string> Values = new()
    {
        ["--config"] = "{folder}/registrations.json",
        ["--default-view"] = "{id}",
        ["--direction"] = "input",
        ["--fetchxml"] = "{folder}/sample.xml",
        ["--options"] = "One=1",
        ["--order"] = "1",
        ["--ownership"] = "UserOwned",
        ["--path"] = "/api/data/v9.2/accounts",
        ["--sort"] = "name:asc",
        ["--value"] = "1",
        ["--width"] = "100",
        ["--xml"] = "{folder}/sample.xml",
        ["file"] = "{folder}/sample.xml",
        ["path"] = "{folder}/sample.xml",
        ["metadata attribute create --type"] = "Integer",
        ["metadata column create --type"] = "Integer",
        ["metadata relationship create --type"] = "one-to-many",
        ["custom-apis add-parameter --type"] = "String",
    };

    public static TheoryData<string> Writers()
    {
        var data = new TheoryData<string>();
        foreach (var (path, command) in Commands(Root))
            if (Takes(command, "--confirm-env")) data.Add(path);
        return data;
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task AWrite_ToAnEnvironmentWithNoSavedType_IsRefusedWithExit11(string path)
    {
        var command = Commands(Root).Single(c => c.Path == path).Command;
        var args = path.Split(' ').ToList();
        args.AddRange(Arguments.TryGetValue(path, out var given)
            ? given.Split(' ').Select(Fill)
            : command.Arguments.Select(argument => Value(path, argument.Name)));
        foreach (var option in command.Options.Where(o => o.Description?.StartsWith("[Required]", StringComparison.Ordinal) == true))
            args.AddRange([option.Name, Value(path, option.Name)]);
        if (Extra.TryGetValue(path, out var extra)) args.AddRange(extra.Split(' ').Select(Fill));
        if (Takes(command, "--force") && path != "webresources push") args.Add("--force");
        using var output = new StringWriter();
        using var errors = new StringWriter();
        Console.SetOut(output);
        Console.SetError(errors);

        var exitCode = await Program.InvokeAsync(Program.Parse(Root, args));

        Assert.True(exitCode == ExitCodes.ConfirmationRequired, $"exit {exitCode} from: {string.Join(' ', args)}\n{errors}");
        Assert.Contains($"--confirm-env {Url}", errors.ToString());
        Assert.Empty(output.ToString());
    }

    private string Value(string path, string name)
        => Fill(Values.GetValueOrDefault($"{path} {name}") ?? Values.GetValueOrDefault(name, "sample"));

    private string Fill(string text) => text
        .Replace("{folder}", _folder.FullName, StringComparison.Ordinal)
        .Replace("{id}", "11111111-2222-3333-4444-555555555555", StringComparison.Ordinal);
}
