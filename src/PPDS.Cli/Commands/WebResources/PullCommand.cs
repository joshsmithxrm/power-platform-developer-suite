using System.CommandLine;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.Solutions;
using PPDS.Cli.Services.WebResources;

namespace PPDS.Cli.Commands.WebResources;

/// <summary>
/// Pull web resources from a Dataverse environment to a local folder with tracking metadata.
/// </summary>
public static class PullCommand
{
    // The real parser can use an isolated service provider in offline command tests.
    internal static readonly AsyncLocal<Func<CancellationToken, Task<ServiceProvider>>?> ConnectOverride = new();

    public static Command Create()
    {
        var folderArgument = new Argument<string>("folder")
        {
            Description = "Target directory (created if missing)"
        };

        var solutionOption = new Option<string?>("--solution", "-s")
        {
            Description = "Filter by solution unique name"
        };

        var typeOption = new Option<string?>("--type", "-t")
        {
            Description = "Filter by type: text, image, data, or specific type (js, css, html, xml, png, etc.)"
        };

        var nameOption = new Option<string?>("--name")
        {
            Description = "Filter by partial name match"
        };

        var stripPrefixOption = new Option<bool>("--strip-prefix")
        {
            Description = "Remove the solution publisher prefix from local file paths (e.g., new_/scripts/app.js -> scripts/app.js). The prefix is org-specific and set by the solution publisher."
        };

        var overwriteOption = new Option<bool>("--overwrite")
        {
            Description = "Overwrite local files even when they have been edited since the last pull"
        };

        var command = new Command("pull", "Pull web resources to a local folder with tracking metadata")
        {
            folderArgument,
            WebResourcesCommandGroup.ProfileOption,
            WebResourcesCommandGroup.EnvironmentOption,
            solutionOption,
            typeOption,
            nameOption,
            stripPrefixOption,
            overwriteOption
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var folder = parseResult.GetValue(folderArgument)!;
            var profile = parseResult.GetValue(WebResourcesCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(WebResourcesCommandGroup.EnvironmentOption);
            var solution = parseResult.GetValue(solutionOption);
            var type = parseResult.GetValue(typeOption);
            var name = parseResult.GetValue(nameOption);
            var stripPrefix = parseResult.GetValue(stripPrefixOption);
            var overwrite = parseResult.GetValue(overwriteOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteAsync(folder, profile, environment, solution, type, name, stripPrefix, overwrite, globalOptions, cancellationToken);
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(
        string folder,
        string? profile,
        string? environment,
        string? solution,
        string? type,
        string? namePattern,
        bool stripPrefix,
        bool overwrite,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken)
    {
        var writer = ServiceFactory.CreateOutputWriter(globalOptions);

        int[]? typeCodes = null;
        if (type != null)
        {
            if (!WebResourceTypeMap.TryGetCodes(type, out typeCodes))
            {
                writer.WriteError(new StructuredError(
                    ErrorCodes.Validation.InvalidValue,
                    $"Unknown type '{type}'. Supported: {WebResourceTypeMap.SupportedAliases}",
                    null,
                    type));
                return ExitCodes.InvalidArguments;
            }
        }

        try
        {
            await using var serviceProvider = ConnectOverride.Value is { } connect
                ? await connect(cancellationToken)
                : await ProfileServiceFactory.CreateFromProfilesAsync(
                    profile,
                    environment,
                    globalOptions.Verbose,
                    globalOptions.Debug,
                    ProfileServiceFactory.DefaultDeviceCodeCallback,
                    cancellationToken);

            var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();

            if (!globalOptions.IsJsonMode)
            {
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
            }

            Guid? solutionId = null;
            if (solution != null)
            {
                // Resolving a solution is the first remote read on this path. The sync service
                // checks the folder again before listing resources and writing files.
                await WebResourceSyncService.ReadPullTrackingAsync(folder, connectionInfo.EnvironmentUrl, cancellationToken);
                var solutionService = serviceProvider.GetRequiredService<ISolutionService>();
                var solutionInfo = await solutionService.GetAsync(solution, cancellationToken);
                if (solutionInfo == null)
                {
                    writer.WriteError(new StructuredError(
                        ErrorCodes.Operation.NotFound,
                        $"Solution '{solution}' not found.",
                        null,
                        solution));
                    return ExitCodes.NotFoundError;
                }
                solutionId = solutionInfo.Id;
            }

            var sync = serviceProvider.GetRequiredService<IWebResourceSyncService>();
            var pullOptions = new PullOptions(
                Folder: folder,
                EnvironmentUrl: connectionInfo.EnvironmentUrl,
                SolutionId: solutionId,
                SolutionUniqueName: solution,
                TypeCodes: typeCodes,
                NamePattern: namePattern,
                StripPrefix: stripPrefix,
                Force: overwrite);

            var progress = globalOptions.IsJsonMode ? null : new StderrOperationProgress();
            PullResult result;
            try
            {
                result = await sync.PullAsync(pullOptions, progress, cancellationToken);
            }
            finally
            {
                progress?.EndInlineLine();
            }

            if (globalOptions.IsJsonMode)
            {
                writer.WriteSuccess(new PullOutput
                {
                    Folder = folder,
                    TotalServerCount = result.TotalServerCount,
                    Pulled = result.Pulled.Select(p => new PulledOutput { Name = p.Name, LocalPath = p.LocalPath, IsNew = p.IsNew }).ToList(),
                    Skipped = result.Skipped.Select(s => new SkippedOutput { Name = s.Name, Reason = s.Reason }).ToList(),
                    Errors = result.Errors.Select(e => new ErrorOutput { Name = e.Name, Error = e.Error }).ToList(),
                });
            }
            else
            {
                var newCount = result.Pulled.Count(p => p.IsNew);
                var updatedCount = result.Pulled.Count - newCount;
                var matched = result.Pulled.Count + result.Skipped.Count + result.Errors.Count;
                var summary = matched == result.TotalServerCount
                    ? $"Pulled {result.Pulled.Count} of {result.TotalServerCount} web resource(s) to {folder}"
                    : $"Pulled {result.Pulled.Count} of {matched} matched web resource(s) to {folder} (filtered from {result.TotalServerCount} total)";
                Console.Error.WriteLine($"{summary} ({newCount} new, {updatedCount} updated, {result.Skipped.Count} skipped, {result.Errors.Count} errors)");

                WriteSkipped(result.Skipped);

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
            var error = ExceptionMapper.Map(ex, context: $"pulling web resources to '{folder}'", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    /// <summary>Names the skipped web resources by reason. There can be hundreds of images, so a long list is cut and says so.</summary>
    private static void WriteSkipped(IReadOnlyList<SkippedResource> skipped)
    {
        const int maxShown = 20;
        foreach (var group in skipped.GroupBy(s => s.Reason).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var names = group.Select(s => s.Name).Order(StringComparer.OrdinalIgnoreCase).ToList();
            Console.Error.WriteLine();
            Console.Error.WriteLine($"Skipped, {group.Key} ({names.Count}):");
            foreach (var name in names.Take(maxShown))
            {
                Console.Error.WriteLine($"  {name}");
            }

            if (names.Count > maxShown)
            {
                Console.Error.WriteLine($"  ... and {names.Count - maxShown} more. Use -f json to list them all.");
            }
        }
    }

    #region Output Models

    private sealed class PullOutput
    {
        [JsonPropertyName("folder")]
        public string Folder { get; set; } = string.Empty;

        [JsonPropertyName("totalServerCount")]
        public int TotalServerCount { get; set; }

        [JsonPropertyName("pulled")]
        public List<PulledOutput> Pulled { get; set; } = [];

        [JsonPropertyName("skipped")]
        public List<SkippedOutput> Skipped { get; set; } = [];

        [JsonPropertyName("errors")]
        public List<ErrorOutput> Errors { get; set; } = [];
    }

    private sealed class PulledOutput
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("localPath")]
        public string LocalPath { get; set; } = string.Empty;

        [JsonPropertyName("isNew")]
        public bool IsNew { get; set; }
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
