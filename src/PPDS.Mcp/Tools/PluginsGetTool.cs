using System.ComponentModel;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using PPDS.Dataverse.Query;
using PPDS.Mcp.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.InputRules;
using PPDS.Cli.Plugins.Registration;

namespace PPDS.Mcp.Tools;

/// <summary>
/// MCP tool that retrieves detailed information for a single plugin registration entity.
/// </summary>
[McpServerToolType]
public sealed class PluginsGetTool : McpToolBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PluginsGetTool"/> class.
    /// </summary>
    /// <param name="context">The MCP tool context.</param>
    public PluginsGetTool(McpToolContext context) : base(context) { }

    /// <summary>
    /// Gets detailed information for a specific plugin registration entity.
    /// </summary>
    /// <param name="type">Entity type: assembly, package, type, step, or image.</param>
    /// <param name="nameOrId">Entity name or GUID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Detailed entity information.</returns>
    [McpServerTool(Name = "ppds_plugins_get")]
    [Description("Get detailed information for a specific plugin registration entity (assembly, package, type, step, or image). Use ppds_plugins_list first to discover entity names/IDs.")]
    public async Task<PluginsGetResult> ExecuteAsync(
        [Description("Entity type: assembly, package, type, step, or image")]
        string type,
        [Description("Entity name or GUID")]
        string nameOrId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            string[] validTypes = ["assembly", "package", "type", "step", "image"];
            var typeLower = (type ?? throw new ArgumentNullException(nameof(type))).ToLowerInvariant();
            if (!validTypes.Contains(typeLower))
                throw new ArgumentException($"Invalid type '{type}'. Must be one of: {string.Join(", ", validTypes)}");

            RefuseDamagedRecordId(nameOrId, nameof(nameOrId));

            await using var serviceProvider = await CreateScopeAsync(cancellationToken, (nameof(nameOrId), nameOrId)).ConfigureAwait(false);
            var queryExecutor = serviceProvider.GetRequiredService<IQueryExecutor>();

            return typeLower switch
            {
                "assembly" => await GetAssemblyAsync(nameOrId, queryExecutor, cancellationToken).ConfigureAwait(false),
                "package" => await GetPackageAsync(nameOrId, queryExecutor, cancellationToken).ConfigureAwait(false),
                "type" => await GetPluginTypeAsync(nameOrId, queryExecutor, cancellationToken).ConfigureAwait(false),
                "step" => await GetStepAsync(nameOrId, queryExecutor, cancellationToken).ConfigureAwait(false),
                "image" => await GetImageAsync(nameOrId, queryExecutor, cancellationToken).ConfigureAwait(false),
                _ => throw new ArgumentException($"Invalid type '{type}'. Must be one of: {string.Join(", ", validTypes)}")
            };
        }
        catch (PpdsException ex)
        {
            McpToolErrorHelper.ThrowStructuredError(ex);
            throw; // unreachable — ThrowStructuredError always throws
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not ArgumentException)
        {
            McpToolErrorHelper.ThrowReadError(ex);
            throw; // unreachable — ThrowReadError always throws
        }
    }

    internal static async Task<PluginsGetResult> GetAssemblyAsync(
        string nameOrId,
        IQueryExecutor queryExecutor,
        CancellationToken cancellationToken)
    {
        var isGuid = RecordIdText.TryParse(nameOrId, out var id);
        var condition = isGuid
            ? $@"<condition attribute=""pluginassemblyid"" operator=""eq"" value=""{id}"" />"
            : $@"<condition attribute=""name"" operator=""eq"" value=""{QueryValueExtensions.EscapeXml(nameOrId)}"" />";

        // A name lookup reads the first page of matches (no top="1") so that an ambiguous name is refused (GH #2018).
        var fetchXml = $@"
            <fetch{(isGuid ? @" top=""1""" : string.Empty)}>
                <entity name=""pluginassembly"">
                    <attribute name=""pluginassemblyid"" />
                    <attribute name=""name"" />
                    <attribute name=""version"" />
                    <attribute name=""publickeytoken"" />
                    <attribute name=""culture"" />
                    <attribute name=""isolationmode"" />
                    <attribute name=""sourcetype"" />
                    <attribute name=""ismanaged"" />
                    <attribute name=""createdon"" />
                    <attribute name=""modifiedon"" />
                    <filter type=""and"">
                        {condition}
                    </filter>
                </entity>
            </fetch>";

        var result = await queryExecutor.ExecuteFetchXmlAsync(fetchXml, null, null, false, cancellationToken).ConfigureAwait(false);
        var record = isGuid ? result.Records.FirstOrDefault() : SelectSingleNameMatch(result, "Assembly", nameOrId, "pluginassemblyid", DescribeAssemblyCandidate, "assemblies");

        if (record == null)
            return new PluginsGetResult { Found = false };

        return new PluginsGetResult
        {
            Found = true,
            EntityType = "assembly",
            Assembly = new PluginAssemblyDetail
            {
                Id = record.GetGuid("pluginassemblyid"),
                Name = record.GetString("name"),
                Version = record.GetString("version"),
                PublicKeyToken = record.GetString("publickeytoken"),
                Culture = record.GetString("culture"),
                IsolationMode = record.GetFormatted("isolationmode"),
                SourceType = record.GetFormatted("sourcetype"),
                IsManaged = record.GetBool("ismanaged"),
                CreatedOn = record.GetDateTime("createdon"),
                ModifiedOn = record.GetDateTime("modifiedon")
            }
        };
    }

    internal static async Task<PluginsGetResult> GetPackageAsync(
        string nameOrId,
        IQueryExecutor queryExecutor,
        CancellationToken cancellationToken)
    {
        var isGuid = RecordIdText.TryParse(nameOrId, out var id);
        var condition = isGuid
            ? $@"<condition attribute=""pluginpackageid"" operator=""eq"" value=""{id}"" />"
            : $@"<filter type=""or"">
                    <condition attribute=""name"" operator=""eq"" value=""{QueryValueExtensions.EscapeXml(nameOrId)}"" />
                    <condition attribute=""uniquename"" operator=""eq"" value=""{QueryValueExtensions.EscapeXml(nameOrId)}"" />
                </filter>";

        var fetchXml = $@"
            <fetch{(isGuid ? @" top=""1""" : string.Empty)}>
                <entity name=""pluginpackage"">
                    <attribute name=""pluginpackageid"" />
                    <attribute name=""name"" />
                    <attribute name=""uniquename"" />
                    <attribute name=""version"" />
                    <attribute name=""ismanaged"" />
                    <attribute name=""createdon"" />
                    <attribute name=""modifiedon"" />
                    <order attribute=""pluginpackageid"" />
                    <filter type=""and"">
                        {condition}
                    </filter>
                </entity>
            </fetch>";

        var result = await queryExecutor.ExecuteFetchXmlAsync(fetchXml, null, null, false, cancellationToken).ConfigureAwait(false);
        var records = result.Records.ToList();
        var page = 1;
        string? previousCookie = null;
        while (!isGuid && result.MoreRecords)
        {
            if (result.Records.Count == 0)
                throw new PpdsException(ErrorCodes.Query.ExecutionFailed, $"Package lookup returned an empty page {page} with more records pending.");

            if (!string.IsNullOrEmpty(result.PagingCookie) && result.PagingCookie == previousCookie)
                throw new PpdsException(ErrorCodes.Query.ExecutionFailed, $"Package lookup returned the previous paging cookie on page {page}.");

            previousCookie = result.PagingCookie;
            result = await queryExecutor.ExecuteFetchXmlAsync(fetchXml, ++page, previousCookie, false, cancellationToken).ConfigureAwait(false);
            records.AddRange(result.Records);
        }
        var record = isGuid ? records.FirstOrDefault() : SelectSinglePackageMatch(records, nameOrId);

        if (record == null)
            return new PluginsGetResult { Found = false };

        return new PluginsGetResult
        {
            Found = true,
            EntityType = "package",
            Package = new PluginPackageDetail
            {
                Id = record.GetGuid("pluginpackageid"),
                Name = record.GetString("name"),
                UniqueName = record.GetString("uniquename"),
                Version = record.GetString("version"),
                IsManaged = record.GetBool("ismanaged"),
                CreatedOn = record.GetDateTime("createdon"),
                ModifiedOn = record.GetDateTime("modifiedon")
            }
        };
    }

    internal static async Task<PluginsGetResult> GetPluginTypeAsync(
        string nameOrId,
        IQueryExecutor queryExecutor,
        CancellationToken cancellationToken)
    {
        var isGuid = RecordIdText.TryParse(nameOrId, out var id);
        var condition = isGuid
            ? $@"<condition attribute=""plugintypeid"" operator=""eq"" value=""{id}"" />"
            : $@"<condition attribute=""typename"" operator=""eq"" value=""{QueryValueExtensions.EscapeXml(nameOrId)}"" />";

        // A name lookup reads the first page of matches (no top="1") so that an ambiguous name is refused (GH #2018).
        var fetchXml = $@"
            <fetch{(isGuid ? @" top=""1""" : string.Empty)}>
                <entity name=""plugintype"">
                    <attribute name=""plugintypeid"" />
                    <attribute name=""typename"" />
                    <attribute name=""friendlyname"" />
                    <attribute name=""name"" />
                    <attribute name=""pluginassemblyid"" />
                    <attribute name=""ismanaged"" />
                    <attribute name=""createdon"" />
                    <attribute name=""modifiedon"" />
                    <filter type=""and"">
                        {condition}
                    </filter>
                    <link-entity name=""pluginassembly"" from=""pluginassemblyid"" to=""pluginassemblyid"" link-type=""outer"" alias=""asm"">
                        <attribute name=""name"" alias=""assemblyname"" />
                        <attribute name=""version"" alias=""assemblyversion"" />
                    </link-entity>
                </entity>
            </fetch>";

        var result = await queryExecutor.ExecuteFetchXmlAsync(fetchXml, null, null, false, cancellationToken).ConfigureAwait(false);
        var record = isGuid ? result.Records.FirstOrDefault() : SelectSingleNameMatch(result, "Plugin type", nameOrId, "plugintypeid", DescribePluginTypeCandidate);

        if (record == null)
            return new PluginsGetResult { Found = false };

        return new PluginsGetResult
        {
            Found = true,
            EntityType = "type",
            PluginType = new PluginTypeDetail
            {
                Id = record.GetGuid("plugintypeid"),
                TypeName = record.GetString("typename"),
                FriendlyName = record.GetString("friendlyname"),
                Name = record.GetString("name"),
                AssemblyId = record.GetGuidNullable("pluginassemblyid"),
                AssemblyName = record.GetString("assemblyname"),
                IsManaged = record.GetBool("ismanaged"),
                CreatedOn = record.GetDateTime("createdon"),
                ModifiedOn = record.GetDateTime("modifiedon")
            }
        };
    }

    internal static async Task<PluginsGetResult> GetStepAsync(
        string nameOrId,
        IQueryExecutor queryExecutor,
        CancellationToken cancellationToken)
    {
        var isGuid = RecordIdText.TryParse(nameOrId, out var id);
        var condition = isGuid
            ? $@"<condition attribute=""sdkmessageprocessingstepid"" operator=""eq"" value=""{id}"" />"
            : $@"<condition attribute=""name"" operator=""eq"" value=""{QueryValueExtensions.EscapeXml(nameOrId)}"" />";

        // A name lookup reads the first page of matches (no top="1") so that an ambiguous name is refused, not resolved to the first row.
        var fetchXml = $@"
            <fetch{(isGuid ? @" top=""1""" : string.Empty)}>
                <entity name=""sdkmessageprocessingstep"">
                    <attribute name=""sdkmessageprocessingstepid"" />
                    <attribute name=""name"" />
                    <attribute name=""description"" />
                    <attribute name=""stage"" />
                    <attribute name=""mode"" />
                    <attribute name=""rank"" />
                    <attribute name=""filteringattributes"" />
                    <attribute name=""configuration"" />
                    <attribute name=""statecode"" />
                    <attribute name=""plugintypeid"" />
                    <attribute name=""ismanaged"" />
                    <attribute name=""iscustomizable"" />
                    <attribute name=""asyncautodelete"" />
                    <attribute name=""createdon"" />
                    <attribute name=""modifiedon"" />
                    <filter type=""and"">
                        {condition}
                    </filter>
                    <link-entity name=""sdkmessage"" from=""sdkmessageid"" to=""sdkmessageid"" link-type=""outer"" alias=""msg"">
                        <attribute name=""name"" alias=""messagename"" />
                    </link-entity>
                    <link-entity name=""sdkmessagefilter"" from=""sdkmessagefilterid"" to=""sdkmessagefilterid"" link-type=""outer"" alias=""flt"">
                        <attribute name=""primaryobjecttypecode"" alias=""primaryentity"" />
                        <attribute name=""secondaryobjecttypecode"" alias=""secondaryentity"" />
                    </link-entity>
                    <link-entity name=""plugintype"" from=""plugintypeid"" to=""plugintypeid"" link-type=""outer"" alias=""pt"">
                        <attribute name=""typename"" alias=""plugintypename"" />
                    </link-entity>
                </entity>
            </fetch>";

        var result = await queryExecutor.ExecuteFetchXmlAsync(fetchXml, null, null, false, cancellationToken).ConfigureAwait(false);
        var record = isGuid ? result.Records.FirstOrDefault() : SelectSingleNameMatch(result, "Step", nameOrId, "sdkmessageprocessingstepid", DescribeStepCandidate);

        if (record == null)
            return new PluginsGetResult { Found = false };

        var stateCode = record.GetInt("statecode");

        return new PluginsGetResult
        {
            Found = true,
            EntityType = "step",
            Step = new PluginStepDetail
            {
                Id = record.GetGuid("sdkmessageprocessingstepid"),
                Name = record.GetString("name"),
                Description = record.GetString("description"),
                Message = record.GetString("messagename"),
                PrimaryEntity = record.GetString("primaryentity"),
                SecondaryEntity = record.GetString("secondaryentity"),
                Stage = record.GetFormatted("stage"),
                Mode = record.GetFormatted("mode"),
                ExecutionOrder = record.GetInt("rank"),
                FilteringAttributes = record.GetString("filteringattributes"),
                Configuration = record.GetString("configuration"),
                IsEnabled = stateCode == 0,
                PluginTypeId = record.GetGuidNullable("plugintypeid"),
                PluginTypeName = record.GetString("plugintypename"),
                IsManaged = record.GetBool("ismanaged"),
                AsyncAutoDelete = record.GetBool("asyncautodelete"),
                CreatedOn = record.GetDateTime("createdon"),
                ModifiedOn = record.GetDateTime("modifiedon")
            }
        };
    }

    internal static async Task<PluginsGetResult> GetImageAsync(
        string nameOrId,
        IQueryExecutor queryExecutor,
        CancellationToken cancellationToken)
    {
        var isGuid = RecordIdText.TryParse(nameOrId, out var id);
        var condition = isGuid
            ? $@"<condition attribute=""sdkmessageprocessingstepimageid"" operator=""eq"" value=""{id}"" />"
            : $@"<condition attribute=""name"" operator=""eq"" value=""{QueryValueExtensions.EscapeXml(nameOrId)}"" />";

        // A name lookup reads the first page of matches (no top="1") so that an ambiguous name is refused, not resolved to the first row.
        var fetchXml = $@"
            <fetch{(isGuid ? @" top=""1""" : string.Empty)}>
                <entity name=""sdkmessageprocessingstepimage"">
                    <attribute name=""sdkmessageprocessingstepimageid"" />
                    <attribute name=""name"" />
                    <attribute name=""entityalias"" />
                    <attribute name=""imagetype"" />
                    <attribute name=""attributes"" />
                    <attribute name=""messagepropertyname"" />
                    <attribute name=""sdkmessageprocessingstepid"" />
                    <attribute name=""ismanaged"" />
                    <attribute name=""iscustomizable"" />
                    <attribute name=""createdon"" />
                    <attribute name=""modifiedon"" />
                    <filter type=""and"">
                        {condition}
                    </filter>
                    <link-entity name=""sdkmessageprocessingstep"" from=""sdkmessageprocessingstepid"" to=""sdkmessageprocessingstepid"" link-type=""outer"" alias=""stp"">
                        <attribute name=""name"" alias=""stepname"" />
                    </link-entity>
                </entity>
            </fetch>";

        var result = await queryExecutor.ExecuteFetchXmlAsync(fetchXml, null, null, false, cancellationToken).ConfigureAwait(false);
        var record = isGuid ? result.Records.FirstOrDefault() : SelectSingleNameMatch(result, "Image", nameOrId, "sdkmessageprocessingstepimageid", DescribeImageCandidate);

        if (record == null)
            return new PluginsGetResult { Found = false };

        return new PluginsGetResult
        {
            Found = true,
            EntityType = "image",
            Image = new PluginImageDetail
            {
                Id = record.GetGuid("sdkmessageprocessingstepimageid"),
                Name = record.GetString("name"),
                EntityAlias = record.GetString("entityalias"),
                ImageType = record.GetFormatted("imagetype"),
                Attributes = record.GetString("attributes"),
                MessagePropertyName = record.GetString("messagepropertyname"),
                StepId = record.GetGuidNullable("sdkmessageprocessingstepid"),
                StepName = record.GetString("stepname"),
                IsManaged = record.GetBool("ismanaged"),
                CreatedOn = record.GetDateTime("createdon"),
                ModifiedOn = record.GetDateTime("modifiedon")
            }
        };
    }

    /// <summary>
    /// Returns the only record a step or image name matched, or null when none matched. A name that matches
    /// several records (or a full page with more to come) is refused through <see cref="PluginNameAmbiguity"/>,
    /// the same rule and message the CLI uses (GH #1714).
    /// </summary>
    private static IReadOnlyDictionary<string, QueryValue>? SelectSingleNameMatch(
        PPDS.Dataverse.Query.QueryResult result,
        string kind,
        string name,
        string idColumn,
        Func<IReadOnlyDictionary<string, QueryValue>, string> describeCandidate,
        string? plural = null)
    {
        var records = result.Records;
        if (records.Count <= 1 && !result.MoreRecords)
            return records.FirstOrDefault();

        throw PluginNameAmbiguity.Create(
            kind,
            name,
            records.Select(r => (r.GetGuid(idColumn), describeCandidate(r))).ToList(),
            result.MoreRecords,
            plural);
    }

    /// <summary>
    /// Applies the CLI's package rule: a unique name match is preferred over a display name match, and what remains
    /// must be one package. Several are refused through <see cref="PluginNameAmbiguity"/> (GH #2018).
    /// </summary>
    private static IReadOnlyDictionary<string, QueryValue>? SelectSinglePackageMatch(
        IReadOnlyList<IReadOnlyDictionary<string, QueryValue>> records,
        string name)
    {
        var byUniqueName = records
            .Where(r => string.Equals(r.GetString("uniquename"), name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var matches = byUniqueName.Count > 0 ? byUniqueName : records.Where(r => string.Equals(r.GetString("name"), name, StringComparison.OrdinalIgnoreCase));
        var candidates = matches.DistinctBy(r => r.GetGuid("pluginpackageid")).ToList();
        if (candidates.Count <= 1)
            return candidates.FirstOrDefault();

        throw PluginNameAmbiguity.Create(
            "Package",
            name,
            candidates.Select(r => (r.GetGuid("pluginpackageid"), DescribePackageCandidate(r))).ToList(),
            moreRecords: false);
    }

    private static string DescribeAssemblyCandidate(IReadOnlyDictionary<string, QueryValue> assembly)
    {
        var id = assembly.GetGuid("pluginassemblyid");
        var version = assembly.GetString("version");
        return string.IsNullOrEmpty(version) ? id.ToString() : $"{id} (version {version})";
    }

    private static string DescribePackageCandidate(IReadOnlyDictionary<string, QueryValue> package)
    {
        var id = package.GetGuid("pluginpackageid");
        var uniqueName = package.GetString("uniquename");
        var version = package.GetString("version");
        var details = new List<string>();
        if (!string.IsNullOrEmpty(uniqueName)) details.Add($"unique name {uniqueName}");
        if (!string.IsNullOrEmpty(version)) details.Add($"version {version}");
        return details.Count == 0 ? id.ToString() : $"{id} ({string.Join(", ", details)})";
    }

    private static string DescribePluginTypeCandidate(IReadOnlyDictionary<string, QueryValue> type)
    {
        var id = type.GetGuid("plugintypeid");
        var assemblyName = type.GetString("assemblyname");
        var assemblyVersion = type.GetString("assemblyversion");
        if (string.IsNullOrEmpty(assemblyName))
            return id.ToString();
        return string.IsNullOrEmpty(assemblyVersion)
            ? $"{id} (assembly '{assemblyName}')"
            : $"{id} (assembly '{assemblyName}' version {assemblyVersion})";
    }

    private static string DescribeStepCandidate(IReadOnlyDictionary<string, QueryValue> step)
    {
        var id = step.GetGuid("sdkmessageprocessingstepid");
        var message = step.GetString("messagename");
        var entity = step.GetString("primaryentity") ?? "none";
        var pluginType = step.GetString("plugintypename");

        var details = new List<string>();
        if (!string.IsNullOrEmpty(message)) details.Add($"{message} of {entity}");
        if (!string.IsNullOrEmpty(pluginType)) details.Add($"plugin type {pluginType}");

        return details.Count == 0 ? id.ToString() : $"{id} ({string.Join(", ", details)})";
    }

    private static string DescribeImageCandidate(IReadOnlyDictionary<string, QueryValue> image)
    {
        var id = image.GetGuid("sdkmessageprocessingstepimageid");
        var stepId = image.GetGuidNullable("sdkmessageprocessingstepid");
        var stepName = image.GetString("stepname");

        if (stepId is null)
            return id.ToString();

        return string.IsNullOrEmpty(stepName)
            ? $"{id} (step {stepId})"
            : $"{id} (step '{stepName}' {stepId})";
    }
}

/// <summary>
/// Result of the ppds_plugins_get tool.
/// </summary>
public sealed class PluginsGetResult
{
    /// <summary>
    /// Whether the entity was found.
    /// </summary>
    [JsonPropertyName("found")]
    public bool Found { get; set; }

    /// <summary>
    /// Entity type (assembly, package, type, step, image).
    /// </summary>
    [JsonPropertyName("entityType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EntityType { get; set; }

    /// <summary>
    /// Assembly details (when entityType = "assembly").
    /// </summary>
    [JsonPropertyName("assembly")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PluginAssemblyDetail? Assembly { get; set; }

    /// <summary>
    /// Package details (when entityType = "package").
    /// </summary>
    [JsonPropertyName("package")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PluginPackageDetail? Package { get; set; }

    /// <summary>
    /// Plugin type details (when entityType = "type").
    /// </summary>
    [JsonPropertyName("pluginType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PluginTypeDetail? PluginType { get; set; }

    /// <summary>
    /// Processing step details (when entityType = "step").
    /// </summary>
    [JsonPropertyName("step")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PluginStepDetail? Step { get; set; }

    /// <summary>
    /// Step image details (when entityType = "image").
    /// </summary>
    [JsonPropertyName("image")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PluginImageDetail? Image { get; set; }
}

/// <summary>
/// Detailed information about a plugin assembly.
/// </summary>
public sealed class PluginAssemblyDetail
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    [JsonPropertyName("version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Version { get; set; }

    [JsonPropertyName("publicKeyToken")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PublicKeyToken { get; set; }

    [JsonPropertyName("culture")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Culture { get; set; }

    [JsonPropertyName("isolationMode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? IsolationMode { get; set; }

    [JsonPropertyName("sourceType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceType { get; set; }

    [JsonPropertyName("isManaged")]
    public bool IsManaged { get; set; }

    [JsonPropertyName("createdOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? CreatedOn { get; set; }

    [JsonPropertyName("modifiedOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? ModifiedOn { get; set; }
}

/// <summary>
/// Detailed information about a plugin package.
/// </summary>
public sealed class PluginPackageDetail
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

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
    public DateTime? CreatedOn { get; set; }

    [JsonPropertyName("modifiedOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? ModifiedOn { get; set; }
}

/// <summary>
/// Detailed information about a plugin type.
/// </summary>
public sealed class PluginTypeDetail
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("typeName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TypeName { get; set; }

    [JsonPropertyName("friendlyName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FriendlyName { get; set; }

    [JsonPropertyName("name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    [JsonPropertyName("assemblyId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? AssemblyId { get; set; }

    [JsonPropertyName("assemblyName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AssemblyName { get; set; }

    [JsonPropertyName("isManaged")]
    public bool IsManaged { get; set; }

    [JsonPropertyName("createdOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? CreatedOn { get; set; }

    [JsonPropertyName("modifiedOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? ModifiedOn { get; set; }
}

/// <summary>
/// Detailed information about a processing step.
/// </summary>
public sealed class PluginStepDetail
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; set; }

    [JsonPropertyName("primaryEntity")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PrimaryEntity { get; set; }

    [JsonPropertyName("secondaryEntity")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SecondaryEntity { get; set; }

    [JsonPropertyName("stage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Stage { get; set; }

    [JsonPropertyName("mode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Mode { get; set; }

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

    [JsonPropertyName("pluginTypeId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PluginTypeId { get; set; }

    [JsonPropertyName("pluginTypeName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PluginTypeName { get; set; }

    [JsonPropertyName("isManaged")]
    public bool IsManaged { get; set; }

    [JsonPropertyName("asyncAutoDelete")]
    public bool AsyncAutoDelete { get; set; }

    [JsonPropertyName("createdOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? CreatedOn { get; set; }

    [JsonPropertyName("modifiedOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? ModifiedOn { get; set; }
}

/// <summary>
/// Detailed information about a step image.
/// </summary>
public sealed class PluginImageDetail
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    [JsonPropertyName("entityAlias")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EntityAlias { get; set; }

    [JsonPropertyName("imageType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImageType { get; set; }

    [JsonPropertyName("attributes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Attributes { get; set; }

    [JsonPropertyName("messagePropertyName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MessagePropertyName { get; set; }

    [JsonPropertyName("stepId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? StepId { get; set; }

    [JsonPropertyName("stepName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StepName { get; set; }

    [JsonPropertyName("isManaged")]
    public bool IsManaged { get; set; }

    [JsonPropertyName("createdOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? CreatedOn { get; set; }

    [JsonPropertyName("modifiedOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? ModifiedOn { get; set; }
}
