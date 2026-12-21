using System.Text;
using PPDS.Dataverse.Query.Planning;

namespace PPDS.Cli.Services.Query;

internal static class QueryPlanFormatter
{
    internal static string FormatPlanTree(QueryPlanDescription plan, long totalExecutionTimeMs = 0)
    {
        var sb = new StringBuilder();
        FormatNode(sb, plan, "", true);

        if (plan.PoolCapacity.HasValue)
        {
            sb.AppendLine();
            sb.AppendLine($"Pool capacity: {plan.PoolCapacity.Value}");
        }
        if (plan.EffectiveParallelism.HasValue)
        {
            sb.AppendLine($"Effective parallelism: {plan.EffectiveParallelism.Value}");
        }
        if (totalExecutionTimeMs > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Total execution time: {FormatTime(totalExecutionTimeMs)}");
        }

        return sb.ToString().TrimEnd();
    }

    private static void FormatNode(StringBuilder sb, QueryPlanDescription node, string indent, bool isLast)
    {
        var connector = indent.Length == 0 ? "" : (isLast ? "\u2514\u2500 " : "\u251c\u2500 ");
        var childIndent = indent.Length == 0 ? "" : indent + (isLast ? "   " : "\u2502  ");

        sb.Append(indent);
        sb.Append(connector);
        sb.Append(node.NodeType);

        if (!string.IsNullOrEmpty(node.Description) && node.Description != node.NodeType)
        {
            sb.Append($" ({node.Description})");
        }

        if (node.EstimatedRows >= 0)
        {
            sb.Append($"    est. {node.EstimatedRows:N0} rows");
        }

        sb.AppendLine();

        for (var i = 0; i < node.Children.Count; i++)
        {
            var nextIndent = indent.Length == 0 ? "   " : childIndent;
            FormatNode(sb, node.Children[i], nextIndent, i == node.Children.Count - 1);
        }
    }

    /// <summary>
    /// Formats a time value in milliseconds as a human-readable string.
    /// </summary>
    internal static string FormatTime(long ms)
    {
        if (ms < 1)
            return "<1ms";
        if (ms < 1000)
            return $"{ms}ms";
        if (ms < 60000)
            return $"{ms / 1000.0:F1}s";
        return $"{ms / 60000.0:F1}m";
    }
}
