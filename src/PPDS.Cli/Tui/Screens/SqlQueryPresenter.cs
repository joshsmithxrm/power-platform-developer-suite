using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Query;
using PPDS.Cli.Tui.Infrastructure;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Query.Planning;
using PPDS.Dataverse.Resilience;

namespace PPDS.Cli.Tui.Screens;

/// <summary>
/// Presenter for SQL query execution. Contains query orchestration logic, state management,
/// and history saving -- all Terminal.Gui-free. The screen subscribes to events and marshals
/// UI updates to the main thread.
/// </summary>
internal sealed class SqlQueryPresenter : IDisposable
{
    private const int StreamingChunkSize = 100;
    private const string UnknownEntityName = "unknown";

    private readonly InteractiveSession _session;
    private readonly string _environmentUrl;
    private readonly ProfileBinding _profile;

    // State fields moved from SqlQueryScreen
    private string? _lastSql;
    private string? _lastPagingCookie;
    private int _lastPageNumber = 1;
    private bool _isExecuting;
    private CancellationTokenSource? _queryCts;
    private string? _lastErrorMessage;
    private QueryPlanDescription? _lastExecutionPlan;
    private long _lastExecutionTimeMs;
    private bool _useTdsEndpoint;
    private bool _useFetchXmlMode;
    private bool _lastExecutionUsedFetchXml;

    // Read-only properties
    public string? LastSql => _lastSql;
    public string? LastPagingCookie => _lastPagingCookie;
    public int LastPageNumber => _lastPageNumber;
    public bool IsExecuting => _isExecuting;
    public string? LastErrorMessage => _lastErrorMessage;
    public QueryPlanDescription? LastExecutionPlan => _lastExecutionPlan;
    public long LastExecutionTimeMs => _lastExecutionTimeMs;
    public bool UseTdsEndpoint => _useTdsEndpoint;
    public bool UseFetchXmlMode => _useFetchXmlMode;

    // Events -- screen subscribes and wraps with Application.MainLoop.Invoke()

    /// <summary>
    /// Raised when column metadata is ready from the first streaming chunk.
    /// Args: columns, entityLogicalName.
    /// </summary>
    public event Action<IReadOnlyList<QueryColumn>, string>? StreamingColumnsReady;

    /// <summary>
    /// Raised when a batch of rows is ready for display.
    /// Args: rows, columns, isComplete, totalRowsSoFar.
    /// </summary>
    public event Action<IReadOnlyList<IReadOnlyDictionary<string, QueryValue>>, IReadOnlyList<QueryColumn>, bool, int>? StreamingRowsReady;

    /// <summary>
    /// Raised when status text changes (e.g., progress updates).
    /// Args: statusMessage.
    /// </summary>
    public event Action<string>? StatusChanged;

    /// <summary>
    /// Raised when query execution completes successfully.
    /// Args: statusText, elapsedMs, executionMode.
    /// </summary>
    public event Action<string, long, QueryExecutionMode?>? ExecutionComplete;

    /// <summary>
    /// Raised when authentication fails and re-auth is required.
    /// </summary>
    public event Action<DataverseAuthenticationException>? AuthenticationRequired;

    /// <summary>
    /// Raised when a DML operation requires user confirmation.
    /// </summary>
    public event Action<PpdsException>? DmlConfirmationRequired;

    /// <summary>
    /// Raised when the query is cancelled by the user (not by screen close).
    /// </summary>
    public event Action? QueryCancelled;

    /// <summary>
    /// Raised when an error occurs during execution.
    /// Args: errorMessage.
    /// </summary>
    public event Action<string>? ErrorOccurred;

    /// <summary>
    /// Raised when a subsequent page of results is loaded.
    /// </summary>
    public event Action<QueryResult>? PageLoaded;

    public SqlQueryPresenter(InteractiveSession session, string environmentUrl, string? profileName = null)
        : this(session, environmentUrl, new ProfileBinding(profileName))
    {
    }

    public SqlQueryPresenter(InteractiveSession session, string environmentUrl, ProfileBinding profile)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _environmentUrl = environmentUrl ?? throw new ArgumentNullException(nameof(environmentUrl));
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
    }

    /// <summary>
    /// The profile binding queries run under: a page loaded later, or a re-authentication, uses the same sign-in
    /// identity as the query, or is refused.
    /// </summary>
    internal ProfileBinding Profile => _profile;

    /// <summary>
    /// The environment this presenter's queries run against. A DML confirmation names this environment, not the tab's
    /// current one, because this is where the confirmed statement goes (#1733).
    /// </summary>
    internal string EnvironmentUrl => _environmentUrl;

    public void ToggleTds()
    {
        _useTdsEndpoint = !_useTdsEndpoint;
        StatusChanged?.Invoke(_useTdsEndpoint
            ? "Mode: TDS Read Replica (read-only, slight delay)"
            : "Mode: Dataverse (real-time)");
    }

    public void ToggleFetchXml()
    {
        _useFetchXmlMode = !_useFetchXmlMode;
        StatusChanged?.Invoke(_useFetchXmlMode
            ? "Input: FetchXML (paste raw FetchXML)"
            : "Input: SQL");
    }

    /// <summary>
    /// The statement that last asked for DML confirmation: the confirmation shows it, and a confirmed retry runs it
    /// rather than whatever the editor holds by then (#1733).
    /// </summary>
    public string? PendingDmlStatement { get; private set; }

    public void CancelQuery()
    {
        _queryCts?.Cancel();
    }

    /// <summary>
    /// Executes a SQL query with streaming results.
    /// Flattened single try-catch (AC-24) -- no nested try blocks.
    /// The UI timer is NOT managed here since the presenter is Terminal.Gui-free.
    /// </summary>
    /// <param name="sql">The statement to run.</param>
    /// <param name="screenCancellation">Cancelled when the tab closes.</param>
    /// <param name="dmlConfirmed">
    /// True only for the run the user confirmed. It is an argument rather than presenter state, so another run started
    /// while the confirmation is open cannot pick it up (#1733).
    /// </param>
    public async Task ExecuteAsync(string sql, CancellationToken screenCancellation, bool dmlConfirmed = false)
    {
        // Validation
        if (string.IsNullOrWhiteSpace(sql))
        {
            ErrorOccurred?.Invoke("Query cannot be empty.");
            return;
        }

        // Create/reset query-level cancellation
        _queryCts?.Cancel();
        _queryCts?.Dispose();
        _queryCts = CancellationTokenSource.CreateLinkedTokenSource(screenCancellation);
        var queryCt = _queryCts.Token;

        _isExecuting = true;
        _lastErrorMessage = null;

        StatusChanged?.Invoke("Executing query...");

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var isConfirmed = dmlConfirmed;
        var requestSent = false;

        try // Single try-catch -- AC-24 flatten
        {
            TuiDebugLog.Log($"Getting SQL query service for URL: {_environmentUrl}");

            var service = await _session.GetSqlQueryServiceAsync(_environmentUrl, _profile, queryCt);
            TuiDebugLog.Log("Got service, executing streaming query...");

            var request = new SqlQueryRequest
            {
                Sql = sql,
                PageNumber = null,
                PagingCookie = null,
                EnablePrefetch = true,
                UseTdsEndpoint = _useTdsEndpoint,
                DmlSafety = new DmlSafetyOptions
                {
                    IsConfirmed = isConfirmed,
                    IsDryRun = false
                }
            };

            IReadOnlyList<QueryColumn>? columns = null;
            var totalRows = 0;
            var isFirstChunk = true;
            QueryExecutionMode? executionMode = null;
            IReadOnlyDictionary<string, QueryValue>? firstRow = null;
            SqlQueryResultKind? resultKind = null;

            queryCt.ThrowIfCancellationRequested();
            requestSent = true;
            await foreach (var chunk in service.ExecuteStreamingAsync(request, StreamingChunkSize, queryCt))
            {
                if (firstRow == null && chunk.Rows.Count > 0)
                {
                    firstRow = chunk.Rows[0];
                }

                // Capture column metadata from first chunk
                if (isFirstChunk && chunk.Columns != null)
                {
                    columns = chunk.Columns;
                    StreamingColumnsReady?.Invoke(columns, chunk.EntityLogicalName ?? UnknownEntityName);
                }

                totalRows = chunk.TotalRowsSoFar;

                if (chunk.Rows.Count > 0 && columns != null)
                {
                    StreamingRowsReady?.Invoke(chunk.Rows, columns, chunk.IsComplete, totalRows);
                }

                if (!chunk.IsComplete)
                {
                    StatusChanged?.Invoke($"Loading... {totalRows:N0} rows ({stopwatch.Elapsed.TotalSeconds:F1}s)");
                }

                if (chunk.IsComplete && chunk.ExecutionMode.HasValue)
                {
                    executionMode = chunk.ExecutionMode;
                }

                if (chunk.IsComplete)
                {
                    resultKind = chunk.ResultKind;
                }

                isFirstChunk = false;
            }

            stopwatch.Stop();
            var elapsedMs = stopwatch.ElapsedMilliseconds;

            TuiDebugLog.Log($"Streaming query complete: {totalRows} rows in {elapsedMs}ms");

            _lastSql = sql;
            _lastPageNumber = 1;
            _lastPagingCookie = null;
            _lastExecutionTimeMs = elapsedMs;
            _lastExecutionUsedFetchXml = false;
            _isExecuting = false;

            var modeText = executionMode == QueryExecutionMode.Tds ? " via TDS" : " via Dataverse";
            var statusText = FormatCompletionStatus(resultKind, totalRows, firstRow, $"{elapsedMs}ms{modeText}");

            ExecutionComplete?.Invoke(statusText, elapsedMs, executionMode);

            // Save to history (fire-and-forget within presenter)
            _session.GetErrorService().FireAndForget(
                SaveToHistoryAsync(sql, totalRows, elapsedMs),
                "SaveHistory");

            // Cache execution plan (fire-and-forget within presenter)
            _session.GetErrorService().FireAndForget(
                CacheExecutionPlanAsync(sql),
                "CacheExecutionPlan");
        }
        catch (DataverseAuthenticationException authEx) when (authEx.RequiresReauthentication)
        {
            _isExecuting = false;
            AuthenticationRequired?.Invoke(authEx);
        }
        catch (OperationCanceledException) when (_queryCts?.IsCancellationRequested == true && !screenCancellation.IsCancellationRequested)
        {
            _isExecuting = false;
            QueryCancelled?.Invoke();
        }
        catch (OperationCanceledException) when (screenCancellation.IsCancellationRequested)
        {
            _isExecuting = false;
            // Screen is closing. A confirmed write that reached the service may have applied part of its rows: say so
            // where it outlives the tab (#1733). One cancelled before it was sent changed nothing. A read is dropped
            // silently.
            if (isConfirmed && requestSent)
            {
                _session.GetErrorService().ReportError(
                    "A confirmed SQL write was interrupted because its tab closed. Part of it may already have been " +
                    $"applied to {_environmentUrl}; check the data before running it again.",
                    context: "Write.Interrupted");
            }
            else if (isConfirmed)
            {
                _session.GetErrorService().ReportError(
                    "A confirmed SQL write was cancelled because its tab closed; nothing was sent.",
                    context: "Write.Interrupted");
            }
        }
        catch (PpdsException dmlEx) when (dmlEx.ErrorCode == ErrorCodes.Query.DmlConfirmationRequired)
        {
            _isExecuting = false;
            PendingDmlStatement = sql;
            DmlConfirmationRequired?.Invoke(dmlEx);
        }
        catch (Exception ex)
        {
            _lastErrorMessage = ex.Message;
            _isExecuting = false;
            ErrorOccurred?.Invoke(ex.Message);
        }
    }

    public async Task ExecuteFetchXmlAsync(string fetchXml, CancellationToken screenCancellation)
    {
        if (string.IsNullOrWhiteSpace(fetchXml))
        {
            ErrorOccurred?.Invoke("FetchXML cannot be empty.");
            return;
        }

        _queryCts?.Cancel();
        _queryCts?.Dispose();
        _queryCts = CancellationTokenSource.CreateLinkedTokenSource(screenCancellation);
        var queryCt = _queryCts.Token;

        _isExecuting = true;
        _lastErrorMessage = null;
        StatusChanged?.Invoke("Executing FetchXML...");

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            var provider = await _session.GetServiceProviderAsync(_environmentUrl, _profile, queryCt);
            var executor = provider.GetRequiredService<IQueryExecutor>();

            var result = await executor.ExecuteFetchXmlAsync(fetchXml, cancellationToken: queryCt);

            stopwatch.Stop();
            var elapsedMs = stopwatch.ElapsedMilliseconds;

            _lastSql = fetchXml;
            _lastPageNumber = result.PageNumber;
            _lastPagingCookie = result.PagingCookie;
            _lastExecutionTimeMs = elapsedMs;
            _lastExecutionPlan = null;
            _lastExecutionUsedFetchXml = true;
            _isExecuting = false;

            if (result.Columns.Count > 0)
                StreamingColumnsReady?.Invoke(result.Columns, result.EntityLogicalName ?? UnknownEntityName);

            if (result.Records.Count > 0 && result.Columns.Count > 0)
                StreamingRowsReady?.Invoke(result.Records, result.Columns, true, result.Count);

            var statusText = $"Returned {result.Count:N0} rows in {elapsedMs}ms via FetchXML";
            ExecutionComplete?.Invoke(statusText, elapsedMs, null);

            _session.GetErrorService().FireAndForget(
                SaveToHistoryAsync(fetchXml, result.Count, elapsedMs),
                "SaveHistory");
        }
        catch (DataverseAuthenticationException authEx) when (authEx.RequiresReauthentication)
        {
            _isExecuting = false;
            AuthenticationRequired?.Invoke(authEx);
        }
        catch (OperationCanceledException) when (_queryCts?.IsCancellationRequested == true && !screenCancellation.IsCancellationRequested)
        {
            _isExecuting = false;
            QueryCancelled?.Invoke();
        }
        catch (OperationCanceledException) when (screenCancellation.IsCancellationRequested)
        {
            _isExecuting = false;
        }
        catch (Exception ex)
        {
            _lastErrorMessage = ex.Message;
            _isExecuting = false;
            ErrorOccurred?.Invoke(ex.Message);
        }
    }

    /// <summary>
    /// Loads the next page of results for the current query.
    /// </summary>
    public async Task LoadMoreAsync(CancellationToken cancellationToken)
    {
        if (_lastSql == null) return;

        try
        {
            if (_lastExecutionUsedFetchXml)
            {
                var provider = await _session.GetServiceProviderAsync(_environmentUrl, _profile, cancellationToken);
                var executor = provider.GetRequiredService<IQueryExecutor>();

                var result = await executor.ExecuteFetchXmlAsync(
                    _lastSql,
                    _lastPageNumber + 1,
                    _lastPagingCookie,
                    cancellationToken: cancellationToken);

                _lastPagingCookie = result.PagingCookie;
                _lastPageNumber = result.PageNumber;

                PageLoaded?.Invoke(result);
            }
            else
            {
                var service = await _session.GetSqlQueryServiceAsync(_environmentUrl, _profile, cancellationToken);

                var request = new SqlQueryRequest
                {
                    Sql = _lastSql,
                    PageNumber = _lastPageNumber + 1,
                    PagingCookie = _lastPagingCookie,
                    EnablePrefetch = true
                };

                var result = await service.ExecuteAsync(request, cancellationToken);

                _lastPagingCookie = result.Result.PagingCookie;
                _lastPageNumber = result.Result.PageNumber;

                PageLoaded?.Invoke(result.Result);
            }
        }
        catch (DataverseAuthenticationException authEx) when (authEx.RequiresReauthentication)
        {
            TuiDebugLog.Log($"Authentication error during load more: {authEx.Message}");
            AuthenticationRequired?.Invoke(authEx);
        }
        catch (Exception ex)
        {
            TuiDebugLog.Log($"Load more failed: {ex.Message}");
            ErrorOccurred?.Invoke(ex.Message);
        }
    }

    /// <summary>
    /// Reads the one-row summary an executed INSERT, UPDATE or DELETE returns: exactly the two
    /// columns <c>affected_rows</c> and <c>failed_rows</c>, both 64-bit counts. The same shape
    /// guard as the CLI's DML exit code, so a SELECT is not mistaken for a write.
    /// </summary>
    internal static bool TryReadDmlSummary(
        IReadOnlyDictionary<string, QueryValue>? row,
        out long affected,
        out long failed)
    {
        affected = 0;
        failed = 0;

        if (row == null ||
            row.Count != 2 ||
            !row.TryGetValue("affected_rows", out var affectedValue) ||
            !row.TryGetValue("failed_rows", out var failedValue) ||
            affectedValue?.Value is not long affectedCount ||
            failedValue?.Value is not long failedCount)
        {
            return false;
        }

        affected = affectedCount;
        failed = failedCount;
        return true;
    }

    private static string FormatRowCount(long count)
        => count == 1 ? "1 row" : $"{count:N0} rows";

    /// <summary>
    /// The status line after a query completes. Rows affected and failed are stated only for a
    /// single write, where the summary row is the whole result. For a script the service passes
    /// on rows that need not describe what the script did (a last result, the joined passes of a
    /// loop, or nothing), so the line says only that the script ran and how many rows the grid shows.
    /// </summary>
    private static string FormatCompletionStatus(
        SqlQueryResultKind? resultKind,
        int totalRows,
        IReadOnlyDictionary<string, QueryValue>? firstRow,
        string timing)
    {
        if (resultKind == SqlQueryResultKind.Script)
            return $"Script ran in {timing}; the grid shows {FormatRowCount(totalRows)}";

        if (resultKind == SqlQueryResultKind.Write
            && totalRows == 1
            && TryReadDmlSummary(firstRow, out var affected, out var failed))
        {
            return $"{FormatRowCount(affected)} affected, {failed:N0} failed in {timing}";
        }

        return $"Returned {totalRows:N0} rows in {timing}";
    }

    /// <summary>
    /// Saves a successful query to history.
    /// </summary>
    private async Task SaveToHistoryAsync(string sql, int rowCount, long executionTimeMs)
    {
        try
        {
            var historyService = await _session.GetQueryHistoryServiceAsync(_environmentUrl, CancellationToken.None);
            await historyService.AddQueryAsync(_environmentUrl, sql, rowCount, executionTimeMs);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[TUI] Failed to save query to history: {ex.Message}");
            TuiDebugLog.Log($"History save failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Caches the execution plan for the last executed query.
    /// </summary>
    private async Task CacheExecutionPlanAsync(string sql)
    {
        try
        {
            var service = await _session.GetSqlQueryServiceAsync(_environmentUrl, _profile, CancellationToken.None);
            var plan = await service.ExplainAsync(sql, CancellationToken.None);
            _lastExecutionPlan = plan;
        }
        catch (Exception ex)
        {
            TuiDebugLog.Log($"Execution plan cache failed: {ex.Message}");
        }
    }

    private bool _disposed;

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queryCts?.Cancel();
        _queryCts?.Dispose();
    }
}
