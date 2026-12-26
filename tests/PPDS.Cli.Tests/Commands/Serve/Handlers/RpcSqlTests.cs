using System.ServiceModel;
using System.Xml;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.History;
using PPDS.Cli.Services.Query;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Query.Execution;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Serve.Handlers;

/// <summary>
/// <c>query/sql</c> and <c>query/export</c>, the path of the VS Code panel and notebooks, with the Dataverse SQL
/// endpoint as a mock.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RpcSqlTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ppds-rpc-sql-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<ITdsQueryExecutor> _tds = new(MockBehavior.Strict);
    private readonly Mock<IQueryExecutor> _fetch = new(MockBehavior.Strict);
    private ServiceProvider _queryServices = null!;
    private ServiceProvider _authServices = null!;
    private RpcMethodHandler _handler = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        var store = new ProfileStore(Path.Combine(_directory, "profiles.json"));
        var collection = await store.LoadAsync();
        collection.Add(
            new AuthProfile
            {
                Name = "first",
                AuthMethod = AuthMethod.ClientSecret,
                ApplicationId = "client",
                Environment = new() { Url = "https://target.example.test", DisplayName = "Target" }
            },
            setAsActive: true);

        _queryServices = new ServiceCollection()
            .AddSingleton(_tds.Object)
            .AddSingleton(_fetch.Object)
            .AddTransient<ISqlQueryService, SqlQueryService>()
            .BuildServiceProvider();
        var pools = new Mock<IDaemonConnectionPoolManager>();
        pools.SetReturnsDefault(Task.FromResult<IServiceProvider>(_queryServices));
        _authServices = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(Mock.Of<IQueryHistoryService>())
            .BuildServiceProvider();
        _handler = new RpcMethodHandler(pools.Object, _authServices);
    }

    public async Task DisposeAsync()
    {
        _handler.Dispose();
        await _queryServices.DisposeAsync();
        await _authServices.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }

    public static TheoryData<Exception, string, string?> FetchXmlFailures() => new()
    {
        { new FaultException<OrganizationServiceFault>(new OrganizationServiceFault { ErrorCode = 1 }, new FaultReason("No attribute 'x'. orgIndex: 2, id: 7d1a2b3c-0000-4000-8000-00000000abcd")),
            ErrorCodes.External.DataverseRefused, "Dataverse refused the request: No attribute 'x'. orgIndex: 2, id: (id)" },
        { new FaultException<OrganizationServiceFault>(new OrganizationServiceFault { ErrorCode = 1 }, new FaultReason("Principal user (Id=7d1a2b3c-0000-4000-8000-00000000abcd) is missing prvReadAccount privilege")),
            ErrorCodes.External.MissingPrivilege, "The signed-in user is missing the Dataverse privilege prvReadAccount. An administrator can add it to one of the user's security roles." },
        { new QueryExecutionException(QueryErrorCode.ExecutionFailed, "Add an 'order' element to the FetchXML."), ErrorCodes.Query.ExecutionFailed, "Add an 'order' element to the FetchXML." },
        { new XmlException("The 'x' start tag does not match"), ErrorCodes.Query.InvalidFetchXml, "Invalid FetchXML: The 'x' start tag does not match" },
        { new IOException("C:\\secret\\file"), ErrorCodes.Operation.FileAccessFailed, null },
    };

    /// <summary>
    /// The Data Explorer offers Load More for a result without a paging cookie only when the query has an order. For a
    /// query that links to several rows the order is added when it is sent, so the answer names the query as sent.
    /// </summary>
    [Fact]
    public async Task AFetchXmlResult_NamesTheQueryAsItWasSent()
    {
        const string typed = "<fetch><entity name=\"solution\"><link-entity name=\"solutioncomponent\" from=\"solutionid\" to=\"solutionid\" /></entity></fetch>";
        const string sent = "<fetch count=\"100\" page=\"1\"><entity name=\"solution\"><link-entity name=\"solutioncomponent\" from=\"solutionid\" to=\"solutionid\"><order attribute=\"solutioncomponentid\" /></link-entity></entity></fetch>";
        _fetch.Setup(x => x.ExecuteFetchXmlAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueryResult { EntityLogicalName = "solution", Columns = [], Records = [], Count = 0, MoreRecords = true, PagingCookie = null, ExecutedFetchXml = sent });

        var response = await _handler.QueryFetchAsync(new QueryFetchRequest { FetchXml = typed, Top = 100 });

        Assert.True(response.MoreRecords);
        Assert.Null(response.PagingCookie);
        Assert.Equal(sent, response.ExecutedFetchXml);
    }

    /// <summary>A failure that is about the query says why (#2414); any other stays in the log.</summary>
    [Theory]
    [MemberData(nameof(FetchXmlFailures))]
    public async Task AFailedFetchXmlQuery_SaysWhy(Exception failure, string code, string? message)
    {
        const string fetchXml = "<fetch><entity name=\"account\" /></fetch>";
        _fetch.Setup(x => x.ExecuteFetchXmlAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        _fetch.Setup(x => x.ExecuteFetchXmlAllPagesAsync(fetchXml, 100_000, It.IsAny<CancellationToken>())).ThrowsAsync(failure);

        var panel = await Assert.ThrowsAsync<RpcException>(() => _handler.QueryFetchAsync(new QueryFetchRequest { FetchXml = fetchXml, Top = 100 }));
        var export = await Assert.ThrowsAsync<RpcException>(() => _handler.QueryExportAsync(new QueryExportRequest { FetchXml = fetchXml, Format = "csv" }));

        Assert.All([panel, export], ex =>
        {
            Assert.Equal(code, ex.StructuredErrorCode);
            if (message is null)
                Assert.DoesNotContain("secret", ex.Message);
            else
                Assert.Equal(message, ex.Message);
        });
    }

    /// <summary>The panel and the export count pages from 1, so rows would come twice or be missing.</summary>
    [Theory]
    [InlineData("<fetch page=\"2\"><entity name=\"account\" /></fetch>")]
    [InlineData("<fetch count=\"5\" paging-cookie=\"x\"><entity name=\"account\" /></fetch>")]
    public async Task FetchXmlWithItsOwnPage_IsRefusedByThePanelAndTheExport(string fetchXml)
    {
        var panel = await Assert.ThrowsAsync<RpcException>(() => _handler.QueryFetchAsync(new QueryFetchRequest { FetchXml = fetchXml, Top = 100 }));
        var export = await Assert.ThrowsAsync<RpcException>(() => _handler.QueryExportAsync(new QueryExportRequest { FetchXml = fetchXml, Format = "csv" }));

        Assert.All([panel, export], ex =>
        {
            Assert.Equal(ErrorCodes.Validation.InvalidArguments, ex.StructuredErrorCode);
            Assert.Contains("Load More reads the next pages", ex.Message);
        });
    }

    /// <summary>A joined table's column was exported as the main table's column of that name, or as empty (#2456).</summary>
    [Theory]
    [InlineData("csv", "name,c.name,c.jobtitle|Contoso,Anna,Buyer")]
    [InlineData("tsv", "name\tc.name\tc.jobtitle|Contoso\tAnna\tBuyer")]
    [InlineData("json", "[{\"name\":\"Contoso\",\"c.name\":\"Anna\",\"c.jobtitle\":\"Buyer\"}]")]
    public async Task Export_GivesAJoinedTablesColumnItsOwnHeadingAndValue(string format, string expected)
    {
        _fetch.Setup(x => x.ExecuteFetchXmlAllPagesAsync("<fetch />", 100_000, It.IsAny<CancellationToken>())).ReturnsAsync(new QueryResult
        {
            EntityLogicalName = "account",
            Columns =
            [
                new QueryColumn { LogicalName = "name" },
                new QueryColumn { LogicalName = "name", LinkedEntityAlias = "c" },
                new QueryColumn { LogicalName = "jobtitle", LinkedEntityAlias = "c" }
            ],
            Records =
            [
                new Dictionary<string, QueryValue>
                {
                    ["name"] = QueryValue.Simple("Contoso"), ["c.name"] = QueryValue.Simple("Anna"), ["c.jobtitle"] = QueryValue.Simple("Buyer")
                }
            ],
            Count = 1
        });

        var export = await _handler.QueryExportAsync(new QueryExportRequest { FetchXml = "<fetch />", Format = format });

        var content = format == "json"
            ? System.Text.Json.Nodes.JsonNode.Parse(export.Content)!.ToJsonString()
            : export.Content.TrimEnd().Replace(Environment.NewLine, "|");
        Assert.Equal(expected, content);
    }

    private void Returns(int rows, bool more) => _tds
        .Setup(x => x.ExecuteSqlAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(new QueryResult
        {
            EntityLogicalName = "account",
            Columns = [new QueryColumn { LogicalName = "name", DataType = QueryColumnType.String }],
            Records = Enumerable.Range(1, rows)
                .Select(i => (IReadOnlyDictionary<string, QueryValue>)new Dictionary<string, QueryValue> { ["name"] = QueryValue.Simple("A" + i) })
                .ToList(),
            Count = rows,
            MoreRecords = more
        });

    private void Fails(Exception exception) => _tds
        .Setup(x => x.ExecuteSqlAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
        .ThrowsAsync(exception);

    [Fact]
    public async Task Sql_ReturnsWhatDataverseReturned_AndSaysHowItRan()
    {
        Returns(rows: 2, more: true);

        var response = await _handler.QuerySqlAsync(new QuerySqlRequest { Sql = "SELECT name FROM account", Top = 2 });

        _tds.Verify(x => x.ExecuteSqlAsync("SELECT TOP 3  name FROM account", 2, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(["name"], response.Columns.Select(c => c.LogicalName));
        Assert.Equal(2, response.Count);
        Assert.True(response.MoreRecords);
        Assert.Null(response.PagingCookie);
        Assert.Null(response.ExecutedFetchXml);
        Assert.Equal("tds", response.QueryMode);
    }

    [Fact]
    public async Task Sql_ThePanelsDefaultLimit_GivesWayToTheStatementsOwn()
    {
        Returns(rows: 1, more: false);

        await _handler.QuerySqlAsync(new QuerySqlRequest { Sql = "SELECT TOP 500 name FROM account", Top = 100 });

        _tds.Verify(x => x.ExecuteSqlAsync("SELECT TOP 500 name FROM account", null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Sql_AWrite_IsRefusedAndNeverSent()
    {
        var ex = await Assert.ThrowsAsync<RpcException>(() => _handler.QuerySqlAsync(new QuerySqlRequest
        {
            Sql = "DELETE FROM account WHERE name = 'x'"
        }));

        Assert.Equal(ErrorCodes.Query.TdsIncompatible, ex.StructuredErrorCode);
        Assert.Contains("read-only", ex.Message);
        _tds.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("Your account may not run SQL in this environment.")]
    [InlineData("Could not connect to the Dataverse SQL (TDS) endpoint: it is switched off.")]
    public async Task Sql_WhenTheEndpointIsOffOrTheUserLacksThePrivilege_SaysSo(string reason)
    {
        Fails(new QueryExecutionException(QueryErrorCode.TdsConnectionFailed, reason));

        var ex = await Assert.ThrowsAsync<RpcException>(() =>
            _handler.QuerySqlAsync(new QuerySqlRequest { Sql = "SELECT name FROM account" }));

        Assert.Equal(ErrorCodes.Query.TdsConnectionFailed, ex.StructuredErrorCode);
        Assert.Equal(reason, ex.Message);
    }

    [Fact]
    public async Task Sql_TextThatDoesNotParse_SaysWhere()
    {
        var ex = await Assert.ThrowsAsync<RpcException>(() =>
            _handler.QuerySqlAsync(new QuerySqlRequest { Sql = "SELECT name FROM account WHERE" }));

        Assert.Equal(ErrorCodes.Query.ParseError, ex.StructuredErrorCode);
        Assert.NotEmpty(Assert.IsType<RpcErrorData>(ex.ErrorData).Diagnostics!);
        _tds.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Sql_ACancel_ReachesTheQuery()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _tds.Setup(x => x.ExecuteSqlAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, int? _, CancellationToken token) =>
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, token);
                return QueryResult.Empty("account");
            });
        using var cancel = new CancellationTokenSource();

        var running = _handler.QuerySqlAsync(new QuerySqlRequest { Sql = "SELECT name FROM account" }, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    [Theory]
    [InlineData("SELECT name FROM account", null, "SELECT TOP 100001  name FROM account", 100_000)]
    [InlineData("SELECT TOP 200000 name FROM account", null, "SELECT TOP 100001 name FROM account", 100_000)]
    [InlineData("SELECT name FROM account", 200_000, "SELECT TOP 100001  name FROM account", 100_000)]
    [InlineData("SELECT TOP 7 name FROM account", null, "SELECT TOP 7 name FROM account", 100_000)]
    [InlineData("SELECT name FROM account", 7, "SELECT TOP 8  name FROM account", 7)]
    public async Task Export_IsLimited_AndSaysWhenRowsWereLeftOut(string sql, int? top, string sent, int limit)
    {
        Returns(rows: 2, more: true);

        var response = await _handler.QueryExportAsync(new QueryExportRequest { Sql = sql, Top = top });

        _tds.Verify(x => x.ExecuteSqlAsync(sent, limit, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(2, response.RowCount);
        Assert.True(response.MoreRecords);
        Assert.Contains("A2", response.Content);
    }
}
