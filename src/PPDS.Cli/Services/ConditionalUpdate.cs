using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Client;

namespace PPDS.Cli.Services;

internal static class ConditionalUpdate
{
    internal const int ConcurrencyVersionMismatch = -2147088254;

    // For views and sitemaps a draft save also advances the normal row's version. Read that version
    // before loading the draft. Forms additionally recheck the draft immediately before writing.
    internal static async Task<Entity?> ReadVersionAsync(IDataverseClient client, string table, string key, Guid id, CancellationToken ct)
    {
        var query = new QueryExpression(table) { ColumnSet = new ColumnSet("versionnumber"), TopCount = 1 };
        query.Criteria.AddCondition(key, ConditionOperator.Equal, id);
        var rows = await client.RetrieveMultipleAsync(query, ct);
        return rows.Entities.SingleOrDefault();
    }

    internal static async Task SendAsync(IDataverseClient client, Entity target, string? rowVersion,
        string document, string errorCode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rowVersion))
            throw new PpdsException(errorCode, $"The {document} was read without a row version. Nothing was written. Run the command again.");

        target.RowVersion = rowVersion;
        try
        {
            await client.ExecuteAsync(new UpdateRequest
            {
                Target = target,
                ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches
            }, ct);
        }
        catch (FaultException<OrganizationServiceFault> ex) when (ex.Detail.ErrorCode == ConcurrencyVersionMismatch)
        {
            throw new PpdsException(errorCode, $"The {document} was changed by someone else since it was read. Nothing was written. Run the command again.", ex);
        }
    }
}
