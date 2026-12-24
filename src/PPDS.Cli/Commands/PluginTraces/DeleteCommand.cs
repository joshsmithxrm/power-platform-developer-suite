using System.CommandLine;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.InputRules;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.PluginTraces;

namespace PPDS.Cli.Commands.PluginTraces;

/// <summary>
/// Delete plugin trace logs.
/// </summary>
public static class DeleteCommand
{
    public static Command Create()
    {
        var traceIdArgument = RecordIdValues.Id(new Argument<Guid?>("trace-id")
        {
            Description = "The plugin trace ID to delete",
            Arity = ArgumentArity.ZeroOrOne
        });

        var idsOption = RecordIdValues.IdList(new Option<string?>("--ids")
        {
            Description = "Comma-separated list of trace IDs to delete (commas only, no spaces)"
        });

        var olderThanOption = new Option<string?>("--older-than")
        {
            Description = "Delete traces created before now minus this age, with now read from this machine's clock in UTC: a whole number from 1 followed by d, h or m (7d, 24h, 30m); nothing else is accepted. Shows the cut-off and the count, then asks to confirm unless --force"
        };

        var allOption = new Option<bool>("--all")
        {
            Description = "Delete ALL plugin traces (requires --force)"
        };

        var dryRunOption = new Option<bool>("--dry-run")
        {
            Description = "Preview count without deleting"
        };

        var forceOption = new Option<bool>("--force")
        {
            Description = "Skip confirmation prompt"
        };

        // On list, related and timeline this name is a filter (#2565).
        var tracingIdOption = GlobalOptions.CreateCorrelationIdOption(
            "Correlation ID for distributed tracing of this command. It does not choose which traces are deleted");

        var command = new Command("delete", "Delete plugin trace logs")
        {
            traceIdArgument,
            idsOption,
            olderThanOption,
            allOption,
            dryRunOption,
            forceOption,
            tracingIdOption,
            PluginTracesCommandGroup.ProfileOption,
            EnvironmentConfirmation.Option,
            PluginTracesCommandGroup.EnvironmentOption
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var traceId = parseResult.GetValue(traceIdArgument);
            var ids = parseResult.GetValue(idsOption);
            var olderThan = parseResult.GetValue(olderThanOption);
            var all = parseResult.GetValue(allOption);
            var dryRun = parseResult.GetValue(dryRunOption);
            var force = parseResult.GetValue(forceOption);
            var profile = parseResult.GetValue(PluginTracesCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(PluginTracesCommandGroup.EnvironmentOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteAsync(
                traceId, ids, olderThan, all, dryRun, force,
                profile, environment, globalOptions, cancellationToken);
        });

        return command;
    }

    /// <summary>
    /// Runs the command. <paramref name="connect"/>, <paramref name="clock"/>,
    /// <paramref name="inputRedirected"/> and <paramref name="readLine"/> replace the profile
    /// connection, the system clock, <see cref="Console.IsInputRedirected"/> and
    /// <see cref="Console.ReadLine"/> in tests.
    /// </summary>
    internal static async Task<int> ExecuteAsync(
        Guid? traceId,
        string? ids,
        string? olderThan,
        bool all,
        bool dryRun,
        bool force,
        string? profile,
        string? environment,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<ServiceProvider>>? connect = null,
        TimeProvider? clock = null,
        bool? inputRedirected = null,
        Func<string?>? readLine = null)
    {
        var writer = ServiceFactory.CreateOutputWriter(globalOptions);
        var redirected = inputRedirected ?? Console.IsInputRedirected;
        connect ??= ct => ProfileServiceFactory.CreateFromProfilesAsync(
            profile,
            environment,
            globalOptions.Verbose,
            globalOptions.Debug,
            ProfileServiceFactory.DefaultDeviceCodeCallback,
            ct);

        // Validate: exactly one delete mode must be specified
        var modeCount = (traceId.HasValue ? 1 : 0) +
                        (!string.IsNullOrEmpty(ids) ? 1 : 0) +
                        (!string.IsNullOrEmpty(olderThan) ? 1 : 0) +
                        (all ? 1 : 0);

        if (modeCount == 0)
        {
            var message = "Specify one of: trace-id, --ids, --older-than, or --all";
            var error = new StructuredError(
                ErrorCodes.Validation.InvalidArguments,
                message);
            if (globalOptions.IsJsonMode)
            {
                writer.WriteError(error);
            }
            else
            {
                Console.Error.WriteLine($"Error: {message}");
            }
            return ExitCodes.InvalidArguments;
        }

        if (modeCount > 1)
        {
            var message = "Only one delete mode can be specified at a time.";
            var error = new StructuredError(
                ErrorCodes.Validation.InvalidArguments,
                message);
            if (globalOptions.IsJsonMode)
            {
                writer.WriteError(error);
            }
            else
            {
                Console.Error.WriteLine($"Error: {message}");
            }
            return ExitCodes.InvalidArguments;
        }

        // Validate --all requires --force
        if (all && !force && !dryRun)
        {
            var message = "--all requires --force to confirm deletion of ALL traces, or use --dry-run to preview.";
            var error = new StructuredError(
                ErrorCodes.Validation.InvalidArguments,
                message);
            if (globalOptions.IsJsonMode)
            {
                writer.WriteError(error);
            }
            else
            {
                Console.Error.WriteLine($"Error: {message}");
            }
            return ExitCodes.InvalidArguments;
        }

        // --older-than: the age is parsed, and a run that cannot be confirmed is refused, before
        // anything is read.
        TimeSpan? olderThanAge = null;
        if (!string.IsNullOrEmpty(olderThan))
        {
            StructuredError? error = null;
            try
            {
                olderThanAge = PluginTraceAge.Parse(olderThan);
            }
            catch (PpdsException ex)
            {
                error = new StructuredError(ErrorCodes.Validation.InvalidValue, ex.UserMessage, null, "older-than");
            }

            if (error is null && PluginTraceOlderThanDeletion.ConfirmationProblem(force, dryRun, redirected) is { } problem)
            {
                error = new StructuredError(ErrorCodes.Operation.ConfirmationRequired, problem, null, "older-than");
            }

            if (error != null)
            {
                if (globalOptions.IsJsonMode)
                {
                    writer.WriteError(error);
                }
                else
                {
                    Console.Error.WriteLine($"Error: {error.Message}");
                }
                return error.Code == ErrorCodes.Operation.ConfirmationRequired ? ExitCodes.ConfirmationRequired : ExitCodes.InvalidArguments;
            }
        }

        // On list, related and timeline the same option is a filter, so a forced delete could take more than was meant.
        if (globalOptions.CorrelationId != null && (all || olderThanAge != null))
        {
            Console.Error.WriteLine("Warning: --correlation-id does not filter a delete. It is only the tracing ID of this command, " +
                (all ? "so --all covers every trace." : "so --older-than covers every trace of that age."));
        }

        if (!string.IsNullOrEmpty(ids) && !force && !dryRun && redirected && ParseIds(ids) is { Count: > 1 } toConfirm)
        {
            writer.WriteError(new StructuredError(ErrorCodes.Operation.ConfirmationRequired,
                $"Deleting {toConfirm.Count} traces asks to confirm, which is not possible with redirected input. " +
                "Add --force to delete without asking, or --dry-run to see the count.", null, "ids"));
            return ExitCodes.ConfirmationRequired;
        }

        try
        {
            await using var serviceProvider = await connect(cancellationToken);
            if (!dryRun)
                await EnvironmentConfirmation.EnsureAsync(serviceProvider, "plugin-traces.delete", globalOptions, cancellationToken);

            var traceService = serviceProvider.GetRequiredService<IPluginTraceService>();

            if (!globalOptions.IsJsonMode)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
            }

            // Handle single trace deletion
            if (traceId.HasValue)
            {
                return await DeleteSingleAsync(traceService, traceId.Value, dryRun, globalOptions, writer, cancellationToken);
            }

            // Handle multiple IDs deletion
            if (!string.IsNullOrEmpty(ids))
            {
                var traceIds = ParseIds(ids);
                if (traceIds.Count == 0)
                {
                    var message = "No valid trace IDs provided.";
                    var error = new StructuredError(
                        ErrorCodes.Validation.InvalidArguments,
                        message);
                    if (globalOptions.IsJsonMode)
                    {
                        writer.WriteError(error);
                    }
                    else
                    {
                        Console.Error.WriteLine($"Error: {message}");
                    }
                    return ExitCodes.InvalidArguments;
                }

                return await DeleteByIdsAsync(traceService, traceIds, dryRun, force, readLine ?? Console.ReadLine, globalOptions, writer, cancellationToken);
            }

            // Handle older-than deletion
            if (olderThanAge.HasValue)
            {
                return await DeleteOlderThanAsync(
                    traceService, clock ?? TimeProvider.System, olderThanAge.Value, olderThan!, dryRun, force, redirected,
                    readLine ?? Console.ReadLine, globalOptions, writer, cancellationToken);
            }

            // Handle delete all
            if (all)
            {
                return await DeleteAllAsync(traceService, dryRun, globalOptions, writer, cancellationToken);
            }

            return ExitCodes.Success;
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: "deleting plugin traces", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    private static async Task<int> DeleteSingleAsync(
        IPluginTraceService traceService,
        Guid traceId,
        bool dryRun,
        GlobalOptionValues globalOptions,
        IOutputWriter writer,
        CancellationToken cancellationToken)
    {
        if (dryRun)
        {
            // Check if trace exists
            var trace = await traceService.GetAsync(traceId, cancellationToken);
            var exists = trace != null;

            if (globalOptions.IsJsonMode)
            {
                writer.WriteSuccess(new DryRunOutput { WouldDelete = exists ? 1 : 0 });
            }
            else
            {
                Console.Error.WriteLine(exists
                    ? $"Would delete trace: {traceId}"
                    : $"Trace not found: {traceId}");
            }
            return ExitCodes.Success;
        }

        var deleted = await traceService.DeleteAsync(traceId, cancellationToken);

        if (globalOptions.IsJsonMode)
        {
            writer.WriteSuccess(new DeleteOutput { Deleted = deleted ? 1 : 0 });
        }
        else
        {
            Console.Error.WriteLine(deleted
                ? $"Deleted trace: {traceId}"
                : $"Trace not found: {traceId}");
        }

        return ExitCodes.Success;
    }

    private static async Task<int> DeleteByIdsAsync(
        IPluginTraceService traceService,
        List<Guid> traceIds,
        bool dryRun,
        bool force,
        Func<string?> readLine,
        GlobalOptionValues globalOptions,
        IOutputWriter writer,
        CancellationToken cancellationToken)
    {
        if (dryRun)
        {
            if (globalOptions.IsJsonMode)
            {
                writer.WriteSuccess(new DryRunOutput { WouldDelete = traceIds.Count });
            }
            else
            {
                Console.Error.WriteLine($"Would attempt to delete {traceIds.Count} trace(s).");
            }
            return ExitCodes.Success;
        }

        // Confirm if not forced and more than 1, whatever the output format
        if (!force && traceIds.Count > 1)
        {
            Console.Error.Write($"Delete {traceIds.Count} traces? [y/N] ");
            if (!IsYes(readLine()))
            {
                Console.Error.WriteLine("Cancelled.");
                return ExitCodes.Failure;
            }
        }

        // Create progress reporter
        var progress = new Progress<int>(count =>
        {
            if (!globalOptions.IsJsonMode)
            {
                Console.Error.Write($"\rDeleted {count} of {traceIds.Count}...");
            }
        });

        var deleted = await traceService.DeleteByIdsAsync(traceIds, progress, cancellationToken);

        if (globalOptions.IsJsonMode)
        {
            writer.WriteSuccess(new DeleteOutput { Deleted = deleted });
        }
        else
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine($"Deleted {deleted} trace(s).");
        }

        return ExitCodes.Success;
    }

    private static async Task<int> DeleteOlderThanAsync(
        IPluginTraceService traceService,
        TimeProvider clock,
        TimeSpan duration,
        string typedAge,
        bool dryRun,
        bool force,
        bool inputRedirected,
        Func<string?> readLine,
        GlobalOptionValues globalOptions,
        IOutputWriter writer,
        CancellationToken cancellationToken)
    {
        // The age as typed: the parser accepts one exact form, so it is shown back unchanged.
        var age = typedAge;

        bool Confirm(DateTime cutoff, int count)
        {
            Console.Error.Write($"Delete {count} trace(s) created before {PluginTraceAge.Format(cutoff)} (older than {age})? [y/N] ");
            return IsYes(readLine());
        }

        // Shown on every run that deletes, a forced one too, before the delete starts.
        void Deleting(DateTime cutoff, int count)
            => Console.Error.WriteLine($"Deleting {count} trace(s) created before {PluginTraceAge.Format(cutoff)} (older than {age}; cut-off from this machine's clock, UTC)...");

        var progress = new Progress<int>(current =>
        {
            if (!globalOptions.IsJsonMode)
            {
                Console.Error.Write($"\rDeleted {current}...");
            }
        });

        var result = await PluginTraceOlderThanDeletion.RunAsync(
            traceService,
            clock,
            new OlderThanDeletionRequest(duration, dryRun, force, inputRedirected),
            Confirm,
            Deleting,
            progress,
            cancellationToken);
        var shownCutoff = PluginTraceAge.Format(result.CutoffUtc);

        switch (result.Status)
        {
            case OlderThanDeletionStatus.Previewed:
                if (globalOptions.IsJsonMode)
                {
                    writer.WriteSuccess(new DryRunOutput { WouldDelete = result.Count, Cutoff = shownCutoff });
                }
                else
                {
                    Console.Error.WriteLine($"Would delete {result.Count} trace(s) created before {shownCutoff} (older than {age}).");
                }
                return ExitCodes.Success;

            case OlderThanDeletionStatus.NothingToDelete:
                if (globalOptions.IsJsonMode)
                {
                    writer.WriteSuccess(new DeleteOutput { Deleted = 0, Cutoff = shownCutoff });
                }
                else
                {
                    Console.Error.WriteLine($"No traces created before {shownCutoff} (older than {age}) found.");
                }
                return ExitCodes.Success;

            case OlderThanDeletionStatus.Declined:
                Console.Error.WriteLine("Cancelled.");
                return ExitCodes.Failure;

            default:
                if (globalOptions.IsJsonMode)
                {
                    writer.WriteSuccess(new DeleteOutput { Deleted = result.Deleted, Cutoff = shownCutoff });
                }
                else
                {
                    Console.Error.WriteLine();
                    Console.Error.WriteLine($"Deleted {result.Deleted} trace(s).");
                }
                return ExitCodes.Success;
        }
    }

    private static async Task<int> DeleteAllAsync(
        IPluginTraceService traceService,
        bool dryRun,
        GlobalOptionValues globalOptions,
        IOutputWriter writer,
        CancellationToken cancellationToken)
    {
        // Get count first
        var count = await traceService.CountAsync(null, cancellationToken);

        if (dryRun)
        {
            if (globalOptions.IsJsonMode)
            {
                writer.WriteSuccess(new DryRunOutput { WouldDelete = count });
            }
            else
            {
                Console.Error.WriteLine($"Would delete ALL {count} trace(s).");
            }
            return ExitCodes.Success;
        }

        if (count == 0)
        {
            if (globalOptions.IsJsonMode)
            {
                writer.WriteSuccess(new DeleteOutput { Deleted = 0 });
            }
            else
            {
                Console.Error.WriteLine("No traces to delete.");
            }
            return ExitCodes.Success;
        }

        // Create progress reporter
        var progress = new Progress<int>(current =>
        {
            if (!globalOptions.IsJsonMode)
            {
                Console.Error.Write($"\rDeleted {current} of {count}...");
            }
        });

        var deleted = await traceService.DeleteAllAsync(progress, cancellationToken);

        if (globalOptions.IsJsonMode)
        {
            writer.WriteSuccess(new DeleteOutput { Deleted = deleted });
        }
        else
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine($"Deleted {deleted} trace(s).");
        }

        return ExitCodes.Success;
    }

    private static List<Guid> ParseIds(string idsString)
    {
        var result = new List<Guid>();
        var parts = idsString.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var part in parts)
        {
            if (Guid.TryParse(part, out var guid))
            {
                result.Add(guid);
            }
        }

        return result;
    }

    /// <summary>The prompt's answer: only <c>y</c> or <c>yes</c> (any case, spaces around ignored) deletes.</summary>
    internal static bool IsYes(string? answer)
    {
        var response = answer?.Trim().ToLowerInvariant();
        return response == "y" || response == "yes";
    }

    #region Output Models

    private sealed class DeleteOutput
    {
        [JsonPropertyName("deleted")]
        public int Deleted { get; set; }

        /// <summary>The cut-off (UTC) for <c>--older-than</c>; absent for the other forms.</summary>
        [JsonPropertyName("cutoff")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Cutoff { get; set; }
    }

    private sealed class DryRunOutput
    {
        [JsonPropertyName("wouldDelete")]
        public int WouldDelete { get; set; }

        /// <summary>The cut-off (UTC) for <c>--older-than</c>; absent for the other forms.</summary>
        [JsonPropertyName("cutoff")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Cutoff { get; set; }
    }

    #endregion
}
