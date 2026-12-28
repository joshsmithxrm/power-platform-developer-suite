using System.CommandLine;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.Data;
using PPDS.Dataverse.BulkOperations;

namespace PPDS.Cli.Commands.Data;

/// <summary>
/// Creates one record from <c>--set</c> (#2645). It takes the same values and asks the same questions as
/// <see cref="UpdateCommand"/>; <c>data load</c> creates many.
/// </summary>
public static class CreateCommand
{
    private const string Question = "create 1";

    public static Command Create() => Create(null);

    /// <summary>Creates the command; tests pass <paramref name="providerFactory"/> to supply the services.</summary>
    internal static Command Create(
        Func<string?, string?, GlobalOptionValues, CancellationToken, Task<ServiceProvider>>? providerFactory)
    {
        var entityOption = DataCommandGroup.CreateEntityOption();
        var setOption = new Option<string>("--set")
        {
            Description = DataCommandGroup.SetSyntax,
            Required = true
        };
        setOption.Validators.Add(result =>
        {
            if (string.IsNullOrWhiteSpace(result.GetValue(setOption)))
            {
                result.AddError("--set needs at least one field=value pair.");
            }
        });

        var forceOption = new Option<bool>("--force")
        {
            Description = "Skip confirmation prompt (required for non-interactive execution)",
            DefaultValueFactory = _ => false
        };
        var dryRunOption = new Option<bool>("--dry-run")
        {
            Description = "Check the values and show the record, without creating it",
            DefaultValueFactory = _ => false
        };
        var bypassPluginsOption = DataCommandGroup.CreateBypassPluginsOption();
        var bypassFlowsOption = DataCommandGroup.CreateBypassFlowsOption();

        var command = new Command("create", "Create one record in a Dataverse entity and return its ID (for many records, use load)")
        {
            entityOption,
            setOption,
            forceOption,
            dryRunOption,
            bypassPluginsOption,
            bypassFlowsOption,
            DataCommandGroup.ProfileOption,
            DataCommandGroup.EnvironmentOption,
            EnvironmentConfirmation.Option
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction((parseResult, cancellationToken) => ExecuteAsync(
            parseResult.GetValue(entityOption)!,
            parseResult.GetValue(setOption)!,
            parseResult.GetValue(forceOption),
            parseResult.GetValue(dryRunOption),
            new BulkOperationOptions
            {
                BypassCustomLogic = DataCommandGroup.ParseBypassPlugins(parseResult.GetValue(bypassPluginsOption)),
                BypassPowerAutomateFlows = parseResult.GetValue(bypassFlowsOption),
                SingleWritesWithoutBulkMessage = true
            },
            parseResult.GetValue(DataCommandGroup.ProfileOption),
            parseResult.GetValue(DataCommandGroup.EnvironmentOption),
            GlobalOptions.GetValues(parseResult),
            providerFactory,
            cancellationToken));

        return command;
    }

    private static async Task<int> ExecuteAsync(
        string entity,
        string set,
        bool force,
        bool dryRun,
        BulkOperationOptions options,
        string? profileName,
        string? environment,
        GlobalOptionValues globalOptions,
        Func<string?, string?, GlobalOptionValues, CancellationToken, Task<ServiceProvider>>? providerFactory,
        CancellationToken cancellationToken)
    {
        try
        {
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

            // --force only skips the question about the record.
            if (!dryRun)
            {
                await EnvironmentConfirmation.EnsureAsync(serviceProvider, "data.create", globalOptions, cancellationToken);
            }

            if (!globalOptions.IsJsonMode)
            {
                ConsoleHeader.WriteConnectedAs(serviceProvider.GetRequiredService<ResolvedConnectionInfo>());
                Console.Error.WriteLine();
            }

            var values = await serviceProvider.GetRequiredService<IDataUpdateValueService>()
                .ConvertNewRecordValuesAsync(entity, set, cancellationToken);
            var record = new Entity(entity);
            foreach (var (field, value) in values)
            {
                record[field] = value;
            }

            // With --force nobody is asked, so there is no preview.
            var preview = dryRun || !force
                ? await serviceProvider.GetRequiredService<IDataQueryService>().PreviewNewRecordAsync(record, cancellationToken)
                : [];
            if (!globalOptions.IsJsonMode && preview.Count > 0)
            {
                Console.Error.WriteLine($"Record to create in '{entity}':");
                foreach (var value in preview)
                {
                    Console.Error.WriteLine($"  {value.Field}: {ReviewedChange.Describe(value.Value)}");
                }

                Console.Error.WriteLine();
            }

            if (dryRun)
            {
                var previewed = await EnvironmentConfirmation.DescribeAsync(serviceProvider, cancellationToken);
                if (globalOptions.IsJsonMode)
                {
                    WriteJsonResult(new CreateResult
                    {
                        Success = true,
                        DryRun = true,
                        Environment = previewed,
                        Values = preview.Select(v => new CreateValueInfo
                        {
                            Field = v.Field,
                            Value = v.Value.Value,
                            Label = v.Value.Label,
                            Table = v.Value.Table
                        }).ToList()
                    });
                }
                else
                {
                    previewed.Write();
                    Console.Error.WriteLine("[Dry-Run] No record created.");
                }

                return ExitCodes.Success;
            }

            if (!force)
            {
                if (DataCommandGroup.IsInputRedirected())
                {
                    ServiceFactory.CreateOutputWriter(globalOptions).WriteError(StructuredError.Create(
                        ErrorCodes.Operation.ConfirmationRequired, "Use --force to skip confirmation in non-interactive mode"));
                    return ExitCodes.ConfirmationRequired;
                }

                Console.Error.Write($"Type '{Question}' to confirm, or Ctrl+C to cancel: ");
                if (Console.ReadLine() != Question)
                {
                    Console.Error.WriteLine("Cancelled.");
                    return ExitCodes.Success;
                }

                Console.Error.WriteLine();
            }

            // The bulk executor, as for an update: it never sends a write again whose outcome is not known, so that no
            // record is created twice, and its results have the same exit codes.
            using var writing = CommandCancellation.Writing();
            var result = await serviceProvider.GetRequiredService<IBulkOperationExecutor>()
                .CreateMultipleAsync(entity, [record], options, cancellationToken: cancellationToken);
            var unconfirmed = result.Errors.Count(e => e.IsUnconfirmed);
            var id = result.CreatedIds is [var created] ? created : (Guid?)null;

            if (id == null && result.IsSuccess && !result.WasCancelled)
            {
                throw new PpdsException(ErrorCodes.Operation.WriteNotConfirmed,
                    "Dataverse accepted the request but returned no ID, so it is not known whether the record was created. " +
                    "Look for it before you run the command again.");
            }

            if (globalOptions.IsJsonMode)
            {
                WriteJsonResult(new CreateResult
                {
                    Success = result.IsSuccess && !result.WasCancelled,
                    Cancelled = result.WasCancelled,
                    RecordId = id,
                    CreatedCount = result.SuccessCount,
                    FailedCount = result.FailureCount - unconfirmed,
                    NotAttemptedCount = result.NotAttemptedCount,
                    UnconfirmedCount = unconfirmed,
                    DurationMs = result.Duration.TotalMilliseconds,
                    Errors = result.Errors.Select(e => new CreateErrorInfo
                    {
                        IsUnconfirmed = e.IsUnconfirmed,
                        ErrorCode = DataWriteOutcome.CodeOf(e),
                        Message = e.Message
                    }).ToList()
                });
            }
            else
            {
                WriteTextResult(result, entity, id);
            }

            return DataWriteOutcome.ToExitCode(result.IsSuccess, result.WasCancelled, unconfirmed);
        }
        catch (OperationCanceledException)
        {
            if (!globalOptions.IsJsonMode)
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine("Create cancelled.");
            }
            else
            {
                ServiceFactory.CreateOutputWriter(globalOptions).WriteError(
                    StructuredError.Create(ErrorCodes.Operation.Cancelled, "Create cancelled."));
            }

            return ExitCodes.Failure;
        }
        catch (PPDS.Dataverse.Security.DataverseConnectionException ex) when (ex.PartialResult is { } done)
        {
            return DataWriteOutcome.WriteBrokenOff(ex, done, "create", "Created", globalOptions.IsJsonMode, globalOptions.Debug);
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: "creating a record", debug: globalOptions.Debug);
            ServiceFactory.CreateOutputWriter(globalOptions).WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    private static void WriteTextResult(BulkOperationResult result, string entity, Guid? id)
    {
        foreach (var error in result.Errors)
        {
            Console.Error.WriteLine(error.IsUnconfirmed
                ? $"Dataverse did not confirm the write, so the record may exist. Look for it before you run the command again. {error.Message}"
                : $"The record was not created: {error.Message}");
        }

        if (result.WasCancelled)
        {
            Console.Error.WriteLine("Create cancelled.");
        }

        if (id != null)
        {
            Console.Error.WriteLine($"Created 1 record in '{entity}'. Its ID:");

            // The only data of this command, so that a script can read it.
            Console.WriteLine(id);
        }
    }

    private static void WriteJsonResult(CreateResult result) =>
        new JsonOutputWriter().WriteResult(new CommandResult<CreateResult> { Success = result.Success, Data = result });

    /// <summary>The names are those of <c>data update</c>, with the new record's id.</summary>
    private sealed class CreateResult
    {
        /// <summary>Written in the envelope, not in its data.</summary>
        [JsonIgnore]
        public bool Success { get; init; }
        public bool Cancelled { get; init; }
        public bool DryRun { get; init; }
        public PreviewedEnvironment? Environment { get; init; }
        public Guid? RecordId { get; init; }
        public int CreatedCount { get; init; }
        public int FailedCount { get; init; }
        public int NotAttemptedCount { get; init; }
        public int UnconfirmedCount { get; init; }
        public double DurationMs { get; init; }
        public List<CreateValueInfo>? Values { get; init; }
        public List<CreateErrorInfo>? Errors { get; init; }
    }

    private sealed class CreateValueInfo
    {
        public required string Field { get; init; }
        public string? Value { get; init; }
        public string? Label { get; init; }
        public string? Table { get; init; }
    }

    private sealed class CreateErrorInfo
    {
        public bool IsUnconfirmed { get; init; }
        public string? ErrorCode { get; init; }
        public string? Message { get; init; }
    }
}
