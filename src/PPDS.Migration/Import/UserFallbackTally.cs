using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import;

/// <summary>
/// The records sent without a user who is not in the user mapping
/// (<see cref="Models.UserMappingCollection.UseCurrentUserAsDefault"/>). Dataverse gives a new record without an owner
/// to the importing user, and any other user column of it stays empty unless Dataverse fills it. An existing record keeps what it has.
/// Filled by parallel workers, and reported once, after the writes.
/// </summary>
internal sealed class UserFallbackTally
{
    // Columns is null for an owner.
    private readonly record struct Entry(Guid Record, IReadOnlyList<string>? Columns);

    private readonly ConcurrentDictionary<string, ConcurrentQueue<Entry>> _tables = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A record sent without its owner.</summary>
    internal void AddOwner(string table, Guid record) => Add(table, new Entry(record, null));

    /// <summary>A record sent without these user columns.</summary>
    internal void AddOther(string table, Guid record, IReadOnlyList<string> columns) =>
        Add(table, new Entry(record, columns));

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
                    Message = $"{owners} came with an owner who is not in the user mapping. {Outcome(owners, result, succeeded, OwnerTexts)}",
                    Impact = $"{owners} without the source owner"
                };
            }

            var others = entries.Where(e => e.Columns != null).ToArray();
            var leftOut = Count(table, others, written, succeeded);
            if (leftOut.Number > 0)
            {
                var columns = others.SelectMany(e => e.Columns!).Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(column => column, StringComparer.Ordinal);
                yield return new ImportWarning
                {
                    Code = ImportWarningCodes.UserMappingFallback,
                    Entity = table,
                    Message = $"{leftOut} came with a user who is not in the user mapping, in {string.Join(", ", columns)}. " +
                              $"No value was sent there. {Outcome(leftOut, result, succeeded, ColumnTexts)}",
                    Impact = $"{leftOut} without the source user"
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
                confirmed += rows;
            else if (written.IsUnknown(table, record.Key) || !written.WasAttempted(table, record.Key))
                unknown += rows;
        }

        var possible = Math.Max(confirmed, Math.Min(confirmed + unknown, succeeded));
        return new Tally(possible, possible == confirmed);
    }

    private readonly record struct Texts(string AllNew, string AllExisting, string New, string Existing);

    private static readonly Texts OwnerTexts = new(
        "All are new and belong to the importing user.", "All existed already and kept their owner.",
        "belong to the importing user", "kept their owner");

    private static readonly Texts ColumnTexts = new(
        "All are new, and Dataverse may have filled in a user.", "All existed already and kept their value.",
        "may have a user that Dataverse filled in", "kept their value");

    // The target says how many rows of a table it created, not which ones.
    private static string Outcome(Tally left, EntityImportResult[] results, int succeeded, Texts texts)
    {
        if (left.Exact && results.All(r => r.CreatedCount.HasValue && r.UpdatedCount.HasValue))
        {
            var created = results.Sum(r => r.CreatedCount!.Value);
            var updated = results.Sum(r => r.UpdatedCount!.Value);
            if (created == succeeded && updated == 0)
                return texts.AllNew;
            if (updated == succeeded && created == 0)
                return texts.AllExisting;
            if (left.Number == succeeded && created + updated == succeeded)
                return $"{created:N0} new record(s) {texts.New}, and {updated:N0} existing record(s) {texts.Existing}.";
        }

        return $"New records {texts.New}, and existing records {texts.Existing}.";
    }
}
