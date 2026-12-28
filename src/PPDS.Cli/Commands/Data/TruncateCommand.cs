using System.CommandLine;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Infrastructure.Progress;
using PPDS.Cli.Services.Data;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Security;

namespace PPDS.Cli.Commands.Data;

/// <summary>
/// Truncate (delete ALL records from) a Dataverse entity.
/// This is a dangerous operation intended for dev/test scenarios like resetting environments.
/// </summary>
public static class TruncateCommand
{
    public static Command Create() => Create(null);

    /// <summary>Creates the command; tests pass <paramref name="providerFactory"/> to supply the services.</summary>
    internal static Command Create(
        Func<string?, string?, GlobalOptionValues, CancellationToken, Task<ServiceProvider>>? providerFactory)
    {
        var entityOption = new Option<string>("--entity")
        {
            Description = "Entity logical name to truncate (delete ALL records)",
            Required = true
        };
        entityOption.Validators.Add(result =>
        {
            var value = result.GetValue(entityOption);
            if (string.IsNullOrWhiteSpace(value))
            {
                result.AddError("Entity name is required");
            }
            else if (value.Contains(' '))
            {
                result.AddError("Entity name must be a valid logical name (no spaces)");
            }
        });

        var dryRunOption = new Option<bool>("--dry-run")
        {
            Description = "Preview record count without deleting",
            DefaultValueFactory = _ => false
        };

        var forceOption = new Option<bool>("--force")
        {
            Description = "Skip confirmation prompt (required for non-interactive execution)",
            DefaultValueFactory = _ => false
        };

        var batchSizeOption = new Option<int>("--batch-size")
        {
            Description = "Records per delete batch (default: 100)",
            DefaultValueFactory = _ => 100
        };
        batchSizeOption.Validators.Add(result =>
        {
            var value = result.GetValue(batchSizeOption);
            if (value < 1 || value > 1000)
            {
                result.AddError("--batch-size must be between 1 and 1000");
            }
        });

        var bypassPluginsOption = new Option<string?>("--bypass-plugins")
        {
            Description = "Bypass custom plugin execution: sync, async, or all (requires prvBypassCustomBusinessLogic privilege)"
        };
        bypassPluginsOption.AcceptOnlyFromAmong("sync", "async", "all");

        var bypassFlowsOption = new Option<bool>("--bypass-flows")
        {
            Description = "Bypass Power Automate flow triggers",
            DefaultValueFactory = _ => false
        };

        var continueOnErrorOption = DataWriteOutcome.CreateContinueOnErrorOption();

        var command = new Command("truncate", "Delete ALL records from an entity (DANGEROUS - use with caution)")
        {
            entityOption,
            dryRunOption,
            forceOption,
            batchSizeOption,
            bypassPluginsOption,
            bypassFlowsOption,
            continueOnErrorOption,
            DataCommandGroup.ProfileOption,
            DataCommandGroup.EnvironmentOption,
            EnvironmentConfirmation.Option
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var entity = parseResult.GetValue(entityOption)!;
            var dryRun = parseResult.GetValue(dryRunOption);
            var force = parseResult.GetValue(forceOption);
            var batchSize = parseResult.GetValue(batchSizeOption);
            var bypassPluginsValue = parseResult.GetValue(bypassPluginsOption);
            var bypassFlows = parseResult.GetValue(bypassFlowsOption);
            var continueOnError = parseResult.GetValue(continueOnErrorOption);
            var profile = parseResult.GetValue(DataCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(DataCommandGroup.EnvironmentOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            var bypassPlugins = DataCommandGroup.ParseBypassPlugins(bypassPluginsValue);

            return await ExecuteAsync(
                entity, dryRun, force, batchSize,
                bypassPlugins, bypassFlows, continueOnError,
                profile, environment, globalOptions,
                cancellationToken, providerFactory);
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(
        string entity,
        bool dryRun,
        bool force,
        int batchSize,
        CustomLogicBypass bypassPlugins,
        bool bypassFlows,
        bool continueOnError,
        string? profileName,
        string? environment,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken,
        Func<string?, string?, GlobalOptionValues, CancellationToken, Task<ServiceProvider>>? providerFactory = null)
    {
        try
        {
            // Connect to Dataverse
            if (!globalOptions.IsJsonMode)
            {
                Console.Error.WriteLine("Connecting to Dataverse...");
            }

            await using var serviceProvider = providerFactory is null
                ? await ProfileServiceFactory.CreateFromProfilesAsync(
                    profileName,
                    environment,
                    globalOptions.Verbose,
                    globalOptions.Debug,
                    ProfileServiceFactory.DefaultDeviceCodeCallback,
                    cancellationToken)
                : await providerFactory(profileName, environment, globalOptions, cancellationToken);

            // --force only skips the question about the records.
            if (!dryRun)
                await EnvironmentConfirmation.EnsureAsync(serviceProvider, "data.truncate", globalOptions, cancellationToken);

            var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
            var truncateService = serviceProvider.GetRequiredService<IDataTruncateService>();

            // Count records
            var count = await truncateService.CountRecordsAsync(
                entity, globalOptions.IsJsonMode ? null : new ConsoleTruncateProgress(), cancellationToken);

            if (count == 0)
            {
                if (globalOptions.IsJsonMode)
                {
                    WriteJsonResult(new TruncateResult { Success = true, DeletedCount = 0, Entity = entity });
                }
                else
                {
                    Console.Error.WriteLine($"Entity '{entity}' has no records to delete.");
                }
                return ExitCodes.Success;
            }

            // Always show environment context for dangerous operations
            if (!globalOptions.IsJsonMode)
            {
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                var envDisplay = !string.IsNullOrEmpty(connectionInfo.EnvironmentDisplayName)
                    ? $"{connectionInfo.EnvironmentDisplayName} ({connectionInfo.EnvironmentUrl})"
                    : connectionInfo.EnvironmentUrl;
                Console.Error.WriteLine($"Environment: {envDisplay}");
                Console.Error.WriteLine();
                Console.Error.WriteLine($"Entity: {entity}");
                Console.Error.WriteLine($"Records to delete: {count:N0}");
                Console.Error.WriteLine();
            }

            // Dry-run mode: show what would be deleted and exit
            if (dryRun)
            {
                var previewed = await EnvironmentConfirmation.DescribeAsync(serviceProvider, cancellationToken);
                if (globalOptions.IsJsonMode)
                {
                    WriteJsonResult(new TruncateResult
                    {
                        Success = true,
                        DryRun = true,
                        Environment = previewed,
                        Entity = entity,
                        RecordCount = count
                    });
                }
                else
                {
                    previewed.Write();
                    Console.Error.WriteLine("[Dry-Run] No records deleted.");
                }
                return ExitCodes.Success;
            }

            // Confirmation prompt (unless --force)
            if (!force)
            {
                if (!DataCommandGroup.IsInputRedirected())
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.Error.WriteLine($"WARNING: This will permanently delete ALL {count:N0} records from '{entity}'.");
                    Console.Error.WriteLine("         This operation cannot be undone.");
                    Console.ResetColor();
                    Console.Error.WriteLine();

                    var expectedConfirmation = $"TRUNCATE {entity} {count}";
                    Console.Error.Write($"Type '{expectedConfirmation}' to confirm, or Ctrl+C to cancel: ");
                    var confirmation = Console.ReadLine();

                    if (confirmation != expectedConfirmation)
                    {
                        Console.Error.WriteLine("Cancelled.");
                        return ExitCodes.Success;
                    }
                    Console.Error.WriteLine();
                }
                else
                {
                    WriteError(globalOptions, ErrorCodes.Operation.ConfirmationRequired,
                        "Use --force to skip confirmation in non-interactive mode");
                    return ExitCodes.ConfirmationRequired;
                }
            }

            // Execute truncate
            if (!globalOptions.IsJsonMode)
            {
                Console.Error.WriteLine($"Deleting all records from '{entity}'...");
                Console.Error.WriteLine();
            }

            // Each record is attempted at most once: the run ends when no record is left that it has not attempted, or
            // when a pass deletes nothing (#1922).
            using var writing = CommandCancellation.Writing();
            var result = await truncateService.TruncateAsync(
                entity,
                new DataTruncateOptions
                {
                    BatchSize = batchSize,
                    ContinueOnError = continueOnError,
                    BypassCustomLogic = bypassPlugins,
                    BypassPowerAutomateFlows = bypassFlows,
                    ExpectedCount = count
                },
                globalOptions.IsJsonMode ? null : new ConsoleTruncateProgress(),
                cancellationToken);

            if (!globalOptions.IsJsonMode)
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine();
            }

            // Output results
            if (globalOptions.IsJsonMode)
            {
                WriteJsonResult(new TruncateResult
                {
                    Success = result.IsSuccess,
                    Error = CodeOf(result) is { } code ? StructuredError.Create(code, DescribeFailure(result), debug: globalOptions.Debug) : null,
                    Errors = result.Errors.Take(MaxFailedIdsInOutput).Select(e => new TruncateError
                    {
                        RecordId = e.RecordId,
                        IsUnconfirmed = e.IsUnconfirmed,
                        ErrorCode = DataWriteOutcome.CodeOf(e),
                        Message = ConnectionStringRedactor.RedactExceptionMessage(e.Message),
                        RefusedBatch = e.RefusedBatch
                    }).ToList(),
                    ErrorsOmitted = Math.Max(0, result.Errors.Count - MaxFailedIdsInOutput),
                    Entity = entity,
                    RecordCount = count,
                    DeletedCount = result.DeletedCount,
                    FailedCount = result.FailedCount,
                    NotAttemptedCount = result.NotAttemptedCount,
                    UnconfirmedCount = result.UnconfirmedCount,
                    UnconfirmedIds = result.UnconfirmedIds.Take(MaxFailedIdsInOutput).ToList(),
                    UnconfirmedIdsOmitted = Math.Max(0, result.UnconfirmedCount - Math.Min(result.UnconfirmedIds.Count, MaxFailedIdsInOutput)),
                    FailedIds = result.FailedIds.Take(MaxFailedIdsInOutput).ToList(),
                    FailedIdsOmitted = Math.Max(0, result.FailedCount - Math.Min(result.FailedIds.Count, MaxFailedIdsInOutput)),
                    RemainingCount = result.RemainingCount,
                    ConfirmedCount = count,
                    Passes = result.Passes,
                    StopReason = result.StopReason.ToString(),
                    DurationMs = result.Duration.TotalMilliseconds
                });
            }
            else
            {
                WriteTextResult(entity, result, count);
            }

            return ToExitCode(result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!globalOptions.IsJsonMode)
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine("Truncate cancelled.");
            }
            else
            {
                WriteError(globalOptions, ErrorCodes.Operation.Cancelled, "Truncate cancelled.");
            }
            return ExitCodes.Failure;
        }
        catch (Exception stop)
        {
            // Nothing was deleted yet: from the first pass on, the service returns what it did.
            var ex = DataCommandFailure.Name(stop, "Truncate", cancellationToken);
            var error = ExceptionMapper.Map(ex, context: "truncating entity", debug: globalOptions.Debug);
            ServiceFactory.CreateOutputWriter(globalOptions).WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    /// <summary>The most failed ids the JSON output lists; <c>failedIdsOmitted</c> counts the rest.</summary>
    internal const int MaxFailedIdsInOutput = 100;

    /// <summary>
    /// The error code of a run that returned its counts, or null when the table was emptied. The exit code follows it, as
    /// for the other data commands: 2 when it was cancelled, 12 when Dataverse did not answer for a delete, the exit code
    /// of what broke the run off, and otherwise 1.
    /// </summary>
    internal static string? CodeOf(DataTruncateResult result) => result switch
    {
        { IsSuccess: true } => null,
        { StopReason: DataTruncateStopReason.Cancelled } => ErrorCodes.Operation.Cancelled,
        { UnconfirmedCount: > 0 } => ErrorCodes.Data.WriteUnconfirmed,
        { StopReason: DataTruncateStopReason.Interrupted } => DataCommandFailure.AfterWrites(result.InterruptionCode ?? ErrorCodes.Operation.Internal),
        { StopReason: DataTruncateStopReason.DeletedRecordReadAgain } => ErrorCodes.Query.ExecutionFailed,
        _ => ErrorCodes.Operation.PartialFailure
    };

    /// <summary>The exit code of <see cref="CodeOf"/>.</summary>
    internal static int ToExitCode(DataTruncateResult result) =>
        CodeOf(result) is { } code ? ErrorExitCodes.Of(code) : ExitCodes.Success;

    private static string DescribeFailure(DataTruncateResult result)
    {
        var stop = DescribeStop(result) ?? "Records remain.";
        return result.Errors.FirstOrDefault(e => !e.IsUnconfirmed && !string.IsNullOrWhiteSpace(e.Message)) is { } first
            ? $"{stop} First error: {first.Message}"
            : stop;
    }

    internal static string? DescribeStop(DataTruncateResult result)
    {
        var stop = DescribeStopReason(result);
        // A completed run already says this. On any other stop, do not let "remain" cover deletes with no answer.
        return stop == null || result.StopReason == DataTruncateStopReason.Completed || result.UnconfirmedCount == 0
            ? stop
            : $"{stop} Dataverse did not answer for {result.UnconfirmedCount:N0} record(s), which may or may not have been " +
              "deleted. Verify the target before retrying.";
    }

    private static string? DescribeStopReason(DataTruncateResult result) => result.StopReason switch
    {
        DataTruncateStopReason.Completed when result.IsSuccess => null,
        DataTruncateStopReason.Completed when result.UnconfirmedCount > 0 =>
            "Some deletes could not be confirmed. Verify the target before retrying.",
        DataTruncateStopReason.Completed when result.NotAttemptedCount > 0 =>
            "Some records were never attempted.",
        DataTruncateStopReason.Completed when result.FailedCount > 0 =>
            "Every record of the table was attempted once; the records that failed were not retried and remain.",
        DataTruncateStopReason.Completed when result.RemainingCount is null =>
            "Every record that was found was deleted, but the records left could not be counted. Look at the table to see " +
            "whether it is empty.",
        DataTruncateStopReason.Completed =>
            "Every record of the table was attempted once, but records remain (for example, created during the run). " +
            "Run the command again to delete them.",
        DataTruncateStopReason.Cancelled =>
            "Cancelled: the counts are what was deleted before the cancellation; any records after it were not " +
            "attempted and remain.",
        DataTruncateStopReason.Interrupted =>
            $"Stopped: a read or a delete failed ({result.InterruptionCode}); the counts are what was deleted " +
            "before it, and any records after it were not attempted and remain.",
        DataTruncateStopReason.StoppedOnError =>
            "Stopped at the first error; the records not attempted by then remain. Use --continue-on-error " +
            "to go on with the other records.",
        DataTruncateStopReason.DeletedRecordReadAgain =>
            "Stopped: a record already attempted was read again, so the counts are not certain. Records remain.",
        DataTruncateStopReason.PagingUnavailable =>
            "Stopped: Dataverse returned no way to read past the last page, so records that were not attempted may " +
            "remain. Run the command again.",
        _ => null
    };

    /// <summary>Renders the truncate progress on stderr.</summary>
    private sealed class ConsoleTruncateProgress : IProgressReporter
    {
        private bool _lineOpen;

        public void ReportProgress(ProgressSnapshot snapshot)
        {
            _lineOpen = true;
            Console.Error.Write(
                $"\r  Processed: {snapshot.CurrentItem:N0} of {snapshot.TotalItems:N0} | {snapshot.RecordsPerSecond ?? 0:F0}/s");
        }

        public void ReportPhase(string phase, string? detail = null) { }

        public void ReportWarning(string message) => Console.Error.WriteLine(message);

        public void ReportInfo(string message)
        {
            // The count of what is left can report after the progress line.
            if (_lineOpen) Console.Error.WriteLine();
            _lineOpen = false;
            Console.Error.WriteLine(message);
        }
    }

    /// <summary>
    /// A note when the run deleted more records than the count the user confirmed (records created during the run
    /// after the read position are deleted too), or <see langword="null"/>.
    /// </summary>
    internal static string? DescribeMoreThanConfirmed(DataTruncateResult result, int confirmedCount)
        => result.DeletedCount > confirmedCount
            ? $"Note: {result.DeletedCount:N0} records were deleted, more than the {confirmedCount:N0} confirmed: records " +
              "created while the command ran were deleted too."
            : null;

    private static void WriteTextResult(string entity, DataTruncateResult result, int confirmedCount)
    {
        Console.Error.WriteLine(result.IsSuccess ? "Truncate complete" : "Truncate incomplete");
        Console.Error.WriteLine();
        Console.Error.WriteLine($"  Entity: {entity}");
        Console.Error.WriteLine($"  Deleted: {result.DeletedCount:N0}");
        Console.Error.WriteLine($"  Failed: {result.FailedCount:N0}");
        if (result.NotAttemptedCount > 0)
        {
            Console.Error.WriteLine($"  Not attempted: {result.NotAttemptedCount:N0}");
        }

        if (result.UnconfirmedCount > 0)
        {
            Console.Error.WriteLine($"  Unconfirmed: {result.UnconfirmedCount:N0} (verify the target before retrying)");
        }

        Console.Error.WriteLine(result.RemainingCount is { } remaining
            ? $"  Remaining: {remaining:N0}"
            : "  Remaining: could not be counted");

        Console.Error.WriteLine($"  Duration: {result.Duration:mm\\:ss\\.fff}");

        var moreThanConfirmed = DescribeMoreThanConfirmed(result, confirmedCount);
        if (moreThanConfirmed != null)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine(moreThanConfirmed);
        }

        var stop = DescribeStop(result);
        if (stop != null)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine(stop);
        }

        if (result.Errors.Count > 0)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("Errors:");

            // By Dataverse's number too, so that each reason is shown
            var groupedErrors = result.Errors
                .GroupBy(e => (Code: DataWriteOutcome.CodeOf(e), e.ErrorCode))
                .OrderByDescending(g => g.Count());

            foreach (var group in groupedErrors.Take(5))
            {
                Console.Error.WriteLine($"  {group.Key.Code}: {group.Count()} occurrence(s)");
                foreach (var error in group.Take(3))
                {
                    Console.Error.WriteLine($"    [{error.RecordId}] {error.Message}");
                }
                if (group.Count() > 3)
                {
                    Console.Error.WriteLine($"    ... and {group.Count() - 3} more");
                }
            }

            if (groupedErrors.Count() > 5)
            {
                Console.Error.WriteLine($"  ... and {groupedErrors.Count() - 5} more error types");
            }
        }
    }

    private static void WriteJsonResult(TruncateResult result) =>
        new JsonOutputWriter().WriteResult(new CommandResult<TruncateResult> { Success = result.Success, Data = result, Error = result.Error });

    private static void WriteError(GlobalOptionValues globalOptions, string code, string message) =>
        ServiceFactory.CreateOutputWriter(globalOptions).WriteError(StructuredError.Create(code, message));

    private sealed class TruncateResult
    {
        /// <summary>Written in the envelope, not in its data.</summary>
        [JsonIgnore]
        public bool Success { get; init; }
        /// <summary>Written in the envelope, not in its data.</summary>
        [JsonIgnore]
        public StructuredError? Error { get; init; }
        public bool DryRun { get; init; }
        public PreviewedEnvironment? Environment { get; init; }
        public string? Entity { get; init; }
        public int RecordCount { get; init; }
        public int DeletedCount { get; init; }
        public int FailedCount { get; init; }
        public int NotAttemptedCount { get; init; }
        public int UnconfirmedCount { get; init; }
        public List<Guid>? UnconfirmedIds { get; init; }
        public int UnconfirmedIdsOmitted { get; init; }
        public List<Guid>? FailedIds { get; init; }
        public int FailedIdsOmitted { get; init; }
        public List<TruncateError>? Errors { get; init; }
        public int ErrorsOmitted { get; init; }
        public int? RemainingCount { get; init; }
        public int? ConfirmedCount { get; init; }
        public int Passes { get; init; }
        public string? StopReason { get; init; }
        public double DurationMs { get; init; }
    }

    private sealed class TruncateError
    {
        public Guid? RecordId { get; init; }
        public bool IsUnconfirmed { get; init; }
        public string ErrorCode { get; init; } = "";
        public string Message { get; init; } = "";
        public RefusedBatch? RefusedBatch { get; init; }
    }
}
