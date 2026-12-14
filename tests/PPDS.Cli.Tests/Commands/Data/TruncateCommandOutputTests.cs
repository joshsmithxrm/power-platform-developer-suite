using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Progress;
using PPDS.Cli.Services.Data;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Data;

/// <summary>
/// <c>data truncate</c>'s output and exit code at command level, with a fake truncate service (#1922): failed ids capped
/// at 100 with the omitted count, the stop reason, the remaining and confirmed counts.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public class TruncateCommandOutputTests
{
    private readonly Mock<IDataTruncateService> _service = new();

    private Task<ServiceProvider> Provider(string? profile, string? environment, GlobalOptionValues options, CancellationToken ct)
        => Task.FromResult(new ServiceCollection()
            .AddSingleton(_service.Object)
            .AddSingleton(new ResolvedConnectionInfo { EnvironmentUrl = "https://test.invalid", Profile = new AuthProfile() })
            .BuildServiceProvider());

    private async Task<(int Exit, JsonElement Output)> Run(int confirmedCount, DataTruncateResult result)
    {
        var (exit, stdout, _) = await RunAs(confirmedCount, result, json: true);
        return (exit, JsonDocument.Parse(stdout).RootElement.Clone());
    }

    private async Task<(int Exit, string Stdout, string Stderr)> RunAs(int confirmedCount, DataTruncateResult result, bool json)
    {
        _service.Setup(s => s.CountRecordsAsync("account", It.IsAny<CancellationToken>())).ReturnsAsync(confirmedCount);
        _service.Setup(s => s.TruncateAsync("account", It.IsAny<DataTruncateOptions>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

        var previousOut = Console.Out;
        var previousError = Console.Error;
        using var stdout = new LateWriteTolerantCaptureWriter();
        using var stderr = new LateWriteTolerantCaptureWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            string[] args = json
                ? ["--entity", "account", "--force", "--output-format", "json"]
                : ["--entity", "account", "--force"];
            var parsed = TruncateCommand.Create(Provider).Parse(args);
            Assert.Empty(parsed.Errors);
            var exit = await parsed.InvokeAsync();
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }

    [Fact]
    public async Task FailedIds_AreCappedAt100_WithTheOmittedCount_AndTheStopReason()
    {
        var failed = Enumerable.Range(0, 150).Select(_ => Guid.NewGuid()).ToList();
        var result = new DataTruncateResult
        {
            DeletedCount = 850,
            FailedCount = 153, // three failures the executor could not name
            FailedIds = failed,
            RemainingCount = 153,
            Passes = 1,
            StopReason = DataTruncateStopReason.Completed
        };

        var (exit, output) = await Run(1003, result);

        Assert.Equal(ExitCodes.PartialSuccess, exit);
        Assert.False(output.GetProperty("success").GetBoolean());
        Assert.Equal(failed.Take(100), output.GetProperty("failedIds").EnumerateArray().Select(e => e.GetGuid()));
        Assert.Equal(53, output.GetProperty("failedIdsOmitted").GetInt32());
        Assert.Equal(153, output.GetProperty("failedCount").GetInt32());
        Assert.Equal(153, output.GetProperty("remainingCount").GetInt32());
        Assert.Equal(1003, output.GetProperty("confirmedCount").GetInt32());
        Assert.Equal("Completed", output.GetProperty("stopReason").GetString());
    }

    [Fact]
    public async Task TableEmptied_ExitZero_SuccessTrue()
    {
        var (exit, output) = await Run(5, new DataTruncateResult
        {
            DeletedCount = 5, RemainingCount = 0, Passes = 1, StopReason = DataTruncateStopReason.Completed
        });

        Assert.Equal(ExitCodes.Success, exit);
        Assert.True(output.GetProperty("success").GetBoolean());
        Assert.Empty(output.GetProperty("failedIds").EnumerateArray());
        Assert.Equal(0, output.GetProperty("failedIdsOmitted").GetInt32());
    }

    [Fact]
    public async Task Interrupted_ExitTwo_KeepsTheCountsOfWhatWasDeleted()
    {
        var (exit, output) = await Run(10, new DataTruncateResult
        {
            DeletedCount = 4, Passes = 2, RemainingCount = 6, StopReason = DataTruncateStopReason.Interrupted,
            InterruptionCode = ErrorCodes.Query.ExecutionFailed
        });

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Equal(4, output.GetProperty("deletedCount").GetInt32());
        Assert.Equal("Interrupted", output.GetProperty("stopReason").GetString());
    }

    [Fact]
    public async Task DeletesWithNoAnswer_NothingRemaining_ExitOne_SuccessFalse()
    {
        var (exit, output) = await Run(5, new DataTruncateResult
        {
            DeletedCount = 4, NotAttemptedCount = 1, RemainingCount = 0, Passes = 1,
            StopReason = DataTruncateStopReason.Completed
        });

        Assert.Equal(ExitCodes.PartialSuccess, exit);
        Assert.False(output.GetProperty("success").GetBoolean());
        Assert.Equal(1, output.GetProperty("notAttemptedCount").GetInt32());
        Assert.Equal(0, output.GetProperty("remainingCount").GetInt32());
    }

    [Theory]
    [InlineData(DataTruncateStopReason.Completed)]
    [InlineData(DataTruncateStopReason.StoppedOnError)]
    [InlineData(DataTruncateStopReason.DeletedRecordReadAgain)]
    [InlineData(DataTruncateStopReason.PagingUnavailable)]
    [InlineData(DataTruncateStopReason.Cancelled)]
    [InlineData(DataTruncateStopReason.Interrupted)]
    public void DescribeStop_DeletesWithNoAnswer_SaysTheirStateIsUnknown(DataTruncateStopReason reason)
    {
        var message = TruncateCommand.DescribeStop(new DataTruncateResult { NotAttemptedCount = 2, StopReason = reason });

        Assert.NotNull(message);
        Assert.Contains("did not answer for 2 record(s), which may or may not have been deleted", message);
        Assert.Contains("Check what is left before running the command again", message);
        Assert.DoesNotContain("attempted", message);
        Assert.DoesNotContain("Run the command again", message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletesWithNoAnswer_AreReported_InJsonAndText(bool json)
    {
        var result = new DataTruncateResult
        {
            DeletedCount = 0, FailedCount = 1, NotAttemptedCount = 999, RemainingCount = 1000, Passes = 1,
            StopReason = DataTruncateStopReason.StoppedOnError
        };

        var (exit, stdout, stderr) = await RunAs(1000, result, json);

        Assert.Equal(ExitCodes.PartialSuccess, exit);
        if (json)
        {
            using var output = JsonDocument.Parse(stdout);
            Assert.Equal(999, output.RootElement.GetProperty("notAttemptedCount").GetInt32());
        }
        else
        {
            Assert.Contains("No answer: 999 (Dataverse did not answer for these records; they may or may not have been deleted)", stderr);
        }
    }
}
