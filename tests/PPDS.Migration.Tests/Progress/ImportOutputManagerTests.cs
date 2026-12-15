using Microsoft.Xrm.Sdk;
using PPDS.Migration.Models;
using System.Text.Json;
using Moq;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Analysis;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Progress;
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

        var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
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
        pool.VerifyNoOtherCalls();
        bulk.VerifyNoOtherCalls();
        validator.Verify(v => v.LoadTargetFieldMetadataAsync(It.IsAny<IEnumerable<string>>(),
            It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Once);
        validator.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OccupiedSummary_StopsBeforePluginOrDataChanges()
    {
        var plugins = new Mock<IPluginStepManager>(MockBehavior.Strict);
        var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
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
                Entities = new[] { new EntitySchema { LogicalName = "account", DisablePlugins = true, ObjectTypeCode = 1 } }
            }
        };
        await using var output = new ImportOutputManager(Report);
        File.WriteAllText(output.SummaryPath, "existing");
        var error = await Assert.ThrowsAnyAsync<IOException>(() => importer.ImportAsync(
            data, new ExecutionPlan(), new ImportOptions { OutputManager = output, RespectDisablePluginsSetting = true }));
        Assert.Contains("base path", error.Message);
        Assert.Equal("existing", File.ReadAllText(output.SummaryPath));
        Assert.False(File.Exists(output.ErrorsPath));
        Assert.False(File.Exists(output.ProgressPath));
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
