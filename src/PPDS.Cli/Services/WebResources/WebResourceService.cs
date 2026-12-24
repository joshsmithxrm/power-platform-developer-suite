using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Services.Solutions;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Models;
using PPDS.Dataverse.Pooling;
using RetrieveUnpublishedRequest = Microsoft.Crm.Sdk.Messages.RetrieveUnpublishedRequest;
using RetrieveUnpublishedResponse = Microsoft.Crm.Sdk.Messages.RetrieveUnpublishedResponse;

namespace PPDS.Cli.Services.WebResources;

/// <summary>
/// Service for querying, updating, and publishing Dataverse web resources.
/// </summary>
public class WebResourceService : IWebResourceService
{
    private readonly IDataverseConnectionPool _pool;
    private readonly ISolutionService _solutionService;
    private readonly IShakedownGuard _guard;
    private readonly ILogger<WebResourceService> _logger;

    // Text type codes for the textOnly filter
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly int[] TextTypes = [1, 2, 3, 4, 9, 11, 12];

    // Standard columns for list queries (metadata only, no content)
    private static readonly string[] ListColumns =
    [
        WebResource.Fields.WebResourceId,
        WebResource.Fields.Name,
        WebResource.Fields.DisplayName,
        WebResource.Fields.WebResourceType,
        WebResource.Fields.IsManaged,
        WebResource.Fields.CreatedBy,
        WebResource.Fields.CreatedOn,
        WebResource.Fields.ModifiedBy,
        WebResource.Fields.ModifiedOn
    ];

    // One resource is read to change it, so its row version comes along for the update.
    private static readonly string[] SingleColumns = [.. ListColumns, "versionnumber"];

    /// <summary>
    /// Initializes a new instance of the <see cref="WebResourceService"/> class.
    /// </summary>
    /// <param name="pool">The connection pool.</param>
    /// <param name="solutionService">The solution service for component lookups.</param>
    /// <param name="guard">The shakedown guard gating mutations.</param>
    /// <param name="logger">The logger.</param>
    public WebResourceService(
        IDataverseConnectionPool pool,
        ISolutionService solutionService,
        IShakedownGuard guard,
        ILogger<WebResourceService> logger)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _solutionService = solutionService ?? throw new ArgumentNullException(nameof(solutionService));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<ListResult<WebResourceInfo>> ListAsync(
        Guid? solutionId = null,
        bool textOnly = false,
        CancellationToken cancellationToken = default)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        var query = new QueryExpression(WebResource.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(ListColumns)
        };

        var filtersApplied = new List<string>();

        // Text-only filter: include only text type codes
        if (textOnly)
        {
            query.Criteria.AddCondition(
                WebResource.Fields.WebResourceType,
                ConditionOperator.In,
                TextTypes.Cast<object>().ToArray());
            filtersApplied.Add("text types only");
        }

        // Solution filter: get component IDs via SolutionService, then IN filter
        if (solutionId.HasValue)
        {
            var components = await _solutionService.GetComponentsAsync(
                solutionId.Value,
                componentType: 61, // WebResource
                cancellationToken: cancellationToken);

            var webResourceIds = components
                .Select(c => c.ObjectId)
                .Where(id => id != Guid.Empty)
                .ToArray();

            if (webResourceIds.Length == 0)
            {
                return new ListResult<WebResourceInfo>
                {
                    Items = [],
                    TotalCount = 0,
                    FiltersApplied = filtersApplied
                };
            }

            query.Criteria.AddCondition(
                WebResource.Fields.WebResourceId,
                ConditionOperator.In,
                webResourceIds.Cast<object>().ToArray());
            filtersApplied.Add("solution filtered");
        }

        // Default sort: name ascending
        query.AddOrder(WebResource.Fields.Name, OrderType.Ascending);

        _logger.LogDebug(
            "Querying web resources with solutionId: {SolutionId}, textOnly: {TextOnly}",
            solutionId, textOnly);

        // Progressive paging — load all records
        var allItems = new List<WebResourceInfo>();
        string? pagingCookie = null;
        int pageNumber = 1;

        while (true)
        {
            query.PageInfo = new PagingInfo
            {
                PageNumber = pageNumber,
                Count = 250,
                PagingCookie = pagingCookie
            };

            var results = await client.RetrieveMultipleAsync(query, cancellationToken);
            allItems.AddRange(results.Entities.Select(MapToWebResourceInfo));

            if (!results.MoreRecords) break;

            pagingCookie = results.PagingCookie;
            pageNumber++;
        }

        return new ListResult<WebResourceInfo>
        {
            Items = allItems,
            TotalCount = allItems.Count,
            FiltersApplied = filtersApplied
        };
    }

    /// <inheritdoc />
    public async Task<WebResourceInfo?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        var query = new QueryExpression(WebResource.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(SingleColumns),
            TopCount = 1
        };
        query.Criteria.AddCondition(WebResource.Fields.WebResourceId, ConditionOperator.Equal, id);

        _logger.LogDebug("Getting web resource: {Id}", id);

        var results = await client.RetrieveMultipleAsync(query, cancellationToken);
        return results.Entities.FirstOrDefault() is { } entity ? MapToWebResourceInfo(entity) : null;
    }

    /// <inheritdoc />
    public async Task<WebResourceInfo?> GetByNameAsync(string name, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Web resource name cannot be null or whitespace.", nameof(name));
        }

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        var query = new QueryExpression(WebResource.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(SingleColumns),
            TopCount = 1
        };
        query.Criteria.AddCondition(WebResource.Fields.Name, ConditionOperator.Equal, name);

        _logger.LogDebug("Getting web resource by name: {Name}", name);

        var results = await client.RetrieveMultipleAsync(query, cancellationToken);
        return results.Entities.FirstOrDefault() is { } entity ? MapToWebResourceInfo(entity) : null;
    }

    /// <inheritdoc />
    public async Task<CreateWebResourceResult> CreateAsync(CreateWebResourceRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Content);

        _guard.EnsureCanMutate("webresources.create");

        var existing = await GetByNameAsync(request.Name, cancellationToken);
        if (existing != null)
        {
            throw new PpdsException(
                ErrorCodes.WebResource.AlreadyExists,
                $"A web resource named '{request.Name}' already exists ({existing.TypeName}). " +
                $"Use 'ppds webresources update {request.Name} <file>' to replace its content.");
        }

        var warnings = await GetCreationWarningsAsync(request, cancellationToken);
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        var entity = new Entity(WebResource.EntityLogicalName)
        {
            [WebResource.Fields.Name] = request.Name,
            [WebResource.Fields.DisplayName] = request.DisplayName ?? request.Name,
            [WebResource.Fields.WebResourceType] = new OptionSetValue(request.WebResourceType),
            [WebResource.Fields.Content] = Convert.ToBase64String(request.Content)
        };

        var createRequest = new CreateRequest { Target = entity };

        // SDK equivalent of the MSCRM.SolutionUniqueName header — atomic solution association
        if (!string.IsNullOrWhiteSpace(request.SolutionUniqueName))
        {
            createRequest.Parameters["SolutionUniqueName"] = request.SolutionUniqueName;
        }

        var response = (CreateResponse)await client.ExecuteAsync(createRequest, cancellationToken);

        _logger.LogInformation("Created web resource: {Name} ({Id})", request.Name, response.id);
        return new CreateWebResourceResult(response.id, warnings);
    }

    private async Task<IReadOnlyList<WebResourceWarning>> GetCreationWarningsAsync(
        CreateWebResourceRequest request, CancellationToken cancellationToken)
    {
        string? expectedPrefix = null;
        if (!string.IsNullOrWhiteSpace(request.SolutionUniqueName))
        {
            var query = new QueryExpression(Solution.EntityLogicalName)
            {
                ColumnSet = new ColumnSet(Solution.Fields.SolutionId),
                TopCount = 2
            };
            query.Criteria.AddCondition(Solution.Fields.UniqueName, ConditionOperator.Equal, request.SolutionUniqueName);
            var publisher = query.AddLink(Publisher.EntityLogicalName, Solution.Fields.PublisherId,
                Publisher.Fields.PublisherId, JoinOperator.LeftOuter);
            publisher.EntityAlias = "publisher";
            publisher.Columns = new ColumnSet(Publisher.Fields.CustomizationPrefix);
            EntityCollection results;
            try
            {
                await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
                results = await client.RetrieveMultipleAsync(query, cancellationToken);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                throw new PpdsException(ErrorCodes.External.ServiceUnavailable,
                    $"Could not resolve publisher for solution '{request.SolutionUniqueName}': {ex.Message}", ex);
            }
            if (results.Entities.Count == 0)
                throw new PpdsException(ErrorCodes.Operation.NotFound,
                    $"Solution '{request.SolutionUniqueName}' was not found.");
            if (results.Entities.Count != 1)
                throw new PpdsException(ErrorCodes.Operation.Duplicate,
                    $"Solution '{request.SolutionUniqueName}' is ambiguous.");
            expectedPrefix = results.Entities[0]
                .GetAttributeValue<AliasedValue>($"publisher.{Publisher.Fields.CustomizationPrefix}")?.Value as string;
            if (string.IsNullOrWhiteSpace(expectedPrefix))
                throw new PpdsException(ErrorCodes.Operation.NotFound,
                    $"Publisher customization prefix for solution '{request.SolutionUniqueName}' was not found.");
        }

        var rootName = request.Name.Split('/')[0];
        var separator = rootName.IndexOf('_');
        var prefix = separator > 0 ? rootName[..separator] : null;
        var warnings = new List<WebResourceWarning>();
        if (prefix is null || !prefix.All(char.IsLetterOrDigit))
        {
            warnings.Add(new("WebResource.MissingPublisherPrefix",
                $"Web resource '{request.Name}' has no publisher prefix. Use '<prefix>_<name>' " +
                "or '<prefix>_/path/name' to keep solution ownership clear."));
        }
        if (expectedPrefix is not null && !string.Equals(prefix, expectedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add(new("WebResource.PublisherPrefixMismatch",
                $"Web resource '{request.Name}' does not use publisher prefix '{expectedPrefix}_' " +
                $"from solution '{request.SolutionUniqueName}'. The name will not be changed."));
        }
        return warnings;
    }

    /// <inheritdoc />
    public async Task<WebResourceContent?> GetContentAsync(
        Guid id,
        bool published = false,
        CancellationToken cancellationToken = default)
    {
        var contentColumns = new ColumnSet(
            WebResource.Fields.Content,
            WebResource.Fields.Name,
            WebResource.Fields.WebResourceType,
            WebResource.Fields.ModifiedOn);

        var what = published
            ? "the published content of the web resource"
            : "the unpublished content of the web resource";

        Entity? entity;
        try
        {
            await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

            // Only the resource request can tell us that this ID is absent. Acquiring or
            // releasing the client can fail independently of the requested resource.
            if (published)
            {
                // Standard retrieve returns published content. Only zero rows establish absence: a query
                // answers "no such record" with an empty result, so a missing-record fault from it is a
                // failed read, and a null reply is not "zero rows" either (#2084).
                var query = new QueryExpression(WebResource.EntityLogicalName)
                {
                    ColumnSet = contentColumns,
                    TopCount = 1
                };
                query.Criteria.AddCondition(WebResource.Fields.WebResourceId, ConditionOperator.Equal, id);

                EntityCollection? results;
                try
                {
                    results = await client.RetrieveMultipleAsync(query, cancellationToken);
                }
                catch (Exception ex) when (MissingRecord.IsReportedBy(ex))
                {
                    throw new PpdsException(ErrorCodes.External.ServiceUnavailable,
                        $"Dataverse returned an error, so {what} could not be read.", ex);
                }

                entity = (results ?? throw IncompleteReply(what)).Entities.FirstOrDefault();
            }
            else
            {
                // RetrieveUnpublished returns latest saved (unpublished) content. Only its missing-record fault
                // establishes absence; a null, wrongly typed or entity-less reply is a service failure (#2084).
                var request = new RetrieveUnpublishedRequest
                {
                    Target = new EntityReference(WebResource.EntityLogicalName, id),
                    ColumnSet = contentColumns
                };

                OrganizationResponse? response;
                try
                {
                    response = await client.ExecuteAsync(request, cancellationToken);
                }
                catch (Exception ex) when (MissingRecord.IsReportedBy(ex))
                {
                    _logger.LogDebug("Web resource {Id} does not exist", id);
                    return null;
                }

                entity = DraftEntity(response) ?? throw IncompleteReply(what);
            }

            // A row for another record or table is not an answer about this one.
            if (entity is not null && !IsReplyFor(entity, id))
            {
                throw IncompleteReply(what);
            }
        }
        catch (Exception ex) when (WebResourceReadFailure.Translate(ex, what, cancellationToken) is { } failure)
        {
            _logger.LogDebug(ex, "Reading {What} {Id} failed", what, id);
            throw failure;
        }

        // An empty published query establishes absence. An incomplete draft reply cannot.
        if (entity is null)
        {
            return null;
        }

        var webResourceType = entity.GetAttributeValue<OptionSetValue>(WebResource.Fields.WebResourceType)?.Value ?? 0;

        // The requested content is missing from the reply. A binary resource keeps its metadata without text;
        // for any other type (text, or a type the reply did not state) an empty editor or file would look like a
        // successful read of an empty resource, so the read fails instead (#2084). Valid empty text is "" and
        // decodes to "".
        string? decodedContent;
        if (entity.Attributes.TryGetValue(WebResource.Fields.Content, out var raw) && raw is string base64Content)
        {
            var bytes = Convert.FromBase64String(base64Content);
            try
            {
                decodedContent = (WebResourceInfo.IsBinaryType(webResourceType) ? Encoding.UTF8 : StrictUtf8).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                // Decoded leniently, the damaged characters would be shown, saved and pushed back as replacement characters (#2534).
                throw new PpdsException(ErrorCodes.WebResource.NotEditable,
                    $"Cannot read {what}: it is not valid UTF-8 text, and its special characters would be lost. " +
                    (published
                        ? "Publish a version saved as UTF-8, for example with 'ppds webresources update --publish'."
                        : "Replace it with a file saved as UTF-8, for example with 'ppds webresources update'."));
            }
        }
        else if (WebResourceInfo.IsBinaryType(webResourceType))
        {
            decodedContent = null;
        }
        else
        {
            _logger.LogDebug("Reading {What} {Id} returned no content", what, id);
            throw new PpdsException(ErrorCodes.External.ServiceUnavailable,
                $"Dataverse returned {what} without its content. Retry the read.");
        }

        return new WebResourceContent(
            id,
            entity.GetAttributeValue<string>(WebResource.Fields.Name) ?? "",
            webResourceType,
            decodedContent,
            entity.GetAttributeValue<DateTime?>(WebResource.Fields.ModifiedOn));
    }

    private static PpdsException IncompleteReply(string what)
        => new(ErrorCodes.External.ServiceUnavailable,
            $"Dataverse returned an incomplete reply for {what}. Retry the read.");

    /// <summary>The entity of a RetrieveUnpublished reply, or null when the reply is null, of another type or carries no entity.</summary>
    private static Entity? DraftEntity(OrganizationResponse? response)
        => response is RetrieveUnpublishedResponse { Results: { } results }
           && results.TryGetValue("Entity", out var value)
           && value is Entity entity
            ? entity
            : null;

    /// <summary>Whether a returned row can be the requested web resource (an unset id or table name is not contradicted).</summary>
    private static bool IsReplyFor(Entity entity, Guid id)
        => (string.IsNullOrEmpty(entity.LogicalName) || entity.LogicalName == WebResource.EntityLogicalName)
           && (entity.Id == Guid.Empty || entity.Id == id);

    /// <inheritdoc />
    public async Task<WebResourceVersion?> GetModifiedOnAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var query = new QueryExpression(WebResource.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(WebResource.Fields.ModifiedOn, "versionnumber"),
            TopCount = 1
        };
        query.Criteria.AddCondition(WebResource.Fields.WebResourceId, ConditionOperator.Equal, id);

        _logger.LogDebug("Getting modifiedOn for web resource: {Id}", id);

        const string what = "the modified time of the web resource";
        EntityCollection? results;
        try
        {
            await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
            results = await client.RetrieveMultipleAsync(query, cancellationToken);
        }
        catch (Exception ex) when (WebResourceReadFailure.Translate(ex, what, cancellationToken) is { } failure)
        {
            // The conflict check of push and of the extension's save: a failed read is reported as itself (#2010).
            _logger.LogDebug(ex, "Reading {What} {Id} failed", what, id);
            throw failure;
        }

        // Only an actual empty result means the resource does not exist. A null reply, a row for another record or
        // table, or a row without a modified time is not an answer the conflict check can compare, so it fails
        // instead of reading as "deleted" or "changed" (#2084).
        if (results?.Entities is not { } rows)
        {
            _logger.LogDebug("Reading {What} {Id} returned no reply", what, id);
            throw IncompleteReply(what);
        }

        var row = rows.FirstOrDefault();
        if (row is null)
        {
            return null;
        }

        if (!IsReplyFor(row, id)
            || !row.Attributes.TryGetValue(WebResource.Fields.ModifiedOn, out var raw)
            || raw is not DateTime modifiedOn)
        {
            _logger.LogDebug("Reading {What} {Id} returned an incomplete row", what, id);
            throw IncompleteReply(what);
        }

        return new WebResourceVersion(modifiedOn, row.RowVersion);
    }

    /// <inheritdoc />
    public async Task UpdateContentAsync(Guid id, string content, CancellationToken cancellationToken = default, string? expectedRowVersion = null)
    {
        _guard.EnsureCanMutate("webresources.updateContent");

        // Validate editability — get metadata to check if text type
        WebResourceInfo? info;
        try
        {
            info = await GetAsync(id, cancellationToken);
        }
        catch (Exception ex) when (WebResourceReadFailure.Translate(ex, "the web resource", cancellationToken) is { } failure)
        {
            throw failure;
        }

        if (info == null)
        {
            throw new PpdsException(
                ErrorCodes.WebResource.NotFound,
                "Web resource not found.",
                new Dictionary<string, object> { ["id"] = id.ToString() });
        }

        if (!info.IsTextType)
        {
            throw new PpdsException(
                ErrorCodes.WebResource.NotEditable,
                $"Web resource '{info.Name}' is a {info.TypeName} file and cannot be edited. Binary types are read-only.");
        }

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        var base64Content = Convert.ToBase64String(Encoding.UTF8.GetBytes(content));

        var update = new Entity(WebResource.EntityLogicalName, id)
        {
            [WebResource.Fields.Content] = base64Content
        };

        await SendUpdateAsync(client, update, expectedRowVersion, cancellationToken);

        _logger.LogInformation("Updated web resource content: {Name} ({Id})", info.Name, id);
    }

    /// <inheritdoc />
    public async Task UpdateContentAsync(Guid id, byte[] content, CancellationToken cancellationToken = default, string? expectedRowVersion = null)
    {
        ArgumentNullException.ThrowIfNull(content);

        _guard.EnsureCanMutate("webresources.updateContent");

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        // Unlike the text overload, no text-type validation: replacing content from a local
        // file is valid for binary types (PNG icons, etc.) — the bytes go up verbatim.
        var update = new Entity(WebResource.EntityLogicalName, id)
        {
            [WebResource.Fields.Content] = Convert.ToBase64String(content)
        };

        await SendUpdateAsync(client, update, expectedRowVersion, cancellationToken);

        _logger.LogInformation("Updated web resource content from file payload: {Id}", id);
    }

    private static async Task SendUpdateAsync(
        IPooledClient client, Entity update, string? expectedRowVersion, CancellationToken cancellationToken)
    {
        if (expectedRowVersion is null)
            await client.UpdateAsync(update, cancellationToken);
        else
            await ConditionalUpdate.SendAsync(client, update, expectedRowVersion, "web resource", ErrorCodes.WebResource.Conflict, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<int> PublishAsync(IReadOnlyList<Guid> ids, CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("webresources.publish");

        if (ids.Count == 0) return 0;

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        // Build PublishXml parameter XML for web resources
        var webResourceXml = string.Join("",
            ids.Select(id => $"<webresource>{{{id}}}</webresource>"));
        var parameterXml = $"<importexportxml><webresources>{webResourceXml}</webresources></importexportxml>";

        // Use extension method for per-environment concurrency protection
        var environmentKey = client.ConnectedOrgUniqueName ?? "default";
        await client.PublishXmlAsync(parameterXml, environmentKey, cancellationToken);

        _logger.LogInformation("Published {Count} web resource(s)", ids.Count);
        return ids.Count;
    }

    /// <inheritdoc />
    public async Task PublishAllAsync(CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("webresources.publishAll");

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);

        // Use extension method for per-environment concurrency protection
        var environmentKey = client.ConnectedOrgUniqueName ?? "default";
        await client.PublishAllXmlAsync(environmentKey, cancellationToken);

        _logger.LogInformation("Published all customizations");
    }

    private static WebResourceInfo MapToWebResourceInfo(Entity entity)
    {
        var createdByRef = entity.GetAttributeValue<EntityReference>(WebResource.Fields.CreatedBy);
        var modifiedByRef = entity.GetAttributeValue<EntityReference>(WebResource.Fields.ModifiedBy);
        var typeValue = entity.GetAttributeValue<OptionSetValue>(WebResource.Fields.WebResourceType);

        return new WebResourceInfo(
            entity.Id,
            entity.GetAttributeValue<string>(WebResource.Fields.Name) ?? "",
            entity.GetAttributeValue<string>(WebResource.Fields.DisplayName),
            typeValue?.Value ?? 0,
            entity.GetAttributeValue<bool?>(WebResource.Fields.IsManaged) ?? false,
            createdByRef?.Name,
            entity.GetAttributeValue<DateTime?>(WebResource.Fields.CreatedOn),
            modifiedByRef?.Name,
            entity.GetAttributeValue<DateTime?>(WebResource.Fields.ModifiedOn),
            entity.RowVersion);
    }
}
