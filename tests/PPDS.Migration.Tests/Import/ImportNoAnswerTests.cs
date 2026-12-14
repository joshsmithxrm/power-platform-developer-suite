using System.Text.Json;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Moq;
using PPDS.Migration.Analysis;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Migration.Tests.Import;

/// <summary>
/// <c>data import</c> and <c>data copy</c> account for records whose write got no answer from Dataverse (#1944, #2105):
/// they are neither imported nor failed, the entity and the import are not successful, and imported + failed + no
/// answer is the number of records sent, in the result, the reporters' completion, the summary file and the error
/// report; the same holds for deferred lookup updates. Runs the importer over the real bulk executor and a fake.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ImportNoAnswerTests : IDisposable
{
    private const string Entity = "account";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ppds-import-noanswer-" + Guid.NewGuid().ToString("N"));

    public ImportNoAnswerTests() => Directory.CreateDirectory(_directory);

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

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task EntityPhase_ABatchGetsNoAnswer_IsCountedAndTheImportIsNotASuccess(int parallelism)
    {
        // 305 records: the probe sends r0, then [r1-r100] [r101-r200] [r201-r300] [r301-r304]. The batch holding r150
        // times out without the import being cancelled.
        var fake = new FakeBulkDataverse(parallelism);
        TimeOutTheRequestWith(fake, "r150");
        var reporter = new CapturingReporter();

        var result = await CreateImporter(fake, parallelism).ImportAsync(
            Data(Records(305)), Plan(), new ImportOptions { RespectDisablePluginsSetting = false }, reporter);

        result.Success.Should().BeFalse();
        result.RecordsNotAttempted.Should().Be(100);
        result.RecordsImported.Should().Be(205);
        var entity = result.EntityResults.Should().ContainSingle().Subject;
        entity.Success.Should().BeFalse();
        entity.NotAttemptedCount.Should().Be(100);
        (entity.SuccessCount + entity.FailureCount + entity.NotAttemptedCount).Should().Be(305);

        var completion = reporter.Completion!;
        completion.Success.Should().BeFalse();
        completion.NotAttemptedCount.Should().Be(100);
        completion.SuccessCount.Should().Be(205);
        completion.RecordsProcessed.Should().Be(305);
        reporter.Messages.Should().Contain(m => m.Contains("100 record(s) got no answer from Dataverse") && m.Contains("may or may not have been written"));
        reporter.Messages.Should().Contain(m => m.StartsWith("Tier 0 completed") && m.Contains("100 no answer"));
    }

    [Fact]
    public async Task EntityPhase_ImpersonatedOwnerGroups_ABatchGetsNoAnswer_IsCounted()
    {
        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();
        var records = Records(40);
        for (var i = 0; i < records.Count; i++)
        {
            records[i]["ownerid"] = new EntityReference("systemuser", i % 2 == 0 ? ownerA : ownerB);
        }

        var fake = new FakeBulkDataverse();
        var timedOut = 0;
        fake.BeforeAnswer = (request, _) =>
        {
            if (request is UpsertMultipleRequest upsert && upsert.Targets.Entities.Any(e => e.GetAttributeValue<string>("name") == "r10"))
            {
                timedOut = upsert.Targets.Entities.Count;
                return Task.FromException(new TaskCanceledException("simulated request timeout"));
            }

            return Task.CompletedTask;
        };
        var options = new ImportOptions
        {
            RespectDisablePluginsSetting = false,
            ImpersonateOwners = true,
            UserMappings = new UserMappingCollection
            {
                Mappings = new Dictionary<Guid, PPDS.Migration.Models.UserMapping>
                {
                    [ownerA] = new PPDS.Migration.Models.UserMapping { SourceUserId = ownerA, TargetUserId = Guid.NewGuid() },
                    [ownerB] = new PPDS.Migration.Models.UserMapping { SourceUserId = ownerB, TargetUserId = Guid.NewGuid() }
                }
            }
        };

        var result = await CreateImporter(fake, 1).ImportAsync(Data(records), Plan(), options);

        timedOut.Should().BeGreaterThan(0);
        result.Success.Should().BeFalse();
        result.RecordsNotAttempted.Should().Be(timedOut);
        var entity = result.EntityResults.Should().ContainSingle().Subject;
        entity.Success.Should().BeFalse();
        (entity.SuccessCount + entity.FailureCount + entity.NotAttemptedCount).Should().Be(40);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task DeferredPhase_UpdatesGetNoAnswer_AreCountedAndTheImportIsNotASuccess(int parallelism)
    {
        // r1-r4 point at r0 through a deferred lookup. The deferred phase probes with one update, then sends the
        // other three in one request, which times out.
        var records = Records(5);
        for (var i = 1; i < records.Count; i++)
        {
            records[i]["parentaccountid"] = new EntityReference(Entity, records[0].Id);
        }

        var fake = new FakeBulkDataverse(parallelism);
        fake.BeforeAnswer = (request, _) =>
            request is UpdateMultipleRequest update && update.Targets.Entities.Count == 3
                ? Task.FromException(new TaskCanceledException("simulated request timeout"))
                : Task.CompletedTask;
        var reporter = new CapturingReporter();
        var plan = Plan();
        plan.DeferredFields = new Dictionary<string, IReadOnlyList<string>> { [Entity] = new List<string> { "parentaccountid" } };

        var result = await CreateImporter(fake, parallelism).ImportAsync(
            Data(records), plan, new ImportOptions { RespectDisablePluginsSetting = false }, reporter);

        result.RecordsNotAttempted.Should().Be(0);
        result.RecordsUpdated.Should().Be(1);
        result.DeferredUpdatesNotAttempted.Should().Be(3);
        result.Success.Should().BeFalse("three deferred lookups may or may not have been set");
        reporter.Completion!.DeferredUpdatesNotAttempted.Should().Be(3);
        reporter.Completion.Success.Should().BeFalse();
        reporter.Messages.Should().Contain(m => m.Contains("3 deferred lookup update(s) got no answer from Dataverse"));
    }

    [Fact]
    public async Task SummaryFile_ProgressLog_AndErrorReport_AccountForTheNoAnswerRecords()
    {
        var fake = new FakeBulkDataverse();
        TimeOutTheRequestWith(fake, "r150");
        var basePath = Path.Combine(_directory, "import");
        ImportResult result;
        await using (var output = new ImportOutputManager(basePath))
        {
            result = await CreateImporter(fake, 1).ImportAsync(
                Data(Records(305)), Plan(), new ImportOptions { RespectDisablePluginsSetting = false, OutputManager = output });
            await output.WriteSummaryAsync(result, "data.zip", "https://fixture.example.test");
        }

        using (var summary = JsonDocument.Parse(await File.ReadAllTextAsync(basePath + ".summary.json")))
        {
            var root = summary.RootElement;
            root.GetProperty("success").GetBoolean().Should().BeFalse();
            root.GetProperty("recordsImported").GetInt32().Should().Be(205);
            root.GetProperty("recordsFailed").GetInt32().Should().Be(0);
            root.GetProperty("recordsNotAttempted").GetInt32().Should().Be(100);
            root.GetProperty("entities")[0].GetProperty("notAttemptedCount").GetInt32().Should().Be(100);
        }

        var progressLog = await File.ReadAllTextAsync(basePath + ".progress.log");
        progressLog.Should().Contain("100 record(s) got no answer from Dataverse");
        progressLog.Should().Contain("No answer (may or may not have been written): 100");

        var reportPath = Path.Combine(_directory, "report.json");
        await ErrorReportWriter.WriteAsync(reportPath, result, "data.zip", "https://fixture.example.test");
        using var report = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath));
        var reportSummary = report.RootElement.GetProperty("summary");
        reportSummary.GetProperty("totalRecords").GetInt32().Should().Be(305);
        reportSummary.GetProperty("successCount").GetInt32().Should().Be(205);
        reportSummary.GetProperty("notAttemptedCount").GetInt32().Should().Be(100);
    }

    [Fact]
    public async Task EveryRecordAnswered_NothingIsNoAnswer_AndTheImportSucceeds()
    {
        var fake = new FakeBulkDataverse();
        var reporter = new CapturingReporter();

        var result = await CreateImporter(fake, 1).ImportAsync(
            Data(Records(150)), Plan(), new ImportOptions { RespectDisablePluginsSetting = false }, reporter);

        result.Success.Should().BeTrue();
        result.RecordsNotAttempted.Should().Be(0);
        reporter.Completion!.NotAttemptedCount.Should().BeNull();
    }

    /// <summary>
    /// Imports three source records through the real importer: r0 is written, r1 gets no answer, and the contact is in
    /// no tier, so like a filtered record it is counted in the source and never sent.
    /// </summary>
    internal static async Task<(ImportResult Result, MigrationResult Completion)> ImportOneWrittenOneNoAnswerOneNeverSentAsync()
    {
        var fake = new FakeBulkDataverse();
        TimeOutTheRequestWith(fake, "r1");
        var records = Records(2);
        var data = new MigrationData
        {
            Schema = Data(records).Schema,
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>
            {
                [Entity] = records,
                ["contact"] = new List<Entity> { new Entity("contact", Guid.NewGuid()) }
            }
        };
        var reporter = new CapturingReporter();

        var result = await CreateImporter(fake, 1).ImportAsync(
            data, Plan(), new ImportOptions { RespectDisablePluginsSetting = false }, reporter);

        return (result, reporter.Completion!);
    }

    private static void TimeOutTheRequestWith(FakeBulkDataverse fake, string name) =>
        fake.BeforeAnswer = (request, _) =>
            request is UpsertMultipleRequest upsert && upsert.Targets.Entities.Any(e => e.GetAttributeValue<string>("name") == name)
                ? Task.FromException(new TaskCanceledException("simulated request timeout"))
                : Task.CompletedTask;

    private static List<Entity> Records(int count) =>
        Enumerable.Range(0, count)
            .Select(i => new Entity(Entity, Guid.NewGuid()) { ["name"] = $"r{i}" })
            .ToList();

    private static MigrationData Data(List<Entity> records) => new()
    {
        Schema = new MigrationSchema
        {
            Entities = new List<EntitySchema>
            {
                new() { LogicalName = Entity, PrimaryIdField = $"{Entity}id", DisplayName = Entity }
            }
        },
        EntityData = new Dictionary<string, IReadOnlyList<Entity>> { [Entity] = records }
    };

    private static ExecutionPlan Plan() => new()
    {
        Tiers = new List<ImportTier> { new() { TierNumber = 0, Entities = new List<string> { Entity } } },
        DeferredFields = new Dictionary<string, IReadOnlyList<string>>()
    };

    private static TieredImporter CreateImporter(FakeBulkDataverse fake, int parallelism)
    {
        var executor = fake.CreateExecutor(maxParallelBatches: parallelism);
        var prober = new BulkOperationProber(executor);

        var schemaValidator = new Mock<ISchemaValidator>();
        schemaValidator
            .Setup(v => v.LoadTargetFieldMetadataAsync(
                It.IsAny<IEnumerable<string>>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FieldMetadataCollection(new Dictionary<string, Dictionary<string, FieldValidity>>()));
        schemaValidator
            .Setup(v => v.DetectMissingColumns(It.IsAny<MigrationData>(), It.IsAny<FieldMetadataCollection>()))
            .Returns(new SchemaMismatchResult(new Dictionary<string, List<string>>()));
        schemaValidator
            .Setup(v => v.ShouldIncludeField(
                It.IsAny<string>(), It.IsAny<ImportMode>(),
                It.IsAny<IReadOnlyDictionary<string, FieldValidity>?>(), out It.Ref<string?>.IsAny))
            .Returns(true);

        return new TieredImporter(
            fake.Pool.Object,
            executor,
            new Mock<ICmtDataReader>().Object,
            new Mock<IDependencyGraphBuilder>().Object,
            new Mock<IExecutionPlanBuilder>().Object,
            schemaValidator.Object,
            new DeferredFieldProcessor(fake.Pool.Object, prober),
            new RelationshipProcessor(fake.Pool.Object),
            prober,
            migrationOptions: null,
            pluginStepManager: new Mock<IPluginStepManager>().Object,
            logger: null);
    }

    private sealed class CapturingReporter : IProgressReporter
    {
        private readonly object _gate = new();

        public string OperationName { get; set; } = "Import";

        public List<string> Messages { get; } = new();

        public MigrationResult? Completion { get; private set; }

        public void Report(ProgressEventArgs args)
        {
            if (!string.IsNullOrEmpty(args.Message))
            {
                lock (_gate)
                {
                    Messages.Add(args.Message);
                }
            }
        }

        public void Complete(MigrationResult result) => Completion = result;

        public void Error(Exception exception, string? context = null)
        {
            lock (_gate)
            {
                Messages.Add($"error: {context}: {exception.Message}");
            }
        }

        public void Reset()
        {
        }
    }
}
