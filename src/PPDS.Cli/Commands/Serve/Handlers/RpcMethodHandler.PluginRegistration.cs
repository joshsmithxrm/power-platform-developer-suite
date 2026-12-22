using System.Diagnostics;
using System.Text.Json.Serialization;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Auth.Credentials;
using PPDS.Auth.Discovery;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Plugins.Models;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Services.Plugins;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Services.History;
using PPDS.Cli.Services.Profile;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Diagnostics;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Models;
using Authoring = PPDS.Dataverse.Metadata.Authoring;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Query.Execution;
using PPDS.Dataverse.Security;
using PPDS.Cli.Services.ConnectionReferences;
using PPDS.Cli.Services.DeploymentSettings;
using PPDS.Cli.Services.EnvironmentVariables;
using PPDS.Cli.Services.Flows;
using PPDS.Cli.Services.ImportJobs;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Cli.Services.PluginTraces;
using PPDS.Cli.Services.Solutions;
using PPDS.Cli.Services.WebResources;
using PPDS.Cli.Services;
using PPDS.Cli.Services.Query;
using PPDS.Dataverse.Sql.Intellisense;
using PPDS.Cli.Services.Query.Intellisense;
using PPDS.Cli.Services.Query.Parsing;
using System.Threading;
using StreamJsonRpc;

// Aliases to disambiguate from local DTOs
using PluginTypeInfoModel = PPDS.Cli.Plugins.Registration.PluginTypeInfo;
using PluginImageInfoModel = PPDS.Cli.Plugins.Registration.PluginImageInfo;
using PluginAssemblyInfoModel = PPDS.Cli.Plugins.Registration.PluginAssemblyInfo;
using PluginPackageInfoModel = PPDS.Cli.Plugins.Registration.PluginPackageInfo;
using PluginStepInfoModel = PPDS.Cli.Plugins.Registration.PluginStepInfo;
using ConnRefRelationshipType = PPDS.Cli.Services.ConnectionReferences.RelationshipType;
using WebResourceInfoModel = PPDS.Cli.Services.WebResources.WebResourceInfo;

namespace PPDS.Cli.Commands.Serve.Handlers;

public partial class RpcMethodHandler
{
    #region Plugin Registration Mutations

    /// <summary>
    /// Gets detailed information about a single plugin entity by type and ID.
    /// Supports: assembly, package, type, step, image.
    /// </summary>
    [JsonRpcMethod("plugins/get")]
    public async Task<PluginsGetResponse> PluginsGetAsync(
        string type,
        string id,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(type))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'type' parameter is required");
        if (string.IsNullOrWhiteSpace(id) || !Guid.TryParse(id, out var entityId))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'id' parameter must be a valid GUID");

        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var registrationService = sp.GetRequiredService<IPluginRegistrationService>();

            var response = new PluginsGetResponse { Type = type };

            switch (type.ToLowerInvariant())
            {
                case "assembly":
                {
                    var asm = await registrationService.GetAssemblyByIdAsync(entityId, ct)
                        ?? throw new RpcException(ErrorCodes.Operation.NotFound, $"Assembly '{id}' not found");
                    response.Assembly = MapAssemblyInfoToDetail(asm);
                    break;
                }
                case "package":
                {
                    var pkg = await registrationService.GetPackageByIdAsync(entityId, ct)
                        ?? throw new RpcException(ErrorCodes.Operation.NotFound, $"Package '{id}' not found");
                    response.Package = MapPackageInfoToDetail(pkg);
                    break;
                }
                case "type":
                {
                    var t = await registrationService.GetPluginTypeByNameOrIdAsync(id, ct)
                        ?? throw new RpcException(ErrorCodes.Operation.NotFound, $"Plugin type '{id}' not found");
                    response.PluginType = MapPluginTypeInfoToDetail(t);
                    break;
                }
                case "step":
                {
                    var step = await registrationService.GetStepByNameOrIdAsync(id, ct)
                        ?? throw new RpcException(ErrorCodes.Operation.NotFound, $"Step '{id}' not found");
                    response.Step = MapStepInfoToDetail(step);
                    break;
                }
                case "image":
                {
                    var img = await registrationService.GetImageByNameOrIdAsync(id, ct)
                        ?? throw new RpcException(ErrorCodes.Operation.NotFound, $"Image '{id}' not found");
                    response.Image = MapImageInfoToDetail(img);
                    break;
                }
                default:
                    throw new RpcException(ErrorCodes.Validation.InvalidArguments,
                        $"Unknown type '{type}'. Valid values: assembly, package, type, step, image");
            }

            return response;
        }, cancellationToken);
    }

    /// <summary>
    /// Lists available SDK messages, optionally filtered by name.
    /// </summary>
    [JsonRpcMethod("plugins/messages")]
    public async Task<PluginsMessagesResponse> PluginsMessagesAsync(
        string? filter = null,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var registrationService = sp.GetRequiredService<IPluginRegistrationService>();
            var messages = await registrationService.ListMessagesAsync(filter, ct);
            return new PluginsMessagesResponse { Messages = messages };
        }, cancellationToken);
    }

    /// <summary>
    /// Returns attribute metadata for an entity.
    /// </summary>
    [JsonRpcMethod("plugins/entityAttributes")]
    public async Task<PluginsEntityAttributesResponse> PluginsEntityAttributesAsync(
        string entityLogicalName,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(entityLogicalName))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'entityLogicalName' parameter is required");

        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var registrationService = sp.GetRequiredService<IPluginRegistrationService>();
            List<AttributeMetadataInfo> attributes;
            try
            {
                attributes = await registrationService.ListEntityAttributesAsync(entityLogicalName, ct);
            }
            catch (PpdsException ex)
            {
                throw MapPpdsToRpcException(ex);
            }

            return new PluginsEntityAttributesResponse
            {
                Attributes = attributes.Select(a => new AttributeInfoDto
                {
                    LogicalName = a.LogicalName,
                    DisplayName = a.DisplayName,
                    AttributeType = a.AttributeType
                }).ToList()
            };
        }, cancellationToken);
    }

    /// <summary>
    /// Enables or disables a plugin processing step.
    /// </summary>
    [JsonRpcMethod("plugins/toggleStep")]
    public async Task<PluginsToggleStepResponse> PluginsToggleStepAsync(
        string id,
        bool enabled,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id) || !Guid.TryParse(id, out var stepId))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'id' parameter must be a valid GUID");

        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var registrationService = sp.GetRequiredService<IPluginRegistrationService>();

            if (enabled)
                await registrationService.EnableStepAsync(stepId, ct);
            else
                await registrationService.DisableStepAsync(stepId, ct);

            return new PluginsToggleStepResponse { Id = id, Enabled = enabled };
        }, cancellationToken);
    }

    /// <summary>
    /// Registers or updates a plugin assembly from base64-encoded DLL content. With <paramref name="name"/>
    /// the assembly is chosen by name (created when none has it); with <paramref name="id"/> the content of
    /// that one existing assembly is replaced and nothing is looked up by name.
    /// </summary>
    [JsonRpcMethod("plugins/registerAssembly")]
    public async Task<PluginsRegisterResponse> PluginsRegisterAssemblyAsync(
        string? name = null,
        string? content = null,
        string? solutionName = null,
        string? environmentUrl = null,
        string? profileName = null,
        string? id = null,
        CancellationToken cancellationToken = default)
    {
        if (id is not null)
        {
            var assemblyId = ParseUploadTargetId(id, name);
            var bytes = DecodeUploadContent(content);
            return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
            {
                var registrationService = sp.GetRequiredService<IPluginRegistrationService>();
                try
                {
                    var updatedId = await registrationService.UpdateAssemblyContentAsync(assemblyId, bytes, solutionName, ct);
                    return new PluginsRegisterResponse { Id = updatedId.ToString() };
                }
                catch (PpdsException ex)
                {
                    // Safe service messages (not found, package-owned, wrong file): pass them on with their code.
                    throw MapPpdsToRpcException(ex);
                }
            }, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(name))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'name' or 'id' parameter is required");
        if (string.IsNullOrWhiteSpace(content))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'content' parameter is required");

        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var registrationService = sp.GetRequiredService<IPluginRegistrationService>();

            var bytes = Convert.FromBase64String(content);
            // A shared name (GH #2018), a file of another assembly (GH #2286) or a refusal by Dataverse (GH #2162).
            var assemblyId = await PassOnPpdsErrorsAsync(() => registrationService.UpsertAssemblyAsync(name, bytes, solutionName, ct));

            return new PluginsRegisterResponse { Id = assemblyId.ToString() };
        }, cancellationToken);
    }

    /// <summary>
    /// Registers a plugin assembly for the first time, with its plug-in classes, from base64-encoded DLL
    /// content. It only creates: a name that is taken is refused.
    /// </summary>
    [JsonRpcMethod("plugins/registerNewAssembly")]
    public async Task<PluginsRegisterNewAssemblyResponse> PluginsRegisterNewAssemblyAsync(
        string content,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        var bytes = DecodeUploadContent(content);
        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var registrationService = sp.GetRequiredService<IPluginRegistrationService>();
            var registered = await PassOnPpdsErrorsAsync(() => registrationService.RegisterNewAssemblyAsync(bytes, ct));
            return new PluginsRegisterNewAssemblyResponse { Id = registered.Id.ToString(), UnclassifiedTypeNames = [.. registered.UnclassifiedTypeNames] };
        }, cancellationToken);
    }

    /// <summary>
    /// Works out, without writing, the name a package would be registered with for the first time in a solution.
    /// A package that is already registered is refused.
    /// </summary>
    [JsonRpcMethod("plugins/resolveNewPackage")]
    public async Task<PluginsResolveNewPackageResponse> PluginsResolveNewPackageAsync(
        string content,
        string solutionName,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        var bytes = DecodeUploadContent(content);
        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var registrationService = sp.GetRequiredService<IPluginRegistrationService>();
            var resolved = await PassOnPpdsErrorsAsync(() => registrationService.ResolveNewPackageAsync(bytes, solutionName, ct));
            return new PluginsResolveNewPackageResponse { RegisteredName = resolved.RegisteredName, UnderOtherPublishers = [.. resolved.UnderOtherPublishers] };
        }, cancellationToken);
    }

    /// <summary>
    /// Registers a plugin package for the first time, from base64-encoded .nupkg content, with the name that
    /// plugins/resolveNewPackage gave. It only creates: a package that is already registered is refused.
    /// </summary>
    [JsonRpcMethod("plugins/registerNewPackage")]
    public async Task<PluginsRegisterNewPackageResponse> PluginsRegisterNewPackageAsync(
        string content,
        string solutionName,
        string registeredName,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        var bytes = DecodeUploadContent(content);
        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var registrationService = sp.GetRequiredService<IPluginRegistrationService>();
            var registered = await PassOnPpdsErrorsAsync(() => registrationService.RegisterNewPackageAsync(bytes, solutionName, registeredName, ct));
            return new PluginsRegisterNewPackageResponse
            {
                Id = registered.Id.ToString(), PluginTypeCount = registered.PluginTypeCount, ReadBackProblem = registered.ReadBackProblem
            };
        }, cancellationToken);
    }

    /// <summary>
    /// Registers or updates a plugin package from base64-encoded .nupkg content. With <paramref name="name"/>
    /// (the root .nuspec ID) the package is resolved from the file; with <paramref name="id"/> the content of
    /// that one existing package is replaced, and it is never created.
    /// </summary>
    [JsonRpcMethod("plugins/registerPackage")]
    public async Task<PluginsRegisterResponse> PluginsRegisterPackageAsync(
        string? name = null,
        string? content = null,
        string? solutionName = null,
        string? environmentUrl = null,
        string? profileName = null,
        string? id = null,
        CancellationToken cancellationToken = default)
    {
        if (id is not null)
        {
            var packageId = ParseUploadTargetId(id, name);
            var bytes = DecodeUploadContent(content);
            return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
            {
                var registrationService = sp.GetRequiredService<IPluginRegistrationService>();
                try
                {
                    var updatedId = await registrationService.UpdatePackageAsync(packageId.ToString(), bytes, solutionName, ct);
                    return new PluginsRegisterResponse { Id = updatedId.ToString() };
                }
                catch (PpdsException ex)
                {
                    // Safe service messages (not found, identity mismatch, managed): pass them on with their code.
                    throw MapPpdsToRpcException(ex);
                }
            }, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(name))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'name' or 'id' parameter is required");
        if (string.IsNullOrWhiteSpace(content))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'content' parameter is required");

        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var registrationService = sp.GetRequiredService<IPluginRegistrationService>();

            var bytes = Convert.FromBase64String(content);
            var packageId = await PassOnPpdsErrorsAsync(() => registrationService.UpsertPackageAsync(name, bytes, solutionName, ct));

            return new PluginsRegisterResponse { Id = packageId.ToString() };
        }, cancellationToken);
    }

    // An upload to an existing record by id: the id must be a GUID, and a name alongside it is refused
    // rather than guessed between, so the upload can only reach the record the caller selected (GH #2142).
    private static Guid ParseUploadTargetId(string id, string? name)
    {
        if (!string.IsNullOrWhiteSpace(name))
            throw new RpcException(ErrorCodes.Validation.InvalidArguments, "Pass either the 'name' or the 'id' parameter, not both");
        if (!Guid.TryParse(id, out var targetId))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'id' parameter must be a valid GUID");
        return targetId;
    }

    private static byte[] DecodeUploadContent(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'content' parameter is required");
        try
        {
            return Convert.FromBase64String(content);
        }
        catch (FormatException)
        {
            throw new RpcException(ErrorCodes.Validation.InvalidValue, "The 'content' parameter must be base64-encoded file content");
        }
    }

    /// <summary>
    /// Registers a new plugin step. A name that is in use is refused, and the existing step stays as it is.
    /// </summary>
    [JsonRpcMethod("plugins/registerStep")]
    public async Task<PluginsRegisterResponse> PluginsRegisterStepAsync(
        string eventHandlerId,
        string message,
        string entity,
        string stage,
        string mode = "Synchronous",
        string eventHandlerType = "pluginType",
        int executionOrder = 1,
        string? filteringAttributes = null,
        string? name = null,
        string? description = null,
        string? unsecureConfiguration = null,
        string? secureConfiguration = null,
        string? deployment = null,
        string? runAsUser = null,
        bool? canBeBypassed = null,
        bool? canUseReadOnlyConnection = null,
        string? invocationSource = null,
        bool? asyncAutoDelete = null,
        string? secondaryEntity = null,
        string? solutionName = null,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(eventHandlerId) || !Guid.TryParse(eventHandlerId, out var typeId))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'eventHandlerId' parameter must be a valid GUID");
        if (string.IsNullOrWhiteSpace(message))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'message' parameter is required");
        if (string.IsNullOrWhiteSpace(entity))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'entity' parameter is required");
        if (string.IsNullOrWhiteSpace(stage))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'stage' parameter is required");

        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var registrationService = sp.GetRequiredService<IPluginRegistrationService>();

            var messageId = await registrationService.GetSdkMessageIdAsync(message, ct)
                ?? throw new RpcException(ErrorCodes.Operation.NotFound, $"SDK message '{message}' not found");

            var filterId = await registrationService.GetSdkMessageFilterIdAsync(messageId, entity, secondaryEntity, ct);

            // A specified entity with no SDK message filter is a configuration error (typo, or
            // unsupported message/entity combo) — registering anyway would silently create a GLOBAL
            // step that fires on every occurrence of the message (#1332). Only an intentionally
            // global step (entity "none") may proceed with a null filter.
            if (filterId == null &&
                (PluginStepIdentity.IsEntitySpecified(entity) || PluginStepIdentity.IsEntitySpecified(secondaryEntity)))
            {
                throw new RpcException(
                    ErrorCodes.Plugin.MessageFilterNotFound,
                    PluginRegistrationService.DescribeMissingMessageFilter(message, entity, secondaryEntity));
            }

            var stepConfig = new PluginStepConfig
            {
                Name = string.IsNullOrWhiteSpace(name) ? $"{message} of {entity}" : name,
                Message = message,
                Entity = entity,
                Stage = stage,
                FilteringAttributes = filteringAttributes,
                Description = description,
                UnsecureConfiguration = unsecureConfiguration,
                SecureConfiguration = secureConfiguration,
                Deployment = deployment,
                RunAsUser = runAsUser,
                CanBeBypassed = canBeBypassed,
                CanUseReadOnlyConnection = canUseReadOnlyConnection,
                InvocationSource = invocationSource,
                AsyncAutoDelete = asyncAutoDelete,
                SecondaryEntity = secondaryEntity
            };

            if (mode != null) stepConfig.Mode = mode;
            stepConfig.ExecutionOrder = executionOrder;
            stepConfig.PreserveLegacyPlaceholders();
            Guid stepId;
            try
            {
                stepId = await registrationService.UpsertStepAsync(typeId, eventHandlerType, stepConfig, messageId, filterId, solutionName, cancellationToken: ct);
            }
            catch (PpdsException ex)
            {
                // Pass a refusal on with its code and message instead of the redacted internal error, so the
                // caller learns that a name is ambiguous (GH #2018) or taken (GH #2267).
                throw MapPpdsToRpcException(ex);
            }

            return new PluginsRegisterResponse { Id = stepId.ToString() };
        }, cancellationToken);
    }

    /// <summary>
    /// Registers a new step image. A name the step's images already use is refused (GH #2267).
    /// </summary>
    [JsonRpcMethod("plugins/registerImage")]
    public async Task<PluginsRegisterResponse> PluginsRegisterImageAsync(
        string stepId,
        string name,
        string imageType,
        string? attributes = null,
        string? entityAlias = null,
        string? messageName = null,
        string? environmentUrl = null,
        string? profileName = null,
        string? description = null,
        string? messagePropertyName = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(stepId) || !Guid.TryParse(stepId, out var parsedStepId))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'stepId' parameter must be a valid GUID");
        if (string.IsNullOrWhiteSpace(name))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'name' parameter is required");
        if (string.IsNullOrWhiteSpace(imageType))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'imageType' parameter is required");

        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var registrationService = sp.GetRequiredService<IPluginRegistrationService>();

            // Resolve message name from step if not provided
            string resolvedMessageName = messageName ?? "Create";
            if (string.IsNullOrWhiteSpace(messageName))
            {
                var step = await registrationService.GetStepByNameOrIdAsync(stepId, ct);
                if (step != null)
                    resolvedMessageName = step.Message;
            }

            var imageConfig = new PluginImageConfig
            {
                Name = name,
                ImageType = imageType,
                Attributes = attributes,
                EntityAlias = entityAlias,
                Description = description,
                MessagePropertyName = messagePropertyName
            };

            imageConfig.PreserveLegacyPlaceholders();
            try
            {
                var imageId = await registrationService.UpsertImageAsync(parsedStepId, imageConfig, resolvedMessageName, createOnly: true, ct);
                return new PluginsRegisterResponse { Id = imageId.ToString() };
            }
            catch (PpdsException ex)
            {
                // A refusal (for example a message that takes no images) keeps its code and message.
                throw MapPpdsToRpcException(ex);
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Updates a plugin processing step.
    /// </summary>
    [JsonRpcMethod("plugins/updateStep")]
    public async Task<PluginsUpdateResponse> PluginsUpdateStepAsync(
        string id,
        string? mode = null,
        string? stage = null,
        int? rank = null,
        string? filteringAttributes = null,
        string? description = null,
        bool? canBeBypassed = null,
        bool? canUseReadOnlyConnection = null,
        string? invocationSource = null,
        string? environmentUrl = null,
        string? profileName = null,
        string? name = null,
        string? deployment = null,
        string? unsecureConfiguration = null,
        string? runAsUser = null,
        bool? asyncAutoDelete = null,
        string[]? resetFields = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id) || !Guid.TryParse(id, out var stepId))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'id' parameter must be a valid GUID");

        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var registrationService = sp.GetRequiredService<IPluginRegistrationService>();

            var request = new StepUpdateRequest(
                Mode: mode,
                Stage: stage,
                Rank: rank,
                FilteringAttributes: filteringAttributes,
                Description: description,
                CanBeBypassed: canBeBypassed,
                CanUseReadOnlyConnection: canUseReadOnlyConnection,
                InvocationSource: invocationSource)
            {
                UnsecureConfiguration = unsecureConfiguration,
                RunAsUser = runAsUser,
                AsyncAutoDelete = asyncAutoDelete,
                ResetFields = resetFields,
                Name = name,
                Deployment = deployment
            };

            try
            {
                await registrationService.UpdateStepAsync(stepId, request, ct);
            }
            catch (PpdsException ex)
            {
                // Service messages are safe. They name the refused value, and distinguish an
                // acknowledged write from verified persistence; do not turn them into a generic error.
                var mapped = MapPpdsToRpcException(ex);
                PluginMutationJournal.Preserve(ex, mapped);
                throw mapped;
            }

            return new PluginsUpdateResponse { Id = id };
        }, cancellationToken);
    }

    /// <summary>
    /// Updates a step image.
    /// </summary>
    [JsonRpcMethod("plugins/updateImage")]
    public async Task<PluginsUpdateResponse> PluginsUpdateImageAsync(
        string id,
        string? imageAttributes = null,
        string? name = null,
        string? environmentUrl = null,
        string? profileName = null,
        string? imageType = null,
        string? description = null,
        string? entityAlias = null,
        string? messagePropertyName = null,
        string[]? resetFields = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id) || !Guid.TryParse(id, out var imageId))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'id' parameter must be a valid GUID");

        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var registrationService = sp.GetRequiredService<IPluginRegistrationService>();

            var request = new ImageUpdateRequest(
                Attributes: imageAttributes,
                Name: name)
            {
                Description = description,
                EntityAlias = entityAlias,
                MessagePropertyName = messagePropertyName,
                ResetFields = resetFields,
                ImageType = imageType
            };

            try
            {
                await registrationService.UpdateImageAsync(imageId, request, ct);
            }
            catch (PpdsException ex)
            {
                // Preserve the service's safe outcome contract, including warnings not
                // to repeat an acknowledged or uncertain write. The mapper excludes
                // inner exceptions and private diagnostics; unexpected errors retain
                // SafeExecuteAsync's redaction and cancellation still passes through.
                throw MapPpdsToRpcException(ex);
            }

            return new PluginsUpdateResponse { Id = id };
        }, cancellationToken);
    }

    /// <summary>
    /// Unregisters a plugin entity (assembly, package, type, step, or image).
    /// </summary>
    [JsonRpcMethod("plugins/unregister")]
    public async Task<PluginsUnregisterResponse> PluginsUnregisterAsync(
        string type,
        string id,
        bool force = false,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(type))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'type' parameter is required");
        if (string.IsNullOrWhiteSpace(id) || !Guid.TryParse(id, out var entityId))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'id' parameter must be a valid GUID");

        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var registrationService = sp.GetRequiredService<IPluginRegistrationService>();

            UnregisterResult result;
            try
            {
                result = type.ToLowerInvariant() switch
                {
                    "assembly" => await registrationService.UnregisterAssemblyAsync(entityId, force, ct),
                    "package" => await registrationService.UnregisterPackageAsync(entityId, force, ct),
                    "type" => await registrationService.UnregisterPluginTypeAsync(entityId, force, ct),
                    "step" => await registrationService.UnregisterStepAsync(entityId, force, ct),
                    "image" => await registrationService.UnregisterImageAsync(entityId, ct),
                    _ => throw new RpcException(ErrorCodes.Validation.InvalidArguments,
                        $"Unknown type '{type}'. Valid values: assembly, package, type, step, image")
                };
            }
            catch (PpdsException ex)
            {
                // A refusal (for example Plugin.HasChildren) keeps its code, so a client can word it
                // for its own surface; otherwise SafeExecuteAsync reports it as an internal error.
                throw MapPpdsToRpcException(ex);
            }

            return new PluginsUnregisterResponse
            {
                EntityName = result.EntityName,
                EntityType = result.EntityType,
                PackagesDeleted = result.PackagesDeleted,
                AssembliesDeleted = result.AssembliesDeleted,
                TypesDeleted = result.TypesDeleted,
                StepsDeleted = result.StepsDeleted,
                ImagesDeleted = result.ImagesDeleted,
                TotalDeleted = result.TotalDeleted
            };
        }, cancellationToken);
    }

    /// <summary>
    /// Downloads the binary content of a plugin assembly or package as base64.
    /// </summary>
    [JsonRpcMethod("plugins/downloadBinary")]
    public async Task<PluginsDownloadResponse> PluginsDownloadBinaryAsync(
        string type,
        string id,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(type))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'type' parameter is required");
        if (string.IsNullOrWhiteSpace(id) || !Guid.TryParse(id, out var entityId))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'id' parameter must be a valid GUID");

        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var registrationService = sp.GetRequiredService<IPluginRegistrationService>();

            (byte[] bytes, string fileName) = type.ToLowerInvariant() switch
            {
                "assembly" => await registrationService.DownloadAssemblyAsync(entityId, ct),
                "package" => await registrationService.DownloadPackageAsync(entityId, ct),
                _ => throw new RpcException(ErrorCodes.Validation.InvalidArguments,
                    $"Unknown type '{type}'. Valid values: assembly, package")
            };

            return new PluginsDownloadResponse
            {
                Content = Convert.ToBase64String(bytes),
                FileName = fileName
            };
        }, cancellationToken);
    }

    private static PluginAssemblyDetailDto MapAssemblyInfoToDetail(PluginAssemblyInfoModel asm) =>
        new()
        {
            Id = asm.Id.ToString(),
            Name = asm.Name,
            Version = asm.Version,
            PublicKeyToken = asm.PublicKeyToken,
            IsolationMode = asm.IsolationMode,
            SourceType = asm.SourceType,
            IsManaged = asm.IsManaged,
            PackageId = asm.PackageId?.ToString(),
            CreatedOn = asm.CreatedOn?.ToString("O"),
            ModifiedOn = asm.ModifiedOn?.ToString("O")
        };

    private static PluginPackageDetailDto MapPackageInfoToDetail(PluginPackageInfoModel pkg) =>
        new()
        {
            Id = pkg.Id.ToString(),
            Name = pkg.Name,
            UniqueName = pkg.UniqueName,
            Version = pkg.Version,
            IsManaged = pkg.IsManaged,
            CreatedOn = pkg.CreatedOn?.ToString("O"),
            ModifiedOn = pkg.ModifiedOn?.ToString("O")
        };

    private static PluginTypeDetailDto MapPluginTypeInfoToDetail(PluginTypeInfoModel t) =>
        new()
        {
            Id = t.Id.ToString(),
            TypeName = t.TypeName,
            FriendlyName = t.FriendlyName,
            AssemblyId = t.AssemblyId?.ToString(),
            AssemblyName = t.AssemblyName,
            IsManaged = t.IsManaged,
            CreatedOn = t.CreatedOn?.ToString("O"),
            ModifiedOn = t.ModifiedOn?.ToString("O")
        };

    private static PluginStepDetailDto MapStepInfoToDetail(PluginStepInfoModel step) =>
        new()
        {
            Id = step.Id.ToString(),
            Name = step.Name,
            Message = step.Message,
            PrimaryEntity = step.PrimaryEntity,
            SecondaryEntity = step.SecondaryEntity,
            Stage = step.Stage,
            Mode = step.Mode,
            ExecutionOrder = step.ExecutionOrder,
            FilteringAttributes = step.FilteringAttributes,
            Configuration = step.Configuration,
            IsEnabled = step.IsEnabled,
            Description = step.Description,
            Deployment = step.Deployment,
            ImpersonatingUserId = step.ImpersonatingUserId?.ToString(),
            ImpersonatingUserName = step.ImpersonatingUserName,
            AsyncAutoDelete = step.AsyncAutoDelete,
            CanBeBypassed = step.CanBeBypassed,
            CanUseReadOnlyConnection = step.CanUseReadOnlyConnection,
            HasSecureConfiguration = step.HasSecureConfiguration,
            PluginTypeId = step.PluginTypeId?.ToString(),
            PluginTypeName = step.PluginTypeName,
            IsManaged = step.IsManaged,
            IsCustomizable = step.IsCustomizable,
            CreatedOn = step.CreatedOn?.ToString("O"),
            ModifiedOn = step.ModifiedOn?.ToString("O")
        };

    private static PluginImageDetailDto MapImageInfoToDetail(PluginImageInfoModel img) =>
        new()
        {
            Id = img.Id.ToString(),
            Name = img.Name,
            EntityAlias = img.EntityAlias,
            ImageType = img.ImageType,
            Attributes = img.Attributes,
            MessagePropertyName = img.MessagePropertyName,
            Description = img.Description,
            StepId = img.StepId?.ToString(),
            StepName = img.StepName,
            IsManaged = img.IsManaged,
            IsCustomizable = img.IsCustomizable,
            CreatedOn = img.CreatedOn?.ToString("O"),
            ModifiedOn = img.ModifiedOn?.ToString("O")
        };

    #endregion
}

// ── Plugin Registration Mutation DTOs ────────────────────────────────────────

/// <summary>
/// Response for plugins/get — returns detailed entity info.
/// </summary>
public class PluginsGetResponse
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("assembly")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PluginAssemblyDetailDto? Assembly { get; set; }

    [JsonPropertyName("package")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PluginPackageDetailDto? Package { get; set; }

    [JsonPropertyName("pluginType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PluginTypeDetailDto? PluginType { get; set; }

    [JsonPropertyName("step")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PluginStepDetailDto? Step { get; set; }

    [JsonPropertyName("image")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PluginImageDetailDto? Image { get; set; }
}

public class PluginAssemblyDetailDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Version { get; set; }

    [JsonPropertyName("publicKeyToken")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PublicKeyToken { get; set; }

    [JsonPropertyName("isolationMode")]
    public int IsolationMode { get; set; }

    [JsonPropertyName("sourceType")]
    public int SourceType { get; set; }

    [JsonPropertyName("isManaged")]
    public bool IsManaged { get; set; }

    [JsonPropertyName("packageId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PackageId { get; set; }

    [JsonPropertyName("createdOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CreatedOn { get; set; }

    [JsonPropertyName("modifiedOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ModifiedOn { get; set; }
}

public class PluginPackageDetailDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("uniqueName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UniqueName { get; set; }

    [JsonPropertyName("version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Version { get; set; }

    [JsonPropertyName("isManaged")]
    public bool IsManaged { get; set; }

    [JsonPropertyName("createdOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CreatedOn { get; set; }

    [JsonPropertyName("modifiedOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ModifiedOn { get; set; }
}

public class PluginTypeDetailDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("typeName")]
    public string TypeName { get; set; } = "";

    [JsonPropertyName("friendlyName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FriendlyName { get; set; }

    [JsonPropertyName("assemblyId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AssemblyId { get; set; }

    [JsonPropertyName("assemblyName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AssemblyName { get; set; }

    [JsonPropertyName("isManaged")]
    public bool IsManaged { get; set; }

    [JsonPropertyName("createdOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CreatedOn { get; set; }

    [JsonPropertyName("modifiedOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ModifiedOn { get; set; }
}

public class PluginStepDetailDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("message")]
    public string Message { get; set; } = "";

    [JsonPropertyName("primaryEntity")]
    public string PrimaryEntity { get; set; } = "";

    [JsonPropertyName("secondaryEntity")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SecondaryEntity { get; set; }

    [JsonPropertyName("stage")]
    public string Stage { get; set; } = "";

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "";

    [JsonPropertyName("executionOrder")]
    public int ExecutionOrder { get; set; }

    [JsonPropertyName("filteringAttributes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FilteringAttributes { get; set; }

    [JsonPropertyName("configuration")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Configuration { get; set; }

    [JsonPropertyName("isEnabled")]
    public bool IsEnabled { get; set; }

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    [JsonPropertyName("deployment")]
    public string Deployment { get; set; } = "ServerOnly";

    [JsonPropertyName("impersonatingUserId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImpersonatingUserId { get; set; }

    [JsonPropertyName("impersonatingUserName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImpersonatingUserName { get; set; }

    [JsonPropertyName("asyncAutoDelete")]
    public bool AsyncAutoDelete { get; set; }

    /// <summary>Omitted when the environment does not return the value.</summary>
    [JsonPropertyName("canBeBypassed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CanBeBypassed { get; set; }

    /// <summary>Omitted when the environment does not return the value.</summary>
    [JsonPropertyName("canUseReadOnlyConnection")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CanUseReadOnlyConnection { get; set; }

    /// <summary>Whether a secure configuration is stored. Its value is never returned.</summary>
    [JsonPropertyName("hasSecureConfiguration")]
    public bool HasSecureConfiguration { get; set; }

    [JsonPropertyName("pluginTypeId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PluginTypeId { get; set; }

    [JsonPropertyName("pluginTypeName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PluginTypeName { get; set; }

    [JsonPropertyName("isManaged")]
    public bool IsManaged { get; set; }

    [JsonPropertyName("isCustomizable")]
    public bool IsCustomizable { get; set; }

    [JsonPropertyName("createdOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CreatedOn { get; set; }

    [JsonPropertyName("modifiedOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ModifiedOn { get; set; }
}

public class PluginImageDetailDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("entityAlias")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EntityAlias { get; set; }

    [JsonPropertyName("imageType")]
    public string ImageType { get; set; } = "";

    [JsonPropertyName("attributes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Attributes { get; set; }

    [JsonPropertyName("messagePropertyName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MessagePropertyName { get; set; }

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    [JsonPropertyName("stepId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StepId { get; set; }

    [JsonPropertyName("stepName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StepName { get; set; }

    [JsonPropertyName("isManaged")]
    public bool IsManaged { get; set; }

    [JsonPropertyName("isCustomizable")]
    public bool IsCustomizable { get; set; }

    [JsonPropertyName("createdOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CreatedOn { get; set; }

    [JsonPropertyName("modifiedOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ModifiedOn { get; set; }
}

/// <summary>
/// Response for plugins/messages.
/// </summary>
public class PluginsMessagesResponse
{
    [JsonPropertyName("messages")]
    public List<string> Messages { get; set; } = [];
}

/// <summary>
/// Response for plugins/entityAttributes.
/// </summary>
public class PluginsEntityAttributesResponse
{
    [JsonPropertyName("attributes")]
    public List<AttributeInfoDto> Attributes { get; set; } = [];
}

/// <summary>
/// Attribute metadata for an entity field.
/// </summary>
public class AttributeInfoDto
{
    [JsonPropertyName("logicalName")]
    public string LogicalName { get; set; } = "";

    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = "";

    [JsonPropertyName("attributeType")]
    public string AttributeType { get; set; } = "";
}

/// <summary>
/// Response for plugins/toggleStep.
/// </summary>
public class PluginsToggleStepResponse
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }
}

/// <summary>
/// Response for plugins/register* endpoints.
/// </summary>
public class PluginsRegisterResponse
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";
}

/// <summary>
/// Response for plugins/registerNewAssembly.
/// </summary>
public class PluginsRegisterNewAssemblyResponse : PluginsRegisterResponse
{
    /// <summary>Classes left out because their base class is in an assembly that is not in the file.</summary>
    [JsonPropertyName("unclassifiedTypeNames")]
    public List<string> UnclassifiedTypeNames { get; set; } = [];
}

/// <summary>
/// Response for plugins/resolveNewPackage.
/// </summary>
public class PluginsResolveNewPackageResponse
{
    /// <summary>The name the package would get. It cannot be changed later.</summary>
    [JsonPropertyName("registeredName")]
    public string RegisteredName { get; set; } = "";

    /// <summary>Registered packages with the same ID after another publisher's prefix.</summary>
    [JsonPropertyName("underOtherPublishers")]
    public List<string> UnderOtherPublishers { get; set; } = [];
}

/// <summary>
/// Response for plugins/registerNewPackage.
/// </summary>
public class PluginsRegisterNewPackageResponse : PluginsRegisterResponse
{
    /// <summary>How many plug-in types Dataverse found in the package, or null when it could not be read back.</summary>
    [JsonPropertyName("pluginTypeCount")]
    public int? PluginTypeCount { get; set; }

    /// <summary>Why the package could not be read back. It was created all the same.</summary>
    [JsonPropertyName("readBackProblem")]
    public string? ReadBackProblem { get; set; }
}

/// <summary>
/// Response for plugins/update* endpoints.
/// </summary>
public class PluginsUpdateResponse
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";
}

/// <summary>
/// Response for plugins/unregister.
/// </summary>
public class PluginsUnregisterResponse
{
    [JsonPropertyName("entityName")]
    public string EntityName { get; set; } = "";

    [JsonPropertyName("entityType")]
    public string EntityType { get; set; } = "";

    [JsonPropertyName("packagesDeleted")]
    public int PackagesDeleted { get; set; }

    [JsonPropertyName("assembliesDeleted")]
    public int AssembliesDeleted { get; set; }

    [JsonPropertyName("typesDeleted")]
    public int TypesDeleted { get; set; }

    [JsonPropertyName("stepsDeleted")]
    public int StepsDeleted { get; set; }

    [JsonPropertyName("imagesDeleted")]
    public int ImagesDeleted { get; set; }

    [JsonPropertyName("totalDeleted")]
    public int TotalDeleted { get; set; }
}

/// <summary>
/// Response for plugins/downloadBinary.
/// </summary>
public class PluginsDownloadResponse
{
    [JsonPropertyName("content")]
    public string Content { get; set; } = "";

    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = "";
}

// ── Service Endpoints DTOs ──────────────────────────────────────────────────
