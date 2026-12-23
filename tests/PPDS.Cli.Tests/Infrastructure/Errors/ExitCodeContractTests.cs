using System.CommandLine;
using System.Reflection;
using System.ServiceModel;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Xrm.Sdk;
using PPDS.Auth;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Services.Forms;
using PPDS.Cli.Services.ModelDrivenApps;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Dataverse.Security;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure.Errors;

/// <summary>Every error code has one exit code, every command uses it, and the website lists both (#1672).</summary>
public class ExitCodeContractTests
{
    private static readonly string Root = PathHelpers.RepoRoot();
    private static readonly string Page = Path.Combine(Root, "website", "docs", "reference", "exit-codes.md");

    /// <summary>The error codes that any command can return: sign-in, connection, input and what Dataverse answers.</summary>
    private static readonly string[] SharedAreas = ["Auth", "Connection", "Environment", "External", "Operation", "Profile", "Safety", "Validation"];

    /// <summary>
    /// For each command: its folder or file in Commands, the areas of its own error codes, and every result that has an
    /// exit code without an error, or another exit code than its error code has.
    /// </summary>
    private static readonly (string Command, string Source, string[] Areas, (string Path, int Exit, string When)[] Results)[] CommandRows =
    [
        ("api", "Api", ["Api"], [("api request", 1, "Dataverse answered with a status other than 2xx; the answer is on stderr")]),
        ("auth", "Auth", [], []),
        ("connection-references", "ConnectionReferences", [], []),
        ("connections", "Connections", [], []),
        ("custom-apis", "CustomApis", ["CustomApi"], []),
        ("data", "Data", ["Data", "Query"],
        [
            .. Records("data import"), .. Records("data copy"), .. Records("data load"), .. Records("data update"), .. Records("data delete"), .. Records("data truncate"),
            .. BrokenOff("data import"), .. BrokenOff("data copy"), .. BrokenOff("data truncate"),
            ("data users", 1, "the mapping was made, and some source users have no user in the target or more than one"),
        ]),
        ("data-providers", "DataProviders", ["DataProvider"], []),
        ("data-sources", "DataSources", ["DataSource"], []),
        ("deployment-settings", "DeploymentSettings", [], [("deployment-settings validate", 8, "the file has errors; they are in the output")]),
        ("docs", "DocsCommand.cs", [], []),
        ("env", "Env", [], [("env config", 11, "a change that lowers write protection was refused, whatever the reason")]),
        ("environment-variables", "EnvironmentVariables", [], []),
        ("flows", "Flows", ["Flow"], [.. FlowState("flows enable"), .. FlowState("flows disable")]),
        ("forms", "Forms", ["Forms"], []),
        ("import-jobs", "ImportJobs", ["Solution"], []),
        ("internal", "Internal", [], []),
        ("logs", "Logs", [], []),
        ("metadata", "Metadata", ["MetadataAuthoring"],
            DeletePreview("metadata entity delete", "metadata attribute delete", "metadata relationship delete", "metadata key delete", "metadata optionset delete")),
        ("model-driven-app", "ModelDrivenApps", ["ModelDrivenApp"], [("model-driven-app inspect-app-assistant", 10, "the diagnosis found a problem; it is in the output")]),
        ("org", "Env", [], []),
        ("plugin-traces", "PluginTraces", ["PluginTrace"], []),
        ("plugins", "Plugins", ["Plugin", "CustomApi"],
        [
            ("plugins clean", 1, "some of the registrations were not deleted"),
            ("plugins diff", 1, "the environment differs from the file"),
            ("plugins diff", 12, "a part of the environment could not be read"),
            ("plugins deploy", 2, "an assembly was not deployed; its own error code is in the output"),
            ("plugins deploy", 1, "the check after the deployment found a difference"),
            ("plugins deploy", 12, "Dataverse did not confirm a write for one of the assemblies, also when another assembly failed"),
            ("plugins deploy", 12, "the check after the deployment could not be completed"),
        ]),
        ("publish", "Publish", ["WebResource", "Solution"], []),
        ("query", "Query", ["Query"], []),
        ("roles", "Roles", [], []),
        ("schema", "Schema", [],
        [
            ("schema compare", 1, "the highest severity of the differences is Warning"),
            ("schema compare", 8, "the highest severity of the differences is Error"),
        ]),
        ("serve", "Serve", [], []),
        ("service-endpoints", "ServiceEndpoints", ["ServiceEndpoint"], []),
        ("solutions", "Solutions", ["Solution"], []),
        ("users", "Users", [], []),
        ("version", "VersionCommand.cs", ["UpdateCheck"], []),
        ("views", "Views", ["View"], []),
        ("webresources", "WebResources", ["WebResource"],
        [
            ("webresources pull", 1, "some of the web resources were not written"),
            ("webresources push", 1, "some of the web resources were not uploaded"),
            ("webresources push", 10, "a web resource changed in the environment since the pull; nothing was uploaded"),
        ]),
    ];

    private static (string, int, string)[] DeletePreview(params string[] paths) =>
        [.. paths.SelectMany(path => new[] { (path, 10, "`--dry-run` finds other components that depend on it"), (path, 12, "`--dry-run` cannot read all the dependencies") })];

    private static (string, int, string)[] Records(string path) =>
        [(path, 1, "some of the records failed, or the first failure stopped it"), (path, 12, "Dataverse did not answer for some of the records")];

    private static (string, int, string)[] BrokenOff(string path) =>
        [(path, 2, "something other than a record stopped it after it began to write, such as a lost connection; the counts say what was written")];

    private static (string, int, string)[] FlowState(string path) =>
        [(path, 1, "some of the flows were changed and some were not"), (path, 12, "the new state of a flow could not be seen")];

    [Fact]
    public void EveryErrorCode_HasAnExitCode()
    {
        var codes = Catalogs().SelectMany(Constants).Distinct().Order(StringComparer.Ordinal).ToList();

        Assert.True(codes.Count > 180, $"Found only {codes.Count} codes.");
        Assert.Empty(codes.Except(ErrorExitCodes.All.Keys));
        Assert.Empty(ErrorExitCodes.All.Keys.Except(codes));
        Assert.DoesNotContain(ExitCodes.Success, ErrorExitCodes.All.Values);
    }

    [Fact]
    public void TheLibraries_NameOnlyCodesOfTheTable()
    {
        var named = new[] { "PPDS.Auth", "PPDS.Dataverse", "PPDS.Migration" }
            .SelectMany(library => Sources(Path.Combine(Root, "src", library)))
            .Where(file => file.Name != "Profiles/ProfileEncryption.cs") // Nothing calls it.
            .SelectMany(file => Regex.Matches(file.Text, @"(?:\[ErrorCodeData\.Key\] = |,\s*|ErrorCode = )""(?<code>(?:Auth\.)?[A-Z]\w+(?:\.\w+)?)""\)?;?").Select(match => match.Groups["code"].Value))
            .Where(code => code.Contains('.'))
            .ToList();

        Assert.True(named.Count > 20, $"Found only {named.Count}.");
        Assert.Empty(named.Except(ErrorExitCodes.All.Keys));
    }

    [Fact]
    public void ACommandThatWritesAnError_ExitsWithItsCode()
    {
        // From an error code to the next "return ExitCodes.X", with no other code, return or method in between.
        var pair = new Regex(
            @"(?<!Of\()\b(?<catalog>\w*ErrorCodes)\.(?<code>\w+(?:\.\w+)?)\b(?:(?!ErrorCodes\.|\breturn\b|\n    \}|\n    (?:public|internal|private)\b)[\s\S])*?(?:\breturn|\w+ =) ExitCodes\.(?!Success)(?<exit>\w+);");
        var wrong = new List<string>();
        var found = 0;
        foreach (var (name, text) in CommandSources())
        {
            foreach (Match match in pair.Matches(text))
            {
                var code = Value(match.Groups["catalog"].Value, match.Groups["code"].Value);
                var exit = (int)typeof(ExitCodes).GetField(match.Groups["exit"].Value)!.GetRawConstantValue()!;
                found++;
                if (code is not null && ErrorExitCodes.Of(code) != exit)
                    wrong.Add($"{name}: {code} exits {exit}, the table says {ErrorExitCodes.Of(code)}");
            }
        }

        Assert.True(found > 80, $"Found only {found}.");
        Assert.Empty(CommandSources().Where(file => Regex.IsMatch(file.Text, @"\breturn [1-9]\d*;")).Select(file => file.Name));
        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
    }

    [Fact]
    public void ACommandThatCatchesEverything_LetsTheErrorChooseTheExitCode()
    {
        var fixedCode = new Regex(@"\n(?<indent> *)catch \(Exception ex\)\n\k<indent>\{(?:(?!\n\k<indent>\}|\breturn\b)[\s\S])*?return ExitCodes\.Failure;");
        var files = CommandSources().Where(file => fixedCode.IsMatch(file.Text)).Select(file => file.Name).ToList();

        // After an import that returned, records are written, and most exit codes would say that nothing was.
        Assert.Equal(["Data/CopyCommand.cs"], files);
    }

    [Fact]
    public void EveryCommand_HasARow()
    {
        var root = Program.CreateRootCommand(includeInternal: true);
        Assert.Equal(root.Subcommands.Select(command => command.Name).Order(StringComparer.Ordinal), CommandRows.Select(row => row.Command).Order(StringComparer.Ordinal));

        foreach (var path in CommandRows.SelectMany(row => row.Results).Select(result => result.Path))
        {
            Command? at = root;
            foreach (var word in path.Split(' '))
                at = at?.Subcommands.SingleOrDefault(command => command.Name == word);
            Assert.True(at is not null, $"There is no command '{path}'.");
        }
    }

    [Fact]
    public void ACommandRow_HasTheCodesAndResultsOfItsSource()
    {
        var problems = new List<string>();
        foreach (var rows in CommandRows.GroupBy(row => row.Source))
        {
            var allowed = SharedAreas.Concat(rows.SelectMany(row => row.Areas)).ToHashSet();
            var results = rows.SelectMany(row => row.Results).Select(result => result.Exit).ToHashSet();
            foreach (var (name, text) in CommandSources().Where(file => file.Name == rows.Key || file.Name.StartsWith(rows.Key + "/", StringComparison.Ordinal)))
            {
                if (rows.Key == "Serve")
                    continue; // The daemon answers with error codes and has no exit code for them.
                problems.AddRange(Regex.Matches(text, @"(?<catalog>\w*ErrorCodes)\.(?<code>\w+(?:\.\w+)?)\b")
                    .Select(match => Value(match.Groups["catalog"].Value, match.Groups["code"].Value))
                    .OfType<string>().Select(code => code.Split('.')[0]).Distinct()
                    .Where(area => !allowed.Contains(area)).Select(area => $"{name}: {area}.*"));
                if (text.Contains("ExitCodes.PartialSuccess", StringComparison.Ordinal) && !results.Contains(ExitCodes.PartialSuccess))
                    problems.Add($"{name}: exit 1");
            }
        }

        Assert.True(problems.Count == 0, string.Join('\n', problems));
        var listed = SharedAreas.Concat(CommandRows.SelectMany(row => row.Areas)).ToHashSet();
        Assert.DoesNotContain(ErrorExitCodes.All.Keys.Select(code => code.Split('.')[0]), area => !listed.Contains(area));
    }

    /// <summary>Set PPDS_WRITE_DOCS=1 to write the tables into the page.</summary>
    [Fact]
    public void ThePage_HasTheSameTables()
    {
        var page = File.ReadAllText(Page).ReplaceLineEndings("\n");
        var expected = Replace(Replace(page, "error-codes", ErrorCodeTable()), "commands", CommandTable());
        if (System.Environment.GetEnvironmentVariable("PPDS_WRITE_DOCS") == "1")
            File.WriteAllText(Page, expected);

        Assert.True(expected == page, $"{Page} is out of date. Run this test with PPDS_WRITE_DOCS=1 to write it.");
    }

    [Fact]
    public void ToExitCode_IsTheExitCodeOfTheCode()
    {
        foreach (var (code, exit) in ErrorExitCodes.All)
        {
            var ex = new PpdsException(code, "x");
            Assert.Equal((code, exit), (ExceptionMapper.Map(ex).Code, ExceptionMapper.ToExitCode(ex)));
        }
    }

    public static TheoryData<Exception, string, int> Failures() => new()
    {
        { new FaultException<OrganizationServiceFault>(new OrganizationServiceFault { ErrorCode = unchecked((int)0x80040217) }, "no such column"), ErrorCodes.External.DataverseRefused, 2 },
        { new FaultException<OrganizationServiceFault>(new OrganizationServiceFault { ErrorCode = unchecked((int)0x80040220) }, "refused"), ErrorCodes.External.MissingPrivilege, 9 },
        { new FaultException<OrganizationServiceFault>(new OrganizationServiceFault { ErrorCode = unchecked((int)0x80072322) }, "slow down"), ErrorCodes.Connection.Throttled, 4 },
        { new InvalidOperationException("Failed.", new FaultException<OrganizationServiceFault>(new OrganizationServiceFault(), "refused")), ErrorCodes.External.DataverseRefused, 2 },
        { new HttpRequestException("no such host"), ErrorCodes.Connection.Failed, 4 },
        { new DataverseConnectionException("a", "refused", new Microsoft.Identity.Client.MsalUiRequiredException("invalid_grant", "expired")), ErrorCodes.Auth.Expired, 5 },
        { new DataverseConnectionException("a", "no answer", new Microsoft.Identity.Client.MsalServiceException("timeout", "no answer", new HttpRequestException("no answer"))), ErrorCodes.Connection.Failed, 4 },
        // Offline with a certificate: the SDK hides the network error, so nothing shows that the sign-in was refused.
        { new DataverseConnectionException("a", "no seed", new AuthenticationException("Failed to connect to Dataverse", new ArgumentNullException("authority"))), ErrorCodes.Connection.Failed, 4 },
        { new DataverseConnectionException("a", "no seed", new AuthenticationException("No secret", ErrorCodes.Auth.InvalidCredentials)), ErrorCodes.Auth.Expired, 5 },
        { new AuthenticationException("no token", new Azure.Identity.AuthenticationFailedException("failed", new HttpRequestException("refused"))), ErrorCodes.Connection.Failed, 4 },
        { new AuthenticationException("no token", new Microsoft.Identity.Client.MsalServiceException("invalid_client", "expired", 401)), ErrorCodes.Auth.InvalidCredentials, 5 },
        { new AuthenticationException("certificate file in use", new IOException("in use")), ErrorCodes.Auth.InvalidCredentials, 5 },
        { new HttpRequestException("400", null, System.Net.HttpStatusCode.BadRequest), ErrorCodes.External.DataverseRefused, 2 },
        { new HttpRequestException("401", null, System.Net.HttpStatusCode.Unauthorized), ErrorCodes.Auth.Expired, 5 },
        { new HttpRequestException("429", null, System.Net.HttpStatusCode.TooManyRequests), ErrorCodes.Connection.Throttled, 4 },
        { new HttpRequestException("502", null, System.Net.HttpStatusCode.BadGateway), ErrorCodes.Connection.Failed, 4 },
        { new CommunicationException("closed"), ErrorCodes.Connection.Failed, 4 },
        { new IOException("in use"), ErrorCodes.Operation.FileAccessFailed, 2 },
        { new UnauthorizedAccessException("no permission"), ErrorCodes.Operation.FileAccessFailed, 2 },
        { new FileNotFoundException("missing"), ErrorCodes.Validation.FileNotFound, 6 },
        { new System.Xml.XmlException("not XML"), ErrorCodes.Validation.SchemaInvalid, 3 },
        { new System.Text.Json.JsonException("not JSON"), ErrorCodes.Validation.SchemaInvalid, 3 },
        { new TaskCanceledException("no answer", new TimeoutException()), ErrorCodes.Connection.Timeout, 4 },
        { new OperationCanceledException("stopped"), ErrorCodes.Operation.Cancelled, 2 },
        { new InvalidDataException("not a ZIP"), ErrorCodes.Validation.SchemaInvalid, 3 },
        { new MetadataValidationException(MetadataErrorCodes.InvalidSchemaName, "bad", "SchemaName"), MetadataErrorCodes.InvalidSchemaName, 3 },
        { new MetadataValidationException(MetadataErrorCodes.EntityNotFound, "none", "Entity"), MetadataErrorCodes.EntityNotFound, 6 },
        { new System.Reflection.AmbiguousMatchException("two"), ErrorCodes.Connection.AmbiguousEnvironment, 3 },
        { new AuthenticationException("no"), ErrorCodes.Auth.InvalidCredentials, 5 },
        { new InvalidOperationException("a defect"), ErrorCodes.Operation.Internal, 2 },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void AFailure_HasTheCodeOfWhatHappened(Exception failure, string code, int exit)
    {
        Assert.Equal((code, exit), (ExceptionMapper.Map(failure).Code, ExceptionMapper.ToExitCode(failure)));
    }

    [Fact]
    public void AProfileThatDoesNotExist_IsNotAnInternalError()
    {
        // From PPDS.Auth, which does not know PpdsException: the code travels in Exception.Data.
        var failure = Assert.Throws<InvalidOperationException>(() => new ProfileCollection().SetActiveByName("nobody"));

        Assert.Equal((ErrorCodes.Profile.NotFound, ExitCodes.NotFoundError), (ExceptionMapper.Map(failure).Code, ExceptionMapper.ToExitCode(failure)));
    }

    private static Type[] Catalogs() =>
    [
        .. typeof(ErrorCodes).GetNestedTypes(), typeof(AuthErrorCodes), typeof(FormErrorCodes), typeof(ModelDrivenAppErrorCodes),
        typeof(EnvironmentConfirmationErrorCodes), typeof(MetadataErrorCodes),
    ];

    private static IEnumerable<string> Constants(Type type) =>
        type.GetFields(BindingFlags.Public | BindingFlags.Static).Where(field => field.IsLiteral).Select(field => (string)field.GetRawConstantValue()!);

    /// <summary>The value of <c>ErrorCodes.Plugin.InUse</c> or <c>FormErrorCodes.TabNotFound</c>; null for a member of something else.</summary>
    private static string? Value(string catalog, string member)
    {
        var parts = member.Split('.');
        var type = catalog == nameof(ErrorCodes) ? typeof(ErrorCodes).GetNestedType(parts[0]) : Catalogs().SingleOrDefault(candidate => candidate.Name == catalog);
        var name = catalog == nameof(ErrorCodes) ? parts.ElementAtOrDefault(1) : parts[0];
        return name is null ? null : type?.GetField(name)?.GetRawConstantValue() as string;
    }

    private static IEnumerable<(string Name, string Text)> CommandSources() => Sources(Path.Combine(Root, "src", "PPDS.Cli", "Commands"));

    private static IEnumerable<(string Name, string Text)> Sources(string folder) =>
        Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
            .Where(file => !Regex.IsMatch(file, @"[\\/](bin|obj)[\\/]"))
            .Select(file => (Path.GetRelativePath(folder, file).Replace('\\', '/'), File.ReadAllText(file).ReplaceLineEndings("\n")))
            .OrderBy(file => file.Item1, StringComparer.Ordinal);

    private static string ErrorCodeTable()
    {
        var table = new StringBuilder("| Exit code | Error codes |\n|---|---|\n");
        foreach (var exit in ErrorExitCodes.All.GroupBy(row => row.Value).OrderBy(group => group.Key))
            table.Append($"| {exit.Key} | {string.Join(", ", exit.Select(row => $"`{row.Key}`").Order(StringComparer.Ordinal))} |\n");
        return table.ToString();
    }

    private static string CommandTable()
    {
        var table = new StringBuilder("| Command | Its own error codes | Results with another exit code |\n|---|---|---|\n");
        foreach (var row in CommandRows.Where(row => row.Command != "internal" && row.Areas.Length + row.Results.Length > 0))
        {
            var results = row.Results.GroupBy(result => (result.Exit, result.When))
                .Select(same => $"{string.Join(", ", same.Select(result => $"`{result.Path}`"))}: exit {same.Key.Exit} when {same.Key.When}");
            table.Append($"| `{row.Command}` | {string.Join(", ", row.Areas.Select(area => $"`{area}.*`"))} | {string.Join("<br/>", results)} |\n");
        }

        return table.ToString();
    }

    private static string Replace(string page, string name, string table)
    {
        var (start, end) = ($"<!-- {name}:start -->\n", $"<!-- {name}:end -->");
        return page[..(page.IndexOf(start, StringComparison.Ordinal) + start.Length)] + table + page[page.IndexOf(end, StringComparison.Ordinal)..];
    }
}
