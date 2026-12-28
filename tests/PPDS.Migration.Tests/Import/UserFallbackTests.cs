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
/// A user who is not in the user mapping (#2061). An owner is left out of the write, so that Dataverse gives a new
/// record to the importing user and an existing record keeps its owner. Any other user column is left out too, if
/// the import knows the importing user (#2521). The result says how many written records this affected.
/// </summary>
[Trait("Category", "Unit")]
public class UserFallbackTests
{
    private const string FallbackCode = "USER_MAPPING_FALLBACK";
    private static readonly Guid MappedUser = Guid.NewGuid();
    private static readonly Guid TargetUser = Guid.NewGuid();
    private static readonly Guid UnmappedUser = Guid.NewGuid();
    private static readonly Guid ImportingUser = Guid.NewGuid();
    private static readonly Guid DefaultUser = Guid.NewGuid();

    private readonly Mock<IDataverseConnectionPool> _pool = new();
    private readonly Mock<IBulkOperationExecutor> _executor = new();
    private readonly Mock<ISchemaValidator> _validator = new();
    private readonly TieredImporter _importer;
    private readonly List<(Entity Record, Guid? CallerId)> _sent = new();
    private readonly List<string> _messages = new();

    // The fake target: the ids it already has, and the ids it refuses.
    private readonly HashSet<Guid> _existing = new();
    private readonly HashSet<Guid> _refused = new();

    // A table whose write throws after its request was sent.
    private string? _failingTable;
    private bool _splitKnown = true;

    // The columns of account that the fake target requires.
    private readonly Dictionary<string, FieldValidity> _accountFields = new();

    public UserFallbackTests()
    {
        _pool.Setup(p => p.Statistics).Returns(new PoolStatistics());
        _pool.AnswerTableTypes();
        var prober = new BulkOperationProber(_executor.Object);
        _importer = new TieredImporter(
            _pool.Object, _executor.Object, new Mock<ICmtDataReader>().Object,
            new Mock<IDependencyGraphBuilder>().Object, new Mock<IExecutionPlanBuilder>().Object, _validator.Object,
            new DeferredFieldProcessor(_pool.Object, prober), new RelationshipProcessor(_pool.Object), prober,
            migrationOptions: null, pluginStepManager: new Mock<IPluginStepManager>().Object, logger: null);

        _validator.Setup(v => v.LoadTargetFieldMetadataAsync(
                It.IsAny<IEnumerable<string>>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new FieldMetadataCollection(new Dictionary<string, Dictionary<string, FieldValidity>> { ["account"] = _accountFields }));
        _validator.Setup(v => v.DetectMissingColumns(It.IsAny<MigrationData>(), It.IsAny<FieldMetadataCollection>()))
            .Returns(new SchemaMismatchResult(new Dictionary<string, List<string>>()));
        _validator.Setup(v => v.ShouldIncludeField(It.IsAny<string>(), It.IsAny<ImportMode>(),
                It.IsAny<IReadOnlyDictionary<string, FieldValidity>?>(), out It.Ref<string?>.IsAny))
            .Returns(true);

        _executor.Setup(x => x.UpsertMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .Returns((string table, IEnumerable<Entity> rows, BulkOperationOptions _, DataverseClientOptions? client,
                IProgress<ProgressSnapshot>? _, CancellationToken _) => Write(table, rows, client, upsert: true));
        _executor.Setup(x => x.CreateMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .Returns((string table, IEnumerable<Entity> rows, BulkOperationOptions _, DataverseClientOptions? client,
                IProgress<ProgressSnapshot>? _, CancellationToken _) => Write(table, rows, client, upsert: false));
        _executor.Setup(x => x.UpdateMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .Returns((string table, IEnumerable<Entity> rows, BulkOperationOptions _, DataverseClientOptions? client,
                IProgress<ProgressSnapshot>? _, CancellationToken _) => Write(table, rows, client, upsert: false));
    }

    private Task<BulkOperationResult> Write(string table, IEnumerable<Entity> rows, DataverseClientOptions? client, bool upsert)
    {
        var list = rows.ToList();
        lock (_sent) _sent.AddRange(list.Select(row => (row, client?.CallerId)));
        if (table == _failingTable)
            throw new InvalidOperationException("The fake target went away");
        var errors = list.Select((row, index) => (row, index)).Where(x => _refused.Contains(x.row.Id))
            .Select(x => new BulkOperationError { Index = x.index, RecordId = x.row.Id, ErrorCode = 1, Message = "Refused" }).ToList();
        var written = list.Where(row => !_refused.Contains(row.Id)).ToList();
        return Task.FromResult(new BulkOperationResult
        {
            SuccessCount = written.Count,
            FailureCount = errors.Count,
            Errors = errors,
            CreatedCount = upsert && _splitKnown ? written.Count(row => !_existing.Contains(row.Id)) : null,
            UpdatedCount = upsert && _splitKnown ? written.Count(row => _existing.Contains(row.Id)) : null
        });
    }

    private Entity Row(Guid owner, bool existing = false, string table = "account", string ownerType = "systemuser")
    {
        var row = new Entity(table) { Id = Guid.NewGuid(), ["name"] = "Contoso", ["ownerid"] = new EntityReference(ownerType, owner) };
        if (existing) _existing.Add(row.Id);
        return row;
    }

    private static UserMappingCollection Mapping() => new()
    {
        Mappings = { [MappedUser] = new PPDS.Migration.Models.UserMapping { SourceUserId = MappedUser, TargetUserId = TargetUser } }
    };

    private Task<ImportResult> ImportAsync(ImportOptions options, params Entity[] rows)
    {
        options.RespectDisablePluginsSetting = false;
        var tables = rows.GroupBy(row => row.LogicalName).ToList();
        var data = new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities = tables.Select(t => new EntitySchema { LogicalName = t.Key, DisplayName = t.Key, PrimaryIdField = t.Key + "id" }).ToList()
            },
            EntityData = tables.ToDictionary(t => t.Key, t => (IReadOnlyList<Entity>)t.ToList())
        };
        var plan = new ExecutionPlan
        {
            Tiers = tables.Select((t, index) => new ImportTier { TierNumber = index, Entities = new List<string> { t.Key } }).ToList(),
            DeferredFields = new Dictionary<string, IReadOnlyList<string>>()
        };
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.IsAny<ProgressEventArgs>())).Callback<ProgressEventArgs>(a =>
        {
            if (a.Message != null) lock (_messages) _messages.Add(a.Message);
        });
        return _importer.ImportAsync(data, plan, options, progress.Object);
    }

    private Entity Sent(Entity row) => _sent.Single(s => s.Record.Id == row.Id).Record;

    // The warnings of the result, which the progress output repeats.
    private List<ImportWarning> Fallbacks(ImportResult result)
    {
        var warnings = result.Warnings.Where(w => w.Code == FallbackCode).ToList();
        foreach (var warning in warnings)
        {
            warning.Message.Should().NotMatchRegex("[0-9a-fA-F]{8}-", "no id goes into the message");
            _messages.Should().Contain($"Warning: {warning.Entity}: {warning.Message}");
        }

        return warnings;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // data copy, which doesn't say who the importing user is
    public async Task Upsert_LeavesTheUnmappedOwnerOut_AndCountsNewAndExisting(bool importerKnown)
    {
        var created = Row(UnmappedUser);
        var kept = new[] { Row(UnmappedUser, existing: true), Row(UnmappedUser, existing: true) };

        var result = await ImportAsync(
            new ImportOptions { UserMappings = Mapping(), CurrentUserId = importerKnown ? ImportingUser : null },
            [created, .. kept]);

        result.Success.Should().BeTrue();
        foreach (var row in kept.Append(created))
            Sent(row).Contains("ownerid").Should().BeFalse("only Dataverse knows whether the record exists");
        var warning = Fallbacks(result).Should().ContainSingle().Subject;
        warning.Entity.Should().Be("account");
        warning.Message.Should().Be("3 record(s) came with an owner who is not in the user mapping. " +
            "1 new record(s) belong to the importing user, and 2 existing record(s) kept their owner.");
    }

    [Theory]
    [InlineData(ImportMode.Create, "All are new and belong to the importing user.")]
    [InlineData(ImportMode.Update, "All existed already and kept their owner.")]
    public async Task CreateAndUpdate_SayWhatHappenedToTheOwner(ImportMode mode, string outcome)
    {
        var unmapped = Row(UnmappedUser, existing: mode == ImportMode.Update);
        var mapped = Row(MappedUser, existing: mode == ImportMode.Update);

        var result = await ImportAsync(
            new ImportOptions { Mode = mode, UserMappings = Mapping(), CurrentUserId = ImportingUser }, unmapped, mapped);

        Sent(unmapped).Contains("ownerid").Should().BeFalse();
        Sent(mapped).GetAttributeValue<EntityReference>("ownerid").Id.Should().Be(TargetUser, "a mapped owner is always applied");
        Fallbacks(result).Should().ContainSingle().Which.Message.Should()
            .Be($"1 record(s) came with an owner who is not in the user mapping. {outcome}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutTheSplitForTheseRecords_TheOutcomeIsGeneral(bool splitKnown)
    {
        // One of the two records is new, and the target doesn't say which.
        _splitKnown = splitKnown;
        var result = await ImportAsync(new ImportOptions { UserMappings = Mapping(), CurrentUserId = ImportingUser },
            Row(UnmappedUser), Row(MappedUser, existing: true));

        Fallbacks(result).Should().ContainSingle().Which.Message.Should().Be(
            "1 record(s) came with an owner who is not in the user mapping. " +
            "New records belong to the importing user, and existing records kept their owner.");
    }

    [Theory]
    [InlineData("off")]
    [InlineData("default")]
    [InlineData("strip")]
    [InlineData("noMapping")]
    [InlineData("team")]
    public async Task OwnersDecidedOtherwise_AreNotCounted(string setting)
    {
        var users = setting == "noMapping" ? null : Mapping();
        if (setting == "off") users!.UseCurrentUserAsDefault = false;
        if (setting == "default") users!.DefaultUserId = DefaultUser;
        var row = Row(UnmappedUser, existing: true, ownerType: setting == "team" ? "team" : "systemuser");

        var result = await ImportAsync(new ImportOptions
        {
            UserMappings = users, CurrentUserId = ImportingUser, StripOwnerFields = setting == "strip"
        }, row);

        Sent(row).GetAttributeValue<EntityReference>("ownerid")?.Id.Should().Be(setting == "default" ? DefaultUser : UnmappedUser);
        Sent(row).Contains("ownerid").Should().Be(setting != "strip");
        Fallbacks(result).Should().BeEmpty();
    }

    [Fact]
    public async Task ImpersonateOwners_WritesTheUnmappedOwnersRecordAsTheImportingUser()
    {
        var unmapped = Row(UnmappedUser);
        var mapped = Row(MappedUser);

        var result = await ImportAsync(
            new ImportOptions { UserMappings = Mapping(), CurrentUserId = ImportingUser, ImpersonateOwners = true }, unmapped, mapped);

        _sent.Single(s => s.Record.Id == unmapped.Id).CallerId.Should().BeNull();
        Sent(unmapped).Contains("ownerid").Should().BeFalse();
        _sent.Single(s => s.Record.Id == mapped.Id).CallerId.Should().Be(TargetUser);
        Sent(mapped).GetAttributeValue<EntityReference>("ownerid").Id.Should().Be(TargetUser);
        Fallbacks(result).Should().ContainSingle().Which.Message.Should().StartWith("1 record(s) came with an owner");
    }

    private const string ReviewerLeftOut = "record(s) came with a user who is not in the user mapping, in new_reviewerid. No value was sent there. ";

    private Entity ReviewedRow(Guid reviewer, bool existing = false)
    {
        var row = Row(MappedUser, existing);
        row["new_reviewerid"] = new EntityReference("systemuser", reviewer);
        return row;
    }

    private void RequireReviewer() => _accountFields["new_reviewerid"] = new FieldValidity(true, true) { IsSystemRequired = true };

    [Theory]
    [InlineData(ImportMode.Create, "All are new, and Dataverse may have filled in a user.")]
    [InlineData(ImportMode.Update, "All existed already and kept their value.")]
    [InlineData(ImportMode.Upsert, "1 new record(s) may have a user that Dataverse filled in, and 1 existing record(s) kept their value.")]
    public async Task OtherUserColumn_IsLeftOut_AndReported(ImportMode mode, string outcome)
    {
        var first = ReviewedRow(UnmappedUser, existing: mode != ImportMode.Create);
        var second = ReviewedRow(UnmappedUser, existing: mode == ImportMode.Update);

        var result = await ImportAsync(
            new ImportOptions { Mode = mode, UserMappings = Mapping(), CurrentUserId = ImportingUser }, first, second);

        result.Success.Should().BeTrue();
        foreach (var row in new[] { first, second })
        {
            Sent(row).Contains("new_reviewerid").Should().BeFalse("a null would clear the value of an existing record");
            Sent(row).GetAttributeValue<string>("name").Should().Be("Contoso");
        }
        Fallbacks(result).Should().ContainSingle().Which.Message.Should().Be($"2 {ReviewerLeftOut}{outcome}");
    }

    [Fact]
    public async Task OtherUserColumns_AreNamedOnce_AndMappedOnesAreSent()
    {
        var row = ReviewedRow(UnmappedUser, existing: true);
        row["new_approverid"] = new EntityReference("systemuser", UnmappedUser);
        row["new_sponsorid"] = new EntityReference("systemuser", MappedUser);

        var result = await ImportAsync(new ImportOptions { UserMappings = Mapping(), CurrentUserId = ImportingUser }, row);

        Sent(row).GetAttributeValue<EntityReference>("new_sponsorid").Id.Should().Be(TargetUser);
        Fallbacks(result).Should().ContainSingle().Which.Message.Should().StartWith(
            "1 record(s) came with a user who is not in the user mapping, in new_approverid, new_reviewerid. ");
    }

    [Theory]
    [InlineData("copy")] // data copy doesn't say who the importing user is
    [InlineData("off")]
    [InlineData("default")]
    public async Task OtherUserColumn_DecidedOtherwise_IsSent(string setting)
    {
        RequireReviewer();
        var users = Mapping();
        if (setting == "off") users.UseCurrentUserAsDefault = false;
        if (setting == "default") users.DefaultUserId = DefaultUser;
        var row = ReviewedRow(UnmappedUser);

        var result = await ImportAsync(new ImportOptions
        {
            Mode = ImportMode.Create, UserMappings = users, CurrentUserId = setting == "copy" ? null : ImportingUser
        }, row);

        result.Success.Should().BeTrue();
        Sent(row).GetAttributeValue<EntityReference>("new_reviewerid").Id.Should().Be(setting == "default" ? DefaultUser : UnmappedUser);
        Fallbacks(result).Should().BeEmpty();
    }

    [Fact]
    public async Task RequiredUserColumn_Create_IsLeftToDataverse()
    {
        // Dataverse can fill a column that it marks as required, so the import doesn't refuse the record itself.
        RequireReviewer();
        var row = ReviewedRow(UnmappedUser);

        var result = await ImportAsync(
            new ImportOptions { Mode = ImportMode.Create, UserMappings = Mapping(), CurrentUserId = ImportingUser }, row);

        result.Success.Should().BeTrue();
        Sent(row).Contains("new_reviewerid").Should().BeFalse();
        Fallbacks(result).Should().ContainSingle().Which.Message.Should().Be($"1 {ReviewerLeftOut}All are new, and Dataverse may have filled in a user.");
    }

    [Fact]
    public async Task RequiredUserColumn_Update_KeepsTheValue()
    {
        RequireReviewer();
        var row = ReviewedRow(UnmappedUser, existing: true);

        var result = await ImportAsync(
            new ImportOptions { Mode = ImportMode.Update, UserMappings = Mapping(), CurrentUserId = ImportingUser }, row);

        result.Success.Should().BeTrue();
        Sent(row).Contains("new_reviewerid").Should().BeFalse();
        Fallbacks(result).Should().ContainSingle().Which.Message.Should().Be($"1 {ReviewerLeftOut}All existed already and kept their value.");
    }

    [Fact]
    public async Task OptionalUserColumn_IsNotBlamedForARefusal()
    {
        var row = ReviewedRow(UnmappedUser);
        _refused.Add(row.Id);

        var result = await ImportAsync(
            new ImportOptions { UserMappings = Mapping(), CurrentUserId = ImportingUser, ContinueOnError = true }, row);

        result.Errors.Should().ContainSingle().Which.Message.Should().Be("Refused");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequiredUserColumn_Upsert_KeepsExistingValues_AndExplainsTheRefusedNewRecord(bool impersonate)
    {
        RequireReviewer();
        var existing = ReviewedRow(UnmappedUser, existing: true);
        var created = ReviewedRow(UnmappedUser);
        var otherwiseRefused = ReviewedRow(MappedUser);
        _refused.Add(created.Id);
        _refused.Add(otherwiseRefused.Id);

        var result = await ImportAsync(new ImportOptions
        {
            UserMappings = Mapping(), CurrentUserId = ImportingUser, ContinueOnError = true, ImpersonateOwners = impersonate
        }, existing, created, otherwiseRefused);

        Sent(existing).Contains("new_reviewerid").Should().BeFalse();
        result.RecordsImported.Should().Be(1);
        result.Errors.Should().HaveCount(2);
        result.Errors.Single(e => e.RecordId == created.Id).Message.Should().Be("Refused. The import sent no value for new_reviewerid, " +
            "because the user there is not in the user mapping. This can be the reason, because the target marks it as required. " +
            "If it is, map the user or set a default user.");
        result.Errors.Single(e => e.RecordId == otherwiseRefused.Id).Message.Should().Be("Refused");
        Fallbacks(result).Should().ContainSingle().Which.Message.Should().Be($"1 {ReviewerLeftOut}All existed already and kept their value.");
    }

    [Fact]
    public async Task RefusedRecord_IsNotCounted()
    {
        var refused = Row(UnmappedUser);
        refused["new_reviewerid"] = new EntityReference("systemuser", UnmappedUser);
        _refused.Add(refused.Id);

        var result = await ImportAsync(
            new ImportOptions { UserMappings = Mapping(), CurrentUserId = ImportingUser, ContinueOnError = true },
            Row(UnmappedUser), Row(UnmappedUser), refused);

        result.RecordsImported.Should().Be(2);
        Fallbacks(result).Should().ContainSingle().Which.Message.Should().StartWith("2 record(s) came with an owner");
    }

    [Fact]
    public async Task InterruptedImport_StillReportsTheTablesItWrote()
    {
        _failingTable = "contact";

        var result = await ImportAsync(new ImportOptions { UserMappings = Mapping(), CurrentUserId = ImportingUser },
            Row(UnmappedUser), Row(UnmappedUser, table: "contact"));

        result.Success.Should().BeFalse();
        Fallbacks(result).Should().ContainSingle().Which.Entity.Should().Be("account");
    }

    [Fact]
    public void TableThatStoppedHalfWay_IsCountedAsUpTo()
    {
        // The table wrote 2 of its 3 rows, and nobody knows which.
        var tally = new UserFallbackTally();
        for (var i = 0; i < 3; i++) tally.AddOwner("account", Guid.NewGuid());

        var warning = tally.Warnings(new WrittenRecordSet(),
            [new EntityImportResult { EntityLogicalName = "account", SuccessCount = 2, CreatedCount = 2, UpdatedCount = 0 }]).Single();

        warning.Message.Should().Be("Up to 2 record(s) came with an owner who is not in the user mapping. " +
            "New records belong to the importing user, and existing records kept their owner.");
    }
}
