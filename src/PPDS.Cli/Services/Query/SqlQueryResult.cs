using PPDS.Dataverse.Query;

namespace PPDS.Cli.Services.Query;

/// <summary>
/// What Dataverse returned for one SQL statement.
/// </summary>
public sealed class SqlQueryResult
{
    /// <summary>
    /// The SQL text as the caller gave it.
    /// </summary>
    public required string OriginalSql { get; init; }

    /// <summary>
    /// The columns and rows Dataverse returned.
    /// </summary>
    public required QueryResult Result { get; init; }
}
