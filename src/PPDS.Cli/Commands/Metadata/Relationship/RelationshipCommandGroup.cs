using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Authoring;

using PPDS.Cli.Services.Metadata.Authoring;
namespace PPDS.Cli.Commands.Metadata.Relationship;

/// <summary>
/// Command group for Dataverse relationship authoring: create, update, delete.
/// </summary>
public static class RelationshipCommandGroup
{
    /// <summary>
    /// Creates the 'relationship' command group with subcommands.
    /// </summary>
    public static Command Create() => Create(null);

    internal static Command Create(Func<CancellationToken, Task<ServiceProvider>>? serviceProviderFactory)
    {
        var command = new Command("relationship", "Create, update, or delete Dataverse relationships");

        command.Subcommands.Add(CreateCreateCommand(serviceProviderFactory));
        command.Subcommands.Add(CreateUpdateCommand(serviceProviderFactory));
        command.Subcommands.Add(CreateDeleteCommand(serviceProviderFactory));

        return command;
    }

    internal static Command CreateCreateCommand() => CreateCreateCommand(null);

    internal static Command CreateCreateCommand(Func<CancellationToken, Task<ServiceProvider>>? serviceProviderFactory)
    {
        var solutionOption = new Option<string>("--solution", "-s")
        {
            Description = "Solution unique name to add the relationship to",
            Required = true
        };

        var fromOption = new Option<string>("--from")
        {
            Description = "Source entity logical name (referenced/parent for 1:N, entity1 for N:N)",
            Required = true
        };

        var toOption = new Option<string>("--to")
        {
            Description = "Target entity logical name (referencing/child for 1:N, entity2 for N:N)",
            Required = true
        };

        var typeOption = new Option<string>("--type")
        {
            Description = "Relationship type: one-to-many or many-to-many",
            Required = true
        };
        typeOption.AcceptOnlyFromAmong("one-to-many", "many-to-many");

        var nameOption = new Option<string>("--name")
        {
            Description = "Schema name for the relationship",
            Required = true
        };

        var lookupNameOption = new Option<string?>("--lookup-name")
        {
            Description = "Schema name of the lookup column (one-to-many only)"
        };

        var lookupDisplayNameOption = new Option<string?>("--lookup-display-name")
        {
            Description = "Display name of the lookup column (one-to-many only)"
        };

        var intersectEntityOption = new Option<string?>("--intersect-entity")
        {
            Description = "Schema name of the intersect entity (many-to-many only). Defaults to --name."
        };

        var cascadeDeleteOption = CreateCascadeOption("Delete");

        var cascadeAssignOption = CreateCascadeOption("Assign");

        var dryRunOption = new Option<bool>("--dry-run")
        {
            Description = MetadataDryRunScope.PublisherHelp,
            DefaultValueFactory = _ => false
        };

        var command = new Command("create", "Create a new Dataverse relationship")
        {
            solutionOption,
            fromOption,
            toOption,
            typeOption,
            nameOption,
            lookupNameOption,
            lookupDisplayNameOption,
            intersectEntityOption,
            cascadeDeleteOption,
            cascadeAssignOption,
            dryRunOption,
            MetadataCommandGroup.ProfileOption,
            EnvironmentConfirmation.Option,
            MetadataCommandGroup.EnvironmentOption
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var solution = parseResult.GetValue(solutionOption)!;
            var from = parseResult.GetValue(fromOption)!;
            var to = parseResult.GetValue(toOption)!;
            var type = parseResult.GetValue(typeOption)!;
            var name = parseResult.GetValue(nameOption)!;
            var lookupName = parseResult.GetValue(lookupNameOption);
            var lookupDisplayName = parseResult.GetValue(lookupDisplayNameOption);
            var intersectEntity = parseResult.GetValue(intersectEntityOption);
            var cascadeDelete = parseResult.GetValue(cascadeDeleteOption);
            var cascadeAssign = parseResult.GetValue(cascadeAssignOption);
            var dryRun = parseResult.GetValue(dryRunOption);
            var profile = parseResult.GetValue(MetadataCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(MetadataCommandGroup.EnvironmentOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteCreateAsync(
                solution, from, to, type, name,
                lookupName, lookupDisplayName, intersectEntity,
                cascadeDelete, cascadeAssign, dryRun,
                profile, environment, globalOptions, cancellationToken, serviceProviderFactory);
        });

        return command;
    }

    private static async Task<int> ExecuteCreateAsync(
        string solution,
        string from,
        string to,
        string type,
        string name,
        string? lookupName,
        string? lookupDisplayName,
        string? intersectEntity,
        string? cascadeDelete,
        string? cascadeAssign,
        bool dryRun,
        string? profile,
        string? environment,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<ServiceProvider>>? serviceProviderFactory = null)
    {
        var writer = ServiceFactory.CreateOutputWriter(globalOptions);

        try
        {
            // Settings not given stay null: the service sends the default for each of them and reports all six.
            var cascade = new CascadeConfigurationDto
            {
                Delete = ParseCascade("Delete", cascadeDelete),
                Assign = ParseCascade("Assign", cascadeAssign)
            };

            await using var serviceProvider = serviceProviderFactory is null
                ? await ProfileServiceFactory.CreateFromProfilesAsync(
                profile, environment,
                globalOptions.Verbose, globalOptions.Debug,
                ProfileServiceFactory.DefaultDeviceCodeCallback,
                cancellationToken)
                : await serviceProviderFactory(cancellationToken);
            if (!dryRun)
                await EnvironmentConfirmation.EnsureAsync(serviceProvider, "metadata.relationship.create", globalOptions, cancellationToken);

            var authoringService = serviceProvider.GetRequiredService<IMetadataAuthoringService>();

            if (!globalOptions.IsJsonMode)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
                Console.Error.WriteLine(dryRun
                    ? "Validating relationship creation..."
                    : $"Creating {type} relationship '{name}'...");
            }

            CreateRelationshipResult result;

            if (type == "many-to-many")
            {
                if (!globalOptions.IsJsonMode &&
                    (lookupName is not null || lookupDisplayName is not null ||
                     cascadeDelete is not null || cascadeAssign is not null))
                {
                    Console.Error.WriteLine("Warning: --lookup-name, --lookup-display-name, --cascade-delete, and --cascade-assign apply to one-to-many only and are ignored for many-to-many.");
                }

                var request = new CreateManyToManyRequest
                {
                    SolutionUniqueName = solution,
                    Entity1LogicalName = from,
                    Entity2LogicalName = to,
                    SchemaName = name,
                    IntersectEntitySchemaName = intersectEntity,
                    DryRun = dryRun
                };

                result = await authoringService.CreateManyToManyAsync(request, ct: cancellationToken);
            }
            else
            {
                if (!globalOptions.IsJsonMode && intersectEntity is not null)
                {
                    Console.Error.WriteLine("Warning: --intersect-entity applies to many-to-many only and is ignored for one-to-many.");
                }

                var request = new CreateOneToManyRequest
                {
                    SolutionUniqueName = solution,
                    ReferencedEntity = from,
                    ReferencingEntity = to,
                    SchemaName = name,
                    LookupSchemaName = lookupName ?? "",
                    LookupDisplayName = lookupDisplayName ?? "",
                    CascadeConfiguration = cascade,
                    DryRun = dryRun
                };

                result = await authoringService.CreateOneToManyAsync(request, ct: cancellationToken);
            }

            if (globalOptions.IsJsonMode)
            {
                MetadataDryRunScope.Publisher.WriteSuccess(writer, dryRun, result);
            }
            else
            {
                if (dryRun)
                {
                    MetadataDryRunScope.Publisher.WriteDiagnostic();
                }
                else
                {
                    Console.Error.WriteLine($"Relationship '{result.SchemaName}' created successfully.");
                }

                if (result.CascadeSettings is { } settings)
                    Console.Error.WriteLine($"Cascade settings{(dryRun ? " (nothing sent)" : "")}: {string.Join(", ", settings.Select(s => $"{s.Setting} {s.After}"))}");

                foreach (var msg in result.ValidationMessages)
                {
                    Console.Error.WriteLine($"  [{msg.Rule}] {msg.Field}: {msg.Message}");
                }
            }

            return ExitCodes.Success;
        }
        catch (MetadataValidationException ex)
        {
            var error = StructuredError.Create(ex.ErrorCode, ex.Message);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: "creating relationship", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    internal static Command CreateUpdateCommand() => CreateUpdateCommand(null);

    /// <summary>
    /// A cascade option of the update command. It is text, parsed by <see cref="CascadeActionRules.TryParse"/> (a name
    /// valid for the action, nothing else), so no number or list of names reaches the service (#1919).
    /// </summary>
    private static Option<string?> CascadeOption(string action) => new($"--cascade-{action.ToLowerInvariant()}")
    {
        Description = $"New cascade behavior for {action.ToLowerInvariant()}: {CascadeActionRules.Describe(action)}. Not given: kept as it is"
    };

    /// <summary>A cascade option of the create command, parsed like <see cref="CascadeOption"/> (#1942).</summary>
    private static Option<string?> CreateCascadeOption(string action) => new($"--cascade-{action.ToLowerInvariant()}")
    {
        Description = $"Cascade behavior for {action.ToLowerInvariant()} (one-to-many only): {CascadeActionRules.Describe(action)}. Default: {CascadeActionRules.DefaultFor(action, "")}"
    };

    private static CascadeBehavior? ParseCascade(string action, string? text)
    {
        if (text == null)
            return null;
        return CascadeActionRules.TryParse(action, text, out var value)
            ? value
            : throw new MetadataValidationException(MetadataErrorCodes.InvalidConstraint,
                $"--cascade-{action.ToLowerInvariant()}: {CascadeActionRules.InvalidValueMessage(action)} Give one name. Nothing was changed.",
                $"CascadeConfiguration.{action}");
    }

    /// <summary>
    /// Parses the update command's cascade options. Text that does not name a value valid for its action is refused
    /// before anything is read, listing that action's values; so is a request with no cascade option.
    /// </summary>
    internal static CascadeConfigurationDto ParseCascadeOptions(
        string? delete, string? assign, string? merge, string? reparent, string? share, string? unshare)
    {
        var given = new (string Action, string? Text)[]
        {
            ("Delete", delete), ("Assign", assign), ("Merge", merge),
            ("Reparent", reparent), ("Share", share), ("Unshare", unshare)
        };
        if (given.All(g => g.Text == null))
            throw new MetadataValidationException(MetadataErrorCodes.MissingRequiredField,
                "Nothing to update: give at least one of --cascade-assign, --cascade-delete, --cascade-merge, --cascade-reparent, --cascade-share or --cascade-unshare.",
                "CascadeConfiguration");

        return new CascadeConfigurationDto
        {
            Delete = ParseCascade("Delete", delete),
            Assign = ParseCascade("Assign", assign),
            Merge = ParseCascade("Merge", merge),
            Reparent = ParseCascade("Reparent", reparent),
            Share = ParseCascade("Share", share),
            Unshare = ParseCascade("Unshare", unshare)
        };
    }

    internal static Command CreateUpdateCommand(Func<CancellationToken, Task<ServiceProvider>>? serviceProviderFactory)
    {
        var solutionOption = new Option<string>("--solution", "-s")
        {
            Description = "Solution unique name containing the relationship",
            Required = true
        };

        var nameOption = new Option<string>("--name")
        {
            Description = "Schema name of the relationship to update",
            Required = true
        };

        var cascadeDeleteOption = CascadeOption("Delete");

        var cascadeAssignOption = CascadeOption("Assign");

        var cascadeMergeOption = CascadeOption("Merge");

        var cascadeReparentOption = CascadeOption("Reparent");

        var cascadeShareOption = CascadeOption("Share");

        var cascadeUnshareOption = CascadeOption("Unshare");

        var dryRunOption = new Option<bool>("--dry-run")
        {
            Description = MetadataDryRunScope.CurrentSettingsHelp,
            DefaultValueFactory = _ => false
        };

        var command = new Command("update", "Update an existing one-to-many relationship. Only the cascade settings given change; the others keep their current values. The relationship is read and then written back whole: a change someone else makes in between is overwritten (last writer wins).")
        {
            solutionOption,
            nameOption,
            cascadeDeleteOption,
            cascadeAssignOption,
            cascadeMergeOption,
            cascadeReparentOption,
            cascadeShareOption,
            cascadeUnshareOption,
            dryRunOption,
            MetadataCommandGroup.ProfileOption,
            EnvironmentConfirmation.Option,
            MetadataCommandGroup.EnvironmentOption
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var solution = parseResult.GetValue(solutionOption)!;
            var name = parseResult.GetValue(nameOption)!;
            var cascadeDelete = parseResult.GetValue(cascadeDeleteOption);
            var cascadeAssign = parseResult.GetValue(cascadeAssignOption);
            var cascadeMerge = parseResult.GetValue(cascadeMergeOption);
            var cascadeReparent = parseResult.GetValue(cascadeReparentOption);
            var cascadeShare = parseResult.GetValue(cascadeShareOption);
            var cascadeUnshare = parseResult.GetValue(cascadeUnshareOption);
            var dryRun = parseResult.GetValue(dryRunOption);
            var profile = parseResult.GetValue(MetadataCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(MetadataCommandGroup.EnvironmentOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteUpdateAsync(
                solution, name,
                cascadeDelete, cascadeAssign, cascadeMerge,
                cascadeReparent, cascadeShare, cascadeUnshare,
                dryRun, profile, environment, globalOptions, cancellationToken, serviceProviderFactory);
        });

        return command;
    }

    /// <summary>
    /// Microsoft documents that changing Reparent or Share to Cascade None starts the inherited access rights cleanup
    /// system job, which removes access that users had only through this cascading.
    /// </summary>
    internal static string InheritedAccessNotice(bool dryRun) =>
        (dryRun ? "If this is applied: " : "") + CascadeActionRules.InheritedAccessCleanupNotice;

    private static async Task<int> ExecuteUpdateAsync(
        string solution,
        string name,
        string? cascadeDelete,
        string? cascadeAssign,
        string? cascadeMerge,
        string? cascadeReparent,
        string? cascadeShare,
        string? cascadeUnshare,
        bool dryRun,
        string? profile,
        string? environment,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<ServiceProvider>>? serviceProviderFactory = null)
    {
        var writer = ServiceFactory.CreateOutputWriter(globalOptions);

        try
        {
            // Parsed before any connection or read: a value that names nothing valid is refused here.
            var cascade = ParseCascadeOptions(cascadeDelete, cascadeAssign, cascadeMerge, cascadeReparent, cascadeShare, cascadeUnshare);

            await using var serviceProvider = serviceProviderFactory is null
                ? await ProfileServiceFactory.CreateFromProfilesAsync(
                profile, environment,
                globalOptions.Verbose, globalOptions.Debug,
                ProfileServiceFactory.DefaultDeviceCodeCallback,
                cancellationToken)
                : await serviceProviderFactory(cancellationToken);
            if (!dryRun)
                await EnvironmentConfirmation.EnsureAsync(serviceProvider, "metadata.relationship.update", globalOptions, cancellationToken);

            var authoringService = serviceProvider.GetRequiredService<IMetadataAuthoringService>();

            if (!globalOptions.IsJsonMode)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
                Console.Error.WriteLine(dryRun ? "Validating relationship update..." : $"Updating relationship '{name}'...");
            }

            var request = new UpdateRelationshipRequest
            {
                SolutionUniqueName = solution,
                SchemaName = name,
                CascadeConfiguration = cascade,
                DryRun = dryRun
            };

            var result = await authoringService.UpdateRelationshipAsync(request, ct: cancellationToken);

            // Relationships span two entities; the request DTO doesn't carry them, so suggest publish --all.
            const string publishHint = "ppds publish --all";

            if (globalOptions.IsJsonMode)
            {
                MetadataDryRunScope.CurrentSettings.WriteSuccess(writer, dryRun, new
                {
                    name = result.SchemaName,
                    updated = result.WasSent,
                    dryRun,
                    nothingToChange = !result.HasChanges,
                    requiresPublish = result.WasSent,
                    publishHint = result.WasSent ? publishHint : null,
                    removesInheritedAccess = result.RemovesInheritedAccess,
                    cascadeSettings = result.CascadeSettings.Select(s => new
                    {
                        setting = s.Setting,
                        before = s.Before.ToString(),
                        after = s.After.ToString(),
                        requested = s.Requested,
                        changed = s.Changed
                    }).ToList()
                });
            }
            else
            {
                Console.Error.WriteLine(dryRun ? "Cascade settings (before -> after, nothing sent):" : "Cascade settings (before -> after):");
                foreach (var setting in result.CascadeSettings)
                    Console.Error.WriteLine($"  {setting.Setting,-9} {setting.Before} -> {setting.After}{(setting.Changed ? "" : " (unchanged)")}");
                if (result.RemovesInheritedAccess)
                    Console.Error.WriteLine(InheritedAccessNotice(dryRun));
                if (dryRun)
                    MetadataDryRunScope.CurrentSettings.WriteDiagnostic();
                else if (!result.WasSent)
                    Console.Error.WriteLine($"Relationship '{result.SchemaName}' already has every value given; nothing was sent.");
                else
                    Console.Error.WriteLine($"Relationship '{result.SchemaName}' updated. Run '{publishHint}' to publish changes.");
            }

            return ExitCodes.Success;
        }
        catch (MetadataValidationException ex)
        {
            var error = StructuredError.Create(ex.ErrorCode, ex.Message);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: "updating relationship", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    internal static Command CreateDeleteCommand() => CreateDeleteCommand(null);

    internal static Command CreateDeleteCommand(Func<CancellationToken, Task<ServiceProvider>>? serviceProviderFactory)
    {
        var solutionOption = new Option<string>("--solution", "-s")
        {
            Description = "Solution unique name containing the relationship",
            Required = true
        };

        var nameOption = new Option<string>("--name")
        {
            Description = "Schema name of the relationship to delete",
            Required = true
        };

        var forceOption = new Option<bool>("--force")
        {
            Description = "Skip confirmation prompt",
            DefaultValueFactory = _ => false
        };

        var dryRunOption = new Option<bool>("--dry-run")
        {
            Description = MetadataDeletePreview.DependenciesHelp,
            DefaultValueFactory = _ => false
        };

        var command = new Command("delete", "Delete a Dataverse relationship")
        {
            solutionOption,
            nameOption,
            forceOption,
            dryRunOption,
            MetadataCommandGroup.ProfileOption,
            EnvironmentConfirmation.Option,
            MetadataCommandGroup.EnvironmentOption
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var solution = parseResult.GetValue(solutionOption)!;
            var name = parseResult.GetValue(nameOption)!;
            var force = parseResult.GetValue(forceOption);
            var dryRun = parseResult.GetValue(dryRunOption);
            var profile = parseResult.GetValue(MetadataCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(MetadataCommandGroup.EnvironmentOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteDeleteAsync(
                solution, name, force, dryRun,
                profile, environment, globalOptions, cancellationToken, serviceProviderFactory);
        });

        return command;
    }

    private static async Task<int> ExecuteDeleteAsync(
        string solution,
        string name,
        bool force,
        bool dryRun,
        string? profile,
        string? environment,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<ServiceProvider>>? serviceProviderFactory = null)
    {
        var writer = ServiceFactory.CreateOutputWriter(globalOptions);

        try
        {
            await using var serviceProvider = serviceProviderFactory is null
                ? await ProfileServiceFactory.CreateFromProfilesAsync(
                profile, environment,
                globalOptions.Verbose, globalOptions.Debug,
                ProfileServiceFactory.DefaultDeviceCodeCallback,
                cancellationToken)
                : await serviceProviderFactory(cancellationToken);
            if (!dryRun)
                await EnvironmentConfirmation.EnsureAsync(serviceProvider, "metadata.relationship.delete", globalOptions, cancellationToken);

            var authoringService = serviceProvider.GetRequiredService<IMetadataAuthoringService>();

            if (!globalOptions.IsJsonMode)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
            }

            var preview = await MetadataDeletePreview.InspectDependenciesAsync(authoringService,
                new MetadataDeleteTarget(MetadataDeleteKind.Relationship, solution, Name: name), cancellationToken);
            if (dryRun || !preview.IsClear)
                return MetadataDeletePreview.WriteDependencies(writer, new { name, dryRun, preview }, preview);

            // Confirmation prompt
            if (!force)
            {
                if (!Console.IsInputRedirected)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.Error.WriteLine($"WARNING: This will permanently delete relationship '{name}'.");
                    Console.ResetColor();
                    Console.Error.WriteLine();

                    var expectedConfirmation = $"DELETE RELATIONSHIP {name}";
                    Console.Error.Write($"Type '{expectedConfirmation}' to confirm, or Ctrl+C to cancel: ");
                    var confirmation = Console.ReadLine();

                    if (confirmation != expectedConfirmation)
                    {
                        Console.Error.WriteLine("Cancelled.");
                        return ExitCodes.Success;
                    }

                    Console.Error.WriteLine();
                }
                else
                {
                    writer.WriteError(StructuredError.Create(
                        ErrorCodes.Operation.ConfirmationRequired,
                        "Use --force to skip confirmation in non-interactive mode"));
                    return ExitCodes.ConfirmationRequired;
                }
            }

            if (!globalOptions.IsJsonMode)
            {
                Console.Error.WriteLine($"Deleting relationship '{name}'...");
            }

            var deleteRequest = new DeleteRelationshipRequest
            {
                SolutionUniqueName = solution,
                SchemaName = name,
                DryRun = false
            };

            await authoringService.DeleteRelationshipAsync(deleteRequest, ct: cancellationToken);

            if (globalOptions.IsJsonMode)
            {
                writer.WriteSuccess(new { name, deleted = true });
            }
            else
            {
                Console.Error.WriteLine($"Relationship '{name}' deleted successfully.");
            }

            return ExitCodes.Success;
        }
        catch (MetadataValidationException ex)
        {
            var error = StructuredError.Create(ex.ErrorCode, ex.Message);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: "deleting relationship", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }
}
