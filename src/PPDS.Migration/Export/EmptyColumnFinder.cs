using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Models;

namespace PPDS.Migration.Export;

/// <summary>
/// Finds the choice and yes/no columns that are empty in an exported record. Dataverse returns nothing for them, and an
/// import that creates the record needs to know that they are empty, or Dataverse fills in the column's default.
/// </summary>
internal sealed class EmptyColumnFinder(IDataverseConnectionPool pool, ILogger? logger)
{
    /// <summary>
    /// By record, its empty columns. A column that Dataverse does not show to everyone is left out, because there a missing
    /// value does not mean an empty column. So is a table whose columns can't be read: its records import with a warning.
    /// </summary>
    internal async Task<IReadOnlyDictionary<Entity, IReadOnlyList<string>>> FindAsync(
        MigrationSchema schema, IReadOnlyDictionary<string, IReadOnlyList<Entity>> data, int parallelism, CancellationToken cancellationToken)
    {
        var found = new ConcurrentDictionary<Entity, IReadOnlyList<string>>(ReferenceEqualityComparer.Instance);
        await Parallel.ForEachAsync(
            schema.Entities,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, parallelism), CancellationToken = cancellationToken },
            async (table, ct) =>
            {
                if (!data.TryGetValue(table.LogicalName, out var records)) return;
                var columns = table.Fields.Where(CanHaveDefault).Select(field => field.LogicalName)
                    .Where(column => records.Any(record => IsEmpty(record, column))).ToArray();
                if (columns.Length == 0) return;

                var shown = await ShownToEveryoneAsync(table.LogicalName, ct).ConfigureAwait(false);
                columns = columns.Where(shown.Contains).ToArray();
                foreach (var record in records)
                {
                    var empty = columns.Where(column => IsEmpty(record, column)).ToArray();
                    if (empty.Length > 0) found[record] = empty;
                }
            }).ConfigureAwait(false);
        return found;
    }

    // As in ColumnDefaults: state and status reason have types of their own and do not count.
    private static bool CanHaveDefault(FieldSchema field) =>
        field.Type.ToLowerInvariant() is "bool" or "boolean" or "picklist" or "optionset" or "optionsetvalue"
        && field.LogicalName.ToLowerInvariant() is not ("statecode" or "statuscode");

    private static bool IsEmpty(Entity record, string column) =>
        !record.Attributes.TryGetValue(column, out var value) || ArchiveValueCheck.ToWrite(value) == null;

    private async Task<HashSet<string>> ShownToEveryoneAsync(string table, CancellationToken cancellationToken)
    {
        try
        {
            await using var client = await pool.GetClientAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            var response = (RetrieveEntityResponse)await client.ExecuteAsync(
                new RetrieveEntityRequest { LogicalName = table, EntityFilters = EntityFilters.Attributes }, cancellationToken).ConfigureAwait(false);
            return response.EntityMetadata.Attributes
                .Where(column => column.IsSecured != true && column.IsValidForRead != false)
                .Select(column => column.LogicalName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The rows are read. Without this the file is as complete as one of an earlier version.
            logger?.LogWarning(ex, "Could not read the columns of {Entity}. Its empty columns are not marked in the export", table);
            return [];
        }
    }
}
