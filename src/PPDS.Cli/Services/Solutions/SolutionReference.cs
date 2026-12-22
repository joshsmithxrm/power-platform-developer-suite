using System;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Dataverse.Generated;

namespace PPDS.Cli.Services.Solutions;

/// <summary>Matches the solution a caller filters by.</summary>
internal static class SolutionReference
{
    /// <summary>
    /// Returns the condition that finds a solution by its id, which the extension's panels send, or by its unique name.
    /// A unique name cannot contain a hyphen, so the two cannot be confused (#2295).
    /// </summary>
    internal static ConditionExpression Matches(string solution) =>
        Guid.TryParseExact(solution, "D", out var id)
            ? new ConditionExpression(Solution.Fields.SolutionId, ConditionOperator.Equal, id)
            : new ConditionExpression(Solution.Fields.UniqueName, ConditionOperator.Equal, solution);
}
