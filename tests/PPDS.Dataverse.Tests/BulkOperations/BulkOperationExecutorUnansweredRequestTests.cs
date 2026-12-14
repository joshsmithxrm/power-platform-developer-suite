using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Progress;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Dataverse.Tests.BulkOperations;

/// <summary>
/// A request that got no answer is counted as not attempted, never as succeeded (#1944):
/// <see cref="BulkOperationResult.SuccessCount"/> + <see cref="BulkOperationResult.FailureCount"/> +
/// <see cref="BulkOperationResult.NotAttemptedCount"/> is always the number of records passed in.
/// </summary>
/// <remarks>
/// The fake answers as Dataverse does: inside ExecuteMultiple with ContinueOnError off the batch stops at its first
/// fault, the faulted request carries the fault and the requests after it have no response item at all.
/// </remarks>
[Trait("Category", "Unit")]
public class BulkOperationExecutorUnansweredRequestTests
{
    private const string Entity = "account";

    public enum Operation { Create, Update, Upsert, Delete }

    [Fact]
    public async Task StandardDelete_ContinueOnErrorOff_FirstRequestFaults_TheRestAreNotAttempted()
    {
        var fake = new FakeBulkDataverse();
        var ids = Ids(5);
        fake.FailingIds.Add(ids[0]);

        var result = await fake.CreateExecutor().DeleteMultipleAsync(Entity, ids, DeleteOptions(batchSize: 10, continueOnError: false));

        result.SuccessCount.Should().Be(0, "nothing was deleted: Dataverse stopped at the first request");
        result.FailureCount.Should().Be(1);
        result.NotAttemptedCount.Should().Be(4);
        result.IsSuccess.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.RecordId.Should().Be(ids[0]);
        fake.DeletedIds.Should().BeEmpty();
    }

    [Fact]
    public async Task StandardDelete_ContinueOnErrorOff_FaultInTheMiddle_CountsOnlyTheAnsweredRequests()
    {
        var fake = new FakeBulkDataverse();
        var ids = Ids(5);
        fake.FailingIds.Add(ids[2]);

        var result = await fake.CreateExecutor().DeleteMultipleAsync(Entity, ids, DeleteOptions(batchSize: 10, continueOnError: false));

        result.SuccessCount.Should().Be(2);
        result.FailureCount.Should().Be(1);
        result.NotAttemptedCount.Should().Be(2);
        result.SuccessCount.Should().Be(fake.DeletedIds.Count, "the success count is what Dataverse deleted");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandardDelete_ContinueOnErrorOff_SeveralBatches_CountsAddUpToTheInput(bool parallel)
    {
        // Seven ids in batches of three: [0,1,2] [3,4,5] [6]. Ids 1 and 4 fail; 2 and 5 are then never run.
        var fake = new FakeBulkDataverse(parallelism: parallel ? 4 : 1);
        var ids = Ids(7);
        fake.FailingIds.Add(ids[1]);
        fake.FailingIds.Add(ids[4]);
        if (parallel)
        {
            // Hold the first batch back so it completes last.
            fake.BeforeAnswer = async (request, _) =>
            {
                if (request is ExecuteMultipleRequest em && em.Requests.OfType<DeleteRequest>().Any(d => d.Target.Id == ids[0]))
                {
                    await Task.Delay(200);
                }
            };
        }

        var executor = fake.CreateExecutor(maxParallelBatches: parallel ? 4 : 1);
        var result = await executor.DeleteMultipleAsync(Entity, ids, DeleteOptions(batchSize: 3, continueOnError: false, parallel));

        result.SuccessCount.Should().Be(3);
        result.FailureCount.Should().Be(2);
        result.NotAttemptedCount.Should().Be(2);
        (result.SuccessCount + result.FailureCount + result.NotAttemptedCount).Should().Be(ids.Count);
        result.Errors.Select(e => e.Index).Should().BeEquivalentTo(new[] { 1, 4 });

        // This pins today's behaviour, not the intended one: with ContinueOnError off the executor still sends the
        // batches after one that faulted, so ids 3 and 6 are deleted. Issue #2103 changes this on purpose; update
        // this assertion (and the counts above) there.
        fake.DeletedIds.Should().BeEquivalentTo(new[] { ids[0], ids[3], ids[6] });
    }

    [Fact]
    public async Task StandardDelete_ContinueOnErrorOn_EveryRequestIsAnswered_NothingIsNotAttempted()
    {
        var fake = new FakeBulkDataverse();
        var ids = Ids(5);
        fake.FailingIds.Add(ids[0]);

        var result = await fake.CreateExecutor().DeleteMultipleAsync(Entity, ids, DeleteOptions(batchSize: 10, continueOnError: true));

        result.SuccessCount.Should().Be(4);
        result.FailureCount.Should().Be(1);
        result.NotAttemptedCount.Should().Be(0);
    }

    /// <summary>
    /// The fix changes how the answers are counted, not what is sent: every id still goes out, in order, in the same
    /// batches, with ContinueOnError as asked.
    /// </summary>
    [Fact]
    public async Task StandardDelete_ContinueOnErrorOff_RequestsSentAreUnchanged()
    {
        var fake = new FakeBulkDataverse();
        var ids = Ids(5);
        fake.FailingIds.Add(ids[0]);

        await fake.CreateExecutor().DeleteMultipleAsync(Entity, ids, DeleteOptions(batchSize: 3, continueOnError: false));

        var sent = fake.Requests.OfType<ExecuteMultipleRequest>().ToList();
        sent.Should().HaveCount(2);
        sent.SelectMany(r => r.Requests.Cast<DeleteRequest>().Select(d => d.Target.Id)).Should().Equal(ids);
        sent.Should().OnlyContain(r => !r.Settings.ContinueOnError && r.Settings.ReturnResponses);
    }

    /// <summary>
    /// CreateMultiple, UpdateMultiple and UpsertMultiple do not use ContinueOnError: on a standard table a fault fails
    /// the whole request (nothing in it is written); on an elastic table the fault names each failed record and the
    /// others were written. Either way every record is answered.
    /// </summary>
    [Theory]
    [InlineData(Operation.Create, false, false)]
    [InlineData(Operation.Create, false, true)]
    [InlineData(Operation.Create, true, false)]
    [InlineData(Operation.Create, true, true)]
    [InlineData(Operation.Update, false, false)]
    [InlineData(Operation.Update, false, true)]
    [InlineData(Operation.Update, true, false)]
    [InlineData(Operation.Update, true, true)]
    [InlineData(Operation.Upsert, false, false)]
    [InlineData(Operation.Upsert, false, true)]
    [InlineData(Operation.Upsert, true, false)]
    [InlineData(Operation.Upsert, true, true)]
    public async Task MultipleRequests_ContinueOnErrorOff_FirstRecordFaults_CountsAddUpToTheInput(
        Operation operation, bool elastic, bool parallel)
    {
        // Seven records in batches of three: [0,1,2] [3,4,5] [6]; record 0 fails.
        var fake = new FakeBulkDataverse(parallelism: parallel ? 4 : 1) { PerRecordFaults = elastic };
        fake.FailingNames.Add("r0");
        var options = new BulkOperationOptions
        {
            BatchSize = 3,
            MaxParallelBatches = parallel ? 4 : 1,
            ContinueOnError = false,
            ElasticTable = elastic
        };

        var result = await RunAsync(fake.CreateExecutor(maxParallelBatches: parallel ? 4 : 1), operation, 7, options);

        result.NotAttemptedCount.Should().Be(0);
        result.FailureCount.Should().Be(elastic ? 1 : 3, elastic ? "only the faulted record failed" : "the whole first request failed");
        result.SuccessCount.Should().Be(elastic ? 6 : 4);
        (result.SuccessCount + result.FailureCount + result.NotAttemptedCount).Should().Be(7);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ElasticDelete_ContinueOnErrorOff_FirstRecordFaults_CountsAddUpToTheInput(bool parallel)
    {
        var fake = new FakeBulkDataverse(parallelism: parallel ? 4 : 1);
        var ids = Ids(7);
        fake.FailingIds.Add(ids[0]);
        var options = DeleteOptions(batchSize: 3, continueOnError: false, parallel);
        options.ElasticTable = true;

        var result = await fake.CreateExecutor(maxParallelBatches: parallel ? 4 : 1).DeleteMultipleAsync(Entity, ids, options);

        result.SuccessCount.Should().Be(6);
        result.FailureCount.Should().Be(1);
        result.NotAttemptedCount.Should().Be(0);
    }

    /// <summary>
    /// A run cancelled while its second batch is in flight: the first batch was answered; the second and third never
    /// got an answer and are counted as not attempted, so the run is not reported as a success.
    /// </summary>
    [Theory]
    [InlineData(Operation.Create)]
    [InlineData(Operation.Update)]
    [InlineData(Operation.Upsert)]
    [InlineData(Operation.Delete)]
    public async Task Sequential_CancelledDuringTheSecondBatch_TheUnansweredRecordsAreNotAttempted(Operation operation)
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
        var options = new BulkOperationOptions { BatchSize = 2, MaxParallelBatches = 1, ContinueOnError = false };

        var result = await RunAsync(fake.CreateExecutor(), operation, 6, options, cts.Token);

        result.SuccessCount.Should().Be(2);
        result.FailureCount.Should().Be(0);
        result.NotAttemptedCount.Should().Be(4);
        result.IsSuccess.Should().BeFalse("four records were never answered");
    }

    /// <summary>
    /// <see cref="BulkOperationResult.WasCancelled"/> says whether the cancellation cut a batch short, so a caller can
    /// tell a cancelled run from one whose records went unanswered for another reason.
    /// </summary>
    [Theory]
    [InlineData(Operation.Create)]
    [InlineData(Operation.Delete)]
    public async Task Sequential_CancelledDuringTheSecondBatch_WasCancelled(Operation operation)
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
        var options = new BulkOperationOptions { BatchSize = 2, MaxParallelBatches = 1, ContinueOnError = false };

        var result = await RunAsync(fake.CreateExecutor(), operation, 6, options, cts.Token);

        result.WasCancelled.Should().BeTrue();
        result.NotAttemptedCount.Should().Be(4);
    }

    /// <summary>A request that times out (no answer, nothing cancelled) is not reported as a cancellation.</summary>
    [Theory]
    [InlineData(Operation.Create, false)]
    [InlineData(Operation.Create, true)]
    [InlineData(Operation.Delete, false)]
    [InlineData(Operation.Delete, true)]
    public async Task RequestTimesOut_NotAttempted_ButNotCancelled(Operation operation, bool parallel)
    {
        var fake = new FakeBulkDataverse(parallelism: parallel ? 4 : 1);
        fake.BeforeAnswer = (request, _) =>
        {
            var carriesTheThirdRecord = request switch
            {
                CreateMultipleRequest create => create.Targets.Entities.Any(e => e.Id == IdFor(2)),
                ExecuteMultipleRequest em => em.Requests.OfType<DeleteRequest>().Any(d => d.Target.Id == IdFor(2)),
                _ => false
            };
            return carriesTheThirdRecord
                ? Task.FromException(new TaskCanceledException("simulated request timeout"))
                : Task.CompletedTask;
        };
        var options = new BulkOperationOptions { BatchSize = 2, MaxParallelBatches = parallel ? 4 : 1, ContinueOnError = true };

        var result = await RunAsync(fake.CreateExecutor(maxParallelBatches: parallel ? 4 : 1), operation, 6, options);

        result.NotAttemptedCount.Should().Be(2);
        result.SuccessCount.Should().Be(4);
        result.WasCancelled.Should().BeFalse();
    }

    /// <summary>
    /// A cancellation that arrives while the last request is in flight, and does not stop its answer, did not cut
    /// anything short: records left unanswered by a fault (ContinueOnError off) are not reported as cancelled.
    /// </summary>
    [Fact]
    public async Task FaultLeavesRecordsUnanswered_CancelledWhileTheLastRequestIsInFlight_IsNotCancelled()
    {
        var fake = new FakeBulkDataverse();
        var ids = Ids(3);
        fake.FailingIds.Add(ids[0]);
        using var cts = new CancellationTokenSource();
        fake.BeforeAnswer = (_, _) =>
        {
            cts.Cancel();
            return Task.CompletedTask;
        };

        var result = await fake.CreateExecutor().DeleteMultipleAsync(
            Entity, ids, DeleteOptions(batchSize: 10, continueOnError: false), cancellationToken: cts.Token);

        cts.IsCancellationRequested.Should().BeTrue();
        result.NotAttemptedCount.Should().Be(2);
        result.WasCancelled.Should().BeFalse();
    }

    /// <summary>
    /// A cancellation that arrives after the final answer was counted, but before the run returns, cut nothing short:
    /// the counts stand and the run is not reported as cancelled, with or without records left unanswered by a fault.
    /// </summary>
    [Theory]
    [InlineData(null, 6, 0, 0)]
    [InlineData(4, 4, 1, 1)]
    public async Task Sequential_CancelledAfterTheFinalAnswer_IsNotCancelled(
        int? failingIndex, int succeeded, int failed, int noAnswer)
    {
        // Six ids in batches of three: [0,1,2] [3,4,5]. When id 4 fails, id 5 gets no answer.
        var fake = new FakeBulkDataverse();
        var ids = Ids(6);
        if (failingIndex is { } index)
        {
            fake.FailingIds.Add(ids[index]);
        }

        using var cts = new CancellationTokenSource();
        // The sequential executor reports after it has counted a batch's answer, so once every id was sent this is
        // after the final answer.
        var progress = new SynchronousProgress(() =>
        {
            if (SentDeleteCount(fake) == ids.Count)
            {
                cts.Cancel();
            }
        });

        var result = await fake.CreateExecutor().DeleteMultipleAsync(
            Entity, ids, DeleteOptions(batchSize: 3, continueOnError: false), progress: progress, cancellationToken: cts.Token);

        cts.IsCancellationRequested.Should().BeTrue();
        SentDeleteCount(fake).Should().Be(ids.Count);
        fake.DeletedIds.Should().HaveCount(succeeded);
        result.SuccessCount.Should().Be(succeeded);
        result.FailureCount.Should().Be(failed);
        result.NotAttemptedCount.Should().Be(noAnswer);
        result.IsSuccess.Should().Be(failingIndex is null);
        result.WasCancelled.Should().BeFalse("every batch was answered before the cancellation");
    }

    /// <summary>
    /// A run cancelled before its second batch is answered counts as not attempted both the records that were sent
    /// without getting an answer and the records that were never sent.
    /// </summary>
    [Fact]
    public async Task Sequential_CancelledBeforeTheSecondAnswer_CountsSentAndUnsentRecordsAsNotAttempted()
    {
        var fake = new FakeBulkDataverse();
        var ids = Ids(6);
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

        var result = await fake.CreateExecutor().DeleteMultipleAsync(
            Entity, ids, DeleteOptions(batchSize: 2, continueOnError: false), cancellationToken: cts.Token);

        // What the fake received in this run, not a rule about which batches must be sent.
        var sent = SentDeleteCount(fake);
        var unsent = ids.Count - sent;
        sent.Should().Be(4);
        unsent.Should().Be(2);
        fake.DeletedIds.Should().Equal(ids.Take(2));
        result.SuccessCount.Should().Be(2);
        result.FailureCount.Should().Be(0);
        result.NotAttemptedCount.Should().Be(sent - fake.DeletedIds.Count + unsent);
        result.IsSuccess.Should().BeFalse();
        result.WasCancelled.Should().BeTrue();
    }

    /// <summary>A parallel run that is cancelled throws, so it cannot report the unanswered batches as succeeded.</summary>
    [Fact]
    public async Task Parallel_Cancelled_Throws()
    {
        var fake = new FakeBulkDataverse(parallelism: 4);
        using var cts = new CancellationTokenSource();
        fake.BeforeAnswer = (_, attempt) =>
        {
            if (attempt == 1)
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }

            return Task.CompletedTask;
        };
        var options = new BulkOperationOptions { BatchSize = 2, MaxParallelBatches = 4, ContinueOnError = false };

        var act = () => fake.CreateExecutor(maxParallelBatches: 4).DeleteMultipleAsync(Entity, Ids(8), options, cancellationToken: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private static Task<BulkOperationResult> RunAsync(
        BulkOperationExecutor executor,
        Operation operation,
        int count,
        BulkOperationOptions options,
        CancellationToken cancellationToken = default)
    {
        var records = Enumerable.Range(0, count)
            .Select(i => new Entity(Entity, IdFor(i)) { ["name"] = $"r{i}" })
            .ToList();
        return operation switch
        {
            Operation.Create => executor.CreateMultipleAsync(Entity, records, options, cancellationToken: cancellationToken),
            Operation.Update => executor.UpdateMultipleAsync(Entity, records, options, cancellationToken: cancellationToken),
            Operation.Upsert => executor.UpsertMultipleAsync(Entity, records, options, cancellationToken: cancellationToken),
            _ => executor.DeleteMultipleAsync(Entity, records.Select(r => r.Id).ToList(), options, cancellationToken: cancellationToken)
        };
    }

    private static BulkOperationOptions DeleteOptions(int batchSize, bool continueOnError, bool parallel = false) => new()
    {
        BatchSize = batchSize,
        MaxParallelBatches = parallel ? 4 : 1,
        ContinueOnError = continueOnError
    };

    private static List<Guid> Ids(int count) => Enumerable.Range(0, count).Select(IdFor).ToList();

    private static Guid IdFor(int i) => new($"00000000-0000-0000-0000-{i + 1:D12}");

    /// <summary>The number of standard deletes the fake received, answered or not.</summary>
    private static int SentDeleteCount(FakeBulkDataverse fake) =>
        fake.Requests.OfType<ExecuteMultipleRequest>().Sum(r => r.Requests.Count);

    /// <summary>Runs its callback inside Report; Progress&lt;T&gt; would post it to the thread pool.</summary>
    private sealed class SynchronousProgress : IProgress<ProgressSnapshot>
    {
        private readonly Action _onReport;

        public SynchronousProgress(Action onReport) => _onReport = onReport;

        public void Report(ProgressSnapshot value) => _onReport();
    }
}
