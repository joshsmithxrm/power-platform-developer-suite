using System.CommandLine;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.WebResources;

namespace PPDS.Cli.Commands.WebResources;

/// <summary>
/// Push locally-modified web resources back to Dataverse with conflict detection.
/// </summary>
public static class PushCommand
{
    public static Command Create()
    {
        var folderArgument = new Argument<string>("folder")
        {
            Description = "Folder previously populated by 'ppds webresources pull'"
        };

        var overwriteConflictsOption = new Option<bool>("--overwrite-conflicts")
        {
            Description = "Push even when resources have changed on the server since the last pull, overwriting those changes. Does not allow a push to a different environment. Does not overwrite a resource whose server state is unknown (not found, or an unconfirmed earlier upload that cannot be verified)."
        };

        var allowOtherEnvironmentOption = new Option<bool>("--allow-other-environment")
        {
            Description = "Allow a push to the connected environment when the folder was pulled from a different one. Does not skip conflict detection: the connected environment's modification times are compared with those recorded at the pull, which usually differ, so add --overwrite-conflicts if you mean to overwrite there too."
        };

        var dryRunOption = new Option<bool>("--dry-run")
        {
            Description = "Preview what would be pushed without uploading. Still authenticates and, unless --overwrite-conflicts is given, queries the server for conflict detection. An unconfirmed earlier upload is still checked by reading its server draft even with --overwrite-conflicts, and can still block the preview."
        };

        var publishOption = new Option<bool>("--publish")
        {
            Description = "After upload, run the Dataverse Publish step on the uploaded resources (required before changes take effect in apps)"
        };

        var command = new Command("push", "Push locally-modified web resources back to Dataverse")
        {
            folderArgument,
            WebResourcesCommandGroup.ProfileOption,
            WebResourcesCommandGroup.EnvironmentOption,
            EnvironmentConfirmation.Option,
            overwriteConflictsOption,
            allowOtherEnvironmentOption,
            dryRunOption,
            publishOption
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var path = parseResult.GetValue(folderArgument)!;
            var profile = parseResult.GetValue(WebResourcesCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(WebResourcesCommandGroup.EnvironmentOption);
            var overwriteConflicts = parseResult.GetValue(overwriteConflictsOption);
            var allowOtherEnvironment = parseResult.GetValue(allowOtherEnvironmentOption);
            var dryRun = parseResult.GetValue(dryRunOption);
            var publish = parseResult.GetValue(publishOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteAsync(
                path, profile, environment, overwriteConflicts, allowOtherEnvironment,
                dryRun, publish, globalOptions, cancellationToken);
        });

        return command;
    }

    /// <summary>
    /// Status line after a push to an environment other than the one the folder was pulled from (#2020).
    /// </summary>
    internal const string OtherEnvironmentNotRecordedMessage =
        "This push went to an environment other than the one this folder was pulled from; the tracking file was left unchanged.";

    /// <summary>Follows <see cref="OtherEnvironmentNotRecordedMessage"/> when files were sent (#2091).</summary>
    internal const string OtherEnvironmentNextPushMessage =
        "The next push there compares with the times of the original environment again, so it also reports the files sent now as conflicts.";

    /// <summary>
    /// Runs the command. <paramref name="connect"/> builds the connected service provider;
    /// tests pass a stand-in so no sign-in can start.
    /// </summary>
    internal static async Task<int> ExecuteAsync(
        string path,
        string? profile,
        string? environment,
        bool overwriteConflicts,
        bool allowOtherEnvironment,
        bool dryRun,
        bool publish,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<ServiceProvider>>? connect = null)
    {
        var writer = ServiceFactory.CreateOutputWriter(globalOptions);

        connect ??= ct => ProfileServiceFactory.CreateFromProfilesAsync(
            profile,
            environment,
            globalOptions.Verbose,
            globalOptions.Debug,
            ProfileServiceFactory.DefaultDeviceCodeCallback,
            ct);

        // Validate filesystem preconditions before authenticating — avoids a wasted auth round-trip
        // (and a misleading "Connected as ..." banner) when the user pointed push at a folder that
        // hasn't been pulled yet.
        try
        {
            ValidatePushTarget(path);
        }
        catch (PpdsException ex)
        {
            var error = ExceptionMapper.Map(ex, context: $"pushing web resources from '{path}'", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }

        try
        {
            await using var serviceProvider = await connect(cancellationToken);
            if (!dryRun)
                await EnvironmentConfirmation.EnsureAsync(serviceProvider, "webresources.push", globalOptions, cancellationToken);

            var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();

            if (!globalOptions.IsJsonMode)
            {
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
            }

            var sync = serviceProvider.GetRequiredService<IWebResourceSyncService>();
            var pushOptions = new PushOptions(
                Folder: path,
                CurrentEnvironmentUrl: connectionInfo.EnvironmentUrl,
                OverwriteConflicts: overwriteConflicts,
                AllowOtherEnvironment: allowOtherEnvironment,
                DryRun: dryRun,
                Publish: publish);

            var progress = globalOptions.IsJsonMode ? null : new StderrOperationProgress();
            PushResult result;
            try
            {
                result = await sync.PushAsync(pushOptions, progress, cancellationToken);
            }
            finally
            {
                progress?.EndInlineLine();
            }

            var notAnswered = DescribeNotAnswered(result.Errors, path);
            if (result.Conflicts.Count > 0)
            {
                var (summary, guidance) = DescribeConflicts(result.Conflicts, result.OtherEnvironment);
                if (globalOptions.IsJsonMode)
                {
                    var conflicts = $"Push conflicts: {summary} {guidance}";
                    var conflictError = notAnswered is null
                        ? new StructuredError(ErrorCodes.WebResource.Conflict, conflicts, null, path)
                        : notAnswered with { Message = $"{notAnswered.Message} {conflicts}" };
                    writer.WriteResult(new CommandResult<PushOutput>
                    {
                        Success = false,
                        Data = BuildOutput(path, result),
                        Error = conflictError,
                    });
                }
                else
                {
                    foreach (var item in result.Pushed)
                        Console.Error.WriteLine($"Pushed {item.Name}");
                    if (publish && (result.Pushed.Count > 0 || result.PublishedCount > 0))
                        Console.Error.WriteLine($"Published {result.PublishedCount} web resource(s)");
                    if (result.OtherEnvironment && result.Pushed.Count > 0)
                        Console.Error.WriteLine($"{OtherEnvironmentNotRecordedMessage} {OtherEnvironmentNextPushMessage}");
                    foreach (var error in result.Errors)
                        Console.Error.WriteLine($"  {error.Name}: {error.Error}");
                    Console.Error.WriteLine($"Conflicts detected: {summary}");
                    Console.Error.WriteLine();
                    foreach (var conflict in result.Conflicts)
                    {
                        Console.Error.WriteLine($"  {conflict.Name}");
                        Console.Error.WriteLine($"    tracked: {FormatModifiedOn(conflict.TrackedModifiedOn)}");
                        Console.Error.WriteLine(conflict.ChangedDuringUpload
                            ? "    changed on the server during the push"
                            : $"    server:  {FormatModifiedOn(conflict.ServerModifiedOn)}");
                    }
                    Console.Error.WriteLine();
                    Console.Error.WriteLine(guidance);
                }
                // 12 also next to a conflict: the environment has to be looked at first.
                return notAnswered is null ? ExitCodes.PreconditionFailed : ErrorExitCodes.Of(notAnswered.Code);
            }

            if (globalOptions.IsJsonMode)
            {
                if (notAnswered is null) writer.WriteSuccess(BuildOutput(path, result));
                else writer.WriteResult(new CommandResult<PushOutput> { Success = false, Data = BuildOutput(path, result), Error = notAnswered });
            }
            else
            {
                if (result.DryRun)
                {
                    Console.Error.WriteLine($"Dry run: would push {result.Pushed.Count} web resource(s) ({result.Skipped.Count} skipped)");
                    foreach (var p in result.Pushed)
                    {
                        Console.Error.WriteLine($"  + {p.Name}");
                    }
                }
                else
                {
                    Console.Error.WriteLine($"Pushed {result.Pushed.Count} web resource(s) ({result.Skipped.Count} skipped, {result.Errors.Count} errors)");
                    if (publish)
                    {
                        Console.Error.WriteLine($"Published {result.PublishedCount} web resource(s)");
                    }

                    if (result.OtherEnvironment)
                    {
                        Console.Error.WriteLine(result.Pushed.Count > 0
                            ? $"{OtherEnvironmentNotRecordedMessage} {OtherEnvironmentNextPushMessage}"
                            : OtherEnvironmentNotRecordedMessage);
                    }
                }

                if (result.Errors.Count > 0)
                {
                    Console.Error.WriteLine();
                    Console.Error.WriteLine("Errors:");
                    foreach (var err in result.Errors)
                    {
                        Console.Error.WriteLine($"  {err.Name}: {err.Error}");
                    }
                }
            }

            if (notAnswered is not null) return ErrorExitCodes.Of(notAnswered.Code);
            return result.Errors.Count > 0 ? ExitCodes.PartialSuccess : ExitCodes.Success;
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: $"pushing web resources from '{path}'", debug: globalOptions.Debug);
            // A push to another environment is not recorded, so the next one has nothing to check.
            if (error.Code == ErrorCodes.Operation.Cancelled && !dryRun && !allowOtherEnvironment)
                error = error with { Message = $"{error.Message} Some files may have been uploaded already. The next push checks that first." };
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    /// <summary>The error of a push whose changes were not all answered, so that some may have been made; null when all were.</summary>
    private static StructuredError? DescribeNotAnswered(IReadOnlyList<ErrorResource> errors, string path)
    {
        var names = errors.Where(e => e.NotAnswered).Select(e => e.Name).ToList();
        return names.Count == 0 ? null : new StructuredError(ErrorCodes.Operation.WriteNotConfirmed,
            $"Dataverse did not answer {names.Count} change(s), so they may have been made: {string.Join(", ", names)}. Look at the environment before you push again.",
            null, path);
    }

    /// <summary>
    /// Describes blocked conflicts for both text and JSON output. Only a conflict with a known server modified time
    /// can be pushed with --overwrite-conflicts. Without it, an unconfirmed earlier upload (draft absent or without a
    /// modified time) stays a conflict with that option, and a resource that was not found fails to upload, so the guidance then
    /// recommends neither overwriting nor pulling into the same folder. "Changed" is only claimed when both
    /// times are known and differ.
    /// </summary>
    internal static (string Summary, string Guidance) DescribeConflicts(
        IReadOnlyList<ConflictResource> conflicts, bool otherEnvironment)
    {
        var unknown = conflicts.Count(c => !c.ChangedDuringUpload && c.ServerModifiedOn is null);
        var changed = conflicts.Count(IsKnownServerChange);
        var unconfirmed = conflicts.Count - unknown - changed;

        if (otherEnvironment)
        {
            return DescribeOtherEnvironmentConflicts(conflicts.Count(c => c.ChangedDuringUpload), unknown, conflicts.Count);
        }

        var parts = new List<string>();
        if (changed > 0)
        {
            parts.Add($"{changed} resource(s) have changed on the server since last pull");
        }
        if (unconfirmed > 0)
        {
            parts.Add($"{unconfirmed} resource(s) could not be confirmed unchanged on the server since last pull");
        }
        if (unknown > 0)
        {
            parts.Add($"{unknown} resource(s) have an unknown state on the server (not found, or an unconfirmed earlier upload whose draft could not be verified)");
        }
        var summary = string.Join("; ", parts) + ".";

        if (unknown == 0)
        {
            // A pull into the same folder keeps every edited file, so the next push would be refused again (#2473).
            return (summary,
                "To keep both changes, pull into a second, new folder ('ppds webresources pull <new-folder>', with the same filters as for this one), " +
                "put your edits into the files there, and push that folder. " +
                "Or use --overwrite-conflicts to push anyway: that replaces the changes on the server.");
        }

        var guidance =
            "--overwrite-conflicts cannot push a resource whose server state is unknown: an unconfirmed earlier upload still blocks the push with it, and a resource that was not found fails to upload, so it is not the way out here. " +
            KeepAndCompare +
            "If these changes are meant for a different environment, connect to it and push this folder there deliberately with --allow-other-environment; that push leaves this folder's tracking file unchanged.";

        return (summary, guidance);
    }

    private const string KeepAndCompare =
        "Keep your local changes: leave the files in this folder as they are, or copy them somewhere safe. " +
        "To see what the environment holds now, pull into a separate, new folder ('ppds webresources pull <new-folder>') and compare it with this one before deciding where your changes belong. ";

    /// <summary>
    /// The conflicts of a push to an environment that the folder was not pulled from (#2091). Its times are compared with
    /// those of the original environment, so a difference does not show that anyone changed the resource. Such a push
    /// checks no earlier upload, so an unknown state always means that the recorded id was not found.
    /// </summary>
    private static (string Summary, string Guidance) DescribeOtherEnvironmentConflicts(int changedDuringUpload, int notFound, int total)
    {
        var different = total - changedDuringUpload - notFound;
        var parts = new List<string>();
        var guidance = "This push went to an environment other than the one this folder was pulled from; if that was not intended, connect to the environment the folder was pulled from instead. ";

        if (changedDuringUpload > 0)
        {
            parts.Add($"{changedDuringUpload} resource(s) were changed in the connected environment during this push");
        }
        if (different > 0)
        {
            parts.Add($"{different} resource(s) have another modified time in the connected environment than the one recorded for the environment this folder was pulled from");
            guidance += "A different time does not mean that someone changed the resource: an earlier push from this folder also changes it. ";
        }
        if (notFound > 0)
        {
            parts.Add($"{notFound} resource(s) have an unknown state on the server: {WebResourceSyncService.IdNotInOtherEnvironment}");
            guidance += "--overwrite-conflicts cannot push a resource whose server state is unknown: it fails to upload. " + KeepAndCompare;
        }
        else
        {
            guidance += "Look at each listed resource in the connected environment first ('ppds webresources get <name> --unpublished'). " +
                "--overwrite-conflicts replaces all of them there with your files, including any change someone made there.";
        }

        return (string.Join("; ", parts) + ".", guidance.TrimEnd());
    }

    /// <summary>Both times are known and differ (same 1 ms tolerance as the sync service's comparison).</summary>
    private static bool IsKnownServerChange(ConflictResource conflict) =>
        conflict.ChangedDuringUpload || conflict is { TrackedModifiedOn: { } tracked, ServerModifiedOn: { } server }
        && Math.Abs((server - tracked).TotalMilliseconds) >= 1;

    private static string FormatModifiedOn(DateTime? value) => value?.ToString("o") ?? "unknown";

    /// <summary>
    /// Cheap filesystem check executed before authenticating to Dataverse. Mirrors the
    /// preconditions enforced by <see cref="WebResourceSyncService.PushAsync"/> so the user
    /// gets the same error without paying for an auth round-trip.
    /// </summary>
    private static void ValidatePushTarget(string path)
    {
        var rootAbsolute = Path.GetFullPath(path);

        if (File.Exists(rootAbsolute))
        {
            throw new PpdsException(
                ErrorCodes.Validation.InvalidValue,
                $"Path '{path}' is a file, not a folder. Pass the folder that contains the pulled web resources (the folder with the .ppds/webresources.json tracking file).");
        }

        if (!Directory.Exists(rootAbsolute))
        {
            throw new PpdsException(
                ErrorCodes.Validation.FileNotFound,
                $"Folder '{path}' does not exist. Run 'ppds webresources pull {path}' first.");
        }

        var trackingPath = Path.Combine(rootAbsolute, WebResourceTrackingFile.TrackingFileRelativePath);
        if (!File.Exists(trackingPath))
        {
            throw new PpdsException(
                ErrorCodes.Validation.FileNotFound,
                $"Tracking file '{WebResourceTrackingFile.TrackingFileRelativePath}' not found in '{path}'. Run 'ppds webresources pull {path}' first.");
        }
    }

    private static PushOutput BuildOutput(string path, PushResult result) => new()
    {
        Folder = path,
        DryRun = result.DryRun,
        PublishedCount = result.PublishedCount,
        OtherEnvironment = result.OtherEnvironment,
        Pushed = result.Pushed.Select(p => new PushedOutput { Name = p.Name, LocalPath = p.LocalPath }).ToList(),
        Conflicts = result.Conflicts.Select(c => new ConflictOutput
        {
            Name = c.Name,
            TrackedModifiedOn = c.TrackedModifiedOn,
            ServerModifiedOn = c.ServerModifiedOn,
            ChangedDuringUpload = c.ChangedDuringUpload,
        }).ToList(),
        Skipped = result.Skipped.Select(s => new SkippedOutput { Name = s.Name, Reason = s.Reason }).ToList(),
        Errors = result.Errors.Select(e => new ErrorOutput { Name = e.Name, Error = e.Error }).ToList(),
    };

    #region Output Models

    private sealed class PushOutput
    {
        [JsonPropertyName("folder")]
        public string Folder { get; set; } = string.Empty;

        [JsonPropertyName("dryRun")]
        public bool DryRun { get; set; }

        [JsonPropertyName("publishedCount")]
        public int PublishedCount { get; set; }

        /// <summary>True when the connected environment is not the one the folder was pulled from; the tracking file is then not updated.</summary>
        [JsonPropertyName("otherEnvironment")]
        public bool OtherEnvironment { get; set; }

        [JsonPropertyName("pushed")]
        public List<PushedOutput> Pushed { get; set; } = [];

        [JsonPropertyName("conflicts")]
        public List<ConflictOutput> Conflicts { get; set; } = [];

        [JsonPropertyName("skipped")]
        public List<SkippedOutput> Skipped { get; set; } = [];

        [JsonPropertyName("errors")]
        public List<ErrorOutput> Errors { get; set; } = [];
    }

    private sealed class PushedOutput
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("localPath")]
        public string LocalPath { get; set; } = string.Empty;
    }

    private sealed class ConflictOutput
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("trackedModifiedOn")]
        public DateTime? TrackedModifiedOn { get; set; }

        [JsonPropertyName("changedDuringUpload")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool ChangedDuringUpload { get; set; }

        [JsonPropertyName("serverModifiedOn")]
        public DateTime? ServerModifiedOn { get; set; }
    }

    private sealed class SkippedOutput
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("reason")]
        public string Reason { get; set; } = string.Empty;
    }

    private sealed class ErrorOutput
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("error")]
        public string Error { get; set; } = string.Empty;
    }

    #endregion
}
