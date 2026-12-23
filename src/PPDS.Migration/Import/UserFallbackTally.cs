using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import;

/// <summary>
/// The records with a user who is not in the user mapping, for which the importing user stands in
/// (<see cref="Models.UserMappingCollection.UseCurrentUserAsDefault"/>). An owner is left out of the write, so that
/// Dataverse gives a new record to the importing user and an existing record keeps its owner. Any other user
/// column is sent with the importing user. Filled by parallel workers, and reported once, after the writes.
/// </summary>
internal sealed class UserFallbackTally
{
    // Columns is null for an owner. Unconfirmed is null for a value in the first write, whose outcome is known elsewhere.
    private readonly record struct Entry(Guid Record, IReadOnlyList<string>? Columns, bool? Unconfirmed);

    private readonly ConcurrentDictionary<string, ConcurrentQueue<Entry>> _tables = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A record sent without its owner.</summary>
    internal void AddOwner(string table, Guid record) => Add(table, new Entry(record, null, null));

    /// <summary>A record sent with the importing user in these columns.</summary>
    internal void AddOther(string table, Guid record, IReadOnlyList<string> columns) =>
        Add(table, new Entry(record, columns, null));

    /// <summary>A deferred update, not rejected, that sent the importing user in these columns.</summary>
    internal void AddDeferred(string table, Guid record, IReadOnlyList<string> columns, bool unconfirmed) =>
        Add(table, new Entry(record, columns, unconfirmed));

    private void Add(string table, Entry entry) => _tables.GetOrAdd(table, _ => new()).Enqueue(entry);

    /// <summary>At most two warnings per table, one for owners and one for other columns, without ids.</summary>
    internal IEnumerable<ImportWarning> Warnings(WrittenRecordSet written, IReadOnlyCollection<EntityImportResult> results)
    {
        foreach (var (table, entries) in _tables.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var result = results.Where(r => r.EntityLogicalName.Equals(table, StringComparison.OrdinalIgnoreCase)).ToArray();
            var succeeded = result.Sum(r => r.SuccessCount);

            var owners = Count(table, entries.Where(e => e.Columns == null), written, succeeded);
            if (owners.Number > 0)
            {
                yield return new ImportWarning
                {
                    Code = ImportWarningCodes.UserMappingFallback,
                    Entity = table,
                    Message = $"{owners} came with an owner who is not in the user mapping. {OwnerOutcome(owners, result, succeeded)}",
                    Impact = $"{owners} without the source owner"
                };
            }

            var others = entries.Where(e => e.Columns != null).ToArray();
            var changed = Count(table, others, written, succeeded);
            if (changed.Number > 0)
            {
                var columns = others.SelectMany(e => e.Columns!).Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(column => column, StringComparer.Ordinal);
                yield return new ImportWarning
                {
                    Code = ImportWarningCodes.UserMappingFallback,
                    Entity = table,
                    Message = $"{changed} came with a user who is not in the user mapping, in {string.Join(", ", columns)}. " +
                              "The importing user was written there instead.",
                    Impact = $"{changed} with the importing user in place of the source user"
                };
            }
        }
    }

    private readonly record struct Tally(int Number, bool Exact)
    {
        public override string ToString() => $"{(Exact ? "" : "Up to ")}{Number:N0} record(s)";
    }

    // Only a confirmed write counts. A write that stopped half-way says how many rows it wrote, but not which.
    private static Tally Count(string table, IEnumerable<Entry> entries, WrittenRecordSet written, int succeeded)
    {
        var confirmed = 0;
        var unknown = 0;
        foreach (var record in entries.GroupBy(e => e.Record))
        {
            // Rows without an id cannot be told apart.
            var rows = record.Key == Guid.Empty ? record.Count() : 1;
            if (written.Contains(table, record.Key))
            {
                if (record.Any(e => e.Unconfirmed != true)) confirmed += rows;
                else unknown += rows;
            }
            else if (written.IsUnknown(table, record.Key) || !written.WasAttempted(table, record.Key))
                unknown += rows;
        }

        var possible = Math.Max(confirmed, Math.Min(confirmed + unknown, succeeded));
        return new Tally(possible, possible == confirmed);
    }

    // The target says how many rows of a table it created, not which ones.
    private static string OwnerOutcome(Tally owners, EntityImportResult[] results, int succeeded)
    {
        if (owners.Exact && results.All(r => r.CreatedCount.HasValue && r.UpdatedCount.HasValue))
        {
            var created = results.Sum(r => r.CreatedCount!.Value);
            var updated = results.Sum(r => r.UpdatedCount!.Value);
            if (created == succeeded && updated == 0)
                return "All are new and belong to the importing user.";
            if (updated == succeeded && created == 0)
                return "All existed already and kept their owner.";
            if (owners.Number == succeeded && created + updated == succeeded)
                return $"{created:N0} new record(s) belong to the importing user, and {updated:N0} existing record(s) kept their owner.";
        }

        return "New records belong to the importing user, and existing records kept their owner.";
    }
}
