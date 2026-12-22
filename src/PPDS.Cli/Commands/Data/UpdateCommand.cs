using System.CommandLine;
using System.Globalization;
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
/// Update records in a Dataverse entity.
/// Supports single-record update (by ID or alternate key), bulk update from file, and query-based update.
/// Unlike load (upsert), update fails if the record doesn't exist.
/// </summary>
public static class UpdateCommand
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

        var idOption = RecordIdValues.Id(new Option<string?>("--id")
        {
            Description = $"Record ID to update: {RecordIdText.Rule}"
        });

        var keyOption = new Option<string?>("--key", "-k")
        {
            Description = "Alternate key field(s) for lookup. Format: field=value or field1=value1,field2=value2 for composite keys."
        };

        var fileOption = new Option<FileInfo?>("--file")
        {
            Description = "Path to a CSV file of records to update, UTF-8 with or without a byte order mark: a header row, the table's primary id column (or --id-column) and the columns to update; RFC 4180 quoting. An empty cell clears its column. A file that is not UTF-8, a malformed row, a bad or repeated id or a value not in its column's form refuses the whole file before anything is written"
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
            Description = "Column name containing record IDs in CSV file (default: entity primary key)"
        };

        var filterOption = new Option<string?>("--filter")
        {
            Description = "SQL condition selecting the records to update (e.g., \"statecode = 0 AND name like 'Contoso%'\"): a column compared with a literal, IN, LIKE, IS NULL or BETWEEN, joined by AND and OR; a choice or status column by its number, a yes/no column by 0 or 1; anything else is refused before any record is read"
        };

        var setOption = new Option<string?>("--set", "-s")
        {
            Description = "Field values to set: field=value pairs separated by commas. A value with no comma and no double quote is written as is; otherwise wrap the whole value in double quotes and double each quote in it (name=\"Smith, \"\"Jr\"\"\"). Unquoted null clears the column. Each value must be in its column's form (numbers as 1234.5, dates as 2024-01-15T09:30:00Z); anything else is refused before any record is read. Required for --id, --key, or --filter modes."
        };

        var mappingOption = new Option<FileInfo?>("--mapping", "-m")
        {
            Description = "Path to column mapping JSON file (for --file mode): each entry renames a header (field), leaves it out (skip), or gives its dateFormat or optionsetMap; a lookup takes the record's GUID only; names are case-sensitive, and repeated or unknown entries, or an entry for a header the file does not have, are refused"
        };
        mappingOption.Validators.Add(result =>
        {
            var file = result.GetValue(mappingOption);
            if (file is { Exists: false })
            {
                result.AddError($"Mapping file not found: {file.FullName}");
            }
        });

        var forceOption = new Option<bool>("--force")
        {
            Description = "Skip confirmation prompt (required for non-interactive execution). With --filter, the records are selected again when this runs. Nothing is compared with an earlier --dry-run: for that, use --reviewed instead.",
            DefaultValueFactory = _ => false
        };

        var reviewedOption = ReviewedChange.CreateOption("update");

        var dryRunOption = new Option<bool>("--dry-run")
        {
            Description = "Show the number of records, the current and new values (of up to 10 records; of every record with -f json) and a review code for --reviewed, without updating",
            DefaultValueFactory = _ => false
        };

        var maxAffectedOption = new Option<int?>("--max-affected")
        {
            Description = "Maximum number of records to update: if more match, nothing is updated"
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

        var command = new Command("update", "Update records in a Dataverse entity (fails if record doesn't exist)")
        {
            entityOption,
            idOption,
            keyOption,
            fileOption,
            idColumnOption,
            filterOption,
            setOption,
            mappingOption,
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

        // Validate input modes and --set requirement
        command.Validators.Add(result =>
        {
            // Whether --id was given: its value is checked by the option itself.
            var idGiven = result.GetResult(idOption) is not null;
            var key = result.GetValue(keyOption);
            var file = result.GetValue(fileOption);
            var filter = result.GetValue(filterOption);
            var set = result.GetValue(setOption);

            var modeCount = (idGiven ? 1 : 0) +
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

            // The file gives the values: --set beside --file would be ignored, so it is refused (#1917).
            if (file != null && !string.IsNullOrEmpty(set))
            {
                result.AddError("--set cannot be combined with --file: the file gives the values to write.");
            }

            // --set is required for --id, --key, and --filter modes (not for --file which has values in the file)
            if (file == null && string.IsNullOrEmpty(set) && modeCount == 1)
            {
                result.AddError("--set is required when using --id, --key, or --filter. Use --set \"field=value\" to specify values to update.");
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
            var set = parseResult.GetValue(setOption);
            var mapping = parseResult.GetValue(mappingOption);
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
                entity, id, key, file, idColumn, filter, set, mapping,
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
        string? set,
        FileInfo? mapping,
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
                await EnvironmentConfirmation.EnsureAsync(serviceProvider, "data.update",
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
            var valueService = serviceProvider.GetRequiredService<IDataUpdateValueService>();

            // The --set values are converted by each column's type from metadata before any record is read (#1917).
            var setValues = file == null
                ? await valueService.ConvertSetValuesAsync(entity, set!, cancellationToken)
                : null;

            // Build entities to update based on input mode
            List<Entity> entitiesToUpdate;

            if (id.HasValue)
            {
                var updateEntity = new Entity(entity, id.Value);
                ApplySetValues(updateEntity, setValues!);
                entitiesToUpdate = [updateEntity];
            }
            else if (!string.IsNullOrEmpty(key))
            {
                var resolvedId = await dataQueryService.ResolveByAlternateKeyAsync(entity, key, cancellationToken);
                if (resolvedId == null)
                {
                    WriteError(globalOptions, "RECORD_NOT_FOUND", $"No record found with key: {key}");
                    return ExitCodes.NotFoundError;
                }
                var updateEntity = new Entity(entity, resolvedId.Value);
                ApplySetValues(updateEntity, setValues!);
                entitiesToUpdate = [updateEntity];
            }
            else if (file != null)
            {
                entitiesToUpdate = (await valueService.ReadUpdateFileAsync(
                    entity, file.FullName, idColumn, mapping?.FullName, cancellationToken)).ToList();
                if (entitiesToUpdate.Count == 0)
                {
                    WriteError(globalOptions, "NO_RECORDS", "No records found in file");
                    return ExitCodes.ValidationError;
                }
            }
            else if (!string.IsNullOrEmpty(filter))
            {
                if (!globalOptions.IsJsonMode)
                {
                    Console.Error.WriteLine("Querying records to update...");
                }
                var ids = await dataQueryService.QueryIdsByFilterAsync(entity, filter, limit, cancellationToken);
                if (ids.Count == 0)
                {
                    // The reviewed records no longer match: that is a refusal, not a run with nothing to do.
                    if (reviewed != null)
                    {
                        await dataQueryService.EnsureReviewedAsync(
                            new DataChange(DataChangeKind.Update, entity, []), reviewed, cancellationToken);
                    }

                    if (!globalOptions.IsJsonMode)
                    {
                        Console.Error.WriteLine("No records match the filter.");
                    }
                    else
                    {
                        WriteJsonResult(new UpdateResult { Success = true, UpdatedCount = 0 });
                    }
                    return ExitCodes.Success;
                }

                // Build update entities with the --set values
                entitiesToUpdate = ids.Select(recordId =>
                {
                    var updateEntity = new Entity(entity, recordId);
                    ApplySetValues(updateEntity, setValues!);
                    return updateEntity;
                }).ToList();
            }
            else
            {
                WriteError(globalOptions, "INVALID_INPUT", "No input mode specified");
                return ExitCodes.InvalidArguments;
            }

            // Check limit
            if (limit.HasValue && entitiesToUpdate.Count > limit.Value)
            {
                // With --filter, reading stops once the limit is passed, so the count is a lower bound.
                WriteError(globalOptions, "LIMIT_EXCEEDED", string.IsNullOrEmpty(filter)
                    ? $"{entitiesToUpdate.Count} records were given, more than --max-affected {limit.Value}. Nothing was updated."
                    : $"At least {entitiesToUpdate.Count} records match the filter, more than --max-affected {limit.Value}. Nothing was updated.");
                return ExitCodes.ValidationError;
            }

            // A person judges the change by the current and the new values, and the preview is what the records are
            // compared with before the update. With --force or --reviewed nobody is asked, so there is no preview.
            var change = new DataChange(DataChangeKind.Update, entity, entitiesToUpdate);
            var preview = dryRun || (!force && reviewed == null)
                ? await dataQueryService.PreviewChangeAsync(change, cancellationToken)
                : null;
            var shown = entitiesToUpdate.Count <= 10 ? entitiesToUpdate.Count : 5;

            // Show preview and get confirmation
            if (!globalOptions.IsJsonMode)
            {
                Console.Error.WriteLine($"Records to update: {entitiesToUpdate.Count}");

                // Show fields being updated
                var sampleEntity = entitiesToUpdate[0];
                var fieldsToUpdate = sampleEntity.Attributes.Keys.ToList();
                Console.Error.WriteLine($"Fields to update: {string.Join(", ", fieldsToUpdate)}");

                Console.Error.WriteLine();
                if (shown < entitiesToUpdate.Count)
                {
                    Console.Error.WriteLine($"  (showing first {shown} of {entitiesToUpdate.Count})");
                }

                if (preview != null)
                {
                    foreach (var record in preview.Records.Take(shown))
                    {
                        WritePreview(record);
                    }
                }
                else
                {
                    foreach (var updateEntity in entitiesToUpdate.Take(shown))
                    {
                        Console.Error.WriteLine($"  {updateEntity.Id}");
                    }
                }

                if (shown < entitiesToUpdate.Count)
                {
                    Console.Error.WriteLine("  ...");
                }

                Console.Error.WriteLine();
            }

            // Dry-run mode: show what would be updated and exit
            if (dryRun)
            {
                var previewed = await EnvironmentConfirmation.DescribeAsync(serviceProvider, cancellationToken);
                if (globalOptions.IsJsonMode)
                {
                    WriteJsonResult(new UpdateResult
                    {
                        Success = true,
                        DryRun = true,
                        Environment = previewed,
                        RecordCount = entitiesToUpdate.Count,
                        RecordIds = entitiesToUpdate.Select(e => e.Id).ToList(),
                        Records = preview!.Records.Select(ToRecordInfo).ToList(),
                        ReviewCode = preview.ReviewCode,
                        NoReviewCodeReason = preview.NoReviewCodeReason
                    });
                }
                else
                {
                    ReviewedChange.WriteCode(preview!, previewed, shown);
                    Console.Error.WriteLine("[Dry-Run] No records updated.");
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
                    Console.Error.Write($"Type 'update {entitiesToUpdate.Count}' to confirm, or Ctrl+C to cancel: ");
                    var confirmation = Console.ReadLine();

                    if (confirmation != $"update {entitiesToUpdate.Count}")
                    {
                        Console.Error.WriteLine("Cancelled.");
                        return ExitCodes.Success;
                    }
                    Console.Error.WriteLine();

                    // Records can start or stop matching while the confirmation waits.
                    if (!string.IsNullOrEmpty(filter))
                    {
                        await dataQueryService.EnsureFilterSelectionUnchangedAsync(
                            entity, filter, limit, entitiesToUpdate.Select(e => e.Id).ToList(), cancellationToken);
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

            // Execute update
            if (!globalOptions.IsJsonMode)
            {
                Console.Error.WriteLine($"Updating {entitiesToUpdate.Count} record(s) in '{entity}'...");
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

            var result = await bulkExecutor.UpdateMultipleAsync(
                entity,
                entitiesToUpdate,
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
                WriteJsonResult(new UpdateResult
                {
                    Success = result.IsSuccess && !cancelled,
                    Cancelled = cancelled,
                    UpdatedCount = result.SuccessCount,
                    FailedCount = result.FailureCount - unconfirmed,
                    UnconfirmedCount = unconfirmed,
                    NotAttemptedCount = result.NotAttemptedCount,
                    DurationMs = result.Duration.TotalMilliseconds,
                    Errors = result.Errors.Select(e => new UpdateErrorInfo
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
                Console.Error.WriteLine("Update cancelled.");
            }
            return ExitCodes.Failure;
        }
        catch (PPDS.Dataverse.Security.DataverseConnectionException ex) when (ex.PartialResult is { } done)
        {
            return DataWriteOutcome.WriteBrokenOff(ex, done, "update", "Updated", globalOptions.IsJsonMode, globalOptions.Debug, JsonOptions);
        }
        catch (RecordsChangedException ex)
        {
            return ReviewedChange.WriteRefusal(ex, globalOptions.IsJsonMode, globalOptions.Debug, JsonOptions);
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: "updating records", debug: globalOptions.Debug);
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

    private static void ApplySetValues(Entity entity, IReadOnlyDictionary<string, object?> values)
    {
        foreach (var (field, value) in values)
        {
            entity[field] = value;
        }
    }

    private static void WritePreview(UpdatePreviewRecord record)
    {
        Console.Error.WriteLine($"  {ReviewedChange.RecordLine(record.Id, record.Name)}");
        if (!record.Found)
        {
            Console.Error.WriteLine("    This record does not exist or cannot be read. Its update will fail.");
            return;
        }

        foreach (var change in record.Changes)
        {
            var start = FirstShownCharacter(change.Current, change.New);
            var current = change.CurrentUnknown && !change.Current.IsNotShown ? "(empty or not readable)" : Describe(change.Current, start);
            Console.Error.WriteLine(change.IsUnchanged
                ? $"    {change.Field}: {current} (unchanged)"
                : $"    {change.Field}: {current} -> {Describe(change.New, start)}");
        }
    }

    /// <summary>Two long texts that start alike are shown from just before their first difference, so that it can be seen.</summary>
    private static int FirstShownCharacter(UpdatePreviewValue current, UpdatePreviewValue next)
    {
        const int before = 20;
        if (current is not { IsText: true, Value: { } a } || next is not { IsText: true, Value: { } b } || a == b) return 0;
        var same = a.AsSpan().CommonPrefixLength(b);
        return same <= 100 - before ? 0 : same - before;
    }

    private static string Describe(UpdatePreviewValue value, int start) => value switch
    {
        { IsNotShown: true } => "(a value that cannot be shown here)",
        { Value: null } => "(empty)",
        { IsText: true } => $"\"{ReviewedChange.Shorten(value.Value, start)}\"",
        { Label: { Length: > 0 } label } => $"{ReviewedChange.Shorten(label)} ({value.Value})",
        _ => value.Value
    };

    private static UpdateRecordInfo ToRecordInfo(UpdatePreviewRecord record) => new()
    {
        RecordId = record.Id,
        Name = record.Name,
        Found = record.Found,
        Changes = record.Changes.Select(c => new UpdateChangeInfo
        {
            Field = c.Field,
            CurrentValue = c.Current.Value,
            CurrentLabel = c.Current.Label,
            CurrentValueUnknown = c.CurrentUnknown,
            NewValue = c.New.Value,
            NewLabel = c.New.Label
        }).ToList()
    };

    private static void WriteTextResult(BulkOperationResult result, bool cancelled, int unconfirmed)
    {
        Console.Error.WriteLine(cancelled ? "Update cancelled." : "Update complete");
        Console.Error.WriteLine();
        Console.Error.WriteLine($"  Updated: {result.SuccessCount:N0}");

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

    private static void WriteJsonResult(UpdateResult result)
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

    private sealed class UpdateResult
    {
        public bool Success { get; init; }
        public bool Cancelled { get; init; }
        public bool DryRun { get; init; }
        public PreviewedEnvironment? Environment { get; init; }
        public int RecordCount { get; init; }
        public int UpdatedCount { get; init; }
        public int FailedCount { get; init; }
        public int NotAttemptedCount { get; init; }
        public int UnconfirmedCount { get; init; }
        public double DurationMs { get; init; }
        public List<Guid>? RecordIds { get; init; }
        public List<UpdateRecordInfo>? Records { get; init; }
        public string? ReviewCode { get; init; }
        public string? NoReviewCodeReason { get; init; }
        public List<UpdateErrorInfo>? Errors { get; init; }
    }

    private sealed class UpdateRecordInfo
    {
        public Guid RecordId { get; init; }
        public string? Name { get; init; }
        public bool Found { get; init; }
        public required List<UpdateChangeInfo> Changes { get; init; }
    }

    private sealed class UpdateChangeInfo
    {
        public required string Field { get; init; }
        public string? CurrentValue { get; init; }
        public string? CurrentLabel { get; init; }
        public bool CurrentValueUnknown { get; init; }
        public string? NewValue { get; init; }
        public string? NewLabel { get; init; }
    }

    private sealed class UpdateErrorInfo
    {
        public Guid? RecordId { get; init; }
        public bool IsUnconfirmed { get; init; }
        public string? ErrorCode { get; init; }
        public string? Message { get; init; }
        public RefusedBatch? RefusedBatch { get; init; }
    }
}
