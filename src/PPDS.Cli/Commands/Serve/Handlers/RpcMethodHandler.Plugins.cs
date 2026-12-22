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
    #region Plugins Methods

    /// <summary>
    /// Lists registered plugins in the environment, including service endpoints, custom APIs, and data sources.
    /// Maps to: ppds plugins list --json
    /// </summary>
    [JsonRpcMethod("plugins/list")]
    public async Task<PluginsListResponse> PluginsListAsync(
        string? assembly = null,
        string? package = null,
        string? environmentUrl = null,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        return await WithProfileAndEnvironmentAsync(profileName, environmentUrl, async (sp, ct) =>
        {
            // Resolve registration service (use NullLogger for daemon context)
            var registrationService = sp.GetRequiredService<IPluginRegistrationService>();

            var response = new PluginsListResponse();

            // Fetch all domain data in parallel
            var serviceEndpointService = sp.GetRequiredService<IServiceEndpointService>();
            var customApiService = sp.GetRequiredService<ICustomApiService>();
            var dataProviderService = sp.GetRequiredService<IDataProviderService>();

            var serviceEndpointsTask = serviceEndpointService.ListAsync(ct);
            var customApisTask = customApiService.ListAsync(ct);
            var dataSourcesTask = dataProviderService.ListDataSourcesAsync(ct);

            await Task.WhenAll(serviceEndpointsTask, customApisTask, dataSourcesTask);

            var serviceEndpoints = await serviceEndpointsTask;
            var stepsPerEndpoint = await ListStepsWithImagesAsync(registrationService, serviceEndpoints.Select(e => e.Id).ToList(), ct);
            response.ServiceEndpoints = serviceEndpoints
                .Select((endpoint, index) =>
                {
                    var dto = FillServiceEndpointDto(new PluginServiceEndpointInfoDto(), endpoint);
                    dto.Steps = stepsPerEndpoint[index];
                    return dto;
                })
                .ToList();
            response.CustomApis = (await customApisTask).Select(MapCustomApiToDto).ToList();
            response.DataSources = (await dataSourcesTask).Select(MapDataSourceToDto).ToList();

            // Get assemblies (unless package filter is specified)
            if (string.IsNullOrEmpty(package))
            {
                var assemblies = await registrationService.ListAssembliesAsync(assembly, options: null, ct);

                foreach (var asm in assemblies)
                {
                    var assemblyOutput = new PluginAssemblyInfo
                    {
                        Id = asm.Id.ToString(),
                        Name = asm.Name,
                        Version = asm.Version,
                        PublicKeyToken = asm.PublicKeyToken,
                        Types = []
                    };

                    var types = await registrationService.ListTypesForAssemblyAsync(asm.Id, ct);
                    await PopulatePluginTypesAsync(registrationService, types, assemblyOutput.Types, ct);

                    response.Assemblies.Add(assemblyOutput);
                }
            }

            // Get packages (unless assembly filter is specified)
            if (string.IsNullOrEmpty(assembly))
            {
                var packages = await registrationService.ListPackagesAsync(package, options: null, ct);

                foreach (var pkg in packages)
                {
                    var packageOutput = new PluginPackageInfo
                    {
                        Id = pkg.Id.ToString(),
                        Name = pkg.Name,
                        UniqueName = pkg.UniqueName,
                        Version = pkg.Version,
                        Assemblies = []
                    };

                    var pkgAssemblies = await registrationService.ListAssembliesForPackageAsync(pkg.Id, ct);
                    foreach (var asm in pkgAssemblies)
                    {
                        var assemblyOutput = new PluginAssemblyInfo
                        {
                            Id = asm.Id.ToString(),
                            Name = asm.Name,
                            Version = asm.Version,
                            PublicKeyToken = asm.PublicKeyToken,
                            Types = []
                        };

                        var types = await registrationService.ListTypesForAssemblyAsync(asm.Id, ct);
                        await PopulatePluginTypesAsync(registrationService, types, assemblyOutput.Types, ct);

                        packageOutput.Assemblies.Add(assemblyOutput);
                    }

                    response.Packages.Add(packageOutput);
                }
            }

            return response;
        }, cancellationToken);
    }

    private static async Task PopulatePluginTypesAsync(
        IPluginRegistrationService registrationService,
        List<PluginTypeInfoModel> types,
        List<PluginTypeInfoDto> typeOutputs,
        CancellationToken cancellationToken)
    {
        var stepsPerType = await ListStepsWithImagesAsync(registrationService, types.Select(t => t.Id).ToList(), cancellationToken);
        for (var i = 0; i < types.Count; i++)
        {
            typeOutputs.Add(new PluginTypeInfoDto
            {
                Id = types[i].Id.ToString(),
                TypeName = types[i].TypeName,
                Steps = stepsPerType[i]
            });
        }
    }

    /// <summary>
    /// The steps, with their images, registered on each event handler (a plug-in type or a service
    /// endpoint), in the order of <paramref name="eventHandlerIds"/>.
    /// </summary>
    private static async Task<List<List<PluginStepInfo>>> ListStepsWithImagesAsync(
        IPluginRegistrationService registrationService,
        List<Guid> eventHandlerIds,
        CancellationToken cancellationToken)
    {
        if (eventHandlerIds.Count == 0)
            return [];

        // Fetch all steps in parallel - each call gets its own client from the pool
        var stepTasks = eventHandlerIds.Select(id => registrationService.ListStepsForTypeAsync(id, options: null, cancellationToken));
        var stepsPerHandler = await Task.WhenAll(stepTasks);

        // Collect all steps for image fetching
        var allSteps = stepsPerHandler.SelectMany(s => s).ToList();

        // Fetch all images in parallel if there are steps
        Dictionary<Guid, List<PluginImageInfoModel>> imagesByStepId = [];
        if (allSteps.Count > 0)
        {
            var imageTasks = allSteps.Select(s => registrationService.ListImagesForStepAsync(s.Id, cancellationToken));
            var imagesPerStep = await Task.WhenAll(imageTasks);
            imagesByStepId = allSteps
                .Select((step, idx) => (step.Id, images: imagesPerStep[idx]))
                .ToDictionary(t => t.Id, t => t.images);
        }

        return stepsPerHandler
            .Select(steps => steps.Select(step => new PluginStepInfo
            {
                Id = step.Id.ToString(),
                Name = step.Name,
                Message = step.Message,
                Entity = step.PrimaryEntity,
                Stage = step.Stage,
                Mode = step.Mode,
                ExecutionOrder = step.ExecutionOrder,
                FilteringAttributes = step.FilteringAttributes,
                IsEnabled = step.IsEnabled,
                Description = step.Description,
                Deployment = step.Deployment,
                RunAsUser = step.ImpersonatingUserName,
                AsyncAutoDelete = step.AsyncAutoDelete,
                Images = imagesByStepId.TryGetValue(step.Id, out var images)
                    ? images.Select(img => new PluginImageInfo
                    {
                        Id = img.Id.ToString(),
                        Name = img.Name,
                        EntityAlias = img.EntityAlias ?? img.Name,
                        ImageType = img.ImageType,
                        Attributes = img.Attributes
                    }).ToList()
                    : []
            }).ToList())
            .ToList();
    }

    #endregion
}

/// <summary>
/// Response for plugins/list method.
/// </summary>
public class PluginsListResponse
{
    [JsonPropertyName("assemblies")]
    public List<PluginAssemblyInfo> Assemblies { get; set; } = [];

    [JsonPropertyName("packages")]
    public List<PluginPackageInfo> Packages { get; set; } = [];

    [JsonPropertyName("serviceEndpoints")]
    public List<PluginServiceEndpointInfoDto> ServiceEndpoints { get; set; } = [];

    [JsonPropertyName("customApis")]
    public List<CustomApiDto> CustomApis { get; set; } = [];

    [JsonPropertyName("dataSources")]
    public List<DataSourceDto> DataSources { get; set; } = [];
}

/// <summary>
/// A webhook or service endpoint in plugins/list, with the steps registered on it.
/// </summary>
public class PluginServiceEndpointInfoDto : ServiceEndpointDto
{
    [JsonPropertyName("steps")]
    public List<PluginStepInfo> Steps { get; set; } = [];
}

/// <summary>
/// Plugin package information.
/// </summary>
public class PluginPackageInfo
{
    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("uniqueName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UniqueName { get; set; }

    [JsonPropertyName("version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Version { get; set; }

    [JsonPropertyName("assemblies")]
    public List<PluginAssemblyInfo> Assemblies { get; set; } = [];
}

/// <summary>
/// Plugin assembly information.
/// </summary>
public class PluginAssemblyInfo
{
    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Version { get; set; }

    [JsonPropertyName("publicKeyToken")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PublicKeyToken { get; set; }

    [JsonPropertyName("types")]
    public List<PluginTypeInfoDto> Types { get; set; } = [];
}

/// <summary>
/// Plugin type information.
/// </summary>
public class PluginTypeInfoDto
{
    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; set; }

    [JsonPropertyName("typeName")]
    public string TypeName { get; set; } = "";

    [JsonPropertyName("steps")]
    public List<PluginStepInfo> Steps { get; set; } = [];
}

/// <summary>
/// Plugin step information.
/// </summary>
public class PluginStepInfo
{
    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("message")]
    public string Message { get; set; } = "";

    [JsonPropertyName("entity")]
    public string Entity { get; set; } = "";

    [JsonPropertyName("stage")]
    public string Stage { get; set; } = "";

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "";

    [JsonPropertyName("executionOrder")]
    public int ExecutionOrder { get; set; }

    [JsonPropertyName("filteringAttributes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FilteringAttributes { get; set; }

    [JsonPropertyName("isEnabled")]
    public bool IsEnabled { get; set; }

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    [JsonPropertyName("deployment")]
    public string Deployment { get; set; } = "ServerOnly";

    [JsonPropertyName("runAsUser")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RunAsUser { get; set; }

    [JsonPropertyName("asyncAutoDelete")]
    public bool AsyncAutoDelete { get; set; }

    [JsonPropertyName("images")]
    public List<PluginImageInfo> Images { get; set; } = [];
}

/// <summary>
/// Plugin image information.
/// </summary>
public class PluginImageInfo
{
    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("entityAlias")]
    public string EntityAlias { get; set; } = "";

    [JsonPropertyName("imageType")]
    public string ImageType { get; set; } = "";

    [JsonPropertyName("attributes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Attributes { get; set; }
}
