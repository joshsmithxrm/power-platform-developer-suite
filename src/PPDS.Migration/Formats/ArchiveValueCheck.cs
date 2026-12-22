using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk;
using PPDS.Migration.Models;

namespace PPDS.Migration.Formats
{
    /// <summary>
    /// Finds values that an export file has no format for, so that an export fails instead of writing the name of a
    /// .NET class in their place (#2117).
    /// </summary>
    internal static class ArchiveValueCheck
    {
        /// <summary>Throws, naming every table and column that holds such a value. Call it before the file is opened.</summary>
        /// <exception cref="NotSupportedException">The data holds a value that can't be exported.</exception>
        public static void ThrowIfUnsupported(MigrationData data)
        {
            var columns = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (table, records) in data.EntityData)
            {
                foreach (var record in records)
                {
                    foreach (var (column, value) in record.Attributes)
                    {
                        if (Describe(value) is { } kind)
                            columns[$"{table}.{column}"] = kind;
                    }
                }
            }

            if (columns.Count == 0)
                return;

            throw new NotSupportedException(
                "No file was written, because an export cannot hold the values of: " +
                string.Join(", ", columns.Select(c => $"{c.Key} ({c.Value})")) +
                ". Remove these columns from the schema, then export again.");
        }

        private static string? Describe(object? value) => value switch
        {
            null or string or bool or int or long or decimal or double or float or Guid or DateTime => null,
            EntityReference or OptionSetValue or OptionSetValueCollection or Money or FileColumnValue => null,
            AliasedValue aliased => Describe(aliased.Value),
            byte[] => "image",
            EntityCollection => "activity parties or other records",
            _ => value.GetType().Name
        };
    }
}
