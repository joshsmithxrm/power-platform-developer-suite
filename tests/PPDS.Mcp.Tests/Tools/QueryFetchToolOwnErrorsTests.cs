using System.ServiceModel;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Query.Execution;
using PPDS.Mcp.Infrastructure;
using PPDS.Mcp.Tools;
using Xunit;

namespace PPDS.Mcp.Tests.Tools;

/// <summary>
/// When PPDS does not send a page of a query, or does not take an answer for the end of the result, ppds_query_fetch
/// says what happened and what to change. The real tool and the real query executor run; only the connection is a
/// stand-in. The answer was "The request failed (Query.ExecutionFailed). See server logs for details."
/// </summary>
[Trait("Category", "Unit")]
public sealed class QueryFetchToolOwnErrorsTests : IAsyncLifetime
{
    private const string Hidden = "The request failed";
    private const string Id = "11111111-1111-1111-1111-111111111111";

    private readonly string _directory = Directory.CreateTempSubdirectory("ppds-mcp-query-").FullName;
    private readonly Mock<IDataverseConnectionPool> _pool = new();
    private readonly Mock<IPooledClient> _client = new();
    private readonly ProfileStore _store;
    private readonly McpToolContext _context;

    public QueryFetchToolOwnErrorsTests()
    {
        _store = new ProfileStore(Path.Combine(_directory, "profiles.json"));
        _context = new McpToolContext(_store, Mock.Of<ISecureCredentialStore>(), new McpSessionOptions())
        {
            ServiceProviderFactory = (_, _) => new ServiceCollection()
                .AddSingleton(Mock.Of<IMetadataQueryService>())
                .AddSingleton<IQueryExecutor>(new QueryExecutor(_pool.Object))
                .AddSingleton(_pool.Object)
                .AddSingleton(Mock.Of<ICachedMetadataProvider>())
                .AddLogging()
                .AddCliApplicationServices()
                .BuildServiceProvider()
        };
        _pool.Setup(p => p.GetClientAsync(It.IsAny<PPDS.Dataverse.Client.DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_client.Object);

        // Tables have the id column "<table>id"; componenttype is a choice, every other column is text.
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest request, CancellationToken _) => Describe(request));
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

    private static OrganizationResponse Describe(OrganizationRequest request)
    {
        if (request is RetrieveEntityRequest table)
        {
            var metadata = new EntityMetadata { LogicalName = table.LogicalName };
            typeof(EntityMetadata).GetProperty(nameof(EntityMetadata.PrimaryIdAttribute))!.SetValue(metadata, table.LogicalName + "id");
            return new RetrieveEntityResponse { Results = { ["EntityMetadata"] = metadata } };
        }

        AttributeMetadata column = request is RetrieveAttributeRequest { LogicalName: "componenttype" } ? new PicklistAttributeMetadata() : new StringAttributeMetadata();
        return new RetrieveAttributeResponse { Results = { ["AttributeMetadata"] = column } };
    }

    private static FaultException<OrganizationServiceFault> Fault(string message)
        => new(new OrganizationServiceFault { ErrorCode = unchecked((int)0x80041103), Message = message }, new FaultReason(message));

    private void Rows(Func<string, EntityCollection> answer)
        => _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase query, CancellationToken _) => answer(((FetchExpression)query).Query));

    /// <summary>The tool's answer as an MCP client reads it: the JSON text of the error.</summary>
    private async Task<(string? Code, string Message)> AnswerAsync(string fetchXml)
    {
        var error = await Assert.ThrowsAsync<McpException>(() => new QueryFetchTool(_context).ExecuteAsync(fetchXml));
        using var payload = JsonDocument.Parse(error.Message);
        return (payload.RootElement.GetProperty("errorCode").GetString(), payload.RootElement.GetProperty("userMessage").GetString()!);
    }

    /// <summary>
    /// Dataverse answers the page after row 50,000 of a query that is sorted by a column of a linked table with no
    /// rows and no error. The changelog promises that the tool says that rows may be missing.
    /// </summary>
    [Fact]
    public async Task TheEmptyPageAfterRow50000_SaysThatRowsMayBeMissing_AndWhatToDo()
    {
        Rows(_ => new EntityCollection { EntityName = "solution", MoreRecords = false });

        var (code, message) = await AnswerAsync(
            "<fetch page='11' count='5000'><entity name='solution'><attribute name='uniquename'/>" +
            "<link-entity name='solutioncomponent' from='solutionid' to='solutionid'><attribute name='objectid'/></link-entity></entity></fetch>");

        Assert.Equal(ErrorCodes.Query.ExecutionFailed, code);
        Assert.StartsWith("Page 11 of the solution query starts after row 50,000 and came back empty.", message);
        Assert.Contains("rows after the 50,000th may be missing", message);
        Assert.Contains("start the query from the table with the many rows", message);
        Assert.DoesNotContain(Hidden, message);
    }

    /// <summary>
    /// A later page of a query sorted by a choice column is asked for by its number. When Dataverse refuses it, the
    /// answer says so, with Dataverse's reason, and what to change. Ids and the stack trace in that reason stay out.
    /// </summary>
    [Fact]
    public async Task ARefusedPageOfAQuerySortedByAChoice_SaysWhy_WithoutIdsOrStackTrace()
    {
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Fault($"Paging is not possible for user {Id}.\n   at Microsoft.Crm.Query.Run(String fetch)\n   at Microsoft.Crm.Other()"));

        var (code, message) = await AnswerAsync(
            "<fetch page='3'><entity name='solutioncomponent'><attribute name='objectid'/><order attribute='componenttype'/></entity></fetch>");

        Assert.Equal(ErrorCodes.Query.ExecutionFailed, code);
        Assert.StartsWith("Dataverse refused page 3 of the solutioncomponent query: Paging is not possible for user (id).", message);
        Assert.Contains("Sort by another column, or narrow the query with a filter.", message);
        Assert.DoesNotContain(Id, message);
        Assert.DoesNotContain("Microsoft.Crm", message);
        Assert.DoesNotContain(Hidden, message);
    }

    /// <summary>
    /// Without the id column of a linked table, a later page of a query with such a link is not sent. The text quotes
    /// Dataverse without carrying its fault, so ids are taken out of the whole message.
    /// </summary>
    [Fact]
    public async Task APageThatIsNotSentBecauseALinkedTableIsNotDescribed_SaysSo_WithoutIds()
    {
        _client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveEntityRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Fault($"Principal user (Id={Id}) may not read this."));
        Rows(_ => throw new InvalidOperationException("the page must not be sent"));

        var (code, message) = await AnswerAsync(
            "<fetch page='2'><entity name='solution'><attribute name='uniquename'/>" +
            "<link-entity name='solutioncomponent' from='solutionid' to='solutionid'/></entity></fetch>");

        Assert.Equal(ErrorCodes.Query.ExecutionFailed, code);
        Assert.StartsWith("Dataverse did not describe the table solutioncomponent that the query links to: Principal user (Id=(id)) may not read this.", message);
        Assert.EndsWith("so page 2 was not read.", message);
        Assert.DoesNotContain(Id, message);
    }

    /// <summary>What must stay hidden stays hidden: a failure that is not PPDS's account of the query, with its text.</summary>
    [Fact]
    public async Task AnyOtherFailure_KeepsItsTextToItself()
    {
        Rows(_ => throw new InvalidOperationException("token eyJhbGciOi at https://contoso.example.test"));

        var (code, message) = await AnswerAsync("<fetch><entity name='account'><attribute name='name'/></entity></fetch>");

        Assert.Equal(ErrorCodes.Operation.Internal, code);
        Assert.Equal("An internal error occurred. See server logs for details.", message);
    }

    /// <summary>A secret inside a query error's text does not reach the client either.</summary>
    [Fact]
    public void AQueryError_LosesSecretsAndIdsFromItsText()
    {
        var message = McpToolErrorHelper.QueryMessage(new QueryExecutionException(
            QueryErrorCode.ExecutionFailed, $"Dataverse did not run the query for {Id}: ClientSecret=abc123;Url=x"));

        Assert.DoesNotContain(Id, message);
        Assert.DoesNotContain("abc123", message);
    }
}
