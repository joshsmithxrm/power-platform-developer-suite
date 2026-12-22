using System.Text.Json;
using FluentAssertions;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Mcp.Infrastructure;
using PPDS.Mcp.Tests.Infrastructure;
using PPDS.Mcp.Tools;
using Xunit;

namespace PPDS.Mcp.Tests.Tools;

/// <summary>
/// #1949: .NET's GUID parser reads some damaged ids as the id of another record. A tool that reads by id refuses them,
/// naming the argument, before it connects.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RecordIdToolTests
{
    private const string Good = "0ccccccc-0000-0000-0000-000000000001";

    private static readonly string[] DamagedIds =
    [
        "+ccccccc-0000-0000-0000-000000000001",     // read as Good
        "0ccccccc-0x00-0000-0000-000000000001",     // read as Good
        "0ccccccc000000000000000000000001",
        "00000000-0000-0000-0000-000000000000",
    ];

    public static TheoryData<string> Damaged => [.. DamagedIds];

    private static readonly Dictionary<string, (string Argument, Func<McpToolContext, string, Task> Call)> Tools = new()
    {
        ["ppds_import_jobs_get"] = ("id", (c, id) => new ImportJobsGetTool(c).ExecuteAsync(id)),
        ["ppds_plugin_traces_get"] = ("traceId", (c, id) => new PluginTracesGetTool(c).ExecuteAsync(id)),
        ["ppds_plugin_traces_timeline"] = ("correlationId", (c, id) => new PluginTracesTimelineTool(c).ExecuteAsync(id)),
        ["ppds_solutions_components"] = ("solutionId", (c, id) => new SolutionsComponentsTool(c).ExecuteAsync(id)),
        ["ppds_web_resources_get"] = ("id", (c, id) => new WebResourcesGetTool(c).ExecuteAsync(id)),
        ["ppds_web_resources_list"] = ("solutionId", (c, id) => new WebResourcesListTool(c).ExecuteAsync(solutionId: id)),
        ["ppds_plugins_get"] = ("nameOrId", (c, id) => new PluginsGetTool(c).ExecuteAsync("step", id)),
    };

    [Theory]
    [MemberData(nameof(Damaged))]
    public async Task ADamagedId_IsRefusedNamingTheArgument_BeforeAnyConnection(string damaged)
    {
        foreach (var (tool, (argument, call)) in Tools)
        {
            await WithContextAsync(async (context, scopes) =>
            {
                var refusal = (await FluentActions.Awaiting(() => call(context, damaged)).Should().ThrowAsync<McpException>(tool)).Which;

                using var payload = JsonDocument.Parse(refusal.Message);
                payload.RootElement.GetProperty("errorCode").GetString().Should().Be("Validation.InvalidValue");
                payload.RootElement.GetProperty("context").GetProperty("field").GetString().Should().Be(argument);
                payload.RootElement.GetProperty("userMessage").GetString().Should().Contain("36 characters");
                scopes().Should().Be(0, tool);
            });
        }
    }

    [Theory]
    [InlineData(Good)]
    [InlineData("{" + Good + "}")]
    public async Task AnExactId_ReachesTheService(string good)
    {
        foreach (var (tool, (_, call)) in Tools)
        {
            await WithContextAsync(async (context, scopes) =>
            {
                await FluentActions.Awaiting(() => call(context, good)).Should().ThrowAsync<McpException>("the test has no connection");
                scopes().Should().Be(1, tool);
            });
        }
    }

    /// <summary>The form tools declare their ids as GUIDs, which the JSON reader takes only in the exact form.</summary>
    [Fact]
    public async Task AFormId_IsReadByTheJsonReader_WhichRefusesADamagedOne()
    {
        await WithContextAsync(async (context, scopes) =>
        {
            var collection = new McpServerPrimitiveCollection<McpServerTool>
            {
                McpServerTool.Create(typeof(FormsTools).GetMethod(nameof(FormsTools.GetAsync))!, new FormsTools(context)),
            };
            await using var server = await RawMcpServer.StartAsync(transport => McpServerFactory.Create(transport,
                new() { ServerInfo = new() { Name = "forms-id-test", Version = "1" }, Capabilities = new() { Tools = new() { ToolCollection = collection } } }));

            foreach (var damaged in DamagedIds)
            {
                var (isError, _) = await server.CallAsync("ppds_forms_get", $$"""{"entityLogicalName":"account","formId":"{{damaged}}"}""");
                isError.Should().BeTrue(damaged);
                scopes().Should().Be(0, damaged);
            }

            await server.CallAsync("ppds_forms_get", $$"""{"entityLogicalName":"account","formId":"{{Good}}"}""");
            scopes().Should().Be(1);
        });
    }

    private static async Task WithContextAsync(Func<McpToolContext, Func<int>, Task> test)
    {
        var directory = Directory.CreateTempSubdirectory("ppds-mcp-record-id-").FullName;
        try
        {
            using var store = new ProfileStore(Path.Combine(directory, "profiles.json"));
            await store.SaveAsync(new() { ActiveProfileIndex = 1, Profiles = [new() { Index = 1, Name = "fixture", Environment = new() { Url = "https://fixture.example.test" } }] });
            var scopes = 0;
            using var context = new McpToolContext(store, Mock.Of<ISecureCredentialStore>(), new McpSessionOptions())
            {
                ServiceProviderFactory = (_, _, _, _) =>
                {
                    scopes++;
                    throw new InvalidOperationException("The test has no connection.");
                }
            };
            await context.InitializeAsync();
            await test(context, () => scopes);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
