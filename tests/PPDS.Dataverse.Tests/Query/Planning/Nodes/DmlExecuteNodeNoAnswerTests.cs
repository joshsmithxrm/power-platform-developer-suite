using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xrm.Sdk.Messages;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Query.Execution;
using PPDS.Dataverse.Query.Planning;
using PPDS.Dataverse.Query.Planning.Nodes;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Dataverse.Tests.Query.Planning.Nodes;

/// <summary>
/// A SQL INSERT, UPDATE or DELETE whose rows did not all get an answer from Dataverse does not report a one-row
/// summary of succeeded and failed rows as if it had finished (#1944): it fails with
/// <see cref="QueryErrorCode.DmlIncomplete"/> (or <see cref="QueryErrorCode.DmlCancelled"/> when a cancellation cut it
/// short), and the message gives all three counts. Runs the node over the real bulk executor and an in-process fake.
/// </summary>
[Trait("Category", "Unit")]
public class DmlExecuteNodeNoAnswerTests
{
    private const string Entity = "account";

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Insert_SecondBatchGetsNoAnswer_FailsWithDmlIncomplete_AndAllThreeCounts(int parallelism)
    {
        // 150 rows in batches of 100: the second request times out without the statement being cancelled.
        var fake = new FakeBulkDataverse(parallelism);
        fake.BeforeAnswer = (request, _) =>
            request is CreateMultipleRequest create && create.Targets.Entities.Count == 50
                ? Task.FromException(new TaskCanceledException("simulated request timeout"))
                : Task.CompletedTask;

        var ex = await Assert.ThrowsAsync<QueryExecutionException>(
            () => RunAsync(InsertNode(150), fake, parallelism, CancellationToken.None));

        Assert.Equal(QueryErrorCode.DmlIncomplete, ex.ErrorCode);
        Assert.Contains("100 row(s) inserted, 0 failed, and 50 got no answer from Dataverse", ex.Message);
        Assert.Contains("may or may not have been inserted", ex.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Delete_OnlyBatchGetsNoAnswer_FailsWithDmlIncomplete(int parallelism)
    {
        var fake = new FakeBulkDataverse(parallelism);
        fake.BeforeAnswer = (_, _) => Task.FromException(new TaskCanceledException("simulated request timeout"));
        var node = DmlExecuteNode.Delete(Entity, new StaticPlanNode(IdRows(3)));

        var ex = await Assert.ThrowsAsync<QueryExecutionException>(
            () => RunAsync(node, fake, parallelism, CancellationToken.None));

        Assert.Equal(QueryErrorCode.DmlIncomplete, ex.ErrorCode);
        Assert.Contains("0 row(s) deleted, 0 failed, and 3 got no answer", ex.Message);
    }

    [Fact]
    public async Task Update_CancelledDuringTheSecondBatch_OneBatchAtATime_FailsWithDmlCancelled()
    {
        var fake = new FakeBulkDataverse();
        using var cts = new CancellationTokenSource();
        fake.BeforeAnswer = (_, attempt) =>
        {
            if (attempt == 2)
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }

            return Task.CompletedTask;
        };
        CompiledScalarExpression name = _ => "x";
        var node = DmlExecuteNode.Update(Entity, new StaticPlanNode(IdRows(150)), new[] { new CompiledSetClause("name", name) });

        var ex = await Assert.ThrowsAsync<QueryExecutionException>(() => RunAsync(node, fake, 1, cts.Token));

        Assert.Equal(QueryErrorCode.DmlCancelled, ex.ErrorCode);
        Assert.Contains("was cancelled before every row was answered", ex.Message);
        Assert.Contains("100 row(s) updated, 0 failed, and 50 got no answer", ex.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Insert_EveryRowAnswered_StillReturnsTheTwoColumnSummary(int parallelism)
    {
        var fake = new FakeBulkDataverse(parallelism);
        fake.FailingNames.Add("r120");

        var rows = await RunAsync(InsertNode(150), fake, parallelism, CancellationToken.None);

        var row = Assert.Single(rows);
        Assert.Equal(new[] { "affected_rows", "failed_rows" }, row.Values.Keys.OrderBy(k => k));
        Assert.Equal(100L, row.Values["affected_rows"].Value);
        Assert.Equal(50L, row.Values["failed_rows"].Value);
    }

    private static DmlExecuteNode InsertNode(int count) =>
        DmlExecuteNode.InsertValues(
            Entity,
            new[] { "name" },
            Enumerable.Range(0, count)
                .Select(i => (IReadOnlyList<CompiledScalarExpression>)new CompiledScalarExpression[] { _ => $"r{i}" })
                .ToList());

    private static async Task<List<QueryRow>> RunAsync(
        IQueryPlanNode node, FakeBulkDataverse fake, int parallelism, CancellationToken cancellationToken)
    {
        var context = new QueryPlanContext(
            new StubQueryExecutor(),
            bulkOperationExecutor: fake.CreateExecutor(maxParallelBatches: parallelism));
        var rows = new List<QueryRow>();
        await foreach (var row in node.ExecuteAsync(context, cancellationToken))
        {
            rows.Add(row);
        }

        return rows;
    }

    private static IEnumerable<QueryRow> IdRows(int count) =>
        Enumerable.Range(0, count).Select(i => new QueryRow(
            new Dictionary<string, QueryValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["accountid"] = QueryValue.Simple(new Guid($"00000000-0000-0000-0000-{i + 1:D12}"))
            },
            Entity)).ToList();

    private sealed class StubQueryExecutor : IQueryExecutor
    {
        public Task<QueryResult> ExecuteFetchXmlAsync(
            string fetchXml, int? pageNumber = null, string? pagingCookie = null, bool includeCount = false,
            CancellationToken cancellationToken = default)
            => Task.FromResult(QueryResult.Empty(""));

        public Task<QueryResult> ExecuteFetchXmlAsync(
            string fetchXml, int? pageNumber, string? pagingCookie, bool includeCount,
            QueryExecutionOptions? executionOptions, CancellationToken cancellationToken = default)
            => Task.FromResult(QueryResult.Empty(""));

        public Task<QueryResult> ExecuteFetchXmlAllPagesAsync(
            string fetchXml, int maxRecords = 5000, CancellationToken cancellationToken = default)
            => Task.FromResult(QueryResult.Empty(""));
    }

    private sealed class StaticPlanNode : IQueryPlanNode
    {
        private readonly IEnumerable<QueryRow> _rows;

        public StaticPlanNode(IEnumerable<QueryRow> rows) { _rows = rows; }

        public string Description => "Static";
        public long EstimatedRows => _rows.Count();
        public IReadOnlyList<IQueryPlanNode> Children => Array.Empty<IQueryPlanNode>();

        public async IAsyncEnumerable<QueryRow> ExecuteAsync(
            QueryPlanContext context,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var row in _rows)
            {
                await Task.Yield();
                yield return row;
            }
        }
    }
}
