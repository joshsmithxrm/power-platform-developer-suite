using PPDS.Cli.Services.Query;
using PPDS.Dataverse.Query;

namespace PPDS.Cli.Tests.Mocks;

/// <summary>
/// An <see cref="ISqlQueryService"/> that sends nothing and returns no rows.
/// </summary>
public sealed class FakeSqlQueryService : ISqlQueryService
{
    /// <inheritdoc />
    public Task<SqlQueryResult> ExecuteAsync(SqlQueryRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(new SqlQueryResult { OriginalSql = request.Sql, Result = QueryResult.Empty("account") });
}
