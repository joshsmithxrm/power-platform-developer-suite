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
/// For the query's own TOP the result is then complete. For a caller's row cap, one more row is read through the filter:
/// <see cref="QueryPlanStatistics.LastMoreRecords"/> is set only when it exists (that read may continue to the end of the
/// data when no further row matches).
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
            ReportLimitReached(context, moreMatch: !IsQueryTop);
            yield break;
        }

        // The last row is held back until the input is closed: closing it stops any read-ahead below (prefetch), so
        // nothing below writes paging state after this node has reported its own.
        var taken = 0;
        QueryRow? last = null;
        var limitReached = false;
        var moreMatch = false;
        await using (var input = Input.ExecuteAsync(context, cancellationToken).GetAsyncEnumerator(cancellationToken))
        {
            while (await input.MoveNextAsync().ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (taken + 1 < Limit)
                {
                    taken++;
                    yield return input.Current;
                    continue;
                }

                last = input.Current;
                limitReached = true;

                // A caller's cap does not complete the query: more rows are reported only when one more row is known to
                // match (the filter below accepted it), because no continuation can resume after the last row returned.
                if (!IsQueryTop)
                    moreMatch = await input.MoveNextAsync().ConfigureAwait(false);
                break;
            }
        }

        if (!limitReached)
            yield break;

        ReportLimitReached(context, moreMatch);
        yield return last!;
    }

    private static void ReportLimitReached(QueryPlanContext context, bool moreMatch)
    {
        if (context.Statistics.SuppressPagingMetadata) return;
        context.Statistics.LastMoreRecords = moreMatch;
        context.Statistics.LastPagingCookie = null;
    }
}
