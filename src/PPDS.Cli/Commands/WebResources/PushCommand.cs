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

        // Removed in 2.0 (#1716). Kept hidden so a script that still passes it gets a
        // refusal that names the two options replacing it, instead of a generic parse error.
        var removedForceOption = new Option<bool>("--force")
        {
            Description = "Removed: use --overwrite-conflicts or --allow-other-environment.",
            Hidden = true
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
            removedForceOption,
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
            // A bool option has an implicit (default) result when it was not written, so only a
            // non-implicit result means the user typed --force (in any spelling or value).
            var forceGiven = parseResult.GetResult(removedForceOption) is { Implicit: false };
            var dryRun = parseResult.GetValue(dryRunOption);
            var publish = parseResult.GetValue(publishOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteAsync(
                path, profile, environment, overwriteConflicts, allowOtherEnvironment, forceGiven,
                dryRun, publish, globalOptions, cancellationToken);
        });

        return command;
    }

    /// <summary>
    /// Message for the removed <c>--force</c> option (#1716).
    /// </summary>
    internal const string ForceRemovedMessage =
        "'--force' was removed from 'webresources push' because it turned off two different checks. " +
        "Use --overwrite-conflicts to push over changes made on the server since the last pull, " +
        "and --allow-other-environment to push a folder pulled from another environment to the connected one; " +
        "pass both only if you mean both.";

    /// <summary>
    /// Status line after a push to an environment other than the one the folder was pulled from (#2020).
    /// </summary>
    internal const string OtherEnvironmentNotRecordedMessage =
        "This push went to an environment other than the one this folder was pulled from; the tracking file was left unchanged.";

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
        bool forceGiven,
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
            if (forceGiven)
            {
                throw new PpdsException(ErrorCodes.Validation.InvalidArguments, ForceRemovedMessage);
            }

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
                await EnvironmentConfirmation.EnsureAsync(serviceProvider, "web-resources.push", globalOptions, cancellationToken);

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

            IOperationProgress? progress = globalOptions.IsJsonMode ? null : new StderrOperationProgress();
            var result = await sync.PushAsync(pushOptions, progress, cancellationToken);

            if (result.Conflicts.Count > 0)
            {
                var (summary, guidance) = DescribeConflicts(path, result.Conflicts, result.OtherEnvironment);
                if (globalOptions.IsJsonMode)
                {
                    var conflictError = new StructuredError(
                        ErrorCodes.WebResource.Conflict,
                        $"Push conflicts: {summary} {guidance}",
                        null,
                        path);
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
                    if (publish && result.Pushed.Count > 0)
                        Console.Error.WriteLine($"Published {result.PublishedCount} web resource(s)");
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
                return ExitCodes.PreconditionFailed;
            }

            if (globalOptions.IsJsonMode)
            {
                writer.WriteSuccess(BuildOutput(path, result));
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
                        Console.Error.WriteLine(OtherEnvironmentNotRecordedMessage);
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

            return result.Errors.Count > 0 ? ExitCodes.PartialSuccess : ExitCodes.Success;
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: $"pushing web resources from '{path}'", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    /// <summary>
    /// Describes blocked conflicts for both text and JSON output. Only a conflict with a known server modified time
    /// can be pushed with --overwrite-conflicts. Without it, an unconfirmed earlier upload (draft absent or without a
    /// modified time) stays a conflict with that option, and a resource that was not found fails to upload, so the guidance then
    /// recommends neither overwriting nor pulling into the same folder. "Changed" is only claimed when both
    /// times are known and differ.
    /// </summary>
    internal static (string Summary, string Guidance) DescribeConflicts(
        string path, IReadOnlyList<ConflictResource> conflicts, bool otherEnvironment)
    {
        var unknown = conflicts.Count(c => !c.ChangedDuringUpload && c.ServerModifiedOn is null);
        var changed = conflicts.Count(IsKnownServerChange);
        var unconfirmed = conflicts.Count - unknown - changed;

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
            return (summary, $"Run 'ppds webresources pull {path}' to fetch latest changes, or use --overwrite-conflicts to push anyway.");
        }

        var environmentNote = otherEnvironment
            ? "This push went to an environment other than the one this folder was pulled from; if that was not intended, connect to the environment the folder was pulled from instead."
            : "If these changes are meant for a different environment, connect to it and push this folder there deliberately with --allow-other-environment; that push leaves this folder's tracking file unchanged.";

        var guidance =
            "--overwrite-conflicts cannot push a resource whose server state is unknown: an unconfirmed earlier upload still blocks the push with it, and a resource that was not found fails to upload, so it is not the way out here. " +
            "Keep your local changes: leave the files in this folder as they are, or copy them somewhere safe. " +
            "To see what the environment holds now, pull into a separate, new folder ('ppds webresources pull <new-folder>') and compare it with this one before deciding where your changes belong. " +
            environmentNote;

        return (summary, guidance);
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
