using System.ServiceModel;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using ModelContextProtocol;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Query;
using PPDS.Mcp.Infrastructure;
using PPDS.Mcp.Tools;
using Xunit;

namespace PPDS.Mcp.Tests.Tools;

/// <summary>
/// #2357: when Dataverse refuses a read, the MCP answer says why, so an agent can correct its request. The real tools
/// run; only the services behind them, or the connection pool, are fakes. Failures that are not Dataverse's answer
/// stay generic.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RefusedReadReasonTests : IAsyncLifetime
{
    private const string Fetch = "<fetch><entity name=\"account\"><attribute name=\"nosuchcolumn\" /></entity></fetch>";
    private const string Reason = "'Account' entity doesn't contain attribute with Name = 'nosuchcolumn'";
    private const int ObjectDoesNotExist = unchecked((int)0x80040217);

    private readonly string _directory = Directory.CreateTempSubdirectory("ppds-2357-").FullName;
    private readonly Mock<IMetadataQueryService> _metadata = new();
    private readonly Mock<IDataverseConnectionPool> _pool = new();
    private readonly ProfileStore _store;
    private readonly McpToolContext _context;

    public RefusedReadReasonTests()
    {
        _store = new ProfileStore(Path.Combine(_directory, "profiles.json"));
        _context = new McpToolContext(_store, Mock.Of<ISecureCredentialStore>(), new McpSessionOptions())
        {
            ServiceProviderFactory = (_, _, _, _) => new ServiceCollection()
                .AddSingleton(_metadata.Object)
                .AddSingleton<IQueryExecutor>(new QueryExecutor(_pool.Object))
                .AddSingleton(_pool.Object)
                .AddSingleton(Mock.Of<ICachedMetadataProvider>())
                .AddLogging()
                .AddCliApplicationServices()
                .BuildServiceProvider()
        };
    }

    public async Task InitializeAsync()
    {
        await _store.SaveAsync(new ProfileCollection
        {
            ActiveProfileIndex = 1,
            Profiles = [new AuthProfile { Index = 1, Name = "fixture", Environment = new() { Url = "https://fixture.example.test" } }]
        });
        await _context.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        _store.Dispose();
        Directory.Delete(_directory, recursive: true);
        return Task.CompletedTask;
    }

    private static FaultException<OrganizationServiceFault> Fault(string message, int code = unchecked((int)0x80041103))
        => new(new OrganizationServiceFault { ErrorCode = code, Message = message }, new FaultReason(message));

    private void Fail(Exception failure)
    {
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<Microsoft.Xrm.Sdk.Query.QueryBase>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<Microsoft.Xrm.Sdk.Query.QueryBase>())).ThrowsAsync(failure);
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>())).ThrowsAsync(failure);
        _pool.Setup(p => p.GetClientAsync(It.IsAny<PPDS.Dataverse.Client.DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        _metadata.Setup(m => m.GetEntityAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
    }

    /// <summary>Every request fails, whichever way a service sends it.</summary>
    private void FailAll(Exception failure)
    {
        Fail(failure);
        _pool.Setup(p => p.GetClientAsync(It.IsAny<PPDS.Dataverse.Client.DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        _metadata.Setup(m => m.GetEntitiesAsync(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);
    }

    private Task Read(string tool, string input) => tool switch
    {
        "ppds_query_fetch" => new QueryFetchTool(_context).ExecuteAsync(input),
        "ppds_data_schema" => new DataSchemaTool(_context).ExecuteAsync(input),
        "ppds_data_analyze" => new DataAnalyzeTool(_context).ExecuteAsync(input),
        "ppds_metadata_entity" => new MetadataEntityTool(_context).ExecuteAsync(input),
        "ppds_metadata_entities" => new MetadataEntitiesListTool(_context).ExecuteAsync(),
        "ppds_plugin_traces_list" => new PluginTracesListTool(_context).ExecuteAsync(),
        "ppds_plugin_traces_get" => new PluginTracesGetTool(_context).ExecuteAsync(input),
        "ppds_plugin_traces_timeline" => new PluginTracesTimelineTool(_context).ExecuteAsync(input),
        "ppds_plugins_list" => new PluginsListTool(_context).ExecuteAsync(),
        "ppds_plugins_get" => new PluginsGetTool(_context).ExecuteAsync("assembly", input),
        "ppds_solutions_list" => new SolutionsListTool(_context).ExecuteAsync(),
        "ppds_solutions_components" => new SolutionsComponentsTool(_context).ExecuteAsync(input),
        "ppds_import_jobs_list" => new ImportJobsListTool(_context).ExecuteAsync(),
        "ppds_import_jobs_get" => new ImportJobsGetTool(_context).ExecuteAsync(input),
        "ppds_environment_variables_list" => new EnvironmentVariablesListTool(_context).ExecuteAsync(),
        "ppds_environment_variables_get" => new EnvironmentVariablesGetTool(_context).ExecuteAsync(input),
        "ppds_connection_references_list" => new ConnectionReferencesListTool(_context).ExecuteAsync(),
        "ppds_connection_references_get" => new ConnectionReferencesGetTool(_context).ExecuteAsync(input),
        "ppds_connection_references_analyze" => new ConnectionReferencesAnalyzeTool(_context).ExecuteAsync(),
        "ppds_web_resources_list" => new WebResourcesListTool(_context).ExecuteAsync(),
        "ppds_web_resources_get" => new WebResourcesGetTool(_context).ExecuteAsync(input),
        "ppds_custom_apis_list" => new CustomApisListTool(_context).ExecuteAsync(),
        "ppds_data_providers_list" => new DataProvidersListTool(_context).ExecuteAsync(),
        "ppds_service_endpoints_list" => new ServiceEndpointsListTool(_context).ExecuteAsync(),
        _ => throw new ArgumentOutOfRangeException(nameof(tool)),
    };

    private async Task<(string? Code, string Message)> AnswerAsync(string tool, string input)
    {
        var error = await Assert.ThrowsAsync<McpException>(() => Read(tool, input));
        using var payload = JsonDocument.Parse(error.Message);
        return (payload.RootElement.GetProperty("errorCode").GetString(), payload.RootElement.GetProperty("userMessage").GetString()!);
    }

    [Theory]
    [InlineData("ppds_query_fetch", Fetch, false)]
    [InlineData("ppds_query_fetch", Fetch, true)]
    [InlineData("ppds_data_schema", "account", false)]
    [InlineData("ppds_data_analyze", "account", false)]
    [InlineData("ppds_metadata_entity", "account", false)]
    public async Task ARefusedRead_SaysWhatDataverseSaid(string tool, string input, bool wrapped)
    {
        Fail(wrapped ? new InvalidOperationException("outer text", Fault(Reason)) : Fault(Reason));

        Assert.Equal((ErrorCodes.Query.ExecutionFailed, "Dataverse refused the request: " + Reason), await AnswerAsync(tool, input));
    }

    private const string Id = "11111111-1111-1111-1111-111111111111";
    private const string Unprivileged = "Principal user (Id=11111111-1111-1111-1111-111111111111) is missing prvReadThing privilege";
    private const string PrivilegeNamed = "The signed-in user is missing the Dataverse privilege prvReadThing. An administrator can add it to one of the user's security roles.";

    [Theory]
    [InlineData("ppds_metadata_entities")]
    [InlineData("ppds_plugin_traces_get")]
    [InlineData("ppds_plugin_traces_timeline")]
    [InlineData("ppds_plugins_list")]
    [InlineData("ppds_plugins_get")]
    [InlineData("ppds_import_jobs_list")]
    [InlineData("ppds_import_jobs_get")]
    [InlineData("ppds_environment_variables_list")]
    [InlineData("ppds_environment_variables_get")]
    [InlineData("ppds_connection_references_list")]
    [InlineData("ppds_connection_references_get")]
    [InlineData("ppds_connection_references_analyze")]
    [InlineData("ppds_web_resources_list")]
    [InlineData("ppds_custom_apis_list")]
    [InlineData("ppds_data_providers_list")]
    [InlineData("ppds_service_endpoints_list")]
    public async Task AMissingPrivilege_IsNamed(string tool)
    {
        FailAll(Fault(Unprivileged));

        Assert.Equal((ErrorCodes.Query.ExecutionFailed, PrivilegeNamed), await AnswerAsync(tool, Id));
    }

    [Theory]
    [InlineData("ppds_plugin_traces_list", ErrorCodes.PluginTrace.ListFailed)]
    [InlineData("ppds_solutions_list", ErrorCodes.Solution.ListFailed)]
    [InlineData("ppds_solutions_components", ErrorCodes.Solution.GetComponentsFailed)]
    [InlineData("ppds_web_resources_get", ErrorCodes.External.ServiceUnavailable)]
    public async Task AToolWithItsOwnMessage_KeepsItsCode_AndAddsTheReason(string tool, string expected)
    {
        Fail(Fault(Unprivileged));

        var (code, message) = await AnswerAsync(tool, Id);

        Assert.Equal(expected, code);
        Assert.EndsWith(". " + PrivilegeNamed, message);
    }

    [Theory]
    [InlineData("ppds_data_schema")]
    [InlineData("ppds_data_analyze")]
    [InlineData("ppds_metadata_entity")]
    public async Task AnotherMissingRecord_IsNotReportedAsAMissingTable(string tool)
    {
        const string text = "SystemUser With Id = (id) Does Not Exist";
        FailAll(Fault("SystemUser With Id = 11111111-1111-1111-1111-111111111111 Does Not Exist", ObjectDoesNotExist));

        Assert.Equal((ErrorCodes.Query.ExecutionFailed, "Dataverse refused the request: " + text), await AnswerAsync(tool, "account"));
        Assert.Equal((ErrorCodes.Query.ExecutionFailed, "Dataverse refused the request: " + text), await AnswerAsync(tool, "systemuser"));
    }

    [Theory]
    [InlineData("ppds_query_fetch", Fetch, false)]
    [InlineData("ppds_data_schema", "account", true)]
    [InlineData("ppds_metadata_entity", "account", false)]
    [InlineData("ppds_solutions_list", "", true)]
    [InlineData("ppds_plugins_list", "", true)]
    public async Task ASignInThatNeedsTheUser_SaysHowToSignIn(string tool, string input, bool wrapped)
    {
        const string text = "Sign in once with 'ppds auth create'.";
        Exception failure = new AuthenticationException(text, ErrorCodes.Auth.InteractiveSignInBlocked);
        FailAll(wrapped ? new InvalidOperationException("outer text", failure) : failure);

        Assert.Equal((ErrorCodes.Auth.InteractiveSignInBlocked, text), await AnswerAsync(tool, input));
    }

    [Fact]
    public async Task ALongReason_IsCutOff()
    {
        Fail(Fault(new string('x', 2_000_000)));

        var (_, message) = await AnswerAsync("ppds_query_fetch", Fetch);

        Assert.Equal("Dataverse refused the request: " + new string('x', 2000) + " (cut off)", message);
    }

    [Fact]
    public async Task AnEmptyReason_IsSaid()
    {
        Fail(Fault(" "));

        Assert.Equal((ErrorCodes.Query.ExecutionFailed, "Dataverse refused the request and gave no reason (error 0x80041103)."),
            await AnswerAsync("ppds_query_fetch", Fetch));
    }

    [Theory]
    [InlineData("ppds_data_schema", "Could not find an entity with name nosuchtable and id 0 (1).")]
    [InlineData("ppds_data_analyze", "The entity with a name = 'nosuchtable' with namemapping = 'Logical' was not found in the MetadataCache.")]
    [InlineData("ppds_metadata_entity", "Could not find an entity with name nosuchtable and id 0 (1).")]
    public async Task ATableThatDoesNotExist_IsNotFound_ByItsName(string tool, string text)
    {
        Fail(Fault(text, ObjectDoesNotExist));

        var (code, message) = await AnswerAsync(tool, "nosuchtable");

        Assert.Equal(ErrorCodes.Operation.NotFound, code);
        Assert.StartsWith("Table 'nosuchtable' does not exist in this environment.", message);
    }

    [Theory]
    [InlineData("<fetch><entity name=\"account\">", "Invalid FetchXML: Unexpected end of file has occurred.")]
    [InlineData("<fetch></fetch>", "Invalid FetchXML: missing entity element")]
    public async Task FetchXmlThatCannotBeRead_SaysWhatIsWrong(string fetchXml, string expected)
    {
        var (code, message) = await AnswerAsync("ppds_query_fetch", fetchXml);

        Assert.Equal(ErrorCodes.Query.InvalidFetchXml, code);
        Assert.StartsWith(expected, message);
        Assert.DoesNotContain("(Parameter", message);
    }

    [Theory]
    [InlineData("ppds_query_fetch", Fetch)]
    [InlineData("ppds_data_schema", "account")]
    [InlineData("ppds_data_analyze", "account")]
    [InlineData("ppds_metadata_entity", "account")]
    public async Task AFailureThatIsNotDataversesAnswer_StaysGeneric(string tool, string input)
    {
        Fail(new InvalidOperationException("SYNTHETIC internal detail"));

        Assert.Equal((ErrorCodes.Operation.Internal, "An internal error occurred. See server logs for details."), await AnswerAsync(tool, input));
    }

    [Fact]
    public async Task ASecretInDataversesText_IsRedacted()
    {
        Fail(Fault("refused; ClientSecret=SYNTHETIC_NOT_A_SECRET; more"));

        var (_, message) = await AnswerAsync("ppds_query_fetch", Fetch);

        Assert.Contains("refused", message);
        Assert.DoesNotContain("SYNTHETIC_NOT_A_SECRET", message);
    }
}
