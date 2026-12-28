using System.Net.Http;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Moq;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Progress;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Dataverse.Tests.BulkOperations;

/// <summary>
/// <see cref="BulkOperationError.Index"/> is the failed record's position in the whole input, not in its batch (#1946).
/// </summary>
/// <remarks>
/// Seven records in batches of two make four batches: [0,1] [2,3] [4,5] [6]. The fake fails records in the first,
/// the third and the last batch. Each case runs sequentially and in parallel; in parallel the first batch is held
/// back so it completes last.
/// </remarks>
[Trait("Category", "Unit")]
public class BulkOperationExecutorErrorIndexTests
{
    private const string Entity = "account";
    private const int RecordCount = 7;
    private const int BatchSize = 2;

    // Records r1 (batch 1), r4 (batch 3) and r6 (batch 4, the last) fail.
    private static readonly string[] FailingNames = ["r1", "r4", "r6"];
    private static readonly int[] FailingPositions = [1, 4, 6];

    // On a standard table a failing record fails its whole request: batches 1, 3 and 4.
    private static readonly int[] WholeBatchFailurePositions = [0, 1, 4, 5, 6];

    public enum Operation { Create, Update, Upsert }

    public static TheoryData<Operation, bool> OperationsAndModes()
    {
        var data = new TheoryData<Operation, bool>();
        foreach (var op in Enum.GetValues<Operation>())
        {
            data.Add(op, false);
            data.Add(op, true);
        }

        return data;
    }

    [Theory]
    [InlineData(Operation.Create, false)]
    [InlineData(Operation.Update, false)]
    [InlineData(Operation.Upsert, false)]
    [InlineData(Operation.Create, true)]
    [InlineData(Operation.Update, true)]
    [InlineData(Operation.Upsert, true)]
    public async Task DispatchedWcfFailure_RetriesOnlyWhenNeverSent(Operation operation, bool refused)
    {
        Exception cause = refused
            ? new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused)
            : new HttpIOException(HttpRequestError.ResponseEnded);
        var failure = new System.ServiceModel.CommunicationException("Write failed",
            new HttpRequestException(refused ? HttpRequestError.ConnectionError : HttpRequestError.ResponseEnded, "Connection interrupted", cause));
        var fake = new FakeBulkDataverse
        {
            BeforeAnswer = (_, attempt) => attempt == 1 ? throw failure : Task.CompletedTask
        };
        var executor = fake.CreateExecutor();
        var rows = Records(2);
        var result = await (operation switch
        {
            Operation.Create => executor.CreateMultipleAsync(Entity, rows),
            Operation.Update => executor.UpdateMultipleAsync(Entity, rows),
            _ => executor.UpsertMultipleAsync(Entity, rows)
        });

        fake.Requests.Should().HaveCount(refused ? 2 : 1);
        result.TotalCount.Should().Be(2);
        result.SuccessCount.Should().Be(refused ? 2 : 0);
        result.FailureCount.Should().Be(refused ? 0 : 2);
        if (!refused)
        {
            result.Errors.Select(error => error.RecordId).Should().Equal(IdFor(0), IdFor(1));
            result.Errors.Should().OnlyContain(error => error.IsUnconfirmed);
        }
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("Connection interrupted", false)]
    [InlineData("401 Unauthorized", false)]
    [InlineData(null, true)]
    [InlineData("Connection interrupted", true)]
    [InlineData("401 Unauthorized", true)]
    public async Task DispatchedTimeout_WithInnerTransportException_IsNotResent(string? httpMessage, bool sdkCancellation)
    {
        Exception inner = httpMessage == null ? new System.Net.Sockets.SocketException() : new HttpRequestException(httpMessage);
        Exception timeout = sdkCancellation
            ? new TaskCanceledException("No response", inner)
            : new TimeoutException("No response", inner);
        var fake = new FakeBulkDataverse
        {
            BeforeAnswer = (_, attempt) => attempt == 1
                ? throw timeout
                : Task.CompletedTask
        };

        var result = await fake.CreateExecutor().UpdateMultipleAsync(Entity, Records(2));

        fake.Requests.Should().ContainSingle();
        result.IsSuccess.Should().BeFalse();
        result.FailureCount.Should().Be(2);
        result.Errors.Should().OnlyContain(error => error.IsUnconfirmed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimeoutBeforeDispatch_WithInnerTransportException_KeepsConnectionRetry(bool sdkCancellation)
    {
        var fake = new FakeBulkDataverse();
        var client = await fake.Pool.Object.GetClientAsync();
        fake.Pool.SetupSequence(pool => pool.GetClientAsync(
                It.IsAny<DataverseClientOptions>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client) // pool information
            .ThrowsAsync(sdkCancellation
                ? new TaskCanceledException("Acquiring client", new HttpRequestException())
                : new TimeoutException("Acquiring client", new HttpRequestException()))
            .ReturnsAsync(client);

        var result = await fake.CreateExecutor().UpdateMultipleAsync(Entity, Records(2));

        fake.Requests.Should().ContainSingle();
        result.SuccessCount.Should().Be(2);
        result.IsSuccess.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcquisitionFailure_WithoutPartialResults_CountsUnsentRows(bool parallel)
    {
        // Select the parallel executor via options, but limit its pool to one worker
        // so the failed acquisition deterministically belongs to the second input batch.
        var fake = new FakeBulkDataverse();
        await FailSecondBatchAcquisition(fake);
        IProgress<ProgressSnapshot>? progress = parallel ? Mock.Of<IProgress<object>>() : null;

        var result = await fake.CreateExecutor().UpdateMultipleAsync(
            Entity, Records(6), Options(parallel, elastic: false), progress: progress);

        result.SuccessCount.Should().Be(4);
        result.FailureCount.Should().Be(2);
        result.Errors.Select(error => error.Index).Should().Equal(2, 3);
        result.Errors.Should().OnlyContain(error => !error.IsUnconfirmed);
        fake.Requests.OfType<UpdateMultipleRequest>().SelectMany(request => request.Targets.Entities)
            .Select(entity => entity.Id).Should().Equal(IdFor(0), IdFor(1), IdFor(4), IdFor(5));
    }

    [Fact]
    public async Task DeleteAcquisitionFailure_KeepsCompletedBatchesAndCountsUnsentRows()
    {
        var fake = new FakeBulkDataverse();
        await FailSecondBatchAcquisition(fake);

        var result = await fake.CreateExecutor().DeleteMultipleAsync(
            Entity, Enumerable.Range(0, 6).Select(IdFor).ToList(), Options(parallel: false, elastic: false));

        result.SuccessCount.Should().Be(4);
        result.FailureCount.Should().Be(2);
        result.NotAttemptedCount.Should().Be(0);
        result.Errors.Select(error => error.Index).Should().Equal(2, 3);
        result.Errors.Should().OnlyContain(error => !error.IsUnconfirmed);
        fake.DeletedIds.Should().Equal(IdFor(0), IdFor(1), IdFor(4), IdFor(5));
    }

    [Fact]
    public async Task AcquisitionFailure_WithPartialResults_ReportsCompletedBatchAndRethrows()
    {
        var fake = new FakeBulkDataverse();
        var failure = await FailSecondBatchAcquisition(fake);
        var progress = new Mock<IProgress<ProgressSnapshot>>();
        var partial = progress.As<IProgress<BulkOperationResult>>();

        Func<Task> act = () => fake.CreateExecutor().UpdateMultipleAsync(
            Entity, Records(6), Options(parallel: false, elastic: false), progress: progress.Object);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        partial.Verify(sink => sink.Report(It.Is<BulkOperationResult>(
            result => result.SuccessCount == 2 && result.FailureCount == 0)), Times.Once);
        fake.Requests.Should().ContainSingle();
    }

    private static async Task<InvalidOperationException> FailSecondBatchAcquisition(FakeBulkDataverse fake)
    {
        var client = await fake.Pool.Object.GetClientAsync();
        var failure = new InvalidOperationException("Batch client unavailable");
        fake.Pool.SetupSequence(pool => pool.GetClientAsync(
                It.IsAny<DataverseClientOptions>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client) // pool information
            .ReturnsAsync(client)
            .ThrowsAsync(failure)
            .ReturnsAsync(client);
        return failure;
    }

    [Theory]
    [MemberData(nameof(OperationsAndModes))]
    public async Task InterruptedBatch_CountsDispatchedRowsWithoutInventingOutcomes(Operation operation, bool parallel)
    {
        var fake = new FakeBulkDataverse(parallelism: parallel ? 4 : 1)
        {
            BeforeAnswer = (request, _) => request.Parameters["Targets"] is EntityCollection targets
                && targets.Entities[0].Id == IdFor(2)
                ? throw new TaskCanceledException("Response lost")
                : Task.CompletedTask
        };

        var result = await RunAsync(fake, operation, parallel, elastic: false);

        result.TotalCount.Should().Be(RecordCount);
        result.SuccessCount.Should().Be(RecordCount - BatchSize);
        result.FailureCount.Should().Be(BatchSize, "CSV loading and DML use this count to detect unsuccessful writes");
        (result.SuccessCount + result.FailureCount).Should().Be(RecordCount);
        result.Errors.Should().HaveCount(BatchSize).And.OnlyContain(error => error.IsUnconfirmed);
        result.Errors.Select(error => error.Index).Should().Equal(2, 3);
        result.Errors.Select(error => error.RecordId).Should().Equal(IdFor(2), IdFor(3));
        System.Text.Json.JsonSerializer.Serialize(result.Errors[0]).Should().Contain("\"IsUnconfirmed\":true");
        System.Text.Json.JsonSerializer.Serialize(new BulkOperationError()).Should().NotContain("IsUnconfirmed");
        result.IsSuccess.Should().BeFalse();
        fake.Requests.Should().HaveCount(4);
    }

    [Theory]
    [MemberData(nameof(OperationsAndModes))]
    public async Task StandardTable_FailedBatches_ReportEveryRecordAtItsInputPosition(Operation operation, bool parallel)
    {
        var fake = CreateFake(parallel);
        fake.TableType = null; // a refused batch is not sent again
        foreach (var name in FailingNames) fake.FailingNames.Add(name);

        var result = await RunAsync(fake, operation, parallel, elastic: false);

        result.Errors.Select(e => e.Index).Should().BeEquivalentTo(WholeBatchFailurePositions);
        result.FailureCount.Should().Be(WholeBatchFailurePositions.Length);
        result.SuccessCount.Should().Be(RecordCount - WholeBatchFailurePositions.Length);
    }

    [Theory]
    [MemberData(nameof(OperationsAndModes))]
    public async Task ElasticTable_PerRecordFailures_ReportTheRecordsInputPosition(Operation operation, bool parallel)
    {
        var fake = CreateFake(parallel);
        fake.PerRecordFaults = true;
        foreach (var name in FailingNames) fake.FailingNames.Add(name);

        var result = await RunAsync(fake, operation, parallel, elastic: true);

        result.Errors.Select(e => e.Index).Should().BeEquivalentTo(FailingPositions);
        result.FailureCount.Should().Be(FailingPositions.Length);
        MessagesStateNoPosition(result);
    }

    /// <summary>
    /// The message must not carry a position of its own that could disagree with <see cref="BulkOperationError.Index"/>
    /// (it used to name the index within the batch).
    /// </summary>
    private static void MessagesStateNoPosition(BulkOperationResult result)
    {
        result.Errors.Should().NotBeEmpty();
        result.Errors.Should().OnlyContain(e => !e.Message.Contains("index", StringComparison.OrdinalIgnoreCase)
                                                && !e.Message.Any(char.IsDigit));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Delete_PerRecordFailures_ReportTheRecordsInputPositionAndId(bool elastic, bool parallel)
    {
        var fake = CreateFake(parallel);
        var ids = Enumerable.Range(0, RecordCount).Select(IdFor).ToList();
        foreach (var position in FailingPositions) fake.FailingIds.Add(ids[position]);

        var executor = fake.CreateExecutor(maxParallelBatches: parallel ? 4 : 1);
        var result = await executor.DeleteMultipleAsync(Entity, ids, Options(parallel, elastic));

        result.Errors.Select(e => e.Index).Should().BeEquivalentTo(FailingPositions);
        result.Errors.Should().OnlyContain(e => e.RecordId == ids[e.Index]);
        if (elastic)
        {
            // Standard deletes carry Dataverse's own fault message; elastic deletes carry the executor's.
            MessagesStateNoPosition(result);
        }
    }

    [Fact]
    public async Task RetriedBatch_KeepsItsInputPosition()
    {
        // DNS resolution fails on the first attempt for batch [2,3], so it is safe to retry.
        var fake = CreateFake(parallel: false);
        fake.TableType = null; // a refused batch is not sent again
        fake.FailingNames.Add("r3");
        fake.FailingNames.Add("r6");
        var failedOnce = 0;
        fake.BeforeAnswer = (request, _) =>
        {
            if (request is UpsertMultipleRequest u
                && u.Targets.Entities.Any(e => e.GetAttributeValue<string>("name") == "r2")
                && Interlocked.Exchange(ref failedOnce, 1) == 0)
            {
                throw new HttpRequestException(HttpRequestError.NameResolutionError, "Host not found");
            }

            return Task.CompletedTask;
        };

        var result = await RunAsync(fake, Operation.Upsert, parallel: false, elastic: false);

        result.Errors.Select(e => e.Index).Should().Equal(2, 3, 6);
        var sent = fake.DescribeWriteRequests();
        sent.Should().HaveCount(5, "four batches plus one resend of the second");
        sent[1].Should().Be(sent[2], "the resent batch is the same request");
    }

    [Fact]
    public async Task SingleBatch_IndexIsUnchanged()
    {
        var fake = CreateFake(parallel: false);
        fake.PerRecordFaults = true;
        fake.FailingNames.Add("r1");

        var executor = fake.CreateExecutor();
        var result = await executor.UpsertMultipleAsync(
            Entity, Records(3), new BulkOperationOptions { BatchSize = 10, ElasticTable = true, MaxParallelBatches = 1 });

        result.Errors.Should().ContainSingle().Which.Index.Should().Be(1);
    }

    /// <summary>
    /// The requests sent are the same before and after the fix: same messages, same batches, same records in the
    /// same order, same parameters. The expected text was produced by the unmodified executor.
    /// </summary>
    [Fact]
    public async Task RequestsSent_AreUnchanged()
    {
        var fake = CreateFake(parallel: false);
        fake.TableType = null; // a refused batch is not sent again
        foreach (var name in FailingNames) fake.FailingNames.Add(name);
        var executor = fake.CreateExecutor();

        await executor.UpsertMultipleAsync(Entity, Records(RecordCount), new BulkOperationOptions
        {
            BatchSize = BatchSize,
            MaxParallelBatches = 1,
            BypassCustomLogic = CustomLogicBypass.Synchronous,
            BypassPowerAutomateFlows = true,
            Tag = "t"
        });
        await executor.DeleteMultipleAsync(
            Entity,
            Enumerable.Range(0, 3).Select(IdFor).ToList(),
            new BulkOperationOptions { BatchSize = BatchSize, MaxParallelBatches = 1 });

        fake.DescribeWriteRequests().Should().Equal(ExpectedRequests);
    }

    private const string UpsertPrefix =
        "UpsertMultipleRequest:UpsertMultiple|BypassBusinessLogicExecution=CustomSync|SuppressCallbackRegistrationExpanderJob=True|Targets=account[";

    private const string DeleteSettings = "]|Settings=ContinueOnError:True;ReturnResponses:True";

    private static readonly string[] ExpectedRequests =
    [
        UpsertPrefix + "account(00000000-0000-0000-0000-000000000001;name=r0;keys:),account(00000000-0000-0000-0000-000000000002;name=r1;keys:)]|tag=t",
        UpsertPrefix + "account(00000000-0000-0000-0000-000000000003;name=r2;keys:),account(00000000-0000-0000-0000-000000000004;name=r3;keys:)]|tag=t",
        UpsertPrefix + "account(00000000-0000-0000-0000-000000000005;name=r4;keys:),account(00000000-0000-0000-0000-000000000006;name=r5;keys:)]|tag=t",
        UpsertPrefix + "account(00000000-0000-0000-0000-000000000007;name=r6;keys:)]|tag=t",
        "ExecuteMultipleRequest:ExecuteMultiple|Requests=[DeleteRequest:Delete|Target=account:00000000-0000-0000-0000-000000000001,DeleteRequest:Delete|Target=account:00000000-0000-0000-0000-000000000002" + DeleteSettings,
        "ExecuteMultipleRequest:ExecuteMultiple|Requests=[DeleteRequest:Delete|Target=account:00000000-0000-0000-0000-000000000003" + DeleteSettings
    ];

    private static FakeBulkDataverse CreateFake(bool parallel)
    {
        var fake = new FakeBulkDataverse(parallelism: parallel ? 4 : 1);
        if (parallel)
        {
            // Hold the first batch back so later batches complete before it.
            fake.BeforeAnswer = async (request, _) =>
            {
                if (IsFirstBatch(request))
                {
                    await Task.Delay(200);
                }
            };
        }

        return fake;
    }

    private static bool IsFirstBatch(OrganizationRequest request)
    {
        var first = IdFor(0);
        return request switch
        {
            ExecuteMultipleRequest em => em.Requests.OfType<DeleteRequest>().Any(d => d.Target.Id == first),
            _ when request.Parameters.TryGetValue("Targets", out var targets) => targets switch
            {
                EntityCollection ec => ec.Entities.Any(e => e.Id == first),
                EntityReferenceCollection refs => refs.Any(r => r.Id == first),
                _ => false
            },
            _ => false
        };
    }

    private static Task<BulkOperationResult> RunAsync(FakeBulkDataverse fake, Operation operation, bool parallel, bool elastic)
    {
        var executor = fake.CreateExecutor(maxParallelBatches: parallel ? 4 : 1);
        var options = Options(parallel, elastic);
        var records = Records(RecordCount);
        return operation switch
        {
            Operation.Create => executor.CreateMultipleAsync(Entity, records, options),
            Operation.Update => executor.UpdateMultipleAsync(Entity, records, options),
            _ => executor.UpsertMultipleAsync(Entity, records, options)
        };
    }

    private static BulkOperationOptions Options(bool parallel, bool elastic) => new()
    {
        BatchSize = BatchSize,
        MaxParallelBatches = parallel ? 4 : 1,
        ElasticTable = elastic
    };

    private static List<Entity> Records(int count) =>
        Enumerable.Range(0, count)
            .Select(i => new Entity(Entity, IdFor(i)) { ["name"] = $"r{i}" })
            .ToList();

    private static Guid IdFor(int i) => new($"00000000-0000-0000-0000-{i + 1:D12}");
}
