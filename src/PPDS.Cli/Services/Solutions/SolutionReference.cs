using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Generated;

namespace PPDS.Cli.Services.Solutions;

/// <summary>Finds the solution a caller filters by, so an unknown one is refused instead of matching nothing.</summary>
internal static class SolutionReference
{
    /// <summary>Returns the id of the solution named by <paramref name="solution"/>.</summary>
    /// <param name="client">The Dataverse client.</param>
    /// <param name="solution">
    /// The solution's unique name, or its id in the hyphenated form. A unique name cannot contain a hyphen,
    /// so the two cannot be confused.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="PpdsNotFoundException">The environment has no such solution.</exception>
    internal static async Task<Guid> RequireIdAsync(
        IDataverseClient client, string solution, CancellationToken cancellationToken)
    {
        var query = new QueryExpression(Solution.EntityLogicalName)
        {
            ColumnSet = new ColumnSet(Solution.Fields.SolutionId),
            TopCount = 1
        };
        if (Guid.TryParseExact(solution, "D", out var id))
            query.Criteria.AddCondition(Solution.Fields.SolutionId, ConditionOperator.Equal, id);
        else
            query.Criteria.AddCondition(Solution.Fields.UniqueName, ConditionOperator.Equal, solution);

        var found = await client.RetrieveMultipleAsync(query, cancellationToken);
        return found.Entities.FirstOrDefault()?.Id ?? throw new PpdsNotFoundException("Solution", solution);
    }
}
