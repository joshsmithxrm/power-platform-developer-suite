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
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Services.History;
using PPDS.Cli.Services.Profile;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Diagnostics;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Models;
using Authoring = PPDS.Dataverse.Metadata.Authoring;
using PPDS.Dataverse.Pooling;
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
    #region Custom APIs

    // ── Custom APIs ──

    /// <summary>
    /// Lists all Custom APIs with parameters in the environment.
    /// Maps to: ppds custom-apis list --json
    /// </summary>
    [JsonRpcMethod("customApis/list")]
    public async Task<CustomApisListResponse> CustomApisListAsync(
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var service = sp.GetRequiredService<ICustomApiService>();
            var apis = await service.ListAsync(ct);

            return new CustomApisListResponse
            {
                Apis = apis.Select(MapCustomApiToDto).ToList()
            };
        }, cancellationToken);
    }

    /// <summary>
    /// Gets a single Custom API by unique name or ID.
    /// Maps to: ppds custom-apis get --json
    /// </summary>
    [JsonRpcMethod("customApis/get")]
    public async Task<CustomApisGetResponse> CustomApisGetAsync(
        string uniqueNameOrId,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(uniqueNameOrId))
            throw new RpcException(ErrorCodes.Validation.RequiredField, "The 'uniqueNameOrId' parameter is required");
        RefuseDamagedRecordId(uniqueNameOrId, nameof(uniqueNameOrId));

        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            var service = sp.GetRequiredService<ICustomApiService>();
            var api = await service.GetAsync(uniqueNameOrId, ct)
                ?? throw new RpcException(ErrorCodes.Operation.NotFound, $"Custom API '{uniqueNameOrId}' not found");

            return new CustomApisGetResponse
            {
                Api = MapCustomApiToDto(api)
            };
        }, cancellationToken);
    }

    /// <summary>
    /// Unregisters a Custom API and optionally cascade-deletes its parameters.
    /// Maps to: ppds custom-apis unregister --json
    /// </summary>
    [JsonRpcMethod("customApis/unregister")]
    public async Task<CustomApisUnregisterResponse> CustomApisUnregisterAsync(
        string id,
        bool force = false,
        string? environmentUrl = null,
        string? profileName = null,
        string? confirmEnvironment = null,
        CancellationToken cancellationToken = default)
    {
        var apiId = ReadRecordId(id, nameof(id));

        return await WithWriteTargetAsync(new(confirmEnvironment), profileName, environmentUrl, async (sp, ct) =>
        {
            var service = sp.GetRequiredService<ICustomApiService>();
            try
            {
                await service.UnregisterAsync(apiId, force, cancellationToken: ct);
            }
            catch (PpdsException ex)
            {
                // A refusal (CustomApi.HasDependents) keeps its code instead of becoming an internal error.
                throw MapPpdsToRpcException(ex);
            }

            return new CustomApisUnregisterResponse { Success = true };
        }, cancellationToken);
    }

    private static CustomApiDto MapCustomApiToDto(CustomApiInfo api) =>
        new()
        {
            Id = api.Id.ToString(),
            UniqueName = api.UniqueName,
            DisplayName = api.DisplayName,
            Name = api.Name,
            Description = api.Description,
            PluginTypeId = api.PluginTypeId?.ToString(),
            PluginTypeName = api.PluginTypeName,
            BindingType = api.BindingType,
            BoundEntity = api.BoundEntity,
            AllowedProcessingStepType = api.AllowedProcessingStepType,
            IsFunction = api.IsFunction,
            IsPrivate = api.IsPrivate,
            ExecutePrivilegeName = api.ExecutePrivilegeName,
            IsManaged = api.IsManaged,
            CreatedOn = api.CreatedOn?.ToString("o"),
            ModifiedOn = api.ModifiedOn?.ToString("o"),
            RequestParameters = api.RequestParameters.Select(MapCustomApiParameterToDto).ToList(),
            ResponseProperties = api.ResponseProperties.Select(MapCustomApiParameterToDto).ToList()
        };

    private static CustomApiParameterDto MapCustomApiParameterToDto(CustomApiParameterInfo p) =>
        new()
        {
            Id = p.Id.ToString(),
            UniqueName = p.UniqueName,
            DisplayName = p.DisplayName,
            Name = p.Name,
            Description = p.Description,
            Type = p.Type,
            LogicalEntityName = p.LogicalEntityName,
            IsOptional = p.IsOptional,
            IsManaged = p.IsManaged
        };

    #endregion
}

public class CustomApisListResponse
{
    [JsonPropertyName("apis")]
    public List<CustomApiDto> Apis { get; set; } = [];
}

public class CustomApisGetResponse
{
    [JsonPropertyName("api")]
    public CustomApiDto? Api { get; set; }
}

public class CustomApiDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("uniqueName")]
    public string UniqueName { get; set; } = "";

    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = "";

    [JsonPropertyName("name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    [JsonPropertyName("pluginTypeId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PluginTypeId { get; set; }

    [JsonPropertyName("pluginTypeName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PluginTypeName { get; set; }

    [JsonPropertyName("bindingType")]
    public string BindingType { get; set; } = "Global";

    [JsonPropertyName("boundEntity")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BoundEntity { get; set; }

    [JsonPropertyName("allowedProcessingStepType")]
    public string AllowedProcessingStepType { get; set; } = "None";

    [JsonPropertyName("isFunction")]
    public bool IsFunction { get; set; }

    [JsonPropertyName("isPrivate")]
    public bool IsPrivate { get; set; }

    [JsonPropertyName("executePrivilegeName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExecutePrivilegeName { get; set; }

    [JsonPropertyName("isManaged")]
    public bool IsManaged { get; set; }

    [JsonPropertyName("createdOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CreatedOn { get; set; }

    [JsonPropertyName("modifiedOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ModifiedOn { get; set; }

    [JsonPropertyName("requestParameters")]
    public List<CustomApiParameterDto> RequestParameters { get; set; } = [];

    [JsonPropertyName("responseProperties")]
    public List<CustomApiParameterDto> ResponseProperties { get; set; } = [];
}

public class CustomApiParameterDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("uniqueName")]
    public string? UniqueName { get; set; }

    [JsonPropertyName("displayName")]
    public string? DisplayName { get; set; }

    [JsonPropertyName("name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("logicalEntityName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LogicalEntityName { get; set; }

    [JsonPropertyName("isOptional")]
    public bool IsOptional { get; set; }

    [JsonPropertyName("isManaged")]
    public bool IsManaged { get; set; }

    [JsonPropertyName("direction")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Direction { get; set; }
}

public class CustomApisUnregisterResponse
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }
}
