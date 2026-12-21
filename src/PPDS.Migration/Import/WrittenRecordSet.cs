using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.Xrm.Sdk;
using PPDS.Dataverse.BulkOperations;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// The records the entity phase of this import wrote to the target. A deferred lookup is
    /// resolved only when the record it references is in this set; a record that a filter skipped
    /// or whose write failed is not.
    /// </summary>
    internal sealed class WrittenRecordSet
    {
        private readonly ConcurrentDictionary<(string Entity, Guid Id), byte> _written = new();
        private readonly ConcurrentDictionary<(string Entity, Guid Id), byte> _unknown = new();

        // An excluded occurrence and a submitted sibling can share the same ID. Later phases
        // cannot tell which occurrence owns a lookup, file or association. True means the exclusion
        // collided with another occurrence. An isolated exclusion can still be an external target.
        private readonly ConcurrentDictionary<(string Entity, Guid Id), bool> _excluded = new();

        internal void Exclude(string entityName, Guid id)
        {
            if (id == Guid.Empty) return;
            var key = (entityName.ToLowerInvariant(), id);
            _excluded.AddOrUpdate(key, _written.ContainsKey(key) || _unknown.ContainsKey(key), static (_, _) => true);
        }

        internal bool IsExcluded(string entityName, Guid id) =>
            _excluded.ContainsKey((entityName.ToLowerInvariant(), id));

        internal bool HasExcludedSibling(string entityName, Guid id) =>
            _excluded.TryGetValue((entityName.ToLowerInvariant(), id), out var collision) && collision;

        /// <summary>
        /// Adds the records of one entity write that did not fail. A failure is attributed to a record
        /// only by an error whose record ID names a record that was sent: an error's index is relative
        /// to the batch it came from, not to <paramref name="sent"/>. The outcome is known only when all
        /// three hold:
        /// <list type="number">
        /// <item><description><c>FailureCount</c> is at most the number of attributed errors, so no
        /// failure is left that could belong to any record.</description></item>
        /// <item><description><c>SuccessCount + FailureCount</c> is at least the number of records sent,
        /// so every send has an outcome (checked as <c>SuccessCount</c> at least the records sent minus the
        /// smaller of the attributed errors and <c>FailureCount</c>, which is the same once 1 holds).</description></item>
        /// <item><description><c>SuccessCount</c> is at least the sum, over each distinct record sent, of
        /// the times it was sent minus the failures attributed to it (never below zero), so a failure
        /// attributed more than once cannot stand in for another record's missing success.</description></item>
        /// </list>
        /// Otherwise no record of that write is added: which ones were written is not known, so lookups
        /// to them are treated as unresolved, and the records not reported failed are remembered as
        /// unknown.
        /// </summary>
        public void MarkWritten(string entityName, IReadOnlyList<Entity> sent, BulkOperationResult result)
        {
            var key = entityName.ToLowerInvariant();
            var sentIds = new HashSet<Guid>();
            foreach (var record in sent)
            {
                if (sentIds.Add(record.Id))
                    _excluded.TryUpdate((key, record.Id), true, false);
            }

            // Count errors, not records: an error is attributed when it names a record that was sent,
            // so a record listed twice that fails twice is two attributed failures, and a record listed
            // twice that fails once cannot cover a failure that names no record.
            var failedIds = new HashSet<Guid>();
            var failuresById = new Dictionary<Guid, int>();
            var attributedFailures = 0;
            foreach (var error in result.Errors)
            {
                if (error.RecordId is { } id && id != Guid.Empty && sentIds.Contains(id))
                {
                    // An explicitly unconfirmed row is excluded from successes and remains unknown.
                    if (error.IsUnconfirmed) _unknown[(key, id)] = 0;
                    failedIds.Add(id);
                    failuresById[id] = failuresById.TryGetValue(id, out var n) ? n + 1 : 1;
                    attributedFailures++;
                }
            }

            // Successes owed: for each distinct record, the times it was sent minus the failures
            // attributed to it, never below zero.
            var sendsById = new Dictionary<Guid, int>();
            foreach (var record in sent)
            {
                sendsById[record.Id] = sendsById.TryGetValue(record.Id, out var n) ? n + 1 : 1;
            }

            var successesOwed = 0;
            foreach (var (id, sends) in sendsById)
            {
                failuresById.TryGetValue(id, out var failures);
                successesOwed += Math.Max(0, sends - failures);
            }

            if (result.FailureCount > attributedFailures
                || result.SuccessCount < sent.Count - Math.Min(attributedFailures, result.FailureCount)
                || result.SuccessCount < successesOwed)
            {
                foreach (var record in sent)
                {
                    if (record.Id != Guid.Empty && !failedIds.Contains(record.Id))
                    {
                        _unknown[(key, record.Id)] = 0;
                    }
                }

                return;
            }

            foreach (var record in sent)
            {
                if (record.Id != Guid.Empty && !failedIds.Contains(record.Id))
                {
                    _written[(key, record.Id)] = 0;
                }
            }
        }

        public bool Contains(string entityName, Guid id) =>
            _written.ContainsKey((entityName.ToLowerInvariant(), id)) && !IsExcluded(entityName, id);

        /// <summary>
        /// True when the record was sent in a write whose failures could not be attributed, and was not
        /// itself reported failed: it may or may not have been written.
        /// </summary>
        public bool IsUnknown(string entityName, Guid id) =>
            _unknown.ContainsKey((entityName.ToLowerInvariant(), id));
    }
}
