using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Moq;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Import;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using Xunit;

namespace PPDS.Migration.Tests.Import;

[Trait("Category", "Unit")]
public class RelationshipProcessorTests
{
    private readonly Mock<IDataverseConnectionPool> _pool;
    private readonly Mock<IPooledClient> _client;
    private readonly RelationshipProcessor _sut;

    public RelationshipProcessorTests()
    {
        _pool = new Mock<IDataverseConnectionPool>();
        _client = new Mock<IPooledClient>();

        // Default: pool returns mock client
        _pool.Setup(p => p.GetClientAsync(It.IsAny<Dataverse.Client.DataverseClientOptions?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_client.Object);

        // Default: parallelism of 1 to simplify test determinism
        _pool.Setup(p => p.GetTotalRecommendedParallelism()).Returns(1);

        // Default: metadata cache returns empty metadata (no relationships)
        SetupEmptyMetadataResponse();

        _sut = new RelationshipProcessor(_pool.Object);
    }

    [Theory]
    [InlineData(false, 2, 0)]
    [InlineData(true, 0, 2)]
    public async Task ProcessAsync_CountsLinksWhetherTheRequestSucceedsOrFails(
        bool reject, int successfulTargets, int failedTargets)
    {
        var source = Guid.NewGuid();
        var targets = new List<Guid> { Guid.NewGuid(), Guid.NewGuid() };
        var ids = new IdMappingCollection();
        ids.AddMapping("account", source, source);
        foreach (var target in targets) ids.AddMapping("contact", target, target);
        var association = new ManyToManyRelationshipData
        {
            RelationshipName = "account_contacts", SourceEntityName = "account",
            SourceId = source, TargetEntityName = "contact", TargetIds = targets
        };
        var context = CreateContext(
            new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>> { ["account"] = [association] }, ids);
        var reply = _client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r is AssociateRequest)));
        if (reject) reply.ThrowsAsync(new InvalidOperationException("Association rejected"));
        else reply.ReturnsAsync(new OrganizationResponse());

        var result = await _sut.ProcessAsync(context, CancellationToken.None);

        _client.Verify(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r =>
            r is AssociateRequest && ((AssociateRequest)r).RelatedEntities.Count == 2)), Times.Once);
        result.SuccessCount.Should().Be(successfulTargets);
        result.FailureCount.Should().Be(failedTargets);
        result.Errors.Should().HaveCount(reject ? 1 : 0, "one request gives one error");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessAsync_OneOfSeveralLinksExists_MakesTheOthers(bool continueOnError)
    {
        // Dataverse refuses the whole request when one of its links exists, so none of the others is made by it.
        var (source, existing, second, third) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var context = LinkContext(source, continueOnError, null, existing, second, third);
        var made = new HashSet<Guid> { existing };
        SetupLinks(request =>
        {
            var targets = request.RelatedEntities.Select(r => r.Id).ToList();
            if (targets.Any(made.Contains)) throw LinkFaults.Exists();
            made.UnionWith(targets);
        });

        var result = await _sut.ProcessAsync(context, CancellationToken.None);

        made.Should().BeEquivalentTo(new[] { existing, second, third });
        result.Success.Should().BeTrue();
        result.SuccessCount.Should().Be(3);
        result.FailureCount.Should().Be(0);
    }

    [Fact]
    public async Task ProcessAsync_OneOfSeveralLinksExistsAndAnotherIsRefused_NamesTheRefusedLink()
    {
        var (source, existing, refused) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var context = LinkContext(source, true, null, existing, refused);
        SetupLinks(request => throw (request.RelatedEntities.Any(r => r.Id == existing)
            ? LinkFaults.Exists() : new InvalidOperationException("Refused by a rule")));

        var result = await _sut.ProcessAsync(context, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.SuccessCount.Should().Be(1);
        result.FailureCount.Should().Be(1);
        var error = result.Errors.Should().ContainSingle().Subject;
        error.RecordId.Should().Be(source);
        error.Message.Should().Contain(refused.ToString()).And.Contain("Refused by a rule").And.NotContain(existing.ToString());
    }

    [Theory]
    [InlineData(1, "The plug-in found a duplicate key in its own table.")]
    [InlineData(2, "The plug-in found a duplicate key in its own table.")]
    [InlineData(1, "Cannot insert duplicate key.")]
    [InlineData(1, "Refused after 0x80040237")]
    public async Task ProcessAsync_PlugInRefusalThatMentionsADuplicateKey_IsAFailure(int links, string text)
    {
        // 0x80040265: a plug-in refused the request. Only the code says whether the link exists.
        var context = LinkContext(Guid.NewGuid(), true, null, Enumerable.Range(0, links).Select(_ => Guid.NewGuid()).ToArray());
        SetupLinks(_ => throw LinkFaults.Fault(unchecked((int)0x80040265), text));

        var result = await _sut.ProcessAsync(context, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.SuccessCount.Should().Be(0);
        result.FailureCount.Should().Be(links);
        result.Errors.Should().ContainSingle().Which.Message.Should().Contain(text);
    }

    [Theory]
    [InlineData("reporter failed")]
    [InlineData("Cannot insert duplicate key")]
    public async Task ProcessAsync_ReporterFailsAfterAnAcceptedLink_KeepsTheLinkAsMade(string text)
    {
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(e => e.Relationship != null && e.SuccessCount > 0 && e.Message != "[M2M] Completed")))
            .Throws(new InvalidOperationException(text));
        var context = LinkContext(Guid.NewGuid(), true, progress.Object, Guid.NewGuid());
        var sent = 0;
        SetupLinks(_ => sent++);

        var result = await _sut.ProcessAsync(context, CancellationToken.None);

        progress.Verify(p => p.Report(It.IsAny<ProgressEventArgs>()), Times.AtLeastOnce);
        sent.Should().Be(1);
        result.Success.Should().BeTrue();
        result.SuccessCount.Should().Be(1);
        result.FailureCount.Should().Be(0);
        result.Errors.Should().BeEmpty();
    }

    private void SetupLinks(Action<AssociateRequest> receive) =>
        _client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r is AssociateRequest)))
            .Returns((OrganizationRequest r) =>
            {
                try { receive((AssociateRequest)r); }
                catch (Exception ex) { return Task.FromException<OrganizationResponse>(ex); }
                return Task.FromResult(new OrganizationResponse());
            });

    private ImportContext LinkContext(Guid source, bool continueOnError, IProgressReporter? progress, params Guid[] targets)
    {
        var ids = new IdMappingCollection();
        ids.AddMapping("account", source, source);
        foreach (var target in targets) ids.AddMapping("contact", target, target);
        var context = CreateContext(new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>
        {
            ["account"] =
            [
                new ManyToManyRelationshipData
                {
                    RelationshipName = "account_contacts", SourceEntityName = "account", SourceId = source,
                    TargetEntityName = "contact", TargetIds = targets.ToList()
                }
            ]
        }, ids, progress);
        context.Options.ContinueOnError = continueOnError;
        return context;
    }

    #region ProcessAsync — basic M2M association

    [Fact]
    public async Task ProcessAsync_AssociatesRecords_ViaIntersectEntity()
    {
        // Arrange
        var sourceOldId = Guid.NewGuid();
        var sourceNewId = Guid.NewGuid();
        var targetOldId = Guid.NewGuid();
        var targetNewId = Guid.NewGuid();

        var idMappings = new IdMappingCollection();
        idMappings.AddMapping("account", sourceOldId, sourceNewId);
        idMappings.AddMapping("contact", targetOldId, targetNewId);

        var m2mData = new ManyToManyRelationshipData
        {
            RelationshipName = "account_contacts",
            SourceEntityName = "account",
            SourceId = sourceOldId,
            TargetEntityName = "contact",
            TargetIds = new List<Guid> { targetOldId }
        };

        var context = CreateContext(
            relationshipData: new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>
            {
                ["account"] = new List<ManyToManyRelationshipData> { m2mData }
            },
            idMappings: idMappings);

        AssociateRequest? capturedRequest = null;
        _client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r is AssociateRequest)))
            .Callback<OrganizationRequest>(req => capturedRequest = req as AssociateRequest)
            .ReturnsAsync(new OrganizationResponse());

        // Act
        var result = await _sut.ProcessAsync(context, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        result.SuccessCount.Should().Be(1);
        capturedRequest.Should().NotBeNull();
        capturedRequest!.Target.LogicalName.Should().Be("account");
        capturedRequest.Target.Id.Should().Be(sourceNewId);
        capturedRequest.RelatedEntities.Should().HaveCount(1);
        capturedRequest.RelatedEntities[0].LogicalName.Should().Be("contact");
        capturedRequest.RelatedEntities[0].Id.Should().Be(targetNewId);
        capturedRequest.Relationship.PrimaryEntityRole.Should().BeNull("only a table linked to itself needs a role");
    }

    [Theory]
    [InlineData("account")]
    [InlineData("Account")]
    public async Task ProcessAsync_LinkBetweenRowsOfOneTable_SendsTheSourceAsReferencing(string targetTable)
    {
        var (source, first, second) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var ids = new IdMappingCollection();
        foreach (var id in new[] { source, first, second }) ids.AddMapping("account", id, id);
        var context = CreateContext(new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>
        {
            ["account"] =
            [
                new ManyToManyRelationshipData
                {
                    RelationshipName = "new_account_account", SourceEntityName = "account", SourceId = source,
                    TargetEntityName = targetTable, TargetIds = [first, second]
                }
            ]
        }, ids);
        var made = new List<Guid>();
        SetupLinks(request =>
        {
            if (request.Relationship.PrimaryEntityRole is null)
                throw new InvalidOperationException("Entity role must be specified for reflexive relationship 'new_account_account'.");
            request.Relationship.PrimaryEntityRole.Should().Be(EntityRole.Referencing);
            request.Target.Id.Should().Be(source);
            made.AddRange(request.RelatedEntities.Select(r => r.Id));
        });

        var result = await _sut.ProcessAsync(context, CancellationToken.None);

        result.Errors.Should().BeEmpty();
        result.Success.Should().BeTrue();
        made.Should().Equal(first, second);
    }

    #endregion

    [Fact]
    public async Task MixedTargets_SendOnlyConfirmedLinksAndAccountForEveryMissingEndpoint()
    {
        var source = Guid.NewGuid();
        var target = Guid.NewGuid();
        var skipped = Guid.NewGuid();
        var context = CreateContext(new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>
        {
            ["account"] = new[] { new ManyToManyRelationshipData
            {
                SourceId = source, SourceEntityName = "account", TargetEntityName = "contact",
                RelationshipName = "account_contact", TargetIds = new List<Guid> { skipped, target, Guid.NewGuid() }
            } }
        });
        context.IdMappings.AddMapping("account", source, source);
        context.IdMappings.AddMapping("contact", target, target);
        context.IdMappings.AddMapping("contact", skipped, skipped);
        context.WrittenRecords = new WrittenRecordSet();
        var success = new PPDS.Dataverse.BulkOperations.BulkOperationResult { SuccessCount = 1 };
        context.WrittenRecords.MarkWritten("account", new[] { new Entity("account", source) }, success);
        context.WrittenRecords.MarkWritten("contact", new[] { new Entity("contact", target) }, success);
        _client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r is AssociateRequest)))
            .ReturnsAsync(new OrganizationResponse());

        var result = await _sut.ProcessAsync(context, CancellationToken.None);

        result.SuccessCount.Should().Be(1);
        result.NotAttemptedCount.Should().Be(2);
        result.FailureCount.Should().Be(0);
        context.Warnings.GetWarnings().Count(w => w.Code == ImportWarningCodes.ReferencesNotSent).Should().Be(2);
        var link = Assert.Single(_client.Invocations.SelectMany(i => i.Arguments).OfType<AssociateRequest>());
        Assert.Single(link.RelatedEntities).Id.Should().Be(target);
    }

    #region ProcessAsync — role entity special case

    [Fact]
    public async Task ProcessAsync_HandlesRoleLookup_ById()
    {
        // Arrange: role target is NOT in ID mappings, so the processor
        // falls back to querying Dataverse for the role by ID
        var sourceOldId = Guid.NewGuid();
        var sourceNewId = Guid.NewGuid();
        var roleId = Guid.NewGuid();

        var idMappings = new IdMappingCollection();
        idMappings.AddMapping("systemuser", sourceOldId, sourceNewId);
        // Intentionally NOT mapping role — forces the LookupRoleByIdAsync path

        var m2mData = new ManyToManyRelationshipData
        {
            RelationshipName = "systemuserroles_association",
            SourceEntityName = "systemuser",
            SourceId = sourceOldId,
            TargetEntityName = "role",
            TargetIds = new List<Guid> { roleId }
        };

        var context = CreateContext(
            relationshipData: new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>
            {
                ["systemuser"] = new List<ManyToManyRelationshipData> { m2mData }
            },
            idMappings: idMappings);

        // Setup: RetrieveMultiple returns a role entity (role exists in target with same ID)
        var roleEntity = new Entity("role", roleId);
        roleEntity["name"] = "System Administrator";
        var entityCollection = new EntityCollection(new List<Entity> { roleEntity });
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<Microsoft.Xrm.Sdk.Query.QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(entityCollection);

        // Setup: Associate succeeds
        _client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r is AssociateRequest)))
            .ReturnsAsync(new OrganizationResponse());

        // Act
        var result = await _sut.ProcessAsync(context, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        result.SuccessCount.Should().Be(1);
        _client.Verify(c => c.RetrieveMultipleAsync(It.IsAny<Microsoft.Xrm.Sdk.Query.QueryBase>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProcessAsync_EmitsWarning_WhenRoleMappingIsSkipped()
    {
        // F4: when a role target cannot be mapped (source/target role IDs differ and
        // no same-ID role exists in target), emit a WarningCollector entry so the
        // caller can detect the silent drop.
        var sourceOldId = Guid.NewGuid();
        var sourceNewId = Guid.NewGuid();
        var unmappedRoleId = Guid.NewGuid();

        var idMappings = new IdMappingCollection();
        idMappings.AddMapping("systemuser", sourceOldId, sourceNewId);
        // Intentionally do NOT map the role.

        var m2mData = new ManyToManyRelationshipData
        {
            RelationshipName = "systemuserroles_association",
            SourceEntityName = "systemuser",
            SourceId = sourceOldId,
            TargetEntityName = "role",
            TargetIds = new List<Guid> { unmappedRoleId }
        };

        var warnings = new WarningCollector();
        var context = CreateContext(
            relationshipData: new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>
            {
                ["systemuser"] = new List<ManyToManyRelationshipData> { m2mData }
            },
            idMappings: idMappings);
        context.Warnings = warnings;
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<Microsoft.Xrm.Sdk.Query.QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection());


        // Act
        await _sut.ProcessAsync(context, CancellationToken.None);

        // Assert — WarningCollector has a RoleMappingSkipped entry keyed to the source entity.
        warnings.GetWarnings().Should().Contain(w =>
            w.Code == ImportWarningCodes.RoleMappingSkipped
            && w.Entity == "systemuser");
    }

    #endregion

    #region ProcessAsync — relationship name resolution

    [Fact]
    public async Task ProcessAsync_ResolveRelationshipName_FromIntersectEntity()
    {
        // Arrange: metadata maps intersect "teamroles" to SchemaName "teamroles_association"
        var sourceOldId = Guid.NewGuid();
        var sourceNewId = Guid.NewGuid();
        var targetOldId = Guid.NewGuid();
        var targetNewId = Guid.NewGuid();

        var idMappings = new IdMappingCollection();
        idMappings.AddMapping("team", sourceOldId, sourceNewId);
        idMappings.AddMapping("role", targetOldId, targetNewId);

        var m2mData = new ManyToManyRelationshipData
        {
            RelationshipName = "teamroles",
            SourceEntityName = "team",
            SourceId = sourceOldId,
            TargetEntityName = "role",
            TargetIds = new List<Guid> { targetOldId }
        };

        var context = CreateContext(
            relationshipData: new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>
            {
                ["team"] = new List<ManyToManyRelationshipData> { m2mData }
            },
            idMappings: idMappings);

        // Setup metadata response with intersect entity → SchemaName mapping
        SetupMetadataResponse("teamroles", "teamroles_association");

        AssociateRequest? capturedRequest = null;
        _client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r is AssociateRequest)))
            .Callback<OrganizationRequest>(req => capturedRequest = req as AssociateRequest)
            .ReturnsAsync(new OrganizationResponse());

        // Act
        var result = await _sut.ProcessAsync(context, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        capturedRequest.Should().NotBeNull();
        capturedRequest!.Relationship.SchemaName.Should().Be("teamroles_association");
    }

    #endregion

    #region ProcessAsync — duplicate association handling

    [Fact]
    public async Task ProcessAsync_DuplicateAssociation_IsIdempotent()
    {
        // Arrange
        var sourceOldId = Guid.NewGuid();
        var sourceNewId = Guid.NewGuid();
        var targetOldId = Guid.NewGuid();
        var targetNewId = Guid.NewGuid();

        var idMappings = new IdMappingCollection();
        idMappings.AddMapping("account", sourceOldId, sourceNewId);
        idMappings.AddMapping("contact", targetOldId, targetNewId);

        var m2mData = new ManyToManyRelationshipData
        {
            RelationshipName = "account_contacts",
            SourceEntityName = "account",
            SourceId = sourceOldId,
            TargetEntityName = "contact",
            TargetIds = new List<Guid> { targetOldId }
        };

        var context = CreateContext(
            relationshipData: new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>
            {
                ["account"] = new List<ManyToManyRelationshipData> { m2mData }
            },
            idMappings: idMappings);

        _client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r is AssociateRequest)))
            .ThrowsAsync(LinkFaults.Exists());

        // Act
        var result = await _sut.ProcessAsync(context, CancellationToken.None);

        // Assert — duplicate is treated as idempotent success
        result.Success.Should().BeTrue();
        result.SuccessCount.Should().Be(1);
        result.FailureCount.Should().Be(0);
    }

    #endregion

    #region ProcessAsync — metadata cache loaded once

    [Fact]
    public async Task ProcessAsync_LoadsMetadataCache_OncePerRun()
    {
        // Arrange: two separate M2M operations
        var sourceOldId1 = Guid.NewGuid();
        var sourceNewId1 = Guid.NewGuid();
        var targetOldId1 = Guid.NewGuid();
        var targetNewId1 = Guid.NewGuid();

        var sourceOldId2 = Guid.NewGuid();
        var sourceNewId2 = Guid.NewGuid();
        var targetOldId2 = Guid.NewGuid();
        var targetNewId2 = Guid.NewGuid();

        var idMappings = new IdMappingCollection();
        idMappings.AddMapping("account", sourceOldId1, sourceNewId1);
        idMappings.AddMapping("contact", targetOldId1, targetNewId1);
        idMappings.AddMapping("team", sourceOldId2, sourceNewId2);
        idMappings.AddMapping("role", targetOldId2, targetNewId2);

        var context = CreateContext(
            relationshipData: new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>
            {
                ["account"] = new List<ManyToManyRelationshipData>
                {
                    new ManyToManyRelationshipData
                    {
                        RelationshipName = "account_contacts",
                        SourceEntityName = "account",
                        SourceId = sourceOldId1,
                        TargetEntityName = "contact",
                        TargetIds = new List<Guid> { targetOldId1 }
                    }
                },
                ["team"] = new List<ManyToManyRelationshipData>
                {
                    new ManyToManyRelationshipData
                    {
                        RelationshipName = "teamroles_association",
                        SourceEntityName = "team",
                        SourceId = sourceOldId2,
                        TargetEntityName = "role",
                        TargetIds = new List<Guid> { targetOldId2 }
                    }
                }
            },
            idMappings: idMappings);

        _client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r is AssociateRequest)))
            .ReturnsAsync(new OrganizationResponse());

        // Act
        await _sut.ProcessAsync(context, CancellationToken.None);

        // Assert: RetrieveAllEntitiesRequest is used for metadata cache — should be called
        // exactly once (during the pre-load in ProcessAsync, before parallel processing)
        _client.Verify(c => c.ExecuteAsync(It.Is<OrganizationRequest>(
            r => r is RetrieveAllEntitiesRequest)), Times.Once);
    }

    #endregion

    #region ProcessAsync — progress reporting

    [Fact]
    public async Task ProcessAsync_ReportsProgress_AtThrottledInterval()
    {
        // Arrange: create enough associations that progress should be reported
        // ProgressReportInterval is 500, so we need >500 target IDs to see throttled behavior.
        // We'll verify that progress IS reported for the final completion report.
        var sourceOldId = Guid.NewGuid();
        var sourceNewId = Guid.NewGuid();

        var idMappings = new IdMappingCollection();
        idMappings.AddMapping("account", sourceOldId, sourceNewId);

        // Create 3 target IDs (small set — will get a final completion report)
        var targetIds = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var oldId = Guid.NewGuid();
            var newId = Guid.NewGuid();
            targetIds.Add(oldId);
            idMappings.AddMapping("contact", oldId, newId);
        }

        var m2mData = new ManyToManyRelationshipData
        {
            RelationshipName = "account_contacts",
            SourceEntityName = "account",
            SourceId = sourceOldId,
            TargetEntityName = "contact",
            TargetIds = targetIds
        };

        var progressReporter = new Mock<IProgressReporter>();
        var progressReports = new List<ProgressEventArgs>();
        progressReporter.Setup(p => p.Report(It.IsAny<ProgressEventArgs>()))
            .Callback<ProgressEventArgs>(args => progressReports.Add(args));

        var context = CreateContext(
            relationshipData: new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>
            {
                ["account"] = new List<ManyToManyRelationshipData> { m2mData }
            },
            idMappings: idMappings,
            progress: progressReporter.Object);

        _client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r is AssociateRequest)))
            .ReturnsAsync(new OrganizationResponse());

        // Act
        await _sut.ProcessAsync(context, CancellationToken.None);

        // Assert: at least the final completion report should be present
        progressReports.Should().NotBeEmpty();
        // The final report has Entity = "M2M" and Message = "[M2M] Completed"
        progressReports.Should().Contain(p =>
            p.Phase == MigrationPhase.ProcessingRelationships &&
            p.Entity == "M2M" &&
            p.Message == "[M2M] Completed");
    }

    #endregion

    #region ProcessAsync — no relationships

    [Fact]
    public async Task ProcessAsync_NoRelationships_ReturnsSkipped()
    {
        // Arrange
        var context = CreateContext(
            relationshipData: new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>());

        // Act
        var result = await _sut.ProcessAsync(context, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        result.RecordsProcessed.Should().Be(0);
    }

    #endregion

    #region Constructor

    [Fact]
    public void Constructor_ThrowsArgumentNullException_WhenConnectionPoolIsNull()
    {
        var act = () => new RelationshipProcessor(null!);

        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("connectionPool");
    }

    #endregion

    #region Helpers

    private ImportContext CreateContext(
        IReadOnlyDictionary<string, IReadOnlyList<ManyToManyRelationshipData>>? relationshipData = null,
        IdMappingCollection? idMappings = null,
        IProgressReporter? progress = null)
    {
        var data = new MigrationData
        {
            RelationshipData = relationshipData ?? new Dictionary<string, IReadOnlyList<ManyToManyRelationshipData>>()
        };

        var plan = new ExecutionPlan();
        var options = new ImportOptions { ContinueOnError = true };
        var fieldMetadata = new FieldMetadataCollection(
            new Dictionary<string, Dictionary<string, FieldValidity>>());

        return new ImportContext(
            data,
            plan,
            options,
            idMappings ?? new IdMappingCollection(),
            fieldMetadata,
            progress);
    }

    private void SetupEmptyMetadataResponse()
    {
        var response = new RetrieveAllEntitiesResponse();
        response.Results["EntityMetadata"] = Array.Empty<EntityMetadata>();

        _client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r is RetrieveAllEntitiesRequest)))
            .ReturnsAsync(response);
    }

    private void SetupMetadataResponse(string intersectEntityName, string schemaName)
    {
        var relationship = new ManyToManyRelationshipMetadata
        {
            SchemaName = schemaName
        };

        // Use reflection to set IntersectEntityName (it has a private setter)
        var intersectProp = typeof(ManyToManyRelationshipMetadata)
            .GetProperty(nameof(ManyToManyRelationshipMetadata.IntersectEntityName));
        intersectProp!.SetValue(relationship, intersectEntityName);

        var entityMetadata = new EntityMetadata();
        var m2mProp = typeof(EntityMetadata)
            .GetProperty(nameof(EntityMetadata.ManyToManyRelationships));
        m2mProp!.SetValue(entityMetadata, new[] { relationship });

        var response = new RetrieveAllEntitiesResponse();
        response.Results["EntityMetadata"] = new[] { entityMetadata };

        _client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r is RetrieveAllEntitiesRequest)))
            .ReturnsAsync(response);
    }

    #endregion
}
