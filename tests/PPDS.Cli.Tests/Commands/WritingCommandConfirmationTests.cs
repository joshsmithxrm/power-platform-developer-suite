using System.CommandLine;
using System.IO.Compression;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.WebResources;
using PPDS.Cli.Tests.Infrastructure.Safety;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands;

/// <summary>
/// Every command that writes to Dataverse needs a protected environment confirmed (#1015, #1704), and says so before it
/// connects.
/// </summary>
[Trait("Category", "Unit")]
[Collection(EnvironmentVariableMutatingCollection.Name)]
public sealed class WritingCommandConfirmationTests : IDisposable
{
    private const string Url = "https://ppds-test.invalid";

    private static readonly string[] Variables =
        ["PPDS_CONFIG_DIR", "PPDS_CLIENT_ID", "PPDS_CLIENT_SECRET", "PPDS_TENANT_ID", "PPDS_ENVIRONMENT_URL", "PPDS_CLOUD"];

    private readonly Dictionary<string, string?> _previous = Variables.ToDictionary(name => name, Environment.GetEnvironmentVariable);
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ppds-confirm-");
    private readonly TextWriter _originalOut = Console.Out;
    private readonly TextWriter _originalError = Console.Error;
    private readonly Func<bool> _originalCanAsk = EnvironmentConfirmation.CanAsk;

    public WritingCommandConfirmationTests()
    {
        // Made-up sign-in values and an address that cannot exist: a command that connected would fail with another code.
        Environment.SetEnvironmentVariable("PPDS_CONFIG_DIR", _folder.FullName);
        Environment.SetEnvironmentVariable("PPDS_CLIENT_ID", Guid.NewGuid().ToString());
        Environment.SetEnvironmentVariable("PPDS_CLIENT_SECRET", "not-a-secret");
        Environment.SetEnvironmentVariable("PPDS_TENANT_ID", Guid.NewGuid().ToString());
        Environment.SetEnvironmentVariable("PPDS_ENVIRONMENT_URL", Url);
        Environment.SetEnvironmentVariable("PPDS_CLOUD", null);
        EnvironmentConfirmation.CanAsk = () => false;
        // With no saved type, PPDS signs in to ask the environment for it.
        File.WriteAllText(Path.Combine(_folder.FullName, "environments.json"),
            $$"""{"version":1,"environments":[{"url":"{{Url}}","type":"Production"}]}""");
        File.WriteAllText(Path.Combine(_folder.FullName, "sample.xml"), "<fetch><entity name='account'/></fetch>");
        File.WriteAllText(Path.Combine(_folder.FullName, "registrations.json"), """{"version":"1.0","assemblies":[{"name":"PPDS.Cli.Tests","type":"Assembly","path":"sample.dll","types":[]}]}""");
        File.Copy(typeof(WritingCommandConfirmationTests).Assembly.Location, Path.Combine(_folder.FullName, "sample.dll"));
        using (var package = ZipFile.Open(Path.Combine(_folder.FullName, "sample.nupkg"), ZipArchiveMode.Create))
        {
            package.CreateEntry("lib/net462/Sample.dll").Open().Dispose();
            using var nuspec = new StreamWriter(package.CreateEntry("Sample.nuspec").Open());
            nuspec.Write("<package><metadata><id>Sample</id><version>1.0.0</version></metadata></package>");
        }
        const string schema = """<entities><entity name="account" displayname="Account" etc="1" primaryidfield="accountid" primarynamefield="name"><fields><field name="name" displayname="Name" type="string"/></fields></entity></entities>""";
        File.WriteAllText(Path.Combine(_folder.FullName, "schema.xml"), schema);
        File.WriteAllText(Path.Combine(_folder.FullName, "sample.csv"), "name\nSample");
        using (var data = ZipFile.Open(Path.Combine(_folder.FullName, "sample.zip"), ZipArchiveMode.Create))
        using (var entry = new StreamWriter(data.CreateEntry("data_schema.xml").Open()))
            entry.Write(schema);
        Directory.CreateDirectory(Path.Combine(_folder.FullName, ".ppds"));
        File.WriteAllText(Path.Combine(_folder.FullName, WebResourceTrackingFile.TrackingFileRelativePath),
            $$"""{"version":1,"resources":{},"environmentUrl":"{{Url}}","stripPrefix":false,"pulledAt":"2026-01-01T00:00:00Z"}""");
    }

    public void Dispose()
    {
        foreach (var (name, value) in _previous) Environment.SetEnvironmentVariable(name, value);
        Console.SetOut(_originalOut);
        Console.SetError(_originalError);
        EnvironmentConfirmation.CanAsk = _originalCanAsk;
        _folder.Delete(recursive: true);
    }

    /// <summary>Building the tree takes most of a run, and nothing here changes it.</summary>
    private static readonly RootCommand Root = Program.CreateRootCommand(includeInternal: false);

    private static bool Takes(Command command, string option) => command.Options.Any(o => o.Name == option);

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
        ["data delete"] = "--id {id}",
        ["data update"] = "--id {id} --set name=sample",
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
        ["--data"] = "{folder}/sample.zip",
        ["--default-view"] = "{id}",
        ["--direction"] = "input",
        ["--fetchxml"] = "{folder}/sample.xml",
        ["--options"] = "One=1",
        ["--order"] = "1",
        ["--ownership"] = "UserOwned",
        ["--path"] = "/api/data/v9.2/accounts",
        ["--schema"] = "{folder}/schema.xml",
        ["--sort"] = "name:asc",
        ["--value"] = "1",
        ["--width"] = "100",
        ["--xml"] = "{folder}/sample.xml",
        ["data create --set"] = "name=sample",
        ["data load --file"] = "{folder}/sample.csv",
        ["data copy --source-env"] = Url,
        ["data copy --target-env"] = Url,
        ["file"] = "{folder}/sample.xml",
        ["path"] = "{folder}/sample.dll",
        ["plugins register package path"] = "{folder}/sample.nupkg",
        ["plugins update package path"] = "{folder}/sample.nupkg",
        ["metadata attribute create --type"] = "Integer",
        ["metadata relationship create --type"] = "one-to-many",
        ["custom-apis add-parameter --type"] = "String",
    };

    /// <summary><c>WriteCommandGuardCoverageTests</c> checks that these are all the commands that write.</summary>
    public static TheoryData<string> Writers()
        => new(WriteCommandGuardCoverageTests.Writes().Where(path => Takes(WriteCommandGuardCoverageTests.Find(Root, path), "--confirm-env")));

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task AWrite_ToAnEnvironmentSavedAsProduction_IsRefusedWithExit11BeforeItSignsIn(string path)
    {
        var command = WriteCommandGuardCoverageTests.Find(Root, path);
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
        Assert.Contains("(saved type: Production, protection: Production)", errors.ToString());
        Assert.Empty(output.ToString());
        // The address cannot be reached, so a command that connected first would have logged that.
        Assert.DoesNotContain("Seed creation failed", errors.ToString());
    }

    private string Value(string path, string name)
        => Fill(Values.GetValueOrDefault($"{path} {name}") ?? Values.GetValueOrDefault(name, "sample"));

    private string Fill(string text) => text
        .Replace("{folder}", _folder.FullName, StringComparison.Ordinal)
        .Replace("{id}", "11111111-2222-3333-4444-555555555555", StringComparison.Ordinal);
}
