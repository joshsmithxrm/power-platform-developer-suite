using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import;

/// <summary>
/// By table, the written records that were sent without a value for a column that Dataverse fills in a new record
/// (<see cref="ColumnDefaults"/>). That is a record whose empty columns the file does not mark, see <see cref="EmptyOnCreate"/>.
/// Filled by parallel workers, and reported once, after the writes.
/// </summary>
internal sealed class CreateDefaultTally
{
    private readonly ConcurrentDictionary<string, (int Missing, int Written, IReadOnlyList<string> Columns)> _tables =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<(string Table, Guid Id), byte> _existing = new();

    /// <summary>Notes a record that was in the target before the import, so nothing is filled in it.</summary>
    internal void AddExisting(string table, Guid id) => _existing.TryAdd((table.ToLowerInvariant(), id), 0);

    /// <summary>Adds written records of a table. The rows of a table in a cycle can come in several parts.</summary>
    internal void Add(string table, IEnumerable<string> filledColumns, IEnumerable<Entity> written)
    {
        var records = written.ToArray();
        var (missing, columns) = ColumnDefaults.Missing(filledColumns,
            records.Where(record => !_existing.ContainsKey((table.ToLowerInvariant(), record.Id))).ToArray());
        _tables.AddOrUpdate(table, (missing, records.Length, columns), (_, sum) =>
            (sum.Missing + missing, sum.Written + records.Length,
                sum.Columns.Union(columns, StringComparer.OrdinalIgnoreCase).ToArray()));
    }

    /// <summary>One warning per table, unless Dataverse said that it created none of the table's records.</summary>
    internal IEnumerable<ImportWarning> Warnings(IReadOnlyCollection<EntityImportResult> results) =>
        from table in _tables
        where table.Value.Missing > 0 && !AllExisted(results.Where(r => r.EntityLogicalName.Equals(table.Key, StringComparison.OrdinalIgnoreCase)))
        orderby table.Key
        select new ImportWarning
        {
            Code = ImportWarningCodes.DefaultOnCreate,
            Entity = table.Key,
            Message = $"{table.Value.Missing:N0} of {table.Value.Written:N0} written record(s) {ColumnDefaults.Describe(table.Value.Columns)}",
            Impact = $"Up to {table.Value.Missing:N0} of {table.Value.Written:N0} record(s) have a value that the source does not have"
        };

    // Without counts, or with counts that do not cover every written record, some records may be new.
    private static bool AllExisted(IEnumerable<EntityImportResult> results)
    {
        var parts = results.ToArray();
        return parts.Length > 0 && parts.All(r => r.CreatedCount == 0 && r.UpdatedCount == r.SuccessCount);
    }
}
