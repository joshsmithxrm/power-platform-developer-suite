using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Services.Query;

/// <summary>
/// Runs SQL against Dataverse: one read-only SELECT, which Dataverse executes itself through its SQL (TDS) endpoint.
/// </summary>
/// <remarks>
/// The CLI, the daemon and the MCP server all run SQL through this service, so they admit the same statements and
/// return the same rows.
/// </remarks>
public interface ISqlQueryService
{
    /// <summary>
    /// Runs one SELECT and returns the columns and rows Dataverse returned.
    /// </summary>
    /// <param name="request">The statement and its row limit.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="PpdsException">
    /// The text does not parse (<see cref="ErrorCodes.Query.ParseError"/>), is not one read-only SELECT or is refused
    /// by Dataverse (<see cref="ErrorCodes.Query.TdsIncompatible"/>), or the endpoint cannot be reached
    /// (<see cref="ErrorCodes.Query.TdsConnectionFailed"/>).
    /// </exception>
    Task<SqlQueryResult> ExecuteAsync(SqlQueryRequest request, CancellationToken cancellationToken = default);
}
