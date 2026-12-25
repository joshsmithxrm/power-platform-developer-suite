using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Progress;
using PPDS.Cli.Services.Data;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Models;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Cli.Tests.Services.Data;

/// <summary>
/// <c>data truncate</c> without continue-on-error, through the real bulk executor, against a fake that answers as
/// Dataverse does when a batch stops at its first fault: the deletes after the fault were never run, and the run must
/// not count them as deleted (#1944). Also how it splits a page into batches (#2552).
/// </summary>
[Trait("Category", "Unit")]
public class DataTruncateBatchTests
{
    [Fact]
    public async Task FirstDeleteOfAThousandFaults_ReportsNoneDeleted_OneFailed_AThousandRemaining()
    {
        var rows = new SortedSet<Guid>(Enumerable.Range(0, 1000).Select(i => new Guid($"00000000-0000-0000-0000-{i + 1:D12}")));
        var fake = new FakeBulkDataverse();
        fake.FailingIds.Add(rows.Min);
        fake.RetrieveMultiple = query => Read(rows, fake, query);

        var service = CreateService(fake);

        var result = await service.TruncateAsync("account", new DataTruncateOptions { BatchSize = 1000, ContinueOnError = false });

        fake.DeletedIds.Should().BeEmpty("Dataverse stopped at the first delete");
        result.DeletedCount.Should().Be(0, "it used to say 999");
        result.FailedCount.Should().Be(1);
        result.NotAttemptedCount.Should().Be(999, "the deletes after the fault got no answer");
        result.RemainingCount.Should().Be(1000);
        result.StopReason.Should().Be(DataTruncateStopReason.StoppedOnError);
        TruncateCommand.ToExitCode(result).Should().Be(ExitCodes.PartialSuccess);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DispatchedDeletesWithoutConfirmation_AreExcludedFromFailedIds(bool cancel)
    {
        var rows = new SortedSet<Guid> { Guid.NewGuid(), Guid.NewGuid() };
        var fake = new FakeBulkDataverse();
        fake.RetrieveMultiple = query => Read(rows, fake, query);
        using var cts = new CancellationTokenSource();
        fake.BeforeAnswer = (_, _) =>
        {
            if (!cancel) throw new TimeoutException();
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        };
        var service = CreateService(fake);

        var result = await service.TruncateAsync("account",
            new DataTruncateOptions { BatchSize = 1000, ContinueOnError = false }, cancellationToken: cts.Token);

        result.IsSuccess.Should().BeFalse();
        result.UnconfirmedCount.Should().Be(2);
        result.UnconfirmedIds.Should().BeEquivalentTo(rows);
        result.NotAttemptedCount.Should().Be(0);
        result.FailedCount.Should().Be(0);
        result.FailedIds.Should().BeEmpty();
        result.StopReason.Should().Be(cancel ? DataTruncateStopReason.Cancelled : DataTruncateStopReason.StoppedOnError);
    }

    /// <summary>One batch per page left nothing to run in parallel, which made truncate slower than delete (#2552).</summary>
    [Fact]
    public async Task APageIsDeletedInBatchesOfAHundred_SeveralAtTheSameTime()
    {
        var (fake, rows) = Table(5100);
        var pageSizes = new List<int>();
        fake.RetrieveMultiple = query =>
        {
            if (query is QueryExpression page) pageSizes.Add(page.PageInfo.Count);
            return Read(rows, fake, query);
        };
        var started = 0;
        var twoAtOnce = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.BeforeAnswer = async (request, _) =>
        {
            if (request is not ExecuteMultipleRequest) return;
            if (Interlocked.Increment(ref started) == 2) twoAtOnce.SetResult();
            // The first batch gets its answer only once a second one is under way.
            await twoAtOnce.Task.WaitAsync(TimeSpan.FromSeconds(20));
        };

        var result = await CreateService(fake, parallelBatches: 4).TruncateAsync("account", new DataTruncateOptions());

        result.IsSuccess.Should().BeTrue();
        result.DeletedCount.Should().Be(5100);
        result.Passes.Should().Be(2);
        pageSizes.Should().Equal(5000, 5000);
        fake.DeletedIds.Should().OnlyHaveUniqueItems().And.HaveCount(5100);
        fake.Writes.Cast<ExecuteMultipleRequest>().Should().HaveCount(51).And.OnlyContain(batch => batch.Requests.Count == 100);
    }

    [Fact]
    public async Task ParallelBatches_WithoutContinueOnError_CountEveryRecordOfThePageOnce_AndReadNoOther()
    {
        var (fake, rows) = Table(5100);
        fake.FailingIds.Add(rows.ElementAt(250));
        // The other batches under way get their answer only once the failure is known. Otherwise they could finish, and
        // others start, before the one that fails gets its turn on a busy computer.
        var failureKnown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.ReportProgress(It.IsAny<ProgressSnapshot>())).Callback(() => failureKnown.TrySetResult());
        fake.BeforeAnswer = async (request, _) =>
        {
            if (request is ExecuteMultipleRequest && !Deletes(request, rows.ElementAt(250)))
                await failureKnown.Task.WaitAsync(TimeSpan.FromSeconds(20));
        };

        var result = await CreateService(fake, parallelBatches: 4)
            .TruncateAsync("account", new DataTruncateOptions { ContinueOnError = false }, progress.Object);

        result.StopReason.Should().Be(DataTruncateStopReason.StoppedOnError);
        result.Passes.Should().Be(1);
        result.FailedIds.Should().Equal(rows.ElementAt(250));
        result.DeletedCount.Should().Be(fake.DeletedIds.Count);
        result.NotAttemptedCount.Should().BeGreaterThanOrEqualTo(4649, "no batch is sent after the four under way, and 49 deletes follow the one that failed");
        (result.DeletedCount + result.FailedCount + result.NotAttemptedCount).Should().Be(5000);
        result.RemainingCount.Should().Be(5100 - result.DeletedCount);
    }

    [Fact]
    public async Task ParallelBatches_Cancelled_OnlyTheBatchesUnderWayAreUnconfirmed()
    {
        var (fake, _) = Table(1000);
        using var cts = new CancellationTokenSource();
        fake.CancelWithTwoBatchesUnderWay(cts);

        var result = await CreateService(fake, parallelBatches: 2)
            .TruncateAsync("account", new DataTruncateOptions(), cancellationToken: cts.Token);

        result.StopReason.Should().Be(DataTruncateStopReason.Cancelled);
        (result.DeletedCount, result.UnconfirmedCount, result.NotAttemptedCount, result.FailedCount).Should().Be((100, 200, 700, 0));
        result.UnconfirmedIds.Should().OnlyHaveUniqueItems().And.HaveCount(200).And.NotIntersectWith(fake.DeletedIds);
    }

    private static bool Deletes(OrganizationRequest request, Guid id) =>
        request is ExecuteMultipleRequest batch && batch.Requests.OfType<DeleteRequest>().Any(delete => delete.Target.Id == id);

    private static (FakeBulkDataverse Fake, SortedSet<Guid> Rows) Table(int count)
    {
        var rows = new SortedSet<Guid>(Enumerable.Range(1, count).Select(i => new Guid($"00000000-0000-0000-0000-{i:D12}")));
        var fake = new FakeBulkDataverse(parallelism: 4);
        fake.RetrieveMultiple = query => Read(rows, fake, query);
        return (fake, rows);
    }

    private static DataTruncateService CreateService(FakeBulkDataverse fake, int parallelBatches = 1)
    {
        var metadata = new Mock<IMetadataQueryService>();
        metadata.Setup(m => m.GetEntityAsync("account", false, false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityMetadataDto
            {
                LogicalName = "account", SchemaName = "Account", DisplayName = "Account", PrimaryIdAttribute = "accountid"
            });
        // The service sets no limit of its own, so the pool's recommendation decides, as in the CLI.
        fake.Pool.Setup(p => p.GetTotalRecommendedParallelism()).Returns(parallelBatches);
        return new DataTruncateService(
            fake.Pool.Object, metadata.Object, fake.CreateExecutor(), NullLogger<DataTruncateService>.Instance);
    }

    /// <summary>Pages in primary-id order after the paging cookie, and the aggregate count, over the rows not yet deleted.</summary>
    private static EntityCollection Read(SortedSet<Guid> rows, FakeBulkDataverse fake, QueryBase queryBase)
    {
        var left = rows.Except(fake.DeletedIds).OrderBy(id => id).ToList();
        if (queryBase is FetchExpression)
        {
            return new EntityCollection([new Entity("account") { ["count"] = new AliasedValue("account", "accountid", left.Count) }]);
        }

        var query = (QueryExpression)queryBase;
        var after = query.PageInfo.PagingCookie is { } cookie ? Guid.Parse(cookie) : (Guid?)null;
        var page = left.Where(id => after is null || id.CompareTo(after.Value) > 0).Take(query.PageInfo.Count + 1).ToList();
        var more = page.Count > query.PageInfo.Count;
        page = page.Take(query.PageInfo.Count).ToList();
        return new EntityCollection(page.Select(id => new Entity("account", id) { ["accountid"] = id }).ToList())
        {
            MoreRecords = more,
            PagingCookie = page.Count > 0 ? page[^1].ToString() : null
        };
    }
}
