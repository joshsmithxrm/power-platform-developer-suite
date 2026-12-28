using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Progress;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Services.Data;
using PPDS.Cli.Tests.Services.Shared;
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
    private IShakedownGuard _shakedown = new InactiveFakeShakedownGuard();
    private EnvironmentType? _type = EnvironmentType.Development;

    private Task<ServiceProvider> Provider(string? profile, string? environment, GlobalOptionValues options, CancellationToken ct)
        => Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation(_type)
            .AddSingleton(_service.Object)
            .AddSingleton(_shakedown)
            .AddSingleton(new ResolvedConnectionInfo { EnvironmentUrl = "https://test.invalid", Profile = new AuthProfile() })
            .BuildServiceProvider());

    private async Task<(int Exit, JsonElement Output)> Run(int confirmedCount, DataTruncateResult result)
    {
        var (exit, stdout, _) = await RunAs(confirmedCount, result, json: true);
        return (exit, JsonDocument.Parse(stdout).RootElement.Clone());
    }

    private async Task<(int Exit, string Stdout, string Stderr)> RunAs(int confirmedCount, DataTruncateResult result, bool json, params string[] options)
    {
        _service.Setup(s => s.CountRecordsAsync("account", It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>())).ReturnsAsync(confirmedCount);
        _service.Setup(s => s.TruncateAsync("account", It.IsAny<DataTruncateOptions>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

        var previousOut = Console.Out;
        var previousError = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            string[] args = json
                ? ["--entity", "account", "--force", "--output-format", "json"]
                : ["--entity", "account", "--force"];
            var parsed = TruncateCommand.Create(Provider).Parse([.. args, .. options]);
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
    public async Task AProtectedEnvironment_NeedsItsAddress_AlsoWithForce_AndADryRunSaysSo()
    {
        _type = EnvironmentType.Production;
        var result = new DataTruncateResult { DeletedCount = 3 };

        var (preview, stdout, _) = await RunAs(3, result, json: true, "--dry-run");
        var (_, _, text) = await RunAs(3, result, json: false, "--dry-run");
        var (refused, _, stderr) = await RunAs(3, result, json: false);

        Assert.Equal(ExitCodes.Success, preview);
        using var output = JsonDocument.Parse(stdout);
        Assert.True(output.RootElement.GetProperty("data").GetProperty("environment").GetProperty("needsConfirmation").GetBoolean());
        Assert.Contains($"add --confirm-env {TestEnvironmentConfirmation.Url}", text);
        Assert.Equal(ExitCodes.ConfirmationRequired, refused);
        Assert.Contains($"--confirm-env {TestEnvironmentConfirmation.Url}", stderr);
        _service.Verify(s => s.TruncateAsync(It.IsAny<string>(), It.IsAny<DataTruncateOptions>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Never);

        await RunAs(3, result, json: false, "--confirm-env", TestEnvironmentConfirmation.Url);
        _service.Verify(s => s.TruncateAsync(It.IsAny<string>(), It.IsAny<DataTruncateOptions>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DuringAShakedown_NothingIsDeleted()
    {
        _shakedown = new ActiveFakeShakedownGuard();
        _service.Setup(s => s.CountRecordsAsync("account", It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>())).ReturnsAsync(3);

        var exit = await TruncateCommand.Create(Provider).Parse(["--entity", "account", "--force"]).InvokeAsync();

        Assert.Equal(ExitCodes.Forbidden, exit);
        _service.Verify(s => s.TruncateAsync(It.IsAny<string>(), It.IsAny<DataTruncateOptions>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Never);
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
        Assert.Equal(failed.Take(100), output.GetProperty("data").GetProperty("failedIds").EnumerateArray().Select(e => e.GetGuid()));
        Assert.Equal(53, output.GetProperty("data").GetProperty("failedIdsOmitted").GetInt32());
        Assert.Equal(153, output.GetProperty("data").GetProperty("failedCount").GetInt32());
        Assert.Equal(153, output.GetProperty("data").GetProperty("remainingCount").GetInt32());
        Assert.Equal(1003, output.GetProperty("data").GetProperty("confirmedCount").GetInt32());
        Assert.Equal("Completed", output.GetProperty("data").GetProperty("stopReason").GetString());
    }

    /// <summary>The text named Dataverse's number instead of the error code that the JSON has (#2550).</summary>
    [Fact]
    public async Task RefusedRecords_HaveTheirErrorCodeInTheText_OncePerReason()
    {
        PPDS.Dataverse.BulkOperations.BulkOperationError Error(int number, string message, bool unconfirmed = false) =>
            new() { RecordId = Guid.NewGuid(), ErrorCode = number, Message = message, IsUnconfirmed = unconfirmed };

        var (_, _, stderr) = await RunAs(3, new DataTruncateResult
        {
            FailedCount = 2, UnconfirmedCount = 1, RemainingCount = 3, Passes = 1, StopReason = DataTruncateStopReason.Completed,
            Errors = [Error(-2147220969, "Does Not Exist"), Error(-2147220891, "It has open orders."), Error(-1, "No answer.", unconfirmed: true)]
        }, json: false);

        Assert.Equal(2, stderr.Split("  Data.RowRefused: 1 occurrence(s)").Length - 1);
        Assert.Contains("  Data.WriteUnconfirmed: 1 occurrence(s)", stderr);
        Assert.DoesNotContain("-21472", stderr);
    }

    [Fact]
    public async Task RefusedRecords_AreExplainedInTheResult()
    {
        var id = Guid.NewGuid();
        var errors = Enumerable.Range(0, 120).Select(i => new PPDS.Dataverse.BulkOperations.BulkOperationError
        {
            Index = i, RecordId = i == 0 ? id : Guid.NewGuid(), Message = "It has open orders."
        }).ToList();

        var (exit, output) = await Run(120, new DataTruncateResult
        {
            FailedCount = 120, FailedIds = errors.Select(e => e.RecordId!.Value).ToList(), Errors = errors, RemainingCount = 120, Passes = 1,
            StopReason = DataTruncateStopReason.Completed
        });

        Assert.Equal(1, exit);
        var error = output.GetProperty("error");
        Assert.Equal("Operation.PartialFailure", error.GetProperty("code").GetString());
        Assert.Contains("First error: It has open orders.", error.GetProperty("message").GetString());
        var data = output.GetProperty("data");
        Assert.Equal(100, data.GetProperty("errors").GetArrayLength());
        Assert.Equal(20, data.GetProperty("errorsOmitted").GetInt32());
        Assert.Equal(id, data.GetProperty("errors")[0].GetProperty("recordId").GetGuid());
        Assert.Equal("It has open orders.", data.GetProperty("errors")[0].GetProperty("message").GetString());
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
        Assert.Empty(output.GetProperty("data").GetProperty("failedIds").EnumerateArray());
        Assert.Equal(0, output.GetProperty("data").GetProperty("failedIdsOmitted").GetInt32());
    }

    /// <summary>A real run reported a record count of 0; only the dry run gave the number of records (#2609).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordCount_IsTheNumberOfRecordsCountedBeforeTheRun(bool dryRun)
    {
        // A record created during the run is deleted too, so the count before the run differs from the deleted count.
        var result = new DataTruncateResult { DeletedCount = 14, RemainingCount = 0, Passes = 1, StopReason = DataTruncateStopReason.Completed };

        var (exit, stdout, _) = await RunAs(13, result, json: true, dryRun ? ["--dry-run"] : []);

        Assert.Equal(ExitCodes.Success, exit);
        using var output = JsonDocument.Parse(stdout);
        var data = output.RootElement.GetProperty("data");
        Assert.Equal(dryRun, data.GetProperty("dryRun").GetBoolean());
        Assert.Equal(13, data.GetProperty("recordCount").GetInt32());
        Assert.Equal(dryRun ? 0 : 14, data.GetProperty("deletedCount").GetInt32());
    }

    [Theory]
    [InlineData(ErrorCodes.Query.ExecutionFailed, 0, 2)]
    [InlineData(ErrorCodes.Connection.Failed, 0, 4)]
    [InlineData(ErrorCodes.Auth.Expired, 0, 5)]
    [InlineData(ErrorCodes.Operation.WriteNotConfirmed, 0, 12)]
    [InlineData(ErrorCodes.Connection.Failed, 1, 12)]
    [InlineData(ErrorCodes.Validation.InvalidValue, 0, 2)]
    public async Task Interrupted_EndsWithTheCodeOfWhatStoppedIt_AndKeepsTheCounts(string code, int unconfirmed, int expected)
    {
        var (exit, output) = await Run(10, new DataTruncateResult
        {
            DeletedCount = 4, Passes = 2, RemainingCount = 6, StopReason = DataTruncateStopReason.Interrupted,
            InterruptionCode = code, UnconfirmedCount = unconfirmed
        });

        Assert.Equal(expected, exit);
        // Exit code 3 would say that nothing was changed.
        Assert.Equal(unconfirmed > 0 ? "Data.WriteUnconfirmed" : code == ErrorCodes.Validation.InvalidValue ? "Operation.Internal" : code, output.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(4, output.GetProperty("data").GetProperty("deletedCount").GetInt32());
        Assert.Equal("Interrupted", output.GetProperty("data").GetProperty("stopReason").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnconfirmedDeletes_RequireVerificationEvenIfRemainingIsZero(bool json)
    {
        var id = Guid.NewGuid();
        var result = new DataTruncateResult
        {
            UnconfirmedCount = 1, UnconfirmedIds = [id], RemainingCount = 0, Passes = 1,
            StopReason = DataTruncateStopReason.Completed
        };

        var (exit, stdout, stderr) = await RunAs(1, result, json);

        Assert.Equal(ExitCodes.Incomplete, exit);
        if (json)
        {
            using var output = JsonDocument.Parse(stdout);
            var root = output.RootElement;
            Assert.Equal(1, root.GetProperty("data").GetProperty("unconfirmedCount").GetInt32());
            Assert.Equal(id, root.GetProperty("data").GetProperty("unconfirmedIds")[0].GetGuid());
            Assert.Equal(0, root.GetProperty("data").GetProperty("failedCount").GetInt32());
        }
        else
        {
            Assert.Contains("Unconfirmed: 1", stderr);
            Assert.DoesNotContain("Run the command again", stderr);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnexecutedDeletes_AreReported_InJsonAndText(bool json)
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
            Assert.Equal(999, output.RootElement.GetProperty("data").GetProperty("notAttemptedCount").GetInt32());
        }
        else
        {
            Assert.Contains("Not attempted: 999", stderr);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATruncate_StopsAtTheFirstError_UnlessToldToContinue(bool continueOnError)
    {
        var result = new DataTruncateResult
        {
            FailedCount = 1, NotAttemptedCount = 9, RemainingCount = 10, Passes = 1, StopReason = DataTruncateStopReason.StoppedOnError
        };

        var (_, _, stderr) = await RunAs(10, result, json: false, continueOnError ? ["--continue-on-error"] : []);

        _service.Verify(s => s.TruncateAsync("account", It.Is<DataTruncateOptions>(o => o.ContinueOnError == continueOnError),
            It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains("Stopped at the first error", stderr);
    }

    [Fact]
    public async Task ATruncate_ThatNobodyCanConfirm_ExitsWithConfirmationRequired()
    {
        _service.Setup(s => s.CountRecordsAsync("account", It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>())).ReturnsAsync(3);
        var redirected = DataCommandGroup.IsInputRedirected;
        try
        {
            DataCommandGroup.IsInputRedirected = () => true;
            Assert.Equal(ExitCodes.ConfirmationRequired, await TruncateCommand.Create(Provider).Parse(["--entity", "account"]).InvokeAsync());
        }
        finally
        {
            DataCommandGroup.IsInputRedirected = redirected;
        }
        _service.Verify(s => s.TruncateAsync(It.IsAny<string>(), It.IsAny<DataTruncateOptions>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
