using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.Data;
using PPDS.Dataverse.Metadata;
using PPDS.Migration.Formats;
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

        // Fail if no entities were successfully processed
        if (schema.Entities.Count == 0)
        {
            var failedEntities = string.Join(", ", entities);
            var notFound = new PpdsException(ErrorCodes.Operation.NotFound, $"No valid entities found: {failedEntities}");
            progressReporter.Error(notFound, $"None of the specified entities could be found or accessed: {failedEntities}");
            if (outputWriter.IsJsonMode)
                outputWriter.WriteError(ExceptionMapper.Map(notFound));
            return ExceptionMapper.ToExitCode(notFound);
        }

        await schemaWriter.WriteAsync(schema, output.FullName, cancellationToken);

        // The generator leaves out a table that does not exist or that the user may not read.
        var notRead = entities.Except(schema.Entities.Select(e => e.LogicalName), StringComparer.OrdinalIgnoreCase).ToList();
        if (notRead.Count > 0)
        {
            progressReporter.Report(new ProgressEventArgs
            {
                Phase = MigrationPhase.Analyzing,
                Message = $"Warning: {notRead.Count} of {entities.Count} entities could not be found or accessed and are not in the schema: {string.Join(", ", notRead)}"
            });
        }

        var totalFields = schema.Entities.Sum(e => e.Fields.Count);
        var totalRelationships = schema.Entities.Sum(e => e.Relationships.Count);

        progressReporter.Complete(new MigrationResult
        {
            Success = true,
            RecordsProcessed = schema.Entities.Count,
            SuccessCount = schema.Entities.Count,
            FailureCount = 0,
            Duration = TimeSpan.Zero
        });

        if (outputWriter.IsJsonMode)
        {
            outputWriter.WriteSuccess(new
            {
                OutputPath = output.FullName,
                EntityCount = schema.Entities.Count,
                FieldCount = totalFields,
                RelationshipCount = totalRelationships,
                EntitiesNotRead = notRead
            });
        }
        else
        {
            progressReporter.Report(new ProgressEventArgs
            {
                Phase = MigrationPhase.Complete,
                Message = $"Output: {output.FullName} ({schema.Entities.Count} entities, {totalFields} fields, {totalRelationships} relationships)"
            });
        }

        return ExitCodes.Success;
    }
}
