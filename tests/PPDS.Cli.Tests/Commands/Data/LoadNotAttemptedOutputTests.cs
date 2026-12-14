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
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Pooling;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Data;

/// <summary>
/// <c>data load</c> through the real bulk executor against a fake that answers as Dataverse does (#1944): records
/// whose batch got no answer are reported as no answer, so succeeded + failed + no answer is the number of records
/// sent, and the load is not reported as a success (exit 1); a load that goes one batch at a time and is cancelled
/// with records left unanswered is reported as a cancellation (exit 2) with its counts so far, in text and in JSON.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class LoadNotAttemptedOutputTests : IDisposable
{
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

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task SecondBatchGetsNoAnswer_Json_AccountsForEveryRecord(int parallelism)
    {
        var fake = Fake(parallelism);
        TimeOutTheBatchWith(fake, "r2");

        var (exit, stdout, _) = await RunAsync(fake, parallelism, json: true, CancellationToken.None);

        Assert.Equal(ExitCodes.PartialSuccess, exit);
        using var output = JsonDocument.Parse(stdout);
        var root = output.RootElement;
        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.False(root.GetProperty("cancelled").GetBoolean());
        Assert.Equal(2, root.GetProperty("successCount").GetInt32());
        Assert.Equal(0, root.GetProperty("failureCount").GetInt32());
        Assert.Equal(2, root.GetProperty("notAttemptedCount").GetInt32());
        Assert.Equal(4,
            root.GetProperty("successCount").GetInt32() + root.GetProperty("failureCount").GetInt32() + root.GetProperty("notAttemptedCount").GetInt32());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task SecondBatchGetsNoAnswer_Text_PrintsTheNoAnswerLine(int parallelism)
    {
        var fake = Fake(parallelism);
        TimeOutTheBatchWith(fake, "r2");

        var (exit, _, stderr) = await RunAsync(fake, parallelism, json: false, CancellationToken.None);

        Assert.Equal(ExitCodes.PartialSuccess, exit);
        Assert.Contains("Load complete", stderr);
        Assert.Contains("Successful: 2", stderr);
        Assert.Contains("No answer: 2 (Dataverse did not answer for these records; they may or may not have been written)", stderr);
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
            Assert.Equal(2, root.GetProperty("notAttemptedCount").GetInt32());
        }
        else
        {
            Assert.Contains("Load cancelled.", stderr);
            Assert.DoesNotContain("Load complete", stderr);
            Assert.Contains("No answer: 2", stderr);
        }
    }

    [Fact]
    public void CaptureWriter_WriteAfterDispose_DoesNotThrow()
    {
        var writer = new CaptureWriter();
        using (writer)
        {
            writer.Write("run");
        }

        Assert.Null(Record.Exception(() => writer.Write("late")));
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
        FakeBulkDataverse fake, int parallelism, bool json, CancellationToken cancellationToken)
    {
        Task<ServiceProvider> Provider(string? profile, string? environment, CancellationToken ct) =>
            Task.FromResult(new ServiceCollection()
                .AddSingleton(fake.Pool.Object)
                .AddSingleton<IBulkOperationExecutor>(fake.CreateExecutor(maxParallelBatches: parallelism))
                .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "synthetic-only" }, EnvironmentUrl = "https://fixture.example.test" })
                .BuildServiceProvider());

        var previousOut = Console.Out;
        var previousError = Console.Error;
        using var stdout = new CaptureWriter();
        using var stderr = new CaptureWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            string[] args = ["--entity", "account", "--file", _csvPath, "--batch-size", "2"];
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

    /// <summary>
    /// Captures console text. Writes and snapshots take the same lock, and a write after disposal is harmless: the
    /// command's Progress&lt;T&gt; callbacks run on the thread pool and may still write when the run is over.
    /// </summary>
    private sealed class CaptureWriter : TextWriter
    {
        private readonly StringBuilder _text = new();

        public override Encoding Encoding => Encoding.Unicode;

        public override void Write(char value)
        {
            lock (_text)
            {
                _text.Append(value);
            }
        }

        public override void Write(string? value)
        {
            lock (_text)
            {
                _text.Append(value);
            }
        }

        public override string ToString()
        {
            lock (_text)
            {
                return _text.ToString();
            }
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
