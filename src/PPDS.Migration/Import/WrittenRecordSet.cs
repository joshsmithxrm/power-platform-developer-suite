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

        /// <summary>
        /// Adds the records of one entity write that did not fail. A failure is attributed to a record
        /// only by its record ID: an error's index is relative to the batch it came from, not to
        /// <paramref name="sent"/>. When the result reports more failures than errors naming a record
        /// that was sent, or fewer successes than records not attributed a failure, no record of that
        /// write is added: which ones were written is not known, so lookups to them are treated as
        /// unresolved, and the records not reported failed are remembered as unknown.
        /// </summary>
        public void MarkWritten(string entityName, IReadOnlyList<Entity> sent, BulkOperationResult result)
        {
            var sentIds = new HashSet<Guid>();
            foreach (var record in sent)
            {
                sentIds.Add(record.Id);
            }

            // Count errors, not records: an error is attributed when it names a record that was sent,
            // so a record listed twice that fails twice is two attributed failures, and a record listed
            // twice that fails once cannot cover a failure that names no record.
            var failedIds = new HashSet<Guid>();
            var attributedFailures = 0;
            foreach (var error in result.Errors)
            {
                if (error.RecordId is { } id && id != Guid.Empty && sentIds.Contains(id))
                {
                    failedIds.Add(id);
                    attributedFailures++;
                }
            }

            var key = entityName.ToLowerInvariant();
            if (result.FailureCount > attributedFailures
                || result.SuccessCount < sent.Count - Math.Min(attributedFailures, result.FailureCount))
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
            _written.ContainsKey((entityName.ToLowerInvariant(), id));

        /// <summary>
        /// True when the record was sent in a write whose failures could not be attributed, and was not
        /// itself reported failed: it may or may not have been written.
        /// </summary>
        public bool IsUnknown(string entityName, Guid id) =>
            _unknown.ContainsKey((entityName.ToLowerInvariant(), id));
    }
}
