using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Moq;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Client;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Dataverse.Tests.BulkOperations;

/// <summary>
/// Keep known unexecuted requests separate from dispatched writes awaiting confirmation (#1944).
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
        fake.FailingIds.Add(ids[4]);

        await fake.CreateExecutor().DeleteMultipleAsync(Entity, ids, DeleteOptions(batchSize: 3, continueOnError: false));

        var sent = fake.Requests.OfType<ExecuteMultipleRequest>().ToList();
        sent.Should().HaveCount(2);
        sent.SelectMany(r => r.Requests.Cast<DeleteRequest>().Select(d => d.Target.Id)).Should().Equal(ids);
        sent.Should().OnlyContain(r => !r.Settings.ContinueOnError && r.Settings.ReturnResponses);
    }

    /// <summary>
    /// CreateMultiple, UpdateMultiple and UpsertMultiple with ContinueOnError off: on a standard table a fault fails
    /// the whole request (nothing in it is written); on an elastic table the fault names each failed record and the
    /// others were written. Either way every record of the request is answered.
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
        // Seven records in batches of three: [0,1,2] [3,4,5] [6]; record 0 fails, so the other two batches are not sent
        // (#2103). The parallel run has a pool for one request at a time, so that no other batch is under way.
        var fake = new FakeBulkDataverse { PerRecordFaults = elastic };
        fake.FailingNames.Add("r0");
        var options = new BulkOperationOptions
        {
            BatchSize = 3,
            MaxParallelBatches = parallel ? 4 : 1,
            ContinueOnError = false,
            ElasticTable = elastic
        };

        var result = await RunAsync(fake.CreateExecutor(maxParallelBatches: parallel ? 4 : 1), operation, 7, options);

        fake.Requests.Should().ContainSingle();
        result.NotAttemptedCount.Should().Be(4);
        result.FailureCount.Should().Be(elastic ? 1 : 3, elastic ? "only the faulted record failed" : "the whole first request failed");
        result.SuccessCount.Should().Be(elastic ? 2 : 0);
        (result.SuccessCount + result.FailureCount + result.NotAttemptedCount).Should().Be(7);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ElasticDelete_ContinueOnErrorOff_FirstRecordFaults_CountsAddUpToTheInput(bool parallel)
    {
        var fake = new FakeBulkDataverse();
        var ids = Ids(7);
        fake.FailingIds.Add(ids[0]);
        var options = DeleteOptions(batchSize: 3, continueOnError: false, parallel);
        options.ElasticTable = true;

        var result = await fake.CreateExecutor(maxParallelBatches: parallel ? 4 : 1).DeleteMultipleAsync(Entity, ids, options);

        fake.Requests.Should().ContainSingle();
        result.SuccessCount.Should().Be(2);
        result.FailureCount.Should().Be(1);
        result.NotAttemptedCount.Should().Be(4);
    }

    /// <summary>
    /// The first batch was answered, the second dispatched without an answer, and the third never sent.
    /// </summary>
    [Theory]
    [InlineData(Operation.Create)]
    [InlineData(Operation.Update)]
    [InlineData(Operation.Upsert)]
    [InlineData(Operation.Delete)]
    public async Task Sequential_CancelledDuringSecondBatch_SeparatesUnconfirmedAndUnsent(Operation operation)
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
        result.FailureCount.Should().Be(2);
        result.TotalCount.Should().Be(4);
        result.NotAttemptedCount.Should().Be(2);
        result.Errors.Select(e => e.Index).Should().Equal(2, 3);
        result.Errors.Select(e => e.RecordId).Should().Equal(IdFor(2), IdFor(3));
        result.Errors.Should().OnlyContain(e => e.IsUnconfirmed);
        result.WasCancelled.Should().BeTrue();
        result.IsSuccess.Should().BeFalse();
        fake.Requests.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandardDelete_MissingReplyWithoutPriorStop_IsUnconfirmed(bool continueOnError)
    {
        var fake = new FakeBulkDataverse();
        var client = await fake.Pool.Object.GetClientAsync();
        fake.Pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client);
        var response = new ExecuteMultipleResponse();
        response["Responses"] = new ExecuteMultipleResponseItemCollection
        {
            new ExecuteMultipleResponseItem { RequestIndex = 0 },
            new ExecuteMultipleResponseItem { RequestIndex = 2 }
        };
        Mock.Get(client).Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        var result = await fake.CreateExecutor().DeleteMultipleAsync(Entity, Ids(3), DeleteOptions(3, continueOnError));

        result.SuccessCount.Should().Be(2);
        result.FailureCount.Should().Be(1);
        result.NotAttemptedCount.Should().Be(0);
        var error = result.Errors.Should().ContainSingle().Which;
        error.IsUnconfirmed.Should().BeTrue();
        error.Index.Should().Be(1);
        error.RecordId.Should().Be(IdFor(1));
    }

    /// <summary>
    /// A request without an answer (timed out, or its connection dropped) is sent once and reported as
    /// unconfirmed, not as a cancellation.
    /// </summary>
    [Theory]
    [InlineData(Operation.Create, false, "cancelled")]
    [InlineData(Operation.Create, true, "cancelled")]
    [InlineData(Operation.Delete, false, "cancelled")]
    [InlineData(Operation.Delete, true, "cancelled")]
    [InlineData(Operation.Create, false, "timeout")]
    [InlineData(Operation.Create, true, "timeout")]
    [InlineData(Operation.Delete, false, "timeout")]
    [InlineData(Operation.Delete, true, "timeout")]
    [InlineData(Operation.Create, false, "dropped")]
    [InlineData(Operation.Create, true, "dropped")]
    [InlineData(Operation.Delete, false, "dropped")]
    [InlineData(Operation.Delete, true, "dropped")]
    public async Task RequestWithoutAnswer_Unconfirmed_ButNotCancelled(Operation operation, bool parallel, string shape)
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
            if (!carriesTheThirdRecord) return Task.CompletedTask;
            return Task.FromException(shape switch
            {
                "timeout" => new TimeoutException("simulated timeout"),
                "dropped" => new System.ServiceModel.CommunicationException("Connection lost",
                    new HttpRequestException("Transport interrupted", new HttpIOException(HttpRequestError.ResponseEnded))),
                _ => new TaskCanceledException("simulated request timeout")
            });
        };
        var options = new BulkOperationOptions { BatchSize = 2, MaxParallelBatches = parallel ? 4 : 1, ContinueOnError = true };

        var result = await RunAsync(fake.CreateExecutor(maxParallelBatches: parallel ? 4 : 1), operation, 6, options);

        result.NotAttemptedCount.Should().Be(0);
        result.SuccessCount.Should().Be(4);
        result.FailureCount.Should().Be(2);
        result.TotalCount.Should().Be(6);
        result.Errors.Select(e => e.Index).Should().Equal(2, 3);
        result.Errors.Select(e => e.RecordId).Should().Equal(IdFor(2), IdFor(3));
        result.Errors.Should().OnlyContain(e => e.IsUnconfirmed);
        fake.Requests.Should().HaveCount(3);
        result.WasCancelled.Should().BeFalse();
    }

    /// <summary>
    /// A cancellation that arrives after the last batch was answered did not cut anything short: records left
    /// unanswered by a fault (ContinueOnError off) are not reported as cancelled.
    /// </summary>
    [Fact]
    public async Task FaultLeavesRecordsUnanswered_CancelledAfterTheLastAnswer_IsNotCancelled()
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
    /// Two batches at a time. One was answered, two are under way when the caller cancels, and two were never sent (#2404).
    /// </summary>
    [Theory]
    [InlineData(Operation.Create)]
    [InlineData(Operation.Update)]
    [InlineData(Operation.Upsert)]
    [InlineData(Operation.Delete)]
    public async Task Parallel_Cancelled_ReturnsTheCounts(Operation operation)
    {
        var fake = new FakeBulkDataverse(parallelism: 2);
        using var cts = new CancellationTokenSource();
        fake.CancelWithTwoBatchesUnderWay(cts);
        var options = new BulkOperationOptions { BatchSize = 2, MaxParallelBatches = 2 };

        var result = await RunAsync(fake.CreateExecutor(maxParallelBatches: 2), operation, 10, options, cts.Token);

        result.WasCancelled.Should().BeTrue();
        (result.SuccessCount, result.FailureCount, result.NotAttemptedCount).Should().Be((2, 4, 4));
        result.Errors.Should().HaveCount(4).And.OnlyContain(e => e.IsUnconfirmed && e.RecordId == IdFor(e.Index));
        fake.Requests.Should().HaveCount(3);
    }

    [Fact]
    public async Task Parallel_CancelledWhileTheLastBatchesAreAnswered_IsNotCancelled()
    {
        var fake = new FakeBulkDataverse(parallelism: 2);
        using var cts = new CancellationTokenSource();
        fake.BeforeAnswer = (_, attempt) =>
        {
            if (attempt == 3) cts.Cancel();
            return Task.CompletedTask;
        };

        var result = await RunAsync(fake.CreateExecutor(maxParallelBatches: 2), Operation.Delete, 6,
            new BulkOperationOptions { BatchSize = 2, MaxParallelBatches = 2 }, cts.Token);

        result.WasCancelled.Should().BeFalse();
        (result.SuccessCount, result.NotAttemptedCount).Should().Be((6, 0));
    }

    /// <summary>The server refused the batch with a deadlock, and the caller cancels while the next attempt is waited for.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CancelledWhileWaitingToTryAgain_CountsEveryRecord(int parallelism)
    {
        var fake = new FakeBulkDataverse(parallelism);
        using var cts = new CancellationTokenSource();
        fake.BeforeAnswer = (_, _) =>
        {
            cts.CancelAfter(50);
            throw new System.ServiceModel.FaultException<OrganizationServiceFault>(new OrganizationServiceFault
            {
                ErrorCode = unchecked((int)0x80044150), Message = "Transaction was deadlocked on lock resources"
            });
        };

        var result = await RunAsync(fake.CreateExecutor(maxParallelBatches: parallelism), Operation.Create, 4,
            new BulkOperationOptions { BatchSize = 2, MaxParallelBatches = parallelism }, cts.Token);

        result.WasCancelled.Should().BeTrue();
        (result.SuccessCount + result.FailureCount + result.NotAttemptedCount).Should().Be(4);
        result.FailureCount.Should().BeGreaterThanOrEqualTo(2);
        result.Errors.Should().OnlyContain(e => e.IsUnconfirmed);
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
}
