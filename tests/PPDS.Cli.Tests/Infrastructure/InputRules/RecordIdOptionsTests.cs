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
/// option and the value, and the command's action never runs (#1949).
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
        ["<assembly>", "plugins register type @ --typename Contoso.Plugin"],
        ["<type>", "plugins register step @ --message Create --entity account --stage PostOperation"],
        ["--assembly", "custom-apis register new_Api --plugin Contoso.Plugin --assembly @"],
        ["--plugin", "custom-apis set-plugin new_Api --plugin @"],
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

        // All name-or-id selectors reserve these spellings, including lookups that previously accepted them as names.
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
            data.Add(entry[0], entry[1], "Main {East}");
            data.Add(entry[0], entry[1], "new_contoso.Plugins.AccountPlugin: Create of account");
        }

        data.Add("--ids", "plugin-traces delete --force --ids @",
            "cccccccc-0000-0000-0000-000000000001,{CCCCCCCC-0000-0000-0000-000000000002}");
        return data;
    }

    public static TheoryData<string, string, string, bool> CompleteSelectors()
    {
        var data = new TheoryData<string, string, string, bool>();
        data.Add("--id", "data update", "data update --entity account --set name=x --id @", false);
        data.Add("--id", "data delete", "data delete --entity account --force --id @", false);
        data.Add("--id", "flows enable", "flows enable --solution s --id @", false);
        data.Add("--id", "flows disable", "flows disable --solution s --id @", false);
        data.Add("--default-view", "forms add-subgrid", "forms add-subgrid --entity account --form Main --section s --label l --target-entity contact --default-view @", false);
        data.Add("<id>", "import-jobs get", "import-jobs get @", false);
        data.Add("<id>", "import-jobs url", "import-jobs url @", false);
        data.Add("<id>", "import-jobs wait", "import-jobs wait @", false);
        data.Add("<id>", "import-jobs data", "import-jobs data @", false);
        data.Add("<trace-id>", "plugin-traces get", "plugin-traces get @", false);
        data.Add("<trace-id>", "plugin-traces related", "plugin-traces related @", false);
        data.Add("--correlation-id", "plugin-traces related", "plugin-traces related --correlation-id @", false);
        data.Add("<trace-id>", "plugin-traces timeline", "plugin-traces timeline @", false);
        data.Add("--correlation-id", "plugin-traces timeline", "plugin-traces timeline --correlation-id @", false);
        data.Add("--correlation-id", "plugin-traces list", "plugin-traces list --correlation-id @", false);
        data.Add("--request-id", "plugin-traces list", "plugin-traces list --request-id @", false);
        data.Add("--step-id", "plugin-traces list", "plugin-traces list --step-id @", false);
        data.Add("<trace-id>", "plugin-traces delete", "plugin-traces delete --force @", false);
        data.Add("--ids", "plugin-traces delete", "plugin-traces delete --force --ids @", false);
        data.Add("<name>", "flows get", "flows get @", true);
        data.Add("<name>", "flows url", "flows url @", true);
        data.Add("<role>", "roles assign", "roles assign @ --user u", true);
        data.Add("--user", "roles assign", "roles assign r --user @", true);
        data.Add("--business-unit", "roles assign", "roles assign r --user u --business-unit @", true);
        data.Add("<role>", "roles remove", "roles remove @ --user u", true);
        data.Add("--user", "roles remove", "roles remove r --user @", true);
        data.Add("--business-unit", "roles remove", "roles remove r --user u --business-unit @", true);
        data.Add("<role>", "roles show", "roles show @", true);
        data.Add("--business-unit", "roles show", "roles show r --business-unit @", true);
        data.Add("<user>", "users show", "users show @", true);
        data.Add("<user>", "users roles", "users roles @", true);
        data.Add("<name-or-id>", "plugins get", "plugins get assembly @", true);
        data.Add("<name-or-id>", "plugins get", "plugins get package @", true);
        data.Add("<name-or-id>", "plugins get", "plugins get step @", true);
        data.Add("<name-or-id>", "plugins get", "plugins get image @", true);
        data.Add("<name-or-id>", "plugins get", "plugins get type @", true);
        data.Add("<name-or-id>", "plugins download assembly", "plugins download assembly @ --output out.bin", true);
        data.Add("<name-or-id>", "plugins download package", "plugins download package @ --output out.bin", true);
        data.Add("<name-or-id>", "plugins unregister", "plugins unregister assembly @", true);
        data.Add("<name-or-id>", "plugins unregister", "plugins unregister package @", true);
        data.Add("<name-or-id>", "plugins unregister", "plugins unregister step @", true);
        data.Add("<name-or-id>", "plugins unregister", "plugins unregister image @", true);
        data.Add("<name-or-id>", "plugins unregister", "plugins unregister type @", true);
        data.Add("<step-name-or-id>", "plugins enable", "plugins enable @", true);
        data.Add("<step-name-or-id>", "plugins disable", "plugins disable @", true);
        data.Add("<name-or-id>", "plugins update step", "plugins update step @ --description Sample", true);
        data.Add("<name-or-id>", "plugins update image", "plugins update image @ --name SampleImage", true);
        data.Add("<name>", "plugins update package", "plugins update package @ FILE", true);
        data.Add("<assembly>", "plugins register type", "plugins register type @ --typename Contoso.Plugin", true);
        data.Add("<type>", "plugins register step", "plugins register step @ --message Create --entity account --stage PostOperation", true);
        data.Add("--assembly", "custom-apis register", "custom-apis register new_Api --plugin Contoso.Plugin --assembly @", true);
        data.Add("--plugin", "custom-apis set-plugin", "custom-apis set-plugin new_Api --plugin @", true);
        data.Add("<step>", "plugins register image", "plugins register image @ --name i --type pre", true);
        data.Add("<name-or-id>", "service-endpoints get", "service-endpoints get @", true);
        data.Add("<name-or-id>", "service-endpoints update", "service-endpoints update @ --description Sample", true);
        data.Add("<name-or-id>", "service-endpoints unregister", "service-endpoints unregister @", true);
        data.Add("<name>", "webresources get", "webresources get @", true);
        data.Add("<name>", "webresources url", "webresources url @", true);
        data.Add("<name>", "webresources update", "webresources update @ FILE", true);
        data.Add("<names>", "webresources publish", "webresources publish @", true);
        data.Add("<names>", "webresources publish", "webresources publish alpha.js @", true);
        data.Add("<names>", "webresources publish", "webresources publish @ alpha.js", true);
        data.Add("<names>", "publish", "publish --type webresource @", true);
        data.Add("<names>", "publish", "publish @ --type webresource", true);
        data.Add("<names>", "publish", "publish --type WebResource alpha.js @", true);
        data.Add("<names>", "publish", "publish -t webresource @ alpha.js", true);
        data.Add("<unique-name-or-id>", "custom-apis get", "custom-apis get @", true);
        data.Add("<unique-name-or-id>", "custom-apis update", "custom-apis update @ --description Sample", true);
        data.Add("<unique-name-or-id>", "custom-apis unregister", "custom-apis unregister @", true);
        data.Add("<unique-name-or-id>", "custom-apis set-plugin", "custom-apis set-plugin @ --none", true);
        data.Add("<api-name>", "custom-apis add-parameter", "custom-apis add-parameter @ Parameter --type String --direction Input", true);
        data.Add("<api-name>", "custom-apis update-parameter", "custom-apis update-parameter @ Parameter --description Sample", true);
        data.Add("<api-name>", "custom-apis remove-parameter", "custom-apis remove-parameter @ Parameter", true);
        data.Add("<name-or-id>", "data-providers get", "data-providers get @", true);
        data.Add("<name-or-id>", "data-providers update", "data-providers update @ --retrieve Sample.Plugin", true);
        data.Add("--retrieve", "data-providers update", "data-providers update p --retrieve @", true);
        data.Add("--retrieve-multiple", "data-providers update", "data-providers update p --retrieve-multiple @", true);
        data.Add("--create", "data-providers update", "data-providers update p --create @", true);
        data.Add("--update", "data-providers update", "data-providers update p --update @", true);
        data.Add("--delete", "data-providers update", "data-providers update p --delete @", true);
        data.Add("<name-or-id>", "data-providers unregister", "data-providers unregister @", true);
        data.Add("--data-source", "data-providers list", "data-providers list --data-source @", true);
        data.Add("--data-source", "data-providers register", "data-providers register provider --data-source @", true);
        data.Add("--retrieve", "data-providers register", "data-providers register provider --retrieve @ --data-source source", true);
        data.Add("--retrieve-multiple", "data-providers register", "data-providers register provider --retrieve-multiple @ --data-source source", true);
        data.Add("--create", "data-providers register", "data-providers register provider --create @ --data-source source", true);
        data.Add("--update", "data-providers register", "data-providers register provider --update @ --data-source source", true);
        data.Add("--delete", "data-providers register", "data-providers register provider --delete @ --data-source source", true);
        data.Add("<name-or-id>", "data-sources get", "data-sources get @", true);
        data.Add("<name-or-id>", "data-sources unregister", "data-sources unregister @", true);
        data.Add("--view", "views get", "views get --view @ --entity account", true);
        data.Add("--view", "views add-column", "views add-column --view @ --entity account --column name", true);
        data.Add("--view", "views remove-column", "views remove-column --view @ --entity account --column name", true);
        data.Add("--view", "views update-column", "views update-column --view @ --entity account --column name --width 120", true);
        data.Add("--view", "views reorder-columns", "views reorder-columns --view @ --entity account --columns name,accountnumber", true);
        data.Add("--view", "views set-sort", "views set-sort --view @ --entity account --sort name", true);
        data.Add("--view", "views clear-sort", "views clear-sort --view @ --entity account", true);
        data.Add("--view", "views set-filter", "views set-filter --view @ --entity account --condition statecode:eq:0", true);
        data.Add("--view", "views clear-filter", "views clear-filter --view @ --entity account", true);
        data.Add("--view", "views set-fetchxml", "views set-fetchxml --view @ --entity account --fetchxml view.xml", true);
        data.Add("--form", "forms get", "forms get --form @ --entity account", true);
        data.Add("--form", "forms find-tab", "forms find-tab --form @ --entity account --label Details", true);
        data.Add("--label", "forms find-tab", "forms find-tab --label @ --entity account --form Main", true);
        data.Add("--form", "forms find-section", "forms find-section --form @ --entity account --label Details", true);
        data.Add("--label", "forms find-section", "forms find-section --label @ --entity account --form Main", true);
        data.Add("--form", "forms set-xml", "forms set-xml --form @ --entity account --xml layout.xml", true);
        data.Add("--form", "forms add-tab", "forms add-tab --form @ --entity account --label Details", true);
        data.Add("--form", "forms update-tab", "forms update-tab --form @ --entity account --tab Summary --label New", true);
        data.Add("--tab", "forms update-tab", "forms update-tab --tab @ --entity account --form Main --label New", true);
        data.Add("--form", "forms remove-tab", "forms remove-tab --form @ --entity account --tab Summary", true);
        data.Add("--tab", "forms remove-tab", "forms remove-tab --tab @ --entity account --form Main", true);
        data.Add("--form", "forms add-section", "forms add-section --form @ --entity account --tab Summary --label Details", true);
        data.Add("--tab", "forms add-section", "forms add-section --tab @ --entity account --form Main --label Details", true);
        data.Add("--form", "forms update-section", "forms update-section --form @ --entity account --section General --label New", true);
        data.Add("--section", "forms update-section", "forms update-section --section @ --entity account --form Main --label New", true);
        data.Add("--form", "forms remove-section", "forms remove-section --form @ --entity account --section General", true);
        data.Add("--section", "forms remove-section", "forms remove-section --section @ --entity account --form Main", true);
        data.Add("--form", "forms add-field", "forms add-field --form @ --entity account --section General --field name", true);
        data.Add("--section", "forms add-field", "forms add-field --section @ --entity account --form Main --field name", true);
        data.Add("--form", "forms remove-field", "forms remove-field --form @ --entity account --field name", true);
        data.Add("--section", "forms remove-field", "forms remove-field --section @ --entity account --form Main --field name", true);
        data.Add("--form", "forms reorder-fields-strict", "forms reorder-fields-strict --form @ --entity account --section General --fields name,accountnumber", true);
        data.Add("--section", "forms reorder-fields-strict", "forms reorder-fields-strict --section @ --entity account --form Main --fields name,accountnumber", true);
        data.Add("--form", "forms move-field", "forms move-field --form @ --entity account --field name --from-section First --to-section Second", true);
        data.Add("--from-section", "forms move-field", "forms move-field --from-section @ --entity account --form Main --field name --to-section Second", true);
        data.Add("--to-section", "forms move-field", "forms move-field --to-section @ --entity account --form Main --field name --from-section First", true);
        data.Add("--form", "forms add-subgrid", "forms add-subgrid --form @ --entity account --section General --label Details --target-entity contact --default-view abababab-0000-0000-0000-000000000001", true);
        data.Add("--section", "forms add-subgrid", "forms add-subgrid --section @ --entity account --form Main --label Details --target-entity contact --default-view abababab-0000-0000-0000-000000000001", true);
        data.Add("--form", "forms remove-subgrid", "forms remove-subgrid --form @ --entity account --label Details", true);
        data.Add("--form", "forms repair-bindings", "forms repair-bindings --form @ --entity account", true);
        data.Add("--bot", "model-driven-app add-copilot", "model-driven-app add-copilot --bot @ --app Demo", true);
        data.Add("--bot", "model-driven-app remove-copilot", "model-driven-app remove-copilot --bot @ --app Demo", true);
        data.Add("--form", "model-driven-app set-forms", "model-driven-app set-forms --form @ --app Demo --entity account", true);
        data.Add("--form", "model-driven-app set-forms", "model-driven-app set-forms --form @ --app Demo --entity account --form Second", true);
        data.Add("--form", "model-driven-app set-forms", "model-driven-app set-forms --form First --form @ --app Demo --entity account", true);
        data.Add("--view", "model-driven-app set-views", "model-driven-app set-views --view @ --app Demo --entity account", true);
        data.Add("--view", "model-driven-app set-views", "model-driven-app set-views --view @ --app Demo --entity account --view Second", true);
        data.Add("--view", "model-driven-app set-views", "model-driven-app set-views --view First --view @ --app Demo --entity account", true);
        data.Add("--chart", "model-driven-app set-charts", "model-driven-app set-charts --chart @ --app Demo --entity account", true);
        data.Add("--chart", "model-driven-app set-charts", "model-driven-app set-charts --chart @ --app Demo --entity account --chart Second", true);
        data.Add("--chart", "model-driven-app set-charts", "model-driven-app set-charts --chart First --chart @ --app Demo --entity account", true);
        return data;
    }

    [Theory]
    [MemberData(nameof(CompleteSelectors))]
    public async Task CompleteSelectors_BindExactTokenAndRejectMalformedIds(
        string symbol, string path, string template, bool acceptsNames)
    {
        const string id = "a1b2c3d4-5e6f-4a7b-8c9d-0e1f2a3b4c5d";
        var cases = new List<(string Value, bool Valid)>
        {
            (id, true),
            ("{" + id.ToUpperInvariant() + "}", true),
            // Both stay 36 characters long: Guid.Parse tolerates "+" and "0x" inside blocks.
            ("+1b2c3d4-5e6f-4a7b-8c9d-0e1f2a3b4c5d", false),
            ("a1b2c3d4-0x6f-4a7b-8c9d-0e1f2a3b4c5d", false),
            ("00000000-0000-0000-0000-000000000000", false)
        };
        if (acceptsNames) cases.Add(("Main {East}", true));

        foreach (var (value, valid) in cases)
        {
            // Split before substituting so values and paths containing spaces remain single tokens.
            string[] args = template.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t == "FILE" ? typeof(Program).Assembly.Location : t.Replace("@", value))
                .ToArray();
            ParseResult parsed = Root.Value.Parse(args);

            var chain = new List<string>();
            var matches = new List<SymbolResult>();
            for (SymbolResult? node = parsed.CommandResult; node is CommandResult command; node = command.Parent)
            {
                if (command.Parent is not null) chain.Insert(0, command.Command.Name);
                matches.AddRange(command.Children.Where(child => (child switch
                {
                    OptionResult o when !ReferenceEquals(o.Option, GlobalOptions.CorrelationId) => o.Option.Name,
                    ArgumentResult a => "<" + a.Argument.Name + ">",
                    _ => null
                }) == symbol));
            }

            Assert.Equal(path, string.Join(" ", chain));
            Assert.Single(Assert.Single(matches).Tokens, t => t.Value == value);

            if (valid)
            {
                Assert.Empty(parsed.Errors);
                Assert.NotNull(parsed.Action);
                Assert.IsNotType<ParseErrorAction>(parsed.Action);
                continue;
            }

            // Must hold before invoking, so that no real command action can ever run.
            Assert.IsType<ParseErrorAction>(parsed.Action);
            var rejectionError = Assert.Single(parsed.Errors);
            var allowsCardinalityError = path is "flows enable" or "flows disable";
            var isCardinalityError = string.Equals(rejectionError.Message, "Specify exactly one of --id, --name, or --all.", StringComparison.Ordinal);
            if (!(allowsCardinalityError && isCardinalityError))
            {
                Assert.Contains(value, rejectionError.Message, StringComparison.Ordinal);
                Assert.Contains(symbol, rejectionError.Message, StringComparison.Ordinal);
            }
            var (exit, stdout, stderr) = await Capture(() => Program.InvokeAsync(parsed));
            Assert.Equal(3, exit);
            Assert.Empty(stdout);
            Assert.Contains(symbol, stderr);
            Assert.Contains(value, stderr);
        }
    }

    [Theory]
    [InlineData("publish", new[] { "publish", "--type", "ENTITY", "alpha", "0123456789abcdef0123456789abcdef", "beta" })]
    [InlineData("publish", new[] { "publish", "alpha", "0123456789abcdef0123456789abcdef", "beta", "-t", "entity" })]
    [InlineData("metadata publish", new[] { "metadata", "publish", "alpha", "0123456789abcdef0123456789abcdef", "beta" })]
    public void Parse_CompactHexLiteral_PreservesItemOrder(string expectedPath, string[] args)
    {
        const string literal = "0123456789abcdef0123456789abcdef";

        var parsed = Root.Value.Parse(args);

        Assert.Empty(parsed.Errors);
        Assert.NotNull(parsed.Action);
        Assert.IsNotType<ParseErrorAction>(parsed.Action);

        if (string.Equals(expectedPath, "publish", StringComparison.Ordinal))
        {
            Assert.Equal("publish", parsed.CommandResult.Command.Name);
            var parent = Assert.IsType<CommandResult>(parsed.CommandResult.Parent);
            Assert.Same(parsed.RootCommandResult, parent);
        }
        else
        {
            Assert.Equal("metadata publish", expectedPath);
            Assert.Equal("publish", parsed.CommandResult.Command.Name);
            var parent = Assert.IsType<CommandResult>(parsed.CommandResult.Parent);
            Assert.Equal("metadata", parent.Command.Name);
            var grandparent = Assert.IsType<CommandResult>(parent.Parent);
            Assert.Same(parsed.RootCommandResult, grandparent);
        }

        var items = Assert.Single(
            parsed.CommandResult.Children.OfType<ArgumentResult>(),
            result => string.Equals(result.Argument.Name, "names", StringComparison.Ordinal));
        Assert.Equal(
            new[] { "alpha", literal, "beta" },
            items.Tokens.Select(token => token.Value).ToArray());
    }

    [Fact]
    public void Literal_names_that_resemble_keys_parse_without_errors()
    {
        var literal = new string('c', 32);

        var direct = Root.Value.Parse(new[] { "publish", "--type", "entity", literal });

        var aliased = Root.Value.Parse(new[] { "metadata", "publish", literal });
        Assert.Empty(direct.Errors);
        Assert.Empty(aliased.Errors);

        Assert.Equal("publish", direct.CommandResult.Command.Name);
        var directParent = Assert.IsType<CommandResult>(direct.CommandResult.Parent);
        Assert.Same(direct.RootCommandResult, directParent);

        Assert.Equal("publish", aliased.CommandResult.Command.Name);
        var aliasedParent = Assert.IsType<CommandResult>(aliased.CommandResult.Parent);
        Assert.Equal("metadata", aliasedParent.Command.Name);
        var aliasedGrandparent = Assert.IsType<CommandResult>(aliasedParent.Parent);
        Assert.Same(aliased.RootCommandResult, aliasedGrandparent);

        foreach (var literalResult in new[] { direct, aliased })
        {
            Assert.NotNull(literalResult.Action);
            Assert.IsNotType<ParseErrorAction>(literalResult.Action);

            var literalItems = Assert.Single(
                literalResult.CommandResult.Children.OfType<ArgumentResult>(),
                result => string.Equals(result.Argument.Name, "names", StringComparison.Ordinal));
            Assert.Single(
                literalItems.Tokens,
                token => string.Equals(token.Value, literal, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Damaged_identifier_in_second_position_is_rejected_at_parse_time()
    {
        const string bad = "+ccccccc-0000-0000-0000-000000000001";

        var parsed = Root.Value.Parse(new[] { "publish", "-t", "WEBRESOURCE", "Main Office", bad });

        // Must hold before invocation so a regression can never reach a live handler.
        Assert.IsType<ParseErrorAction>(parsed.Action);

        var (exit, stdout, stderr) = await Capture(() => Program.InvokeAsync(parsed));

        Assert.Equal(3, exit);
        Assert.Empty(stdout);
        Assert.Contains(bad, stderr, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(DamagedCases))]
    public async Task DamagedId_IsRefusedWithExit3_BeforeTheCommandRuns(string symbol, string template, string value)
    {
        var parsed = Root.Value.Parse(Arguments(template, value));

        // The parse error prevents the command action from running.
        Assert.IsType<ParseErrorAction>(parsed.Action);

        var (exit, stdout, stderr) = await Capture(() => Program.InvokeAsync(parsed));

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Equal(string.Empty, stdout);
        Assert.Contains($"{symbol}: ", stderr, StringComparison.Ordinal);
        var shown = symbol == "--ids" ? value.Split(',').First(v => !RecordIdText.TryParse(v, out _)) : value;
        Assert.Contains(OptionValueRules.Quote(shown), stderr, StringComparison.Ordinal);
        Assert.Contains("The command action did not run.", stderr, StringComparison.Ordinal);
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
    public void OnlyTheValidatedTraceDeleteArgumentUsesTheExistingGuidBinding()
    {
        // Preserve the original delete handler binding. Its raw token is covered by the full selector matrix.
        // Any other GUID-typed symbol requires a deliberate review of its raw input validation.
        var guidTyped = new List<string>();
        Walk(Program.CreateRootCommand(includeInternal: true), "ppds", guidTyped);

        Assert.Equal(new[] { "ppds plugin-traces delete <trace-id>" }, guidTyped);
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
    public async Task OtherParseErrors_ExitWithInvalidArguments()
    {
        // The parser itself refuses this one, not a value rule. Exit 1 would mean that a part of the work was done.
        var parsed = Program.CreateRootCommand(includeInternal: false).Parse(["plugin-traces", "list", "--top", "many"]);

        Assert.Null(OptionValueRules.Refusal(parsed));
        var (exit, _, _) = await Capture(() => Program.InvokeAsync(parsed));
        Assert.Equal(ExitCodes.InvalidArguments, exit);
    }

    [Fact]
    public void CustomParsers_AreOnlyTheKnownOnes()
    {
        // A custom parser can turn text into a Guid without the option being typed as one, which the test above cannot
        // see. Only the known parsers exist; a new one must take a record id through RecordIdValues, not a GUID parser.
        var customParsed = new List<string>();
        Walk(Program.CreateRootCommand(includeInternal: true), "ppds", [], customParsed);

        Assert.Contains("--output-format", customParsed); // the walk sees custom parsers at all
        // data import --mode accepts only the names Create, Update and Upsert.
        Assert.All(customParsed, name => Assert.Contains(name, new[] { "--output-format", "--mode" }));
    }

    [Fact]
    public void IdOrNameRefusal_TellsANameToGiveTheExactId()
    {
        var parsed = Root.Value.Parse(["roles", "show", "cccccccc00000000000000000000000a"]);

        var error = Assert.Single(parsed.Errors, e => e.Message.Contains("cccccccc00000000000000000000000a", StringComparison.Ordinal));
        Assert.Contains("resembles a record id but does not match the accepted syntax", error.Message, StringComparison.Ordinal);
        Assert.Contains("If this is a name, give the record's exact id instead", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EmptyRecordIdRefusalExplainsTheNonzeroRequirement()
    {
        var parsed = Root.Value.Parse(["plugin-traces", "delete", Guid.Empty.ToString("D")]);
        Assert.Contains(parsed.Errors, error => error.Message.Contains("not all zeros", StringComparison.Ordinal));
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
