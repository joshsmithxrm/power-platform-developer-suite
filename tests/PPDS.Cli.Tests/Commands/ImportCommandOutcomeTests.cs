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
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Import;
using PPDS.Migration.Progress;
using Xunit;

namespace PPDS.Cli.Tests.Commands;

[Collection(nameof(ConsoleCaptureCollection))]
public sealed class ImportCommandOutcomeTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ppds-import-");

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
        var file = Path.Combine(_directory.FullName, "package.zip");
        using (ZipFile.Open(file, ZipArchiveMode.Create)) { }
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
        services.AddSingleton<IDataverseConnectionPool>(_ => pool.Object);
        services.AddSingleton(importer.Object);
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
        var stderr = Console.Error;
        int exit;
        try
        {
            Console.SetError(output);
            exit = await parsed.InvokeAsync(cancellationToken: cancellation.Token);
        }
        finally
        {
            Console.SetError(stderr);
        }

        pool.Verify(p => p.DisposeAsync(), Times.Once);
        importer.Verify(i => i.ImportAsync(file, It.IsAny<ImportOptions>(),
            It.IsAny<IProgressReporter>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(scenario is Scenario.Invalid or Scenario.SchemaMismatch or Scenario.Cancelled or Scenario.OccupiedReport ? 0 : 1, writes);
        Assert.Equal(scenario == Scenario.Success && !cleanupFails ? 0 : 2, exit);
        AssertFiles(paths, scenario, report);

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
            var terminal = Assert.Single(events, e => e.GetProperty("phase").GetString() is "complete" or "error");
            Assert.Equal(events[^1], terminal);
            Assert.Equal(completed ? "complete" : "error", terminal.GetProperty("phase").GetString());
            text = terminal.GetRawText();
        }
        else
        {
            Assert.Equal(completed && scenario == Scenario.Success, text.Contains("Import succeeded."));
            Assert.Equal(completed && scenario == Scenario.Rejected, text.Contains("Import completed with errors."));
            Assert.Equal(completed || scenario == Scenario.SchemaMismatch ? 0 : 1, text.Split("ERROR: ").Length - 1);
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
            Assert.Contains("Failed association operations: 1", text);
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

    public void Dispose() => _directory.Delete(recursive: true);
}
