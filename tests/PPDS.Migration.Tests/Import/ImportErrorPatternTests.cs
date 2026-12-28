using System.ServiceModel;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Moq;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Client;
using PPDS.Migration.Analysis;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Import.Handlers;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Migration.Tests.Import;

/// <summary>
/// An import error gets the same pattern in the errors file, the summary file and the error report, and an
/// Update of a record that is not in the target is not reported as a missing lookup target (#2058, #2129).
/// Runs the importer over the real bulk executor and an in-process fake.
/// </summary>
[Trait("Category", "Unit")]
[Collection("Migration console output")]
public class ImportErrorPatternTests : IDisposable
{
    private const string Entity = "contact";
    private const int ObjectDoesNotExist = unchecked((int)0x80040217);
    private readonly string _tempDir;

    public ImportErrorPatternTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ImportErrorPatternTests_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    [Fact]
    public async Task UpdateMode_RecordNotInTarget_IsMissingRecord_InEveryOutput()
    {
        // r1 is not in the target. UpdateMultiple fails its batch [r1, r2] with the text Dataverse gives.
        var records = Records(3);
        var missingId = records[1].Id;
        records[2]["parentcustomerid"] = new EntityReference(Entity, missingId);
        var fake = new FakeBulkDataverse { TableType = null }; // the shared fault stays: a refused batch is not sent again
        fake.BeforeAnswer = FailUpdatesContaining(missingId, $"Entity '{Entity}' With Id = {missingId} Does Not Exist");

        var (result, errorLines, summaryPatterns, reportPatterns) = await ImportAsync(fake, records, ImportMode.Update);

        // The record the message names is the missing one; its batch-mate exists and failed with the batch.
        result.Errors.Should().HaveCount(2);
        result.Errors.Single(e => e.RecordId == missingId)
            .Should().Match<MigrationError>(e => ErrorReportWriter.ClassifyError(e) == "MISSING_RECORD");
        result.Errors.Single(e => e.RecordId == records[2].Id)
            .Should().Match<MigrationError>(e => ErrorReportWriter.ClassifyError(e) == "MISSING_RECORD_IN_BATCH");
        errorLines.ToDictionary(l => l.GetProperty("recordId").GetGuid(), l => l.GetProperty("pattern").GetString())
            .Should().Equal(new Dictionary<Guid, string?>
            {
                [missingId] = "MISSING_RECORD",
                [records[2].Id] = "MISSING_RECORD_IN_BATCH"
            });
        errorLines.Select(l => l.GetProperty("errorCode").GetInt32()).Should().AllBeEquivalentTo(ObjectDoesNotExist);
        errorLines.Select(l => l.GetProperty("operation").GetString()).Should().AllBe("Update");
        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(_tempDir, "report.json")));
        var detail = report.RootElement.GetProperty("errors").EnumerateArray()
            .Single(row => row.GetProperty("recordId").GetGuid() == missingId);
        detail.GetProperty("recordIndex").GetInt32().Should().Be(1);
        detail.GetProperty("operation").GetString().Should().Be("Update");
        detail.GetProperty("errorCode").GetInt32().Should().Be(ObjectDoesNotExist);
        var expected = new Dictionary<string, int> { ["MISSING_RECORD"] = 1, ["MISSING_RECORD_IN_BATCH"] = 1 };
        summaryPatterns.Should().BeEquivalentTo(expected);
        reportPatterns.Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task UpdateMode_RefusedBatch_OnlyTheMissingRecordFails()
    {
        // r1 is not in the target and r2 looks it up. After the batch [r1, r2, r3] is refused, each record is written alone (#2356).
        var records = Records(4);
        var missingId = records[1].Id;
        records[2]["parentcustomerid"] = new EntityReference(Entity, missingId);
        var fake = new FakeBulkDataverse
        {
            BeforeAnswer = FailUpdatesContaining(missingId, $"Entity '{Entity}' With Id = {missingId} Does Not Exist"),
            SingleWriteFault = record => record.Id == missingId || record.Contains("parentcustomerid")
                ? NotFoundFault($"Entity '{Entity}' With Id = {missingId} Does Not Exist").Detail
                : null
        };

        var (result, lines, summary, report) = await ImportAsync(fake, records, ImportMode.Update);

        result.RecordsImported.Should().Be(2);
        lines.ToDictionary(l => l.GetProperty("recordId").GetGuid(), l => l.GetProperty("pattern").GetString())
            .Should().Equal(new Dictionary<Guid, string?>
            {
                [missingId] = "MISSING_RECORD",
                [records[2].Id] = "MISSING_REFERENCE" // its own lookup failed, not its batch
            });
        lines.Select(l => l.GetProperty("recordIndex").GetInt32()).Should().BeEquivalentTo(new[] { 1, 2 });
        summary.Should().BeEquivalentTo(new Dictionary<string, int> { ["MISSING_RECORD"] = 1, ["MISSING_REFERENCE"] = 1 });
        report.Should().BeEquivalentTo(summary);
    }

    [Fact]
    public async Task UpdateMode_OneAtATime_RecordNotInTarget_KeepsTheCodeAndIsMissingRecord()
    {
        // Without bulk APIs each record is its own UpdateRequest; only r1's fails.
        var records = Records(3);
        var missingId = records[1].Id;
        var fake = new FakeBulkDataverse
        {
            OtherRequests = request => request is UpdateRequest
                ? new UpdateResponse()
                : throw new InvalidOperationException($"unexpected {request.RequestName}")
        };
        fake.BeforeAnswer = (request, _) => request is UpdateRequest update && update.Target.Id == missingId
            ? throw NotFoundFault($"{Entity} With Id = {missingId} Does Not Exist")
            : Task.CompletedTask;

        var (result, errorLines, summaryPatterns, reportPatterns) =
            await ImportAsync(fake, records, ImportMode.Update, useBulkApis: false);

        result.Errors.Should().ContainSingle().Which.RecordId.Should().Be(missingId);
        result.Errors[0].ErrorCode.Should().Be(ObjectDoesNotExist, "the fault's code is kept, not -1");
        errorLines.Should().ContainSingle();
        errorLines[0].GetProperty("errorCode").GetInt32().Should().Be(ObjectDoesNotExist);
        errorLines[0].GetProperty("pattern").GetString().Should().Be("MISSING_RECORD");
        summaryPatterns.Should().Equal(new Dictionary<string, int> { ["MISSING_RECORD"] = 1 });
        reportPatterns.Should().Equal(new Dictionary<string, int> { ["MISSING_RECORD"] = 1 });
    }

    [Theory]
    [InlineData(unchecked((int)0x80040220), "PERMISSION_DENIED", "account")]
    [InlineData(ObjectDoesNotExist, "MISSING_RECORD_IN_BATCH", Entity)]
    public async Task UpdateMode_MatchingReferenceId_PreservesEvidenceWithoutNestedDiagnosis(
        int code, string expected, string referencedTable)
    {
        // The bulk analyzer matches IDs in any fault, including privilege faults. A same-batch
        // match during Update cannot establish that a sibling has yet to be created.
        var records = Records(3);
        var referencedId = referencedTable == Entity ? records[1].Id : Guid.NewGuid();
        records[2]["parentcustomerid"] = new EntityReference(referencedTable, referencedId);
        var message = code == ObjectDoesNotExist
            ? $"Entity '{Entity}' With Id = {referencedId} Does Not Exist"
            : $"Access denied for account With Id = {referencedId}";
        var fault = new OrganizationServiceFault { ErrorCode = code, Message = message };
        var fake = new FakeBulkDataverse { TableType = null }; // the shared fault stays: a refused batch is not sent again
        fake.BeforeAnswer = (request, _) => request is UpdateMultipleRequest update &&
            update.Targets.Entities.Any(e => e.Id == records[2].Id)
                ? throw new FaultException<OrganizationServiceFault>(fault, new FaultReason(message))
                : Task.CompletedTask;

        var (result, lines, _, _) = await ImportAsync(fake, records, ImportMode.Update);

        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(_tempDir, "report.json")));
        foreach (var errors in new[] { lines, report.RootElement.GetProperty("errors").EnumerateArray().ToList() })
        {
            var row = errors.Single(e => e.GetProperty("recordId").GetGuid() == records[2].Id);
            row.GetProperty("errorCode").GetInt32().Should().Be(code);
            row.GetProperty("pattern").GetString().Should().Be(expected);
            var diagnostic = row.GetProperty("diagnostics").EnumerateArray().Single();
            diagnostic.GetProperty("recordId").GetGuid().Should().Be(records[2].Id);
            diagnostic.GetProperty("recordIndex").GetInt32().Should().Be(1);
            diagnostic.GetProperty("fieldName").GetString().Should().Be("parentcustomerid");
            diagnostic.GetProperty("referencedId").GetGuid().Should().Be(referencedId);
            diagnostic.GetProperty("referencedEntityName").GetString().Should().Be(referencedTable);
            diagnostic.GetProperty("pattern").GetString().Should().BeEmpty();
            diagnostic.TryGetProperty("suggestion", out _).Should().BeFalse();
        }

        var evidence = result.Errors.Single(e => e.RecordId == records[2].Id).Diagnostics!.Single();
        evidence.Pattern.Should().BeEmpty();
        evidence.Suggestion.Should().BeNull();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task IndividualFault_PreservesRowAndRedactedDetailInEveryOutput(
        bool continueOnError, bool hasDetail)
    {
        var records = Records(3);
        var missingId = records[1].Id;
        var message = $"Entity '{Entity}' With Id = {missingId} Does Not Exist. Password=fixture-value;";
        var fault = new OrganizationServiceFault
        {
            ErrorCode = ObjectDoesNotExist,
            Message = hasDetail ? message : " "
        };
        var reason = new FaultReason(hasDetail ? "Generic service failure" : message);
        var fake = new FakeBulkDataverse
        {
            OtherRequests = _ => new UpdateResponse(),
            BeforeAnswer = (request, _) => request is UpdateRequest update && update.Target.Id == missingId
                ? throw new FaultException<OrganizationServiceFault>(fault, reason)
                : Task.CompletedTask
        };

        var (result, lines, summary, report) = await ImportAsync(
            fake, records, ImportMode.Update, useBulkApis: false, continueOnError: continueOnError);

        fake.Requests.OfType<UpdateRequest>().Select(r => r.Target.Id)
            .Should().Equal(records.Take(continueOnError ? 3 : 2).Select(r => r.Id));
        result.Success.Should().BeFalse();
        var error = result.Errors.Should().ContainSingle().Which;
        error.RecordId.Should().Be(missingId);
        error.RecordIndex.Should().Be(1);
        error.EntityLogicalName.Should().Be(Entity);
        error.ErrorCode.Should().Be(ObjectDoesNotExist);
        error.Message.Should().Contain("Does Not Exist").And.NotContain("fixture-value");
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(_tempDir, "report.json")));
        foreach (var row in new[] { lines.Single(), json.RootElement.GetProperty("errors").EnumerateArray().Single() })
        {
            row.GetProperty("operation").GetString().Should().Be("Update");
            row.GetProperty("recordId").GetGuid().Should().Be(missingId);
            row.GetProperty("recordIndex").GetInt32().Should().Be(1);
            row.GetProperty("errorCode").GetInt32().Should().Be(ObjectDoesNotExist);
            row.GetProperty("message").GetString().Should().Be(error.Message);
            row.GetProperty("pattern").GetString().Should().Be("MISSING_RECORD");
        }
        summary.Should().Equal(new Dictionary<string, int> { ["MISSING_RECORD"] = 1 });
        report.Should().BeEquivalentTo(summary);
    }

    [Fact]
    public async Task IndividualFault_ImpersonationPreservesEntityIndexOnStop()
    {
        var records = Records(4);
        var owner = Guid.NewGuid();
        records[1]["ownerid"] = new EntityReference("systemuser", owner);
        var missingId = records[2].Id;
        var fake = new FakeBulkDataverse
        {
            OtherRequests = _ => new UpdateResponse(),
            BeforeAnswer = (request, _) => request is UpdateRequest update && update.Target.Id == missingId
                ? throw NotFoundFault($"contact With Id = {missingId} Does Not Exist")
                : Task.CompletedTask
        };
        var options = new ImportOptions
        {
            Mode = ImportMode.Update,
            RespectDisablePluginsSetting = false,
            ContinueOnError = false,
            UseBulkApis = false,
            ImpersonateOwners = true,
            UserMappings = new UserMappingCollection
            {
                Mappings = new Dictionary<Guid, PPDS.Migration.Models.UserMapping>
                {
                    [owner] = new() { SourceUserId = owner, TargetUserId = Guid.NewGuid() }
                }
            }
        };

        var result = await CreateImporter(fake).ImportAsync(Data(records), Plan(), options);

        var error = result.Errors.Should().ContainSingle().Which;
        error.RecordId.Should().Be(missingId);
        error.RecordIndex.Should().Be(2, "the failing row is at index 1 of the unowned group but index 2 of the input");
        fake.Requests.OfType<UpdateRequest>().Select(r => r.Target.Id).Should().Equal(records[0].Id, missingId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IndividualFault_OtherInputIdIsNotASiblingInAnIndividualRequest(bool continueOnError)
    {
        var records = Records(2);
        var fake = new FakeBulkDataverse
        {
            OtherRequests = _ => new UpdateResponse(),
            BeforeAnswer = (request, _) => request is UpdateRequest update && update.Target.Id == records[0].Id
                ? throw NotFoundFault($"contact With Id = {records[1].Id} Does Not Exist")
                : Task.CompletedTask
        };

        var (_, lines, _, _) = await ImportAsync(
            fake, records, ImportMode.Update, useBulkApis: false, continueOnError: continueOnError);

        lines.Single().GetProperty("pattern").GetString().Should().Be("MISSING_REFERENCE");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task ProgressLog_DifferentCausesInOneTable_DoesNotGiveOneCauseForAll(int withoutPrivilege)
    {
        // #2127: one record failed for a privilege and two for a missing team, in either order.
        var records = Records(3);
        var texts = records.ToDictionary(r => r.Id, _ => $"Entity 'team' With Id = {Guid.NewGuid()} Does Not Exist");
        texts[records[withoutPrivilege].Id] =
            $"Principal user (Id={Guid.NewGuid()}, type=8), is missing prvReadAccount privilege (Id={Guid.NewGuid()}) on OTC=1 for entity 'account'.";
        var fake = new FakeBulkDataverse
        {
            BeforeAnswer = (request, _) =>
            {
                if (request is not UpdateRequest { Target.Id: var id })
                    return Task.CompletedTask;
                var fault = NotFoundFault(texts[id]);
                if (id == records[withoutPrivilege].Id)
                    fault.Detail.ErrorCode = ImportErrorClassifier.PrivilegeDeniedCode;
                throw fault;
            }
        };

        var basePath = Path.Combine(_tempDir, "causes");
        ImportResult result;
        await using (var output = new ImportOutputManager(basePath))
        {
            result = await CreateImporter(fake).ImportAsync(Data(records), Plan(), new ImportOptions
            {
                RespectDisablePluginsSetting = false,
                Mode = ImportMode.Update,
                UseBulkApis = false,
                ContinueOnError = true,
                OutputManager = output,
                ErrorCallback = output.LogError
            });
        }

        var errors = File.ReadAllLines($"{basePath}.errors.jsonl").Select(l => JsonDocument.Parse(l).RootElement).ToList();
        errors.Should().HaveCount(3);
        foreach (var error in errors)
        {
            var id = error.GetProperty("recordId").GetGuid();
            error.GetProperty("message").GetString().Should().Be(texts[id]);
            error.GetProperty("pattern").GetString().Should()
                .Be(id == records[withoutPrivilege].Id ? "PERMISSION_DENIED" : "MISSING_TEAM");
        }

        var line = File.ReadAllLines($"{basePath}.progress.log").Should().ContainSingle(l => l.Contains("ERROR:")).Subject;
        line.Should().Contain($"[{Entity}] ERROR: 3 records failed. causes.errors.jsonl has the error of each one. The first error: {result.Errors[0].Message}");
        result.Errors.Select(e => e.RecordId).Should().Equal(errors.Select(e => (Guid?)e.GetProperty("recordId").GetGuid()));
    }

    [Fact]
    public async Task CallerCancellation_DuringBulkWriteWithNestedTransportError_IsNotResent()
    {
        using var cancellation = new CancellationTokenSource();
        var fake = new FakeBulkDataverse
        {
            BeforeAnswer = (_, _) =>
            {
                cancellation.Cancel();
                throw new TaskCanceledException("Caller stopped", new HttpRequestException(), cancellation.Token);
            }
        };
        var options = new ImportOptions
        {
            RespectDisablePluginsSetting = false,
            Mode = ImportMode.Update,
            UseBulkApis = true
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateImporter(fake)
            .ImportAsync(Data(Records(1)), Plan(), options, cancellationToken: cancellation.Token));
        fake.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndividualFault_CancellationIsNotReportedAsAWriteFailure(bool releaseFails)
    {
        using var cancellation = new CancellationTokenSource();
        var fake = new FakeBulkDataverse
        {
            OnClientRelease = _ => releaseFails
                ? ValueTask.FromException(new IOException("synthetic client release failure"))
                : ValueTask.CompletedTask,
            BeforeAnswer = (_, _) =>
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            }
        };
        var errors = new List<MigrationError>();
        var options = new ImportOptions
        {
            RespectDisablePluginsSetting = false,
            Mode = ImportMode.Update,
            ContinueOnError = false,
            UseBulkApis = false,
            ErrorCallback = errors.Add
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateImporter(fake)
            .ImportAsync(Data(Records(2)), Plan(), options, cancellationToken: cancellation.Token));

        // The row was sent, so it is listed as unconfirmed. It is never a rejection.
        errors.Where(error => !error.CleanupDiagnostic).Should().ContainSingle().Which.IsUnconfirmed.Should().BeTrue();
        if (releaseFails)
            errors.Where(error => error.CleanupDiagnostic).Should().ContainSingle().Which.Operation.Should().Be("ReleaseClient");
        else
            errors.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task CancelledWrite_AccountsForEveryRow(bool bulk, bool inFlight)
    {
        using var cancellation = new CancellationTokenSource();
        var records = Records(4);
        var sent = 0;
        var fake = new FakeBulkDataverse
        {
            OtherRequests = _ =>
            {
                // Cancelled after the second reply arrives, so the third write is never sent.
                if (++sent == 2 && !inFlight) cancellation.Cancel();
                return new UpdateResponse();
            },
            BeforeAnswer = (request, _) =>
            {
                var second = request switch
                {
                    UpdateRequest update => update.Target.Id == records[1].Id,
                    UpdateMultipleRequest updates => updates.Targets.Entities.Any(e => e.Id == records[1].Id),
                    _ => false
                };
                if (!inFlight || !second) return Task.CompletedTask;
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            }
        };
        var reported = new List<MigrationError>();
        ImportResult? receipt = null;
        var progress = new Mock<IProgressReporter>();
        progress.As<IProgress<ImportResult>>().Setup(p => p.Report(It.IsAny<ImportResult>()))
            .Callback<ImportResult>(result => receipt = result);
        var options = new ImportOptions
        {
            RespectDisablePluginsSetting = false,
            Mode = ImportMode.Update,
            ContinueOnError = true,
            UseBulkApis = bulk,
            ErrorCallback = reported.Add
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateImporter(fake)
            .ImportAsync(Data(records), Plan(), options, progress.Object, cancellation.Token));

        var unconfirmed = bulk ? 3 : inFlight ? 1 : 0;
        receipt.Should().NotBeNull();
        receipt!.RecordsImported.Should().Be(inFlight ? 1 : 2);
        receipt.RecordsUnconfirmed.Should().Be(unconfirmed);
        (receipt.RecordsImported + receipt.RecordsUnconfirmed + receipt.RecordsNotAttempted).Should().Be(4);
        receipt.Errors.Should().HaveCount(unconfirmed).And.OnlyContain(error => error.IsUnconfirmed);
        reported.Should().BeEquivalentTo(receipt.Errors);
        if (!bulk && inFlight)
            receipt.Errors.Single().RecordId.Should().Be(records[1].Id);
    }

    [Fact]
    public async Task IndividualClientReleaseFault_AllWritesConfirmed_OnlyCleanupFails()
    {
        var fake = new FakeBulkDataverse
        {
            OtherRequests = _ => new UpdateResponse(),
            OnClientRelease = _ => ValueTask.FromException(new IOException("synthetic client release failure"))
        };
        var (result, lines, _, _) = await ImportAsync(
            fake, Records(3), ImportMode.Update, useBulkApis: false, continueOnError: true);

        result.Success.Should().BeFalse();
        result.RecordsImported.Should().Be(3);
        result.Errors.Should().ContainSingle().Which.Operation.Should().Be("ReleaseClient");
        lines.Single().GetProperty("operation").GetString().Should().Be("ReleaseClient");
        using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(_tempDir, "import.summary.json")));
        summary.RootElement.GetProperty("recordsFailed").GetInt32().Should().Be(0);
        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(_tempDir, "report.json")));
        report.RootElement.GetProperty("summary").GetProperty("failureCount").GetInt32().Should().Be(0);
        report.RootElement.TryGetProperty("retryManifest", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(1, false, null)]
    [InlineData(2, false, null)]
    [InlineData(1, true, "account")]
    [InlineData(2, true, "account")]
    public async Task UpdateFault_NamesTargetInSharedRequestWithoutAttributingSibling(
        int missingIndex, bool continueOnError, string? lookupTable)
    {
        var records = Records(3);
        int siblingIndex = 3 - missingIndex;
        var missingId = records[missingIndex].Id;
        if (lookupTable != null)
            records[siblingIndex]["parentcustomerid"] = new EntityReference(lookupTable, missingId);
        var message = $"contact With Id = {missingId} Does Not Exist";
        var fake = new FakeBulkDataverse { TableType = null, BeforeAnswer = FailUpdatesContaining(missingId, message) }; // the shared fault stays: a refused batch is not sent again

        var (result, lines, summary, report) = await ImportAsync(
            fake, records, ImportMode.Update, continueOnError: continueOnError);

        var requests = fake.Requests.OfType<UpdateMultipleRequest>().ToArray();
        requests.Should().HaveCount(2);
        requests[0].Targets.Entities.Select(e => e.Id).Should().Equal(records[0].Id);
        requests[1].Targets.Entities.Select(e => e.Id).Should().Equal(records.Skip(1).Select(e => e.Id));
        result.RecordsImported.Should().Be(1);
        using var detail = JsonDocument.Parse(File.ReadAllText(Path.Combine(_tempDir, "report.json")));
        foreach (var errors in new[] { lines, detail.RootElement.GetProperty("errors").EnumerateArray().ToList() })
        {
            errors.Should().HaveCount(2);
            foreach (var row in errors)
            {
                var index = row.GetProperty("recordIndex").GetInt32();
                row.GetProperty("recordId").GetGuid().Should().Be(records[index].Id);
                row.GetProperty("operation").GetString().Should().Be("Update");
                row.GetProperty("message").GetString().Should().Be(message);
                row.GetProperty("errorCode").GetInt32().Should().Be(ObjectDoesNotExist);
                row.GetProperty("pattern").GetString().Should().Be(
                    index == missingIndex ? "MISSING_RECORD" : "MISSING_RECORD_IN_BATCH");
            }
        }
        summary.Should().BeEquivalentTo(new Dictionary<string, int>
        {
            ["MISSING_RECORD"] = 1, ["MISSING_RECORD_IN_BATCH"] = 1
        });
        report.Should().BeEquivalentTo(summary);
        detail.RootElement.GetProperty("retryManifest").GetProperty("failedRecordsByEntity").GetProperty(Entity)
            .EnumerateArray().Select(id => id.GetGuid()).Should().BeEquivalentTo(records.Skip(1).Select(e => e.Id));
    }

    [Theory]
    [InlineData(0)] // probe
    [InlineData(1)] // first full batch
    public async Task UpdateFault_NamingALaterBatch_DoesNotImplicateASibling(int failingIndex)
    {
        var records = Records(102);
        var laterId = records[101].Id;
        records[failingIndex]["parentcustomerid"] = new EntityReference(Entity, laterId);
        var fake = new FakeBulkDataverse
        {
            TableType = null, // the shared fault stays: a refused batch is not sent again
            BeforeAnswer = FailUpdatesContaining(records[failingIndex].Id, $"contact With Id = {laterId} Does Not Exist")
        };

        var (result, lines, summary, report) = await ImportAsync(fake, records, ImportMode.Update);

        result.Errors.Should().NotBeEmpty().And.NotContain(e => e.RecordId == laterId);
        foreach (var row in lines)
        {
            var expected = row.GetProperty("recordIndex").GetInt32() == failingIndex
                ? "MISSING_REFERENCE" : "UNATTRIBUTED_BATCH_FAULT";
            row.GetProperty("pattern").GetString().Should().Be(expected);
        }
        summary.Should().NotContainKey("MISSING_RECORD_IN_BATCH");
        report.Should().BeEquivalentTo(summary);
    }

    [Fact]
    public async Task UpdateFault_AnotherOwnerIsNotASibling()
    {
        var records = Records(2);
        var owner = Guid.NewGuid();
        records[1]["ownerid"] = new EntityReference("systemuser", owner);
        records[0]["parentcustomerid"] = new EntityReference(Entity, records[1].Id);
        var fake = new FakeBulkDataverse
        {
            BeforeAnswer = FailUpdatesContaining(records[0].Id, $"contact With Id = {records[1].Id} Does Not Exist")
        };
        var options = new ImportOptions
        {
            Mode = ImportMode.Update,
            RespectDisablePluginsSetting = false,
            ContinueOnError = true,
            ImpersonateOwners = true,
            UserMappings = new UserMappingCollection
            {
                Mappings = new Dictionary<Guid, PPDS.Migration.Models.UserMapping>
                {
                    [owner] = new() { SourceUserId = owner, TargetUserId = Guid.NewGuid() }
                }
            }
        };

        var result = await CreateImporter(fake).ImportAsync(Data(records), Plan(), options);

        var error = result.Errors.Should().ContainSingle().Which;
        ErrorReportWriter.ClassifyError(error).Should().Be("MISSING_REFERENCE");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IndividualFault_SdkTimeoutWithoutCallerCancellation_IsReported(bool continueOnError)
    {
        var records = Records(2);
        var fake = new FakeBulkDataverse
        {
            OtherRequests = _ => new UpdateResponse(),
            BeforeAnswer = (request, _) => request is UpdateRequest update && update.Target.Id == records[0].Id
                ? throw new TaskCanceledException("SDK request timed out")
                : Task.CompletedTask
        };

        var (result, lines, _, _) = await ImportAsync(
            fake, records, ImportMode.Update, useBulkApis: false, continueOnError: continueOnError);

        result.Errors.Should().ContainSingle().Which.RecordId.Should().Be(records[0].Id);
        lines.Single().GetProperty("message").GetString().Should().Contain("timed out");
        fake.Requests.OfType<UpdateRequest>().Should().HaveCount(continueOnError ? 2 : 1);
    }

    [Fact]
    public async Task IndividualFault_ConsoleOnStopSharesDiagnosisWithoutCompletionCounts()
    {
        var records = Records(2);
        var fake = new FakeBulkDataverse
        {
            BeforeAnswer = (_, _) => throw NotFoundFault(
                $"contact With Id = {records[0].Id} Does Not Exist. Password=fixture-value;")
        };
        var options = new ImportOptions
        {
            Mode = ImportMode.Update,
            ContinueOnError = false,
            UseBulkApis = false,
            RespectDisablePluginsSetting = false
        };
        var original = Console.Error;
        using var captured = new StringWriter();
        try
        {
            Console.SetError(captured);
            var result = await CreateImporter(fake).ImportAsync(
                Data(records), Plan(), options, new ConsoleProgressReporter { OperationName = "Import" });
            ErrorReportWriter.ClassifyError(result.Errors.Single()).Should().Be("MISSING_RECORD");
        }
        finally
        {
            Console.SetError(original);
        }

        var output = captured.ToString();
        output.Should().Contain("Record to update does not exist").And.Contain("Verify the target ID");
        output.Should().NotContain("fixture-value").And.NotContain("completed with errors").And.NotContain("record(s) in");
    }

    [Fact]
    public async Task ErrorWriters_TheExamplesOf2058_GetTheirPatternOrNone()
    {
        // #2058's examples plus two the review found, through the errors file, its summary and the error report.
        var errors = new List<MigrationError>
        {
            new()
            {
                Message = "Import stopped after the records were written and before any deferred lookup, file upload, " +
                          "state or status change, duplicate rule publication or many-to-many association was applied: " +
                          "1 record(s) have a lookup that could not be resolved.",
                Pattern = "UNRESOLVED_LOOKUP"
            },
            new()
            {
                EntityLogicalName = "duplicaterule",
                Message = $"Principal user (Id={Guid.NewGuid()}, type=8), is missing prvReadDuplicateRule privilege " +
                          $"(Id={Guid.NewGuid()}) on OTC=4414 for entity 'duplicaterule'."
            },
            new() { EntityLogicalName = "account", Message = $"Entity 'teamtemplate' With Id = {Guid.NewGuid()} Does Not Exist" },
            new()
            {
                EntityLogicalName = "opportunity",
                ErrorCode = unchecked((int)0x80040265),
                Message = "You need permission from your manager to close this opportunity."
            },
            new() { EntityLogicalName = "queue", Message = "The required field mapping is missing for this queue" }
        };
        var expectedLines = new[] { "UNRESOLVED_LOOKUP", "PERMISSION_DENIED", "MISSING_REFERENCE", null, null };
        var expectedCounts = new Dictionary<string, int>
        {
            ["UNRESOLVED_LOOKUP"] = 1, ["PERMISSION_DENIED"] = 1, ["MISSING_REFERENCE"] = 1
        };
        var result = new ImportResult { Errors = errors };

        var basePath = Path.Combine(_tempDir, "examples");
        await using (var output = new ImportOutputManager(basePath))
        {
            errors.ForEach(output.LogError);
            await output.WriteSummaryAsync(result, null, null);
        }

        File.ReadAllLines($"{basePath}.errors.jsonl")
            .Select(l => JsonDocument.Parse(l).RootElement.TryGetProperty("pattern", out var p) ? p.GetString() : null)
            .Should().Equal(expectedLines);
        ReadPatterns(File.ReadAllText($"{basePath}.summary.json"), "errorPatterns").Should().BeEquivalentTo(expectedCounts);

        var reportPath = Path.Combine(_tempDir, "examples-report.json");
        await ErrorReportWriter.WriteAsync(reportPath, result, null, null);
        var reportJson = File.ReadAllText(reportPath);
        ReadPatterns(reportJson, "summary", "errorPatterns").Should().BeEquivalentTo(expectedCounts);
        using var report = JsonDocument.Parse(reportJson);
        report.RootElement.GetProperty("errors").EnumerateArray()
            .Select(e => e.TryGetProperty("pattern", out var p) ? p.GetString() : null)
            .Should().Equal(expectedLines);
    }

    [Fact]
    public async Task UpdateFault_RepeatedTargetIdCannotAttributeLookupToAnInputIndex()
    {
        var records = Records(3);
        records[2].Id = records[1].Id;
        var parentId = Guid.NewGuid();
        records[1]["parentcustomerid"] = new EntityReference("account", parentId);
        var fake = new FakeBulkDataverse
        {
            TableType = null, // the shared fault stays: a refused batch is not sent again
            BeforeAnswer = FailUpdatesContaining(records[1].Id, $"account With Id = {parentId} Does Not Exist")
        };

        var (_, lines, summary, report) = await ImportAsync(fake, records, ImportMode.Update);

        lines.Select(row => row.GetProperty("recordIndex").GetInt32()).Should().BeEquivalentTo(new[] { 1, 2 });
        lines.Select(row => row.GetProperty("pattern").GetString()).Should().AllBe("UNATTRIBUTED_BATCH_FAULT");
        summary.Should().Equal(new Dictionary<string, int> { ["UNATTRIBUTED_BATCH_FAULT"] = 2 });
        report.Should().BeEquivalentTo(summary);
    }

    [Fact]
    public async Task UpdateMode_MissingLookupTarget_StaysMissingReference()
    {
        // Only the row that submitted a matching table and ID has evidence for a missing lookup.
        var records = Records(3);
        var parentId = Guid.NewGuid();
        records[1]["parentcustomerid"] = new EntityReference("account", parentId);
        records[2]["parentcustomerid"] = new EntityReference(Entity, parentId);
        var fake = new FakeBulkDataverse { TableType = null }; // the shared fault stays: a refused batch is not sent again
        fake.BeforeAnswer = FailUpdatesContaining(records[1].Id, $"Entity 'account' With Id = {parentId} Does Not Exist");

        var (result, errorLines, summaryPatterns, reportPatterns) = await ImportAsync(fake, records, ImportMode.Update);

        foreach (var row in errorLines)
        {
            var expected = row.GetProperty("recordId").GetGuid() == records[1].Id
                ? "MISSING_REFERENCE" : "UNATTRIBUTED_BATCH_FAULT";
            row.GetProperty("pattern").GetString().Should().Be(expected);
        }
        result.Errors.Should().HaveCount(2);
        summaryPatterns.Should().BeEquivalentTo(new Dictionary<string, int>
        {
            ["MISSING_REFERENCE"] = 1, ["UNATTRIBUTED_BATCH_FAULT"] = 1
        });
        reportPatterns.Should().BeEquivalentTo(summaryPatterns);
    }

    [Fact]
    public async Task UpsertMode_SameText_IsNotMissingRecord()
    {
        // Upsert creates a record that is missing, so the importer does not read this as the record being updated.
        var records = Records(3);
        var missingId = records[1].Id;
        var fake = new FakeBulkDataverse { TableType = null }; // the shared fault stays: a refused batch is not sent again
        fake.BeforeAnswer = FailWritesContaining(missingId, $"Entity '{Entity}' With Id = {missingId} Does Not Exist");

        var (result, _, summaryPatterns, _) = await ImportAsync(fake, records, ImportMode.Upsert);

        result.Errors.Should().NotBeEmpty();
        result.Errors.Select(e => ErrorReportWriter.ClassifyError(e)).Should().AllBe("MISSING_REFERENCE");
        summaryPatterns.Should().NotContainKey("MISSING_RECORD");
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(false, false, 1)]
    [InlineData(false, false, 2)]
    [InlineData(false, true, 0)]
    [InlineData(false, true, 1)]
    [InlineData(false, true, 2)]
    [InlineData(true, false, 0)]
    [InlineData(true, false, 1)]
    [InlineData(true, false, 2)]
    [InlineData(true, true, 0)]
    [InlineData(true, true, 1)]
    [InlineData(true, true, 2)]
    public async Task OnlyCountsAttemptedRowsAndConfirmedSuccessesInAllOutputs(bool fallback, bool keepGoing, int fault)
    {
        var timeout = fault != 0;
        int successes = keepGoing ? 2 : 1;
        int attempts = keepGoing ? 3 : 2;
        var records = Records(3);
        var missingId = records[1].Id;
        var fake = new FakeBulkDataverse
        {
            OtherRequests = _ => new UpdateResponse(),
            BeforeAnswer = (request, _) => request switch
            {
                UpdateMultipleRequest => throw NotFoundFault("UpdateMultiple is not enabled on the entity contact"),
                UpdateRequest update when update.Target.Id == missingId && fault == 2 => throw new TimeoutException("No response"),
                UpdateRequest update when update.Target.Id == missingId && timeout => throw new TaskCanceledException("Timed out"),
                UpdateRequest update when update.Target.Id == missingId => throw NotFoundFault($"contact With Id = {missingId} Does Not Exist"),
                _ => Task.CompletedTask
            }
        };

        var (result, lines, _, _) = await ImportAsync(
            fake, records, ImportMode.Update, useBulkApis: fallback, continueOnError: keepGoing);

        fake.Requests.OfType<UpdateRequest>().Select(r => r.Target.Id).Should().Equal(records.Take(attempts).Select(r => r.Id));
        fake.Requests.OfType<UpdateMultipleRequest>().Should().HaveCount(fallback ? 1 : 0);
        result.Success.Should().BeFalse();
        result.RecordsNotAttempted.Should().Be(3 - attempts);
        result.RecordsUnconfirmed.Should().Be(timeout ? 1 : 0);
        result.SourceRecordCount.Should().Be(3);
        result.RecordsImported.Should().Be(successes);
        result.Errors.Should().ContainSingle().Which.RecordId.Should().Be(missingId);
        lines.Should().ContainSingle();
        var row = result.EntityResults.Should().ContainSingle().Which;
        row.NotAttemptedCount.Should().Be(3 - attempts);
        row.UnconfirmedCount.Should().Be(timeout ? 1 : 0);
        row.OutcomeUncertain.Should().Be(timeout, "a rejected row and a row that never ran are not uncertain");
        row.RecordCount.Should().Be(attempts);
        row.SuccessCount.Should().Be(successes);
        row.FailureCount.Should().Be(timeout ? 0 : 1);
        row.Success.Should().BeFalse();
        row.Errors.Should().ContainSingle().Which.Should().BeSameAs(result.Errors.Single());

        using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(_tempDir, "import.summary.json")));
        summary.RootElement.GetProperty("sourceRecordCount").GetInt32().Should().Be(3);
        summary.RootElement.GetProperty("recordsImported").GetInt32().Should().Be(successes);
        summary.RootElement.GetProperty("recordsFailed").GetInt32().Should().Be(timeout ? 0 : 1);
        summary.RootElement.TryGetProperty("recordsUnconfirmed", out _).Should().Be(timeout);
        if (!keepGoing)
            summary.RootElement.GetProperty("recordsNotAttempted").GetInt32().Should().Be(1);
        var entity = summary.RootElement.GetProperty("entities").EnumerateArray().Single();
        entity.GetProperty("recordCount").GetInt32().Should().Be(attempts);
        entity.GetProperty("successCount").GetInt32().Should().Be(successes);
        entity.GetProperty("failureCount").GetInt32().Should().Be(timeout ? 0 : 1);

        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(_tempDir, "report.json")));
        report.RootElement.TryGetProperty("retryManifest", out _).Should().Be(!timeout);
        var totals = report.RootElement.GetProperty("summary");
        if (!keepGoing)
            totals.GetProperty("recordsNotAttempted").GetInt32().Should().Be(1);
        totals.GetProperty("totalRecords").GetInt32().Should().Be(attempts);
        totals.GetProperty("successCount").GetInt32().Should().Be(successes);
        totals.GetProperty("failureCount").GetInt32().Should().Be(timeout ? 0 : 1);
        report.RootElement.GetProperty("entitiesSummary").EnumerateArray().Single()
            .GetProperty("totalRecords").GetInt32().Should().Be(attempts);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, true, true)]
    [InlineData(false, true, false, true)]
    [InlineData(false, true, true, true)]
    [InlineData(true, false, false, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, true)]
    public async Task IndividualClientReleaseFault_PreservesRowAndBothReports(
        bool fallback, bool keepGoing, bool timeout, bool releaseTimeout)
    {
        var records = Records(3);
        var id = records[1].Id;
        var attempts = keepGoing ? 3 : 2;
        var confirmed = attempts - 1;
        var failed = timeout ? 0 : 1;
        var releases = 0;
        var fake = new FakeBulkDataverse
        {
            OtherRequests = _ => new UpdateResponse(),
            BeforeAnswer = (request, _) => request switch
            {
                UpdateMultipleRequest => throw NotFoundFault("UpdateMultiple is not enabled on the entity contact"),
                UpdateRequest update when update.Target.Id == id && timeout => throw new TimeoutException("No response"),
                UpdateRequest update when update.Target.Id == id => throw NotFoundFault($"contact With Id = {id} Does Not Exist"),
                _ => Task.CompletedTask
            },
            OnClientRelease = last =>
            {
                if (last is not UpdateRequest) return ValueTask.CompletedTask;
                Interlocked.Increment(ref releases);
                return ValueTask.FromException(releaseTimeout
                    ? new TaskCanceledException("synthetic client release failure")
                    : new IOException("synthetic client release failure"));
            }
        };

        var (result, lines, _, _) = await ImportAsync(
            fake, records, ImportMode.Update, useBulkApis: fallback, continueOnError: keepGoing);

        releases.Should().Be(1);
        fake.Requests.OfType<UpdateRequest>().Select(r => r.Target.Id).Should().Equal(records.Take(attempts).Select(r => r.Id));
        fake.Requests.OfType<UpdateMultipleRequest>().Should().HaveCount(fallback ? 1 : 0);
        result.Success.Should().BeFalse();
        result.SourceRecordCount.Should().Be(3);
        result.RecordsImported.Should().Be(confirmed);
        result.RecordsUnconfirmed.Should().Be(timeout ? 1 : 0);
        result.RecordsNotAttempted.Should().Be(3 - attempts);
        result.Errors.Should().HaveCount(2);
        result.Errors.Where(e => e.CleanupDiagnostic).Should().ContainSingle().Which.RecordId.Should().BeNull();
        var write = result.Errors.Single(e => !e.CleanupDiagnostic);
        write.Operation.Should().Be("Update");
        write.RecordId.Should().Be(id);
        write.RecordIndex.Should().Be(1);
        write.IsUnconfirmed.Should().Be(timeout);
        if (!timeout) write.ErrorCode.Should().Be(ObjectDoesNotExist);
        var entity = result.EntityResults.Should().ContainSingle().Which;
        entity.RecordCount.Should().Be(attempts);
        entity.SuccessCount.Should().Be(confirmed);
        entity.FailureCount.Should().Be(failed);
        entity.NotAttemptedCount.Should().Be(3 - attempts);
        entity.UnconfirmedCount.Should().Be(timeout ? 1 : 0);

        using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(_tempDir, "import.summary.json")));
        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(_tempDir, "report.json")));
        foreach (var rows in new[] { lines, report.RootElement.GetProperty("errors").EnumerateArray().ToList() })
        {
            rows.Should().HaveCount(2);
            var detail = rows.Single(e => e.TryGetProperty("recordId", out var key) && key.ValueKind == JsonValueKind.String);
            detail.GetProperty("operation").GetString().Should().Be("Update");
            var cleanup = rows.Single(e => e.GetProperty("operation").GetString() == "ReleaseClient");
            cleanup.GetProperty("message").GetString().Should().Contain("synthetic client release failure");
            detail.GetProperty("recordId").GetGuid().Should().Be(id);
            detail.GetProperty("recordIndex").GetInt32().Should().Be(1);
            (detail.TryGetProperty("isUnconfirmed", out var flag) && flag.GetBoolean()).Should().Be(timeout);
        }

        var totals = report.RootElement.GetProperty("summary");
        foreach (var view in new[] { summary.RootElement, totals })
        {
            view.GetProperty("recordsImported").GetInt32().Should().Be(confirmed);
            (view.TryGetProperty("recordsUnconfirmed", out var unknown) ? unknown.GetInt32() : 0).Should().Be(timeout ? 1 : 0);
            (view.TryGetProperty("recordsNotAttempted", out var unsent) ? unsent.GetInt32() : 0).Should().Be(3 - attempts);
        }
        summary.RootElement.GetProperty("recordsFailed").GetInt32().Should().Be(failed);
        totals.GetProperty("totalRecords").GetInt32().Should().Be(attempts);
        totals.GetProperty("successCount").GetInt32().Should().Be(confirmed);
        totals.GetProperty("failureCount").GetInt32().Should().Be(failed);
        summary.RootElement.TryGetProperty("recordsUnconfirmed", out _).Should().Be(timeout);
        report.RootElement.GetProperty("entitiesSummary").EnumerateArray().Single()
            .GetProperty("failureCount").GetInt32().Should().Be(failed);
        report.RootElement.TryGetProperty("retryManifest", out var retry).Should().Be(!timeout);
        if (!timeout)
            retry.GetProperty("failedRecordsByEntity").GetProperty(Entity).EnumerateArray().Single().GetGuid().Should().Be(id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailFast_PreservesEarlierTierCompletedOwnerGroupAndPartialOwnerGroup(bool fallback)
    {
        var records = Records(5);
        var owner = Guid.NewGuid();
        foreach (var i in new[] { 1, 3, 4 })
        {
            records[i]["ownerid"] = new EntityReference("systemuser", owner);
        }
        var missingId = records[3].Id;
        var fake = new FakeBulkDataverse
        {
            OtherRequests = _ => new UpdateResponse(),
            BeforeAnswer = (request, _) => request switch
            {
                UpdateMultipleRequest update when update.Targets.EntityName == Entity =>
                    throw NotFoundFault("UpdateMultiple is not enabled on the entity contact"),
                UpdateRequest update when update.Target.Id == missingId => throw NotFoundFault($"contact With Id = {missingId} Does Not Exist"),
                _ => Task.CompletedTask
            }
        };
        var options = new ImportOptions
        {
            Mode = ImportMode.Update,
            RespectDisablePluginsSetting = false,
            ContinueOnError = false,
            UseBulkApis = fallback,
            ImpersonateOwners = true,
            UserMappings = new UserMappingCollection
            {
                Mappings = new Dictionary<Guid, PPDS.Migration.Models.UserMapping>
                {
                    [owner] = new() { SourceUserId = owner, TargetUserId = Guid.NewGuid() }
                }
            }
        };

        var account = new Entity("account", Guid.NewGuid());
        var lead = new Entity("lead", Guid.NewGuid());
        var data = MultiEntityData(records, new[] { account }, new[] { lead });
        var plan = new ExecutionPlan
        {
            Tiers = new List<ImportTier>
            {
                new() { TierNumber = 0, Entities = new List<string> { "account" } },
                new() { TierNumber = 1, Entities = new List<string> { Entity } },
                new() { TierNumber = 2, Entities = new List<string> { "lead" } }
            },
            DeferredFields = new Dictionary<string, IReadOnlyList<string>>()
        };

        var result = await CreateImporter(fake).ImportAsync(data, plan, options);

        result.SourceRecordCount.Should().Be(7);
        result.TiersProcessed.Should().Be(1, "the second tier stopped after partial writes");
        result.RecordsImported.Should().Be(4);
        result.Errors.Should().ContainSingle().Which.RecordIndex.Should().Be(3);
        result.EntityResults.Should().HaveCount(3);
        result.EntityResults.Single(r => r.EntityLogicalName == "lead").NotAttemptedCount.Should().Be(1);
        result.EntityResults.Single(r => r.EntityLogicalName == "account").SuccessCount.Should().Be(1);
        var contacts = result.EntityResults.Single(r => r.EntityLogicalName == Entity);
        contacts.RecordCount.Should().Be(4);
        contacts.SuccessCount.Should().Be(3);
        contacts.FailureCount.Should().Be(1);
        fake.Requests.OfType<UpdateRequest>().Where(r => r.Target.LogicalName == Entity)
            .Select(r => r.Target.Id).Should().Equal(records[0].Id, records[2].Id, records[1].Id, missingId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailFast_RecordsParallelAttemptsOnceEvenWhenSiblingGetsNoAnswer(bool siblingUnanswered)
    {
        var contacts = Records(3);
        var accounts = Enumerable.Range(0, 3).Select(_ => new Entity("account", Guid.NewGuid())).ToArray();
        var failingIds = new[] { contacts[1].Id, accounts[1].Id };
        var rendezvous = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        var fake = new FakeBulkDataverse { OtherRequests = _ => new UpdateResponse() };
        fake.BeforeAnswer = async (request, _) =>
        {
            if (request is UpdateRequest update && failingIds.Contains(update.Target.Id))
            {
                if (Interlocked.Increment(ref arrived) == 2)
                {
                    rendezvous.SetResult();
                }
                await rendezvous.Task.WaitAsync(TimeSpan.FromMinutes(5));
                if (siblingUnanswered && update.Target.LogicalName == "account")
                    throw new TimeoutException("Response lost");
                throw NotFoundFault($"Missing {update.Target.Id}");
            }
        };
        var reported = new System.Collections.Concurrent.ConcurrentBag<MigrationError>();
        var options = new ImportOptions
        {
            Mode = ImportMode.Update,
            RespectDisablePluginsSetting = false,
            ContinueOnError = false,
            UseBulkApis = false,
            MaxParallelEntities = 2,
            ErrorCallback = reported.Add
        };
        var plan = new ExecutionPlan
        {
            Tiers = new List<ImportTier> { new() { TierNumber = 0, Entities = new List<string> { Entity, "account" } } },
            DeferredFields = new Dictionary<string, IReadOnlyList<string>>()
        };

        var result = await CreateImporter(fake).ImportAsync(MultiEntityData(contacts, accounts), plan, options);

        result.SourceRecordCount.Should().Be(6);
        result.RecordsImported.Should().Be(2);
        result.EntityResults.Should().HaveCount(2);
        result.EntityResults.Should().OnlyContain(r => !r.Success && r.RecordCount == 2 && r.SuccessCount == 1);
        var expected = siblingUnanswered ? new[] { contacts[1].Id } : failingIds;
        result.EntityResults.Sum(r => r.FailureCount).Should().Be(expected.Length);
        result.Errors.Where(e => !e.IsUnconfirmed).Select(e => e.RecordId).Should().BeEquivalentTo(expected);
        result.Errors.Where(e => e.IsUnconfirmed).Select(e => e.RecordId).Should().BeEquivalentTo(failingIds.Except(expected));
        reported.Should().BeEquivalentTo(result.Errors);
        fake.Requests.OfType<UpdateRequest>().Should().HaveCount(4);

        var reportPath = Path.Combine(_tempDir, "report.json");
        await ErrorReportWriter.WriteAsync(reportPath, result, null, null);
        using var report = JsonDocument.Parse(File.ReadAllText(reportPath));
        var totals = report.RootElement.GetProperty("summary");
        totals.GetProperty("totalRecords").GetInt32().Should().Be(4);
        totals.GetProperty("successCount").GetInt32().Should().Be(2);
        totals.GetProperty("failureCount").GetInt32().Should().Be(expected.Length);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BulkInterruption_PreservesProbeAndOnlyDispatchedRows(bool interruptedAfterDispatch, bool timeout)
    {
        var fake = new FakeBulkDataverse();
        fake.BeforeAnswer = (_, attempt) =>
        {
            if (!interruptedAfterDispatch)
            {
                FailNextClientAcquisition(fake);
            }
            if (attempt == 2)
            {
                if (timeout) throw new TimeoutException("Response lost");
                throw new TaskCanceledException("Response lost");
            }
            return Task.CompletedTask;
        };
        var (result, lines, _, _) = await ImportAsync(fake, Records(2), ImportMode.Update);
        var attempts = interruptedAfterDispatch ? 2 : 1;

        result.Success.Should().BeFalse();
        result.RecordsImported.Should().Be(1);
        var entity = result.EntityResults.Should().ContainSingle().Which;
        entity.Success.Should().BeFalse();
        entity.RecordCount.Should().Be(attempts);
        entity.SuccessCount.Should().Be(1);
        entity.FailureCount.Should().Be(0);
        fake.Requests.OfType<UpdateMultipleRequest>().Should().HaveCount(attempts);
        lines.Should().ContainSingle();
        lines.Single().TryGetProperty("isUnconfirmed", out _).Should().Be(interruptedAfterDispatch);
        if (interruptedAfterDispatch)
        {
            result.Errors.Single().IsUnconfirmed.Should().BeTrue();
            result.Errors.Single().RecordIndex.Should().Be(1);
        }

        using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(_tempDir, "import.summary.json")));
        summary.RootElement.GetProperty("recordsImported").GetInt32().Should().Be(1);
        summary.RootElement.GetProperty("recordsFailed").GetInt32().Should().Be(0);
        summary.RootElement.GetProperty("entities")[0].GetProperty("recordCount").GetInt32().Should().Be(attempts);
        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(_tempDir, "report.json")));
        var totals = report.RootElement.GetProperty("summary");
        totals.GetProperty("totalRecords").GetInt32().Should().Be(attempts);
        totals.GetProperty("successCount").GetInt32().Should().Be(1);
        totals.GetProperty("failureCount").GetInt32().Should().Be(0);
        report.RootElement.TryGetProperty("retryManifest", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SiblingStop_PreservesEarlierContinuedFaultOnceAtInputIndex(bool grouped)
    {
        var contacts = Records(5);
        var accounts = new[] { new Entity("account", Guid.NewGuid()), new Entity("account", Guid.NewGuid()) };
        var owner = Guid.NewGuid();
        foreach (var i in new[] { 1, 2, 4 })
        {
            contacts[i]["ownerid"] = new EntityReference("systemuser", owner);
        }
        var fault = contacts[2].Id;
        var interrupted = contacts[grouped ? 4 : 3].Id;
        var inFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeBulkDataverse { OtherRequests = _ => new UpdateResponse() };
        fake.BeforeAnswer = async (request, _) =>
        {
            if (request is UpdateMultipleRequest bulk)
            {
                if (bulk.Targets.EntityName == Entity)
                {
                    throw NotFoundFault("UpdateMultiple is not enabled on the entity contact");
                }
                await inFlight.Task.WaitAsync(TimeSpan.FromMinutes(5));
                FailNextClientAcquisition(fake);
            }
            if (request is UpdateRequest row && row.Target.Id == fault)
            {
                throw NotFoundFault($"contact With Id = {fault} Does Not Exist");
            }
            if (request is UpdateRequest next && next.Target.Id == interrupted)
            {
                var workerToken = Assert.IsType<CancellationToken>(fake.Pool.Invocations
                    .First(call => call.Method.Name == "GetClientAsync").Arguments[2]);
                inFlight.SetResult();
                await Task.Delay(TimeSpan.FromMinutes(5), workerToken);
            }
        };
        var plan = new ExecutionPlan
        {
            Tiers = new List<ImportTier> { new() { TierNumber = 0, Entities = new List<string> { Entity, "account" } } },
            DeferredFields = new Dictionary<string, IReadOnlyList<string>>()
        };
        var path = Path.Combine(_tempDir, "interrupted");
        ImportResult result;
        await using (var output = new ImportOutputManager(path))
        {
            var options = new ImportOptions
            {
                Mode = ImportMode.Update,
                RespectDisablePluginsSetting = false,
                ContinueOnError = true,
                UseBulkApis = true,
                MaxParallelEntities = 2,
                ImpersonateOwners = grouped,
                UserMappings = new UserMappingCollection
                {
                    Mappings = new Dictionary<Guid, PPDS.Migration.Models.UserMapping>
                    {
                        [owner] = new() { SourceUserId = owner, TargetUserId = Guid.NewGuid() }
                    }
                },
                ErrorCallback = output.LogError
            };
            result = await CreateImporter(fake).ImportAsync(MultiEntityData(contacts, accounts), plan, options);
            await output.WriteSummaryAsync(result, null, null);
        }

        var attemptedContacts = grouped ? 5 : 4;
        result.Success.Should().BeFalse();
        result.RecordsImported.Should().Be(attemptedContacts - 1, "all but two contacts plus the account probe were confirmed");
        var entity = result.EntityResults.Single(e => e.EntityLogicalName == Entity);
        entity.RecordCount.Should().Be(attemptedContacts);
        entity.FailureCount.Should().Be(1);
        var unanswered = result.Errors.Where(e => e.IsUnconfirmed).Should().ContainSingle().Which;
        unanswered.RecordId.Should().Be(interrupted);
        unanswered.RecordIndex.Should().Be(grouped ? 4 : 3);
        var preserved = result.Errors.Where(e => e.RecordId.HasValue && !e.IsUnconfirmed).Should().ContainSingle().Which;
        preserved.RecordId.Should().Be(fault);
        preserved.ErrorCode.Should().Be(ObjectDoesNotExist);
        preserved.RecordIndex.Should().Be(2);
        entity.Errors.Should().BeEquivalentTo(new[] { preserved, unanswered });
        var rows = File.ReadAllLines($"{path}.errors.jsonl").Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Where(row => row.TryGetProperty("recordId", out _));
        rows.Select(row => row.GetProperty("recordIndex").GetInt32()).Should().BeEquivalentTo(new[] { 2, unanswered.RecordIndex!.Value });
        using var summary = JsonDocument.Parse(File.ReadAllText($"{path}.summary.json"));
        summary.RootElement.GetProperty("recordsFailed").GetInt32().Should().Be(1);
        summary.RootElement.GetProperty("recordsUnconfirmed").GetInt32().Should().Be(1);
        var reportPath = Path.Combine(_tempDir, "report.json");
        await ErrorReportWriter.WriteAsync(reportPath, result, null, null);
        using var report = JsonDocument.Parse(File.ReadAllText(reportPath));
        report.RootElement.GetProperty("summary").GetProperty("totalRecords").GetInt32().Should().Be(attemptedContacts + 1);
        report.RootElement.GetProperty("summary").GetProperty("failureCount").GetInt32().Should().Be(1);
        report.RootElement.GetProperty("retryManifest").GetProperty("failedRecordsByEntity")
            .GetProperty(Entity).EnumerateArray().Single().GetGuid().Should().Be(fault);
    }

    private static void FailNextClientAcquisition(FakeBulkDataverse fake, Exception? failure = null) =>
        fake.Pool.Setup(pool => pool.GetClientAsync(
                It.IsAny<DataverseClientOptions>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure ?? new InvalidOperationException("Unable to acquire next client"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Timeout_ExcludesOnlyUnconfirmedWritesFromRetryAndRetainsDefiniteFault(bool continueOnError)
    {
        var records = Records(3);
        var fake = new FakeBulkDataverse
        {
            OtherRequests = _ => new UpdateResponse(),
            BeforeAnswer = (_, attempt) => attempt switch
            {
                1 => throw new TimeoutException("Response interrupted"),
                2 => throw NotFoundFault("The server rejected a field named timeout"),
                _ => Task.CompletedTask
            }
        };
        var (result, lines, summary, report) = await ImportAsync(
            fake, records, ImportMode.Update, useBulkApis: false, continueOnError: continueOnError);

        result.Success.Should().BeFalse();
        result.RecordsImported.Should().Be(continueOnError ? 1 : 0);
        var uncertain = result.Errors.Single(error => error.IsUnconfirmed);
        uncertain.RecordId.Should().Be(records[0].Id);
        JsonSerializer.Serialize(uncertain).Should().Contain("\"IsUnconfirmed\":true");
        lines[0].GetProperty("isUnconfirmed").GetBoolean().Should().BeTrue();
        lines[0].GetProperty("pattern").GetString().Should().Be("UNCONFIRMED_WRITE");
        summary["UNCONFIRMED_WRITE"].Should().Be(1);
        report.Should().BeEquivalentTo(summary);
        using var detail = JsonDocument.Parse(File.ReadAllText(Path.Combine(_tempDir, "report.json")));
        var rows = detail.RootElement.GetProperty("errors").EnumerateArray()
            .ToDictionary(row => row.GetProperty("recordId").GetGuid());
        rows[records[0].Id].GetProperty("isUnconfirmed").GetBoolean().Should().BeTrue();
        if (continueOnError)
        {
            lines[1].TryGetProperty("isUnconfirmed", out _).Should().BeFalse();
            rows[records[1].Id].TryGetProperty("isUnconfirmed", out _).Should().BeFalse();
            detail.RootElement.GetProperty("retryManifest").GetProperty("failedRecordsByEntity")
                .GetProperty(Entity).EnumerateArray().Single().GetGuid().Should().Be(records[1].Id);
        }
        else
        {
            detail.RootElement.TryGetProperty("retryManifest", out _).Should().BeFalse();
        }
        fake.Requests.Should().HaveCount(continueOnError ? 3 : 1);
    }

    [Fact]
    public async Task RetryManifest_UnconfirmedVetoesSameKeyAcrossRowsButNotDifferentTables()
    {
        var id = Guid.NewGuid();
        var definite = Guid.NewGuid();
        var result = new ImportResult
        {
            Errors = new[]
            {
                new MigrationError { EntityLogicalName = "CONTACT", RecordId = id },
                new MigrationError { EntityLogicalName = Entity, RecordId = id, IsUnconfirmed = true },
                new MigrationError { EntityLogicalName = Entity, RecordId = definite },
                new MigrationError { EntityLogicalName = "account", RecordId = id }
            }
        };
        var path = Path.Combine(_tempDir, "mixed.json");
        await ErrorReportWriter.WriteAsync(path, result, null, null);
        using var report = JsonDocument.Parse(File.ReadAllText(path));
        var retry = report.RootElement.GetProperty("retryManifest").GetProperty("failedRecordsByEntity");
        retry.EnumerateObject().Should().HaveCount(2);
        retry.GetProperty(Entity).EnumerateArray().Single().GetGuid().Should().Be(definite);
        retry.GetProperty("account").EnumerateArray().Single().GetGuid().Should().Be(id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Timeout_ConsoleAndJsonRequireVerificationBeforeRetry(bool continueOnError)
    {
        var options = new ImportOptions
        {
            Mode = ImportMode.Update,
            UseBulkApis = false,
            ContinueOnError = continueOnError,
            RespectDisablePluginsSetting = false
        };
        var fake = new FakeBulkDataverse { BeforeAnswer = (_, _) => throw new TimeoutException("Response lost") };
        var original = Console.Error;
        using var captured = new StringWriter();
        try
        {
            Console.SetError(captured);
            await CreateImporter(fake).ImportAsync(Data(Records(1)), Plan(), options, new ConsoleProgressReporter());
        }
        finally
        {
            Console.SetError(original);
        }
        captured.ToString().Should().Contain("Verify the target before retrying").And.NotContain("Imported: 1");
        using var json = new StringWriter();
        await CreateImporter(fake).ImportAsync(Data(Records(1)), Plan(), options, new JsonProgressReporter(json));
        using var last = JsonDocument.Parse(json.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Last());
        if (continueOnError)
        {
            last.RootElement.GetProperty("unconfirmedCount").GetInt32().Should().Be(1);
            last.RootElement.GetProperty("failureCount").GetInt32().Should().Be(0);
            last.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
        }
        else
        {
            last.RootElement.GetProperty("isUnconfirmed").GetBoolean().Should().BeTrue();
        }
    }

    [Fact]
    public void UnconfirmedWrite_IsNeverMarkedWrittenAndPreservesConfirmedSibling()
    {
        var records = Records(2);
        var writes = new WrittenRecordSet();
        writes.MarkWritten(Entity, records, new BulkOperationResult
        {
            SuccessCount = 1,
            FailureCount = 1,
            Errors = new[] { new BulkOperationError { Index = 1, RecordId = records[1].Id, IsUnconfirmed = true } }
        });

        writes.Contains(Entity, records[0].Id).Should().BeTrue();
        writes.Contains(Entity, records[1].Id).Should().BeFalse();
        writes.IsUnknown(Entity, records[1].Id).Should().BeTrue();
    }

    [Fact]
    public async Task Console_UsesConfirmedImportsWhenSystemUserIsFilteredAndAnotherWriteTimesOut()
    {
        var users = new[]
        {
            new Entity("systemuser", Guid.NewGuid()) { ["fullname"] = "SYSTEM" },
            new Entity("systemuser", Guid.NewGuid()) { ["fullname"] = "Test User" }
        };
        var plan = new ExecutionPlan
        {
            Tiers = new List<ImportTier> { new() { TierNumber = 0, Entities = new List<string> { "systemuser" } } },
            DeferredFields = new Dictionary<string, IReadOnlyList<string>>()
        };
        var fake = new FakeBulkDataverse { BeforeAnswer = (_, _) => throw new TimeoutException("Response lost") };
        var options = new ImportOptions
        {
            Mode = ImportMode.Update,
            UseBulkApis = false,
            ContinueOnError = true,
            RespectDisablePluginsSetting = false
        };
        var original = Console.Error;
        using var captured = new StringWriter();
        try
        {
            Console.SetError(captured);
            var result = await CreateImporter(fake, new SystemUserHandler()).ImportAsync(
                MultiEntityData(users), plan, options, new ConsoleProgressReporter());
            result.RecordsImported.Should().Be(0);
            result.Errors.Should().ContainSingle().Which.RecordId.Should().Be(users[1].Id);
        }
        finally
        {
            Console.SetError(original);
        }
        captured.ToString().Should().Contain("Source: 2 | Imported: 0").And.Contain("1 write(s) unconfirmed");
        fake.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaterAcquisitionFailure_RetainsCompletedBatchesAndUnconfirmedRetryVeto(bool parallel)
    {
        // Probe + four equal batches. The final acquisition fails before any request is sent.
        // Duplicate the first ID of each batch so the uncertain result vetoes that key even
        // when a different batch has a definite fault for it. Parallel order is immaterial.
        var records = Records(401);
        var repeated = Guid.NewGuid();
        for (var i = 1; i < records.Count; i += 100) records[i].Id = repeated;
        var fake = new FakeBulkDataverse(parallelism: parallel ? 2 : 1);
        var client = await fake.Pool.Object.GetClientAsync();
        var acquisitions = 0;
        // A failed acquisition stops the batches that have a client and have not sent their request yet, so it waits
        // here until all of them have. PeerAcquisitionFailure_CountsTheBatchItStopsAsNotAttempted covers that stop.
        var allSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Pool.Setup(pool => pool.GetClientAsync(
                It.IsAny<DataverseClientOptions>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (Interlocked.Increment(ref acquisitions) <= 6)
                {
                    return client; // two pool-info calls, probe, three batches
                }

                await allSent.Task.WaitAsync(TimeSpan.FromMinutes(5));
                throw new HttpRequestException("Cannot acquire another client");
            });
        fake.BeforeAnswer = (_, attempt) =>
        {
            switch (attempt)
            {
                case 3:
                    throw new TimeoutException("Response lost");
                case 4:
                    allSent.TrySetResult();
                    throw NotFoundFault("Missing target");
                default:
                    return Task.CompletedTask;
            }
        };

        var (result, lines, _, _) = await ImportAsync(fake, records, ImportMode.Update);

        result.Success.Should().BeFalse();
        fake.Requests.OfType<UpdateMultipleRequest>().Should().HaveCount(4);
        result.RecordsImported.Should().Be(101);
        var entity = result.EntityResults.Should().ContainSingle().Which;
        entity.RecordCount.Should().Be(301);
        entity.SuccessCount.Should().Be(101);
        entity.FailureCount.Should().Be(100);
        result.Errors.Where(error => error.RecordId == null).Should().ContainSingle()
            .Which.Message.Should().Contain("Connection failure after 3 attempts");
        entity.Errors.Should().HaveCount(200);
        entity.Errors.Count(error => error.IsUnconfirmed).Should().Be(100);
        entity.Errors.Should().OnlyContain(error => error.RecordIndex.HasValue
            && records[error.RecordIndex.Value].Id == error.RecordId);
        lines.Should().HaveCount(201);
        using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(_tempDir, "import.summary.json")));
        summary.RootElement.GetProperty("recordsImported").GetInt32().Should().Be(101);
        summary.RootElement.GetProperty("recordsFailed").GetInt32().Should().Be(100);
        summary.RootElement.GetProperty("recordsUnconfirmed").GetInt32().Should().Be(100);
        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(_tempDir, "report.json")));
        report.RootElement.GetProperty("summary").GetProperty("totalRecords").GetInt32().Should().Be(301);
        var retry = report.RootElement.GetProperty("retryManifest").GetProperty("failedRecordsByEntity")
            .GetProperty(Entity).EnumerateArray().Select(row => row.GetGuid()).ToArray();
        retry.Should().HaveCount(99).And.NotContain(repeated);
        retry.Should().BeEquivalentTo(entity.Errors.Where(e => !e.IsUnconfirmed && e.RecordId != repeated)
            .Select(e => e.RecordId!.Value));
    }

    [Fact]
    public async Task PeerAcquisitionFailure_CountsTheBatchItStopsAsNotAttempted()
    {
        // Probe + four equal batches, two at a time. One batch has its client but has not sent its request when the
        // other cannot get one. It must not be sent, and its rows must be reported as never sent.
        var records = Records(401);
        var fake = new FakeBulkDataverse(parallelism: 2);
        var client = await fake.Pool.Object.GetClientAsync();
        var acquisitions = 0;
        fake.Pool.Setup(pool => pool.GetClientAsync(
                It.IsAny<DataverseClientOptions>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (DataverseClientOptions? _, string? _, CancellationToken ct) =>
            {
                switch (Interlocked.Increment(ref acquisitions))
                {
                    case <= 5: // two pool-info calls, probe, two batches
                        return client;
                    case 6: // the third batch gets its client just as the fourth one's failure stops the run
                        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        await using (ct.Register(() => stopped.TrySetResult()))
                        {
                            await stopped.Task.WaitAsync(TimeSpan.FromMinutes(5), CancellationToken.None);
                        }

                        return client;
                    default:
                        throw new HttpRequestException("Cannot acquire another client");
                }
            });

        var (result, _, _, _) = await ImportAsync(fake, records, ImportMode.Update);

        result.Success.Should().BeFalse();
        var sent = fake.Requests.OfType<UpdateMultipleRequest>().SelectMany(r => r.Targets.Entities).Select(e => e.Id).ToList();
        sent.Should().HaveCount(201).And.OnlyHaveUniqueItems();
        var entity = result.EntityResults.Should().ContainSingle().Which;
        (entity.SuccessCount, entity.FailureCount, entity.UnconfirmedCount, entity.NotAttemptedCount).Should().Be((201, 0, 0, 100));
        // The other 100 rows are the batch without a client: the error below, which names no rows.
        result.RecordsImported.Should().Be(201);
        result.Errors.Should().ContainSingle().Which.Message.Should().Contain("Connection failure after 3 attempts");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AcquisitionFaultAfterTimeout_ReportsUnconfirmedWithoutInventingUnsentRows(
        bool serviceProtection, bool json)
    {
        var records = Records(102); // one successful probe, 100 unconfirmed writes, one unsent row
        Exception acquisition = serviceProtection
            ? new PPDS.Dataverse.Resilience.ServiceProtectionException("Acquisition throttled")
            : new TimeoutException("Acquisition timed out");
        var fake = new FakeBulkDataverse();
        fake.BeforeAnswer = (_, attempt) =>
        {
            if (attempt == 2)
            {
                FailNextClientAcquisition(fake, acquisition);
                throw new TimeoutException("Response lost");
            }
            return Task.CompletedTask;
        };
        var options = new ImportOptions
        {
            Mode = ImportMode.Update,
            RespectDisablePluginsSetting = false,
            UseBulkApis = true,
            ContinueOnError = true
        };
        using var captured = new StringWriter();
        var original = Console.Error;
        ImportResult result;
        try
        {
            Console.SetError(captured);
            IProgressReporter progress = json ? new JsonProgressReporter(captured) : new ConsoleProgressReporter();
            result = await CreateImporter(fake).ImportAsync(Data(records), Plan(), options, progress);
        }
        finally
        {
            Console.SetError(original);
        }

        fake.Requests.Should().HaveCount(2);
        result.Success.Should().BeFalse();
        result.RecordsImported.Should().Be(1);
        var entity = result.EntityResults.Should().ContainSingle().Which;
        entity.RecordCount.Should().Be(101);
        entity.FailureCount.Should().Be(0);
        result.Errors.Should().NotContain(error => error.RecordId == records[101].Id);
        result.Errors.Count(error => error.IsUnconfirmed).Should().Be(100);
        result.Errors.Single(error => !error.IsUnconfirmed).Message.Should().Contain(acquisition.Message);
        var output = captured.ToString();
        output.Should().Contain(acquisition.Message).And.Contain("before retrying");
        if (json)
        {
            var events = output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
            events.Should().NotContain(e => e.GetProperty("phase").GetString() == "complete");
            var stop = events.Single(e => e.GetProperty("phase").GetString() == "error");
            stop.GetProperty("unconfirmedCount").GetInt32().Should().Be(100);
            stop.GetProperty("guidance").GetString().Should().Contain("Verify");
        }
        else
        {
            output.Should().Contain("100 write(s) unconfirmed").And.NotContain("100 failed")
                .And.NotContain("completed with errors");
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    [InlineData(false, 3)]
    public async Task TypedTransportFailure_IsUnconfirmedWithOneSendAndNoRetryCandidate(bool bulk, int shape)
    {
        var records = Records(1);
        var socket = new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.TimedOut);
        Exception failure = shape switch
        {
            0 => new HttpRequestException("Transport interrupted", new TimeoutException()),
            1 => socket,
            2 => new HttpRequestException("Transport interrupted", socket),
            _ => new System.ServiceModel.CommunicationException("Connection lost", new HttpRequestException(
                "Transport interrupted", new HttpIOException(HttpRequestError.ResponseEnded)))
        };
        var fake = new FakeBulkDataverse
        {
            OtherRequests = _ => new UpdateResponse(),
            BeforeAnswer = (_, attempt) => attempt == 1 ? throw failure : Task.CompletedTask
        };
        var (result, lines, _, _) = await ImportAsync(fake, records, ImportMode.Update, useBulkApis: bulk);

        fake.Requests.Should().ContainSingle();
        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.IsUnconfirmed.Should().BeTrue();
        result.EntityResults.Single().FailureCount.Should().Be(0);
        lines.Single().GetProperty("pattern").GetString().Should().Be("UNCONFIRMED_WRITE");
        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(_tempDir, "report.json")));
        report.RootElement.TryGetProperty("retryManifest", out _).Should().BeFalse();
    }

    private static MigrationData MultiEntityData(params IReadOnlyList<Entity>[] groups) => new()
    {
        Schema = new MigrationSchema
        {
            Entities = groups.Select(group => group[0].LogicalName)
                .Select(name => new EntitySchema { LogicalName = name, PrimaryIdField = $"{name}id", DisplayName = name })
                .ToList()
        },
        EntityData = groups.ToDictionary(group => group[0].LogicalName)
    };

    private async Task<(ImportResult Result, List<JsonElement> ErrorLines, Dictionary<string, int> SummaryPatterns, Dictionary<string, int> ReportPatterns)>
        ImportAsync(FakeBulkDataverse fake, List<Entity> records, ImportMode mode, bool useBulkApis = true, bool continueOnError = true)
    {
        var basePath = Path.Combine(_tempDir, "import");
        var importer = CreateImporter(fake);
        ImportResult result;

        await using (var output = new ImportOutputManager(basePath))
        {
            var options = new ImportOptions
            {
                RespectDisablePluginsSetting = false,
                Mode = mode,
                UseBulkApis = useBulkApis,
                ContinueOnError = continueOnError,
                ErrorCallback = output.LogError
            };

            result = await importer.ImportAsync(Data(records), Plan(), options);
            await output.WriteSummaryAsync(result, null, null);
        }

        var errorLines = File.ReadAllLines($"{basePath}.errors.jsonl")
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToList();

        var summaryPatterns = ReadPatterns(File.ReadAllText($"{basePath}.summary.json"), "errorPatterns");

        var reportPath = Path.Combine(_tempDir, "report.json");
        await ErrorReportWriter.WriteAsync(reportPath, result, null, null);
        var reportPatterns = ReadPatterns(File.ReadAllText(reportPath), "summary", "errorPatterns");

        return (result, errorLines, summaryPatterns, reportPatterns);
    }

    private static Dictionary<string, int> ReadPatterns(string json, params string[] path)
    {
        using var doc = JsonDocument.Parse(json);
        var element = doc.RootElement;
        foreach (var name in path)
        {
            element = element.GetProperty(name);
        }

        return element.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt32());
    }

    private static Func<OrganizationRequest, int, Task> FailUpdatesContaining(Guid id, string message) =>
        (request, _) => request is UpdateMultipleRequest update && update.Targets.Entities.Any(e => e.Id == id)
            ? throw NotFoundFault(message)
            : Task.CompletedTask;

    private static Func<OrganizationRequest, int, Task> FailWritesContaining(Guid id, string message) =>
        (request, _) => request.Parameters.TryGetValue("Targets", out var targets)
                        && targets is EntityCollection collection
                        && collection.Entities.Any(e => e.Id == id)
            ? throw NotFoundFault(message)
            : Task.CompletedTask;

    private static FaultException<OrganizationServiceFault> NotFoundFault(string message)
    {
        var fault = new OrganizationServiceFault { ErrorCode = ObjectDoesNotExist, Message = message };
        return new FaultException<OrganizationServiceFault>(fault, new FaultReason(message));
    }

    private static List<Entity> Records(int count) =>
        Enumerable.Range(0, count)
            .Select(i => new Entity(Entity, Guid.NewGuid()) { ["lastname"] = $"r{i}" })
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

    private static TieredImporter CreateImporter(FakeBulkDataverse fake, params IRecordFilter[] filters)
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
            recordFilters: filters,
            migrationOptions: null,
            pluginStepManager: new Mock<IPluginStepManager>().Object,
            logger: null);
    }
}
