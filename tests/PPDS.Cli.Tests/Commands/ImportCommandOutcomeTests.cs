using System.CommandLine;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Analysis;
using PPDS.Migration.Export;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Cli.Tests.Commands;

[Collection(nameof(ConsoleCaptureCollection))]
public sealed class ImportCommandOutcomeTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ppds-import-");
    private IShakedownGuard _shakedown = new InactiveFakeShakedownGuard();
    private ImportOptions? _importOptions;
    private bool _failOnClose;
    private EnvironmentType? _sourceType = EnvironmentType.Development;
    private EnvironmentType? _targetType = EnvironmentType.Development;

    public enum Scenario
    {
        Success, Rejected, Partial, Invalid, SchemaMismatch, Cancelled, CancelledAfterWrite, CancelledWithReceipt,
        FileReportFailure, OccupiedReport, LateSummaryConflict, RejectedWithConflict, StreamFailure, CancelledSummary
    }

    public static IEnumerable<object[]> Outcomes()
    {
        foreach (var scenario in Enum.GetValues<Scenario>())
        foreach (var report in new[] { false, true })
        foreach (var json in new[] { false, true })
        foreach (var cleanupFails in new[] { false, true })
        {
            if (!report && scenario is Scenario.FileReportFailure or Scenario.OccupiedReport or Scenario.LateSummaryConflict
                or Scenario.RejectedWithConflict or Scenario.StreamFailure or Scenario.CancelledSummary)
                continue;

            yield return new object[] { scenario, report, json, cleanupFails };
        }
    }

    [Theory]
    [MemberData(nameof(Outcomes))]
    public async Task Invoke_ReportsOneOutcomeAfterCleanup(
        Scenario scenario, bool report, bool json, bool cleanupFails)
    {
        var file = CreateArchive();
        var reportBase = Path.Combine(_directory.FullName, "report");
        await using var paths = new ImportOutputManager(reportBase);
        if (scenario == Scenario.OccupiedReport)
            File.WriteAllText(paths.SummaryPath, "original");

        var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
        pool.SetupGet(p => p.SourceCount).Returns(1);
        pool.Setup(p => p.GetTotalRecommendedParallelism()).Returns(2);
        pool.Setup(p => p.ExecuteAsync(It.IsAny<WhoAmIRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WhoAmIResponse { Results = { ["UserId"] = Guid.NewGuid() } });
        pool.Setup(p => p.DisposeAsync()).Returns(() => cleanupFails
            ? ValueTask.FromException(new IOException("private-cleanup-details"))
            : ValueTask.CompletedTask);

        using var cancellation = new CancellationTokenSource();
        var writes = 0;
        var importer = new Mock<IImporter>(MockBehavior.Strict);
        importer.Setup(i => i.ImportAsync(file, It.IsAny<ImportOptions>(),
                It.IsAny<IProgressReporter>(), It.IsAny<CancellationToken>()))
            .Returns((string _, ImportOptions options, IProgressReporter progress, CancellationToken _) =>
            {
                Assert.Equal(report, options.OutputManager != null);
                Assert.Equal(report, options.ErrorCallback != null);
                if (scenario == Scenario.Invalid)
                    throw new InvalidDataException("invalid archive");
                if (scenario == Scenario.SchemaMismatch)
                    throw new SchemaMismatchException("Missing column\naccount.address", new() { ["account"] = ["address"] });
                if (scenario is Scenario.Cancelled or Scenario.CancelledAfterWrite or Scenario.CancelledWithReceipt)
                    cancellation.Cancel();
                if (scenario == Scenario.Cancelled)
                    throw new OperationCanceledException();

                options.OutputManager?.LogProgress("start");
                writes++;
                // Restoration reports this phase before the importer returns a result.
                progress.Report(new ProgressEventArgs { Phase = MigrationPhase.Complete, Message = "Restoring steps" });
                if (scenario == Scenario.CancelledAfterWrite)
                    throw new OperationCanceledException();

                if (scenario == Scenario.CancelledWithReceipt)
                {
                    ((IProgress<ImportResult>)progress).Report(new ImportResult
                    {
                        Success = false, RecordsImported = 1, TiersProcessed = 1,
                        Warnings = [new ImportWarning { Code = ImportWarningCodes.PluginReenableFailed }]
                    });
                    throw new OperationCanceledException();
                }
                if (scenario == Scenario.FileReportFailure)
                {
                    progress.Error(new IOException("failed report"), "Import failed");
                    ((IProgress<ImportResult>)progress).Report(new ImportResult
                    {
                        Success = false, RecordsImported = 1,
                        Errors = [new MigrationError { Message = "private upload details" }],
                        Warnings = [new ImportWarning { Code = "FILE_UPLOAD_FAILED" }]
                    });
                    throw new IOException("failed report");
                }
                var result = FinishImport(progress, scenario, paths.SummaryPath);
                foreach (var error in result.Errors)
                    options.ErrorCallback?.Invoke(error);
                if (scenario == Scenario.CancelledSummary)
                    cancellation.Cancel();
                return Task.FromResult(result);
            });

        var services = new ServiceCollection();
        services.AddEnvironmentConfirmation();
        services.AddSingleton<IDataverseConnectionPool>(_ => pool.Object);
        services.AddSingleton(importer.Object);
        services.AddSingleton(_shakedown);
        services.AddSingleton(new ResolvedConnectionInfo
        {
            Profile = new AuthProfile(), EnvironmentUrl = "https://test.invalid"
        });

        var command = ImportCommand.Create(() => Task.FromResult(services.BuildServiceProvider()));
        var args = new List<string> { "--data", file };
        if (scenario == Scenario.Invalid) args.Add("--debug");
        if (json) args.AddRange(new[] { "--output-format", "json" });
        if (report) args.AddRange(new[] { "--error-report", reportBase + ".json" });
        var parsed = command.Parse(args.ToArray());
        Assert.Empty(parsed.Errors);

        using var output = new StringWriter();
        using var written = new StringWriter();
        var (stdout, stderr) = (Console.Out, Console.Error);
        int exit;
        try
        {
            Console.SetOut(written);
            Console.SetError(output);
            exit = await parsed.InvokeAsync(cancellationToken: cancellation.Token);
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
        var result = written.ToString();

        pool.Verify(p => p.DisposeAsync(), Times.Once);
        importer.Verify(i => i.ImportAsync(file, It.IsAny<ImportOptions>(),
            It.IsAny<IProgressReporter>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(scenario is Scenario.Invalid or Scenario.SchemaMismatch or Scenario.Cancelled or Scenario.OccupiedReport ? 0 : 1, writes);
        var refused = scenario is Scenario.Invalid or Scenario.SchemaMismatch or Scenario.OccupiedReport;
        Assert.Equal(scenario switch
        {
            // Nothing was written, so a failed cleanup does not change what is reported.
            Scenario.Invalid or Scenario.SchemaMismatch => 3,
            _ when cleanupFails => 2,
            Scenario.Success => 0,
            Scenario.Rejected or Scenario.Partial => 1,
            _ => 2
        }, exit);
        AssertFiles(paths, scenario, report);
        if (json) AssertOneResult(result, exit);
        else Assert.Empty(result);

        var completed = !cleanupFails && scenario is Scenario.Success or Scenario.Rejected;
        var text = output.ToString();
        if (json)
        {
            var events = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
            if (report)
            {
                Assert.Contains(events, e => e.TryGetProperty("message", out var message)
                    && message.GetString() is { } text
                    && text.Contains(paths.ErrorsPath)
                    && text.Contains(paths.ProgressPath)
                    && text.Contains(paths.SummaryPath));
            }
            if (refused)
            {
                // The error is the command's one result, on stdout; no progress event repeats it.
                Assert.DoesNotContain(events, e => e.GetProperty("phase").GetString() is "complete" or "error");
                text = result;
            }
            else
            {
                var terminal = Assert.Single(events, e => e.GetProperty("phase").GetString() is "complete" or "error");
                Assert.Equal(events[^1], terminal);
                Assert.Equal(completed ? "complete" : "error", terminal.GetProperty("phase").GetString());
                text = terminal.GetRawText();
            }
        }
        else
        {
            Assert.Equal(completed && scenario == Scenario.Success, text.Contains("Import succeeded."));
            Assert.Equal(completed && scenario == Scenario.Rejected, text.Contains("Import completed with errors."));
            Assert.Equal(completed || refused ? 0 : 1, text.Split("ERROR: ").Length - 1);
            Assert.Equal(refused ? 1 : 0, text.Split("Error: ").Length - 1);
        }

        Assert.DoesNotContain("private-cleanup-details", text);
        Assert.Equal(cleanupFails, text.Contains("Connection cleanup failed"));
        if (scenario == Scenario.OccupiedReport) Assert.Contains("Import output already exists", text);
        if (scenario == Scenario.Invalid)
        {
            Assert.Contains("invalid archive", text);
            Assert.Contains(nameof(ImportCommandOutcomeTests), text);
        }
        if (scenario == Scenario.SchemaMismatch) Assert.Contains("account.address", text);
        if (scenario is Scenario.Cancelled or Scenario.CancelledAfterWrite or Scenario.CancelledWithReceipt)
        {
            Assert.Contains("cancelled by user", text);
            Assert.Contains("writes may have committed", text);
            Assert.Contains("Check the target before retrying", text);
        }
        if (scenario == Scenario.CancelledWithReceipt)
        {
            Assert.Contains("plugin steps may still be disabled", text);
            Assert.DoesNotContain("report finalization was cancelled", text);
            Assert.DoesNotContain("Import reported errors", text);
        }
        if (scenario == Scenario.FileReportFailure)
        {
            Assert.Contains("File upload failed", text);
            Assert.DoesNotContain("private upload details", text);
        }
        if (scenario == Scenario.CancelledSummary) Assert.Contains("report finalization was cancelled", text);
        if (scenario is Scenario.Partial or Scenario.StreamFailure)
        {
            Assert.Contains("original failure", text);
            Assert.Contains("Successful deferred updates: 2", text);
            Assert.Contains("Association targets reported successful: 3", text);
            Assert.Contains("Association targets reported failed: 1", text);
        }
        if (!completed && writes == 1 && scenario != Scenario.CancelledAfterWrite)
        {
            Assert.Contains("Reported imported record count so far: 1", text);
            Assert.Contains("Check the target before retrying", text);
            Assert.Equal(scenario is Scenario.StreamFailure or Scenario.FileReportFailure or Scenario.LateSummaryConflict
                or Scenario.RejectedWithConflict or Scenario.CancelledSummary,
                text.Contains("Report output is incomplete"));
            if (scenario is Scenario.Rejected or Scenario.RejectedWithConflict)
            {
                Assert.Contains("Import reported errors", text);
                Assert.Contains("Failed entity writes: 1", text);
                Assert.Contains("Sample import error: Region is required", text);
            }
        }
    }

    public enum LaterFailure { SummaryConflict, SummaryCancelled, CleanupFailure, CancelledWithReceipt }

    public static IEnumerable<object[]> FileWarningOutcomes()
    {
        foreach (var later in Enum.GetValues<LaterFailure>())
        foreach (var report in new[] { false, true })
        foreach (var json in new[] { false, true })
        foreach (var row in new[] { false, true })
        {
            if (!report && later is LaterFailure.SummaryConflict or LaterFailure.SummaryCancelled)
                continue;
            yield return new object[] { later, report, json, row };
        }
    }

    [Theory]
    [MemberData(nameof(FileWarningOutcomes))]
    public async Task ContinuedFileRejection_LaterFailureKeepsSanitizedFileWarning(
        LaterFailure later, bool report, bool json, bool row)
    {
        var reportBase = Path.Combine(_directory.FullName, "report");
        await using var paths = new ImportOutputManager(reportBase);
        var (exit, output) = await InvokeAsync(reportBase, report, json, later == LaterFailure.CleanupFailure,
            (options, progress, cancellation) =>
            {
                // The file phase streamed its rejection through a healthy error callback.
                var fileError = new MigrationError
                {
                    EntityLogicalName = "account", RecordId = Guid.NewGuid(),
                    Message = "File column 'attachment' upload failed: private-file-details note.txt"
                };
                options.ErrorCallback?.Invoke(fileError);
                var rowError = new MigrationError { EntityLogicalName = "account", Message = "Region is required" };
                if (row) options.ErrorCallback?.Invoke(rowError);
                var result = new ImportResult
                {
                    Success = !row, RecordsImported = 1, SourceRecordCount = row ? 2 : 1, TiersProcessed = 1,
                    EntityResults = [new EntityImportResult
                    {
                        EntityLogicalName = "account", RecordCount = row ? 2 : 1, SuccessCount = 1,
                        FailureCount = row ? 1 : 0, Errors = row ? [rowError] : []
                    }],
                    Errors = row ? [rowError] : [],
                    Warnings = [new ImportWarning
                    {
                        Code = "FILE_UPLOAD_FAILED",
                        Message = "File upload failed for 1 file(s). Verify the target before retrying."
                    }]
                };
                if (later == LaterFailure.CancelledWithReceipt)
                {
                    // An interrupted receipt also recovers the file error, listed first.
                    result.Success = false;
                    result.Errors = row ? [fileError, rowError] : [fileError];
                    ((IProgress<ImportResult>)progress).Report(result);
                    cancellation.Cancel();
                    throw new OperationCanceledException();
                }
                progress.Complete(new MigrationResult
                {
                    Success = !row, SuccessCount = 1, FailureCount = row ? 1 : 0, Errors = result.Errors
                });
                if (later == LaterFailure.SummaryConflict)
                    File.WriteAllText(paths.SummaryPath, "late");
                if (later == LaterFailure.SummaryCancelled)
                    cancellation.Cancel();
                return result;
            });

        Assert.Equal(2, exit);
        var terminal = Terminal(output, json, "error");
        Assert.Equal(1, terminal.Split("File upload failed").Length - 1);
        Assert.DoesNotContain("private-file-details", output);
        Assert.DoesNotContain("note.txt", output);
        Assert.Equal(row, terminal.Contains("Sample import error: Region is required"));
        Assert.Equal(row, terminal.Contains("Sample import error"));
        Assert.Contains("Reported imported record count so far: 1", terminal);
        Assert.Contains("Check the target before retrying", terminal);
        if (later == LaterFailure.SummaryCancelled)
            Assert.Contains("report finalization was cancelled", terminal);
        if (later == LaterFailure.CancelledWithReceipt)
            Assert.Contains("cancelled by user", terminal);
        if (later == LaterFailure.SummaryConflict)
            Assert.Equal("late", File.ReadAllText(paths.SummaryPath));
    }

    public static IEnumerable<object[]> PluginWarningOutcomes()
    {
        foreach (var row in new[] { false, true })
        foreach (var report in new[] { false, true })
        foreach (var json in new[] { false, true })
            yield return new object[] { row, report, json };
    }

    [Theory]
    [MemberData(nameof(PluginWarningOutcomes))]
    public async Task PluginReenableWarning_NormalCompletionWarnsOnceBeforeComplete(bool row, bool report, bool json)
    {
        var reportBase = Path.Combine(_directory.FullName, "report");
        await using var paths = new ImportOutputManager(reportBase);
        var stepId = Guid.NewGuid();
        var (exit, output) = await InvokeAsync(reportBase, report, json, cleanupFails: false, (options, progress, _) =>
        {
            var rowError = new MigrationError { EntityLogicalName = "account", Message = "Region is required" };
            if (row) options.ErrorCallback?.Invoke(rowError);
            var result = new ImportResult
            {
                Success = !row, RecordsImported = 1, SourceRecordCount = row ? 2 : 1, TiersProcessed = 1,
                Errors = row ? [rowError] : [],
                // A step-specific warning and its roll-up.
                Warnings =
                [
                    new ImportWarning
                    {
                        Code = ImportWarningCodes.PluginReenableFailed,
                        Message = $"Plugin step {stepId} could not be re-enabled: private-plugin-details",
                        Impact = "This plugin step remains disabled."
                    },
                    new ImportWarning
                    {
                        Code = ImportWarningCodes.PluginReenableFailed,
                        Message = "1 of 1 plugin step(s) failed to re-enable after import.",
                        Impact = "1 plugin step(s) remain disabled and must be re-enabled manually."
                    }
                ]
            };
            progress.Complete(new MigrationResult
            {
                Success = !row, SuccessCount = 1, FailureCount = row ? 1 : 0, Errors = result.Errors
            });
            return result;
        });

        Assert.Equal(row ? 2 : 0, exit);
        const string advice = ImportCommand.ReportCompletion.PluginAdvice;
        Assert.Equal(1, output.Split(advice).Length - 1);
        Assert.DoesNotContain(stepId.ToString(), output);
        Assert.DoesNotContain("private-plugin-details", output);
        Assert.Equal(report, File.Exists(paths.SummaryPath));
        if (json)
        {
            var events = ParseEvents(output);
            var terminal = Assert.Single(events, e => e.GetProperty("phase").GetString() is "complete" or "error");
            Assert.Equal(events[^1], terminal);
            Assert.Equal("complete", terminal.GetProperty("phase").GetString());
            Assert.Equal(!row, terminal.GetProperty("success").GetBoolean());
            var warning = Assert.Single(events, e => e.TryGetProperty("message", out var message) &&
                message.GetString()?.Contains(advice) == true);
            Assert.Equal(events[^2], warning);
        }
        else
        {
            var header = row ? "Import completed with errors." : "Import succeeded.";
            Assert.Equal(1, output.Split(header).Length - 1);
            Assert.True(output.IndexOf(advice, StringComparison.Ordinal) < output.IndexOf(header, StringComparison.Ordinal));
            Assert.DoesNotContain("ERROR: ", output);
        }
    }

    [Fact]
    public async Task DuringAShakedown_IsRefused_AndTheImporterIsNotCalled()
    {
        _shakedown = new ActiveFakeShakedownGuard();
        var imported = false;

        var (exit, _, stdout) = await WithStdoutAsync(() => InvokeAsync(
            Path.Combine(_directory.FullName, "report"), report: false, json: true, cleanupFails: false,
            (_, _, _) =>
            {
                imported = true;
                return new ImportResult { Success = true };
            }));

        Assert.NotEqual(0, exit);
        Assert.Contains("refused: shakedown session is active", stdout);
        Assert.False(imported);
    }

    [Fact]
    public async Task ACopy_NeedsOnlyItsTargetConfirmed()
    {
        var imports = 0;
        ImportResult Import(IProgressReporter _)
        {
            imports++;
            return new ImportResult { Success = true };
        }

        (_sourceType, _targetType) = (EnvironmentType.Production, EnvironmentType.Development);
        Assert.Equal(0, (await InvokeCopyAsync(json: false, Import)).Exit);
        Assert.Equal(1, imports);

        (_sourceType, _targetType) = (EnvironmentType.Development, null);
        var (refused, output) = await InvokeCopyAsync(json: false, Import);
        Assert.Equal(11, refused);
        Assert.Contains($"--confirm-env {TestEnvironmentConfirmation.Url}", output);
        Assert.Equal(1, imports);

        Assert.Equal(0, (await InvokeCopyAsync(json: false, Import, "--confirm-env", TestEnvironmentConfirmation.Url)).Exit);
        Assert.Equal(2, imports);
    }

    [Fact]
    public async Task DuringAShakedown_ACopyIsRefused_AndTheImporterIsNotCalled()
    {
        _shakedown = new ActiveFakeShakedownGuard();
        var imported = false;

        var (exit, _, stdout) = await WithStdoutAsync(() => InvokeCopyAsync(json: true, _ =>
        {
            imported = true;
            return new ImportResult { Success = true };
        }));

        Assert.NotEqual(0, exit);
        Assert.Contains("refused: shakedown session is active", stdout);
        Assert.False(imported);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task CompletedCommand_UnconfirmedWrite_RequestsVerification(bool copy, bool deferred, bool json)
    {
        ImportResult Finish(IProgressReporter progress)
        {
            progress.Complete(new MigrationResult
            {
                Success = false, RecordsUnconfirmed = deferred ? 0 : 1, DeferredUpdatesUnconfirmed = deferred ? 1 : 0
            });
            return new ImportResult
            {
                Success = false, RecordsUnconfirmed = deferred ? 0 : 1, DeferredUpdatesUnconfirmed = deferred ? 1 : 0
            };
        }

        var (exit, output) = copy
            ? await InvokeCopyAsync(json, Finish)
            : await InvokeAsync(Path.Combine(_directory.FullName, "report"), false, json, false,
                (_, progress, _) => Finish(progress));

        Assert.Equal(12, exit);
        var terminal = Terminal(output, json, "complete");
        if (json)
        {
            using var receipt = JsonDocument.Parse(terminal);
            Assert.Equal(1, receipt.RootElement.GetProperty("unconfirmedCount").GetInt32());
            Assert.Equal(1, receipt.RootElement.GetProperty(deferred ? "deferredUpdatesUnconfirmed" : "recordsUnconfirmed").GetInt32());
            Assert.Contains("before retrying", receipt.RootElement.GetProperty("guidance").GetString());
        }
        else
        {
            Assert.Contains("1 write(s) unconfirmed", terminal);
            Assert.Contains("Verify the target before retrying", terminal);
        }
    }

    [Theory]
    [CombinatorialFlags]
    public async Task ImportThatEndedWithACancellationNobodyAskedFor_IsNotCalledCancelledByTheUser(bool copy, bool json)
    {
        // A connection that times out surfaces as a cancellation while the caller's token is not cancelled.
        ImportResult TimeOut() => throw new TaskCanceledException();

        var (exit, output) = copy
            ? await InvokeCopyAsync(json, _ => TimeOut())
            : await InvokeAsync(Path.Combine(_directory.FullName, "report"), false, json, false, (_, _, _) => TimeOut());

        Assert.Equal(12, exit);
        var terminal = Terminal(output, json, "error");
        Assert.DoesNotContain("cancelled by user", terminal);
        Assert.Contains("stopped, not by the user", terminal);
        Assert.Contains("timed out", terminal);
        Assert.Contains("Check the target before retrying", terminal);
    }

    [Theory]
    [CombinatorialFlags]
    public async Task ImportWithAnIncompleteRecord_ExitsNonZeroAndCountsIt(bool copy, bool json)
    {
        // The record was written, and then its file and its state change were refused.
        var id = Guid.NewGuid();
        MigrationError Missed(MigrationPhase phase) =>
            new() { Phase = phase, EntityLogicalName = "account", RecordId = id, Message = "Refused by a rule" };
        ImportResult Finish(IProgressReporter progress)
        {
            MigrationError[] errors = [Missed(MigrationPhase.ProcessingFiles), Missed(MigrationPhase.ProcessingStateTransitions)];
            progress.Complete(new MigrationResult
            {
                Success = false, SourceRecordCount = 1, SuccessCount = 1, FailureCount = 2, EntityFailureCount = 0,
                RecordsIncomplete = 1, EmptyTables = ["contact"], SkippedTables = ["task"], Errors = errors
            });
            return new ImportResult { Success = false, RecordsImported = 1, RecordsIncomplete = 1, Errors = errors };
        }

        var (exit, output) = copy
            ? await InvokeCopyAsync(json, Finish)
            : await InvokeAsync(Path.Combine(_directory.FullName, "report"), false, json, false, (_, progress, _) => Finish(progress));

        Assert.Equal(1, exit);
        var terminal = Terminal(output, json, "complete");
        if (json)
        {
            using var receipt = JsonDocument.Parse(terminal);
            var root = receipt.RootElement;
            Assert.False(root.GetProperty("success").GetBoolean());
            Assert.Equal(0, root.GetProperty("recordsFailed").GetInt32());
            Assert.Equal(1, root.GetProperty("recordsIncomplete").GetInt32());
            Assert.Equal("contact", Assert.Single(root.GetProperty("emptyTables").EnumerateArray()).GetString());
            Assert.Equal("task", Assert.Single(root.GetProperty("skippedTables").EnumerateArray()).GetString());
        }
        else
        {
            Assert.Contains("1 imported record(s) incomplete", terminal);
            Assert.Contains("Tables with no records: contact", terminal);
            Assert.Contains("Tables marked skip: task", terminal);
            Assert.DoesNotContain("Import succeeded.", terminal);
            Assert.DoesNotContain("Copy succeeded.", terminal);
        }
    }

    [Theory]
    [CombinatorialFlags]
    public async Task ArchiveWithoutAListedTable_IsRefusedWithTheTableAndTheWaysOut(bool copy, bool json)
    {
        // The importer's own refusal, for a schema that lists a table the data does not have.
        var data = new MigrationData
        {
            Schema = new MigrationSchema { Entities = [new EntitySchema { LogicalName = "contact", PrimaryIdField = "contactid" }] }
        };
        var pool = Mock.Of<IDataverseConnectionPool>();
        var bulk = Mock.Of<IBulkOperationExecutor>(MockBehavior.Strict);
        var prober = new BulkOperationProber(bulk);
        var importer = new TieredImporter(pool, bulk, Mock.Of<ICmtDataReader>(), Mock.Of<IDependencyGraphBuilder>(),
            Mock.Of<IExecutionPlanBuilder>(), Mock.Of<ISchemaValidator>(), new DeferredFieldProcessor(pool, prober),
            new RelationshipProcessor(pool), prober);
        ImportResult Import(IProgressReporter progress) =>
            importer.ImportAsync(data, new ExecutionPlan(), new ImportOptions(), progress).GetAwaiter().GetResult();

        var stdout = Console.Out;
        using var written = new StringWriter();
        int exit;
        string output;
        try
        {
            Console.SetOut(written);
            (exit, output) = copy
                ? await InvokeCopyAsync(json, Import)
                : await InvokeAsync(Path.Combine(_directory.FullName, "report"), false, json, false, (_, progress, _) => Import(progress));
        }
        finally
        {
            Console.SetOut(stdout);
        }

        Assert.Equal(3, exit);
        output += written;
        Assert.Contains("contact", output);
        Assert.Contains("Nothing was imported. Export the archive again.", output);
        Assert.Contains("remove it from the schema", output);
    }

    [Theory]
    [CombinatorialFlags]
    public async Task Copy_WithAnElasticTable_IsRefusedBeforeItReadsAnyData(bool inSource, bool known)
    {
        Func<string, string?> tableTypes = _ => known ? "Elastic" : null;
        if (inSource) _sourceTableTypes = tableTypes;
        else _targetTableTypes = tableTypes;

        var (exit, _, stdout) = await WithStdoutAsync(() => InvokeCopyAsync(true, _ => throw new InvalidOperationException("Unexpected import")));

        Assert.Equal(3, exit);
        Assert.False(_exported);
        using var result = JsonDocument.Parse(stdout);
        var error = result.RootElement.GetProperty("error");
        Assert.Equal("Validation.SchemaInvalid", error.GetProperty("code").GetString());
        Assert.Contains("account", error.GetProperty("message").GetString());
        Assert.Contains($"{(inSource ? "source" : "target")} environment", error.GetProperty("message").GetString());
        Assert.Equal("Nothing was written to the target environment.", error.GetProperty("details").GetString());
    }

    public static TheoryData<bool, bool, Exception, string, int> Refusals()
    {
        var data = new TheoryData<bool, bool, Exception, string, int>();
        foreach (var copy in new[] { false, true })
        foreach (var json in new[] { false, true })
        {
            data.Add(copy, json, new ArchiveValueFormatException("A value is not a number.", "account", "revenue", "money", 1), "Validation.ArchiveValueInvalid", 3);
            data.Add(copy, json, new InvalidDataException("Data archive does not contain data.xml"), "Validation.SchemaInvalid", 3);
            data.Add(copy, json, new System.Xml.XmlException("Unexpected end of file."), "Validation.SchemaInvalid", 3);
            data.Add(copy, json, new SchemaMismatchException("Missing column address", new() { ["account"] = ["address"] }), "Validation.SchemaInvalid", 3);
            data.Add(copy, json, new ImportRefusedException("ModeNotImplemented", "Unsupported import mode."), "Validation.SchemaInvalid", 3);
            data.Add(copy, json, new PPDS.Dataverse.Security.DataverseConnectionException("Could not connect."), "Connection.Failed", 4);
            data.Add(copy, json, new InvalidOperationException("Something else."), "Operation.Internal", 2);
        }
        return data;
    }

    // Before a write nothing can be partly done, so the error is reported by its code, as every other command does (#2118).
    [Theory]
    [MemberData(nameof(Refusals), DisableDiscoveryEnumeration = true)]
    public async Task AnErrorBeforeTheFirstWrite_HasItsCodeAndItsExitCode(bool copy, bool json, Exception error, string code, int expected)
    {
        var (exit, stderr, stdout) = await WithStdoutAsync(() => copy
            ? InvokeCopyAsync(json, _ => throw error)
            : InvokeAsync(Path.Combine(_directory.FullName, "report"), false, json, false, (_, _, _) => throw error));

        Assert.Equal(expected, exit);
        if (json)
        {
            using var result = JsonDocument.Parse(stdout);
            var reported = result.RootElement.GetProperty("error");
            Assert.Equal((code, error.Message), (reported.GetProperty("code").GetString(), reported.GetProperty("message").GetString()));
            Assert.Contains("Nothing was written", reported.GetProperty("details").GetString());
        }
        else
        {
            Assert.Contains($"Error: {error.Message}", stderr);
            Assert.Contains($"  Code: {code}", stderr);
            Assert.Contains("Nothing was written to the target environment.", stderr);
        }
    }

    [Theory]
    [CombinatorialFlags]
    public async Task AnImport_StopsAtTheFirstError_UnlessToldToContinue(bool copy, bool continueOnError)
    {
        string[] options = continueOnError ? ["--continue-on-error"] : [];
        ImportResult Done() => new() { Success = true };

        var (exit, _) = copy
            ? await InvokeCopyAsync(false, _ => Done(), options)
            : await InvokeAsync(Path.Combine(_directory.FullName, "report"), false, false, false, (_, _, _) => Done(), options);

        Assert.Equal(0, exit);
        Assert.Equal(continueOnError, _importOptions!.ContinueOnError);
    }

    // An importer that has reported its counts has started to write, so an error after that must not deny it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnImportThatFailsAfterItReportedItsCounts_DoesNotSayThatNothingWasWritten(bool json)
    {
        var (exit, stderr, stdout) = await WithStdoutAsync(() => InvokeAsync(
            Path.Combine(_directory.FullName, "report"), false, json, false, (_, progress, _) =>
            {
                ((IProgress<ImportResult>)progress).Report(new ImportResult { RecordsImported = 1 });
                throw new InvalidOperationException("The import broke.");
            }));

        Assert.Equal(2, exit);
        Assert.Contains("The import broke.", stderr);
        Assert.DoesNotContain("Nothing was written", stderr + stdout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABatchRefusedAsAWhole_IsExplained(bool copy)
    {
        ImportResult Refused() => new()
        {
            Errors = new[]
            {
                new MigrationError { EntityLogicalName = "account", Message = "Refused.", RefusedBatch = new(2, NothingWritten: true, HasIdInError: false) },
                new MigrationError { EntityLogicalName = "account", Message = "Refused.", RefusedBatch = new(2, NothingWritten: true, HasIdInError: false) }
            },
            EntityResults = new[] { new EntityImportResult { FailureCount = 2 } }
        };

        var (exit, output) = copy
            ? await InvokeCopyAsync(false, _ => Refused())
            : await InvokeAsync(Path.Combine(_directory.FullName, "report"), false, false, false, (_, _, _) => Refused());

        Assert.Equal(1, exit);
        Assert.Contains("2 of these records were in a batch that Dataverse refused as a whole.", output);
        Assert.Contains("Nothing in such a batch was written.", output);
        Assert.Contains("--continue-on-error", output);
        Assert.DoesNotContain("--batch-size", output);
    }

    // Closing the connections can fail after the import: then something was written, and the error must not deny it.
    [Fact]
    public async Task ACopyThatFailsAfterTheImport_DoesNotSayThatNothingWasWritten()
    {
        _failOnClose = true;

        var (exit, output) = await InvokeCopyAsync(false, _ => new ImportResult { Success = true, RecordsImported = 1 });

        Assert.Equal(2, exit);
        Assert.Contains("Copy failed", output);
        Assert.DoesNotContain("Nothing was written", output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefusedRecords_AreCountedAndExplainedInTheResult(bool copy)
    {
        var refused = Guid.NewGuid();
        ImportResult Finish(IProgressReporter progress)
        {
            var errors = Enumerable.Range(0, 150).Select(i => new MigrationError
            {
                EntityLogicalName = "account", RecordIndex = i, RecordId = i == 0 ? refused : Guid.NewGuid(), ErrorCode = -2147220891,
                Phase = MigrationPhase.Importing, Message = "Region is required"
            }).Reverse().ToArray();
            progress.Complete(new MigrationResult { Success = false, SuccessCount = 50, FailureCount = 150, Errors = errors });
            return new ImportResult
            {
                Success = false, SourceRecordCount = 200, RecordsImported = 50, Errors = errors,
                EntityResults = [new EntityImportResult
                {
                    EntityLogicalName = "account", RecordCount = 200, SuccessCount = 50, CreatedCount = 20, UpdatedCount = 30, FailureCount = 150
                }]
            };
        }

        var reportBase = Path.Combine(_directory.FullName, "report");
        await using var paths = new ImportOutputManager(reportBase);
        var (exit, _) = copy
            ? await InvokeCopyAsync(true, Finish)
            : await InvokeAsync(reportBase, true, true, false, (_, progress, _) => Finish(progress));

        Assert.Equal(1, exit);
        var error = _result.GetProperty("error");
        Assert.Equal("Operation.PartialFailure", error.GetProperty("code").GetString());
        Assert.Contains("150 of 200 record(s) failed", error.GetProperty("message").GetString());
        Assert.Contains("First error: Region is required.", error.GetProperty("message").GetString());
        var data = _result.GetProperty("data");
        Assert.Equal(50, data.GetProperty("recordsImported").GetInt32());
        Assert.Equal(150, data.GetProperty("recordsFailed").GetInt32());
        Assert.Equal((20, 30), (data.GetProperty("createdCount").GetInt32(), data.GetProperty("updatedCount").GetInt32()));
        Assert.Equal(150, Assert.Single(data.GetProperty("entities").EnumerateArray()).GetProperty("failedCount").GetInt32());
        // The list is cut and says so.
        Assert.Equal(100, data.GetProperty("errors").GetArrayLength());
        Assert.Equal(50, data.GetProperty("errorsOmitted").GetInt32());
        var first = data.GetProperty("errors")[0];
        Assert.Equal(refused, first.GetProperty("recordId").GetGuid());
        Assert.Equal("Region is required", first.GetProperty("message").GetString());
        Assert.Equal("Data.RowRefused", first.GetProperty("errorCode").GetString());
        if (copy)
        {
            Assert.Equal(2, data.GetProperty("recordsExported").GetInt32());
            Assert.False(data.TryGetProperty("errorReport", out _));
        }
        else
        {
            var report = data.GetProperty("errorReport");
            Assert.Equal(paths.ErrorsPath, report.GetProperty("errorsPath").GetString());
            Assert.Equal(paths.SummaryPath, report.GetProperty("summaryPath").GetString());
        }
    }

    public static TheoryData<bool, bool, Exception, string, int> Stops()
    {
        var data = new TheoryData<bool, bool, Exception, string, int>();
        foreach (var copy in new[] { false, true })
        foreach (var rowFailed in new[] { false, true })
        {
            Exception Lost() => new PPDS.Dataverse.Security.DataverseConnectionException("The connection was lost.");
            data.Add(copy, rowFailed, Lost(), "Connection.Failed", 4);
            data.Add(copy, rowFailed, new ImportFailureException(new MigrationError { Message = "Client release failed" }, cause: Lost()), "Connection.Failed", 4);
            var unanswered = new TimeoutException("No answer.");
            unanswered.Data[ExceptionMapper.WriteNotAnsweredKey] = true;
            data.Add(copy, rowFailed, unanswered, "Operation.WriteNotConfirmed", 12);
            // Exit code 3 says that nothing was changed, which is not true after the first write.
            if (!rowFailed) data.Add(copy, rowFailed, new ArgumentException("Not a valid value."), "Operation.Internal", 2);
            data.Add(copy, rowFailed, new InvalidOperationException("Something else."), rowFailed ? "Operation.PartialFailure" : "Operation.Internal", rowFailed ? 1 : 2);
        }
        return data;
    }

    // The importer returns after a stop. The result has what stopped it and the counts until then.
    [Theory]
    [MemberData(nameof(Stops), DisableDiscoveryEnumeration = true)]
    public async Task AnImportThatStopped_EndsWithTheCodeOfWhatStoppedIt(bool copy, bool rowFailed, Exception stop, string code, int expected)
    {
        ImportResult Finish(IProgressReporter progress)
        {
            progress.Error(stop, "Import failed");
            return new ImportResult
            {
                Success = false, SourceRecordCount = 5, RecordsImported = 3, RecordsNotAttempted = 1,
                Errors = [new MigrationError { Message = stop.Message }],
                EntityResults = [new EntityImportResult { EntityLogicalName = "account", RecordCount = 5, SuccessCount = 3, FailureCount = rowFailed ? 1 : 0 }]
            };
        }

        var (exit, stderr) = copy
            ? await InvokeCopyAsync(true, Finish)
            : await InvokeAsync(Path.Combine(_directory.FullName, "report"), false, true, false, (_, progress, _) => Finish(progress));

        Assert.Equal(expected, exit);
        Terminal(stderr, true, "error");
        Assert.Equal(code, _result.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains(stop.Message, _result.GetProperty("error").GetProperty("message").GetString());
        var data = _result.GetProperty("data");
        Assert.Equal(3, data.GetProperty("recordsImported").GetInt32());
        Assert.Equal(1, data.GetProperty("recordsNotAttempted").GetInt32());
        // What stopped the import is the error of the result, not of a record.
        Assert.Empty(data.GetProperty("errors").EnumerateArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWriteWithoutAnAnswer_DecidesTheExitCode_WhateverElseFailed(bool copy)
    {
        _failOnClose = copy;
        ImportResult Finish(IProgressReporter progress)
        {
            progress.Complete(new MigrationResult { Success = false, RecordsUnconfirmed = 1 });
            return new ImportResult { Success = false, RecordsImported = 1, RecordsUnconfirmed = 1, RelationshipsFailed = 1 };
        }

        var (exit, _) = copy
            ? await InvokeCopyAsync(true, Finish)
            : await InvokeAsync(Path.Combine(_directory.FullName, "report"), false, true, cleanupFails: true, (_, progress, _) => Finish(progress));

        Assert.Equal(12, exit);
        Assert.Equal("Data.WriteUnconfirmed", _result.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(1, _result.GetProperty("data").GetProperty("recordsUnconfirmed").GetInt32());
    }

    [Fact]
    public async Task ACopyThatFails_NeverSaysSuccessBefore()
    {
        var (_, stderr) = await InvokeCopyAsync(true, progress =>
        {
            progress.Complete(new MigrationResult { Success = false, FailureCount = 1 });
            return new ImportResult { Success = false, EntityResults = [new EntityImportResult { FailureCount = 1 }] };
        });

        var events = ParseEvents(stderr);
        Assert.DoesNotContain(events, e => e.TryGetProperty("success", out var success) && success.GetBoolean());
        Assert.Contains(events, e => e.TryGetProperty("message", out var message) && message.GetString() == "Export finished: 2 record(s) read from the source.");
        Terminal(stderr, true, "complete");
    }

    [Fact]
    public async Task ACopyWhoseConnectionsCannotBeClosed_NeverSaysSuccess()
    {
        _failOnClose = true;

        var (exit, stderr) = await InvokeCopyAsync(true, progress =>
        {
            progress.Complete(new MigrationResult { Success = true, SuccessCount = 1 });
            return new ImportResult { Success = true, RecordsImported = 1 };
        });

        Assert.Equal(2, exit);
        Terminal(stderr, true, "error");
        Assert.Equal(1, _result.GetProperty("data").GetProperty("recordsImported").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACopyWhoseSourceCannotBeRead_NamesTheTables(bool json)
    {
        _export = progress =>
        {
            progress.Error(new InvalidOperationException("account.revenue refused"), "Export failed");
            return new ExportResult
            {
                Success = false, Errors = [new MigrationError { EntityLogicalName = "account", Message = "account.revenue refused" }]
            };
        };

        var (exit, stderr) = await InvokeCopyAsync(json, _ => throw new InvalidOperationException("Unexpected import"));

        Assert.Equal(2, exit);
        Terminal(stderr, json, "error");
        if (!json) return;
        var error = _result.GetProperty("error");
        Assert.Equal("Data.ExportFailed", error.GetProperty("code").GetString());
        Assert.Contains("Nothing was written to the target environment.", error.GetProperty("message").GetString());
        Assert.DoesNotContain("ppds-copy-", _result.GetRawText());
        Assert.Equal("account", Assert.Single(_result.GetProperty("results").EnumerateArray()).GetProperty("name").GetString());
    }

    // Before the import nothing can have been written, whoever ended the command.
    [Theory]
    [CombinatorialFlags]
    public async Task ACopyThatEndsDuringTheExport_SaysThatNothingWasWritten(bool byUser, bool json)
    {
        _export = _ =>
        {
            if (byUser) _copyCancellation.Cancel();
            throw new TaskCanceledException();
        };

        var (exit, stderr, stdout) = await WithStdoutAsync(() => InvokeCopyAsync(json, _ => throw new InvalidOperationException("Unexpected import")));

        Assert.Equal(byUser ? 2 : 4, exit);
        var said = json ? stdout : stderr;
        Assert.Contains(byUser ? "Operation.Cancelled" : "Connection.Timeout", said);
        Assert.Contains(byUser ? "Copy cancelled by user." : "ended without an answer", said);
        Assert.Contains("Nothing was written to the target environment.", said);
    }

    [Fact]
    public async Task ACancelledCopy_KeepsItsCounts()
    {
        var (exit, stderr) = await InvokeCopyAsync(true, progress =>
        {
            ((IProgress<ImportResult>)progress).Report(new ImportResult { RecordsImported = 7 });
            _copyCancellation.Cancel();
            throw new OperationCanceledException();
        });

        Assert.Equal(2, exit);
        Assert.Contains("Copy cancelled by user.", Terminal(stderr, true, "error"));
        Assert.Equal("Operation.Cancelled", _result.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(7, _result.GetProperty("data").GetProperty("recordsImported").GetInt32());
    }

    private static async Task<(int Exit, string Stderr, string Stdout)> WithStdoutAsync(Func<Task<(int Exit, string Output)>> run)
    {
        var original = Console.Out;
        using var stdout = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            var (exit, stderr) = await run();
            return (exit, stderr, stdout.ToString());
        }
        finally
        {
            Console.SetOut(original);
        }
    }

    private sealed class FailsOnClose : IShakedownGuard, IDisposable
    {
        public void EnsureCanMutate(string operationDescription) { }
        public void Dispose() => throw new IOException("The connection could not be closed.");
    }

    private sealed class CombinatorialFlagsAttribute : Xunit.Sdk.DataAttribute
    {
        public override IEnumerable<object[]> GetData(System.Reflection.MethodInfo testMethod) =>
            from copy in new[] { false, true }
            from json in new[] { false, true }
            select new object[] { copy, json };
    }

    private Func<string, string?>? _sourceTableTypes;
    private Func<string, string?>? _targetTableTypes;
    private bool _exported;
    private Func<IProgressReporter, ExportResult>? _export;
    private readonly CancellationTokenSource _copyCancellation = new();

    // The result that the last run with JSON output wrote to stdout.
    private JsonElement _result;

    // With JSON output, stdout has one envelope and nothing else, and its error code decides the exit code (#2507).
    private static JsonElement AssertOneResult(string stdout, int exit)
    {
        var line = Assert.Single(stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var result = JsonSerializer.Deserialize<JsonElement>(line);
        Assert.Equal("2.0", result.GetProperty("version").GetString());
        Assert.Equal(exit == 0, result.GetProperty("success").GetBoolean());
        Assert.Equal(exit != 0, result.TryGetProperty("error", out var error));
        if (exit != 0)
        {
            var code = error.GetProperty("code").GetString()!;
            Assert.True(ErrorExitCodes.All.ContainsKey(code), code);
            Assert.Equal(ErrorExitCodes.Of(code), exit);
        }
        return result;
    }

    private async Task<(int Exit, string Output)> InvokeCopyAsync(bool json, Func<IProgressReporter, ImportResult> finish, params string[] options)
    {
        var schemaPath = Path.Combine(_directory.FullName, "schema.xml");
        File.WriteAllText(schemaPath, """<entities><entity name="account"/></entities>""");
        var exporter = new Mock<IExporter>(MockBehavior.Strict);
        exporter.Setup(e => e.ExportAsync(schemaPath, It.IsAny<string>(), It.IsAny<ExportOptions>(),
                It.IsAny<IProgressReporter>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string path, ExportOptions _, IProgressReporter progress, CancellationToken _) =>
            {
                _exported = true;
                if (_export is not null) return Task.FromResult(_export(progress));
                File.WriteAllText(path, "synthetic payload");
                // As the exporter does: its own success, before the copy has written anything.
                progress.Complete(new MigrationResult { Success = true, SuccessCount = 2 });
                return Task.FromResult(new ExportResult { Success = true, EntitiesExported = 1, RecordsExported = 2 });
            });
        var importer = new Mock<IImporter>(MockBehavior.Strict);
        importer.Setup(i => i.ImportAsync(It.IsAny<string>(), It.IsAny<ImportOptions>(),
                It.IsAny<IProgressReporter>(), It.IsAny<CancellationToken>()))
            .Returns((string path, ImportOptions importOptions, IProgressReporter progress, CancellationToken _) =>
            {
                _importOptions = importOptions;
                Assert.Equal("synthetic payload", File.ReadAllText(path));
                return Task.FromResult(finish(progress));
            });

        ServiceProvider Provider<T>(T instance, string url, EnvironmentType? type, Func<string, string?>? tableTypes) where T : class =>
            new ServiceCollection().AddEnvironmentConfirmation(type).AddSingleton(instance)
                .AddSingleton(_ => new Mock<IDataverseConnectionPool>().AnswerTableTypes(tableTypes).Object).AddSingleton<IShakedownGuard>(_ => _failOnClose ? new FailsOnClose() : _shakedown).AddSingleton(new ResolvedConnectionInfo
            {
                Profile = new AuthProfile(), EnvironmentUrl = url
            }).BuildServiceProvider();

        const string source = "https://source.invalid", target = "https://target.invalid";
        var parsed = CopyCommand.Create(
                () => Provider(exporter.Object, source, _sourceType, _sourceTableTypes),
                () => Provider(importer.Object, target, _targetType, _targetTableTypes))
            .Parse(["--schema", schemaPath, "--temp-dir", _directory.FullName, "--source-env", source,
                "--target-env", target, "--output-format", json ? "json" : "text", .. options]);
        Assert.Empty(parsed.Errors);
        using var output = new StringWriter();
        using var result = new StringWriter();
        var (stdout, stderr) = (Console.Out, Console.Error);
        int exit;
        try
        {
            Console.SetOut(result);
            Console.SetError(output);
            exit = await parsed.InvokeAsync(cancellationToken: _copyCancellation.Token);
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
        stdout.Write(result);
        Assert.Empty(Directory.GetFiles(_directory.FullName, "ppds-copy-*.zip"));
        if (json) _result = AssertOneResult(result.ToString(), exit);
        return (exit, output.ToString());
    }

    // The command reads the archive's schema before it connects, so the archive needs one it can read.
    private string CreateArchive()
    {
        var file = Path.Combine(_directory.FullName, "package.zip");
        using var archive = ZipFile.Open(file, ZipArchiveMode.Create);
        using var schema = new StreamWriter(archive.CreateEntry("data_schema.xml").Open());
        schema.Write("""
            <entities>
              <entity name="account" displayname="Account" etc="1" primaryidfield="accountid" primarynamefield="name">
                <fields><field name="name" displayname="Name" type="string" /></fields>
              </entity>
            </entities>
            """);
        return file;
    }

    private async Task<(int Exit, string Output)> InvokeAsync(string reportBase, bool report, bool json, bool cleanupFails,
        Func<ImportOptions, IProgressReporter, CancellationTokenSource, ImportResult> import, params string[] extra)
    {
        var file = CreateArchive();

        var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
        pool.SetupGet(p => p.SourceCount).Returns(1);
        pool.Setup(p => p.GetTotalRecommendedParallelism()).Returns(2);
        pool.Setup(p => p.ExecuteAsync(It.IsAny<WhoAmIRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WhoAmIResponse { Results = { ["UserId"] = Guid.NewGuid() } });
        pool.Setup(p => p.DisposeAsync()).Returns(() => cleanupFails
            ? ValueTask.FromException(new IOException("private-cleanup-details"))
            : ValueTask.CompletedTask);

        using var cancellation = new CancellationTokenSource();
        var importer = new Mock<IImporter>(MockBehavior.Strict);
        importer.Setup(i => i.ImportAsync(file, It.IsAny<ImportOptions>(),
                It.IsAny<IProgressReporter>(), It.IsAny<CancellationToken>()))
            .Returns((string _, ImportOptions options, IProgressReporter progress, CancellationToken _) =>
            {
                _importOptions = options;
                Assert.Equal(report, options.OutputManager != null);
                options.OutputManager?.LogProgress("start");
                return Task.FromResult(import(options, progress, cancellation));
            });

        var services = new ServiceCollection();
        services.AddEnvironmentConfirmation();
        services.AddSingleton<IDataverseConnectionPool>(_ => pool.Object);
        services.AddSingleton(importer.Object);
        services.AddSingleton(_shakedown);
        services.AddSingleton(new ResolvedConnectionInfo
        {
            Profile = new AuthProfile(), EnvironmentUrl = "https://test.invalid"
        });

        var command = ImportCommand.Create(() => Task.FromResult(services.BuildServiceProvider()));
        var args = new List<string> { "--data", file };
        args.AddRange(extra);
        if (json) args.AddRange(new[] { "--output-format", "json" });
        if (report) args.AddRange(new[] { "--error-report", reportBase + ".json" });
        var parsed = command.Parse(args.ToArray());
        Assert.Empty(parsed.Errors);

        using var output = new StringWriter();
        using var result = new StringWriter();
        var (stdout, stderr) = (Console.Out, Console.Error);
        int exit;
        try
        {
            Console.SetOut(result);
            Console.SetError(output);
            exit = await parsed.InvokeAsync(cancellationToken: cancellation.Token);
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
        stdout.Write(result);
        if (json) _result = AssertOneResult(result.ToString(), exit);

        // A shakedown refuses the import before a connection is opened, so there is none to close.
        pool.Verify(p => p.DisposeAsync(), _shakedown is InactiveFakeShakedownGuard ? Times.Once() : Times.Never());
        Assert.DoesNotContain("private-cleanup-details", output.ToString());
        Assert.Equal(cleanupFails, output.ToString().Contains("Connection cleanup failed"));
        return (exit, output.ToString());
    }

    private static JsonElement[] ParseEvents(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();

    // Returns the single terminal event, or the whole text output after checking its single error.
    private static string Terminal(string output, bool json, string phase)
    {
        if (!json)
        {
            Assert.Equal(phase == "error" ? 1 : 0, output.Split("ERROR: ").Length - 1);
            return output;
        }

        var events = ParseEvents(output);
        var terminal = Assert.Single(events, e => e.GetProperty("phase").GetString() is "complete" or "error");
        Assert.Equal(events[^1], terminal);
        Assert.Equal(phase, terminal.GetProperty("phase").GetString());
        return terminal.GetRawText();
    }

    private static ImportResult FinishImport(IProgressReporter progress, Scenario scenario, string summary)
    {
        if (scenario is Scenario.Partial or Scenario.StreamFailure)
        {
            var partial = new ImportResult
            {
                Success = false, RecordsImported = 1, SourceRecordCount = 2, RecordsUpdated = 2,
                RelationshipsProcessed = 3, RelationshipsFailed = 1
            };
            progress.Error(new InvalidOperationException("original failure"), "Import failed");
            if (scenario == Scenario.StreamFailure)
            {
                ((IProgress<ImportResult>)progress).Report(partial);
                throw new IOException("error stream failed");
            }
            return partial;
        }

        var success = scenario is not (Scenario.Rejected or Scenario.RejectedWithConflict);
        var result = new ImportResult
        {
            Success = success, RecordsImported = 1, SourceRecordCount = success ? 1 : 2
        };
        if (!success)
        {
            result.Errors = [new MigrationError { EntityLogicalName = "account", Message = "Region is required" }];
            result.EntityResults = [new EntityImportResult
            {
                EntityLogicalName = "account", RecordCount = 2, SuccessCount = 1, FailureCount = 1,
                Errors = result.Errors
            }];
        }
        progress.Complete(new MigrationResult
        {
            Success = success, SuccessCount = 1, FailureCount = success ? 0 : 1, Errors = result.Errors
        });
        if (scenario is Scenario.LateSummaryConflict or Scenario.RejectedWithConflict)
            File.WriteAllText(summary, "late");

        return result;
    }

    private static void AssertFiles(ImportOutputManager paths, Scenario scenario, bool report)
    {
        var streams = report && scenario is not (Scenario.Invalid or Scenario.SchemaMismatch or Scenario.Cancelled or Scenario.OccupiedReport);
        Assert.Equal(streams, File.Exists(paths.ProgressPath));
        Assert.Equal(streams, File.Exists(paths.ErrorsPath));
        Assert.Equal(report && scenario is not (Scenario.Invalid or Scenario.SchemaMismatch or Scenario.Cancelled or Scenario.CancelledAfterWrite or Scenario.CancelledWithReceipt or Scenario.FileReportFailure or Scenario.StreamFailure or Scenario.CancelledSummary),
            File.Exists(paths.SummaryPath));
        if (scenario == Scenario.OccupiedReport) Assert.Equal("original", File.ReadAllText(paths.SummaryPath));
        if (scenario is Scenario.LateSummaryConflict or Scenario.RejectedWithConflict)
            Assert.Equal("late", File.ReadAllText(paths.SummaryPath));
    }

    public void Dispose()
    {
        _copyCancellation.Dispose();
        _directory.Delete(recursive: true);
    }
}
