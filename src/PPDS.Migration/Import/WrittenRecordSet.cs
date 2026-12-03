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

        /// <summary>
        /// Adds the records of one entity write that did not fail. A failure is attributed to a record
        /// only by its record ID: an error's index is relative to the batch it came from, not to
        /// <paramref name="sent"/>. When the result reports more failures than it attributes, or fewer
        /// successes than records not reported failed, no record of that write is added: which ones
        /// were written is not known, so lookups to them are treated as unresolved.
        /// </summary>
        public void MarkWritten(string entityName, IReadOnlyList<Entity> sent, BulkOperationResult result)
        {
            var failedIds = new HashSet<Guid>();
            foreach (var error in result.Errors)
            {
                if (error.RecordId is { } id && id != Guid.Empty)
                {
                    failedIds.Add(id);
                }
            }

            // Count positions, not distinct IDs, so a record that appears twice in the data and
            // fails twice is still attributed.
            var failedPositions = 0;
            foreach (var record in sent)
            {
                if (failedIds.Contains(record.Id))
                {
                    failedPositions++;
                }
            }

            if (result.FailureCount > failedPositions || result.SuccessCount < sent.Count - failedPositions)
            {
                return;
            }

            var key = entityName.ToLowerInvariant();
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
    }
}
