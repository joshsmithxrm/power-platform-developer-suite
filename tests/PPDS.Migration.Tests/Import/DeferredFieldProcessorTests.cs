using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Moq;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Progress;
using PPDS.Migration.Import;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using Xunit;

namespace PPDS.Migration.Tests.Import;

[Trait("Category", "Unit")]
public class DeferredFieldProcessorTests
{
    private readonly Mock<IDataverseConnectionPool> _pool;
    private readonly Mock<IPooledClient> _client;
    private readonly Mock<IBulkOperationExecutor> _bulkExecutor;
    private readonly BulkOperationProber _prober;
    private readonly DeferredFieldProcessor _sut;

    public DeferredFieldProcessorTests()
    {
        _pool = new Mock<IDataverseConnectionPool>();
        _client = new Mock<IPooledClient>();
        _bulkExecutor = new Mock<IBulkOperationExecutor>();
        _prober = new BulkOperationProber(_bulkExecutor.Object);

        _pool.Setup(p => p.GetClientAsync(It.IsAny<Dataverse.Client.DataverseClientOptions?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_client.Object);

        _sut = new DeferredFieldProcessor(_pool.Object, _prober);
    }

    #region ProcessAsync — core deferred update flow

    [Fact]
    public async Task ProcessAsync_UpdatesDeferredFields_WithRemappedIds()
    {
        // Arrange
        var oldAccountId = Guid.NewGuid();
        var newAccountId = Guid.NewGuid();
        var oldParentId = Guid.NewGuid();
        var newParentId = Guid.NewGuid();

        var idMappings = new IdMappingCollection();
        idMappings.AddMapping("account", oldAccountId, newAccountId);
        idMappings.AddMapping("account", oldParentId, newParentId);

        // Source record has a self-referential parentaccountid lookup
        var sourceRecord = new Entity("account", oldAccountId);
        sourceRecord["parentaccountid"] = new EntityReference("account", oldParentId);

        var context = CreateContext(
            deferredFields: new Dictionary<string, IReadOnlyList<string>>
            {
                ["account"] = new List<string> { "parentaccountid" }
            },
            entityData: new Dictionary<string, IReadOnlyList<Entity>>
            {
                ["account"] = new List<Entity> { sourceRecord }
            },
            idMappings: idMappings);

        // Setup: bulk probe succeeds with the update
        _bulkExecutor.Setup(x => x.UpdateMultipleAsync(
                "account",
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> entities, BulkOperationOptions _, DataverseClientOptions? _, IProgress<ProgressSnapshot> _, CancellationToken _) =>
            {
                var list = entities.ToList();
                return new BulkOperationResult
                {
                    SuccessCount = list.Count,
                    FailureCount = 0,
                    Errors = Array.Empty<BulkOperationError>()
                };
            });

        // Act
        var result = await _sut.ProcessAsync(context, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        result.SuccessCount.Should().BeGreaterThan(0);

        // Verify UpdateMultipleAsync was called (bulk path via prober)
        _bulkExecutor.Verify(x => x.UpdateMultipleAsync(
            "account",
            It.IsAny<IEnumerable<Entity>>(),
            It.IsAny<BulkOperationOptions>(),
            It.IsAny<DataverseClientOptions>(),
            It.IsAny<IProgress<ProgressSnapshot>>(),
            It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    #endregion

    #region ProcessAsync — bulk path

    [Fact]
    public async Task ProcessAsync_UsesBulkUpdate_WhenSupported()
    {
        // Arrange
        var records = new List<Entity>();
        var idMappings = new IdMappingCollection();

        for (var i = 0; i < 5; i++)
        {
            var oldId = Guid.NewGuid();
            var newId = Guid.NewGuid();
            var oldRefId = Guid.NewGuid();
            var newRefId = Guid.NewGuid();

            idMappings.AddMapping("account", oldId, newId);
            idMappings.AddMapping("account", oldRefId, newRefId);

            var record = new Entity("account", oldId);
            record["parentaccountid"] = new EntityReference("account", oldRefId);
            records.Add(record);
        }

        var context = CreateContext(
            deferredFields: new Dictionary<string, IReadOnlyList<string>>
            {
                ["account"] = new List<string> { "parentaccountid" }
            },
            entityData: new Dictionary<string, IReadOnlyList<Entity>>
            {
                ["account"] = records
            },
            idMappings: idMappings);

        // Capture all entities passed to UpdateMultipleAsync regardless of batching strategy
        var allUpdatedEntities = new List<Entity>();
        _bulkExecutor.Setup(x => x.UpdateMultipleAsync(
                "account",
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> entities, BulkOperationOptions _, DataverseClientOptions? _, IProgress<ProgressSnapshot> _, CancellationToken _) =>
            {
                var batch = entities.ToList();
                allUpdatedEntities.AddRange(batch);
                return new BulkOperationResult
                {
                    SuccessCount = batch.Count,
                    FailureCount = 0,
                    Errors = Array.Empty<BulkOperationError>()
                };
            });

        // Act
        var result = await _sut.ProcessAsync(context, CancellationToken.None);

        // Assert — verify outcome (all 5 records updated) not call count
        result.Success.Should().BeTrue();
        result.SuccessCount.Should().Be(5);
        result.FailureCount.Should().Be(0);
        allUpdatedEntities.Should().HaveCount(5, "all 5 deferred field records should be updated via bulk path");

        // Verify bulk path was used (at least once — don't prescribe exact batching)
        _bulkExecutor.Verify(x => x.UpdateMultipleAsync(
            "account",
            It.IsAny<IEnumerable<Entity>>(),
            It.IsAny<BulkOperationOptions>(),
            It.IsAny<DataverseClientOptions>(),
            It.IsAny<IProgress<ProgressSnapshot>>(),
            It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    #endregion

    #region ProcessAsync — fallback to individual

    [Fact]
    public async Task ProcessAsync_FallsBackToIndividual_WhenBulkFails()
    {
        // Arrange
        var oldId = Guid.NewGuid();
        var newId = Guid.NewGuid();
        var oldRefId = Guid.NewGuid();
        var newRefId = Guid.NewGuid();

        var idMappings = new IdMappingCollection();
        idMappings.AddMapping("team", oldId, newId);
        idMappings.AddMapping("team", oldRefId, newRefId);

        var record = new Entity("team", oldId);
        record["parentteamid"] = new EntityReference("team", oldRefId);

        var context = CreateContext(
            deferredFields: new Dictionary<string, IReadOnlyList<string>>
            {
                ["team"] = new List<string> { "parentteamid" }
            },
            entityData: new Dictionary<string, IReadOnlyList<Entity>>
            {
                ["team"] = new List<Entity> { record }
            },
            idMappings: idMappings);

        // Probe fails — bulk not supported for this entity
        _bulkExecutor.Setup(x => x.UpdateMultipleAsync(
                "team",
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkOperationResult
            {
                SuccessCount = 0,
                FailureCount = 1,
                Errors = new List<BulkOperationError>
                {
                    new BulkOperationError
                    {
                        Index = 0,
                        ErrorCode = -1,
                        Message = "UpdateMultiple is not enabled on the entity team"
                    }
                }
            });

        // Fallback: individual ExecuteAsync calls succeed
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>()))
            .ReturnsAsync(new OrganizationResponse());

        // Act
        var result = await _sut.ProcessAsync(context, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        result.SuccessCount.Should().Be(1);
        result.FailureCount.Should().Be(0);

        // Verify individual update was used after bulk failed
        _client.Verify(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>()), Times.Once);
    }

    [Fact]
    public async Task ProcessAsync_IndividualFallback_AcquiresClientPerUpdate()
    {
        // E5: ExecuteIndividualUpdatesAsync must acquire a pooled client per
        // update call, not hold a single client across N sequential updates.
        // CLAUDE.md NEVER: "Hold single pooled client for multiple queries."
        var idMappings = new IdMappingCollection();
        var records = new List<Entity>();

        for (var i = 0; i < 3; i++)
        {
            var oldId = Guid.NewGuid();
            var newId = Guid.NewGuid();
            var oldRefId = Guid.NewGuid();
            var newRefId = Guid.NewGuid();

            idMappings.AddMapping("team", oldId, newId);
            idMappings.AddMapping("team", oldRefId, newRefId);

            var record = new Entity("team", oldId);
            record["parentteamid"] = new EntityReference("team", oldRefId);
            records.Add(record);
        }

        var context = CreateContext(
            deferredFields: new Dictionary<string, IReadOnlyList<string>>
            {
                ["team"] = new List<string> { "parentteamid" }
            },
            entityData: new Dictionary<string, IReadOnlyList<Entity>>
            {
                ["team"] = records
            },
            idMappings: idMappings);

        // Force individual fallback by returning failure from bulk path.
        _bulkExecutor.Setup(x => x.UpdateMultipleAsync(
                "team",
                It.IsAny<IEnumerable<Entity>>(),
                It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(),
                It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkOperationResult
            {
                SuccessCount = 0,
                FailureCount = 1,
                Errors = new List<BulkOperationError>
                {
                    new BulkOperationError
                    {
                        Index = 0,
                        ErrorCode = -1,
                        Message = "UpdateMultiple is not enabled on the entity team"
                    }
                }
            });

        // Track GetClientAsync acquisitions separately from ExecuteAsync calls.
        var getClientCallCount = 0;
        _pool.Reset();
        _pool.Setup(p => p.GetClientAsync(
                It.IsAny<DataverseClientOptions?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                Interlocked.Increment(ref getClientCallCount);
                return _client.Object;
            });

        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>()))
            .ReturnsAsync(new OrganizationResponse());
        _client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);

        // Act
        var result = await _sut.ProcessAsync(context, CancellationToken.None);

        // Assert — 3 updates, 3 client acquisitions (one per update).
        result.Success.Should().BeTrue();
        result.SuccessCount.Should().Be(3);
        _client.Verify(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>()), Times.Exactly(3));
        getClientCallCount.Should().Be(3,
            "E5: individual deferred-field updates must acquire the pooled client per update");
    }

    #endregion

    #region ProcessAsync — strict individual stops marked for the importer (#2218)

    [Fact]
    public async Task ProcessAsync_StrictReleaseFailureAfterConfirmedUpdate_StopsWithItAndMarksACleanupStop()
    {
        var context = CreateFallbackContext(2, continueOnError: false, out var tally);
        var releaseFailure = new InvalidOperationException("release failed");
        var released = 0;
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>()))
            .ReturnsAsync(new OrganizationResponse());
        _client.Setup(c => c.DisposeAsync())
            .Returns(() => ++released == 1 ? ValueTask.FromException(releaseFailure) : ValueTask.CompletedTask);

        var thrown = await Record.ExceptionAsync(() => _sut.ProcessAsync(context, CancellationToken.None));

        // The same exception stops the phase before the next update; the confirmed update is kept, nothing rejected.
        thrown.Should().BeSameAs(releaseFailure);
        released.Should().Be(1);
        _client.Verify(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>()), Times.Once);
        VerifyAcquired(Times.Once());
        tally.IsMarkedStop(releaseFailure).Should().BeTrue();
        tally.IsCleanupStop(releaseFailure).Should().BeTrue();
        // Identity, not type or message.
        tally.IsMarkedStop(new InvalidOperationException("release failed")).Should().BeFalse();
        var snapshot = tally.Snapshot();
        snapshot.SuccessCount.Should().Be(1);
        snapshot.FailureCount.Should().Be(0);
        snapshot.Errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ProcessAsync_RejectionThenReleaseFault_StrictThrowsTheRejection_MarksOnlyAnInterruptedRelease(
        bool continueOnError, bool releaseInterrupted)
    {
        var context = CreateFallbackContext(3, continueOnError, out var tally);
        var rejection = new InvalidOperationException("update rejected");
        Exception releaseFault = releaseInterrupted
            ? new OperationCanceledException()
            : new InvalidOperationException("release failed");
        var (executed, released) = (0, 0);
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>()))
            .Returns(() => ++executed == 2
                ? Task.FromException<OrganizationResponse>(rejection)
                : Task.FromResult(new OrganizationResponse()));
        _client.Setup(c => c.DisposeAsync())
            .Returns(() => ++released == 2 ? ValueTask.FromException(releaseFault) : ValueTask.CompletedTask);

        var thrown = await Record.ExceptionAsync(() => _sut.ProcessAsync(context, CancellationToken.None));

        var stopped = !continueOnError || releaseInterrupted;
        if (!continueOnError)
            thrown.Should().BeSameAs(rejection, "a strict rejection is the primary outcome");
        else if (releaseInterrupted)
            thrown.Should().BeSameAs(releaseFault, "with ContinueOnError an interruption still stops the phase");
        else
            thrown.Should().BeNull();

        // Stopped exactly once: no further client is acquired, and each acquired client is released once.
        executed.Should().Be(stopped ? 2 : 3);
        released.Should().Be(executed);
        VerifyAcquired(Times.Exactly(executed));

        // Only a strict rejection whose release was interrupted is marked, and never as a cleanup diagnostic.
        tally.IsMarkedStop(rejection).Should().Be(!continueOnError && releaseInterrupted);
        tally.IsCleanupStop(rejection).Should().BeFalse();
        tally.IsMarkedStop(releaseFault).Should().BeFalse();
        var snapshot = tally.Snapshot();
        snapshot.SuccessCount.Should().Be(stopped ? 1 : 2);
        snapshot.FailureCount.Should().Be(1);
        // A strict stop carries the rejection itself. Otherwise the row names the record and the reason.
        if (continueOnError)
            snapshot.Errors.Should().ContainSingle(e => e.RecordId == context.Data.EntityData["team"][1].Id)
                .Which.Message.Should().EndWith("update rejected");
        else
            snapshot.Errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task FallbackWithoutAnswer_PreservesSourceIdentityWithoutReplay(bool continueOnError, bool dropped)
    {
        Exception lost = dropped
            ? new System.ServiceModel.CommunicationException("Connection lost", new System.Net.Http.HttpRequestException(
                "Transport interrupted", new System.Net.Http.HttpIOException(System.Net.Http.HttpRequestError.ResponseEnded)))
            : new TimeoutException();
        var context = CreateFallbackContext(3, continueOnError, out var tally);
        _client.SetupSequence(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>()))
            .ReturnsAsync(new OrganizationResponse())
            .ThrowsAsync(lost)
            .ReturnsAsync(new OrganizationResponse());
        _client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var phase = await _sut.ProcessAsync(context, CancellationToken.None);

        phase.Success.Should().BeFalse();
        phase.SuccessCount.Should().Be(continueOnError ? 2 : 1);
        phase.FailureCount.Should().Be(0);
        phase.NotAttemptedCount.Should().Be(continueOnError ? 0 : 1);
        phase.UnconfirmedCount.Should().Be(1);
        phase.RecordsProcessed.Should().Be(continueOnError ? 3 : 2);
        var row = Assert.Single(phase.Errors);
        row.IsUnconfirmed.Should().BeTrue();
        row.Phase.Should().Be(MigrationPhase.ProcessingDeferredFields);
        row.RecordId.Should().Be(context.Data.EntityData["team"][1].Id);
        Assert.Same(row, Assert.Single(tally.Snapshot().Errors));
        _client.Verify(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>()), Times.Exactly(phase.RecordsProcessed));
        _client.Verify(c => c.DisposeAsync(), Times.Exactly(phase.RecordsProcessed));
    }

    [Fact]
    public async Task DeferredRemainder_UnconfirmedIndexFollowsProbeAndExcludesUnsentTail()
    {
        var context = CreateFallbackContext(3, false, out var tally, forceFallback: false);
        _bulkExecutor.SetupSequence(x => x.UpdateMultipleAsync("team",
                It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkOperationResult { SuccessCount = 1 })
            .ReturnsAsync(new BulkOperationResult
            {
                FailureCount = 1,
                NotAttemptedCount = 1,
                Errors = new[] { new BulkOperationError { Index = 0, IsUnconfirmed = true } }
            });

        var phase = await _sut.ProcessAsync(context, CancellationToken.None);

        phase.Success.Should().BeFalse();
        phase.SuccessCount.Should().Be(1);
        phase.FailureCount.Should().Be(0);
        phase.UnconfirmedCount.Should().Be(1);
        phase.NotAttemptedCount.Should().Be(1);
        phase.RecordsProcessed.Should().Be(2);
        Assert.Single(phase.Errors).RecordId.Should().Be(context.Data.EntityData["team"][1].Id);
        tally.Snapshot().UnconfirmedCount.Should().Be(1);
        VerifyAcquired(Times.Never());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeferredRemainder_InterruptedAfterPartialBatch_PreservesProbeAndSettledRows(bool cancelled)
    {
        var context = CreateFallbackContext(4, false, out var tally, forceFallback: false);
        Exception stop = cancelled ? new OperationCanceledException() : new InvalidOperationException("acquire failed");
        var calls = 0;
        _bulkExecutor.Setup(x => x.UpdateMultipleAsync("team",
                It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, IEnumerable<Entity> records, BulkOperationOptions? options,
                DataverseClientOptions? client, IProgress<ProgressSnapshot>? progress, CancellationToken token) =>
            {
                if (++calls == 1)
                    return Task.FromResult(new BulkOperationResult { SuccessCount = 1 });

                Assert.IsAssignableFrom<IProgress<BulkOperationResult>>(progress).Report(new BulkOperationResult
                {
                    SuccessCount = 1,
                    FailureCount = 1,
                    Errors = new[] { new BulkOperationError { Index = 1, IsUnconfirmed = true } }
                });
                return Task.FromException<BulkOperationResult>(stop);
            });

        var thrown = await Record.ExceptionAsync(() => _sut.ProcessAsync(context, CancellationToken.None));

        thrown.Should().BeSameAs(stop);
        calls.Should().Be(2);
        tally.IsCleanupStop(stop).Should().Be(!cancelled);
        var phase = tally.Snapshot();
        phase.SuccessCount.Should().Be(2);
        phase.FailureCount.Should().Be(0);
        phase.UnconfirmedCount.Should().Be(1);
        Assert.Single(phase.Errors).RecordId.Should().Be(context.Data.EntityData["team"][2].Id);
        VerifyAcquired(Times.Never());
    }

    // Force individual updates unless testing probe/remainder accounting.
    private ImportContext CreateFallbackContext(int count, bool continueOnError, out DeferredTally tally,
        bool forceFallback = true)
    {
        var idMappings = new IdMappingCollection();
        var records = new List<Entity>();
        for (var i = 0; i < count; i++)
        {
            var oldId = Guid.NewGuid();
            var oldRefId = Guid.NewGuid();
            idMappings.AddMapping("team", oldId, Guid.NewGuid());
            idMappings.AddMapping("team", oldRefId, Guid.NewGuid());
            records.Add(new Entity("team", oldId) { ["parentteamid"] = new EntityReference("team", oldRefId) });
        }

        if (forceFallback) _prober.MarkBulkNotSupported("team");
        var context = CreateContext(
            deferredFields: new Dictionary<string, IReadOnlyList<string>>
            {
                ["team"] = new List<string> { "parentteamid" }
            },
            entityData: new Dictionary<string, IReadOnlyList<Entity>>
            {
                ["team"] = records
            },
            idMappings: idMappings,
            continueOnError: continueOnError);
        tally = new DeferredTally();
        context.DeferredOutcomes = tally;
        return context;
    }

    private void VerifyAcquired(Times times) =>
        _pool.Verify(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), times);

    #endregion

    [Fact]
    public async Task RequiredDeferredReference_CannotBeOmittedByOptionalSkip()
    {
        var id = Guid.NewGuid();
        var mappings = new IdMappingCollection();
        mappings.AddMapping("account", id, id);
        var row = new Entity("account", id) { ["parentaccountid"] = new EntityReference("account", Guid.NewGuid()) };
        var context = CreateContext(
            new Dictionary<string, IReadOnlyList<string>> { ["account"] = new[] { "parentaccountid" } },
            new Dictionary<string, IReadOnlyList<Entity>> { ["account"] = new[] { row } }, mappings);
        context.Options.SkipUnresolvedLookups = true;
        context.Data.Schema.Entities = new[]
        {
            new EntitySchema
            {
                LogicalName = "account",
                Fields = new[] { new FieldSchema { LogicalName = "ParentAccountId", IsRequired = true } }
            }
        };

        var result = await _sut.ProcessAsync(context, CancellationToken.None);

        result.FailureCount.Should().Be(1);
        var error = Assert.Single(result.Errors);
        error.RecordId.Should().Be(id);
        error.Message.Should().Contain("required lookup").And.NotContain("--skip-unresolved-lookups");
        context.Warnings.GetWarnings().Should().BeEmpty();
        _bulkExecutor.Invocations.Should().BeEmpty();
        VerifyAcquired(Times.Never());
    }

    #region ProcessAsync — empty deferred fields

    [Fact]
    public async Task ProcessAsync_EmptyDeferredFields_NoOps()
    {
        // Arrange: plan has zero deferred fields
        var context = CreateContext(
            deferredFields: new Dictionary<string, IReadOnlyList<string>>());

        // Act
        var result = await _sut.ProcessAsync(context, CancellationToken.None);

        // Assert — returns skipped result, no Dataverse calls
        result.Success.Should().BeTrue();
        result.RecordsProcessed.Should().Be(0);

        _pool.Verify(p => p.GetClientAsync(
            It.IsAny<Dataverse.Client.DataverseClientOptions?>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    #endregion

    #region Constructor

    [Fact]
    public void Constructor_ThrowsArgumentNullException_WhenConnectionPoolIsNull()
    {
        var act = () => new DeferredFieldProcessor(null!, _prober);

        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("connectionPool");
    }

    [Fact]
    public void Constructor_ThrowsArgumentNullException_WhenProberIsNull()
    {
        var act = () => new DeferredFieldProcessor(_pool.Object, null!);

        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("prober");
    }

    #endregion

    #region Helpers

    private ImportContext CreateContext(
        IReadOnlyDictionary<string, IReadOnlyList<string>>? deferredFields = null,
        IReadOnlyDictionary<string, IReadOnlyList<Entity>>? entityData = null,
        IdMappingCollection? idMappings = null,
        IProgressReporter? progress = null,
        bool continueOnError = true)
    {
        var data = new MigrationData
        {
            EntityData = entityData ?? new Dictionary<string, IReadOnlyList<Entity>>()
        };

        var plan = new ExecutionPlan
        {
            DeferredFields = deferredFields ?? new Dictionary<string, IReadOnlyList<string>>()
        };

        var options = new ImportOptions { ContinueOnError = continueOnError };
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

    #endregion
}
