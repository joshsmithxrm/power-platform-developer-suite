using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Moq;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Progress;
using PPDS.Migration.Analysis;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Migration.Tests.Import;

/// <summary>
/// The counts of unresolved lookups in <see cref="ImportResult"/> and in the summary
/// handed to the progress reporter (#1709).
/// </summary>
[Trait("Category", "Unit")]
public class UnresolvedLookupReportingTests
{
    private readonly Mock<IDataverseConnectionPool> _pool = new();
    private readonly Mock<IBulkOperationExecutor> _bulkExecutor = new();
    private readonly Mock<ISchemaValidator> _schemaValidator = new();
    private readonly TieredImporter _sut;

    public UnresolvedLookupReportingTests()
    {
        _pool.Setup(p => p.Statistics).Returns(new PoolStatistics());
        _pool.AnswerTableTypes();
        _schemaValidator
            .Setup(v => v.LoadTargetFieldMetadataAsync(
                It.IsAny<IEnumerable<string>>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FieldMetadataCollection(new Dictionary<string, Dictionary<string, FieldValidity>>()));
        _schemaValidator
            .Setup(v => v.DetectMissingColumns(It.IsAny<MigrationData>(), It.IsAny<FieldMetadataCollection>()))
            .Returns(new SchemaMismatchResult(new Dictionary<string, List<string>>()));
        _schemaValidator
            .Setup(v => v.ShouldIncludeField(
                It.IsAny<string>(), It.IsAny<ImportMode>(),
                It.IsAny<IReadOnlyDictionary<string, FieldValidity>?>(), out It.Ref<string?>.IsAny))
            .Returns(true);

        _bulkExecutor
            .Setup(x => x.UpsertMultipleAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> entities, BulkOperationOptions _, DataverseClientOptions? _,
                IProgress<ProgressSnapshot>? _, CancellationToken _) =>
                // The leads get no usable answer, so lookups to them stay unresolved.
                new BulkOperationResult { SuccessCount = entities.Count(e => e.LogicalName != "lead"), Errors = Array.Empty<BulkOperationError>() });
        _bulkExecutor
            .Setup(x => x.UpdateMultipleAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> entities, BulkOperationOptions _, DataverseClientOptions? _,
                IProgress<ProgressSnapshot>? _, CancellationToken _) =>
                new BulkOperationResult { SuccessCount = entities.Count(), Errors = Array.Empty<BulkOperationError>() });

        var prober = new BulkOperationProber(_bulkExecutor.Object);
        _sut = new TieredImporter(
            _pool.Object, _bulkExecutor.Object, Mock.Of<ICmtDataReader>(), Mock.Of<IDependencyGraphBuilder>(),
            Mock.Of<IExecutionPlanBuilder>(), _schemaValidator.Object,
            new DeferredFieldProcessor(_pool.Object, prober), new RelationshipProcessor(_pool.Object), prober);
    }

    [Fact]
    public async Task Default_CountsFailedRecordsInResultAndSummary()
    {
        MigrationResult? summary = null;
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Complete(It.IsAny<MigrationResult>())).Callback<MigrationResult>(r => summary = r);

        var result = await _sut.ImportAsync(CreateData(), CreatePlan(),
            new ImportOptions { RespectDisablePluginsSetting = false }, progress.Object);

        result.UnresolvedLookupFailures.Should().Be(2);
        result.UnresolvedLookupsSkipped.Should().Be(0);
        summary.Should().NotBeNull();
        summary!.Success.Should().BeFalse();
        summary.FailureCount.Should().Be(2);
        summary.UnresolvedLookupFailures.Should().Be(2);
        summary.UnresolvedLookupsSkipped.Should().BeNull();
    }

    [Fact]
    public async Task Skip_CountsEveryLookupLeftUnsetInResultAndSummary()
    {
        MigrationResult? summary = null;
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Complete(It.IsAny<MigrationResult>())).Callback<MigrationResult>(r => summary = r);

        var result = await _sut.ImportAsync(CreateData(), CreatePlan(),
            new ImportOptions { RespectDisablePluginsSetting = false, SkipUnresolvedLookups = true }, progress.Object);

        result.Success.Should().BeFalse("the leads' own writes are unconfirmed");
        result.UnresolvedLookupsSkipped.Should().Be(2);
        result.UnresolvedLookupFailures.Should().Be(0);
        result.Warnings.Count(w => w.Code == ImportWarningCodes.UnresolvedLookupSkipped).Should().Be(2);
        summary!.FailureCount.Should().Be(0);
        summary.UnresolvedLookupsSkipped.Should().Be(2);
        summary.UnresolvedLookupFailures.Should().BeNull();
    }

    [Fact]
    public async Task Default_WithoutContinueOnError_FailureResultCountsEveryFailedRecord()
    {
        var result = await _sut.ImportAsync(CreateData(), CreatePlan(),
            new ImportOptions { RespectDisablePluginsSetting = false, ContinueOnError = false });

        result.Success.Should().BeFalse();
        result.UnresolvedLookupFailures.Should().Be(2);
        result.Errors.Count(e => e.Phase == MigrationPhase.ProcessingDeferredFields).Should().Be(2);
    }

    private static MigrationData CreateData()
    {
        var leads = new List<Entity> { new("lead", Guid.NewGuid()), new("lead", Guid.NewGuid()) };
        return new MigrationData
        {
            Schema = new MigrationSchema { Entities = new List<EntitySchema> { new() { LogicalName = "account", PrimaryIdField = "accountid" }, new() { LogicalName = "lead", PrimaryIdField = "leadid" } } },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>
            {
                ["account"] = new List<Entity>
                {
                    new("account", Guid.NewGuid()) { ["parentaccountid"] = new EntityReference("lead", leads[0].Id) },
                    new("account", Guid.NewGuid()) { ["parentaccountid"] = new EntityReference("lead", leads[1].Id) }
                },
                ["lead"] = leads
            }
        };
    }

    private static ExecutionPlan CreatePlan()
    {
        return new ExecutionPlan
        {
            Tiers = new List<ImportTier> { new() { TierNumber = 0, Entities = new List<string> { "account" } }, new() { TierNumber = 1, Entities = new List<string> { "lead" } } },
            DeferredFields = new Dictionary<string, IReadOnlyList<string>>
            {
                ["account"] = new List<string> { "parentaccountid" }
            }
        };
    }
}
