using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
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

        var metadata = new Mock<IMetadataQueryService>();
        metadata.Setup(m => m.GetEntityAsync("account", false, false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityMetadataDto
            {
                LogicalName = "account", SchemaName = "Account", DisplayName = "Account", PrimaryIdAttribute = "accountid"
            });
        var service = new DataTruncateService(
            fake.Pool.Object, metadata.Object, fake.CreateExecutor(), NullLogger<DataTruncateService>.Instance);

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
        var metadata = new Mock<IMetadataQueryService>();
        metadata.Setup(m => m.GetEntityAsync("account", false, false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityMetadataDto
            {
                LogicalName = "account", SchemaName = "Account", DisplayName = "Account", PrimaryIdAttribute = "accountid"
            });
        var service = new DataTruncateService(
            fake.Pool.Object, metadata.Object, fake.CreateExecutor(), NullLogger<DataTruncateService>.Instance);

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
