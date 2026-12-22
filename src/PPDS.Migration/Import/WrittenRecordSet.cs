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
        private readonly ConcurrentDictionary<(string Entity, Guid Id), byte> _filtered = new();

        // True if any occurrence had an unknown outcome. A known rejection never clears that evidence.
        private readonly ConcurrentDictionary<(string Entity, Guid Id), bool> _unconfirmedAttempts = new();

        internal void MarkUnconfirmed(string entityName, Guid id) =>
            _unconfirmedAttempts.TryAdd((entityName.ToLowerInvariant(), id), false);

        private readonly ConcurrentDictionary<(string Entity, Guid Id), byte> _notStarted = new();

        /// <summary>Marks a row of a table that was never started, because the import stopped before it.</summary>
        internal void MarkNotStarted(string entityName, Guid id)
        {
            MarkUnconfirmed(entityName, id);
            _notStarted.TryAdd((entityName.ToLowerInvariant(), id), 0);
        }

        internal bool IsNotStarted(string entityName, Guid id) =>
            _notStarted.ContainsKey((entityName.ToLowerInvariant(), id));

        internal bool HasUnconfirmedAttempt(string entityName, Guid id) =>
            _unconfirmedAttempts.ContainsKey((entityName.ToLowerInvariant(), id));

        internal bool HasConfirmedOccurrence(string entityName, Guid id) =>
            _written.ContainsKey((entityName.ToLowerInvariant(), id));

        internal bool WasAttempted(string entityName, Guid id) =>
            HasUnconfirmedAttempt(entityName, id) || HasConfirmedOccurrence(entityName, id);

        internal void MarkFiltered(string entityName, Guid id)
        {
            if (id != Guid.Empty)
                _filtered.TryAdd((entityName.ToLowerInvariant(), id), 0);
        }

        internal bool IsFiltered(string entityName, Guid id) =>
            _filtered.ContainsKey((entityName.ToLowerInvariant(), id));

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
        /// <returns>
        /// False when a row that no error names may or may not have been written. True when every row is accounted for as
        /// written, rejected or never run, even if which rows never ran is not known.
        /// </returns>
        public bool MarkWritten(string entityName, IReadOnlyList<Entity> sent, BulkOperationResult result)
        {
            var key = entityName.ToLowerInvariant();
            var sentIds = new HashSet<Guid>();
            foreach (var record in sent)
                sentIds.Add(record.Id);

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
                    if (error.IsUnconfirmed)
                        _unconfirmedAttempts[(key, id)] = true;
                    else
                        MarkUnconfirmed(entityName, id);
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
                var accountedFor = result.NotAttemptedCount > 0 && result.FailureCount <= attributedFailures
                    && result.SuccessCount + result.NotAttemptedCount >= successesOwed
                    && result.SuccessCount + result.FailureCount + result.NotAttemptedCount >= sent.Count;
                // With no success, every other row never ran. Otherwise only their number is known.
                var noneWritten = accountedFor && result.SuccessCount == 0;
                foreach (var record in sent)
                {
                    if (record.Id == Guid.Empty || failedIds.Contains(record.Id))
                        continue;
                    if (noneWritten)
                        MarkUnconfirmed(entityName, record.Id);
                    else
                        _unconfirmedAttempts[(key, record.Id)] = true;
                }

                return accountedFor;
            }

            foreach (var record in sent)
            {
                if (record.Id != Guid.Empty && !failedIds.Contains(record.Id))
                {
                    _written[(key, record.Id)] = 0;
                }
            }

            return true;
        }

        public bool Contains(string entityName, Guid id) =>
            _written.ContainsKey((entityName.ToLowerInvariant(), id)) && !IsFiltered(entityName, id)
            && !HasUnconfirmedAttempt(entityName, id);

        /// <summary>
        /// True when the record was sent in a write whose failures could not be attributed, and was not
        /// itself reported failed: it may or may not have been written.
        /// </summary>
        public bool IsUnknown(string entityName, Guid id) =>
            _unconfirmedAttempts.TryGetValue((entityName.ToLowerInvariant(), id), out var unknown) && unknown;
    }
}
