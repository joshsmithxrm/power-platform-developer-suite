using System.IO.Pipelines;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Services.Forms;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Cli.Services.PluginTraces;
using PPDS.Cli.Services.WebResources;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Pooling;
using PPDS.Mcp.Infrastructure;
using PPDS.Mcp.Tools;
using PPDS.Dataverse.Query;
using PPDS.Tests.Shared;
using Xunit;
using IEnvironmentVariableService = PPDS.Cli.Services.EnvironmentVariables.IEnvironmentVariableService;

namespace PPDS.Mcp.Tests.Tools;

/// <summary>
/// #1720: every MCP tool that writes asks the shared environment confirmation service (the one the form tools use)
/// before the service that writes is reached. Each tool is invoked in-process in a session started with
/// <c>--allow-writes</c>, over the real <see cref="EnvironmentConfirmationService"/> and fake domain services; the
/// environment's saved type comes from a fake configuration service. No server process and no Dataverse.
/// </summary>
[Trait("Category", "Unit")]
public sealed class WriteToolEnvironmentConfirmationTests
{
    private const string Target = "https://fixture.example.test";
    private const string Other = "https://other.example.test";
    private const string Id = "11111111-1111-1111-1111-111111111111";
    private static readonly string Hash = new('a', 64);

    // Tool key -> MCP tool name, for every tool that writes to Dataverse.
    private static readonly Dictionary<string, string> Writers = new()
    {
        ["metadata-add-column"] = "ppds_metadata_add_column",
        ["metadata-add-option-value"] = "ppds_metadata_add_option_value",
        ["metadata-create-choice"] = "ppds_metadata_create_choice",
        ["metadata-create-key"] = "ppds_metadata_create_key",
        ["metadata-create-relationship"] = "ppds_metadata_create_relationship",
        ["metadata-create-table"] = "ppds_metadata_create_table",
        ["metadata-update-choice"] = "ppds_metadata_update_choice",
        ["metadata-update-column"] = "ppds_metadata_update_column",
        ["metadata-update-relationship"] = "ppds_metadata_update_relationship",
        ["metadata-update-table"] = "ppds_metadata_update_table",
        ["environment-variables-set"] = "ppds_environment_variables_set",
        ["plugin-traces-delete"] = "ppds_plugin_traces_delete",
        ["web-resources-publish"] = "ppds_web_resources_publish",
        ["forms-add-field"] = "ppds_forms_add_field",
        ["forms-publish"] = "ppds_forms_publish",
    };

    private static readonly string[] ConfirmationCodes =
    {
        EnvironmentConfirmationErrorCodes.Required, EnvironmentConfirmationErrorCodes.TargetMismatch,
        EnvironmentConfirmationErrorCodes.InvalidUrl, EnvironmentConfirmationErrorCodes.ReadOnly,
        EnvironmentConfirmationErrorCodes.Unresolved, EnvironmentConfirmationErrorCodes.PolicyUnavailable,
    };

    public static TheoryData<string> WriteTools()
    {
        var data = new TheoryData<string>();
        foreach (var tool in Writers.Keys) data.Add(tool);
        return data;
    }

    // The writers that take dryRun today.
    public static TheoryData<string> DryRunTools => new()
    {
        "metadata-add-column", "metadata-create-choice", "metadata-create-key", "metadata-create-relationship",
        "metadata-create-table", "metadata-update-choice", "metadata-update-column", "metadata-update-relationship",
        "metadata-update-table", "forms-add-field",
    };

    // Protections that need the acknowledgement: no saved entry, an entry without a type, a Production type, and a
    // Test protection set explicitly.
    public static TheoryData<string, string> WriteToolsByProtectedTarget()
    {
        var data = new TheoryData<string, string>();
        foreach (var tool in Writers.Keys)
            foreach (var target in new[] { "no-entry", "no-type", "production", "test-protection" })
                data.Add(tool, target);
        return data;
    }

    public static TheoryData<string, string> WriteToolsByAnyTarget()
    {
        var data = new TheoryData<string, string>();
        foreach (var tool in Writers.Keys)
            foreach (var target in new[] { "production", "development" })
                data.Add(tool, target);
        return data;
    }

    [Fact]
    public void EveryWritingTool_TakesConfirmEnvironment_AndNoReadingToolDoes()
    {
        var withParameter = typeof(McpToolBase).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods())
            .Select(m => (Tool: m.GetCustomAttribute<McpServerToolAttribute>(), Method: m))
            .Where(x => x.Tool is not null && x.Method.GetParameters()
                .Any(p => p.Name == "confirmEnvironment" && p.ParameterType == typeof(string)))
            .Select(x => x.Tool!.Name!)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(Writers.Values.OrderBy(n => n, StringComparer.Ordinal), withParameter);
        // The server-wide classification (every tool is a writer or a reader, ReadOnlyAndNotFoundErrorTests) lists one
        // more writer: ppds_query_sql, which sends no INSERT, UPDATE or DELETE in any mode (#2085; pinned below).
        Assert.Equal(ReadOnlyAndNotFoundErrorTests.WritingTools.Except(["ppds_query_sql"]).OrderBy(n => n, StringComparer.Ordinal),
            withParameter);
    }

    [Theory]
    [MemberData(nameof(WriteToolsByProtectedTarget))]
    public async Task ProtectedTarget_WithoutConfirmEnvironment_IsConfirmationRequired_BeforeAnythingIsSent(string tool, string target)
    {
        using var fixture = await Fixture.CreateAsync(Protection(target));

        var ex = await Assert.ThrowsAsync<McpException>(() => fixture.InvokeAsync(tool, confirm: null));

        var (code, message) = Parse(ex);
        Assert.Equal(EnvironmentConfirmationErrorCodes.Required, code);
        // The form tools name the service's operation; every other writer names itself.
        Assert.Contains(tool.StartsWith("forms-", StringComparison.Ordinal)
            ? $"' against '{Target}'" : $"Confirm '{Writers[tool]}' against '{Target}'", message);
        fixture.AssertRefusedBeforeAnythingWasSent(policyRead: true);
    }

    [Theory]
    [MemberData(nameof(WriteToolsByAnyTarget))]
    public async Task WrongConfirmEnvironment_IsTargetMismatch_BeforeAnythingIsSent(string tool, string target)
    {
        // A mismatch is refused whatever the protection, Development included, before the policy is read.
        using var fixture = await Fixture.CreateAsync(Protection(target));

        var ex = await Assert.ThrowsAsync<McpException>(() => fixture.InvokeAsync(tool, confirm: Other));

        Assert.Equal(EnvironmentConfirmationErrorCodes.TargetMismatch, Parse(ex).Code);
        fixture.AssertRefusedBeforeAnythingWasSent(policyRead: false);
    }

    [Theory]
    [MemberData(nameof(WriteTools))]
    public async Task ConfirmEnvironmentThatIsNotAUrl_IsInvalidConfirmationUrl_BeforeAnythingIsSent(string tool)
    {
        using var fixture = await Fixture.CreateAsync(Protection("production"));

        var ex = await Assert.ThrowsAsync<McpException>(() => fixture.InvokeAsync(tool, confirm: "fixture"));

        Assert.Equal(EnvironmentConfirmationErrorCodes.InvalidUrl, Parse(ex).Code);
        fixture.AssertRefusedBeforeAnythingWasSent(policyRead: false);
    }

    [Theory]
    [MemberData(nameof(WriteTools))]
    public async Task ProtectedTarget_WithTheSessionsUrl_ReachesTheServiceThatWrites(string tool)
    {
        // Compared after normalisation: scheme and host in any case, a trailing slash ignored.
        using var fixture = await Fixture.CreateAsync(Protection("production"));

        var failure = await Record(() => fixture.InvokeAsync(tool, confirm: "HTTPS://Fixture.Example.Test/"));

        AssertNotAConfirmationRefusal(failure);
        Assert.True(fixture.ServiceCalls > 0, "the service that writes was reached");
    }

    [Theory]
    [MemberData(nameof(WriteTools))]
    public async Task DevelopmentTarget_WithoutConfirmEnvironment_ReachesTheServiceThatWrites(string tool)
    {
        using var fixture = await Fixture.CreateAsync(Protection("development"));

        var failure = await Record(() => fixture.InvokeAsync(tool, confirm: null));

        AssertNotAConfirmationRefusal(failure);
        Assert.True(fixture.ServiceCalls > 0, "the service that writes was reached");
    }

    [Theory]
    [MemberData(nameof(DryRunTools))]
    public async Task DryRun_OnAProtectedTarget_NeedsNoConfirmEnvironment(string tool)
    {
        using var fixture = await Fixture.CreateAsync(Protection("production"));

        var failure = await Record(() => fixture.InvokeAsync(tool, confirm: null, dryRun: true));

        AssertNotAConfirmationRefusal(failure);
        Assert.True(fixture.ServiceCalls > 0, "the preview reached its service");
        fixture.Config.Verify(c => c.GetConfigAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Acknowledgement_LastsForTheSessionsTarget_AndASwitchedTargetNeedsItsOwn()
    {
        // The threat in #1720: with --allowed-env an agent switches to a production environment and writes there.
        using var fixture = await Fixture.CreateAsync(
            new() { [Target] = new() { Url = Target, Type = EnvironmentType.Production }, [Other] = new() { Url = Other, Type = EnvironmentType.Production } },
            allowedEnvironments: [Other]);

        AssertNotAConfirmationRefusal(await Record(() => fixture.InvokeAsync("metadata-update-table", confirm: Target)));
        // The first acknowledgement covers later writes by the session-scoped tools to the same target in this session.
        AssertNotAConfirmationRefusal(await Record(() => fixture.InvokeAsync("environment-variables-set", confirm: null)));

        await fixture.Context.SwitchEnvironmentAsync(new PPDS.Auth.Profiles.EnvironmentInfo { Url = Other, DisplayName = "Other" });
        var callsBefore = fixture.ServiceCalls;

        var unconfirmed = await Assert.ThrowsAsync<McpException>(() => fixture.InvokeAsync("metadata-update-table", confirm: null));
        Assert.Equal(EnvironmentConfirmationErrorCodes.Required, Parse(unconfirmed).Code);
        var stale = await Assert.ThrowsAsync<McpException>(() => fixture.InvokeAsync("metadata-update-table", confirm: Target));
        Assert.Equal(EnvironmentConfirmationErrorCodes.TargetMismatch, Parse(stale).Code);
        Assert.Equal(callsBefore, fixture.ServiceCalls);

        AssertNotAConfirmationRefusal(await Record(() => fixture.InvokeAsync("metadata-update-table", confirm: Other)));
        Assert.True(fixture.ServiceCalls > callsBefore);
    }

    // D6 (#1720): the tools that delete, or write many records or components in one call, need confirmEnvironment on
    // every call to a protected target. Every plugin-trace delete mode is listed, since each deletes records.
    private static readonly string[] EveryCallTools =
        ["plugin-traces-delete", "plugin-traces-delete-ids", "plugin-traces-delete-filter", "web-resources-publish", "forms-publish"];

    public static TheoryData<string, string> EveryCallToolsByProtectedTarget()
    {
        var data = new TheoryData<string, string>();
        foreach (var tool in EveryCallTools)
            foreach (var target in new[] { "no-entry", "no-type", "production", "test-protection" })
                data.Add(tool, target);
        return data;
    }

    public static TheoryData<string> SessionScopedTools()
    {
        var data = new TheoryData<string>();
        foreach (var tool in Writers.Keys.Except(EveryCallTools)) data.Add(tool);
        return data;
    }

    [Fact]
    public void EveryCallTools_AdvertiseTheEveryCallDescription_AndNoOtherWriterDoes()
    {
        var everyCall = typeof(McpToolBase).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods())
            .Select(m => (Tool: m.GetCustomAttribute<McpServerToolAttribute>(), Method: m))
            .Where(x => x.Tool is not null && x.Method.GetParameters().Any(p => p.Name == "confirmEnvironment"
                && p.GetCustomAttribute<System.ComponentModel.DescriptionAttribute>()?.Description == McpToolBase.ConfirmEnvironmentEveryCallDescription))
            .Select(x => x.Tool!.Name!)
            .OrderBy(n => n, StringComparer.Ordinal);

        Assert.Equal(new[] { "ppds_forms_publish", "ppds_plugin_traces_delete", "ppds_web_resources_publish" }, everyCall);
    }

    [Theory]
    [MemberData(nameof(EveryCallToolsByProtectedTarget))]
    public async Task EveryCallTool_AfterAnEarlierAcknowledgement_WithoutConfirmEnvironment_IsRefused_BeforeAnythingIsSent(string tool, string target)
    {
        using var fixture = await Fixture.CreateAsync(Protection(target));
        // An earlier confirmed write in the same session, by a session-scoped tool and by this tool.
        AssertNotAConfirmationRefusal(await Record(() => fixture.InvokeAsync("metadata-update-table", confirm: Target)));
        AssertNotAConfirmationRefusal(await Record(() => fixture.InvokeAsync(tool, confirm: Target)));
        var callsBefore = fixture.ServiceCalls;

        var ex = await Assert.ThrowsAsync<McpException>(() => fixture.InvokeAsync(tool, confirm: null));

        var (code, message) = Parse(ex);
        Assert.Equal(EnvironmentConfirmationErrorCodes.Required, code);
        Assert.Contains("on this call", message);
        Assert.Equal(callsBefore, fixture.ServiceCalls);

        // Given on this call, it goes through again.
        AssertNotAConfirmationRefusal(await Record(() => fixture.InvokeAsync(tool, confirm: Target)));
        Assert.True(fixture.ServiceCalls > callsBefore, "the service that writes was reached");
    }

    [Theory]
    [MemberData(nameof(SessionScopedTools))]
    public async Task SessionScopedTool_AfterAnEarlierAcknowledgement_NeedsNoConfirmEnvironment(string tool)
    {
        using var fixture = await Fixture.CreateAsync(Protection("production"));
        AssertNotAConfirmationRefusal(await Record(() => fixture.InvokeAsync("plugin-traces-delete", confirm: Target)));
        var callsBefore = fixture.ServiceCalls;

        AssertNotAConfirmationRefusal(await Record(() => fixture.InvokeAsync(tool, confirm: null)));
        Assert.True(fixture.ServiceCalls > callsBefore, "the service that writes was reached");
    }

    [Theory]
    [InlineData("plugin-traces-delete")]
    [InlineData("plugin-traces-delete-ids")]
    [InlineData("plugin-traces-delete-filter")]
    [InlineData("web-resources-publish")]
    [InlineData("forms-publish")]
    public async Task EveryCallTool_OnADevelopmentTarget_NeedsNoConfirmEnvironment_OnAnyCall(string tool)
    {
        using var fixture = await Fixture.CreateAsync(Protection("development"));

        AssertNotAConfirmationRefusal(await Record(() => fixture.InvokeAsync(tool, confirm: null)));
        var callsBefore = fixture.ServiceCalls;
        AssertNotAConfirmationRefusal(await Record(() => fixture.InvokeAsync(tool, confirm: null)));
        Assert.True(fixture.ServiceCalls > callsBefore, "the service that writes was reached");
    }

    [Fact]
    public async Task QuerySql_InAWritableSession_NeverSendsDml()
    {
        // ppds_query_sql takes no confirmEnvironment because it sends no INSERT, UPDATE or DELETE in any mode (#2085).
        using var fixture = await Fixture.CreateAsync(Protection("production"));

        await Record(() => new QuerySqlTool(fixture.Context).ExecuteAsync("DELETE FROM account WHERE name = 'x'"));

        fixture.Query.VerifyNoOtherCalls();
        Assert.Equal(0, fixture.ServiceCalls);
    }

    [Fact]
    public async Task OverTheProtocol_EveryWriterAdvertisesConfirmEnvironment_AndAnUnconfirmedWriteIsRefused()
    {
        // The real MCP JSON-RPC transport over every tool in the server assembly, as a client sees them.
        using var fixture = await Fixture.CreateAsync(Protection("production"));
        var collection = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (var type in typeof(McpToolBase).Assembly.GetTypes().Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null))
        {
            var instance = Activator.CreateInstance(type, fixture.Context)!;
            foreach (var method in type.GetMethods().Where(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null))
                collection.Add(McpServerTool.Create(method, instance));
        }
        var requests = new Pipe();
        var responses = new Pipe();
        using var lifetime = new CancellationTokenSource();
        await using var server = McpServerFactory.Create(new StreamServerTransport(requests.Reader.AsStream(), responses.Writer.AsStream()),
            new() { ServerInfo = new() { Name = "write-confirmation-test", Version = "1" }, Capabilities = new() { Tools = new() { ToolCollection = collection } } });
        var serverTask = server.RunAsync(lifetime.Token);
        try
        {
            await using var client = await HangBackstop.WaitAsync(t => McpClientFactory.CreateAsync(
                new StreamClientTransport(requests.Writer.AsStream(), responses.Reader.AsStream()), cancellationToken: t), "the MCP client handshake");
            var tools = await HangBackstop.WaitAsync(t => client.ListToolsAsync(cancellationToken: t).AsTask(), "the tool list");

            var advertising = tools.Where(t => t.JsonSchema.GetProperty("properties").TryGetProperty("confirmEnvironment", out _))
                .Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal);
            Assert.Equal(Writers.Values.OrderBy(n => n, StringComparer.Ordinal), advertising);

            var response = await HangBackstop.WaitAsync(t => client.CallToolAsync("ppds_metadata_update_table",
                new Dictionary<string, object?> { ["solution"] = "Sol", ["entityName"] = "new_table", ["displayName"] = "Renamed" },
                cancellationToken: t).AsTask(), "the MCP response to the unconfirmed write");
            Assert.True(response.IsError);
            Assert.Contains(EnvironmentConfirmationErrorCodes.Required, JsonSerializer.Serialize(response));
            fixture.AssertRefusedBeforeAnythingWasSent(policyRead: true);
        }
        finally
        {
            lifetime.Cancel();
            // The server stops when its lifetime is cancelled; anything other than a clean stop or that cancellation is a failure.
            var shutdown = await Xunit.Record.ExceptionAsync(() => serverTask);
            Assert.True(shutdown is null or OperationCanceledException, $"The server did not stop cleanly: {shutdown}");
        }
    }

    private static Dictionary<string, EnvironmentConfig> Protection(string target) => target switch
    {
        "no-entry" => new(),
        "no-type" => new() { [Target] = new() { Url = Target, Label = "Fixture" } },
        "production" => new() { [Target] = new() { Url = Target, Type = EnvironmentType.Production } },
        "test-protection" => new() { [Target] = new() { Url = Target, Type = EnvironmentType.Test, Protection = ProtectionLevel.Test } },
        "development" => new() { [Target] = new() { Url = Target, Type = EnvironmentType.Development } },
        _ => throw new ArgumentOutOfRangeException(nameof(target)),
    };

    private static async Task<Exception?> Record(Func<Task> call)
    {
        try { await call(); return null; }
        catch (Exception ex) { return ex; }
    }

    private static void AssertNotAConfirmationRefusal(Exception? failure)
    {
        // A fake service answers with defaults, so the call may still fail after the service; it must not be refused.
        if (failure is McpException mcp)
            Assert.DoesNotContain(Parse(mcp).Code, ConfirmationCodes);
    }

    private static (string? Code, string? Message) Parse(McpException ex)
    {
        using var payload = JsonDocument.Parse(ex.Message);
        return (payload.RootElement.GetProperty("errorCode").GetString(),
            payload.RootElement.GetProperty("userMessage").GetString());
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        private readonly string _directory;
        private readonly ProfileStore _store;
        private readonly Mock<IMcpConnectionPoolManager> _pools = new(MockBehavior.Strict);
        private readonly Mock<IMetadataAuthoringService> _metadata = new();
        private readonly Mock<IEnvironmentVariableService> _variables = new();
        private readonly Mock<IPluginTraceService> _traces = new();
        private readonly Mock<IWebResourceService> _webResources = new();
        private readonly Mock<IDataverseConnectionPool> _pool = new();
        private readonly Mock<IMetadataQueryService> _metadataQuery = new();
        private bool _disposed;

        public McpToolContext Context { get; }
        public Mock<IEnvironmentConfigService> Config { get; } = new(MockBehavior.Strict);
        public Mock<IQueryExecutor> Query { get; } = new(MockBehavior.Strict);

        // Calls that reach a service that would write, or the connection pool behind the form service.
        public int ServiceCalls => _metadata.Invocations.Count + _variables.Invocations.Count + _traces.Invocations.Count
            + _webResources.Invocations.Count + _pool.Invocations.Count + _metadataQuery.Invocations.Count;

        private Fixture(Dictionary<string, EnvironmentConfig> configs, List<string> allowedEnvironments)
        {
            _directory = Path.Combine(_tempRoot, "ppds-write-confirmation-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            _store = new ProfileStore(Path.Combine(_directory, "profiles.json"));
            Config.Setup(c => c.GetConfigAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string url, CancellationToken _) => configs.TryGetValue(url, out var config) ? config : null);
            Context = new McpToolContext(_pools.Object, _store, new Mock<ISecureCredentialStore>(MockBehavior.Strict).Object,
                new McpSessionOptions { ReadOnly = false, AllowedEnvironments = allowedEnvironments })
            {
                ServiceProviderFactory = (_, target, acknowledgements, mutations) =>
                {
                    var confirmation = new EnvironmentConfirmationService(Mock.Of<IShakedownGuard>(), target, Config.Object, acknowledgements);
                    return new ServiceCollection()
                        .AddSingleton<IEnvironmentConfirmationService>(confirmation)
                        .AddSingleton(Config.Object)
                        .AddSingleton(_metadata.Object)
                        .AddSingleton(_variables.Object)
                        .AddSingleton(_traces.Object)
                        .AddSingleton(_webResources.Object)
                        .AddSingleton(Query.Object)
                        .AddSingleton<IFormService>(new FormService(_pool.Object, _metadataQuery.Object,
                            NullLogger<FormService>.Instance, confirmation, mutations))
                        .BuildServiceProvider();
                }
            };
        }

        public static async Task<Fixture> CreateAsync(Dictionary<string, EnvironmentConfig> configs, List<string>? allowedEnvironments = null)
        {
            var fixture = new Fixture(configs, allowedEnvironments ?? []);
            try
            {
                await fixture._store.SaveAsync(new ProfileCollection
                {
                    ActiveProfileIndex = 1,
                    Profiles = [new AuthProfile { Index = 1, Name = "fixture", Environment = new() { Url = Target } }]
                });
                await fixture.Context.InitializeAsync();
                return fixture;
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }

        public void AssertRefusedBeforeAnythingWasSent(bool policyRead)
        {
            Assert.Equal(0, ServiceCalls);
            Assert.Empty(_pools.Invocations);
            // The gate reads the saved protection from the local configuration only after the URL check passes.
            Config.Verify(c => c.GetConfigAsync(Target, It.IsAny<CancellationToken>()), policyRead ? Times.Once() : Times.Never());
        }

        public Task InvokeAsync(string tool, string? confirm, bool dryRun = false) => tool switch
        {
            "metadata-add-column" => new MetadataAddColumnTool(Context).ExecuteAsync("Sol", "new_table", "new_col", "Col", "String",
                dryRun: dryRun, confirmEnvironment: confirm),
            "metadata-add-option-value" => new MetadataAddOptionValueTool(Context).ExecuteAsync("Sol", "new_choice", "New",
                confirmEnvironment: confirm),
            "metadata-create-choice" => new MetadataCreateChoiceTool(Context).ExecuteAsync("Sol", "new_choice", "Choice", "Description",
                "[{\"label\":\"A\",\"value\":1}]", dryRun: dryRun, confirmEnvironment: confirm),
            "metadata-create-key" => new MetadataCreateKeyTool(Context).ExecuteAsync("Sol", "new_table", "new_key", "Key", "new_code",
                dryRun: dryRun, confirmEnvironment: confirm),
            "metadata-create-relationship" => new MetadataCreateRelationshipTool(Context).ExecuteAsync("Sol", "account", "contact", "new_rel",
                "manyToMany", dryRun: dryRun, confirmEnvironment: confirm),
            "metadata-create-table" => new MetadataCreateTableTool(Context).ExecuteAsync("Sol", "new_table", "Table", "Tables", "Description",
                "UserOwned", dryRun: dryRun, confirmEnvironment: confirm),
            "metadata-update-choice" => new MetadataUpdateChoiceTool(Context).ExecuteAsync("Sol", "new_choice", displayName: "Renamed",
                dryRun: dryRun, confirmEnvironment: confirm),
            "metadata-update-column" => new MetadataUpdateColumnTool(Context).ExecuteAsync("Sol", "new_table", "new_col", displayName: "Renamed",
                dryRun: dryRun, confirmEnvironment: confirm),
            "metadata-update-relationship" => new MetadataUpdateRelationshipTool(Context).ExecuteAsync("Sol", "new_rel", cascadeDelete: "Cascade",
                dryRun: dryRun, confirmEnvironment: confirm),
            "metadata-update-table" => new MetadataUpdateTableTool(Context).ExecuteAsync("Sol", "new_table", displayName: "Renamed",
                dryRun: dryRun, confirmEnvironment: confirm),
            "environment-variables-set" => new EnvironmentVariablesSetTool(Context).ExecuteAsync("new_Var", "v", confirmEnvironment: confirm),
            "plugin-traces-delete" => new PluginTracesDeleteTool(Context).ExecuteAsync(olderThanDays: 1, confirmEnvironment: confirm),
            "plugin-traces-delete-ids" => new PluginTracesDeleteTool(Context).ExecuteAsync(ids: [Id], confirmEnvironment: confirm),
            "plugin-traces-delete-filter" => new PluginTracesDeleteTool(Context).ExecuteAsync(typeName: "Fixture.Plugin", confirmEnvironment: confirm),
            "web-resources-publish" => new WebResourcesPublishTool(Context).ExecuteAsync([Id], confirmEnvironment: confirm),
            "forms-add-field" => new FormsTools(Context).AddFieldAsync("new_table", Guid.Parse(Id), Guid.Parse(Id), "new_col", Hash,
                dryRun: dryRun, confirmEnvironment: confirm),
            "forms-publish" => new FormsTools(Context).PublishAsync("new_table", Guid.Parse(Id), Hash, "new_table",
                confirmEnvironment: confirm),
            _ => throw new ArgumentOutOfRangeException(nameof(tool)),
        };

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Context.Dispose();
            _store.Dispose();
            if (string.Equals(Path.GetDirectoryName(Path.GetFullPath(_directory)), _tempRoot, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(_directory))
                Directory.Delete(_directory, recursive: true);
        }
    }
}
