using System.Text.Json;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Migration.Analysis;
using PPDS.Migration.Formats;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Data;

/// <summary>
/// <c>data analyze</c> lists as deferred exactly the fields the import's execution plan holds back from the first
/// write (#2120): the command runs in-process on a schema file (it reads only that file and opens no connection), and
/// its text and JSON output are compared with <see cref="ExecutionPlanBuilder"/>'s plan for the same schema.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public class AnalyzeCommandDeferredFieldsTests : IDisposable
{
    // account.primarycontactid -> contact, contact.parentcustomerid -> account.
    private const string TwoTableCycle = """
        <entities>
          <entity name="account" primaryidfield="accountid" primarynamefield="name">
            <fields>
              <field name="accountid" type="uniqueidentifier" primaryKey="true" />
              <field name="name" type="string" />
              <field name="primarycontactid" type="lookup" lookupType="contact" />
            </fields>
          </entity>
          <entity name="contact" primaryidfield="contactid" primarynamefield="fullname">
            <fields>
              <field name="contactid" type="uniqueidentifier" primaryKey="true" />
              <field name="fullname" type="string" />
              <field name="parentcustomerid" type="customer" lookupType="account" />
            </fields>
          </entity>
        </entities>
        """;

    // As above, and account also refers to itself (parentaccountid).
    private const string SelfReferenceInCycle = """
        <entities>
          <entity name="account" primaryidfield="accountid" primarynamefield="name">
            <fields>
              <field name="accountid" type="uniqueidentifier" primaryKey="true" />
              <field name="name" type="string" />
              <field name="parentaccountid" type="lookup" lookupType="account" />
              <field name="primarycontactid" type="lookup" lookupType="contact" />
            </fields>
          </entity>
          <entity name="contact" primaryidfield="contactid" primarynamefield="fullname">
            <fields>
              <field name="contactid" type="uniqueidentifier" primaryKey="true" />
              <field name="fullname" type="string" />
              <field name="parentcustomerid" type="customer" lookupType="account" />
            </fields>
          </entity>
        </entities>
        """;

    // contact.new_lastemailid -> email, email.to (partylist) -> contact.
    private const string PartylistCycle = """
        <entities>
          <entity name="contact" primaryidfield="contactid" primarynamefield="fullname">
            <fields>
              <field name="contactid" type="uniqueidentifier" primaryKey="true" />
              <field name="fullname" type="string" />
              <field name="new_lastemailid" type="lookup" lookupType="email" />
            </fields>
          </entity>
          <entity name="email" primaryidfield="activityid" primarynamefield="subject">
            <fields>
              <field name="activityid" type="uniqueidentifier" primaryKey="true" />
              <field name="subject" type="string" />
              <field name="to" type="partylist" lookupType="contact" />
            </fields>
          </entity>
        </entities>
        """;

    private readonly List<string> _files = [];

    public void Dispose()
    {
        foreach (var file in _files)
        {
            if (File.Exists(file))
                File.Delete(file);
        }
    }

    public static TheoryData<string, string> Schemas => new()
    {
        { "two-table cycle", TwoTableCycle },
        { "self-reference in a cycle", SelfReferenceInCycle },
        { "partylist in a cycle", PartylistCycle }
    };

    [Theory]
    [MemberData(nameof(Schemas))]
    public async Task JsonDeferredFields_EqualTheImportPlan(string name, string schemaXml)
    {
        var path = WriteSchema(schemaXml);

        var (exit, stdout) = await RunAsync(path, json: true);

        Assert.True(exit == ExitCodes.Success, $"{name}: exit {exit}");
        var reported = ReadJsonDeferred(stdout);
        Assert.Equal(await PlanDeferredAsync(path), reported);
    }

    [Theory]
    [MemberData(nameof(Schemas))]
    public async Task TextDeferredFields_EqualTheImportPlan(string name, string schemaXml)
    {
        var path = WriteSchema(schemaXml);

        var (exit, stdout) = await RunAsync(path, json: false);

        Assert.True(exit == ExitCodes.Success, $"{name}: exit {exit}");
        Assert.Equal(await PlanDeferredAsync(path), ReadTextDeferred(stdout));
    }

    [Fact]
    public async Task TwoTableCycle_ListsOnlyTheLookupOfTheFirstWrittenTable()
    {
        // Before #2120 both directions of the cycle were listed.
        var (_, stdout) = await RunAsync(WriteSchema(TwoTableCycle), json: true);

        Assert.Equal(["account.primarycontactid"], ReadJsonDeferred(stdout));
    }

    [Fact]
    public async Task PartylistInCycle_IsNotListed()
    {
        // The import sends a partylist in the first write; before #2120 it was listed as deferred.
        var (_, stdout) = await RunAsync(WriteSchema(PartylistCycle), json: true);

        Assert.Equal(["contact.new_lastemailid"], ReadJsonDeferred(stdout));
    }

    private string WriteSchema(string xml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"analyze-deferred-{Guid.NewGuid():N}.xml");
        File.WriteAllText(path, xml);
        _files.Add(path);
        return path;
    }

    private static async Task<List<string>> PlanDeferredAsync(string path)
    {
        var schema = await new CmtSchemaReader().ReadAsync(path);
        var graph = new DependencyGraphBuilder().Build(schema);
        var plan = new ExecutionPlanBuilder().Build(graph, schema);
        return Sorted(plan.DeferredFields.SelectMany(kvp => kvp.Value.Select(f => $"{kvp.Key}.{f}")));
    }

    private static List<string> ReadJsonDeferred(string stdout)
    {
        using var doc = JsonDocument.Parse(stdout);
        var deferred = doc.RootElement.GetProperty("data").GetProperty("deferredFields");
        return Sorted(deferred.EnumerateObject()
            .SelectMany(p => p.Value.EnumerateArray().Select(f => $"{p.Name}.{f.GetString()}")));
    }

    private static List<string> ReadTextDeferred(string stdout)
    {
        var lines = stdout.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var start = lines.IndexOf("Deferred Fields:");
        if (start < 0)
            return [];

        return Sorted(lines.Skip(start + 1)
            .TakeWhile(l => l.Length > 0)
            .Select(l => l.Trim()));
    }

    private static List<string> Sorted(IEnumerable<string> items)
        => items.OrderBy(i => i, StringComparer.Ordinal).ToList();

    private static async Task<(int Exit, string Stdout)> RunAsync(string schemaPath, bool json)
    {
        var previousOut = Console.Out;
        var previousError = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            string[] args = json
                ? ["--schema", schemaPath, "--output-format", "json"]
                : ["--schema", schemaPath];
            var parsed = AnalyzeCommand.Create().Parse(args);
            Assert.Empty(parsed.Errors);
            var exit = await parsed.InvokeAsync();
            return (exit, stdout.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }
}
