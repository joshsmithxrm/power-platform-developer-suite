using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Progress;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Plugins.Registration;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Pooling;

namespace PPDS.Cli.Services;

/// <summary>
/// Service for managing Dataverse service endpoints (Azure Service Bus, EventHub) and webhooks.
/// </summary>
/// <remarks>
/// Uses connection pooling so each method acquires its own client for safe parallel use.
/// </remarks>
public sealed class ServiceEndpointService : IServiceEndpointService
{
    private readonly IDataverseConnectionPool _pool;
    private readonly IShakedownGuard _guard;
    private readonly ILogger<ServiceEndpointService> _logger;

    // Contract OptionSet values
    private const int ContractOneWay = 1;
    // Dataverse refuses to register the older queue contract (2) and asks for the persistent one (6).
    private const int ContractOldQueue = 2;
    private const int ContractQueue = 6;
    private const int ContractRest = 3;
    private const int ContractTwoWay = 4;
    private const int ContractTopic = 5;
    private const int ContractEventHub = 7;
    private const int ContractWebhook = 8;

    // AuthType OptionSet values
    private const int AuthSASKey = 2;
    private const int AuthSASToken = 3;
    private const int AuthWebhookKey = 4;
    private const int AuthHttpHeader = 5;
    private const int AuthHttpQueryString = 6;

    // MessageFormat OptionSet values
    private const int MessageFormatBinaryXml = 1;
    private const int MessageFormatJson = 2;
    private const int MessageFormatTextXml = 3;

    // UserClaim OptionSet values
    private const int UserClaimNone = 1;
    private const int UserClaimUserId = 2;

    // Names accepted for each setting. Reading a stored value uses the same names.
    private static readonly (string Name, int Value)[] ServiceBusContracts =
    [
        ("Queue", ContractQueue), ("Topic", ContractTopic), ("EventHub", ContractEventHub),
        ("OneWay", ContractOneWay), ("TwoWay", ContractTwoWay), ("Rest", ContractRest)
    ];
    private static readonly (string Name, int Value)[] ServiceBusAuthTypes = [("SASKey", AuthSASKey), ("SASToken", AuthSASToken)];
    private static readonly (string Name, int Value)[] WebhookAuthTypes =
        [("WebhookKey", AuthWebhookKey), ("HttpHeader", AuthHttpHeader), ("HttpQueryString", AuthHttpQueryString)];
    private static readonly (string Name, int Value)[] MessageFormats =
        [("BinaryXML", MessageFormatBinaryXml), ("Json", MessageFormatJson), ("TextXML", MessageFormatTextXml)];
    private static readonly (string Name, int Value)[] UserClaims = [("None", UserClaimNone), ("UserId", UserClaimUserId)];

    /// <summary>
    /// Creates a new instance of <see cref="ServiceEndpointService"/>.
    /// </summary>
    public ServiceEndpointService(IDataverseConnectionPool pool, IShakedownGuard guard, ILogger<ServiceEndpointService> logger)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    #region Query Operations

    /// <inheritdoc />
    public async Task<List<ServiceEndpointInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        var query = BuildListQuery();
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var results = await RetrieveMultipleAsync(query, client, cancellationToken);
        return results.Entities.Select(MapToInfo).ToList();
    }

    /// <inheritdoc />
    public async Task<ServiceEndpointInfo?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var query = BuildListQuery();
        query.Criteria.AddCondition(
            ServiceEndpoint.Fields.ServiceEndpointId,
            ConditionOperator.Equal,
            id);

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var results = await RetrieveMultipleAsync(query, client, cancellationToken);
        return results.Entities.FirstOrDefault() is { } entity ? MapToInfo(entity) : null;
    }

    /// <inheritdoc />
    public async Task<ServiceEndpointInfo?> GetByNameAsync(string name, CancellationToken cancellationToken = default)
    {
        var results = await QueryByNameAsync(name, cancellationToken);
        if (results.Entities.Count <= 1 && !results.MoreRecords)
            return results.Entities.FirstOrDefault() is { } entity ? MapToInfo(entity) : null;

        // A duplicate name can come from the Plugin Registration Tool, the SDK or a solution import. Refuse it
        // rather than act on whichever row Dataverse returned first (GH #2018).
        throw PluginNameAmbiguity.Create(
            "Service endpoint",
            name,
            results.Entities.Select(e => (e.Id, DescribeCandidate(MapToInfo(e)))).ToList(),
            results.MoreRecords);
    }

    private async Task<EntityCollection> QueryByNameAsync(string name, CancellationToken cancellationToken)
    {
        var query = BuildListQuery();
        query.Criteria.AddCondition(
            ServiceEndpoint.Fields.Name,
            ConditionOperator.Equal,
            name);

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        return await RetrieveMultipleAsync(query, client, cancellationToken);
    }

    private static string DescribeCandidate(ServiceEndpointInfo endpoint)
        => string.IsNullOrEmpty(endpoint.ContractType) ? endpoint.Id.ToString() : $"{endpoint.Id} ({endpoint.ContractType})";

    #endregion

    #region Register Operations

    /// <inheritdoc />
    public async Task<Guid> RegisterWebhookAsync(
        WebhookRegistration registration,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("serviceendpoints.webhook.register");
        EnsureWebhookUrl(registration.Url);
        var authType = ParseWebhookAuthType(registration.AuthType);

        // Check name uniqueness
        await EnsureNameAvailableAsync(registration.Name, cancellationToken);

        var entity = new Entity(ServiceEndpoint.EntityLogicalName);
        entity[ServiceEndpoint.Fields.Name] = registration.Name;
        entity[ServiceEndpoint.Fields.Contract] = new OptionSetValue(ContractWebhook);
        entity[ServiceEndpoint.Fields.AuthType] = new OptionSetValue(authType);
        entity[ServiceEndpoint.Fields.Url] = registration.Url;
        entity[ServiceEndpoint.Fields.ConnectionMode] = new OptionSetValue(1); // Normal

        if (!string.IsNullOrEmpty(registration.AuthValue))
        {
            entity[ServiceEndpoint.Fields.AuthValue] = registration.AuthValue;
        }

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        return await CreateAsync(entity, client, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Guid> RegisterServiceBusAsync(
        ServiceBusRegistration registration,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("serviceendpoints.servicebus.register");
        // Validate namespace address
        if (!registration.NamespaceAddress.StartsWith("sb://", StringComparison.OrdinalIgnoreCase))
        {
            throw new PpdsException(
                ErrorCodes.ServiceEndpoint.ValidationFailed,
                $"Namespace address '{registration.NamespaceAddress}' must start with 'sb://'.");
        }

        // Validate SAS key length when provided
        if (!string.IsNullOrEmpty(registration.SasKey) && registration.SasKey.Length != 44)
        {
            throw new PpdsException(
                ErrorCodes.ServiceEndpoint.ValidationFailed,
                "SAS key must be exactly 44 characters.");
        }

        var contractValue = ParseSetting<serviceendpoint_contract>("contract type", registration.Contract, ServiceBusContracts,
            except: [ContractWebhook]);
        var authType = ParseServiceBusAuthType(registration.AuthType);
        int? messageFormat = string.IsNullOrEmpty(registration.MessageFormat) ? null
            : ParseSetting<serviceendpoint_messageformat>("message format", registration.MessageFormat, MessageFormats);
        int? userClaim = string.IsNullOrEmpty(registration.UserClaim) ? null
            : ParseSetting<serviceendpoint_userclaim>("user claim", registration.UserClaim, UserClaims);

        // Check name uniqueness
        await EnsureNameAvailableAsync(registration.Name, cancellationToken);

        var entity = new Entity(ServiceEndpoint.EntityLogicalName);
        entity[ServiceEndpoint.Fields.Name] = registration.Name;
        entity[ServiceEndpoint.Fields.Contract] = new OptionSetValue(contractValue);
        entity[ServiceEndpoint.Fields.AuthType] = new OptionSetValue(authType);
        entity[ServiceEndpoint.Fields.NamespaceAddress] = registration.NamespaceAddress;
        entity[ServiceEndpoint.Fields.Path] = registration.Path;
        entity[ServiceEndpoint.Fields.ConnectionMode] = new OptionSetValue(1); // Normal
        entity[ServiceEndpoint.Fields.NamespaceFormat] = new OptionSetValue(2); // NamespaceAddress

        if (!string.IsNullOrEmpty(registration.SasKeyName))
        {
            entity[ServiceEndpoint.Fields.SASKeyName] = registration.SasKeyName;
        }

        if (!string.IsNullOrEmpty(registration.SasKey))
        {
            entity[ServiceEndpoint.Fields.SASKey] = registration.SasKey;
        }

        if (!string.IsNullOrEmpty(registration.SasToken))
        {
            entity[ServiceEndpoint.Fields.SASToken] = registration.SasToken;
        }

        if (messageFormat is { } format)
        {
            entity[ServiceEndpoint.Fields.MessageFormat] = new OptionSetValue(format);
        }

        if (userClaim is { } claim)
        {
            entity[ServiceEndpoint.Fields.UserClaim] = new OptionSetValue(claim);
        }

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        return await CreateAsync(entity, client, cancellationToken);
    }

    #endregion

    /// <summary>
    /// Rejects a webhook URL that is not an absolute http:// or https:// address.
    /// </summary>
    /// <remarks>
    /// "Absolute" alone is not enough: on Unix, <see cref="Uri.TryCreate(string, UriKind, out Uri)"/> parses a
    /// rooted path such as <c>/relative/path</c> as an absolute <c>file://</c> address, so the scheme is checked too.
    /// </remarks>
    private static void EnsureWebhookUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new PpdsException(
                ErrorCodes.ServiceEndpoint.ValidationFailed,
                $"Webhook URL '{url}' is not a valid absolute http:// or https:// URI.");
        }
    }

    #region Update Operations

    /// <inheritdoc />
    public async Task UpdateAsync(
        Guid id,
        ServiceEndpointUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("serviceendpoints.update");
        if (request.Url is not null)
        {
            EnsureWebhookUrl(request.Url);
        }

        // Fetch the existing endpoint to verify it exists and check managed state
        var existing = await GetByIdAsync(id, cancellationToken);
        if (existing is null)
        {
            throw new PpdsException(
                ErrorCodes.ServiceEndpoint.NotFound,
                $"Service endpoint with ID '{id}' was not found.");
        }

        var update = new Entity(ServiceEndpoint.EntityLogicalName) { Id = id };
        var hasChanges = false;

        if (request.Name is not null)
        {
            update[ServiceEndpoint.Fields.Name] = request.Name;
            hasChanges = true;
        }

        if (request.Description is not null)
        {
            update[ServiceEndpoint.Fields.Description] = request.Description;
            hasChanges = true;
        }

        if (request.Url is not null)
        {
            update[ServiceEndpoint.Fields.Url] = request.Url;
            hasChanges = true;
        }

        if (request.AuthType is not null)
        {
            // The accepted types depend on the endpoint, so this is checked once its kind is known.
            update[ServiceEndpoint.Fields.AuthType] = new OptionSetValue(existing.IsWebhook
                ? ParseWebhookAuthType(request.AuthType)
                : ParseServiceBusAuthType(request.AuthType));
            hasChanges = true;
        }

        if (request.AuthValue is not null)
        {
            update[ServiceEndpoint.Fields.AuthValue] = request.AuthValue;
            hasChanges = true;
        }

        if (!hasChanges)
        {
            return;
        }

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        await UpdateEntityAsync(update, client, cancellationToken);
    }

    #endregion

    #region Unregister Operations

    /// <inheritdoc />
    public async Task UnregisterAsync(
        Guid id,
        bool force = false,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("serviceendpoints.unregister");
        var existing = await GetByIdAsync(id, cancellationToken);
        if (existing is null)
        {
            throw new PpdsException(
                ErrorCodes.ServiceEndpoint.NotFound,
                $"Service endpoint with ID '{id}' was not found.");
        }

        // Find dependent steps
        var dependentSteps = await ListDependentStepsAsync(id, cancellationToken);

        if (dependentSteps.Count > 0 && !force)
        {
            throw new PpdsException(
                ErrorCodes.ServiceEndpoint.HasDependents,
                $"Service endpoint '{existing.Name}' has {dependentSteps.Count} dependent step registration(s). " +
                "Use --cascade to delete them as well.");
        }

        if (dependentSteps.Count > 0)
        {
            progressReporter?.ReportPhase("Deleting dependent steps", $"{dependentSteps.Count} step(s)");

            for (var i = 0; i < dependentSteps.Count; i++)
            {
                var step = dependentSteps[i];
                cancellationToken.ThrowIfCancellationRequested();

                progressReporter?.ReportProgress(new ProgressSnapshot
                {
                    CurrentItem = i,
                    TotalItems = dependentSteps.Count,
                    CurrentEntity = step.GetAttributeValue<string>("name"),
                    StatusMessage = "Deleting step"
                });

                await using var stepClient = await _pool.GetClientAsync(cancellationToken: cancellationToken);
                await DeleteEntityAsync(SdkMessageProcessingStep.EntityLogicalName, step.Id, stepClient, cancellationToken);
            }
        }

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        await DeleteEntityAsync(ServiceEndpoint.EntityLogicalName, id, client, cancellationToken);

        _logger.LogInformation("Unregistered service endpoint '{Name}' (ID: {Id})", existing.Name, id);
    }

    #endregion

    #region Private Helpers

    private static int ParseWebhookAuthType(string value)
        => ParseSetting<serviceendpoint_authtype>("webhook authentication type", value, WebhookAuthTypes, only: WebhookAuthTypes);

    private static int ParseServiceBusAuthType(string value)
        => ParseSetting<serviceendpoint_authtype>("Service Bus authentication type", value, ServiceBusAuthTypes,
            except: [.. WebhookAuthTypes.Select(t => t.Value)]);

    /// <summary>
    /// Reads a setting given as one of <paramref name="names"/> or as a number Dataverse defines for it. Anything else
    /// is refused: writing a default would register an endpoint the caller did not ask for (GH #2239).
    /// </summary>
    private static int ParseSetting<TOption>(
        string setting,
        string? value,
        (string Name, int Value)[] names,
        (string Name, int Value)[]? only = null,
        int[]? except = null) where TOption : struct, Enum
    {
        foreach (var (name, number) in names)
        {
            if (string.Equals(name, value, StringComparison.OrdinalIgnoreCase))
                return number;
        }

        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var given)
            && Enum.IsDefined(typeof(TOption), given)
            && (only is null || only.Any(o => o.Value == given))
            && except?.Contains(given) is not true)
        {
            return given;
        }

        throw new PpdsException(
            ErrorCodes.ServiceEndpoint.ValidationFailed,
            $"'{value}' is not a valid {setting}. Use one of: {string.Join(", ", names.Select(n => n.Name))}. Nothing was written.");
    }

    private static string NameOf(int value, (string Name, int Value)[] names)
        => names.FirstOrDefault(n => n.Value == value).Name ?? value.ToString(CultureInfo.InvariantCulture);

    private async Task EnsureNameAvailableAsync(string name, CancellationToken cancellationToken)
    {
        // Any match, one or several, makes the name unavailable; this check never selects a record.
        var existing = await QueryByNameAsync(name, cancellationToken);
        if (existing.Entities.Count > 0)
        {
            throw new PpdsException(
                ErrorCodes.ServiceEndpoint.NameInUse,
                $"A service endpoint named '{name}' already exists.");
        }
    }

    private async Task<List<Entity>> ListDependentStepsAsync(Guid endpointId, CancellationToken cancellationToken)
    {
        var query = new QueryExpression(SdkMessageProcessingStep.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                SdkMessageProcessingStep.Fields.Name,
                SdkMessageProcessingStep.Fields.SdkMessageProcessingStepId),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    // eventhandler is a polymorphic lookup; filter by objectid/objecttypecode
                    // to find steps registered on this specific service endpoint
                    new ConditionExpression(
                        SdkMessageProcessingStep.Fields.EventHandler,
                        ConditionOperator.Equal,
                        endpointId)
                }
            }
        };

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var results = await RetrieveMultipleAsync(query, client, cancellationToken);
        return results.Entities.ToList();
    }

    private static QueryExpression BuildListQuery() =>
        new(ServiceEndpoint.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                ServiceEndpoint.Fields.Name,
                ServiceEndpoint.Fields.Description,
                ServiceEndpoint.Fields.Contract,
                ServiceEndpoint.Fields.AuthType,
                ServiceEndpoint.Fields.Url,
                ServiceEndpoint.Fields.NamespaceAddress,
                ServiceEndpoint.Fields.Path,
                ServiceEndpoint.Fields.MessageFormat,
                ServiceEndpoint.Fields.UserClaim,
                ServiceEndpoint.Fields.IsManaged,
                ServiceEndpoint.Fields.CreatedOn,
                ServiceEndpoint.Fields.ModifiedOn),
            Orders = { new OrderExpression(ServiceEndpoint.Fields.Name, OrderType.Ascending) }
        };

    private static ServiceEndpointInfo MapToInfo(Entity e)
    {
        var contractValue = e.GetAttributeValue<OptionSetValue>(ServiceEndpoint.Fields.Contract)?.Value ?? 0;
        var authTypeValue = e.GetAttributeValue<OptionSetValue>(ServiceEndpoint.Fields.AuthType)?.Value ?? 0;
        var messageFormatValue = e.GetAttributeValue<OptionSetValue>(ServiceEndpoint.Fields.MessageFormat)?.Value;
        var userClaimValue = e.GetAttributeValue<OptionSetValue>(ServiceEndpoint.Fields.UserClaim)?.Value;

        var contractType = MapContractFromValue(contractValue);
        var isWebhook = contractValue == ContractWebhook;

        return new ServiceEndpointInfo
        {
            Id = e.Id,
            Name = e.GetAttributeValue<string>(ServiceEndpoint.Fields.Name) ?? string.Empty,
            Description = e.GetAttributeValue<string>(ServiceEndpoint.Fields.Description),
            ContractType = contractType,
            IsWebhook = isWebhook,
            Url = e.GetAttributeValue<string>(ServiceEndpoint.Fields.Url),
            NamespaceAddress = e.GetAttributeValue<string>(ServiceEndpoint.Fields.NamespaceAddress),
            Path = e.GetAttributeValue<string>(ServiceEndpoint.Fields.Path),
            AuthType = NameOf(authTypeValue, [.. ServiceBusAuthTypes, .. WebhookAuthTypes]),
            MessageFormat = messageFormatValue.HasValue ? NameOf(messageFormatValue.Value, MessageFormats) : null,
            UserClaim = userClaimValue.HasValue ? NameOf(userClaimValue.Value, UserClaims) : null,
            IsManaged = e.GetAttributeValue<bool?>(ServiceEndpoint.Fields.IsManaged) ?? false,
            CreatedOn = e.GetAttributeValue<DateTime?>(ServiceEndpoint.Fields.CreatedOn),
            ModifiedOn = e.GetAttributeValue<DateTime?>(ServiceEndpoint.Fields.ModifiedOn)
        };
    }

    private static string MapContractFromValue(int value) => value switch
    {
        ContractWebhook => "Webhook",
        ContractOldQueue => "Queue",
        _ => NameOf(value, ServiceBusContracts)
    };

    // Async Dataverse helpers (same pattern as PluginRegistrationService)

    private static async Task<EntityCollection> RetrieveMultipleAsync(
        QueryExpression query,
        IOrganizationService client,
        CancellationToken cancellationToken = default)
    {
        if (client is IOrganizationServiceAsync2 asyncService)
            return await asyncService.RetrieveMultipleAsync(query, cancellationToken);
        return await Task.Run(() => client.RetrieveMultiple(query), cancellationToken);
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

    private static async Task UpdateEntityAsync(
        Entity entity,
        IOrganizationService client,
        CancellationToken cancellationToken = default)
    {
        if (client is IOrganizationServiceAsync2 asyncService)
            await asyncService.UpdateAsync(entity, cancellationToken);
        else
            await Task.Run(() => client.Update(entity), cancellationToken);
    }

    private static async Task DeleteEntityAsync(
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

    #endregion
}
