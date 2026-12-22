using System.CommandLine;
using System.Text.RegularExpressions;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure.Safety;

/// <summary>
/// Every CLI command is listed here as a read, a command that changes only this computer, or a Dataverse write with
/// the operation name it passes to <c>IShakedownGuard</c>. A new command fails this test until it is listed.
/// The test checks that the source has a guard call with that name. The guard tests of each service and command check
/// that the call comes before the write.
/// </summary>
[Trait("Category", "Unit")]
public sealed class WriteCommandGuardCoverageTests
{
    private const string Read = "read";
    private const string Local = "local";

    /// <summary>One line for each parent command ("." is the root): <c>child=read</c>, <c>child=local</c> or <c>child=operation</c>, with _ for a space.</summary>
    private const string Commands = """
        .: docs=read logs=local publish=metadata.publish serve=local version=local
        api: request=api.request
        auth: clear=local create=local delete=local list=read name=local select=local update=local who=read
        connection-references: analyze=read connections=read flows=read get=read list=read
        connections: get=read list=read
        custom-apis: add-parameter=customapi.parameter.add get=read list=read register=customapi.register remove-parameter=customapi.parameter.remove set-plugin=customapi.setPluginType unregister=customapi.unregister update=customapi.update update-parameter=customapi.parameter.update
        data: analyze=read copy=data.copy delete=data.delete export=read import=data.import load=data.load schema=read truncate=data.truncate update=data.update users=read
        data-providers: get=read list=read register=dataproviders.provider.register unregister=dataproviders.provider.unregister update=dataproviders.provider.update
        data-sources: get=read list=read register=dataproviders.dataSource.register unregister=dataproviders.dataSource.unregister update=read
        deployment-settings: generate=local sync=local validate=read
        env: config=local list=read select=local type=local who=read
        environment-variables: export=read get=read list=read set=envvars.setValue url=read
        flows: disable=flows.state-change enable=flows.state-change get=read list=read url=read
        forms: add-field=modify_form add-section=modify_form add-subgrid=modify_form add-tab=modify_form find-section=read find-tab=read get=read list=read move-field=modify_form remove-field=modify_form remove-section=modify_form remove-subgrid=modify_form remove-tab=modify_form reorder-fields-strict=modify_form repair-bindings=modify_form set-xml=modify_form update-section=modify_form update-tab=modify_form
        import-jobs: data=read get=read list=read url=read wait=read
        logs: dump=local tail=read
        metadata: attributes=read entities=read entity=read keys=read optionset=read optionsets=read publish=metadata.publish relationships=read
        metadata attribute: add-option=metadata.columnOption.add create=metadata.column.create delete=metadata.column.delete remove-option=metadata.columnOption.remove update=metadata.column.update update-option=metadata.columnOption.update
        metadata choice: add-option=metadata.option.add create=metadata.globalChoice.create delete=metadata.globalChoice.delete remove-option=metadata.option.delete reorder=metadata.option.reorder update=metadata.globalChoice.update update-option=metadata.option.update
        metadata column: create=metadata.column.create delete=metadata.column.delete update=metadata.column.update
        metadata entity: add-statusreason=metadata.statusReason.add create=metadata.table.create delete=metadata.table.delete list-statusreasons=read remove-statusreason=metadata.statusReason.remove update=metadata.table.update update-statusreason=metadata.statusReason.update
        metadata key: create=metadata.key.create delete=metadata.key.delete reactivate=metadata.key.reactivate
        metadata optionset: add-option=metadata.option.add create=metadata.globalChoice.create delete=metadata.globalChoice.delete remove-option=metadata.option.delete reorder=metadata.option.reorder update=metadata.globalChoice.update update-option=metadata.option.update
        metadata relationship: create=metadata.relationship.createOneToMany delete=metadata.relationship.delete update=metadata.relationship.update
        metadata table: create=metadata.table.create delete=metadata.table.delete update=metadata.table.update
        model-driven-app: add-copilot=modeldrivenapps.modify add-table=modeldrivenapps.modify get=read inspect-app-assistant=read list=read list-copilots=read remove-copilot=modeldrivenapps.modify remove-table=modeldrivenapps.modify set-charts=modeldrivenapps.modify set-forms=modeldrivenapps.modify set-sitemap-xml=modeldrivenapps.modify set-views=modeldrivenapps.modify sitemap=read
        org: config=local list=read select=local type=local who=read
        plugin-traces: delete=plugintraces.delete get=read list=read related=read timeline=read
        plugin-traces settings: get=read set=plugintraces.setSettings
        plugins: clean=plugins.step.delete deploy=plugins.assembly.upsert diff=read disable=plugins.step.disable enable=plugins.step.enable extract=read get=read list=read unregister=plugins.assembly.unregister
        plugins download: assembly=read package=read
        plugins register: assembly=plugins.assembly.upsert image=plugins.image.upsert package=plugins.package.upsert step=plugins.step.upsert type=plugins.pluginType.upsert
        plugins update: assembly=plugins.assembly.upsert image=plugins.image.update package=plugins.package.upsert step=plugins.step.update
        query: fetch=read sql=read
        query history: clear=local delete=local execute=read get=read list=read
        roles: assign=roles.assignRole list=read remove=roles.removeRole show=read
        schema: compare=read
        service-endpoints: get=read list=read unregister=serviceendpoints.unregister update=serviceendpoints.update
        service-endpoints register: eventhub=serviceendpoints.servicebus.register queue=serviceendpoints.servicebus.register topic=serviceendpoints.servicebus.register webhook=serviceendpoints.webhook.register
        solutions: components=read export=read get=read import=solutions.import list=read publish=solutions.publishAll url=read
        users: list=read roles=read show=read
        views: add-column=views.add-column clear-filter=views.clear-filter clear-sort=views.clear-sort get=read list=read remove-column=views.remove-column reorder-columns=views.reorder-columns set-fetchxml=views.set-fetchxml set-filter=views.set-filter set-sort=views.set-sort update-column=views.update-column
        webresources: create=webresources.create get=read list=read publish=webresources.publish pull=read push=webresources.updateContent update=webresources.updateContent url=read
        """;

    [Fact]
    public void EveryCommandIsListed()
    {
        var actual = Runnable(Program.CreateRootCommand(includeInternal: false)).ToHashSet();
        var listed = Listed().Keys.ToHashSet();

        Assert.True(actual.SetEquals(listed),
            $"Not listed: {string.Join(", ", actual.Except(listed))}. No longer a command: {string.Join(", ", listed.Except(actual))}. " +
            "A command that writes to Dataverse must call IShakedownGuard.EnsureCanMutate before the write.");
    }

    [Fact]
    public void EveryWriteNamesAGuardCallThatExists()
    {
        var source = Path.Combine(PathHelpers.RepoRoot(), "src", "PPDS.Cli");
        var guarded = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"\.(?:EnsureCanMutate\(|EnsureConfirmedAsync\(|EnsureAsync\(\w+,)\s*""([^""]+)"""))
            .Select(m => m.Groups[1].Value)
            .ToHashSet();

        var missing = Listed().Where(c => c.Value is not (Read or Local) && !guarded.Contains(c.Value)).Select(c => $"{c.Key}: {c.Value}");

        Assert.Empty(missing);
    }

    /// <summary>These do not take the option yet (#1704).</summary>
    private static readonly string[] NotYet =
        ["data copy", "data delete", "data import", "data load", "data truncate", "data update"];

    /// <summary>
    /// What the option does is tested in <see cref="PPDS.Cli.Tests.Commands.WritingCommandConfirmationTests"/>.
    /// </summary>
    [Fact]
    public void EveryWriteAndNothingElseTakesConfirmEnv()
    {
        var root = Program.CreateRootCommand(includeInternal: false);
        var writes = Writes().Except(NotYet).Order(StringComparer.Ordinal);
        var takesIt = Listed().Keys.Where(path => Find(root, path).Options.Any(o => o.Name == "--confirm-env")).Order(StringComparer.Ordinal);

        Assert.Equal(string.Join('\n', writes), string.Join('\n', takesIt));
    }

    /// <summary>The commands that write to Dataverse, for example <c>roles assign</c>.</summary>
    internal static IEnumerable<string> Writes() => Listed().Where(c => c.Value is not (Read or Local)).Select(c => c.Key);

    internal static Command Find(Command root, string path)
        => path.Split(' ').Aggregate(root, (parent, name) => parent.Subcommands.Single(c => c.Name == name));

    private static Dictionary<string, string> Listed()
        => Commands.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split(':', 2, StringSplitOptions.TrimEntries))
            .SelectMany(line => line[1].Split(' ').Select(child => child.Split('=', 2))
                .Select(child => (Path: line[0] == "." ? child[0] : $"{line[0]} {child[0]}", Kind: child[1].Replace('_', ' '))))
            .ToDictionary(c => c.Path, c => c.Kind);

    /// <summary>Commands that do something themselves: those with no children, and parents with their own action.</summary>
    private static IEnumerable<string> Runnable(Command parent, string prefix = "")
        => parent.Subcommands.SelectMany(child => Runnable(child, $"{prefix}{child.Name} ")
            .Concat(child.Subcommands.Count == 0 || child.Action is not null ? [prefix + child.Name] : []));
}
