using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Migration.Export;
using PPDS.Migration.Formats;
using PPDS.Migration.Progress;

namespace PPDS.Cli.Commands.Data;

/// <summary>
/// Export data from a Dataverse environment to a ZIP file.
/// </summary>
public static class ExportCommand
{
    public static Command Create()
    {
        var schemaOption = new Option<FileInfo>("--schema", "-s")
        {
            Description = "Path to schema.xml file",
            Required = true
        }.AcceptExistingOnly();

        var outputOption = new Option<FileInfo>("--output", "-o")
        {
            Description = "Output ZIP file path",
            Required = true
        };

        // Validate output directory exists
        outputOption.Validators.Add(result =>
        {
            var file = result.GetValue(outputOption);
            if (file?.Directory is { Exists: false })
                result.AddError($"Output directory does not exist: {file.Directory.FullName}");
        });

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

        var pageParallelOption = new Option<int>("--page-parallel")
        {
            Description = "Partitions per entity for page-level parallelism (0=auto, 1=disabled)",
            DefaultValueFactory = _ => 0
        };
        pageParallelOption.Validators.Add(result =>
        {
            if (result.GetValue(pageParallelOption) < 0)
                result.AddError("--page-parallel must be at least 0");
        });

        var maxRecordsPerEntityOption = new Option<int?>("--max-records-per-entity")
        {
            Description = "Fail before writing if any entity exceeds this positive primary-row cap; requires paging cookies and skips count/partition reads. " +
                "Schemas with relationships or image, binary or file columns, and filters other than plain filter/condition/value XML, are refused before export starts (default: unlimited)"
        };
        maxRecordsPerEntityOption.Validators.Add(result =>
        {
            // Conversion errors are recorded after validators; GetValue would throw on nonnumeric input here.
            if (result.Tokens.Count == 1 && int.TryParse(result.Tokens[0].Value, out var value) && value <= 0)
                result.AddError("--max-records-per-entity must be at least 1");
        });

        var pageParallelThresholdOption = new Option<int>("--page-parallel-threshold")
        {
            Description = "Minimum records before page-level parallelism activates",
            DefaultValueFactory = _ => 5000
        };
        pageParallelThresholdOption.Validators.Add(result =>
        {
            if (result.GetValue(pageParallelThresholdOption) < 1)
                result.AddError("--page-parallel-threshold must be at least 1");
        });

        var outputFormatOption = GlobalOptions.CreateOutputFormatOption();

        var dataFormatOption = new Option<ExportDataFormat>("--format")
        {
            Description = "Data export format: cmt (CMT-compatible XML ZIP) or json (PPDS-native JSON)",
            DefaultValueFactory = _ => ExportDataFormat.Cmt
        };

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

        var command = new Command("export", "Export data from Dataverse to a ZIP file")
        {
            schemaOption,
            outputOption,
            DataCommandGroup.ProfileOption,
            DataCommandGroup.EnvironmentOption,
            parallelOption,
            batchSizeOption,
            pageParallelOption,
            maxRecordsPerEntityOption,
            pageParallelThresholdOption,
            outputFormatOption,
            dataFormatOption,
            verboseOption,
            debugOption
        };

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var schema = parseResult.GetValue(schemaOption)!;
            var output = parseResult.GetValue(outputOption)!;
            var profile = parseResult.GetValue(DataCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(DataCommandGroup.EnvironmentOption);
            var parallel = parseResult.GetValue(parallelOption);
            var batchSize = parseResult.GetValue(batchSizeOption);
            var pageParallel = parseResult.GetValue(pageParallelOption);
            var maxRecordsPerEntity = parseResult.GetValue(maxRecordsPerEntityOption);
            var pageParallelThreshold = parseResult.GetValue(pageParallelThresholdOption);
            var outputFormat = parseResult.GetValue(outputFormatOption);
            var dataFormat = parseResult.GetValue(dataFormatOption);
            var verbose = parseResult.GetValue(verboseOption);
            var debug = parseResult.GetValue(debugOption);

            return await ExecuteAsync(
                profile, environment, schema, output, parallel, batchSize,
                pageParallel, pageParallelThreshold, maxRecordsPerEntity,
                outputFormat, dataFormat, verbose, debug, cancellationToken);
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(
        string? profile,
        string? environment,
        FileInfo schema,
        FileInfo output,
        int parallel,
        int batchSize,
        int pageParallel,
        int pageParallelThreshold,
        int? maxRecordsPerEntity,
        OutputFormat outputFormat,
        ExportDataFormat dataFormat,
        bool verbose,
        bool debug,
        CancellationToken cancellationToken)
    {
        var progressReporter = ServiceFactory.CreateProgressReporter(outputFormat, "Export");

        try
        {
            // Refuse a schema setting PPDS cannot read before signing in (#2081)
            await SchemaAttributeRefusal.CheckSchemaFileAsync(schema.FullName, cancellationToken);

            await using var serviceProvider = await ProfileServiceFactory.CreateFromProfilesAsync(
                profile,
                environment,
                verbose,
                debug,
                ProfileServiceFactory.DefaultDeviceCodeCallback,
                cancellationToken);

            if (outputFormat != OutputFormat.Json)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
            }

            var exporter = serviceProvider.GetRequiredService<IExporter>();

            var exportOptions = new ExportOptions
            {
                DegreeOfParallelism = parallel,
                PageSize = batchSize,
                PageLevelParallelism = pageParallel,
                PageLevelParallelismThreshold = pageParallelThreshold,
                MaxRecordsPerEntity = maxRecordsPerEntity,
                Format = dataFormat
            };

            var result = await exporter.ExportAsync(
                schema.FullName,
                output.FullName,
                exportOptions,
                progressReporter,
                cancellationToken);

            return result.Success ? ExitCodes.Success : ExitCodes.Failure;
        }
        catch (OperationCanceledException)
        {
            progressReporter.Error(new OperationCanceledException(), "Export cancelled by user.");
            return ExitCodes.Failure;
        }
        catch (SchemaAttributeException ex)
        {
            // The schema holds a setting PPDS cannot read; nothing was exported (#2081)
            return SchemaAttributeRefusal.Report(ex, outputFormat, debug);
        }
        catch (Exception ex)
        {
            progressReporter.Error(ex, "Export failed");
            if (debug)
            {
                Console.Error.WriteLine(ex.StackTrace);
            }
            return ExitCodes.Failure;
        }
    }
}
