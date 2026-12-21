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
using PPDS.Migration.Import.Handlers;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using Xunit;

namespace PPDS.Migration.Tests.Import;

/// <summary>
/// <see cref="ImportOptions.ResolveExternalLookups"/> is accepted but has no effect. The importer does not resolve
/// a lookup through the target. With the option on, the import sends exactly what it sends with it off and reports
/// once that the option had no effect (#2060).
/// </summary>
[Trait("Category", "Unit")]
public class ResolveExternalLookupsTests
{
    // Literal, not the constant, so the tests compile against the code before the fix.
    private const string NotSupportedCode = "RESOLVE_EXTERNAL_LOOKUPS_NOT_SUPPORTED";

    private const string NoEffectMessage =
        "--resolve-lookups currently has no effect. Lookups to records outside the imported data are not " +
        "resolved by name and are handled by the other import rules exactly as if this option were not set.";

    private readonly Mock<IDataverseConnectionPool> _connectionPool = new();
    private readonly Mock<IBulkOperationExecutor> _bulkExecutor = new();
    private readonly Mock<ISchemaValidator> _schemaValidator = new();
    private readonly TieredImporter _sut;

    private readonly List<Entity> _sent = new();

    private static readonly Guid MissingCurrencyId = Guid.NewGuid();
    private static readonly Guid TargetCurrencyId = Guid.NewGuid();
    private static readonly Guid ChildAccountId = Guid.NewGuid();
    private static readonly Guid ParentAccountId = Guid.NewGuid();
    private static readonly Guid FilteredAccountId = Guid.NewGuid();
    private static readonly Guid MissingAccountId = Guid.NewGuid();
    private static readonly Guid SourceUserId = Guid.NewGuid();
    private static readonly Guid ImportingUserId = Guid.NewGuid();

    public ResolveExternalLookupsTests()
    {
        _connectionPool.Setup(p => p.Statistics).Returns(new PoolStatistics());

        var filter = new Mock<IRecordFilter>();
        filter.Setup(f => f.CanHandle("account")).Returns(true);
        filter.Setup(f => f.ShouldSkip(It.Is<Entity>(e => e.Id == FilteredAccountId), It.IsAny<ImportContext>()))
            .Returns(true);

        // Only this fixture's child has independent target evidence. The unsupported option cannot supply it.
        filter.Setup(f => f.ShouldSkip(It.Is<Entity>(e => e.Id == ChildAccountId), It.IsAny<ImportContext>()))
            .Callback<Entity, ImportContext>((_, context) =>
            {
                context.AuthorizeExternalReference("transactioncurrency", MissingCurrencyId, TargetCurrencyId);
                context.VerifyExternalReference("transactioncurrency", MissingCurrencyId, TargetCurrencyId);
            })
            .Returns(false);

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
            recordFilters: new[] { filter.Object },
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

        // The deferred phase sends one update, for the child account.
        _bulkExecutor.SetReturnsDefault(Task.FromResult(new BulkOperationResult
        {
            SuccessCount = 1,
            FailureCount = 0,
            Errors = Array.Empty<BulkOperationError>()
        }));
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

    /// <summary>
    /// A child whose parent is in the data, the parent, whose own parent is not, and an account the filter drops.
    /// Built per run because the importer changes the records it reads.
    /// </summary>
    private static Entity[] AccountsForOtherRules() => new[]
    {
        new Entity("account")
        {
            Id = ChildAccountId,
            ["name"] = "Child",
            ["ownerid"] = new EntityReference("systemuser", SourceUserId),
            ["transactioncurrencyid"] = new EntityReference("transactioncurrency", MissingCurrencyId),
            ["parentaccountid"] = new EntityReference("account", ParentAccountId)
        },
        new Entity("account")
        {
            Id = ParentAccountId,
            ["name"] = "Parent",
            ["parentaccountid"] = new EntityReference("account", MissingAccountId)
        },
        new Entity("account")
        {
            Id = FilteredAccountId,
            ["name"] = "Filtered",
            ["transactioncurrencyid"] = new EntityReference("transactioncurrency", MissingCurrencyId)
        }
    };

    /// <summary>Every record sent since the last call, with the bulk method and all its values.</summary>
    private List<string> TakeWrites()
    {
        var writes = _bulkExecutor.Invocations
            .SelectMany(i => i.Arguments.OfType<IEnumerable<Entity>>()
                .SelectMany(records => records)
                .Select(e => $"{i.Method.Name} {e.Id} " + string.Join(", ", e.Attributes
                    .OrderBy(a => a.Key, StringComparer.Ordinal)
                    .Select(a => $"{a.Key}={(a.Value is EntityReference r ? $"{r.LogicalName}/{r.Id}" : a.Value)}"))))
            .ToList();
        _bulkExecutor.Invocations.Clear();
        return writes;
    }

    private Task<(ImportResult Result, List<string> Messages)> ImportAsync(bool resolveExternalLookups, Entity account) =>
        ImportAsync(
            new ImportOptions
            {
                ResolveExternalLookups = resolveExternalLookups,
                RespectDisablePluginsSetting = false
            },
            new Dictionary<string, IReadOnlyList<string>>(),
            account);

    private async Task<(ImportResult Result, List<string> Messages)> ImportAsync(
        ImportOptions options,
        Dictionary<string, IReadOnlyList<string>> deferredFields,
        params Entity[] accounts)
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
            EntityData = new Dictionary<string, IReadOnlyList<Entity>> { ["account"] = accounts.ToList() }
        };
        var plan = new ExecutionPlan
        {
            Tiers = new List<ImportTier> { new() { TierNumber = 0, Entities = new List<string> { "account" } } },
            DeferredFields = deferredFields
        };

        var result = await _sut.ImportAsync(data, plan, options, progress.Object);

        return (result, messages);
    }

    [Fact]
    public async Task OptionOn_UnverifiedLookup_IsRefused_AndTheRunReportsTheOptionIsNotSupported()
    {
        var account = AccountWithLookupNotInData();

        var (result, messages) = await ImportAsync(resolveExternalLookups: true, account);

        AssertUnverifiedAccountRejected(result, account.Id);
        _connectionPool.Verify(p => p.GetClientAsync(
            It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never,
            "no retrieve or query is sent to resolve the lookup");
        _connectionPool.Verify(p => p.GetClient(It.IsAny<DataverseClientOptions?>()), Times.Never);
        _connectionPool.Verify(p => p.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()), Times.Never);

        var warning = result.Warnings.Should().ContainSingle(w => w.Code == NotSupportedCode,
            "an option that has no effect must say so instead of being ignored silently").Subject;
        warning.Message.Should().Be(NoEffectMessage);
        warning.Message.Should().NotMatchRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-", "no id goes into the message");
        messages.Should().ContainSingle(m => m.Contains(NoEffectMessage),
            "the progress reporter should warn exactly once");
    }

    [Fact]
    public async Task OptionOff_UnverifiedLookup_IsRefused_WithoutUnsupportedOptionWarning()
    {
        var account = AccountWithLookupNotInData();

        var (result, messages) = await ImportAsync(resolveExternalLookups: false, account);

        AssertUnverifiedAccountRejected(result, account.Id);
        result.Warnings.Should().NotContain(w => w.Code == NotSupportedCode);
        messages.Should().NotContain(m => m.Contains("--resolve-lookups") || m.Contains("no effect"));
    }

    private void AssertUnverifiedAccountRejected(ImportResult result, Guid id)
    {
        _sent.Should().BeEmpty("a source ID and display label do not establish a target identity");
        result.Success.Should().BeFalse();
        result.RecordsImported.Should().Be(0);
        var rejection = result.Errors.Should().ContainSingle(error => error.RecordId == id).Subject;
        rejection.Phase.Should().Be(MigrationPhase.Importing);
        rejection.Message.Should().Contain("transactioncurrencyid");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OptionOnOrOff_FilteringMappingAndDeferral_AreTheSame(bool skipUnresolvedLookups)
    {
        ImportOptions Options(bool resolveExternalLookups) => new()
        {
            ResolveExternalLookups = resolveExternalLookups,
            SkipUnresolvedLookups = skipUnresolvedLookups,
            UserMappings = new UserMappingCollection { UseCurrentUserAsDefault = true },
            CurrentUserId = ImportingUserId,
            RespectDisablePluginsSetting = false
        };
        var deferred = new Dictionary<string, IReadOnlyList<string>> { ["account"] = new List<string> { "parentaccountid" } };

        var (off, offMessages) = await ImportAsync(Options(false), deferred, AccountsForOtherRules());
        var offWrites = TakeWrites();
        var (on, onMessages) = await ImportAsync(Options(true), deferred, AccountsForOtherRules());
        var onWrites = TakeWrites();

        // The other rules apply, so the comparison below covers them.
        offWrites.Should().NotContain(w => w.Contains(FilteredAccountId.ToString()), "the filter drops this record");
        offWrites.Should().ContainSingle(w =>
            w.StartsWith($"UpsertMultipleAsync {ChildAccountId} ")
            && w.Contains($"ownerid=systemuser/{ImportingUserId}")
            && w.Contains($"transactioncurrencyid=transactioncurrency/{TargetCurrencyId}")
            && !w.Contains("parentaccountid"), "the owner is mapped and the parent is deferred");
        offWrites.Should().ContainSingle(w =>
            !w.StartsWith("UpsertMultipleAsync ") && w.Contains($"parentaccountid=account/{ParentAccountId}"),
            "the deferred phase sets the parent that is in the data");
        offWrites.Should().NotContain(w => w.Contains(MissingCurrencyId.ToString()), "only the verified target ID can be sent");
        offWrites.Should().NotContain(w => w.Contains(MissingAccountId.ToString()), "the missing parent is never sent");
        off.Success.Should().Be(skipUnresolvedLookups);
        off.UnresolvedLookupsSkipped.Should().Be(skipUnresolvedLookups ? 1 : 0);
        off.UnresolvedLookupFailures.Should().Be(skipUnresolvedLookups ? 0 : 1);

        onWrites.Should().Equal(offWrites);
        on.Success.Should().Be(off.Success, "the exit code follows it");
        on.RecordsImported.Should().Be(off.RecordsImported);
        on.RecordsUpdated.Should().Be(off.RecordsUpdated);
        on.UnresolvedLookupsSkipped.Should().Be(off.UnresolvedLookupsSkipped);
        on.UnresolvedLookupFailures.Should().Be(off.UnresolvedLookupFailures);
        on.Errors.Select(e => e.Message).Should().Equal(off.Errors.Select(e => e.Message));

        // The only difference is one result entry and one progress message.
        on.Warnings.Should().ContainSingle(w => w.Code == NotSupportedCode);
        on.Warnings.Where(w => w.Code != NotSupportedCode).Select(w => (w.Code, w.Message))
            .Should().BeEquivalentTo(off.Warnings.Select(w => (w.Code, w.Message)));
        off.Warnings.Should().NotContain(w => w.Code == NotSupportedCode);
        onMessages.Should().ContainSingle(m => m.Contains(NoEffectMessage));
        offMessages.Should().NotContain(m => m.Contains("--resolve-lookups"));
        _connectionPool.Verify(p => p.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
