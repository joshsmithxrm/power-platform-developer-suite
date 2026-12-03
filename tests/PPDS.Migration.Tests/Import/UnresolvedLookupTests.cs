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
using Xunit;

namespace PPDS.Migration.Tests.Import;

/// <summary>
/// ImportOptions.SkipUnresolvedLookups (#1709): an unresolved lookup fails the record by default;
/// with the option set it is left unset and listed. The tests capture what is sent to the fake
/// bulk executor in each phase.
/// </summary>
[Trait("Category", "Unit")]
public class UnresolvedLookupTests
{
    private const string UnresolvedLookupSkippedCode = "UNRESOLVED_LOOKUP_SKIPPED";

    private readonly Mock<IDataverseConnectionPool> _pool = new();
    private readonly Mock<IBulkOperationExecutor> _bulkExecutor = new();
    private readonly Mock<ISchemaValidator> _schemaValidator = new();
    private readonly List<Entity> _phase1Writes = new();
    private readonly List<Entity> _deferredWrites = new();
    private readonly TieredImporter _sut;

    // Source data: A -> B (B is in the file), B -> X (X is not in the file), C has no parent.
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _c = Guid.NewGuid();
    private readonly Guid _missing = Guid.NewGuid();

    public UnresolvedLookupTests()
    {
        _pool.Setup(p => p.Statistics).Returns(new PoolStatistics());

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
            {
                var batch = entities.ToList();
                lock (_phase1Writes) _phase1Writes.AddRange(batch);
                return new BulkOperationResult { SuccessCount = batch.Count, Errors = Array.Empty<BulkOperationError>() };
            });
        _bulkExecutor
            .Setup(x => x.UpdateMultipleAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> entities, BulkOperationOptions _, DataverseClientOptions? _,
                IProgress<ProgressSnapshot>? _, CancellationToken _) =>
            {
                var batch = entities.ToList();
                lock (_deferredWrites) _deferredWrites.AddRange(batch);
                return new BulkOperationResult { SuccessCount = batch.Count, Errors = Array.Empty<BulkOperationError>() };
            });

        var prober = new BulkOperationProber(_bulkExecutor.Object);
        _sut = new TieredImporter(
            _pool.Object,
            _bulkExecutor.Object,
            Mock.Of<ICmtDataReader>(),
            Mock.Of<IDependencyGraphBuilder>(),
            Mock.Of<IExecutionPlanBuilder>(),
            _schemaValidator.Object,
            new DeferredFieldProcessor(_pool.Object, prober),
            new RelationshipProcessor(_pool.Object),
            prober);
    }

    [Fact]
    public void SkipUnresolvedLookups_DefaultsToFalse()
    {
        new ImportOptions().SkipUnresolvedLookups.Should().BeFalse();
    }

    [Fact]
    public async Task Default_UnresolvedDeferredLookup_FailsTheRecordAndTheRun()
    {
        var result = await _sut.ImportAsync(CreateSelfReferencingData(), CreatePlan(),
            new ImportOptions { RespectDisablePluginsSetting = false });

        // Entity phase: all three records are written, never with the deferred lookup.
        _phase1Writes.Select(e => e.Id).Should().BeEquivalentTo(new[] { _a, _b, _c });
        _phase1Writes.Should().OnlyContain(e => !e.Contains("parentaccountid"));

        // Deferred phase: only A's resolvable lookup is written; nothing is sent for B.
        _deferredWrites.Should().ContainSingle();
        _deferredWrites[0].Id.Should().Be(_a);
        _deferredWrites[0].GetAttributeValue<EntityReference>("parentaccountid").Id.Should().Be(_b);

        result.Success.Should().BeFalse("an unresolved lookup is an error by default, so the CLI exits 1");
        result.RecordsImported.Should().Be(3, "the entity-phase write of B is reported, not hidden");
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Phase.Should().Be(MigrationPhase.ProcessingDeferredFields);
        error.EntityLogicalName.Should().Be("account");
        error.RecordId.Should().Be(_b);
        error.Message.Should().Contain("parentaccountid").And.Contain(_missing.ToString());
        result.Warnings.Should().NotContain(w => w.Code == UnresolvedLookupSkippedCode);
    }

    [Fact]
    public async Task Skip_UnresolvedDeferredLookup_IsLeftUnsetAndListed()
    {
        var errorCallbacks = new List<MigrationError>();
        var result = await _sut.ImportAsync(CreateSelfReferencingData(), CreatePlan(),
            new ImportOptions
            {
                RespectDisablePluginsSetting = false,
                SkipUnresolvedLookups = true,
                ErrorCallback = errorCallbacks.Add
            });

        _phase1Writes.Select(e => e.Id).Should().BeEquivalentTo(new[] { _a, _b, _c });
        _deferredWrites.Should().ContainSingle().Which.Id.Should().Be(_a);

        result.Success.Should().BeTrue();
        result.Errors.Should().BeEmpty();
        errorCallbacks.Should().BeEmpty();
        var warning = result.Warnings.Should().ContainSingle(w => w.Code == UnresolvedLookupSkippedCode).Subject;
        warning.Entity.Should().Be("account");
        warning.Message.Should().Contain(_b.ToString()).And.Contain("parentaccountid").And.Contain(_missing.ToString());
    }

    [Fact]
    public async Task Default_WithoutContinueOnError_StopsBeforeAnyDeferredLookupIsWritten()
    {
        var errorCallbacks = new List<MigrationError>();
        var result = await _sut.ImportAsync(CreateSelfReferencingData(), CreatePlan(),
            new ImportOptions
            {
                RespectDisablePluginsSetting = false,
                ContinueOnError = false,
                ErrorCallback = errorCallbacks.Add
            });

        _phase1Writes.Should().HaveCount(3);
        _deferredWrites.Should().BeEmpty("A's resolvable lookup is not written once the run must stop");

        result.Success.Should().BeFalse();
        result.RecordsImported.Should().Be(3);
        result.Errors.Should().Contain(e => e.RecordId == _b && e.Phase == MigrationPhase.ProcessingDeferredFields);
        result.Errors.Should().Contain(e => e.Message.Contains("Import stopped"));
        errorCallbacks.Should().Contain(e => e.RecordId == _b);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EntityPhase_LookupOutsideTheImport_IsSentWithTheSourceId_WhateverTheOption(bool skip)
    {
        // The entity phase never checks the target: it sends the referenced ID and Dataverse
        // rejects the record if that record does not exist. The option does not change this request.
        var contactId = Guid.NewGuid();
        var data = new MigrationData
        {
            Schema = new MigrationSchema { Entities = new List<EntitySchema> { new() { LogicalName = "contact", PrimaryIdField = "contactid" } } },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>
            {
                ["contact"] = new List<Entity>
                {
                    new("contact", contactId) { ["parentcustomerid"] = new EntityReference("account", _missing) }
                }
            }
        };
        var plan = new ExecutionPlan
        {
            Tiers = new List<ImportTier> { new() { TierNumber = 0, Entities = new List<string> { "contact" } } },
            DeferredFields = new Dictionary<string, IReadOnlyList<string>>()
        };

        var result = await _sut.ImportAsync(data, plan,
            new ImportOptions { RespectDisablePluginsSetting = false, SkipUnresolvedLookups = skip });

        var sent = _phase1Writes.Should().ContainSingle().Subject;
        sent.GetAttributeValue<EntityReference>("parentcustomerid").Id.Should().Be(_missing);
        result.Success.Should().BeTrue("the fake accepts the write; a real target would reject it");
        result.Warnings.Should().NotContain(w => w.Code == UnresolvedLookupSkippedCode);
    }

    [Fact]
    public async Task Processor_Default_RecordWithOneResolvedAndOneUnresolvedLookup_SendsNoUpdate()
    {
        var (context, recordId) = CreateTwoFieldContext(new ImportOptions());

        var result = await new DeferredFieldProcessor(_pool.Object, new BulkOperationProber(_bulkExecutor.Object))
            .ProcessAsync(context, CancellationToken.None);

        _deferredWrites.Should().BeEmpty("the record fails as a whole, so its resolvable lookup is not written either");
        result.FailureCount.Should().Be(1);
        var error = result.Errors.Should().ContainSingle().Subject;
        error.RecordId.Should().Be(recordId);
        error.Message.Should().Contain("primarycontactid").And.NotContain("parentaccountid ->");
    }

    [Fact]
    public async Task Processor_Skip_RecordWithOneResolvedAndOneUnresolvedLookup_SendsOnlyTheResolvedOne()
    {
        var (context, recordId) = CreateTwoFieldContext(new ImportOptions { SkipUnresolvedLookups = true });

        var result = await new DeferredFieldProcessor(_pool.Object, new BulkOperationProber(_bulkExecutor.Object))
            .ProcessAsync(context, CancellationToken.None);

        var update = _deferredWrites.Should().ContainSingle().Subject;
        update.Id.Should().Be(recordId);
        update.Contains("parentaccountid").Should().BeTrue();
        update.Contains("primarycontactid").Should().BeFalse("an unresolved lookup is not written, not even as null");
        result.FailureCount.Should().Be(0);
        result.Errors.Should().BeEmpty();
        context.Warnings.GetWarnings().Should().ContainSingle(w => w.Code == UnresolvedLookupSkippedCode)
            .Which.Message.Should().Contain("primarycontactid");
    }

    private MigrationData CreateSelfReferencingData()
    {
        return new MigrationData
        {
            Schema = new MigrationSchema { Entities = new List<EntitySchema> { new() { LogicalName = "account", PrimaryIdField = "accountid" } } },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>
            {
                ["account"] = new List<Entity>
                {
                    new("account", _a) { ["name"] = "A", ["parentaccountid"] = new EntityReference("account", _b) },
                    new("account", _b) { ["name"] = "B", ["parentaccountid"] = new EntityReference("account", _missing) },
                    new("account", _c) { ["name"] = "C" }
                }
            }
        };
    }

    private static ExecutionPlan CreatePlan()
    {
        return new ExecutionPlan
        {
            Tiers = new List<ImportTier> { new() { TierNumber = 0, Entities = new List<string> { "account" } } },
            DeferredFields = new Dictionary<string, IReadOnlyList<string>>
            {
                ["account"] = new List<string> { "parentaccountid" }
            }
        };
    }

    private (ImportContext Context, Guid RecordId) CreateTwoFieldContext(ImportOptions options)
    {
        var recordId = Guid.NewGuid();
        var parentId = Guid.NewGuid();
        var idMappings = new IdMappingCollection();
        idMappings.AddMapping("account", recordId, recordId);
        idMappings.AddMapping("account", parentId, parentId);

        var record = new Entity("account", recordId)
        {
            ["parentaccountid"] = new EntityReference("account", parentId),
            ["primarycontactid"] = new EntityReference("contact", _missing)
        };

        var data = new MigrationData
        {
            EntityData = new Dictionary<string, IReadOnlyList<Entity>> { ["account"] = new List<Entity> { record } }
        };
        var plan = new ExecutionPlan
        {
            DeferredFields = new Dictionary<string, IReadOnlyList<string>>
            {
                ["account"] = new List<string> { "parentaccountid", "primarycontactid" }
            }
        };

        var context = new ImportContext(data, plan, options, idMappings,
            new FieldMetadataCollection(new Dictionary<string, Dictionary<string, FieldValidity>>()));
        return (context, recordId);
    }
}
