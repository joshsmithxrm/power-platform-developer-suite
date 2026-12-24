using System.ServiceModel;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Logging;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Auth.Credentials;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.InputRules;
using PPDS.Cli.Infrastructure.Progress;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Plugins.Models;
using PPDS.Cli.Services.Plugins;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Resilience;
using PPDS.Dataverse.Security;

namespace PPDS.Cli.Plugins.Registration;

/// <summary>
/// Service for managing plugin registrations in Dataverse.
/// </summary>
/// <remarks>
/// This service uses connection pooling to enable parallel Dataverse operations.
/// Each method acquires its own client from the pool, enabling DOP-based parallelism.
/// </remarks>
public sealed partial class PluginRegistrationService : IPluginRegistrationService
{
    private readonly IDataverseConnectionPool _pool;
    private readonly IShakedownGuard _guard;
    private readonly ILogger<PluginRegistrationService> _logger;

    #region Dataverse Constants

    // Solution component type codes (from Microsoft.Crm.Sdk.Messages.ComponentType)
    private const int ComponentTypePluginAssembly = 91;
    private const int ComponentTypeSdkMessageProcessingStep = 92;

    // Entity logical name for secure configuration (no early-bound class generated)
    private const string SecureConfigEntityName = "sdkmessageprocessingstepsecureconfig";

    // Pipeline stage values (from SDK Message Processing Step entity)
    private const int StagePreValidation = 10;
    private const int StagePreOperation = 20;
    private const int StageMainOperation = 30;
    private const int StagePostOperation = 40;

    /// <summary>
    /// Default image property names per SDK message.
    /// This is static knowledge matching Plugin Registration Tool behavior.
    /// Source: src/PPDS.Extension/src/features/pluginRegistration/domain/services/MessageMetadataService.ts
    /// </summary>
    private static readonly Dictionary<string, string> DefaultImagePropertyNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Create"] = "id",
            ["CreateMultiple"] = "Ids",
            ["Update"] = "Target",
            ["UpdateMultiple"] = "Targets",
            ["Delete"] = "Target",
            ["Assign"] = "Target",
            ["SetState"] = "EntityMoniker",
            ["SetStateDynamicEntity"] = "EntityMoniker",
            ["Route"] = "Target",
            ["Send"] = "EmailId",
            ["DeliverIncoming"] = "EmailId",
            ["DeliverPromote"] = "EmailId",
            ["ExecuteWorkflow"] = "Target",
            ["Merge"] = "Target"
        };

    #endregion

    /// <summary>
    /// Gets the default message property name for an SDK message.
    /// </summary>
    /// <param name="messageName">The SDK message name (e.g., "Create", "Update", "SetState").</param>
    /// <returns>The message property name, or null if message doesn't support images.</returns>
    public static string? GetDefaultImagePropertyName(string messageName)
        => DefaultImagePropertyNames.GetValueOrDefault(messageName);

    /// <summary>
    /// Creates a new instance of the plugin registration service.
    /// </summary>
    /// <param name="pool">The Dataverse connection pool for acquiring clients.</param>
    /// <param name="guard">Shakedown-session safety guard (refuses mutations while active).</param>
    /// <param name="logger">Logger for diagnostic output.</param>
    public PluginRegistrationService(IDataverseConnectionPool pool, IShakedownGuard guard, ILogger<PluginRegistrationService> logger)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private static bool RequireProtectionFlag(Entity entity, string field, bool managedProperty = false)
    {
        if (entity.Attributes.TryGetValue(field, out var value))
        {
            if (managedProperty && value is BooleanManagedProperty managed) return managed.Value;
            if (!managedProperty && value is bool flag) return flag;
        }
        throw new PpdsException(ErrorCodes.Validation.InvalidValue,
            "Incomplete plugin protection metadata; the requested protection state could not be verified.");
    }

    #region Query Operations

    /// <summary>
    /// Lists all plugin assemblies in the environment.
    /// </summary>
    /// <param name="assemblyNameFilter">Optional filter by assembly name.</param>
    /// <param name="options">Filtering options (hidden steps, Microsoft assemblies).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<List<PluginAssemblyInfo>> ListAssembliesAsync(
        string? assemblyNameFilter = null,
        PluginListOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new PluginListOptions();

        var query = new QueryExpression(PluginAssembly.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                PluginAssembly.Fields.Name,
                PluginAssembly.Fields.Version,
                PluginAssembly.Fields.PublicKeyToken,
                PluginAssembly.Fields.Culture,
                PluginAssembly.Fields.IsolationMode,
                PluginAssembly.Fields.SourceType,
                PluginAssembly.Fields.IsManaged),
            Criteria = new FilterExpression(),
            Orders = { new OrderExpression(PluginAssembly.Fields.Name, OrderType.Ascending) }
        };

        // Preserve the default filter; explicit inventories must include hidden assemblies.
        if (!options.IncludeHidden)
            query.Criteria.AddCondition(PluginAssembly.Fields.IsHidden, ConditionOperator.Equal, false);

        if (!string.IsNullOrEmpty(assemblyNameFilter))
        {
            query.Criteria.AddCondition(PluginAssembly.Fields.Name, ConditionOperator.Equal, assemblyNameFilter);
        }

        // Filter out Microsoft.* assemblies by default (except Microsoft.Crm.ServiceBus)
        if (!options.IncludeMicrosoft)
        {
            var microsoftFilter = new FilterExpression(LogicalOperator.Or);
            microsoftFilter.AddCondition(PluginAssembly.Fields.Name, ConditionOperator.NotLike, "Microsoft%");
            microsoftFilter.AddCondition(PluginAssembly.Fields.Name, ConditionOperator.Equal, "Microsoft.Crm.ServiceBus");
            query.Criteria.AddFilter(microsoftFilter);
        }

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var entities = await RetrieveAllPagesAsync(query, client, cancellationToken);

        return entities.Select(e => new PluginAssemblyInfo
        {
            Id = e.Id,
            Name = e.GetAttributeValue<string>(PluginAssembly.Fields.Name) ?? string.Empty,
            Version = e.GetAttributeValue<string>(PluginAssembly.Fields.Version),
            PublicKeyToken = e.GetAttributeValue<string>(PluginAssembly.Fields.PublicKeyToken),
            IsolationMode = e.GetAttributeValue<OptionSetValue>(PluginAssembly.Fields.IsolationMode)?.Value ?? (int)pluginassembly_isolationmode.Sandbox,
            IsManaged = e.GetAttributeValue<bool?>(PluginAssembly.Fields.IsManaged) ?? false
        }).ToList();
    }

    /// <summary>
    /// Lists all plugin packages in the environment.
    /// </summary>
    /// <param name="packageNameFilter">Optional filter by package name or unique name.</param>
    /// <param name="options">Filtering options (hidden steps, Microsoft assemblies).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<List<PluginPackageInfo>> ListPackagesAsync(
        string? packageNameFilter = null,
        PluginListOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new PluginListOptions();

        var query = new QueryExpression(PluginPackage.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                PluginPackage.Fields.Name,
                PluginPackage.Fields.UniqueName,
                PluginPackage.Fields.Version,
                PluginPackage.Fields.IsManaged),
            Orders = { new OrderExpression(PluginPackage.Fields.Name, OrderType.Ascending) }
        };

        if (!string.IsNullOrEmpty(packageNameFilter))
        {
            // Filter by name or uniquename
            query.Criteria = new FilterExpression(LogicalOperator.Or)
            {
                Conditions =
                {
                    new ConditionExpression(PluginPackage.Fields.Name, ConditionOperator.Equal, packageNameFilter),
                    new ConditionExpression(PluginPackage.Fields.UniqueName, ConditionOperator.Equal, packageNameFilter)
                }
            };
        }

        // Filter out Microsoft.* packages by default (except Microsoft.Crm.ServiceBus)
        if (!options.IncludeMicrosoft)
        {
            var microsoftFilter = new FilterExpression(LogicalOperator.Or);
            microsoftFilter.AddCondition(PluginPackage.Fields.Name, ConditionOperator.NotLike, "Microsoft%");
            microsoftFilter.AddCondition(PluginPackage.Fields.Name, ConditionOperator.Equal, "Microsoft.Crm.ServiceBus");
            query.Criteria.AddFilter(microsoftFilter);
        }

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var entities = await RetrieveAllPagesAsync(query, client, cancellationToken);

        return entities.Select(e => new PluginPackageInfo
        {
            Id = e.Id,
            Name = e.GetAttributeValue<string>(PluginPackage.Fields.Name) ?? string.Empty,
            UniqueName = e.GetAttributeValue<string>(PluginPackage.Fields.UniqueName),
            Version = e.GetAttributeValue<string>(PluginPackage.Fields.Version),
            IsManaged = e.GetAttributeValue<bool?>(PluginPackage.Fields.IsManaged) ?? false
        }).ToList();
    }

    /// <summary>
    /// Lists all assemblies contained in a plugin package.
    /// </summary>
    /// <param name="packageId">The package ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<List<PluginAssemblyInfo>> ListAssembliesForPackageAsync(
        Guid packageId,
        CancellationToken cancellationToken = default)
    {
        var query = new QueryExpression(PluginAssembly.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                PluginAssembly.Fields.Name,
                PluginAssembly.Fields.Version,
                PluginAssembly.Fields.PublicKeyToken,
                PluginAssembly.Fields.Culture,
                PluginAssembly.Fields.IsolationMode,
                PluginAssembly.Fields.SourceType,
                PluginAssembly.Fields.IsManaged),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression(PluginAssembly.Fields.PackageId, ConditionOperator.Equal, packageId)
                }
            },
            Orders = { new OrderExpression(PluginAssembly.Fields.Name, OrderType.Ascending) }
        };

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var entities = await RetrieveAllPagesAsync(query, client, cancellationToken);

        return entities.Select(e => new PluginAssemblyInfo
        {
            Id = e.Id,
            Name = e.GetAttributeValue<string>(PluginAssembly.Fields.Name) ?? string.Empty,
            Version = e.GetAttributeValue<string>(PluginAssembly.Fields.Version),
            PublicKeyToken = e.GetAttributeValue<string>(PluginAssembly.Fields.PublicKeyToken),
            IsolationMode = e.GetAttributeValue<OptionSetValue>(PluginAssembly.Fields.IsolationMode)?.Value ?? (int)pluginassembly_isolationmode.Sandbox,
            IsManaged = e.GetAttributeValue<bool?>(PluginAssembly.Fields.IsManaged) ?? false
        }).ToList();
    }

    /// <summary>
    /// Lists all plugin types for a package by querying through the package's assemblies.
    /// </summary>
    /// <param name="packageId">The package ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<List<PluginTypeInfo>> ListTypesForPackageAsync(
        Guid packageId,
        CancellationToken cancellationToken = default)
    {
        var assemblies = await ListAssembliesForPackageAsync(packageId, cancellationToken);

        if (assemblies.Count == 0)
            return [];

        // Fetch types for all assemblies in parallel
        var typeTasks = assemblies.Select(a => ListTypesForAssemblyAsync(a.Id, cancellationToken));
        var typesPerAssembly = await Task.WhenAll(typeTasks);

        return typesPerAssembly.SelectMany(t => t).ToList();
    }

    /// <summary>
    /// Lists all plugin types for an assembly.
    /// </summary>
    /// <param name="assemblyId">The assembly ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<List<PluginTypeInfo>> ListTypesForAssemblyAsync(
        Guid assemblyId,
        CancellationToken cancellationToken = default)
    {
        var query = new QueryExpression(PluginType.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                PluginType.Fields.TypeName,
                PluginType.Fields.FriendlyName,
                PluginType.Fields.Name,
                PluginType.Fields.IsManaged),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression(PluginType.Fields.PluginAssemblyId, ConditionOperator.Equal, assemblyId)
                }
            },
            Orders = { new OrderExpression(PluginType.Fields.TypeName, OrderType.Ascending) }
        };

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var entities = await RetrieveAllPagesAsync(query, client, cancellationToken);

        return entities.Select(e => new PluginTypeInfo
        {
            Id = e.Id,
            TypeName = e.GetAttributeValue<string>(PluginType.Fields.TypeName) ?? string.Empty,
            FriendlyName = e.GetAttributeValue<string>(PluginType.Fields.FriendlyName),
            IsManaged = e.GetAttributeValue<bool?>(PluginType.Fields.IsManaged) ?? false
        }).ToList();
    }

    /// <summary>
    /// Lists all processing steps for a plugin type.
    /// </summary>
    /// <param name="pluginTypeId">The plugin type ID.</param>
    /// <param name="options">Filtering options (hidden steps, Microsoft assemblies).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<List<PluginStepInfo>> ListStepsForTypeAsync(
        Guid pluginTypeId,
        PluginListOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new PluginListOptions();

        var query = new QueryExpression(SdkMessageProcessingStep.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                SdkMessageProcessingStep.Fields.Name,
                SdkMessageProcessingStep.Fields.Stage,
                SdkMessageProcessingStep.Fields.Mode,
                SdkMessageProcessingStep.Fields.Rank,
                SdkMessageProcessingStep.Fields.FilteringAttributes,
                SdkMessageProcessingStep.Fields.Configuration,
                SdkMessageProcessingStep.Fields.StateCode,
                SdkMessageProcessingStep.Fields.Description,
                SdkMessageProcessingStep.Fields.SupportedDeployment,
                SdkMessageProcessingStep.Fields.ImpersonatingUserId,
                SdkMessageProcessingStep.Fields.AsyncAutoDelete,
                SdkMessageProcessingStep.Fields.CanBeBypassed,
                SdkMessageProcessingStep.Fields.CanUseReadOnlyConnection,
                SdkMessageProcessingStep.Fields.InvocationSource,
                SdkMessageProcessingStep.Fields.IsHidden,
                SdkMessageProcessingStep.Fields.IsManaged),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression(SdkMessageProcessingStep.Fields.EventHandler, ConditionOperator.Equal, pluginTypeId)
                }
            },
            LinkEntities =
            {
                new LinkEntity(SdkMessageProcessingStep.EntityLogicalName, SdkMessage.EntityLogicalName, SdkMessageProcessingStep.Fields.SdkMessageId, SdkMessage.Fields.SdkMessageId, JoinOperator.Inner)
                {
                    Columns = new ColumnSet(SdkMessage.Fields.Name),
                    EntityAlias = "message"
                },
                new LinkEntity(SdkMessageProcessingStep.EntityLogicalName, SdkMessageFilter.EntityLogicalName, SdkMessageProcessingStep.Fields.SdkMessageFilterId, SdkMessageFilter.Fields.SdkMessageFilterId, JoinOperator.LeftOuter)
                {
                    Columns = new ColumnSet(SdkMessageFilter.Fields.PrimaryObjectTypeCode, SdkMessageFilter.Fields.SecondaryObjectTypeCode),
                    EntityAlias = "filter"
                },
                new LinkEntity(SdkMessageProcessingStep.EntityLogicalName, SystemUser.EntityLogicalName, SdkMessageProcessingStep.Fields.ImpersonatingUserId, SystemUser.Fields.SystemUserId, JoinOperator.LeftOuter)
                {
                    Columns = new ColumnSet(SystemUser.Fields.FullName, SystemUser.Fields.DomainName),
                    EntityAlias = "impersonatinguser"
                }
            },
            Orders = { new OrderExpression(SdkMessageProcessingStep.Fields.Name, OrderType.Ascending) }
        };

        // Exclude hidden steps by default
        if (!options.IncludeHidden)
        {
            query.Criteria.AddCondition(SdkMessageProcessingStep.Fields.IsHidden, ConditionOperator.Equal, false);
        }

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var entities = await RetrieveAllPagesAsync(query, client, cancellationToken);

        return entities.Select(e =>
        {
            var impersonatingUserRef = e.GetAttributeValue<EntityReference>(SdkMessageProcessingStep.Fields.ImpersonatingUserId);
            var impersonatingUserName = e.GetAttributeValue<AliasedValue>($"impersonatinguser.{SystemUser.Fields.FullName}")?.Value?.ToString()
                ?? e.GetAttributeValue<AliasedValue>($"impersonatinguser.{SystemUser.Fields.DomainName}")?.Value?.ToString();

            return new PluginStepInfo
            {
                Id = e.Id,
                Name = e.GetAttributeValue<string>(SdkMessageProcessingStep.Fields.Name) ?? string.Empty,
                Message = e.GetAttributeValue<AliasedValue>($"message.{SdkMessage.Fields.Name}")?.Value?.ToString() ?? string.Empty,
                PrimaryEntity = e.GetAttributeValue<AliasedValue>($"filter.{SdkMessageFilter.Fields.PrimaryObjectTypeCode}")?.Value?.ToString() ?? "none",
                SecondaryEntity = e.GetAttributeValue<AliasedValue>($"filter.{SdkMessageFilter.Fields.SecondaryObjectTypeCode}")?.Value?.ToString(),
                Stage = MapStageFromValue(e.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.Stage)?.Value ?? StagePostOperation),
                Mode = MapModeFromValue(e.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.Mode)?.Value ?? 0),
                ExecutionOrder = e.GetAttributeValue<int>(SdkMessageProcessingStep.Fields.Rank),
                FilteringAttributes = e.GetAttributeValue<string>(SdkMessageProcessingStep.Fields.FilteringAttributes),
                Configuration = e.GetAttributeValue<string>(SdkMessageProcessingStep.Fields.Configuration),
                IsEnabled = e.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.StateCode)?.Value == (int)sdkmessageprocessingstep_statecode.Enabled,
                Description = e.GetAttributeValue<string>(SdkMessageProcessingStep.Fields.Description),
                Deployment = MapDeploymentFromValue(e.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.SupportedDeployment)?.Value ?? 0),
                ImpersonatingUserId = impersonatingUserRef?.Id,
                ImpersonatingUserName = impersonatingUserName,
                AsyncAutoDelete = e.GetAttributeValue<bool?>(SdkMessageProcessingStep.Fields.AsyncAutoDelete) ?? false,
                CanBeBypassed = e.GetAttributeValue<bool?>(SdkMessageProcessingStep.Fields.CanBeBypassed),
                CanUseReadOnlyConnection = e.GetAttributeValue<bool?>(SdkMessageProcessingStep.Fields.CanUseReadOnlyConnection),
                InvocationSource = e.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.InvocationSource)?.Value switch
                {
                    0 => "Parent",
                    1 => "Child",
                    -1 => "Internal",
                    int other => other.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    null => null
                },
                IsHidden = e.GetAttributeValue<BooleanManagedProperty>(SdkMessageProcessingStep.Fields.IsHidden)?.Value ?? false,
                UnavailableProperties = new[]
                {
                    ("name", SdkMessageProcessingStep.Fields.Name),
                    ("message", $"message.{SdkMessage.Fields.Name}"),
                    ("stage", SdkMessageProcessingStep.Fields.Stage),
                    ("mode", SdkMessageProcessingStep.Fields.Mode),
                    ("enabled", SdkMessageProcessingStep.Fields.StateCode),
                    ("executionOrder", SdkMessageProcessingStep.Fields.Rank),
                    ("deployment", SdkMessageProcessingStep.Fields.SupportedDeployment),
                    ("asyncAutoDelete", SdkMessageProcessingStep.Fields.AsyncAutoDelete),
                    ("canBeBypassed", SdkMessageProcessingStep.Fields.CanBeBypassed),
                    ("canUseReadOnlyConnection", SdkMessageProcessingStep.Fields.CanUseReadOnlyConnection),
                    ("invocationSource", SdkMessageProcessingStep.Fields.InvocationSource),
                    ("isHidden", SdkMessageProcessingStep.Fields.IsHidden)
                }.Where(p => !e.Contains(p.Item2)).Select(p => p.Item1).ToHashSet(StringComparer.OrdinalIgnoreCase),
                IsManaged = e.GetAttributeValue<bool?>(SdkMessageProcessingStep.Fields.IsManaged) ?? false
            };
        }).ToList();
    }

    /// <summary>
    /// Lists all images for a processing step.
    /// </summary>
    /// <param name="stepId">The step ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<List<PluginImageInfo>> ListImagesForStepAsync(
        Guid stepId,
        CancellationToken cancellationToken = default)
    {
        var query = new QueryExpression(SdkMessageProcessingStepImage.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                SdkMessageProcessingStepImage.Fields.Name,
                SdkMessageProcessingStepImage.Fields.EntityAlias,
                SdkMessageProcessingStepImage.Fields.ImageType,
                SdkMessageProcessingStepImage.Fields.Attributes1,
                SdkMessageProcessingStepImage.Fields.MessagePropertyName,
                SdkMessageProcessingStepImage.Fields.Description,
                SdkMessageProcessingStepImage.Fields.IsManaged),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression(SdkMessageProcessingStepImage.Fields.SdkMessageProcessingStepId, ConditionOperator.Equal, stepId)
                }
            },
            Orders = { new OrderExpression(SdkMessageProcessingStepImage.Fields.Name, OrderType.Ascending) }
        };

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var entities = await RetrieveAllPagesAsync(query, client, cancellationToken);

        return entities.Select(e => new PluginImageInfo
        {
            Id = e.Id,
            Name = e.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.Name) ?? string.Empty,
            EntityAlias = e.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.EntityAlias),
            ImageType = MapImageTypeFromValue(e.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStepImage.Fields.ImageType)?.Value ?? 0),
            Attributes = e.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.Attributes1),
            MessagePropertyName = e.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.MessagePropertyName),
            Description = e.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.Description),
            UnavailableProperties = new[]
            {
                ("name", SdkMessageProcessingStepImage.Fields.Name),
                ("imageType", SdkMessageProcessingStepImage.Fields.ImageType),
                ("entityAlias", SdkMessageProcessingStepImage.Fields.EntityAlias),
                ("messagePropertyName", SdkMessageProcessingStepImage.Fields.MessagePropertyName)
            }.Where(p => !e.Contains(p.Item2)).Select(p => p.Item1).ToHashSet(StringComparer.OrdinalIgnoreCase),
            IsManaged = e.GetAttributeValue<bool?>(SdkMessageProcessingStepImage.Fields.IsManaged) ?? false
        }).ToList();
    }

    /// <summary>
    /// Lists available SDK messages, optionally filtered by name.
    /// Fetches all pages to ensure complete results.
    /// </summary>
    public async Task<List<string>> ListMessagesAsync(string? filter, CancellationToken cancellationToken = default)
    {
        var query = new QueryExpression(SdkMessage.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(SdkMessage.Fields.Name)
        };

        if (!string.IsNullOrWhiteSpace(filter))
        {
            query.Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression(SdkMessage.Fields.Name, ConditionOperator.Like,
                        $"%{filter}%")
                }
            };
        }

        var messages = new List<string>();
        int pageNumber = 1;
        string? pagingCookie = null;

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            query.PageInfo = new PagingInfo
            {
                Count = 5000,
                PageNumber = pageNumber,
                PagingCookie = pagingCookie
            };

            var results = await RetrieveMultipleAsync(query, client, cancellationToken);

            foreach (var e in results.Entities)
            {
                var name = e.GetAttributeValue<string>(SdkMessage.Fields.Name);
                if (!string.IsNullOrEmpty(name))
                    messages.Add(name);
            }

            if (!results.MoreRecords) break;
            pagingCookie = results.PagingCookie;
            pageNumber++;
        }

        messages.Sort(StringComparer.OrdinalIgnoreCase);
        return messages;
    }

    /// <summary>
    /// Returns attribute metadata for an entity.
    /// </summary>
    public async Task<List<AttributeMetadataInfo>> ListEntityAttributesAsync(
        string entityLogicalName,
        CancellationToken cancellationToken = default)
    {
        var request = new RetrieveEntityRequest
        {
            LogicalName = entityLogicalName.ToLowerInvariant(),
            EntityFilters = EntityFilters.Attributes,
            RetrieveAsIfPublished = false
        };

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        RetrieveEntityResponse response;
        try
        {
            response = (RetrieveEntityResponse)await ExecuteAsync(request, client, cancellationToken);
        }
        // ObjectDoesNotExist: the code Dataverse gives for an unknown table, whatever the user's language.
        catch (FaultException<OrganizationServiceFault> ex) when (ex.Detail?.ErrorCode == unchecked((int)0x80040217))
        {
            throw new PpdsException(ErrorCodes.Operation.NotFound, $"There is no table named '{entityLogicalName}'.", ex);
        }

        return response.EntityMetadata.Attributes
            // Dataverse fills these in from another column (the name of a lookup or choice), so a step cannot filter on them.
            .Where(a => string.IsNullOrEmpty(a.AttributeOf))
            .Select(a => new AttributeMetadataInfo(
                a.LogicalName,
                a.DisplayName?.UserLocalizedLabel?.Label ?? a.LogicalName,
                a.AttributeType?.ToString() ?? "Unknown"))
            .OrderBy(a => a.LogicalName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    #endregion

    #region Lookup Operations

    /// <summary>
    /// Gets an assembly by name. A name that matches more than one assembly (for example two versions
    /// registered side by side) is refused rather than resolved to the first row (GH #2018).
    /// </summary>
    /// <param name="name">The assembly name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="PpdsException">
    /// <see cref="ErrorCodes.Validation.InvalidValue"/> when the name matches more than one assembly; the message
    /// lists each candidate's id and version.
    /// </exception>
    public async Task<PluginAssemblyInfo?> GetAssemblyByNameAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new PpdsException(ErrorCodes.Validation.InvalidValue, "An assembly name is required.");

        // Use IncludeMicrosoft: true to search all assemblies including Microsoft.* when looking up by exact name
        var assemblies = await ListAssembliesAsync(name, new PluginListOptions(IncludeHidden: true, IncludeMicrosoft: true), cancellationToken);
        if (assemblies.Count == 0)
            return null;

        if (assemblies.Count == 1)
        {
            // Retain the ordinary visibility filter for selection. A hidden assembly contributes to ambiguity
            // but must never become a writable target solely because it was counted.
            var visible = await ListAssembliesAsync(name, new PluginListOptions(IncludeMicrosoft: true), cancellationToken);
            if (visible.Count == 0)
                return null;
            if (visible.Count == 1 && visible[0].Id == assemblies[0].Id)
                return visible[0];

            throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                $"Assembly name '{name}' changed during lookup. Retry before selecting an assembly.");
        }

        // Every page was read, so the list is complete.
        throw PluginNameAmbiguity.Create(
            "Assembly",
            name,
            assemblies.Select(a => (a.Id, DescribeAssemblyCandidate(a.Id, a.Version))).ToList(),
            moreRecords: false,
            plural: "assemblies",
            retryHint: AssemblyRetryHint);
    }

    /// <summary>
    /// The advice in the refusal for an assembly name that matches several assemblies. Commands that take an
    /// assembly argument also take its id; deploy, diff, clean and an assembly upload select by name only.
    /// </summary>
    internal const string AssemblyRetryHint =
        "Use the id of the one you mean where the command takes one; deploy, diff, clean, register assembly and " +
        "update assembly select an assembly by name only and stop here";

    private static string DescribeAssemblyCandidate(Guid id, string? version)
        => string.IsNullOrEmpty(version) ? id.ToString() : $"{id} (version {version})";

    /// <summary>
    /// Gets a plugin package by name or unique name.
    /// </summary>
    /// <param name="name">The package name or unique name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<PluginPackageInfo?> GetPackageByNameAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        // Use IncludeMicrosoft: true to search all packages including Microsoft.* when looking up by exact name
        var packages = await ListPackagesAsync(name, new PluginListOptions(IncludeMicrosoft: true), cancellationToken);
        return SelectExactPackage(packages, name);
    }

    /// <summary>
    /// Gets an assembly by ID.
    /// </summary>
    /// <param name="id">The assembly ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<PluginAssemblyInfo?> GetAssemblyByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var query = new QueryExpression(PluginAssembly.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                PluginAssembly.Fields.Name,
                PluginAssembly.Fields.Version,
                PluginAssembly.Fields.PublicKeyToken,
                PluginAssembly.Fields.IsolationMode,
                PluginAssembly.Fields.SourceType,
                PluginAssembly.Fields.IsManaged,
                PluginAssembly.Fields.IsHidden,
                PluginAssembly.Fields.PackageId,
                PluginAssembly.Fields.CreatedOn,
                PluginAssembly.Fields.ModifiedOn),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression(PluginAssembly.Fields.PluginAssemblyId, ConditionOperator.Equal, id)
                }
            }
        };

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var results = await RetrieveMultipleAsync(query, client, cancellationToken);
        var entity = results.Entities.FirstOrDefault();

        if (entity == null) return null;

        return new PluginAssemblyInfo
        {
            Id = entity.Id,
            Name = entity.GetAttributeValue<string>(PluginAssembly.Fields.Name) ?? string.Empty,
            Version = entity.GetAttributeValue<string>(PluginAssembly.Fields.Version),
            PublicKeyToken = entity.GetAttributeValue<string>(PluginAssembly.Fields.PublicKeyToken),
            IsolationMode = entity.GetAttributeValue<OptionSetValue>(PluginAssembly.Fields.IsolationMode)?.Value ?? (int)pluginassembly_isolationmode.Sandbox,
            SourceType = entity.GetAttributeValue<OptionSetValue>(PluginAssembly.Fields.SourceType)?.Value ?? (int)pluginassembly_sourcetype.Database,
            IsManaged = RequireProtectionFlag(entity, PluginAssembly.Fields.IsManaged),
            IsHidden = RequireProtectionFlag(entity, PluginAssembly.Fields.IsHidden, managedProperty: true),
            PackageId = entity.GetAttributeValue<EntityReference>(PluginAssembly.Fields.PackageId)?.Id,
            CreatedOn = entity.GetAttributeValue<DateTime?>(PluginAssembly.Fields.CreatedOn),
            ModifiedOn = entity.GetAttributeValue<DateTime?>(PluginAssembly.Fields.ModifiedOn)
        };
    }

    /// <summary>
    /// Gets a plugin package by ID.
    /// </summary>
    /// <param name="id">The package ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<PluginPackageInfo?> GetPackageByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var query = new QueryExpression(PluginPackage.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                PluginPackage.Fields.Name,
                PluginPackage.Fields.UniqueName,
                PluginPackage.Fields.Version,
                PluginPackage.Fields.IsManaged,
                PluginPackage.Fields.CreatedOn,
                PluginPackage.Fields.ModifiedOn),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression(PluginPackage.Fields.PluginPackageId, ConditionOperator.Equal, id)
                }
            }
        };

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var results = await RetrieveMultipleAsync(query, client, cancellationToken);
        var entity = results.Entities.FirstOrDefault();

        if (entity == null) return null;

        return new PluginPackageInfo
        {
            Id = entity.Id,
            Name = entity.GetAttributeValue<string>(PluginPackage.Fields.Name) ?? string.Empty,
            UniqueName = entity.GetAttributeValue<string>(PluginPackage.Fields.UniqueName),
            Version = entity.GetAttributeValue<string>(PluginPackage.Fields.Version),
            IsManaged = RequireProtectionFlag(entity, PluginPackage.Fields.IsManaged),
            CreatedOn = entity.GetAttributeValue<DateTime?>(PluginPackage.Fields.CreatedOn),
            ModifiedOn = entity.GetAttributeValue<DateTime?>(PluginPackage.Fields.ModifiedOn)
        };
    }

    /// <summary>
    /// Gets a plugin type by name or ID.
    /// </summary>
    /// <param name="nameOrId">The plugin type name or ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<PluginTypeInfo?> GetPluginTypeByNameOrIdAsync(
        string nameOrId,
        CancellationToken cancellationToken = default)
    {
        var query = new QueryExpression(PluginType.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                PluginType.Fields.TypeName,
                PluginType.Fields.FriendlyName,
                PluginType.Fields.Name,
                PluginType.Fields.PluginAssemblyId,
                PluginType.Fields.IsManaged,
                PluginType.Fields.CreatedOn,
                PluginType.Fields.ModifiedOn),
            LinkEntities =
            {
                new LinkEntity(PluginType.EntityLogicalName, PluginAssembly.EntityLogicalName, PluginType.Fields.PluginAssemblyId, PluginAssembly.Fields.PluginAssemblyId, JoinOperator.Inner)
                {
                    Columns = new ColumnSet(PluginAssembly.Fields.Name, PluginAssembly.Fields.Version),
                    EntityAlias = "assembly"
                }
            }
        };

        var byId = RecordIdText.TryParse(nameOrId, out var id);
        if (byId)
        {
            query.Criteria.AddCondition(PluginType.Fields.PluginTypeId, ConditionOperator.Equal, id);
        }
        else
        {
            query.Criteria.AddCondition(PluginType.Fields.TypeName, ConditionOperator.Equal, nameOrId);
        }

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var results = await RetrieveMultipleAsync(query, client, cancellationToken);
        var entity = byId
            ? results.Entities.FirstOrDefault()
            : SelectSinglePluginTypeMatch(results, nameOrId);

        if (entity == null) return null;

        return new PluginTypeInfo
        {
            Id = entity.Id,
            TypeName = entity.GetAttributeValue<string>(PluginType.Fields.TypeName) ?? string.Empty,
            FriendlyName = entity.GetAttributeValue<string>(PluginType.Fields.FriendlyName),
            AssemblyId = entity.GetAttributeValue<EntityReference>(PluginType.Fields.PluginAssemblyId)?.Id,
            AssemblyName = entity.GetAttributeValue<AliasedValue>($"assembly.{PluginAssembly.Fields.Name}")?.Value?.ToString(),
            IsManaged = RequireProtectionFlag(entity, PluginType.Fields.IsManaged),
            CreatedOn = entity.GetAttributeValue<DateTime?>(PluginType.Fields.CreatedOn),
            ModifiedOn = entity.GetAttributeValue<DateTime?>(PluginType.Fields.ModifiedOn)
        };
    }

    /// <summary>
    /// Gets a processing step by name or ID.
    /// </summary>
    /// <param name="nameOrId">The step name or ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<PluginStepInfo?> GetStepByNameOrIdAsync(
        string nameOrId,
        CancellationToken cancellationToken = default)
    {
        var query = new QueryExpression(SdkMessageProcessingStep.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                SdkMessageProcessingStep.Fields.Name,
                SdkMessageProcessingStep.Fields.Stage,
                SdkMessageProcessingStep.Fields.Mode,
                SdkMessageProcessingStep.Fields.Rank,
                SdkMessageProcessingStep.Fields.FilteringAttributes,
                SdkMessageProcessingStep.Fields.Configuration,
                SdkMessageProcessingStep.Fields.StateCode,
                SdkMessageProcessingStep.Fields.Description,
                SdkMessageProcessingStep.Fields.SupportedDeployment,
                SdkMessageProcessingStep.Fields.ImpersonatingUserId,
                SdkMessageProcessingStep.Fields.AsyncAutoDelete,
                SdkMessageProcessingStep.Fields.CanBeBypassed,
                SdkMessageProcessingStep.Fields.CanUseReadOnlyConnection,
                SdkMessageProcessingStep.Fields.SdkMessageProcessingStepSecureConfigId,
                SdkMessageProcessingStep.Fields.EventHandler,
                SdkMessageProcessingStep.Fields.IsHidden,
                SdkMessageProcessingStep.Fields.IsManaged,
                SdkMessageProcessingStep.Fields.IsCustomizable,
                SdkMessageProcessingStep.Fields.CreatedOn,
                SdkMessageProcessingStep.Fields.ModifiedOn),
            LinkEntities =
            {
                new LinkEntity(SdkMessageProcessingStep.EntityLogicalName, SdkMessage.EntityLogicalName, SdkMessageProcessingStep.Fields.SdkMessageId, SdkMessage.Fields.SdkMessageId, JoinOperator.Inner)
                {
                    Columns = new ColumnSet(SdkMessage.Fields.Name),
                    EntityAlias = "message"
                },
                new LinkEntity(SdkMessageProcessingStep.EntityLogicalName, SdkMessageFilter.EntityLogicalName, SdkMessageProcessingStep.Fields.SdkMessageFilterId, SdkMessageFilter.Fields.SdkMessageFilterId, JoinOperator.LeftOuter)
                {
                    Columns = new ColumnSet(SdkMessageFilter.Fields.PrimaryObjectTypeCode, SdkMessageFilter.Fields.SecondaryObjectTypeCode),
                    EntityAlias = "filter"
                },
                new LinkEntity(SdkMessageProcessingStep.EntityLogicalName, SystemUser.EntityLogicalName, SdkMessageProcessingStep.Fields.ImpersonatingUserId, SystemUser.Fields.SystemUserId, JoinOperator.LeftOuter)
                {
                    Columns = new ColumnSet(SystemUser.Fields.FullName, SystemUser.Fields.DomainName),
                    EntityAlias = "impersonatinguser"
                },
                new LinkEntity(SdkMessageProcessingStep.EntityLogicalName, PluginType.EntityLogicalName, SdkMessageProcessingStep.Fields.EventHandler, PluginType.Fields.PluginTypeId, JoinOperator.LeftOuter)
                {
                    Columns = new ColumnSet(PluginType.Fields.TypeName),
                    EntityAlias = "plugintype"
                }
            }
        };

        var byId = Guid.TryParse(nameOrId, out var id);
        if (byId)
        {
            query.Criteria.AddCondition(SdkMessageProcessingStep.Fields.SdkMessageProcessingStepId, ConditionOperator.Equal, id);
        }
        else
        {
            query.Criteria.AddCondition(SdkMessageProcessingStep.Fields.Name, ConditionOperator.Equal, nameOrId);
        }

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var results = await RetrieveMultipleAsync(query, client, cancellationToken);
        var entity = byId
            ? results.Entities.FirstOrDefault()
            : SelectSingleNameMatch(results, "Step", nameOrId, DescribeStepCandidate);

        if (entity == null) return null;

        var impersonatingUserRef = entity.GetAttributeValue<EntityReference>(SdkMessageProcessingStep.Fields.ImpersonatingUserId);
        var impersonatingUserName = entity.GetAttributeValue<AliasedValue>($"impersonatinguser.{SystemUser.Fields.FullName}")?.Value?.ToString()
            ?? entity.GetAttributeValue<AliasedValue>($"impersonatinguser.{SystemUser.Fields.DomainName}")?.Value?.ToString();

        return new PluginStepInfo
        {
            Id = entity.Id,
            Name = entity.GetAttributeValue<string>(SdkMessageProcessingStep.Fields.Name) ?? string.Empty,
            Message = entity.GetAttributeValue<AliasedValue>($"message.{SdkMessage.Fields.Name}")?.Value?.ToString() ?? string.Empty,
            PrimaryEntity = entity.GetAttributeValue<AliasedValue>($"filter.{SdkMessageFilter.Fields.PrimaryObjectTypeCode}")?.Value?.ToString() ?? "none",
            SecondaryEntity = entity.GetAttributeValue<AliasedValue>($"filter.{SdkMessageFilter.Fields.SecondaryObjectTypeCode}")?.Value?.ToString(),
            Stage = MapStageFromValue(entity.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.Stage)?.Value ?? StagePostOperation),
            Mode = MapModeFromValue(entity.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.Mode)?.Value ?? 0),
            ExecutionOrder = entity.GetAttributeValue<int>(SdkMessageProcessingStep.Fields.Rank),
            FilteringAttributes = entity.GetAttributeValue<string>(SdkMessageProcessingStep.Fields.FilteringAttributes),
            Configuration = entity.GetAttributeValue<string>(SdkMessageProcessingStep.Fields.Configuration),
            IsEnabled = entity.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.StateCode)?.Value == (int)sdkmessageprocessingstep_statecode.Enabled,
            Description = entity.GetAttributeValue<string>(SdkMessageProcessingStep.Fields.Description),
            Deployment = MapDeploymentFromValue(entity.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.SupportedDeployment)?.Value ?? 0),
            ImpersonatingUserId = impersonatingUserRef?.Id,
            ImpersonatingUserName = impersonatingUserName,
            AsyncAutoDelete = entity.GetAttributeValue<bool?>(SdkMessageProcessingStep.Fields.AsyncAutoDelete) ?? false,
            CanBeBypassed = entity.GetAttributeValue<bool?>(SdkMessageProcessingStep.Fields.CanBeBypassed),
            CanUseReadOnlyConnection = entity.GetAttributeValue<bool?>(SdkMessageProcessingStep.Fields.CanUseReadOnlyConnection),
            HasSecureConfiguration = entity.GetAttributeValue<EntityReference>(SdkMessageProcessingStep.Fields.SdkMessageProcessingStepSecureConfigId) is not null,
            PluginTypeId = entity.GetAttributeValue<EntityReference>(SdkMessageProcessingStep.Fields.EventHandler)?.Id,
            PluginTypeName = entity.GetAttributeValue<AliasedValue>($"plugintype.{PluginType.Fields.TypeName}")?.Value?.ToString(),
            IsHidden = entity.GetAttributeValue<BooleanManagedProperty>(SdkMessageProcessingStep.Fields.IsHidden)?.Value ?? false,
            UnavailableProperties = new[]
            {
                ("message", $"message.{SdkMessage.Fields.Name}"),
                ("stage", SdkMessageProcessingStep.Fields.Stage),
                ("mode", SdkMessageProcessingStep.Fields.Mode),
                ("isHidden", SdkMessageProcessingStep.Fields.IsHidden),
                ("isManaged", SdkMessageProcessingStep.Fields.IsManaged),
                ("isCustomizable", SdkMessageProcessingStep.Fields.IsCustomizable)
            }.Where(p => !entity.Contains(p.Item2) || entity[p.Item2] is null).Select(p => p.Item1).ToHashSet(StringComparer.OrdinalIgnoreCase),
            IsManaged = entity.GetAttributeValue<bool?>(SdkMessageProcessingStep.Fields.IsManaged) ?? false,
            IsCustomizable = GetBooleanManagedProperty(entity, SdkMessageProcessingStep.Fields.IsCustomizable),
            CreatedOn = entity.GetAttributeValue<DateTime?>(SdkMessageProcessingStep.Fields.CreatedOn),
            ModifiedOn = entity.GetAttributeValue<DateTime?>(SdkMessageProcessingStep.Fields.ModifiedOn)
        };
    }

    /// <summary>
    /// Gets a step image by name or ID.
    /// </summary>
    /// <param name="nameOrId">The image name or ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<PluginImageInfo?> GetImageByNameOrIdAsync(
        string nameOrId,
        CancellationToken cancellationToken = default)
    {
        var query = new QueryExpression(SdkMessageProcessingStepImage.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                SdkMessageProcessingStepImage.Fields.Name,
                SdkMessageProcessingStepImage.Fields.EntityAlias,
                SdkMessageProcessingStepImage.Fields.ImageType,
                SdkMessageProcessingStepImage.Fields.Attributes1,
                SdkMessageProcessingStepImage.Fields.MessagePropertyName,
                SdkMessageProcessingStepImage.Fields.Description,
                SdkMessageProcessingStepImage.Fields.SdkMessageProcessingStepId,
                SdkMessageProcessingStepImage.Fields.IsManaged,
                SdkMessageProcessingStepImage.Fields.IsCustomizable,
                SdkMessageProcessingStepImage.Fields.CreatedOn,
                SdkMessageProcessingStepImage.Fields.ModifiedOn),
            LinkEntities =
            {
                new LinkEntity(SdkMessageProcessingStepImage.EntityLogicalName, SdkMessageProcessingStep.EntityLogicalName, SdkMessageProcessingStepImage.Fields.SdkMessageProcessingStepId, SdkMessageProcessingStep.Fields.SdkMessageProcessingStepId, JoinOperator.LeftOuter)
                {
                    Columns = new ColumnSet(SdkMessageProcessingStep.Fields.Name),
                    EntityAlias = "step"
                }
            }
        };

        var byId = Guid.TryParse(nameOrId, out var id);
        if (byId)
        {
            query.Criteria.AddCondition(SdkMessageProcessingStepImage.Fields.SdkMessageProcessingStepImageId, ConditionOperator.Equal, id);
        }
        else
        {
            query.Criteria.AddCondition(SdkMessageProcessingStepImage.Fields.Name, ConditionOperator.Equal, nameOrId);
        }

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var results = await RetrieveMultipleAsync(query, client, cancellationToken);
        var entity = byId
            ? results.Entities.FirstOrDefault()
            : SelectSingleNameMatch(results, "Image", nameOrId, DescribeImageCandidate);

        if (entity == null) return null;

        return new PluginImageInfo
        {
            Id = entity.Id,
            Name = entity.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.Name) ?? string.Empty,
            EntityAlias = entity.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.EntityAlias),
            ImageType = MapImageTypeFromValue(entity.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStepImage.Fields.ImageType)?.Value ?? 0),
            Attributes = entity.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.Attributes1),
            MessagePropertyName = entity.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.MessagePropertyName),
            Description = entity.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.Description),
            StepId = entity.GetAttributeValue<EntityReference>(SdkMessageProcessingStepImage.Fields.SdkMessageProcessingStepId)?.Id,
            StepName = entity.GetAttributeValue<AliasedValue>($"step.{SdkMessageProcessingStep.Fields.Name}")?.Value?.ToString(),
            UnavailableProperties = new[]
            {
                ("name", SdkMessageProcessingStepImage.Fields.Name),
                ("imageType", SdkMessageProcessingStepImage.Fields.ImageType),
                ("isManaged", SdkMessageProcessingStepImage.Fields.IsManaged),
                ("isCustomizable", SdkMessageProcessingStepImage.Fields.IsCustomizable)
            }.Where(p => !entity.Contains(p.Item2) || entity[p.Item2] is null).Select(p => p.Item1).ToHashSet(StringComparer.OrdinalIgnoreCase),
            IsManaged = entity.GetAttributeValue<bool?>(SdkMessageProcessingStepImage.Fields.IsManaged) ?? false,
            IsCustomizable = GetBooleanManagedProperty(entity, SdkMessageProcessingStepImage.Fields.IsCustomizable),
            CreatedOn = entity.GetAttributeValue<DateTime?>(SdkMessageProcessingStepImage.Fields.CreatedOn),
            ModifiedOn = entity.GetAttributeValue<DateTime?>(SdkMessageProcessingStepImage.Fields.ModifiedOn)
        };
    }

    /// <summary>
    /// Returns the only row a step or image name matched, or null when it matched none.
    /// A name that matches more than one row is refused rather than resolved to whichever row
    /// Dataverse returned first (GH #1714): the caller would otherwise read, change or delete a
    /// record the user did not mean. Matching itself is Dataverse's <c>Equal</c> condition on
    /// <c>name</c>; PPDS compares nothing itself, so case, accents and trailing spaces follow the
    /// server's comparison rules. Only the first page of matches is read.
    /// </summary>
    /// <exception cref="PpdsException">
    /// <see cref="ErrorCodes.Validation.InvalidValue"/> (CLI exit code 3) when the name matched several rows;
    /// see <see cref="PluginNameAmbiguity.Create"/> for the message and context.
    /// </exception>
    private static Entity? SelectSingleNameMatch(
        EntityCollection results,
        string kind,
        string name,
        Func<Entity, string> describeCandidate,
        string? plural = null,
        string? retryHint = null)
    {
        if (results.Entities.Count <= 1 && !results.MoreRecords)
            return results.Entities.FirstOrDefault();

        throw PluginNameAmbiguity.Create(
            kind,
            name,
            results.Entities.Select(e => (e.Id, describeCandidate(e))).ToList(),
            results.MoreRecords,
            plural,
            retryHint);
    }

    /// <summary>
    /// Returns the only plug-in type a type name matched, or null when none matched. A type name is unique only
    /// inside its assembly, so side-by-side assembly versions, or two assemblies with the same namespace, give it
    /// twice; that is refused with each candidate's assembly and version (GH #2018).
    /// </summary>
    private static Entity? SelectSinglePluginTypeMatch(EntityCollection results, string typeName)
        => SelectSingleNameMatch(results, "Plugin type", typeName, DescribePluginTypeCandidate,
            retryHint: "Use the id of the one you mean, or name its assembly where the command takes one");

    private static string DescribePluginTypeCandidate(Entity type)
    {
        var assemblyName = type.GetAttributeValue<AliasedValue>($"assembly.{PluginAssembly.Fields.Name}")?.Value?.ToString();
        var assemblyVersion = type.GetAttributeValue<AliasedValue>($"assembly.{PluginAssembly.Fields.Version}")?.Value?.ToString();
        var assemblyId = type.GetAttributeValue<EntityReference>(PluginType.Fields.PluginAssemblyId)?.Id;

        if (string.IsNullOrEmpty(assemblyName))
            return assemblyId is null ? type.Id.ToString() : $"{type.Id} (assembly {assemblyId})";

        return string.IsNullOrEmpty(assemblyVersion)
            ? $"{type.Id} (assembly '{assemblyName}')"
            : $"{type.Id} (assembly '{assemblyName}' version {assemblyVersion})";
    }

    private static string DescribeStepCandidate(Entity step)
    {
        var message = step.GetAttributeValue<AliasedValue>($"message.{SdkMessage.Fields.Name}")?.Value?.ToString();
        var entity = step.GetAttributeValue<AliasedValue>($"filter.{SdkMessageFilter.Fields.PrimaryObjectTypeCode}")?.Value?.ToString() ?? "none";
        var pluginType = step.GetAttributeValue<AliasedValue>($"plugintype.{PluginType.Fields.TypeName}")?.Value?.ToString();

        var details = new List<string>();
        if (!string.IsNullOrEmpty(message)) details.Add($"{message} of {entity}");
        if (!string.IsNullOrEmpty(pluginType)) details.Add($"plugin type {pluginType}");

        return details.Count == 0 ? step.Id.ToString() : $"{step.Id} ({string.Join(", ", details)})";
    }

    private static string DescribeImageCandidate(Entity image)
    {
        var stepId = image.GetAttributeValue<EntityReference>(SdkMessageProcessingStepImage.Fields.SdkMessageProcessingStepId)?.Id;
        var stepName = image.GetAttributeValue<AliasedValue>($"step.{SdkMessageProcessingStep.Fields.Name}")?.Value?.ToString();

        if (stepId is null)
            return image.Id.ToString();

        return string.IsNullOrEmpty(stepName)
            ? $"{image.Id} (step {stepId})"
            : $"{image.Id} (step '{stepName}' {stepId})";
    }

    /// <summary>
    /// Gets the SDK message ID for a message name.
    /// </summary>
    /// <param name="messageName">The message name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<Guid?> GetSdkMessageIdAsync(
        string messageName,
        CancellationToken cancellationToken = default)
    {
        var query = new QueryExpression(SdkMessage.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(SdkMessage.Fields.SdkMessageId),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression(SdkMessage.Fields.Name, ConditionOperator.Equal, messageName)
                }
            }
        };

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var results = await RetrieveMultipleAsync(query, client, cancellationToken);
        return results.Entities.FirstOrDefault()?.Id;
    }

    /// <summary>
    /// Gets the SDK message filter ID for a message and entity combination.
    /// </summary>
    /// <param name="messageId">The message ID.</param>
    /// <param name="primaryEntity">The primary entity logical name.</param>
    /// <param name="secondaryEntity">Optional secondary entity logical name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<Guid?> GetSdkMessageFilterIdAsync(
        Guid messageId,
        string primaryEntity,
        string? secondaryEntity = null,
        CancellationToken cancellationToken = default)
    {
        var query = new QueryExpression(SdkMessageFilter.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(SdkMessageFilter.Fields.SdkMessageFilterId),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression(SdkMessageFilter.Fields.SdkMessageId, ConditionOperator.Equal, messageId),
                    new ConditionExpression(SdkMessageFilter.Fields.PrimaryObjectTypeCode, ConditionOperator.Equal, primaryEntity)
                }
            }
        };

        if (!string.IsNullOrEmpty(secondaryEntity))
        {
            query.Criteria.AddCondition(SdkMessageFilter.Fields.SecondaryObjectTypeCode, ConditionOperator.Equal, secondaryEntity);
        }

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        try
        {
            var results = await RetrieveMultipleAsync(query, client, cancellationToken);
            return results.Entities.FirstOrDefault()?.Id;
        }
        // Dataverse refuses the query for a table it does not have, instead of finding no row (GH #2314).
        catch (FaultException<OrganizationServiceFault> ex) when (IsUnknownTable(ex, primaryEntity) || IsUnknownTable(ex, secondaryEntity))
        {
            return null;
        }
    }

    private static bool IsUnknownTable(Exception fault, string? table) => !string.IsNullOrEmpty(table) &&
        fault.Message.Contains("MetadataCache", StringComparison.Ordinal) &&
        fault.Message.Contains($"'{table}'", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Formats the error for a message/entity combination that has no SDK message filter row —
    /// i.e. <see cref="GetSdkMessageFilterIdAsync"/> returned null although an entity was specified.
    /// Registering the step anyway would silently create a GLOBAL step (no filter) that fires on
    /// every occurrence of the message. Shared by deploy/diff/register/RPC so the failure reads
    /// identically on every surface.
    /// </summary>
    public static string DescribeMissingMessageFilter(string message, string primaryEntity, string? secondaryEntity = null)
    {
        var hasPrimary = PluginStepIdentity.IsEntitySpecified(primaryEntity);
        var hasSecondary = PluginStepIdentity.IsEntitySpecified(secondaryEntity);
        var combination = (hasPrimary, hasSecondary) switch
        {
            (true, true) => $"entity '{primaryEntity}' with secondary entity '{secondaryEntity}'",
            (false, true) => $"secondary entity '{secondaryEntity}'",
            (true, false) => $"entity '{primaryEntity}'",
            _ => "the global message"
        };
        return $"No SDK message filter exists for message '{message}' on {combination}. " +
               "Check the entity logical name; if the step is meant to be global, set entity to 'none'.";
    }

    #endregion

    #region Create Operations

    /// <summary>
    /// Creates or updates a plugin assembly (for classic DLL assemblies only).
    /// For NuGet packages, use <see cref="UpsertPackageAsync"/> instead.
    /// </summary>
    /// <param name="name">The assembly name.</param>
    /// <param name="content">The assembly DLL content.</param>
    /// <param name="solutionName">Optional solution to add the assembly to.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <remarks>
    /// The assembly to update is chosen by name alone: no registered assembly with the name creates one, exactly
    /// one is updated, and more than one (for example versions registered side by side) is refused before
    /// anything is written (GH #2018).
    /// </remarks>
    public async Task<Guid> UpsertAssemblyAsync(
        string name,
        byte[] content,
        string? solutionName = null,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.assembly.upsert");
        // Refuses a name shared by several assemblies (Validation.InvalidValue) before any write.
        var existing = await GetAssemblyByNameAsync(name, cancellationToken);
        if (!string.IsNullOrEmpty(solutionName)) await RequireUnmanagedSolutionAsync(solutionName, cancellationToken);

        if (existing != null)
        {
            EnsureFileIsAssembly(content, name);
            // Only the new build is written: the registered name, isolation mode and source type stay as they are.
            var update = new PluginAssembly { Id = existing.Id, Content = Convert.ToBase64String(content) };
            await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
            await SendUploadAsync("assembly", async () => { await UpdateAsync(update, client, cancellationToken); return existing.Id; });

            // Add to solution even on update (handles case where component exists but isn't in solution)
            if (!string.IsNullOrEmpty(solutionName))
            {
                await AddToSolutionAsync(existing.Id, ComponentTypePluginAssembly, solutionName, cancellationToken);
            }

            return existing.Id;
        }
        else
        {
            var entity = new PluginAssembly
            {
                Name = name,
                Content = Convert.ToBase64String(content),
                IsolationMode = pluginassembly_isolationmode.Sandbox,
                SourceType = pluginassembly_sourcetype.Database
            };
            await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
            var id = await SendUploadAsync("assembly", () => CreateAsync(entity, client, cancellationToken));
            if (!string.IsNullOrEmpty(solutionName))
                await AddToSolutionAsync(id, ComponentTypePluginAssembly, solutionName, cancellationToken);
            return id;
        }
    }

    /// <inheritdoc />
    public async Task<Guid> UpdateAssemblyContentAsync(
        Guid assemblyId,
        byte[] content,
        string? solutionName = null,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.assembly.upsert");

        if (assemblyId == Guid.Empty)
            throw new PpdsException(ErrorCodes.Validation.RequiredField, "The ID of the plugin assembly to update is required.");

        // Chosen by ID, never by name: the update reaches the record the caller selected even when
        // other assemblies (for example side-by-side versions) share its name (GH #2142).
        var existing = await GetAssemblyByIdAsync(assemblyId, cancellationToken);
        if (existing is null || existing.Id != assemblyId)
            throw new PpdsException(ErrorCodes.Plugin.NotFound,
                "The selected plugin assembly was not found. Refresh the list and select it again.");

        if (existing.IsManaged)
            throw new PpdsException(ErrorCodes.Validation.InvalidValue, "Managed plugin assemblies cannot be updated directly.");

        if (existing.PackageId.HasValue)
            throw new PpdsException(ErrorCodes.Operation.NotSupported,
                $"Assembly '{existing.Name}' belongs to a plugin package and cannot be updated on its own. Update the package instead.");

        EnsureFileIsAssembly(content, existing.Name);

        if (!string.IsNullOrEmpty(solutionName)) await RequireUnmanagedSolutionAsync(solutionName, cancellationToken);

        // Only the binary is sent: the record keeps its own name, isolation mode and source type.
        var entity = new PluginAssembly
        {
            Id = existing.Id,
            Content = Convert.ToBase64String(content)
        };

        await using (var client = await _pool.GetClientAsync(cancellationToken: cancellationToken))
        {
            await SendUploadAsync("assembly", async () => { await UpdateAsync(entity, client, cancellationToken); return existing.Id; });
        }

        if (!string.IsNullOrEmpty(solutionName))
        {
            await AddToSolutionAsync(existing.Id, ComponentTypePluginAssembly, solutionName, cancellationToken);
        }

        return existing.Id;
    }

    /// <summary>
    /// Refuses a file that is not the named assembly (GH #2286).
    /// </summary>
    /// <remarks>
    /// Dataverse refuses to replace an assembly with another one. It creates a new assembly under the name in
    /// the file, not the name sent, so deploy checks a new assembly too: it would not find it again by its name.
    /// </remarks>
    internal static void EnsureFileIsAssembly(byte[] content, string expectedName)
    {
        var fileAssemblyName = ReadAssemblyName(content);
        if (!string.Equals(fileAssemblyName, expectedName, StringComparison.OrdinalIgnoreCase))
            throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                $"The file is assembly '{fileAssemblyName}', not assembly '{expectedName}'. Nothing was uploaded. " +
                $"Choose the file built as '{expectedName}'.");
    }

    /// <summary>
    /// Sends an upload and reports a refusal by Dataverse with its reason (GH #2162). Throttling and every other
    /// failure keep their own type, so they are still reported as what they are.
    /// </summary>
    private static async Task<Guid> SendUploadAsync(string what, Func<Task<Guid>> send)
    {
        try
        {
            return await send();
        }
        catch (FaultException<OrganizationServiceFault> ex)
            when (!ServiceProtectionException.IsServiceProtectionError(ex.Detail?.ErrorCode ?? 0))
        {
            throw new PpdsException(ErrorCodes.Plugin.UploadRefused, $"Dataverse refused the {what}: {DataverseRefusal.Text(ex)}", ex);
        }
    }

    /// <summary>
    /// Reads the simple assembly name from a .NET assembly's metadata, without loading it.
    /// </summary>
    internal static string ReadAssemblyName(byte[] content)
    {
        try
        {
            using var stream = new MemoryStream(content, writable: false);
            using var peReader = new System.Reflection.PortableExecutable.PEReader(stream);
            if (peReader.HasMetadata)
            {
                var reader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(peReader);
                if (reader.IsAssembly)
                {
                    var name = reader.GetString(reader.GetAssemblyDefinition().Name);
                    if (!string.IsNullOrWhiteSpace(name))
                        return name;
                }
            }
        }
        catch (BadImageFormatException)
        {
            // Reported below as a file that is not a .NET assembly.
        }

        throw new PpdsException(ErrorCodes.Validation.InvalidValue,
            "The file is not a .NET assembly. Choose the plug-in assembly's .dll file.");
    }

    /// <summary>
    /// Creates or updates a plugin package (for NuGet packages).
    /// </summary>
    /// <param name="packageName">The expected package name. It must match the root .nuspec ID.</param>
    /// <param name="nupkgContent">The raw .nupkg file content.</param>
    /// <param name="solutionName">Solution to add the package to.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The package ID.</returns>
    public async Task<Guid> UpsertPackageAsync(
        string packageName,
        byte[] nupkgContent,
        string? solutionName = null,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.package.upsert");
        var metadata = PluginPackageMetadataReader.Read(nupkgContent);
        if (!string.Equals(packageName, metadata.Id, StringComparison.OrdinalIgnoreCase))
        {
            throw new PpdsException(
                ErrorCodes.Validation.InvalidValue,
                $"Package name '{packageName}' does not match the root .nuspec ID '{metadata.Id}'.");
        }

        var resolution = await ResolvePackageAsync(nupkgContent, solutionName,
            cancellationToken: cancellationToken);
        var id = await UpsertResolvedPackageAsync(resolution, nupkgContent, cancellationToken);
        await VerifyUploadedPackageAsync(resolution, id, cancellationToken);
        return id;
    }

    /// <summary>
    /// Gets the assembly ID for an assembly that is part of a plugin package.
    /// </summary>
    /// <param name="packageId">The package ID.</param>
    /// <param name="assemblyName">The assembly name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<Guid?> GetAssemblyIdForPackageAsync(
        Guid packageId,
        string assemblyName,
        CancellationToken cancellationToken = default)
    {
        var assemblies = await ListAssembliesForPackageAsync(packageId, cancellationToken);
        var matches = assemblies.Where(a => string.Equals(a.Name, assemblyName, StringComparison.OrdinalIgnoreCase))
            .Select(a => a.Id).Distinct().ToArray();
        if (matches.Length > 1)
            throw new PpdsException(ErrorCodes.Operation.Duplicate,
                $"Package '{packageId}' has multiple assemblies named '{assemblyName}'.");
        return matches.Length == 0 ? null : matches[0];
    }

    /// <summary>
    /// Gets a plugin type by its fully qualified type name.
    /// </summary>
    /// <param name="typeName">The fully qualified type name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public Task<PluginTypeInfo?> GetPluginTypeByNameAsync(
        string typeName,
        CancellationToken cancellationToken = default)
        => GetPluginTypeByNameAsync(typeName, null, cancellationToken);

    /// <summary>
    /// Gets a plugin type by its fully qualified type name, optionally only within assemblies of one name.
    /// A type name that still matches more than one plugin type is refused (GH #2018).
    /// </summary>
    /// <param name="typeName">The fully qualified type name.</param>
    /// <param name="assemblyName">When set, only types in an assembly of this name are considered.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public Task<PluginTypeInfo?> GetPluginTypeByNameAsync(
        string typeName,
        string? assemblyName,
        CancellationToken cancellationToken)
        => FindPluginTypeAsync(typeName, assemblyName, null, cancellationToken);

    /// <inheritdoc />
    public Task<PluginTypeInfo?> GetPluginTypeByNameAsync(string typeName, Guid assemblyId, CancellationToken cancellationToken)
        => FindPluginTypeAsync(typeName, null, assemblyId, cancellationToken);

    private async Task<PluginTypeInfo?> FindPluginTypeAsync(
        string typeName, string? assemblyName, Guid? assemblyId, CancellationToken cancellationToken)
    {
        var assemblyLink = new LinkEntity(PluginType.EntityLogicalName, PluginAssembly.EntityLogicalName, PluginType.Fields.PluginAssemblyId, PluginAssembly.Fields.PluginAssemblyId,
            assemblyName is null ? JoinOperator.LeftOuter : JoinOperator.Inner)
        {
            Columns = new ColumnSet(PluginAssembly.Fields.Name, PluginAssembly.Fields.Version),
            EntityAlias = "assembly"
        };
        if (assemblyName is not null)
            assemblyLink.LinkCriteria.AddCondition(PluginAssembly.Fields.Name, ConditionOperator.Equal, assemblyName);

        var query = new QueryExpression(PluginType.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                PluginType.Fields.TypeName,
                PluginType.Fields.FriendlyName,
                PluginType.Fields.PluginAssemblyId),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression(PluginType.Fields.TypeName, ConditionOperator.Equal, typeName)
                }
            },
            LinkEntities = { assemblyLink }
        };

        if (assemblyId is Guid owner)
            query.Criteria.AddCondition(PluginType.Fields.PluginAssemblyId, ConditionOperator.Equal, owner);

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var results = await RetrieveMultipleAsync(query, client, cancellationToken);
        var entity = SelectSinglePluginTypeMatch(results, typeName);

        if (entity == null)
            return null;

        return new PluginTypeInfo
        {
            Id = entity.Id,
            TypeName = entity.GetAttributeValue<string>(PluginType.Fields.TypeName) ?? string.Empty,
            FriendlyName = entity.GetAttributeValue<string>(PluginType.Fields.FriendlyName),
            AssemblyId = entity.GetAttributeValue<EntityReference>(PluginType.Fields.PluginAssemblyId)?.Id,
            AssemblyName = entity.GetAttributeValue<AliasedValue>($"assembly.{PluginAssembly.Fields.Name}")?.Value?.ToString()
        };
    }

    /// <summary>
    /// Gets a processing step by its display name.
    /// </summary>
    /// <param name="stepName">The step display name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<PluginStepInfo?> GetStepByNameAsync(
        string stepName,
        CancellationToken cancellationToken = default)
    {
        var query = new QueryExpression(SdkMessageProcessingStep.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                SdkMessageProcessingStep.Fields.Name,
                SdkMessageProcessingStep.Fields.Stage,
                SdkMessageProcessingStep.Fields.Mode,
                SdkMessageProcessingStep.Fields.Rank,
                SdkMessageProcessingStep.Fields.FilteringAttributes,
                SdkMessageProcessingStep.Fields.Configuration,
                SdkMessageProcessingStep.Fields.StateCode,
                SdkMessageProcessingStep.Fields.Description,
                SdkMessageProcessingStep.Fields.SupportedDeployment,
                SdkMessageProcessingStep.Fields.AsyncAutoDelete),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression(SdkMessageProcessingStep.Fields.Name, ConditionOperator.Equal, stepName)
                }
            },
            LinkEntities =
            {
                new LinkEntity(SdkMessageProcessingStep.EntityLogicalName, SdkMessage.EntityLogicalName, SdkMessageProcessingStep.Fields.SdkMessageId, SdkMessage.Fields.SdkMessageId, JoinOperator.Inner)
                {
                    Columns = new ColumnSet(SdkMessage.Fields.Name),
                    EntityAlias = "message"
                },
                new LinkEntity(SdkMessageProcessingStep.EntityLogicalName, SdkMessageFilter.EntityLogicalName, SdkMessageProcessingStep.Fields.SdkMessageFilterId, SdkMessageFilter.Fields.SdkMessageFilterId, JoinOperator.LeftOuter)
                {
                    Columns = new ColumnSet(SdkMessageFilter.Fields.PrimaryObjectTypeCode, SdkMessageFilter.Fields.SecondaryObjectTypeCode),
                    EntityAlias = "filter"
                }
            }
        };

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var results = await RetrieveMultipleAsync(query, client, cancellationToken);
        var entity = SelectSingleNameMatch(results, "Step", stepName, DescribeStepCandidate);

        if (entity == null)
            return null;

        return new PluginStepInfo
        {
            Id = entity.Id,
            Name = entity.GetAttributeValue<string>(SdkMessageProcessingStep.Fields.Name) ?? string.Empty,
            Message = entity.GetAttributeValue<AliasedValue>($"message.{SdkMessage.Fields.Name}")?.Value?.ToString() ?? string.Empty,
            PrimaryEntity = entity.GetAttributeValue<AliasedValue>($"filter.{SdkMessageFilter.Fields.PrimaryObjectTypeCode}")?.Value?.ToString() ?? "none",
            SecondaryEntity = entity.GetAttributeValue<AliasedValue>($"filter.{SdkMessageFilter.Fields.SecondaryObjectTypeCode}")?.Value?.ToString(),
            Stage = MapStageFromValue(entity.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.Stage)?.Value ?? StagePostOperation),
            Mode = MapModeFromValue(entity.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.Mode)?.Value ?? 0),
            ExecutionOrder = entity.GetAttributeValue<int>(SdkMessageProcessingStep.Fields.Rank),
            FilteringAttributes = entity.GetAttributeValue<string>(SdkMessageProcessingStep.Fields.FilteringAttributes),
            Configuration = entity.GetAttributeValue<string>(SdkMessageProcessingStep.Fields.Configuration),
            IsEnabled = entity.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.StateCode)?.Value == (int)sdkmessageprocessingstep_statecode.Enabled,
            Description = entity.GetAttributeValue<string>(SdkMessageProcessingStep.Fields.Description),
            Deployment = MapDeploymentFromValue(entity.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.SupportedDeployment)?.Value ?? 0),
            AsyncAutoDelete = entity.GetAttributeValue<bool?>(SdkMessageProcessingStep.Fields.AsyncAutoDelete) ?? false
        };
    }

    /// <summary>
    /// Creates or updates a plugin type.
    /// </summary>
    /// <param name="assemblyId">The assembly ID.</param>
    /// <param name="typeName">The type name.</param>
    /// <param name="solutionName">Optional solution name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<Guid> UpsertPluginTypeAsync(
        Guid assemblyId,
        string typeName,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.pluginType.upsert");
        // Check if type exists
        var query = new QueryExpression(PluginType.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(PluginType.Fields.PluginTypeId),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression(PluginType.Fields.PluginAssemblyId, ConditionOperator.Equal, assemblyId),
                    new ConditionExpression(PluginType.Fields.TypeName, ConditionOperator.Equal, typeName)
                }
            }
        };

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var results = await RetrieveMultipleAsync(query, client, cancellationToken);
        // Two types of one name in one assembly are refused rather than resolved to the first (GH #2018).
        var existing = SelectSingleNameMatch(results, "Plugin type", typeName, e => e.Id.ToString(),
            retryHint: $"Assembly {assemblyId} holds more than one; remove the extra type before registering it again. Candidates");

        if (existing != null)
        {
            return existing.Id;
        }

        var entity = new PluginType
        {
            PluginAssemblyId = new EntityReference(PluginAssembly.EntityLogicalName, assemblyId),
            TypeName = typeName,
            FriendlyName = typeName,
            Name = typeName
        };

        return await CreateAsync(entity, client, cancellationToken);
    }

    /// <summary>Checks target-dependent field writes without dispatching any mutation.</summary>
    public async Task ValidateStepFieldCapabilitiesAsync(PluginStepConfig config, Guid? existingStepId,
        CancellationToken cancellationToken = default, IProgressReporter? progress = null)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var desired = PluginRegistrationNormalizer.NormalizeStep(config, config.OperationIntent);
            if (!desired.TryGetValue("canUseReadOnlyConnection", out var value)) return;
            progress?.ReportPhase("Validating plugin step field capabilities");
            Entity? existing = null;
            if (existingStepId.HasValue)
            {
                existing = await GetStepByIdWithManagedStateAsync(existingStepId.Value, cancellationToken);
                if (existing is null || existing.Id != existingStepId.Value)
                    throw new PpdsException(ErrorCodes.Plugin.NotFound,
                        $"Step '{existingStepId}' was not available for field capability validation.");
            }
            await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
            _ = await ShouldWriteReadOnlyConnectionAsync((bool)value!, existing, client, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (Exception ex)
        {
            throw new PpdsException(ExceptionMapper.Map(ex).Code,
                "Plugin step field capability validation could not be completed.", ex);
        }
    }

    private static async Task<bool> ShouldWriteReadOnlyConnectionAsync(bool desired, Entity? existing,
        IOrganizationService client, CancellationToken cancellationToken)
    {
        const string attribute = SdkMessageProcessingStep.Fields.CanUseReadOnlyConnection;
        const string field = "canUseReadOnlyConnection";
        var response = await ExecuteAsync(new RetrieveAttributeRequest
        {
            EntityLogicalName = SdkMessageProcessingStep.EntityLogicalName,
            LogicalName = attribute,
            RetrieveAsIfPublished = true
        }, client, cancellationToken);
        if (response is not RetrieveAttributeResponse metadataResponse ||
            metadataResponse.AttributeMetadata is not BooleanAttributeMetadata metadata ||
            !string.Equals(metadata.LogicalName, attribute, StringComparison.Ordinal))
            throw new PpdsException(ErrorCodes.Plugin.FieldCapabilityUnknown,
                $"Target metadata for {field} is missing or incomplete. No field mutation was dispatched.");

        var operation = existing is null ? "create" : "update";
        var allowed = existing is null ? metadata.IsValidForCreate : metadata.IsValidForUpdate;
        if (!allowed.HasValue)
            throw new PpdsException(ErrorCodes.Plugin.FieldCapabilityUnknown,
                $"Target metadata does not establish whether {field} supports {operation}. No field mutation was dispatched.");
        if (allowed.Value) return true;

        if (existing is not null)
        {
            // An absent SDK attribute is not a false value. Only a readable, explicitly
            // observed Boolean can prove that omitting a non-updatable attribute is a no-op.
            if (metadata.IsValidForRead is not true || !existing.Contains(attribute) ||
                existing[attribute] is not bool actual)
                throw new PpdsException(ErrorCodes.Plugin.FieldCapabilityUnknown,
                    $"{field} cannot be updated and its current value could not be established for step '{existing.Id}'.");
            if (actual == desired) return false;
        }

        throw new PpdsException(ErrorCodes.Plugin.FieldNotWritable,
            $"Target metadata does not permit {operation} of {field}" +
            (existing is null ? "." : $" on step '{existing.Id}'; the requested value differs from its current value.") +
            " PPDS will not silently ignore the requested value or delete and recreate the step.",
            new Dictionary<string, object> { ["field"] = field, ["attribute"] = attribute, ["operation"] = operation });
    }

    /// <summary>
    /// Creates or updates a processing step.
    /// </summary>
    /// <param name="eventHandlerId">The event handler ID (plugin type or service endpoint).</param>
    /// <param name="eventHandlerType">The event handler type: "pluginType" or "serviceEndpoint".</param>
    /// <param name="stepConfig">The step configuration.</param>
    /// <param name="messageId">The SDK message ID.</param>
    /// <param name="filterId">Optional SDK message filter ID.</param>
    /// <param name="solutionName">Optional solution name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<Guid> UpsertStepAsync(
        Guid eventHandlerId,
        string eventHandlerType,
        PluginStepConfig stepConfig,
        Guid messageId,
        Guid? filterId,
        string? solutionName = null,
        StepIdentityResolution? identity = null,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.step.upsert");

        var desired = PluginRegistrationNormalizer.NormalizeStep(stepConfig, stepConfig.OperationIntent);
        Guid? impersonatingUserId = null;
        if (desired.TryGetValue("runAsUser", out var runAsUser))
            impersonatingUserId = await ResolveRunAsUserAsync((string?)runAsUser, cancellationToken);

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        // Resolve the row to write:
        //  - identity == null                    -> create only: a step of that name on the handler is refused.
        //  - identity with a non-null step id     -> update exactly that GUID (never a same-named sibling).
        //  - identity with a null step id         -> force-create: skip the lookup entirely.
        var columns = new ColumnSet(
            SdkMessageProcessingStep.Fields.SdkMessageProcessingStepId,
            SdkMessageProcessingStep.Fields.StateCode,
            SdkMessageProcessingStep.Fields.Mode,
            SdkMessageProcessingStep.Fields.CanUseReadOnlyConnection,
            SdkMessageProcessingStep.Fields.SdkMessageProcessingStepSecureConfigId);

        Entity? existing;
        var handler = new EntityReference(
            string.Equals(eventHandlerType, "serviceEndpoint", StringComparison.OrdinalIgnoreCase) ? ServiceEndpoint.EntityLogicalName : PluginType.EntityLogicalName,
            eventHandlerId);
        if (identity is null)
        {
            columns.AddColumn(SdkMessageProcessingStep.Fields.EventHandler);
            var query = new QueryExpression(SdkMessageProcessingStep.EntityLogicalName)
            {
                ColumnSet = columns,
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression(SdkMessageProcessingStep.Fields.EventHandler, ConditionOperator.Equal, eventHandlerId),
                        new ConditionExpression(SdkMessageProcessingStep.Fields.Name, ConditionOperator.Equal, stepConfig.Name)
                    }
                }
            };

            var results = await RetrieveMultipleAsync(query, client, cancellationToken);
            // Two steps of one name on one event handler are refused rather than resolved to the first (GH #2018).
            existing = SelectSingleNameMatch(results, "Step", stepConfig.Name ?? string.Empty, e => e.Id.ToString(),
                retryHint: $"Event handler {eventHandlerId} has more than one; update the one you mean by its id. Candidates");
            if (existing is not null)
            {
                var actual = existing.GetAttributeValue<EntityReference>(SdkMessageProcessingStep.Fields.EventHandler);
                if (actual?.Id != handler.Id || actual.LogicalName != handler.LogicalName)
                    throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                        $"Cannot confirm that step '{existing.Id}' belongs to {handler.LogicalName} '{handler.Id}'. Select the intended step by ID.");
                // Registering never changes an existing step (GH #2267).
                throw new PpdsException(ErrorCodes.Operation.Duplicate,
                    $"A step named '{stepConfig.Name}' already exists here ({existing.Id}). Nothing was written. " +
                    "Give another name to add a step, or update the existing one.");
            }
            // A step is added to its solution after it is created, and registering again is refused: a solution
            // that cannot take it must stop the registration while there is nothing to clean up.
            if (!string.IsNullOrEmpty(solutionName)) await RequireUnmanagedSolutionAsync(solutionName, client, cancellationToken);
        }
        else if (identity.ExistingStepId is { } existingStepId)
        {
            var query = new QueryExpression(SdkMessageProcessingStep.EntityLogicalName)
            {
                ColumnSet = columns,
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression(SdkMessageProcessingStep.Fields.SdkMessageProcessingStepId, ConditionOperator.Equal, existingStepId)
                    }
                }
            };

            var results = await RetrieveMultipleAsync(query, client, cancellationToken);
            if (results.Entities.Count != 1 || results.Entities[0].Id != existingStepId ||
                results.Entities[0].LogicalName != SdkMessageProcessingStep.EntityLogicalName)
                throw new PpdsException(results.Entities.Count > 1 ? ErrorCodes.Operation.Duplicate : ErrorCodes.Plugin.NotFound,
                    $"Planned step '{existingStepId}' no longer resolves to exactly one matching row. PPDS will not recreate it or write secure configuration.");
            existing = results.Entities[0];
        }
        else
        {
            existing = null;
        }

        // Validate before secure-configuration creation/update or any step/solution/state write.
        // Keep the desired plan intact for Diff; only the actual SDK payload may omit an
        // already-equal value when metadata explicitly says it cannot be updated.
        var writeReadOnlyConnection = !desired.TryGetValue("canUseReadOnlyConnection", out var readOnlyValue) ||
            await ShouldWriteReadOnlyConnectionAsync((bool)readOnlyValue!, existing, client, cancellationToken);

        var entity = new SdkMessageProcessingStep
        {
            Name = stepConfig.Name,
            EventHandler = handler,
            SdkMessageId = new EntityReference(SdkMessage.EntityLogicalName, messageId),
            Stage = (sdkmessageprocessingstep_stage)MapStageToValue((string)desired["stage"]!)
        };
        if (existing == null || desired.ContainsKey("mode"))
            entity.Mode = (sdkmessageprocessingstep_mode)MapModeToValue(PluginRegistrationNormalizer.NormalizeMode(stepConfig.OperationIntent == RegistrationOperationIntent.Patch && !stepConfig.IsSpecified("mode") ? null : stepConfig.Mode));
        if (existing == null || desired.ContainsKey("executionOrder")) entity.Rank = stepConfig.ExecutionOrder;
        if (desired.TryGetValue("asyncAutoDelete", out var requestedAutoDelete) && !desired.ContainsKey("mode") &&
            (existing?.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.Mode)?.Value ?? 0) != 1)
        {
            if (requestedAutoDelete is true) throw new PpdsException(ErrorCodes.Validation.InvalidValue, "asyncAutoDelete=true requires Asynchronous mode.");
            desired = desired.Where(p => p.Key != "asyncAutoDelete").ToDictionary(p => p.Key, p => p.Value);
        }
        if (filterId.HasValue)
            entity.SdkMessageFilterId = new EntityReference(SdkMessageFilter.EntityLogicalName, filterId.Value);
        if (desired.TryGetValue("deployment", out var deployment))
            entity.SupportedDeployment = (sdkmessageprocessingstep_supporteddeployment)MapDeploymentToValue((string?)deployment);
        if (desired.TryGetValue("invocationSource", out var invocationSource))
            entity.InvocationSource = MapInvocationSourceToValue((string?)invocationSource);
        else if (existing == null)
            entity.InvocationSource = sdkmessageprocessingstep_invocationsource.Parent;
        foreach (var (configField, attribute) in new[]
        {
            ("filteringAttributes", "filteringattributes"), ("unsecureConfiguration", "configuration"),
            ("description", "description"), ("canBeBypassed", "canbebypassed"),
            ("canUseReadOnlyConnection", "canusereadonlyconnection"), ("asyncAutoDelete", "asyncautodelete")
        })
            if (desired.TryGetValue(configField, out var value) &&
                (configField != "canUseReadOnlyConnection" || writeReadOnlyConnection)) entity[attribute] = value;
        if (desired.ContainsKey("runAsUser"))
            entity[SdkMessageProcessingStep.Fields.ImpersonatingUserId] = impersonatingUserId.HasValue
                ? new EntityReference(SystemUser.EntityLogicalName, impersonatingUserId.Value) : null;

        var mutations = new PluginMutationJournal();
        Guid? newSecureConfigId = null;
        try
        {
            Guid stepId;
            if (existing != null)
            {
                stepId = existing.Id;
                entity.Id = stepId;

                // Handle secure configuration for existing step
                if (stepConfig.SecureConfiguration != null)
                {
                    var existingSecureConfigRef = existing.GetAttributeValue<EntityReference>(SdkMessageProcessingStep.Fields.SdkMessageProcessingStepSecureConfigId);
                    if (existingSecureConfigRef != null)
                    {
                        // Update existing secure config entity
                        var secureConfigUpdate = new Entity(SecureConfigEntityName)
                        {
                            Id = existingSecureConfigRef.Id
                        };
                        secureConfigUpdate["secureconfig"] = stepConfig.SecureConfiguration;
                        await mutations.RunAsync(SecureConfigEntityName, "update", "secureConfiguration", secureConfigUpdate.Id, () => UpdateAsync(secureConfigUpdate, client, cancellationToken), cancellationToken);
                    }
                    else
                    {
                        // Create new secure config entity and link to step
                        var secureConfigEntity = new Entity(SecureConfigEntityName);
                        secureConfigEntity["secureconfig"] = stepConfig.SecureConfiguration;
                        newSecureConfigId = await mutations.RunAsync(SecureConfigEntityName, "create", "secureConfiguration", null, () => CreateAsync(secureConfigEntity, client, cancellationToken), cancellationToken);
                        entity.SdkMessageProcessingStepSecureConfigId = new EntityReference(SecureConfigEntityName, newSecureConfigId.Value);
                    }
                }

                await mutations.RunAsync(SdkMessageProcessingStep.EntityLogicalName, "update", "row", stepId, () => UpdateAsync(entity, client, cancellationToken), cancellationToken);

                // Add to solution even on update (handles case where component exists but isn't in solution)
                if (!string.IsNullOrEmpty(solutionName))
                {
                    await mutations.RunAsync(SdkMessageProcessingStep.EntityLogicalName, "associate", "solution", stepId, () => AddToSolutionAsync(stepId, ComponentTypeSdkMessageProcessingStep, solutionName, cancellationToken), cancellationToken);
                }

                // Handle state change for existing step if needed
                var targetState = stepConfig.Enabled
                    ? sdkmessageprocessingstep_statecode.Enabled
                    : sdkmessageprocessingstep_statecode.Disabled;
                var currentState = existing.GetAttributeValue<OptionSetValue>(SdkMessageProcessingStep.Fields.StateCode)?.Value ?? 0;
                if (desired.ContainsKey("enabled") && currentState != (int)targetState)
                {
                    await mutations.RunAsync(SdkMessageProcessingStep.EntityLogicalName, "setState", "state", stepId, () => SetStepStateAsync(stepId, targetState, client, cancellationToken), cancellationToken);
                }
            }
            else
            {
                // Handle secure configuration for new step
                if (stepConfig.SecureConfiguration != null)
                {
                    var secureConfigEntity = new Entity(SecureConfigEntityName);
                    secureConfigEntity["secureconfig"] = stepConfig.SecureConfiguration;
                    newSecureConfigId = await mutations.RunAsync(SecureConfigEntityName, "create", "secureConfiguration", null, () => CreateAsync(secureConfigEntity, client, cancellationToken), cancellationToken);
                    entity.SdkMessageProcessingStepSecureConfigId = new EntityReference(SecureConfigEntityName, newSecureConfigId.Value);
                }

                stepId = await CreateStepAsync(entity, solutionName, client, cancellationToken, mutations);

                // New steps are created enabled by default - disable if needed
                if (!stepConfig.Enabled)
                {
                    await mutations.RunAsync(SdkMessageProcessingStep.EntityLogicalName, "setState", "state", stepId, () => SetStepStateAsync(stepId, sdkmessageprocessingstep_statecode.Disabled, client, cancellationToken), cancellationToken);
                }
            }

            return stepId;
        }
        catch (Exception ex)
        {
            // Dataverse refused the step, so nothing uses the secure configuration just created for it, and nobody
            // would find the secret there. After any other failure the step may exist and use it.
            if (newSecureConfigId is { } unused && DataverseRefusal.Find(ex) is not null
                && !mutations.Outcomes.Any(o => o.Phase == "row" && o.Outcome == "acknowledged"))
            {
                try
                {
                    await mutations.RunAsync(SecureConfigEntityName, "delete", "secureConfiguration", unused,
                        () => DeleteAsync(SecureConfigEntityName, unused, client, cancellationToken), cancellationToken);
                }
                catch (Exception cleanup)
                {
                    // The refusal is what the caller has to see. The outcomes list the row that may be left.
                    _logger.LogWarning(cleanup, "The secure configuration {SecureConfigId} of a refused step was not deleted", unused);
                }
            }
            mutations.Attach(ex);
            throw;
        }
    }

    /// <summary>
    /// Creates or updates a step image.
    /// </summary>
    /// <param name="stepId">The step ID.</param>
    /// <param name="imageConfig">The image configuration.</param>
    /// <param name="messageName">The SDK message name (e.g., "Create", "Update", "SetState").</param>
    /// <param name="createOnly">Refuse a name the step's images already use instead of updating that image.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="PpdsException">Thrown when the message does not support images.</exception>
    public async Task<Guid> UpsertImageAsync(
        Guid stepId,
        PluginImageConfig imageConfig,
        string messageName,
        bool createOnly = false,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.image.upsert");
        var desired = PluginRegistrationNormalizer.NormalizeImage(imageConfig, messageName, imageConfig.OperationIntent);

        // Check if image exists
        var query = new QueryExpression(SdkMessageProcessingStepImage.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(SdkMessageProcessingStepImage.Fields.SdkMessageProcessingStepImageId,
                SdkMessageProcessingStepImage.Fields.Name, SdkMessageProcessingStepImage.Fields.CreatedOn),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression(SdkMessageProcessingStepImage.Fields.SdkMessageProcessingStepId, ConditionOperator.Equal, stepId),
                    new ConditionExpression(SdkMessageProcessingStepImage.Fields.Name, ConditionOperator.Equal, imageConfig.Name)
                }
            }
        };

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var results = await RetrieveMultipleAsync(query, client, cancellationToken);
        // Dataverse ignores case, accents and trailing spaces here (PluginImageNames), so several rows can match.
        // Choose independently of server order: the exact-case row, otherwise one with the same name for PluginImageNames
        // before one that only Dataverse equates, then the earliest created, then the lowest ID. The update writes the configured name, so a case-only difference converges.
        var existing = results.Entities
            .OrderByDescending(e => string.Equals(e.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.Name),
                imageConfig.Name, StringComparison.Ordinal))
            .ThenByDescending(e => PluginImageNames.Same(e.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.Name), imageConfig.Name))
            .ThenBy(e => e.GetAttributeValue<DateTime?>(SdkMessageProcessingStepImage.Fields.CreatedOn) ?? DateTime.MaxValue)
            .ThenBy(e => e.Id)
            .FirstOrDefault();
        var storedName = existing?.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.Name);
        // Dataverse equates names that PluginImageNames keeps apart. The row can be another configured image.
        if (!createOnly && storedName != null && !PluginImageNames.Same(storedName, imageConfig.Name))
            throw new PpdsException(ErrorCodes.Operation.Duplicate,
                $"Dataverse treats the image name '{imageConfig.Name}' as the same as '{storedName}', which this step already has. " +
                "The image was not written. Give the images names that differ in more than accents or similar letters.");
        // Registering never changes an existing image (GH #2267).
        if (createOnly && existing != null)
            throw new PpdsException(ErrorCodes.Operation.Duplicate,
                $"An image named '{existing.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.Name) ?? imageConfig.Name}' already exists on this step " +
                $"({existing.Id}). Nothing was written. Give another name to add an image, or update the existing one.");

        var entity = new SdkMessageProcessingStepImage
        {
            SdkMessageProcessingStepId = new EntityReference(SdkMessageProcessingStep.EntityLogicalName, stepId),
            Name = imageConfig.Name,
            ImageType = (sdkmessageprocessingstepimage_imagetype)MapImageTypeToValue((string)desired["imageType"]!)
        };
        if (desired.TryGetValue("entityAlias", out var alias)) entity.EntityAlias = (string?)alias;
        else if (existing == null) entity.EntityAlias = imageConfig.Name;
        if (desired.TryGetValue("messagePropertyName", out var messageProperty))
            entity.MessagePropertyName = (string?)messageProperty;
        else if (existing == null)
            entity.MessagePropertyName = GetDefaultImagePropertyName(messageName);
        if (desired.TryGetValue("attributes", out var attributes)) entity["attributes"] = attributes;
        if (desired.TryGetValue("description", out var description)) entity["description"] = description;

        var mutations = new PluginMutationJournal();
        if (existing != null)
        {
            entity.Id = existing.Id;
            await mutations.RunAsync(SdkMessageProcessingStepImage.EntityLogicalName, "update", "row", existing.Id, () => UpdateAsync(entity, client, cancellationToken), cancellationToken);
            return existing.Id;
        }
        else
        {
            return await mutations.RunAsync(SdkMessageProcessingStepImage.EntityLogicalName, "create", "row", null, () => CreateAsync(entity, client, cancellationToken), cancellationToken);
        }
    }

    #endregion

    #region Update Operations

    /// <summary>
    /// Updates a processing step with the specified changes.
    /// </summary>
    /// <param name="stepId">The step ID.</param>
    /// <param name="request">The update request containing properties to change.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task UpdateStepAsync(
        Guid stepId,
        StepUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.step.update");
        // Verify the step exists and check managed state
        var existingStep = await GetStepByIdWithManagedStateAsync(stepId, cancellationToken);
        if (existingStep == null)
        {
            throw new PpdsException(ErrorCodes.Plugin.NotFound, $"Step with ID '{stepId}' not found.");
        }

        var config = new PluginStepConfig
        {
            Name = request.Name, Deployment = request.Deployment,
            Message = existingStep.GetAttributeValue<AliasedValue>("message.name")?.Value?.ToString() ?? string.Empty,
            Stage = request.Stage ?? MapStageFromValue(existingStep.GetAttributeValue<OptionSetValue>("stage")?.Value ?? StagePostOperation),
            FilteringAttributes = request.FilteringAttributes, Description = request.Description,
            UnsecureConfiguration = request.UnsecureConfiguration, RunAsUser = request.RunAsUser,
            AsyncAutoDelete = request.AsyncAutoDelete, CanBeBypassed = request.CanBeBypassed,
            CanUseReadOnlyConnection = request.CanUseReadOnlyConnection, InvocationSource = request.InvocationSource
        };
        if (request.Mode != null) config.Mode = request.Mode;
        if (request.Rank.HasValue) config.ExecutionOrder = request.Rank.Value;
        config.PreserveLegacyPlaceholders();
        // Update's established empty-string clears differ from register placeholders.
        if (request.Description is not null) config.Description = request.Description;
        if (request.FilteringAttributes is not null) config.FilteringAttributes = request.FilteringAttributes;
        if (request.UnsecureConfiguration is not null) config.UnsecureConfiguration = request.UnsecureConfiguration;
        config.ResetFields = request.ResetFields?.ToList() ?? [];
        var desired = PluginRegistrationNormalizer.NormalizeStep(config, RegistrationOperationIntent.Update);
        var writeReadOnlyConnection = true;
        if (desired.TryGetValue("canUseReadOnlyConnection", out var readOnlyValue))
        {
            await using var capabilityClient = await _pool.GetClientAsync(cancellationToken: cancellationToken);
            writeReadOnlyConnection = await ShouldWriteReadOnlyConnectionAsync((bool)readOnlyValue!, existingStep, capabilityClient, cancellationToken);
        }
        var entity = new SdkMessageProcessingStep { Id = stepId };
        if (request.Name != null)
        {
            if (string.IsNullOrWhiteSpace(request.Name)) throw new PpdsException(ErrorCodes.Validation.InvalidValue, "Step name must not be empty.");
            entity.Name = request.Name;
        }
        if (desired.TryGetValue("deployment", out var deployment)) entity.SupportedDeployment = (sdkmessageprocessingstep_supporteddeployment)MapDeploymentToValue((string?)deployment);
        if (config.IsSpecified("stage") && !string.IsNullOrEmpty(request.Stage)) entity.Stage = (sdkmessageprocessingstep_stage)MapStageToValue((string)desired["stage"]!);
        if (config.IsSpecified("mode")) entity.Mode = (sdkmessageprocessingstep_mode)MapModeToValue((string)desired["mode"]!);
        if (request.Rank.HasValue) entity.Rank = request.Rank.Value;
        if (desired.TryGetValue("invocationSource", out var invocationSource)) entity.InvocationSource = MapInvocationSourceToValue((string?)invocationSource);
        var effectiveMode = !config.IsSpecified("mode")
            ? MapModeFromValue(existingStep.GetAttributeValue<OptionSetValue>("mode")?.Value ?? 0)
            : (string)desired["mode"]!;
        foreach (var (field, attribute) in new[]
        {
            ("filteringAttributes", "filteringattributes"), ("description", "description"),
            ("unsecureConfiguration", "configuration"), ("canBeBypassed", "canbebypassed"),
            ("canUseReadOnlyConnection", "canusereadonlyconnection"), ("asyncAutoDelete", "asyncautodelete")
        })
        {
            if (!desired.TryGetValue(field, out var value)) continue;
            if (field == "canUseReadOnlyConnection" && !writeReadOnlyConnection) continue;
            if (field == "asyncAutoDelete" && effectiveMode != "Asynchronous")
            {
                if (value is true) throw new PpdsException(ErrorCodes.Validation.InvalidValue, "asyncAutoDelete=true requires Asynchronous mode.");
                continue;
            }
            entity[attribute] = value;
        }
        if (desired.TryGetValue("runAsUser", out var selector))
        {
            var userId = await ResolveRunAsUserAsync((string?)selector, cancellationToken);
            entity["impersonatinguserid"] = userId.HasValue ? new EntityReference(SystemUser.EntityLogicalName, userId.Value) : null;
        }
        if (!entity.Attributes.Keys.Any(key => key != SdkMessageProcessingStep.Fields.SdkMessageProcessingStepId)) return;
        if (!desired.TryGetValue("invocationSource", out var expectedInvocationSource))
        {
            await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
            await UpdateAsync(entity, client, cancellationToken);
            return;
        }

        var mutations = new PluginMutationJournal();
        try
        {
            // Release the write lease before the independent persisted-state read.
            await using (var client = await _pool.GetClientAsync(cancellationToken: cancellationToken))
            {
                await mutations.RunAsync(SdkMessageProcessingStep.EntityLogicalName, "update", "row", stepId,
                    () => UpdateAsync(entity, client, cancellationToken), cancellationToken);
            }
            await PluginStepUpdateVerificationService.VerifyInvocationSourceAsync(_pool, stepId,
                (int)MapInvocationSourceToValue((string?)expectedInvocationSource), cancellationToken);
        }
        catch (Exception ex)
        {
            mutations.Attach(ex);
            throw;
        }
    }

    /// <summary>Updates supplied image fields without clearing unrelated registration settings.</summary>
    public async Task UpdateImageAsync(Guid imageId, ImageUpdateRequest request, CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.image.update");
        var existing = await GetImageByIdWithManagedStateAsync(imageId, cancellationToken);
        if (existing == null) throw new PpdsException(ErrorCodes.Plugin.NotFound, $"Image with ID '{imageId}' not found.");
        var config = new PluginImageConfig
        {
            Name = request.Name ?? existing.GetAttributeValue<string>("name") ?? "Image",
            Attributes = request.Attributes, Description = request.Description,
            EntityAlias = request.EntityAlias, MessagePropertyName = request.MessagePropertyName
        };
        config.PreserveLegacyPlaceholders();
        if (request.Attributes is not null) config.Attributes = request.Attributes;
        if (request.Description is not null) config.Description = request.Description;
        config.ResetFields = request.ResetFields?.ToList() ?? [];
        // Type and name are handled separately from the optional field plan.
        var desired = PluginRegistrationNormalizer.NormalizeImagePatch(config, RegistrationOperationIntent.Update);
        var entity = new Entity(SdkMessageProcessingStepImage.EntityLogicalName, imageId);
        if (request.ImageType != null) entity["imagetype"] = new OptionSetValue(MapImageTypeToValue(PluginRegistrationNormalizer.NormalizeImageType(request.ImageType)));
        if (request.Name != null)
        {
            if (string.IsNullOrWhiteSpace(request.Name)) throw new PpdsException(ErrorCodes.Validation.InvalidValue, "Image name must not be empty.");
            entity["name"] = request.Name;
        }
        foreach (var (field, attribute) in new[] { ("attributes", "attributes"), ("description", "description"), ("entityAlias", "entityalias"), ("messagePropertyName", "messagepropertyname") })
            if (desired.TryGetValue(field, out var value)) entity[attribute] = value;
        if (entity.Attributes.Count == 0) return;
        await UpdateImageConditionallyAsync(entity, cancellationToken);
    }

    private async Task<Entity?> GetStepByIdWithManagedStateAsync(Guid stepId, CancellationToken cancellationToken)
    {
        var query = new QueryExpression(SdkMessageProcessingStep.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                SdkMessageProcessingStep.Fields.Name,
                SdkMessageProcessingStep.Fields.Mode,
                SdkMessageProcessingStep.Fields.Stage,
                SdkMessageProcessingStep.Fields.CanUseReadOnlyConnection,
                SdkMessageProcessingStep.Fields.IsManaged,
                SdkMessageProcessingStep.Fields.IsCustomizable),
            LinkEntities =
            {
                new LinkEntity(SdkMessageProcessingStep.EntityLogicalName, SdkMessage.EntityLogicalName,
                    SdkMessageProcessingStep.Fields.SdkMessageId, SdkMessage.Fields.SdkMessageId, JoinOperator.Inner)
                { Columns = new ColumnSet(SdkMessage.Fields.Name), EntityAlias = "message" }
            },
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression(SdkMessageProcessingStep.Fields.SdkMessageProcessingStepId, ConditionOperator.Equal, stepId)
                }
            }
        };

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var results = await RetrieveMultipleAsync(query, client, cancellationToken);
        return results.Entities.FirstOrDefault();
    }

    private async Task<Entity?> GetImageByIdWithManagedStateAsync(Guid imageId, CancellationToken cancellationToken)
    {
        var query = new QueryExpression(SdkMessageProcessingStepImage.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                SdkMessageProcessingStepImage.Fields.Name,
                SdkMessageProcessingStepImage.Fields.IsManaged,
                SdkMessageProcessingStepImage.Fields.IsCustomizable),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression(SdkMessageProcessingStepImage.Fields.SdkMessageProcessingStepImageId, ConditionOperator.Equal, imageId)
                }
            }
        };

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var results = await RetrieveMultipleAsync(query, client, cancellationToken);
        return results.Entities.FirstOrDefault();
    }

    private static bool GetBooleanManagedProperty(Entity entity, string attributeName)
    {
        var value = entity.GetAttributeValue<BooleanManagedProperty>(attributeName);
        return value?.Value ?? true; // Default to true (customizable) if not set
    }

    private async Task<Guid?> GetSecureConfigIdForStepAsync(Guid stepId, CancellationToken cancellationToken)
    {
        var query = new QueryExpression(SdkMessageProcessingStep.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(SdkMessageProcessingStep.Fields.SdkMessageProcessingStepSecureConfigId),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression(SdkMessageProcessingStep.Fields.SdkMessageProcessingStepId, ConditionOperator.Equal, stepId)
                }
            }
        };

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var results = await RetrieveMultipleAsync(query, client, cancellationToken);
        var entity = results.Entities.FirstOrDefault();
        return entity?.GetAttributeValue<EntityReference>(SdkMessageProcessingStep.Fields.SdkMessageProcessingStepSecureConfigId)?.Id;
    }

    #endregion

    #region Delete Operations

    /// <summary>
    /// Deletes a step image.
    /// </summary>
    /// <param name="imageId">The image ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task DeleteImageAsync(Guid imageId, CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.image.delete");
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        await DeleteAsync(SdkMessageProcessingStepImage.EntityLogicalName, imageId, client, cancellationToken);
    }

    /// <summary>
    /// Deletes a processing step (also deletes child images in parallel).
    /// </summary>
    /// <param name="stepId">The step ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task DeleteStepAsync(Guid stepId, CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.step.delete");
        // Fetch secure config reference before deleting the step
        var secureConfigId = await GetSecureConfigIdForStepAsync(stepId, cancellationToken);

        // Delete images first - fetch list and delete in parallel
        var images = await ListImagesForStepAsync(stepId, cancellationToken);

        if (images.Count > 0)
        {
            var parallelism = _pool.GetTotalRecommendedParallelism();
            await Parallel.ForEachAsync(
                images,
                new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken },
                async (image, ct) =>
                {
                    await using var client = await _pool.GetClientAsync(cancellationToken: ct);
                    await DeleteAsync(SdkMessageProcessingStepImage.EntityLogicalName, image.Id, client, ct);
                });
        }

        await using var stepClient = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        await DeleteAsync(SdkMessageProcessingStep.EntityLogicalName, stepId, stepClient, cancellationToken);

        // Clean up orphaned secure config record after step is deleted
        if (secureConfigId.HasValue)
        {
            await using var secureConfigClient = await _pool.GetClientAsync(cancellationToken: cancellationToken);
            await DeleteAsync(SecureConfigEntityName, secureConfigId.Value, secureConfigClient, cancellationToken);
        }
    }

    /// <summary>
    /// Deletes a plugin type (only if it has no steps).
    /// </summary>
    /// <param name="pluginTypeId">The plugin type ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task DeletePluginTypeAsync(Guid pluginTypeId, CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.pluginType.delete");
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        await DeleteAsync(PluginType.EntityLogicalName, pluginTypeId, client, cancellationToken);
    }

    #endregion

    #region Download Operations

    /// <summary>
    /// Downloads the binary content of a plugin assembly.
    /// </summary>
    /// <param name="assemblyId">The assembly ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Tuple containing the binary content and assembly name with .dll extension.</returns>
    /// <exception cref="PpdsException">Thrown when assembly has no content (e.g., source type is Disk or GAC).</exception>
    public async Task<(byte[] Content, string FileName)> DownloadAssemblyAsync(
        Guid assemblyId,
        CancellationToken cancellationToken = default)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        var entity = await RetrieveAsync(
            PluginAssembly.EntityLogicalName,
            assemblyId,
            new ColumnSet(PluginAssembly.Fields.Name, PluginAssembly.Fields.Content),
            client,
            cancellationToken);

        var name = entity.GetAttributeValue<string>(PluginAssembly.Fields.Name) ?? "assembly";
        var content = entity.GetAttributeValue<string>(PluginAssembly.Fields.Content);

        if (string.IsNullOrEmpty(content))
        {
            throw new PpdsException(
                ErrorCodes.Plugin.NoContent,
                $"Assembly '{name}' has no content. The source type may be Disk or GAC.");
        }

        var bytes = Convert.FromBase64String(content);
        var fileName = name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? name
            : $"{name}.dll";

        return (bytes, SafeFileName(fileName));
    }

    /// <summary>
    /// The name of a record as a file name. The characters that Windows refuses are replaced on every system, so that the
    /// name is the same everywhere and never holds a path.
    /// </summary>
    private static string SafeFileName(string name)
        => string.Concat(name.Select(c => char.IsControl(c) || "\\/:*?\"<>|".Contains(c) ? '_' : c));

    /// <summary>
    /// Downloads the binary content of a plugin package.
    /// </summary>
    /// <param name="packageId">The package ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Tuple containing the binary content and package name with .nupkg extension.</returns>
    /// <exception cref="PpdsException">Thrown when package has no content.</exception>
    public Task<(byte[] Content, string FileName)> DownloadPackageAsync(
        Guid packageId,
        CancellationToken cancellationToken = default)
        => DownloadPackageAsync(packageId, cancellationToken, null);

    /// <inheritdoc />
    public async Task<(byte[] Content, string FileName)> DownloadPackageAsync(
        Guid packageId,
        CancellationToken cancellationToken,
        IProgressReporter? progress)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Entity entity;
            await using (var client = await _pool.GetClientAsync(cancellationToken: cancellationToken))
            {
                // Keep legacy retrieval independent of file-column availability.
                entity = await RetrieveAsync(PluginPackage.EntityLogicalName, packageId,
                    new ColumnSet(PluginPackage.Fields.Name, PluginPackage.Fields.Version, PluginPackage.Fields.Content),
                    client, cancellationToken);
            }

            var name = entity.GetAttributeValue<string>(PluginPackage.Fields.Name) ?? "package";
            var version = entity.GetAttributeValue<string>(PluginPackage.Fields.Version);
            var content = entity.GetAttributeValue<string>(PluginPackage.Fields.Content);
            byte[] bytes;
            if (!string.IsNullOrEmpty(content))
            {
                bytes = Convert.FromBase64String(content);
            }
            else
            {
                Entity files;
                await using (var client = await _pool.GetClientAsync(cancellationToken: cancellationToken))
                {
                    files = await RetrieveAsync(PluginPackage.EntityLogicalName, packageId,
                        new ColumnSet(PluginPackage.Fields.Package, PluginPackage.Fields.FileId), client, cancellationToken);
                }
                if (files.Id != packageId || files.LogicalName != PluginPackage.EntityLogicalName)
                    throw PackageDownloadFailed("The package file lookup returned an unexpected record.");

                var columns = new[] { PluginPackage.Fields.Package, PluginPackage.Fields.FileId };
                var populated = new List<string>();
                foreach (var column in columns)
                {
                    var fileId = files.GetAttributeValue<Guid?>(column);
                    if (fileId == Guid.Empty)
                        throw PackageDownloadFailed("The package has an invalid file identifier.");
                    if (fileId.HasValue)
                        populated.Add(column);
                }
                if (populated.Count == 0)
                    throw new PpdsException(ErrorCodes.Plugin.NoContent, $"Package '{name}' has no content.");
                if (populated.Count != 1)
                    throw PackageDownloadFailed("The package has multiple populated file columns; a download cannot be selected unambiguously.");

                progress?.ReportPhase("Downloading package", name);
                bytes = await DownloadPackageFileAsync(packageId, populated[0], cancellationToken, progress);
            }

            // Preserve the established NuGet filename, independent of storage format.
            var fileName = !string.IsNullOrEmpty(version) ? $"{name}.{version}.nupkg" : $"{name}.nupkg";
            cancellationToken.ThrowIfCancellationRequested();
            return (bytes, SafeFileName(fileName));
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (Exception ex)
        {
            // Provider diagnostics can contain continuation tokens; retain them privately.
            const string message = "The package download failed.";
            throw ex switch
            {
                DataverseAuthenticationException auth => new PpdsAuthException(
                    auth.RequiresReauthentication ? ErrorCodes.Auth.Expired : ErrorCodes.Auth.InsufficientPermissions,
                    message, auth) { RequiresReauthentication = auth.RequiresReauthentication },
                AuthenticationException auth => new PpdsAuthException(
                    auth.ErrorCode ?? ErrorCodes.Auth.InvalidCredentials, message, auth)
                    { RequiresReauthentication = true },
                DataverseConnectionException => new PpdsException(ErrorCodes.Connection.Failed, message, ex),
                ServiceProtectionException => new PpdsException(ErrorCodes.Connection.Throttled, message, ex),
                TimeoutException => new PpdsException(ErrorCodes.Connection.Timeout, message, ex),
                _ => new PpdsException(ErrorCodes.Plugin.DownloadFailed, message, ex)
            };
        }
    }

    private async Task<byte[]> DownloadPackageFileAsync(
        Guid packageId, string column, CancellationToken cancellationToken, IProgressReporter? progress)
    {
        const int chunkSize = 4 * 1024 * 1024;
        cancellationToken.ThrowIfCancellationRequested();
        // D2 exception: one continuation-token transfer must not rotate pool principals.
        // Token portability across application users is not a documented SDK guarantee.
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var initialize = new OrganizationRequest("InitializeFileBlocksDownload")
        {
            ["Target"] = new EntityReference(PluginPackage.EntityLogicalName, packageId),
            ["FileAttributeName"] = column
        };
        var initialized = await ExecuteAsync(initialize, client, cancellationToken);
        if (!initialized.Results.TryGetValue("FileContinuationToken", out var tokenValue) ||
            tokenValue is not string token || string.IsNullOrWhiteSpace(token) ||
            !initialized.Results.TryGetValue("FileSizeInBytes", out var sizeValue) ||
            sizeValue is not long size || size <= 0 || size > Array.MaxLength ||
            !initialized.Results.TryGetValue("IsChunkingSupported", out var chunkingValue) ||
            chunkingValue is not bool chunking)
            throw PackageDownloadFailed("The package download returned invalid file metadata.");

        var content = new byte[(int)size];
        long offset = 0;
        while (offset < size)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var length = chunking ? Math.Min(chunkSize, size - offset) : size;
            var request = new OrganizationRequest("DownloadBlock")
            {
                ["FileContinuationToken"] = token,
                ["Offset"] = offset,
                ["BlockLength"] = length
            };
            var downloaded = await ExecuteAsync(request, client, cancellationToken);
            if (!downloaded.Results.TryGetValue("Data", out var data) ||
                data is not byte[] block || block.LongLength != length)
                throw PackageDownloadFailed("The package download returned an incomplete or oversized block.");
            Buffer.BlockCopy(block, 0, content, (int)offset, block.Length);
            offset += block.Length;
            progress?.ReportProgress(new ProgressSnapshot
            {
                CurrentItem = (int)offset, TotalItems = (int)size,
                StatusMessage = "Downloading package bytes"
            });
        }
        cancellationToken.ThrowIfCancellationRequested();
        return content;
    }

    private static PpdsException PackageDownloadFailed(string message)
        => new(ErrorCodes.Plugin.DownloadFailed, message);

    #endregion

    #region Unregister Operations

    /// <summary>
    /// Unregisters a step image by ID.
    /// </summary>
    public async Task<UnregisterResult> UnregisterImageAsync(Guid imageId, CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.image.unregister");
        // Get image info first
        var query = new QueryExpression(SdkMessageProcessingStepImage.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                SdkMessageProcessingStepImage.Fields.Name,
                SdkMessageProcessingStepImage.Fields.IsManaged)
        };
        query.Criteria.AddCondition(SdkMessageProcessingStepImage.Fields.SdkMessageProcessingStepImageId, ConditionOperator.Equal, imageId);

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var results = await RetrieveMultipleAsync(query, client, cancellationToken);
        var entity = results.Entities.FirstOrDefault()
            ?? throw new UnregisterException(
                $"Image with ID {imageId} not found.",
                imageId.ToString(),
                "Image",
                ErrorCodes.Plugin.NotFound);

        var name = entity.GetAttributeValue<string>(SdkMessageProcessingStepImage.Fields.Name) ?? string.Empty;
        await DeleteAsync(SdkMessageProcessingStepImage.EntityLogicalName, imageId, client, cancellationToken);

        return new UnregisterResult
        {
            EntityName = name,
            EntityType = "Image",
            ImagesDeleted = 1
        };
    }

    /// <summary>
    /// Unregisters a processing step and optionally its images.
    /// </summary>
    public async Task<UnregisterResult> UnregisterStepAsync(Guid stepId, bool force = false, CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.step.unregister");
        // Get step info
        var step = await GetStepByNameOrIdAsync(stepId.ToString(), cancellationToken)
            ?? throw new UnregisterException(
                $"Step with ID {stepId} not found.",
                stepId.ToString(),
                "Step",
                ErrorCodes.Plugin.NotFound);

        // Fetch secure config reference before deleting the step
        var secureConfigId = await GetSecureConfigIdForStepAsync(stepId, cancellationToken);

        // Check for images
        var images = await ListImagesForStepAsync(stepId, cancellationToken);

        if (images.Count > 0 && !force)
        {
            throw new UnregisterException(
                $"Cannot unregister step: {step.Name}. Step has {images.Count} image(s). Use --cascade to cascade delete all images.",
                step.Name,
                "Step",
                ErrorCodes.Plugin.HasChildren,
                imageCount: images.Count);
        }

        var result = new UnregisterResult
        {
            EntityName = step.Name,
            EntityType = "Step"
        };

        // Delete images in parallel if force
        if (images.Count > 0)
        {
            var parallelism = _pool.GetTotalRecommendedParallelism();
            await Parallel.ForEachAsync(
                images,
                new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken },
                async (image, ct) =>
                {
                    await using var imageClient = await _pool.GetClientAsync(cancellationToken: ct);
                    await DeleteAsync(SdkMessageProcessingStepImage.EntityLogicalName, image.Id, imageClient, ct);
                });
            result.ImagesDeleted = images.Count;
        }

        // Delete step
        await using var stepClient = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        await DeleteAsync(SdkMessageProcessingStep.EntityLogicalName, stepId, stepClient, cancellationToken);
        result.StepsDeleted = 1;

        // Clean up orphaned secure config record after step is deleted
        if (secureConfigId.HasValue)
        {
            await using var secureConfigClient = await _pool.GetClientAsync(cancellationToken: cancellationToken);
            await DeleteAsync(SecureConfigEntityName, secureConfigId.Value, secureConfigClient, cancellationToken);
        }

        return result;
    }

    /// <summary>
    /// Unregisters a plugin type and optionally its steps and images.
    /// </summary>
    public Task<UnregisterResult> UnregisterPluginTypeAsync(Guid pluginTypeId, bool force = false, CancellationToken cancellationToken = default)
        => UnregisterPluginTypeCoreAsync(pluginTypeId, force, alone: true, cancellationToken);

    /// <param name="alone">False for one type of an assembly that is being unregistered: other types can be gone already.</param>
    private async Task<UnregisterResult> UnregisterPluginTypeCoreAsync(Guid pluginTypeId, bool force, bool alone, CancellationToken cancellationToken)
    {
        _guard.EnsureCanMutate("plugins.pluginType.unregister");
        // Get type info
        var pluginType = await GetPluginTypeByNameOrIdAsync(pluginTypeId.ToString(), cancellationToken)
            ?? throw new UnregisterException(
                $"Plugin type with ID {pluginTypeId} not found.",
                pluginTypeId.ToString(),
                "Type",
                ErrorCodes.Plugin.NotFound);

        // Check for steps
        var steps = await ListStepsToUnregisterAsync("Type", pluginType.TypeName, [pluginType], cancellationToken);

        if (steps.Count > 0 && !force)
        {
            throw new UnregisterException(
                $"Cannot unregister plugin type: {pluginType.TypeName}. Type has {steps.Count} active step(s). Use --cascade to cascade delete all steps and images.",
                pluginType.TypeName,
                "Type",
                ErrorCodes.Plugin.HasChildren,
                stepCount: steps.Count);
        }

        if (alone)
            await RefuseWhenInUseAsync("Type", pluginType.TypeName, PluginType.EntityLogicalName, pluginTypeId, [], [pluginType], steps, cancellationToken);

        var result = new UnregisterResult
        {
            EntityName = pluginType.TypeName,
            EntityType = "Type"
        };

        // Delete steps (and their images) in sequence
        foreach (var step in steps)
        {
            var stepResult = await UnregisterStepAsync(step.Id, force: true, cancellationToken);
            result += stepResult;
        }

        if (alone && steps.Count == 0)
        {
            await DeleteWithoutStepsAsync("Type", pluginType.TypeName, PluginType.EntityLogicalName, pluginTypeId, cancellationToken);
        }
        else
        {
            await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
            await DeleteAsync(PluginType.EntityLogicalName, pluginTypeId, client, cancellationToken);
        }
        result.TypesDeleted = 1;

        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Guid, string>> ListDataProvidersByPluginTypeAsync(CancellationToken cancellationToken = default)
    {
        // All columns: a data provider names a type in any of about twenty "...plugin" columns, none of them a lookup.
        var query = new QueryExpression(EntityDataProvider.EntityLogicalName) { ColumnSet = new ColumnSet(true) };
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        return (await RetrieveAllPagesAsync(query, client, cancellationToken))
            .SelectMany(provider => provider.Attributes
                .Where(column => column.Key.EndsWith("plugin", StringComparison.Ordinal) && column.Value is Guid)
                .Select(column => (TypeId: (Guid)column.Value, Name: provider.GetAttributeValue<string>(EntityDataProvider.Fields.Name) ?? "(no name)")))
            .GroupBy(use => use.TypeId)
            .ToDictionary(uses => uses.Key, uses => string.Join(", ", uses.Select(use => use.Name).Distinct().Select(name => $"\"{name}\"")));
    }

    /// <summary>
    /// Refuses, before the first delete, when something that stays behind uses the record or one of its types (GH #2273).
    /// Dataverse protects a type in a package only as long as the whole package is deleted: it deletes the type alone,
    /// and a data provider that uses it then points at nothing. So data providers are read here for every case.
    /// </summary>
    private async Task RefuseWhenInUseAsync(
        string entityType, string entityName, string logicalName, Guid id,
        IReadOnlyCollection<PluginAssemblyInfo> assemblies, IReadOnlyCollection<PluginTypeInfo> types, IReadOnlyCollection<PluginStepInfo> steps,
        CancellationToken cancellationToken)
    {
        if (types.Count > 0)
        {
            var providers = await ListDataProvidersByPluginTypeAsync(cancellationToken);
            var uses = types.Where(type => providers.ContainsKey(type.Id)).Select(type => $"{providers[type.Id]} uses {type.TypeName}").ToList();
            if (uses.Count > 0)
                throw new UnregisterException(
                    $"Cannot unregister {entityType.ToLowerInvariant()}: {entityName}. A data provider still uses {(entityType == "Type" ? "it" : "one of its plugin types")}: {string.Join(", ", uses)}. " +
                    "Nothing was deleted. Remove that data provider with 'ppds data-providers unregister', or give it another type, then try again. --cascade does not help.",
                    entityName, entityType, ErrorCodes.Plugin.InUse)
                {
                    InTheWay = string.Join(", ", uses)
                };
        }

        // Without steps the record is deleted in one request, which Dataverse refuses as a whole.
        if (steps.Count == 0) return;

        var goesWithIt = assemblies.Select(a => a.Id).Concat(types.Select(t => t.Id)).Concat(steps.Select(s => s.Id)).ToHashSet();
        var request = new RetrieveDependenciesForDeleteRequest { ObjectId = id, ComponentType = await ComponentTypeOfAsync(logicalName, cancellationToken) };
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var response = (RetrieveDependenciesForDeleteResponse)await ExecuteAsync(request, client, cancellationToken);
        var others = response.EntityCollection.Entities
            .Select(dependency => dependency.GetAttributeValue<Guid>("dependentcomponentobjectid"))
            .Where(dependent => !goesWithIt.Contains(dependent)).Distinct().Count();
        if (others > 0)
            throw new UnregisterException(
                $"Cannot unregister {entityType.ToLowerInvariant()}: {entityName}. {others} other component(s) still use it, for example a workflow that runs one of its activities. " +
                "Nothing was deleted. Remove or change them first, then try again. --cascade does not help.",
                entityName, entityType, ErrorCodes.Plugin.InUse);
    }

    private async Task<int> ComponentTypeOfAsync(string logicalName, CancellationToken cancellationToken)
    {
        if (logicalName == PluginType.EntityLogicalName) return (int)componenttype.PluginType;
        if (logicalName == PluginAssembly.EntityLogicalName) return (int)componenttype.PluginAssembly;

        // A package's component type has no fixed number; each environment assigns its own.
        var query = new QueryExpression("solutioncomponentdefinition") { ColumnSet = new ColumnSet("solutioncomponenttype") };
        query.Criteria.AddCondition("primaryentityname", ConditionOperator.Equal, logicalName);
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        return (await RetrieveMultipleAsync(query, client, cancellationToken)).Entities.FirstOrDefault()?.GetAttributeValue<int?>("solutioncomponenttype")
            ?? throw new PpdsException(ErrorCodes.Operation.NotSupported,
                $"This environment lists no component type for '{logicalName}', so PPDS cannot check what still uses it. Nothing was deleted.");
    }

    /// <summary>
    /// Deletes a package, assembly or type that has no step, by that one record. Dataverse removes its assemblies and
    /// types with it. When something else uses one of them, for example a workflow, it refuses and keeps them all.
    /// Deleting the types first would lose them before that refusal.
    /// </summary>
    private async Task DeleteWithoutStepsAsync(
        string entityType, string entityName, string logicalName, Guid id, CancellationToken cancellationToken)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        try
        {
            await DeleteAsync(logicalName, id, client, cancellationToken);
        }
        catch (FaultException<OrganizationServiceFault> ex) when (ex.Detail?.ErrorCode == ComponentIsReferenced)
        {
            throw new UnregisterException(
                $"Cannot unregister {entityType.ToLowerInvariant()}: {entityName}. Something else still uses it, for example a workflow that runs one of its activities. " +
                "Nothing was deleted. Remove or change that first, then try again. --cascade does not help.",
                entityName,
                entityType,
                ErrorCodes.Plugin.InUse);
        }
    }

    /// <summary>Dataverse's code for "the component cannot be deleted because it is referenced by other components".</summary>
    private const int ComponentIsReferenced = unchecked((int)0x8004F01F);

    /// <summary>
    /// Lists the steps of the types that are about to be deleted, and refuses when one is hidden (GH #2378). Dataverse
    /// does not delete a type that still has a step, and a hidden step is usually the one it made for a Custom API,
    /// which would stop working without it.
    /// </summary>
    private async Task<List<PluginStepInfo>> ListStepsToUnregisterAsync(
        string entityType, string entityName, IEnumerable<PluginTypeInfo> types, CancellationToken cancellationToken)
    {
        var steps = new List<PluginStepInfo>();
        var hidden = new List<(PluginStepInfo Step, string TypeName)>();
        foreach (var type in types)
        {
            var typeSteps = await ListStepsForTypeAsync(type.Id, new PluginListOptions(IncludeHidden: true), cancellationToken);
            steps.AddRange(typeSteps);
            hidden.AddRange(typeSteps.Where(step => step.IsHidden).Select(step => (step, type.TypeName)));
        }

        if (hidden.Count > 0)
            throw new UnregisterException(
                $"Hidden steps are in the way, and PPDS does not delete them for you: {string.Join(", ", hidden.Select(h => $"\"{h.Step.Name}\" ({h.Step.Id}) of {h.TypeName}"))}. Nothing was deleted. " +
                "Dataverse makes such a step for each Custom API. Remove the Custom API first with 'ppds custom-apis unregister', " +
                "or a hidden step of your own with 'ppds plugins unregister step', then try again.",
                entityName,
                entityType,
                ErrorCodes.Plugin.HasHiddenSteps)
            {
                InTheWay = string.Join(", ", hidden.Select(h => $"\"{h.Step.Name}\" of {h.TypeName}"))
            };
        return steps;
    }

    /// <summary>
    /// Unregisters an assembly and optionally all its types, steps, and images.
    /// </summary>
    public Task<UnregisterResult> UnregisterAssemblyAsync(Guid assemblyId, bool force = false, CancellationToken cancellationToken = default)
        => UnregisterAssemblyCoreAsync(assemblyId, force, deleteAssemblyDirectly: true, cancellationToken);

    private async Task<UnregisterResult> UnregisterAssemblyCoreAsync(
        Guid assemblyId,
        bool force,
        bool deleteAssemblyDirectly,
        CancellationToken cancellationToken)
    {
        _guard.EnsureCanMutate("plugins.assembly.unregister");
        // Get assembly info
        var assembly = await GetAssemblyByIdAsync(assemblyId, cancellationToken)
            ?? throw new UnregisterException(
                $"Assembly with ID {assemblyId} not found.",
                assemblyId.ToString(),
                "Assembly",
                ErrorCodes.Plugin.NotFound);

        if (deleteAssemblyDirectly && assembly.PackageId.HasValue)
        {
            throw new UnregisterException(
                $"Cannot unregister assembly: {assembly.Name}. Assembly is owned by plugin package {assembly.PackageId.Value}. " +
                $"Unregister the owning package instead: ppds plugins unregister package {assembly.PackageId.Value}.",
                assembly.Name,
                "Assembly",
                ErrorCodes.Operation.NotSupported);
        }

        // Get types and their steps
        var types = await ListTypesForAssemblyAsync(assemblyId, cancellationToken);
        var steps = await ListStepsToUnregisterAsync("Assembly", assembly.Name, types, cancellationToken);
        var totalSteps = steps.Count;

        if (totalSteps > 0 && !force)
        {
            throw new UnregisterException(
                $"Cannot unregister assembly: {assembly.Name}. Assembly has {types.Count} plugin type(s) with {totalSteps} active step(s). Use --cascade to cascade delete all children.",
                assembly.Name,
                "Assembly",
                ErrorCodes.Plugin.HasChildren,
                typeCount: types.Count,
                stepCount: totalSteps);
        }

        // For a package this was checked for all its assemblies at once.
        if (deleteAssemblyDirectly)
            await RefuseWhenInUseAsync("Assembly", assembly.Name, PluginAssembly.EntityLogicalName, assemblyId, [], types, steps, cancellationToken);

        var result = new UnregisterResult
        {
            EntityName = assembly.Name,
            EntityType = "Assembly"
        };

        if (totalSteps == 0 && deleteAssemblyDirectly)
        {
            await DeleteWithoutStepsAsync("Assembly", assembly.Name, PluginAssembly.EntityLogicalName, assemblyId, cancellationToken);
            result.TypesDeleted = types.Count;
            result.AssembliesDeleted = 1;
            return result;
        }

        // Delete types (and their steps/images) in sequence
        foreach (var type in types)
        {
            var typeResult = await UnregisterPluginTypeCoreAsync(type.Id, force: true, alone: false, cancellationToken);
            result += typeResult;
        }

        if (deleteAssemblyDirectly)
        {
            await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
            await DeleteAsync(PluginAssembly.EntityLogicalName, assemblyId, client, cancellationToken);
        }

        result.AssembliesDeleted = 1;

        return result;
    }

    /// <summary>
    /// Unregisters a plugin package with its assemblies and types, and optionally their steps and images.
    /// </summary>
    public async Task<UnregisterResult> UnregisterPackageAsync(Guid packageId, bool force = false, CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.package.unregister");
        // Get package info
        var package = await GetPackageByIdAsync(packageId, cancellationToken)
            ?? throw new UnregisterException(
                $"Package with ID {packageId} not found.",
                packageId.ToString(),
                "Package",
                ErrorCodes.Plugin.NotFound);

        // Get assemblies
        var assemblies = await ListAssembliesForPackageAsync(packageId, cancellationToken);

        var types = new List<PluginTypeInfo>();
        foreach (var assembly in assemblies)
            types.AddRange(await ListTypesForAssemblyAsync(assembly.Id, cancellationToken));

        // A hidden step in any assembly must stop this before the first assembly loses its types.
        var steps = await ListStepsToUnregisterAsync("Package", package.Name, types, cancellationToken);

        // A package always brings its assemblies and their types, so only steps, which someone added, need --cascade.
        if (steps.Count > 0 && !force)
        {
            throw new UnregisterException(
                $"Cannot unregister package: {package.Name}. Package has {assemblies.Count} assembly(ies) with {types.Count} plugin type(s) and {steps.Count} active step(s). Use --cascade to cascade delete all children.",
                package.Name,
                "Package",
                ErrorCodes.Plugin.HasChildren,
                assemblyCount: assemblies.Count,
                typeCount: types.Count,
                stepCount: steps.Count);
        }

        await RefuseWhenInUseAsync("Package", package.Name, PluginPackage.EntityLogicalName, packageId, assemblies, types, steps, cancellationToken);

        var result = new UnregisterResult
        {
            EntityName = package.Name,
            EntityType = "Package"
        };

        if (steps.Count == 0)
        {
            await DeleteWithoutStepsAsync("Package", package.Name, PluginPackage.EntityLogicalName, packageId, cancellationToken);
            result.TypesDeleted = types.Count;
            result.AssembliesDeleted = assemblies.Count;
            result.PackagesDeleted = 1;
            return result;
        }

        // Package-owned assemblies cannot be deleted directly. Delete their manually
        // registered descendants, then let deleting the package cascade the assemblies.
        foreach (var assembly in assemblies)
        {
            var assemblyResult = await UnregisterAssemblyCoreAsync(
                assembly.Id,
                force: true,
                deleteAssemblyDirectly: false,
                cancellationToken);
            result += assemblyResult;
        }

        // Delete package
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        await DeleteAsync(PluginPackage.EntityLogicalName, packageId, client, cancellationToken);
        result.PackagesDeleted = 1;

        return result;
    }

    #endregion

    #region Solution Operations

    /// <summary>
    /// Adds a component to a solution.
    /// </summary>
    /// <param name="componentId">The component ID.</param>
    /// <param name="componentType">The component type code.</param>
    /// <param name="solutionName">The solution unique name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task AddToSolutionAsync(
        Guid componentId,
        int componentType,
        string solutionName,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.addToSolution");
        var request = new AddSolutionComponentRequest
        {
            ComponentId = componentId,
            ComponentType = componentType,
            SolutionUniqueName = solutionName,
            AddRequiredComponents = false
        };

        try
        {
            await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
            await ExecuteAsync(request, client, cancellationToken);
        }
        catch (FaultException<OrganizationServiceFault> ex) when (ex.Detail?.ErrorCode == -2147159998)
        {
            // Error code 0x80048542: Component already exists in the solution
            // This is expected when re-deploying - not an error
            _logger.LogDebug(
                "Component {ComponentId} already exists in solution {SolutionName}, skipping",
                componentId, solutionName);
        }
    }

    #endregion

    #region Enable/Disable Operations

    /// <summary>
    /// Enables a plugin processing step.
    /// </summary>
    /// <param name="stepId">The step ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task EnableStepAsync(Guid stepId, CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.step.enable");
        try
        {
            await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
            await SetStepStateAsync(stepId, sdkmessageprocessingstep_statecode.Enabled, client, cancellationToken);
        }
        catch (PpdsException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new PpdsException(
                ErrorCodes.Plugin.SetStateFailed,
                $"Failed to enable plugin step '{stepId}'.",
                ex);
        }
    }

    /// <summary>
    /// Disables a plugin processing step.
    /// </summary>
    /// <param name="stepId">The step ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task DisableStepAsync(Guid stepId, CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.step.disable");
        try
        {
            await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
            await SetStepStateAsync(stepId, sdkmessageprocessingstep_statecode.Disabled, client, cancellationToken);
        }
        catch (PpdsException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new PpdsException(
                ErrorCodes.Plugin.SetStateFailed,
                $"Failed to disable plugin step '{stepId}'.",
                ex);
        }
    }

    #endregion

    /// <summary>Resolves a run-as selector to one stable user identity; null means CallingUser.</summary>
    public async Task<Guid?> ResolveRunAsUserAsync(string? selector, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            selector = PluginRegistrationNormalizer.NormalizeRunAsUser(selector);
            if (selector == null) return null;
            // The plug-in runs with this user's rights, so an id that .NET would read as another user's is refused (#1949).
            if (RecordIdText.IsDamagedId(selector))
                throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                    $"runAsUser resembles a user id but is not exactly one: {RecordIdText.Rule}.");
            await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
            var resolved = await ResolveUserIdAsync(selector, client, cancellationToken);
            return resolved ?? throw new PpdsException(ErrorCodes.Plugin.UserNotFound,
                $"Could not resolve user '{selector}'; supply a valid systemuser GUID, domain name, or email address.");
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (Exception ex)
        {
            throw new PpdsException(ExceptionMapper.Map(ex).Code,
                "Plugin user context validation could not be completed.", ex);
        }
    }

    #region Private Helpers

    /// <inheritdoc />
    public async Task RequireUnmanagedSolutionAsync(string solutionName, CancellationToken cancellationToken = default)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        await RequireUnmanagedSolutionAsync(solutionName, client, cancellationToken);
    }

    private async Task RequireUnmanagedSolutionAsync(string solutionName, IOrganizationService client, CancellationToken cancellationToken)
    {
        var query = new QueryExpression(Solution.EntityLogicalName) { ColumnSet = new ColumnSet(Solution.Fields.IsManaged) };
        query.Criteria.AddCondition(Solution.Fields.UniqueName, ConditionOperator.Equal, solutionName);
        var solution = (await RetrieveMultipleAsync(query, client, cancellationToken)).Entities.FirstOrDefault()
            ?? throw new PpdsException(ErrorCodes.Solution.NotFound,
                $"Solution '{solutionName}' was not found. Give its unique name, not its display name. Nothing was written.");
        if (solution.GetAttributeValue<bool?>(Solution.Fields.IsManaged) == true)
            throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                $"Solution '{solutionName}' is managed, so nothing can be added to it. Nothing was written.");
    }

    private async Task<Guid> CreateStepAsync(
        SdkMessageProcessingStep step,
        string? solutionName,
        IOrganizationService client,
        CancellationToken cancellationToken,
        PluginMutationJournal mutations)
    {
        var id = await mutations.RunAsync(step.LogicalName, "create", "row", null, () => CreateAsync(step, client, cancellationToken), cancellationToken);
        if (!string.IsNullOrEmpty(solutionName))
            await mutations.RunAsync(step.LogicalName, "associate", "solution", id,
                () => AddToSolutionAsync(id, ComponentTypeSdkMessageProcessingStep, solutionName, cancellationToken), cancellationToken);
        return id;
    }

    /// <summary>
    /// Creates an entity with atomic solution association using CreateRequest.SolutionUniqueName.
    /// This is the SDK equivalent of the MSCRM.SolutionUniqueName HTTP header.
    /// </summary>
    private async Task<Guid> CreateWithSolutionHeaderAsync(
        Entity entity,
        string? solutionName,
        CancellationToken cancellationToken)
    {
        var request = new CreateRequest { Target = entity };

        if (!string.IsNullOrEmpty(solutionName))
        {
            request.Parameters["SolutionUniqueName"] = solutionName;
        }

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var response = (CreateResponse)await ExecuteAsync(request, client, cancellationToken);
        return response.id;
    }

    // internal (not private) so PluginStepIdentity can canonicalize config-side stage/mode tokens
    // through the exact same mapping the write path uses — see PluginStepIdentity.Normalize.
    internal static string MapStageFromValue(int value) => value switch
    {
        StagePreValidation => "PreValidation",
        StagePreOperation => "PreOperation",
        StageMainOperation => "MainOperation",
        StagePostOperation => "PostOperation",
        _ => value.ToString()
    };

    internal static string MapModeFromValue(int value) => value switch
    {
        0 => "Synchronous",
        1 => "Asynchronous",
        _ => value.ToString()
    };

    private static string MapImageTypeFromValue(int value) => value switch
    {
        0 => "PreImage",
        1 => "PostImage",
        2 => "Both",
        _ => value.ToString()
    };

    internal static int MapStageToValue(string stage) => stage switch
    {
        "PreValidation" => StagePreValidation,
        "PreOperation" => StagePreOperation,
        "MainOperation" => StageMainOperation,
        "PostOperation" => StagePostOperation,
        _ => int.TryParse(stage, out var v) ? v : StagePostOperation
    };

    internal static int MapModeToValue(string mode) => mode switch
    {
        "Synchronous" => 0,
        "Asynchronous" => 1,
        _ => int.TryParse(mode, out var v) ? v : 0
    };

    private static int MapImageTypeToValue(string imageType) => imageType switch
    {
        "PreImage" => 0,
        "PostImage" => 1,
        "Both" => 2,
        _ => int.TryParse(imageType, out var v) ? v : 0
    };

    private static string MapDeploymentFromValue(int value) => value switch
    {
        0 => "ServerOnly",
        1 => "Offline",
        2 => "Both",
        _ => value.ToString()
    };

    private static int MapDeploymentToValue(string? deployment) => deployment switch
    {
        "ServerOnly" or null => 0,
        "Offline" => 1,
        "Both" => 2,
        _ => int.TryParse(deployment, out var v) ? v : 0
    };

    private static sdkmessageprocessingstep_invocationsource MapInvocationSourceToValue(string? invocationSource) =>
        invocationSource switch
        {
            "Parent" => sdkmessageprocessingstep_invocationsource.Parent,
            "Child" => sdkmessageprocessingstep_invocationsource.Child,
            "Internal" => sdkmessageprocessingstep_invocationsource.Internal,
            _ => sdkmessageprocessingstep_invocationsource.Parent
        };

    // Native async helpers - use async SDK when available, otherwise fall back to Task.Run
    private static async Task<EntityCollection> RetrieveMultipleAsync(
        QueryExpression query,
        IOrganizationService client,
        CancellationToken cancellationToken = default)
    {
        if (client is IOrganizationServiceAsync2 asyncService)
            return await asyncService.RetrieveMultipleAsync(query, cancellationToken);
        return await Task.Run(() => client.RetrieveMultiple(query), cancellationToken);
    }

    // Default Dataverse page size. Explicit paging is required to retrieve >5000 records.
    private const int DefaultPageSize = 5000;

    /// <summary>
    /// Retrieves every page of results for <paramref name="query"/>, aggregating all entities
    /// into a single list. Guards against silent truncation for large plugin catalogs by
    /// looping until <see cref="EntityCollection.MoreRecords"/> is false. The caller should not
    /// pre-set <see cref="QueryExpression.PageInfo"/>; this helper overwrites it per iteration.
    /// </summary>
    private static async Task<List<Entity>> RetrieveAllPagesAsync(
        QueryExpression query,
        IOrganizationService client,
        CancellationToken cancellationToken = default)
    {
        var all = new List<Entity>();
        var pageNumber = 1;
        string? pagingCookie = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            query.PageInfo = new PagingInfo
            {
                Count = DefaultPageSize,
                PageNumber = pageNumber,
                PagingCookie = pagingCookie
            };

            var results = await RetrieveMultipleAsync(query, client, cancellationToken);
            all.AddRange(results.Entities);

            if (!results.MoreRecords)
                break;

            pagingCookie = results.PagingCookie;
            pageNumber++;
        }

        return all;
    }

    private static async Task<Guid> CreateAsync(
        Entity entity,
        IOrganizationService client,
        CancellationToken cancellationToken = default)
    {
        if (client is IOrganizationServiceAsync2 asyncService)
            return await asyncService.CreateAsync(entity, cancellationToken);
        return await Task.Run(() => client.Create(entity), cancellationToken);
    }

    private static async Task UpdateAsync(
        Entity entity,
        IOrganizationService client,
        CancellationToken cancellationToken = default)
    {
        if (client is IOrganizationServiceAsync2 asyncService)
            await asyncService.UpdateAsync(entity, cancellationToken);
        else
            await Task.Run(() => client.Update(entity), cancellationToken);
    }

    private static async Task DeleteAsync(
        string entityName,
        Guid id,
        IOrganizationService client,
        CancellationToken cancellationToken = default)
    {
        if (client is IOrganizationServiceAsync2 asyncService)
            await asyncService.DeleteAsync(entityName, id, cancellationToken);
        else
            await Task.Run(() => client.Delete(entityName, id), cancellationToken);
    }

    private static async Task<OrganizationResponse> ExecuteAsync(
        OrganizationRequest request,
        IOrganizationService client,
        CancellationToken cancellationToken = default)
    {
        if (client is IOrganizationServiceAsync2 asyncService)
            return await asyncService.ExecuteAsync(request, cancellationToken);
        return await Task.Run(() => client.Execute(request), cancellationToken);
    }

    private static async Task<Entity> RetrieveAsync(
        string entityName,
        Guid id,
        ColumnSet columnSet,
        IOrganizationService client,
        CancellationToken cancellationToken = default)
    {
        if (client is IOrganizationServiceAsync2 asyncService)
            return await asyncService.RetrieveAsync(entityName, id, columnSet, cancellationToken);
        return await Task.Run(() => client.Retrieve(entityName, id, columnSet), cancellationToken);
    }

    /// <summary>
    /// Resolves a username (domain name or email) to a systemuser GUID.
    /// </summary>
    /// <param name="username">The username, domain name, or email address.</param>
    /// <param name="client">The Dataverse client.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The user's GUID, or null if not found.</returns>
    private static async Task<Guid?> ResolveUserIdAsync(
        string username,
        IOrganizationService client,
        CancellationToken cancellationToken)
    {
        username = username.Trim();
        var query = new QueryExpression(SystemUser.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(SystemUser.Fields.SystemUserId),
            TopCount = 2
        };

        if (RecordIdText.TryParse(username, out var userId))
            query.Criteria.AddCondition(SystemUser.Fields.SystemUserId, ConditionOperator.Equal, userId);
        else
        {
            var filter = new FilterExpression(LogicalOperator.Or);
            filter.AddCondition(SystemUser.Fields.DomainName, ConditionOperator.Equal, username);
            filter.AddCondition(SystemUser.Fields.InternalEMailAddress, ConditionOperator.Equal, username);
            query.Criteria.AddFilter(filter);
        }

        var result = await RetrieveMultipleAsync(query, client, cancellationToken);
        if (result.Entities.Count > 1)
            throw new PpdsException(ErrorCodes.Validation.InvalidValue, "runAsUser matches multiple users; supply an explicit systemuser GUID.");
        return result.Entities.FirstOrDefault()?.Id;
    }

    /// <summary>
    /// Sets the state of a plugin step (enabled or disabled).
    /// </summary>
    /// <param name="stepId">The step ID.</param>
    /// <param name="state">The target state.</param>
    /// <param name="client">The Dataverse client.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    private static async Task SetStepStateAsync(
        Guid stepId,
        sdkmessageprocessingstep_statecode state,
        IOrganizationService client,
        CancellationToken cancellationToken)
    {
        var statusCode = state == sdkmessageprocessingstep_statecode.Enabled
            ? sdkmessageprocessingstep_statuscode.Enabled
            : sdkmessageprocessingstep_statuscode.Disabled;

        var request = new SetStateRequest
        {
            EntityMoniker = new EntityReference(SdkMessageProcessingStep.EntityLogicalName, stepId),
            State = new OptionSetValue((int)state),
            Status = new OptionSetValue((int)statusCode)
        };
        await ExecuteAsync(request, client, cancellationToken);
    }

    #endregion
}

#region Info Models

/// <summary>
/// Information about a plugin assembly in Dataverse.
/// </summary>
public sealed class PluginAssemblyInfo
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Version { get; set; }
    public string? PublicKeyToken { get; set; }
    public int IsolationMode { get; set; }
    public int SourceType { get; set; }
    public bool IsManaged { get; set; }
    internal bool IsHidden { get; set; }
    public Guid? PackageId { get; set; }
    public DateTime? CreatedOn { get; set; }
    public DateTime? ModifiedOn { get; set; }
}

/// <summary>
/// Information about a plugin package (NuGet) in Dataverse.
/// </summary>
public sealed class PluginPackageInfo
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? UniqueName { get; set; }
    public string? Version { get; set; }
    public bool IsManaged { get; set; }
    public DateTime? CreatedOn { get; set; }
    public DateTime? ModifiedOn { get; set; }
}

/// <summary>
/// Information about a plugin type in Dataverse.
/// </summary>
public sealed class PluginTypeInfo
{
    public Guid Id { get; set; }
    public string TypeName { get; set; } = string.Empty;
    public string? FriendlyName { get; set; }
    public Guid? AssemblyId { get; set; }
    public string? AssemblyName { get; set; }
    public bool IsManaged { get; set; }
    public DateTime? CreatedOn { get; set; }
    public DateTime? ModifiedOn { get; set; }
}

/// <summary>
/// Information about a processing step in Dataverse.
/// </summary>
public sealed class PluginStepInfo
{
    /// <summary>Requested non-nullable values absent from the response; never infer equality from defaults.</summary>
    public HashSet<string> UnavailableProperties { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool IsHidden { get; set; }
    public bool? CanBeBypassed { get; set; }
    public bool? CanUseReadOnlyConnection { get; set; }
    /// <summary>Whether a secure configuration is stored. Set only by GetStepByNameOrIdAsync; the value itself is never read.</summary>
    public bool HasSecureConfiguration { get; set; }
    public string? InvocationSource { get; set; }
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string PrimaryEntity { get; set; } = string.Empty;
    public string? SecondaryEntity { get; set; }
    public string Stage { get; set; } = string.Empty;
    public string Mode { get; set; } = string.Empty;
    public int ExecutionOrder { get; set; }
    public string? FilteringAttributes { get; set; }
    public string? Configuration { get; set; }
    public bool IsEnabled { get; set; }
    public string? Description { get; set; }
    public string Deployment { get; set; } = "ServerOnly";
    public Guid? ImpersonatingUserId { get; set; }
    public string? ImpersonatingUserName { get; set; }
    public bool AsyncAutoDelete { get; set; }
    public Guid? PluginTypeId { get; set; }
    public string? PluginTypeName { get; set; }
    public bool IsManaged { get; set; }
    public bool IsCustomizable { get; set; } = true;
    public DateTime? CreatedOn { get; set; }
    public DateTime? ModifiedOn { get; set; }
}

/// <summary>
/// Information about a step image in Dataverse.
/// </summary>
public sealed class PluginImageInfo
{
    public string? Description { get; set; }
    public HashSet<string> UnavailableProperties { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? EntityAlias { get; set; }
    public string ImageType { get; set; } = string.Empty;
    public string? Attributes { get; set; }
    public string? MessagePropertyName { get; set; }
    public Guid? StepId { get; set; }
    public string? StepName { get; set; }
    public bool IsManaged { get; set; }
    public bool IsCustomizable { get; set; } = true;
    public DateTime? CreatedOn { get; set; }
    public DateTime? ModifiedOn { get; set; }
}

/// <summary>
/// Result of an unregister operation.
/// </summary>
public sealed class UnregisterResult
{
    /// <summary>
    /// Name of the deleted entity.
    /// </summary>
    public string EntityName { get; set; } = string.Empty;

    /// <summary>
    /// Type of entity that was deleted (Package, Assembly, Type, Step, Image).
    /// </summary>
    public string EntityType { get; set; } = string.Empty;

    /// <summary>
    /// Number of packages deleted (for cascade operations).
    /// </summary>
    public int PackagesDeleted { get; set; }

    /// <summary>
    /// Number of assemblies deleted (for cascade operations).
    /// </summary>
    public int AssembliesDeleted { get; set; }

    /// <summary>
    /// Number of plugin types deleted (for cascade operations).
    /// </summary>
    public int TypesDeleted { get; set; }

    /// <summary>
    /// Number of steps deleted (for cascade operations).
    /// </summary>
    public int StepsDeleted { get; set; }

    /// <summary>
    /// Number of images deleted (for cascade operations).
    /// </summary>
    public int ImagesDeleted { get; set; }

    /// <summary>
    /// Gets the total number of entities deleted.
    /// </summary>
    public int TotalDeleted => PackagesDeleted + AssembliesDeleted + TypesDeleted + StepsDeleted + ImagesDeleted;

    /// <summary>
    /// Combines two unregister results.
    /// </summary>
    public static UnregisterResult operator +(UnregisterResult a, UnregisterResult b)
    {
        return new UnregisterResult
        {
            EntityName = a.EntityName,
            EntityType = a.EntityType,
            PackagesDeleted = a.PackagesDeleted + b.PackagesDeleted,
            AssembliesDeleted = a.AssembliesDeleted + b.AssembliesDeleted,
            TypesDeleted = a.TypesDeleted + b.TypesDeleted,
            StepsDeleted = a.StepsDeleted + b.StepsDeleted,
            ImagesDeleted = a.ImagesDeleted + b.ImagesDeleted
        };
    }
}

/// <summary>
/// Exception thrown when an unregister operation cannot proceed.
/// </summary>
public sealed class UnregisterException : PpdsException
{
    /// <summary>
    /// The name of the entity that could not be unregistered.
    /// </summary>
    public string EntityName { get; }

    /// <summary>
    /// The type of entity (Assembly, Package, Type, Step).
    /// </summary>
    public string EntityType { get; }

    /// <summary>
    /// Number of child assemblies that exist (for package).
    /// </summary>
    public int AssemblyCount { get; }

    /// <summary>
    /// Number of child types that exist (for assembly/package).
    /// </summary>
    public int TypeCount { get; }

    /// <summary>
    /// Number of child steps that exist (for type/assembly/package).
    /// </summary>
    public int StepCount { get; }

    /// <summary>
    /// Number of child images that exist (for step).
    /// </summary>
    public int ImageCount { get; }

    /// <summary>
    /// The hidden steps or data providers in the way, by name and plugin type, for a client that words the refusal itself.
    /// </summary>
    public string? InTheWay { get; init; }

    public UnregisterException(
        string message,
        string entityName,
        string entityType,
        string errorCode,
        int assemblyCount = 0,
        int typeCount = 0,
        int stepCount = 0,
        int imageCount = 0)
        : base(errorCode, message)
    {
        EntityName = entityName;
        EntityType = entityType;
        AssemblyCount = assemblyCount;
        TypeCount = typeCount;
        StepCount = stepCount;
        ImageCount = imageCount;
    }
}

#endregion
