using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.Data;
using PPDS.Dataverse.Metadata;
using PPDS.Migration.Formats;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using PPDS.Migration.Schema;

namespace PPDS.Cli.Commands.Data;

/// <summary>
/// Schema generation command for data migration.
/// </summary>
public static class SchemaCommand
{
    public static Command Create()
    {
        var entitiesOption = new Option<string[]>("--entities")
        {
            Description = "Entity logical names to include (comma-separated, or give --entities several times)",
            Required = true,
            AllowMultipleArgumentsPerToken = true
        };

        var outputOption = new Option<FileInfo>("--output", "-o")
        {
            Description = "Output schema file path",
            Required = true
        };
        outputOption.Validators.Add(result =>
        {
            var file = result.GetValue(outputOption);
            if (file?.Directory is { Exists: false })
                result.AddError($"Output directory does not exist: {file.Directory.FullName}");
        });

        var includeAuditFieldsOption = new Option<bool>("--include-audit-fields")
        {
            Description = "Include audit fields (createdon, createdby, modifiedon, modifiedby, overriddencreatedon)",
            DefaultValueFactory = _ => false
        };

        var disablePluginsOption = new Option<bool>("--disable-plugins")
        {
            Description = "Emit legacy disableplugins=true for other tools. PPDS refuses active tables with this setting.",
            DefaultValueFactory = _ => false
        };

        var includeAttributesOption = new Option<string[]?>("--include-attributes")
        {
            Description = "Only include these attributes (whitelist, comma-separated or multiple flags)",
            AllowMultipleArgumentsPerToken = true
        };

        var excludeAttributesOption = new Option<string[]?>("--exclude-attributes")
        {
            Description = "Exclude these attributes (blacklist, comma-separated)",
            AllowMultipleArgumentsPerToken = true
        };

        var filterOption = new Option<string[]?>("--filter")
        {
            Description = "SQL-like filter per entity. Format: entity:expression (e.g., \"account:statecode = 0\"). Repeatable."
        };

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

        // Its own option: the shared one offers a list of profiles, and reading metadata uses one connection.
        var profileOption = new Option<string?>("--profile", "-p")
        {
            Description = "Authentication profile (defaults to active profile)"
        };

        var command = new Command("schema", "Generate a migration schema from Dataverse metadata")
        {
            entitiesOption,
            outputOption,
            profileOption,
            DataCommandGroup.EnvironmentOption,
            includeAuditFieldsOption,
            disablePluginsOption,
            includeAttributesOption,
            excludeAttributesOption,
            filterOption,
            outputFormatOption,
            verboseOption,
            debugOption
        };

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var entities = parseResult.GetValue(entitiesOption)!;
            var output = parseResult.GetValue(outputOption)!;
            var profile = parseResult.GetValue(profileOption);
            var environment = parseResult.GetValue(DataCommandGroup.EnvironmentOption);
            var includeAuditFields = parseResult.GetValue(includeAuditFieldsOption);
            var disablePlugins = parseResult.GetValue(disablePluginsOption);
            var includeAttributes = parseResult.GetValue(includeAttributesOption);
            var excludeAttributes = parseResult.GetValue(excludeAttributesOption);
            var filters = parseResult.GetValue(filterOption);
            var outputFormat = parseResult.GetValue(outputFormatOption);
            var verbose = parseResult.GetValue(verboseOption);
            var debug = parseResult.GetValue(debugOption);

            var entityList = entities
                .SelectMany(e => e.Split(',', StringSplitOptions.RemoveEmptyEntries))
                .Select(e => e.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var outputWriter = ServiceFactory.CreateOutputWriter(outputFormat, debug);

            if (entityList.Count == 0)
            {
                outputWriter.WriteError(new StructuredError(
                    ErrorCodes.Validation.RequiredField,
                    "No entities specified.",
                    Target: "--entities"));
                return ExitCodes.InvalidArguments;
            }

            var includeAttrList = ParseAttributeList(includeAttributes);
            var excludeAttrList = ParseAttributeList(excludeAttributes);

            Dictionary<string, string>? entityFilters = null;
            if (filters is { Length: > 0 })
            {
                var entitySet = new HashSet<string>(entityList, StringComparer.OrdinalIgnoreCase);

                var result = ParseAndTranspileFilters(filters, entitySet, outputWriter);
                if (result == null)
                    return ExitCodes.InvalidArguments;

                entityFilters = result;
            }

            return await ExecuteAsync(
                profile, environment, entityList, output,
                includeAuditFields, disablePlugins,
                includeAttrList, excludeAttrList, entityFilters,
                outputFormat, outputWriter, verbose, debug, cancellationToken);
        });

        return command;
    }

    private static List<string>? ParseAttributeList(string[]? input)
    {
        if (input == null || input.Length == 0)
            return null;

        return input
            .SelectMany(a => a.Split(',', StringSplitOptions.RemoveEmptyEntries))
            .Select(a => a.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static Dictionary<string, string>? ParseAndTranspileFilters(
        string[] filters,
        HashSet<string> entitySet,
        IOutputWriter writer)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var filter in filters)
        {
            var colonIndex = filter.IndexOf(':');
            if (colonIndex <= 0 || colonIndex >= filter.Length - 1)
            {
                writer.WriteError(new StructuredError(
                    ErrorCodes.Validation.InvalidValue,
                    $"Invalid filter format: \"{filter}\". Expected entity:expression (e.g., \"account:statecode = 0\").",
                    Target: "--filter"));
                return null;
            }

            var entityName = filter[..colonIndex].Trim();
            var expression = filter[(colonIndex + 1)..].Trim();

            if (!entitySet.Contains(entityName))
            {
                writer.WriteError(new StructuredError(
                    ErrorCodes.Validation.InvalidValue,
                    $"Filter entity \"{entityName}\" is not in the --entities list.",
                    Target: "--filter"));
                return null;
            }

            if (result.ContainsKey(entityName))
            {
                writer.WriteError(new StructuredError(
                    ErrorCodes.Validation.InvalidValue,
                    $"Duplicate filter for entity \"{entityName}\". Specify one --filter per entity; combine conditions with AND/OR.",
                    Target: "--filter"));
                return null;
            }

            try
            {
                result[entityName] = FilterTranspiler.TranspileToFetchXmlFilter(entityName, expression);
            }
            catch (PpdsException ex)
            {
                writer.WriteError(new StructuredError(
                    ex.ErrorCode,
                    ex.Message,
                    Target: "--filter"));
                return null;
            }
        }

        return result;
    }

    private static async Task<int> ExecuteAsync(
        string? profile,
        string? environment,
        List<string> entities,
        FileInfo output,
        bool includeAuditFields,
        bool disablePlugins,
        List<string>? includeAttributes,
        List<string>? excludeAttributes,
        Dictionary<string, string>? entityFilters,
        OutputFormat outputFormat,
        IOutputWriter outputWriter,
        bool verbose,
        bool debug,
        CancellationToken cancellationToken)
    {
        var progressReporter = ServiceFactory.CreateProgressReporter(outputFormat, "Schema generation");

        try
        {
            await using var serviceProvider = await ProfileServiceFactory.CreateFromProfileAsync(
                profile,
                environment,
                verbose,
                debug,
                ProfileServiceFactory.DefaultDeviceCodeCallback,
                cancellationToken: cancellationToken);

            if (outputFormat != OutputFormat.Json)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
            }

            var options = new SchemaGeneratorOptions
            {
                IncludeAuditFields = includeAuditFields,
                DisablePluginsByDefault = disablePlugins,
                IncludeAttributes = includeAttributes,
                ExcludeAttributes = excludeAttributes,
                EntityFilters = entityFilters
            };

            return await GenerateAndWriteAsync(
                serviceProvider, entities, output, options, outputWriter, progressReporter, cancellationToken);
        }
        catch (ProfileBindingException ex)
        {
            return ex.WriteTo(outputWriter);
        }
        catch (Exception ex)
        {
            return DataCommandFailure.Report(ex, "Schema generation", progressReporter, outputFormat, debug, cancellationToken);
        }
    }

    /// <summary>
    /// After connecting: checks the filters against the tables' columns, generates the schema and writes it. The
    /// "Generating schema" progress line is the generator's own; this method does not report another (#2088).
    /// </summary>
    internal static async Task<int> GenerateAndWriteAsync(
        IServiceProvider serviceProvider,
        List<string> entities,
        FileInfo output,
        SchemaGeneratorOptions options,
        IOutputWriter outputWriter,
        IProgressReporter progressReporter,
        CancellationToken cancellationToken)
    {
        // The type of each column a filter names is known only from the table's metadata: check the filters
        // against it before the schema is generated or written (#1923).
        if (options.EntityFilters is { Count: > 0 } entityFilters)
        {
            try
            {
                await FilterTranspiler.CheckColumnsAsync(
                    serviceProvider.GetRequiredService<IMetadataQueryService>(), entityFilters, cancellationToken);
            }
            catch (PpdsException ex) when (ex.ErrorCode == ErrorCodes.Validation.InvalidValue)
            {
                outputWriter.WriteError(new StructuredError(ex.ErrorCode, ex.UserMessage, Target: "--filter"));
                return ExitCodes.InvalidArguments;
            }
        }

        var generator = serviceProvider.GetRequiredService<ISchemaGenerator>();
        var schemaWriter = serviceProvider.GetRequiredService<ICmtSchemaWriter>();

        var schema = await generator.GenerateAsync(
            entities, options, progressReporter, cancellationToken);

        // The generator leaves out a table that does not exist or that the user may not read.
        var notRead = schema.EntitiesNotRead.DistinctBy(e => e.LogicalName, StringComparer.OrdinalIgnoreCase).Select(Describe).ToList();
        var reasons = string.Join(" ", notRead.Select(e => $"{e.Entity}: {e.Message}"));

        if (schema.Entities.Count == 0)
        {
            var code = notRead.Any(e => e.ErrorCode != ErrorCodes.Operation.NotFound) ? ErrorCodes.External.MissingPrivilege : ErrorCodes.Operation.NotFound;
            var none = new PpdsException(code, $"No schema was written, because none of the tables could be read. {reasons}".TrimEnd());
            progressReporter.Error(none, "Schema generation failed");
            return Finish(new SchemaResult { EntitiesNotRead = notRead }, StructuredError.Create(code, none.UserMessage));
        }

        await schemaWriter.WriteAsync(schema, output.FullName, cancellationToken);

        var asked = schema.Entities.Count + notRead.Count;
        var leftOut = notRead.Count == 0 ? null : $"{notRead.Count} of {asked} tables are not in the schema. {reasons}";
        if (leftOut != null)
        {
            progressReporter.Report(new ProgressEventArgs { Phase = MigrationPhase.Analyzing, Message = $"Warning: {leftOut}" });
        }

        var result = new SchemaResult
        {
            OutputPath = output.FullName,
            EntityCount = schema.Entities.Count,
            FieldCount = schema.Entities.Sum(e => e.Fields.Count),
            RelationshipCount = schema.Entities.Sum(e => e.Relationships.Count),
            EntitiesNotRead = notRead
        };

        progressReporter.Complete(new MigrationResult
        {
            Success = leftOut == null,
            RecordsProcessed = asked,
            SuccessCount = schema.Entities.Count,
            FailureCount = notRead.Count,
            Duration = TimeSpan.Zero
        });

        if (!outputWriter.IsJsonMode)
        {
            progressReporter.Report(new ProgressEventArgs
            {
                Phase = MigrationPhase.Complete,
                Message = $"Output: {output.FullName} ({result.EntityCount} entities, {result.FieldCount} fields, {result.RelationshipCount} relationships)"
            });
        }

        // A migration with this schema would leave the tables out too, so a script must be able to stop here.
        return Finish(result, leftOut == null ? null : StructuredError.Create(ErrorCodes.Operation.PartialFailure, $"The schema was written, but {leftOut}"));

        int Finish(SchemaResult data, StructuredError? error)
        {
            if (outputWriter.IsJsonMode)
                outputWriter.WriteResult(new CommandResult<SchemaResult> { Success = error == null, Data = data, Error = error });
            else if (error != null)
                Console.Error.WriteLine($"  Code: {error.Code}");
            return error == null ? ExitCodes.Success : ErrorExitCodes.Of(error.Code);
        }
    }

    private static TableNotRead Describe(EntityNotRead entity) => entity.DoesNotExist
        ? new TableNotRead(entity.LogicalName, ErrorCodes.Operation.NotFound, "No table has this name.")
        : new TableNotRead(entity.LogicalName, ErrorCodes.External.MissingPrivilege,
            DataverseRefusal.Find(entity.Error) is { } refusal ? DataverseRefusal.Text(refusal) : "You are not allowed to read this table.");

    private sealed record TableNotRead(string Entity, string ErrorCode, string Message);

    private sealed class SchemaResult
    {
        public string? OutputPath { get; init; }
        public int EntityCount { get; init; }
        public int FieldCount { get; init; }
        public int RelationshipCount { get; init; }
        public IReadOnlyList<TableNotRead> EntitiesNotRead { get; init; } = [];
    }
}
