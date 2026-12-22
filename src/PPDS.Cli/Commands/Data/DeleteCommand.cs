using System.CommandLine;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.InputRules;
using PPDS.Cli.Services.Data;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Progress;

namespace PPDS.Cli.Commands.Data;

/// <summary>
/// Delete records from a Dataverse entity.
/// Supports single-record delete (by ID or alternate key), bulk delete from file, and query-based delete.
/// </summary>
public static class DeleteCommand
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static Command Create() => Create(null);

    /// <summary>Creates the command; tests pass <paramref name="providerFactory"/> to supply the services.</summary>
    internal static Command Create(
        Func<string?, string?, GlobalOptionValues, CancellationToken, Task<ServiceProvider>>? providerFactory)
    {
        var entityOption = new Option<string>("--entity", "-e")
        {
            Description = "Target entity logical name",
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

        // Text, not Guid: the command-line library's GUID parse accepts damaged ids (a '+' or '0x' inside a block is
        // read as hex digits), so the characters are checked first (#1915, #1949).
        var idOption = RecordIdValues.Id(new Option<string?>("--id")
        {
            Description = $"Record ID to delete: {RecordIdText.Rule}"
        });

        var keyOption = new Option<string?>("--key", "-k")
        {
            Description = "Alternate key field(s) for lookup. Format: field=value or field1=value1,field2=value2 for composite keys."
        };

        var fileOption = new Option<FileInfo?>("--file")
        {
            Description = $"Path to file containing record IDs (JSON array or CSV with a header row); each id must be exact: {RecordIdText.Rule}"
        };
        fileOption.Validators.Add(result =>
        {
            var file = result.GetValue(fileOption);
            if (file is { Exists: false })
            {
                result.AddError($"File not found: {file.FullName}");
            }
        });

        var idColumnOption = new Option<string?>("--id-column")
        {
            Description = "Column (CSV header or JSON property) holding the record IDs in the file (default: the table's primary id column)"
        };

        var filterOption = new Option<string?>("--filter")
        {
            Description = "SQL condition selecting the records to delete (e.g., \"name like '%test%' AND statecode = 1\"): a column compared with a literal, IN, LIKE, IS NULL or BETWEEN, joined by AND and OR; a choice or status column by its number, a yes/no column by 0 or 1; anything else is refused before any record is read"
        };

        var forceOption = new Option<bool>("--force")
        {
            Description = "Skip confirmation prompt (required for non-interactive execution). With --filter, the records are selected again when this runs. Nothing is compared with an earlier --dry-run: for that, use --reviewed instead.",
            DefaultValueFactory = _ => false
        };

        var reviewedOption = ReviewedChange.CreateOption("delete");

        var dryRunOption = new Option<bool>("--dry-run")
        {
            Description = "Show the number of records, their names (of up to 10 records; of every record with -f json) and a review code for --reviewed, without deleting",
            DefaultValueFactory = _ => false
        };

        var maxAffectedOption = new Option<int?>("--max-affected")
        {
            Description = "Maximum number of records to delete: if more match, nothing is deleted"
        };
        maxAffectedOption.Validators.Add(result =>
        {
            var value = result.GetValue(maxAffectedOption);
            if (value.HasValue && value.Value < 1)
            {
                result.AddError("--max-affected must be at least 1");
            }
        });

        var batchSizeOption = new Option<int>("--batch-size")
        {
            Description = "Records per batch (default: 100)",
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

        var command = new Command("delete", "Delete records from a Dataverse entity")
        {
            entityOption,
            idOption,
            keyOption,
            fileOption,
            idColumnOption,
            filterOption,
            forceOption,
            dryRunOption,
            reviewedOption,
            maxAffectedOption,
            batchSizeOption,
            bypassPluginsOption,
            bypassFlowsOption,
            continueOnErrorOption,
            DataCommandGroup.ProfileOption,
            DataCommandGroup.EnvironmentOption,
            EnvironmentConfirmation.Option
        };

        GlobalOptions.AddToCommand(command);

        // Validate that exactly one input mode is provided
        command.Validators.Add(result =>
        {
            var id = result.GetValue(idOption);
            var key = result.GetValue(keyOption);
            var file = result.GetValue(fileOption);
            var filter = result.GetValue(filterOption);

            var modeCount = (id != null ? 1 : 0) +
                           (!string.IsNullOrEmpty(key) ? 1 : 0) +
                           (file != null ? 1 : 0) +
                           (!string.IsNullOrEmpty(filter) ? 1 : 0);

            if (result.GetValue(dryRunOption) && result.GetResult(reviewedOption) is not null)
            {
                result.AddError("--reviewed cannot be combined with --dry-run: a dry run gives a new review code.");
            }

            if (modeCount == 0)
            {
                result.AddError("Specify one of: --id, --key, --file, or --filter");
            }
            else if (modeCount > 1)
            {
                result.AddError("Only one input mode allowed: --id, --key, --file, or --filter");
            }
        });

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var entity = parseResult.GetValue(entityOption)!;
            var id = RecordIdValues.Read(parseResult, idOption);
            var key = parseResult.GetValue(keyOption);
            var file = parseResult.GetValue(fileOption);
            var idColumn = parseResult.GetValue(idColumnOption);
            var filter = parseResult.GetValue(filterOption);
            var force = parseResult.GetValue(forceOption);
            var dryRun = parseResult.GetValue(dryRunOption);
            var reviewed = parseResult.GetValue(reviewedOption);
            var limit = parseResult.GetValue(maxAffectedOption);
            var batchSize = parseResult.GetValue(batchSizeOption);
            var bypassPluginsValue = parseResult.GetValue(bypassPluginsOption);
            var bypassFlows = parseResult.GetValue(bypassFlowsOption);
            var continueOnError = parseResult.GetValue(continueOnErrorOption);
            var profile = parseResult.GetValue(DataCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(DataCommandGroup.EnvironmentOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            var bypassPlugins = DataCommandGroup.ParseBypassPlugins(bypassPluginsValue);

            return await ExecuteAsync(
                entity, id, key, file, idColumn, filter,
                force, dryRun, reviewed, limit, batchSize,
                bypassPlugins, bypassFlows, continueOnError,
                profile, environment, globalOptions,
                cancellationToken, providerFactory);
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(
        string entity,
        Guid? id,
        string? key,
        FileInfo? file,
        string? idColumn,
        string? filter,
        bool force,
        bool dryRun,
        string? reviewed,
        int? limit,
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
            // A filter FetchXML cannot express exactly is refused before signing in or reading anything (#1705).
            if (!string.IsNullOrEmpty(filter))
            {
                DataFilter.Translate(entity, filter);
            }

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
            {
                await EnvironmentConfirmation.EnsureAsync(serviceProvider, "data.delete",
                    ReviewedChange.ConfirmedEnvironment(serviceProvider, globalOptions, reviewed), cancellationToken);
            }

            if (!globalOptions.IsJsonMode)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
            }

            var dataQueryService = serviceProvider.GetRequiredService<IDataQueryService>();
            var bulkExecutor = serviceProvider.GetRequiredService<IBulkOperationExecutor>();

            // Resolve IDs to delete based on input mode
            List<Guid> idsToDelete;

            if (id.HasValue)
            {
                idsToDelete = [id.Value];
            }
            else if (!string.IsNullOrEmpty(key))
            {
                var resolvedId = await dataQueryService.ResolveByAlternateKeyAsync(entity, key, cancellationToken);
                if (resolvedId == null)
                {
                    WriteError(globalOptions, "RECORD_NOT_FOUND", $"No record found with key: {key}");
                    return ExitCodes.NotFoundError;
                }
                idsToDelete = [resolvedId.Value];
            }
            else if (file != null)
            {
                // The ids come only from --id-column or the table's primary id column; anything else is refused (#1915).
                var recordIdFileService = serviceProvider.GetRequiredService<IRecordIdFileService>();
                idsToDelete = (await recordIdFileService.ReadIdsAsync(file.FullName, entity, idColumn, cancellationToken)).ToList();
                if (idsToDelete.Count == 0)
                {
                    WriteError(globalOptions, "NO_RECORDS", "No record IDs found in file");
                    return ExitCodes.ValidationError;
                }
            }
            else if (!string.IsNullOrEmpty(filter))
            {
                if (!globalOptions.IsJsonMode)
                {
                    Console.Error.WriteLine("Querying records to delete...");
                }
                idsToDelete = (await dataQueryService.QueryIdsByFilterAsync(entity, filter, limit, cancellationToken)).ToList();
                if (idsToDelete.Count == 0)
                {
                    // The reviewed records no longer match: that is a refusal, not a run with nothing to do.
                    if (reviewed != null)
                    {
                        await dataQueryService.EnsureReviewedAsync(
                            new DataChange(DataChangeKind.Delete, entity, []), reviewed, cancellationToken);
                    }

                    if (!globalOptions.IsJsonMode)
                    {
                        Console.Error.WriteLine("No records match the filter.");
                    }
                    else
                    {
                        WriteJsonResult(new DeleteResult { Success = true, DeletedCount = 0 });
                    }
                    return ExitCodes.Success;
                }
            }
            else
            {
                WriteError(globalOptions, "INVALID_INPUT", "No input mode specified");
                return ExitCodes.InvalidArguments;
            }

            // Check limit
            if (limit.HasValue && idsToDelete.Count > limit.Value)
            {
                // With --filter, reading stops once the limit is passed, so the count is a lower bound.
                WriteError(globalOptions, "LIMIT_EXCEEDED", string.IsNullOrEmpty(filter)
                    ? $"{idsToDelete.Count} records were given, more than --max-affected {limit.Value}. Nothing was deleted."
                    : $"At least {idsToDelete.Count} records match the filter, more than --max-affected {limit.Value}. Nothing was deleted.");
                return ExitCodes.ValidationError;
            }

            // A person judges the delete by the records' names, and the preview is what the records are compared with
            // before the delete. With --force or --reviewed nobody is asked, so there is no preview.
            var change = new DataChange(DataChangeKind.Delete, entity, idsToDelete.ConvertAll(deleteId => new Entity(entity, deleteId)));
            var preview = dryRun || (!force && reviewed == null)
                ? await dataQueryService.PreviewChangeAsync(change, cancellationToken)
                : null;

            var shown = idsToDelete.Count <= 10 ? idsToDelete.Count : 5;

            // Show preview and get confirmation
            if (!globalOptions.IsJsonMode)
            {
                Console.Error.WriteLine($"Records to delete: {idsToDelete.Count}");
                Console.Error.WriteLine();

                if (shown < idsToDelete.Count)
                {
                    Console.Error.WriteLine($"  (showing first {shown} of {idsToDelete.Count})");
                }

                for (var i = 0; i < shown; i++)
                {
                    var record = preview?.Records[i];
                    Console.Error.WriteLine($"  {ReviewedChange.RecordLine(idsToDelete[i], record?.Name)}" +
                        (record is { Found: false } ? ": does not exist or cannot be read" : ""));
                }

                if (shown < idsToDelete.Count)
                {
                    Console.Error.WriteLine("  ...");
                }

                Console.Error.WriteLine();
            }

            // Dry-run mode: show what would be deleted and exit
            if (dryRun)
            {
                var previewed = await EnvironmentConfirmation.DescribeAsync(serviceProvider, cancellationToken);
                if (globalOptions.IsJsonMode)
                {
                    WriteJsonResult(new DeleteResult
                    {
                        Success = true,
                        DryRun = true,
                        Environment = previewed,
                        RecordCount = idsToDelete.Count,
                        RecordIds = idsToDelete,
                        Records = preview!.Records.Select(r => new DeleteRecordInfo { RecordId = r.Id, Name = r.Name, Found = r.Found }).ToList(),
                        ReviewCode = preview.ReviewCode,
                        NoReviewCodeReason = preview.NoReviewCodeReason
                    });
                }
                else
                {
                    ReviewedChange.WriteCode(preview!, previewed, shown);
                    Console.Error.WriteLine("[Dry-Run] No records deleted.");
                }
                return ExitCodes.Success;
            }

            // Confirmation prompt (unless --force or --reviewed)
            if (reviewed != null)
            {
                await dataQueryService.EnsureReviewedAsync(change, reviewed, cancellationToken);
            }
            else if (!force)
            {
                if (!DataCommandGroup.IsInputRedirected())
                {
                    ReviewedChange.WriteMissingCode(preview!);
                    Console.Error.Write($"Type 'delete {idsToDelete.Count}' to confirm, or Ctrl+C to cancel: ");
                    var confirmation = Console.ReadLine();

                    if (confirmation != $"delete {idsToDelete.Count}")
                    {
                        Console.Error.WriteLine("Cancelled.");
                        return ExitCodes.Success;
                    }
                    Console.Error.WriteLine();

                    // Records can start or stop matching while the confirmation waits.
                    if (!string.IsNullOrEmpty(filter))
                    {
                        await dataQueryService.EnsureFilterSelectionUnchangedAsync(
                            entity, filter, limit, idsToDelete, cancellationToken);
                    }

                    await dataQueryService.EnsureUnchangedAsync(preview!, cancellationToken);
                }
                else
                {
                    WriteError(globalOptions, "CONFIRMATION_REQUIRED",
                        "Use --reviewed with the review code of a --dry-run, or --force to skip confirmation, in non-interactive mode");
                    return ExitCodes.ConfirmationRequired;
                }
            }

            // Execute delete
            if (!globalOptions.IsJsonMode)
            {
                Console.Error.WriteLine($"Deleting {idsToDelete.Count} record(s) from '{entity}'...");
                Console.Error.WriteLine();
            }

            var options = new BulkOperationOptions
            {
                BatchSize = batchSize,
                ContinueOnError = continueOnError,
                BypassCustomLogic = bypassPlugins,
                BypassPowerAutomateFlows = bypassFlows
            };

            // Progress reporting
            var progress = new Progress<ProgressSnapshot>(snapshot =>
            {
                if (!globalOptions.IsJsonMode)
                {
                    Console.Error.Write($"\r  Progress: {snapshot.Processed:N0}/{snapshot.Total:N0} " +
                        $"({snapshot.PercentComplete:F1}%) | {snapshot.InstantRatePerSecond:F0}/s");
                }
            });

            var result = await bulkExecutor.DeleteMultipleAsync(
                entity,
                idsToDelete,
                options,
                progress: progress,
                cancellationToken: cancellationToken);

            // A run of one batch at a time returns its partial counts when cancelled (a parallel run throws). Report it
            // as a cancellation, with the counts so far, when the cancellation cut a batch short; a run whose every
            // batch was answered before the cancellation arrived finished, and is reported as such.
            var cancelled = result.WasCancelled;
            var unconfirmed = result.Errors.Count(e => e.IsUnconfirmed);

            if (!globalOptions.IsJsonMode)
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine();
            }

            // Output results
            if (globalOptions.IsJsonMode)
            {
                WriteJsonResult(new DeleteResult
                {
                    Success = result.IsSuccess && !cancelled,
                    Cancelled = cancelled,
                    DeletedCount = result.SuccessCount,
                    FailedCount = result.FailureCount - unconfirmed,
                    UnconfirmedCount = unconfirmed,
                    NotAttemptedCount = result.NotAttemptedCount,
                    DurationMs = result.Duration.TotalMilliseconds,
                    Errors = result.Errors.Select(e => new DeleteErrorInfo
                    {
                        RecordId = e.RecordId,
                        IsUnconfirmed = e.IsUnconfirmed,
                        ErrorCode = e.ErrorCode.ToString(),
                        Message = e.Message,
                        RefusedBatch = e.RefusedBatch
                    }).ToList()
                });
            }
            else
            {
                WriteTextResult(result, cancelled, unconfirmed);
                DataWriteOutcome.WriteRefusedBatches(result.Errors.Select(e => (e.RefusedBatch, $"record {e.RecordId}")), continueOnError);
                DataWriteOutcome.WriteStoppedAtError(continueOnError, cancelled, result.FailureCount - unconfirmed, unconfirmed, result.NotAttemptedCount);
            }

            return DataWriteOutcome.ToExitCode(result.IsSuccess, cancelled, unconfirmed);
        }
        catch (OperationCanceledException)
        {
            if (!globalOptions.IsJsonMode)
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine("Delete cancelled.");
            }
            return ExitCodes.Failure;
        }
        catch (PPDS.Dataverse.Security.DataverseConnectionException ex) when (ex.PartialResult is { } done)
        {
            return DataWriteOutcome.WriteBrokenOff(ex, done, "delete", "Deleted", globalOptions.IsJsonMode, globalOptions.Debug, JsonOptions);
        }
        catch (RecordsChangedException ex)
        {
            return ReviewedChange.WriteRefusal(ex, globalOptions.IsJsonMode, globalOptions.Debug, JsonOptions);
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: "deleting records", debug: globalOptions.Debug);
            if (globalOptions.IsJsonMode)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { success = false, error }, JsonOptions));
            }
            else
            {
                Console.Error.WriteLine($"Error: {error.Message}");
                if (globalOptions.Debug && !string.IsNullOrEmpty(error.Details))
                {
                    Console.Error.WriteLine(error.Details);
                }
            }
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    private static void WriteTextResult(BulkOperationResult result, bool cancelled, int unconfirmed)
    {
        Console.Error.WriteLine(cancelled ? "Delete cancelled." : "Delete complete");
        Console.Error.WriteLine();
        Console.Error.WriteLine($"  Deleted: {result.SuccessCount:N0}");

        var rejected = result.FailureCount - unconfirmed;
        if (rejected > 0)
        {
            Console.Error.WriteLine($"  Failed: {rejected:N0}");
        }

        if (result.NotAttemptedCount > 0)
        {
            Console.Error.WriteLine($"  Not attempted: {result.NotAttemptedCount:N0}");
        }

        if (unconfirmed > 0)
        {
            Console.Error.WriteLine($"  Unconfirmed: {unconfirmed:N0} (verify the target before retrying)");
        }

        Console.Error.WriteLine($"  Duration: {result.Duration:mm\\:ss\\.fff}");

        if (result.Errors.Count > 0)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("Errors:");

            // Group errors by error code
            var groupedErrors = result.Errors
                .GroupBy(e => e.ErrorCode)
                .OrderByDescending(g => g.Count());

            foreach (var group in groupedErrors.Take(5))
            {
                Console.Error.WriteLine($"  {group.Key}: {group.Count()} occurrence(s)");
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

    private static void WriteJsonResult(DeleteResult result)
    {
        Console.WriteLine(JsonSerializer.Serialize(result, JsonOptions));
    }

    private static void WriteError(GlobalOptionValues globalOptions, string code, string message)
    {
        if (globalOptions.IsJsonMode)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                success = false,
                error = new { code, message }
            }, JsonOptions));
        }
        else
        {
            Console.Error.WriteLine($"Error: {message}");
        }
    }

    private sealed class DeleteResult
    {
        public bool Success { get; init; }
        public bool Cancelled { get; init; }
        public bool DryRun { get; init; }
        public PreviewedEnvironment? Environment { get; init; }
        public int RecordCount { get; init; }
        public int DeletedCount { get; init; }
        public int FailedCount { get; init; }
        public int NotAttemptedCount { get; init; }
        public int UnconfirmedCount { get; init; }
        public double DurationMs { get; init; }
        public List<Guid>? RecordIds { get; init; }
        public List<DeleteRecordInfo>? Records { get; init; }
        public string? ReviewCode { get; init; }
        public string? NoReviewCodeReason { get; init; }
        public List<DeleteErrorInfo>? Errors { get; init; }
    }

    private sealed class DeleteRecordInfo
    {
        public Guid RecordId { get; init; }
        public string? Name { get; init; }
        public bool Found { get; init; }
    }

    private sealed class DeleteErrorInfo
    {
        public Guid? RecordId { get; init; }
        public bool IsUnconfirmed { get; init; }
        public string? ErrorCode { get; init; }
        public string? Message { get; init; }
        public RefusedBatch? RefusedBatch { get; init; }
    }
}
