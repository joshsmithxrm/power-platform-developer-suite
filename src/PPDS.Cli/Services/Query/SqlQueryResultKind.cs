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
    /// A script (several statements, or a control-flow block). The rows are only those of
    /// the last statement that produced a result; earlier statements are not described.
    /// </summary>
    Script
}
