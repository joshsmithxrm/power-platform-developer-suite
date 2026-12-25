using System.CommandLine;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Plugins.Extraction;
using PPDS.Cli.Plugins.Models;
using PPDS.Cli.Services.Plugins;

namespace PPDS.Cli.Commands.Plugins;

/// <summary>
/// Extract plugin registrations from assembly or NuGet package to JSON configuration.
/// </summary>
public static class ExtractCommand
{
    public static Command Create()
    {
        var inputOption = new Option<FileInfo>("--input")
        {
            Description = "Path to assembly (.dll) or plugin package (.nupkg)",
            Required = true
        }.AcceptExistingOnly();

        var outputOption = new Option<FileInfo?>("--output", "-o")
        {
            Description = "Output file path (default: registrations.json in input directory)"
        };

        var solutionOption = new Option<string?>("--solution", "-s")
        {
            Description = "Solution unique name to add components to"
        };

        var overwriteOption = new Option<bool>("--overwrite")
        {
            Description = "Replace an existing file instead of merging into it"
        };

        var stdoutOption = new Option<bool>("--stdout")
        {
            Description = "Print the configuration instead of writing the file. It is what would be written, so it is merged with an existing file unless --overwrite is given"
        };

        var registrationVersionOption = new Option<string?>("--registration-version")
        {
            Description = "Registration contract: 1.0 (legacy: deploy preserves omitted optional properties) or 2.0 " +
                "(deploy resets omitted optional properties to PPDS defaults; extraction does not inherit earlier file overrides); " +
                "an existing file keeps its version unless you give this option, and a new file gets 2.0. secureConfiguration is never written to the output; it is " +
                "write-only (never read back or compared), and under either version deploy preserves it when omitted, " +
                "so it cannot be cleared by omission"
        };

        var referenceDirOption = new Option<DirectoryInfo[]>("--reference-dir")
        {
            Description = "Additional directory to search for referenced assemblies (repeatable). " +
                          "Use when a plugin's dependencies live outside the input assembly's own folder.",
            AllowMultipleArgumentsPerToken = true
        }.AcceptExistingOnly();

        var command = new Command(
            "extract",
            "Extract plugin step/image attributes from an assembly (.dll) or plugin package (.nupkg) to " +
            "JSON configuration. Works against Dataverse-supported .NET Framework plugin assemblies and " +
            "net462/net471/net48 plugin package assets regardless of how the CLI is packaged (single-file, " +
            "self-contained, or framework-dependent).")
        {
            inputOption,
            outputOption,
            solutionOption,
            overwriteOption,
            stdoutOption,
            referenceDirOption,
            registrationVersionOption
        };

        // Add global options including output format
        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var input = parseResult.GetValue(inputOption)!;
            var output = parseResult.GetValue(outputOption);
            var solution = parseResult.GetValue(solutionOption);
            var overwrite = parseResult.GetValue(overwriteOption);
            var referenceDirs = parseResult.GetValue(referenceDirOption)
                ?.Select(d => d.FullName)
                .ToArray();
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteWithVersionAsync(input, output, solution, overwrite, referenceDirs, globalOptions, cancellationToken,
                parseResult.GetValue(registrationVersionOption), parseResult.GetValue(stdoutOption));
        });

        return command;
    }

    private static Task<int> ExecuteAsync(
        FileInfo input,
        FileInfo? output,
        string? solution,
        bool overwrite,
        IReadOnlyList<string>? referenceDirs,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken) =>
        ExecuteWithVersionAsync(input, output, solution, overwrite, referenceDirs, globalOptions, cancellationToken, null);

    private static Task<int> ExecuteWithVersionAsync(
        FileInfo input, FileInfo? output, string? solution, bool overwrite,
        IReadOnlyList<string>? referenceDirs, GlobalOptionValues globalOptions,
        CancellationToken cancellationToken, string? registrationVersion, bool toStdout = false)
    {
        var writer = ServiceFactory.CreateOutputWriter(globalOptions);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (registrationVersion != null) PluginRegistrationContract.ResolveVersion(registrationVersion);
            var extension = input.Extension.ToLowerInvariant();
            PluginAssemblyConfig assemblyConfig;

            if (extension == ".nupkg")
            {
                if (!globalOptions.IsJsonMode)
                    Console.Error.WriteLine($"Extracting from NuGet package: {input.Name}");

                assemblyConfig = NupkgExtractor.Extract(input.FullName, referenceDirs);
            }
            else if (extension == ".dll")
            {
                if (!globalOptions.IsJsonMode)
                    Console.Error.WriteLine($"Extracting from assembly: {input.Name}");

                using var extractor = AssemblyExtractor.Create(input.FullName, referenceDirs);
                assemblyConfig = extractor.Extract();
            }
            else
            {
                writer.WriteError(new StructuredError(
                    ErrorCodes.Validation.InvalidValue,
                    $"Unsupported file type: {extension}. Expected .dll or .nupkg",
                    Target: input.Name));
                return Task.FromResult(ExitCodes.InvalidArguments);
            }

            // Every path (first extract, --overwrite, --stdout, merge) applies the image-name rule deploy and
            // diff apply, before anything is written, so extract never produces a file they refuse (#1753).
            PluginImageNames.EnsureUniqueConfigured(assemblyConfig, extracted: true);

            foreach (var warning in assemblyConfig.ExtractionWarnings)
                Console.Error.WriteLine($"Warning: {warning}");

            // Make path relative to output location
            var inputDir = input.DirectoryName ?? ".";
            var outputPath = output?.FullName ?? Path.Combine(inputDir, "registrations.json");
            var outputDir = Path.GetDirectoryName(outputPath) ?? ".";

            // Calculate relative path from output to input
            // Normalize to forward slashes for cross-platform compatibility
            var relativePath = Path.GetRelativePath(outputDir, input.FullName).Replace('\\', '/');
            if (assemblyConfig.Type == "Assembly")
            {
                assemblyConfig.Path = relativePath;
            }
            else
            {
                assemblyConfig.PackagePath = relativePath;
                // For nupkg, path should point to the extracted DLL location (relative)
                assemblyConfig.Path = null;
            }

            // Apply solution from CLI if provided
            if (!string.IsNullOrEmpty(solution))
            {
                assemblyConfig.Solution = solution;
            }

            // Check for existing file and merge if not forced
            PluginRegistrationConfig config;
            var excludedSecrets = 0;
            var resetsFromNowOn = false;
            var isNew = false;
            List<PluginAssemblyConfig> assemblies = [assemblyConfig];
            var existingFile = new FileInfo(outputPath);

            if (existingFile.Exists && !overwrite)
            {
                Console.Error.WriteLine("Merging with existing configuration...");

                var existingContent = TextFile.Read(outputPath);
                var existingConfig = PluginRegistrationJson.Deserialize(existingContent);
                excludedSecrets += PluginRegistrationJson.CountExcludedSecrets(existingConfig);

                if (existingConfig != null)
                {
                    // Merge: preserve deployment settings from existing, update code-derived values from fresh
                    PluginExtractionMergeService.MergeAssemblyConfig(assemblyConfig, existingConfig, registrationVersion);
                    assemblies = PluginExtractionMergeService.WithOtherAssemblies(assemblyConfig, existingConfig);
                }

                var version = registrationVersion ?? existingConfig?.Version ?? PluginRegistrationContract.LegacyVersion;
                resetsFromNowOn = version == PluginRegistrationContract.ReconciliationVersion && existingConfig?.Version != version;
                config = new PluginRegistrationConfig
                {
                    Schema = PublishedSchemas.PluginRegistrationUrlFor(version),
                    Version = version,
                    GeneratedAt = DateTimeOffset.UtcNow,
                    Assemblies = assemblies,
                    // Extraction puts an assembly's Custom APIs under the assembly, so it says nothing about these.
                    CustomApis = existingConfig?.CustomApis,
                    ExtensionData = existingConfig?.ExtensionData
                };
            }
            else
            {
                // A file that is replaced keeps its version, so that the next deploy does not start to reset values (#1666).
                var version = registrationVersion ?? (existingFile.Exists ? RecordedVersion(TextFile.Read(outputPath)) : null);
                isNew = version == null;
                version ??= PluginRegistrationContract.ReconciliationVersion;
                config = new PluginRegistrationConfig
                {
                    Schema = PublishedSchemas.PluginRegistrationUrlFor(version),
                    Version = version,
                    GeneratedAt = DateTimeOffset.UtcNow,
                    Assemblies = [assemblyConfig]
                };
            }

            // Those of the other assemblies were counted with the existing file.
            excludedSecrets += PluginRegistrationJson.CountExcludedSecrets(new PluginRegistrationConfig { Assemblies = [assemblyConfig] });
            var kept = assemblies.Where(a => a != assemblyConfig).Select(a => a.Name).ToArray();
            var jsonContent = PluginRegistrationJson.SerializeForOutput(config);

            var stepCount = assemblyConfig.Types.Sum(t => t.Steps.Count);
            if (!toStdout) File.WriteAllText(outputPath, jsonContent);

            if (isNew)
                Console.Error.WriteLine("New registration file, version 2.0: plugins deploy resets optional values that the file leaves out. " +
                    "To keep them as they are in Dataverse, use --registration-version 1.0.");

            // The version belongs to the whole file, so changing it also changes what a deploy does to the others.
            if (resetsFromNowOn && kept.Length > 0)
                Console.Error.WriteLine("Registration version 2.0 applies to the whole file: the next deploy also resets values left out for: " +
                    string.Join(", ", kept));

            // Both are kept, because they can differ. Extraction writes its own entry again, so the other one has to go.
            foreach (var repeated in CustomApiDeploymentPlanner.FindRepeated(config))
            {
                var others = repeated.Assemblies.Where(a => a != assemblyConfig.Name).Distinct().ToArray();
                if (others.Length == 0 || others.Length == repeated.Assemblies.Count) continue;
                Console.Error.WriteLine($"{repeated.Describe()} plugins deploy refuses that. Delete " +
                    $"{string.Join(" and ", others.Select(a => $"the one {CustomApiDeploymentPlanner.RepeatedCustomApi.Place(a)}"))}; " +
                    $"extract writes the one under {assemblyConfig.Name} again.");
            }

            if (writer is JsonOutputWriter jsonWriter)
            {
                if (toStdout)
                    jsonWriter.WriteSuccess(PluginRegistrationJson.ToOutputElement(config), new { excludedSecrets });
                else
                    jsonWriter.WriteSuccess(new { path = outputPath, version = config.Version, assembly = assemblyConfig.Name,
                        typeCount = assemblyConfig.Types.Count, stepCount, keptAssemblies = kept }, new { excludedSecrets });
            }
            else
            {
                if (toStdout) Console.Out.WriteLine(jsonContent);
                if (excludedSecrets > 0) Console.Error.WriteLine($"{excludedSecrets} secure configuration value(s) excluded from output.");
                Console.Error.WriteLine();
                Console.Error.WriteLine($"Found {assemblyConfig.Types.Count} plugin type(s) with {stepCount} step(s)");
                if (kept.Length > 0) Console.Error.WriteLine($"Also in the file, not extracted: {string.Join(", ", kept)}");
                if (!toStdout) Console.Error.WriteLine($"Output: {outputPath}");
            }

            return Task.FromResult(ExitCodes.Success);
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: "extracting plugin registrations", debug: globalOptions.Debug);
            writer.WriteError(error);
            return Task.FromResult(ExceptionMapper.ToExitCode(ex));
        }
    }

    /// <summary>
    /// The version of a file that is about to be replaced: 1.0 when it names none, as everywhere, and null when it is not a
    /// registration file of a known version. Only the version is read, because --overwrite also replaces a file that cannot be merged.
    /// </summary>
    private static string? RecordedVersion(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            // As when the file is merged: the case of the name does not matter, and the last one counts.
            var version = document.RootElement.EnumerateObject()
                .Where(property => property.Name.Equals("version", StringComparison.OrdinalIgnoreCase))
                .Select(property => property.Value.ToString()).LastOrDefault(PluginRegistrationContract.LegacyVersion);
            return version is PluginRegistrationContract.LegacyVersion or PluginRegistrationContract.ReconciliationVersion ? version : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Merges deployment settings from existing config into fresh extracted config.
    /// Preserves: solution, runAsUser, description, deployment, asyncAutoDelete, enabled, and any unknown fields.
    /// </summary>
    private static void MergeAssemblyConfig(PluginAssemblyConfig fresh, PluginRegistrationConfig existing) =>
        PluginExtractionMergeService.MergeAssemblyConfig(fresh, existing);
}
