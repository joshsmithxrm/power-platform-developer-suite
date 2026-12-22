namespace PPDS.Cli.Services.Query;

/// <summary>
/// One SQL statement to run, and how many rows to return.
/// </summary>
public sealed record SqlQueryRequest
{
    /// <summary>
    /// The most rows returned when neither the caller nor the statement sets a limit. Without one, a SELECT on a
    /// large table would be read to its end.
    /// </summary>
    public const int DefaultRowLimit = 5_000;

    /// <summary>
    /// The SQL text: one SELECT.
    /// </summary>
    public required string Sql { get; init; }

    /// <summary>
    /// The most rows to return; null for <see cref="DefaultRowLimit"/>.
    /// </summary>
    public int? TopOverride { get; init; }

    /// <summary>
    /// True when <see cref="TopOverride"/> is a caller's default rather than a number the user asked for. A default
    /// gives way to a limit the statement sets itself (TOP, or OFFSET with FETCH); a number the user asked for always
    /// applies.
    /// </summary>
    public bool TopIsDefault { get; init; }

    /// <summary>
    /// Whether to include the total record count, which is known only when no row limit cut the result.
    /// </summary>
    public bool IncludeCount { get; init; }
}
