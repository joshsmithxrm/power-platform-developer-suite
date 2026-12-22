using System.ServiceModel;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Moq;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Progress;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Dataverse.Tests.BulkOperations;

/// <summary>
/// With ContinueOnError off no batch is sent after one failed (#2103). A write whose answer was lost is sent once and
/// reported as unconfirmed (#2104, #2106).
/// </summary>
[Trait("Category", "Unit")]
public class BulkOperationExecutorStopOnFailureTests
{
    private const string Table = "account";
    private const int SqlError = -2147204784;

    public enum Operation { Create, Update, Upsert, Delete, ElasticDelete }

    public static TheoryData<Operation, bool> OperationsAndModes()
    {
        var data = new TheoryData<Operation, bool>();
        foreach (var operation in Enum.GetValues<Operation>())
        {
            data.Add(operation, false);
            data.Add(operation, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(OperationsAndModes))]
    public async Task BatchesAfterAFailedOne_AreNotSent(Operation operation, bool parallel)
    {
        // Batches [0,1] [2,3] [4,5] [6,7]; record 3 fails. The parallel run has a pool for one request at a time.
        var fake = Fake(1, 3);

        var result = await RunAsync(fake, operation, 8, parallel);

        fake.Requests.Should().HaveCount(2);
        result.Errors.Select(e => e.Index).Should().Equal(operation is Operation.Delete or Operation.ElasticDelete ? [3] : [2, 3]);
        result.NotAttemptedCount.Should().Be(4);
        (result.SuccessCount + result.FailureCount + result.NotAttemptedCount).Should().Be(8);
        result.IsSuccess.Should().BeFalse();
        result.WasCancelled.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CallerAsksForAStop_NoFurtherBatchIsSent(bool continueOnError)
    {
        var fake = Fake(1);
        var records = Enumerable.Range(0, 8).Select(i => new Entity(Table, IdFor(i))).ToList();

        var result = await fake.CreateExecutor().UpdateMultipleAsync(Table, records, new BulkOperationOptions
        {
            BatchSize = 2, ContinueOnError = continueOnError, StopRequested = () => fake.Requests.Count >= 2
        });

        fake.Requests.Should().HaveCount(2);
        (result.SuccessCount, result.FailureCount, result.NotAttemptedCount).Should().Be((4, 0, 4));
        result.IsSuccess.Should().BeFalse();
        result.WasCancelled.Should().BeFalse();
    }

    [Theory]
    [InlineData(Operation.Create)]
    [InlineData(Operation.Update)]
    [InlineData(Operation.Upsert)]
    [InlineData(Operation.Delete)]
    [InlineData(Operation.ElasticDelete)]
    public async Task ParallelRun_FinishesTheBatchesUnderWay_AndStartsNoOther(Operation operation)
    {
        // Two at a time: [0,1] fails while [2,3] is under way, and [2,3] is answered after the failure is known.
        var fake = Fake(2, 0);
        var failed = new FirstReport();
        var bothUnderWay = new CountdownEvent(2);
        fake.BeforeAnswer = async (request, _) =>
        {
            await Task.Run(() => { bothUnderWay.Signal(); bothUnderWay.Wait(TimeSpan.FromSeconds(20)); });
            if (FirstId(request) != IdFor(0)) await failed.Seen;
        };

        var result = await RunAsync(fake, operation, 10, parallel: true, failed);

        fake.Requests.Should().HaveCount(2);
        var stoppedInsideTheBatch = operation == Operation.Delete ? 1 : 0;
        result.SuccessCount.Should().Be(operation == Operation.ElasticDelete ? 3 : 2);
        result.FailureCount.Should().Be(operation is Operation.Delete or Operation.ElasticDelete ? 1 : 2);
        result.NotAttemptedCount.Should().Be(6 + stoppedInsideTheBatch);
    }

    [Theory]
    [InlineData(Operation.Create)]
    [InlineData(Operation.Update)]
    [InlineData(Operation.Upsert)]
    [InlineData(Operation.Delete)]
    [InlineData(Operation.ElasticDelete)]
    public async Task BatchesThatWereNotSent_DoNotRaiseTheAdaptiveBatchSize(Operation operation)
    {
        // The only request takes at least 0.2 seconds for two records, so no size above 10 fits in one second.
        var fake = Fake(1, 0);
        fake.BeforeAnswer = (_, _) => Task.Delay(TimeSpan.FromMilliseconds(250));
        var sizer = new AdaptiveBatchSizer(initialSize: 2, targetSeconds: 1);

        var result = await RunAsync(fake, operation, 20, sizer: sizer);

        fake.Requests.Should().ContainSingle();
        result.NotAttemptedCount.Should().BeGreaterThanOrEqualTo(18);
        sizer.CurrentBatchSize.Should().BeLessThanOrEqualTo(10);
    }

    [Fact]
    public async Task BatchThatWaitsForAConnection_IsNotSentOnceAnotherFailed()
    {
        var fake = Fake(2, 0, 1, 2, 3, 4, 5);
        var client = await fake.Pool.Object.GetClientAsync();
        var failed = new FirstReport();
        var calls = 0;
        fake.Pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                // 1: pool information, 2: the batch that fails, 3: the batch that waits.
                if (Interlocked.Increment(ref calls) > 2) await failed.Seen;
                return client;
            });

        var result = await RunAsync(fake, Operation.Create, 6, parallel: true, failed);

        fake.Requests.Should().ContainSingle();
        (result.FailureCount, result.NotAttemptedCount).Should().Be((2, 4));
    }

    [Theory]
    [InlineData("Number of requests exceeded the limit", -2147015902, false)]
    [InlineData("SQL error 1205: deadlock victim", SqlError, true)]
    public async Task RefusedBatchOfAStoppedRun_IsSentAgainOnlyWhenItMayHaveRun(string message, int code, bool sentAgain)
    {
        // [0,1] fails while [2,3] is under way. Only then is [2,3] refused for a passing reason.
        var fake = Fake(2, 0);
        var failed = new FirstReport();
        var underWay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refused = 0;
        fake.BeforeAnswer = async (request, _) =>
        {
            if (FirstId(request) == IdFor(0))
            {
                await underWay.Task.WaitAsync(TimeSpan.FromSeconds(20));
                return;
            }

            if (refused > 0) return;
            underWay.TrySetResult();
            await failed.Seen;
            refused++;
            throw Fault(message, code);
        };

        var result = await RunAsync(fake, Operation.Create, 4, parallel: true, failed);

        fake.Requests.Should().HaveCount(sentAgain ? 3 : 2);
        (result.SuccessCount, result.FailureCount, result.NotAttemptedCount).Should().Be(sentAgain ? (2, 2, 0) : (0, 2, 2));
    }

    public static TheoryData<Operation, bool, string> LostAnswers()
    {
        var data = new TheoryData<Operation, bool, string>();
        foreach (var operation in Enum.GetValues<Operation>())
        foreach (var continueOnError in new[] { false, true })
        foreach (var shape in new[] { "timeout", "cancelled by the client", "connection lost" })
            data.Add(operation, continueOnError, shape);

        return data;
    }

    [Theory]
    [MemberData(nameof(LostAnswers))]
    public async Task WriteThatWasAppliedButNotAnswered_IsSentOnceAndUnconfirmed(Operation operation, bool continueOnError, string shape)
    {
        // Batches [0,1] [2,3] [4,5]: the server applies all it gets, and the answer for [2,3] is lost.
        var fake = Fake(1);
        LoseTheAnswerFor(fake, IdFor(2), shape);

        var result = await RunAsync(fake, operation, 6, continueOnError: continueOnError);

        fake.Requests.Should().HaveCount(continueOnError ? 3 : 2, "nothing is sent twice, and without continue on error nothing follows");
        result.SuccessCount.Should().Be(continueOnError ? 4 : 2);
        result.FailureCount.Should().Be(2);
        result.NotAttemptedCount.Should().Be(continueOnError ? 0 : 2);
        result.Errors.Select(e => (e.Index, e.RecordId, e.IsUnconfirmed)).Should().Equal((2, IdFor(2), true), (3, IdFor(3), true));
        result.WasCancelled.Should().BeFalse("the caller did not cancel");
        if (operation == Operation.Delete) fake.DeletedIds.Should().OnlyHaveUniqueItems();
        if (operation is Operation.Create or Operation.Update or Operation.Upsert) fake.WrittenNames.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task CreateWithoutIds_WhoseAnswerIsLost_CreatesNoDuplicates()
    {
        var fake = Fake(1);
        fake.BeforeReply = _ => throw new HttpRequestException(HttpRequestError.ResponseEnded, "Connection lost");
        var records = Records(3);
        records.ForEach(record => record.Id = Guid.Empty);

        var result = await fake.CreateExecutor().CreateMultipleAsync(Table, records, new BulkOperationOptions { BatchSize = 3 });

        fake.WrittenNames.Should().Equal("r0", "r1", "r2");
        result.Errors.Select(e => (e.Index, e.RecordId, e.IsUnconfirmed)).Should().Equal((0, null, true), (1, null, true), (2, null, true));
        (result.SuccessCount, result.FailureCount, result.NotAttemptedCount).Should().Be((0, 3, 0));
    }

    [Theory]
    [InlineData("SQL error 1205: deadlock victim", SqlError, false)]
    [InlineData("SQL error 1205: deadlock victim", SqlError, true)]
    [InlineData("The ticket has expired", unchecked((int)0x8004A101), false)]
    [InlineData("Unexpected error", 7, true)]
    public async Task DeleteThatFailsAsAWhole_IsSentOnceAndUnconfirmed(string message, int code, bool continueOnError)
    {
        // Record 0 is deleted, then the server fails the whole request.
        var fake = Fake(1);
        fake.FaultInsideExecuteMultiple = _ => Fault(message, code);

        var result = await RunAsync(fake, Operation.Delete, 2, continueOnError: continueOnError);

        fake.Requests.Should().ContainSingle();
        fake.DeletedIds.Should().Equal(IdFor(0));
        (result.SuccessCount, result.FailureCount, result.NotAttemptedCount).Should().Be((0, 2, 0));
        result.Errors.Should().OnlyContain(e => e.IsUnconfirmed && e.Message.Contains(message));
    }

    [Fact]
    public async Task ThrottledDelete_IsSentAgain()
    {
        var fake = Fake(1);
        fake.BeforeAnswer = (_, attempt) => attempt == 1 ? throw Fault("Number of requests exceeded the limit", -2147015902) : Task.CompletedTask;

        var result = await RunAsync(fake, Operation.Delete, 2);

        fake.Requests.Should().HaveCount(2);
        result.SuccessCount.Should().Be(2);
    }

    private static void LoseTheAnswerFor(FakeBulkDataverse fake, Guid first, string shape) =>
        fake.BeforeReply = request =>
        {
            if (FirstId(request) != first) return;
            throw shape switch
            {
                "timeout" => new TimeoutException("No answer"),
                "cancelled by the client" => new TaskCanceledException("No answer"),
                _ => new HttpRequestException(HttpRequestError.ResponseEnded, "Connection lost")
            };
        };

    private static Guid FirstId(OrganizationRequest request) => request switch
    {
        ExecuteMultipleRequest multiple => ((DeleteRequest)multiple.Requests[0]).Target.Id,
        _ when request.Parameters["Targets"] is EntityReferenceCollection references => references[0].Id,
        _ => ((EntityCollection)request.Parameters["Targets"]).Entities[0].Id
    };

    private static FaultException<OrganizationServiceFault> Fault(string message, int code)
    {
        var fault = new OrganizationServiceFault { ErrorCode = code, Message = message };
        if (code == -2147015902) fault.ErrorDetails["Retry-After"] = TimeSpan.FromMilliseconds(1);
        return new FaultException<OrganizationServiceFault>(fault, new FaultReason(message));
    }

    private static FakeBulkDataverse Fake(int parallelism, params int[] failing)
    {
        var fake = new FakeBulkDataverse(parallelism);
        fake.FailingNames.UnionWith(failing.Select(i => $"r{i}"));
        fake.FailingIds.UnionWith(failing.Select(IdFor));
        return fake;
    }

    private static Task<BulkOperationResult> RunAsync(
        FakeBulkDataverse fake, Operation operation, int count, bool parallel = false,
        IProgress<ProgressSnapshot>? progress = null, bool continueOnError = false, AdaptiveBatchSizer? sizer = null)
    {
        var options = new BulkOperationOptions
        {
            BatchSize = 2,
            MaxParallelBatches = parallel ? 4 : 1,
            ContinueOnError = continueOnError,
            ElasticTable = operation == Operation.ElasticDelete
        };
        var executor = fake.CreateExecutor(maxParallelBatches: parallel ? 4 : 1);
        executor.AdaptiveSizer = sizer;
        return operation switch
        {
            Operation.Create => executor.CreateMultipleAsync(Table, Records(count), options, progress: progress),
            Operation.Update => executor.UpdateMultipleAsync(Table, Records(count), options, progress: progress),
            Operation.Upsert => executor.UpsertMultipleAsync(Table, Records(count), options, progress: progress),
            _ => executor.DeleteMultipleAsync(Table, Enumerable.Range(0, count).Select(IdFor).ToList(), options, progress: progress)
        };
    }

    private static List<Entity> Records(int count) =>
        Enumerable.Range(0, count).Select(i => new Entity(Table, IdFor(i)) { ["name"] = $"r{i}" }).ToList();

    private static Guid IdFor(int position) => new(position + 1, 0, 0, new byte[8]);

    /// <summary>Completes when the first batch has been counted: by then the run knows whether it failed.</summary>
    private sealed class FirstReport : IProgress<ProgressSnapshot>
    {
        private readonly TaskCompletionSource _seen = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Seen => _seen.Task.WaitAsync(TimeSpan.FromSeconds(20));

        public void Report(ProgressSnapshot value) => _seen.TrySetResult();
    }
}
