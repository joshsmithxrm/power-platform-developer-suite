using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Query;
using PPDS.Mcp.Infrastructure;

namespace PPDS.Mcp.Tools;

/// <summary>
/// MCP tool that runs a read-only SQL query against Dataverse.
/// </summary>
[McpServerToolType]
public sealed class QuerySqlTool : McpToolBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="QuerySqlTool"/> class.
    /// </summary>
    /// <param name="context">The MCP tool context.</param>
    public QuerySqlTool(McpToolContext context) : base(context) { }

    /// <summary>
    /// Runs one SELECT, which Dataverse executes itself.
    /// </summary>
    /// <param name="sql">SQL SELECT statement to run.</param>
    /// <param name="maxRows">Maximum number of rows to return (default 100).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Query results with columns and records.</returns>
    [McpServerTool(Name = "ppds_query_sql", ReadOnly = true)]
    [Description("Run one read-only SQL SELECT against Dataverse, which executes it itself (T-SQL through the TDS endpoint). Supports JOINs, subqueries, UNION, GROUP BY, window functions, TOP and OFFSET/FETCH. Not supported: statements that write, WITH, and more than one statement. Choice and lookup labels are separate columns with 'name' added, such as statecodename. Example: SELECT name, statecodename, revenue FROM account WHERE statecode = 0 ORDER BY revenue DESC")]
    public async Task<QueryResult> ExecuteAsync(
        [Description("SQL SELECT statement (e.g., 'SELECT name, revenue FROM account WHERE statecode = 0')")]
        string sql,
        [Description("Maximum rows to return (default 100, max 5000)")]
        int maxRows = 100,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // Cap maxRows to prevent runaway queries.
            maxRows = Math.Clamp(maxRows, 1, 5000);

            // Validate required params and create service provider.
            await using var serviceProvider = await CreateScopeAsync(cancellationToken, (nameof(sql), sql)).ConfigureAwait(false);

            var result = await serviceProvider.GetRequiredService<ISqlQueryService>().ExecuteAsync(
                new SqlQueryRequest { Sql = sql, TopOverride = maxRows },
                cancellationToken).ConfigureAwait(false);

            return QueryResultMapper.MapToResult(result.Result, fetchXml: null);
        }
        catch (PpdsException ex)
        {
            McpToolErrorHelper.ThrowStructuredError(ex);
            throw; // unreachable — ThrowStructuredError always throws
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not ArgumentException)
        {
            McpToolErrorHelper.ThrowStructuredError(ex);
            throw; // unreachable — ThrowStructuredError always throws
        }
    }
}
