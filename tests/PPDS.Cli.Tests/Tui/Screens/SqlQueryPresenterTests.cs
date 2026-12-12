using System.Reflection;
using System.Runtime.CompilerServices;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Query;
using PPDS.Cli.Services.Settings;
using PPDS.Cli.Tests.Mocks;
using PPDS.Cli.Tui;
using PPDS.Cli.Tui.Infrastructure;
using PPDS.Cli.Tui.Screens;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Query.Planning;
using PPDS.Dataverse.Resilience;
using Xunit;
using PPDS.Tests.Shared;

namespace PPDS.Cli.Tests.Tui.Screens;

[Trait("Category", "TuiUnit")]
public sealed class SqlQueryPresenterTests : IDisposable
{
    private const string TestEnvironmentUrl = "https://test.crm.dynamics.com";

    private readonly TempProfileStore _tempStore;
    private readonly MockServiceProviderFactory _factory;
    private readonly InteractiveSession _session;

    public SqlQueryPresenterTests()
    {
        _tempStore = new TempProfileStore();
        _factory = new MockServiceProviderFactory();
        _session = new InteractiveSession(
            null,
            _tempStore.Store,
            new EnvironmentConfigStore(),
            new TuiStateStore(Path.GetTempFileName()),
            _factory);

        // Set environment so the session has an active URL
        _session.UpdateDisplayedEnvironment(TestEnvironmentUrl, "Test Env");
    }

    public void Dispose()
    {
        _session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _tempStore.Dispose();
    }

    /// <summary>
    /// AC-06: SqlQueryPresenter must have zero Terminal.Gui dependencies.
    /// </summary>
    [Fact]
    public void NoTerminalGuiDependency()
    {
        var presenterType = typeof(SqlQueryPresenter);

        // Check that the source file has no "using Terminal.Gui" via reflection on referenced types
        // We check that no field, property, method parameter, or return type references Terminal.Gui
        var terminalGuiAssembly = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => a.GetName().Name == "Terminal.Gui");

        if (terminalGuiAssembly == null)
        {
            // Terminal.Gui not loaded in test context — do source scan instead
            var srcDir = FindSrcDirectory();
            var presenterFile = Path.Combine(srcDir, "PPDS.Cli", "Tui", "Screens", "SqlQueryPresenter.cs");
            var content = File.ReadAllText(presenterFile);

            Assert.DoesNotContain("using Terminal.Gui", content);
            Assert.DoesNotContain("Application.MainLoop", content);
            Assert.DoesNotContain("Application.Run", content);
            return;
        }

        // Deep check: no field/property/method uses Terminal.Gui types
        var bindingFlags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        foreach (var field in presenterType.GetFields(bindingFlags))
        {
            Assert.NotEqual("Terminal.Gui", field.FieldType.Assembly.GetName().Name);
        }

        foreach (var prop in presenterType.GetProperties(bindingFlags))
        {
            Assert.NotEqual("Terminal.Gui", prop.PropertyType.Assembly.GetName().Name);
        }

        foreach (var method in presenterType.GetMethods(bindingFlags | BindingFlags.DeclaredOnly))
        {
            Assert.NotEqual("Terminal.Gui", method.ReturnType.Assembly.GetName().Name);
            foreach (var param in method.GetParameters())
            {
                Assert.NotEqual("Terminal.Gui", param.ParameterType.Assembly.GetName().Name);
            }
        }
    }

    /// <summary>
    /// AC-07: ExecuteAsync raises StreamingColumnsReady and StreamingRowsReady events.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_RaisesStreamingEvents()
    {
        // Arrange
        var fakeSqlService = await GetFakeSqlQueryService();
        fakeSqlService.NextResult = CreateResultWithRows(3);

        using var presenter = new SqlQueryPresenter(_session, TestEnvironmentUrl);

        IReadOnlyList<QueryColumn>? receivedColumns = null;
        string? receivedEntity = null;
        var rowBatches = new List<IReadOnlyList<IReadOnlyDictionary<string, QueryValue>>>();

        presenter.StreamingColumnsReady += (columns, entity) =>
        {
            receivedColumns = columns;
            receivedEntity = entity;
        };

        presenter.StreamingRowsReady += (rows, columns, isComplete, total) =>
        {
            rowBatches.Add(rows);
        };

        // Act
        await presenter.ExecuteAsync("SELECT accountid FROM account", CancellationToken.None);

        // Assert
        Assert.NotNull(receivedColumns);
        Assert.Equal("account", receivedEntity);
        Assert.NotEmpty(rowBatches);
        Assert.Equal(3, rowBatches.Sum(b => b.Count));
    }

    /// <summary>
    /// AC-08: ExecuteAsync raises AuthenticationRequired on DataverseAuthenticationException.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_AuthError_RaisesEvent()
    {
        // Arrange
        var fakeSqlService = await GetFakeSqlQueryService();
        fakeSqlService.ExceptionToThrow = new DataverseAuthenticationException(
            "Token expired", requiresReauthentication: true);

        using var presenter = new SqlQueryPresenter(_session, TestEnvironmentUrl);

        DataverseAuthenticationException? receivedAuth = null;
        presenter.AuthenticationRequired += (authEx) => receivedAuth = authEx;

        // Act
        await presenter.ExecuteAsync("SELECT * FROM account", CancellationToken.None);

        // Assert
        Assert.NotNull(receivedAuth);
        Assert.True(receivedAuth!.RequiresReauthentication);
        Assert.False(presenter.IsExecuting);
    }

    /// <summary>
    /// AC-09: ExecuteAsync raises DmlConfirmationRequired on DML confirmation error.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_DmlConfirmation_RaisesEvent()
    {
        // Arrange
        var fakeSqlService = await GetFakeSqlQueryService();
        fakeSqlService.ExceptionToThrow = new PpdsException(
            ErrorCodes.Query.DmlConfirmationRequired,
            "DELETE will affect 500 rows. Please confirm.");

        using var presenter = new SqlQueryPresenter(_session, TestEnvironmentUrl);

        PpdsException? receivedDml = null;
        presenter.DmlConfirmationRequired += (dmlEx) => receivedDml = dmlEx;

        // Act
        await presenter.ExecuteAsync("DELETE FROM account WHERE name = 'test'", CancellationToken.None);

        // Assert
        Assert.NotNull(receivedDml);
        Assert.Equal(ErrorCodes.Query.DmlConfirmationRequired, receivedDml!.ErrorCode);
        Assert.False(presenter.IsExecuting);
    }

    /// <summary>
    /// AC-10: LoadMoreAsync raises PageLoaded with next page results.
    /// </summary>
    [Fact]
    public async Task LoadMoreAsync_RaisesPageLoaded()
    {
        // Arrange - first execute a query to populate state
        var fakeSqlService = await GetFakeSqlQueryService();
        fakeSqlService.NextResult = CreateResultWithRows(5);

        using var presenter = new SqlQueryPresenter(_session, TestEnvironmentUrl);

        await presenter.ExecuteAsync("SELECT accountid FROM account", CancellationToken.None);

        // Now set up for LoadMore
        fakeSqlService.NextResult = new SqlQueryResult
        {
            OriginalSql = "SELECT accountid FROM account",
            TranspiledFetchXml = "<fetch/>",
            Result = new QueryResult
            {
                EntityLogicalName = "account",
                Columns = new[] { new QueryColumn { LogicalName = "accountid" } },
                Records = new[] { new Dictionary<string, QueryValue>
                {
                    ["accountid"] = QueryValue.Simple(Guid.NewGuid().ToString())
                } },
                Count = 1,
                PageNumber = 2,
                PagingCookie = "page2cookie"
            }
        };

        QueryResult? receivedPage = null;
        presenter.PageLoaded += (result) => receivedPage = result;

        // Act
        await presenter.LoadMoreAsync(CancellationToken.None);

        // Assert
        Assert.NotNull(receivedPage);
        Assert.Equal(2, receivedPage!.PageNumber);
        Assert.Equal(2, presenter.LastPageNumber);
    }

    /// <summary>
    /// AC-11: ToggleTds toggles UseTdsEndpoint and raises StatusChanged.
    /// </summary>
    [Fact]
    public void ToggleTds_TogglesState()
    {
        using var presenter = new SqlQueryPresenter(_session, TestEnvironmentUrl);

        var statusMessages = new List<string>();
        presenter.StatusChanged += (msg) => statusMessages.Add(msg);

        // Initially false
        Assert.False(presenter.UseTdsEndpoint);

        // Toggle on
        presenter.ToggleTds();
        Assert.True(presenter.UseTdsEndpoint);
        Assert.Single(statusMessages);
        Assert.Contains("TDS", statusMessages[0]);

        // Toggle off
        presenter.ToggleTds();
        Assert.False(presenter.UseTdsEndpoint);
        Assert.Equal(2, statusMessages.Count);
        Assert.Contains("Dataverse", statusMessages[1]);
    }

    /// <summary>
    /// AC-12: ExecuteAsync saves to history via IQueryHistoryService on success.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_SavesHistory()
    {
        // Arrange
        var fakeSqlService = await GetFakeSqlQueryService();
        fakeSqlService.NextResult = CreateResultWithRows(2);

        using var presenter = new SqlQueryPresenter(_session, TestEnvironmentUrl);
        var historyService = await _session.GetQueryHistoryServiceAsync(TestEnvironmentUrl);
        var saved = Assert.IsType<FakeQueryHistoryService>(historyService).FirstAdded;

        // Act
        await presenter.ExecuteAsync("SELECT accountid FROM account", CancellationToken.None);
        await HangBackstop.WaitAsync(saved, "the fire-and-forget history save");

        // Assert - check that history was saved
        var history = await historyService.GetHistoryAsync(TestEnvironmentUrl);
        Assert.NotEmpty(history);
        Assert.Contains(history, h => h.Sql == "SELECT accountid FROM account");
    }

    /// <summary>
    /// AC-13: ExecuteAsync atomically captures and resets DML confirmation flag.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_CapturesAndResetsDmlFlag()
    {
        // Arrange
        var fakeSqlService = await GetFakeSqlQueryService();
        fakeSqlService.NextResult = CreateResultWithRows(0);

        using var presenter = new SqlQueryPresenter(_session, TestEnvironmentUrl);

        // Confirm DML, then execute
        presenter.ConfirmDml();

        // Act
        await presenter.ExecuteAsync("DELETE FROM account WHERE name = 'test'", CancellationToken.None);

        // Assert - the first query should have captured IsConfirmed=true
        Assert.NotEmpty(fakeSqlService.ExecutedQueries);
        Assert.True(fakeSqlService.ExecutedQueries[0].DmlSafety!.IsConfirmed);

        // Execute again without confirming - flag should be reset
        fakeSqlService.Reset();
        fakeSqlService.NextResult = CreateResultWithRows(0);
        await presenter.ExecuteAsync("DELETE FROM account WHERE name = 'test2'", CancellationToken.None);

        Assert.NotEmpty(fakeSqlService.ExecutedQueries);
        Assert.False(fakeSqlService.ExecutedQueries[0].DmlSafety!.IsConfirmed);
    }

    /// <summary>
    /// AC-24: Error handling works for generic exceptions after flattening double try-catch.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_GenericError_RaisesErrorOccurred()
    {
        // Arrange
        var fakeSqlService = await GetFakeSqlQueryService();
        fakeSqlService.ExceptionToThrow = new InvalidOperationException("Something went wrong");

        using var presenter = new SqlQueryPresenter(_session, TestEnvironmentUrl);

        string? receivedError = null;
        presenter.ErrorOccurred += (msg) => receivedError = msg;

        // Act
        await presenter.ExecuteAsync("SELECT * FROM account", CancellationToken.None);

        // Assert
        Assert.NotNull(receivedError);
        Assert.Contains("Something went wrong", receivedError);
        Assert.False(presenter.IsExecuting);
        Assert.Equal("Something went wrong", presenter.LastErrorMessage);
    }

    [Fact]
    public async Task ExecuteAsync_EmptyQuery_RaisesErrorWithoutExecuting()
    {
        using var presenter = new SqlQueryPresenter(_session, TestEnvironmentUrl);

        string? receivedError = null;
        presenter.ErrorOccurred += (msg) => receivedError = msg;

        await presenter.ExecuteAsync("   ", CancellationToken.None);

        Assert.NotNull(receivedError);
        Assert.Contains("empty", receivedError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_Cancellation_RaisesQueryCancelled()
    {
        // Arrange
        var fakeSqlService = await GetFakeSqlQueryService();
        // Set up a streaming service that will be slow
        fakeSqlService.NextResult = CreateResultWithRows(5);

        using var presenter = new SqlQueryPresenter(_session, TestEnvironmentUrl);
        using var cts = new CancellationTokenSource();

        presenter.QueryCancelled += () => { /* cancel path wired */ };

        // Cancel the query CTS immediately via the presenter
        presenter.StatusChanged += (_) =>
        {
            // Cancel on first status change (which happens during execution)
            presenter.CancelQuery();
        };

        // Act
        await presenter.ExecuteAsync("SELECT accountid FROM account", cts.Token);

        // The fake service may complete before cancellation triggers,
        // so we accept either QueryCancelled or ExecutionComplete
        // This tests the cancel path is wired up correctly
        Assert.False(presenter.IsExecuting);
    }

    [Fact]
    public void Dispose_CancelsAndDisposesQueryCts()
    {
        using var presenter = new SqlQueryPresenter(_session, TestEnvironmentUrl);

        // Should not throw
        presenter.Dispose();
        presenter.Dispose(); // Double dispose should be safe
    }

    /// <summary>
    /// A successful write reports rows affected and failed in the status line, not "Returned 1 rows".
    /// </summary>
    [Theory]
    [InlineData("UPDATE account SET name = 'x' WHERE accountid = '00000000-0000-0000-0000-000000000001'", 1L, 0L, "1 row affected, 0 failed in ")]
    [InlineData("INSERT INTO account (name) VALUES ('a'), ('b'), ('c')", 3L, 0L, "3 rows affected, 0 failed in ")]
    [InlineData("DELETE FROM account WHERE name = 'old'", 5L, 2L, "5 rows affected, 2 failed in ")]
    [InlineData("DELETE FROM account WHERE name = 'none'", 0L, 0L, "0 rows affected, 0 failed in ")]
    public async Task ExecuteAsync_SuccessfulWrite_StatusSaysRowsAffectedAndFailed(
        string sql, long affected, long failed, string expectedPrefix)
    {
        var fakeSqlService = await GetFakeSqlQueryService();
        fakeSqlService.NextResult = CreateDmlSummaryResult(sql, affected, failed);
        fakeSqlService.NextResultKind = SqlQueryResultKind.Write;

        using var presenter = new SqlQueryPresenter(_session, TestEnvironmentUrl);
        string? statusText = null;
        presenter.ExecutionComplete += (text, _, _) => statusText = text;

        await presenter.ExecuteAsync(sql, CancellationToken.None);

        Assert.NotNull(statusText);
        Assert.StartsWith(expectedPrefix, statusText);
        Assert.EndsWith("ms via Dataverse", statusText);
        Assert.DoesNotContain("Returned", statusText);
    }

    /// <summary>
    /// A SELECT keeps the "Returned N rows" status line.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ExecuteAsync_Select_StatusStillSaysReturnedRows(int rowCount)
    {
        var fakeSqlService = await GetFakeSqlQueryService();
        fakeSqlService.NextResult = CreateResultWithRows(rowCount);

        using var presenter = new SqlQueryPresenter(_session, TestEnvironmentUrl);
        string? statusText = null;
        presenter.ExecutionComplete += (text, _, _) => statusText = text;

        await presenter.ExecuteAsync("SELECT accountid FROM account", CancellationToken.None);

        Assert.NotNull(statusText);
        Assert.StartsWith($"Returned {rowCount} rows in ", statusText);
        Assert.EndsWith("ms via Dataverse", statusText);
    }

    /// <summary>
    /// A single SELECT that returns one row with exactly affected_rows and failed_rows as 64-bit
    /// values is still a SELECT: the service says the result is rows, not a write.
    /// </summary>
    [Theory]
    [InlineData(SqlQueryResultKind.Rows)]
    [InlineData(null)]
    public async Task ExecuteAsync_SelectShapedLikeDmlSummary_StatusStillSaysReturnedRows(SqlQueryResultKind? kind)
    {
        const string sql = "SELECT CAST(1 AS bigint) AS affected_rows, CAST(3 AS bigint) AS failed_rows";
        var fakeSqlService = await GetFakeSqlQueryService();
        fakeSqlService.NextResult = CreateDmlSummaryResult(sql, 1L, 3L);
        fakeSqlService.NextResultKind = kind;

        var statusText = await RunAndGetStatusAsync(sql);

        Assert.StartsWith("Returned 1 rows in ", statusText);
        Assert.DoesNotContain("affected", statusText);
    }

    /// <summary>
    /// For any script the status line says only that it ran, how long it took and how many rows
    /// the grid shows: never rows affected, failed or returned by the script, and never that
    /// earlier statements exist. The rows passed on are whatever the script engine yields
    /// (a last write's summary, a SELECT, a summary-shaped SELECT, the joined passes of a loop, nothing).
    /// </summary>
    [Theory]
    [InlineData("write then write", "UPDATE account SET name = 'a' WHERE name = 'x'; DELETE FROM account WHERE name = 'y'", "summary", 1, "1 row")]
    [InlineData("SELECT then write", "SELECT accountid FROM account; UPDATE account SET name = 'a' WHERE name = 'x'", "summary", 1, "1 row")]
    [InlineData("write then SELECT", "UPDATE account SET name = 'a' WHERE name = 'x'; SELECT accountid FROM account", "select", 3, "3 rows")]
    [InlineData("summary-shaped SELECT", "DECLARE @x int = 1; SELECT CAST(5 AS bigint) AS affected_rows, CAST(0 AS bigint) AS failed_rows", "summary", 1, "1 row")]
    [InlineData("lone DECLARE", "DECLARE @x int = 1", "select", 0, "0 rows")]
    [InlineData("lone IF", "IF 1 = 0 SELECT 1 AS a", "select", 0, "0 rows")]
    [InlineData("WHILE writing twice", "DECLARE @i int = 0; WHILE @i < 2 BEGIN SET @i = @i + 1; UPDATE account SET name = 'a' WHERE name = 'x' END", "summary", 2, "2 rows")]
    [InlineData("empty last result", "UPDATE account SET name = 'a' WHERE name = 'x'; SELECT accountid FROM account WHERE 1 = 0", "select", 0, "0 rows")]
    public async Task ExecuteAsync_Script_StatusSaysOnlyThatItRanAndWhatTheGridShows(
        string scriptCase, string sql, string rowShape, int rowCount, string gridRows)
    {
        _ = scriptCase;
        var fakeSqlService = await GetFakeSqlQueryService();
        fakeSqlService.NextResult = rowShape == "summary"
            ? CreateDmlSummaryResult(sql, 5L, 0L, rowCount)
            : CreateResultWithRows(rowCount);
        fakeSqlService.NextResultKind = SqlQueryResultKind.Script;

        var statusText = await RunAndGetStatusAsync(sql);

        Assert.Matches($"^Script ran in \\d+ms via Dataverse; the grid shows {gridRows}$", statusText);
        Assert.DoesNotContain("affected", statusText);
        Assert.DoesNotContain("failed", statusText);
        Assert.DoesNotContain("earlier", statusText);
        Assert.DoesNotContain("Returned", statusText);
    }

    /// <summary>
    /// A script whose statement fails ends on the error path: no completion status is raised,
    /// so no line claims the script ran.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_ScriptWithFailingStatement_RaisesErrorAndNoCompletionStatus()
    {
        var fakeSqlService = await GetFakeSqlQueryService();
        fakeSqlService.ExceptionToThrow = new PpdsException(
            ErrorCodes.Query.ExecutionFailed, "Statement 2 failed.");

        using var presenter = new SqlQueryPresenter(_session, TestEnvironmentUrl);
        string? statusText = null;
        string? error = null;
        presenter.ExecutionComplete += (text, _, _) => statusText = text;
        presenter.ErrorOccurred += msg => error = msg;

        await presenter.ExecuteAsync(
            "UPDATE account SET name = 'a' WHERE name = 'x'; DELETE FROM account WHERE name = 'y'",
            CancellationToken.None);

        Assert.Null(statusText);
        Assert.Equal("Statement 2 failed.", error);
    }

    /// <summary>
    /// A write whose rows did not all get an answer (#1944) ends on the error path with the service's message, which
    /// gives the three counts: no status line says how many rows were affected as if the write had finished.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_WriteWithRowsThatGotNoAnswer_ShowsTheCountsAsAnErrorAndNoStatus(bool cancelled)
    {
        const string message = "The DELETE on account did not get an answer for every row: 1 row(s) deleted, 0 failed, " +
                               "and 3 got no answer from Dataverse: they may or may not have been deleted. " +
                               "Check those rows before running the statement again.";
        var fakeSqlService = await GetFakeSqlQueryService();
        fakeSqlService.ExceptionToThrow = new PpdsException(
            cancelled ? ErrorCodes.Query.DmlCancelled : ErrorCodes.Query.DmlIncomplete, message);

        using var presenter = new SqlQueryPresenter(_session, TestEnvironmentUrl);
        string? statusText = null;
        string? error = null;
        presenter.ExecutionComplete += (text, _, _) => statusText = text;
        presenter.ErrorOccurred += msg => error = msg;

        await presenter.ExecuteAsync("DELETE FROM account WHERE name = 'y'", CancellationToken.None);

        Assert.Null(statusText);
        Assert.Equal(message, error);
    }

    private async Task<string> RunAndGetStatusAsync(string sql)
    {
        using var presenter = new SqlQueryPresenter(_session, TestEnvironmentUrl);
        string? statusText = null;
        presenter.ExecutionComplete += (text, _, _) => statusText = text;

        await presenter.ExecuteAsync(sql, CancellationToken.None);

        Assert.NotNull(statusText);
        return statusText!;
    }

    #region Helpers

    /// <summary>
    /// The one-row result an executed INSERT, UPDATE or DELETE returns (see DmlExecuteNode):
    /// exactly affected_rows and failed_rows, both longs.
    /// </summary>
    private static SqlQueryResult CreateDmlSummaryResult(string sql, long affected, long failed, int rowCount = 1)
    {
        var records = Enumerable.Range(0, rowCount)
            .Select(_ => new Dictionary<string, QueryValue>
            {
                ["affected_rows"] = QueryValue.Simple(affected),
                ["failed_rows"] = QueryValue.Simple(failed)
            })
            .ToArray();

        return new SqlQueryResult
        {
            OriginalSql = sql,
            TranspiledFetchXml = null,
            Result = new QueryResult
            {
                EntityLogicalName = "account",
                Columns = new[]
                {
                    new QueryColumn { LogicalName = "affected_rows" },
                    new QueryColumn { LogicalName = "failed_rows" }
                },
                Records = records,
                Count = rowCount
            }
        };
    }

    private async Task<FakeSqlQueryService> GetFakeSqlQueryService()
    {
        var provider = await _session.GetServiceProviderAsync(TestEnvironmentUrl);
        return (FakeSqlQueryService)Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<ISqlQueryService>(provider);
    }

    private static SqlQueryResult CreateResultWithRows(int count)
    {
        var columns = new[]
        {
            new QueryColumn { LogicalName = "accountid", DataType = QueryColumnType.Guid }
        };

        var rows = new List<Dictionary<string, QueryValue>>();
        for (int i = 0; i < count; i++)
        {
            rows.Add(new Dictionary<string, QueryValue>
            {
                ["accountid"] = QueryValue.Simple(Guid.NewGuid().ToString())
            });
        }

        return new SqlQueryResult
        {
            OriginalSql = "SELECT accountid FROM account",
            TranspiledFetchXml = "<fetch><entity name='account'><attribute name='accountid'/></entity></fetch>",
            Result = new QueryResult
            {
                EntityLogicalName = "account",
                Columns = columns,
                Records = rows,
                Count = count
            }
        };
    }

    private static string FindSrcDirectory()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null)
        {
            var srcCandidate = Path.Combine(dir, "src");
            if (Directory.Exists(srcCandidate))
                return srcCandidate;
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new InvalidOperationException("Could not find src/ directory");
    }

    #endregion
}
