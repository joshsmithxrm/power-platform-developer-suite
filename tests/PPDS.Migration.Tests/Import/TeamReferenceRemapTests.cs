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
/// Validated external teams remain team references. User fallbacks cannot change their type (#2038).
/// </summary>
[Trait("Category", "Unit")]
public class TeamReferenceRemapTests
{
    // Literal, not the constant, so the tests compile against the code before the fix.
    private const string TeamNotImportedCode = "TEAM_REFERENCE_NOT_IMPORTED";

    private readonly Mock<IDataverseConnectionPool> _connectionPool = new();
    private readonly Mock<IBulkOperationExecutor> _bulkExecutor = new();
    private readonly Mock<ISchemaValidator> _schemaValidator = new();
    private readonly TieredImporter _sut;

    private readonly List<(string Entity, Entity Record, Guid? CallerId)> _sent = new();
    private readonly HashSet<Guid> _rejected = new();
    private readonly List<string> _progressMessages = new();

    // Runs while a write is in flight: after its records are captured, before its result is returned.
    private Func<string, Task>? _whileSending;

    private static readonly Guid VerifiedApprover = Guid.NewGuid();
    private static readonly Guid ExternalTeamId = Guid.NewGuid();
    private static readonly Guid SalesTeamId = Guid.NewGuid();
    private static readonly Guid SupportTeamId = Guid.NewGuid();
    private static readonly Guid SourceUserId = Guid.NewGuid();
    private static readonly Guid TargetUserId = Guid.NewGuid();
    private static readonly Guid DefaultUserId = Guid.NewGuid();
    private static readonly Guid ImportingUserId = Guid.NewGuid();

    // The synthetic destination has verified these two teams independently of import outcomes.
    private sealed class VerifiedTeams : PPDS.Migration.Import.Handlers.IRecordFilter
    {
        public bool CanHandle(string entityLogicalName) => true;

        public bool ShouldSkip(Entity record, ImportContext context)
        {
            context.AuthorizeExternalReference("systemuser", VerifiedApprover, VerifiedApprover);
            context.VerifyExternalReference("systemuser", VerifiedApprover, VerifiedApprover);
            foreach (var id in new[] { SalesTeamId, SupportTeamId, ExternalTeamId })
            {
                context.AuthorizeExternalReference("team", id, id);
                context.VerifyExternalReference("team", id, id);
            }
            return false;
        }
    }

    public TeamReferenceRemapTests()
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
            recordFilters: new[] { new VerifiedTeams() },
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
            .Returns(async (string entity, IEnumerable<Entity> entities, BulkOperationOptions _,
                DataverseClientOptions? clientOptions, IProgress<ProgressSnapshot>? _, CancellationToken _) =>
            {
                var list = entities.ToList();
                lock (_sent)
                {
                    foreach (var e in list)
                    {
                        _sent.Add((entity, e, clientOptions?.CallerId));
                    }
                }

                if (_whileSending != null)
                {
                    await _whileSending(entity);
                }

                // The fake target rejects the records whose ids are in _rejected.
                var errors = list
                    .Select((e, index) => (e, index))
                    .Where(x => _rejected.Contains(x.e.Id))
                    .Select(x => new BulkOperationError
                    {
                        Index = x.index,
                        RecordId = x.e.Id,
                        ErrorCode = -2147220891,
                        Message = "Rejected by the fake target"
                    })
                    .ToList();

                return new BulkOperationResult
                {
                    SuccessCount = list.Count - errors.Count,
                    FailureCount = errors.Count,
                    Errors = errors
                };
            });
    }

    #region Helpers

    private static Entity TeamOwnedAccount() => new("account")
    {
        Id = Guid.NewGuid(),
        ["name"] = "Team owned",
        ["ownerid"] = new EntityReference("team", SalesTeamId) { Name = "Sales" },
        ["new_reviewteamid"] = new EntityReference("team", SupportTeamId) { Name = "Support" }
    };

    private static Entity UserOwnedAccount() => new("account")
    {
        Id = Guid.NewGuid(),
        ["name"] = "User owned",
        ["ownerid"] = new EntityReference("systemuser", SourceUserId)
    };

    private static UserMappingCollection Mapping(bool useCurrentUserAsDefault, Guid? defaultUserId = null) => new()
    {
        Mappings = new Dictionary<Guid, PPDS.Migration.Models.UserMapping>
        {
            [SourceUserId] = new PPDS.Migration.Models.UserMapping { SourceUserId = SourceUserId, TargetUserId = TargetUserId }
        },
        UseCurrentUserAsDefault = useCurrentUserAsDefault,
        DefaultUserId = defaultUserId
    };

    private static Entity SalesTeam() => new("team") { Id = SalesTeamId, ["name"] = "Sales" };

    private static Entity SalesOwnedAccount() => new("account")
    {
        Id = Guid.NewGuid(),
        ["ownerid"] = new EntityReference("team", SalesTeamId) { Name = "Sales" }
    };

    private static MigrationData Data(
        Dictionary<string, List<Entity>> entityRecords, string? skippedEntity = null) => new()
    {
        Schema = new MigrationSchema
        {
            Entities = entityRecords.Keys.Select(name => new EntitySchema
            {
                LogicalName = name,
                PrimaryIdField = $"{name}id",
                DisplayName = name,
                ImportMode = name == skippedEntity ? ImportMode.Skip : null
            }).ToList()
        },
        EntityData = entityRecords.ToDictionary(kvp => kvp.Key, kvp => (IReadOnlyList<Entity>)kvp.Value)
    };

    private static ExecutionPlan Plan(params string[][] tiers) => new()
    {
        Tiers = tiers.Select((entities, index) => new ImportTier
        {
            TierNumber = index,
            Entities = entities.ToList()
        }).ToList(),
        DeferredFields = new Dictionary<string, IReadOnlyList<string>>()
    };

    private Entity SentRecord(Guid id) => _sent.Single(s => s.Record.Id == id).Record;

    private static void ShouldBeTeam(Entity sent, string field, Guid teamId)
    {
        var reference = sent[field].Should().BeOfType<EntityReference>().Subject;
        reference.LogicalName.Should().Be("team", $"{field} must stay a team reference");
        reference.Id.Should().Be(teamId, $"{field} must keep the team's id");
    }

    private async Task<ImportResult> ImportAccountsAsync(ImportOptions options, params Entity[] accounts)
    {
        options.RespectDisablePluginsSetting = false;
        return await _sut.ImportAsync(
            Data(new Dictionary<string, List<Entity>> { ["account"] = accounts.ToList() }),
            Plan(new[] { "account" }),
            options);
    }

    private async Task<ImportResult> ImportWithProgressAsync(
        MigrationData data, ExecutionPlan plan, int maxParallelEntities = 1)
    {
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.IsAny<ProgressEventArgs>()))
            .Callback<ProgressEventArgs>(a =>
            {
                if (a.Message != null)
                {
                    lock (_progressMessages) { _progressMessages.Add(a.Message); }
                }
            });

        return await _sut.ImportAsync(
            data,
            plan,
            new ImportOptions { MaxParallelEntities = maxParallelEntities, RespectDisablePluginsSetting = false },
            progress.Object);
    }

    // The result and the progress output carry the same team warnings: one for account, or none.
    private void ShouldReportTeams(ImportResult result, params string[] expectedParts)
    {
        var warnings = result.Warnings.Where(w => w.Code == TeamNotImportedCode).ToList();
        warnings.Should().HaveCount(expectedParts.Length == 0 ? 0 : 1);
        foreach (var part in expectedParts)
        {
            warnings[0].Entity.Should().Be("account");
            warnings[0].Message.Should().Contain(part);
        }

        _progressMessages
            .Where(m => m.Contains("reference a team that this import does not write"))
            .Should().Equal(warnings.Select(w => $"Warning: {w.Entity}: {w.Message}"));
    }

    #endregion

    // Mapping file shape 1: useCurrentUserAsDefault="true" (what `ppds data users` writes).
    [Fact]
    public async Task UseCurrentUserAsDefault_TeamOwnerAndTeamLookup_StayTeamReferences()
    {
        var teamOwned = TeamOwnedAccount();
        var userOwned = UserOwnedAccount();

        var result = await ImportAccountsAsync(new ImportOptions
        {
            UserMappings = Mapping(useCurrentUserAsDefault: true),
            CurrentUserId = ImportingUserId
        }, teamOwned, userOwned);

        result.Success.Should().BeTrue();
        ShouldBeTeam(SentRecord(teamOwned.Id), "ownerid", SalesTeamId);
        ShouldBeTeam(SentRecord(teamOwned.Id), "new_reviewteamid", SupportTeamId);

        var userOwner = (EntityReference)SentRecord(userOwned.Id)["ownerid"];
        userOwner.LogicalName.Should().Be("systemuser");
        userOwner.Id.Should().Be(TargetUserId, "a mapped user is still mapped");

        result.Warnings.Should().ContainSingle(w => w.Code == TeamNotImportedCode);
    }

    // Mapping file shape 2: useCurrentUserAsDefault="false" and no defaultUserId.
    [Fact]
    public async Task NoFallback_TeamOwnerAndTeamLookup_StayTeamReferences_AndAreReported()
    {
        var teamOwned = TeamOwnedAccount();

        var result = await ImportAccountsAsync(new ImportOptions
        {
            UserMappings = Mapping(useCurrentUserAsDefault: false),
            CurrentUserId = ImportingUserId
        }, teamOwned);

        ShouldBeTeam(SentRecord(teamOwned.Id), "ownerid", SalesTeamId);
        ShouldBeTeam(SentRecord(teamOwned.Id), "new_reviewteamid", SupportTeamId);
        result.Warnings.Should().ContainSingle(w => w.Code == TeamNotImportedCode,
            "a team that is not imported is sent with its source id and must be reported");
    }

    // Mapping file shape 3: defaultUserId set.
    [Fact]
    public async Task DefaultUserId_DoesNotApplyToTeamReferences()
    {
        var teamOwned = TeamOwnedAccount();
        var unmappedUserOwned = new Entity("account")
        {
            Id = Guid.NewGuid(),
            ["ownerid"] = new EntityReference("systemuser", Guid.NewGuid())
        };

        await ImportAccountsAsync(new ImportOptions
        {
            UserMappings = Mapping(useCurrentUserAsDefault: false, defaultUserId: DefaultUserId),
            CurrentUserId = ImportingUserId
        }, teamOwned, unmappedUserOwned);

        ShouldBeTeam(SentRecord(teamOwned.Id), "ownerid", SalesTeamId);
        ShouldBeTeam(SentRecord(teamOwned.Id), "new_reviewteamid", SupportTeamId);

        var userOwner = (EntityReference)SentRecord(unmappedUserOwned.Id)["ownerid"];
        userOwner.LogicalName.Should().Be("systemuser");
        userOwner.Id.Should().Be(DefaultUserId, "defaultUserId still applies to an unmapped user");
    }

    [Fact]
    public async Task CustomLookupToTeam_WithoutTeamOwner_StaysTeamReference()
    {
        var record = new Entity("account")
        {
            Id = Guid.NewGuid(),
            ["ownerid"] = new EntityReference("systemuser", SourceUserId),
            ["new_reviewteamid"] = new EntityReference("team", SupportTeamId) { Name = "Support" }
        };

        await ImportAccountsAsync(new ImportOptions
        {
            UserMappings = Mapping(useCurrentUserAsDefault: true),
            CurrentUserId = ImportingUserId
        }, record);

        ShouldBeTeam(SentRecord(record.Id), "new_reviewteamid", SupportTeamId);
        ((EntityReference)SentRecord(record.Id)["ownerid"]).Id.Should().Be(TargetUserId);
    }

    [Fact]
    public async Task ImpersonateOwners_TeamOwnedRecord_IsNotSentAsTheDefaultUser()
    {
        var teamOwned = TeamOwnedAccount();
        var userOwned = UserOwnedAccount();

        await ImportAccountsAsync(new ImportOptions
        {
            ImpersonateOwners = true,
            UserMappings = Mapping(useCurrentUserAsDefault: false, defaultUserId: DefaultUserId),
            CurrentUserId = ImportingUserId
        }, teamOwned, userOwned);

        var teamSend = _sent.Single(s => s.Record.Id == teamOwned.Id);
        teamSend.CallerId.Should().BeNull("a team-owned record is written as the importing identity, not as an unrelated user");
        _sent.Single(s => s.Record.Id == userOwned.Id).CallerId.Should().Be(TargetUserId,
            "a user-owned record is still impersonated as its mapped owner");
    }

    [Fact]
    public async Task TeamImportedInSameRun_IsMappedThroughIdMapping_NotTheUserMapping()
    {
        var team = new Entity("team") { Id = SalesTeamId, ["name"] = "Sales" };
        var account = new Entity("account")
        {
            Id = Guid.NewGuid(),
            ["ownerid"] = new EntityReference("team", SalesTeamId) { Name = "Sales" }
        };

        var result = await _sut.ImportAsync(
            Data(new Dictionary<string, List<Entity>>
            {
                ["team"] = new() { team },
                ["account"] = new() { account }
            }),
            Plan(new[] { "team" }, new[] { "account" }),
            new ImportOptions
            {
                UserMappings = Mapping(useCurrentUserAsDefault: true),
                CurrentUserId = ImportingUserId,
                RespectDisablePluginsSetting = false
            });

        result.Success.Should().BeTrue();
        ShouldBeTeam(SentRecord(account.Id), "ownerid", SalesTeamId);
        result.Warnings.Should().NotContain(w => w.Code == TeamNotImportedCode,
            "a team imported in the same run is resolved by the import");
    }

    // #2069: a team counts as written only when its write did not fail, not because it has an id mapping.
    [Fact]
    public async Task TeamInDataWhoseWriteFails_IsReported_WrittenTeamIsNot_TeamNotInDataStillIs()
    {
        var sales = new Entity("team") { Id = SalesTeamId, ["name"] = "Sales" };
        var support = new Entity("team") { Id = SupportTeamId, ["name"] = "Support" };
        _rejected.Add(SupportTeamId);

        var referencesWrittenAndFailed = TeamOwnedAccount(); // ownerid Sales, new_reviewteamid Support
        var referencesWrittenOnly = new Entity("account")
        {
            Id = Guid.NewGuid(),
            ["ownerid"] = new EntityReference("team", SalesTeamId) { Name = "Sales" }
        };
        var referencesTeamNotInData = new Entity("account")
        {
            Id = Guid.NewGuid(),
            ["ownerid"] = new EntityReference("team", ExternalTeamId) { Name = "Marketing" }
        };

        var result = await _sut.ImportAsync(
            Data(new Dictionary<string, List<Entity>>
            {
                ["team"] = new() { sales, support },
                ["account"] = new() { referencesWrittenAndFailed, referencesWrittenOnly, referencesTeamNotInData }
            }),
            Plan(new[] { "team" }, new[] { "account" }),
            new ImportOptions { RespectDisablePluginsSetting = false });

        var warning = result.Warnings.Should().ContainSingle(w => w.Code == TeamNotImportedCode).Subject;
        warning.Entity.Should().Be("account");
        warning.Message.Should().StartWith("2 record(s) reference a team that this import does not write",
            "the record referencing the failed team and the one referencing a team not in the data are counted");
        warning.Message.Should().Contain("\"Support\" (new_reviewteamid; 1 record(s))",
            "the team's write failed, so the import did not write it");
        warning.Message.Should().Contain("\"Marketing\" (ownerid; 1 record(s))",
            "a team not in the data is counted as before");
        warning.Message.Should().NotContain("\"Sales\"", "a team written in this run is not counted");
    }

    // #2069: the team warning and the deferred lookups use one rule for "written in this run".
    [Fact]
    public async Task TeamWhoseWriteFails_IsNotWrittenForTheTeamWarningNorForADeferredLookup()
    {
        var support = new Entity("team") { Id = SupportTeamId, ["name"] = "Support" };
        _rejected.Add(SupportTeamId);

        var account = new Entity("account")
        {
            Id = Guid.NewGuid(),
            ["ownerid"] = new EntityReference("team", SupportTeamId) { Name = "Support" },
            ["new_reviewteamid"] = new EntityReference("team", Guid.NewGuid()) { Name = "Unverified" }
        };

        var plan = Plan(new[] { "team" }, new[] { "account" });
        plan.DeferredFields = new Dictionary<string, IReadOnlyList<string>>
        {
            ["account"] = new[] { "new_reviewteamid" }
        };

        var result = await _sut.ImportAsync(
            Data(new Dictionary<string, List<Entity>>
            {
                ["team"] = new() { support },
                ["account"] = new() { account }
            }),
            plan,
            new ImportOptions { RespectDisablePluginsSetting = false });

        result.Warnings.Should().ContainSingle(w => w.Code == TeamNotImportedCode)
            .Which.Message.Should().Contain("\"Support\" (ownerid; 1 record(s))",
                "the team warning does not count the failed team as written");
        result.Errors.Should().Contain(e =>
                e.Phase == MigrationPhase.ProcessingDeferredFields
                && e.RecordId == account.Id
                && e.Message.Contains("new_reviewteamid"),
            "the deferred reference has neither a successful write nor external verification");
    }

    // #2069: the final outcome of the team's write decides, not the order. ',' separates the entities of a
    // tier, '|' separates tiers.
    [Theory]
    [InlineData("team,account", false)]
    [InlineData("team,account", true)]
    [InlineData("account,team", false)]
    [InlineData("account,team", true)]
    [InlineData("account|team", false)]
    [InlineData("account|team", true)]
    public async Task TeamWarning_FollowsTheFinalOutcome_InAnyOrder(string tiers, bool teamRejected)
    {
        var account = SalesOwnedAccount();
        if (teamRejected)
        {
            _rejected.Add(SalesTeamId);
        }

        var result = await ImportWithProgressAsync(
            Data(new Dictionary<string, List<Entity>>
            {
                ["team"] = new() { SalesTeam() },
                ["account"] = new() { account }
            }),
            Plan(tiers.Split('|').Select(t => t.Split(',')).ToArray()));

        _sent.Select(s => s.Entity).Should().Equal(tiers.Split(',', '|'));
        ShouldBeTeam(SentRecord(account.Id), "ownerid", SalesTeamId);
        ShouldReportTeams(result, teamRejected
            ? new[] { "1 record(s) reference a team", "\"Sales\" (ownerid; 1 record(s))" }
            : Array.Empty<string>());
    }

    // #2069: the team and account writes are in flight at the same time, so the accounts are prepared before
    // the outcome of any team write is known.
    [Fact]
    public async Task OverlappingTeamWrites_OnlyRejectedAndMissingTeamsAreCounted()
    {
        var support = new Entity("team") { Id = SupportTeamId, ["name"] = "Support" };
        _rejected.Add(SupportTeamId);

        var referencesWrittenAndFailed = TeamOwnedAccount(); // ownerid Sales, new_reviewteamid Support
        var referencesWrittenOnly = SalesOwnedAccount();
        var missingTeamId = ExternalTeamId;
        var referencesFailedAndMissing = new Entity("account")
        {
            Id = Guid.NewGuid(),
            ["ownerid"] = new EntityReference("team", missingTeamId) { Name = "Marketing" },
            ["new_reviewteamid"] = new EntityReference("team", SupportTeamId) { Name = "Support" }
        };

        var teamSending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accountSending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _whileSending = async entity =>
        {
            var (own, other) = entity == "team" ? (teamSending, accountSending) : (accountSending, teamSending);
            own.TrySetResult();
            await other.Task.WaitAsync(TimeSpan.FromSeconds(30));
        };

        var result = await ImportWithProgressAsync(
            Data(new Dictionary<string, List<Entity>>
            {
                ["team"] = new() { SalesTeam(), support },
                ["account"] = new() { referencesWrittenAndFailed, referencesWrittenOnly, referencesFailedAndMissing }
            }),
            Plan(new[] { "account", "team" }),
            maxParallelEntities: 2);

        result.Errors.Should().ContainSingle("only the rejected team fails, and no barrier times out")
            .Which.RecordId.Should().Be(SupportTeamId);
        ShouldBeTeam(SentRecord(referencesWrittenAndFailed.Id), "ownerid", SalesTeamId);
        ShouldBeTeam(SentRecord(referencesWrittenAndFailed.Id), "new_reviewteamid", SupportTeamId);
        ShouldBeTeam(SentRecord(referencesWrittenOnly.Id), "ownerid", SalesTeamId);
        ShouldBeTeam(SentRecord(referencesFailedAndMissing.Id), "ownerid", missingTeamId);

        ShouldReportTeams(result,
            "2 record(s) reference a team",
            "\"Support\" (new_reviewteamid; 2 record(s))",
            "\"Marketing\" (ownerid; 1 record(s))");
        result.Warnings.Single(w => w.Code == TeamNotImportedCode).Message.Should().NotContain("\"Sales\"",
            "a team written in this run is not counted");
    }

    // #2069: an import that stops in the entity phase reports by the writes that did happen.
    [Theory]
    [InlineData("team", true)]
    [InlineData("contact", false)]
    public async Task EntityPhaseThrows_FailureResultCarriesTheFinalTeamOutcome(string failingEntity, bool reported)
    {
        _whileSending = entity => entity == failingEntity
            ? Task.FromException(new InvalidOperationException("The fake target is unavailable"))
            : Task.CompletedTask;

        var result = await ImportWithProgressAsync(
            Data(new Dictionary<string, List<Entity>>
            {
                ["account"] = new() { SalesOwnedAccount() },
                ["team"] = new() { SalesTeam() },
                ["contact"] = new() { new Entity("contact") { Id = Guid.NewGuid() } }
            }),
            Plan(new[] { "account", "team", "contact" }));

        result.Success.Should().BeFalse();
        ShouldReportTeams(result, reported
            ? new[] { "\"Sales\" (ownerid; 1 record(s))" }
            : Array.Empty<string>());
    }

    [Fact]
    public async Task TeamEntitySkipped_IsReported()
    {
        var result = await ImportWithProgressAsync(
            Data(new Dictionary<string, List<Entity>>
            {
                ["team"] = new() { SalesTeam() },
                ["account"] = new() { SalesOwnedAccount() }
            }, skippedEntity: "team"),
            Plan(new[] { "team" }, new[] { "account" }));

        _sent.Should().NotContain(s => s.Entity == "team");
        ShouldReportTeams(result, "\"Sales\" (ownerid; 1 record(s))");
    }

    [Fact]
    public async Task UnnamedTeams_RecordReferencingRejectedAndMissingTeam_IsCountedOnce()
    {
        var rejectedTeam = new Entity("team") { Id = SupportTeamId };
        _rejected.Add(SupportTeamId);
        var account = new Entity("account")
        {
            Id = Guid.NewGuid(),
            ["ownerid"] = new EntityReference("team", SupportTeamId),
            ["new_reviewteamid"] = new EntityReference("team", ExternalTeamId)
        };

        var result = await ImportWithProgressAsync(
            Data(new Dictionary<string, List<Entity>>
            {
                ["team"] = new() { rejectedTeam },
                ["account"] = new() { account }
            }),
            Plan(new[] { "team" }, new[] { "account" }));

        ShouldReportTeams(result, "2 teams with no name in the data (1 record(s))");
    }

    [Fact]
    public async Task TeamNotImported_IsReportedWithCountAndNames_WithoutIds()
    {
        var first = TeamOwnedAccount();
        var second = TeamOwnedAccount();
        var unnamed = new Entity("account")
        {
            Id = Guid.NewGuid(),
            ["ownerid"] = new EntityReference("team", ExternalTeamId)
        };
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

        var result = await _sut.ImportAsync(
            Data(new Dictionary<string, List<Entity>> { ["account"] = new() { first, second, unnamed } }),
            Plan(new[] { "account" }),
            new ImportOptions
            {
                UserMappings = Mapping(useCurrentUserAsDefault: true),
                CurrentUserId = ImportingUserId,
                RespectDisablePluginsSetting = false
            },
            progress.Object);

        var warning = result.Warnings.Should().ContainSingle(w => w.Code == TeamNotImportedCode).Subject;
        warning.Entity.Should().Be("account");
        warning.Message.Should().Contain("3 record(s)");
        warning.Message.Should().Contain("\"Sales\"").And.Contain("\"Support\"");
        warning.Message.Should().Contain("1 team with no name in the data");
        warning.Message.Should().NotMatchRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-", "no id goes into the message");

        messages.Should().Contain(m => m.Contains("\"Sales\"") && m.Contains("3 record(s)"),
            "the console shows the same report");
    }

    [Fact]
    public async Task StripOwnerFields_WithoutMapping_LeavesOtherTeamAndUserLookupsUnchanged()
    {
        var approverId = VerifiedApprover;
        var record = TeamOwnedAccount();
        record["new_approverid"] = new EntityReference("systemuser", approverId);

        await ImportAccountsAsync(new ImportOptions
        {
            StripOwnerFields = true,
            UserMappings = null,
            CurrentUserId = ImportingUserId
        }, record);

        var sent = SentRecord(record.Id);
        sent.Contains("ownerid").Should().BeFalse();
        ShouldBeTeam(sent, "new_reviewteamid", SupportTeamId);
        var approver = (EntityReference)sent["new_approverid"];
        approver.LogicalName.Should().Be("systemuser");
        approver.Id.Should().Be(approverId);
    }
}
