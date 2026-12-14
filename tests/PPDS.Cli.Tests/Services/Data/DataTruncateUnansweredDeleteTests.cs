using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Data;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Models;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Cli.Tests.Services.Data;

/// <summary>
/// <c>data truncate</c> without continue-on-error, through the real bulk executor, against a fake that answers as
/// Dataverse does when a batch stops at its first fault: the deletes after the fault were never run, and the run must
/// not count them as deleted (#1944).
/// </summary>
[Trait("Category", "Unit")]
public class DataTruncateUnansweredDeleteTests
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

    [Fact]
    public async Task LastPageDeletedButItsReplyIsLost_NothingRemains_IsNotASuccess()
    {
        var rows = ThreeRows();
        var fake = new FakeBulkDataverse();
        fake.RetrieveMultiple = query => Read(rows, fake, query);
        fake.BeforeAnswer = (request, _) =>
        {
            if (!Deletes(request, rows.Max))
            {
                return Task.CompletedTask;
            }

            // Dataverse ran the delete, then the reply was lost.
            fake.DeletedIds.Enqueue(rows.Max);
            return Task.FromException(new TaskCanceledException("simulated request timeout"));
        };

        var result = await CreateService(fake).TruncateAsync("account", new DataTruncateOptions { BatchSize = 2 });

        result.DeletedCount.Should().Be(2);
        result.FailedCount.Should().Be(0);
        result.NotAttemptedCount.Should().Be(1);
        result.RemainingCount.Should().Be(0);
        result.StopReason.Should().Be(DataTruncateStopReason.Completed);
        result.IsSuccess.Should().BeFalse("one delete got no answer");
        TruncateCommand.ToExitCode(result).Should().Be(ExitCodes.PartialSuccess);
        var message = TruncateCommand.DescribeStop(result);
        message.Should().Contain("did not answer for 1 record(s), which may or may not have been deleted");
        message.Should().Contain("Check what is left before running the command again");
        message.Should().NotContain("remain").And.NotContain("attempted");
    }

    [Fact]
    public async Task CancellationCutsOffTheLastPage_IsCancelled_NotCompleted()
    {
        var rows = ThreeRows();
        using var cancellation = new CancellationTokenSource();
        var fake = new FakeBulkDataverse();
        fake.RetrieveMultiple = query => Read(rows, fake, query);
        fake.BeforeAnswer = (request, _) =>
        {
            if (!Deletes(request, rows.Max))
            {
                return Task.CompletedTask;
            }

            cancellation.Cancel();
            return Task.FromException(new OperationCanceledException(cancellation.Token));
        };

        var result = await CreateService(fake).TruncateAsync(
            "account", new DataTruncateOptions { BatchSize = 2 }, cancellationToken: cancellation.Token);

        result.DeletedCount.Should().Be(2);
        result.FailedCount.Should().Be(0);
        result.NotAttemptedCount.Should().Be(1);
        result.RemainingCount.Should().BeNull("a cancelled run does not count again");
        result.StopReason.Should().Be(DataTruncateStopReason.Cancelled);
        result.IsSuccess.Should().BeFalse();
        TruncateCommand.ToExitCode(result).Should().Be(ExitCodes.Failure);
        var message = TruncateCommand.DescribeStop(result);
        message.Should().StartWith("Cancelled:");
        message.Should().Contain("did not answer for 1 record(s), which may or may not have been deleted");
        message.Should().NotContain("remain").And.NotContain("attempted");
    }

    /// <summary>Three rows: with a batch size of 2, the last page holds only the last row.</summary>
    private static SortedSet<Guid> ThreeRows() =>
        new(Enumerable.Range(1, 3).Select(i => new Guid($"00000000-0000-0000-0000-{i:D12}")));

    private static bool Deletes(OrganizationRequest request, Guid id) =>
        request is ExecuteMultipleRequest batch && batch.Requests.OfType<DeleteRequest>().Any(d => d.Target.Id == id);

    private static DataTruncateService CreateService(FakeBulkDataverse fake)
    {
        var metadata = new Mock<IMetadataQueryService>();
        metadata.Setup(m => m.GetEntityAsync("account", false, false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityMetadataDto
            {
                LogicalName = "account", SchemaName = "Account", DisplayName = "Account", PrimaryIdAttribute = "accountid"
            });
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
