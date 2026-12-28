using System.CommandLine;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.InputRules;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Plugins.Models;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Services;
using PPDS.Cli.Services.Plugins;
using PPDS.Dataverse.Generated;

namespace PPDS.Cli.Commands.Plugins;

/// <summary>
/// Register plugin components imperatively without a configuration file.
/// </summary>
public static class RegisterCommand
{
    /// <summary>
    /// Creates the 'register' command with all subcommands.
    /// </summary>
    public static Command Create()
    {
        var command = new Command("register", "Register plugin components: assembly, package, type, step, image");

        command.Subcommands.Add(CreateAssemblyCommand());
        command.Subcommands.Add(CreatePackageCommand());
        command.Subcommands.Add(CreateTypeCommand());
        command.Subcommands.Add(CreateStepCommand());
        command.Subcommands.Add(CreateImageCommand());

        return command;
    }

    #region Assembly Subcommand

    private static Command CreateAssemblyCommand()
    {
        var pathArgument = new Argument<FileInfo>("path")
        {
            Description = "Path to the plugin assembly DLL file"
        }.AcceptExistingOnly();

        var command = new Command("assembly", "Register a plugin assembly (DLL)")
        {
            pathArgument,
            PluginsCommandGroup.ProfileOption,
            EnvironmentConfirmation.Option,
            PluginsCommandGroup.EnvironmentOption,
            PluginsCommandGroup.SolutionOption
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var path = parseResult.GetValue(pathArgument)!;
            var profile = parseResult.GetValue(PluginsCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(PluginsCommandGroup.EnvironmentOption);
            var solution = parseResult.GetValue(PluginsCommandGroup.SolutionOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteAssemblyAsync(path, profile, environment, solution, globalOptions, cancellationToken);
        });

        return command;
    }

    private static void WritePluginTypes(
        string assemblyName,
        (IReadOnlyList<string> PluginTypeNames, IReadOnlyList<string> Unclassified)? found,
        IReadOnlyList<string>? notRegistered,
        int registered)
    {
        if (found is not { } file || notRegistered is null)
        {
            Console.Error.WriteLine($"  Plugin types registered: {registered}");
            return;
        }

        Console.Error.WriteLine($"  Plugin types in the file: {file.PluginTypeNames.Count}, registered: {registered}");
        if (file.Unclassified.Count > 0)
        {
            Console.Error.WriteLine("  Not known whether they are plugin types, because the assembly of their base class is not next to the file: " +
                string.Join(", ", file.Unclassified));
        }

        if (notRegistered.Count > 0)
        {
            Console.Error.WriteLine($"  Not registered: {string.Join(", ", notRegistered)}");
            Console.Error.WriteLine($"  To register one: ppds plugins register type \"{assemblyName}\" --typename {notRegistered[0]}");
            Console.Error.WriteLine("  To register them with their steps: ppds plugins deploy");
        }
    }

    internal static async Task<int> ExecuteAssemblyAsync(
        FileInfo assemblyFile,
        string? profile,
        string? environment,
        string? solution,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<ServiceProvider>>? serviceProviderFactory = null,
        IOutputWriter? outputWriter = null)
    {
        var writer = outputWriter ?? ServiceFactory.CreateOutputWriter(globalOptions);

        try
        {
            var assemblyName = Path.GetFileNameWithoutExtension(assemblyFile.Name);
            var assemblyBytes = await File.ReadAllBytesAsync(assemblyFile.FullName, cancellationToken);

            await using var serviceProvider = serviceProviderFactory is not null
                ? await serviceProviderFactory(cancellationToken)
                : await ProfileServiceFactory.CreateFromProfilesAsync(
                profile,
                environment,
                globalOptions.Verbose,
                globalOptions.Debug,
                ProfileServiceFactory.DefaultDeviceCodeCallback,
                cancellationToken);
            await EnvironmentConfirmation.EnsureAsync(serviceProvider, "plugins.register.assembly", globalOptions, cancellationToken);

            var registrationService = serviceProvider.GetRequiredService<IPluginRegistrationService>();

            if (!globalOptions.IsJsonMode)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
                Console.Error.WriteLine($"Registering assembly: {assemblyName}");
            }

            var assemblyId = await registrationService.UpsertAssemblyAsync(assemblyName, assemblyBytes, solution, cancellationToken);

            // The upload registers no types: 'register type' and 'deploy' do.
            var registered = await registrationService.ListTypesForAssemblyAsync(assemblyId, cancellationToken);
            var found = PluginRegistrationService.FindPluginTypeNames(assemblyFile.FullName, out var unreadable);
            if (found is null)
                Console.Error.WriteLine($"Warning: The plug-in classes in the file could not be read. {unreadable}".TrimEnd());
            var notRegistered = found?.PluginTypeNames.Except(registered.Select(type => type.TypeName), StringComparer.Ordinal).ToList();

            var result = new RegisterAssemblyResult
            {
                Success = true,
                Operation = "register-assembly",
                Id = assemblyId,
                Name = assemblyName,
                PluginTypesDiscovered = found?.PluginTypeNames.Count ?? registered.Count,
                PluginTypesRegistered = registered.Count,
                PluginTypesNotRegistered = notRegistered,
                UnclassifiedTypes = found is { Unclassified.Count: > 0 } ? found.Value.Unclassified : null,
                Solution = solution
            };

            if (globalOptions.IsJsonMode)
            {
                writer.WriteSuccess(result);
            }
            else
            {
                Console.Error.WriteLine($"  Assembly registered: {assemblyId}");
                WritePluginTypes(assemblyName, found, notRegistered, registered.Count);
                if (!string.IsNullOrEmpty(solution))
                    Console.Error.WriteLine($"  Solution: {solution}");
            }

            return ExitCodes.Success;
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: "registering assembly", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    #endregion

    #region Package Subcommand

    private static Command CreatePackageCommand()
    {
        var pathArgument = new Argument<FileInfo>("path")
        {
            Description = "Path to the plugin package (.nupkg) file"
        }.AcceptExistingOnly();

        var command = new Command("package", "Register a plugin package (NuGet)")
        {
            pathArgument,
            PluginsCommandGroup.ProfileOption,
            EnvironmentConfirmation.Option,
            PluginsCommandGroup.EnvironmentOption,
            PluginsCommandGroup.SolutionOption
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var path = parseResult.GetValue(pathArgument)!;
            var profile = parseResult.GetValue(PluginsCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(PluginsCommandGroup.EnvironmentOption);
            var solution = parseResult.GetValue(PluginsCommandGroup.SolutionOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecutePackageAsync(path, profile, environment, solution, globalOptions, cancellationToken);
        });

        return command;
    }

    private static async Task<int> ExecutePackageAsync(
        FileInfo packageFile,
        string? profile,
        string? environment,
        string? solution,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken)
    {
        var writer = ServiceFactory.CreateOutputWriter(globalOptions);

        try
        {
            var packageBytes = await File.ReadAllBytesAsync(packageFile.FullName, cancellationToken);
            var packageName = PluginPackageMetadataReader.Read(packageBytes).Id;

            await using var serviceProvider = await ProfileServiceFactory.CreateFromProfilesAsync(
                profile,
                environment,
                globalOptions.Verbose,
                globalOptions.Debug,
                ProfileServiceFactory.DefaultDeviceCodeCallback,
                cancellationToken);
            await EnvironmentConfirmation.EnsureAsync(serviceProvider, "plugins.register.package", globalOptions, cancellationToken);

            var registrationService = serviceProvider.GetRequiredService<IPluginRegistrationService>();

            if (!globalOptions.IsJsonMode)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
                Console.Error.WriteLine($"Registering package: {packageName}");
            }

            var packageId = await registrationService.UpsertPackageAsync(packageName, packageBytes, solution, cancellationToken);

            // Count discovered types
            var types = await registrationService.ListTypesForPackageAsync(packageId, cancellationToken);

            var result = new RegisterPackageResult
            {
                Success = true,
                Operation = "register-package",
                Id = packageId,
                Name = packageName,
                PluginTypesDiscovered = types.Count,
                Solution = solution
            };

            if (globalOptions.IsJsonMode)
            {
                writer.WriteSuccess(result);
            }
            else
            {
                Console.Error.WriteLine($"  Package registered: {packageId}");
                Console.Error.WriteLine($"  Plugin types discovered: {types.Count}");
                if (!string.IsNullOrEmpty(solution))
                    Console.Error.WriteLine($"  Solution: {solution}");
            }

            return ExitCodes.Success;
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: "registering package", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    #endregion

    #region Type Subcommand

    private static Command CreateTypeCommand()
    {
        var assemblyArgument = RecordIdValues.IdOrName(new Argument<string>("assembly")
        {
            Description = "Assembly name or GUID containing the plugin type"
        });

        var typenameOption = new Option<string>("--typename")
        {
            Description = "Fully qualified type name (namespace.classname)",
            Required = true
        };

        var command = new Command("type", "Register a plugin type within an assembly")
        {
            assemblyArgument,
            typenameOption,
            PluginsCommandGroup.ProfileOption,
            EnvironmentConfirmation.Option,
            PluginsCommandGroup.EnvironmentOption
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var assembly = parseResult.GetValue(assemblyArgument)!;
            var typename = parseResult.GetValue(typenameOption)!;
            var profile = parseResult.GetValue(PluginsCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(PluginsCommandGroup.EnvironmentOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteTypeAsync(assembly, typename, profile, environment, globalOptions, cancellationToken);
        });

        return command;
    }

    internal static async Task<int> ExecuteTypeAsync(
        string assemblyName,
        string typeName,
        string? profile,
        string? environment,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<ServiceProvider>>? serviceProviderFactory = null,
        IOutputWriter? outputWriter = null)
    {
        var writer = outputWriter ?? ServiceFactory.CreateOutputWriter(globalOptions);

        try
        {
            await using var serviceProvider = serviceProviderFactory is not null
                ? await serviceProviderFactory(cancellationToken)
                : await ProfileServiceFactory.CreateFromProfilesAsync(
                profile,
                environment,
                globalOptions.Verbose,
                globalOptions.Debug,
                ProfileServiceFactory.DefaultDeviceCodeCallback,
                cancellationToken);
            await EnvironmentConfirmation.EnsureAsync(serviceProvider, "plugins.register.type", globalOptions, cancellationToken);

            var registrationService = serviceProvider.GetRequiredService<IPluginRegistrationService>();

            if (!globalOptions.IsJsonMode)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
                Console.Error.WriteLine($"Registering type: {typeName}");
            }

            // Find the assembly by id, or by a name that matches exactly one assembly (GH #2018).
            var assembly = RecordIdText.TryParse(assemblyName, out var assemblyId)
                ? await registrationService.GetAssemblyByIdAsync(assemblyId, cancellationToken)
                : await registrationService.GetAssemblyByNameAsync(assemblyName, cancellationToken);
            if (assembly == null)
            {
                writer.WriteError(new StructuredError(
                    ErrorCodes.Operation.NotFound,
                    $"Assembly not found: {assemblyName}",
                    Target: assemblyName));
                return ExitCodes.NotFoundError;
            }

            var typeId = await registrationService.UpsertPluginTypeAsync(assembly.Id, typeName, cancellationToken);

            var result = new RegisterTypeResult
            {
                Success = true,
                Operation = "register-type",
                Id = typeId,
                TypeName = typeName,
                AssemblyName = assemblyName
            };

            if (globalOptions.IsJsonMode)
            {
                writer.WriteSuccess(result);
            }
            else
            {
                Console.Error.WriteLine($"  Type registered: {typeId}");
                Console.Error.WriteLine($"  Assembly: {assemblyName}");
            }

            return ExitCodes.Success;
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: "registering type", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    #endregion

    #region Step Subcommand

    private static Command CreateStepCommand()
    {
        var typeArgument = RecordIdValues.IdOrName(new Argument<string>("type")
        {
            Description = "Plugin type name (fully qualified) or GUID, or a service endpoint name or GUID for a serviceEndpoint handler"
        });

        var messageOption = new Option<string>("--message")
        {
            Description = "SDK message name (Create, Update, Delete, etc.)",
            Required = true
        };

        var entityOption = new Option<string>("--entity")
        {
            Description = "Primary entity logical name",
            Required = true
        };

        var stageOption = new Option<string>("--stage")
        {
            Description = "Pipeline stage: PreValidation, PreOperation, or PostOperation",
            Required = true
        };

        var modeOption = new Option<string>("--mode")
        {
            Description = "Execution mode: Sync or Async",
            DefaultValueFactory = _ => "Sync"
        };

        var rankOption = new Option<int>("--rank")
        {
            Description = "Execution order (1-999999)",
            DefaultValueFactory = _ => 1
        };

        var filteringAttributesOption = new Option<string?>("--filtering-attributes")
        {
            Description = "Comma-separated list of attributes that trigger this step (for " +
                PluginRegistrationNormalizer.FilterableMessageList + ")"
        };

        var nameOption = new Option<string?>("--name")
        {
            Description = "Step display name (auto-generated if not specified). If the plug-in type already has a step with that name, the command stops without writing"
        };

        var secureConfigOption = new Option<string?>("--secure-config")
        {
            Description = "Secure configuration string (write-only, not stored in source control)"
        };

        var eventHandlerTypeOption = new Option<string>("--event-handler-type")
        {
            Description = "Event handler type: pluginType or serviceEndpoint",
            DefaultValueFactory = _ => "pluginType"
        };

        var command = new Command("step", "Register a processing step for a plugin type")
        {
            typeArgument,
            messageOption,
            entityOption,
            stageOption,
            modeOption,
            rankOption,
            filteringAttributesOption,
            nameOption,
            secureConfigOption,
            eventHandlerTypeOption,
            PluginsCommandGroup.ProfileOption,
            EnvironmentConfirmation.Option,
            PluginsCommandGroup.EnvironmentOption,
            PluginsCommandGroup.SolutionOption
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var typeName = parseResult.GetValue(typeArgument)!;
            var message = parseResult.GetValue(messageOption)!;
            var entity = parseResult.GetValue(entityOption)!;
            var stage = parseResult.GetValue(stageOption)!;
            var mode = parseResult.GetValue(modeOption)!;
            var rank = parseResult.GetValue(rankOption);
            var filteringAttributes = parseResult.GetValue(filteringAttributesOption);
            var name = parseResult.GetValue(nameOption);
            var secureConfig = parseResult.GetValue(secureConfigOption);
            var eventHandlerType = parseResult.GetValue(eventHandlerTypeOption)!;
            var profile = parseResult.GetValue(PluginsCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(PluginsCommandGroup.EnvironmentOption);
            var solution = parseResult.GetValue(PluginsCommandGroup.SolutionOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteStepAsync(typeName, message, entity, stage, mode, rank, filteringAttributes, name, secureConfig, eventHandlerType, profile, environment, solution, globalOptions, cancellationToken);
        });

        return command;
    }

    internal static async Task<int> ExecuteStepAsync(
        string typeName,
        string message,
        string entity,
        string stage,
        string mode,
        int rank,
        string? filteringAttributes,
        string? name,
        string? secureConfig,
        string eventHandlerType,
        string? profile,
        string? environment,
        string? solution,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<ServiceProvider>>? serviceProviderFactory = null,
        IOutputWriter? outputWriter = null)
    {
        var writer = outputWriter ?? ServiceFactory.CreateOutputWriter(globalOptions);

        try
        {
            var isEndpoint = string.Equals(eventHandlerType, "serviceEndpoint", StringComparison.OrdinalIgnoreCase);
            if (!isEndpoint && !string.Equals(eventHandlerType, "pluginType", StringComparison.OrdinalIgnoreCase))
            {
                writer.WriteError(new StructuredError(
                    ErrorCodes.Validation.InvalidValue,
                    $"Unknown event handler type '{eventHandlerType}'. Use pluginType or serviceEndpoint.",
                    Target: "--event-handler-type"));
                return ExitCodes.InvalidArguments;
            }

            // Normalize mode
            var normalizedMode = mode.ToLowerInvariant() switch
            {
                "sync" => "Synchronous",
                "async" => "Asynchronous",
                _ => mode
            };

            // Auto-generate step name if not specified
            var nameIsGenerated = string.IsNullOrWhiteSpace(name);
            var stepName = nameIsGenerated ? $"{typeName}: {message} of {entity}" : name!;

            await using var serviceProvider = serviceProviderFactory is not null
                ? await serviceProviderFactory(cancellationToken)
                : await ProfileServiceFactory.CreateFromProfilesAsync(
                profile,
                environment,
                globalOptions.Verbose,
                globalOptions.Debug,
                ProfileServiceFactory.DefaultDeviceCodeCallback,
                cancellationToken);
            await EnvironmentConfirmation.EnsureAsync(serviceProvider, "plugins.register.step", globalOptions, cancellationToken);

            var registrationService = serviceProvider.GetRequiredService<IPluginRegistrationService>();

            if (!globalOptions.IsJsonMode)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
                Console.Error.WriteLine($"Registering step: {stepName}");
            }

            var isId = RecordIdText.TryParse(typeName, out var id);
            Guid? handlerId;
            string? handlerName;
            if (isEndpoint)
            {
                var endpoints = serviceProvider.GetRequiredService<IServiceEndpointService>();
                var endpoint = isId
                    ? await endpoints.GetByIdAsync(id, cancellationToken)
                    : await endpoints.GetByNameAsync(typeName, cancellationToken);
                handlerId = endpoint?.Id;
                handlerName = endpoint?.Name;
            }
            else
            {
                var pluginType = await registrationService.GetPluginTypeByNameOrIdAsync(typeName, cancellationToken);
                handlerId = pluginType?.Id;
                handlerName = pluginType?.TypeName;
            }
            if (handlerId is null)
            {
                writer.WriteError(new StructuredError(
                    ErrorCodes.Operation.NotFound,
                    $"{(isEndpoint ? "Service endpoint" : "Plugin type")} not found: {typeName}",
                    Target: typeName));
                return ExitCodes.NotFoundError;
            }

            if (nameIsGenerated && isId)
                stepName = $"{handlerName}: {message} of {entity}";

            // Get message ID
            var messageId = await registrationService.GetSdkMessageIdAsync(message, cancellationToken);
            if (messageId == null)
            {
                writer.WriteError(new StructuredError(
                    ErrorCodes.Operation.NotFound,
                    $"SDK message not found: {message}",
                    Target: message));
                return ExitCodes.NotFoundError;
            }

            // Get message filter ID
            var filterId = await registrationService.GetSdkMessageFilterIdAsync(messageId.Value, entity, null, cancellationToken);

            // A specified entity with no SDK message filter is a configuration error (typo, or
            // unsupported message/entity combo) — registering anyway would silently create a GLOBAL
            // step that fires on every occurrence of the message (#1332). Only an intentionally
            // global step (--entity none) may proceed with a null filter.
            if (filterId == null && PluginStepIdentity.IsEntitySpecified(entity))
            {
                writer.WriteError(new StructuredError(
                    ErrorCodes.Plugin.MessageFilterNotFound,
                    PluginRegistrationService.DescribeMissingMessageFilter(message, entity),
                    Target: entity));
                return ExitCodes.NotFoundError;
            }

            // Build step config
            var stepConfig = new PluginStepConfig
            {
                Name = stepName,
                Message = message,
                Entity = entity,
                Stage = stage,
                FilteringAttributes = filteringAttributes,
                SecureConfiguration = secureConfig
            };

            stepConfig.Mode = normalizedMode;
            stepConfig.ExecutionOrder = rank;
            stepConfig.PreserveLegacyPlaceholders();
            var stepId = await registrationService.UpsertStepAsync(handlerId.Value, eventHandlerType, stepConfig, messageId.Value, filterId, solution, cancellationToken: cancellationToken);

            var result = new RegisterStepResult
            {
                Success = true,
                Operation = "register-step",
                Id = stepId,
                Name = stepName,
                TypeName = typeName,
                Message = message,
                Entity = entity,
                Stage = stage,
                Mode = normalizedMode,
                Rank = rank,
                Solution = solution
            };

            if (globalOptions.IsJsonMode)
            {
                writer.WriteSuccess(result);
            }
            else
            {
                Console.Error.WriteLine($"  Step registered: {stepId}");
                Console.Error.WriteLine($"  Message: {message}, Entity: {entity}, Stage: {stage}");
                if (!string.IsNullOrEmpty(solution))
                    Console.Error.WriteLine($"  Solution: {solution}");
            }

            return ExitCodes.Success;
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: "registering step", debug: globalOptions.Debug);
            // Registering again is refused, so the first error has to say that the step is there.
            var created = PluginMutationJournal.Read(ex).FirstOrDefault(o => o is
                { Entity: SdkMessageProcessingStep.EntityLogicalName, Operation: "create", Outcome: "acknowledged" });
            if (created is not null)
                error = error with { Message = $"{error.Message} The step itself was created ({created.RecordId})." };
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    #endregion

    #region Image Subcommand

    private static Command CreateImageCommand()
    {
        var stepArgument = RecordIdValues.IdOrName(new Argument<string>("step")
        {
            Description = "Step name or GUID to attach the image to"
        });

        var nameOption = new Option<string>("--name")
        {
            Description = "Image name. If the step already has an image with that name, the command stops without writing",
            Required = true
        };

        var typeOption = new Option<string>("--type")
        {
            Description = "Image type: pre, post, or both",
            Required = true
        };

        var attributesOption = new Option<string?>("--attributes")
        {
            Description = "Comma-separated list of attributes to include (all if not specified)"
        };

        var command = new Command("image", "Register an image for a processing step")
        {
            stepArgument,
            nameOption,
            typeOption,
            attributesOption,
            PluginsCommandGroup.ProfileOption,
            EnvironmentConfirmation.Option,
            PluginsCommandGroup.EnvironmentOption
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var stepName = parseResult.GetValue(stepArgument)!;
            var name = parseResult.GetValue(nameOption)!;
            var type = parseResult.GetValue(typeOption)!;
            var attributes = parseResult.GetValue(attributesOption);
            var profile = parseResult.GetValue(PluginsCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(PluginsCommandGroup.EnvironmentOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteImageAsync(stepName, name, type, attributes, profile, environment, globalOptions, cancellationToken);
        });

        return command;
    }

    /// <summary>The configuration's name for an image type given as pre, post or both; anything else is returned as it is.</summary>
    internal static string? NormalizeImageType(string? imageType) => imageType?.ToLowerInvariant() switch
    {
        "pre" => "PreImage",
        "post" => "PostImage",
        "both" => "Both",
        _ => imageType
    };

    internal static async Task<int> ExecuteImageAsync(
        string stepName,
        string imageName,
        string imageType,
        string? attributes,
        string? profile,
        string? environment,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<ServiceProvider>>? serviceProviderFactory = null,
        IOutputWriter? outputWriter = null)
    {
        var writer = outputWriter ?? ServiceFactory.CreateOutputWriter(globalOptions);

        try
        {
            // Normalize image type
            var normalizedImageType = NormalizeImageType(imageType)!;

            await using var serviceProvider = serviceProviderFactory is not null
                ? await serviceProviderFactory(cancellationToken)
                : await ProfileServiceFactory.CreateFromProfilesAsync(
                profile,
                environment,
                globalOptions.Verbose,
                globalOptions.Debug,
                ProfileServiceFactory.DefaultDeviceCodeCallback,
                cancellationToken);
            await EnvironmentConfirmation.EnsureAsync(serviceProvider, "plugins.register.image", globalOptions, cancellationToken);

            var registrationService = serviceProvider.GetRequiredService<IPluginRegistrationService>();

            if (!globalOptions.IsJsonMode)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
                Console.Error.WriteLine($"Registering image: {imageName} on step: {stepName}");
            }

            // Find the step by id, or by a name that matches exactly one step (GH #1714).
            var step = await registrationService.GetStepByNameOrIdAsync(stepName, cancellationToken);
            if (step == null)
            {
                writer.WriteError(new StructuredError(
                    ErrorCodes.Operation.NotFound,
                    $"Processing step not found: {stepName}",
                    Target: stepName));
                return ExitCodes.NotFoundError;
            }

            // Build image config
            var imageConfig = new PluginImageConfig
            {
                Name = imageName,
                ImageType = normalizedImageType,
                Attributes = attributes
            };

            imageConfig.PreserveLegacyPlaceholders();
            var imageId = await registrationService.UpsertImageAsync(step.Id, imageConfig, step.Message, createOnly: true, cancellationToken);

            var result = new RegisterImageResult
            {
                Success = true,
                Operation = "register-image",
                Id = imageId,
                Name = imageName,
                ImageType = normalizedImageType,
                StepName = step.Name,
                Attributes = attributes
            };

            if (globalOptions.IsJsonMode)
            {
                writer.WriteSuccess(result);
            }
            else
            {
                Console.Error.WriteLine($"  Image registered: {imageId}");
                Console.Error.WriteLine($"  Type: {normalizedImageType}");
                if (!string.IsNullOrEmpty(attributes))
                    Console.Error.WriteLine($"  Attributes: {attributes}");
            }

            return ExitCodes.Success;
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: "registering image", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    #endregion

    #region Result Models

    private sealed class RegisterAssemblyResult
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("operation")]
        public string Operation { get; set; } = string.Empty;

        [JsonPropertyName("id")]
        public Guid Id { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        /// <summary>The plug-in classes in the file, or the registered ones when the file's classes cannot be read.</summary>
        [JsonPropertyName("pluginTypesDiscovered")]
        public int PluginTypesDiscovered { get; set; }

        [JsonPropertyName("pluginTypesRegistered")]
        public int PluginTypesRegistered { get; set; }

        [JsonPropertyName("pluginTypesNotRegistered")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string>? PluginTypesNotRegistered { get; set; }

        /// <summary>Classes whose base class is in an assembly that was not found, so that they may be plug-ins.</summary>
        [JsonPropertyName("unclassifiedTypes")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string>? UnclassifiedTypes { get; set; }

        [JsonPropertyName("solution")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Solution { get; set; }
    }

    private sealed class RegisterPackageResult
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("operation")]
        public string Operation { get; set; } = string.Empty;

        [JsonPropertyName("id")]
        public Guid Id { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("pluginTypesDiscovered")]
        public int PluginTypesDiscovered { get; set; }

        [JsonPropertyName("solution")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Solution { get; set; }
    }

    private sealed class RegisterTypeResult
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("operation")]
        public string Operation { get; set; } = string.Empty;

        [JsonPropertyName("id")]
        public Guid Id { get; set; }

        [JsonPropertyName("typeName")]
        public string TypeName { get; set; } = string.Empty;

        [JsonPropertyName("assemblyName")]
        public string AssemblyName { get; set; } = string.Empty;
    }

    private sealed class RegisterStepResult
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("operation")]
        public string Operation { get; set; } = string.Empty;

        [JsonPropertyName("id")]
        public Guid Id { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("typeName")]
        public string TypeName { get; set; } = string.Empty;

        [JsonPropertyName("message")]
        public string Message { get; set; } = string.Empty;

        [JsonPropertyName("entity")]
        public string Entity { get; set; } = string.Empty;

        [JsonPropertyName("stage")]
        public string Stage { get; set; } = string.Empty;

        [JsonPropertyName("mode")]
        public string Mode { get; set; } = string.Empty;

        [JsonPropertyName("rank")]
        public int Rank { get; set; }

        [JsonPropertyName("solution")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Solution { get; set; }
    }

    private sealed class RegisterImageResult
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("operation")]
        public string Operation { get; set; } = string.Empty;

        [JsonPropertyName("id")]
        public Guid Id { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("imageType")]
        public string ImageType { get; set; } = string.Empty;

        [JsonPropertyName("stepName")]
        public string StepName { get; set; } = string.Empty;

        [JsonPropertyName("attributes")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Attributes { get; set; }
    }

    #endregion
}
