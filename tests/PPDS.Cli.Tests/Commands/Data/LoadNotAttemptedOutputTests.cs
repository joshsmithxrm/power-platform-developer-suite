using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Pooling;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Data;

/// <summary>
/// <c>data load</c> through the real bulk executor against a fake that answers as Dataverse does (#1944): records
/// whose batch got no answer are unconfirmed, so succeeded + failed + unconfirmed is the number of records
/// sent, and the load is not reported as a success (exit 12); a load that goes one batch at a time and is cancelled
/// with records left unanswered is reported as a cancellation (exit 2) with its counts so far, in text and in JSON.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class LoadNotAttemptedOutputTests : IDisposable
{
    private IShakedownGuard _shakedown = new InactiveFakeShakedownGuard();
    private readonly string _csvPath = Path.Combine(Path.GetTempPath(), $"ppds-load-noanswer-{Guid.NewGuid():N}.csv");

    public LoadNotAttemptedOutputTests() =>
        File.WriteAllText(_csvPath, "name,count\nr0,1\nr1,2\nr2,3\nr3,4\n");

    public void Dispose()
    {
        if (File.Exists(_csvPath))
        {
            File.Delete(_csvPath);
        }
    }

    [Fact]
    public async Task DuringAShakedown_IsRefused_AndSendsNoWrite()
    {
        _shakedown = new ActiveFakeShakedownGuard();
        var fake = Fake(1);

        var (exit, stdout, stderr) = await RunAsync(fake, 1, json: true, CancellationToken.None);

        Assert.NotEqual(ExitCodes.Success, exit);
        Assert.Contains("'data.load' refused: shakedown session is active", stdout + stderr);
        Assert.Empty(fake.DescribeWriteRequests());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task SecondBatchGetsNoAnswer_Json_AccountsForEveryRecord(int parallelism)
    {
        var fake = Fake(parallelism);
        TimeOutTheBatchWith(fake, "r2");

        // Side by side the second batch can be answered first; without the option the first one would then not be sent.
        var (exit, stdout, _) = await RunAsync(fake, parallelism, json: true, CancellationToken.None, "--continue-on-error");

        Assert.Equal(ExitCodes.Incomplete, exit);
        using var output = JsonDocument.Parse(stdout);
        var root = output.RootElement;
        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.False(root.GetProperty("cancelled").GetBoolean());
        Assert.Equal(2, root.GetProperty("successCount").GetInt32());
        Assert.Equal(0, root.GetProperty("failureCount").GetInt32());
        Assert.Equal(2, root.GetProperty("unconfirmedCount").GetInt32());
        Assert.Equal(0, root.GetProperty("notAttemptedCount").GetInt32());
        Assert.Equal(4, root.GetProperty("successCount").GetInt32() + root.GetProperty("failureCount").GetInt32()
            + root.GetProperty("notAttemptedCount").GetInt32() + root.GetProperty("unconfirmedCount").GetInt32());
        var errors = root.GetProperty("errors");
        Assert.Equal(2, errors.GetArrayLength());
        Assert.Equal(3, errors[0].GetProperty("rowNumber").GetInt32());
        Assert.All(errors.EnumerateArray(), e =>
        {
            Assert.True(e.GetProperty("isUnconfirmed").GetBoolean());
            Assert.Equal("UNCONFIRMED_WRITE", e.GetProperty("errorCode").GetString());
        });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task SecondBatchGetsNoAnswer_Text_PrintsTheUnconfirmedLine(int parallelism)
    {
        var fake = Fake(parallelism);
        TimeOutTheBatchWith(fake, "r2");

        var (exit, _, stderr) = await RunAsync(fake, parallelism, json: false, CancellationToken.None, "--continue-on-error");

        Assert.Equal(ExitCodes.Incomplete, exit);
        Assert.Contains("Load complete", stderr);
        Assert.Contains("Successful: 2", stderr);
        Assert.Contains("Unconfirmed: 2 (verify the target before retrying)", stderr);
    }

    [Fact]
    public async Task EveryRecordAnswered_ExitsZero_AndSaysNoAnswerIsZero()
    {
        var fake = Fake(1);

        var (exit, stdout, _) = await RunAsync(fake, 1, json: true, CancellationToken.None);

        Assert.Equal(ExitCodes.Success, exit);
        using var output = JsonDocument.Parse(stdout);
        Assert.True(output.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(0, output.RootElement.GetProperty("notAttemptedCount").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledDuringTheSecondBatch_OneBatchAtATime_ReportsACancellationWithTheCounts(bool json)
    {
        var fake = Fake(1);
        using var cts = new CancellationTokenSource();
        var upserts = 0;
        fake.BeforeAnswer = (request, _) =>
        {
            if (request is UpsertMultipleRequest && Interlocked.Increment(ref upserts) == 2)
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }

            return Task.CompletedTask;
        };

        var (exit, stdout, stderr) = await RunAsync(fake, 1, json, cts.Token);

        Assert.Equal(ExitCodes.Failure, exit);
        if (json)
        {
            using var output = JsonDocument.Parse(stdout);
            var root = output.RootElement;
            Assert.False(root.GetProperty("success").GetBoolean());
            Assert.True(root.GetProperty("cancelled").GetBoolean());
            Assert.Equal(2, root.GetProperty("successCount").GetInt32());
            Assert.Equal(2, root.GetProperty("unconfirmedCount").GetInt32());
        }
        else
        {
            Assert.Contains("Load cancelled.", stderr);
            Assert.DoesNotContain("Load complete", stderr);
            Assert.Contains("Unconfirmed: 2", stderr);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALoad_StopsAtTheFirstError_UnlessToldToContinue(bool continueOnError)
    {
        var fake = Fake(1);
        fake.FailingNames.Add("r1");

        var (exit, _, stderr) = await RunAsync(fake, 1, json: false, CancellationToken.None, continueOnError ? ["--continue-on-error"] : []);

        Assert.Equal(ExitCodes.PartialSuccess, exit);
        // The fake gives no table type, so the refused batch (r0, r1) fails as a whole and is not sent again one by one.
        Assert.Equal(continueOnError ? ["r2", "r3"] : [], fake.WrittenNames.Order());
        Assert.Equal(!continueOnError, stderr.Contains("Stopped at the first error. Use --continue-on-error"));
    }

    private static FakeBulkDataverse Fake(int parallelism)
    {
        var fake = new FakeBulkDataverse(parallelism);
        fake.OtherRequests = request => request is RetrieveEntityRequest
            ? new RetrieveEntityResponse { Results = new ParameterCollection { ["EntityMetadata"] = AccountMetadata() } }
            : throw new InvalidOperationException($"Unexpected request {request.RequestName}");
        return fake;
    }

    /// <summary>The request carrying the named record times out: no answer, and the run is not cancelled.</summary>
    private static void TimeOutTheBatchWith(FakeBulkDataverse fake, string name) =>
        fake.BeforeAnswer = (request, _) =>
            request is UpsertMultipleRequest upsert && upsert.Targets.Entities.Any(e => e.GetAttributeValue<string>("name") == name)
                ? Task.FromException(new TaskCanceledException("simulated request timeout"))
                : Task.CompletedTask;

    private async Task<(int Exit, string Stdout, string Stderr)> RunAsync(
        FakeBulkDataverse fake, int parallelism, bool json, CancellationToken cancellationToken, params string[] options)
    {
        Task<ServiceProvider> Provider(string? profile, string? environment, CancellationToken ct) =>
            Task.FromResult(new ServiceCollection()
                .AddSingleton(fake.Pool.Object)
                .AddSingleton(_shakedown)
                .AddSingleton<IBulkOperationExecutor>(fake.CreateExecutor(maxParallelBatches: parallelism))
                .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "synthetic-only" }, EnvironmentUrl = "https://fixture.example.test" })
                .BuildServiceProvider());

        var previousOut = Console.Out;
        var previousError = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new ProgressOutput();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            string[] args = ["--entity", "account", "--file", _csvPath, "--batch-size", "2", .. options];
            string[] all = json ? [.. args, "--output-format", "json"] : args;
            var parsed = LoadCommand.Create(Provider).Parse(all);
            Assert.Empty(parsed.Errors);
            var exit = await parsed.InvokeAsync(cancellationToken: cancellationToken);
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }

    // A queued progress callback may still hold this writer after Console.Error is restored.
    // Its managed buffer supports late writes and a consistent snapshot for the assertions.
    private sealed class ProgressOutput : TextWriter
    {
        private readonly StringBuilder _buffer = new();
        public override Encoding Encoding => Encoding.Unicode;

        public override void Write(char value)
        {
            lock (_buffer) _buffer.Append(value);
        }

        public override void Write(string? value)
        {
            lock (_buffer) _buffer.Append(value);
        }

        public override string ToString()
        {
            lock (_buffer) return _buffer.ToString();
        }
    }

    private static EntityMetadata AccountMetadata()
    {
        var metadata = new EntityMetadata { LogicalName = "account" };
        typeof(EntityMetadata).GetProperty(nameof(EntityMetadata.Attributes))!.SetValue(metadata, new AttributeMetadata[]
        {
            new StringAttributeMetadata { LogicalName = "name" },
            new IntegerAttributeMetadata { LogicalName = "count" }
        });
        return metadata;
    }
}
