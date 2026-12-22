using PPDS.Auth.Credentials;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Query.Execution;

namespace PPDS.Cli.Services.Query;

/// <summary>
/// Implementation of <see cref="ISqlQueryService"/>: checks that the text is one read-only SELECT, lets Dataverse run
/// it, and returns what Dataverse returned. Nothing is translated, planned or evaluated here.
/// </summary>
public sealed class SqlQueryService : ISqlQueryService
{
    private readonly ITdsQueryExecutor _tdsQueryExecutor;

    /// <summary>
    /// Creates a new instance of <see cref="SqlQueryService"/>.
    /// </summary>
    /// <param name="tdsQueryExecutor">Runs SQL on the Dataverse SQL (TDS) endpoint.</param>
    public SqlQueryService(ITdsQueryExecutor tdsQueryExecutor)
    {
        _tdsQueryExecutor = tdsQueryExecutor ?? throw new ArgumentNullException(nameof(tdsQueryExecutor));
    }

    /// <inheritdoc />
    public async Task<SqlQueryResult> ExecuteAsync(
        SqlQueryRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Sql);

        if (request.TopOverride < 1)
        {
            throw new PpdsException(ErrorCodes.Validation.InvalidValue, $"The row limit must be 1 or more, not {request.TopOverride}.");
        }

        var statement = await NativeSqlStatement.ReadAsync(request.Sql).ConfigureAwait(false);

        var isDefault = request.TopIsDefault || request.TopOverride == null;
        int? maxRows = isDefault && statement.LimitsItsRows
            ? null
            : request.TopOverride ?? SqlQueryRequest.DefaultRowLimit;

        // One row more than the limit, so that a cut result can be told from a complete one.
        var sql = maxRows is < int.MaxValue
            ? statement.WithServerRowLimit(maxRows.Value + 1) ?? request.Sql
            : request.Sql;

        QueryResult result;
        try
        {
            result = await _tdsQueryExecutor.ExecuteSqlAsync(sql, maxRows, cancellationToken).ConfigureAwait(false);
        }
        catch (QueryExecutionException ex)
        {
            throw new PpdsException(ex.ErrorCode, ex.Message, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PpdsException and not AuthenticationException)
        {
            throw new PpdsException(
                ErrorCodes.Query.TdsConnectionFailed,
                $"The Dataverse SQL (TDS) endpoint could not be reached: {ex.Message}. FetchXML queries still work.",
                ex);
        }

        return new SqlQueryResult
        {
            OriginalSql = request.Sql,
            Result = request.IncludeCount && !result.MoreRecords ? WithTotalCount(result) : result
        };
    }

    private static QueryResult WithTotalCount(QueryResult result) => new()
    {
        EntityLogicalName = result.EntityLogicalName,
        Columns = result.Columns,
        Records = result.Records,
        Count = result.Count,
        TotalCount = result.Count,
        MoreRecords = false,
        ExecutionTimeMs = result.ExecutionTimeMs
    };
}
