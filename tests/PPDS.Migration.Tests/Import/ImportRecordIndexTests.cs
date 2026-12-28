using FluentAssertions;
using Microsoft.Xrm.Sdk;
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
/// The import's record index for a failed record is its position among the entity's records, whichever bulk batch
/// it was sent in (#1946). Runs the prober and the importer over the real bulk executor and an in-process fake.
/// </summary>
[Trait("Category", "Unit")]
public class ImportRecordIndexTests
{
    private const string Entity = "account";

    [Fact]
    public async Task Prober_RecordsAfterTheProbe_ReportTheirPositionInTheInput()
    {
        // The probe sends record 0 alone; the other seven go in batches of two: [1,2] [3,4] [5,6] [7].
        // Records r2 (first batch), r5 (third) and r7 (the last) fail, failing their whole request.
        var fake = new FakeBulkDataverse { TableType = null }; // a refused batch is not sent again
        fake.FailingNames.UnionWith(["r2", "r5", "r7"]);
        var prober = new BulkOperationProber(fake.CreateExecutor());

        var result = await prober.ExecuteWithProbeAsync(
            Entity,
            Records(8),
            BulkOperationType.Upsert,
            new BulkOperationOptions { BatchSize = 2, MaxParallelBatches = 1 },
            clientOptions: null,
            fallbackExecutor: (_, _) => throw new InvalidOperationException("bulk is supported"),
            progress: null,
            CancellationToken.None);

        result.Errors.Select(e => e.Index).Should().BeEquivalentTo(new[] { 1, 2, 5, 6, 7 });
    }

    [Fact]
    public async Task Import_FailuresInSeveralBatches_RecordIndexIsThePositionInTheEntity()
    {
        // The import sends batches of 100. With 305 records the probe sends record 0 and the rest go as
        // [1-100] [101-200] [201-300] [301-304]. r50 (first), r250 (third) and r302 (last) fail their batch.
        var fake = new FakeBulkDataverse { TableType = null }; // a refused batch is not sent again
        fake.FailingNames.UnionWith(["r50", "r250", "r302"]);
        var importer = CreateImporter(fake);

        var result = await importer.ImportAsync(Data(Records(305)), Plan(), new ImportOptions { RespectDisablePluginsSetting = false });

        var expected = Range(1, 100).Concat(Range(201, 304)).ToArray();
        result.Errors.Select(e => e.RecordIndex!.Value).Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task Import_ImpersonatedOwnerGroups_RecordIndexIsThePositionInTheEntity()
    {
        // Records alternate between two owners, so each owner group holds every other record. In the first
        // group (even positions) group members 50, 250 and 302 fail: positions 100, 500 and 604.
        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();
        var records = Records(610);
        for (var i = 0; i < records.Count; i++)
        {
            records[i]["ownerid"] = new EntityReference("systemuser", i % 2 == 0 ? ownerA : ownerB);
        }

        var fake = new FakeBulkDataverse { TableType = null }; // a refused batch is not sent again
        fake.FailingNames.UnionWith(["r100", "r500", "r604"]);
        var importer = CreateImporter(fake);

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

        var result = await importer.ImportAsync(Data(records), Plan(), options);

        // Group A's member p is record 2p; its failing batches hold members 1-100 and 201-304.
        var expected = Range(1, 100).Concat(Range(201, 304)).Select(p => 2 * p).ToArray();
        result.Errors.Select(e => e.RecordIndex!.Value).Should().BeEquivalentTo(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_OneBadRecordFailsItsBatch_EachErrorSaysTheBatchWasRefused(bool impersonate)
    {
        // The probe sends record 0 alone. r3 then fails the batch of the other seven, and six of those are valid.
        var fake = new FakeBulkDataverse();
        fake.FailingNames.Add("r3");
        var records = Records(8);
        var options = new ImportOptions { ContinueOnError = false, RespectDisablePluginsSetting = false, ImpersonateOwners = impersonate };
        if (impersonate)
        {
            var owner = Guid.NewGuid();
            records.ForEach(r => r["ownerid"] = new EntityReference("systemuser", owner));
            options.UserMappings = new UserMappingCollection
            {
                Mappings = { [owner] = new() { SourceUserId = owner, TargetUserId = Guid.NewGuid() } }
            };
        }

        var result = await CreateImporter(fake).ImportAsync(Data(records), Plan(), options);

        var errors = result.Errors.Where(e => e.RecordId != null).ToList();
        errors.Should().HaveCount(7).And.OnlyContain(e => e.RefusedBatch != null && e.RefusedBatch.RecordCount == 7);
    }

    private static IEnumerable<int> Range(int first, int last) => Enumerable.Range(first, last - first + 1);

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
