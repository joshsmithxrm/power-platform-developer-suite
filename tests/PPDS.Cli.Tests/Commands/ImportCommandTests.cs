using System.Text.Json;
using PPDS.Migration.Progress;
using System.CommandLine;
using System.CommandLine.Parsing;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands;

[Collection(nameof(ConsoleCaptureCollection))]
public class ImportCommandTests : IDisposable
{
    private readonly Command _command;
    private readonly string _tempDataFile;

    public ImportCommandTests()
    {
        _command = ImportCommand.Create();

        // Create temp data file for parsing tests
        _tempDataFile = Path.Combine(Path.GetTempPath(), $"test-data-{Guid.NewGuid()}.zip");
        File.WriteAllBytes(_tempDataFile, [0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]); // Empty ZIP
    }

    public void Dispose()
    {
        if (File.Exists(_tempDataFile))
            File.Delete(_tempDataFile);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReportBaseMustNotBeAnInput(bool mapping)
    {
        var other = Path.GetTempFileName();
        try
        {
            var report = mapping ? other : _tempDataFile;
            var result = _command.Parse(new[] { "--data", _tempDataFile, "--user-mapping", other, "--error-report", report });
            Assert.Contains(result.Errors, error => error.Message.Contains("--error-report"));
        }
        finally
        {
            File.Delete(other);
        }
    }

    [Fact]
    public void ReportOption_ParsingDoesNotCreateOutput()
    {
        var report = Path.ChangeExtension(_tempDataFile, ".json");
        var result = _command.Parse(new[] { "--data", _tempDataFile, "--error-report", report });
        Assert.Empty(result.Errors);
        Assert.False(File.Exists(Path.ChangeExtension(report, ".errors.jsonl")));
        Assert.False(File.Exists(Path.ChangeExtension(report, ".progress.log")));
        Assert.False(File.Exists(Path.ChangeExtension(report, ".summary.json")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReportCompletion_PublishesOneTerminalEventAfterFileOutcome(bool written)
    {
        using var log = new StringWriter();
        var reporting = new ImportCommand.ReportCompletion(new JsonProgressReporter(log));
        reporting.Report(new ProgressEventArgs
        {
            Phase = MigrationPhase.Complete, Message = "Re-enabling 2 plugin steps..."
        });
        // Operation counts can include deferred updates and omit a failed file upload.
        reporting.Complete(new MigrationResult { Success = true, SuccessCount = 7, FailureCount = 0 });
        reporting.Result = new PPDS.Migration.Import.ImportResult { RecordsImported = 5, RecordsUpdated = 2 };
        Assert.Empty(log.ToString());
        if (!written) reporting.ReportFailure(new IOException("private-output-path"));
        reporting.Publish();
        reporting.Publish();

        using var result = JsonDocument.Parse(log.ToString());
        var terminal = result.RootElement;
        Assert.Equal(written ? "complete" : "error", terminal.GetProperty("phase").GetString());
        if (written)
        {
            Assert.Equal(7, terminal.GetProperty("successCount").GetInt32());
        }
        else
        {
            var context = terminal.GetProperty("context").GetString();
            Assert.Contains("Reported imported record count so far: 5", context);
            Assert.Contains("Successful deferred updates: 2", context);
            Assert.DoesNotContain("7 successful", context);
            Assert.DoesNotContain("0 failed", context);
            Assert.Contains("Check the target before retrying", context);
            Assert.DoesNotContain("private-output-path", log.ToString());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReportCompletion_ImportFailureIsPreservedWhenSummaryFails(bool summaryFailed)
    {
        using var log = new StringWriter();
        var reporting = new ImportCommand.ReportCompletion(new JsonProgressReporter(log));
        reporting.Error(new InvalidOperationException("Initial import failure"), "Import failed");
        reporting.Result = new PPDS.Migration.Import.ImportResult
        {
            RecordsImported = 4, UnresolvedLookupFailures = 1, UnresolvedLookupsSkipped = 2
        };
        Assert.Empty(log.ToString());
        if (summaryFailed) reporting.ReportFailure(new IOException("private-output-path"));
        reporting.Publish();
        Assert.False(reporting.HasOutcome);

        using var result = JsonDocument.Parse(log.ToString());
        var terminal = result.RootElement;
        Assert.Equal("error", terminal.GetProperty("phase").GetString());
        Assert.Equal("Initial import failure", terminal.GetProperty("message").GetString());
        var context = terminal.GetProperty("context").GetString();
        Assert.Contains("Check the target before retrying", context);
        Assert.Contains("Reported imported record count so far: 4", context);
        Assert.Contains("Records that failed due to unresolved lookups: 1", context);
        Assert.Contains("Skipped unresolved lookups: 2", context);
        if (summaryFailed) Assert.Contains("incomplete", context);
        Assert.DoesNotContain("private-output-path", log.ToString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ReportCompletion_BrokenErrorWriter_PreservesLookupStop(bool json, bool continueOnError)
    {
        var root = Directory.CreateTempSubdirectory("ppds-error-stream-");
        using var log = new StringWriter();
        var previous = Console.Error;
        try
        {
            var calls = 0;
            var diskError = new IOException("private-output-path");
            using var outputManager = new ImportOutputManager(Path.Combine(root.FullName, "run"), (_, _) =>
            {
                if (++calls == 1)
                    throw diskError;
            });
            var failure = Assert.ThrowsAny<IOException>(() => outputManager.LogError(new MigrationError()));
            Assert.Equal(diskError.HResult, failure.HResult);
            Assert.DoesNotContain("private-output-path", failure.ToString());

            Console.SetError(log);
            var reporting = new ImportCommand.ReportCompletion(
                json ? new JsonProgressReporter(log) : new ConsoleProgressReporter());
            reporting.Error(continueOnError ? failure :
                new InvalidOperationException("Import stopped after the records were written"), "Import failed");
            if (continueOnError)
                Assert.ThrowsAny<IOException>(() => outputManager.LogError(new MigrationError()));
            Assert.Equal(1, calls);
            var partial = Assert.IsAssignableFrom<IProgress<PPDS.Migration.Import.ImportResult>>(reporting);
            partial.Report(new PPDS.Migration.Import.ImportResult { RecordsImported = 3, UnresolvedLookupFailures = 2 });
            Assert.True(reporting.HasOutcome);
            Assert.Empty(log.ToString());
            reporting.ReportFailure(new IOException("private-output-path"));
            reporting.Publish();

            var output = log.ToString();
            if (json)
            {
                using var terminal = JsonDocument.Parse(output);
                Assert.Equal("error", terminal.RootElement.GetProperty("phase").GetString());
            }
            else
            {
                Assert.Single(output.Split(Environment.NewLine), line => line.StartsWith("ERROR:", StringComparison.Ordinal));
            }
            Assert.Contains(continueOnError ? "Could not write the import error report" :
                "Import stopped after the records were written", output);
            Assert.Contains("Reported imported record count so far: 3", output);
            Assert.Contains("Records that failed due to unresolved lookups: 2", output);
            Assert.Contains("Report output is incomplete", output);
            Assert.Contains("Check the target before retrying with a fresh report name", output);
            Assert.DoesNotContain("private-output-path", output);
            Assert.False(reporting.HasOutcome);
        }
        finally
        {
            Console.SetError(previous);
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ReportCompletion_LateSummaryCollision_PreservesKnownFailures(bool json, bool failed)
    {
        var root = Directory.CreateTempSubdirectory("ppds-report-collision-");
        using var log = new StringWriter();
        var previous = Console.Error;
        try
        {
            Console.SetError(log);
            using var output = new ImportOutputManager(Path.Combine(root.FullName, "run"));
            output.LogProgress("Starting import");
            output.LogError(new MigrationError { Message = "File upload failed" });
            File.WriteAllText(output.SummaryPath, "existing summary");

            var reporting = new ImportCommand.ReportCompletion(
                json ? new JsonProgressReporter(log) : new ConsoleProgressReporter());
            reporting.Complete(new MigrationResult { Success = !failed, SuccessCount = 2, FailureCount = failed ? 3 : 0 });
            var result = new PPDS.Migration.Import.ImportResult
            {
                Success = !failed,
                RecordsImported = 1,
                RecordsUpdated = 1,
                RelationshipsProcessed = 3,
                RelationshipsFailed = failed ? 2 : 0,
                EntityResults = [new PPDS.Migration.Import.EntityImportResult { SuccessCount = 1, FailureCount = failed ? 1 : 0 }]
            };
            reporting.Result = result;
            var collision = await Assert.ThrowsAsync<IOException>(() => output.WriteSummaryAsync(result, null, null));
            reporting.ReportFailure(collision);
            reporting.Publish();

            if (json)
            {
                using var terminal = JsonDocument.Parse(log.ToString());
                Assert.Equal("error", terminal.RootElement.GetProperty("phase").GetString());
            }
            if (failed)
            {
                Assert.Contains("Import reported errors", log.ToString());
                Assert.Contains("Failed entity writes: 1", log.ToString());
                Assert.Contains("Association targets reported failed: 2", log.ToString());
            }
            else
            {
                Assert.Contains("Failed entity writes: 0 among completed entities", log.ToString());
            }
            Assert.Contains("Successful deferred updates: 1", log.ToString());
            Assert.Contains("Association targets reported successful: 3", log.ToString());
            Assert.Equal("existing summary", File.ReadAllText(output.SummaryPath));
            Assert.Contains("Reported imported record count so far: 1", log.ToString());
            Assert.DoesNotContain("0 failed", log.ToString());
            Assert.Contains("Check the target before retrying", log.ToString());
        }
        finally
        {
            Console.SetError(previous);
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ReportFailure_PluginRecoveryAdviceUsesOnlyTheWarningCode(bool json, bool pluginFailure)
    {
        using var log = new StringWriter();
        var previous = Console.Error;
        try
        {
            Console.SetError(log);
            var reporting = new ImportCommand.ReportCompletion(
                json ? new JsonProgressReporter(log) : new ConsoleProgressReporter());
            var stepId = Guid.NewGuid();
            var warning = new ImportWarning
            {
                Code = pluginFailure ? ImportWarningCodes.PluginReenableFailed : ImportWarningCodes.ColumnSkipped,
                Message = $"Plugin step {stepId} could not be re-enabled",
                Impact = "private-step-path"
            };
            // A step-specific warning and a roll-up can refer to the same failure.
            reporting.Result = new PPDS.Migration.Import.ImportResult { Success = true, Warnings = [warning, warning] };
            reporting.ReportFailure(new IOException("private-output-path"));
            reporting.Publish();

            var output = log.ToString();
            if (json)
            {
                using var terminal = JsonDocument.Parse(output);
                Assert.Equal("error", terminal.RootElement.GetProperty("phase").GetString());
            }
            const string advice = "Some plugin steps may still be disabled. Check their state before retrying.";
            Assert.Equal(pluginFailure ? 1 : 0, output.Split(advice).Length - 1);
            Assert.Contains("Report output is incomplete", output);
            Assert.DoesNotContain(stepId.ToString(), output);
            Assert.DoesNotContain("private-", output);
        }
        finally
        {
            Console.SetError(previous);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void ReportCompletion_IncompleteImportNeverClaimsZeroWrites(int reported)
    {
        using var log = new StringWriter();
        var reporting = new ImportCommand.ReportCompletion(new JsonProgressReporter(log));
        reporting.Error(new IOException("Tier interrupted"), "Import failed");
        reporting.Result = new PPDS.Migration.Import.ImportResult { RecordsImported = reported };
        reporting.ReportFailure(new IOException("Summary unavailable"));

        using var result = JsonDocument.Parse(log.ToString());
        var context = result.RootElement.GetProperty("context").GetString();
        Assert.DoesNotContain("lookups", context);
        Assert.DoesNotContain("Failed entity writes", context);
        Assert.Contains(reported == 0 ? "unknown" : "Reported imported record count so far: 2", context);
        Assert.Contains("Check the target before retrying", context);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReportCancellation_BeforeResultWarnsOfPossibleWrites(bool json)
    {
        using var log = new StringWriter();
        if (json)
        {
            ImportCommand.ReportCancellation(new JsonProgressReporter(log), true);
            using var result = JsonDocument.Parse(log.ToString());
            Assert.Equal("error", result.RootElement.GetProperty("phase").GetString());
        }
        else
        {
            var previous = Console.Error;
            try
            {
                Console.SetError(log);
                ImportCommand.ReportCancellation(new ConsoleProgressReporter(), true);
            }
            finally
            {
                Console.SetError(previous);
            }
        }
        Assert.Contains("Import cancelled", log.ToString());
        Assert.Contains("Reports may be incomplete", log.ToString());
        Assert.Contains("writes may have committed", log.ToString());
        Assert.Contains("Check the target before retrying with a fresh report name", log.ToString());
    }

    [Theory]
    [InlineData("..json", ".")]
    [InlineData("run..json", "run.")]
    [InlineData("run.012.json", "run.012")]
    [InlineData("run", "run")]
    public void ReportNames_UseTheSelectedDirectoryAndRemoveOnlyOneExtension(string name, string expectedBase)
    {
        var root = Directory.CreateTempSubdirectory("ppds-report-test-");
        try
        {
            var selected = root.CreateSubdirectory("reports");
            using var output = ImportCommand.CreateReportOutput(new FileInfo(Path.Combine(selected.FullName, name)));
            output.LogProgress("started");
            var expected = Path.Combine(selected.FullName, expectedBase);
            Assert.Equal(expected + ".errors.jsonl", output.ErrorsPath);
            Assert.Equal(expected + ".progress.log", output.ProgressPath);
            Assert.Equal(expected + ".summary.json", output.SummaryPath);
            Assert.True(File.Exists(output.ErrorsPath));
            Assert.True(File.Exists(output.ProgressPath));
            Assert.Empty(root.GetFiles());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    #region Command Structure Tests

    [Fact]
    public void Create_ReturnsCommandWithCorrectName()
    {
        Assert.Equal("import", _command.Name);
    }

    [Fact]
    public void Create_ReturnsCommandWithDescription()
    {
        Assert.StartsWith("Import data from a ZIP file into Dataverse", _command.Description);
    }

    [Fact]
    public void Create_HasRequiredDataOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--data");
        Assert.NotNull(option);
        Assert.True(option.Required);
        Assert.Contains("-d", option.Aliases);
    }

    [Fact]
    public void Create_HasOptionalVerboseOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--verbose");
        Assert.NotNull(option);
        Assert.False(option.Required);
        Assert.Contains("-v", option.Aliases);
    }

    [Fact]
    public void Create_HasOptionalBypassPluginsOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--bypass-plugins");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalBypassFlowsOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--bypass-flows");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalContinueOnErrorOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--continue-on-error");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalModeOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--mode");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalOutputFormatOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--output-format");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalDebugOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--debug");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void Create_HasOptionalStripOwnerFieldsOption()
    {
        var option = _command.Options.FirstOrDefault(o => o.Name == "--strip-owner-fields");
        Assert.NotNull(option);
        Assert.False(option.Required);
    }

    [Fact]
    public void ExitCode_SaysWhetherRecordsFailed()
    {
        // The same codes as the other data commands (#1708): 1 when records failed, also by an unresolved lookup, 12 when
        // a write is unconfirmed, and 2 when something other than a record stopped the import.
        Assert.Equal(2, ImportCommand.ToExitCode(new PPDS.Migration.Import.ImportResult { Success = false, RecordsNotAttempted = 2 }));
        Assert.Equal(1, ImportCommand.ToExitCode(new PPDS.Migration.Import.ImportResult { Success = false, RelationshipsFailed = 1 }));
        Assert.Equal(1, ImportCommand.ToExitCode(new PPDS.Migration.Import.ImportResult { Success = false, UnresolvedLookupFailures = 1 }));
        Assert.Equal(0, ImportCommand.ToExitCode(new PPDS.Migration.Import.ImportResult { Success = true, UnresolvedLookupsSkipped = 1 }));
        Assert.Equal(1, ImportCommand.ToExitCode(new PPDS.Migration.Import.ImportResult
        {
            Success = false, RecordsNotAttempted = 2,
            EntityResults = new[] { new PPDS.Migration.Import.EntityImportResult { FailureCount = 1, LaterPhasesSkipped = true } }
        }));
        Assert.Equal(12, ImportCommand.ToExitCode(new PPDS.Migration.Import.ImportResult
        {
            Success = false, EntityResults = new[] { new PPDS.Migration.Import.EntityImportResult { OutcomeUncertain = true } }
        }));
        Assert.Equal(0, ImportCommand.ToExitCode(new PPDS.Migration.Import.ImportResult { Success = true, RelationshipsSkipped = 1 }));

        // A link left out because its record or role is not confirmed is a failure; one whose source was filtered is not.
        int WithSkippedLink(string warning) => ImportCommand.ToExitCode(new PPDS.Migration.Import.ImportResult
        {
            Success = false, RecordsImported = 1, RelationshipsSkipped = 1,
            Warnings = new[] { new PPDS.Migration.Progress.ImportWarning { Code = warning, Message = "Left out." } }
        });
        Assert.Equal(1, WithSkippedLink("REFERENCES_NOT_SENT"));
        Assert.Equal(1, WithSkippedLink("ROLE_MAPPING_SKIPPED"));
        Assert.Equal(2, WithSkippedLink("LINK_SOURCE_SKIPPED"));
    }

    [Fact]
    public void SkipUnresolvedLookups_IsOffByDefault_AndCanBeTurnedOn()
    {
        // #1709: an unresolved lookup fails the record unless --skip-unresolved-lookups is passed.
        var option = Assert.IsType<Option<bool>>(
            _command.Options.FirstOrDefault(o => o.Name == "--skip-unresolved-lookups"));
        Assert.DoesNotContain("requires --resolve-lookups", option.Description);

        var withoutFlag = _command.Parse($"-d \"{_tempDataFile}\"");
        Assert.Empty(withoutFlag.Errors);
        Assert.False(withoutFlag.GetValue(option));

        var withFlag = _command.Parse($"-d \"{_tempDataFile}\" --skip-unresolved-lookups");
        Assert.Empty(withFlag.Errors);
        Assert.True(withFlag.GetValue(option));
    }

    [Fact]
    public void ResolveLookups_HelpSaysItHasNoEffect_AndNoLongerPromisesResolution()
    {
        // #2060: the importer never resolves a lookup through the target, so the help must not promise it.
        var option = Assert.IsType<Option<bool>>(
            _command.Options.FirstOrDefault(o => o.Name == "--resolve-lookups"));
        Assert.Contains("Currently has no effect", option.Description);
        Assert.Contains("not resolved by name", option.Description);
        Assert.Contains("handled by the other import rules exactly as if this option were not set", option.Description);
        Assert.Contains("reports a warning", option.Description);
        // Filtering, mapping or deferral can change what is sent, so the help must not promise the source ID.
        Assert.DoesNotContain("source ID", option.Description);
        Assert.DoesNotContain("name-based query", option.Description);
        Assert.DoesNotContain("Enable external lookup resolution", option.Description);

        // Still accepted, so existing scripts keep parsing.
        var withFlag = _command.Parse($"-d \"{_tempDataFile}\" --resolve-lookups");
        Assert.Empty(withFlag.Errors);
        Assert.True(withFlag.GetValue(option));
    }

    #endregion

    #region Argument Parsing Tests

    [Fact]
    public void Parse_WithAllRequiredOptions_Succeeds()
    {
        var result = _command.Parse($"--data \"{_tempDataFile}\"");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithShortAliases_Succeeds()
    {
        var result = _command.Parse($"-d \"{_tempDataFile}\"");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_MissingData_HasError()
    {
        var result = _command.Parse("");
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalVerbose_Succeeds()
    {
        var result = _command.Parse($"-d \"{_tempDataFile}\" --verbose");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalVerboseShortAlias_Succeeds()
    {
        var result = _command.Parse($"-d \"{_tempDataFile}\" -v");
        Assert.Empty(result.Errors);
    }

    [Theory]
    [InlineData("sync")]
    [InlineData("async")]
    [InlineData("all")]
    public void Parse_WithBypassPlugins_ValidValues_Succeeds(string value)
    {
        var result = _command.Parse($"-d \"{_tempDataFile}\" --bypass-plugins {value}");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithBypassPlugins_InvalidValue_HasError()
    {
        var result = _command.Parse($"-d \"{_tempDataFile}\" --bypass-plugins invalid");
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalBypassFlows_Succeeds()
    {
        var result = _command.Parse($"-d \"{_tempDataFile}\" --bypass-flows");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_WithOptionalContinueOnError_Succeeds()
    {
        var result = _command.Parse($"-d \"{_tempDataFile}\" --continue-on-error");
        Assert.Empty(result.Errors);
    }

    [Theory]
    [InlineData("Create")]
    [InlineData("Update")]
    [InlineData("Upsert")]
    [InlineData("uPdAtE")]
    public void Parse_WithValidMode_Succeeds(string mode)
    {
        var result = _command.Parse($"-d \"{_tempDataFile}\" --mode {mode}");
        Assert.Empty(result.Errors);
    }

    [Theory]
    [InlineData("Skip")]
    [InlineData("sKIP")]
    public void Parse_GlobalSkip_ExplainsTableSetting(string value)
    {
        var parsed = _command.Parse(["--data", _tempDataFile, "--mode", value]);
        Assert.Contains(parsed.Errors, e => e.Message.Contains("importMode=\"skip\""));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("3")]
    [InlineData("999")]
    [InlineData("Create,Update")]
    [InlineData("")]
    public void Parse_ModeMustBeOneName(string value)
    {
        var parsed = _command.Parse(["--data", _tempDataFile, "--mode", value]);
        Assert.NotEmpty(parsed.Errors);
    }

    [Fact]
    public void Parse_WithInvalidMode_HasError()
    {
        var result = _command.Parse($"-d \"{_tempDataFile}\" --mode Invalid");
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Parse_WithAllBypassOptions_Succeeds()
    {
        var result = _command.Parse($"-d \"{_tempDataFile}\" --bypass-plugins all --bypass-flows");
        Assert.Empty(result.Errors);
    }

    #endregion
}
