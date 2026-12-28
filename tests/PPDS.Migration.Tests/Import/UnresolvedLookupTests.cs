using System.Text.Json;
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
using PPDS.Migration.Tests.Analysis;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Migration.Tests.Import;

/// <summary>
/// ImportOptions.SkipUnresolvedLookups (#1709): an unresolved lookup fails the record by default;
/// with the option set it is left unset and listed. The tests capture what is sent to the fake
/// bulk executor in each phase.
/// </summary>
[Trait("Category", "Unit")]
[Collection("Migration console output")]
public class UnresolvedLookupTests
{
    private const string UnresolvedLookupSkippedCode = "UNRESOLVED_LOOKUP_SKIPPED";

    private readonly Mock<IDataverseConnectionPool> _pool = new();
    private readonly Mock<IBulkOperationExecutor> _bulkExecutor = new();
    private readonly Mock<ISchemaValidator> _schemaValidator = new();
    private readonly List<Entity> _phase1Writes = new();
    private readonly List<Entity> _deferredWrites = new();
    private readonly Mock<IPluginStepManager> _plugins = new();
    private readonly TieredImporter _sut;
    private Action<string>? _beforeFirstWrite;

    // Source data: A -> B (both accounts), B -> X (X is a lead whose write gets no usable answer), C has no parent.
    // A lookup to X stays unresolved: this import tried to write X and cannot confirm it.
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _c = Guid.NewGuid();
    private readonly Guid _missing = Guid.NewGuid();

    public UnresolvedLookupTests()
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
            {
                var batch = entities.ToList();
                if (batch[0].LogicalName == "lead") return NoUsableAnswer();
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
            prober, pluginStepManager: _plugins.Object);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReportInterruption_PreservesSettledDeferredUpdates(bool interrupt)
    {
        var dir = Directory.CreateTempSubdirectory("ppds-deferred-report-");
        try
        {
            using var output = new ImportOutputManager(Path.Combine(dir.FullName, "run"), (writer, line) =>
            {
                if (interrupt && line.Contains("Starting M2M", StringComparison.Ordinal))
                    throw new IOException("interrupted");
                writer.WriteLine(line);
            });
            var result = await _sut.ImportAsync(CreateSelfReferencingData(), CreatePlan(), new ImportOptions
            {
                ContinueOnError = true,
                SkipUnresolvedLookups = true,
                OutputManager = output,
                ErrorCallback = output.LogError
            });

            Assert.False(result.Success, "the lead's write is unconfirmed");
            Assert.Equal(1, result.RecordsUnconfirmed);
            Assert.Equal(3, result.RecordsImported);
            Assert.Equal(_a, Assert.Single(_deferredWrites).Id);
            Assert.Equal(1, result.RecordsUpdated);
            Assert.Equal(1, result.UnresolvedLookupsSkipped);
            Assert.Equal(interrupt, result.Warnings.Any(w => w.Code == "REPORT_INCOMPLETE"));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task ReportInterruption_FailedLookupLogDeliversPartialOutcome(bool continueOnError, int updated)
    {
        var dir = Directory.CreateTempSubdirectory("ppds-lookup-error-");
        try
        {
            using var output = new ImportOutputManager(Path.Combine(dir.FullName, "run"), (writer, line) =>
            {
                if (line.StartsWith("{", StringComparison.Ordinal))
                    throw new IOException("interrupted");
                writer.WriteLine(line);
            });
            var captured = new List<ImportResult>();
            var progress = new Mock<IProgressReporter>();
            progress.As<IProgress<ImportResult>>().Setup(p => p.Report(It.IsAny<ImportResult>()))
                .Callback<ImportResult>(captured.Add);
            var options = new ImportOptions
            {
                ContinueOnError = continueOnError,
                OutputManager = output,
                ErrorCallback = output.LogError
            };

            await Assert.ThrowsAnyAsync<IOException>(() =>
                _sut.ImportAsync(CreateSelfReferencingData(), CreatePlan(), options, progress.Object));

            var result = Assert.Single(captured);
            Assert.False(result.Success);
            Assert.Equal(3, result.RecordsImported);
            Assert.Equal(updated, _deferredWrites.Count);
            Assert.Equal(updated, result.RecordsUpdated);
            Assert.Equal(1, result.UnresolvedLookupFailures);
            Assert.Single(result.Warnings, w => w.Code == "REPORT_INCOMPLETE");
            Assert.False(File.Exists(output.SummaryPath));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void SkipUnresolvedLookups_DefaultsToFalse()
    {
        new ImportOptions().SkipUnresolvedLookups.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedReport_PreservesKnownUnresolvedLookups(bool secondFailure)
    {
        var data = CreateSelfReferencingData();
        if (secondFailure)
            data.EntityData["account"].Single(record => record.Id == _c)["parentaccountid"] =
                new EntityReference("lead", _missing);
        var result = await _sut.ImportAsync(data, CreatePlan(),
            new ImportOptions
            {
                RespectDisablePluginsSetting = false,
                ContinueOnError = true,
                ErrorCallback = error =>
                {
                    if (error.Phase == MigrationPhase.ProcessingDeferredFields)
                        throw new IOException("Could not log the deferred lookup");
                }
            });

        Assert.False(result.Success);
        Assert.Equal(3, result.RecordsImported);
        var expected = secondFailure ? new[] { _b, _c } : new[] { _b };
        var actual = result.Errors.Where(e => e.Phase == MigrationPhase.ProcessingDeferredFields)
            .Select(e => e.RecordId).ToList();
        Assert.Equal(expected.Length, result.UnresolvedLookupFailures);
        Assert.Equal(expected.Length, actual.Count);
        Assert.All(expected, id => Assert.Contains(id, actual));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task BrokenErrorWriter_RetainsOriginalFailureAndResult(
        bool continueOnError, bool failOnlyOnTerminalError)
    {
        var data = CreateSelfReferencingData();
        data.EntityData["account"].Single(record => record.Id == _c)["parentaccountid"] =
            new EntityReference("lead", _missing);
        var progress = new Mock<IProgressReporter>();
        ImportResult? captured = null;
        progress.As<IProgress<ImportResult>>().Setup(p => p.Report(It.IsAny<ImportResult>()))
            .Callback<ImportResult>(result => captured = result);
        var writerFailure = new IOException("Error stream unavailable");
        var options = new ImportOptions
        {
            ContinueOnError = continueOnError,
            ErrorCallback = error =>
            {
                if (!failOnlyOnTerminalError || error.Phase == MigrationPhase.Importing)
                    throw writerFailure;
            }
        };

        var thrown = await Assert.ThrowsAsync<IOException>(() =>
            _sut.ImportAsync(data, CreatePlan(), options, progress.Object));

        Assert.Same(writerFailure, thrown);
        Assert.Empty(_plugins.Invocations);
        Assert.Equal(continueOnError ? 1 : 0, _deferredWrites.Count);
        Assert.NotNull(captured);
        Assert.False(captured.Success);
        Assert.Equal(3, captured.RecordsImported);
        Assert.Equal(2, captured.UnresolvedLookupFailures);
        captured.Errors.Where(e => e.Phase == MigrationPhase.ProcessingDeferredFields)
            .Select(e => e.RecordId).Should().BeEquivalentTo(new[] { _b, _c });
        var stop = Assert.Single(captured.Errors, e => e.Phase == MigrationPhase.Importing);
        Assert.Contains(continueOnError ? writerFailure.Message : "Import stopped", stop.Message);
        progress.Verify(p => p.Error(It.Is<Exception>(ex => ex.Message == stop.Message), "Import failed"), Times.Once);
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

        result.Success.Should().BeFalse("an unresolved lookup is an error by default, so the CLI exits 2");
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

        result.Success.Should().BeFalse("the lead's own write is unconfirmed, whatever the option");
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
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Summary_CountsAffectedRowsButKeepsTheStopDiagnostic(bool continueOnError, bool earlierFailure)
    {
        if (earlierFailure) FailEntityPhaseWriteOf(_c);
        // The row with the unresolved lookup was written, so it is incomplete. Only the earlier one failed.
        var failedRows = earlierFailure ? 1 : 0;
        // An import that already stopped at the earlier failure reports the waiting row without a second stop.
        var stops = continueOnError || earlierFailure ? 0 : 1;
        var loggedLines = failedRows + 1 + stops;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "run");
            using (var output = new ImportOutputManager(path))
            {
                var result = await _sut.ImportAsync(CreateSelfReferencingData(), CreatePlan(),
                    new ImportOptions
                    {
                        RespectDisablePluginsSetting = false,
                        ContinueOnError = continueOnError,
                        OutputManager = output,
                        ErrorCallback = output.LogError
                    });

                Assert.Equal(1, result.UnresolvedLookupFailures);
                Assert.Equal(earlierFailure ? 2 : 3, result.RecordsImported);
                await output.WriteSummaryAsync(result, null, null);
                Assert.Equal(loggedLines, output.ErrorCount);
            }

            var lines = File.ReadAllLines(path + ".errors.jsonl");
            Assert.Equal(loggedLines, lines.Length);
            Assert.Contains(lines, line => line.Contains(_b.ToString()));
            if (earlierFailure) Assert.Contains(lines, line => line.Contains(_c.ToString()));
            Assert.Equal(stops, lines.Count(line => line.Contains(UnresolvedLookupException.ErrorPattern)));

            using var summary = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path + ".summary.json"));
            Assert.Equal(failedRows, summary.RootElement.GetProperty("recordsFailed").GetInt32());
            Assert.Equal(1, summary.RootElement.GetProperty("recordsIncomplete").GetInt32());
            // Without ContinueOnError an earlier failure means that the lead table is not started.
            var leadRow = earlierFailure && !continueOnError ? "Not attempted: 1" : "Unconfirmed: 1 (verify before retrying)";
            Assert.EndsWith($"Failed: {failedRows}, Incomplete: 1, {leadRow}", File.ReadLines(path + ".progress.log").Last());
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Default_WithoutContinueOnError_StopErrorIsNotClassifiedAsDuplicate()
    {
        // The stop message names the steps it skipped, "duplicate rule publication" among them; the
        // error report must not read that as a duplicate record.
        var dir = Path.Combine(Path.GetTempPath(), $"UnresolvedLookupTests_{Guid.NewGuid()}");
        try
        {
            ImportResult result;
            using (var output = new ImportOutputManager(Path.Combine(dir, "run")))
            {
                result = await _sut.ImportAsync(CreateSelfReferencingData(), CreatePlan(),
                    new ImportOptions
                    {
                        RespectDisablePluginsSetting = false,
                        ContinueOnError = false,
                        ErrorCallback = output.LogError
                    });
            }

            var reportPath = Path.Combine(dir, "report.json");
            await ErrorReportWriter.WriteAsync(reportPath, result, null, null);

            using var report = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(reportPath));
            var stop = report.RootElement.GetProperty("errors").EnumerateArray()
                .Single(e => e.GetProperty("message").GetString()!.StartsWith("Import stopped"));
            stop.GetProperty("pattern").GetString().Should().Be("UNRESOLVED_LOOKUP");
            report.RootElement.GetProperty("summary").GetProperty("errorPatterns")
                .TryGetProperty("DUPLICATE_RECORD", out _).Should().BeFalse();

            var stopLine = File.ReadAllLines(Path.Combine(dir, "run.errors.jsonl"))
                .Single(l => l.Contains("Import stopped"));
            System.Text.Json.JsonDocument.Parse(stopLine).RootElement.GetProperty("pattern").GetString()
                .Should().Be("UNRESOLVED_LOOKUP");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task EntityPhase_RejectedTarget_OnlyExplicitOptionalSkipCanOmitTheField(bool skip, bool required)
    {
        FailEntityPhaseWriteOf(_missing);
        var contactId = Guid.NewGuid();
        var data = new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities = new List<EntitySchema>
                {
                    new() { LogicalName = "account" },
                    new()
                    {
                        LogicalName = "contact", PrimaryIdField = "contactid",
                        Fields = new[] { new FieldSchema { LogicalName = "parentcustomerid", IsRequired = required } }
                    }
                }
            },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>
            {
                ["account"] = new[] { new Entity("account", _missing) },
                ["contact"] = new List<Entity>
                {
                    new("contact", contactId)
                    {
                        ["lastname"] = "Retained",
                        ["parentcustomerid"] = new EntityReference("account", _missing)
                    }
                }
            }
        };
        var plan = new ExecutionPlan
        {
            Tiers = new List<ImportTier> { new() { TierNumber = 0, Entities = new[] { "account" } }, new() { TierNumber = 1, Entities = new[] { "contact" } } },
            DeferredFields = new Dictionary<string, IReadOnlyList<string>>()
        };

        var result = await _sut.ImportAsync(data, plan,
            new ImportOptions { RespectDisablePluginsSetting = false, SkipUnresolvedLookups = skip });

        if (skip && !required)
        {
            var sent = _phase1Writes.Should().ContainSingle().Subject;
            sent.Id.Should().Be(contactId);
            sent.Contains("parentcustomerid").Should().BeFalse("the field must be omitted, not cleared");
            sent.GetAttributeValue<string>("lastname").Should().Be("Retained");
            result.Success.Should().BeFalse("the referenced row was rejected");
            result.UnresolvedLookupsSkipped.Should().Be(1);
            result.Warnings.Should().ContainSingle(w => w.Code == UnresolvedLookupSkippedCode)
                .Subject.Message.Should().Contain("parentcustomerid");
        }
        else
        {
            _phase1Writes.Should().BeEmpty();
            result.Success.Should().BeFalse();
            result.Errors.Should().ContainSingle(e => e.RecordId == contactId)
                .Subject.Message.Should().Contain("parentcustomerid");
            result.Warnings.Should().NotContain(w => w.Code == UnresolvedLookupSkippedCode);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task EntityPhase_RejectedTarget_ReportsRejectedAndUnsentRows(bool impersonate, bool continueOnError)
    {
        FailEntityPhaseWriteOf(_missing);
        var rejectedOwner = Guid.NewGuid();
        var lastOwner = Guid.NewGuid();
        var targetOwner = Guid.NewGuid();
        var data = new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities = new[] { new EntitySchema { LogicalName = "team" }, new EntitySchema { LogicalName = "account", PrimaryIdField = "accountid" } }
            },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>
            {
                ["team"] = new[] { new Entity("team", _missing) },
                ["account"] = new Entity[]
                {
                    new("account", _a) { ["name"] = "First" },
                    new("account", _b)
                    {
                        ["ownerid"] = new EntityReference("systemuser", rejectedOwner),
                        ["new_teamid"] = new EntityReference("team", _missing)
                    },
                    new("account", _c)
                    {
                        ["name"] = "Last", ["ownerid"] = new EntityReference("systemuser", lastOwner)
                    }
                }
            }
        };
        // Without ContinueOnError a table in a later tier would not start at all after the rejected team. A table that is
        // being written at the same time has started: it prepares its rows here once the rejection is known.
        var together = !continueOnError;
        using var accountStarted = new ManualResetEventSlim();
        using var teamRejected = new ManualResetEventSlim();
        if (together)
        {
            _beforeFirstWrite = table =>
            {
                if (table == "team") accountStarted.Wait(TimeSpan.FromMinutes(5)).Should().BeTrue();
            };
            _schemaValidator
                .Setup(v => v.ShouldIncludeField(
                    "name", It.IsAny<ImportMode>(),
                    It.IsAny<IReadOnlyDictionary<string, FieldValidity>?>(), out It.Ref<string?>.IsAny))
                .Returns(() =>
                {
                    accountStarted.Set();
                    return teamRejected.Wait(TimeSpan.FromMinutes(5));
                });
        }

        var plan = new ExecutionPlan
        {
            Tiers = together
                ? new List<ImportTier> { new() { TierNumber = 0, Entities = new[] { "team", "account" } } }
                : new List<ImportTier> { new() { TierNumber = 0, Entities = new[] { "team" } }, new() { TierNumber = 1, Entities = new[] { "account" } } },
            DeferredFields = new Dictionary<string, IReadOnlyList<string>>()
        };

        var options = new ImportOptions
        {
            ContinueOnError = continueOnError,
            ImpersonateOwners = impersonate,
            UserMappings = new UserMappingCollection
            {
                Mappings = new Dictionary<Guid, PPDS.Migration.Models.UserMapping>
                {
                    [rejectedOwner] = new() { SourceUserId = rejectedOwner, TargetUserId = Guid.NewGuid() },
                    [lastOwner] = new() { SourceUserId = lastOwner, TargetUserId = targetOwner }
                }
            }
        };

        var temp = Directory.CreateTempSubdirectory();
        var original = Console.Error;
        ImportResult result;
        try
        {
            using var report = new ImportOutputManager(Path.Combine(temp.FullName, "import"));
            using var consoleText = new StringWriter();
            using var jsonText = new StringWriter();
            var console = new ConsoleProgressReporter();
            var json = new JsonProgressReporter(jsonText);
            var progress = new Mock<IProgressReporter>();
            progress.Setup(p => p.Error(It.IsAny<Exception>(), It.IsAny<string?>()))
                .Callback<Exception, string?>((ex, context) => { console.Error(ex, context); json.Error(ex, context); });
            progress.Setup(p => p.Complete(It.IsAny<MigrationResult>()))
                .Callback<MigrationResult>(outcome => { console.Complete(outcome); json.Complete(outcome); });
            Console.SetError(consoleText);
            options.ErrorCallback = error =>
            {
                report.LogError(error);
                if (error.RecordId == _missing) teamRejected.Set();
            };
            options.OutputManager = report;
            result = await _sut.ImportAsync(data, plan, options, progress.Object);
            await report.WriteSummaryAsync(result, null, null);

            using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(report.SummaryPath));
            summary.RootElement.GetProperty("recordsFailed").GetInt32().Should().Be(2);
            using var terminal = JsonDocument.Parse(jsonText.ToString());
            terminal.RootElement.GetProperty("failureCount").GetInt32().Should().Be(2);
            if (continueOnError)
            {
                terminal.RootElement.GetProperty("phase").GetString().Should().Be("complete");
                consoleText.ToString().Should().Contain("Failed: 2");
            }
            else
            {
                terminal.RootElement.GetProperty("message").GetString().Should().Contain("account.new_teamid").And.Contain(_b.ToString());
                terminal.RootElement.GetProperty("notAttemptedCount").GetInt32().Should().Be(2);
                consoleText.ToString().Should().Contain("2 rejected, 2 not attempted");
                summary.RootElement.GetProperty("recordsNotAttempted").GetInt32().Should().Be(2);
            }
        }
        finally
        {
            Console.SetError(original);
            temp.Delete(recursive: true);
        }

        var table = result.EntityResults.Single(e => e.EntityLogicalName == "account");
        table.FailureCount.Should().Be(1);
        result.UnresolvedLookupFailures.Should().Be(0);
        result.RecordsNotAttempted.Should().Be(continueOnError ? 0 : 2);
        var error = result.Errors.Should().ContainSingle(e => e.RecordId == _b).Subject;
        error.Message.Should().Contain("account.new_teamid").And.Contain(_b.ToString());
        if (!continueOnError)
            error.Message.Should().Contain("before sending").And.Contain("2 not attempted");
        _phase1Writes.Select(e => e.Id).Should().BeEquivalentTo(continueOnError ? new[] { _a, _c } : Array.Empty<Guid>());
        if (impersonate)
        {
            var lastWrite = _bulkExecutor.Invocations.Single(call =>
                call.Arguments.OfType<IEnumerable<Entity>>().Any(batch => batch.Any(row => row.Id == _c)));
            lastWrite.Arguments.OfType<DataverseClientOptions>().Single().CallerId.Should().Be(targetOwner);
        }
        result.RecordsImported.Should().Be(continueOnError ? 2 : 0);
        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.RecordId == _b).Subject.Message.Should().Contain("new_teamid");
        _deferredWrites.Should().BeEmpty();
    }

    [Fact]
    public async Task UnattributedFailureInOneGroupOfATable_MakesTheTableUncertain()
    {
        // B needs A in its first write, so the table is written in two groups. The failure in the second names no row.
        _schemaValidator
            .Setup(v => v.LoadTargetFieldMetadataAsync(
                It.IsAny<IEnumerable<string>>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FieldMetadataCollection(new Dictionary<string, Dictionary<string, FieldValidity>>
            {
                ["account"] = new() { ["parentaccountid"] = new FieldValidity(true, true) { IsSystemRequired = true } }
            }));
        FailEntityPhaseWriteOf(_b, withRecordId: false);
        var data = new MigrationData
        {
            Schema = CyclePlanTests.Schema(CyclePlanTests.Table("account", ("parentaccountid", "lookup", "account"))),
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>
            {
                ["account"] = new Entity[]
                {
                    new("account", _b) { ["parentaccountid"] = new EntityReference("account", _a) },
                    new("account", _a) { ["name"] = "A" }
                }
            }
        };

        var result = await _sut.ImportAsync(data, CreateChainPlan(), new ImportOptions { RespectDisablePluginsSetting = false });

        _phase1Writes.Select(row => row.Id).Should().Equal(_a);
        var table = result.EntityResults.Should().ContainSingle().Which;
        (table.SuccessCount, table.FailureCount, table.UnconfirmedCount).Should().Be((1, 1, 0));
        table.OutcomeUncertain.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TargetWhoseFirstWriteFailed_IsUnresolved(bool skip)
    {
        // A -> B, and B's entity-phase write is rejected. Before, A's update pointing at B was sent
        // and Dataverse's rejection of it was not reported.
        FailEntityPhaseWriteOf(_b);
        var errorCallbacks = new List<MigrationError>();

        var result = await _sut.ImportAsync(CreateChainData(), CreateChainPlan(),
            new ImportOptions { RespectDisablePluginsSetting = false, SkipUnresolvedLookups = skip, ErrorCallback = errorCallbacks.Add });

        _deferredWrites.Should().NotContain(e => e.Id == _a, "B was not written, so A's lookup to B is not sent");
        AssertUnresolved(result, skip, expectedRecord: _a, expectedTarget: _b);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TargetDroppedByRecordFilter_IsSentWithTheSourceId(bool skip)
    {
        // A -> B, and a record filter skips B, so B is never sent. This import does not write B, so the lookup is sent and Dataverse decides.
        var prober = new BulkOperationProber(_bulkExecutor.Object);
        var importer = new TieredImporter(
            _pool.Object, _bulkExecutor.Object, Mock.Of<ICmtDataReader>(), Mock.Of<IDependencyGraphBuilder>(),
            Mock.Of<IExecutionPlanBuilder>(), _schemaValidator.Object,
            new DeferredFieldProcessor(_pool.Object, prober), new RelationshipProcessor(_pool.Object), prober,
            recordFilters: new IRecordFilter[] { new SkipRecordFilter(_b) });

        var result = await importer.ImportAsync(CreateChainData(), CreateChainPlan(),
            new ImportOptions { RespectDisablePluginsSetting = false, SkipUnresolvedLookups = skip });

        _phase1Writes.Select(e => e.Id).Should().BeEquivalentTo(new[] { _a, _c });
        _deferredWrites.Should().ContainSingle(e => e.Id == _a)
            .Which.GetAttributeValue<EntityReference>("parentaccountid").Id.Should().Be(_b);
        result.Success.Should().BeTrue("the fake accepts the update; a real target would reject it if B is missing");
        result.UnresolvedLookupFailures.Should().Be(0);
        result.UnresolvedLookupsSkipped.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordWhoseOwnFirstWriteFailed_GetsNoDeferredUpdate(bool skip)
    {
        // A -> B, and A's own entity-phase write is rejected. Before, A's deferred update was still sent,
        // to a record that does not exist in the target.
        FailEntityPhaseWriteOf(_a);

        var result = await _sut.ImportAsync(CreateChainData(), CreateChainPlan(),
            new ImportOptions { RespectDisablePluginsSetting = false, SkipUnresolvedLookups = skip });

        _deferredWrites.Should().BeEmpty("A was not written, so there is nothing to update");
        result.Errors.Should().NotContain(e => e.Phase == MigrationPhase.ProcessingDeferredFields);
        result.Errors.Should().ContainSingle().Which.RecordId.Should().Be(_a, "only A's entity-phase failure is reported");
        result.RecordsImported.Should().Be(2);
        result.UnresolvedLookupFailures.Should().Be(0);
        result.Warnings.Should().NotContain(w => w.Code == UnresolvedLookupSkippedCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordDroppedByRecordFilter_GetsNoDeferredUpdate(bool skip)
    {
        // A -> B, and a record filter skips A. Before, A's deferred update was still sent.
        var prober = new BulkOperationProber(_bulkExecutor.Object);
        var importer = new TieredImporter(
            _pool.Object, _bulkExecutor.Object, Mock.Of<ICmtDataReader>(), Mock.Of<IDependencyGraphBuilder>(),
            Mock.Of<IExecutionPlanBuilder>(), _schemaValidator.Object,
            new DeferredFieldProcessor(_pool.Object, prober), new RelationshipProcessor(_pool.Object), prober,
            recordFilters: new IRecordFilter[] { new SkipRecordFilter(_a) });

        var result = await importer.ImportAsync(CreateChainData(), CreateChainPlan(),
            new ImportOptions { RespectDisablePluginsSetting = false, SkipUnresolvedLookups = skip });

        _phase1Writes.Select(e => e.Id).Should().BeEquivalentTo(new[] { _b, _c });
        _deferredWrites.Should().BeEmpty("A was filtered out, so there is nothing to update");
        result.Success.Should().BeTrue();
        result.Errors.Should().BeEmpty();
        result.Warnings.Should().NotContain(w => w.Code == UnresolvedLookupSkippedCode);
    }

    [Fact]
    public void WrittenRecordSet_FailureWithoutRecordId_CountsNothingWritten()
    {
        // The executor reports an error's index relative to its batch, not to the entity's whole list.
        // D (second batch, index 0) failed without a record ID: index 0 of the whole list is B.
        Guid b = Guid.NewGuid(), d = Guid.NewGuid(), e = Guid.NewGuid();
        var sent = new List<Entity> { new("account", b), new("account", d), new("account", e) };
        var set = new WrittenRecordSet();

        set.MarkWritten("account", sent, new BulkOperationResult
        {
            SuccessCount = 2,
            FailureCount = 1,
            Errors = new[] { new BulkOperationError { Index = 0, ErrorCode = -1, Message = "rejected" } }
        });

        set.Contains("account", d).Should().BeFalse("the record that failed must never count as written");
        set.Contains("account", b).Should().BeFalse("the failure is not attributed, so no record of the write counts");
        set.Contains("account", e).Should().BeFalse();
    }

    [Fact]
    public void WrittenRecordSet_FewerSuccessesThanRecords_CountsNothingWritten()
    {
        Guid b = Guid.NewGuid(), c = Guid.NewGuid();
        var set = new WrittenRecordSet();

        set.MarkWritten("account", new List<Entity> { new("account", b), new("account", c) },
            new BulkOperationResult { SuccessCount = 0, FailureCount = 0, Errors = Array.Empty<BulkOperationError>() });

        set.Contains("account", b).Should().BeFalse();
        set.Contains("account", c).Should().BeFalse();
    }

    [Fact]
    public void WrittenRecordSet_RecordTwiceInTheDataFailingTwice_OtherRecordsStillWritten()
    {
        Guid b = Guid.NewGuid(), c = Guid.NewGuid();
        var set = new WrittenRecordSet();

        set.MarkWritten("account", new List<Entity> { new("account", b), new("account", b), new("account", c) },
            new BulkOperationResult
            {
                SuccessCount = 1,
                FailureCount = 2,
                Errors = new[]
                {
                    new BulkOperationError { Index = 0, RecordId = b, ErrorCode = -1, Message = "rejected" },
                    new BulkOperationError { Index = 1, RecordId = b, ErrorCode = -1, Message = "rejected" }
                }
            });

        set.Contains("account", b).Should().BeFalse();
        set.Contains("account", c).Should().BeTrue("both failures are attributed to B");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteWithUnattributedFailure_ListsEachDeferredLookupLeftUnset(bool skip)
    {
        // A -> B, and B's entity-phase write fails with an error that names no record, so it is not
        // known which account was written. Before, A's lookup was skipped without any report.
        FailEntityPhaseWriteOf(_b, withRecordId: false);

        var result = await _sut.ImportAsync(CreateChainData(), CreateChainPlan(),
            new ImportOptions { RespectDisablePluginsSetting = false, SkipUnresolvedLookups = skip });

        _deferredWrites.Should().BeEmpty("it is not known whether A or B exists in the target");
        result.Success.Should().BeFalse("the entity-phase failure is an error");
        result.Errors.Should().ContainSingle("the failure is counted once, in the entity phase")
            .Which.Phase.Should().NotBe(MigrationPhase.ProcessingDeferredFields);
        result.UnresolvedLookupFailures.Should().Be(0);
        result.UnresolvedLookupsSkipped.Should().Be(1);
        var warning = result.Warnings.Should().ContainSingle(w => w.Code == UnresolvedLookupSkippedCode).Subject;
        warning.Entity.Should().Be("account");
        warning.Message.Should().Contain(_a.ToString()).And.Contain("parentaccountid").And.Contain("not known");
    }

    [Fact]
    public void WrittenRecordSet_DuplicateFailingOnce_DoesNotCoverAFailureWithoutRecordId()
    {
        // B is listed twice and fails once by ID; D fails with no ID. Counting B's two positions as
        // attributed failures would hide D's failure.
        Guid b = Guid.NewGuid(), c = Guid.NewGuid(), d = Guid.NewGuid();
        var set = new WrittenRecordSet();

        set.MarkWritten("account",
            new List<Entity> { new("account", b), new("account", b), new("account", c), new("account", d) },
            new BulkOperationResult
            {
                SuccessCount = 2,
                FailureCount = 2,
                Errors = new[]
                {
                    new BulkOperationError { Index = 0, RecordId = b, ErrorCode = -1, Message = "rejected" },
                    new BulkOperationError { Index = 0, ErrorCode = -1, Message = "rejected" }
                }
            });

        set.Contains("account", d).Should().BeFalse("D failed");
        set.Contains("account", c).Should().BeFalse("the failure without an ID could be C's");
    }

    [Fact]
    public void WrittenRecordSet_DuplicateFailingOnce_DoesNotCoverAMissingSuccess()
    {
        // B is listed twice and fails once by ID; the result reports no outcome at all for one record.
        Guid b = Guid.NewGuid(), c = Guid.NewGuid(), d = Guid.NewGuid();
        var set = new WrittenRecordSet();

        set.MarkWritten("account",
            new List<Entity> { new("account", b), new("account", b), new("account", c), new("account", d) },
            new BulkOperationResult
            {
                SuccessCount = 2,
                FailureCount = 1,
                Errors = new[] { new BulkOperationError { Index = 0, RecordId = b, ErrorCode = -1, Message = "rejected" } }
            });

        set.Contains("account", c).Should().BeFalse();
        set.Contains("account", d).Should().BeFalse();
    }

    [Fact]
    public void WrittenRecordSet_RecordSentOnceFailingTwice_DoesNotCoverAMissingOutcome()
    {
        // B is sent once and reported failed twice; D has no outcome at all. Two attributed failures
        // must not count as two sends accounted for.
        Guid b = Guid.NewGuid(), c = Guid.NewGuid(), d = Guid.NewGuid();
        var set = new WrittenRecordSet();

        set.MarkWritten("account",
            new List<Entity> { new("account", b), new("account", c), new("account", d) },
            new BulkOperationResult
            {
                SuccessCount = 1,
                FailureCount = 2,
                Errors = new[]
                {
                    new BulkOperationError { Index = 0, RecordId = b, ErrorCode = -1, Message = "rejected" },
                    new BulkOperationError { Index = 0, RecordId = b, ErrorCode = -1, Message = "rejected" }
                }
            });

        set.Contains("account", c).Should().BeFalse();
        set.Contains("account", d).Should().BeFalse("D has no reported outcome");
    }

    [Fact]
    public void WrittenRecordSet_FailureAttributedTwice_DoesNotCoverADuplicatesSuccess()
    {
        // A is sent once and reported failed twice; B is sent twice and C once, so three successes are
        // owed and only two are reported.
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
        var set = new WrittenRecordSet();

        set.MarkWritten("account",
            new List<Entity> { new("account", a), new("account", b), new("account", b), new("account", c) },
            new BulkOperationResult
            {
                SuccessCount = 2,
                FailureCount = 2,
                Errors = new[]
                {
                    new BulkOperationError { Index = 0, RecordId = a, ErrorCode = -1, Message = "rejected" },
                    new BulkOperationError { Index = 0, RecordId = a, ErrorCode = -1, Message = "rejected" }
                }
            });

        set.Contains("account", b).Should().BeFalse();
        set.Contains("account", c).Should().BeFalse();
    }

    [Fact]
    public void WrittenRecordSet_SameFailureListedTwice_DoesNotCoverAMissingOutcome()
    {
        // Guard: B is sent twice and C once; one failure is listed twice, and one success is reported,
        // so one send has no outcome and it may be C's.
        Guid b = Guid.NewGuid(), c = Guid.NewGuid();
        var set = new WrittenRecordSet();

        set.MarkWritten("account",
            new List<Entity> { new("account", b), new("account", b), new("account", c) },
            new BulkOperationResult
            {
                SuccessCount = 1,
                FailureCount = 1,
                Errors = new[]
                {
                    new BulkOperationError { Index = 0, RecordId = b, ErrorCode = -1, Message = "rejected" },
                    new BulkOperationError { Index = 0, RecordId = b, ErrorCode = -1, Message = "rejected" }
                }
            });

        set.Contains("account", c).Should().BeFalse();
    }

    private void AssertUnresolved(ImportResult result, bool skip, Guid expectedRecord, Guid expectedTarget)
    {
        var deferredErrors = result.Errors.Where(e => e.Phase == MigrationPhase.ProcessingDeferredFields).ToList();
        if (skip)
        {
            deferredErrors.Should().BeEmpty();
            result.Warnings.Should().ContainSingle(w => w.Code == UnresolvedLookupSkippedCode)
                .Which.Message.Should().Contain(expectedRecord.ToString()).And.Contain(expectedTarget.ToString());
        }
        else
        {
            result.Success.Should().BeFalse();
            var error = deferredErrors.Should().ContainSingle().Subject;
            error.RecordId.Should().Be(expectedRecord);
            error.Message.Should().Contain("parentaccountid").And.Contain(expectedTarget.ToString());
        }
    }

    /// <summary>A response that reports no outcome for any record, so nothing in the write is confirmed.</summary>
    private static BulkOperationResult NoUsableAnswer() => new() { Errors = Array.Empty<BulkOperationError>() };

    private void FailEntityPhaseWriteOf(Guid failedId, bool withRecordId = true)
    {
        _bulkExecutor
            .Setup(x => x.UpsertMultipleAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(),
                It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> entities, BulkOperationOptions _, DataverseClientOptions? _,
                IProgress<ProgressSnapshot>? _, CancellationToken _) =>
            {
                var batch = entities.ToList();
                _beforeFirstWrite?.Invoke(batch[0].LogicalName);
                if (batch[0].LogicalName == "lead") return NoUsableAnswer();
                var errors = batch
                    .Select((e, i) => (e, i))
                    .Where(x => x.e.Id == failedId)
                    .Select(x => new BulkOperationError { Index = x.i, RecordId = withRecordId ? failedId : null, ErrorCode = -1, Message = "rejected" })
                    .ToList();
                lock (_phase1Writes) _phase1Writes.AddRange(batch.Where(e => e.Id != failedId));
                return new BulkOperationResult
                {
                    SuccessCount = batch.Count - errors.Count,
                    FailureCount = errors.Count,
                    Errors = errors
                };
            });
    }

    /// <summary>A -> B, B and C have no parent; every one of them is in the data.</summary>
    private MigrationData CreateChainData()
    {
        return new MigrationData
        {
            Schema = new MigrationSchema { Entities = new List<EntitySchema> { new() { LogicalName = "account", PrimaryIdField = "accountid" } } },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>
            {
                ["account"] = new List<Entity>
                {
                    new("account", _a) { ["name"] = "A", ["parentaccountid"] = new EntityReference("account", _b) },
                    new("account", _b) { ["name"] = "B" },
                    new("account", _c) { ["name"] = "C" }
                }
            }
        };
    }

    private sealed class SkipRecordFilter(Guid skippedId) : IRecordFilter
    {
        public bool CanHandle(string entityLogicalName) => true;
        public bool ShouldSkip(Entity record, ImportContext context) => record.Id == skippedId;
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
            Schema = new MigrationSchema { Entities = new List<EntitySchema> { new() { LogicalName = "account", PrimaryIdField = "accountid" }, new() { LogicalName = "lead", PrimaryIdField = "leadid" } } },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>>
            {
                ["account"] = new List<Entity>
                {
                    new("account", _a) { ["name"] = "A", ["parentaccountid"] = new EntityReference("account", _b) },
                    new("account", _b) { ["name"] = "B", ["parentaccountid"] = new EntityReference("lead", _missing) },
                    new("account", _c) { ["name"] = "C" }
                },
                ["lead"] = new List<Entity> { new("lead", _missing) }
            }
        };
    }

    private static ExecutionPlan CreateChainPlan() => new()
    {
        Tiers = new List<ImportTier> { new() { TierNumber = 0, Entities = new List<string> { "account" } } },
        DeferredFields = new Dictionary<string, IReadOnlyList<string>> { ["account"] = new List<string> { "parentaccountid" } }
    };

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
