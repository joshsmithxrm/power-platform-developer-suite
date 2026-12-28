using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Services.ImportJobs;
using PPDS.Cli.Services.SolutionComponents;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Models;
using PPDS.Dataverse.Models;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Resilience;

namespace PPDS.Cli.Services.Solutions;

/// <summary>
/// Service for querying and managing Dataverse solutions.
/// </summary>
public class SolutionService : ISolutionService
{
    private readonly IDataverseConnectionPool _pool;
    private readonly IShakedownGuard _guard;
    private readonly ILogger<SolutionService> _logger;
    private readonly IMetadataQueryService _metadataService;
    private readonly IComponentNameResolver _nameResolver;
    private readonly ICachedMetadataProvider _cachedMetadata;
    private readonly IEnvironmentConfirmationService _confirmation;

    // componenttype value 80 (Model-Driven App) is not present in the generated enum,
    // but appears at runtime in Dataverse solutions.
    private const int ModelDrivenAppTypeCode = 80;

    private static readonly Dictionary<int, string> ComponentTypeNames = BuildComponentTypeNames();

    private static Dictionary<int, string> BuildComponentTypeNames()
    {
        var dict = Enum.GetValues<componenttype>()
            .ToDictionary(value => (int)value, value => Enum.GetName(value)!);

        // Display-friendly overrides for enum names that need formatting
        dict[ModelDrivenAppTypeCode] = "Model-Driven App";
        dict[(int)componenttype.Connector1] = "Connector";

        return dict;
    }

    /// <summary>
    /// Per-environment cache for runtime-resolved component type names.
    /// </summary>
    private static readonly ConcurrentDictionary<string, Dictionary<int, string>> _componentTypeCache = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="SolutionService"/> class.
    /// </summary>
    /// <param name="pool">The connection pool.</param>
    /// <param name="guard">The shakedown guard.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="metadataService">The metadata service for runtime option set resolution.</param>
    /// <param name="nameResolver">The component name resolver.</param>
    /// <param name="cachedMetadata">The cached metadata provider for entity ObjectTypeCode resolution.</param>
    /// <param name="confirmation">Checks that a protected target was confirmed. Without it, an import is refused.</param>
    public SolutionService(
        IDataverseConnectionPool pool,
        IShakedownGuard guard,
        ILogger<SolutionService> logger,
        IMetadataQueryService metadataService,
        IComponentNameResolver nameResolver,
        ICachedMetadataProvider cachedMetadata,
        IEnvironmentConfirmationService? confirmation = null)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _metadataService = metadataService ?? throw new ArgumentNullException(nameof(metadataService));
        _nameResolver = nameResolver ?? throw new ArgumentNullException(nameof(nameResolver));
        _cachedMetadata = cachedMetadata ?? throw new ArgumentNullException(nameof(cachedMetadata));
        _confirmation = confirmation ?? MissingEnvironmentConfirmationService.Instance;
    }

    /// <inheritdoc />
    public async Task<ListResult<SolutionInfo>> ListAsync(
        string? filter = null,
        bool includeManaged = false,
        bool includeInternal = false,
        CancellationToken cancellationToken = default)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        var query = new QueryExpression(Solution.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                Solution.Fields.SolutionId,
                Solution.Fields.UniqueName,
                Solution.Fields.FriendlyName,
                Solution.Fields.Version,
                Solution.Fields.IsManaged,
                Solution.Fields.PublisherId,
                Solution.Fields.Description,
                Solution.Fields.CreatedOn,
                Solution.Fields.ModifiedOn,
                Solution.Fields.InstalledOn,
                Solution.Fields.IsVisible,
                Solution.Fields.IsApiManaged),
            Orders = { new OrderExpression(Solution.Fields.FriendlyName, OrderType.Ascending) }
        };

        var filtersApplied = new List<string>();

        // Exclude managed unless requested
        if (!includeManaged)
        {
            query.Criteria.AddCondition(Solution.Fields.IsManaged, ConditionOperator.Equal, false);
            filtersApplied.Add("unmanaged only");
        }

        // Exclude internal solutions (Default, Active, Basic) unless requested
        if (!includeInternal)
        {
            query.Criteria.AddCondition(Solution.Fields.IsVisible, ConditionOperator.Equal, true);
            filtersApplied.Add("visible only");
        }

        // Apply filter if provided
        // Use Like with %value% pattern — Contains requires a fulltext index (Dataverse fault 0x80048415)
        // whereas Like performs substring match without that requirement.
        if (!string.IsNullOrWhiteSpace(filter))
        {
            var filterCondition = new FilterExpression(LogicalOperator.Or);
            filterCondition.AddCondition(Solution.Fields.UniqueName, ConditionOperator.Like, $"%{filter}%");
            filterCondition.AddCondition(Solution.Fields.FriendlyName, ConditionOperator.Like, $"%{filter}%");
            query.Criteria.AddFilter(filterCondition);
        }

        // Add link to publisher for name
        var publisherLink = query.AddLink(
            Publisher.EntityLogicalName,
            Solution.Fields.PublisherId,
            Publisher.Fields.PublisherId,
            JoinOperator.LeftOuter);
        publisherLink.EntityAlias = "pub";
        publisherLink.Columns.AddColumn(Publisher.Fields.FriendlyName);

        _logger.LogDebug("Querying solutions with filter: {Filter}, includeManaged: {IncludeManaged}, includeInternal: {IncludeInternal}", filter, includeManaged, includeInternal);

        EntityCollection results;
        try
        {
            results = await client.RetrieveMultipleAsync(query, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new PpdsException(
                ErrorCodes.Solution.ListFailed,
                "Failed to retrieve solutions from Dataverse.",
                ex);
        }

        var items = results.Entities.Select(e => MapToSolutionInfo(e)).ToList();

        return new ListResult<SolutionInfo>
        {
            Items = items,
            TotalCount = items.Count,
            FiltersApplied = filtersApplied
        };
    }

    /// <inheritdoc />
    public async Task<SolutionInfo?> GetAsync(string uniqueName, CancellationToken cancellationToken = default)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        var query = new QueryExpression(Solution.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                Solution.Fields.SolutionId,
                Solution.Fields.UniqueName,
                Solution.Fields.FriendlyName,
                Solution.Fields.Version,
                Solution.Fields.IsManaged,
                Solution.Fields.PublisherId,
                Solution.Fields.Description,
                Solution.Fields.CreatedOn,
                Solution.Fields.ModifiedOn,
                Solution.Fields.InstalledOn,
                Solution.Fields.IsVisible,
                Solution.Fields.IsApiManaged),
            TopCount = 1
        };

        query.Criteria.AddCondition(Solution.Fields.UniqueName, ConditionOperator.Equal, uniqueName);

        // Add link to publisher for name
        var publisherLink = query.AddLink(
            Publisher.EntityLogicalName,
            Solution.Fields.PublisherId,
            Publisher.Fields.PublisherId,
            JoinOperator.LeftOuter);
        publisherLink.EntityAlias = "pub";
        publisherLink.Columns.AddColumn(Publisher.Fields.FriendlyName);

        _logger.LogDebug("Getting solution: {UniqueName}", uniqueName);

        EntityCollection results;
        try
        {
            results = await client.RetrieveMultipleAsync(query, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new PpdsException(
                ErrorCodes.Solution.GetFailed,
                $"Failed to retrieve solution '{uniqueName}' from Dataverse.",
                ex);
        }

        return results.Entities.FirstOrDefault() is { } entity ? MapToSolutionInfo(entity) : null;
    }

    /// <inheritdoc />
    public async Task<SolutionInfo?> GetByIdAsync(Guid solutionId, CancellationToken cancellationToken = default)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        var query = new QueryExpression(Solution.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                Solution.Fields.SolutionId,
                Solution.Fields.UniqueName,
                Solution.Fields.FriendlyName,
                Solution.Fields.Version,
                Solution.Fields.IsManaged,
                Solution.Fields.PublisherId,
                Solution.Fields.Description,
                Solution.Fields.CreatedOn,
                Solution.Fields.ModifiedOn,
                Solution.Fields.InstalledOn,
                Solution.Fields.IsVisible,
                Solution.Fields.IsApiManaged),
            TopCount = 1
        };

        query.Criteria.AddCondition(Solution.Fields.SolutionId, ConditionOperator.Equal, solutionId);

        // Add link to publisher for name
        var publisherLink = query.AddLink(
            Publisher.EntityLogicalName,
            Solution.Fields.PublisherId,
            Publisher.Fields.PublisherId,
            JoinOperator.LeftOuter);
        publisherLink.EntityAlias = "pub";
        publisherLink.Columns.AddColumn(Publisher.Fields.FriendlyName);

        _logger.LogDebug("Getting solution by ID: {SolutionId}", solutionId);

        EntityCollection results;
        try
        {
            results = await client.RetrieveMultipleAsync(query, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new PpdsException(
                ErrorCodes.Solution.GetFailed,
                $"Failed to retrieve solution '{solutionId}' from Dataverse.",
                ex);
        }

        return results.Entities.FirstOrDefault() is { } entity ? MapToSolutionInfo(entity) : null;
    }

    /// <inheritdoc />
    public async Task<List<SolutionComponentInfo>> GetComponentsAsync(
        Guid solutionId,
        int? componentType = null,
        CancellationToken cancellationToken = default)
    {
        var query = new QueryExpression(SolutionComponent.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(
                SolutionComponent.Fields.SolutionComponentId,
                SolutionComponent.Fields.ObjectId,
                SolutionComponent.Fields.ComponentType,
                SolutionComponent.Fields.RootComponentBehavior,
                SolutionComponent.Fields.IsMetadata),
            // Paged by the id alone. Sorted by the component type first, Dataverse leaves rows out between pages: of a
            // solution with 26,808 components it returned 22,308. The rows are put in order by type after the read.
            Orders = { new OrderExpression(SolutionComponent.Fields.SolutionComponentId, OrderType.Ascending) },
            PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 }
        };

        query.Criteria.AddCondition(SolutionComponent.Fields.SolutionId, ConditionOperator.Equal, solutionId);

        if (componentType.HasValue)
        {
            query.Criteria.AddCondition(SolutionComponent.Fields.ComponentType, ConditionOperator.Equal, componentType.Value);
        }

        _logger.LogDebug("Getting components for solution: {SolutionId}, componentType: {ComponentType}", solutionId, componentType);

        var rows = new List<Entity>();
        string envUrl;
        while (true)
        {
            await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

            EntityCollection results;
            try
            {
                results = await client.RetrieveMultipleAsync(query, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new PpdsException(
                    ErrorCodes.Solution.GetComponentsFailed,
                    $"Failed to retrieve components for solution '{solutionId}' from Dataverse.",
                    ex);
            }

            rows.AddRange(results.Entities);
            envUrl = client.ConnectedOrgUniqueName ?? client.ConnectedOrgId?.ToString() ?? "default";
            if (!results.MoreRecords) break;
            query.PageInfo.PageNumber++;
            query.PageInfo.PagingCookie = results.PagingCookie;
        }

        // Resolve component type names (uses cache after first call per env)
        Dictionary<int, string> resolvedTypeNames;
        try
        {
            resolvedTypeNames = await GetComponentTypeNamesAsync(envUrl, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve component type names for {EnvUrl}, falling back to hardcoded dictionary", envUrl);
            resolvedTypeNames = ComponentTypeNames;
        }

        var components = rows.Select(e =>
        {
            var type = e.GetAttributeValue<OptionSetValue>(SolutionComponent.Fields.ComponentType)?.Value ?? 0;
            var typeName = resolvedTypeNames.TryGetValue(type, out var name)
                ? name
                : ComponentTypeNames.TryGetValue(type, out var fallback)
                    ? fallback
                    : type >= 10000
                        ? $"Unknown ({type})"
                        : $"Component Type {type}";

            return new SolutionComponentInfo(
                e.Id,
                e.GetAttributeValue<Guid>(SolutionComponent.Fields.ObjectId),
                type,
                typeName,
                e.GetAttributeValue<OptionSetValue>(SolutionComponent.Fields.RootComponentBehavior)?.Value ?? 0,
                e.GetAttributeValue<bool?>(SolutionComponent.Fields.IsMetadata) ?? false);
        }).OrderBy(c => c.ComponentType).ToList(); // a stable sort: within a type the rows stay in the order of their ids

        // Log any component types that couldn't be resolved from either the option set or hardcoded dictionary
        var unresolvedTypes = components
            .Where(c => c.ComponentTypeName.StartsWith("Component Type ") || c.ComponentTypeName.StartsWith("Unknown ("))
            .Select(c => c.ComponentType)
            .Distinct()
            .OrderBy(t => t)
            .ToList();

        if (unresolvedTypes.Count > 0)
        {
            _logger.LogWarning(
                "Component type resolution: {Count} type(s) unresolved [{Types}]. " +
                "These are missing from both the componenttype option set metadata and the hardcoded fallback dictionary",
                unresolvedTypes.Count, string.Join(", ", unresolvedTypes));
        }

        // Resolve component names by type
        var resolveStopwatch = System.Diagnostics.Stopwatch.StartNew();
        var grouped = components.GroupBy(c => c.ComponentType).ToList();

        foreach (var group in grouped)
        {
            try
            {
                var names = await _nameResolver.ResolveAsync(
                    group.Key,
                    group.Select(c => c.ObjectId).ToList(),
                    cancellationToken);

                for (var i = 0; i < components.Count; i++)
                {
                    var comp = components[i];
                    if (comp.ComponentType == group.Key &&
                        names.TryGetValue(comp.ObjectId, out var resolved))
                    {
                        components[i] = comp with
                        {
                            LogicalName = resolved.LogicalName,
                            SchemaName = resolved.SchemaName,
                            DisplayName = resolved.DisplayName
                        };
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Name resolution failed for component type {Type}, components will show GUIDs",
                    group.Key);
            }
        }

        resolveStopwatch.Stop();
        _logger.LogInformation(
            "Total component name resolution: {TypeCount} types, {TotalMs}ms",
            grouped.Count, resolveStopwatch.ElapsedMilliseconds);

        return components;
    }

    /// <inheritdoc />
    public async Task<byte[]> ExportAsync(string uniqueName, bool managed = false, CancellationToken cancellationToken = default)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        _logger.LogInformation("Exporting solution: {UniqueName}, managed: {Managed}", uniqueName, managed);

        var request = new ExportSolutionRequest
        {
            SolutionName = uniqueName,
            Managed = managed
        };

        OrganizationResponse response;
        try
        {
            response = await client.ExecuteAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new PpdsException(
                ErrorCodes.Solution.ExportFailed,
                $"Failed to export solution '{uniqueName}' from Dataverse.",
                ex);
        }

        return ((ExportSolutionResponse)response).ExportSolutionFile;
    }

    /// <inheritdoc />
    public async Task<Guid> ImportAsync(
        byte[] solutionZip,
        bool overwrite = false,
        bool publishWorkflows = false,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("solutions.import");
        // The caller passes on what the user confirmed; this refuses a caller that did not ask (#1015).
        await _confirmation.EnsureConfirmedAsync("solutions.import", cancellationToken: cancellationToken);

        var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        var importJobId = Guid.NewGuid();

        _logger.LogInformation("Importing solution, importJobId: {ImportJobId}, overwrite: {Overwrite}", importJobId, overwrite);

        var request = new ImportSolutionRequest
        {
            CustomizationFile = solutionZip,
            ImportJobId = importJobId,
            OverwriteUnmanagedCustomizations = overwrite,
            PublishWorkflows = publishWorkflows
        };

        var sent = false;
        Task? execution = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            sent = true;
            execution = client.ExecuteAsync(request, cancellationToken);
            // Dataverse's client does not stop waiting when the caller cancels.
            await execution.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException ex) when (sent && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(
                $"Stopped waiting for the solution import. It may still run in Dataverse. {HowToCheck(importJobId)}", ex, cancellationToken);
        }
        catch (Exception ex) when (ServerFault(ex) is { } fault)
        {
            throw await DescribeRefusalAsync(client, importJobId, fault, ex, cancellationToken);
        }
        catch (DataverseAuthenticationException ex)
        {
            throw new PpdsException(ErrorCodes.Solution.ImportFailed, $"Dataverse did not import the solution. {ex.Message}", ex);
        }
        catch (Exception ex) when (sent)
        {
            // Without an answer from Dataverse the import may still run, or be done.
            throw new PpdsException(
                ErrorCodes.Solution.ImportUnconfirmed,
                $"The solution import got no answer, so it is not known whether it ran: {ex.Message} {HowToCheck(importJobId)}",
                ex);
        }
        finally
        {
            if (execution is { IsCompleted: false })
            {
                _ = ReleaseAfterAsync(execution, client);
            }
            else
            {
                await client.DisposeAsync();
            }
        }

        return importJobId;
    }

    private static string HowToCheck(Guid importJobId) =>
        $"Check it with: ppds import-jobs get {importJobId} (\"not found\" means that Dataverse has no record of this import)";

    /// <summary>The server's fault, also when the pooled client took it for a sign-in failure; null for any other exception.</summary>
    private static FaultException<OrganizationServiceFault>? ServerFault(Exception ex) =>
        (ex is DataverseAuthenticationException ? ex.InnerException : ex) as FaultException<OrganizationServiceFault>;

    /// <summary>Releases a client whose request the caller no longer waits for, once the request has ended.</summary>
    private static async Task ReleaseAfterAsync(Task execution, IPooledClient client)
    {
        await execution.ContinueWith(ended => ended.Exception, TaskScheduler.Default);
        await client.DisposeAsync();
    }

    /// <summary>
    /// What to say when Dataverse refuses an import: the reason that the import job states, because the fault can be more
    /// general, else the fault's own message. When the job says that the import succeeded, the outcome is not known.
    /// </summary>
    private async Task<PpdsException> DescribeRefusalAsync(
        IPooledClient client, Guid importJobId, FaultException<OrganizationServiceFault> fault, Exception cause, CancellationToken cancellationToken)
    {
        var message = string.IsNullOrWhiteSpace(fault.Detail?.Message) ? fault.Message : fault.Detail.Message;
        try
        {
            var query = new QueryExpression(ImportJob.EntityLogicalName) { ColumnSet = new ColumnSet(ImportJob.Fields.Data), TopCount = 1 };
            query.Criteria.AddCondition(ImportJob.Fields.ImportJobId, ConditionOperator.Equal, importJobId);
            var job = (await client.RetrieveMultipleAsync(query, cancellationToken)).Entities.FirstOrDefault();
            var outcome = ImportJobOutcome.Read(job?.GetAttributeValue<string>(ImportJob.Fields.Data));
            if (outcome.Succeeded)
            {
                return new PpdsException(
                    ErrorCodes.Solution.ImportUnconfirmed,
                    $"Dataverse answered the import with an error, but its import job says that the import succeeded. The error: {message} " +
                    $"Check the solution, and the job's result: ppds import-jobs data {importJobId}",
                    cause);
            }

            if (outcome.StatesReason)
            {
                message = $"{outcome.Reason} Full result: ppds import-jobs data {importJobId}";
            }
        }
        catch (Exception ex)
        {
            // The refusal is known. Not being able to read more about it, or a cancellation meanwhile, must not hide it.
            _logger.LogWarning(ex, "Could not read import job {ImportJobId} for the reason of the failure", importJobId);
        }

        return new PpdsException(ErrorCodes.Solution.ImportFailed, $"Dataverse did not import the solution. {message}", cause);
    }

    /// <inheritdoc />
    public async Task PublishAllAsync(CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("solutions.publishAll");

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        _logger.LogInformation("Publishing all customizations");

        var request = new PublishAllXmlRequest();
        try
        {
            await client.ExecuteAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new PpdsException(
                ErrorCodes.Solution.PublishFailed,
                "Failed to publish all customizations in Dataverse.",
                ex);
        }
    }

    /// <summary>
    /// Resolves component type names using a 3-tier approach:
    /// Tier 1: componenttype global option set (covers types 1-432).
    /// Tier 1.5: entity ObjectTypeCode lookup for custom types (&gt;= 10000) via the cached entity list —
    ///           zero additional API calls.
    /// Note: componenttype is a global Dataverse option set — identical across all environments.
    /// The per-env cache key is used for structural consistency, but the values will be the same.
    /// The metadata service uses its own pool connection; this is acceptable because the option
    /// set values are environment-independent. Do NOT copy this pattern for per-environment option sets.
    /// </summary>
    private async Task<Dictionary<int, string>> GetComponentTypeNamesAsync(
        string envUrl,
        CancellationToken cancellationToken)
    {
        var cacheKey = envUrl.TrimEnd('/').ToLowerInvariant();

        if (_componentTypeCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var dict = new Dictionary<int, string>();

        // Tier 1: componenttype global option set (covers types 1-432)
        try
        {
            _logger.LogDebug("Fetching componenttype option set metadata for cache key: {EnvUrl}", cacheKey);
            var optionSet = await _metadataService.GetOptionSetAsync("componenttype", cancellationToken);
            foreach (var option in optionSet.Options)
            {
                dict[option.Value] = option.Label;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch componenttype metadata, using hardcoded dictionary as base");
            foreach (var kvp in ComponentTypeNames)
            {
                dict[kvp.Key] = kvp.Value;
            }
        }

        // Tier 1.5: Resolve custom types (>= 10000) via entity ObjectTypeCode lookup.
        // These types correspond to Dataverse entity ObjectTypeCodes.
        // The cached entity list is already populated — zero additional API calls.
        try
        {
            var entities = await _cachedMetadata.GetEntitiesAsync(cancellationToken);
            foreach (var entity in entities)
            {
                if (entity.ObjectTypeCode >= 10000 && !dict.ContainsKey(entity.ObjectTypeCode))
                {
                    var label = !string.IsNullOrWhiteSpace(entity.DisplayName)
                        ? entity.DisplayName
                        : entity.SchemaName ?? entity.LogicalName;
                    dict[entity.ObjectTypeCode] = label;
                }
            }
            _logger.LogDebug("Resolved {Count} custom component types via entity ObjectTypeCode lookup",
                entities.Count(e => e.ObjectTypeCode >= 10000));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve custom component types via entity metadata");
        }

        _componentTypeCache.TryAdd(cacheKey, dict);
        return dict;
    }

    private static SolutionInfo MapToSolutionInfo(Entity entity)
    {
        var publisherName = entity.GetAttributeValue<AliasedValue>("pub." + Publisher.Fields.FriendlyName)?.Value as string;

        return new SolutionInfo(
            entity.Id,
            entity.GetAttributeValue<string>(Solution.Fields.UniqueName) ?? string.Empty,
            entity.GetAttributeValue<string>(Solution.Fields.FriendlyName) ?? string.Empty,
            entity.GetAttributeValue<string>(Solution.Fields.Version),
            entity.GetAttributeValue<bool?>(Solution.Fields.IsManaged) ?? false,
            publisherName,
            entity.GetAttributeValue<string>(Solution.Fields.Description),
            entity.GetAttributeValue<DateTime?>(Solution.Fields.CreatedOn),
            entity.GetAttributeValue<DateTime?>(Solution.Fields.ModifiedOn),
            entity.GetAttributeValue<DateTime?>(Solution.Fields.InstalledOn),
            entity.GetAttributeValue<bool?>(Solution.Fields.IsVisible) ?? true,
            entity.GetAttributeValue<bool?>(Solution.Fields.IsApiManaged) ?? false);
    }
}
