using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;

namespace PPDS.Dataverse.Metadata;

/// <summary>
/// The columns that Dataverse fills when a record is created without them. An update leaves such a column as it is.
/// </summary>
internal static class ColumnDefaults
{
    /// <summary>
    /// Whether a new record without a value for this column gets one: a choice column with a default, or any yes/no column,
    /// which is never empty in a new record. State and status reason columns have types of their own and do not count.
    /// </summary>
    internal static bool FillsOnCreate(AttributeMetadata column) =>
        column.IsValidForCreate != false && column switch
        {
            PicklistAttributeMetadata choice => choice.DefaultFormValue is not (null or -1),
            BooleanAttributeMetadata => true,
            _ => false
        };

    /// <summary>How many of the records are sent without one or more of these columns, and which columns that concerns.</summary>
    internal static (int Records, IReadOnlyList<string> Columns) Missing(IEnumerable<string> columns, IReadOnlyCollection<Entity> records)
    {
        var candidates = columns.ToArray();
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        foreach (var record in records)
        {
            var lacksOne = false;
            foreach (var column in candidates)
            {
                if (!record.Contains(column) && !record.KeyAttributes.ContainsKey(column))
                {
                    missing.Add(column);
                    lacksOne = true;
                }
            }

            if (lacksOne) count++;
        }

        return (count, candidates.Where(missing.Contains).ToArray());
    }

    /// <summary>The rest of a warning that starts with how many records there are.</summary>
    internal static string Describe(IReadOnlyList<string> columns) =>
        $"have no value for {(columns.Count == 1 ? columns[0] : "one or more of " + string.Join(", ", columns))}. " +
        $"A record that is created gets the {(columns.Count == 1 ? "column's default" : "columns' defaults")} there.";
}
