using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Moq;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Progress;
using PPDS.Migration.Analysis;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Import.Handlers;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using Xunit;

namespace PPDS.Migration.Tests.Import;

[Trait("Category", "Unit")]
public class TieredImporterTests
{
    [Theory]
    [InlineData("Processing tier 0:", 0)]
    [InlineData("Processing tier 1:", 1)]
    [InlineData("Tier 1 completed:", 2)]
    [InlineData("Starting deferred", 3)]
    public async Task ReportInterruption_RetainsOnlyFinishedTiers(string checkpoint, int finished)
    {
        var names = new[] { "account", "contact", "lead" };
        SetupSchemaValidatorNoMismatches();
        foreach (var name in names) SetupBulkUpsertSuccess(name, 1);
        var data = CreateMultiEntityMigrationData(names.ToDictionary(name => name,
            name => new List<Entity> { new(name, Guid.NewGuid()) }));
        var plan = new ExecutionPlan
        {
            Tiers = names.Select((name, i) => new ImportTier { TierNumber = i, Entities = [name] }).ToArray()
        };
        using var root = new TemporaryReportDirectory();
        using var output = new ImportOutputManager(Path.Combine(root.Path, "run"), (writer, line) =>
        {
            if (line.Contains(checkpoint, StringComparison.Ordinal))
                throw new IOException("report interrupted");
            writer.WriteLine(line);
        });
        var result = await _sut.ImportAsync(data, plan, new ImportOptions
        {
            OutputManager = output, ErrorCallback = output.LogError, RespectDisablePluginsSetting = false
        });
        Assert.False(result.Success);
        Assert.Single(result.Warnings, warning => warning.Code == "REPORT_INCOMPLETE");
        Assert.Equal(finished, result.EntityResults.Count);
        Assert.Equal(finished, result.RecordsImported);
        Assert.Equal(finished, result.TiersProcessed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationAfterTier_ReportsSettledWorkAfterRestoration(bool brokenObserver)
    {
        SetupSchemaValidatorNoMismatches();
        SetupBulkUpsertSuccess("account", 1);
        var data = CreateMultiEntityMigrationData(new[] { "account", "contact" }.ToDictionary(
            name => name, name => new List<Entity> { new(name, Guid.NewGuid()) }));
        var schema = data.Schema.Entities.First(e => e.LogicalName == "account");
        schema.DisablePlugins = true;
        schema.ObjectTypeCode = 1;
        var steps = new[] { Guid.NewGuid() };
        _pluginStepManager.Setup(p => p.GetActivePluginStepsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(steps);
        _pluginStepManager.Setup(p => p.EnablePluginStepsAsync(steps, CancellationToken.None))
            .ThrowsAsync(new IOException("synthetic restoration failure"));
        var progress = new Mock<IProgressReporter>();
        using var cts = new CancellationTokenSource();
        var cancellation = new OperationCanceledException(cts.Token);
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message != null && e.Message.StartsWith("Processing tier 1"))))
            .Callback(() => cts.Cancel()).Throws(cancellation);
        ImportResult? captured = null;
        var receiver = progress.As<IProgress<ImportResult>>();
        receiver.Setup(p => p.Report(It.IsAny<ImportResult>())).Callback<ImportResult>(receipt =>
        {
            captured = receipt;
            if (brokenObserver) throw new IOException("observer unavailable");
        });

        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sut.ImportAsync(
            data, CreateMultiTierPlan(["account"], ["contact"]), new ImportOptions(), progress.Object, cts.Token));

        Assert.Same(cancellation, thrown);
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(steps, CancellationToken.None), Times.Once);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
        receiver.Verify(p => p.Report(It.IsAny<ImportResult>()), Times.Once);
        Assert.NotNull(captured);
        Assert.False(captured.Success);
        Assert.Equal(1, captured.TiersProcessed);
        Assert.Equal(1, captured.RecordsImported);
        Assert.Empty(captured.Errors);
        Assert.Contains(captured.Warnings, w => w.Code == ImportWarningCodes.PluginReenableFailed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedErrorStream_RetainsFileUploadFailure(bool continueOnError)
    {
        SetupSchemaValidatorNoMismatches();
        SetupBulkUpsertSuccess("account", 1);
        var id = Guid.NewGuid();
        var data = CreateMigrationData("account", [new Entity("account", id)]);
        data.FileData = new Dictionary<string, IReadOnlyList<FileColumnData>>
        {
            ["account"] = [new FileColumnData { RecordId = id, FieldName = "attachment", FileName = "note.txt", Data = [42] }]
        };
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(q => q.RequestName == "InitializeFileBlocksUpload"),
            It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("rejected file"));
        _connectionPool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(client.Object);
        var importer = new TieredImporter(_connectionPool.Object, _bulkExecutor.Object, _dataReader.Object,
            _graphBuilder.Object, _planBuilder.Object, _schemaValidator.Object, _deferredFieldProcessor,
            _relationshipProcessor, _prober,
            fileColumnProcessor: new FileColumnProcessor(new FileColumnTransferHelper(_connectionPool.Object)));
        using var root = new TemporaryReportDirectory();
        using var output = new ImportOutputManager(Path.Combine(root.Path, "run"), (writer, line) =>
        {
            if (line.StartsWith('{')) throw new IOException("private-output-path");
            writer.WriteLine(line);
        });
        var options = new ImportOptions
        {
            OutputManager = output, ErrorCallback = output.LogError, ContinueOnError = continueOnError
        };

        var receipt = await ObserveReportFailureAsync(importer, data, CreateSingleTierPlan("account"),
            options, true, new StringWriter());

        client.Verify(c => c.ExecuteAsync(It.Is<OrganizationRequest>(q => q.RequestName == "InitializeFileBlocksUpload"),
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(receipt.Success);
        Assert.Equal(1, receipt.RecordsImported);
        Assert.Contains(receipt.Warnings, w => w.Code == "REPORT_INCOMPLETE");
        Assert.Contains(receipt.Warnings, w => w.Code == "FILE_UPLOAD_FAILED");
        var failure = Assert.Single(receipt.Errors);
        Assert.Equal(id, failure.RecordId);
        Assert.Contains("rejected file", failure.Message);
        Assert.False(File.Exists(output.SummaryPath));
    }

    [Fact]
    public async Task TierSummaryInterruption_SurvivesFailingTeamWarningNotice()
    {
        SetupSchemaValidatorNoMismatches();
        SetupBulkUpsertSuccess("account", 1);
        var data = CreateMigrationData("account",
        [
            new Entity("account", Guid.NewGuid()) { ["ownerid"] = new EntityReference("team", Guid.NewGuid()) { Name = "Sales" } }
        ]);
        using var root = new TemporaryReportDirectory();
        using var output = new ImportOutputManager(Path.Combine(root.Path, "run"), (writer, line) =>
        {
            if (line.Contains("Tier 0 completed", StringComparison.Ordinal))
                throw new IOException("private-output-path");
            writer.WriteLine(line);
        });
        var progress = new Mock<IProgressReporter>();
        var notice = (ProgressEventArgs e) => e.Message != null && e.Message.StartsWith("Warning: account:", StringComparison.Ordinal);
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => notice(e))))
            .Throws(new InvalidOperationException("Synthetic progress observer failure"));
        var reported = new List<Exception>();
        progress.Setup(p => p.Error(It.IsAny<Exception>(), It.IsAny<string?>()))
            .Callback<Exception, string?>((ex, _) => reported.Add(ex));

        var result = await _sut.ImportAsync(data, CreateSingleTierPlan("account"), new ImportOptions
        {
            OutputManager = output, ErrorCallback = output.LogError, RespectDisablePluginsSetting = false
        }, progress.Object);

        // The notice was attempted once while the progress-log interruption unwound, and did not replace it.
        progress.Verify(p => p.Report(It.Is<ProgressEventArgs>(e => notice(e))), Times.Once);
        var first = Assert.Single(reported);
        Assert.NotNull(output.IdentifyWriteFailure(first));
        Assert.False(result.Success);
        Assert.Equal(1, result.TiersProcessed);
        Assert.Equal(1, result.RecordsImported);
        Assert.Empty(result.Errors);
        Assert.Single(result.Warnings, w => w.Code == ImportWarningCodes.TeamReferenceNotImported && w.Entity == "account");
        Assert.Single(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
        Assert.DoesNotContain(result.Warnings, w => w.Message.Contains("Synthetic"));
    }

    public enum LaterFileOutcome { Completed, Cancelled, StreamFailure }

    public static IEnumerable<object[]> ContinuedFileRejectionCases()
    {
        foreach (var later in Enum.GetValues<LaterFileOutcome>())
        foreach (var row in new[] { false, true })
        foreach (var report in new[] { false, true })
        {
            if (later == LaterFileOutcome.StreamFailure && !report)
                continue;
            yield return new object[] { later, row, report };
        }
    }

    [Theory]
    [MemberData(nameof(ContinuedFileRejectionCases))]
    public async Task ContinuedFileRejection_CarriesOneSanitizedWarningPastLaterOutcome(
        LaterFileOutcome later, bool row, bool report)
    {
        SetupSchemaValidatorNoMismatches();
        var rows = new List<Entity> { new("account", Guid.NewGuid()) };
        if (row) rows.Add(new Entity("account", Guid.NewGuid()));
        var data = CreateMigrationData("account", rows);
        data.FileData = new Dictionary<string, IReadOnlyList<FileColumnData>>
        {
            ["account"] = [new FileColumnData { RecordId = rows[0].Id, FieldName = "attachment", FileName = "note.txt", Data = [42] }]
        };
        _bulkExecutor.SetupSequence(x => x.UpsertMultipleAsync(
            "account", It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(),
            It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkOperationResult { SuccessCount = 1 })
            .ReturnsAsync(row ? new BulkOperationResult
            {
                FailureCount = 1,
                Errors = [new BulkOperationError { Index = 0, RecordId = rows[^1].Id, Message = "Region is required" }]
            } : new BulkOperationResult());
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(q => q.RequestName == "InitializeFileBlocksUpload"),
            It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("private-file-details"));
        _connectionPool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(client.Object);

        // Cancellation after the file phase has returned its result.
        var handlers = new List<IPostImportHandler>();
        if (later == LaterFileOutcome.Cancelled)
        {
            var handler = new Mock<IPostImportHandler>();
            handler.Setup(h => h.CanHandle(It.IsAny<string>())).Throws(new OperationCanceledException());
            handlers.Add(handler.Object);
        }
        var importer = new TieredImporter(_connectionPool.Object, _bulkExecutor.Object, _dataReader.Object,
            _graphBuilder.Object, _planBuilder.Object, _schemaValidator.Object, _deferredFieldProcessor,
            _relationshipProcessor, _prober, postImportHandlers: handlers,
            fileColumnProcessor: new FileColumnProcessor(new FileColumnTransferHelper(_connectionPool.Object)));

        using var root = new TemporaryReportDirectory();
        using var output = report ? new ImportOutputManager(Path.Combine(root.Path, "run"), (writer, line) =>
        {
            if (later == LaterFileOutcome.StreamFailure && line.Contains("Starting M2M", StringComparison.Ordinal))
                throw new IOException("private-output-path");
            writer.WriteLine(line);
        }) : null;
        var logged = new List<MigrationError>();
        var options = new ImportOptions
        {
            ContinueOnError = true,
            RespectDisablePluginsSetting = false,
            OutputManager = output,
            ErrorCallback = error =>
            {
                logged.Add(error);
                output?.LogError(error);
            }
        };
        var progress = new Mock<IProgressReporter>();
        ImportResult? receipt = null;
        progress.As<IProgress<ImportResult>>().Setup(p => p.Report(It.IsAny<ImportResult>()))
            .Callback<ImportResult>(r => receipt = r);

        ImportResult result;
        if (later == LaterFileOutcome.Cancelled)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                importer.ImportAsync(data, CreateSingleTierPlan("account"), options, progress.Object));
            result = Assert.IsType<ImportResult>(receipt);
        }
        else
        {
            result = await importer.ImportAsync(data, CreateSingleTierPlan("account"), options, progress.Object);
            Assert.Null(receipt);
        }

        client.Verify(c => c.ExecuteAsync(It.Is<OrganizationRequest>(q => q.RequestName == "InitializeFileBlocksUpload"),
            It.IsAny<CancellationToken>()), Times.Once);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()),
            later == LaterFileOutcome.Completed ? Times.Once() : Times.Never());
        // The rejected file was streamed by a healthy error callback before the later outcome.
        Assert.Single(logged, e => e.RecordId == rows[0].Id);
        var warning = Assert.Single(result.Warnings, w => w.Code == "FILE_UPLOAD_FAILED");
        Assert.Equal("File upload failed for 1 file(s). Verify the target before retrying.", warning.Message);
        Assert.DoesNotContain(result.Warnings, w => $"{w.Message} {w.Impact}" is var text &&
            (text.Contains("private-file-details") || text.Contains("note.txt") || text.Contains("attachment")));
        Assert.Equal(1, result.RecordsImported);
        // A separate entity rejection is retained beside the file warning.
        Assert.Equal(row ? 1 : 0, result.Errors.Count(e => e.Message == "Region is required"));
        Assert.Equal(row, result.EntityResults.SelectMany(e => e.Errors).Any(e => e.Message == "Region is required"));
        // Interrupted results recover the file error once. No synthetic error row is added.
        var interrupted = later != LaterFileOutcome.Completed;
        Assert.Equal(interrupted ? 1 : 0, result.Errors.Count(e => e.RecordId == rows[0].Id));
        Assert.Equal((row ? 1 : 0) + (interrupted ? 1 : 0), result.Errors.Count);
        Assert.Equal(later == LaterFileOutcome.StreamFailure, result.Warnings.Any(w => w.Code == "REPORT_INCOMPLETE"));
    }

    private const string RejectedFileNotice = "File column upload: 0 succeeded, 1 failed";

    // One account written (and optionally one rejected), then one file upload rejected by the target.
    private (MigrationData Data, List<Entity> Rows, Mock<IPooledClient> Client, TieredImporter Importer)
        CreateRejectedFileImport(bool precedingRow)
    {
        SetupSchemaValidatorNoMismatches();
        var rows = new List<Entity> { new("account", Guid.NewGuid()) };
        if (precedingRow) rows.Add(new Entity("account", Guid.NewGuid()));
        var data = CreateMigrationData("account", rows);
        data.FileData = new Dictionary<string, IReadOnlyList<FileColumnData>>
        {
            ["account"] = [new FileColumnData { RecordId = rows[0].Id, FieldName = "attachment", FileName = "note.txt", Data = [42] }]
        };
        _bulkExecutor.SetupSequence(x => x.UpsertMultipleAsync(
            "account", It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(),
            It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkOperationResult { SuccessCount = 1 })
            .ReturnsAsync(precedingRow ? new BulkOperationResult
            {
                FailureCount = 1,
                Errors = [new BulkOperationError { Index = 0, RecordId = rows[^1].Id, Message = "Region is required" }]
            } : new BulkOperationResult());
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(q => q.RequestName == "InitializeFileBlocksUpload"),
            It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("private-file-details"));
        _connectionPool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(client.Object);
        var importer = new TieredImporter(_connectionPool.Object, _bulkExecutor.Object, _dataReader.Object,
            _graphBuilder.Object, _planBuilder.Object, _schemaValidator.Object, _deferredFieldProcessor,
            _relationshipProcessor, _prober,
            fileColumnProcessor: new FileColumnProcessor(new FileColumnTransferHelper(_connectionPool.Object)));
        return (data, rows, client, importer);
    }

    private static ImportOptions RejectedFileOptions(bool continueOnError, ImportOutputManager? output, List<MigrationError> logged) =>
        new()
        {
            ContinueOnError = continueOnError,
            RespectDisablePluginsSetting = false,
            OutputManager = output,
            ErrorCallback = error =>
            {
                logged.Add(error);
                output?.LogError(error);
            }
        };

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public async Task SettledFileRejection_ObserverFailingOnFileNotice_KeepsRejectionWithoutSyntheticRow(
        bool report, bool precedingRow, bool observerAlsoFailsOnError)
    {
        var (data, rows, client, importer) = CreateRejectedFileImport(precedingRow);
        using var root = new TemporaryReportDirectory();
        using var output = report ? new ImportOutputManager(Path.Combine(root.Path, "run")) : null;
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, output, logged);

        // An ordinary IOException from the observer, after the rejection was settled and its callback succeeded.
        var observerFailure = new IOException("observer unavailable");
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message == RejectedFileNotice)))
            .Throws(observerFailure);
        var reported = new List<Exception>();
        progress.Setup(p => p.Error(It.IsAny<Exception>(), It.IsAny<string?>()))
            .Callback<Exception, string?>((ex, _) =>
            {
                reported.Add(ex);
                if (observerAlsoFailsOnError) throw new IOException("observer still unavailable");
            });
        ImportResult? receipt = null;
        progress.As<IProgress<ImportResult>>().Setup(p => p.Report(It.IsAny<ImportResult>()))
            .Callback<ImportResult>(r => receipt = r);

        var result = await importer.ImportAsync(data, CreateSingleTierPlan("account"), options, progress.Object);

        // The original interruption is the same object, surfaced once; the result is returned as before.
        progress.Verify(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message == RejectedFileNotice)), Times.Once);
        Assert.Same(observerFailure, Assert.Single(reported));
        Assert.Null(receipt);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
        client.Verify(c => c.ExecuteAsync(It.Is<OrganizationRequest>(q => q.RequestName == "InitializeFileBlocksUpload"),
            It.IsAny<CancellationToken>()), Times.Once);

        // Confirmed counts are retained.
        Assert.False(result.Success);
        Assert.Equal(1, result.TiersProcessed);
        Assert.Equal(1, result.RecordsImported);

        // The settled rejection is kept once and was sent to the callback once. The observer failure is
        // neither a row nor a callback.
        Assert.Single(result.Errors, e => e.RecordId == rows[0].Id);
        Assert.Single(logged, e => e.RecordId == rows[0].Id);
        Assert.DoesNotContain(result.Errors, e => e.Message.Contains("observer"));
        Assert.DoesNotContain(logged, e => e.Message.Contains("observer"));
        Assert.Equal(precedingRow ? 1 : 0, result.Errors.Count(e => e.Message == "Region is required"));
        Assert.Equal((precedingRow ? 1 : 0) + 1, result.Errors.Count);
        Assert.Equal(result.Errors.Count, logged.Count);

        var warning = Assert.Single(result.Warnings, w => w.Code == "FILE_UPLOAD_FAILED");
        Assert.Equal("File upload failed for 1 file(s). Verify the target before retrying.", warning.Message);
        Assert.DoesNotContain(result.Warnings, w => $"{w.Message} {w.Impact}" is var text &&
            (text.Contains("private-file-details") || text.Contains("note.txt") || text.Contains("attachment") ||
             text.Contains("observer")));
        // No report stream failed, so none is claimed.
        Assert.DoesNotContain(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");

        if (output != null)
        {
            Assert.Equal(result.Errors.Count, output.ErrorCount);
            await output.WriteSummaryAsync(result, null, null);
            using var summary = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(output.SummaryPath));
            Assert.Equal(result.Errors.Count, summary.RootElement.GetProperty("recordsFailed").GetInt32());
            Assert.False(summary.RootElement.GetProperty("success").GetBoolean());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StrictFileRejection_StopsBeforeTheFileNoticeWithTheExistingStopRow(bool report)
    {
        var (data, rows, client, importer) = CreateRejectedFileImport(precedingRow: false);
        using var root = new TemporaryReportDirectory();
        using var output = report ? new ImportOutputManager(Path.Combine(root.Path, "run")) : null;
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: false, output, logged);

        var observerFailure = new IOException("observer unavailable");
        var notice = (ProgressEventArgs e) => e.Message != null && e.Message.StartsWith("File column upload:", StringComparison.Ordinal);
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => notice(e)))).Throws(observerFailure);
        var reported = new List<Exception>();
        progress.Setup(p => p.Error(It.IsAny<Exception>(), It.IsAny<string?>()))
            .Callback<Exception, string?>((ex, _) => reported.Add(ex));

        var result = await importer.ImportAsync(data, CreateSingleTierPlan("account"), options, progress.Object);

        // The strict stop is the upload failure itself; the completion notice is never reached.
        progress.Verify(p => p.Report(It.Is<ProgressEventArgs>(e => notice(e))), Times.Never);
        client.Verify(c => c.ExecuteAsync(It.Is<OrganizationRequest>(q => q.RequestName == "InitializeFileBlocksUpload"),
            It.IsAny<CancellationToken>()), Times.Once);
        var interruption = Assert.Single(reported);
        Assert.NotSame(observerFailure, interruption);
        Assert.Contains("private-file-details", interruption.Message);

        // Unchanged stop handling: the rejection was reported, then the stop became the result's row
        // and was reported to the callback.
        Assert.False(result.Success);
        Assert.Equal(1, result.RecordsImported);
        var stop = Assert.Single(result.Errors);
        Assert.Null(stop.RecordId);
        Assert.Contains("private-file-details", stop.Message);
        Assert.Equal(2, logged.Count);
        Assert.Equal(rows[0].Id, logged[0].RecordId);
        Assert.Same(stop, logged[1]);
        if (output != null)
            Assert.Equal(logged.Count, output.ErrorCount);
    }

    [Fact]
    public async Task ObserverFailingBeforeFileUploads_KeepsTheGeneralObserverHandling()
    {
        var (data, _, client, importer) = CreateRejectedFileImport(precedingRow: false);
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, null, logged);

        // Nothing is settled yet, so this is an ordinary observer failure, not the file completion notice.
        var observerFailure = new IOException("observer unavailable");
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message == "Uploading file column data...")))
            .Throws(observerFailure);
        var reported = new List<Exception>();
        progress.Setup(p => p.Error(It.IsAny<Exception>(), It.IsAny<string?>()))
            .Callback<Exception, string?>((ex, _) => reported.Add(ex));

        var result = await importer.ImportAsync(data, CreateSingleTierPlan("account"), options, progress.Object);

        client.Verify(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Same(observerFailure, Assert.Single(reported));
        Assert.False(result.Success);
        Assert.Equal(1, result.RecordsImported);
        var row = Assert.Single(result.Errors);
        Assert.Equal(observerFailure.Message, row.Message);
        Assert.Same(row, Assert.Single(logged));
        Assert.DoesNotContain(result.Warnings, w => w.Code == "FILE_UPLOAD_FAILED");
    }

    [Fact]
    public async Task SettledFileRejection_CancellationOnFileNotice_KeepsCancellation()
    {
        var (data, rows, _, importer) = CreateRejectedFileImport(precedingRow: false);
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, null, logged);

        var cancellation = new OperationCanceledException();
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message == RejectedFileNotice)))
            .Throws(cancellation);
        ImportResult? receipt = null;
        progress.As<IProgress<ImportResult>>().Setup(p => p.Report(It.IsAny<ImportResult>()))
            .Callback<ImportResult>(r => receipt = r);

        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            importer.ImportAsync(data, CreateSingleTierPlan("account"), options, progress.Object));

        Assert.Same(cancellation, thrown);
        progress.Verify(p => p.Error(It.IsAny<Exception>(), It.IsAny<string?>()), Times.Never);
        var result = Assert.IsType<ImportResult>(receipt);
        Assert.Equal(rows[0].Id, Assert.Single(result.Errors).RecordId);
        Assert.Equal(rows[0].Id, Assert.Single(logged).RecordId);
        Assert.Single(result.Warnings, w => w.Code == "FILE_UPLOAD_FAILED");
    }

    // Where the progress observer fails after the file phase. DisposedReport: the caller disposes its
    // report during the state phase, so the next progress-log line throws ObjectDisposedException.
    public enum LaterObserverFailure
    {
        None, StateStart, FiftiethTransition, AssociationTick, AssociationsCompleted, Completion, DisposedReport
    }

    private const int LaterTransitions = 50;
    private const string AssociationName = "account_parent_account";

    private static string? LaterNotice(LaterObserverFailure point) => point switch
    {
        LaterObserverFailure.StateStart => $"Processing {LaterTransitions} state transitions across 1 entities...",
        LaterObserverFailure.FiftiethTransition => $"State transitions: {LaterTransitions}/{LaterTransitions}",
        LaterObserverFailure.AssociationTick => $"[M2M] {AssociationName}",
        LaterObserverFailure.AssociationsCompleted => "[M2M] Completed",
        _ => null
    };

    private sealed record LaterPhaseImport(
        MigrationData Data, Guid FileRecord, Mock<IPooledClient> Client, TieredImporter Importer, Guid[] PluginSteps);

    // One account carries the file and one association to itself, 50 more change state after the
    // write, and optionally one more is rejected by the target. Plugins are disabled for the import.
    // With unmappedFile the file names a record that is not in the data.
    private LaterPhaseImport CreateLaterPhaseImport(bool precedingRow, bool rejectFile = true, bool unmappedFile = false,
        IEnumerable<IPostImportHandler>? postImportHandlers = null)
    {
        SetupSchemaValidatorNoMismatches();
        var account = new Entity("account", Guid.NewGuid());
        var rows = new List<Entity> { account };
        for (var i = 0; i < LaterTransitions; i++)
            rows.Add(new Entity("account", Guid.NewGuid())
            {
                ["statecode"] = new OptionSetValue(1),
                ["statuscode"] = new OptionSetValue(2)
            });
        if (precedingRow) rows.Add(new Entity("account", Guid.NewGuid()));
        var data = CreateMigrationData("account", rows, new EntitySchema
        {
            LogicalName = "account", PrimaryIdField = "accountid", DisplayName = "account",
            DisablePlugins = true, ObjectTypeCode = 1
        });
        var fileRecord = unmappedFile ? Guid.NewGuid() : account.Id;
        data.FileData = new Dictionary<string, IReadOnlyList<FileColumnData>>
        {
            ["account"] = [new FileColumnData { RecordId = fileRecord, FieldName = "attachment", FileName = "note.txt", Data = [42] }]
        };
        data.RelationshipData = new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>
        {
            ["account"] = new[]
            {
                new ManyToManyRelationshipData
                {
                    RelationshipName = AssociationName, SourceEntityName = "account", SourceId = account.Id,
                    TargetEntityName = "account", TargetIds = new() { account.Id }
                }
            }
        };
        _bulkExecutor.SetupSequence(x => x.UpsertMultipleAsync(
            "account", It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(),
            It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkOperationResult { SuccessCount = 1 })
            .ReturnsAsync(new BulkOperationResult
            {
                SuccessCount = LaterTransitions,
                FailureCount = precedingRow ? 1 : 0,
                Errors = precedingRow
                    ? new[] { new BulkOperationError { Index = LaterTransitions, RecordId = rows[^1].Id, Message = "Region is required" } }
                    : Array.Empty<BulkOperationError>()
            });

        // Unconfigured requests (state checks, SetState, metadata, Associate, upload blocks) return null.
        var client = new Mock<IPooledClient>();
        var upload = client.Setup(c => c.ExecuteAsync(
            It.Is<OrganizationRequest>(q => q.RequestName == "InitializeFileBlocksUpload"), It.IsAny<CancellationToken>()));
        if (rejectFile)
        {
            upload.ThrowsAsync(new InvalidOperationException("private-file-details"));
        }
        else
        {
            var started = new OrganizationResponse();
            started.Results["FileContinuationToken"] = "token";
            upload.ReturnsAsync(started);
        }
        _connectionPool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(client.Object);
        _connectionPool.Setup(p => p.GetTotalRecommendedParallelism()).Returns(1);

        var steps = new[] { Guid.NewGuid() };
        _pluginStepManager.Setup(p => p.GetActivePluginStepsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(steps);
        var importer = new TieredImporter(_connectionPool.Object, _bulkExecutor.Object, _dataReader.Object,
            _graphBuilder.Object, _planBuilder.Object, _schemaValidator.Object, _deferredFieldProcessor,
            _relationshipProcessor, _prober,
            postImportHandlers: postImportHandlers,
            stateTransitionProcessor: new StateTransitionProcessor(_connectionPool.Object),
            fileColumnProcessor: new FileColumnProcessor(new FileColumnTransferHelper(_connectionPool.Object)),
            pluginStepManager: _pluginStepManager.Object);
        return new LaterPhaseImport(data, fileRecord, client, importer, steps);
    }

    private static Mock<IProgressReporter> FailingObserver(
        LaterObserverFailure point, Exception failure, ImportOutputManager? output)
    {
        var progress = new Mock<IProgressReporter>();
        if (point == LaterObserverFailure.Completion)
        {
            progress.Setup(p => p.Complete(It.IsAny<MigrationResult>())).Throws(failure);
        }
        else if (point == LaterObserverFailure.DisposedReport)
        {
            var fiftieth = LaterNotice(LaterObserverFailure.FiftiethTransition);
            progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message == fiftieth)))
                .Callback(() => output!.Dispose());
        }
        else if (LaterNotice(point) is { } notice)
        {
            progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message == notice))).Throws(failure);
        }
        return progress;
    }

    private sealed class ObservedOutcome
    {
        public List<Exception> Reported { get; } = new();
        public ImportResult? Receipt { get; set; }
    }

    private static ObservedOutcome Observe(Mock<IProgressReporter> progress)
    {
        var outcome = new ObservedOutcome();
        progress.Setup(p => p.Error(It.IsAny<Exception>(), It.IsAny<string?>()))
            .Callback<Exception, string?>((ex, _) => outcome.Reported.Add(ex));
        progress.As<IProgress<ImportResult>>().Setup(p => p.Report(It.IsAny<ImportResult>()))
            .Callback<ImportResult>(r => outcome.Receipt = r);
        return outcome;
    }

    private static void VerifyRequests(Mock<IPooledClient> client, string requestName, Times times) =>
        client.Verify(c => c.ExecuteAsync(It.Is<OrganizationRequest>(q => q.RequestName == requestName),
            It.IsAny<CancellationToken>()), times);

    public static IEnumerable<object[]> LaterObserverFailureCases()
    {
        foreach (var point in Enum.GetValues<LaterObserverFailure>())
        foreach (var precedingRow in new[] { false, true })
        foreach (var report in new[] { false, true })
        {
            if (point == LaterObserverFailure.DisposedReport && !report)
                continue;
            yield return new object[] { point, precedingRow, report };
        }
    }

    [Theory]
    [MemberData(nameof(LaterObserverFailureCases))]
    public async Task SettledFileRejection_LaterObserverFailure_KeepsOneRejectionWithoutSyntheticRow(
        LaterObserverFailure point, bool precedingRow, bool report)
    {
        var import = CreateLaterPhaseImport(precedingRow);
        using var root = new TemporaryReportDirectory();
        using var output = report ? new ImportOutputManager(Path.Combine(root.Path, "run")) : null;
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, output, logged);
        options.RespectDisablePluginsSetting = true;
        var observerFailure = new IOException("observer unavailable");
        var progress = FailingObserver(point, observerFailure, output);
        var outcome = Observe(progress);

        var result = await import.Importer.ImportAsync(import.Data, CreateSingleTierPlan("account"), options, progress.Object);

        // A failed association tick is dropped and the import completes; every other failure stops it.
        var interrupted = point is not (LaterObserverFailure.None or LaterObserverFailure.AssociationTick);
        var completeAttempted = point is LaterObserverFailure.None or LaterObserverFailure.AssociationTick
            or LaterObserverFailure.Completion;
        var prior = precedingRow ? 1 : 0;

        VerifyRequests(import.Client, "InitializeFileBlocksUpload", Times.Once());
        // State transitions ran in full unless the observer stopped the state phase at its start.
        VerifyRequests(import.Client, "SetState",
            point == LaterObserverFailure.StateStart ? Times.Never() : Times.Exactly(LaterTransitions));
        if (LaterNotice(point) is { } notice)
            progress.Verify(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message == notice)), Times.Once);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), completeAttempted ? Times.Once() : Times.Never());
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None), Times.Once);
        Assert.Null(outcome.Receipt);
        if (!interrupted)
            Assert.Empty(outcome.Reported);
        else if (point == LaterObserverFailure.DisposedReport)
            Assert.IsType<ObjectDisposedException>(Assert.Single(outcome.Reported));
        else
            Assert.Same(observerFailure, Assert.Single(outcome.Reported));

        Assert.Equal(1, result.TiersProcessed);
        Assert.Equal(1 + LaterTransitions, result.RecordsImported);
        // The association succeeded whenever the relationship phase ran. Its count survives an observer
        // failure on the "[M2M] Completed" notice, before the phase could return its result.
        var associated = completeAttempted || point == LaterObserverFailure.AssociationsCompleted;
        Assert.Equal(associated ? 1 : 0, result.RelationshipsProcessed);
        Assert.Equal(associated ? 1 : 0, AssociateCalls(import.Client));
        Assert.Equal(0, result.RelationshipsFailed);
        if (interrupted || precedingRow)
            Assert.False(result.Success);

        // One rejection: recovered into an interrupted result; on completion, as before, it is in the
        // callback and the warning only. Never a synthetic row for the observer failure.
        Assert.Equal(interrupted ? 1 : 0, result.Errors.Count(e => e.RecordId == import.FileRecord));
        Assert.Equal(prior, result.Errors.Count(e => e.Message == "Region is required"));
        Assert.Equal(prior + (interrupted ? 1 : 0), result.Errors.Count);
        Assert.Single(logged, e => e.RecordId == import.FileRecord);
        Assert.Equal(prior + 1, logged.Count);
        Assert.DoesNotContain(logged, e => e.Message.Contains("observer") || e.Message.Contains("disposed"));

        var warning = Assert.Single(result.Warnings, w => w.Code == "FILE_UPLOAD_FAILED");
        Assert.Equal("File upload failed for 1 file(s). Verify the target before retrying.", warning.Message);
        Assert.DoesNotContain(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");

        if (output != null)
        {
            // An interrupted result matches the error report exactly. A completed result does not
            // carry the rejection (unchanged), so the report has one more line.
            var expectedLines = result.Errors.Count + (interrupted ? 0 : 1);
            Assert.Equal(expectedLines, output.ErrorCount);
            if (point != LaterObserverFailure.DisposedReport)
            {
                await output.WriteSummaryAsync(result, null, null);
                using var summary = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(output.SummaryPath));
                Assert.Equal(expectedLines, summary.RootElement.GetProperty("recordsFailed").GetInt32());
                Assert.Equal(result.Success, summary.RootElement.GetProperty("success").GetBoolean());
            }
        }
    }

    public static IEnumerable<object[]> ObserverFailuresWithoutFileRejection()
    {
        foreach (var point in new[]
                 {
                     LaterObserverFailure.StateStart, LaterObserverFailure.FiftiethTransition,
                     LaterObserverFailure.AssociationTick, LaterObserverFailure.AssociationsCompleted,
                     LaterObserverFailure.Completion
                 })
        foreach (var precedingRow in new[] { false, true })
            yield return new object[] { point, precedingRow };
    }

    [Theory]
    [MemberData(nameof(ObserverFailuresWithoutFileRejection))]
    public async Task LaterObserverFailure_WithoutFileRejection_KeepsTheExistingHandling(
        LaterObserverFailure point, bool precedingRow)
    {
        var import = CreateLaterPhaseImport(precedingRow, rejectFile: false);
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, null, logged);
        options.RespectDisablePluginsSetting = true;
        var observerFailure = new IOException("observer unavailable");
        var progress = FailingObserver(point, observerFailure, null);
        var outcome = Observe(progress);

        var result = await import.Importer.ImportAsync(import.Data, CreateSingleTierPlan("account"), options, progress.Object);

        var prior = precedingRow ? 1 : 0;
        VerifyRequests(import.Client, "InitializeFileBlocksUpload", Times.Once());
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None), Times.Once);
        Assert.Null(outcome.Receipt);
        Assert.DoesNotContain(result.Warnings, w => w.Code == "FILE_UPLOAD_FAILED");
        Assert.Equal(1 + LaterTransitions, result.RecordsImported);
        Assert.Equal(prior, result.Errors.Count(e => e.Message == "Region is required"));

        if (point == LaterObserverFailure.AssociationTick)
        {
            // Unchanged: the tick failure is counted as a failed association and the import completes.
            Assert.Empty(outcome.Reported);
            progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Once);
            Assert.Equal(1, result.RelationshipsProcessed);
            Assert.Equal(1, result.RelationshipsFailed);
            Assert.Equal(prior, result.Errors.Count);
            Assert.Equal(prior, logged.Count);
            return;
        }

        // Unchanged: the observer failure becomes the result's row and is sent to the callback.
        Assert.Same(observerFailure, Assert.Single(outcome.Reported));
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()),
            point == LaterObserverFailure.Completion ? Times.Once() : Times.Never());
        Assert.False(result.Success);
        Assert.Equal(0, result.RelationshipsFailed);
        var row = Assert.Single(result.Errors, e => e.Message == observerFailure.Message);
        Assert.Null(row.RecordId);
        Assert.Equal(prior + 1, result.Errors.Count);
        Assert.Same(row, logged[^1]);
        Assert.Equal(prior + 1, logged.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AssociationTickFailureWithDuplicateKeyText_IsNotCountedAfterAFileRejection(bool rejectFile)
    {
        var import = CreateLaterPhaseImport(precedingRow: false, rejectFile);
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, null, logged);
        options.RespectDisablePluginsSetting = true;
        var progress = FailingObserver(LaterObserverFailure.AssociationTick,
            new IOException("observer: Cannot insert duplicate key"), null);
        var outcome = Observe(progress);

        var result = await import.Importer.ImportAsync(import.Data, CreateSingleTierPlan("account"), options, progress.Object);

        Assert.Empty(outcome.Reported);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Once);
        Assert.Equal(0, result.RelationshipsFailed);
        // After a rejection the one association is counted once. Without one, the existing handling reads
        // the observer's text as an existing association and counts the target a second time.
        Assert.Equal(rejectFile ? 1 : 2, result.RelationshipsProcessed);
        Assert.Equal(rejectFile ? 1 : 0, logged.Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SettledFileRejection_LaterOperationFailure_KeepsItsOwnRow(bool precedingRow, bool report)
    {
        var import = CreateLaterPhaseImport(precedingRow);
        // A real failure of the same type as the observer failures, thrown by the pool, not an observer.
        var poolFailure = new IOException("pool unavailable");
        _connectionPool.Setup(p => p.GetTotalRecommendedParallelism()).Throws(poolFailure);
        using var root = new TemporaryReportDirectory();
        using var output = report ? new ImportOutputManager(Path.Combine(root.Path, "run")) : null;
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, output, logged);
        options.RespectDisablePluginsSetting = true;
        var progress = new Mock<IProgressReporter>();
        var outcome = Observe(progress);

        var result = await import.Importer.ImportAsync(import.Data, CreateSingleTierPlan("account"), options, progress.Object);

        var prior = precedingRow ? 1 : 0;
        Assert.Same(poolFailure, Assert.Single(outcome.Reported));
        Assert.Null(outcome.Receipt);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None), Times.Once);
        Assert.False(result.Success);
        Assert.Equal(1 + LaterTransitions, result.RecordsImported);
        Assert.Equal(0, result.RelationshipsFailed);

        // The failure keeps its own row, sent to the callback once. As before, the rejection is then in
        // the callback and the warning, not in Errors.
        var row = Assert.Single(result.Errors, e => e.Message == poolFailure.Message);
        Assert.Null(row.RecordId);
        Assert.Equal(prior, result.Errors.Count(e => e.Message == "Region is required"));
        Assert.Equal(0, result.Errors.Count(e => e.RecordId == import.FileRecord));
        Assert.Equal(prior + 1, result.Errors.Count);
        Assert.Single(logged, e => e.RecordId == import.FileRecord);
        Assert.Same(row, logged[^1]);
        Assert.Equal(prior + 2, logged.Count);
        Assert.Single(result.Warnings, w => w.Code == "FILE_UPLOAD_FAILED");
        if (output != null)
            Assert.Equal(logged.Count, output.ErrorCount);
    }

    [Theory]
    [InlineData(LaterObserverFailure.StateStart)]
    [InlineData(LaterObserverFailure.FiftiethTransition)]
    [InlineData(LaterObserverFailure.AssociationTick)]
    [InlineData(LaterObserverFailure.AssociationsCompleted)]
    [InlineData(LaterObserverFailure.Completion)]
    public async Task SettledFileRejection_LaterObserverCancellation_KeepsCancellationAndTheRejection(
        LaterObserverFailure point)
    {
        var import = CreateLaterPhaseImport(precedingRow: true);
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, null, logged);
        options.RespectDisablePluginsSetting = true;
        var cancellation = new OperationCanceledException();
        var progress = FailingObserver(point, cancellation, null);
        var outcome = Observe(progress);

        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            import.Importer.ImportAsync(import.Data, CreateSingleTierPlan("account"), options, progress.Object));

        Assert.Same(cancellation, thrown);
        Assert.Empty(outcome.Reported);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()),
            point == LaterObserverFailure.Completion ? Times.Once() : Times.Never());
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None), Times.Once);

        var result = Assert.IsType<ImportResult>(outcome.Receipt);
        Assert.False(result.Success);
        Assert.Equal(1 + LaterTransitions, result.RecordsImported);
        Assert.Equal(0, result.RelationshipsFailed);
        Assert.Single(result.Errors, e => e.RecordId == import.FileRecord);
        Assert.Single(result.Errors, e => e.Message == "Region is required");
        Assert.Equal(2, result.Errors.Count);
        Assert.Equal(2, logged.Count);
        Assert.Single(result.Warnings, w => w.Code == "FILE_UPLOAD_FAILED");
    }

    [Fact]
    public async Task SettledFileRejection_ObserverRethrowingThisImportsStreamFailure_KeepsStreamHandling()
    {
        var import = CreateLaterPhaseImport(precedingRow: true);
        using var root = new TemporaryReportDirectory();
        using var output = new ImportOutputManager(Path.Combine(root.Path, "run"), (writer, line) =>
        {
            if (line.Contains("observer row", StringComparison.Ordinal))
                throw new IOException("private-output-path");
            writer.WriteLine(line);
        });
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, output, logged);
        options.RespectDisablePluginsSetting = true;
        Exception? streamFailure = null;
        var progress = new Mock<IProgressReporter>();
        var notice = LaterNotice(LaterObserverFailure.StateStart);
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message == notice))).Callback(() =>
        {
            // The observer writes to this import's error report, which fails, and lets that failure out.
            streamFailure = Assert.ThrowsAny<IOException>(() => output.LogError(new MigrationError { Message = "observer row" }));
            throw streamFailure;
        });
        var outcome = Observe(progress);

        var thrown = await Assert.ThrowsAnyAsync<IOException>(() =>
            import.Importer.ImportAsync(import.Data, CreateSingleTierPlan("account"), options, progress.Object));

        // The existing error-stream handling: same exception rethrown, partial result delivered.
        Assert.Same(streamFailure, thrown);
        Assert.NotNull(output.IdentifyWriteFailure(thrown));
        Assert.Same(thrown, Assert.Single(outcome.Reported));
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None), Times.Once);
        var result = Assert.IsType<ImportResult>(outcome.Receipt);
        Assert.Single(result.Errors, e => e.RecordId == import.FileRecord);
        Assert.Single(result.Errors, e => e.Message == "Region is required");
        Assert.Equal(2, result.Errors.Count);
        Assert.Equal(2, logged.Count);
        Assert.Equal(2, output.ErrorCount);
        Assert.Single(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
        Assert.Single(result.Warnings, w => w.Code == "FILE_UPLOAD_FAILED");
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, true, true)]
    public async Task FileRejection_FailingCustomErrorCallback_DeliversThePartialResultAndRethrowsOnce(
        bool continueOnError, bool precedingRow, bool report, bool unmappedFile)
    {
        var import = CreateLaterPhaseImport(precedingRow, unmappedFile: unmappedFile);
        using var root = new TemporaryReportDirectory();
        using var output = report ? new ImportOutputManager(Path.Combine(root.Path, "run")) : null;
        var callbackFailure = new InvalidOperationException("callback unavailable");
        var logged = new List<MigrationError>();
        var options = new ImportOptions
        {
            ContinueOnError = continueOnError,
            OutputManager = output,
            ErrorCallback = error =>
            {
                logged.Add(error);
                output?.LogError(error);
                if (error.RecordId == import.FileRecord)
                    throw callbackFailure;
            }
        };
        var progress = new Mock<IProgressReporter>();
        var outcome = Observe(progress);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            import.Importer.ImportAsync(import.Data, CreateSingleTierPlan("account"), options, progress.Object));

        // The same exception, thrown once and reported once; the import stopped in the file phase.
        Assert.Same(callbackFailure, thrown);
        Assert.Same(callbackFailure, Assert.Single(outcome.Reported));
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
        VerifyRequests(import.Client, "InitializeFileBlocksUpload", unmappedFile ? Times.Never() : Times.Once());
        VerifyRequests(import.Client, "SetState", Times.Never());
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None), Times.Once);

        // The partial result carries the rejection once and no synthetic row; the callback is not
        // called again.
        var prior = precedingRow ? 1 : 0;
        var result = Assert.IsType<ImportResult>(outcome.Receipt);
        Assert.False(result.Success);
        Assert.Equal(1, result.TiersProcessed);
        Assert.Equal(1 + LaterTransitions, result.RecordsImported);
        Assert.Single(result.Errors, e => e.RecordId == import.FileRecord);
        Assert.Equal(prior, result.Errors.Count(e => e.Message == "Region is required"));
        Assert.Equal(prior + 1, result.Errors.Count);
        Assert.DoesNotContain(result.Errors, e => e.Message.Contains("callback"));
        Assert.Single(logged, e => e.RecordId == import.FileRecord);
        Assert.Equal(result.Errors.Count, logged.Count);
        Assert.Single(result.Warnings, w => w.Code == "FILE_UPLOAD_FAILED");
        Assert.DoesNotContain(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");

        if (output != null)
        {
            Assert.Equal(result.Errors.Count, output.ErrorCount);
            await output.WriteSummaryAsync(result, null, null);
            using var summary = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(output.SummaryPath));
            Assert.Equal(result.Errors.Count, summary.RootElement.GetProperty("recordsFailed").GetInt32());
        }
    }

    [Theory]
    [InlineData(LaterObserverFailure.AssociationsCompleted)]
    [InlineData(LaterObserverFailure.Completion)]
    public async Task SettledFileRejection_ContextProgressIsTheCallersReporter_WhileTrackedFailuresKeepTheirHandling(
        LaterObserverFailure point)
    {
        var import = CreateLaterPhaseImport(precedingRow: false);
        var seen = new List<(string Source, IProgressReporter Progress)>();
        void See(string source, ImportContext context)
        {
            lock (seen) seen.Add((source, context.Progress));
        }

        var filter = new Mock<IRecordFilter>();
        filter.Setup(f => f.CanHandle("account")).Returns(true);
        filter.Setup(f => f.ShouldSkip(It.IsAny<Entity>(), It.IsAny<ImportContext>()))
            .Returns<Entity, ImportContext>((_, context) => { See("filter", context); return false; });
        var transformer = new Mock<IRecordTransformer>();
        transformer.Setup(t => t.CanHandle("account")).Returns(true);
        transformer.Setup(t => t.Transform(It.IsAny<Entity>(), It.IsAny<ImportContext>()))
            .Returns<Entity, ImportContext>((record, context) => { See("transformer", context); return record; });
        // Returns the transition the generic path would collect, so the state phase is unchanged.
        var stateHandler = new Mock<IStateTransitionHandler>();
        stateHandler.Setup(h => h.CanHandle("account")).Returns(true);
        stateHandler.Setup(h => h.GetTransition(It.IsAny<Entity>(), It.IsAny<ImportContext>()))
            .Returns<Entity, ImportContext>((record, context) =>
            {
                See("state handler", context);
                var state = record.GetAttributeValue<OptionSetValue>("statecode")?.Value ?? 0;
                return state == 0 ? null : new StateTransitionData
                {
                    EntityName = "account",
                    RecordId = record.Id,
                    StateCode = state,
                    StatusCode = record.GetAttributeValue<OptionSetValue>("statuscode")?.Value ?? -1
                };
            });
        // Runs after the file rejection is settled, while the tracker is active.
        var postImport = new Mock<IPostImportHandler>();
        postImport.Setup(h => h.CanHandle("account")).Returns(true);
        postImport.Setup(h => h.ExecuteAsync("account", It.IsAny<ImportContext>(), It.IsAny<CancellationToken>()))
            .Returns<string, ImportContext, CancellationToken>((_, context, _) =>
            {
                See("post-import handler", context);
                return Task.CompletedTask;
            });

        var importer = new TieredImporter(_connectionPool.Object, _bulkExecutor.Object, _dataReader.Object,
            _graphBuilder.Object, _planBuilder.Object, _schemaValidator.Object, _deferredFieldProcessor,
            _relationshipProcessor, _prober,
            recordFilters: new[] { filter.Object },
            recordTransformers: new[] { transformer.Object },
            stateTransitionHandlers: new[] { stateHandler.Object },
            postImportHandlers: new[] { postImport.Object },
            stateTransitionProcessor: new StateTransitionProcessor(_connectionPool.Object),
            fileColumnProcessor: new FileColumnProcessor(new FileColumnTransferHelper(_connectionPool.Object)),
            pluginStepManager: _pluginStepManager.Object);

        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, null, logged);
        options.RespectDisablePluginsSetting = true;
        var observerFailure = new IOException("observer unavailable");
        var progress = FailingObserver(point, observerFailure, null);
        var outcome = Observe(progress);

        var result = await importer.ImportAsync(import.Data, CreateSingleTierPlan("account"), options, progress.Object);

        // Every public consumer received the caller's own reporter, never a wrapper, and can cast it
        // to the caller's reporter type.
        Assert.Equal(new[] { "filter", "post-import handler", "state handler", "transformer" },
            seen.Select(s => s.Source).Distinct().OrderBy(s => s, StringComparer.Ordinal));
        Assert.All(seen, s =>
        {
            Assert.Same(progress.Object, s.Progress);
            Assert.IsAssignableFrom<IProgress<ImportResult>>(s.Progress);
        });

        // The notification or Complete call that failed still reached the caller's reporter once, and
        // the failure kept the settled-rejection handling: reported once, no synthetic row, no extra
        // callback, the rejection carried once.
        if (LaterNotice(point) is { } notice)
            progress.Verify(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message == notice)), Times.Once);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()),
            point == LaterObserverFailure.Completion ? Times.Once() : Times.Never());
        VerifyRequests(import.Client, "SetState", Times.Exactly(LaterTransitions));
        Assert.Same(observerFailure, Assert.Single(outcome.Reported));
        Assert.Null(outcome.Receipt);
        Assert.False(result.Success);
        Assert.Equal(1 + LaterTransitions, result.RecordsImported);
        Assert.Equal(import.FileRecord, Assert.Single(result.Errors).RecordId);
        Assert.Equal(import.FileRecord, Assert.Single(logged).RecordId);
        Assert.DoesNotContain(result.Errors, e => e.Message == observerFailure.Message);
        Assert.Single(result.Warnings, w => w.Code == "FILE_UPLOAD_FAILED");
    }

    // ---- #2218: this import's own report-write failures, settled association counts, callback origin ----

    private const string BrokenReportLine = "observer report line";

    // A report whose write of BrokenReportLine fails, on either stream. Other lines are written.
    private static ImportOutputManager BreakableReport(string root, string name = "run") =>
        new(Path.Combine(root, name), (writer, line) =>
        {
            if (line.Contains(BrokenReportLine, StringComparison.Ordinal))
                throw new IOException("private-output-path");
            writer.WriteLine(line);
        });

    // Writes BrokenReportLine to a report, which fails, and lets that report's own WriteFailure out unchanged.
    private sealed class ReportBreak
    {
        public Exception? Failure { get; private set; }
        public int Attempts { get; private set; }

        public void Throw(ImportOutputManager output, bool errorStream)
        {
            Attempts++;
            var failure = Assert.ThrowsAny<IOException>(() =>
            {
                if (errorStream) output.LogError(new MigrationError { Message = BrokenReportLine });
                else output.LogProgress(BrokenReportLine);
            });
            Assert.NotNull(output.IdentifyWriteFailure(failure));
            Failure ??= failure;
            throw failure;
        }
    }

    // The processor sends Associate through whichever ExecuteAsync overload it binds to, so the failure is set
    // up on every overload that takes a request, and calls are counted from the recorded invocations.
    private static void FailAssociations(Mock<IPooledClient> client, Func<AssociateRequest, bool> match, Exception failure)
    {
        System.Linq.Expressions.Expression<Func<OrganizationRequest, bool>> isMatch =
            request => request is AssociateRequest && match((AssociateRequest)request);
        var overloads = typeof(IPooledClient).GetInterfaces().Append(typeof(IPooledClient))
            .SelectMany(type => type.GetMethods())
            .Where(method => method.Name == "ExecuteAsync" &&
                             method.ReturnType == typeof(Task<OrganizationResponse>) &&
                             method.GetParameters().FirstOrDefault()?.ParameterType == typeof(OrganizationRequest))
            .ToList();
        Assert.NotEmpty(overloads);
        foreach (var method in overloads)
        {
            var c = System.Linq.Expressions.Expression.Parameter(typeof(IPooledClient), "c");
            var arguments = method.GetParameters().Select((parameter, i) => i == 0
                ? System.Linq.Expressions.Expression.Call(typeof(It), nameof(It.Is), new[] { typeof(OrganizationRequest) },
                    System.Linq.Expressions.Expression.Quote(isMatch))
                : System.Linq.Expressions.Expression.Call(typeof(It), nameof(It.IsAny), new[] { parameter.ParameterType }));
            client.Setup(System.Linq.Expressions.Expression.Lambda<Func<IPooledClient, Task<OrganizationResponse>>>(
                    System.Linq.Expressions.Expression.Call(c, method, arguments), c))
                .ThrowsAsync(failure);
        }
    }

    private static int AssociateCalls(Mock<IPooledClient> client) =>
        client.Invocations.Count(i => i.Method.Name == "ExecuteAsync" &&
                                      i.Arguments.Count > 0 && i.Arguments[0] is AssociateRequest);

    // Replaces the single association. With settledFailure, one association operation is rejected by the
    // target first, then one operation associates 500 targets (a throttled tick fires before the end).
    // Otherwise one operation associates two targets. Returns the number of associated targets.
    private static int UseAssociations(LaterPhaseImport import, bool settledFailure)
    {
        var rows = import.Data.EntityData["account"];
        var targets = settledFailure ? 500 : 2;
        var operations = new List<ManyToManyRelationshipData>();
        if (settledFailure)
        {
            operations.Add(new ManyToManyRelationshipData
            {
                RelationshipName = AssociationName, SourceEntityName = "account", SourceId = rows[1].Id,
                TargetEntityName = "account", TargetIds = new() { rows[2].Id }
            });
            FailAssociations(import.Client, request => request.Target.Id == rows[1].Id,
                new InvalidOperationException("association rejected"));
        }
        operations.Add(new ManyToManyRelationshipData
        {
            RelationshipName = AssociationName, SourceEntityName = "account", SourceId = rows[0].Id,
            TargetEntityName = "account",
            TargetIds = Enumerable.Range(0, targets).Select(i => rows[1 + i % LaterTransitions].Id).ToList()
        });
        import.Data.RelationshipData = new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>
        {
            ["account"] = operations
        };
        return targets;
    }

    private Task<ImportResult> RunLaterPhaseImport(LaterPhaseImport import, ImportOptions options, Mock<IProgressReporter> progress) =>
        import.Importer.ImportAsync(import.Data, CreateSingleTierPlan("account"), options, progress.Object);

    public static IEnumerable<object[]> OwnReportFailureCases()
    {
        foreach (var point in new[]
                 {
                     LaterObserverFailure.StateStart, LaterObserverFailure.FiftiethTransition,
                     LaterObserverFailure.AssociationTick, LaterObserverFailure.AssociationsCompleted,
                     LaterObserverFailure.Completion
                 })
        foreach (var errorStream in new[] { false, true })
        foreach (var rejectFile in new[] { false, true })
        foreach (var duplicate in point == LaterObserverFailure.AssociationTick ? new[] { false, true } : new[] { false })
            yield return new object[] { point, errorStream, rejectFile, duplicate };
    }

    [Theory]
    [MemberData(nameof(OwnReportFailureCases))]
    public async Task OwnReportFailure_FromALaterObserver_StopsTheImportWithoutARowOrAnAssociationOutcome(
        LaterObserverFailure point, bool errorStream, bool rejectFile, bool duplicate)
    {
        var import = CreateLaterPhaseImport(precedingRow: false, rejectFile);
        if (duplicate)
            FailAssociations(import.Client, _ => true, new InvalidOperationException("Cannot insert duplicate key"));
        using var root = new TemporaryReportDirectory();
        using var output = BreakableReport(root.Path);
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, output, logged);
        options.RespectDisablePluginsSetting = true;
        var broken = new ReportBreak();
        var progress = new Mock<IProgressReporter>();
        if (point == LaterObserverFailure.Completion)
        {
            progress.Setup(p => p.Complete(It.IsAny<MigrationResult>())).Callback(() => broken.Throw(output, errorStream));
        }
        else
        {
            var notice = LaterNotice(point);
            progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message == notice)))
                .Callback(() => broken.Throw(output, errorStream));
        }
        var outcome = Observe(progress);

        ImportResult result;
        if (errorStream)
        {
            // Error stream: the same failure is rethrown once, after the partial result is delivered.
            var thrown = await Assert.ThrowsAnyAsync<IOException>(() => RunLaterPhaseImport(import, options, progress));
            Assert.Same(broken.Failure, thrown);
            result = Assert.IsType<ImportResult>(outcome.Receipt);
        }
        else
        {
            // Progress log: a failed result is returned. It is never swallowed or dropped like a tick.
            result = await RunLaterPhaseImport(import, options, progress);
            Assert.Null(outcome.Receipt);
        }

        Assert.Equal(1, broken.Attempts);
        Assert.Same(broken.Failure, Assert.Single(outcome.Reported));
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()),
            point == LaterObserverFailure.Completion ? Times.Once() : Times.Never());
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None), Times.Once);
        VerifyRequests(import.Client, "SetState",
            point == LaterObserverFailure.StateStart ? Times.Never() : Times.Exactly(LaterTransitions));
        var associated = point is LaterObserverFailure.AssociationTick or LaterObserverFailure.AssociationsCompleted
            or LaterObserverFailure.Completion;
        Assert.Equal(associated ? 1 : 0, AssociateCalls(import.Client));

        // The settled association keeps its one success; the failed notice is neither a failed association
        // nor, through the duplicate-key path, a second success.
        Assert.False(result.Success);
        Assert.Equal(1, result.TiersProcessed);
        Assert.Equal(1 + LaterTransitions, result.RecordsImported);
        Assert.Equal(associated ? 1 : 0, result.RelationshipsProcessed);
        Assert.Equal(0, result.RelationshipsFailed);
        Assert.Single(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
        Assert.Equal(rejectFile ? 1 : 0, result.Warnings.Count(w => w.Code == "FILE_UPLOAD_FAILED"));

        // No row and no callback for the report failure. A rejected file is carried once.
        var files = rejectFile ? 1 : 0;
        Assert.Equal(files, result.Errors.Count);
        Assert.Equal(files, result.Errors.Count(e => e.RecordId == import.FileRecord));
        Assert.Equal(files, logged.Count);
        Assert.Equal(files, output.ErrorCount);
        await Assert.ThrowsAnyAsync<IOException>(() => output.WriteSummaryAsync(result, null, null));
        Assert.False(File.Exists(output.SummaryPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnotherReportsWriteFailure_AtAnAssociationTick_KeepsTheObserverHandling(bool rejectFile)
    {
        var import = CreateLaterPhaseImport(precedingRow: false, rejectFile);
        using var root = new TemporaryReportDirectory();
        using var output = new ImportOutputManager(Path.Combine(root.Path, "run"));
        using var other = BreakableReport(root.Path, "other");
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, output, logged);
        options.RespectDisablePluginsSetting = true;
        var broken = new ReportBreak();
        var progress = new Mock<IProgressReporter>();
        var tick = LaterNotice(LaterObserverFailure.AssociationTick);
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message == tick)))
            .Callback(() => broken.Throw(other, errorStream: false));
        var outcome = Observe(progress);

        var result = await RunLaterPhaseImport(import, options, progress);

        // Not this import's report: after a rejection the tick is dropped; without one it keeps the existing
        // handling and is counted as a failed association (#1945). The import completes either way.
        Assert.Equal(1, broken.Attempts);
        Assert.Empty(outcome.Reported);
        Assert.Null(outcome.Receipt);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Once);
        Assert.Equal(1, AssociateCalls(import.Client));
        Assert.Equal(1, result.RelationshipsProcessed);
        Assert.Equal(rejectFile ? 0 : 1, result.RelationshipsFailed);
        Assert.Empty(result.Errors);
        Assert.Equal(rejectFile ? 1 : 0, logged.Count);
        Assert.DoesNotContain(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
        await output.WriteSummaryAsync(result, null, null);
        Assert.True(File.Exists(output.SummaryPath));
    }

    public enum AssociationInterruption { Cancellation, ReportFailure, ObserverFailure }

    public static IEnumerable<object[]> AssociationInterruptionCases()
    {
        foreach (var point in new[] { LaterObserverFailure.AssociationTick, LaterObserverFailure.AssociationsCompleted })
        foreach (var kind in Enum.GetValues<AssociationInterruption>())
        foreach (var settledFailure in new[] { false, true })
        foreach (var rejectFile in new[] { false, true })
        {
            // An ordinary observer failure at a tick does not stop the import (tests above).
            if (point == LaterObserverFailure.AssociationTick && kind == AssociationInterruption.ObserverFailure)
                continue;
            yield return new object[] { point, kind, settledFailure, rejectFile };
        }
    }

    [Theory]
    [MemberData(nameof(AssociationInterruptionCases))]
    public async Task SettledAssociationCounts_SurviveAnInterruptionBeforeThePhaseReturns(
        LaterObserverFailure point, AssociationInterruption kind, bool settledFailure, bool rejectFile)
    {
        var import = CreateLaterPhaseImport(precedingRow: false, rejectFile);
        var targets = UseAssociations(import, settledFailure);
        using var root = new TemporaryReportDirectory();
        using var output = BreakableReport(root.Path);
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, output, logged);
        options.RespectDisablePluginsSetting = true;
        var cancellation = new OperationCanceledException();
        var observerFailure = new IOException("observer unavailable");
        var broken = new ReportBreak();
        var notice = LaterNotice(point);
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message == notice))).Callback(() =>
        {
            switch (kind)
            {
                case AssociationInterruption.Cancellation: throw cancellation;
                case AssociationInterruption.ObserverFailure: throw observerFailure;
                default: broken.Throw(output, errorStream: false); break;
            }
        });
        var outcome = Observe(progress);

        ImportResult result;
        if (kind == AssociationInterruption.Cancellation)
        {
            var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                RunLaterPhaseImport(import, options, progress));
            Assert.Same(cancellation, thrown);
            Assert.Empty(outcome.Reported);
            result = Assert.IsType<ImportResult>(outcome.Receipt);
        }
        else
        {
            result = await RunLaterPhaseImport(import, options, progress);
            Assert.Null(outcome.Receipt);
            Assert.Same(kind == AssociationInterruption.ReportFailure ? broken.Failure : observerFailure,
                Assert.Single(outcome.Reported));
        }

        // The phase never returned. Its settled outcomes are reported in the phase's own units: associated
        // targets, and failed association operations. The interrupted notice is never a failed association.
        progress.Verify(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message == notice)), Times.Once);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None), Times.Once);
        Assert.Equal(settledFailure ? 2 : 1, AssociateCalls(import.Client));
        Assert.False(result.Success);
        Assert.Equal(1 + LaterTransitions, result.RecordsImported);
        Assert.Equal(targets, result.RelationshipsProcessed);
        Assert.Equal(settledFailure ? 1 : 0, result.RelationshipsFailed);
        Assert.Equal(kind == AssociationInterruption.ReportFailure,
            result.Warnings.Any(w => w.Code == "REPORT_INCOMPLETE"));

        // Only an ordinary observer failure without a file rejection keeps its existing row.
        var ordinaryRow = kind == AssociationInterruption.ObserverFailure && !rejectFile;
        Assert.Equal(rejectFile ? 1 : 0, result.Errors.Count(e => e.RecordId == import.FileRecord));
        Assert.Equal(ordinaryRow ? 1 : 0, result.Errors.Count(e => e.Message == observerFailure.Message));
        Assert.Equal((rejectFile ? 1 : 0) + (ordinaryRow ? 1 : 0), result.Errors.Count);
        Assert.Equal(result.Errors.Count, logged.Count);
        Assert.DoesNotContain(result.Errors, e => e.Message.Contains("association rejected"));
    }

    [Fact]
    public async Task OrdinaryStrictAssociationFailure_KeepsThePhaseOutcomeWithoutInferredCounts()
    {
        // Negative control: a genuine association failure that stops the import is an operation failure.
        // Its row is kept, and no settled count is inferred for the phase that did not return (#1945).
        var import = CreateLaterPhaseImport(precedingRow: false, rejectFile: false);
        UseAssociations(import, settledFailure: true);
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: false, null, logged);
        options.RespectDisablePluginsSetting = true;
        var progress = new Mock<IProgressReporter>();
        var outcome = Observe(progress);

        var result = await RunLaterPhaseImport(import, options, progress);

        Assert.Equal("association rejected", Assert.Single(outcome.Reported).Message);
        Assert.False(result.Success);
        Assert.Equal(0, result.RelationshipsProcessed);
        Assert.Equal(0, result.RelationshipsFailed);
        Assert.Equal("association rejected", Assert.Single(result.Errors).Message);
        Assert.Single(logged);
        Assert.DoesNotContain(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OwnReportFailure_InAPostImportHandler_IsNotSwallowed(bool errorStream, bool rejectFile)
    {
        using var root = new TemporaryReportDirectory();
        using var output = BreakableReport(root.Path);
        var broken = new ReportBreak();
        var handler = new Mock<IPostImportHandler>();
        handler.Setup(h => h.CanHandle("account")).Returns(true);
        handler.Setup(h => h.ExecuteAsync("account", It.IsAny<ImportContext>(), It.IsAny<CancellationToken>()))
            .Returns<string, ImportContext, CancellationToken>((_, context, _) =>
            {
                broken.Throw(context.OutputManager!, errorStream);
                return Task.CompletedTask;
            });
        var import = CreateLaterPhaseImport(precedingRow: false, rejectFile, postImportHandlers: new[] { handler.Object });
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, output, logged);
        options.RespectDisablePluginsSetting = true;
        var progress = new Mock<IProgressReporter>();
        var outcome = Observe(progress);

        ImportResult result;
        if (errorStream)
        {
            var thrown = await Assert.ThrowsAnyAsync<IOException>(() => RunLaterPhaseImport(import, options, progress));
            Assert.Same(broken.Failure, thrown);
            result = Assert.IsType<ImportResult>(outcome.Receipt);
        }
        else
        {
            result = await RunLaterPhaseImport(import, options, progress);
            Assert.Null(outcome.Receipt);
        }

        // The import stops at the handler: no associations, no completion, plugins restored once.
        Assert.Equal(1, broken.Attempts);
        Assert.Same(broken.Failure, Assert.Single(outcome.Reported));
        handler.Verify(h => h.ExecuteAsync("account", It.IsAny<ImportContext>(), It.IsAny<CancellationToken>()), Times.Once);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None), Times.Once);
        VerifyRequests(import.Client, "SetState", Times.Exactly(LaterTransitions));
        Assert.Equal(0, AssociateCalls(import.Client));
        Assert.False(result.Success);
        Assert.Equal(1 + LaterTransitions, result.RecordsImported);
        Assert.Equal(0, result.RelationshipsProcessed);
        Assert.Single(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
        var files = rejectFile ? 1 : 0;
        Assert.Equal(files, result.Errors.Count);
        Assert.Equal(files, result.Errors.Count(e => e.RecordId == import.FileRecord));
        Assert.Equal(files, logged.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OtherFailure_InAPostImportHandler_IsStillOnlyLogged(bool otherReport)
    {
        // Negative control: an ordinary handler failure, or another report's write failure, is unchanged.
        using var root = new TemporaryReportDirectory();
        using var output = new ImportOutputManager(Path.Combine(root.Path, "run"));
        using var other = BreakableReport(root.Path, "other");
        var broken = new ReportBreak();
        var handler = new Mock<IPostImportHandler>();
        handler.Setup(h => h.CanHandle("account")).Returns(true);
        handler.Setup(h => h.ExecuteAsync("account", It.IsAny<ImportContext>(), It.IsAny<CancellationToken>()))
            .Returns<string, ImportContext, CancellationToken>((_, _, _) =>
            {
                if (otherReport) broken.Throw(other, errorStream: false);
                throw new IOException("handler unavailable");
            });
        var import = CreateLaterPhaseImport(precedingRow: false, rejectFile: false, postImportHandlers: new[] { handler.Object });
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, output, logged);
        options.RespectDisablePluginsSetting = true;
        var progress = new Mock<IProgressReporter>();
        var outcome = Observe(progress);

        var result = await RunLaterPhaseImport(import, options, progress);

        Assert.Empty(outcome.Reported);
        progress.Verify(p => p.Complete(It.Is<MigrationResult>(m => m.Success)), Times.Once);
        Assert.True(result.Success);
        Assert.Equal(1, result.RelationshipsProcessed);
        Assert.Empty(result.Errors);
        Assert.Empty(logged);
        Assert.DoesNotContain(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
        await output.WriteSummaryAsync(result, null, null);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OwnReportFailure_InTheRestorationNotice_IsRaisedAfterRestoringOnce(bool errorStream, bool rejectFile)
    {
        var import = CreateLaterPhaseImport(precedingRow: false, rejectFile);
        using var root = new TemporaryReportDirectory();
        using var output = BreakableReport(root.Path);
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, output, logged);
        options.RespectDisablePluginsSetting = true;
        var broken = new ReportBreak();
        var progress = new Mock<IProgressReporter>();
        var notice = (ProgressEventArgs e) => e.Message != null && e.Message.StartsWith("Re-enabling", StringComparison.Ordinal);
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => notice(e)))).Callback(() => broken.Throw(output, errorStream));
        var outcome = Observe(progress);

        ImportResult result;
        if (errorStream)
        {
            var thrown = await Assert.ThrowsAnyAsync<IOException>(() => RunLaterPhaseImport(import, options, progress));
            Assert.Same(broken.Failure, thrown);
            result = Assert.IsType<ImportResult>(outcome.Receipt);
        }
        else
        {
            result = await RunLaterPhaseImport(import, options, progress);
            Assert.Null(outcome.Receipt);
        }

        // Restoration ran once, then the failure took the report handling instead of a successful Complete.
        progress.Verify(p => p.Report(It.Is<ProgressEventArgs>(e => notice(e))), Times.Once);
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None), Times.Once);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
        Assert.Same(broken.Failure, Assert.Single(outcome.Reported));
        Assert.False(result.Success);
        Assert.Equal(1 + LaterTransitions, result.RecordsImported);
        Assert.Equal(1, result.RelationshipsProcessed);
        Assert.Equal(0, result.RelationshipsFailed);
        Assert.Single(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
        var files = rejectFile ? 1 : 0;
        Assert.Equal(files, result.Errors.Count);
        Assert.Equal(files, result.Errors.Count(e => e.RecordId == import.FileRecord));
        Assert.Equal(files, logged.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnReportFailure_InTheRestorationNotice_KeepsThePrimaryOutcome(bool cancelled)
    {
        var import = CreateLaterPhaseImport(precedingRow: false);
        var poolFailure = new IOException("pool unavailable");
        if (!cancelled)
            _connectionPool.Setup(p => p.GetTotalRecommendedParallelism()).Throws(poolFailure);
        using var root = new TemporaryReportDirectory();
        using var output = BreakableReport(root.Path);
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, output, logged);
        options.RespectDisablePluginsSetting = true;
        var broken = new ReportBreak();
        var cancellation = new OperationCanceledException();
        var progress = new Mock<IProgressReporter>();
        var completed = LaterNotice(LaterObserverFailure.AssociationsCompleted);
        if (cancelled)
            progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message == completed))).Throws(cancellation);
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Phase == MigrationPhase.Complete)))
            .Callback(() => broken.Throw(output, errorStream: false));
        var outcome = Observe(progress);

        ImportResult result;
        if (cancelled)
        {
            var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunLaterPhaseImport(import, options, progress));
            Assert.Same(cancellation, thrown);
            Assert.Empty(outcome.Reported);
            result = Assert.IsType<ImportResult>(outcome.Receipt);
            Assert.Equal(1, result.RelationshipsProcessed);
            Assert.Equal(import.FileRecord, Assert.Single(result.Errors).RecordId);
            Assert.Single(logged);
        }
        else
        {
            result = await RunLaterPhaseImport(import, options, progress);
            Assert.Same(poolFailure, Assert.Single(outcome.Reported));
            Assert.Null(outcome.Receipt);
            // The operation failure keeps its row, sent to the callback once; the report is incomplete.
            var row = Assert.Single(result.Errors);
            Assert.Equal(poolFailure.Message, row.Message);
            Assert.Same(row, logged[^1]);
            Assert.Equal(2, logged.Count);
            Assert.Equal(2, output.ErrorCount);
        }

        Assert.Equal(1, broken.Attempts);
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None), Times.Once);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
        Assert.False(result.Success);
        Assert.Single(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
        Assert.Single(result.Warnings, w => w.Code == "FILE_UPLOAD_FAILED");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwallowedOwnReportFailure_IsNeverReportedAsASuccessfulCompletion(bool errorStream)
    {
        // A handler catches this import's report failure itself, with no file rejection.
        using var root = new TemporaryReportDirectory();
        using var output = BreakableReport(root.Path);
        var handler = new Mock<IPostImportHandler>();
        handler.Setup(h => h.CanHandle("account")).Returns(true);
        handler.Setup(h => h.ExecuteAsync("account", It.IsAny<ImportContext>(), It.IsAny<CancellationToken>()))
            .Returns<string, ImportContext, CancellationToken>((_, context, _) =>
            {
                Assert.ThrowsAny<IOException>(() =>
                {
                    if (errorStream) context.OutputManager!.LogError(new MigrationError { Message = BrokenReportLine });
                    else context.OutputManager!.LogProgress(BrokenReportLine);
                });
                return Task.CompletedTask;
            });
        var import = CreateLaterPhaseImport(precedingRow: false, rejectFile: false, postImportHandlers: new[] { handler.Object });
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, output, logged);
        options.RespectDisablePluginsSetting = true;
        var progress = new Mock<IProgressReporter>();
        var outcome = Observe(progress);

        var result = await RunLaterPhaseImport(import, options, progress);

        Assert.False(result.Success);
        Assert.Single(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
        Assert.Empty(result.Errors);
        Assert.Empty(logged);
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None), Times.Once);
        if (errorStream)
        {
            // Nothing else writes the error stream, so the import completes, but not as a success.
            Assert.Empty(outcome.Reported);
            progress.Verify(p => p.Complete(It.Is<MigrationResult>(m => !m.Success)), Times.Once);
            progress.Verify(p => p.Complete(It.Is<MigrationResult>(m => m.Success)), Times.Never);
            Assert.Equal(1, result.RelationshipsProcessed);
        }
        else
        {
            // The next progress-log line stops the import with the report handling.
            Assert.NotNull(output.IdentifyWriteFailure(Assert.Single(outcome.Reported)));
            progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
            Assert.Equal(0, result.RelationshipsProcessed);
        }
        await Assert.ThrowsAnyAsync<IOException>(() => output.WriteSummaryAsync(result, null, null));
    }

    public enum CallbackFailure { ThisReportsProgressLog, ThisReportsErrorStream, AnotherReport, Cancellation }

    public static IEnumerable<object[]> CallbackFailureCases()
    {
        foreach (var failure in Enum.GetValues<CallbackFailure>())
        foreach (var (continueOnError, unmappedFile) in new[] { (true, false), (false, false), (true, true) })
        foreach (var precedingRow in new[] { false, true })
            yield return new object[] { failure, continueOnError, unmappedFile, precedingRow };
    }

    [Theory]
    [MemberData(nameof(CallbackFailureCases))]
    public async Task FileRejection_CallbackFailure_DeliversTheReceiptAndRethrowsTheSameObjectOnce(
        CallbackFailure failure, bool continueOnError, bool unmappedFile, bool precedingRow)
    {
        var import = CreateLaterPhaseImport(precedingRow, unmappedFile: unmappedFile);
        using var root = new TemporaryReportDirectory();
        // In the error-stream case, the rejected file's own error line fails.
        using var output = new ImportOutputManager(Path.Combine(root.Path, "run"), (writer, line) =>
        {
            if (line.Contains(BrokenReportLine, StringComparison.Ordinal) ||
                (failure == CallbackFailure.ThisReportsErrorStream &&
                 line.Contains(import.FileRecord.ToString(), StringComparison.OrdinalIgnoreCase)))
                throw new IOException("private-output-path");
            writer.WriteLine(line);
        });
        using var other = BreakableReport(root.Path, "other");
        var cancellation = new OperationCanceledException();
        var broken = new ReportBreak();
        Exception? errorStreamFailure = null;
        var logged = new List<MigrationError>();
        var options = new ImportOptions
        {
            ContinueOnError = continueOnError,
            OutputManager = output,
            ErrorCallback = error =>
            {
                logged.Add(error);
                if (error.RecordId != import.FileRecord)
                {
                    output.LogError(error);
                    return;
                }
                switch (failure)
                {
                    case CallbackFailure.ThisReportsErrorStream:
                        try { output.LogError(error); }
                        catch (Exception ex) { errorStreamFailure = ex; throw; }
                        break;
                    case CallbackFailure.ThisReportsProgressLog:
                        output.LogError(error);
                        broken.Throw(output, errorStream: false);
                        break;
                    case CallbackFailure.AnotherReport:
                        output.LogError(error);
                        broken.Throw(other, errorStream: false);
                        break;
                    default:
                        output.LogError(error);
                        throw cancellation;
                }
            }
        };
        var progress = new Mock<IProgressReporter>();
        var outcome = Observe(progress);

        var thrown = await Record.ExceptionAsync(() => RunLaterPhaseImport(import, options, progress));

        // The callback's own exception object, rethrown once, after one receipt.
        var expected = failure switch
        {
            CallbackFailure.ThisReportsErrorStream => errorStreamFailure,
            CallbackFailure.Cancellation => cancellation,
            _ => broken.Failure
        };
        Assert.NotNull(expected);
        Assert.Same(expected, thrown);
        Assert.Equal(failure == CallbackFailure.ThisReportsErrorStream, output.IdentifyWriteFailure(thrown!)?.ErrorStream == true);
        Assert.Equal(failure == CallbackFailure.ThisReportsProgressLog, output.IdentifyWriteFailure(thrown!) is { ErrorStream: false });
        progress.As<IProgress<ImportResult>>().Verify(p => p.Report(It.IsAny<ImportResult>()), Times.Once);
        if (failure == CallbackFailure.Cancellation)
            Assert.Empty(outcome.Reported);
        else
            Assert.Same(expected, Assert.Single(outcome.Reported));

        // The import stopped in the file phase; the callback was called once for the file.
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
        VerifyRequests(import.Client, "InitializeFileBlocksUpload", unmappedFile ? Times.Never() : Times.Once());
        VerifyRequests(import.Client, "SetState", Times.Never());
        Assert.Equal(0, AssociateCalls(import.Client));
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None), Times.Once);
        var prior = precedingRow ? 1 : 0;
        Assert.Single(logged, e => e.RecordId == import.FileRecord);
        Assert.Equal(prior + 1, logged.Count);

        // The receipt carries the rejection once and no row for the callback failure.
        var result = Assert.IsType<ImportResult>(outcome.Receipt);
        Assert.False(result.Success);
        Assert.Equal(1, result.TiersProcessed);
        Assert.Equal(1 + LaterTransitions, result.RecordsImported);
        Assert.Equal(0, result.RelationshipsProcessed);
        Assert.Single(result.Errors, e => e.RecordId == import.FileRecord);
        Assert.Equal(prior, result.Errors.Count(e => e.Message == "Region is required"));
        Assert.Equal(prior + 1, result.Errors.Count);
        Assert.Single(result.Warnings, w => w.Code == "FILE_UPLOAD_FAILED");
        // Only this import's own report failure makes the report incomplete.
        var ownReport = failure is CallbackFailure.ThisReportsProgressLog or CallbackFailure.ThisReportsErrorStream;
        Assert.Equal(ownReport ? 1 : 0, result.Warnings.Count(w => w.Code == "REPORT_INCOMPLETE"));
        Assert.Equal(prior + (failure == CallbackFailure.ThisReportsErrorStream ? 0 : 1), output.ErrorCount);
    }

    // ---- #2218 review: report health after the last notification ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnReportFailure_SwallowedInComplete_FailsTheReturnedResultOnce(bool errorStream)
    {
        var import = CreateLaterPhaseImport(precedingRow: false, rejectFile: false);
        using var root = new TemporaryReportDirectory();
        using var output = BreakableReport(root.Path);
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, output, logged);
        options.RespectDisablePluginsSetting = true;
        var broken = new ReportBreak();
        MigrationResult? completion = null;
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Complete(It.IsAny<MigrationResult>())).Callback<MigrationResult>(m =>
        {
            completion = m;
            // The observer breaks this import's report and swallows the failure.
            try { broken.Throw(output, errorStream); }
            catch (IOException) { }
        });
        var outcome = Observe(progress);

        var result = await RunLaterPhaseImport(import, options, progress);

        Assert.Equal(1, broken.Attempts);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Once);
        // Complete already saw a success. The returned result is authoritative.
        Assert.True(Assert.IsType<MigrationResult>(completion).Success);
        Assert.Empty(outcome.Reported);
        Assert.Null(outcome.Receipt);
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None), Times.Once);
        Assert.False(result.Success);
        Assert.Single(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
        Assert.Equal(1, result.TiersProcessed);
        Assert.Equal(1 + LaterTransitions, result.RecordsImported);
        Assert.Equal(1, result.RelationshipsProcessed);
        Assert.Equal(0, result.RelationshipsFailed);
        Assert.Empty(result.Errors);
        Assert.Empty(logged);
        Assert.Equal(0, output.ErrorCount);
        await Assert.ThrowsAnyAsync<IOException>(() => output.WriteSummaryAsync(result, null, null));
        Assert.False(File.Exists(output.SummaryPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnReportFailure_SwallowedByTheFinalErrorCallback_KeepsTheRowAndAddsOneWarning(bool errorStream)
    {
        var import = CreateLaterPhaseImport(precedingRow: false, rejectFile: false);
        var poolFailure = new IOException("pool unavailable");
        _connectionPool.Setup(p => p.GetTotalRecommendedParallelism()).Throws(poolFailure);
        using var root = new TemporaryReportDirectory();
        using var output = BreakableReport(root.Path);
        var broken = new ReportBreak();
        var logged = new List<MigrationError>();
        var options = new ImportOptions
        {
            ContinueOnError = true,
            RespectDisablePluginsSetting = true,
            OutputManager = output,
            ErrorCallback = error =>
            {
                logged.Add(error);
                output.LogError(error);
                // The caller's callback then breaks this import's report and swallows the failure.
                try { broken.Throw(output, errorStream); }
                catch (IOException) { }
            }
        };
        var progress = new Mock<IProgressReporter>();
        var outcome = Observe(progress);

        var result = await RunLaterPhaseImport(import, options, progress);

        Assert.Equal(1, broken.Attempts);
        Assert.Same(poolFailure, Assert.Single(outcome.Reported));
        Assert.Null(outcome.Receipt);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None), Times.Once);
        Assert.False(result.Success);
        var row = Assert.Single(result.Errors);
        Assert.Equal(poolFailure.Message, row.Message);
        Assert.Same(row, Assert.Single(logged));
        Assert.Equal(1, output.ErrorCount);
        Assert.Single(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
        Assert.Equal(1 + LaterTransitions, result.RecordsImported);
        await Assert.ThrowsAnyAsync<IOException>(() => output.WriteSummaryAsync(result, null, null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OtherFailure_SwallowedInComplete_LeavesTheResultSuccessful(bool otherReport)
    {
        // Negative control: only this import's own manager makes the report incomplete.
        var import = CreateLaterPhaseImport(precedingRow: false, rejectFile: false);
        using var root = new TemporaryReportDirectory();
        using var output = new ImportOutputManager(Path.Combine(root.Path, "run"));
        using var other = BreakableReport(root.Path, "other");
        var broken = new ReportBreak();
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, output, logged);
        options.RespectDisablePluginsSetting = true;
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Complete(It.IsAny<MigrationResult>())).Callback(() =>
        {
            try
            {
                if (otherReport) broken.Throw(other, errorStream: false);
                throw new IOException("unrelated sink unavailable");
            }
            catch (IOException) { }
        });
        var outcome = Observe(progress);

        var result = await RunLaterPhaseImport(import, options, progress);

        Assert.Equal(otherReport ? 1 : 0, broken.Attempts);
        progress.Verify(p => p.Complete(It.Is<MigrationResult>(m => m.Success)), Times.Once);
        Assert.Empty(outcome.Reported);
        Assert.Null(outcome.Receipt);
        Assert.True(result.Success);
        Assert.Empty(result.Errors);
        Assert.Empty(logged);
        Assert.DoesNotContain(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
        await output.WriteSummaryAsync(result, null, null);
        Assert.True(File.Exists(output.SummaryPath));
    }

    public enum CompletionThrow { Unrelated, UnrelatedAfterOwnFailure, CancellationAfterOwnFailure }

    public static IEnumerable<object[]> CompletionThrowCases()
    {
        yield return new object[] { CompletionThrow.Unrelated, false };
        foreach (var errorStream in new[] { false, true })
        {
            yield return new object[] { CompletionThrow.UnrelatedAfterOwnFailure, errorStream };
            yield return new object[] { CompletionThrow.CancellationAfterOwnFailure, errorStream };
        }
    }

    [Theory]
    [MemberData(nameof(CompletionThrowCases))]
    public async Task CompleteThrowing_KeepsItsPrimaryOutcome_WithOneWarningOnlyForThisImportsReport(
        CompletionThrow kind, bool errorStream)
    {
        var import = CreateLaterPhaseImport(precedingRow: false, rejectFile: false);
        using var root = new TemporaryReportDirectory();
        using var output = BreakableReport(root.Path);
        var broken = new ReportBreak();
        var unrelated = new InvalidOperationException("completion unavailable");
        var cancellation = new OperationCanceledException();
        // Rows are recorded, not written, so the callback cannot raise its own report failure: the exception
        // under test stays the primary one in both streams.
        var logged = new List<MigrationError>();
        var options = new ImportOptions
        {
            ContinueOnError = true, RespectDisablePluginsSetting = true, OutputManager = output, ErrorCallback = logged.Add
        };
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Complete(It.IsAny<MigrationResult>())).Callback(() =>
        {
            if (kind != CompletionThrow.Unrelated)
            {
                try { broken.Throw(output, errorStream); }
                catch (IOException) { }
            }
            if (kind == CompletionThrow.CancellationAfterOwnFailure) throw cancellation;
            throw unrelated;
        });
        var outcome = Observe(progress);

        ImportResult result;
        if (kind == CompletionThrow.CancellationAfterOwnFailure)
        {
            var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunLaterPhaseImport(import, options, progress));
            Assert.Same(cancellation, thrown);
            Assert.Empty(outcome.Reported);
            progress.As<IProgress<ImportResult>>().Verify(p => p.Report(It.IsAny<ImportResult>()), Times.Once);
            result = Assert.IsType<ImportResult>(outcome.Receipt);
            Assert.Empty(result.Errors);
            Assert.Empty(logged);
        }
        else
        {
            result = await RunLaterPhaseImport(import, options, progress);
            Assert.Null(outcome.Receipt);
            Assert.Same(unrelated, Assert.Single(outcome.Reported));
            var row = Assert.Single(result.Errors);
            Assert.Equal(unrelated.Message, row.Message);
            Assert.Same(row, Assert.Single(logged));
        }

        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Once);
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None), Times.Once);
        Assert.False(result.Success);
        Assert.Equal(1 + LaterTransitions, result.RecordsImported);
        Assert.Equal(1, result.RelationshipsProcessed);
        Assert.Equal(kind == CompletionThrow.Unrelated ? 0 : 1, result.Warnings.Count(w => w.Code == "REPORT_INCOMPLETE"));
    }

    // ---- #2218 review: the plugin re-enable notice ----

    public enum RestorationNoticeFailure
    {
        Cancellation, CancellationWithFailingReceipt, IndependentIOException, AnotherReportsFailure, OrdinaryObserverFailure
    }

    private static bool IsRestorationNotice(ProgressEventArgs e) => e.Phase == MigrationPhase.Complete;

    public static IEnumerable<object[]> RestorationNoticeCases()
    {
        foreach (var failure in Enum.GetValues<RestorationNoticeFailure>())
        foreach (var rejectFile in new[] { false, true })
        foreach (var pluginFails in new[] { false, true })
            yield return new object[] { failure, rejectFile, pluginFails };
    }

    [Theory]
    [MemberData(nameof(RestorationNoticeCases))]
    public async Task RestorationNoticeFailure_WithNothingEarlier_IsRaisedOnceAfterRestoringOnce(
        RestorationNoticeFailure failure, bool rejectFile, bool pluginFails)
    {
        var import = CreateLaterPhaseImport(precedingRow: false, rejectFile);
        if (pluginFails)
        {
            _pluginStepManager.Setup(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None))
                .ThrowsAsync(new InvalidOperationException("plugin service unavailable"));
        }
        using var root = new TemporaryReportDirectory();
        using var output = new ImportOutputManager(Path.Combine(root.Path, "run"));
        using var other = BreakableReport(root.Path, "other");
        var broken = new ReportBreak();
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, output, logged);
        options.RespectDisablePluginsSetting = true;
        var cancellation = new OperationCanceledException();
        var independent = new IOException("notice sink unavailable");
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => IsRestorationNotice(e)))).Callback(() =>
        {
            switch (failure)
            {
                case RestorationNoticeFailure.Cancellation:
                case RestorationNoticeFailure.CancellationWithFailingReceipt:
                    throw cancellation;
                case RestorationNoticeFailure.IndependentIOException:
                    throw independent;
                case RestorationNoticeFailure.AnotherReportsFailure:
                    broken.Throw(other, errorStream: false);
                    break;
                default:
                    throw new InvalidOperationException("observer unavailable");
            }
        });
        var reported = new List<Exception>();
        progress.Setup(p => p.Error(It.IsAny<Exception>(), It.IsAny<string?>()))
            .Callback<Exception, string?>((ex, _) => reported.Add(ex));
        var receipts = new List<ImportResult>();
        progress.As<IProgress<ImportResult>>().Setup(p => p.Report(It.IsAny<ImportResult>())).Callback<ImportResult>(r =>
        {
            receipts.Add(r);
            if (failure == RestorationNoticeFailure.CancellationWithFailingReceipt)
                throw new IOException("receipt unavailable");
        });

        var cancelled = failure is RestorationNoticeFailure.Cancellation or RestorationNoticeFailure.CancellationWithFailingReceipt;
        ImportResult result;
        if (cancelled)
        {
            // The same cancellation object, after exactly one receipt, even when the receipt observer fails.
            var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunLaterPhaseImport(import, options, progress));
            Assert.Same(cancellation, thrown);
            Assert.Empty(reported);
            result = Assert.Single(receipts);
        }
        else
        {
            result = await RunLaterPhaseImport(import, options, progress);
            Assert.Empty(receipts);
        }

        // Plugins were re-enabled exactly once, after the notice, whatever it threw.
        progress.Verify(p => p.Report(It.Is<ProgressEventArgs>(e => IsRestorationNotice(e))), Times.Once);
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None), Times.Once);
        VerifyRequests(import.Client, "SetState", Times.Exactly(LaterTransitions));
        Assert.Equal(1, AssociateCalls(import.Client));
        Assert.Equal(1 + LaterTransitions, result.RecordsImported);
        Assert.Equal(1, result.RelationshipsProcessed);
        Assert.Equal(0, result.RelationshipsFailed);
        Assert.Equal(pluginFails, result.Warnings.Any(w => w.Code == ImportWarningCodes.PluginReenableFailed));
        var files = rejectFile ? 1 : 0;
        Assert.Equal(files, result.Warnings.Count(w => w.Code == "FILE_UPLOAD_FAILED"));
        Assert.DoesNotContain(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");

        if (failure == RestorationNoticeFailure.OrdinaryObserverFailure)
        {
            // Unchanged: any other notice failure is dropped and the import completes.
            progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Once);
            Assert.Empty(reported);
            Assert.Empty(result.Errors);
            Assert.Equal(files, logged.Count);
            return;
        }

        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
        Assert.False(result.Success);
        Assert.Equal(files, result.Errors.Count(e => e.RecordId == import.FileRecord));
        if (cancelled)
        {
            // No row for a cancellation; a rejected file is carried once.
            Assert.Equal(files, result.Errors.Count);
            Assert.Equal(files, logged.Count);
            return;
        }

        // An independent I/O failure takes the established error handling. Without a rejected file it is the
        // import's failure: one row, sent to the callback once. After a settled rejection it is an observer
        // failure: no row, and the rejection is carried once.
        var expected = failure == RestorationNoticeFailure.AnotherReportsFailure ? broken.Failure : independent;
        Assert.NotNull(expected);
        Assert.Null(output.IdentifyWriteFailure(expected!));
        Assert.Same(expected, Assert.Single(reported));
        var rows = rejectFile ? 0 : 1;
        Assert.Equal(rows, result.Errors.Count(e => e.Message == expected!.Message));
        Assert.Equal(rows + files, result.Errors.Count);
        Assert.Equal(rows + files, logged.Count);
        Assert.Equal(logged.Count, output.ErrorCount);
    }

    public enum EarlierOutcome { Cancellation, OperationFailure, OwnReportFailure }

    public static IEnumerable<object[]> EarlierOutcomeCases()
    {
        foreach (var earlier in Enum.GetValues<EarlierOutcome>())
        foreach (var notice in new[] { RestorationNoticeFailure.Cancellation, RestorationNoticeFailure.IndependentIOException })
        foreach (var rejectFile in new[] { false, true })
            yield return new object[] { earlier, notice, rejectFile };
    }

    [Theory]
    [MemberData(nameof(EarlierOutcomeCases))]
    public async Task RestorationNoticeFailure_AfterAnEarlierOutcome_NeverReplacesIt(
        EarlierOutcome earlier, RestorationNoticeFailure notice, bool rejectFile)
    {
        var import = CreateLaterPhaseImport(precedingRow: false, rejectFile);
        var poolFailure = new IOException("pool unavailable");
        if (earlier == EarlierOutcome.OperationFailure)
            _connectionPool.Setup(p => p.GetTotalRecommendedParallelism()).Throws(poolFailure);
        using var root = new TemporaryReportDirectory();
        // For the report case, this import's progress log fails at the association phase checkpoint.
        using var output = new ImportOutputManager(Path.Combine(root.Path, "run"), (writer, line) =>
        {
            if (earlier == EarlierOutcome.OwnReportFailure && line.Contains("Starting M2M", StringComparison.Ordinal))
                throw new IOException("private-output-path");
            writer.WriteLine(line);
        });
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: true, output, logged);
        options.RespectDisablePluginsSetting = true;
        var earlierCancellation = new OperationCanceledException();
        var noticeCancellation = new OperationCanceledException();
        var noticeFailure = new IOException("notice sink unavailable");
        var progress = new Mock<IProgressReporter>();
        if (earlier == EarlierOutcome.Cancellation)
        {
            var completed = LaterNotice(LaterObserverFailure.AssociationsCompleted);
            progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message == completed))).Throws(earlierCancellation);
        }
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => IsRestorationNotice(e)))).Callback(() =>
        {
            if (notice == RestorationNoticeFailure.Cancellation) throw noticeCancellation;
            throw noticeFailure;
        });
        var outcome = Observe(progress);

        ImportResult result;
        if (earlier == EarlierOutcome.Cancellation)
        {
            var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunLaterPhaseImport(import, options, progress));
            Assert.Same(earlierCancellation, thrown);
            Assert.Empty(outcome.Reported);
            progress.As<IProgress<ImportResult>>().Verify(p => p.Report(It.IsAny<ImportResult>()), Times.Once);
            result = Assert.IsType<ImportResult>(outcome.Receipt);
            Assert.Equal(1, result.RelationshipsProcessed);
        }
        else
        {
            // The notice's cancellation or failure does not escape or replace the earlier outcome.
            result = await RunLaterPhaseImport(import, options, progress);
            Assert.Null(outcome.Receipt);
            var primary = Assert.Single(outcome.Reported);
            if (earlier == EarlierOutcome.OperationFailure)
                Assert.Same(poolFailure, primary);
            else
                Assert.NotNull(output.IdentifyWriteFailure(primary));
        }

        progress.Verify(p => p.Report(It.Is<ProgressEventArgs>(e => IsRestorationNotice(e))), Times.Once);
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None), Times.Once);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
        Assert.False(result.Success);
        Assert.Equal(1 + LaterTransitions, result.RecordsImported);
        Assert.DoesNotContain(result.Errors, e => e.Message == noticeFailure.Message);
        Assert.DoesNotContain(logged, e => e.Message == noticeFailure.Message);
        Assert.Equal(earlier == EarlierOutcome.OwnReportFailure ? 1 : 0, result.Warnings.Count(w => w.Code == "REPORT_INCOMPLETE"));
        Assert.Equal(rejectFile ? 1 : 0, result.Warnings.Count(w => w.Code == "FILE_UPLOAD_FAILED"));

        var files = rejectFile ? 1 : 0;
        if (earlier == EarlierOutcome.OperationFailure)
        {
            // Unchanged: the operation failure keeps its row, sent to the callback once.
            var row = Assert.Single(result.Errors);
            Assert.Equal(poolFailure.Message, row.Message);
            Assert.Same(row, logged[^1]);
            Assert.Equal(files + 1, logged.Count);
        }
        else
        {
            Assert.Equal(files, result.Errors.Count);
            Assert.Equal(files, result.Errors.Count(e => e.RecordId == import.FileRecord));
            Assert.Equal(files, logged.Count);
        }
    }

    // ---- #2218 review: deferred counts confirmed before an interruption ----

    public enum DeferredInterruption { None, Cancellation, ProgressLogFailure, ErrorStreamFailure, OrdinaryObserverFailure, Strict }

    [Theory]
    [InlineData(DeferredInterruption.None)]
    [InlineData(DeferredInterruption.Cancellation)]
    [InlineData(DeferredInterruption.ProgressLogFailure)]
    [InlineData(DeferredInterruption.ErrorStreamFailure)]
    [InlineData(DeferredInterruption.OrdinaryObserverFailure)]
    [InlineData(DeferredInterruption.Strict)]
    public async Task DeferredInterruption_AtTheSecondEntity_KeepsConfirmedUpdatesAndFoundLookupFailuresOnce(
        DeferredInterruption kind)
    {
        // Pass 1 finds one account whose lookup is unresolved. Pass 2 updates one account (confirmed when its
        // bulk call returns), then announces the contact update, where the interruption happens.
        SetupSchemaValidatorNoMismatches();
        var (a1, a2, a3, c1, c2) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var data = CreateMultiEntityMigrationData(new Dictionary<string, List<Entity>>
        {
            ["account"] =
            [
                new Entity("account", a1) { ["parentaccountid"] = new EntityReference("account", a2) },
                new Entity("account", a2),
                new Entity("account", a3) { ["parentaccountid"] = new EntityReference("account", Guid.NewGuid()) }
            ],
            ["contact"] =
            [
                new Entity("contact", c1) { ["parentcustomerid"] = new EntityReference("contact", c2) },
                new Entity("contact", c2)
            ]
        });
        var plan = CreateMultiTierPlan(["account"], ["contact"]);
        plan.DeferredFields = new Dictionary<string, IReadOnlyList<string>>
        {
            ["account"] = new[] { "parentaccountid" },
            ["contact"] = new[] { "parentcustomerid" }
        };
        SetupBulkUpsertSuccess("account", 3);
        SetupBulkUpsertSuccess("contact", 2);
        foreach (var name in new[] { "account", "contact" })
        {
            _bulkExecutor.Setup(x => x.UpdateMultipleAsync(name, It.IsAny<IEnumerable<Entity>>(),
                    It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(),
                    It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new BulkOperationResult { SuccessCount = 1 });
        }

        using var root = new TemporaryReportDirectory();
        using var output = BreakableReport(root.Path);
        var broken = new ReportBreak();
        var logged = new List<MigrationError>();
        var options = new ImportOptions
        {
            ContinueOnError = kind != DeferredInterruption.Strict,
            RespectDisablePluginsSetting = false,
            OutputManager = output,
            ErrorCallback = error =>
            {
                logged.Add(error);
                output.LogError(error);
            }
        };
        var cancellation = new OperationCanceledException();
        var observerFailure = new InvalidOperationException("observer unavailable");
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e =>
                e.Phase == MigrationPhase.ProcessingDeferredFields && e.Entity == "contact")))
            .Callback(() =>
            {
                switch (kind)
                {
                    case DeferredInterruption.Cancellation: throw cancellation;
                    case DeferredInterruption.ProgressLogFailure: broken.Throw(output, errorStream: false); break;
                    case DeferredInterruption.ErrorStreamFailure: broken.Throw(output, errorStream: true); break;
                    case DeferredInterruption.OrdinaryObserverFailure: throw observerFailure;
                }
            });
        var outcome = Observe(progress);
        Task<ImportResult> Run() => _sut.ImportAsync(data, plan, options, progress.Object);

        ImportResult result;
        switch (kind)
        {
            case DeferredInterruption.Cancellation:
            {
                var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
                Assert.Same(cancellation, thrown);
                Assert.Empty(outcome.Reported);
                result = Assert.IsType<ImportResult>(outcome.Receipt);
                break;
            }
            case DeferredInterruption.ErrorStreamFailure:
            {
                var thrown = await Assert.ThrowsAnyAsync<IOException>(Run);
                Assert.Same(broken.Failure, thrown);
                Assert.Same(thrown, Assert.Single(outcome.Reported));
                result = Assert.IsType<ImportResult>(outcome.Receipt);
                break;
            }
            default:
                result = await Run();
                Assert.Null(outcome.Receipt);
                break;
        }

        var unresolvedRow = (MigrationError e) => e.RecordId == a3 && e.Phase == MigrationPhase.ProcessingDeferredFields;
        Assert.Equal(5, result.RecordsImported);
        Assert.Equal(kind == DeferredInterruption.Strict ? 0 : 1, _bulkExecutor.Invocations.Count(i =>
            i.Method.Name == nameof(IBulkOperationExecutor.UpdateMultipleAsync) && (string)i.Arguments[0] == "account"));
        Assert.Equal(kind == DeferredInterruption.None ? 1 : 0, _bulkExecutor.Invocations.Count(i =>
            i.Method.Name == nameof(IBulkOperationExecutor.UpdateMultipleAsync) && (string)i.Arguments[0] == "contact"));
        Assert.False(result.Success);

        switch (kind)
        {
            case DeferredInterruption.None:
                // Completed: the found lookup failure is one row, sent to the callback once; both updates count.
                progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Once);
                Assert.Empty(outcome.Reported);
                Assert.Equal(2, result.RecordsUpdated);
                Assert.Equal(1, result.UnresolvedLookupFailures);
                Assert.Same(Assert.Single(result.Errors, e => unresolvedRow(e)), Assert.Single(logged));
                Assert.Single(result.Errors);
                Assert.Equal(1, output.ErrorCount);
                Assert.DoesNotContain(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
                break;

            case DeferredInterruption.Cancellation:
            case DeferredInterruption.ProgressLogFailure:
            case DeferredInterruption.ErrorStreamFailure:
                // Interrupted before the phase returned: the confirmed account update and the found lookup
                // failure are kept once. The phase never returned, so the callback was not called for it.
                progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
                if (kind == DeferredInterruption.ProgressLogFailure)
                    Assert.Same(broken.Failure, Assert.Single(outcome.Reported));
                Assert.Equal(1, result.RecordsUpdated);
                Assert.Equal(1, result.UnresolvedLookupFailures);
                Assert.True(unresolvedRow(Assert.Single(result.Errors)));
                Assert.Empty(logged);
                Assert.Equal(0, output.ErrorCount);
                Assert.Equal(kind == DeferredInterruption.Cancellation ? 0 : 1,
                    result.Warnings.Count(w => w.Code == "REPORT_INCOMPLETE"));
                break;

            case DeferredInterruption.OrdinaryObserverFailure:
                // Negative control (#1945): no count is inferred for a phase stopped by any other failure.
                Assert.Same(observerFailure, Assert.Single(outcome.Reported));
                Assert.Equal(0, result.RecordsUpdated);
                Assert.Equal(0, result.UnresolvedLookupFailures);
                var row = Assert.Single(result.Errors);
                Assert.Equal(observerFailure.Message, row.Message);
                Assert.Same(row, Assert.Single(logged));
                Assert.DoesNotContain(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
                break;

            case DeferredInterruption.Strict:
                // Unchanged strict stop: nothing is written, the found row and the stop row are each reported once.
                var stop = Assert.IsType<UnresolvedLookupException>(Assert.Single(outcome.Reported));
                Assert.Single(stop.Errors);
                Assert.Equal(0, result.RecordsUpdated);
                Assert.Equal(1, result.UnresolvedLookupFailures);
                Assert.Equal(2, result.Errors.Count);
                Assert.Single(result.Errors, e => unresolvedRow(e));
                Assert.Single(result.Errors, e => e.Pattern == UnresolvedLookupException.ErrorPattern);
                Assert.Equal(2, logged.Count);
                Assert.All(result.Errors, e => Assert.Contains(e, logged));
                Assert.Equal(2, output.ErrorCount);
                break;
        }
    }

    public enum DeferredWriteInterruption { FallbackCancelled, FallbackProgressLogFailure, BulkRemainderCancelled }

    [Theory]
    [InlineData(DeferredWriteInterruption.FallbackCancelled, 2)]
    [InlineData(DeferredWriteInterruption.FallbackProgressLogFailure, 3)]
    [InlineData(DeferredWriteInterruption.BulkRemainderCancelled, 1)]
    public async Task DeferredInterruption_WithinAnEntityWrite_KeepsOnlyConfirmedUpdates(
        DeferredWriteInterruption kind, int confirmed)
    {
        SetupSchemaValidatorNoMismatches();
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        var data = CreateMigrationData("account", ids.Select((id, i) => new Entity("account", id)
        {
            ["parentaccountid"] = new EntityReference("account", ids[(i + 1) % ids.Length])
        }).ToList());
        var plan = CreateSingleTierPlan("account");
        plan.DeferredFields = new Dictionary<string, IReadOnlyList<string>> { ["account"] = new[] { "parentaccountid" } };
        SetupBulkUpsertSuccess("account", 3);

        using var cts = new CancellationTokenSource();
        var bulkCancellation = new OperationCanceledException();
        var update = _bulkExecutor.SetupSequence(x => x.UpdateMultipleAsync("account", It.IsAny<IEnumerable<Entity>>(),
            It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(),
            It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()));
        if (kind == DeferredWriteInterruption.BulkRemainderCancelled)
        {
            // The probe's one update is confirmed when it returns; the remaining call never returns, so its
            // outcome is unknown and is not counted.
            update.ReturnsAsync(new BulkOperationResult { SuccessCount = 1 }).ThrowsAsync(bulkCancellation);
        }
        else
        {
            update.ReturnsAsync(new BulkOperationResult
            {
                FailureCount = 1,
                Errors = [new BulkOperationError { Index = 0, Message = "UpdateMultiple is not enabled on the entity account" }]
            });
        }

        // Individual updates acquire one client each. The second acquisition requests cancellation: that update
        // still completes, and the third one never starts.
        var client = new Mock<IPooledClient>();
        var acquired = 0;
        _connectionPool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                if (++acquired == 2 && kind == DeferredWriteInterruption.FallbackCancelled)
                    cts.Cancel();
            })
            .ReturnsAsync(client.Object);

        using var root = new TemporaryReportDirectory();
        using var output = BreakableReport(root.Path);
        var broken = new ReportBreak();
        var logged = new List<MigrationError>();
        var options = new ImportOptions
        {
            ContinueOnError = true,
            RespectDisablePluginsSetting = false,
            OutputManager = output,
            ErrorCallback = error =>
            {
                logged.Add(error);
                output.LogError(error);
            }
        };
        var progress = new Mock<IProgressReporter>();
        if (kind == DeferredWriteInterruption.FallbackProgressLogFailure)
        {
            // The fallback's final progress notice, after all three updates succeeded.
            progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e =>
                    e.Phase == MigrationPhase.ProcessingDeferredFields && e.Current == 3)))
                .Callback(() => broken.Throw(output, errorStream: false));
        }
        var outcome = Observe(progress);

        ImportResult result;
        if (kind == DeferredWriteInterruption.FallbackProgressLogFailure)
        {
            result = await _sut.ImportAsync(data, plan, options, progress.Object, cts.Token);
            Assert.Null(outcome.Receipt);
            Assert.Same(broken.Failure, Assert.Single(outcome.Reported));
            Assert.Single(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
        }
        else
        {
            var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                _sut.ImportAsync(data, plan, options, progress.Object, cts.Token));
            if (kind == DeferredWriteInterruption.BulkRemainderCancelled)
                Assert.Same(bulkCancellation, thrown);
            else
                Assert.Equal(cts.Token, thrown.CancellationToken);
            Assert.Empty(outcome.Reported);
            result = Assert.IsType<ImportResult>(outcome.Receipt);
            Assert.DoesNotContain(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
        }

        var individualUpdates = client.Invocations.Count(i => i.Method.Name == "ExecuteAsync" &&
                                                               i.Arguments.Count > 0 && i.Arguments[0] is UpdateRequest);
        Assert.Equal(kind == DeferredWriteInterruption.BulkRemainderCancelled ? 0 : confirmed, individualUpdates);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
        Assert.False(result.Success);
        Assert.Equal(3, result.RecordsImported);
        // The fallback's own successes are counted once; the probe's not-supported result is not a success.
        Assert.Equal(confirmed, result.RecordsUpdated);
        Assert.Equal(0, result.UnresolvedLookupFailures);
        Assert.Empty(result.Errors);
        Assert.Empty(logged);
    }

    // ---- Deferred fallback: a row's acquisition, update or release interrupted, or failing ordinarily ----

    public enum DeferredRowStep { Acquire, Execute, Release }

    public enum DeferredRowFault { Cancellation, TokenCancellation, ProgressLogFailure, ErrorStreamFailure, OtherReportFailure, Ordinary }

    public static IEnumerable<object[]> DeferredRowFaultCases() =>
        from step in Enum.GetValues<DeferredRowStep>()
        from fault in Enum.GetValues<DeferredRowFault>()
        from continueOnError in new[] { false, true }
        select new object[] { step, fault, continueOnError };

    // Like FailAssociations: whichever ExecuteAsync overload the fallback binds to runs onUpdate for an UpdateRequest.
    private static void OnUpdates(Mock<IPooledClient> client, Action onUpdate)
    {
        System.Linq.Expressions.Expression<Func<OrganizationRequest, bool>> isUpdate = request => request is UpdateRequest;
        foreach (var method in typeof(IPooledClient).GetInterfaces().Append(typeof(IPooledClient))
                     .SelectMany(type => type.GetMethods())
                     .Where(m => m.Name == "ExecuteAsync" && m.ReturnType == typeof(Task<OrganizationResponse>) &&
                                 m.GetParameters().FirstOrDefault()?.ParameterType == typeof(OrganizationRequest)))
        {
            var c = System.Linq.Expressions.Expression.Parameter(typeof(IPooledClient), "c");
            var arguments = method.GetParameters().Select((parameter, i) => i == 0
                ? System.Linq.Expressions.Expression.Call(typeof(It), nameof(It.Is), new[] { typeof(OrganizationRequest) },
                    System.Linq.Expressions.Expression.Quote(isUpdate))
                : System.Linq.Expressions.Expression.Call(typeof(It), nameof(It.IsAny), new[] { parameter.ParameterType }));
            client.Setup(System.Linq.Expressions.Expression.Lambda<Func<IPooledClient, Task<OrganizationResponse>>>(
                    System.Linq.Expressions.Expression.Call(c, method, arguments), c))
                .Callback(onUpdate)
                .Returns(Task.FromResult<OrganizationResponse>(new UpdateResponse()));
        }
    }

    [Theory]
    [MemberData(nameof(DeferredRowFaultCases))]
    public async Task DeferredFallbackRowFault_InterruptionStopsWithConfirmedUpdates_OrdinaryFailureKeepsItsHandling(
        DeferredRowStep step, DeferredRowFault fault, bool continueOnError)
    {
        // Three accounts take the individual fallback. The fault hits the last row for a cancellation of the
        // caller's token, else the middle row with the caller's token still active.
        SetupSchemaValidatorNoMismatches();
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        var data = CreateMigrationData("account", ids.Select((id, i) => new Entity("account", id)
        {
            ["parentaccountid"] = new EntityReference("account", ids[(i + 1) % ids.Length])
        }).ToList());
        var plan = CreateSingleTierPlan("account");
        plan.DeferredFields = new Dictionary<string, IReadOnlyList<string>> { ["account"] = new[] { "parentaccountid" } };
        SetupBulkUpsertSuccess("account", 3);
        _bulkExecutor.Setup(x => x.UpdateMultipleAsync("account", It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkOperationResult
            {
                FailureCount = 1,
                Errors = [new BulkOperationError { Index = 0, Message = "UpdateMultiple is not enabled on the entity account" }]
            });

        using var cts = new CancellationTokenSource();
        using var root = new TemporaryReportDirectory();
        using var output = BreakableReport(root.Path);
        using var other = BreakableReport(root.Path, "other");
        var broken = new ReportBreak();
        Exception? expected = null;
        var interrupted = fault is not (DeferredRowFault.OtherReportFailure or DeferredRowFault.Ordinary);
        var faultRow = fault == DeferredRowFault.TokenCancellation ? 2 : 1;
        var faults = 0;
        void Fail(DeferredRowStep at)
        {
            if (at != step) return;
            faults++;
            switch (fault)
            {
                case DeferredRowFault.Cancellation: expected = new OperationCanceledException(); throw expected;
                case DeferredRowFault.TokenCancellation:
                    cts.Cancel();
                    expected = new OperationCanceledException(cts.Token);
                    throw expected;
                case DeferredRowFault.ProgressLogFailure: broken.Throw(output, errorStream: false); break;
                case DeferredRowFault.ErrorStreamFailure: broken.Throw(output, errorStream: true); break;
                case DeferredRowFault.OtherReportFailure: broken.Throw(other, errorStream: false); break;
                default: expected = new InvalidOperationException("deferred row fault"); throw expected;
            }
        }

        var client = new Mock<IPooledClient>();
        var (acquired, executed, released) = (0, 0, 0);
        _connectionPool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback(() => { if (++acquired == faultRow + 1) Fail(DeferredRowStep.Acquire); })
            .ReturnsAsync(client.Object);
        OnUpdates(client, () => { if (++executed == faultRow + 1) Fail(DeferredRowStep.Execute); });
        client.Setup(c => c.DisposeAsync()).Callback(() =>
        {
            if (++released != faultRow + 1) return;
            Fail(DeferredRowStep.Release);
            // A failed update whose release also fails keeps its own failure (interruption or rejection).
            if (step == DeferredRowStep.Execute)
                throw new InvalidOperationException("release failed");
        }).Returns(ValueTask.CompletedTask);

        var logged = new List<MigrationError>();
        var options = new ImportOptions
        {
            ContinueOnError = continueOnError,
            RespectDisablePluginsSetting = false,
            OutputManager = output,
            ErrorCallback = error =>
            {
                logged.Add(error);
                output.LogError(error);
            }
        };
        var notices = new List<ProgressEventArgs>();
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Phase == MigrationPhase.ProcessingDeferredFields)))
            .Callback<ProgressEventArgs>(notices.Add);
        var outcome = Observe(progress);
        Task<ImportResult> Run() => _sut.ImportAsync(data, plan, options, progress.Object, cts.Token);

        // A failed release after a confirmed update is not a rejection; an interruption is neither. A strict run
        // still stops on an ordinary release failure, after the middle row; with ContinueOnError the last row runs.
        var rejected = !interrupted && step != DeferredRowStep.Release;
        var stopped = interrupted || (!continueOnError && (rejected || step == DeferredRowStep.Release));
        var receipt = fault is DeferredRowFault.Cancellation or DeferredRowFault.TokenCancellation
            or DeferredRowFault.ErrorStreamFailure;
        ImportResult result;
        if (receipt)
        {
            var thrown = await Assert.ThrowsAnyAsync<Exception>(Run);
            Assert.Same(expected ?? broken.Failure, thrown);
            result = Assert.IsType<ImportResult>(outcome.Receipt);
        }
        else
        {
            result = await Run();
            Assert.Null(outcome.Receipt);
        }
        expected ??= broken.Failure;

        // The fault happened once, and no row after an interruption or a strict stop acquired a client.
        Assert.Equal(1, faults);
        Assert.Equal(fault == DeferredRowFault.TokenCancellation, cts.IsCancellationRequested);
        var lastRow = stopped ? faultRow : 2;
        Assert.Equal(lastRow + 1, acquired);
        Assert.Equal(lastRow + (step == DeferredRowStep.Acquire ? 0 : 1), executed);
        Assert.Equal(executed, released); // each acquired client is released exactly once
        progress.As<IProgress<ImportResult>>().Verify(p => p.Report(It.IsAny<ImportResult>()),
            receipt ? Times.Once() : Times.Never());
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), stopped ? Times.Never() : Times.Once());

        // Confirmed updates are kept, including one whose release failed, and including a strict stop on that
        // release failure (#2218). A strict ordinary acquire or update rejection keeps #1945: nothing is inferred.
        var confirmed = executed - (step == DeferredRowStep.Execute ? 1 : 0);
        var cleanupStop = stopped && !interrupted && step == DeferredRowStep.Release;
        Assert.Equal(stopped && rejected ? 0 : confirmed, result.RecordsUpdated);
        if (cleanupStop) Assert.Equal(2, result.RecordsUpdated);
        Assert.Equal(3, result.RecordsImported);
        var final = notices.Where(e => e.Current > 0).ToList();
        if (stopped)
        {
            Assert.Empty(final);
            Assert.False(result.Success);
        }
        else
        {
            Assert.Equal(3, Assert.Single(final).Current);
            Assert.Equal(confirmed, final[0].SuccessCount);
            Assert.Equal(rejected ? 1 : 0, final[0].FailureCount);
            if (!rejected) Assert.True(result.Success);
        }

        var ownReport = fault is DeferredRowFault.ProgressLogFailure or DeferredRowFault.ErrorStreamFailure;
        Assert.Equal(ownReport, result.Warnings.Any(w => w.Code == "REPORT_INCOMPLETE"));
        if (fault is DeferredRowFault.Cancellation or DeferredRowFault.TokenCancellation || !stopped)
            Assert.Empty(outcome.Reported);
        else
            Assert.Same(expected, Assert.Single(outcome.Reported));

        // An interrupted dispatched update needs verification. Acquisition and release are not writes.
        if (step == DeferredRowStep.Execute && fault is DeferredRowFault.Cancellation or DeferredRowFault.TokenCancellation)
        {
            Assert.True(Assert.Single(result.Errors).IsUnconfirmed);
            Assert.Equal(1, result.DeferredUpdatesUnconfirmed);
            Assert.Empty(logged);
        }
        else if (stopped && !interrupted)
        {
            var row = Assert.Single(result.Errors);
            Assert.Equal(expected!.Message, row.Message);
            Assert.Same(row, Assert.Single(logged));
            Assert.Equal(cleanupStop, row.CleanupDiagnostic);
            Assert.Null(row.Pattern);
        }
        else
        {
            Assert.Empty(result.Errors);
            Assert.Empty(logged);
        }
        Assert.Equal(logged.Count, output.ErrorCount);

        // The error line is kept in the report; the summary counts only a rejected record as failed.
        if (!ownReport)
        {
            await output.WriteSummaryAsync(result, null, null);
            using var summary = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(output.SummaryPath));
            Assert.Equal(stopped && rejected ? 1 : 0, summary.RootElement.GetProperty("recordsFailed").GetInt32());
            Assert.Equal(result.RecordsUpdated, summary.RootElement.GetProperty("recordsUpdated").GetInt32());
            Assert.Equal(result.Success, summary.RootElement.GetProperty("success").GetBoolean());
        }
    }

    // ---- #2218: a strict rejection whose client release is then interrupted ----

    public enum DeferredRejection { Ordinary, OtherReportFailure }

    public static IEnumerable<object[]> DeferredRejectionReleaseCases() =>
        from rejection in Enum.GetValues<DeferredRejection>()
        from release in Enum.GetValues<DeferredRowFault>()
        from continueOnError in new[] { false, true }
        select new object[] { rejection, release, continueOnError };

    [Theory]
    [MemberData(nameof(DeferredRejectionReleaseCases))]
    public async Task DeferredFallbackRejection_ThenReleaseFault_StrictKeepsRejectionAndConfirmedCount(
        DeferredRejection rejectionKind, DeferredRowFault releaseFault, bool continueOnError)
    {
        // Three accounts take the individual fallback. The middle row's update is rejected, ordinarily or with
        // another report's write failure, and that row's release then faults. The first row was confirmed.
        SetupSchemaValidatorNoMismatches();
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        var data = CreateMigrationData("account", ids.Select((id, i) => new Entity("account", id)
        {
            ["parentaccountid"] = new EntityReference("account", ids[(i + 1) % ids.Length])
        }).ToList());
        var plan = CreateSingleTierPlan("account");
        plan.DeferredFields = new Dictionary<string, IReadOnlyList<string>> { ["account"] = new[] { "parentaccountid" } };
        SetupBulkUpsertSuccess("account", 3);
        _bulkExecutor.Setup(x => x.UpdateMultipleAsync("account", It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkOperationResult
            {
                FailureCount = 1,
                Errors = [new BulkOperationError { Index = 0, Message = "UpdateMultiple is not enabled on the entity account" }]
            });

        using var cts = new CancellationTokenSource();
        using var root = new TemporaryReportDirectory();
        using var output = BreakableReport(root.Path);
        using var other = BreakableReport(root.Path, "other");
        var otherBreak = new ReportBreak();
        var ownBreak = new ReportBreak();
        Exception? rejection = null;
        Exception? secondary = null;
        const int faultRow = 1;

        var client = new Mock<IPooledClient>();
        var (acquired, executed, released) = (0, 0, 0);
        _connectionPool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback(() => acquired++)
            .ReturnsAsync(client.Object);
        OnUpdates(client, () =>
        {
            if (++executed != faultRow + 1) return;
            if (rejectionKind == DeferredRejection.OtherReportFailure)
            {
                try { otherBreak.Throw(other, errorStream: false); }
                catch (Exception ex) { rejection = ex; throw; }
            }
            rejection = new InvalidOperationException("deferred update rejected");
            throw rejection;
        });
        client.Setup(c => c.DisposeAsync()).Callback(() =>
        {
            if (++released != faultRow + 1) return;
            try
            {
                switch (releaseFault)
                {
                    case DeferredRowFault.Cancellation: throw new OperationCanceledException();
                    case DeferredRowFault.TokenCancellation:
                        cts.Cancel();
                        throw new OperationCanceledException(cts.Token);
                    case DeferredRowFault.ProgressLogFailure: ownBreak.Throw(output, errorStream: false); break;
                    case DeferredRowFault.ErrorStreamFailure: ownBreak.Throw(output, errorStream: true); break;
                    case DeferredRowFault.OtherReportFailure: new ReportBreak().Throw(other, errorStream: true); break;
                    default: throw new InvalidOperationException("release failed");
                }
            }
            catch (Exception ex)
            {
                secondary = ex;
                throw;
            }
        }).Returns(ValueTask.CompletedTask);

        var logged = new List<MigrationError>();
        var options = new ImportOptions
        {
            ContinueOnError = continueOnError,
            RespectDisablePluginsSetting = false,
            OutputManager = output,
            ErrorCallback = error =>
            {
                logged.Add(error);
                output.LogError(error);
            }
        };
        var notices = new List<ProgressEventArgs>();
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Phase == MigrationPhase.ProcessingDeferredFields)))
            .Callback<ProgressEventArgs>(notices.Add);
        var outcome = Observe(progress);
        Task<ImportResult> Run() => _sut.ImportAsync(data, plan, options, progress.Object, cts.Token);

        var interrupted = releaseFault is not (DeferredRowFault.OtherReportFailure or DeferredRowFault.Ordinary);
        var cancellation = releaseFault is DeferredRowFault.Cancellation or DeferredRowFault.TokenCancellation;
        var ownReport = releaseFault is DeferredRowFault.ProgressLogFailure or DeferredRowFault.ErrorStreamFailure;
        var strict = !continueOnError;
        // A strict run stops on the rejection. With ContinueOnError an interruption still stops the phase, and an
        // ordinary release failure is only logged.
        var stopped = strict || interrupted;
        // Strict: only this import's error stream, already broken, makes the stop's callback throw; the receipt
        // then carries the result. With ContinueOnError the interruption keeps its own handling.
        var receipt = strict
            ? releaseFault == DeferredRowFault.ErrorStreamFailure
            : cancellation || releaseFault == DeferredRowFault.ErrorStreamFailure;

        ImportResult result;
        Exception? thrown = null;
        if (receipt)
        {
            thrown = await Assert.ThrowsAnyAsync<Exception>(Run);
            result = Assert.IsType<ImportResult>(outcome.Receipt);
        }
        else
        {
            result = await Run();
            Assert.Null(outcome.Receipt);
        }

        // Each fault happened once. No row after the stop acquired a client, and each client was released once.
        Assert.NotNull(rejection);
        Assert.NotNull(secondary);
        Assert.Equal(releaseFault == DeferredRowFault.TokenCancellation, cts.IsCancellationRequested);
        var lastRow = stopped ? faultRow : 2;
        Assert.Equal(lastRow + 1, acquired);
        Assert.Equal(lastRow + 1, executed);
        Assert.Equal(executed, released);
        progress.As<IProgress<ImportResult>>().Verify(p => p.Report(It.IsAny<ImportResult>()),
            receipt ? Times.Once() : Times.Never());
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), stopped ? Times.Never() : Times.Once());
        if (stopped)
            Assert.Empty(notices.Where(e => e.Current > 0));

        Assert.Equal(3, result.RecordsImported);
        Assert.Equal(ownReport, result.Warnings.Any(w => w.Code == "REPORT_INCOMPLETE"));
        if (stopped) Assert.False(result.Success);

        if (strict)
        {
            // The rejection is the outcome, surfaced once. The secondary fault is not thrown and adds nothing.
            Assert.Same(rejection, Assert.Single(outcome.Reported));
            var row = Assert.Single(result.Errors);
            Assert.Equal(rejection!.Message, row.Message);
            Assert.False(row.CleanupDiagnostic);
            Assert.Same(row, Assert.Single(logged));
            // An interrupted release keeps the confirmed count it would have kept (#2218); an ordinary one is
            // unchanged (#1945): nothing is inferred for a strict ordinary stop.
            Assert.Equal(interrupted ? 1 : 0, result.RecordsUpdated);

            if (receipt)
            {
                // The stop's own callback hit this import's broken error stream: that failure is rethrown once,
                // and the rejection stays discoverable in the receipt, the row and the reported error.
                var callbackFailure = Assert.IsAssignableFrom<IOException>(thrown);
                Assert.NotNull(output.IdentifyWriteFailure(callbackFailure));
                Assert.NotSame(rejection, thrown);
                Assert.Equal(0, output.ErrorCount);
            }
            else
            {
                Assert.Equal(1, output.ErrorCount);
            }
        }
        else
        {
            // ContinueOnError: the rejection is counted, not a row. An interruption still stops the phase with its
            // own exception; an ordinary release failure is logged and the last row runs.
            Assert.Empty(result.Errors);
            Assert.Empty(logged);
            Assert.Equal(stopped ? 1 : 2, result.RecordsUpdated);
            if (receipt)
                Assert.Same(secondary, thrown);
            if (cancellation || !stopped)
                Assert.Empty(outcome.Reported);
            else
                Assert.Same(secondary, Assert.Single(outcome.Reported));
            Assert.Equal(0, output.ErrorCount);
        }

        // The summary counts the strict rejection as one failed record, never as a diagnostic.
        if (!ownReport)
        {
            await output.WriteSummaryAsync(result, null, null);
            using var summary = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(output.SummaryPath));
            Assert.Equal(strict ? 1 : 0, summary.RootElement.GetProperty("recordsFailed").GetInt32());
            Assert.Equal(result.RecordsUpdated, summary.RootElement.GetProperty("recordsUpdated").GetInt32());
        }
        else
        {
            await Assert.ThrowsAnyAsync<IOException>(() => output.WriteSummaryAsync(result, null, null));
        }
    }

    // ---- #2218 control: an observer failure after confirmed updates is not a marked stop ----

    [Fact]
    public async Task DeferredFallback_StrictObserverFailureAfterConfirmedUpdates_KeepsExistingOutcome()
    {
        SetupSchemaValidatorNoMismatches();
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        var data = CreateMigrationData("account", ids.Select((id, i) => new Entity("account", id)
        {
            ["parentaccountid"] = new EntityReference("account", ids[(i + 1) % ids.Length])
        }).ToList());
        var plan = CreateSingleTierPlan("account");
        plan.DeferredFields = new Dictionary<string, IReadOnlyList<string>> { ["account"] = new[] { "parentaccountid" } };
        SetupBulkUpsertSuccess("account", 3);
        _bulkExecutor.Setup(x => x.UpdateMultipleAsync("account", It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkOperationResult
            {
                FailureCount = 1,
                Errors = [new BulkOperationError { Index = 0, Message = "UpdateMultiple is not enabled on the entity account" }]
            });

        var client = new Mock<IPooledClient>();
        _connectionPool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        OnUpdates(client, () => { });
        client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);

        using var root = new TemporaryReportDirectory();
        using var output = new ImportOutputManager(Path.Combine(root.Path, "run"));
        var logged = new List<MigrationError>();
        var options = new ImportOptions
        {
            ContinueOnError = false,
            RespectDisablePluginsSetting = false,
            OutputManager = output,
            ErrorCallback = error =>
            {
                logged.Add(error);
                output.LogError(error);
            }
        };
        // The fallback's final notice, after all three updates were confirmed and released.
        var observerFailure = new InvalidOperationException("observer failed");
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e =>
                e.Phase == MigrationPhase.ProcessingDeferredFields && e.Current == 3)))
            .Throws(observerFailure);
        var outcome = Observe(progress);

        var result = await _sut.ImportAsync(data, plan, options, progress.Object);

        // Unchanged (#1945): the observer failure is not a marked stop, so nothing is inferred for the phase.
        Assert.Same(observerFailure, Assert.Single(outcome.Reported));
        Assert.Null(outcome.Receipt);
        Assert.False(result.Success);
        Assert.Equal(0, result.RecordsUpdated);
        var row = Assert.Single(result.Errors);
        Assert.Equal(observerFailure.Message, row.Message);
        Assert.False(row.CleanupDiagnostic);
        Assert.Same(row, Assert.Single(logged));
        client.Verify(c => c.DisposeAsync(), Times.Exactly(3));

        await output.WriteSummaryAsync(result, null, null);
        using var summary = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(output.SummaryPath));
        Assert.Equal(1, summary.RootElement.GetProperty("recordsFailed").GetInt32());
    }

    // ---- #2218: a reporting interruption at an association tick surfaces alone, whatever fails while it unwinds ----

    private const string MaskingFault = "masking fault";

    public enum TickInterruption { ProgressLog, ErrorStream, ObserverCancellation }

    // What else happens after the tick is interrupted and before the loop's workers have drained. None is the direct
    // control: the interruption alone.
    public enum InterruptionMask
    {
        None,
        // The interrupted worker's client release throws an ordinary IOException while the interruption unwinds.
        OwnRelease,
        // The caller cancels while the interrupted worker releases its client.
        LaterCancellation,
        LaterCancellationAndOwnRelease,
        // A second worker's ordinary release fault is recorded before the interrupted worker finishes.
        SiblingRelease,
        // A second worker's ordinary acquisition fault is recorded before the interrupted worker finishes.
        SiblingAcquisition
    }

    public enum AssociationRun { ContinueWithRejectedFile, Continue, Strict }

    public static IEnumerable<object[]> MaskedTickInterruptionCases()
    {
        foreach (var kind in Enum.GetValues<TickInterruption>())
        foreach (var mask in Enum.GetValues<InterruptionMask>())
        foreach (var (run, duplicate) in new[]
                 {
                     (AssociationRun.ContinueWithRejectedFile, false), (AssociationRun.ContinueWithRejectedFile, true),
                     (AssociationRun.Continue, true), (AssociationRun.Strict, false), (AssociationRun.Strict, true)
                 })
            yield return new object[] { kind, mask, run, duplicate };
    }

    [Theory]
    [MemberData(nameof(MaskedTickInterruptionCases))]
    public async Task TickInterruption_SurfacesAsIfAlone_AfterEveryWorkerDrains(
        TickInterruption kind, InterruptionMask mask, AssociationRun run, bool duplicate)
    {
        var rejectFile = run == AssociationRun.ContinueWithRejectedFile;
        var import = CreateLaterPhaseImport(precedingRow: false, rejectFile);
        var (operations, targetsPerOperation, sibling) = mask switch
        {
            // Two targets each: the sibling settles first, so only the interrupted worker reaches the final tick.
            InterruptionMask.SiblingRelease => (2, 2, SiblingFault.Release),
            // 500 targets each: the interrupted worker reaches the throttled tick on its own.
            InterruptionMask.SiblingAcquisition => (2, 500, SiblingFault.Acquisition),
            // One confirmed two-target Associate.
            _ => (1, 2, SiblingFault.None)
        };
        UseWorkerAssociations(import, operations, targetsPerOperation);
        using var cts = new CancellationTokenSource();
        var laterCancellation = mask is InterruptionMask.LaterCancellation or InterruptionMask.LaterCancellationAndOwnRelease;
        var workers = new AssociationWorkers(_connectionPool, import.Client.Object, cts, duplicate, sibling,
            ownReleaseFault: mask is InterruptionMask.OwnRelease or InterruptionMask.LaterCancellationAndOwnRelease,
            cancelCallerOnRelease: laterCancellation);
        using var root = new TemporaryReportDirectory();
        using var output = BreakableReport(root.Path);
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError: run != AssociationRun.Strict, output, logged);
        options.RespectDisablePluginsSetting = true;
        var broken = new ReportBreak();
        var cancellation = new OperationCanceledException();
        var tick = LaterNotice(LaterObserverFailure.AssociationTick);
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message == tick))).Callback(() =>
        {
            workers.Interrupted.TrySetResult();
            switch (kind)
            {
                case TickInterruption.ObserverCancellation: throw cancellation;
                case TickInterruption.ProgressLog: broken.Throw(output, errorStream: false); break;
                default: broken.Throw(output, errorStream: true); break;
            }
        });
        var outcome = Observe(progress);
        Task<ImportResult> Run() => import.Importer.ImportAsync(
            import.Data, CreateSingleTierPlan("account"), options, progress.Object, cts.Token);

        // As for the interruption alone: the progress log returns the failed result; the error-stream failure and the
        // observer's cancellation are rethrown, the same object, once, after the partial result.
        ImportResult result;
        if (kind == TickInterruption.ProgressLog)
        {
            result = await Run();
            Assert.Null(outcome.Receipt);
        }
        else
        {
            var thrown = await Assert.ThrowsAnyAsync<Exception>(Run);
            Assert.Same(kind == TickInterruption.ObserverCancellation ? cancellation : broken.Failure, thrown);
            result = Assert.IsType<ImportResult>(outcome.Receipt);
        }
        if (kind == TickInterruption.ObserverCancellation)
            Assert.Empty(outcome.Reported);
        else
            Assert.Same(broken.Failure, Assert.Single(outcome.Reported));
        Assert.Equal(kind == TickInterruption.ObserverCancellation ? 0 : 1, broken.Attempts);

        // Each worker client was used for one Associate and released exactly once. Nothing else was acquired.
        var clients = workers.Clients;
        Assert.Equal(sibling == SiblingFault.Release ? 2 : 1, clients.Length);
        Assert.Equal(sibling == SiblingFault.None ? 1 : 2, workers.Acquisitions);
        Assert.All(clients, client =>
        {
            Assert.Equal(1, AssociateCalls(client));
            client.Verify(c => c.DisposeAsync(), Times.Once);
        });
        Assert.Equal(0, AssociateCalls(import.Client));
        Assert.Equal(laterCancellation, cts.IsCancellationRequested);
        progress.Verify(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message == tick)), Times.Once);
        progress.Verify(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message == "[M2M] Completed")), Times.Never);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None), Times.Once);

        // Confirmed associations keep their counts in the phase's units (targets); the interruption is not a failed
        // association and, through the duplicate-key path, not a second success.
        var confirmed = sibling == SiblingFault.Release ? 2 * targetsPerOperation : targetsPerOperation;
        Assert.False(result.Success);
        Assert.Equal(1, result.TiersProcessed);
        Assert.Equal(1 + LaterTransitions, result.RecordsImported);
        Assert.Equal(confirmed, result.RelationshipsProcessed);
        Assert.Equal(0, result.RelationshipsFailed);
        Assert.Equal(kind == TickInterruption.ObserverCancellation ? 0 : 1,
            result.Warnings.Count(w => w.Code == "REPORT_INCOMPLETE"));

        // The settled file rejection is carried once and was sent to the callback once. Nothing that failed while the
        // interruption unwound is a row, a callback or a warning, and no row is made up for the interruption.
        var files = rejectFile ? 1 : 0;
        Assert.Equal(files, result.Warnings.Count(w => w.Code == "FILE_UPLOAD_FAILED"));
        Assert.Equal(files, result.Errors.Count);
        Assert.Equal(files, result.Errors.Count(e => e.RecordId == import.FileRecord));
        Assert.Equal(files, logged.Count);
        Assert.Equal(files, logged.Count(e => e.RecordId == import.FileRecord));
        Assert.Equal(files, output.ErrorCount);
        Assert.DoesNotContain(result.Errors.Concat(logged), e => e.Message.Contains(MaskingFault, StringComparison.Ordinal));
        Assert.DoesNotContain(result.Warnings, w => $"{w.Message} {w.Impact}".Contains(MaskingFault, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EarlierCallerCancellation_KeepsPrecedenceOverALaterTickInterruption(bool continueOnError)
    {
        // Control: the caller cancels while the Associate is in flight, before the tick. The tick's own progress-log
        // failure that follows is not captured, so the loop's cancellation is not replaced (unchanged behavior).
        var import = CreateLaterPhaseImport(precedingRow: false, rejectFile: false);
        UseWorkerAssociations(import, operations: 1, targetsPerOperation: 2);
        using var cts = new CancellationTokenSource();
        var workers = new AssociationWorkers(_connectionPool, import.Client.Object, cts, cancelCallerOnExecute: true);
        using var root = new TemporaryReportDirectory();
        using var output = BreakableReport(root.Path);
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError, output, logged);
        options.RespectDisablePluginsSetting = true;
        var broken = new ReportBreak();
        var tick = LaterNotice(LaterObserverFailure.AssociationTick);
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message == tick)))
            .Callback(() => broken.Throw(output, errorStream: false));
        var outcome = Observe(progress);

        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => import.Importer.ImportAsync(
            import.Data, CreateSingleTierPlan("account"), options, progress.Object, cts.Token));

        Assert.True(cts.IsCancellationRequested);
        Assert.Equal(1, broken.Attempts);
        Assert.NotSame(broken.Failure, thrown);
        Assert.Empty(outcome.Reported);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(import.PluginSteps, CancellationToken.None), Times.Once);
        var client = Assert.Single(workers.Clients);
        Assert.Equal(1, AssociateCalls(client));
        client.Verify(c => c.DisposeAsync(), Times.Once);

        var result = Assert.IsType<ImportResult>(outcome.Receipt);
        Assert.False(result.Success);
        Assert.Equal(2, result.RelationshipsProcessed);
        Assert.Equal(0, result.RelationshipsFailed);
        Assert.Empty(result.Errors);
        Assert.Empty(logged);
        Assert.Single(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task OrdinaryReleaseFault_WithoutATickInterruption_KeepsItsExistingHandling(
        bool continueOnError, bool siblingCancelled)
    {
        // Control: no reporting interruption, so nothing is captured or restored. The ordinary release failure stops
        // the import as before (#1945): its own row and callback, and no inferred association counts. With a second
        // worker, the cancellation that failure induces in the sibling's acquisition is not taken for an observer's.
        var import = CreateLaterPhaseImport(precedingRow: false, rejectFile: false);
        UseWorkerAssociations(import, operations: siblingCancelled ? 2 : 1, targetsPerOperation: 2);
        using var cts = new CancellationTokenSource();
        var workers = new AssociationWorkers(_connectionPool, import.Client.Object, cts,
            sibling: siblingCancelled ? SiblingFault.InducedCancellation : SiblingFault.None, ownReleaseFault: true);
        var logged = new List<MigrationError>();
        var options = RejectedFileOptions(continueOnError, null, logged);
        options.RespectDisablePluginsSetting = true;
        var progress = new Mock<IProgressReporter>();
        var outcome = Observe(progress);

        var result = await import.Importer.ImportAsync(
            import.Data, CreateSingleTierPlan("account"), options, progress.Object, cts.Token);

        var failure = Assert.IsType<IOException>(Assert.Single(outcome.Reported));
        Assert.Contains(MaskingFault, failure.Message);
        Assert.Null(outcome.Receipt);
        Assert.False(cts.IsCancellationRequested);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
        Assert.Equal(siblingCancelled ? 2 : 1, workers.Acquisitions);
        var client = Assert.Single(workers.Clients);
        Assert.Equal(1, AssociateCalls(client));
        client.Verify(c => c.DisposeAsync(), Times.Once);

        Assert.False(result.Success);
        Assert.Equal(0, result.RelationshipsProcessed);
        Assert.Equal(0, result.RelationshipsFailed);
        var row = Assert.Single(result.Errors);
        Assert.Equal(failure.Message, row.Message);
        Assert.Same(row, Assert.Single(logged));
        Assert.DoesNotContain(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
    }

    // Replaces the associations: each operation associates one account with targetsPerOperation accounts.
    private static void UseWorkerAssociations(LaterPhaseImport import, int operations, int targetsPerOperation)
    {
        var rows = import.Data.EntityData["account"];
        import.Data.RelationshipData = new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>
        {
            ["account"] = Enumerable.Range(0, operations).Select(op => new ManyToManyRelationshipData
            {
                RelationshipName = AssociationName, SourceEntityName = "account", SourceId = rows[op].Id,
                TargetEntityName = "account",
                TargetIds = Enumerable.Range(0, targetsPerOperation)
                    .Select(i => rows[1 + (op + i) % LaterTransitions].Id).ToList()
            }).ToList()
        };
    }

    // Like FailAssociations, for every ExecuteAsync overload, but each Associate call gets respond's task.
    private static void OnAssociations(Mock<IPooledClient> client, Func<Task<OrganizationResponse>> respond)
    {
        System.Linq.Expressions.Expression<Func<OrganizationRequest, bool>> isAssociate =
            request => request is AssociateRequest;
        var overloads = typeof(IPooledClient).GetInterfaces().Append(typeof(IPooledClient))
            .SelectMany(type => type.GetMethods())
            .Where(method => method.Name == "ExecuteAsync" &&
                             method.ReturnType == typeof(Task<OrganizationResponse>) &&
                             method.GetParameters().FirstOrDefault()?.ParameterType == typeof(OrganizationRequest))
            .ToList();
        Assert.NotEmpty(overloads);
        foreach (var method in overloads)
        {
            var c = System.Linq.Expressions.Expression.Parameter(typeof(IPooledClient), "c");
            var arguments = method.GetParameters().Select((parameter, i) => i == 0
                ? System.Linq.Expressions.Expression.Call(typeof(It), nameof(It.Is), new[] { typeof(OrganizationRequest) },
                    System.Linq.Expressions.Expression.Quote(isAssociate))
                : System.Linq.Expressions.Expression.Call(typeof(It), nameof(It.IsAny), new[] { parameter.ParameterType }));
            client.Setup(System.Linq.Expressions.Expression.Lambda<Func<IPooledClient, Task<OrganizationResponse>>>(
                    System.Linq.Expressions.Expression.Call(c, method, arguments), c))
                .Returns(respond);
        }
    }

    private enum SiblingFault { None, Release, Acquisition, InducedCancellation }

    // Pooled clients for the relationship phase. Acquisitions before the phase reads its parallelism get the import's
    // shared client; every later one is a worker's and gets a fresh client, so Associate calls and releases are counted
    // per client. The first worker acquisition is the worker whose tick is interrupted; with a sibling, the second is
    // the sibling's. The order of events is forced by signals, never by timing, and every wait is bounded.
    private sealed class AssociationWorkers
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

        private readonly IPooledClient _beforeThePhase;
        private readonly CancellationTokenSource _caller;
        private readonly bool _duplicate;
        private readonly SiblingFault _sibling;
        private readonly bool _ownReleaseFault;
        private readonly bool _cancelCallerOnExecute;
        private readonly bool _cancelCallerOnRelease;
        private readonly List<Mock<IPooledClient>> _clients = new();
        private readonly TaskCompletionSource _siblingAcquiring = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _siblingReleasing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _phaseStarted;
        private int _acquisitions;

        public AssociationWorkers(
            Mock<IDataverseConnectionPool> pool, IPooledClient beforeThePhase, CancellationTokenSource caller,
            bool duplicate = false, SiblingFault sibling = SiblingFault.None, bool ownReleaseFault = false,
            bool cancelCallerOnExecute = false, bool cancelCallerOnRelease = false)
        {
            _beforeThePhase = beforeThePhase;
            _caller = caller;
            _duplicate = duplicate;
            _sibling = sibling;
            _ownReleaseFault = ownReleaseFault;
            _cancelCallerOnExecute = cancelCallerOnExecute;
            _cancelCallerOnRelease = cancelCallerOnRelease;

            // Read once by the relationship phase, after its metadata client and right before its loop.
            pool.Setup(p => p.GetTotalRecommendedParallelism()).Returns(() =>
            {
                _phaseStarted = true;
                return sibling == SiblingFault.None ? 1 : 2;
            });
            pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync((DataverseClientOptions? _, string? _, CancellationToken token) => Acquire(token));
        }

        // Set by the progress observer when it interrupts the tick.
        public TaskCompletionSource Interrupted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Acquisitions => Volatile.Read(ref _acquisitions);

        public Mock<IPooledClient>[] Clients
        {
            get { lock (_clients) return _clients.ToArray(); }
        }

        private IPooledClient Acquire(CancellationToken token)
        {
            if (!_phaseStarted)
                return _beforeThePhase;

            var order = Interlocked.Increment(ref _acquisitions);
            if (order == 2 && _sibling == SiblingFault.Acquisition)
            {
                _siblingAcquiring.TrySetResult();
                Wait(Interrupted.Task);
                throw new IOException($"{MaskingFault}: sibling acquisition");
            }
            if (order == 2 && _sibling == SiblingFault.InducedCancellation)
            {
                // The loop's token is cancelled only when the first worker's fault is recorded.
                _siblingAcquiring.TrySetResult();
                Wait(Cancelled(token));
                throw new OperationCanceledException(token);
            }

            var client = new Mock<IPooledClient>();
            OnAssociations(client, () => AssociateAsync(order));
            client.Setup(c => c.DisposeAsync()).Returns(() => new ValueTask(ReleaseAsync(order, token)));
            lock (_clients) _clients.Add(client);
            return client.Object;
        }

        private async Task<OrganizationResponse> AssociateAsync(int order)
        {
            if (order == 1)
            {
                // The first worker settles only once the sibling has reached the step under test.
                if (_sibling == SiblingFault.Release)
                    await _siblingReleasing.Task.WaitAsync(Bound);
                else if (_sibling != SiblingFault.None)
                    await _siblingAcquiring.Task.WaitAsync(Bound);
                if (_cancelCallerOnExecute)
                    _caller.Cancel();
            }
            if (_duplicate)
                throw new InvalidOperationException("Cannot insert duplicate key");
            return null!;
        }

        private async Task ReleaseAsync(int order, CancellationToken token)
        {
            if (order == 2)
            {
                // The sibling settled its association first; its release fails once the tick is interrupted.
                _siblingReleasing.TrySetResult();
                await Interrupted.Task.WaitAsync(Bound);
                throw new IOException($"{MaskingFault}: sibling release");
            }
            if (_cancelCallerOnRelease)
                _caller.Cancel();
            // Recording a worker's fault cancels the loop's token, so the sibling's fault is recorded first.
            if (_sibling is SiblingFault.Release or SiblingFault.Acquisition)
                await Cancelled(token).WaitAsync(Bound);
            if (_ownReleaseFault)
                throw new IOException($"{MaskingFault}: release");
        }

        private static Task Cancelled(CancellationToken token)
        {
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(() => cancelled.TrySetResult());
            return cancelled.Task;
        }

        // Acquisition is set up synchronously, so the sibling's acquisition blocks its own worker, bounded.
        private static void Wait(Task task)
        {
            if (!task.Wait(Bound))
                throw new TimeoutException("A concurrent step under test never happened.");
        }
    }

    private sealed class TemporaryReportDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ppds-tiers-");
        public string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(recursive: true);
    }

    private readonly Mock<IDataverseConnectionPool> _connectionPool;
    private readonly Mock<IBulkOperationExecutor> _bulkExecutor;
    private readonly Mock<ICmtDataReader> _dataReader;
    private readonly Mock<IDependencyGraphBuilder> _graphBuilder;
    private readonly Mock<IExecutionPlanBuilder> _planBuilder;
    private readonly Mock<ISchemaValidator> _schemaValidator;
    private readonly Mock<IPluginStepManager> _pluginStepManager;
    private readonly DeferredFieldProcessor _deferredFieldProcessor;
    private readonly RelationshipProcessor _relationshipProcessor;
    private readonly BulkOperationProber _prober;
    private readonly TieredImporter _sut;

    public TieredImporterTests()
    {
        _connectionPool = new Mock<IDataverseConnectionPool>();
        _bulkExecutor = new Mock<IBulkOperationExecutor>();
        _dataReader = new Mock<ICmtDataReader>();
        _graphBuilder = new Mock<IDependencyGraphBuilder>();
        _planBuilder = new Mock<IExecutionPlanBuilder>();
        _schemaValidator = new Mock<ISchemaValidator>();
        _pluginStepManager = new Mock<IPluginStepManager>();

        // Set up pool statistics to avoid null reference
        _connectionPool.Setup(p => p.Statistics).Returns(new PoolStatistics());

        _prober = new BulkOperationProber(_bulkExecutor.Object);
        _deferredFieldProcessor = new DeferredFieldProcessor(_connectionPool.Object, _prober);
        _relationshipProcessor = new RelationshipProcessor(_connectionPool.Object);

        _sut = new TieredImporter(
            _connectionPool.Object,
            _bulkExecutor.Object,
            _dataReader.Object,
            _graphBuilder.Object,
            _planBuilder.Object,
            _schemaValidator.Object,
            _deferredFieldProcessor,
            _relationshipProcessor,
            _prober,
            migrationOptions: null,
            pluginStepManager: _pluginStepManager.Object,
            logger: null);
    }

    #region Helpers

    /// <summary>
    /// Creates a MigrationData with a single entity and its records.
    /// </summary>
    private static MigrationData CreateMigrationData(string entityName, List<Entity> records, EntitySchema? entitySchema = null)
    {
        var schema = entitySchema ?? new EntitySchema
        {
            LogicalName = entityName,
            PrimaryIdField = $"{entityName}id",
            DisplayName = entityName
        };

        return new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities = new List<EntitySchema> { schema }
            },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>
            {
                [entityName] = records
            }
        };
    }

    /// <summary>
    /// Creates a MigrationData with multiple entities.
    /// </summary>
    private static MigrationData CreateMultiEntityMigrationData(
        Dictionary<string, List<Entity>> entityRecords,
        List<EntitySchema>? schemas = null)
    {
        schemas ??= entityRecords.Keys.Select(name => new EntitySchema
        {
            LogicalName = name,
            PrimaryIdField = $"{name}id",
            DisplayName = name
        }).ToList();

        return new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities = schemas
            },
            EntityData = entityRecords.ToDictionary(
                kvp => kvp.Key,
                kvp => (IReadOnlyList<Entity>)kvp.Value)
        };
    }

    /// <summary>
    /// Creates a single-tier execution plan for the given entities.
    /// </summary>
    private static ExecutionPlan CreateSingleTierPlan(params string[] entityNames)
    {
        return new ExecutionPlan
        {
            Tiers = new List<ImportTier>
            {
                new ImportTier
                {
                    TierNumber = 0,
                    Entities = entityNames.ToList()
                }
            },
            DeferredFields = new Dictionary<string, IReadOnlyList<string>>()
        };
    }

    /// <summary>
    /// Creates a multi-tier execution plan.
    /// </summary>
    private static ExecutionPlan CreateMultiTierPlan(params string[][] tiers)
    {
        return new ExecutionPlan
        {
            Tiers = tiers.Select((entities, index) => new ImportTier
            {
                TierNumber = index,
                Entities = entities.ToList()
            }).ToList(),
            DeferredFields = new Dictionary<string, IReadOnlyList<string>>()
        };
    }

    /// <summary>
    /// Creates an empty FieldMetadataCollection.
    /// </summary>
    private static FieldMetadataCollection CreateEmptyFieldMetadata()
    {
        return new FieldMetadataCollection(
            new Dictionary<string, Dictionary<string, FieldValidity>>());
    }

    /// <summary>
    /// Creates a FieldMetadataCollection with all fields valid for create and update.
    /// </summary>
    private static FieldMetadataCollection CreateFieldMetadata(
        string entityName,
        params string[] fieldNames)
    {
        var entityFields = new Dictionary<string, FieldValidity>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in fieldNames)
        {
            entityFields[field] = new FieldValidity(true, true);
        }

        return new FieldMetadataCollection(
            new Dictionary<string, Dictionary<string, FieldValidity>>
            {
                [entityName] = entityFields
            });
    }

    /// <summary>
    /// Sets up schema validator to return empty metadata and no mismatches.
    /// </summary>
    private void SetupSchemaValidatorNoMismatches(FieldMetadataCollection? metadata = null)
    {
        metadata ??= CreateEmptyFieldMetadata();

        _schemaValidator
            .Setup(v => v.LoadTargetFieldMetadataAsync(
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<IProgressReporter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(metadata);

        _schemaValidator
            .Setup(v => v.DetectMissingColumns(
                It.IsAny<MigrationData>(),
                It.IsAny<FieldMetadataCollection>()))
            .Returns(new SchemaMismatchResult(new Dictionary<string, List<string>>()));

        _schemaValidator
            .Setup(v => v.ShouldIncludeField(
                It.IsAny<string>(),
                It.IsAny<ImportMode>(),
                It.IsAny<IReadOnlyDictionary<string, FieldValidity>?>(),
                out It.Ref<string?>.IsAny))
            .Returns(true);
    }

    /// <summary>
    /// Sets up bulk executor to return successful upsert results for a given entity.
    /// </summary>
    private void SetupBulkUpsertSuccess(string entityName, int recordCount)
    {
        // Probe call (1 record)
        var probeResult = new BulkOperationResult
        {
            SuccessCount = 1,
            FailureCount = 0,
            Errors = Array.Empty<BulkOperationError>()
        };

        // Remaining call
        var remainingResult = new BulkOperationResult
        {
            SuccessCount = Math.Max(0, recordCount - 1),
            FailureCount = 0,
            Errors = Array.Empty<BulkOperationError>()
        };

        _bulkExecutor.SetupSequence(x => x.UpsertMultipleAsync(
                entityName,
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(probeResult)
            .ReturnsAsync(remainingResult);
    }

    #endregion

    #region ImportAsync_SingleTier_ImportsAllEntities

    [Fact]
    public async Task ImportAsync_SingleTier_ImportsAllEntities()
    {
        // Arrange
        var records = new List<Entity>
        {
            new Entity("account") { Id = Guid.NewGuid(), ["name"] = "Contoso" },
            new Entity("account") { Id = Guid.NewGuid(), ["name"] = "Fabrikam" },
            new Entity("account") { Id = Guid.NewGuid(), ["name"] = "Northwind" }
        };

        var data = CreateMigrationData("account", records);
        var plan = CreateSingleTierPlan("account");

        SetupSchemaValidatorNoMismatches();
        SetupBulkUpsertSuccess("account", 3);

        var options = new ImportOptions { RespectDisablePluginsSetting = false };

        // Act
        var result = await _sut.ImportAsync(data, plan, options);

        // Assert
        result.RecordsImported.Should().Be(3);
        result.TiersProcessed.Should().Be(1);
        result.SourceRecordCount.Should().Be(3);
        result.Success.Should().BeTrue();
    }

    #endregion

    #region ImportAsync_MultipleTiers_ProcessesInDependencyOrder

    [Fact]
    public async Task ImportAsync_MultipleTiers_ProcessesInDependencyOrder()
    {
        // Arrange
        var accountRecords = new List<Entity>
        {
            new Entity("account") { Id = Guid.NewGuid(), ["name"] = "Contoso" }
        };
        var contactRecords = new List<Entity>
        {
            new Entity("contact") { Id = Guid.NewGuid(), ["firstname"] = "John" }
        };

        var data = CreateMultiEntityMigrationData(new Dictionary<string, List<Entity>>
        {
            ["account"] = accountRecords,
            ["contact"] = contactRecords
        });

        // account in tier 0, contact in tier 1 - simulates dependency ordering
        var plan = CreateMultiTierPlan(
            new[] { "account" },
            new[] { "contact" });

        SetupSchemaValidatorNoMismatches();

        // Track the order in which entities are imported
        var importOrder = new List<string>();

        // account bulk setup
        _bulkExecutor.Setup(x => x.UpsertMultipleAsync(
                "account",
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .Callback(() => importOrder.Add("account"))
            .ReturnsAsync(new BulkOperationResult
            {
                SuccessCount = 1,
                FailureCount = 0,
                Errors = Array.Empty<BulkOperationError>()
            });

        // contact bulk setup
        _bulkExecutor.Setup(x => x.UpsertMultipleAsync(
                "contact",
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .Callback(() => importOrder.Add("contact"))
            .ReturnsAsync(new BulkOperationResult
            {
                SuccessCount = 1,
                FailureCount = 0,
                Errors = Array.Empty<BulkOperationError>()
            });

        var options = new ImportOptions { RespectDisablePluginsSetting = false };

        // Act
        var result = await _sut.ImportAsync(data, plan, options);

        // Assert
        result.RecordsImported.Should().Be(2);
        result.TiersProcessed.Should().Be(2);
        // Verify account was imported before contact (tier 0 before tier 1)
        importOrder.Should().ContainInOrder("account", "contact");
    }

    #endregion

    #region ImportAsync_ParallelEntityImport_RespectsParallelism

    [Fact]
    public async Task ImportAsync_ParallelEntityImport_RespectsParallelism()
    {
        // Arrange: 3 entities in the same tier, parallelism limited to 1
        var entity1Records = new List<Entity>
        {
            new Entity("entity1") { Id = Guid.NewGuid() }
        };
        var entity2Records = new List<Entity>
        {
            new Entity("entity2") { Id = Guid.NewGuid() }
        };
        var entity3Records = new List<Entity>
        {
            new Entity("entity3") { Id = Guid.NewGuid() }
        };

        var data = CreateMultiEntityMigrationData(new Dictionary<string, List<Entity>>
        {
            ["entity1"] = entity1Records,
            ["entity2"] = entity2Records,
            ["entity3"] = entity3Records
        });

        var plan = CreateSingleTierPlan("entity1", "entity2", "entity3");

        SetupSchemaValidatorNoMismatches();

        var concurrentCount = 0;
        var maxConcurrent = 0;
        var lockObj = new object();

        void TrackConcurrency()
        {
            lock (lockObj)
            {
                concurrentCount++;
                if (concurrentCount > maxConcurrent) maxConcurrent = concurrentCount;
            }
        }

        void ReleaseConcurrency()
        {
            lock (lockObj)
            {
                concurrentCount--;
            }
        }

        // Setup bulk executor for all 3 entities
        foreach (var entityName in new[] { "entity1", "entity2", "entity3" })
        {
            _bulkExecutor.Setup(x => x.UpsertMultipleAsync(
                    entityName,
                    It.IsAny<IEnumerable<Entity>>(),
                    It.IsAny<BulkOperationOptions>(),
                    It.IsAny<DataverseClientOptions>(),
                    It.IsAny<IProgress<ProgressSnapshot>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    TrackConcurrency();
                    await Task.Delay(50); // Small delay to allow concurrent execution
                    ReleaseConcurrency();
                    return new BulkOperationResult
                    {
                        SuccessCount = 1,
                        FailureCount = 0,
                        Errors = Array.Empty<BulkOperationError>()
                    };
                });
        }

        var options = new ImportOptions
        {
            MaxParallelEntities = 1,
            RespectDisablePluginsSetting = false
        };

        // Act
        var result = await _sut.ImportAsync(data, plan, options);

        // Assert
        result.RecordsImported.Should().Be(3);
        // With MaxParallelEntities = 1, max concurrent should be exactly 1
        maxConcurrent.Should().Be(1);
    }

    #endregion

    #region ImportAsync_SchemaValidation_SkipsMissingColumns

    [Fact]
    public async Task ImportAsync_SchemaValidation_SkipsMissingColumns()
    {
        // Arrange
        var records = new List<Entity>
        {
            new Entity("account") { Id = Guid.NewGuid(), ["name"] = "Contoso", ["customfield"] = "value" }
        };

        var data = CreateMigrationData("account", records);
        var plan = CreateSingleTierPlan("account");

        var metadata = CreateEmptyFieldMetadata();

        _schemaValidator
            .Setup(v => v.LoadTargetFieldMetadataAsync(
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<IProgressReporter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(metadata);

        // Schema mismatch detected: "customfield" is missing
        var missingColumns = new Dictionary<string, List<string>>
        {
            ["account"] = new List<string> { "customfield" }
        };

        _schemaValidator
            .Setup(v => v.DetectMissingColumns(
                It.IsAny<MigrationData>(),
                It.IsAny<FieldMetadataCollection>()))
            .Returns(new SchemaMismatchResult(missingColumns));

        _schemaValidator
            .Setup(v => v.ShouldIncludeField(
                It.IsAny<string>(),
                It.IsAny<ImportMode>(),
                It.IsAny<IReadOnlyDictionary<string, FieldValidity>?>(),
                out It.Ref<string?>.IsAny))
            .Returns(true);

        SetupBulkUpsertSuccess("account", 1);

        // SkipMissingColumns = true means import should proceed with a warning
        var options = new ImportOptions
        {
            SkipMissingColumns = true,
            RespectDisablePluginsSetting = false
        };

        // Act
        var result = await _sut.ImportAsync(data, plan, options);

        // Assert
        result.Success.Should().BeTrue();
        result.Warnings.Should().Contain(w => w.Code == ImportWarningCodes.ColumnSkipped);
    }

    [Fact]
    public async Task ImportAsync_SchemaValidation_ThrowsWhenSkipMissingColumnsIsFalse()
    {
        // Arrange
        var records = new List<Entity>
        {
            new Entity("account") { Id = Guid.NewGuid(), ["name"] = "Contoso" }
        };

        var data = CreateMigrationData("account", records);
        var plan = CreateSingleTierPlan("account");

        var metadata = CreateEmptyFieldMetadata();

        _schemaValidator
            .Setup(v => v.LoadTargetFieldMetadataAsync(
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<IProgressReporter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(metadata);

        var missingColumns = new Dictionary<string, List<string>>
        {
            ["account"] = new List<string> { "customfield" }
        };

        _schemaValidator
            .Setup(v => v.DetectMissingColumns(
                It.IsAny<MigrationData>(),
                It.IsAny<FieldMetadataCollection>()))
            .Returns(new SchemaMismatchResult(missingColumns));

        // SkipMissingColumns = false (default) - should throw
        var options = new ImportOptions
        {
            SkipMissingColumns = false,
            RespectDisablePluginsSetting = false
        };

        // Act
        var act = async () => await _sut.ImportAsync(data, plan, options);

        // Assert
        await act.Should().ThrowAsync<SchemaMismatchException>();
    }

    #endregion

    #region ImportAsync_PluginDisable_DisablesBeforeImportEnablesAfter

    [Theory]
    [InlineData("cleanup")]
    [InlineData("completion")]
    [InlineData("cancellation")]
    public async Task ReportInterruptionCannotPreventOrRepeatRestoration(string scenario)
    {
        var data = CreateMigrationData("account", [new Entity("account", Guid.NewGuid())]);
        var schema = data.Schema.Entities.Single();
        schema.DisablePlugins = true;
        schema.ObjectTypeCode = 1;
        var steps = new[] { Guid.NewGuid() };
        _pluginStepManager.Setup(p => p.GetActivePluginStepsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(steps);
        SetupSchemaValidatorNoMismatches();
        SetupBulkUpsertSuccess("account", 1);
        using var stop = new CancellationTokenSource();
        var reporter = new Mock<IProgressReporter>();
        if (scenario == "completion")
            reporter.Setup(p => p.Complete(It.IsAny<MigrationResult>())).Throws(new IOException("Completion interrupted"));
        else
            reporter.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Phase == MigrationPhase.Complete)))
                .Throws(new InvalidOperationException("Cleanup observer failed"));
        if (scenario == "cancellation")
            reporter.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Phase == MigrationPhase.Importing)))
                .Callback(() =>
                {
                    stop.Cancel();
                    stop.Token.ThrowIfCancellationRequested();
                });

        Task<ImportResult> Run() => _sut.ImportAsync(data, CreateSingleTierPlan("account"),
            new ImportOptions(), reporter.Object, stop.Token);
        if (scenario == "cancellation")
        {
            var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
            Assert.Equal(stop.Token, cancellation.CancellationToken);
        }
        else
        {
            var result = await Run();
            Assert.Equal(1, result.RecordsImported);
            Assert.Equal(scenario == "cleanup", result.Success);
            reporter.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Once);
        }
        _pluginStepManager.Verify(p => p.DisablePluginStepsAsync(steps, It.IsAny<CancellationToken>()), Times.Once);
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(steps, CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task ImportAsync_PluginDisable_DisablesBeforeImportEnablesAfter()
    {
        // Arrange
        var records = new List<Entity>
        {
            new Entity("account") { Id = Guid.NewGuid(), ["name"] = "Contoso" }
        };

        var entitySchema = new EntitySchema
        {
            LogicalName = "account",
            PrimaryIdField = "accountid",
            DisplayName = "Account",
            DisablePlugins = true,
            ObjectTypeCode = 1
        };

        var data = CreateMigrationData("account", records, entitySchema);
        var plan = CreateSingleTierPlan("account");

        SetupSchemaValidatorNoMismatches();
        SetupBulkUpsertSuccess("account", 1);

        var pluginStepIds = new List<Guid> { Guid.NewGuid(), Guid.NewGuid() };

        _pluginStepManager
            .Setup(p => p.GetActivePluginStepsAsync(
                It.IsAny<IEnumerable<int>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(pluginStepIds);

        _pluginStepManager
            .Setup(p => p.DisablePluginStepsAsync(
                It.IsAny<IEnumerable<Guid>>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _pluginStepManager
            .Setup(p => p.EnablePluginStepsAsync(
                It.IsAny<IEnumerable<Guid>>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var options = new ImportOptions { RespectDisablePluginsSetting = true };

        // Act
        var result = await _sut.ImportAsync(data, plan, options);

        // Assert
        result.Success.Should().BeTrue();

        // Verify plugins were disabled before import
        _pluginStepManager.Verify(p => p.DisablePluginStepsAsync(
            It.Is<IEnumerable<Guid>>(ids => ids.Count() == 2),
            It.IsAny<CancellationToken>()), Times.Once);

        // Verify plugins were re-enabled after import
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(
            It.Is<IEnumerable<Guid>>(ids => ids.Count() == 2),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ImportAsync_PluginDisable_SkipTableOnly_DoesNotTouchPluginSteps()
    {
        var records = new List<Entity>
        {
            new Entity("account") { Id = Guid.NewGuid(), ["name"] = "Contoso" }
        };

        var entitySchema = new EntitySchema
        {
            LogicalName = "account",
            PrimaryIdField = "accountid",
            DisplayName = "Account",
            DisablePlugins = true,
            ObjectTypeCode = 1,
            ImportMode = ImportMode.Skip
        };

        var data = CreateMigrationData("account", records, entitySchema);
        var plan = CreateSingleTierPlan("account");

        SetupSchemaValidatorNoMismatches();

        var options = new ImportOptions { RespectDisablePluginsSetting = true };

        var result = await _sut.ImportAsync(data, plan, options);

        result.Success.Should().BeTrue();
        _pluginStepManager.Verify(p => p.GetActivePluginStepsAsync(
            It.IsAny<IEnumerable<int>>(),
            It.IsAny<CancellationToken>()), Times.Never);
        _pluginStepManager.Verify(p => p.DisablePluginStepsAsync(
            It.IsAny<IEnumerable<Guid>>(),
            It.IsAny<CancellationToken>()), Times.Never);
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(
            It.IsAny<IEnumerable<Guid>>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ImportAsync_PluginDisable_SkipAndWrittenTables_DisablesOnlyWrittenTable()
    {
        var entityRecords = new Dictionary<string, List<Entity>>
        {
            ["account"] = new() { new Entity("account") { Id = Guid.NewGuid(), ["name"] = "Contoso" } },
            ["contact"] = new() { new Entity("contact") { Id = Guid.NewGuid(), ["lastname"] = "Smith" } }
        };

        var schemas = new List<EntitySchema>
        {
            new()
            {
                LogicalName = "account",
                PrimaryIdField = "accountid",
                DisplayName = "Account",
                DisablePlugins = true,
                ObjectTypeCode = 1,
                ImportMode = ImportMode.Skip
            },
            new()
            {
                LogicalName = "contact",
                PrimaryIdField = "contactid",
                DisplayName = "Contact",
                DisablePlugins = true,
                ObjectTypeCode = 2
            }
        };

        var data = CreateMultiEntityMigrationData(entityRecords, schemas);
        var plan = CreateSingleTierPlan("account", "contact");

        SetupSchemaValidatorNoMismatches();
        SetupBulkUpsertSuccess("contact", 1);

        var pluginStepIds = new List<Guid> { Guid.NewGuid() };
        IEnumerable<int>? requestedTypeCodes = null;

        _pluginStepManager
            .Setup(p => p.GetActivePluginStepsAsync(
                It.IsAny<IEnumerable<int>>(),
                It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<int>, CancellationToken>((codes, _) => requestedTypeCodes = codes.ToList())
            .ReturnsAsync(pluginStepIds);
        _pluginStepManager
            .Setup(p => p.DisablePluginStepsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _pluginStepManager
            .Setup(p => p.EnablePluginStepsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var options = new ImportOptions { RespectDisablePluginsSetting = true };
        MigrationResult? reported = null;
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Complete(It.IsAny<MigrationResult>()))
            .Callback<MigrationResult>(r => reported = r);

        var result = await _sut.ImportAsync(data, plan, options, progress.Object);

        result.Success.Should().BeTrue();
        result.RecordsImported.Should().Be(1);
        reported.Should().NotBeNull();
        reported!.SourceRecordCount.Should().Be(2);
        reported.SkippedRecordCount.Should().Be(1, "the account record is in a table marked skip and is never written");
        requestedTypeCodes.Should().Equal(2);
        _pluginStepManager.Verify(p => p.DisablePluginStepsAsync(
            It.Is<IEnumerable<Guid>>(ids => ids.Count() == 1),
            It.IsAny<CancellationToken>()), Times.Once);
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(
            It.Is<IEnumerable<Guid>>(ids => ids.Count() == 1),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ImportAsync_PluginDisable_ReenablesEvenOnFailure()
    {
        // Arrange
        var records = new List<Entity>
        {
            new Entity("account") { Id = Guid.NewGuid(), ["name"] = "Contoso" }
        };

        var entitySchema = new EntitySchema
        {
            LogicalName = "account",
            PrimaryIdField = "accountid",
            DisplayName = "Account",
            DisablePlugins = true,
            ObjectTypeCode = 1
        };

        var data = CreateMigrationData("account", records, entitySchema);
        var plan = CreateSingleTierPlan("account");

        SetupSchemaValidatorNoMismatches();

        var pluginStepIds = new List<Guid> { Guid.NewGuid() };

        _pluginStepManager
            .Setup(p => p.GetActivePluginStepsAsync(
                It.IsAny<IEnumerable<int>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(pluginStepIds);

        _pluginStepManager
            .Setup(p => p.DisablePluginStepsAsync(
                It.IsAny<IEnumerable<Guid>>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _pluginStepManager
            .Setup(p => p.EnablePluginStepsAsync(
                It.IsAny<IEnumerable<Guid>>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // Simulate a bulk operation failure
        _bulkExecutor.Setup(x => x.UpsertMultipleAsync(
                "account",
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated failure"));

        var options = new ImportOptions { RespectDisablePluginsSetting = true };

        // Act
        var result = await _sut.ImportAsync(data, plan, options);

        // Assert
        result.Success.Should().BeFalse();

        // Plugins should still be re-enabled even though import failed
        _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(
            It.IsAny<IEnumerable<Guid>>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ImportAsync_PluginReenableFails_SurfacesPerStepWarnings()
    {
        // D5: when EnablePluginStepsAsync throws a PluginStepReenableException with
        // per-step failure detail, TieredImporter must emit an ImportWarning for each
        // failed step (plus a roll-up warning) rather than logging silently.
        var records = new List<Entity>
        {
            new Entity("account") { Id = Guid.NewGuid(), ["name"] = "Contoso" }
        };

        var entitySchema = new EntitySchema
        {
            LogicalName = "account",
            PrimaryIdField = "accountid",
            DisplayName = "Account",
            DisablePlugins = true,
            ObjectTypeCode = 1
        };

        var data = CreateMigrationData("account", records, entitySchema);
        var plan = CreateSingleTierPlan("account");

        SetupSchemaValidatorNoMismatches();
        SetupBulkUpsertSuccess("account", 1);

        var stepId1 = Guid.NewGuid();
        var stepId2 = Guid.NewGuid();
        var pluginStepIds = new List<Guid> { stepId1, stepId2 };

        _pluginStepManager
            .Setup(p => p.GetActivePluginStepsAsync(
                It.IsAny<IEnumerable<int>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(pluginStepIds);

        _pluginStepManager
            .Setup(p => p.DisablePluginStepsAsync(
                It.IsAny<IEnumerable<Guid>>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // Simulate token expiry after disable: one step fails, one succeeds.
        _pluginStepManager
            .Setup(p => p.EnablePluginStepsAsync(
                It.IsAny<IEnumerable<Guid>>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PluginStepReenableException(new (Guid, Exception)[]
            {
                (stepId1, new InvalidOperationException("token expired"))
            }));

        var options = new ImportOptions { RespectDisablePluginsSetting = true };

        // Act
        var result = await _sut.ImportAsync(data, plan, options);

        // Assert — per-step warning + roll-up warning are both present.
        result.Warnings.Should().Contain(w =>
            w.Code == ImportWarningCodes.PluginReenableFailed
            && w.Message.Contains(stepId1.ToString()));
        result.Warnings.Count(w => w.Code == ImportWarningCodes.PluginReenableFailed)
            .Should().BeGreaterThanOrEqualTo(2,
                "D5: one per-step warning plus a roll-up warning must be emitted");
    }

    #endregion

    #region PrepareRecordForImport_RemapsEntityReferences

    [Fact]
    public async Task PrepareRecordForImport_RemapsEntityReferences()
    {
        // Arrange: contact references an account via a lookup. The account was already
        // imported so its ID mapping exists.
        var accountId = Guid.NewGuid();
        var contactId = Guid.NewGuid();

        var accountRecords = new List<Entity>
        {
            new Entity("account") { Id = accountId, ["name"] = "Contoso" }
        };
        var contactRecords = new List<Entity>
        {
            new Entity("contact")
            {
                Id = contactId,
                ["firstname"] = "John",
                ["parentcustomerid"] = new EntityReference("account", accountId)
            }
        };

        var data = CreateMultiEntityMigrationData(new Dictionary<string, List<Entity>>
        {
            ["account"] = accountRecords,
            ["contact"] = contactRecords
        });

        // account in tier 0, contact in tier 1
        var plan = CreateMultiTierPlan(
            new[] { "account" },
            new[] { "contact" });

        SetupSchemaValidatorNoMismatches();

        // Account bulk setup - single record, probe succeeds
        _bulkExecutor.Setup(x => x.UpsertMultipleAsync(
                "account",
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkOperationResult
            {
                SuccessCount = 1,
                FailureCount = 0,
                Errors = Array.Empty<BulkOperationError>()
            });

        // Contact bulk setup - capture the prepared entity to verify remapping
        Entity? capturedContact = null;
        _bulkExecutor.Setup(x => x.UpsertMultipleAsync(
                "contact",
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<Entity>, BulkOperationOptions, DataverseClientOptions?, IProgress<ProgressSnapshot>?, CancellationToken>(
                (_, entities, _, _, _, _) => capturedContact = entities.FirstOrDefault())
            .ReturnsAsync(new BulkOperationResult
            {
                SuccessCount = 1,
                FailureCount = 0,
                Errors = Array.Empty<BulkOperationError>()
            });

        var options = new ImportOptions { RespectDisablePluginsSetting = false };

        // Act
        var result = await _sut.ImportAsync(data, plan, options);

        // Assert
        result.RecordsImported.Should().Be(2);
        // The contact's parentcustomerid should still reference the account
        // (in this case IDs are preserved since TieredImporter maps oldId -> oldId)
        capturedContact.Should().NotBeNull();
        capturedContact!.Contains("parentcustomerid").Should().BeTrue();
        var lookup = capturedContact["parentcustomerid"] as EntityReference
            ?? throw new InvalidOperationException("parentcustomerid should be an EntityReference");
        lookup.LogicalName.Should().Be("account");
        lookup.Id.Should().Be(accountId);
    }

    #endregion

    #region PrepareRecordForImport_StripsOwnerField_WhenConfigured

    [Fact]
    public async Task PrepareRecordForImport_StripsOwnerField_WhenConfigured()
    {
        // Arrange
        var ownerId = Guid.NewGuid();
        var records = new List<Entity>
        {
            new Entity("account")
            {
                Id = Guid.NewGuid(),
                ["name"] = "Contoso",
                ["ownerid"] = new EntityReference("systemuser", ownerId),
                ["createdby"] = new EntityReference("systemuser", ownerId),
                ["modifiedby"] = new EntityReference("systemuser", ownerId)
            }
        };

        var data = CreateMigrationData("account", records);
        var plan = CreateSingleTierPlan("account");

        SetupSchemaValidatorNoMismatches();

        // Capture what gets sent to bulk executor
        Entity? capturedEntity = null;
        _bulkExecutor.Setup(x => x.UpsertMultipleAsync(
                "account",
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<Entity>, BulkOperationOptions, DataverseClientOptions?, IProgress<ProgressSnapshot>?, CancellationToken>(
                (_, entities, _, _, _, _) => capturedEntity = entities.FirstOrDefault())
            .ReturnsAsync(new BulkOperationResult
            {
                SuccessCount = 1,
                FailureCount = 0,
                Errors = Array.Empty<BulkOperationError>()
            });

        var options = new ImportOptions
        {
            StripOwnerFields = true,
            RespectDisablePluginsSetting = false
        };

        // Act
        var result = await _sut.ImportAsync(data, plan, options);

        // Assert
        result.RecordsImported.Should().Be(1);
        capturedEntity.Should().NotBeNull();
        capturedEntity!.Contains("ownerid").Should().BeFalse("ownerid should be stripped");
        capturedEntity.Contains("createdby").Should().BeFalse("createdby should be stripped");
        capturedEntity.Contains("modifiedby").Should().BeFalse("modifiedby should be stripped");
        capturedEntity.Contains("name").Should().BeTrue("non-owner fields should be preserved");
    }

    #endregion

    [Fact]
    public async Task IdentityConflict_SavedMappingBlocksImportUntilAcknowledged()
    {
        var sourceId = Guid.NewGuid();
        var result = new PPDS.Migration.UserMapping.UserMappingResult
        {
            SourceUserCount = 1,
            TargetUserCount = 1,
            IdentityConflicts = new[]
            {
                new PPDS.Migration.UserMapping.UserMappingIdentityConflict
                {
                    Source = new PPDS.Migration.UserMapping.UserInfo { SystemUserId = sourceId, FullName = "Source" },
                    ConflictingCandidates = new[]
                    {
                        new PPDS.Migration.UserMapping.UserInfo { SystemUserId = Guid.NewGuid(), FullName = "Candidate" }
                    }
                }
            }
        };
        var path = Path.GetTempFileName();
        try
        {
            await new PPDS.Migration.UserMapping.UserMappingGenerator().WriteAsync(result, path);
            var reader = new UserMappingReader();
            var options = new ImportOptions { CurrentUserId = Guid.NewGuid(), UserMappings = await reader.ReadAsync(path) };
            var data = CreateMigrationData("account", new()
            {
                new Entity("account", Guid.NewGuid()) { ["ownerid"] = new EntityReference("systemuser", sourceId) }
            });
            var plan = CreateSingleTierPlan("account");
            SetupSchemaValidatorNoMismatches();
            SetupBulkUpsertSuccess("account", 1);
            await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.ImportAsync(data, plan, options));
            Assert.Empty(_bulkExecutor.Invocations);

            var file = System.Xml.Linq.XDocument.Load(path);
            var marker = file.Root!.Element("identityConflict")!;
            marker.SetAttributeValue("sourceId", Guid.NewGuid());
            file.Save(path);
            await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadAsync(path));
            marker.SetAttributeValue("sourceId", sourceId);
            marker.SetAttributeValue("useCurrentUser", true);
            file.Save(path);
            options.UserMappings = await reader.ReadAsync(path);
            _connectionPool.SetupGet(p => p.SourceCount).Returns(1);
            var verified = new Microsoft.Crm.Sdk.Messages.WhoAmIResponse();
            verified.Results["UserId"] = options.CurrentUserId!.Value;
            _connectionPool.Setup(p => p.ExecuteAsync(It.IsAny<Microsoft.Crm.Sdk.Messages.WhoAmIRequest>(),
                It.IsAny<CancellationToken>())).ReturnsAsync(verified);
            var imported = await _sut.ImportAsync(data, plan, options);
            Assert.Equal(1, imported.RecordsImported);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("SYSTEM", 0)]
    [InlineData("INTEGRATION", 0)]
    [InlineData("Support", 3)]
    [InlineData("Service", 5)]
    public async Task IdentityConflict_IgnoresDeterministicallyFilteredUser(string name, int mode)
    {
        var sourceId = Guid.NewGuid();
        var options = new ImportOptions { UserMappings = await ReadConflictFile($"<identityConflict sourceId='{sourceId}'/>") };
        var data = CreateMigrationData("systemuser", new()
        {
            new Entity("systemuser", Guid.NewGuid())
            {
                ["fullname"] = name, ["accessmode"] = new OptionSetValue(mode),
                ["parentsystemuserid"] = new EntityReference("systemuser", sourceId)
            }
        });
        SetupSchemaValidatorNoMismatches();
        var importer = new TieredImporter(_connectionPool.Object, _bulkExecutor.Object, _dataReader.Object,
            _graphBuilder.Object, _planBuilder.Object, _schemaValidator.Object, _deferredFieldProcessor,
            _relationshipProcessor, _prober, recordFilters: new[] { new PPDS.Migration.Import.Handlers.SystemUserHandler() });

        var result = await importer.ImportAsync(data, CreateSingleTierPlan("systemuser"), options);

        Assert.Equal(0, result.RecordsImported);
        Assert.Empty(_bulkExecutor.Invocations);
    }

    private static async Task<UserMappingCollection> ReadConflictFile(string entries, string settings = "")
    {
        var id = System.Xml.Linq.XElement.Parse($"<root>{entries}</root>").Element("identityConflict")!.Attribute("sourceId")!.Value;
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
            $"<mappings identityConflictCount='1' identityConflictSources='{id}' {settings}>{entries}</mappings>"));
        return await new UserMappingReader().ReadAsync(stream);
    }

    [Theory]
    [InlineData("ownerid", false, false)]
    [InlineData("ownerid", true, false)]
    [InlineData("ownerid", true, true)]
    [InlineData("createdby", false, false)]
    [InlineData("new_approver", false, false)]
    public async Task IdentityConflict_StopsBeforeAnyWrites(string field, bool strip, bool impersonate)
    {
        var id = Guid.NewGuid();
        var data = CreateMigrationData("account", new()
        {
            new Entity("account", Guid.NewGuid()),
            new Entity("account", Guid.NewGuid()) { [field] = new EntityReference("SystemUser", id) }
        });
        SetupSchemaValidatorNoMismatches();
        var options = new ImportOptions
        {
            UserMappings = await ReadConflictFile($"<identityConflict sourceId=\"{id}\"/>",
                $"defaultUserId=\"{Guid.NewGuid()}\""),
            CurrentUserId = Guid.NewGuid(),
            StripOwnerFields = strip,
            ImpersonateOwners = impersonate,
            ContinueOnError = true,
            SkipUnresolvedLookups = true
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _sut.ImportAsync(data, CreateSingleTierPlan("account"), options));
        Assert.Contains(id.ToString(), error.Message);
        Assert.Contains("useCurrentUser", error.Message);
        Assert.Empty(_pluginStepManager.Invocations);
        Assert.Empty(_bulkExecutor.Invocations);
        Assert.Empty(_connectionPool.Invocations);
    }

    [Theory]
    [InlineData("explicit")]
    [InlineData("acknowledged")]
    [InlineData("copy")]
    [InlineData("team")]
    [InlineData("unrelated")]
    public async Task IdentityConflict_OnlyAffectedUsersRequireResolution(string choice)
    {
        var source = Guid.NewGuid();
        var current = Guid.NewGuid();
        var target = Guid.NewGuid();
        var other = Guid.NewGuid();
        var logicalName = choice == "team" ? "team" : "systemuser";
        var owner = choice == "unrelated" ? other : source;
        var data = CreateMigrationData("account", new()
        {
            new Entity("account", Guid.NewGuid())
            {
                ["ownerid"] = new EntityReference(logicalName, owner),
                ["new_user"] = new EntityReference("systemuser", other)
            }
        });
        var ack = choice is "acknowledged" or "copy" ? " useCurrentUser=\"true\"" : "";
        var mapping = choice == "explicit" ? $"<mapping sourceId=\"{source}\" targetId=\"{target}\"/>" : "";
        var options = new ImportOptions
        {
            UserMappings = await ReadConflictFile($"<identityConflict sourceId=\"{source}\"{ack}/>{mapping}"),
            CurrentUserId = choice == "copy" ? null : current,
            RespectDisablePluginsSetting = false
        };

        _connectionPool.SetupGet(p => p.SourceCount).Returns(1);
        var response = new Microsoft.Crm.Sdk.Messages.WhoAmIResponse();
        response.Results["UserId"] = current;
        _connectionPool.Setup(p => p.ExecuteAsync(It.IsAny<Microsoft.Crm.Sdk.Messages.WhoAmIRequest>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(response);
        SetupSchemaValidatorNoMismatches();
        Entity? captured = null;
        _bulkExecutor.Setup(x => x.UpsertMultipleAsync("account", It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<Entity>, BulkOperationOptions, DataverseClientOptions?, IProgress<ProgressSnapshot>?, CancellationToken>(
                (_, entities, _, _, _, _) => captured = entities.Single())
            .ReturnsAsync(new BulkOperationResult { SuccessCount = 1, Errors = Array.Empty<BulkOperationError>() });

        var result = await _sut.ImportAsync(data, CreateSingleTierPlan("account"), options);

        Assert.Equal(1, result.RecordsImported);
        var actual = Assert.IsType<EntityReference>(captured!["ownerid"]);
        Assert.Equal(logicalName, actual.LogicalName);
        Assert.Equal(choice switch { "explicit" => target, "team" => source, _ => current }, actual.Id);
        Assert.Equal(choice == "copy" ? other : current, ((EntityReference)captured["new_user"]).Id);
        _connectionPool.Verify(p => p.ExecuteAsync(It.IsAny<Microsoft.Crm.Sdk.Messages.WhoAmIRequest>(),
            It.IsAny<CancellationToken>()), choice is "copy" or "acknowledged" ? Times.Once() : Times.Never());
        if (choice == "copy")
        {
            Assert.Null(options.CurrentUserId);
            Assert.Empty(options.UserMappings.Mappings);
        }
    }

    [Theory]
    [InlineData("metadata")]
    [InlineData("stripped")]
    [InlineData("stripAck")]
    [InlineData("metadataAck")]
    [InlineData("staleCaller")]
    [InlineData("zeroSources")]
    [InlineData("deferred")]
    [InlineData("multiple")]
    [InlineData("unknown")]
    [InlineData("party")]
    [InlineData("membershipSource")]
    [InlineData("membershipTarget")]
    public async Task IdentityConflict_RefusesWhenTheChoiceCannotBeHonored(string scenario)
    {
        var id = Guid.NewGuid();
        var record = new Entity("account", Guid.NewGuid());
        var owner = new EntityReference("systemuser", id);
        var data = CreateMigrationData("account", new() { record });
        var plan = CreateSingleTierPlan("account");
        SetupSchemaValidatorNoMismatches();
        if (scenario == "party")
        {
            var party = new Entity("activityparty") { ["partyid"] = owner };
            record["to"] = new EntityCollection(new[] { party });
        }
        else if (scenario.StartsWith("membership", StringComparison.Ordinal))
        {
            var source = scenario == "membershipSource" ? "systemuser" : "team";
            data.RelationshipData = new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>
            {
                [source] = new[]
                {
                    new ManyToManyRelationshipData
                    {
                        SourceEntityName = source, SourceId = id, TargetIds = new() { id },
                        TargetEntityName = source == "team" ? "systemuser" : "team"
                    }
                }
            };
        }
        else
        {
            record["ownerid"] = owner;
        }

        if (scenario is "metadata" or "metadataAck")
        {
            _schemaValidator.Setup(v => v.ShouldIncludeField("ownerid", ImportMode.Upsert,
                It.IsAny<IReadOnlyDictionary<string, FieldValidity>?>(), out It.Ref<string?>.IsAny)).Returns(false);
        }
        if (scenario == "deferred")
        {
            plan.DeferredFields = new Dictionary<string, IReadOnlyList<string>> { ["account"] = new[] { "ownerid" } };
        }

        _connectionPool.SetupGet(p => p.SourceCount).Returns(scenario switch { "multiple" => 2, "zeroSources" => 0, _ => 1 });
        var verified = new Microsoft.Crm.Sdk.Messages.WhoAmIResponse();
        verified.Results["UserId"] = Guid.NewGuid();
        _connectionPool.Setup(p => p.ExecuteAsync(It.IsAny<Microsoft.Crm.Sdk.Messages.WhoAmIRequest>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(verified);
        var entries = scenario is "multiple" or "unknown" or "stripAck" or "metadataAck" or "staleCaller" or "zeroSources"
            ? $"<identityConflict sourceId='{id}' useCurrentUser='true'/>"
            : $"<identityConflict sourceId='{id}'/><mapping sourceId='{id}' targetId='{Guid.NewGuid()}'/>";
        var options = new ImportOptions
        {
            UserMappings = await ReadConflictFile(entries),
            CurrentUserId = scenario switch { "unknown" => Guid.Empty, "staleCaller" => Guid.NewGuid(), _ => verified.UserId },
            StripOwnerFields = scenario is "stripped" or "stripAck",
            SkipMissingColumns = true
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.ImportAsync(data, plan, options));
        Assert.Contains("user", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_pluginStepManager.Invocations);
        Assert.Empty(_bulkExecutor.Invocations);
    }

    [Fact]
    public async Task IdentityConflict_SkippedEntityDoesNotRequireDecision()
    {
        var id = Guid.NewGuid();
        var data = CreateMigrationData("account", new()
        {
            new Entity("account", Guid.NewGuid()) { ["ownerid"] = new EntityReference("systemuser", id) }
        }, new EntitySchema { LogicalName = "account", ImportMode = ImportMode.Skip });
        var options = new ImportOptions { UserMappings = await ReadConflictFile($"<identityConflict sourceId='{id}'/>") };
        SetupSchemaValidatorNoMismatches();

        var result = await _sut.ImportAsync(data, CreateSingleTierPlan("account"), options);

        Assert.Equal(0, result.RecordsImported);
        Assert.Empty(_bulkExecutor.Invocations);
    }

    #region RemapEntityReference_UsesUserMapping_WhenAvailable

    [Fact]
    public async Task RemapEntityReference_UsesUserMapping_WhenAvailable()
    {
        // Arrange
        var sourceUserId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();

        var records = new List<Entity>
        {
            new Entity("account")
            {
                Id = Guid.NewGuid(),
                ["name"] = "Contoso",
                ["ownerid"] = new EntityReference("systemuser", sourceUserId)
            }
        };

        var data = CreateMigrationData("account", records);
        var plan = CreateSingleTierPlan("account");

        SetupSchemaValidatorNoMismatches();

        Entity? capturedEntity = null;
        _bulkExecutor.Setup(x => x.UpsertMultipleAsync(
                "account",
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<Entity>, BulkOperationOptions, DataverseClientOptions?, IProgress<ProgressSnapshot>?, CancellationToken>(
                (_, entities, _, _, _, _) => capturedEntity = entities.FirstOrDefault())
            .ReturnsAsync(new BulkOperationResult
            {
                SuccessCount = 1,
                FailureCount = 0,
                Errors = Array.Empty<BulkOperationError>()
            });

        var userMappings = new UserMappingCollection
        {
            Mappings = new Dictionary<Guid, PPDS.Migration.Models.UserMapping>
            {
                [sourceUserId] = new PPDS.Migration.Models.UserMapping
                {
                    SourceUserId = sourceUserId,
                    TargetUserId = targetUserId
                }
            }
        };

        var options = new ImportOptions
        {
            UserMappings = userMappings,
            StripOwnerFields = false,
            RespectDisablePluginsSetting = false
        };

        // Act
        var result = await _sut.ImportAsync(data, plan, options);

        // Assert
        result.RecordsImported.Should().Be(1);
        capturedEntity.Should().NotBeNull();
        capturedEntity!.Contains("ownerid").Should().BeTrue();
        var ownerRef = capturedEntity["ownerid"] as EntityReference
            ?? throw new InvalidOperationException("ownerid should be an EntityReference");
        ownerRef.Id.Should().Be(targetUserId, "user mapping should remap ownerid to the target user");
    }

    [Fact]
    public async Task RemapEntityReference_UsesCurrentUserFallback_WhenNoExplicitMapping()
    {
        // Arrange
        var sourceUserId = Guid.NewGuid();
        var currentUserId = Guid.NewGuid();

        var records = new List<Entity>
        {
            new Entity("account")
            {
                Id = Guid.NewGuid(),
                ["name"] = "Contoso",
                ["ownerid"] = new EntityReference("systemuser", sourceUserId)
            }
        };

        var data = CreateMigrationData("account", records);
        var plan = CreateSingleTierPlan("account");

        SetupSchemaValidatorNoMismatches();

        Entity? capturedEntity = null;
        _bulkExecutor.Setup(x => x.UpsertMultipleAsync(
                "account",
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<Entity>, BulkOperationOptions, DataverseClientOptions?, IProgress<ProgressSnapshot>?, CancellationToken>(
                (_, entities, _, _, _, _) => capturedEntity = entities.FirstOrDefault())
            .ReturnsAsync(new BulkOperationResult
            {
                SuccessCount = 1,
                FailureCount = 0,
                Errors = Array.Empty<BulkOperationError>()
            });

        var userMappings = new UserMappingCollection
        {
            Mappings = new Dictionary<Guid, PPDS.Migration.Models.UserMapping>(), // No explicit mappings
            UseCurrentUserAsDefault = true
        };

        var options = new ImportOptions
        {
            UserMappings = userMappings,
            CurrentUserId = currentUserId,
            StripOwnerFields = false,
            RespectDisablePluginsSetting = false
        };

        // Act
        var result = await _sut.ImportAsync(data, plan, options);

        // Assert
        result.RecordsImported.Should().Be(1);
        capturedEntity.Should().NotBeNull();
        var ownerRef = capturedEntity!["ownerid"] as EntityReference
            ?? throw new InvalidOperationException("ownerid should be an EntityReference");
        ownerRef.Id.Should().Be(currentUserId, "should fall back to current user when no explicit mapping exists");
        ownerRef.LogicalName.Should().Be("systemuser");
    }

    #endregion

    #region ImportAsync_BulkOperation_FallsBackToIndividual

    [Fact]
    public async Task ImportAsync_BulkOperation_FallsBackToIndividual()
    {
        // Arrange
        var records = new List<Entity>
        {
            new Entity("team") { Id = Guid.NewGuid(), ["name"] = "Team A" },
            new Entity("team") { Id = Guid.NewGuid(), ["name"] = "Team B" }
        };

        var data = CreateMigrationData("team", records);
        var plan = CreateSingleTierPlan("team");

        SetupSchemaValidatorNoMismatches();

        // Probe fails with "not supported" error
        _bulkExecutor.Setup(x => x.UpsertMultipleAsync(
                "team",
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkOperationResult
            {
                SuccessCount = 0,
                FailureCount = 1,
                Errors = new List<BulkOperationError>
                {
                    new BulkOperationError
                    {
                        Index = 0,
                        ErrorCode = -1,
                        Message = "UpsertMultiple is not enabled on the entity team"
                    }
                }
            });

        // Set up the pooled client for individual fallback operations
        var mockPooledClient = new Mock<IPooledClient>();
        mockPooledClient
            .Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpsertResponse
            {
                Results = { ["Target"] = new EntityReference("team", Guid.NewGuid()) }
            });

        _connectionPool
            .Setup(p => p.GetClientAsync(
                It.IsAny<Dataverse.Client.DataverseClientOptions?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockPooledClient.Object);

        var options = new ImportOptions
        {
            UseBulkApis = true,
            RespectDisablePluginsSetting = false
        };

        // Act
        var result = await _sut.ImportAsync(data, plan, options);

        // Assert
        result.RecordsImported.Should().Be(2);
        result.Warnings.Should().Contain(w => w.Code == ImportWarningCodes.BulkNotSupported);
    }

    #endregion

    #region ImportAsync_CancellationToken_StopsProcessing

    [Fact]
    public async Task ImportAsync_CancellationToken_StopsProcessing()
    {
        // Arrange
        var records = new List<Entity>
        {
            new Entity("account") { Id = Guid.NewGuid(), ["name"] = "Contoso" }
        };

        var data = CreateMigrationData("account", records);
        var plan = CreateSingleTierPlan("account");

        SetupSchemaValidatorNoMismatches();

        using var cts = new CancellationTokenSource();
        cts.Cancel(); // Cancel immediately

        var options = new ImportOptions { RespectDisablePluginsSetting = false };

        // Act
        var act = async () => await _sut.ImportAsync(data, plan, options, cancellationToken: cts.Token);

        // Assert
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    #endregion

    #region ImportAsync_ProgressReporter_ReportsPerEntity

    [Theory]
    [InlineData("Processing tier 0", false, 0)]
    [InlineData("[account]", false, 2)]
    [InlineData("[account]", true, 1)]
    [InlineData("ERROR:", true, 1)]
    [InlineData("Tier 0 completed", true, 1)]
    [InlineData("Starting deferred", true, 1)]
    [InlineData("Starting file column", true, 1)]
    [InlineData("Starting state transitions", true, 1)]
    [InlineData("Starting M2M", true, 1)]
    [InlineData("Failed second row", true, 1)]
    public Task InterruptedReport_PreservesOnlyActualRecordFailures(
        string checkpoint, bool mixed, int imported) =>
        VerifyInterruptedReport(checkpoint, mixed, imported);

    [Theory]
    [InlineData("error")]
    [InlineData("receipt")]
    [InlineData("cleanup")]
    public Task SecondaryObserverFailureDoesNotReplaceTheInterruptedReport(string observer) =>
        VerifyInterruptedReport("Failed second row", true, 1, observer);

    private async Task VerifyInterruptedReport(
        string checkpoint, bool mixed, int imported, string? observer = null)
    {
        var rows = new List<Entity> { new("account", Guid.NewGuid()), new("account", Guid.NewGuid()) };
        if (mixed) rows.Add(new Entity("account", Guid.NewGuid()));
        var data = CreateMigrationData("account", rows);
        if (checkpoint == "Starting file column")
            data.FileData = new Dictionary<string, IReadOnlyList<FileColumnData>>
            {
                ["account"] = [new FileColumnData { RecordId = rows[0].Id }]
            };
        var schema = data.Schema.Entities.Single();
        schema.DisablePlugins = true;
        schema.ObjectTypeCode = 1;
        var steps = new[] { Guid.NewGuid() };
        _pluginStepManager.Setup(p => p.GetActivePluginStepsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(steps);
        SetupSchemaValidatorNoMismatches();
        _bulkExecutor.SetupSequence(x => x.UpsertMultipleAsync(
            "account", It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(),
            It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkOperationResult { SuccessCount = 1 })
            .ReturnsAsync(mixed ? new BulkOperationResult
            {
                FailureCount = 2,
                Errors =
                [
                    new BulkOperationError { Index = 0, RecordId = rows[1].Id, Message = "Failed second row" },
                    new BulkOperationError { Index = 1, RecordId = rows[2].Id, Message = "Failed third row" }
                ]
            } : new BulkOperationResult { SuccessCount = 1 });

        var root = Directory.CreateTempSubdirectory("ppds-interrupted-");
        try
        {
            var log = new StringWriter();
            var failed = false;
            using var output = new ImportOutputManager(Path.Combine(root.FullName, "run"), (writer, line) =>
            {
                if (!failed && line.Contains(checkpoint, StringComparison.Ordinal))
                {
                    failed = true;
                    throw new IOException("private-output-path");
                }
                writer.WriteLine(line);
            });
            var options = new ImportOptions { OutputManager = output, ErrorCallback = output.LogError };
            var importer = new TieredImporter(_connectionPool.Object, _bulkExecutor.Object, _dataReader.Object,
                _graphBuilder.Object, _planBuilder.Object, _schemaValidator.Object, _deferredFieldProcessor,
                _relationshipProcessor, _prober, pluginStepManager: _pluginStepManager.Object,
                stateTransitionProcessor: new StateTransitionProcessor(_connectionPool.Object),
                fileColumnProcessor: new FileColumnProcessor(new FileColumnTransferHelper(_connectionPool.Object)));
            var result = await ObserveReportFailureAsync(importer, data, CreateSingleTierPlan("account"), options,
                checkpoint == "Failed second row", log, observer);

            Assert.True(failed);
            Assert.False(result.Success);
            Assert.Equal(imported, result.RecordsImported);
            var expected = mixed ? rows.Skip(1).Select(row => row.Id).ToArray() : Array.Empty<Guid>();
            result.Errors.Select(e => e.RecordId).Should().BeEquivalentTo(expected);
            Assert.DoesNotContain("private-output-path", log.ToString());
            Assert.Contains(result.Warnings, warning => warning.Message.Contains("incomplete"));
            _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(steps, CancellationToken.None), Times.Once);
            if (imported == 0) _bulkExecutor.VerifyNoOtherCalls();

            await Assert.ThrowsAnyAsync<IOException>(() => output.WriteSummaryAsync(result, null, null));
            Assert.False(File.Exists(output.SummaryPath));
            using var reader = new StreamReader(File.Open(output.ErrorsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            var lines = (await reader.ReadToEndAsync()).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            if (checkpoint == "Failed second row") Assert.Empty(lines);
            else
            {
                Assert.Equal(expected.Length, lines.Length);
                Assert.All(expected, id => Assert.Single(lines, line => line.Contains(id.ToString())));
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentReportFailure_PreservesBothEntitiesAndStopsBeforeNextTier(bool errorStream)
    {
        var data = CreateMultiEntityMigrationData(new Dictionary<string, List<Entity>>
        {
            ["account"] = [new Entity("account", Guid.NewGuid())],
            ["contact"] = [new Entity("contact", Guid.NewGuid())],
            ["lead"] = [new Entity("lead", Guid.NewGuid())]
        });
        SetupSchemaValidatorNoMismatches();
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        _bulkExecutor.Setup(x => x.UpsertMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(),
            It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(),
            It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .Returns(async (string name, IEnumerable<Entity> rows, BulkOperationOptions _, DataverseClientOptions? _,
                IProgress<ProgressSnapshot>? _, CancellationToken _) =>
            {
                if (Interlocked.Increment(ref calls) == 2) bothStarted.TrySetResult();
                await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
                return new BulkOperationResult
                {
                    FailureCount = 1,
                    Errors = [new BulkOperationError { RecordId = rows.Single().Id, Message = $"Rejected {name}" }]
                };
            });

        var root = Directory.CreateTempSubdirectory("ppds-parallel-");
        try
        {
            var interrupted = false;
            using var output = new ImportOutputManager(Path.Combine(root.FullName, "run"), (writer, line) =>
            {
                if ((errorStream ? line.StartsWith('{') : line.Contains("ERROR:")) && !interrupted)
                {
                    interrupted = true;
                    throw new UnauthorizedAccessException("private-output-path");
                }
                writer.WriteLine(line);
            });
            var result = await ObserveReportFailureAsync(_sut, data, CreateMultiTierPlan(["account", "contact"], ["lead"]),
                new ImportOptions { OutputManager = output, ErrorCallback = output.LogError, MaxParallelEntities = 2 },
                errorStream, new StringWriter());
            Assert.True(interrupted);
            Assert.Equal(2, calls);
            Assert.Equal(2, result.EntityResults.Count);
            result.Errors.Select(e => e.RecordId).Should().BeEquivalentTo(
                new[] { data.EntityData["account"][0].Id, data.EntityData["contact"][0].Id });
            Assert.Equal(errorStream ? 0 : 2, output.ErrorCount);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task<ImportResult> ObserveReportFailureAsync(
        TieredImporter importer, MigrationData data, ExecutionPlan plan, ImportOptions options, bool errorStream, StringWriter log,
        string? observer = null)
    {
        var reporter = new JsonProgressReporter(log);
        if (!errorStream)
            return await importer.ImportAsync(data, plan, options, reporter);

        var progress = new Mock<IProgressReporter>();
        if (observer == "cleanup")
            progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Phase == MigrationPhase.Complete)))
                .Throws(new InvalidOperationException("Synthetic cleanup observer failure"));
        ImportResult? captured = null;
        progress.As<IProgress<ImportResult>>().Setup(p => p.Report(It.IsAny<ImportResult>()))
            .Callback<ImportResult>(result =>
            {
                captured = result;
                if (observer == "receipt") throw new InvalidOperationException("Synthetic receipt failure");
            });
        progress.Setup(p => p.Error(It.IsAny<Exception>(), It.IsAny<string?>()))
            .Callback<Exception, string?>((ex, context) =>
            {
                reporter.Error(ex, context);
                if (observer == "error") throw new InvalidOperationException("Synthetic observer failure");
            });
        var thrown = await Assert.ThrowsAnyAsync<IOException>(() => importer.ImportAsync(data, plan, options, progress.Object));
        Assert.DoesNotContain("private-output-path", thrown.ToString());
        progress.Verify(p => p.Error(thrown, "Import failed"), Times.Once);
        return Assert.IsType<ImportResult>(captured);
    }

    [Fact]
    public void ErrorReport_DiagnosticEnumerationFailureDoesNotLeakPathOrAllowRetry()
    {
        var diagnostics = new Mock<IReadOnlyList<BatchFailureDiagnostic>>();
        diagnostics.Setup(list => list.GetEnumerator()).Throws(new IOException("private-diagnostic-path"));
        var root = Directory.CreateTempSubdirectory("ppds-diagnostics-");
        try
        {
            using var output = new ImportOutputManager(Path.Combine(root.FullName, "run"));
            output.LogProgress("ready");
            var error = Assert.ThrowsAny<IOException>(() =>
                output.LogError(new MigrationError { Diagnostics = diagnostics.Object }));
            Assert.DoesNotContain("private-diagnostic-path", error.ToString());
            Assert.ThrowsAny<IOException>(() => output.LogError(new MigrationError()));
            Assert.Equal(0, output.ErrorCount);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedReport_DoesNotReplaceAnIndependentIOException(bool otherReport)
    {
        SetupSchemaValidatorNoMismatches();
        SetupBulkUpsertSuccess("account", 1);
        var data = CreateMigrationData("account", [new Entity("account", Guid.NewGuid())]);
        var root = Directory.CreateTempSubdirectory("ppds-independent-");
        try
        {
            using var output = new ImportOutputManager(Path.Combine(root.FullName, "run"), (writer, line) =>
            {
                if (line.Contains("background checkpoint", StringComparison.Ordinal))
                    throw new IOException("private-output-path");
                writer.WriteLine(line);
            });
            using var other = new ImportOutputManager(Path.Combine(root.FullName, "other"),
                (_, _) => throw new IOException("private-other-path"));
            var primary = otherReport
                ? Assert.ThrowsAny<IOException>(() => other.LogProgress("other report"))
                : new IOException("Independent import interruption");
            var progress = new Mock<IProgressReporter>();
            progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e =>
                e.Message != null && e.Message.StartsWith("Tier 0 completed")))).Callback(() =>
            {
                // A different producer already interrupted the progress stream before
                // the importer caught this operation's independent exception.
                Assert.ThrowsAny<IOException>(() => output.LogProgress("background checkpoint"));
                throw primary;
            });

            var result = await _sut.ImportAsync(data, CreateSingleTierPlan("account"),
                new ImportOptions { OutputManager = output, ErrorCallback = output.LogError }, progress.Object);

            Assert.False(result.Success);
            Assert.Equal(1, result.RecordsImported);
            Assert.Equal(primary.Message, Assert.Single(result.Errors).Message);
            Assert.Equal(1, output.ErrorCount);
            progress.Verify(p => p.Error(primary, "Import failed"), Times.Once);
            Assert.Contains(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
            await Assert.ThrowsAnyAsync<IOException>(() => output.WriteSummaryAsync(result, null, null));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ImportAsync_InvalidProgressTextRetainsTheRealRejection()
    {
        SetupSchemaValidatorNoMismatches();
        var id = Guid.NewGuid();
        var data = CreateMigrationData("account", [new Entity("account", id)]);
        _bulkExecutor.Setup(x => x.UpsertMultipleAsync("account", It.IsAny<IEnumerable<Entity>>(),
            It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(),
            It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkOperationResult
            {
                FailureCount = 1,
                Errors = [new BulkOperationError { RecordId = id, Message = "rejected\ud800" }]
            });

        var root = Directory.CreateTempSubdirectory("ppds-report-encoding-");
        try
        {
            await using var output = new ImportOutputManager(Path.Combine(root.FullName, "run"));
            var result = await _sut.ImportAsync(data, CreateSingleTierPlan("account"),
                new ImportOptions { OutputManager = output, ErrorCallback = output.LogError });
            Assert.False(result.Success);
            Assert.Equal(id, Assert.Single(result.Errors).RecordId);
            Assert.Equal(1, output.ErrorCount);
            Assert.Contains(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
            await Assert.ThrowsAnyAsync<IOException>(() => output.WriteSummaryAsync(result, null, null));
            Assert.False(File.Exists(output.SummaryPath));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportAsync_RefusesReusedManagerBeforePluginOrEntityWrites(bool overlap)
    {
        SetupSchemaValidatorNoMismatches();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(15);
        var calls = 0;
        _bulkExecutor.Setup(x => x.UpsertMultipleAsync("account", It.IsAny<IEnumerable<Entity>>(),
            It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(),
            It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    started.TrySetResult();
                    await resume.Task.WaitAsync(timeout);
                }
                return new BulkOperationResult { SuccessCount = 1 };
            });
        var steps = new[] { Guid.NewGuid() };
        _pluginStepManager.Setup(p => p.GetActivePluginStepsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(steps);
        var root = Directory.CreateTempSubdirectory("ppds-report-owner-");
        try
        {
            using var output = new ImportOutputManager(Path.Combine(root.FullName, "run"));
            output.LogProgress("configured");
            var options = new ImportOptions { OutputManager = output, ErrorCallback = output.LogError };
            Task<ImportResult> RunAsync() => _sut.ImportAsync(
                CreateMigrationData("account", [new Entity("account", Guid.NewGuid())],
                    new EntitySchema { LogicalName = "account", DisablePlugins = true, ObjectTypeCode = 1 }),
                CreateSingleTierPlan("account"), options);

            var first = RunAsync();
            Exception? rejection;
            try
            {
                await started.Task.WaitAsync(timeout);
                if (!overlap)
                {
                    resume.SetResult();
                    await output.WriteSummaryAsync(await first, null, null);
                }
                rejection = await Record.ExceptionAsync(RunAsync);
            }
            finally
            {
                resume.TrySetResult();
            }
            Assert.True((await first).Success);
            Assert.Equal(1, calls);
            Assert.IsAssignableFrom<IOException>(rejection);
            _pluginStepManager.Verify(p => p.DisablePluginStepsAsync(steps, It.IsAny<CancellationToken>()), Times.Once);
            _pluginStepManager.Verify(p => p.EnablePluginStepsAsync(steps, CancellationToken.None), Times.Once);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OptionalStatisticsDoNotReplaceCompletedWrites(bool failProgress, bool failStatistics)
    {
        var data = CreateMigrationData("account", new List<Entity>
        {
            new Entity("account", Guid.NewGuid()), new Entity("account", Guid.NewGuid())
        });
        SetupSchemaValidatorNoMismatches();
        SetupBulkUpsertSuccess("account", 2);
        var snapshot = new PoolStatistics();
        var reads = 0;
        _connectionPool.Setup(p => p.Statistics).Returns(() =>
        {
            reads++;
            if (failStatistics) throw new InvalidOperationException("Statistics unavailable");
            return snapshot;
        });
        var progress = new Mock<IProgressReporter>();
        if (failProgress)
            progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(args =>
                args.Message != null && args.Message.StartsWith("Tier 0 completed"))))
                .Throws(new IOException("Progress interrupted"));

        var result = await _sut.ImportAsync(data, CreateSingleTierPlan("account"),
            new ImportOptions { RespectDisablePluginsSetting = false }, progress.Object);

        Assert.Equal(!failProgress, result.Success);
        Assert.Equal(2, Assert.Single(result.EntityResults).SuccessCount);
        Assert.Equal(2, result.RecordsImported);
        Assert.Same(failStatistics ? null : snapshot, result.PoolStatistics);
        Assert.Equal(1, reads);
        if (failProgress)
            progress.Verify(p => p.Error(It.Is<IOException>(e => e.Message == "Progress interrupted"), "Import failed"), Times.Once);
        else
            progress.Verify(p => p.Complete(It.Is<MigrationResult>(m => m.Success && m.SuccessCount == 2 &&
                m.PoolStatistics == result.PoolStatistics)), Times.Once);
    }

    [Fact]
    public async Task ImportAsync_TierReportingFails_PreservesCompletedEntityCounts()
    {
        var data = CreateMigrationData("account", new List<Entity>
        {
            new Entity("account") { Id = Guid.NewGuid(), ["name"] = "Contoso" },
            new Entity("account") { Id = Guid.NewGuid(), ["name"] = "Fabrikam" }
        });
        SetupSchemaValidatorNoMismatches();
        SetupBulkUpsertSuccess("account", 2);
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(args =>
            args.Message != null && args.Message.StartsWith("Tier 0 completed"))))
            .Throws(new IOException("Progress interrupted"));

        var result = await _sut.ImportAsync(data, CreateSingleTierPlan("account"),
            new ImportOptions { RespectDisablePluginsSetting = false }, progress.Object);

        Assert.False(result.Success);
        Assert.Equal(2, Assert.Single(result.EntityResults).SuccessCount);
        Assert.Equal(2, result.RecordsImported);
    }

    [Fact]
    public async Task ImportAsync_ProgressReporter_ReportsPerEntity()
    {
        // Arrange
        var records = new List<Entity>
        {
            new Entity("account") { Id = Guid.NewGuid(), ["name"] = "Contoso" },
            new Entity("account") { Id = Guid.NewGuid(), ["name"] = "Fabrikam" }
        };

        var data = CreateMigrationData("account", records);
        var plan = CreateSingleTierPlan("account");

        SetupSchemaValidatorNoMismatches();
        SetupBulkUpsertSuccess("account", 2);

        var progressReporter = new Mock<IProgressReporter>();
        var progressCalls = new List<ProgressEventArgs>();
        progressReporter
            .Setup(p => p.Report(It.IsAny<ProgressEventArgs>()))
            .Callback<ProgressEventArgs>(args => progressCalls.Add(args));

        var options = new ImportOptions { RespectDisablePluginsSetting = false };

        // Act
        var result = await _sut.ImportAsync(data, plan, options, progressReporter.Object);

        // Assert
        result.RecordsImported.Should().Be(2);
        progressReporter.Verify(p => p.Report(It.IsAny<ProgressEventArgs>()), Times.AtLeastOnce);

        // Verify that importing phase was reported (tier processing reports)
        progressCalls.Should().Contain(p => p.Phase == MigrationPhase.Importing);
        // Verify tier number is included in progress reports
        progressCalls.Should().Contain(p => p.TierNumber == 0);
        // Verify Complete was called with import result
        progressReporter.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Once);
    }

    #endregion

    #region ImportAsync_ErrorHandling_ContinuesOnEntityFailure

    [Fact]
    public async Task ImportAsync_ErrorHandling_ContinuesOnEntityFailure()
    {
        // Arrange
        var accountRecords = new List<Entity>
        {
            new Entity("account") { Id = Guid.NewGuid(), ["name"] = "Contoso" }
        };
        var contactRecords = new List<Entity>
        {
            new Entity("contact") { Id = Guid.NewGuid(), ["firstname"] = "John" }
        };

        var data = CreateMultiEntityMigrationData(new Dictionary<string, List<Entity>>
        {
            ["account"] = accountRecords,
            ["contact"] = contactRecords
        });

        // Both entities in tier 0 to test error handling within a tier
        var plan = CreateSingleTierPlan("account", "contact");

        SetupSchemaValidatorNoMismatches();

        // Account import succeeds
        _bulkExecutor.Setup(x => x.UpsertMultipleAsync(
                "account",
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkOperationResult
            {
                SuccessCount = 1,
                FailureCount = 0,
                Errors = Array.Empty<BulkOperationError>()
            });

        // Contact import has a failure but continues
        _bulkExecutor.Setup(x => x.UpsertMultipleAsync(
                "contact",
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkOperationResult
            {
                SuccessCount = 0,
                FailureCount = 1,
                Errors = new List<BulkOperationError>
                {
                    new BulkOperationError
                    {
                        Index = 0,
                        ErrorCode = -2147220891,
                        Message = "Duplicate record detected"
                    }
                }
            });

        var options = new ImportOptions
        {
            ContinueOnError = true,
            RespectDisablePluginsSetting = false
        };

        // Act
        var result = await _sut.ImportAsync(data, plan, options);

        // Assert
        // Account succeeded (1 record), contact failed (0 records)
        result.RecordsImported.Should().Be(1);
        result.Success.Should().BeFalse("there were errors");
        result.Errors.Should().HaveCountGreaterThan(0);
        result.Errors.Should().Contain(e => e.EntityLogicalName == "contact");
        result.EntityResults.Should().HaveCount(2, "both entities were processed");
    }

    [Fact]
    public async Task ImportAsync_ErrorHandling_CatchesExceptionAndReturnsFailureResult()
    {
        // Arrange
        var records = new List<Entity>
        {
            new Entity("account") { Id = Guid.NewGuid(), ["name"] = "Contoso" }
        };

        var data = CreateMigrationData("account", records);
        var plan = CreateSingleTierPlan("account");

        SetupSchemaValidatorNoMismatches();

        // Simulate an unrecoverable exception during import
        _bulkExecutor.Setup(x => x.UpsertMultipleAsync(
                "account",
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Connection pool exhausted"));

        var options = new ImportOptions { RespectDisablePluginsSetting = false };

        // Act
        var result = await _sut.ImportAsync(data, plan, options);

        // Assert
        result.Success.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Message.Contains("Connection pool exhausted"));
    }

    #endregion

    #region Additional Edge Cases

    [Fact]
    public async Task ImportAsync_NullData_ThrowsArgumentNullException()
    {
        // Act
        var act = async () => await _sut.ImportAsync(
            (MigrationData)null!,
            CreateSingleTierPlan("account"));

        // Assert
        await act.Should().ThrowAsync<ArgumentNullException>()
            .WithParameterName("data");
    }

    [Fact]
    public async Task ImportAsync_NullPlan_ThrowsArgumentNullException()
    {
        // Arrange
        var data = CreateMigrationData("account", new List<Entity>());

        // Act
        var act = async () => await _sut.ImportAsync(data, null!);

        // Assert
        await act.Should().ThrowAsync<ArgumentNullException>()
            .WithParameterName("plan");
    }

    [Fact]
    public async Task ImportAsync_EmptyEntityData_ReturnsSuccessWithZeroRecords()
    {
        // Arrange
        var data = CreateMigrationData("account", new List<Entity>());
        // Plan references "account" but there are no records
        var plan = CreateSingleTierPlan("account");

        SetupSchemaValidatorNoMismatches();

        var options = new ImportOptions { RespectDisablePluginsSetting = false };

        // Act
        var result = await _sut.ImportAsync(data, plan, options);

        // Assert
        result.Success.Should().BeTrue();
        result.RecordsImported.Should().Be(0);
    }

    [Fact]
    public async Task ImportAsync_TeamEntity_ForcesIsDefaultToFalse()
    {
        // Arrange
        var records = new List<Entity>
        {
            new Entity("team")
            {
                Id = Guid.NewGuid(),
                ["name"] = "Default Team",
                ["isdefault"] = true
            }
        };

        var data = CreateMigrationData("team", records);
        var plan = CreateSingleTierPlan("team");

        SetupSchemaValidatorNoMismatches();

        Entity? capturedEntity = null;
        _bulkExecutor.Setup(x => x.UpsertMultipleAsync(
                "team",
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<Entity>, BulkOperationOptions, DataverseClientOptions?, IProgress<ProgressSnapshot>?, CancellationToken>(
                (_, entities, _, _, _, _) => capturedEntity = entities.FirstOrDefault())
            .ReturnsAsync(new BulkOperationResult
            {
                SuccessCount = 1,
                FailureCount = 0,
                Errors = Array.Empty<BulkOperationError>()
            });

        var options = new ImportOptions { RespectDisablePluginsSetting = false };

        // Act
        var result = await _sut.ImportAsync(data, plan, options);

        // Assert
        result.RecordsImported.Should().Be(1);
        capturedEntity.Should().NotBeNull();
        capturedEntity!["isdefault"].Should().Be(false, "team.isdefault should be forced to false during import");
    }

    [Fact]
    public async Task ImportAsync_UseBulkApisFalse_UsesIndividualOperations()
    {
        // Arrange
        var records = new List<Entity>
        {
            new Entity("account") { Id = Guid.NewGuid(), ["name"] = "Contoso" }
        };

        var data = CreateMigrationData("account", records);
        var plan = CreateSingleTierPlan("account");

        SetupSchemaValidatorNoMismatches();

        // Set up pooled client for individual operations
        var mockPooledClient = new Mock<IPooledClient>();
        mockPooledClient
            .Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpsertResponse
            {
                Results = { ["Target"] = new EntityReference("account", records[0].Id) }
            });

        _connectionPool
            .Setup(p => p.GetClientAsync(
                It.IsAny<Dataverse.Client.DataverseClientOptions?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockPooledClient.Object);

        var options = new ImportOptions
        {
            UseBulkApis = false,
            RespectDisablePluginsSetting = false
        };

        // Act
        var result = await _sut.ImportAsync(data, plan, options);

        // Assert
        result.RecordsImported.Should().Be(1);
        // Bulk executor should never be called
        _bulkExecutor.Verify(x => x.UpsertMultipleAsync(
            It.IsAny<string>(),
            It.IsAny<IEnumerable<Entity>>(),
            It.IsAny<BulkOperationOptions>(),
            It.IsAny<DataverseClientOptions>(),
            It.IsAny<IProgress<ProgressSnapshot>>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    #endregion

    #region ImpersonateOwners

    [Fact]
    public async Task ImpersonateOwners_WithoutUserMappings_Throws()
    {
        // Arrange
        var records = new List<Entity>
        {
            new Entity("account") { Id = Guid.NewGuid(), ["name"] = "Contoso" }
        };

        var data = CreateMigrationData("account", records);
        var plan = CreateSingleTierPlan("account");

        var options = new ImportOptions
        {
            ImpersonateOwners = true,
            UserMappings = null,
            RespectDisablePluginsSetting = false
        };

        // Act
        var act = async () => await _sut.ImportAsync(data, plan, options);

        // Assert
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*ImpersonateOwners requires UserMappings*");
    }

    [Fact]
    public async Task ImpersonatesViaClonePerOwnerGroup()
    {
        // Arrange
        var sourceOwner1 = Guid.NewGuid();
        var sourceOwner2 = Guid.NewGuid();
        var targetOwner1 = Guid.NewGuid();
        var targetOwner2 = Guid.NewGuid();

        var records = new List<Entity>
        {
            new Entity("account")
            {
                Id = Guid.NewGuid(),
                ["name"] = "Contoso",
                ["ownerid"] = new EntityReference("systemuser", sourceOwner1)
            },
            new Entity("account")
            {
                Id = Guid.NewGuid(),
                ["name"] = "Fabrikam",
                ["ownerid"] = new EntityReference("systemuser", sourceOwner2)
            },
            new Entity("account")
            {
                Id = Guid.NewGuid(),
                ["name"] = "Northwind",
                ["ownerid"] = new EntityReference("systemuser", sourceOwner1)
            }
        };

        var data = CreateMigrationData("account", records);
        var plan = CreateSingleTierPlan("account");

        SetupSchemaValidatorNoMismatches();

        // Track which DataverseClientOptions are used per call
        var capturedClientOptions = new List<DataverseClientOptions?>();

        _bulkExecutor.Setup(x => x.UpsertMultipleAsync(
                "account",
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<Entity>, BulkOperationOptions, DataverseClientOptions?, IProgress<ProgressSnapshot>?, CancellationToken>(
                (_, _, _, clientOpts, _, _) => capturedClientOptions.Add(clientOpts))
            .ReturnsAsync((string _, IEnumerable<Entity> entities, BulkOperationOptions _, DataverseClientOptions? _, IProgress<ProgressSnapshot>? _, CancellationToken _) =>
                new BulkOperationResult
                {
                    SuccessCount = entities.Count(),
                    FailureCount = 0,
                    Errors = Array.Empty<BulkOperationError>()
                });

        var userMappings = new UserMappingCollection
        {
            Mappings = new Dictionary<Guid, PPDS.Migration.Models.UserMapping>
            {
                [sourceOwner1] = new PPDS.Migration.Models.UserMapping
                {
                    SourceUserId = sourceOwner1,
                    TargetUserId = targetOwner1
                },
                [sourceOwner2] = new PPDS.Migration.Models.UserMapping
                {
                    SourceUserId = sourceOwner2,
                    TargetUserId = targetOwner2
                }
            }
        };

        var options = new ImportOptions
        {
            ImpersonateOwners = true,
            UserMappings = userMappings,
            RespectDisablePluginsSetting = false
        };

        // Act
        var result = await _sut.ImportAsync(data, plan, options);

        // Assert
        result.RecordsImported.Should().Be(3);
        result.Success.Should().BeTrue();

        // Should have called the bulk executor with distinct CallerId values for each owner group.
        // Each group goes through probing (1 probe + remaining), so we expect multiple calls.
        // But we can verify that the captured client options contain both target owners.
        var callerIds = capturedClientOptions
            .Where(o => o?.CallerId != null)
            .Select(o => o!.CallerId!.Value)
            .Distinct()
            .ToList();

        callerIds.Should().Contain(targetOwner1);
        callerIds.Should().Contain(targetOwner2);
    }

    [Fact]
    public async Task FallsBackToServicePrincipalForUnmappedOwner()
    {
        // Arrange
        var unmappedOwnerId = Guid.NewGuid();

        var records = new List<Entity>
        {
            new Entity("account")
            {
                Id = Guid.NewGuid(),
                ["name"] = "Contoso",
                ["ownerid"] = new EntityReference("systemuser", unmappedOwnerId)
            }
        };

        var data = CreateMigrationData("account", records);
        var plan = CreateSingleTierPlan("account");

        SetupSchemaValidatorNoMismatches();

        var capturedClientOptions = new List<DataverseClientOptions?>();

        _bulkExecutor.Setup(x => x.UpsertMultipleAsync(
                "account",
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<Entity>, BulkOperationOptions, DataverseClientOptions?, IProgress<ProgressSnapshot>?, CancellationToken>(
                (_, _, _, clientOpts, _, _) => capturedClientOptions.Add(clientOpts))
            .ReturnsAsync(new BulkOperationResult
            {
                SuccessCount = 1,
                FailureCount = 0,
                Errors = Array.Empty<BulkOperationError>()
            });

        // UserMappings exists but has no mapping for the owner
        var userMappings = new UserMappingCollection
        {
            Mappings = new Dictionary<Guid, PPDS.Migration.Models.UserMapping>(),
            DefaultUserId = null,
            UseCurrentUserAsDefault = false
        };

        var options = new ImportOptions
        {
            ImpersonateOwners = true,
            UserMappings = userMappings,
            RespectDisablePluginsSetting = false
        };

        // Act
        var result = await _sut.ImportAsync(data, plan, options);

        // Assert
        result.RecordsImported.Should().Be(1);
        result.Success.Should().BeTrue();

        // All calls should have null clientOptions (no impersonation for unmapped owners)
        capturedClientOptions.Should().AllSatisfy(o => o.Should().BeNull());
    }

    [Fact]
    public async Task ImpersonateOwners_False_NoGrouping()
    {
        // Arrange
        var ownerId = Guid.NewGuid();

        var records = new List<Entity>
        {
            new Entity("account")
            {
                Id = Guid.NewGuid(),
                ["name"] = "Contoso",
                ["ownerid"] = new EntityReference("systemuser", ownerId)
            },
            new Entity("account")
            {
                Id = Guid.NewGuid(),
                ["name"] = "Fabrikam",
                ["ownerid"] = new EntityReference("systemuser", ownerId)
            }
        };

        var data = CreateMigrationData("account", records);
        var plan = CreateSingleTierPlan("account");

        SetupSchemaValidatorNoMismatches();

        _bulkExecutor.SetupSequence(x => x.UpsertMultipleAsync(
                "account",
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkOperationResult
            {
                SuccessCount = 1,
                FailureCount = 0,
                Errors = Array.Empty<BulkOperationError>()
            })
            .ReturnsAsync(new BulkOperationResult
            {
                SuccessCount = 1,
                FailureCount = 0,
                Errors = Array.Empty<BulkOperationError>()
            });

        var options = new ImportOptions
        {
            ImpersonateOwners = false,
            RespectDisablePluginsSetting = false
        };

        // Act
        var result = await _sut.ImportAsync(data, plan, options);

        // Assert
        result.RecordsImported.Should().Be(2);
        result.Success.Should().BeTrue();

        // Verify the bulk executor was called with null clientOptions (no impersonation)
        _bulkExecutor.Verify(x => x.UpsertMultipleAsync(
            "account",
            It.IsAny<IEnumerable<Entity>>(),
            It.IsAny<BulkOperationOptions>(),
            It.Is<DataverseClientOptions?>(o => o == null),
            It.IsAny<IProgress<ProgressSnapshot>>(),
            It.IsAny<CancellationToken>()), Times.Exactly(2)); // probe + remaining
    }

    #endregion

    // ---- #2114: money columns ----

    /// <summary>Dataverse accepts a bare decimal for a money column, stores nothing and reports success.</summary>
    [Theory]
    [InlineData(ImportMode.Create)]
    [InlineData(ImportMode.Upsert)]
    public async Task ImportAsync_MoneyFromAnArchive_IsSentAsMoney(ImportMode mode)
    {
        var (withAmounts, withoutAmounts) = (Guid.NewGuid(), Guid.NewGuid());
        var schema = new EntitySchema
        {
            LogicalName = "account",
            PrimaryIdField = "accountid",
            Fields = new List<FieldSchema>
            {
                new() { LogicalName = "revenue", Type = "money" },
                new() { LogicalName = "new_rate", Type = "decimal" }
            }
        };
        var exported = CreateMigrationData("account", new()
        {
            new Entity("account", withAmounts) { ["revenue"] = new Money(1234.56m), ["new_rate"] = 1.25m },
            new Entity("account", withoutAmounts) { ["revenue"] = null, ["new_rate"] = null }
        }, schema);
        using var archive = new MemoryStream();
        await new CmtDataWriter().WriteAsync(exported, archive);
        archive.Position = 0;
        var data = await new CmtDataReader(new CmtSchemaReader()).ReadAsync(archive);

        SetupSchemaValidatorNoMismatches();
        var sent = new List<Entity>();
        BulkOperationResult Record(IEnumerable<Entity> records)
        {
            var batch = records.ToList();
            sent.AddRange(batch);
            return new BulkOperationResult { SuccessCount = batch.Count, Errors = Array.Empty<BulkOperationError>() };
        }
        _bulkExecutor.Setup(x => x.CreateMultipleAsync("account", It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> e, BulkOperationOptions _, DataverseClientOptions _, IProgress<ProgressSnapshot> _, CancellationToken _) => Record(e));
        _bulkExecutor.Setup(x => x.UpsertMultipleAsync("account", It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> e, BulkOperationOptions _, DataverseClientOptions _, IProgress<ProgressSnapshot> _, CancellationToken _) => Record(e));

        await _sut.ImportAsync(data, CreateSingleTierPlan("account"),
            new ImportOptions { Mode = mode, RespectDisablePluginsSetting = false });

        var row = Assert.Single(sent, e => e.Id == withAmounts);
        Assert.Equal(1234.56m, Assert.IsType<Money>(row["revenue"]).Value);
        Assert.Equal(1.25m, Assert.IsType<decimal>(row["new_rate"]));
        var empty = Assert.Single(sent, e => e.Id == withoutAmounts);
        Assert.Null(empty.GetAttributeValue<Money>("revenue"));
        Assert.Null(empty.GetAttributeValue<object>("new_rate"));
    }
}
