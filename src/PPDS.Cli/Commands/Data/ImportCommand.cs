using System.CommandLine;
using System.CommandLine.Completions;
using System.Runtime.InteropServices;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Security;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;

using OperationClock = PPDS.Migration.Progress.OperationClock;

namespace PPDS.Cli.Commands.Data;

/// <summary>
/// Import data from a ZIP file into a Dataverse environment.
/// </summary>
public static class ImportCommand
{
    public static Command Create() => Create(null);

    internal static Command Create(Func<Task<ServiceProvider>>? providerFactory)
    {
        var dataOption = new Option<FileInfo>("--data", "-d")
        {
            Description = "Path to data.zip file",
            Required = true
        }.AcceptExistingOnly();

        var bypassPluginsOption = new Option<string?>("--bypass-plugins")
        {
            Description = "Bypass custom plugin execution: sync, async, or all (requires prvBypassCustomBusinessLogic privilege)"
        };
        bypassPluginsOption.AcceptOnlyFromAmong("sync", "async", "all");

        var bypassFlowsOption = new Option<bool>("--bypass-flows")
        {
            Description = "Bypass Power Automate flow triggers (no special privilege required)",
            DefaultValueFactory = _ => false
        };

        var continueOnErrorOption = DataWriteOutcome.CreateContinueOnErrorOption(severalTables: true);

        var modeOption = new Option<ImportMode>("--mode")
        {
            Description = "Import mode: Create, Update, or Upsert. A table's own mode in the archive wins; a table marked skip is never written",
            DefaultValueFactory = _ => ImportMode.Upsert
        };

        // Enum.TryParse also accepts numbers and combinations of names. Neither is a write mode.
        ImportMode[] writeModes = [ImportMode.Create, ImportMode.Update, ImportMode.Upsert];
        modeOption.CompletionSources.Clear();
        modeOption.CompletionSources.Add(_ => writeModes.Select(mode => new CompletionItem(mode.ToString())));
        modeOption.CustomParser = result =>
        {
            if (result.Tokens.Count == 0)
                return ImportMode.Upsert; // Missing token is an arity error.
            var value = result.Tokens[^1].Value;
            foreach (var mode in writeModes)
            {
                if (string.Equals(value, mode.ToString(), StringComparison.OrdinalIgnoreCase))
                    return mode;
            }
            if (string.Equals(value, nameof(ImportMode.Skip), StringComparison.OrdinalIgnoreCase))
            {
                result.AddError("Import mode Skip applies to one table. Set importMode=\"skip\" on that table in the schema. " +
                    "Choose Create, Update or Upsert for --mode.");
            }
            else
            {
                result.AddError("Invalid --mode. Choose Create, Update or Upsert by name.");
            }
            return ImportMode.Upsert;
        };

        var userMappingOption = new Option<FileInfo?>("--user-mapping")
        {
            Description = "Path to user mapping XML file for remapping user references. An owner who is not in the file: a new record belongs to the user who runs the import, and an existing record keeps its owner. Any other user who is not in the file is replaced by the user who runs the import. The import says how many records this affects. useCurrentUserAsDefault=\"false\" in the file sends such users unchanged"
        };
        userMappingOption.Validators.Add(result =>
        {
            var file = result.GetValue(userMappingOption);
            if (file is { Exists: false })
                result.AddError($"User mapping file not found: {file.FullName}");
        });

        var stripOwnerFieldsOption = new Option<bool>("--strip-owner-fields")
        {
            Description = "Strip ownership fields (ownerid, createdby, modifiedby) allowing Dataverse to assign current user",
            DefaultValueFactory = _ => false
        };

        var skipMissingColumnsOption = new Option<bool>("--skip-missing-columns")
        {
            Description = "Skip columns that exist in exported data but not in target environment (prevents schema mismatch errors)",
            DefaultValueFactory = _ => false
        };

        var resolveLookupsOption = new Option<bool>("--resolve-lookups")
        {
            Description = "Currently has no effect. Lookups to records outside the imported data are not resolved by name and are handled by the other import rules exactly as if this option were not set. The import reports a warning when it is passed",
            DefaultValueFactory = _ => false
        };

        var skipUnresolvedLookupsOption = CreateSkipUnresolvedLookupsOption();

        var impersonateOwnersOption = new Option<bool>("--impersonate-owners")
        {
            Description = "Preserve record ownership via CallerAADObjectId impersonation (requires --user-mapping)",
            DefaultValueFactory = _ => false
        };

        var outputFormatOption = GlobalOptions.CreateOutputFormatOption();

        var verboseOption = new Option<bool>("--verbose", "-v")
        {
            Description = "Enable verbose logging output",
            DefaultValueFactory = _ => false
        };

        var debugOption = new Option<bool>("--debug")
        {
            Description = "Enable diagnostic logging output",
            DefaultValueFactory = _ => false
        };

        var errorReportOption = new Option<FileInfo?>("--error-report")
        {
            Description = "Use a new base path per import. The last extension is removed. After validation, errors stream to .errors.jsonl and progress to .progress.log. Completion writes .summary.json. Existing files are never overwritten."
        };

        var command = new Command("import", "Import data from a ZIP file into Dataverse")
        {
            dataOption,
            DataCommandGroup.ProfileOption,
            DataCommandGroup.EnvironmentOption,
            EnvironmentConfirmation.Option,
            bypassPluginsOption,
            bypassFlowsOption,
            continueOnErrorOption,
            modeOption,
            userMappingOption,
            stripOwnerFieldsOption,
            skipMissingColumnsOption,
            resolveLookupsOption,
            skipUnresolvedLookupsOption,
            impersonateOwnersOption,
            outputFormatOption,
            verboseOption,
            debugOption,
            errorReportOption
        };

        command.Validators.Add(result =>
        {
            if (result.GetValue(errorReportOption) is not { } report) return;

            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (report.FullName.Equals(result.GetValue(dataOption)?.FullName, comparison) ||
                report.FullName.Equals(result.GetValue(userMappingOption)?.FullName, comparison))
            {
                result.AddError("--error-report must be different from --data and --user-mapping.");
            }
        });

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var data = parseResult.GetValue(dataOption)!;
            var profile = parseResult.GetValue(DataCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(DataCommandGroup.EnvironmentOption);
            var confirmedEnvironment = parseResult.GetValue(EnvironmentConfirmation.Option);
            var bypassPluginsValue = parseResult.GetValue(bypassPluginsOption);
            var bypassFlows = parseResult.GetValue(bypassFlowsOption);
            var continueOnError = parseResult.GetValue(continueOnErrorOption);
            var mode = parseResult.GetValue(modeOption);
            var userMappingFile = parseResult.GetValue(userMappingOption);
            var stripOwnerFields = parseResult.GetValue(stripOwnerFieldsOption);
            var skipMissingColumns = parseResult.GetValue(skipMissingColumnsOption);
            var resolveLookups = parseResult.GetValue(resolveLookupsOption);
            var skipUnresolvedLookups = parseResult.GetValue(skipUnresolvedLookupsOption);
            var impersonateOwners = parseResult.GetValue(impersonateOwnersOption);
            var outputFormat = parseResult.GetValue(outputFormatOption);
            var verbose = parseResult.GetValue(verboseOption);
            var debug = parseResult.GetValue(debugOption);
            var errorReport = parseResult.GetValue(errorReportOption);

            // Refused before anything is signed in, read or sent (#2038).
            if (impersonateOwners && userMappingFile == null)
            {
                return RefuseImpersonationWithoutUserMapping(outputFormat);
            }

            var bypassPlugins = DataCommandGroup.ParseBypassPlugins(bypassPluginsValue);

            return await ExecuteAsync(
                profile, environment, confirmedEnvironment, data, bypassPlugins, bypassFlows,
                continueOnError, mode, userMappingFile, stripOwnerFields,
                skipMissingColumns, resolveLookups, skipUnresolvedLookups,
                impersonateOwners, outputFormat, verbose, debug, errorReport, providerFactory, cancellationToken);
        });

        return command;
    }

    /// <summary>
    /// Creates the <c>--skip-unresolved-lookups</c> option shared by <c>data import</c> and <c>data copy</c>.
    /// </summary>
    internal static Option<bool> CreateSkipUnresolvedLookupsOption() => new("--skip-unresolved-lookups")
    {
        Description = "Omit unresolved optional lookups and report each omission. Required lookups still fail. " +
            "Immediate lookups use user mappings first, then confirmed writes. An attempted but unconfirmed write leaves the lookup unresolved. " +
            "Other lookups are sent with their source ID, including to records outside the data, and Dataverse accepts or rejects them.",
        DefaultValueFactory = _ => false
    };

    /// <summary>The exit code of an import or copy that returned its result and that nothing else stopped (<see cref="ImportOutcome.CodeOf(ImportResult, Exception?)"/>).</summary>
    internal static int ToExitCode(ImportResult result) =>
        ImportOutcome.CodeOf(result, stop: null) is { } code ? ErrorExitCodes.Of(code) : ExitCodes.Success;

    /// <summary>
    /// Lists on stderr the lookups that were left unset: those skipped because
    /// --skip-unresolved-lookups was passed, and, whatever that option, those of records whose
    /// first write result could not be matched to its records.
    /// </summary>
    internal static void WriteUnresolvedLookupWarnings(ImportResult result)
    {
        const int maxShown = 20;
        var skipped = result.Warnings
            .Where(w => w.Code == ImportWarningCodes.UnresolvedLookupSkipped)
            .ToList();
        if (skipped.Count == 0)
        {
            return;
        }

        Console.Error.WriteLine();
        Console.Error.WriteLine($"Unresolved lookups left unset ({skipped.Count:N0}):");
        foreach (var warning in skipped.Take(maxShown))
        {
            Console.Error.WriteLine($"  {warning.Entity}: {warning.Message}");
        }

        if (skipped.Count > maxShown)
        {
            Console.Error.WriteLine($"  ... and {skipped.Count - maxShown:N0} more");
        }
    }

    internal static ImportOutputManager CreateReportOutput(FileInfo report)
    {
        // Remove only the final extension. Append the report suffixes before resolving
        // the resulting file names, even when the base ends in a dot.
        var path = report.FullName;
        var extension = Path.GetExtension(path);
        return new ImportOutputManager(path[..^extension.Length]);
    }

    // The importer can finish before the report streams and connection pool close.
    // Publish one terminal event only after both cleanup steps have finished.
    internal sealed class ReportCompletion(IProgressReporter progress, string operation = "Import") : IProgressReporter, IProgress<ImportResult>
    {
        private MigrationResult? _completion;
        private Exception? _failure;
        private string? _context;

        public ImportResult? Result { get; set; }

        /// <summary>What stopped the importer, or null.</summary>
        public Exception? Stop => _failure;

        // Cancellation or a failed error stream can prevent ImportAsync from returning its result.
        void IProgress<ImportResult>.Report(ImportResult result) => Result = result;

        public bool HasOutcome => Result != null || _failure != null || _completion != null;
        public string OperationName { get => progress.OperationName; set => progress.OperationName = value; }
        public void Report(ProgressEventArgs args)
        {
            // Restoration can announce Complete before the importer has returned.
            // Only the terminal callback after cleanup can finish the command.
            if (args.Phase != MigrationPhase.Complete)
                progress.Report(args);
        }

        public void Complete(MigrationResult result) => _completion = result;

        public void Error(Exception exception, string? context = null)
        {
            _failure = exception;
            _context = context;
        }

        public void Reset()
        {
            Clear();
            progress.Reset();
        }

        private void Clear()
        {
            _completion = null;
            _failure = null;
            _context = null;
            Result = null;
        }

        internal const string PluginAdvice = "Some plugin steps may still be disabled. Check their state before retrying.";

        public void Publish()
        {
            var (failure, context, completion) = (_failure, _context, _completion);
            var details = failure != null && Result != null ? DescribeOutcome() : "";
            var pluginsMayBeDisabled = HasPluginWarning();
            Clear();
            if (failure != null)
                progress.Error(failure, $"{context} {details}Check the target before retrying.");
            else if (completion != null)
            {
                // The terminal event has no warning field. Name the code-only outcome, without step ids or messages.
                if (pluginsMayBeDisabled)
                    progress.Report(new ProgressEventArgs { Phase = MigrationPhase.Importing, Message = $"Warning: {PluginAdvice}" });
                progress.Complete(completion);
            }
        }

        private bool HasPluginWarning() =>
            Result?.Warnings.Any(w => w.Code == ImportWarningCodes.PluginReenableFailed) == true;

        internal string DescribeOutcome(bool cancelled = false)
        {
            // Completion combines different phases. It cannot establish a total for all writes.
            var counts = Result is { RecordsImported: > 0 }
                ? $"Reported imported record count so far: {Result.RecordsImported}. "
                : "The number of imported records is unknown. ";
            if (Result is { RecordsUpdated: > 0 })
                counts += $"Successful deferred updates: {Result.RecordsUpdated}. ";
            if (Result is { RelationshipsProcessed: > 0 })
                counts += $"Association targets reported successful: {Result.RelationshipsProcessed}. ";
            var failures = _failure != null || _completion is { Success: false } ||
                Result is { Errors.Count: > 0 } || (!cancelled && Result is { Success: false })
                ? "Import reported errors. " : "";
            var entityFailures = Result?.EntityResults.Sum(entity => (long)entity.FailureCount);
            if (entityFailures > 0)
                failures += $"Failed entity writes: {entityFailures}. ";
            else if (Result?.EntityResults.Count > 0)
                failures += "Failed entity writes: 0 among completed entities. ";
            if (Result is { RecordsIncomplete: > 0 })
                failures += $"Imported records that missed a later step: {Result.RecordsIncomplete}. ";
            if (Result is { RelationshipsFailed: > 0 })
                failures += $"Association targets reported failed: {Result.RelationshipsFailed}. ";
            if (Result is { UnresolvedLookupFailures: > 0 })
                failures += $"Records that failed due to unresolved lookups: {Result.UnresolvedLookupFailures}. ";
            if (Result is { UnresolvedLookupsSkipped: > 0 })
                failures += $"Skipped unresolved lookups: {Result.UnresolvedLookupsSkipped}. ";
            if (HasPluginWarning())
                failures += PluginAdvice + " ";
            var fileFailure = Result?.Warnings.Any(w => w.Code == "FILE_UPLOAD_FAILED") == true;
            if (fileFailure)
                failures += "File upload failed. ";
            // Row rejections arrive in Complete, without a primary Error callback.
            // Preserve a representative reason if cleanup replaces the final event.
            // File errors can carry upload details, so with a file failure sample only entity rejections.
            var samples = fileFailure ? Result?.EntityResults.SelectMany(entity => entity.Errors) : Result?.Errors;
            if (_failure == null && samples?.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.Message)) is { } error)
            {
                var sample = ConnectionStringRedactor.RedactExceptionMessage(error.Message)
                    .Replace('\r', ' ').Replace('\n', ' ');
                failures += $"Sample import error: {sample}. ";
            }
            return failures + counts;
        }

        public void ReportCleanupFailure()
        {
            var details = DescribeOutcome();
            var error = _failure ?? new IOException(CleanupFailed(operation));
            var cleanup = _failure == null ? "" : "Connection cleanup failed. ";
            Clear();
            progress.Error(error, details + cleanup + "Check the target before retrying.");
        }

        public void ReportFailure(Exception exception, bool cleanupFailed = false)
        {
            var details = DescribeOutcome();
            if (exception is OperationCanceledException)
                details += "Import report finalization was cancelled. ";
            var error = _failure ?? new IOException("Could not finish writing import reports.", exception);
            Clear();
            progress.Error(error, details + (cleanupFailed ? "Connection cleanup failed. " : "") +
                "Report output is incomplete. Check the target before retrying with a fresh report name.");
        }
    }

    internal static string CleanupFailed(string operation) => $"Connection cleanup failed after {operation.ToLowerInvariant()}.";

    /// <summary>Said with every error that stopped an import or a copy before the first write.</summary>
    internal const string NothingWritten = "Nothing was written to the target environment.";

    // A connection or request that times out can surface as a cancellation that nobody asked for.
    internal static TimeoutException EndedWithoutAnswer() =>
        new("A connection or request to Dataverse ended without an answer, usually because it timed out.");

    internal static void ReportCancellation(IProgressReporter progress, bool reportsRequested, string cleanup = "",
        string outcome = "", bool byUser = true, string operation = "Import")
    {
        var reason = byUser ? $"{operation} cancelled by user. " : $"{operation} stopped, not by the user. ";
        var context = reason + (reportsRequested
            ? "Reports may be incomplete and writes may have committed. " +
              "Check the target before retrying with a fresh report name."
            : "Some writes may have committed. Check the target before retrying.");
        progress.Error(byUser ? new OperationCanceledException() : EndedWithoutAnswer(), outcome + context + cleanup);
    }

    private static async Task<int> ExecuteAsync(
        string? profileName,
        string? environment,
        string? confirmedEnvironment,
        FileInfo data,
        CustomLogicBypass bypassPlugins,
        bool bypassFlows,
        bool continueOnError,
        ImportMode mode,
        FileInfo? userMappingFile,
        bool stripOwnerFields,
        bool skipMissingColumns,
        bool resolveLookups,
        bool skipUnresolvedLookups,
        bool impersonateOwners,
        OutputFormat outputFormat,
        bool verbose,
        bool debug,
        FileInfo? errorReport,
        Func<Task<ServiceProvider>>? providerFactory,
        CancellationToken cancellationToken)
    {
        // Start the operation clock for synchronized elapsed time
        OperationClock.Start();

        var progressReporter = ServiceFactory.CreateProgressReporter(outputFormat, "Import");
        var reports = new ReportCompletion(progressReporter);
        ServiceProvider? serviceProvider = null;
        ImportOutputManager? outputManager = null;
        Exception? failure = null;
        var importStarted = false;
        var importReturned = false;
        var summaryWritten = false;
        Exception? reportCloseFailure;
        bool cleanupFailed;

        try
        {
            // Read only the schema, before resolving credentials or creating report files.
            ImportPlanGuard.ValidateMode(mode);
            var schema = await SchemaAttributeRefusal.CheckArchiveAsync(data.FullName, cancellationToken);
            ImportPlanGuard.ValidateSchema(schema, new ImportOptions { Mode = mode });

            // Factory handles environment resolution automatically
            serviceProvider = providerFactory != null
                ? await providerFactory()
                : await ProfileServiceFactory.CreateFromProfilesAsync(
                    profileName,
                    environment,
                    verbose,
                    debug,
                    ProfileServiceFactory.DefaultDeviceCodeCallback,
                    cancellationToken);

            await EnvironmentConfirmation.EnsureAsync(serviceProvider, "data.import", confirmedEnvironment, cancellationToken);

            if (outputFormat != OutputFormat.Json)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
            }

            var importer = serviceProvider.GetRequiredService<IImporter>();
            var connectionPool = serviceProvider.GetRequiredService<IDataverseConnectionPool>();

            // Display pool configuration for visibility into parallelism
            if (outputFormat != OutputFormat.Json)
            {
                var totalDop = connectionPool.GetTotalRecommendedParallelism();
                var sourceCount = connectionPool.SourceCount;
                var dopPerSource = sourceCount > 0 ? totalDop / sourceCount : totalDop;
                Console.Error.WriteLine($"Pool: {sourceCount} source(s), DOP={dopPerSource} each, {totalDop} total parallelism");
                Console.Error.WriteLine();
            }

            // Get current user ID for fallback when user mappings can't resolve a reference
            var whoAmIResponse = (WhoAmIResponse)await connectionPool.ExecuteAsync(
                new WhoAmIRequest(), cancellationToken);
            var currentUserId = whoAmIResponse.UserId;

            var userMappings = await LoadUserMappingsAsync(
                userMappingFile, stripOwnerFields, progressReporter, cancellationToken);

            // Create streaming output manager if error report path specified
            if (errorReport != null)
            {
                outputManager = CreateReportOutput(errorReport);

                progressReporter.Report(new ProgressEventArgs
                {
                    Phase = MigrationPhase.Analyzing,
                    Message = outputFormat == OutputFormat.Json
                        ? $"Report destinations after validation: {outputManager.ErrorsPath}, {outputManager.ProgressPath}, {outputManager.SummaryPath}"
                        : $"After validation, errors will stream to: {outputManager.ErrorsPath}"
                });
            }

            var importOptions = new ImportOptions
            {
                BypassCustomPlugins = bypassPlugins,
                BypassPowerAutomateFlows = bypassFlows,
                ContinueOnError = continueOnError,
                Mode = mode,
                UserMappings = userMappings,
                StripOwnerFields = stripOwnerFields,
                SkipMissingColumns = skipMissingColumns,
                ResolveExternalLookups = resolveLookups,
                SkipUnresolvedLookups = skipUnresolvedLookups,
                ImpersonateOwners = impersonateOwners,
                CurrentUserId = currentUserId,
                // Wire up error streaming callback
                ErrorCallback = outputManager != null ? outputManager.LogError : null,
                // Wire up output manager for checkpoint logging
                OutputManager = outputManager
            };

            importStarted = true;
            var result = await importer.ImportAsync(
                data.FullName,
                importOptions,
                reports,
                cancellationToken);

            importReturned = true;
            reports.Result = result;
            if (outputManager != null)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                var executionContext = new ImportExecutionContext
                {
                    CliVersion = ErrorOutput.Version,
                    SdkVersion = ErrorOutput.SdkVersion,
                    RuntimeVersion = Environment.Version.ToString(),
                    Platform = RuntimeInformation.OSDescription,
                    ImportMode = importOptions.Mode.ToString(),
                    StripOwnerFields = importOptions.StripOwnerFields,
                    BypassPlugins = importOptions.BypassCustomPlugins != CustomLogicBypass.None,
                    UserMappingProvided = userMappingFile != null
                };

                await outputManager.WriteSummaryAsync(
                    result,
                    data.FullName,
                    connectionInfo.EnvironmentUrl,
                    executionContext,
                    cancellationToken);
                summaryWritten = true;
            }
        }
        catch (ProfileBindingException ex)
        {
            return ex.WriteTo(ServiceFactory.CreateOutputWriter(outputFormat, debug));
        }
        catch (SchemaAttributeException ex)
        {
            // The archive's schema holds a setting PPDS cannot read; nothing was imported (#2081)
            return SchemaAttributeRefusal.Report(ex, outputFormat, debug);
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            // Never let a disposal exception hide an earlier failure or prevent
            // the second cleanup. The counts below refer to the import itself.
            reportCloseFailure = await CloseAsync(outputManager);
            cleanupFailed = await CloseAsync(serviceProvider) != null;
        }

        if (outputFormat != OutputFormat.Json && reports.Result is { } settled)
            WriteUnresolvedLookupWarnings(settled);

        // The reporter clears its result when it publishes the last event.
        var outcome = new ImportOutcome(outputFormat, debug)
        {
            Result = reports.Result,
            Stop = reports.Stop,
            ErrorReport = outputManager == null || !importStarted ? null : new ImportReportFiles(
                File.Exists(outputManager.ErrorsPath) ? outputManager.ErrorsPath : null,
                File.Exists(outputManager.ProgressPath) ? outputManager.ProgressPath : null,
                summaryWritten ? outputManager.SummaryPath : null)
        };

        // A partial receipt from a cancelled import is distinct from cancellation
        // while writing the summary after ImportAsync returned.
        var cancelledDuringImport = failure is OperationCanceledException && !importReturned;
        if (!cancelledDuringImport && outputManager != null && reports.HasOutcome &&
            (failure ?? reportCloseFailure) is { } reportFailure)
        {
            const string reportsIncomplete = "The report files could not be finished.";
            reports.ReportFailure(reportFailure, cleanupFailed);
            return outcome.Write(
                reportFailure is OperationCanceledException ? ErrorCodes.Operation.Cancelled : ErrorCodes.Operation.FileAccessFailed,
                outcome.Stop is { } stopped ? $"{stopped.Message} {reportsIncomplete}" : $"{reportsIncomplete} Check the target before you try again.",
                reportFailure);
        }

        if (failure != null)
        {
            var cleanup = cleanupFailed ? " Connection cleanup failed." : "";
            if (reportCloseFailure != null)
                cleanup = " Report output is incomplete." + cleanup;

            // The importer returns or reports its counts for every failure after it started to write, so without them
            // nothing was written. Only a cancelled import may have written something without saying so.
            if (!importStarted || (failure is not OperationCanceledException && !importReturned && !reports.HasOutcome))
            {
                return SchemaAttributeRefusal.Report(
                    DataCommandFailure.Name(failure, "Import", cancellationToken), outputFormat, debug, NothingWritten + cleanup);
            }

            if (failure is OperationCanceledException)
            {
                var byUser = cancellationToken.IsCancellationRequested;
                ReportCancellation(progressReporter, errorReport != null, cleanup,
                    reports.Result == null ? "" : reports.DescribeOutcome(cancelled: true), byUser);
                return outcome.WriteCancelled("Import", byUser, failure);
            }

            var context = errorReport != null && failure is IOException or UnauthorizedAccessException
                ? "Import interrupted. If writes started, check the target before retrying."
                : "Import failed";
            if (debug && outputFormat == OutputFormat.Json && failure.StackTrace is { } trace)
                context += Environment.NewLine + trace;
            progressReporter.Error(failure, context + cleanup);
            if (debug && outputFormat != OutputFormat.Json)
                Console.Error.WriteLine(failure.StackTrace);
            return outcome.Write(ImportOutcome.CodeOf(failure), $"{failure.Message} Check the target before you try again.", failure);
        }

        if (cleanupFailed)
        {
            reports.ReportCleanupFailure();
            return outcome.WriteCleanupFailure("Import");
        }

        reports.Publish();
        if (outputFormat != OutputFormat.Json)
        {
            DataWriteOutcome.WriteRefusedBatches(
                outcome.Result!.Errors.Select(e => (e.RefusedBatch, $"{e.EntityLogicalName} {e.RecordId}")), continueOnError, hasBatchSize: false);
        }

        if (outputManager != null && outputFormat != OutputFormat.Json)
        {
            Console.Error.WriteLine("Output written to:");
            Console.Error.WriteLine($"  Errors: {outputManager.ErrorsPath}");
            Console.Error.WriteLine($"  Progress: {outputManager.ProgressPath}");
            Console.Error.WriteLine($"  Summary: {outputManager.SummaryPath}");
        }

        return outcome.Write();
    }

    private static async ValueTask<Exception?> CloseAsync(IAsyncDisposable? resource)
    {
        try
        {
            if (resource != null)
                await resource.DisposeAsync();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    /// <summary>
    /// <c>--impersonate-owners</c> needs the target users from <c>--user-mapping</c>; without it the
    /// command is refused with <see cref="ErrorCodes.Validation.InvalidArguments"/> and exit code 3.
    /// </summary>
    internal static int RefuseImpersonationWithoutUserMapping(OutputFormat outputFormat)
    {
        var error = new StructuredError(
            ErrorCodes.Validation.InvalidArguments,
            "--impersonate-owners requires --user-mapping: the owners to impersonate are the target users " +
            "of the mapping file. Pass --user-mapping <file> (see 'ppds data users'), or leave out --impersonate-owners.",
            Target: "--user-mapping");

        if (outputFormat == OutputFormat.Json)
        {
            ServiceFactory.CreateOutputWriter(outputFormat).WriteError(error);
        }
        else
        {
            Console.Error.WriteLine($"Error: {error.Message}");
        }

        return ExitCodes.InvalidArguments;
    }

    /// <summary>
    /// Reads the user mapping file when one is given and reports whether owner fields are stripped.
    /// Without a file there is no user mapping, with or without <c>--strip-owner-fields</c>.
    /// </summary>
    internal static async Task<UserMappingCollection?> LoadUserMappingsAsync(
        FileInfo? userMappingFile,
        bool stripOwnerFields,
        IProgressReporter progressReporter,
        CancellationToken cancellationToken)
    {
        UserMappingCollection? userMappings = null;
        if (userMappingFile != null)
        {
            progressReporter.Report(new ProgressEventArgs
            {
                Phase = MigrationPhase.Analyzing,
                Message = $"Loading user mappings from {userMappingFile.Name}..."
            });

            var mappingReader = new UserMappingReader();
            userMappings = await mappingReader.ReadAsync(userMappingFile.FullName, cancellationToken);

            progressReporter.Report(new ProgressEventArgs
            {
                Phase = MigrationPhase.Analyzing,
                Message = $"Loaded {userMappings.Mappings.Count} user mapping(s)."
            });
        }

        // --strip-owner-fields without a mapping file builds no mapping: it removes the owner fields,
        // and every other lookup (to a user, a team or any record) is sent as it is in the data (#2038).
        if (stripOwnerFields)
        {
            progressReporter.Report(new ProgressEventArgs
            {
                Phase = MigrationPhase.Analyzing,
                Message = "Owner fields will be stripped (ownerid, createdby, modifiedby, etc.)"
            });
        }

        return userMappings;
    }
}
