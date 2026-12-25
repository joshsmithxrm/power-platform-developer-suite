using System.Net;
using System.Net.Http;
using System.ServiceModel;
using System.ServiceModel.Security;
using FluentAssertions;
using Microsoft.Identity.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Moq;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Resilience;
using PPDS.Dataverse.Security;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Dataverse.Tests.BulkOperations;

/// <summary>
/// One refused record does not keep the others of its batch from being written, and no record is written twice (#2356).
/// </summary>
/// <remarks>Seven records in batches of three make three batches: [0,1,2] [3,4,5] [6].</remarks>
[Trait("Category", "Unit")]
public class BulkOperationExecutorRefusedBatchTests
{
    private const string Table = "account";
    private const int SqlError = unchecked((int)0x80044150);

    public enum Operation { Create, Update, Upsert }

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
    public async Task RefusedRecords_AreTheOnlyOnesThatFail(Operation operation, bool parallel)
    {
        var fake = Fake(parallel, "r1", "r5");

        var result = await RunAsync(fake, operation, parallel);

        result.SuccessCount.Should().Be(5);
        result.FailureCount.Should().Be(2);
        result.NotAttemptedCount.Should().Be(0);
        result.IsSuccess.Should().BeFalse();
        result.Errors.Select(e => (e.Index, e.RecordId, e.Message)).Should().Equal(
            (1, IdFor(1), "Simulated failure of r1"), (5, IdFor(5), "Simulated failure of r5"));
        result.Errors.Should().OnlyContain(e => !e.IsUnconfirmed);
        fake.WrittenNames.Should().BeEquivalentTo(["r0", "r2", "r3", "r4", "r6"], "each other record is written exactly once");
        result.CreatedIds?.Count.Should().Be(operation == Operation.Create ? 5 : null);
        result.CreatedCount.Should().Be(operation == Operation.Upsert ? 5 : null);
        result.UpdatedCount.Should().Be(operation == Operation.Upsert ? 0 : null);

        // Two refused batches cost one more request each, and the kind of table is read once at a time.
        fake.Requests.OfType<ExecuteMultipleRequest>().Should().HaveCount(2);
        fake.Requests.OfType<RetrieveEntityRequest>().Count().Should().BeInRange(1, parallel ? 2 : 1);
    }

    public static TheoryData<Operation, string> TextsThatSoundLikeASignIn()
    {
        var data = new TheoryData<Operation, string>();
        foreach (var operation in Enum.GetValues<Operation>())
        {
            data.Add(operation, "The contract of this account has expired");
            data.Add(operation, "The token field is not valid");
            data.Add(operation, "The credential has expired: AADSTS70043, authentication and authorization failed");
        }

        return data;
    }

    /// <summary>A plug-in can refuse a record with any text. It says nothing about the caller's sign-in (#2380).</summary>
    [Theory]
    [MemberData(nameof(TextsThatSoundLikeASignIn))]
    public async Task RecordRefusedWithATextAboutSigningIn_IsTheOnlyOneThatFails(Operation operation, string text)
    {
        var fake = Fake(false, "r1");
        fake.RefusalText = text;

        var result = await RunAsync(fake, operation);

        result.SuccessCount.Should().Be(6);
        result.Errors.Select(e => (e.Index, e.RecordId, e.Message)).Should().Equal((1, IdFor(1), text));
        fake.WrittenNames.Should().BeEquivalentTo(["r0", "r2", "r3", "r4", "r5", "r6"]);
        fake.Requests.Count(r => r is CreateMultipleRequest or UpdateMultipleRequest or UpsertMultipleRequest).Should().Be(3, "no batch is sent again as it was");
        fake.Pool.Verify(pool => pool.RecordAuthFailure(), Times.Never);
        fake.Pool.Verify(pool => pool.InvalidateSeed(It.IsAny<string>()), Times.Never);
    }

    public static TheoryData<Operation, string?, bool> TablesThatCanKeepAPartOfABatch()
    {
        var data = new TheoryData<Operation, string?, bool>();
        foreach (var operation in Enum.GetValues<Operation>())
        {
            data.Add(operation, "Elastic", false);
            data.Add(operation, "Virtual", false);
            data.Add(operation, null, false); // the kind of table cannot be read
            data.Add(operation, "Standard", true); // the caller says that it is elastic
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(TablesThatCanKeepAPartOfABatch))]
    public async Task SignInFaultAfterAPartWasWritten_IsUnconfirmedAndNotSentAgain(Operation operation, string? tableType, bool elasticTable)
    {
        // Of the first batch r0 is written, then the server refuses the request with a sign-in code.
        var fake = Fake(false);
        fake.TableType = tableType;
        fake.BeforeAnswer = (_, attempt) =>
        {
            if (attempt > 1) return Task.CompletedTask;
            fake.WrittenNames.Enqueue("r0");
            throw Fault("The ticket has expired", unchecked((int)0x8004A101));
        };

        var result = await RunAsync(fake, operation, options: new BulkOperationOptions { BatchSize = 3, ElasticTable = elasticTable });

        fake.WrittenNames.Should().BeEquivalentTo(["r0", "r3", "r4", "r5", "r6"], "r0 is written once");
        (result.SuccessCount, result.FailureCount).Should().Be((4, 3));
        result.Errors.Select(e => (e.Index, e.IsUnconfirmed)).Should().Equal((0, true), (1, true), (2, true));
        result.Errors.Should().OnlyContain(e => e.Message.Contains("The ticket has expired"));
    }

    [Theory]
    [InlineData("Elastic")]
    [InlineData("Virtual")]
    [InlineData(null)]
    public async Task RequestTurnedAwayBeforeItRan_IsRetriedOnEveryTable(string? tableType)
    {
        foreach (var failure in new Exception[]
                 {
                     new MessageSecurityException("The HTTP request is unauthorized"),
                     new HttpRequestException("Failed", null, HttpStatusCode.Unauthorized),
                     new HttpRequestException("Failed", null, HttpStatusCode.Forbidden)
                 })
        {
            var fake = Fake(false);
            fake.TableType = tableType;
            fake.BeforeAnswer = (_, attempt) => attempt == 1 ? throw failure : Task.CompletedTask;

            var result = await RunAsync(fake, Operation.Create);

            result.SuccessCount.Should().Be(7);
            fake.WrittenNames.Should().OnlyHaveUniqueItems();
        }
    }

    public static TheoryData<Exception, bool> SignInFailures() => new()
    {
        { new MessageSecurityException("The HTTP request is unauthorized"), true },
        { Fault("The ticket is not valid", unchecked((int)0x8004A101)), true },
        { new HttpRequestException("Failed", null, HttpStatusCode.Unauthorized), true },
        { new HttpRequestException("Failed", null, HttpStatusCode.Forbidden), false },
        { new MsalUiRequiredException("invalid_grant", "AADSTS700082: The refresh token has expired.", new HttpRequestException("Failed")), true }
    };

    [Theory]
    [MemberData(nameof(SignInFailures))]
    public async Task FailedSignIn_IsRetriedOnAnotherConnection(Exception failure, bool signInAgain)
    {
        var fake = Fake(false);
        fake.BeforeAnswer = (_, attempt) => attempt == 1 ? throw failure : Task.CompletedTask;

        var result = await RunAsync(fake, Operation.Create);

        result.SuccessCount.Should().Be(7);
        result.FailureCount.Should().Be(0);
        fake.WrittenNames.Should().BeEquivalentTo(["r0", "r1", "r2", "r3", "r4", "r5", "r6"], "each record is written once");
        fake.Pool.Verify(pool => pool.RecordAuthFailure(), Times.Once);
        fake.Pool.Verify(pool => pool.InvalidateSeed("fake"), signInAgain ? Times.Once : Times.Never);
    }

    [Theory]
    [MemberData(nameof(SignInFailures))]
    public async Task SignInThatKeepsFailing_StopsTheRun(Exception failure, bool signInAgain)
    {
        // The first batch is written; from then on the sign-in fails for writes.
        var fake = Fake(false);
        fake.BeforeAnswer = (request, attempt) => attempt > 1 && request is CreateMultipleRequest ? throw failure : Task.CompletedTask;

        var thrown = await FluentActions.Awaiting(() => RunAsync(fake, Operation.Create)).Should().ThrowAsync<DataverseConnectionException>();

        thrown.Which.InnerException.Should().BeOfType<DataverseAuthenticationException>().Which.RequiresReauthentication.Should().Be(signInAgain);
        fake.Requests.OfType<CreateMultipleRequest>().Should().HaveCount(4, "the second batch is tried three times and the third is not sent");
        fake.WrittenNames.Should().BeEquivalentTo(["r0", "r1", "r2"]);
    }

    [Fact]
    public async Task SignInThatTheUserCancels_IsNotAskedForAgain()
    {
        var fake = Fake(false);
        fake.BeforeAnswer = (_, _) => throw new MsalClientException(MsalError.AuthenticationCanceledError, "User canceled authentication.");

        await FluentActions.Awaiting(() => RunAsync(fake, Operation.Create)).Should().ThrowAsync<DataverseConnectionException>();

        fake.Requests.OfType<CreateMultipleRequest>().Should().ContainSingle();
        fake.Pool.Verify(pool => pool.InvalidateSeed(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task SignInServiceThatDoesNotAnswer_IsTriedAgainAndThenStopsTheRun()
    {
        var fake = Fake(false);
        fake.BeforeAnswer = (_, _) => throw new MsalServiceException("service_not_available", "Down", 503) { IsRetryable = true };

        var thrown = await FluentActions.Awaiting(() => RunAsync(fake, Operation.Create)).Should().ThrowAsync<DataverseConnectionException>();

        thrown.Which.Message.Should().Contain("Connection failure after 3 attempts").And.Contain("the sign-in service did not answer or is busy");
        thrown.Which.PartialResult!.NotAttemptedCount.Should().Be(7);
        fake.Requests.OfType<CreateMultipleRequest>().Should().HaveCount(3);
        fake.WrittenNames.Should().BeEmpty();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task RunThatALostSignInStops_SaysWhatWasDone(int parallelism)
    {
        // Three batches: one is written, and the sign-in is lost for the others.
        var fake = new FakeBulkDataverse(parallelism);
        fake.BeforeAnswer = (request, _) => request is CreateMultipleRequest create && create.Targets.Entities.All(e => (string)e["name"] != "r0")
            ? throw new MsalUiRequiredException("invalid_grant", "AADSTS700082: The refresh token has expired.")
            : Task.CompletedTask;
        var records = Enumerable.Range(0, 7).Select(i => new Entity("account") { ["name"] = $"r{i}" }).ToList();

        var thrown = await FluentActions.Awaiting(() => fake.CreateExecutor(parallelism).CreateMultipleAsync(
            "account", records, new BulkOperationOptions { BatchSize = 3, MaxParallelBatches = parallelism, ContinueOnError = true }))
            .Should().ThrowAsync<DataverseConnectionException>();

        var done = thrown.Which.PartialResult!;
        (done.SuccessCount, done.FailureCount, done.NotAttemptedCount).Should().Be((fake.WrittenNames.Count, 0, 7 - fake.WrittenNames.Count));
        if (parallelism == 1) done.SuccessCount.Should().Be(3);
    }

    [Theory]
    [InlineData(false)] // it loses the sign-in too, only later
    [InlineData(true)] // Dataverse answers it
    public async Task BatchUnderWayWhenAnotherLosesTheSignIn_IsNotTakenForCancelled(bool answered)
    {
        var bothSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = 0;
        var fake = new FakeBulkDataverse(2) { BreaksOffOnCancel = true };
        fake.BeforeAnswer = async (request, _) =>
        {
            if (Interlocked.Increment(ref sent) == 2) bothSent.SetResult();
            await bothSent.Task;
            if (((CreateMultipleRequest)request).Targets.Entities.Any(e => (string)e["name"] == "r0"))
            {
                // Long enough for the other batch to give up.
                await Task.Delay(150);
                if (answered) return;
            }
            throw new MsalUiRequiredException("invalid_grant", "AADSTS700082: The refresh token has expired.");
        };
        var records = Enumerable.Range(0, 8).Select(i => new Entity("account") { ["name"] = $"r{i}" }).ToList();

        var thrown = await FluentActions.Awaiting(() => fake.CreateExecutor(2).CreateMultipleAsync(
            "account", records, new BulkOperationOptions { BatchSize = 2, MaxParallelBatches = 2, ContinueOnError = true }))
            .Should().ThrowAsync<DataverseConnectionException>();

        var done = thrown.Which.PartialResult!;
        done.WasCancelled.Should().BeFalse();
        (done.SuccessCount, done.FailureCount, done.NotAttemptedCount).Should().Be(answered ? (2, 0, 6) : (0, 0, 8));
        fake.WrittenNames.Should().BeEquivalentTo(answered ? ["r0", "r1"] : Array.Empty<string>());
    }

    [Fact]
    public async Task SignInLostBeforeTheCallerCancels_IsAnErrorAndNotACancelledRun()
    {
        using var caller = new CancellationTokenSource();
        var underWay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeBulkDataverse(2) { BreaksOffOnCancel = true };
        fake.BeforeAnswer = async (request, _) =>
        {
            if (((CreateMultipleRequest)request).Targets.Entities.Any(e => (string)e["name"] == "r0"))
            {
                underWay.TrySetResult();
                // Long enough for the other batch to give up.
                await Task.Delay(150);
                await caller.CancelAsync();
                return;
            }
            await underWay.Task;
            throw new MsalUiRequiredException("invalid_grant", "AADSTS700082: The refresh token has expired.");
        };
        var records = Enumerable.Range(0, 8).Select(i => new Entity("account") { ["name"] = $"r{i}" }).ToList();

        var thrown = await FluentActions.Awaiting(() => fake.CreateExecutor(2).CreateMultipleAsync("account", records,
            new BulkOperationOptions { BatchSize = 2, MaxParallelBatches = 2, ContinueOnError = true }, cancellationToken: caller.Token))
            .Should().ThrowAsync<DataverseConnectionException>();

        var done = thrown.Which.PartialResult!;
        (done.SuccessCount, done.Errors.Count(e => e.IsUnconfirmed), done.NotAttemptedCount).Should().Be((0, 2, 6));
    }

    [Fact]
    public async Task BatchThatMayHaveRunAndWaitsWhenAnotherLosesTheSignIn_IsUnconfirmed()
    {
        const int deadlock = -2147204784;
        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeBulkDataverse(2);
        fake.BeforeAnswer = async (request, _) =>
        {
            if (((CreateMultipleRequest)request).Targets.Entities.Any(e => (string)e["name"] == "r0"))
            {
                refused.TrySetResult();
                throw Fault("Transaction was deadlocked", deadlock);
            }
            await refused.Task;
            throw new MsalUiRequiredException("invalid_grant", "AADSTS700082: The refresh token has expired.");
        };
        var records = Enumerable.Range(0, 4).Select(i => new Entity("account") { ["name"] = $"r{i}" }).ToList();

        var thrown = await FluentActions.Awaiting(() => fake.CreateExecutor(2).CreateMultipleAsync(
            "account", records, new BulkOperationOptions { BatchSize = 2, MaxParallelBatches = 2, ContinueOnError = true }))
            .Should().ThrowAsync<DataverseConnectionException>();

        var done = thrown.Which.PartialResult!;
        done.Errors.Select(e => (e.Index, e.IsUnconfirmed)).Should().Equal((0, true), (1, true));
        (done.NotAttemptedCount, done.WasCancelled).Should().Be((2, false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BatchThatMayHaveRunBeforeTheSignInWasLost_IsUnconfirmed(bool serviceDown)
    {
        const int deadlock = -2147204784;
        var fake = Fake(false);
        fake.BeforeAnswer = (_, attempt) => attempt == 1
            ? throw Fault("Transaction was deadlocked", deadlock)
            : throw (serviceDown
                ? new MsalServiceException("service_not_available", "Down", 503) { IsRetryable = true }
                : new MsalUiRequiredException("invalid_grant", "The refresh token has expired."));

        var result = await fake.CreateExecutor().CreateMultipleAsync("account", [new Entity("account") { ["name"] = "r0" }]);

        result.Errors.Should().ContainSingle().Which.IsUnconfirmed.Should().BeTrue();
        result.NotAttemptedCount.Should().Be(0);
    }

    [Theory]
    [InlineData(Operation.Create)]
    [InlineData(Operation.Update)]
    [InlineData(Operation.Upsert)]
    public async Task ContinueOnErrorOff_SendsNothingAgain(Operation operation)
    {
        var fake = Fake(false, "r1");

        var result = await RunAsync(fake, operation, options: new BulkOperationOptions { BatchSize = 3, ContinueOnError = false });

        result.Errors.Select(e => e.Index).Should().Equal(0, 1, 2);
        fake.Requests.OfType<ExecuteMultipleRequest>().Should().BeEmpty();
        fake.WrittenNames.Should().NotContain(["r0", "r1", "r2"]);
    }

    [Theory]
    [InlineData("Elastic", false)]
    [InlineData("Virtual", false)]
    [InlineData(null, false)] // cannot be read
    [InlineData("Standard", true)] // the caller says that the table is elastic
    public async Task BatchThatMayBePartlyWritten_IsNotSentAgain(string? tableType, bool elasticTable)
    {
        var fake = Fake(false, "r1");
        fake.TableType = tableType;

        var result = await RunAsync(fake, Operation.Create, options: new BulkOperationOptions { BatchSize = 3, ElasticTable = elasticTable });

        fake.Requests.OfType<ExecuteMultipleRequest>().Should().BeEmpty();
        result.Errors.Select(e => e.Index).Should().Equal(0, 1, 2);
    }

    [Theory]
    [InlineData(Operation.Create)]
    [InlineData(Operation.Update)]
    [InlineData(Operation.Upsert)]
    public async Task SingleWritesWithoutAnAnswer_AreUnconfirmedAndNotSentAThirdTime(Operation operation)
    {
        var fake = Fake(false, "r1");
        fake.BeforeAnswer = (request, _) => request is ExecuteMultipleRequest ? throw new TimeoutException("Answer lost") : Task.CompletedTask;

        var result = await RunAsync(fake, operation);

        fake.Requests.OfType<ExecuteMultipleRequest>().Should().ContainSingle();
        result.SuccessCount.Should().Be(4);
        result.Errors.Select(e => e.Index).Should().Equal(0, 1, 2);
        result.Errors.Should().OnlyContain(e => e.IsUnconfirmed);
    }

    public static TheoryData<Operation, string, int> WholeRequestFaults()
    {
        var data = new TheoryData<Operation, string, int>();
        foreach (var operation in Enum.GetValues<Operation>())
        {
            data.Add(operation, "SQL error 1205: deadlock victim", SqlError);  // read as a deadlock
            data.Add(operation, "The token has expired", 7);                  // read as a sign-in failure
            data.Add(operation, "Could not find stored procedure", SqlError);  // read as bulk infrastructure not yet created
            data.Add(operation, "Unexpected error", 7);
            data.Add(operation, "The ticket has expired", unchecked((int)0x8004A101));
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(WholeRequestFaults))]
    public async Task SingleWritesThatFailAsAWhole_AreUnconfirmedAndNotSentAgain(Operation operation, string message, int code)
    {
        // r0 is written, then the server faults the whole request.
        var fake = Fake(false, "r1");
        fake.FaultInsideExecuteMultiple = _ => Fault(message, code);

        var result = await RunAsync(fake, operation);

        fake.Requests.OfType<ExecuteMultipleRequest>().Should().ContainSingle();
        fake.WrittenNames.Should().BeEquivalentTo(["r0", "r3", "r4", "r5", "r6"], "r0 is written once");
        result.SuccessCount.Should().Be(4);
        result.FailureCount.Should().Be(3);
        result.Errors.Select(e => e.Index).Should().Equal(0, 1, 2);
        result.Errors.Should().OnlyContain(e => e.IsUnconfirmed && e.Message.Contains(message));
    }

    [Fact]
    public async Task ThrottledSingleWrites_AreSentAgain()
    {
        var fake = Fake(false, "r1");
        var throttled = 0;
        fake.BeforeAnswer = (request, _) => request is ExecuteMultipleRequest && Interlocked.Increment(ref throttled) == 1
            ? throw Fault("Number of requests exceeded the limit", -2147015902)
            : Task.CompletedTask;

        var result = await RunAsync(fake, Operation.Create);

        fake.Requests.OfType<ExecuteMultipleRequest>().Should().HaveCount(2);
        fake.WrittenNames.Should().BeEquivalentTo(["r0", "r2", "r3", "r4", "r5", "r6"]);
        result.Errors.Should().ContainSingle().Which.Index.Should().Be(1);
    }

    [Fact]
    public async Task BatchWithoutAnAnswer_IsNotSentAgain()
    {
        var fake = Fake(false);
        fake.BeforeAnswer = (request, attempt) => attempt == 1 ? throw new TimeoutException("Answer lost") : Task.CompletedTask;

        var result = await RunAsync(fake, Operation.Create);

        fake.Requests.Should().HaveCount(3).And.AllBeOfType<CreateMultipleRequest>();
        result.Errors.Select(e => e.Index).Should().Equal(0, 1, 2);
        result.Errors.Should().OnlyContain(e => e.IsUnconfirmed);
    }

    [Fact]
    public async Task OnlyRecordOfABatch_OwnsItsError()
    {
        var fake = Fake(false, "r6");

        var result = await RunAsync(fake, Operation.Update);

        fake.Requests.Should().HaveCount(3).And.AllBeOfType<UpdateMultipleRequest>();
        result.Errors.Should().ContainSingle().Which.Index.Should().Be(6);
    }

    [Fact]
    public async Task SingleWrites_KeepTheOptionsAndTheRecords()
    {
        var fake = Fake(false, "r1");

        await RunAsync(fake, Operation.Upsert, options: new BulkOperationOptions
        {
            BatchSize = 3, BypassCustomLogic = CustomLogicBypass.All, BypassPowerAutomateFlows = true, SuppressDuplicateDetection = true, Tag = "t"
        });

        var writes = fake.Requests.OfType<ExecuteMultipleRequest>().Single().Requests;
        writes.Select(w => ((UpsertRequest)w).Target.Id).Should().Equal(IdFor(0), IdFor(1), IdFor(2));
        foreach (var write in writes)
        {
            write.Parameters["BypassBusinessLogicExecution"].Should().Be("CustomSync,CustomAsync");
            write.Parameters["SuppressCallbackRegistrationExpanderJob"].Should().Be(true);
            write.Parameters["SuppressDuplicateDetection"].Should().Be(true);
            write.Parameters["tag"].Should().Be("t");
        }
    }

    /// <summary>
    /// Without ContinueOnError the refused batch is not sent again, so each of its errors says that it is shared (#1708). A
    /// record is pointed at only when the error contains its ID or that of its lookup.
    /// </summary>
    [Theory]
    [InlineData("Standard", true)]
    [InlineData("Elastic", false)]
    [InlineData(null, false)]
    public async Task ErrorsOfARefusedBatch_SayThatTheyAreShared(string? tableType, bool nothingWritten)
    {
        var missing = Guid.NewGuid();
        var records = Records(6);
        records[4]["parentaccountid"] = new EntityReference(Table, missing);
        records[5]["parentaccountid"] = new EntityReference(Table, Guid.NewGuid());
        var fake = Fake(parallel: false, "r4");
        fake.TableType = tableType;
        fake.RefusalText = $"account With Id = {missing} Does Not Exist";

        var result = await fake.CreateExecutor(maxParallelBatches: 1)
            .CreateMultipleAsync(Table, records, new BulkOperationOptions { BatchSize = 3, ContinueOnError = false, MaxParallelBatches = 1 });

        fake.WrittenNames.Should().BeEquivalentTo(["r0", "r1", "r2"]);
        fake.Requests.Last().Should().BeOfType<RetrieveEntityRequest>("reading it before the last batch would hold back the stop");
        result.Errors.Select(e => (e.Index, e.RefusedBatch)).Should().Equal(
            (3, new RefusedBatch(3, nothingWritten, HasIdInError: false)),
            (4, new RefusedBatch(3, nothingWritten, HasIdInError: true)),
            (5, new RefusedBatch(3, nothingWritten, HasIdInError: false)));
    }

    [Fact]
    public async Task ErrorOfABatchWithOneRecord_IsItsOwn()
    {
        var fake = Fake(parallel: false, "r1");

        var result = await RunAsync(fake, Operation.Update, options: new BulkOperationOptions { BatchSize = 1, ContinueOnError = false });

        result.Errors.Should().ContainSingle().Which.RefusedBatch.Should().BeNull();
    }

    [Fact]
    public async Task ErrorOfASingleWrite_PointsOnlyAtItsOwnRecord()
    {
        // r1 is missing. r2 looks it up, so its own write fails with the same text, and r0 looks it up but is accepted.
        var records = Records(3);
        var text = $"Entity 'account' With Id = {IdFor(1)} Does Not Exist";
        records[0]["parentaccountid"] = new EntityReference(Table, IdFor(1));
        records[2]["parentaccountid"] = new EntityReference(Table, IdFor(1));
        var fake = Fake(false, "r1");
        fake.SingleWriteFault = record => record.Id == IdFor(0) ? null : new OrganizationServiceFault { ErrorCode = 7, Message = text };

        var result = await fake.CreateExecutor().UpdateMultipleAsync(Table, records);

        result.SuccessCount.Should().Be(1);
        result.Errors.Select(e => (e.Index, e.ErrorCode, e.Message)).Should().Equal((1, 7, text), (2, 7, text));
        result.Errors[0].Diagnostics.Should().BeNull();
        var diagnostic = result.Errors[1].Diagnostics.Should().ContainSingle().Which;
        (diagnostic.RecordId, diagnostic.RecordIndex, diagnostic.Pattern).Should().Be((IdFor(2), 2, "MISSING_REFERENCE"));
    }

    private static FaultException<OrganizationServiceFault> Fault(string message, int code)
    {
        var fault = new OrganizationServiceFault { ErrorCode = code, Message = message };
        if (code == -2147015902) fault.ErrorDetails["Retry-After"] = TimeSpan.FromMilliseconds(1);
        return new FaultException<OrganizationServiceFault>(fault, new FaultReason(message));
    }

    /// <summary>A table such as team has no bulk message. Its records are written one at a time instead (#2606).</summary>
    [Theory]
    [InlineData(Operation.Create, true)]
    [InlineData(Operation.Update, true)]
    [InlineData(Operation.Upsert, true)]
    [InlineData(Operation.Create, false)]
    [InlineData(Operation.Update, false)]
    [InlineData(Operation.Upsert, false)]
    public async Task TableWithoutBulkMessage_ItsRecordsAreWrittenOneAtATime(Operation operation, bool continueOnError)
    {
        var fake = Fake(false, "r4");
        fake.NoBulkMessageText = "UpsertMultiple is not enabled on the entity account";

        var result = await RunAsync(fake, operation, options: new BulkOperationOptions
        {
            BatchSize = 3, ContinueOnError = continueOnError, SingleWritesWithoutBulkMessage = true
        });

        result.Errors.Select(e => (e.Index, e.IsUnconfirmed)).Should().Equal((4, false));
        fake.WrittenNames.Should().Equal(continueOnError ? ["r0", "r1", "r2", "r3", "r5", "r6"] : ["r0", "r1", "r2", "r3"]);
        (result.SuccessCount, result.FailureCount, result.NotAttemptedCount).Should().Be(continueOnError ? (6, 1, 0) : (4, 1, 2));
        fake.Requests.Count(r => r is CreateMultipleRequest or UpdateMultipleRequest or UpsertMultipleRequest)
            .Should().Be(1, "the table is not asked again");
    }

    [Fact]
    public async Task TableWithoutBulkMessage_WithoutTheOption_IsReportedAsRefused()
    {
        var fake = Fake(false);
        fake.NoBulkMessageText = "UpsertMultiple is not enabled on the entity account";

        var result = await RunAsync(fake, Operation.Upsert, options: new BulkOperationOptions { BatchSize = 3, ContinueOnError = false });

        (result.SuccessCount, result.FailureCount, result.NotAttemptedCount).Should().Be((0, 3, 4));
        fake.WrittenNames.Should().BeEmpty();
    }

    private static FakeBulkDataverse Fake(bool parallel, params string[] failing)
    {
        var fake = new FakeBulkDataverse(parallelism: parallel ? 4 : 1);
        fake.FailingNames.UnionWith(failing);
        return fake;
    }

    private static Task<BulkOperationResult> RunAsync(
        FakeBulkDataverse fake, Operation operation, bool parallel = false, BulkOperationOptions? options = null)
    {
        var parallelBatches = parallel ? 4 : 1;
        options ??= new BulkOperationOptions { BatchSize = 3 };
        options.MaxParallelBatches = parallelBatches;
        var executor = fake.CreateExecutor(maxParallelBatches: parallelBatches);
        return operation switch
        {
            Operation.Create => executor.CreateMultipleAsync(Table, Records(7), options),
            Operation.Update => executor.UpdateMultipleAsync(Table, Records(7), options),
            _ => executor.UpsertMultipleAsync(Table, Records(7), options)
        };
    }

    private static List<Entity> Records(int count) =>
        Enumerable.Range(0, count).Select(i => new Entity(Table, IdFor(i)) { ["name"] = $"r{i}" }).ToList();

    private static Guid IdFor(int position) => new(position + 1, 0, 0, new byte[8]);
}
