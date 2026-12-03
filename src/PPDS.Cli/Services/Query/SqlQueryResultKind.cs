namespace PPDS.Cli.Services.Query;

/// <summary>
/// What the rows of an executed query describe, decided from the plan that ran.
/// </summary>
public enum SqlQueryResultKind
{
    /// <summary>Rows read by a single statement that does not write.</summary>
    Rows,

    /// <summary>
    /// The one-row summary (<c>affected_rows</c>, <c>failed_rows</c>) of a single INSERT,
    /// UPDATE or DELETE statement: the counts describe everything that ran.
    /// </summary>
    Write,

    /// <summary>
    /// A script (several statements, or a statement planned as a script, such as a lone
    /// DECLARE, IF, WHILE, TRY or BEGIN ... END). The rows need not describe what the script
    /// did, so they are not to be read as a count of rows written.
    /// </summary>
    Script
}
