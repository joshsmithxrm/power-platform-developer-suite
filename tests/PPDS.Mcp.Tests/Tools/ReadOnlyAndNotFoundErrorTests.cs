using System.ServiceModel;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Services.ConnectionReferences;
using PPDS.Cli.Services.Solutions;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Services.EnvironmentVariables;
using PPDS.Cli.Services.ImportJobs;
using PPDS.Cli.Services.PluginTraces;
using PPDS.Cli.Services.Query;
using PPDS.Cli.Services.WebResources;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Query;
using PPDS.Mcp.Infrastructure;
using PPDS.Mcp.Tools;
using Xunit;
using IEnvironmentVariableService = PPDS.Cli.Services.EnvironmentVariables.IEnvironmentVariableService;

namespace PPDS.Mcp.Tests.Tools;

/// <summary>
/// #1719: a write refused because the session is read-only reaches the client as <c>Environment.ReadOnly</c>, and a
/// target that does not exist as a not-found code, never as <c>Operation.Internal</c> or as a normal-looking result.
/// Each tool is invoked in-process against fakes; no server process and no Dataverse.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ReadOnlyAndNotFoundErrorTests
{
    private const string ReadOnlyCode = "Environment.ReadOnly";
    private const string WebResourceId = "11111111-1111-1111-1111-111111111111";

    // Every MCP tool that can write, by name. The completeness test below finds every [McpServerTool] in the server
    // assembly and fails when one is in neither this list nor ReadingTools, so a new writer cannot be missed.
    public static TheoryData<string> ReadOnlyWriteTools => new()
    {
        "metadata-add-column", "metadata-add-option-value", "metadata-create-choice", "metadata-create-key",
        "metadata-create-relationship", "metadata-create-table", "metadata-update-choice", "metadata-update-column",
        "metadata-update-relationship", "metadata-update-table", "environment-variables-set", "plugin-traces-delete",
        "web-resources-publish", "forms-add-field", "forms-publish"
    };

    internal static readonly string[] WritingTools =
    {
        "ppds_metadata_add_column", "ppds_metadata_add_option_value", "ppds_metadata_create_choice", "ppds_metadata_create_key",
        "ppds_metadata_create_relationship", "ppds_metadata_create_table", "ppds_metadata_update_choice", "ppds_metadata_update_column",
        "ppds_metadata_update_relationship", "ppds_metadata_update_table", "ppds_environment_variables_set", "ppds_plugin_traces_delete",
        "ppds_web_resources_publish", "ppds_forms_add_field", "ppds_forms_publish",
    };

    // Tools that only read Dataverse, or change only this session's own target (ppds_env_select). Checked by reading
    // each tool and the service it calls.
    private static readonly string[] ReadingTools =
    {
        "ppds_auth_who", "ppds_env_list", "ppds_env_select", "ppds_query_sql", "ppds_query_fetch", "ppds_data_analyze", "ppds_data_schema",
        "ppds_metadata_entity", "ppds_metadata_entities", "ppds_forms_list", "ppds_forms_get", "ppds_plugins_list",
        "ppds_plugins_get", "ppds_plugin_traces_list", "ppds_plugin_traces_get", "ppds_plugin_traces_timeline",
        "ppds_connection_references_list", "ppds_connection_references_get", "ppds_connection_references_analyze",
        "ppds_custom_apis_list", "ppds_data_providers_list", "ppds_environment_variables_list", "ppds_environment_variables_get",
        "ppds_import_jobs_list", "ppds_import_jobs_get", "ppds_service_endpoints_list", "ppds_solutions_list",
        "ppds_solutions_components", "ppds_web_resources_list", "ppds_web_resources_get",
    };

    [Fact]
    public void EveryServerTool_IsClassifiedAsWritingOrReading()
    {
        var discovered = typeof(McpToolBase).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods())
            .Select(m => m.GetCustomAttributes(typeof(ModelContextProtocol.Server.McpServerToolAttribute), false)
                .Cast<ModelContextProtocol.Server.McpServerToolAttribute>().SingleOrDefault()?.Name)
            .Where(n => n is not null)
            .ToHashSet();

        Assert.Equal(discovered.OrderBy(n => n), WritingTools.Concat(ReadingTools).OrderBy(n => n));
        // No resources or prompts are served, so no route other than these tools exists.
        Assert.DoesNotContain(typeof(McpToolBase).Assembly.GetTypes(), t =>
            t.GetCustomAttributes(false).Any(a => a.GetType().Name is "McpServerResourceTypeAttribute" or "McpServerPromptTypeAttribute"));
    }

    public static TheoryData<string> ReadOnlyStartUps => new() { "", "--read-only" };

    // The default session (no argument) and a --read-only session are the same: every writing tool is refused with
    // Environment.ReadOnly, naming --allow-writes, before any scope or pool exists, so nothing reaches Dataverse (#1786).
    [Theory]
    [MemberData(nameof(WriteToolsByStartUp))]
    public async Task ReadOnlySession_WriteTool_IsEnvironmentReadOnly_NamingAllowWrites_BeforeAnyConnection(string startUp, string tool)
    {
        using var fixture = await ToolFixture.CreateAsync(StartUp(startUp), configure: _ => { });

        var ex = await Assert.ThrowsAsync<McpException>(() => fixture.InvokeWriteAsync(tool));

        var (code, message) = Parse(ex);
        Assert.Equal(ReadOnlyCode, code);
        Assert.Contains("this MCP session is read-only", message);
        Assert.EndsWith("Writes are refused unless the server is started with --allow-writes.", message);
        // The refusal still comes before any scope or connection is created: nothing reaches Dataverse.
        Assert.Equal(0, fixture.ScopesCreated);
        Assert.Empty(fixture.PoolCalls);
    }

    public static TheoryData<string, string> WriteToolsByStartUp()
    {
        var data = new TheoryData<string, string>();
        foreach (var startUp in new[] { "", "--read-only" })
            foreach (var tool in ReadOnlyWriteTools)
                data.Add(startUp, tool);
        return data;
    }

    [Theory]
    [MemberData(nameof(ReadOnlyWriteTools))]
    public async Task AllowWritesSession_WriteTool_IsNotRefused_AndReachesItsServiceScope(string tool)
    {
        using var fixture = await ToolFixture.CreateAsync(StartUp("--allow-writes"), configure: _ => { });

        // The empty scope has no service registered, so the call fails after the guard; what matters is that it is
        // not the read-only refusal and that the scope the write would use was created.
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => fixture.InvokeWriteAsync(tool));

        if (ex is McpException mcp)
            Assert.NotEqual(ReadOnlyCode, Parse(mcp).Code);
        Assert.Equal(1, fixture.ScopesCreated);
    }

    // SQL never writes, so the answer is the same whether or not the session may write.
    [Theory]
    [InlineData("")]
    [InlineData("--read-only")]
    [InlineData("--allow-writes")]
    public async Task SqlThatWrites_IsRefusedAsNotReadOnly_InEverySession(string startUp)
    {
        var tds = new Mock<ITdsQueryExecutor>(MockBehavior.Strict);
        using var fixture = await ToolFixture.CreateAsync(StartUp(startUp),
            configure: s => s.AddSingleton<ISqlQueryService>(new SqlQueryService(tds.Object)));

        var ex = await Assert.ThrowsAsync<McpException>(
            () => new QuerySqlTool(fixture.Context).ExecuteAsync("DELETE FROM account WHERE name = 'x'"));

        var (code, message) = Parse(ex);
        Assert.Equal(ErrorCodes.Query.TdsIncompatible, code);
        Assert.Contains("read-only", message);
        Assert.Empty(fixture.PoolCalls);
        tds.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("SELECT name FROM account", 100, "SELECT TOP 101  name FROM account", 100)]
    [InlineData("SELECT TOP 90000 name FROM account", 9000, "SELECT TOP 5001 name FROM account", 5000)]
    public async Task Sql_IsRunByDataverse_WithTheToolsRowLimit(string sql, int maxRows, string sent, int limit)
    {
        var tds = new Mock<ITdsQueryExecutor>(MockBehavior.Strict);
        tds.Setup(x => x.ExecuteSqlAsync(sent, limit, It.IsAny<CancellationToken>())).ReturnsAsync(PPDS.Dataverse.Query.QueryResult.Empty("account"));
        using var fixture = await ToolFixture.CreateAsync(StartUp(""),
            configure: s => s.AddSingleton<ISqlQueryService>(new SqlQueryService(tds.Object)));

        var result = await new QuerySqlTool(fixture.Context).ExecuteAsync(sql, maxRows);

        Assert.Null(result.ExecutedFetchXml);
        tds.VerifyAll();
    }

    [Fact]
    public void ReadOnlyRefusalFromTheSharedService_AlsoNamesAllowWrites()
    {
        // The shared confirmation service's own refusal (reached by a service that checks the session itself) gets
        // the same sentence at the MCP boundary; a refusal that already names the option is left alone.
        var ex = Assert.Throws<McpException>(() => McpToolErrorHelper.ThrowStructuredError(
            new PpdsException(ReadOnlyCode, "'forms mutation' is disabled because this session is read-only.")));
        Assert.Equal("'forms mutation' is disabled because this session is read-only. " +
            "Writes are refused unless the server is started with --allow-writes.", Parse(ex).Message);

        var other = Assert.Throws<McpException>(() => McpToolErrorHelper.ThrowStructuredError(
            new PpdsException(ErrorCodes.Operation.NotFound, "Plugin trace not found.")));
        Assert.Equal("Plugin trace not found.", Parse(other).Message);
    }

    private static McpSessionOptions StartUp(string arguments)
        => McpSessionOptions.Parse(arguments.Length == 0 ? [] : arguments.Split(' '));

    // An environment gate that lets the write through; WriteToolEnvironmentConfirmationTests covers the gate (#1720).
    private static IEnvironmentConfirmationService PassingGate => Mock.Of<IEnvironmentConfirmationService>();

    [Fact]
    public async Task EnvironmentVariablesSet_UnknownVariable_IsOperationNotFound_AfterTheSameRequest()
    {
        var service = new Mock<IEnvironmentVariableService>(MockBehavior.Strict);
        service.Setup(s => s.SetValueAsync("new_Missing", "v", It.IsAny<CancellationToken>())).ReturnsAsync(false);
        using var fixture = await ToolFixture.CreateAsync(readOnly: false, configure: s => s.AddSingleton(service.Object).AddSingleton(PassingGate));

        var ex = await Assert.ThrowsAsync<McpException>(
            () => new EnvironmentVariablesSetTool(fixture.Context).ExecuteAsync("new_Missing", "v"));

        var (code, message) = Parse(ex);
        Assert.Equal(ErrorCodes.Operation.NotFound, code);
        Assert.Equal("Environment variable 'new_Missing' not found.", message);
        // The service call that sends the write is the same one, made once.
        service.Verify(s => s.SetValueAsync("new_Missing", "v", It.IsAny<CancellationToken>()), Times.Once);
        service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EnvironmentVariablesSet_KnownVariable_StillReturnsSuccess()
    {
        var service = new Mock<IEnvironmentVariableService>(MockBehavior.Strict);
        service.Setup(s => s.SetValueAsync("new_Known", "v", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        using var fixture = await ToolFixture.CreateAsync(readOnly: false, configure: s => s.AddSingleton(service.Object).AddSingleton(PassingGate));

        var result = await new EnvironmentVariablesSetTool(fixture.Context).ExecuteAsync("new_Known", "v");

        Assert.True(result.Success);
        Assert.Equal("new_Known", result.SchemaName);
        Assert.Equal("Environment variable 'new_Known' value updated successfully.", result.Message);
    }

    [Fact]
    public async Task EnvironmentVariablesSet_UnexpectedFailure_StaysOperationInternal()
    {
        var service = new Mock<IEnvironmentVariableService>(MockBehavior.Strict);
        service.Setup(s => s.SetValueAsync("new_Var", "v", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("synthetic server detail"));
        using var fixture = await ToolFixture.CreateAsync(readOnly: false, configure: s => s.AddSingleton(service.Object).AddSingleton(PassingGate));

        var ex = await Assert.ThrowsAsync<McpException>(
            () => new EnvironmentVariablesSetTool(fixture.Context).ExecuteAsync("new_Var", "v"));

        var (code, _) = Parse(ex);
        Assert.Equal(ErrorCodes.Operation.Internal, code);
        Assert.DoesNotContain("synthetic server detail", ex.Message);
    }

    [Fact]
    public async Task EnvironmentVariablesGet_UnknownVariable_IsOperationNotFound()
    {
        var service = new Mock<IEnvironmentVariableService>(MockBehavior.Strict);
        EnvironmentVariableInfo? none = null;
        service.Setup(s => s.GetAsync("new_Missing", It.IsAny<CancellationToken>())).ReturnsAsync(none);
        using var fixture = await ToolFixture.CreateAsync(readOnly: false, configure: s => s.AddSingleton(service.Object));

        var ex = await Assert.ThrowsAsync<McpException>(
            () => new EnvironmentVariablesGetTool(fixture.Context).ExecuteAsync("new_Missing"));

        var (code, message) = Parse(ex);
        Assert.Equal(ErrorCodes.Operation.NotFound, code);
        Assert.Equal("Environment variable 'new_Missing' not found.", message);
    }

    [Fact]
    public async Task ConnectionReferencesGet_UnknownReference_IsOperationNotFound()
    {
        var service = new Mock<IConnectionReferenceService>(MockBehavior.Strict);
        ConnectionReferenceInfo? none = null;
        service.Setup(s => s.GetAsync("new_missing", It.IsAny<CancellationToken>())).ReturnsAsync(none);
        using var fixture = await ToolFixture.CreateAsync(readOnly: false, configure: s => s.AddSingleton(service.Object));

        var ex = await Assert.ThrowsAsync<McpException>(
            () => new ConnectionReferencesGetTool(fixture.Context).ExecuteAsync("new_missing"));

        var (code, message) = Parse(ex);
        Assert.Equal(ErrorCodes.Operation.NotFound, code);
        Assert.Equal("Connection reference 'new_missing' not found.", message);
    }

    // ppds_web_resources_get runs through the real WebResourceService over a fake pooled client, so the tests see
    // exactly what the service makes of an absent record and of a failed read on each path.

    [Fact]
    public async Task WebResourcesGet_Published_NoRecord_IsWebResourceNotFound_WithTheIdInContext()
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection());
        using var fixture = await ToolFixture.CreateAsync(readOnly: false, configure: s => s.AddSingleton(RealWebResourceService(client)));

        var ex = await Assert.ThrowsAsync<McpException>(
            () => new WebResourcesGetTool(fixture.Context).ExecuteAsync(WebResourceId, published: true));

        var (code, message) = Parse(ex);
        Assert.Equal(ErrorCodes.WebResource.NotFound, code);
        Assert.Equal("Web resource not found.", message);
        Assert.Equal(WebResourceId, Context(ex, "id"));
    }

    [Fact]
    public async Task WebResourcesGet_Published_ReadFails_IsNotNotFound()
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("synthetic timeout"));
        using var fixture = await ToolFixture.CreateAsync(readOnly: false, configure: s => s.AddSingleton(RealWebResourceService(client)));

        var ex = await Assert.ThrowsAsync<McpException>(
            () => new WebResourcesGetTool(fixture.Context).ExecuteAsync(WebResourceId, published: true));

        // #2010: the read failure keeps its own code.
        Assert.Equal(ErrorCodes.Connection.Timeout, Parse(ex).Code);
    }

    [Fact]
    public async Task WebResourcesGet_Unpublished_ReadFails_IsNotNotFound()
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("synthetic timeout"));
        using var fixture = await ToolFixture.CreateAsync(readOnly: false, configure: s => s.AddSingleton(RealWebResourceService(client)));

        var ex = await Assert.ThrowsAsync<McpException>(
            () => new WebResourcesGetTool(fixture.Context).ExecuteAsync(WebResourceId));

        Assert.Equal(ErrorCodes.Connection.Timeout, Parse(ex).Code);
        Assert.DoesNotContain("synthetic timeout", ex.Message);
    }

    /// <summary>#2010: each failure kind of the unpublished read reaches the MCP client with its own code.</summary>
    public static TheoryData<string, string> UnpublishedReadFailures => new()
    {
        { "throttled", ErrorCodes.Connection.Throttled },
        { "privilege", ErrorCodes.Auth.InsufficientPermissions },
        { "privilege denied", ErrorCodes.Auth.InsufficientPermissions },
        { "HTTP 401", ErrorCodes.Auth.Expired },
        { "HTTP 403", ErrorCodes.Auth.InsufficientPermissions },
        { "expired", ErrorCodes.Auth.Expired },
        { "connection", ErrorCodes.Connection.Failed },
        { "other fault", ErrorCodes.External.ServiceUnavailable },
    };

    [Theory]
    [MemberData(nameof(UnpublishedReadFailures))]
    public async Task WebResourcesGet_Unpublished_EachFailureKind_KeepsItsCode(string kind, string expectedCode)
    {
        Exception failure = kind switch
        {
            "throttled" => new FaultException<OrganizationServiceFault>(
                new OrganizationServiceFault { ErrorCode = -2147015902, Message = "Number of requests exceeded the limit" }, "throttled"),
            "privilege" => new FaultException<OrganizationServiceFault>(
                new OrganizationServiceFault { ErrorCode = -2147180286, Message = "Principal user is missing prvReadWebResource privilege" }, "denied"),
            // Dataverse's PrivilegeDenied (0x80040220), which the shared authentication detector does not list.
            "privilege denied" => new FaultException<OrganizationServiceFault>(
                new OrganizationServiceFault { ErrorCode = unchecked((int)0x80040220), Message = "Principal user is missing prvReadWebResource privilege" }, "denied"),
            "expired" => new PPDS.Dataverse.Resilience.DataverseAuthenticationException("Your session has expired.", requiresReauthentication: true),
            "HTTP 401" => new HttpRequestException("Request failed.", null, System.Net.HttpStatusCode.Unauthorized),
            "HTTP 403" => new HttpRequestException("Access denied", null, System.Net.HttpStatusCode.Forbidden),
            "connection" => new HttpRequestException("No such host is known."),
            "other fault" => new FaultException<OrganizationServiceFault>(
                new OrganizationServiceFault { ErrorCode = -2147220891, Message = "Generic SQL error." }, "sql"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        using var fixture = await ToolFixture.CreateAsync(readOnly: false, configure: s => s.AddSingleton(RealWebResourceService(client)));

        var ex = await Assert.ThrowsAsync<McpException>(
            () => new WebResourcesGetTool(fixture.Context).ExecuteAsync(WebResourceId));

        Assert.Equal(expectedCode, Parse(ex).Code);
    }

    [Fact]
    public async Task WebResourcesGet_Unpublished_IncompleteReply_ReportsAServiceError()
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Microsoft.Crm.Sdk.Messages.RetrieveUnpublishedResponse());
        using var fixture = await ToolFixture.CreateAsync(readOnly: false, configure: s => s.AddSingleton(RealWebResourceService(client)));

        var ex = await Assert.ThrowsAsync<McpException>(
            () => new WebResourcesGetTool(fixture.Context).ExecuteAsync(WebResourceId));

        Assert.Equal(ErrorCodes.External.ServiceUnavailable, Parse(ex).Code);
    }

    [Fact]
    public async Task WebResourcesGet_Unpublished_NoRecord_IsWebResourceNotFound_WithTheIdInContext()
    {
        // #2010: the "does not exist" fault Dataverse returns for RetrieveUnpublished is the only failure the service
        // turns into null, so the tool reports it as not-found.
        var notFound = new FaultException<OrganizationServiceFault>(
            new OrganizationServiceFault { ErrorCode = unchecked((int)0x80040217), Message = "webresource With Id = x Does Not Exist" },
            "webresource With Id = x Does Not Exist");
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(notFound);
        using var fixture = await ToolFixture.CreateAsync(readOnly: false, configure: s => s.AddSingleton(RealWebResourceService(client)));

        var ex = await Assert.ThrowsAsync<McpException>(
            () => new WebResourcesGetTool(fixture.Context).ExecuteAsync(WebResourceId));

        var (code, message) = Parse(ex);
        Assert.Equal(ErrorCodes.WebResource.NotFound, code);
        Assert.Equal("Web resource not found.", message);
        Assert.Equal(WebResourceId, Context(ex, "id"));
    }

    // ---- #2084: a text resource whose content does not come back is External.ServiceUnavailable ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WebResourcesGet_TextResourceWithoutContent_IsServiceUnavailable_NotAnEmptyResult(bool published)
    {
        var client = ClientReturning(WebResourceRow(type: 3, base64Content: null), published);
        using var fixture = await ToolFixture.CreateAsync(readOnly: false, configure: s => s.AddSingleton(RealWebResourceService(client)));

        var ex = await Assert.ThrowsAsync<McpException>(
            () => new WebResourcesGetTool(fixture.Context).ExecuteAsync(WebResourceId, published));

        Assert.Equal(ErrorCodes.External.ServiceUnavailable, Parse(ex).Code);
    }

    [Fact]
    public async Task WebResourcesGet_Published_NullReply_IsServiceUnavailable_NotNotFound()
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((EntityCollection)null!);
        using var fixture = await ToolFixture.CreateAsync(readOnly: false, configure: s => s.AddSingleton(RealWebResourceService(client)));

        var ex = await Assert.ThrowsAsync<McpException>(
            () => new WebResourcesGetTool(fixture.Context).ExecuteAsync(WebResourceId, published: true));

        Assert.Equal(ErrorCodes.External.ServiceUnavailable, Parse(ex).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WebResourcesGet_EmptyText_ReturnsEmptyContent(bool published)
    {
        var client = ClientReturning(WebResourceRow(type: 3, base64Content: string.Empty), published);
        using var fixture = await ToolFixture.CreateAsync(readOnly: false, configure: s => s.AddSingleton(RealWebResourceService(client)));

        var result = await new WebResourcesGetTool(fixture.Context).ExecuteAsync(WebResourceId, published);

        Assert.True(result.IsTextType);
        Assert.Equal(string.Empty, result.Content);
        Assert.Null(result.Note);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WebResourcesGet_BinaryWithoutContent_ReturnsMetadataOnly(bool published)
    {
        var client = ClientReturning(WebResourceRow(type: 5, base64Content: null), published);
        using var fixture = await ToolFixture.CreateAsync(readOnly: false, configure: s => s.AddSingleton(RealWebResourceService(client)));

        var result = await new WebResourcesGetTool(fixture.Context).ExecuteAsync(WebResourceId, published);

        Assert.Equal(WebResourceId, result.Id);
        Assert.Equal(5, result.Type);
        Assert.False(result.IsTextType);
        Assert.Null(result.Content);
        Assert.NotNull(result.Note);
    }

    [Theory]
    [InlineData(3, ErrorCodes.External.ServiceUnavailable)]
    [InlineData(0, ErrorCodes.External.ServiceUnavailable)]
    [InlineData(-1, ErrorCodes.WebResource.NotFound)] // the provider reports no resource
    public async Task WebResourcesGet_AlternateProvider_DistinguishesAbsentFromNullContent(int type, string expectedCode)
    {
        var id = Guid.Parse(WebResourceId);
        var service = new Mock<IWebResourceService>(MockBehavior.Strict);
        service.Setup(s => s.GetContentAsync(id, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(type < 0 ? null : new WebResourceContent(id, "new_/app.js", type, null, null));
        using var fixture = await ToolFixture.CreateAsync(readOnly: false, configure: s => s.AddSingleton(service.Object));

        var ex = await Assert.ThrowsAsync<McpException>(
            () => new WebResourcesGetTool(fixture.Context).ExecuteAsync(WebResourceId));

        Assert.Equal(expectedCode, Parse(ex).Code);
    }

    private static Entity WebResourceRow(int type, string? base64Content)
    {
        var row = new Entity("webresource", Guid.Parse(WebResourceId))
        {
            ["name"] = "new_/app.js",
            ["webresourcetype"] = new Microsoft.Xrm.Sdk.OptionSetValue(type),
        };
        if (base64Content is not null) row["content"] = base64Content;
        return row;
    }

    private static Mock<IPooledClient> ClientReturning(Entity row, bool published)
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        if (published)
        {
            client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new EntityCollection([row]));
        }
        else
        {
            var reply = new Microsoft.Crm.Sdk.Messages.RetrieveUnpublishedResponse();
            reply.Results["Entity"] = row;
            client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(reply);
        }
        return client;
    }

    private static IWebResourceService RealWebResourceService(Mock<IPooledClient> client)
    {
        var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        return new WebResourceService(pool.Object, new Mock<ISolutionService>().Object,
            new Mock<IShakedownGuard>().Object, NullLogger<WebResourceService>.Instance);
    }

    [Fact]
    public async Task ImportJobsGet_UnknownId_IsOperationNotFound_WithTheIdInContext()
    {
        var service = new Mock<IImportJobService>(MockBehavior.Strict);
        ImportJobInfo? none = null;
        service.Setup(s => s.GetAsync(Guid.Parse(WebResourceId), It.IsAny<CancellationToken>())).ReturnsAsync(none);
        using var fixture = await ToolFixture.CreateAsync(readOnly: false, configure: s => s.AddSingleton(service.Object));

        var ex = await Assert.ThrowsAsync<McpException>(
            () => new ImportJobsGetTool(fixture.Context).ExecuteAsync(WebResourceId));

        var (code, message) = Parse(ex);
        Assert.Equal(ErrorCodes.Operation.NotFound, code);
        Assert.Equal("Import job not found.", message);
        Assert.Equal(WebResourceId, Context(ex, "id"));
    }

    [Fact]
    public async Task PluginTracesGet_UnknownId_IsOperationNotFound_WithTheIdInContext()
    {
        var service = new Mock<IPluginTraceService>(MockBehavior.Strict);
        PluginTraceDetail? none = null;
        service.Setup(s => s.GetAsync(Guid.Parse(WebResourceId), It.IsAny<CancellationToken>())).ReturnsAsync(none);
        using var fixture = await ToolFixture.CreateAsync(readOnly: false, configure: s => s.AddSingleton(service.Object));

        var ex = await Assert.ThrowsAsync<McpException>(
            () => new PluginTracesGetTool(fixture.Context).ExecuteAsync(WebResourceId));

        var (code, message) = Parse(ex);
        Assert.Equal(ErrorCodes.Operation.NotFound, code);
        Assert.Equal("Plugin trace not found.", message);
        Assert.Equal(WebResourceId, Context(ex, "traceId"));
    }

    private static (string? Code, string? Message) Parse(McpException ex)
    {
        using var payload = JsonDocument.Parse(ex.Message);
        return (payload.RootElement.GetProperty("errorCode").GetString(),
            payload.RootElement.GetProperty("userMessage").GetString());
    }

    private static string? Context(McpException ex, string key)
    {
        using var payload = JsonDocument.Parse(ex.Message);
        return payload.RootElement.GetProperty("context").GetProperty(key).GetString();
    }

    private sealed class ToolFixture : IDisposable
    {
        private readonly string _tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        private readonly string _directory;
        private readonly ProfileStore _store;
        private readonly McpToolContext _context;
        private readonly Mock<IMcpConnectionPoolManager> _pools = new(MockBehavior.Strict);
        private bool _disposed;
        private int _scopesCreated;

        public McpToolContext Context => _context;
        public int ScopesCreated => _scopesCreated;
        public IReadOnlyCollection<IInvocation> PoolCalls => _pools.Invocations;

        private ToolFixture(McpSessionOptions options, Action<IServiceCollection> configure)
        {
            _directory = Path.Combine(_tempRoot, "ppds-readonly-notfound-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            _store = new ProfileStore(Path.Combine(_directory, "profiles.json"));
            _context = new McpToolContext(_pools.Object, _store,
                new Mock<ISecureCredentialStore>(MockBehavior.Strict).Object, options)
            {
                ServiceProviderFactory = (_, _, _, _) =>
                {
                    Interlocked.Increment(ref _scopesCreated);
                    var services = new ServiceCollection();
                    configure(services);
                    return services.BuildServiceProvider();
                }
            };
        }

        public static Task<ToolFixture> CreateAsync(bool readOnly, Action<IServiceCollection> configure)
            => CreateAsync(new McpSessionOptions { ReadOnly = readOnly }, configure);

        public static async Task<ToolFixture> CreateAsync(McpSessionOptions options, Action<IServiceCollection> configure)
        {
            var fixture = new ToolFixture(options, configure);
            try
            {
                await fixture._store.SaveAsync(new ProfileCollection
                {
                    ActiveProfileIndex = 1,
                    Profiles = [new AuthProfile { Index = 1, Name = "fixture", Environment = new() { Url = "https://fixture.example.test" } }]
                });
                await fixture._context.InitializeAsync();
                return fixture;
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }

        public Task InvokeWriteAsync(string tool) => tool switch
        {
            "metadata-add-column" => new MetadataAddColumnTool(_context).ExecuteAsync("Sol", "new_table", "new_col", "Col", "String"),
            "metadata-add-option-value" => new MetadataAddOptionValueTool(_context).ExecuteAsync("Sol", "new_choice", "New"),
            "metadata-create-choice" => new MetadataCreateChoiceTool(_context).ExecuteAsync("Sol", "new_choice", "Choice", "Description", "[{\"label\":\"A\",\"value\":1}]"),
            "metadata-create-key" => new MetadataCreateKeyTool(_context).ExecuteAsync("Sol", "new_table", "new_key", "Key", "new_code"),
            "metadata-create-relationship" => new MetadataCreateRelationshipTool(_context).ExecuteAsync("Sol", "account", "contact", "new_rel", "manyToMany"),
            "metadata-create-table" => new MetadataCreateTableTool(_context).ExecuteAsync("Sol", "new_table", "Table", "Tables", "Description", "UserOwned"),
            "metadata-update-choice" => new MetadataUpdateChoiceTool(_context).ExecuteAsync("Sol", "new_choice", displayName: "Renamed"),
            "metadata-update-column" => new MetadataUpdateColumnTool(_context).ExecuteAsync("Sol", "new_table", "new_col", displayName: "Renamed"),
            "metadata-update-relationship" => new MetadataUpdateRelationshipTool(_context).ExecuteAsync("Sol", "new_rel", cascadeDelete: "Cascade"),
            "metadata-update-table" => new MetadataUpdateTableTool(_context).ExecuteAsync("Sol", "new_table", displayName: "Renamed"),
            "environment-variables-set" => new EnvironmentVariablesSetTool(_context).ExecuteAsync("new_Var", "v"),
            "plugin-traces-delete" => new PluginTracesDeleteTool(_context).ExecuteAsync(olderThanDays: 1),
            "web-resources-publish" => new WebResourcesPublishTool(_context).ExecuteAsync([WebResourceId]),
            "forms-add-field" => new FormsTools(_context).AddFieldAsync("new_table", Guid.Parse(WebResourceId), Guid.Parse(WebResourceId),
                "new_col", new string('a', 64), confirmEnvironment: "https://fixture.example.test"),
            "forms-publish" => new FormsTools(_context).PublishAsync("new_table", Guid.Parse(WebResourceId), new string('a', 64),
                "new_table", confirmEnvironment: "https://fixture.example.test"),
            _ => throw new ArgumentOutOfRangeException(nameof(tool))
        };

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _context.Dispose();
            _store.Dispose();
            if (string.Equals(Path.GetDirectoryName(Path.GetFullPath(_directory)), _tempRoot, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(_directory))
                Directory.Delete(_directory, recursive: true);
        }
    }
}
