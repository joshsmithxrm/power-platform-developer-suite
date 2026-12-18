using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using PPDS.Dataverse.Query.Planning;

namespace PPDS.Query.Planning.Nodes;

/// <summary>
/// Applies a row limit to rows that a client-side WHERE filter has already accepted. Used instead of limiting the
/// Dataverse read when part of the WHERE clause is evaluated client-side: a limit on the read would count rows the
/// filter then rejects, and return fewer rows than the limit while matching rows remain.
/// </summary>
/// <remarks>
/// When the limit stops the read, the query's paging continuation is not reported: the read stopped inside a page,
/// after rows the filter rejected, so no Dataverse continuation resumes after the last row returned.
/// For the query's own TOP the result is then complete. For a caller's row cap, more rows may match, so
/// <see cref="QueryPlanStatistics.LastMoreRecords"/> is set.
/// </remarks>
public sealed class ClientTopNode : IQueryPlanNode
{
    /// <summary>The child node producing filtered rows.</summary>
    public IQueryPlanNode Input { get; }

    /// <summary>The most rows returned.</summary>
    public int Limit { get; }

    /// <summary>
    /// True when <see cref="Limit"/> is the query's own TOP (reaching it completes the query); false for a caller's
    /// row cap (reaching it leaves more rows available).
    /// </summary>
    public bool IsQueryTop { get; }

    /// <inheritdoc />
    public string Description => IsQueryTop ? $"Top: {Limit}" : $"Top: {Limit} (row cap)";

    /// <inheritdoc />
    public long EstimatedRows => Input.EstimatedRows < 0 ? Limit : Math.Min(Input.EstimatedRows, Limit);

    /// <inheritdoc />
    public IReadOnlyList<IQueryPlanNode> Children => new[] { Input };

    /// <summary>Initializes a new instance of the <see cref="ClientTopNode"/> class.</summary>
    public ClientTopNode(IQueryPlanNode input, int limit, bool isQueryTop)
    {
        Input = input ?? throw new ArgumentNullException(nameof(input));
        if (limit < 0)
            throw new ArgumentOutOfRangeException(nameof(limit), "The row limit must be non-negative.");
        Limit = limit;
        IsQueryTop = isQueryTop;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<QueryRow> ExecuteAsync(
        QueryPlanContext context,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Limit == 0)
        {
            ReportLimitReached(context);
            yield break;
        }

        var taken = 0;
        await foreach (var row in Input.ExecuteAsync(context, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            taken++;
            if (taken == Limit)
            {
                // No further row is read once this one is returned: report the paging state now.
                ReportLimitReached(context);
                yield return row;
                yield break;
            }

            yield return row;
        }
    }

    private void ReportLimitReached(QueryPlanContext context)
    {
        if (context.Statistics.SuppressPagingMetadata) return;
        context.Statistics.LastMoreRecords = !IsQueryTop;
        context.Statistics.LastPagingCookie = null;
    }
}
