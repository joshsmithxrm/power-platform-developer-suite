using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Export;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;

namespace PPDS.Cli.Commands.Data;

/// <summary>
/// Copy data from one Dataverse environment to another.
/// </summary>
public static class CopyCommand
{
    public static Command Create() => Create(null, null);

    internal static Command Create(
        Func<ServiceProvider>? sourceFactory,
        Func<ServiceProvider>? targetFactory,
        Func<IServiceProvider, IExporter>? getExporter = null)
    {
        var schemaOption = new Option<FileInfo>("--schema", "-s")
        {
            Description = "Path to schema.xml file",
            Required = true
        }.AcceptExistingOnly();

        var sourceProfileOption = new Option<string?>("--source-profile", "-sp")
        {
            Description = "Authentication profile for source environment (defaults to active profile)"
        };

        var targetProfileOption = new Option<string?>("--target-profile", "-tp")
        {
            Description = "Authentication profile(s) for target environment - comma-separated for parallel imports (defaults to active profile)"
        };

        var sourceEnvOption = new Option<string>("--source-env", "-se")
        {
            Description = "Source environment - accepts URL, friendly name, unique name, or ID",
            Required = true
        };

        var targetEnvOption = new Option<string>("--target-env", "-te")
        {
            Description = "Target environment - accepts URL, friendly name, unique name, or ID",
            Required = true
        };

        var tempDirOption = new Option<DirectoryInfo?>("--temp-dir")
        {
            Description = "Temporary directory for intermediate data file (default: system temp)"
        };

        var parallelOption = new Option<int>("--parallel")
        {
            Description = "Maximum concurrent entity exports (only applies when schema contains multiple entities)",
            DefaultValueFactory = _ => Environment.ProcessorCount * 2
        };
        parallelOption.Validators.Add(result =>
        {
            if (result.GetValue(parallelOption) < 1)
                result.AddError("--parallel must be at least 1");
        });

        var batchSizeOption = new Option<int>("--batch-size")
        {
            Description = "Records per API request (all records are exported; this controls request size)",
            DefaultValueFactory = _ => 5000
        };
        batchSizeOption.Validators.Add(result =>
        {
            var value = result.GetValue(batchSizeOption);
            if (value < 1)
                result.AddError("--batch-size must be at least 1");
            if (value > 5000)
                result.AddError("--batch-size cannot exceed 5000 (Dataverse limit)");
        });

        var bypassPluginsOption = new Option<string?>("--bypass-plugins")
        {
            Description = "Bypass custom plugin execution on target: sync, async, or all (requires prvBypassCustomBusinessLogic privilege)"
        };
        bypassPluginsOption.AcceptOnlyFromAmong("sync", "async", "all");

        var bypassFlowsOption = new Option<bool>("--bypass-flows")
        {
            Description = "Bypass Power Automate flow triggers on target (no special privilege required)",
            DefaultValueFactory = _ => false
        };

        var skipMissingColumnsOption = new Option<bool>("--skip-missing-columns")
        {
            Description = "Skip columns that exist in source but not in target environment (prevents schema mismatch errors)",
            DefaultValueFactory = _ => false
        };

        var continueOnErrorOption = DataWriteOutcome.CreateContinueOnErrorOption(severalTables: true);

        var stripOwnerFieldsOption = new Option<bool>("--strip-owner-fields")
        {
            Description = "Strip ownership fields (ownerid, createdby, modifiedby) allowing Dataverse to assign current user",
            DefaultValueFactory = _ => false
        };

        var skipUnresolvedLookupsOption = ImportCommand.CreateSkipUnresolvedLookupsOption();

        var userMappingOption = new Option<FileInfo?>("--user-mapping", "-u")
        {
            Description = "Path to user mapping XML file for remapping user references"
        };
        userMappingOption.Validators.Add(result =>
        {
            var file = result.GetValue(userMappingOption);
            if (file is { Exists: false })
                result.AddError($"User mapping file not found: {file.FullName}");
        });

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

        var command = new Command("copy", "Copy data from source to target Dataverse environment")
        {
            schemaOption,
            sourceProfileOption,
            targetProfileOption,
            sourceEnvOption,
            targetEnvOption,
            EnvironmentConfirmation.Option,
            tempDirOption,
            parallelOption,
            batchSizeOption,
            bypassPluginsOption,
            bypassFlowsOption,
            skipMissingColumnsOption,
            continueOnErrorOption,
            stripOwnerFieldsOption,
            skipUnresolvedLookupsOption,
            userMappingOption,
            outputFormatOption,
            verboseOption,
            debugOption
        };

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var schema = parseResult.GetValue(schemaOption)!;
            var sourceProfile = parseResult.GetValue(sourceProfileOption);
            var targetProfile = parseResult.GetValue(targetProfileOption);
            var sourceEnv = parseResult.GetValue(sourceEnvOption)!;
            var targetEnv = parseResult.GetValue(targetEnvOption)!;
            var confirmedEnvironment = parseResult.GetValue(EnvironmentConfirmation.Option);
            var tempDir = parseResult.GetValue(tempDirOption);
            var parallel = parseResult.GetValue(parallelOption);
            var batchSize = parseResult.GetValue(batchSizeOption);
            var bypassPluginsValue = parseResult.GetValue(bypassPluginsOption);
            var bypassFlows = parseResult.GetValue(bypassFlowsOption);
            var skipMissingColumns = parseResult.GetValue(skipMissingColumnsOption);
            var continueOnError = parseResult.GetValue(continueOnErrorOption);
            var stripOwnerFields = parseResult.GetValue(stripOwnerFieldsOption);
            var skipUnresolvedLookups = parseResult.GetValue(skipUnresolvedLookupsOption);
            var userMappingFile = parseResult.GetValue(userMappingOption);
            var outputFormat = parseResult.GetValue(outputFormatOption);
            var verbose = parseResult.GetValue(verboseOption);
            var debug = parseResult.GetValue(debugOption);

            var bypassPlugins = DataCommandGroup.ParseBypassPlugins(bypassPluginsValue);

            return await ExecuteAsync(
                sourceProfile, targetProfile,
                sourceEnv, targetEnv, confirmedEnvironment,
                schema, tempDir, parallel, batchSize,
                bypassPlugins, bypassFlows, skipMissingColumns,
                continueOnError, stripOwnerFields, skipUnresolvedLookups, userMappingFile,
                outputFormat, verbose, debug, sourceFactory, targetFactory, getExporter, cancellationToken);
        });

        return command;
    }

    internal static bool PrepareImportPhase(
        ExportResult exportResult, IProgressReporter progressReporter, CancellationToken cancellationToken)
    {
        if (!exportResult.Success)
            return false;

        // The archive can finish just as the user cancels. Check again after progress
        // callbacks, immediately before handing control to target resolution.
        cancellationToken.ThrowIfCancellationRequested();
        progressReporter.Reset();
        progressReporter.OperationName = "Copy";
        cancellationToken.ThrowIfCancellationRequested();
        return true;
    }

    private static async Task<int> ExecuteAsync(
        string? sourceProfileName,
        string? targetProfileName,
        string sourceEnv,
        string targetEnv,
        string? confirmedEnvironment,
        FileInfo schema,
        DirectoryInfo? tempDir,
        int parallel,
        int batchSize,
        CustomLogicBypass bypassPlugins,
        bool bypassFlows,
        bool skipMissingColumns,
        bool continueOnError,
        bool stripOwnerFields,
        bool skipUnresolvedLookups,
        FileInfo? userMappingFile,
        OutputFormat outputFormat,
        bool verbose,
        bool debug,
        Func<ServiceProvider>? sourceFactory,
        Func<ServiceProvider>? targetFactory,
        Func<IServiceProvider, IExporter>? getExporter,
        CancellationToken cancellationToken)
    {
        string? tempDataFile = null;
        var importReturned = false;
        var progressReporter = ServiceFactory.CreateProgressReporter(outputFormat, "Copy");

        try
        {
            var tempDirectory = tempDir?.FullName ?? Path.GetTempPath();
            if (!Directory.Exists(tempDirectory))
            {
                progressReporter.Error(new DirectoryNotFoundException($"Temporary directory does not exist: {tempDirectory}"), null);
                return ExitCodes.InvalidArguments;
            }

            // Refuse a schema setting PPDS cannot read before signing in to either environment (#2081)
            var importSchema = await SchemaAttributeRefusal.CheckSchemaFileAsync(schema.FullName, cancellationToken);
            ImportPlanGuard.ValidateSchema(importSchema, new ImportOptions());

            tempDataFile = Path.Combine(tempDirectory, $"ppds-copy-{Guid.NewGuid():N}.zip");

            // Create source service provider - factory handles environment resolution
            await using var sourceProvider = sourceFactory?.Invoke() ?? await ProfileServiceFactory.CreateBoundProviderAsync(
                sourceProfileName, allowList: false,
                sourceEnv,
                verbose,
                debug,
                ProfileServiceFactory.DefaultDeviceCodeCallback,
                beforeInteractiveAuth: null,
                cancellationToken, "--source-profile", "--source-env");

            // Target supports comma-separated profiles for parallel import scaling
            await using var targetProvider = targetFactory?.Invoke() ?? await ProfileServiceFactory.CreateBoundProviderAsync(
                targetProfileName, allowList: true,
                targetEnv,
                verbose,
                debug,
                ProfileServiceFactory.DefaultDeviceCodeCallback, beforeInteractiveAuth: null,
                cancellationToken, "--target-profile", "--target-env");

            // Before the export, so a refused copy does no work. Only the target is written to.
            await EnvironmentConfirmation.EnsureAsync(targetProvider, "data.copy", confirmedEnvironment, cancellationToken);

            if (outputFormat != OutputFormat.Json)
            {
                var sourceConnectionInfo = sourceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAsLabeled("Source", sourceConnectionInfo);
            }

            // Before the export too, so that a copy that cannot finish reads no data (#45).
            await ImportPlanGuard.EnsureNoElasticTablesAsync(
                importSchema, sourceProvider.GetRequiredService<IDataverseConnectionPool>(), "source", cancellationToken);
            await ImportPlanGuard.EnsureNoElasticTablesAsync(
                importSchema, targetProvider.GetRequiredService<IDataverseConnectionPool>(), "target", cancellationToken);

            var exporter = getExporter?.Invoke(sourceProvider) ?? sourceProvider.GetRequiredService<IExporter>();

            var exportOptions = new ExportOptions
            {
                DegreeOfParallelism = parallel,
                PageSize = batchSize
            };

            // Set operation name for export phase
            progressReporter.OperationName = "Export";

            var exportResult = await exporter.ExportAsync(
                schema.FullName,
                tempDataFile,
                exportOptions,
                progressReporter,
                cancellationToken);

            if (!PrepareImportPhase(exportResult, progressReporter, cancellationToken))
                return ExitCodes.Failure;

            if (outputFormat != OutputFormat.Json)
            {
                var targetConnectionInfo = targetProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAsLabeled("Target", targetConnectionInfo);
                Console.Error.WriteLine();
            }

            var importer = targetProvider.GetRequiredService<IImporter>();

            // Load user mappings if specified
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

            if (stripOwnerFields)
            {
                progressReporter.Report(new ProgressEventArgs
                {
                    Phase = MigrationPhase.Analyzing,
                    Message = "Owner fields will be stripped (ownerid, createdby, modifiedby, etc.)"
                });
            }

            var importOptions = new ImportOptions
            {
                BypassCustomPlugins = bypassPlugins,
                BypassPowerAutomateFlows = bypassFlows,
                SkipMissingColumns = skipMissingColumns,
                ContinueOnError = continueOnError,
                StripOwnerFields = stripOwnerFields,
                SkipUnresolvedLookups = skipUnresolvedLookups,
                UserMappings = userMappings
            };

            var importResult = await importer.ImportAsync(
                tempDataFile,
                importOptions,
                progressReporter,
                cancellationToken);
            importReturned = true;

            if (outputFormat != OutputFormat.Json)
            {
                ImportCommand.WriteUnresolvedLookupWarnings(importResult);
                DataWriteOutcome.WriteRefusedBatches(
                    importResult.Errors.Select(e => (e.RefusedBatch, $"{e.EntityLogicalName} {e.RecordId}")), continueOnError, hasBatchSize: false);
            }

            return ImportCommand.ToExitCode(importResult);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            progressReporter.Error(ImportCommand.EndedWithoutAnswer(),
                "Copy stopped, not by the user. Some writes may have committed. Check the target before retrying.");
            return ExitCodes.Failure;
        }
        catch (OperationCanceledException)
        {
            progressReporter.Error(new OperationCanceledException(), "Copy cancelled by user.");
            return ExitCodes.Failure;
        }
        catch (ProfileBindingException ex)
        {
            return ex.WriteTo(ServiceFactory.CreateOutputWriter(outputFormat, debug));
        }
        catch (Exception ex) when (!importReturned)
        {
            // The importer returns its counts for every failure after it started to write, so nothing was written.
            return SchemaAttributeRefusal.Report(ex, outputFormat, debug, ImportCommand.NothingWritten);
        }
        catch (Exception ex)
        {
            progressReporter.Error(ex, "Copy failed");
            if (debug)
            {
                Console.Error.WriteLine(ex.StackTrace);
            }
            return ExitCodes.Failure;
        }
        finally
        {
            // Clean up temp file
            if (tempDataFile != null && File.Exists(tempDataFile))
            {
                try
                {
                    // Do not emit a second completion event after the import result.
                    File.Delete(tempDataFile);
                }
                catch
                {
                    // Ignore cleanup errors
                }
            }
        }
    }
}
