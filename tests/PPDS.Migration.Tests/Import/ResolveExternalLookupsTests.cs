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
/// <see cref="ImportOptions.ResolveExternalLookups"/> is not supported: the importer does not resolve a lookup
/// through the target. With the option on, the import sends exactly what it sends with it off and reports
/// once that the option had no effect (#2060).
/// </summary>
[Trait("Category", "Unit")]
public class ResolveExternalLookupsTests
{
    // Literal, not the constant, so the tests compile against the code before the fix.
    private const string NotSupportedCode = "RESOLVE_EXTERNAL_LOOKUPS_NOT_SUPPORTED";

    private readonly Mock<IDataverseConnectionPool> _connectionPool = new();
    private readonly Mock<IBulkOperationExecutor> _bulkExecutor = new();
    private readonly Mock<ISchemaValidator> _schemaValidator = new();
    private readonly TieredImporter _sut;

    private readonly List<Entity> _sent = new();

    private static readonly Guid MissingCurrencyId = Guid.NewGuid();

    public ResolveExternalLookupsTests()
    {
        _connectionPool.Setup(p => p.Statistics).Returns(new PoolStatistics());

        var prober = new BulkOperationProber(_bulkExecutor.Object);
        _sut = new TieredImporter(
            _connectionPool.Object,
            _bulkExecutor.Object,
            new Mock<ICmtDataReader>().Object,
            new Mock<IDependencyGraphBuilder>().Object,
            new Mock<IExecutionPlanBuilder>().Object,
            _schemaValidator.Object,
            new DeferredFieldProcessor(_connectionPool.Object, prober),
            new RelationshipProcessor(_connectionPool.Object),
            prober,
            migrationOptions: null,
            pluginStepManager: new Mock<IPluginStepManager>().Object,
            logger: null);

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
            .ReturnsAsync((string _, IEnumerable<Entity> entities, BulkOperationOptions _,
                DataverseClientOptions? _, IProgress<ProgressSnapshot>? _, CancellationToken _) =>
            {
                var list = entities.ToList();
                lock (_sent)
                {
                    _sent.AddRange(list);
                }

                return new BulkOperationResult
                {
                    SuccessCount = list.Count,
                    FailureCount = 0,
                    Errors = Array.Empty<BulkOperationError>()
                };
            });
    }

    private static Entity AccountWithLookupNotInData() => new("account")
    {
        Id = Guid.NewGuid(),
        ["name"] = "Contoso",
        ["transactioncurrencyid"] = new EntityReference("transactioncurrency", MissingCurrencyId) { Name = "US Dollar" }
    };

    private async Task<(ImportResult Result, List<string> Messages)> ImportAsync(bool resolveExternalLookups, Entity account)
    {
        var messages = new List<string>();
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.IsAny<ProgressEventArgs>()))
            .Callback<ProgressEventArgs>(a =>
            {
                if (a.Message != null)
                {
                    lock (messages) { messages.Add(a.Message); }
                }
            });

        var data = new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities = new List<EntitySchema>
                {
                    new() { LogicalName = "account", PrimaryIdField = "accountid", DisplayName = "account" }
                }
            },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>> { ["account"] = new List<Entity> { account } }
        };
        var plan = new ExecutionPlan
        {
            Tiers = new List<ImportTier> { new() { TierNumber = 0, Entities = new List<string> { "account" } } },
            DeferredFields = new Dictionary<string, IReadOnlyList<string>>()
        };

        var result = await _sut.ImportAsync(data, plan, new ImportOptions
        {
            ResolveExternalLookups = resolveExternalLookups,
            RespectDisablePluginsSetting = false
        }, progress.Object);

        return (result, messages);
    }

    [Fact]
    public async Task OptionOn_LookupNotInData_IsSentWithSourceId_AndTheRunReportsTheOptionIsNotSupported()
    {
        var account = AccountWithLookupNotInData();

        var (result, messages) = await ImportAsync(resolveExternalLookups: true, account);

        result.Success.Should().BeTrue();
        var sent = _sent.Single(e => e.Id == account.Id);
        var currency = sent["transactioncurrencyid"].Should().BeOfType<EntityReference>().Subject;
        currency.LogicalName.Should().Be("transactioncurrency");
        currency.Id.Should().Be(MissingCurrencyId, "the option does not resolve anything through the target");
        _connectionPool.Verify(p => p.GetClientAsync(
            It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never,
            "no retrieve or query is sent to resolve the lookup");
        _connectionPool.Verify(p => p.GetClient(It.IsAny<DataverseClientOptions?>()), Times.Never);
        _connectionPool.Verify(p => p.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()), Times.Never);

        var warning = result.Warnings.Should().ContainSingle(w => w.Code == NotSupportedCode,
            "an option that has no effect must say so instead of being ignored silently").Subject;
        warning.Message.Should().Contain("not supported").And.Contain("no effect");
        warning.Message.Should().NotMatchRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-", "no id goes into the message");
        messages.Should().Contain(m => m.Contains("not supported") && m.Contains("no effect"),
            "the console and the TUI progress show the same report");
    }

    [Fact]
    public async Task OptionOff_LookupNotInData_IsSentWithSourceId_AndNothingIsReported()
    {
        var account = AccountWithLookupNotInData();

        var (result, messages) = await ImportAsync(resolveExternalLookups: false, account);

        result.Success.Should().BeTrue();
        ((EntityReference)_sent.Single(e => e.Id == account.Id)["transactioncurrencyid"]).Id
            .Should().Be(MissingCurrencyId);
        result.Warnings.Should().NotContain(w => w.Code == NotSupportedCode);
        messages.Should().NotContain(m => m.Contains("external lookups"));
    }
}
