using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Identity.Client;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Data;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Cli.Tests.Services.Data;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Models;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Data;

/// <summary>
/// <c>data delete</c> and <c>data update</c> through the real bulk executor against a fake that answers as Dataverse
/// does (#1944): confirmed successes, definite failures, unconfirmed writes and unexecuted records together give
/// the number of records given; and a run that goes one batch at a time and is cancelled with records left unanswered
/// is reported as a cancellation (exit 2) with its counts so far, in text and in JSON, while a run whose every record
/// was answered before the cancellation arrived is reported as complete.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class DeleteUpdateNotAttemptedOutputTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ppds-notattempted-" + Guid.NewGuid().ToString("N"));
    private FakeBulkDataverse _fake = new();
    private int _parallelism = 1;
    private readonly Mock<IDataQueryService> _query = new();

    public DeleteUpdateNotAttemptedOutputTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort clean-up of this test's uniquely named temporary folder.
        }
    }

    [Fact]
    public async Task Delete_ByDefault_FaultInTheMiddle_Json_AccountsForEveryRecord()
    {
        var ids = Ids(5);
        _fake.FailingIds.Add(ids[2]);

        var (exit, stdout, _) = await RunDeleteAsync(ids, json: true, "--batch-size", "5");

        Assert.Equal(ExitCodes.PartialSuccess, exit);
        using var output = JsonDocument.Parse(stdout);
        var root = output.RootElement;
        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.Equal(2, root.GetProperty("data").GetProperty("deletedCount").GetInt32());
        Assert.Equal(1, root.GetProperty("data").GetProperty("failedCount").GetInt32());
        Assert.Equal(2, root.GetProperty("data").GetProperty("notAttemptedCount").GetInt32());
        Assert.Equal(ids.Count,
            root.GetProperty("data").GetProperty("deletedCount").GetInt32() + root.GetProperty("data").GetProperty("failedCount").GetInt32() + root.GetProperty("data").GetProperty("notAttemptedCount").GetInt32());
        Assert.Equal([ids[0], ids[1]], _fake.DeletedIds.ToList());
    }

    [Fact]
    public async Task Delete_ByDefault_FirstDeleteFaults_Text_PrintsTheNotAttemptedLine()
    {
        var ids = Ids(5);
        _fake.FailingIds.Add(ids[0]);

        var (exit, _, stderr) = await RunDeleteAsync(ids, json: false, "--batch-size", "5");

        Assert.Equal(ExitCodes.PartialSuccess, exit);
        Assert.Contains("Deleted: 0", stderr);
        Assert.Contains("Failed: 1", stderr);
        Assert.Contains("Not attempted: 4", stderr);
        Assert.DoesNotContain("Unconfirmed", stderr);
    }

    [Fact]
    public async Task Delete_AllAnswered_Text_HasNoNotAttemptedLine_AndJsonSaysZero()
    {
        var ids = Ids(3);

        var (textExit, _, stderr) = await RunDeleteAsync(ids, json: false);
        var (jsonExit, stdout, _) = await RunDeleteAsync(ids, json: true);

        Assert.Equal(ExitCodes.Success, textExit);
        Assert.DoesNotContain("Not attempted", stderr);
        Assert.DoesNotContain("Unconfirmed", stderr);
        Assert.Equal(ExitCodes.Success, jsonExit);
        using var output = JsonDocument.Parse(stdout);
        Assert.Equal(0, output.RootElement.GetProperty("data").GetProperty("notAttemptedCount").GetInt32());
    }

    [Fact]
    public async Task Delete_CancelledDuringTheSecondBatch_OneBatchAtATime_ReportsACancellation()
    {
        using var cts = new CancellationTokenSource();
        CancelOnAttempt(2, cts);

        var (exit, _, stderr) = await RunDeleteAsync(Ids(6), json: false, cts.Token, "--batch-size", "2");

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Contains("Delete cancelled.", stderr);
        Assert.DoesNotContain("Delete complete", stderr);
        // The counts so far are kept: the first batch was deleted, the other two were never answered.
        Assert.Contains("Deleted: 2", stderr);
        Assert.Contains("Unconfirmed: 2", stderr);
        Assert.Contains("Not attempted: 2", stderr);
        Assert.Equal(2, _fake.DeletedIds.Count);
    }

    [Fact]
    public async Task Delete_CancelledDuringTheSecondBatch_Json_WritesTheResultWithTheCounts()
    {
        using var cts = new CancellationTokenSource();
        CancelOnAttempt(2, cts);

        var (exit, stdout, _) = await RunDeleteAsync(Ids(6), json: true, cts.Token, "--batch-size", "2");

        Assert.Equal(ExitCodes.Failure, exit);
        using var output = JsonDocument.Parse(stdout);
        var root = output.RootElement;
        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.True(root.GetProperty("data").GetProperty("cancelled").GetBoolean());
        Assert.Equal(2, root.GetProperty("data").GetProperty("deletedCount").GetInt32());
        Assert.Equal(0, root.GetProperty("data").GetProperty("failedCount").GetInt32());
        Assert.Equal(2, root.GetProperty("data").GetProperty("notAttemptedCount").GetInt32());
        Assert.Equal(2, root.GetProperty("data").GetProperty("unconfirmedCount").GetInt32());
        Assert.All(root.GetProperty("data").GetProperty("errors").EnumerateArray(), e => Assert.True(e.GetProperty("isUnconfirmed").GetBoolean()));
    }

    [Fact]
    public async Task Delete_CancelledWhileTheLastBatchIsAnswered_IsReportedAsComplete()
    {
        // The cancellation arrives while the third and last batch is being answered; the answer still comes back, so
        // every record was answered and the run finished.
        using var cts = new CancellationTokenSource();
        _fake.BeforeAnswer = (_, n) =>
        {
            if (n == 3)
            {
                cts.Cancel();
            }

            return Task.CompletedTask;
        };

        var (exit, _, stderr) = await RunDeleteAsync(Ids(6), json: false, cts.Token, "--batch-size", "2");

        Assert.True(cts.IsCancellationRequested);
        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("Delete complete", stderr);
        Assert.DoesNotContain("Delete cancelled.", stderr);
        Assert.Contains("Deleted: 6", stderr);
        Assert.Equal(6, _fake.DeletedIds.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_FaultLeavesRecordsUnanswered_ThenCancelAfterTheLastAnswer_IsNotReportedAsCancelled(bool json)
    {
        // The only batch stops at its fault, leaving two records unanswered; the cancellation arrives while that answer
        // is on its way back, after the last batch was sent. The run was not cut short by the cancellation: it is
        // reported as complete with the no-answer records (exit 1), not as cancelled (exit 2).
        var ids = Ids(3);
        _fake.FailingIds.Add(ids[0]);
        using var cts = new CancellationTokenSource();
        _fake.BeforeAnswer = (_, _) =>
        {
            cts.Cancel();
            return Task.CompletedTask;
        };

        var (exit, stdout, stderr) = await RunDeleteAsync(ids, json, cts.Token, "--batch-size", "5");

        Assert.True(cts.IsCancellationRequested);
        Assert.Equal(ExitCodes.PartialSuccess, exit);
        if (json)
        {
            using var output = JsonDocument.Parse(stdout);
            Assert.False(output.RootElement.GetProperty("data").GetProperty("cancelled").GetBoolean());
            Assert.Equal(2, output.RootElement.GetProperty("data").GetProperty("notAttemptedCount").GetInt32());
        }
        else
        {
            Assert.Contains("Delete complete", stderr);
            Assert.DoesNotContain("Delete cancelled.", stderr);
            Assert.Contains("Not attempted: 2", stderr);
        }
    }

    [Fact]
    public async Task Update_UnconfirmedRecords_AreReported_InJsonAndText()
    {
        // The second request times out without caller cancellation.
        var ids = Ids(4);
        _fake.BeforeAnswer = (request, _) =>
            request is Microsoft.Xrm.Sdk.Messages.UpdateMultipleRequest update && update.Targets.Entities.Any(e => e.Id == ids[2])
                ? Task.FromException(new TaskCanceledException("simulated request timeout"))
                : Task.CompletedTask;
        SetUpFilter(ids);

        var (jsonExit, stdout, _) = await RunUpdateAsync(json: true, CancellationToken.None, "--batch-size", "2");
        var (textExit, _, stderr) = await RunUpdateAsync(json: false, CancellationToken.None, "--batch-size", "2");

        Assert.Equal(ExitCodes.Incomplete, jsonExit);
        using var output = JsonDocument.Parse(stdout);
        Assert.Equal(2, output.RootElement.GetProperty("data").GetProperty("updatedCount").GetInt32());
        Assert.Equal(0, output.RootElement.GetProperty("data").GetProperty("failedCount").GetInt32());
        Assert.Equal(0, output.RootElement.GetProperty("data").GetProperty("notAttemptedCount").GetInt32());
        Assert.Equal(2, output.RootElement.GetProperty("data").GetProperty("unconfirmedCount").GetInt32());
        Assert.True(output.RootElement.GetProperty("data").GetProperty("errors")[0].GetProperty("isUnconfirmed").GetBoolean());
        Assert.Equal(ExitCodes.Incomplete, textExit);
        Assert.Contains("Unconfirmed: 2 (verify the target before retrying)", stderr);
    }

    [Fact]
    public async Task Update_TableWithoutBulkRequests_UpdatesEveryRecord()
    {
        _fake.NoBulkMessageText = "UpdateMultiple is not enabled on the entity team";
        SetUpFilter(Ids(4));

        var (exit, stdout, _) = await RunUpdateAsync(json: true, CancellationToken.None, "--batch-size", "2");

        Assert.Equal(ExitCodes.Success, exit);
        using var output = JsonDocument.Parse(stdout);
        Assert.Equal(4, output.RootElement.GetProperty("data").GetProperty("updatedCount").GetInt32());
        Assert.Equal(4, _fake.WrittenNames.Count);
    }

    [Fact]
    public async Task Update_CancelledDuringTheSecondBatch_OneBatchAtATime_ReportsACancellation()
    {
        using var cts = new CancellationTokenSource();
        CancelOnAttempt(2, cts);
        SetUpFilter(Ids(4));

        var (exit, _, stderr) = await RunUpdateAsync(json: false, cts.Token, "--batch-size", "2");

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Contains("Update cancelled.", stderr);
        Assert.DoesNotContain("Update complete", stderr);
        Assert.Contains("Updated: 2", stderr);
        Assert.Contains("Unconfirmed: 2", stderr);
    }

    [Fact]
    public async Task Update_CancelledDuringTheSecondBatch_Json_WritesTheResultWithTheCounts()
    {
        using var cts = new CancellationTokenSource();
        CancelOnAttempt(2, cts);
        SetUpFilter(Ids(4));

        var (exit, stdout, _) = await RunUpdateAsync(json: true, cts.Token, "--batch-size", "2");

        Assert.Equal(ExitCodes.Failure, exit);
        using var output = JsonDocument.Parse(stdout);
        var root = output.RootElement;
        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.True(root.GetProperty("data").GetProperty("cancelled").GetBoolean());
        Assert.Equal(2, root.GetProperty("data").GetProperty("updatedCount").GetInt32());
        Assert.Equal(0, root.GetProperty("data").GetProperty("notAttemptedCount").GetInt32());
        Assert.Equal(2, root.GetProperty("data").GetProperty("unconfirmedCount").GetInt32());
    }

    // The default run sends batches in parallel. One batch was answered, two were under way and two were never sent (#2404).
    [Theory]
    [InlineData("delete", false)]
    [InlineData("delete", true)]
    [InlineData("update", false)]
    [InlineData("update", true)]
    public async Task CancelledParallelRun_AccountsForEveryRecord(string command, bool json)
    {
        _parallelism = 2;
        _fake = new FakeBulkDataverse(_parallelism);
        using var cts = new CancellationTokenSource();
        _fake.CancelWithTwoBatchesUnderWay(cts);
        SetUpFilter(Ids(10));

        var (exit, stdout, stderr) = command == "delete"
            ? await RunDeleteAsync(Ids(10), json, cts.Token, "--batch-size", "2")
            : await RunUpdateAsync(json, cts.Token, "--batch-size", "2");

        Assert.Equal(ExitCodes.Failure, exit);
        if (json)
        {
            using var output = JsonDocument.Parse(stdout);
            var root = output.RootElement;
            Assert.True(root.GetProperty("data").GetProperty("cancelled").GetBoolean());
            Assert.False(root.GetProperty("success").GetBoolean());
            Assert.Equal([2, 0, 4, 4], new[] { command + "dCount", "failedCount", "unconfirmedCount", "notAttemptedCount" }
                .Select(name => root.GetProperty("data").GetProperty(name).GetInt32()));
        }
        else
        {
            Assert.Contains(command == "delete" ? "Delete cancelled." : "Update cancelled.", stderr);
            Assert.Contains(command == "delete" ? "Deleted: 2" : "Updated: 2", stderr);
            Assert.Contains("Unconfirmed: 4", stderr);
            Assert.Contains("Not attempted: 4", stderr);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_StopsAtTheFirstError_UnlessToldToContinue(bool continueOnError)
    {
        var ids = Ids(4);
        _fake.FailingIds.Add(ids[1]);
        string[] options = continueOnError ? ["--batch-size", "2", "--continue-on-error"] : ["--batch-size", "2"];

        var (exit, _, stderr) = await RunDeleteAsync(ids, json: false, options);

        Assert.Equal(ExitCodes.PartialSuccess, exit);
        Assert.Equal(continueOnError ? [ids[0], ids[2], ids[3]] : [ids[0]], _fake.DeletedIds.ToList());
        Assert.Equal(!continueOnError, stderr.Contains("Not attempted: 2"));
        Assert.Equal(!continueOnError, stderr.Contains("Stopped at the first error. Use --continue-on-error"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_StopsAtTheFirstError_UnlessToldToContinue(bool continueOnError)
    {
        SetUpFilter(Ids(4));
        _fake.FailingNames.Add("x"); // Every record gets this name, so the first batch fails
        string[] options = continueOnError ? ["--batch-size", "2", "--continue-on-error"] : ["--batch-size", "2"];

        var (exit, stdout, stderr) = await RunUpdateAsync(json: true, CancellationToken.None, options);
        var (_, _, text) = await RunUpdateAsync(json: false, CancellationToken.None, options);

        Assert.Equal(ExitCodes.PartialSuccess, exit);
        using var output = JsonDocument.Parse(stdout);
        Assert.Equal(continueOnError ? 4 : 2, output.RootElement.GetProperty("data").GetProperty("failedCount").GetInt32());
        Assert.Equal(continueOnError ? 0 : 2, output.RootElement.GetProperty("data").GetProperty("notAttemptedCount").GetInt32());
        Assert.DoesNotContain("Stopped at", stderr);
        Assert.Equal(!continueOnError, text.Contains("Stopped at the first error. Use --continue-on-error"));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public async Task ARunThatLosesItsSignIn_SaysWhatItDid(bool delete, bool json, bool secondBatchUnanswered)
    {
        var ids = Ids(6);
        SetUpFilter(ids);
        var writes = 0;
        _fake.BeforeAnswer = (request, _) => request is Microsoft.Xrm.Sdk.Messages.RetrieveEntityRequest ? Task.CompletedTask : ++writes switch
        {
            1 => Task.CompletedTask,
            2 when secondBatchUnanswered => throw new TaskCanceledException("simulated request timeout"),
            _ => throw new MsalUiRequiredException("invalid_grant", "AADSTS700082: The refresh token has expired.")
        };

        string[] options = ["--batch-size", "2", "--continue-on-error"];
        var (exit, stdout, stderr) = delete
            ? await RunDeleteAsync(ids, json, CancellationToken.None, options)
            : await RunUpdateAsync(json, CancellationToken.None, options);

        var unconfirmed = secondBatchUnanswered ? 2 : 0;
        Assert.Equal(secondBatchUnanswered ? ExitCodes.Incomplete : ExitCodes.AuthError, exit);
        Assert.DoesNotContain("AADSTS", stdout + stderr);
        if (json)
        {
            using var output = JsonDocument.Parse(stdout);
            var root = output.RootElement;
            Assert.False(root.GetProperty("success").GetBoolean());
            Assert.Equal(2, root.GetProperty("data").GetProperty(delete ? "deletedCount" : "updatedCount").GetInt32());
            Assert.Equal(0, root.GetProperty("data").GetProperty("failedCount").GetInt32());
            Assert.Equal(unconfirmed, root.GetProperty("data").GetProperty("unconfirmedCount").GetInt32());
            Assert.Equal(4 - unconfirmed, root.GetProperty("data").GetProperty("notAttemptedCount").GetInt32());
            Assert.Contains("could not be renewed", root.GetProperty("error").GetProperty("message").GetString());
            Assert.Equal(ErrorCodes.Auth.Expired, root.GetProperty("error").GetProperty("code").GetString());
            Assert.All(root.GetProperty("data").GetProperty("errors").EnumerateArray(), e => Assert.Equal("Data.WriteUnconfirmed", e.GetProperty("errorCode").GetString()));
        }
        else
        {
            Assert.Empty(stdout);
            Assert.Contains("could not be renewed", stderr);
            Assert.Contains(delete ? "Deleted: 2" : "Updated: 2", stderr);
            Assert.Contains("Not attempted: 4", stderr);
        }
    }

    /// <summary>Both reported Dataverse's number, such as -2147220891, instead of an error code (#2550).</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ARefusedRecord_AndAnUnansweredWrite_HaveAnErrorCode(bool delete, bool unanswered)
    {
        var ids = Ids(2);
        SetUpFilter(ids);
        if (unanswered)
        {
            _fake.BeforeAnswer = (request, _) => request is Microsoft.Xrm.Sdk.Messages.RetrieveEntityRequest
                ? Task.CompletedTask
                : Task.FromException(new TaskCanceledException("simulated request timeout"));
        }
        else
        {
            _fake.FailingIds.UnionWith(ids);
            _fake.FailingNames.Add("x");
        }

        Task<(int Exit, string Stdout, string Stderr)> Run(bool json) => delete
            ? RunDeleteAsync(ids, json, "--continue-on-error")
            : RunUpdateAsync(json, CancellationToken.None, "--continue-on-error");

        var (exit, stdout, _) = await Run(json: true);
        var (_, _, text) = await Run(json: false);

        var code = unanswered ? "Data.WriteUnconfirmed" : "Data.RowRefused";
        Assert.Equal(unanswered ? ExitCodes.Incomplete : ExitCodes.PartialSuccess, exit);
        using var output = JsonDocument.Parse(stdout);
        var errors = output.RootElement.GetProperty("data").GetProperty("errors").EnumerateArray().ToList();
        Assert.Equal(2, errors.Count);
        Assert.All(errors, e => Assert.Equal(code, e.GetProperty("errorCode").GetString()));
        Assert.Contains($"  {code}: 2 occurrence(s)", text);
        Assert.DoesNotContain("-2147220891", stdout + text);
    }

    /// <summary>A real run reported a record count of 0; only the dry run gave the number of records selected (#2568).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Json_RecordCount_IsTheNumberOfRecordsSelected(bool delete)
    {
        var ids = Ids(13);
        SetUpFilter(ids);
        _fake.FailingIds.Add(ids[5]); // Refuses that delete; the update of every record succeeds

        var (exit, stdout, _) = delete
            ? await RunDeleteAsync(ids, json: true, "--continue-on-error")
            : await RunUpdateAsync(json: true, CancellationToken.None, "--continue-on-error");

        Assert.Equal(delete ? ExitCodes.PartialSuccess : ExitCodes.Success, exit);
        using var output = JsonDocument.Parse(stdout);
        var data = output.RootElement.GetProperty("data");
        Assert.False(data.GetProperty("dryRun").GetBoolean());
        Assert.Equal(13, data.GetProperty("recordCount").GetInt32());
        Assert.Equal(delete ? 12 : 13, data.GetProperty(delete ? "deletedCount" : "updatedCount").GetInt32());
        Assert.Equal(delete ? 1 : 0, data.GetProperty("failedCount").GetInt32());
    }

    private void CancelOnAttempt(int attempt, CancellationTokenSource cts) =>
        _fake.BeforeAnswer = (_, n) =>
        {
            if (n == attempt)
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }

            return Task.CompletedTask;
        };

    private void SetUpFilter(IReadOnlyList<Guid> ids) =>
        _query.Setup(q => q.QueryIdsByFilterAsync("account", "statecode = 0", It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ids);

    private Task<ServiceProvider> Provider(string? profile, string? environment, GlobalOptionValues options, CancellationToken ct)
    {
        var metadata = new Mock<IMetadataQueryService>();
        metadata.Setup(m => m.GetEntityAsync("account", false, false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityMetadataDto { LogicalName = "account", SchemaName = "Account", DisplayName = "Account", PrimaryIdAttribute = "accountid" });
        return Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation()
            .AddSingleton(_query.Object)
            .AddSingleton<IShakedownGuard>(new InactiveFakeShakedownGuard())
            .AddSingleton<IDataUpdateValueService>(new DataUpdateValueService(
                ColumnValueTestSupport.PoolWithColumns("account", ColumnValueTestSupport.Text("name")).Object))
            .AddSingleton<IBulkOperationExecutor>(_fake.CreateExecutor(maxParallelBatches: _parallelism))
            .AddSingleton<IRecordIdFileService>(new RecordIdFileService(metadata.Object, NullLogger<RecordIdFileService>.Instance))
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "synthetic-only" }, EnvironmentUrl = "https://fixture.example.test" })
            .BuildServiceProvider());
    }

    private Task<(int Exit, string Stdout, string Stderr)> RunDeleteAsync(List<Guid> ids, bool json, params string[] extra) =>
        RunDeleteAsync(ids, json, CancellationToken.None, extra);

    private async Task<(int Exit, string Stdout, string Stderr)> RunDeleteAsync(
        List<Guid> ids, bool json, CancellationToken cancellationToken, params string[] extra)
    {
        var path = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".csv");
        await File.WriteAllTextAsync(path, "accountid\n" + string.Join("\n", ids) + "\n");
        return await RunAsync(DeleteCommand.Create(Provider), ["--entity", "account", "--file", path, .. extra], json, cancellationToken);
    }

    private Task<(int Exit, string Stdout, string Stderr)> RunUpdateAsync(bool json, CancellationToken cancellationToken, params string[] extra) =>
        RunAsync(UpdateCommand.Create(Provider), ["--entity", "account", "--filter", "statecode = 0", "--set", "name=x", .. extra], json, cancellationToken);

    private static async Task<(int Exit, string Stdout, string Stderr)> RunAsync(
        System.CommandLine.Command command, string[] args, bool json, CancellationToken cancellationToken)
    {
        return await CaptureAsync(async () =>
        {
            string[] all = json ? [.. args, "--force", "--output-format", "json"] : [.. args, "--force"];
            var parsed = command.Parse(all);
            Assert.Empty(parsed.Errors);
            return await parsed.InvokeAsync(cancellationToken: cancellationToken);
        });
    }

    // #1712: the option is a cap that refuses, not a number of records to change.
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task MoreRecordsThanMaxAffected_ChangesNothing(int maxAffected)
    {
        var ids = Ids(3);
        SetUpFilter(ids);

        var (deleteExit, _, deleteError) = await RunDeleteAsync(ids, json: false, "--max-affected", $"{maxAffected}");
        var (updateExit, _, updateError) = await RunUpdateAsync(json: false, CancellationToken.None, "--max-affected", $"{maxAffected}");

        var refused = maxAffected < ids.Count;
        Assert.Equal(refused ? [] : ids, _fake.DeletedIds.ToList());
        Assert.Equal(refused ? 0 : 3, _fake.WrittenNames.Count());
        Assert.Equal(refused ? ExitCodes.ValidationError : ExitCodes.Success, deleteExit);
        Assert.Equal(refused ? ExitCodes.ValidationError : ExitCodes.Success, updateExit);
        Assert.Equal(refused, deleteError.Contains("more than --max-affected 2. Nothing was deleted."));
        Assert.Equal(refused, updateError.Contains("more than --max-affected 2. Nothing was updated."));
    }

    [Fact]
    public async Task RetainedProgressWriter_AfterTeardown_CannotThrowOrChangeAnotherCapture()
    {
        var previous = Console.Error;
        TextWriter retained = TextWriter.Null;
        var first = await CaptureAsync(() =>
        {
            retained = Console.Error;
            retained.Write("first");
            return Task.FromResult(0);
        });

        Assert.Same(previous, Console.Error);
        var second = await CaptureAsync(() =>
        {
            retained.Write("late progress");
            Console.Error.Write("second");
            return Task.FromResult(0);
        });
        Assert.Same(previous, Console.Error);
        Assert.Equal("first", first.Stderr);
        Assert.Equal("second", second.Stderr);
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> CaptureAsync(Func<Task<int>> invoke)
    {
        var previousOut = Console.Out;
        var previousError = Console.Error;
        using var stdout = new StringWriter();
        // A queued progress callback can already hold Console.Error when the command returns.
        // This in-memory writer lives as long as its last reference (#2200).
        var stderr = new StringWriter();
        var progressWriter = TextWriter.Synchronized(stderr);
        try
        {
            Console.SetOut(stdout);
            Console.SetError(progressWriter);
            var exit = await invoke();
            lock (progressWriter)
                return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }

    private static List<Guid> Ids(int count) =>
        Enumerable.Range(0, count).Select(i => new Guid($"00000000-0000-0000-0000-{i + 1:D12}")).ToList();
}
