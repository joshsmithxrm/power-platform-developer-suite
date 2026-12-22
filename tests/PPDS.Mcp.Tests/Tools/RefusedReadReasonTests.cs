using System.ServiceModel;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using ModelContextProtocol;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;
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
        _context = new McpToolContext(Mock.Of<IMcpConnectionPoolManager>(), _store, Mock.Of<ISecureCredentialStore>(), new McpSessionOptions())
        {
            ServiceProviderFactory = (_, _, _, _) => new ServiceCollection()
                .AddSingleton(_metadata.Object)
                .AddSingleton<IQueryExecutor>(new QueryExecutor(_pool.Object))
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
        _pool.Setup(p => p.GetClientAsync(It.IsAny<PPDS.Dataverse.Client.DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        _metadata.Setup(m => m.GetEntityAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
    }

    private Task Read(string tool, string input) => tool switch
    {
        "ppds_query_fetch" => new QueryFetchTool(_context).ExecuteAsync(input),
        "ppds_data_schema" => new DataSchemaTool(_context).ExecuteAsync(input),
        "ppds_data_analyze" => new DataAnalyzeTool(_context).ExecuteAsync(input),
        "ppds_metadata_entity" => new MetadataEntityTool(_context).ExecuteAsync(input),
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

    [Theory]
    [InlineData("ppds_data_schema")]
    [InlineData("ppds_data_analyze")]
    [InlineData("ppds_metadata_entity")]
    public async Task ATableThatDoesNotExist_IsNotFound_ByItsName(string tool)
    {
        Fail(Fault("Could not find an entity with name nosuchtable and id 0 (1).", ObjectDoesNotExist));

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
