using System.Collections.Generic;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Query.Planning;

namespace PPDS.Cli.Services.Query;

/// <summary>
/// A chunk of streaming query results. Sent incrementally as rows are produced
/// by the plan executor. The first chunk includes column metadata; subsequent
/// chunks carry only rows.
/// </summary>
public sealed class SqlQueryStreamChunk
{
    /// <summary>
    /// The rows in this chunk.
    /// </summary>
    public required IReadOnlyList<IReadOnlyDictionary<string, QueryValue>> Rows { get; init; }

    /// <summary>
    /// Column metadata. Non-null only on the first chunk (when columns are first discovered).
    /// </summary>
    public IReadOnlyList<QueryColumn>? Columns { get; init; }

    /// <summary>
    /// The entity logical name for the query.
    /// Non-null only on the first chunk.
    /// </summary>
    public string? EntityLogicalName { get; init; }

    /// <summary>
    /// Running total of rows yielded so far (across all chunks).
    /// </summary>
    public int TotalRowsSoFar { get; init; }

    /// <summary>
    /// True when this is the final chunk and no more rows will follow.
    /// </summary>
    public bool IsComplete { get; init; }

    /// <summary>
    /// The transpiled FetchXML, if available. Non-null only on the first chunk.
    /// </summary>
    public string? TranspiledFetchXml { get; init; }

    /// <summary>
    /// DML safety metadata for a dry-run preview. Null for executed queries.
    /// </summary>
    public DmlSafetyResult? DmlSafetyResult { get; init; }

    /// <summary>
    /// The side-effect-free execution plan built for a DML dry-run.
    /// Null for executed queries.
    /// </summary>
    public QueryPlanDescription? DryRunPlan { get; init; }

    /// <summary>
    /// Environments that contributed data. Non-null only on the final chunk.
    /// Single-env queries have one entry; cross-env queries have multiple.
    /// </summary>
    public IReadOnlyList<QueryDataSource>? DataSources { get; init; }

    /// <summary>
    /// Names of query hints that were applied. Non-null only on the final chunk.
    /// Null when no hints were active.
    /// </summary>
    public IReadOnlyList<string>? AppliedHints { get; init; }

    /// <summary>
    /// The actual execution path used. Non-null only on the final chunk.
    /// </summary>
    public QueryExecutionMode? ExecutionMode { get; init; }

    /// <summary>
    /// What the rows describe: a single statement's rows, a single write's summary, or the
    /// last result of a script. Non-null only on the final chunk of an executed query.
    /// </summary>
    public SqlQueryResultKind? ResultKind { get; init; }
}
