using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using PPDS.Migration.Models;
using System.Text.Json;
using Moq;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Analysis;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Progress;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Migration.Tests.Progress;

[Trait("Category", "Unit")]
public sealed class ImportOutputManagerTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("ppds-report-").FullName;
    private string Report => Path.Combine(_directory, "run");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static string ReadStreaming(string path)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        return reader.ReadToEnd();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reports_DistinguishUnsentAndUnconfirmed_FromDiagnosticLines(bool unconfirmed)
    {
        await using var output = new ImportOutputManager(Report);
        var id = Guid.NewGuid();
        var write = new MigrationError
        {
            Phase = MigrationPhase.Importing, EntityLogicalName = "account", RecordId = id, RecordIndex = 1,
            Message = unconfirmed ? "awaiting confirmation" : "rejected", IsUnconfirmed = unconfirmed
        };
        var result = new ImportResult
        {
            SourceRecordCount = 3, RecordsImported = 1, RecordsNotAttempted = 1,
            RecordsUnconfirmed = unconfirmed ? 1 : 0,
            EntityResults = new[]
            {
                new EntityImportResult
                {
                    EntityLogicalName = "account", RecordCount = 2, SuccessCount = 1,
                    FailureCount = unconfirmed ? 0 : 1, NotAttemptedCount = 1, Errors = new[] { write }
                }
            },
            Errors = new[]
            {
                write, new MigrationError { Message = "release failed", CleanupDiagnostic = true },
                new MigrationError { Phase = MigrationPhase.Importing, Pattern = UnresolvedLookupException.ErrorPattern }
            }
        };

        foreach (var error in result.Errors) output.LogError(error);
        await output.WriteSummaryAsync(result, null, null);
        await ErrorReportWriter.WriteAsync(Report + ".full.json", result, null, null);

        Assert.Equal(3, output.ErrorCount);
        using var streamed = JsonDocument.Parse(await File.ReadAllTextAsync(output.SummaryPath));
        var summary = streamed.RootElement;
        Assert.Equal(1, summary.GetProperty("recordsImported").GetInt32());
        Assert.Equal(1, summary.GetProperty("recordsNotAttempted").GetInt32());
        Assert.Equal(unconfirmed ? 0 : 1, summary.GetProperty("recordsFailed").GetInt32());
        Assert.Equal(1, summary.GetProperty("entities")[0].GetProperty("notAttemptedCount").GetInt32());
        using var full = JsonDocument.Parse(await File.ReadAllTextAsync(Report + ".full.json"));
        var report = full.RootElement;
        var totals = report.GetProperty("summary");
        Assert.Equal(2, totals.GetProperty("totalRecords").GetInt32());
        Assert.Equal(1, totals.GetProperty("notAttemptedCount").GetInt32());
        Assert.Equal(unconfirmed ? 0 : 1, totals.GetProperty("failureCount").GetInt32());
        Assert.Equal(3, report.GetProperty("errors").GetArrayLength());
        Assert.Equal(!unconfirmed, report.TryGetProperty("retryManifest", out _));
        if (unconfirmed)
        {
            Assert.Equal(1, summary.GetProperty("recordsUnconfirmed").GetInt32());
            Assert.Equal(1, totals.GetProperty("recordsUnconfirmed").GetInt32());
            Assert.Equal(1, summary.GetProperty("entities")[0].GetProperty("unconfirmedCount").GetInt32());
        }
    }

    [Fact]
    public async Task Reports_UnconfirmedDeferredUpdate_VetoesSameKeyWithoutRetryingAssociationsOrCleanup()
    {
        await using var output = new ImportOutputManager(Report);
        var id = Guid.NewGuid();
        var result = new ImportResult
        {
            RecordsImported = 2, RecordsUpdated = 1, DeferredUpdatesUnconfirmed = 1,
            RelationshipsProcessed = 4, RelationshipsFailed = 1,
            Errors = new[]
            {
                new MigrationError { EntityLogicalName = "account", RecordId = id, Phase = MigrationPhase.Importing },
                new MigrationError { EntityLogicalName = "ACCOUNT", RecordId = id,
                    IsUnconfirmed = true, Phase = MigrationPhase.ProcessingDeferredFields },
                new MigrationError { EntityLogicalName = "account", RecordId = Guid.NewGuid(),
                    Phase = MigrationPhase.ProcessingRelationships },
                new MigrationError { EntityLogicalName = "account", RecordId = Guid.NewGuid(), CleanupDiagnostic = true }
            }
        };

        foreach (var error in result.Errors) output.LogError(error);
        await output.WriteSummaryAsync(result, null, null);
        await ErrorReportWriter.WriteAsync(Report + ".full.json", result, null, null);

        using var streamed = JsonDocument.Parse(await File.ReadAllTextAsync(output.SummaryPath));
        using var full = JsonDocument.Parse(await File.ReadAllTextAsync(Report + ".full.json"));
        var report = full.RootElement;
        var totals = report.GetProperty("summary");
        Assert.False(report.TryGetProperty("retryManifest", out _));
        Assert.Equal(1, report.GetProperty("entitiesSummary")[0].GetProperty("failureCount").GetInt32());
        Assert.Equal(5, totals.GetProperty("totalRecords").GetInt32());
        Assert.Equal(1, totals.GetProperty("failureCount").GetInt32());
        Assert.Equal(1, streamed.RootElement.GetProperty("recordsFailed").GetInt32());
        foreach (var summary in new[] { streamed.RootElement, totals })
        {
            Assert.Equal(1, summary.GetProperty("deferredUpdatesUnconfirmed").GetInt32());
            Assert.False(summary.TryGetProperty("recordsUnconfirmed", out _));
            Assert.Equal(2, summary.GetProperty("recordsImported").GetInt32());
            Assert.Equal(1, summary.GetProperty("recordsUpdated").GetInt32());
            Assert.Equal(4, summary.GetProperty("relationshipsProcessed").GetInt32());
            Assert.Equal(1, summary.GetProperty("relationshipsFailed").GetInt32());
        }
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    public async Task DotSegmentBase_SuffixesBeforeResolvingEachDestination(string segment)
    {
        var parent = Directory.CreateDirectory(Path.Combine(_directory, "parent", "child")).FullName;
        await using var output = new ImportOutputManager(Path.Combine(parent, segment));
        output.LogProgress("in the selected directory");
        await output.WriteSummaryAsync(new ImportResult { Success = true }, null, null);
        var expected = new[] { output.ErrorsPath, output.ProgressPath, output.SummaryPath };
        Assert.All(expected, path => Assert.Equal(parent, Path.GetDirectoryName(path)));
        Assert.Equal(expected.Order(), Directory.GetFiles(_directory, "*", SearchOption.AllDirectories).Order());
    }

    [Fact]
    public void RelativeBase_PreservesPublicPathsAndWritesToTheSelectedDirectory()
    {
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, Report);
        using var output = new ImportOutputManager(relative);
        Assert.Equal(relative + ".errors.jsonl", output.ErrorsPath);
        Assert.Equal(relative + ".progress.log", output.ProgressPath);
        Assert.Equal(relative + ".summary.json", output.SummaryPath);
        Assert.Empty(Directory.GetFiles(_directory));
        output.LogProgress("ready");
        Assert.Contains("ready", ReadStreaming(Report + ".progress.log"));
    }

    [Theory]
    [InlineData(1, "[account] ERROR: 1 record failed: No privilege.")]
    [InlineData(3, "[account] ERROR: 3 records failed. run.errors.jsonl has the error of each one. The first error: No privilege.")]
    public async Task EntityError_DoesNotGiveOneErrorForEveryRecord(int failed, string expected)
    {
        await using var output = new ImportOutputManager(Path.Combine(_directory, "run"));

        output.LogEntityError("account", failed, "No privilege.");

        Assert.EndsWith(expected, ReadStreaming(output.ProgressPath).TrimEnd());
    }

    [Fact]
    public async Task RefusedArchive_LeavesNoReportFiles()
    {
        var archive = Path.Combine(_directory, "invalid.zip");
        await File.WriteAllTextAsync(archive, "invalid");
        await using (var output = new ImportOutputManager(Report))
        {
            var reader = new CmtDataReader(new CmtSchemaReader());
            var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
            var bulk = new Mock<IBulkOperationExecutor>(MockBehavior.Strict);
            var prober = new BulkOperationProber(bulk.Object);
            var importer = new TieredImporter(pool.Object, bulk.Object, reader,
                Mock.Of<IDependencyGraphBuilder>(), Mock.Of<IExecutionPlanBuilder>(), Mock.Of<ISchemaValidator>(),
                new DeferredFieldProcessor(pool.Object, prober), new RelationshipProcessor(pool.Object), prober);
            var options = new ImportOptions { OutputManager = output, ErrorCallback = output.LogError };
            await Assert.ThrowsAnyAsync<InvalidDataException>(() => importer.ImportAsync(archive, options));
            pool.VerifyNoOtherCalls();
            bulk.VerifyNoOtherCalls();
        }
        Assert.Equal(new[] { archive }, Directory.GetFiles(_directory));
    }

    [Theory]
    [InlineData(".errors.jsonl")]
    [InlineData(".progress.log")]
    [InlineData(".summary.json")]
    public void ExistingReport_RefusesBeforeOpeningAnyFile(string suffix)
    {
        var existing = Report + suffix;
        File.WriteAllText(existing, "preserve");
        var error = Record.Exception(() => { using var output = new ImportOutputManager(Report); output.LogProgress("start"); });
        Assert.Equal("preserve", File.ReadAllText(existing));
        Assert.Equal(new[] { existing }, Directory.GetFiles(_directory));
        Assert.IsAssignableFrom<IOException>(error);
    }

    [Fact]
    public void LateProgressCollision_ClosesTheFirstWriterAndPreservesTheCompetingFile()
    {
        using var output = new ImportOutputManager(Report);
        File.WriteAllText(output.ProgressPath, "competing report");

        // Simulate a competing creator between the initial path check and exclusive opens.
        Assert.Throws<IOException>(() => output.CreateStreams());

        Assert.Equal("competing report", File.ReadAllText(output.ProgressPath));
        using var reopened = File.Open(output.ErrorsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(0, reopened.Length);
        Assert.False(File.Exists(output.SummaryPath));
    }

    [Fact]
    public async Task CompetingReport_IsNeverReplaced()
    {
        await using var first = new ImportOutputManager(Report);
        await using var second = new ImportOutputManager(Report);
        first.LogTierStart(1, new[] { "account" });
        first.LogError(new MigrationError { Message = "record failed" });
        Assert.ThrowsAny<IOException>(() => second.LogTierStart(1, new[] { "contact" }));
        Assert.Contains("account", ReadStreaming(first.ProgressPath));
        Assert.DoesNotContain("contact", ReadStreaming(first.ProgressPath));
        Assert.Contains("record failed", ReadStreaming(first.ErrorsPath));
    }

    [Fact]
    public async Task SummaryCreatedAfterStreamingStarts_IsNeverReplaced()
    {
        await using var output = new ImportOutputManager(Report);
        output.LogTierStart(0, new[] { "account" });
        File.WriteAllText(output.SummaryPath, "preserve");
        var error = await Record.ExceptionAsync(() => output.WriteSummaryAsync(new ImportResult(), null, null));
        Assert.Equal("preserve", File.ReadAllText(output.SummaryPath));
        Assert.IsAssignableFrom<IOException>(error);
    }

    [Fact]
    public async Task FirstUse_StreamsWithImmediateFlush_AndWritesSummaryOnce()
    {
        await using var output = new ImportOutputManager(Report);
        Assert.Empty(Directory.GetFiles(_directory));
        output.LogTierStart(0, new[] { "account" });
        Assert.Contains("Import started", ReadStreaming(output.ProgressPath));
        Assert.Contains("account", ReadStreaming(output.ProgressPath));
        output.LogError(new MigrationError { Message = "write failed" });
        Assert.Contains("write failed", ReadStreaming(output.ErrorsPath));
        Assert.False(File.Exists(output.SummaryPath));

        await output.WriteSummaryAsync(new ImportResult { Success = true, RecordsImported = 2 }, "input.zip", null);
        using var report = JsonDocument.Parse(File.ReadAllText(output.SummaryPath));
        Assert.True(report.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(2, report.RootElement.GetProperty("recordsImported").GetInt32());
        Assert.Contains("completed successfully", ReadStreaming(output.ProgressPath));
        await Assert.ThrowsAnyAsync<IOException>(() => output.WriteSummaryAsync(new ImportResult(), null, null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MetadataValidationFailure_PreservesInputAndExistingReports_WithoutCreatingAnything(bool existing)
    {
        var archive = Path.Combine(_directory, "input.zip");
        var report = existing ? Report : Path.Combine(_directory, "new", "run");
        var id = Guid.NewGuid();
        var data = new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities = new[] { new EntitySchema { LogicalName = "account", PrimaryIdField = "accountid" } }
            },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>
            {
                ["account"] = new[] { new Entity("account", id) }
            }
        };
        await new CmtDataWriter().WriteAsync(data, archive);
        var bytes = await File.ReadAllBytesAsync(archive);
        var paths = new[] { report + ".errors.jsonl", report + ".progress.log", report + ".summary.json" };
        if (existing)
        {
            foreach (var path in paths) File.WriteAllText(path, "preserve");
        }

        var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict).AnswerTableTypes();
        var bulk = new Mock<IBulkOperationExecutor>(MockBehavior.Strict);
        var validator = new Mock<ISchemaValidator>(MockBehavior.Strict);
        var validationError = new InvalidDataException("Cannot validate target metadata.");
        validator.Setup(v => v.LoadTargetFieldMetadataAsync(It.IsAny<IEnumerable<string>>(),
            It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>())).ThrowsAsync(validationError);
        var prober = new BulkOperationProber(bulk.Object);
        var importer = new TieredImporter(pool.Object, bulk.Object, new CmtDataReader(new CmtSchemaReader()),
            new DependencyGraphBuilder(), new ExecutionPlanBuilder(), validator.Object,
            new DeferredFieldProcessor(pool.Object, prober), new RelationshipProcessor(pool.Object), prober);
        await using (var output = new ImportOutputManager(report))
        {
            var options = new ImportOptions { OutputManager = output, ErrorCallback = output.LogError };
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportAsync(archive, options));
            Assert.Same(validationError, error);
        }
        Assert.Equal(bytes, await File.ReadAllBytesAsync(archive));
        if (existing) Assert.All(paths, path => Assert.Equal("preserve", File.ReadAllText(path)));
        else Assert.False(Directory.Exists(Path.GetDirectoryName(report)));
        pool.Verify(p => p.ExecuteAsync(It.IsAny<RetrieveMetadataChangesRequest>(), It.IsAny<CancellationToken>()), Times.Once);
        pool.VerifyNoOtherCalls();
        bulk.VerifyNoOtherCalls();
        validator.Verify(v => v.LoadTargetFieldMetadataAsync(It.IsAny<IEnumerable<string>>(),
            It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Once);
        validator.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OccupiedSummary_StopsBeforePluginOrDataChanges(bool loggedSetup)
    {
        var plugins = new Mock<IPluginStepManager>(MockBehavior.Strict);
        var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict).AnswerTableTypes();
        var bulk = new Mock<IBulkOperationExecutor>(MockBehavior.Strict);
        var prober = new BulkOperationProber(bulk.Object);
        var validator = new Mock<ISchemaValidator>();
        validator.Setup(v => v.LoadTargetFieldMetadataAsync(It.IsAny<IEnumerable<string>>(),
            It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FieldMetadataCollection(new Dictionary<string, Dictionary<string, FieldValidity>>()));
        validator.Setup(v => v.DetectMissingColumns(It.IsAny<MigrationData>(), It.IsAny<FieldMetadataCollection>()))
            .Returns(new SchemaMismatchResult(new Dictionary<string, List<string>>()));
        var importer = new TieredImporter(pool.Object, bulk.Object, Mock.Of<ICmtDataReader>(),
            new DependencyGraphBuilder(), new ExecutionPlanBuilder(), validator.Object,
            new DeferredFieldProcessor(pool.Object, prober), new RelationshipProcessor(pool.Object), prober,
            pluginStepManager: plugins.Object);
        var data = new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities = new[] { new EntitySchema { LogicalName = "account", DisablePlugins = false, ObjectTypeCode = 1 } }
            },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>> { ["account"] = Array.Empty<Entity>() }
        };
        await using var output = new ImportOutputManager(Report);
        if (loggedSetup) output.LogProgress("configured");
        var before = loggedSetup ? ReadStreaming(output.ProgressPath) : null;
        File.WriteAllText(output.SummaryPath, "existing");
        var error = await Assert.ThrowsAnyAsync<IOException>(() => importer.ImportAsync(
            data, new ExecutionPlan(), new ImportOptions { OutputManager = output, RespectDisablePluginsSetting = true }));
        Assert.Contains("base path", error.Message);
        Assert.Equal("existing", File.ReadAllText(output.SummaryPath));
        Assert.Equal(loggedSetup, File.Exists(output.ErrorsPath));
        Assert.Equal(loggedSetup, File.Exists(output.ProgressPath));
        if (loggedSetup)
        {
            Assert.Equal(before, ReadStreaming(output.ProgressPath));
            Assert.Empty(ReadStreaming(output.ErrorsPath));
        }
        pool.Verify(p => p.ExecuteAsync(It.IsAny<RetrieveMetadataChangesRequest>(), It.IsAny<CancellationToken>()), Times.Once);
        pool.VerifyNoOtherCalls();
        plugins.VerifyNoOtherCalls();
        bulk.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(".errors.jsonl")]
    [InlineData(".progress.log")]
    [InlineData(".summary.json")]
    public async Task ReportDestinationIsTheArchive_NeverTruncatesIt(string suffix)
    {
        var path = Report + suffix;
        var archive = new MigrationData
        {
            Schema = new MigrationSchema { Entities = new[] { new EntitySchema { LogicalName = "account" } } }
        };
        await new CmtDataWriter().WriteAsync(archive, path);
        var original = await File.ReadAllBytesAsync(path);
        using (var output = new ImportOutputManager(Report))
        {
            Assert.ThrowsAny<IOException>(() => output.LogProgress("start"));
        }
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Equal(new[] { path }, Directory.GetFiles(_directory));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task DisposalDuringFirstWritePreparation_DoesNotOpenStreams(bool asyncDispose, bool summary)
    {
        using var output = new ImportOutputManager(Report);
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(15);

        // Pause after the entry check, before the first access to the lazy streams.
        IReadOnlyList<T> PauseOnEnumeration<T>()
        {
            var items = new Mock<IReadOnlyList<T>>();
            items.Setup(list => list.GetEnumerator()).Returns(() =>
            {
                preparing.TrySetResult();
                if (!resume.Wait(timeout))
                    throw new TimeoutException();
                return Enumerable.Empty<T>().GetEnumerator();
            });
            return items.Object;
        }

        var write = Task.Run(async () =>
        {
            if (summary)
            {
                var result = new ImportResult { Errors = PauseOnEnumeration<MigrationError>() };
                await output.WriteSummaryAsync(result, null, null);
            }
            else
            {
                output.LogError(new MigrationError { Diagnostics = PauseOnEnumeration<BatchFailureDiagnostic>() });
            }
        });
        try
        {
            await preparing.Task.WaitAsync(timeout);
            if (asyncDispose) await output.DisposeAsync();
            else output.Dispose();
        }
        finally
        {
            resume.Set();
        }

        var error = await Record.ExceptionAsync(() => write);
        Assert.Empty(Directory.GetFiles(_directory));
        Assert.IsType<ObjectDisposedException>(error);
    }

    [Theory]
    [InlineData("error failure")]
    [InlineData("progress failure")]
    [InlineData("another error")]
    [InlineData("lookup stop")]
    [InlineData("cleanup stop")]
    [InlineData("ordinary progress")]
    public async Task SummaryPreparation_RechecksBothStreamsAndCountBeforeOpening(string concurrentWrite)
    {
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(15);
        var errors = new Mock<IReadOnlyList<MigrationError>>();
        errors.Setup(list => list.GetEnumerator()).Returns(() =>
        {
            preparing.TrySetResult();
            if (!resume.Wait(timeout))
                throw new TimeoutException();
            return Enumerable.Empty<MigrationError>().GetEnumerator();
        });
        await using var output = new ImportOutputManager(Report, (writer, line) =>
        {
            if (line.Contains("interrupted", StringComparison.Ordinal))
                throw new IOException("private-path");
            writer.WriteLine(line);
        });
        output.LogProgress("started");
        var result = new ImportResult { Success = true, Errors = errors.Object };
        var summary = Task.Run(() => output.WriteSummaryAsync(result, null, null));
        try
        {
            await preparing.Task.WaitAsync(timeout);
            switch (concurrentWrite)
            {
                case "error failure":
                    Assert.ThrowsAny<IOException>(() => output.LogError(new MigrationError { Message = "interrupted" }));
                    break;
                case "progress failure":
                    Assert.ThrowsAny<IOException>(() => output.LogProgress("interrupted"));
                    break;
                case "lookup stop":
                    output.LogError(new MigrationError
                    {
                        Phase = MigrationPhase.Importing,
                        Pattern = UnresolvedLookupException.ErrorPattern,
                        Message = "stop"
                    });
                    break;
                case "cleanup stop":
                    // Not a failed record, but still a logged line: the summary's snapshot is invalidated.
                    output.LogError(new MigrationError
                    {
                        Phase = MigrationPhase.Importing,
                        Message = "release failed",
                        CleanupDiagnostic = true
                    });
                    break;
                case "another error":
                    output.LogError(new MigrationError { Message = "late rejection" });
                    break;
                default:
                    output.LogProgress("unrelated progress");
                    break;
            }
            Assert.False(File.Exists(output.SummaryPath));
        }
        finally
        {
            resume.Set();
        }

        var failure = await Record.ExceptionAsync(() => summary);
        var healthy = concurrentWrite == "ordinary progress";
        Assert.Equal(healthy, File.Exists(output.SummaryPath));
        Assert.Equal(healthy, ReadStreaming(output.ProgressPath).Contains("completed successfully"));
        if (healthy) Assert.Null(failure);
        else Assert.IsAssignableFrom<IOException>(failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupDiagnostic_KeepsItsLineButIsNotAFailedRecord(bool cleanupDiagnostic)
    {
        // #2218: the stop row of a strict release failure after a confirmed deferred update. The same row
        // without the flag is an ordinary strict stop and is one failed record.
        await using var output = new ImportOutputManager(Report);
        var stop = new MigrationError
        {
            Phase = MigrationPhase.Importing,
            Message = "release failed",
            CleanupDiagnostic = cleanupDiagnostic
        };
        var unflagged = new MigrationError { Phase = MigrationPhase.Importing, Message = "release failed" };
        output.LogError(stop);

        Assert.Equal(1, output.ErrorCount);
        var line = Assert.Single(ReadStreaming(output.ErrorsPath)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        using (var json = JsonDocument.Parse(line))
        {
            Assert.Equal("release failed", json.RootElement.GetProperty("message").GetString());
            // The flag changes neither the classification nor the line's shape.
            var expectedPattern = ErrorReportWriter.ClassifyError(unflagged);
            if (string.IsNullOrEmpty(expectedPattern))
                Assert.False(json.RootElement.TryGetProperty("pattern", out _));
            else
                Assert.Equal(expectedPattern, json.RootElement.GetProperty("pattern").GetString());
            Assert.False(json.RootElement.EnumerateObject()
                .Any(p => p.Name.Contains("cleanup", StringComparison.OrdinalIgnoreCase)));
        }
        Assert.DoesNotContain("CleanupDiagnostic", JsonSerializer.Serialize(stop), StringComparison.OrdinalIgnoreCase);

        await output.WriteSummaryAsync(new ImportResult { Success = false, RecordsUpdated = 2, Errors = new[] { stop } },
            null, null);
        using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(output.SummaryPath));
        var failed = cleanupDiagnostic ? 0 : 1;
        Assert.Equal(failed, summary.RootElement.GetProperty("recordsFailed").GetInt32());
        Assert.Equal(2, summary.RootElement.GetProperty("recordsUpdated").GetInt32());
        Assert.False(summary.RootElement.GetProperty("success").GetBoolean());
        Assert.Contains($"Failed: {failed}", ReadStreaming(output.ProgressPath));
    }

    [Fact]
    public async Task CleanupDiagnostic_WithLookupStopAndRejectedRecords_CountsOnlyTheRecords()
    {
        await using var output = new ImportOutputManager(Report);
        output.LogError(new MigrationError { EntityLogicalName = "account", RecordId = Guid.NewGuid(), Message = "rejected" });
        output.LogError(new MigrationError
        {
            Phase = MigrationPhase.Importing,
            Pattern = UnresolvedLookupException.ErrorPattern,
            Message = "lookup stop"
        });
        output.LogError(new MigrationError
        {
            Phase = MigrationPhase.Importing,
            Message = "release failed",
            CleanupDiagnostic = true
        });

        Assert.Equal(3, output.ErrorCount);
        await output.WriteSummaryAsync(new ImportResult { Success = false }, null, null);
        using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(output.SummaryPath));
        Assert.Equal(1, summary.RootElement.GetProperty("recordsFailed").GetInt32());
    }

    [Fact]
    public async Task Summary_SealsBothStreamsAndAllowsOnlyItsCompletionLine()
    {
        await using var output = new ImportOutputManager(Report);
        output.LogError(new MigrationError { Message = "rejected" });
        await output.WriteSummaryAsync(new ImportResult { Success = false }, null, null);

        Assert.ThrowsAny<IOException>(() => output.LogError(new MigrationError { Message = "late" }));
        Assert.ThrowsAny<IOException>(() => output.LogProgress("late"));
        Assert.Equal(1, output.ErrorCount);
        Assert.DoesNotContain("late", ReadStreaming(output.ErrorsPath));
        var progress = ReadStreaming(output.ProgressPath);
        Assert.DoesNotContain("late", progress);
        Assert.Contains("completed with errors", progress);
        Assert.Contains("Failed: 1", progress);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MalformedProgress_FailsBeforeBufferingAndDisposesCleanly(bool asyncDispose)
    {
        (string Progress, string Summary) paths;
        if (asyncDispose)
        {
            await using var output = new ImportOutputManager(Report);
            paths = await ExerciseAsync(output);
        }
        else
        {
            using var output = new ImportOutputManager(Report);
            paths = await ExerciseAsync(output);
        }

        var progress = File.ReadAllText(paths.Progress);
        Assert.Contains("valid \ud83d\ude80", progress);
        Assert.DoesNotContain("malformed", progress);
        Assert.DoesNotContain("completed successfully", progress);
        Assert.False(File.Exists(paths.Summary));

        async Task<(string, string)> ExerciseAsync(ImportOutputManager output)
        {
            output.LogProgress("valid \ud83d\ude80");
            var malformed = asyncDispose ? "malformed\ud800UTF16" : "malformed\udc00";
            var error = Assert.ThrowsAny<IOException>(() => output.LogProgress(malformed));
            Assert.DoesNotContain("malformed", error.ToString());
            Assert.True(output.HasStreamFailure);
            Assert.ThrowsAny<IOException>(() => output.LogProgress("retry"));
            await Assert.ThrowsAnyAsync<IOException>(() =>
                output.WriteSummaryAsync(new ImportResult { Success = true }, null, null));
            return (output.ProgressPath, output.SummaryPath);
        }
    }

    [Fact]
    public async Task ConcurrentFirstWrites_EmitOneHeaderAndAllErrors()
    {
        await using var output = new ImportOutputManager(Report);
        await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(() =>
        {
            output.LogError(new MigrationError { Message = $"error {i}" });
            output.LogProgress($"row {i}");
        })));
        Assert.Equal(24, ReadStreaming(output.ErrorsPath).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Single(ReadStreaming(output.ProgressPath).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries), line => line.Contains("Import started"));
        Assert.Equal(24, output.ErrorCount);
    }
}
