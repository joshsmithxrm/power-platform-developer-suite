using System.ServiceModel;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Moq;
using PPDS.Dataverse.BulkOperations;
using PPDS.Migration.Analysis;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Migration.Tests.Import;

/// <summary>
/// An import error gets the same pattern in the errors file, the summary file and the error report, and an
/// Update of a record that is not in the target is not reported as a missing lookup target (#2058, #2129).
/// Runs the importer over the real bulk executor and an in-process fake.
/// </summary>
[Trait("Category", "Unit")]
public class ImportErrorPatternTests : IDisposable
{
    private const string Entity = "contact";
    private const int ObjectDoesNotExist = unchecked((int)0x80040217);
    private readonly string _tempDir;

    public ImportErrorPatternTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ImportErrorPatternTests_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    [Fact]
    public async Task UpdateMode_RecordNotInTarget_IsMissingRecord_InEveryOutput()
    {
        // r1 is not in the target. UpdateMultiple fails its batch [r1, r2] with the text Dataverse gives.
        var records = Records(3);
        var missingId = records[1].Id;
        var fake = new FakeBulkDataverse();
        fake.BeforeAnswer = FailUpdatesContaining(missingId, $"Entity '{Entity}' With Id = {missingId} Does Not Exist");

        var (result, errorLines, summaryPatterns, reportPatterns) = await ImportAsync(fake, records, ImportMode.Update);

        result.Errors.Should().HaveCount(2);
        result.Errors.Select(e => ErrorReportWriter.ClassifyError(e)).Should().AllBe("MISSING_RECORD");
        errorLines.Select(l => l.GetProperty("pattern").GetString()).Should().Equal("MISSING_RECORD", "MISSING_RECORD");
        errorLines.Select(l => l.GetProperty("errorCode").GetInt32()).Should().AllBeEquivalentTo(ObjectDoesNotExist);
        summaryPatterns.Should().Equal(new Dictionary<string, int> { ["MISSING_RECORD"] = 2 });
        reportPatterns.Should().Equal(new Dictionary<string, int> { ["MISSING_RECORD"] = 2 });
    }

    [Fact]
    public async Task UpdateMode_MissingLookupTarget_StaysMissingReference()
    {
        // The update names a parent account that is not in the target: a missing reference, not a missing record.
        var records = Records(3);
        var parentId = Guid.NewGuid();
        var fake = new FakeBulkDataverse();
        fake.BeforeAnswer = FailUpdatesContaining(records[1].Id, $"Entity 'account' With Id = {parentId} Does Not Exist");

        var (result, errorLines, summaryPatterns, reportPatterns) = await ImportAsync(fake, records, ImportMode.Update);

        result.Errors.Select(e => ErrorReportWriter.ClassifyError(e)).Should().AllBe("MISSING_REFERENCE");
        errorLines.Select(l => l.GetProperty("pattern").GetString()).Should().AllBe("MISSING_REFERENCE");
        summaryPatterns.Should().Equal(new Dictionary<string, int> { ["MISSING_REFERENCE"] = 2 });
        reportPatterns.Should().Equal(new Dictionary<string, int> { ["MISSING_REFERENCE"] = 2 });
    }

    [Fact]
    public async Task UpsertMode_SameText_IsNotMissingRecord()
    {
        // Upsert creates a record that is missing, so the importer does not read this as the record being updated.
        var records = Records(3);
        var missingId = records[1].Id;
        var fake = new FakeBulkDataverse();
        fake.BeforeAnswer = FailWritesContaining(missingId, $"Entity '{Entity}' With Id = {missingId} Does Not Exist");

        var (result, _, summaryPatterns, _) = await ImportAsync(fake, records, ImportMode.Upsert);

        result.Errors.Should().NotBeEmpty();
        result.Errors.Select(e => ErrorReportWriter.ClassifyError(e)).Should().AllBe("MISSING_REFERENCE");
        summaryPatterns.Should().NotContainKey("MISSING_RECORD");
    }

    private async Task<(ImportResult Result, List<JsonElement> ErrorLines, Dictionary<string, int> SummaryPatterns, Dictionary<string, int> ReportPatterns)>
        ImportAsync(FakeBulkDataverse fake, List<Entity> records, ImportMode mode)
    {
        var basePath = Path.Combine(_tempDir, "import");
        var importer = CreateImporter(fake);
        ImportResult result;

        await using (var output = new ImportOutputManager(basePath))
        {
            var options = new ImportOptions
            {
                RespectDisablePluginsSetting = false,
                Mode = mode,
                ContinueOnError = true,
                ErrorCallback = output.LogError
            };

            result = await importer.ImportAsync(Data(records), Plan(), options);
            await output.WriteSummaryAsync(result, null, null);
        }

        var errorLines = File.ReadAllLines($"{basePath}.errors.jsonl")
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToList();

        var summaryPatterns = ReadPatterns(File.ReadAllText($"{basePath}.summary.json"), "errorPatterns");

        var reportPath = Path.Combine(_tempDir, "report.json");
        await ErrorReportWriter.WriteAsync(reportPath, result, null, null);
        var reportPatterns = ReadPatterns(File.ReadAllText(reportPath), "summary", "errorPatterns");

        return (result, errorLines, summaryPatterns, reportPatterns);
    }

    private static Dictionary<string, int> ReadPatterns(string json, params string[] path)
    {
        using var doc = JsonDocument.Parse(json);
        var element = doc.RootElement;
        foreach (var name in path)
        {
            element = element.GetProperty(name);
        }

        return element.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt32());
    }

    private static Func<OrganizationRequest, int, Task> FailUpdatesContaining(Guid id, string message) =>
        (request, _) => request is UpdateMultipleRequest update && update.Targets.Entities.Any(e => e.Id == id)
            ? throw NotFoundFault(message)
            : Task.CompletedTask;

    private static Func<OrganizationRequest, int, Task> FailWritesContaining(Guid id, string message) =>
        (request, _) => request.Parameters.TryGetValue("Targets", out var targets)
                        && targets is EntityCollection collection
                        && collection.Entities.Any(e => e.Id == id)
            ? throw NotFoundFault(message)
            : Task.CompletedTask;

    private static FaultException<OrganizationServiceFault> NotFoundFault(string message)
    {
        var fault = new OrganizationServiceFault { ErrorCode = ObjectDoesNotExist, Message = message };
        return new FaultException<OrganizationServiceFault>(fault, new FaultReason(message));
    }

    private static List<Entity> Records(int count) =>
        Enumerable.Range(0, count)
            .Select(i => new Entity(Entity, Guid.NewGuid()) { ["lastname"] = $"r{i}" })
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

    private static TieredImporter CreateImporter(FakeBulkDataverse fake)
    {
        var executor = fake.CreateExecutor();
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
}
