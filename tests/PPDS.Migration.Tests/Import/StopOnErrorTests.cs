using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.ServiceModel;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Identity.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Moq;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Client;
using PPDS.Migration.Analysis;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Import.Handlers;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Migration.Tests.Import;

/// <summary>
/// Without <see cref="ImportOptions.ContinueOnError"/>, a rejected or unconfirmed row stops the import before the next
/// table (#2312), and the tables that were not started are counted and named. The real importer and bulk executor run
/// against a stand-in for Dataverse that records every request.
/// </summary>
[Trait("Category", "Unit")]
[Collection("Migration console output")]
public sealed class StopOnErrorTests
{
    private const string LaterStepsSkipped = "The import stopped before any deferred lookup, file upload, state or status change, " +
        "duplicate rule publication or many-to-many association was applied to the 2 record(s) written. " +
        "These tables were not written: contact. Correct the error, then import all of the data again";

    private FakeBulkDataverse _fake = new();
    private readonly Mock<IProgressReporter> _progress = new();
    private IProgressReporter? _reporter; // instead of the mock
    private ImportMode _mode = ImportMode.Upsert;
    private int _tablesAtOnce = 1;
    private int _batchesAtOnce = 1;
    private Action<MigrationError>? _errorCallback;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedRow_StopsLaterTiersUnlessToldToContinue(bool continueOnError)
    {
        _fake.FailingNames.Add("rejected");

        var result = await ImportAsync(continueOnError, [["account"], ["contact"], ["lead"]],
            Rows("account", "rejected"), Rows("contact", "c1", "c2"), Rows("lead", "l1"));

        WrittenTables().Should().Equal(continueOnError ? ["account", "contact", "lead"] : ["account"]);
        result.Success.Should().BeFalse();
        result.RecordsImported.Should().Be(continueOnError ? 3 : 0);
        result.RecordsNotAttempted.Should().Be(continueOnError ? 0 : 3);
        result.TiersProcessed.Should().Be(continueOnError ? 3 : 1);
        result.EntityResults.Should().HaveCount(3).And.OnlyContain(table => !table.OutcomeUncertain);
        Table(result, "contact").NotAttemptedCount.Should().Be(continueOnError ? 0 : 2);
        Table(result, "contact").Success.Should().Be(continueOnError);
        result.Errors.Should().ContainSingle("a row that was not sent is counted, not listed as rejected");

        var stops = result.Warnings.Where(w => w.Code == ImportWarningCodes.TablesNotStarted).ToList();
        if (continueOnError)
            stops.Should().BeEmpty();
        else
            stops.Should().ContainSingle().Which.Message.Should().Contain("(account)").And.EndWith("not written: contact, lead.");
        _progress.Verify(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message != null && e.Message.Contains("were not written: contact, lead"))),
            continueOnError ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task UnconfirmedRow_StopsLaterTiers()
    {
        _fake.BeforeAnswer = (_, _) => throw new TimeoutException("Response lost");

        var result = await ImportAsync(false, [["account"], ["contact"]], Rows("account", "a1"), Rows("contact", "c1"));

        WrittenTables().Should().Equal("account");
        result.RecordsUnconfirmed.Should().Be(1);
        result.RecordsNotAttempted.Should().Be(1);
        Table(result, "account").OutcomeUncertain.Should().BeTrue();
        Table(result, "contact").OutcomeUncertain.Should().BeFalse();
    }

    [Fact]
    public async Task NoFailure_WritesEveryTier()
    {
        var result = await ImportAsync(false, [["account"], ["contact"]], Rows("account", "a1"), Rows("contact", "c1"));

        WrittenTables().Should().Equal("account", "contact");
        result.Success.Should().BeTrue();
        result.TiersProcessed.Should().Be(2);
        result.Warnings.Should().NotContain(w => w.Code == ImportWarningCodes.TablesNotStarted);
    }

    [Fact]
    public async Task RejectedRow_StopsTablesOfTheSameTierThatHaveNotStarted()
    {
        _fake.FailingNames.Add("rejected");

        var result = await ImportAsync(false, [["account", "contact"]], Rows("account", "rejected"), Rows("contact", "c1"));

        WrittenTables().Should().Equal("account");
        result.RecordsNotAttempted.Should().Be(1);
        result.TiersProcessed.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedRow_StopsATableOfTheSameTierThatIsBeingWritten(bool continueOnError)
    {
        // The first contact request is under way when the account is refused, and is answered after that (#2403).
        var refused = RefusalOf("account");
        var underWay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fake.BeforeAnswer = async (request, _) =>
        {
            if (request is UpsertMultipleRequest { Targets.EntityName: "account" })
                await underWay.Task.WaitAsync(TimeSpan.FromSeconds(20));
            if (request is not UpsertMultipleRequest { Targets.EntityName: "contact" }) return;
            underWay.TrySetResult();
            await refused;
        };

        var result = await ImportAsync(continueOnError, [["account", "contact"], ["lead"]],
            Rows("account", "rejected"), Rows("contact", Enumerable.Range(0, 450).Select(i => $"c{i}").ToArray()), Rows("lead", "l1"));

        Sent("contact").Should().Equal(continueOnError ? [1, 100, 100, 100, 100, 49] : [1]);
        (result.RecordsImported, result.EntityResults.Sum(r => r.FailureCount), result.RecordsUnconfirmed, result.RecordsNotAttempted)
            .Should().Be(continueOnError ? (451, 1, 0, 0) : (1, 1, 0, 450));
        Table(result, "contact").OutcomeUncertain.Should().BeFalse();
        if (!continueOnError)
            result.Warnings.Single(w => w.Code == ImportWarningCodes.TablesNotStarted).Message
                .Should().Contain("row (account)").And.EndWith("not written: lead.");
    }

    [Fact]
    public async Task RejectedBatch_StopsOtherTablesBeforeItsOwnTableIsFinished()
    {
        // Two account batches are under way. One is refused, and the other is answered long after that.
        _fake = new FakeBulkDataverse(4);
        _batchesAtOnce = 2;
        var slowUnderWay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contactUnderWay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Entity == "account" && e.FailureCount > 0)))
            .Callback(() => refused.TrySetResult());
        _fake.BeforeAnswer = async (request, _) =>
        {
            if (request is not UpsertMultipleRequest { Targets: { } rows }) return;
            if (rows.EntityName == "contact")
            {
                contactUnderWay.TrySetResult();
                await refused.Task.WaitAsync(TimeSpan.FromSeconds(20));
            }
            if (rows.Entities.Any(row => (string)row["name"] == "refused"))
                await Task.WhenAll(slowUnderWay.Task, contactUnderWay.Task).WaitAsync(TimeSpan.FromSeconds(20));
            if (rows.Entities.Any(row => (string)row["name"] == "slow"))
            {
                slowUnderWay.TrySetResult();
                await refused.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await Task.Delay(300);
            }
        };
        _fake.FailingNames.Add("refused");
        _tablesAtOnce = 2;
        var accounts = Rows("account", Enumerable.Range(0, 201).Select(i => i switch { 1 => "refused", 101 => "slow", _ => $"a{i}" }).ToArray());

        var result = await ImportAsync(false, [["account", "contact"]],
            accounts, Rows("contact", Enumerable.Range(0, 301).Select(i => $"c{i}").ToArray()));

        Sent("contact").Should().Equal(1);
        Sent("account").Should().Equal(1, 100, 100);
        (result.RecordsImported, result.EntityResults.Sum(r => r.FailureCount), result.RecordsNotAttempted).Should().Be((102, 100, 300));
    }

    [Fact]
    public async Task RejectedRow_StopsATableOfTheSameTierThatIsWrittenRowByRow()
    {
        var refused = RefusalOf("account");
        var underWay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fake.OtherRequests = request => request is UpsertRequest
            ? new UpsertResponse { Results = { ["RecordCreated"] = true } }
            : throw new InvalidOperationException(request.RequestName);
        _fake.BeforeAnswer = async (request, _) =>
        {
            if (request is UpsertMultipleRequest { Targets.EntityName: "queue" }) throw Fault("UpsertMultiple is not enabled on the entity queue");
            if (request is UpsertMultipleRequest { Targets.EntityName: "account" })
                await underWay.Task.WaitAsync(TimeSpan.FromSeconds(20));
            if (request is not UpsertRequest) return;
            underWay.TrySetResult();
            await refused;
        };

        var result = await ImportAsync(false, [["account", "queue"]], Rows("account", "rejected"), Rows("queue", "q1", "q2", "q3"));

        _fake.Requests.OfType<UpsertRequest>().Should().ContainSingle();
        (result.RecordsImported, result.EntityResults.Sum(r => r.FailureCount), result.RecordsNotAttempted).Should().Be((1, 1, 2));
    }

    [Fact]
    public async Task RowRejectedInATableWrittenRowByRow_StopsTheTableBesideIt_AndCountsItsRows()
    {
        // The first queue row is refused while the first contact batch is under way (#2403).
        var contactUnderWay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refused = RefusalOf("queue");
        _fake.BeforeAnswer = async (request, _) =>
        {
            if (request is UpsertMultipleRequest { Targets.EntityName: "queue" }) throw Fault("UpsertMultiple is not enabled on the entity queue");
            if (request is UpsertMultipleRequest { Targets.EntityName: "contact" })
            {
                contactUnderWay.TrySetResult();
                await refused;
            }
            if (request is UpsertRequest)
            {
                await contactUnderWay.Task.WaitAsync(TimeSpan.FromSeconds(20));
                throw Fault("Refused");
            }
        };

        var result = await ImportAsync(false, [["queue", "contact"]],
            Rows("queue", "q1", "q2"), Rows("contact", Enumerable.Range(0, 450).Select(i => $"c{i}").ToArray()));

        _fake.Requests.OfType<UpsertRequest>().Should().ContainSingle();
        Sent("contact").Should().Equal(1);
        (result.RecordsImported, result.EntityResults.Sum(r => r.FailureCount), result.RecordsUnconfirmed, result.RecordsNotAttempted)
            .Should().Be((1, 1, 0, 450));
    }

    [Fact]
    public async Task RejectedRow_NamesATableOfTheSameTierThatSentNothingYet()
    {
        // The filter holds the contacts back until the account is refused, and the account is refused only once the
        // filter was called. So the contact table has always started, but sent nothing.
        var refused = RefusalOf("account");
        var contactStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fake.BeforeAnswer = (request, _) => request is UpsertMultipleRequest { Targets.EntityName: "account" }
            ? contactStarted.Task.WaitAsync(TimeSpan.FromSeconds(20))
            : Task.CompletedTask;
        var filter = new Mock<IRecordFilter>();
        filter.Setup(f => f.CanHandle("contact")).Returns(true);
        filter.Setup(f => f.ShouldSkip(It.IsAny<Entity>(), It.IsAny<ImportContext>())).Returns(() =>
        {
            contactStarted.TrySetResult();
            refused.Wait();
            return false;
        });

        var result = await ImportAsync(false, [["account", "contact"]], [filter.Object], skipped: null,
            Rows("account", "rejected"), Rows("contact", "c1", "c2"));

        WrittenTables().Should().Equal("account");
        Table(result, "contact").NotAttemptedCount.Should().Be(2);
        result.Warnings.Single(w => w.Code == ImportWarningCodes.TablesNotStarted).Message.Should().EndWith("not written: contact.");
    }

    // Two tables at once. The task ends when the refusal of this table's row was reported.
    private Task RefusalOf(string table)
    {
        _tablesAtOnce = 2;
        _fake.FailingNames.Add("rejected");
        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _errorCallback = error =>
        {
            if (error.EntityLogicalName == table) refused.TrySetResult();
        };
        return refused.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private List<int> Sent(string table) => _fake.Requests.OfType<UpsertMultipleRequest>()
        .Where(r => r.Targets.EntityName == table).Select(r => r.Targets.Entities.Count).ToList();

    [Fact]
    public async Task TablesNotStarted_CountFilteredAndSkippedRowsAsUsual()
    {
        _fake.FailingNames.Add("rejected");
        var filter = new Mock<IRecordFilter>();
        filter.Setup(f => f.CanHandle("contact")).Returns(true);
        filter.Setup(f => f.ShouldSkip(It.IsAny<Entity>(), It.IsAny<ImportContext>()))
            .Returns((Entity row, ImportContext _) => (string)row["name"] == "filtered");

        var result = await ImportAsync(false, [["account"], ["contact"], ["lead"]], [filter.Object],
            skipped: "lead", Rows("account", "rejected"), Rows("contact", "c1", "filtered"), Rows("lead", "l1"));

        WrittenTables().Should().Equal("account");
        (Table(result, "contact").NotAttemptedCount, Table(result, "contact").SkippedCount).Should().Be((1, 1));
        (Table(result, "lead").NotAttemptedCount, Table(result, "lead").SkippedCount).Should().Be((0, 1));
        result.RecordsNotAttempted.Should().Be(1);
        result.Warnings.Single(w => w.Code == ImportWarningCodes.TablesNotStarted).Message.Should().EndWith("not written: contact.");
    }

    [Fact]
    public async Task WaitingLookupToARowThatWasNotSent_IsReported_AndOtherWrittenRowsGetTheirLaterSteps()
    {
        // Both accounts are written. The first waits for a contact that is never sent, the second for the first.
        _fake.FailingNames.Add("rejected");
        var accounts = Rows("account", "a1", "a2");
        var contacts = Rows("contact", "c1");
        accounts[0]["primarycontactid"] = new EntityReference("contact", contacts[0].Id);
        accounts[1]["parentaccountid"] = new EntityReference("account", accounts[0].Id);

        var result = await ImportAsync(false, [["account"], ["lead"], ["contact"]], accounts, Rows("lead", "rejected"), contacts);

        WrittenTables().Should().Equal("account", "lead");
        var update = _fake.Requests.OfType<UpdateMultipleRequest>().SelectMany(r => r.Targets.Entities).Should().ContainSingle().Which;
        update.Id.Should().Be(accounts[1].Id);
        update.GetAttributeValue<EntityReference>("parentaccountid").Id.Should().Be(accounts[0].Id);
        result.RecordsUpdated.Should().Be(1);
        result.UnresolvedLookupFailures.Should().Be(1);
        result.Errors.Should().HaveCount(2).And.NotContain(e => e.Pattern == "UNRESOLVED_LOOKUP");
        result.Errors.Single(e => e.RecordId == accounts[0].Id).Message.Should().Contain("primarycontactid")
            .And.Contain("import again").And.NotContain("skip-unresolved-lookups");
        result.Success.Should().BeFalse();
    }

    [Fact]
    public async Task WaitingLookupToARejectedRow_StillStopsBeforeTheLaterSteps()
    {
        // One lookup names a row that was not sent, another the rejected row itself.
        _fake.FailingNames.Add("rejected");
        var accounts = Rows("account", "a1", "a2", "a3");
        var leads = Rows("lead", "rejected");
        var contacts = Rows("contact", "c1");
        accounts[0]["primarycontactid"] = new EntityReference("contact", contacts[0].Id);
        accounts[1]["originatingleadid"] = new EntityReference("lead", leads[0].Id);
        accounts[2]["parentaccountid"] = new EntityReference("account", accounts[0].Id);

        var result = await ImportAsync(false, [["account"], ["lead"], ["contact"]], accounts, leads, contacts);

        _fake.Requests.OfType<UpdateMultipleRequest>().Should().BeEmpty();
        result.UnresolvedLookupFailures.Should().Be(2);
        result.Errors.Should().ContainSingle(e => e.Pattern == "UNRESOLVED_LOOKUP");
        result.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.TablesNotStarted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TableThatEndsWithAnException_LeavesTheOtherTablesCountedAndNamed(bool continueOnError)
    {
        _fake.Pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Cannot connect"));

        var result = await ImportAsync(continueOnError, [["account", "lead"], ["contact"]],
            Rows("account", "a1"), Rows("lead", "l1"), Rows("contact", "c1", "c2"));

        WrittenTables().Should().BeEmpty();
        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Message.Should().Contain("Cannot connect");
        Table(result, "lead").NotAttemptedCount.Should().Be(1);
        Table(result, "contact").NotAttemptedCount.Should().Be(2);
        result.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.TablesNotStarted)
            .Which.Message.Should().EndWith("not written: contact, lead.");
    }

    [Theory]
    [InlineData(false, ImportMode.Upsert)]
    [InlineData(true, ImportMode.Upsert)]
    [InlineData(false, ImportMode.Create)]
    public async Task RejectedRowInATableWrittenRowByRow_SaysThatWrittenRowsGotNoLaterSteps(bool json, ImportMode mode)
    {
        _mode = mode;
        _fake.BeforeAnswer = (request, _) => request switch
        {
            UpsertMultipleRequest { Targets.EntityName: "queue" } => throw Fault("UpsertMultiple is not enabled on the entity queue"),
            CreateMultipleRequest { Targets.EntityName: "queue" } => throw Fault("CreateMultiple is not enabled on the entity queue"),
            UpsertRequest or CreateRequest => throw Fault("Simulated record failure"),
            _ => Task.CompletedTask
        };

        var (result, text) = await ImportWithOutputAsync(json, continueOnError: false);

        var expected = LaterStepsSkipped + (mode == ImportMode.Create ? " in Upsert mode." : ".");
        text.Should().Contain(expected).And.Contain("Simulated record failure");
        text.IndexOf(expected, StringComparison.Ordinal).Should().BeLessThan(
            text.LastIndexOf("Simulated record failure", StringComparison.Ordinal), "the failure is the last thing reported");
        _fake.Requests.OfType<UpdateMultipleRequest>().Should().BeEmpty();
        result.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.LaterPhasesSkipped).Which.Message.Should().Be(expected);
        result.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.TablesNotStarted);
        result.Errors.Should().ContainSingle();
        result.Success.Should().BeFalse();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task LostConnectionAfterRowsWereWritten_SaysThatTheyGotNoLaterSteps(bool json, bool continueOnError)
    {
        var accountsSent = 0;
        _fake.BeforeAnswer = (request, _) =>
        {
            if (request is UpsertMultipleRequest { Targets: { EntityName: "account" } rows } &&
                Interlocked.Add(ref accountsSent, rows.Entities.Count) == 2)
            {
                _fake.OnClientRelease = _ =>
                {
                    _fake.Pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                        .ThrowsAsync(new HttpRequestException("Cannot connect"));
                    return ValueTask.CompletedTask;
                };
            }
            return Task.CompletedTask;
        };

        var (result, text) = await ImportWithOutputAsync(json, continueOnError);

        text.Should().Contain(LaterStepsSkipped + ".").And.Contain("Cannot connect");
        result.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.LaterPhasesSkipped);
        Table(result, "contact").NotAttemptedCount.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TokenThatCannotBeRenewed_StopsTheImport_AndCountsWhatWasNotSent(bool rowByRow)
    {
        // The first requests are answered. Then the token has expired, and the sign-in service refuses a new one (#2395).
        var writes = 0;
        _fake.OtherRequests = _ => new UpsertResponse { Results = { ["RecordCreated"] = true } };
        _fake.BeforeAnswer = (request, _) =>
        {
            if (rowByRow && request is UpsertMultipleRequest) throw Fault("UpsertMultiple is not enabled on the entity queue");
            return request is UpsertRequest or UpsertMultipleRequest && ++writes > 2
                ? throw new MsalUiRequiredException("invalid_grant", "AADSTS700082: The refresh token has expired.", new HttpRequestException("Failed"))
                : Task.CompletedTask;
        };

        var result = await ImportAsync(true, [["queue"], ["contact"]],
            Rows("queue", Enumerable.Range(0, 450).Select(i => $"q{i}").ToArray()), Rows("contact", "c1"));

        writes.Should().BeInRange(3, 5, "only the failed request is tried again, on other connections");
        var written = rowByRow ? 2 : 101;
        (result.RecordsImported, result.RecordsUnconfirmed, result.RecordsNotAttempted).Should().Be((written, 0, 451 - written));
        Table(result, "queue").FailureCount.Should().Be(0);
        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Message.Should().Contain("The sign-in could not be renewed");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SignInServiceThatDoesNotAnswer_StopsTheImport_AndCountsWhatWasNotSent(bool rowByRow)
    {
        var writes = 0;
        _fake.OtherRequests = _ => new UpsertResponse { Results = { ["RecordCreated"] = true } };
        _fake.BeforeAnswer = (request, _) =>
        {
            if (rowByRow && request is UpsertMultipleRequest) throw Fault("UpsertMultiple is not enabled on the entity queue");
            return request is UpsertRequest or UpsertMultipleRequest && ++writes > 2
                ? throw new MsalServiceException("service_not_available", "Down", 503) { IsRetryable = true }
                : Task.CompletedTask;
        };

        var result = await ImportAsync(true, [["queue"]], Rows("queue", Enumerable.Range(0, 450).Select(i => $"q{i}").ToArray()));

        var written = rowByRow ? 2 : 101;
        writes.Should().Be(5, "the request that was not sent is tried three times");
        (result.RecordsImported, result.RecordsUnconfirmed, result.RecordsNotAttempted).Should().Be((written, 0, 450 - written));
        Table(result, "queue").FailureCount.Should().Be(0);
        result.Errors.Should().ContainSingle().Which.Message.Should().Contain("the sign-in service did not answer or is busy");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task TokenThatCannotBeRenewed_CountsTheRowsOfTheTableWrittenBesideIt(bool continueOnError, bool rowByRow)
    {
        // Two contact batches are under way when the queue loses the sign-in. One is answered after that.
        _fake = new FakeBulkDataverse(4);
        _batchesAtOnce = 2;
        _tablesAtOnce = 2;
        var contactsUnderWay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (contactRequests, queueRows) = (0, 0);
        _fake.OtherRequests = _ => new UpsertResponse { Results = { ["RecordCreated"] = true } };
        _fake.BeforeAnswer = async (request, _) =>
        {
            if (request is UpsertMultipleRequest { Targets.EntityName: "contact" })
            {
                if (Interlocked.Increment(ref contactRequests) is 1) return;
                contactsUnderWay.TrySetResult();
                await lost.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await Task.Delay(300);
                return;
            }
            if (rowByRow && request is UpsertMultipleRequest) throw Fault("UpsertMultiple is not enabled on the entity queue");
            if (Interlocked.Increment(ref queueRows) == 1) return;
            await contactsUnderWay.Task.WaitAsync(TimeSpan.FromSeconds(20));
            if (queueRows >= (rowByRow ? 2 : 4)) lost.TrySetResult(); // a batch is tried three times
            throw new MsalUiRequiredException("invalid_grant", "The refresh token has expired.");
        };

        var result = await ImportAsync(continueOnError, [["queue", "contact"], ["lead"]],
            Rows("queue", Enumerable.Range(0, 20).Select(i => $"q{i}").ToArray()),
            Rows("contact", Enumerable.Range(0, 1001).Select(i => $"c{i}").ToArray()), Rows("lead", "l1"));

        var written = 1 + Sent("contact").Sum();
        written.Should().BeLessThan(500, "no contact batch is sent after the sign-in is lost");
        (result.RecordsImported, result.EntityResults.Sum(r => r.FailureCount), result.RecordsUnconfirmed, result.RecordsNotAttempted)
            .Should().Be((written, 0, 0, 1022 - written));
        WrittenTables().Should().NotContain("lead");
        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Message.Should().Contain("could not be renewed");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task LookupsNotSentBecauseTheSignInWasLost_AreNotAttempted(bool rowByRow, bool serviceDown)
    {
        // Every account waits for the first one. The rows are written, and the sign-in is lost before the first lookup.
        _fake.BeforeAnswer = (request, _) => request switch
        {
            UpdateMultipleRequest when rowByRow => throw Fault("UpdateMultiple is not enabled on the entity account"),
            UpdateMultipleRequest or UpdateRequest => throw (serviceDown
                ? new MsalServiceException("service_not_available", "Down", 503) { IsRetryable = true }
                : new MsalUiRequiredException("invalid_grant", "The refresh token has expired.")),
            _ => Task.CompletedTask
        };
        var accounts = Rows("account", Enumerable.Range(0, 150).Select(i => $"a{i}").ToArray());
        foreach (var account in accounts.Skip(1))
            account["parentaccountid"] = new EntityReference("account", accounts[^1].Id);

        var result = await ImportAsync(true, [["account"]], accounts);

        result.Success.Should().BeFalse();
        var warning = result.Warnings.Should().ContainSingle(w => w.Code == ImportWarningCodes.LaterPhasesSkipped).Which.Message;
        warning.Should().Contain("Not attempted: 149 deferred lookup update(s)").And.NotContain("not confirmed");
    }

    // Two accounts, the second waiting for the first, then a queue, then a contact, through a real reporter.
    private async Task<(ImportResult Result, string Text)> ImportWithOutputAsync(bool json, bool continueOnError)
    {
        var accounts = Rows("account", "a1", "a2");
        accounts[1]["parentaccountid"] = new EntityReference("account", accounts[0].Id);
        var output = new StringWriter();
        var stderr = Console.Error;
        try
        {
            Console.SetError(output);
            _reporter = json ? new JsonProgressReporter(output) : new ConsoleProgressReporter();
            var result = await ImportAsync(continueOnError, [["account"], ["queue"], ["contact"]],
                accounts, Rows("queue", "q1"), Rows("contact", "c1"));
            var text = output.ToString();
            if (json)
            {
                text = string.Join('\n', text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => JsonDocument.Parse(line).RootElement)
                    .Where(line => line.TryGetProperty("message", out _))
                    .Select(line => line.GetProperty("message").GetString()));
            }
            return (result, text);
        }
        finally
        {
            Console.SetError(stderr);
        }
    }

    private static FaultException<OrganizationServiceFault> Fault(string message) =>
        new(new OrganizationServiceFault { ErrorCode = unchecked((int)0x80040217), Message = message }, new FaultReason(message));

    private List<string> WrittenTables() =>
        _fake.Requests.OfType<UpsertMultipleRequest>().Select(r => r.Targets.EntityName).Distinct().ToList();

    private static EntityImportResult Table(ImportResult result, string name) =>
        result.EntityResults.Single(table => table.EntityLogicalName == name);

    private static List<Entity> Rows(string table, params string[] names) =>
        names.Select(name => new Entity(table, Guid.NewGuid()) { ["name"] = name }).ToList();

    private Task<ImportResult> ImportAsync(bool continueOnError, string[][] tiers, params List<Entity>[] tables) =>
        ImportAsync(continueOnError, tiers, [], skipped: null, tables);

    private async Task<ImportResult> ImportAsync(
        bool continueOnError, string[][] tiers, IRecordFilter[] filters, string? skipped, params List<Entity>[] tables)
    {
        var data = new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities = tables.Select(rows => new EntitySchema
                {
                    LogicalName = rows[0].LogicalName,
                    PrimaryIdField = rows[0].LogicalName + "id",
                    ImportMode = rows[0].LogicalName == skipped ? ImportMode.Skip : null
                }).ToList()
            },
            EntityData = tables.ToDictionary(rows => rows[0].LogicalName, rows => (IReadOnlyList<Entity>)rows)
        };
        var plan = new ExecutionPlan
        {
            Tiers = tiers.Select((names, i) => new ImportTier { TierNumber = i, Entities = names }).ToList(),
            DeferredFields = new Dictionary<string, IReadOnlyList<string>> { ["account"] = ["primarycontactid", "parentaccountid", "originatingleadid"] }
        };

        var schemaValidator = new Mock<ISchemaValidator>();
        schemaValidator
            .Setup(v => v.LoadTargetFieldMetadataAsync(
                It.IsAny<IEnumerable<string>>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FieldMetadataCollection(new Dictionary<string, Dictionary<string, FieldValidity>>()));
        schemaValidator
            .Setup(v => v.DetectMissingColumns(It.IsAny<MigrationData>(), It.IsAny<FieldMetadataCollection>()))
            .Returns(new SchemaMismatchResult(new Dictionary<string, List<string>>()));
        schemaValidator
            .Setup(v => v.ShouldIncludeField(
                It.IsAny<string>(), It.IsAny<ImportMode>(),
                It.IsAny<IReadOnlyDictionary<string, FieldValidity>?>(), out It.Ref<string?>.IsAny))
            .Returns(true);

        var executor = _fake.CreateExecutor(_batchesAtOnce);
        var prober = new BulkOperationProber(executor);
        var importer = new TieredImporter(
            _fake.Pool.Object, executor, Mock.Of<ICmtDataReader>(), Mock.Of<IDependencyGraphBuilder>(),
            Mock.Of<IExecutionPlanBuilder>(), schemaValidator.Object,
            new DeferredFieldProcessor(_fake.Pool.Object, prober), new RelationshipProcessor(_fake.Pool.Object), prober,
            recordFilters: filters, pluginStepManager: Mock.Of<IPluginStepManager>());

        return await importer.ImportAsync(data, plan,
            new ImportOptions { Mode = _mode, ContinueOnError = continueOnError, MaxParallelEntities = _tablesAtOnce, ErrorCallback = _errorCallback }, _reporter ?? _progress.Object);
    }
}
