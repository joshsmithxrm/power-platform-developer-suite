using System.ComponentModel;
using System.Xml;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using PPDS.Dataverse.Query;
using PPDS.Mcp.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Mcp.Tools;

/// <summary>
/// MCP tool that executes FetchXML queries against Dataverse.
/// </summary>
[McpServerToolType]
public sealed class QueryFetchTool : McpToolBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="QueryFetchTool"/> class.
    /// </summary>
    /// <param name="context">The MCP tool context.</param>
    public QueryFetchTool(McpToolContext context) : base(context) { }

    /// <summary>
    /// Executes a FetchXML query against Dataverse.
    /// </summary>
    /// <param name="fetchXml">FetchXML query to execute.</param>
    /// <param name="maxRows">Maximum number of rows to return (default 100).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Query results with columns and records.</returns>
    [McpServerTool(Name = "ppds_query_fetch")]
    [Description("Execute a FetchXML query against Dataverse. Use this when you have raw FetchXML or need advanced query features not available in SQL. Prefer ppds_query_sql for simpler queries.")]
    public async Task<QueryResult> ExecuteAsync(
        [Description("FetchXML query string")]
        string fetchXml,
        [Description("Maximum rows to return (default 100, max 5000)")]
        int maxRows = 100,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // Cap maxRows to prevent runaway queries.
            maxRows = Math.Clamp(maxRows, 1, 5000);

            // Validate required params and create service provider.
            await using var serviceProvider = await CreateScopeAsync(cancellationToken, (nameof(fetchXml), fetchXml)).ConfigureAwait(false);

            // Inject top attribute if not already present.
            var query = InjectTopAttribute(fetchXml, maxRows);

            var queryExecutor = serviceProvider.GetRequiredService<IQueryExecutor>();

            // FetchXML is inherently read-only — no DML guard needed.
            var result = await queryExecutor.ExecuteFetchXmlAsync(
                query,
                pageNumber: null,
                pagingCookie: null,
                includeCount: false,
                cancellationToken).ConfigureAwait(false);

            return QueryResultMapper.MapToResult(result, query);
        }
        catch (PpdsException ex)
        {
            McpToolErrorHelper.ThrowStructuredError(ex);
            throw; // unreachable — ThrowStructuredError always throws
        }
        catch (Exception ex) when (ex is XmlException
            || ex is ArgumentException { ParamName: nameof(fetchXml) } && !string.IsNullOrWhiteSpace(fetchXml))
        {
            // Not sent: the text is not XML, or it has no usable fetch and entity element.
            McpToolErrorHelper.ThrowStructuredError(new PpdsException(ErrorCodes.Query.InvalidFetchXml,
                ex is XmlException ? $"Invalid FetchXML: {ex.Message}" : ex.Message.Replace($" (Parameter '{nameof(fetchXml)}')", ""), ex));
            throw; // unreachable — ThrowStructuredError always throws
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not ArgumentException)
        {
            McpToolErrorHelper.ThrowReadError(ex);
            throw; // unreachable — ThrowReadError always throws
        }
    }

    private static string InjectTopAttribute(string fetchXml, int top)
    {
        var fetchIndex = fetchXml.IndexOf("<fetch", StringComparison.OrdinalIgnoreCase);
        if (fetchIndex < 0) return fetchXml;

        var endOfFetch = fetchXml.IndexOf('>', fetchIndex);
        if (endOfFetch < 0) return fetchXml;

        var fetchElement = fetchXml.Substring(fetchIndex, endOfFetch - fetchIndex);

        if (fetchElement.Contains("top=", StringComparison.OrdinalIgnoreCase))
        {
            return fetchXml; // Already has top, don't override.
        }

        var insertPoint = fetchIndex + "<fetch".Length;
        return fetchXml.Substring(0, insertPoint) + $" top=\"{top}\"" + fetchXml.Substring(insertPoint);
    }
}
