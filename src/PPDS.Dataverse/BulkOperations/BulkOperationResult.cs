using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace PPDS.Dataverse.BulkOperations
{
    /// <summary>
    /// Result of a bulk operation.
    /// </summary>
    public record BulkOperationResult
    {
        /// <summary>
        /// Gets the number of successful operations.
        /// </summary>
        public int SuccessCount { get; init; }

        /// <summary>
        /// Gets the number of unsuccessful operations, including writes marked unconfirmed in Errors.
        /// </summary>
        public int FailureCount { get; init; }

        /// <summary>
        /// Gets the number of records known not to have run: the tail of a standard delete batch stopped at the first
        /// fault, and, with <see cref="BulkOperationOptions.ContinueOnError"/> off, the batches not sent after a failed one,
        /// and the batches not sent before the caller cancelled.
        /// A request that timed out is not counted here, because Dataverse may have applied it. Dispatched writes without confirmation
        /// are included in <see cref="FailureCount"/> and marked <see cref="BulkOperationError.IsUnconfirmed"/>.
        /// </summary>
        public int NotAttemptedCount { get; init; }

        /// <summary>
        /// Gets whether caller cancellation cut the run short. The other counts then say what was done until then, also when
        /// batches were sent in parallel. A cancellation before the first batch throws, because nothing was sent. An SDK timeout alone is not
        /// caller cancellation. Completed results remain valid when cancellation arrives later.
        /// </summary>
        public bool WasCancelled { get; init; }

        /// <summary>
        /// Gets the errors that occurred during the operation.
        /// </summary>
        public IReadOnlyList<BulkOperationError> Errors { get; init; } = Array.Empty<BulkOperationError>();

        /// <summary>
        /// Gets the duration of the operation.
        /// </summary>
        public TimeSpan Duration { get; init; }

        /// <summary>
        /// Gets a value indicating whether all operations succeeded: none failed and none were left unexecuted
        /// (<see cref="NotAttemptedCount"/>).
        /// </summary>
        public bool IsSuccess => FailureCount == 0 && NotAttemptedCount == 0;

        /// <summary>
        /// Gets the total number of operations attempted, including unconfirmed writes.
        /// </summary>
        public int TotalCount => SuccessCount + FailureCount;

        /// <summary>
        /// Gets the IDs of successfully created records from CreateMultiple operations.
        /// Only populated for create operations; null for update/upsert/delete.
        /// </summary>
        public IReadOnlyList<Guid>? CreatedIds { get; init; }

        /// <summary>
        /// Gets the number of records that were created during an UpsertMultiple operation.
        /// Only populated for upsert operations; null for create/update/delete.
        /// </summary>
        public int? CreatedCount { get; init; }

        /// <summary>
        /// Gets the number of records that were updated during an UpsertMultiple operation.
        /// Only populated for upsert operations; null for create/update/delete.
        /// </summary>
        public int? UpdatedCount { get; init; }
    }

    /// <summary>
    /// Error details for a failed record in a bulk operation.
    /// </summary>
    public class BulkOperationError
    {
        /// <summary>
        /// Gets whether a dispatched write lacked a confirmed response. Verify the target before retrying.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsUnconfirmed { get; init; }

        /// <summary>
        /// Gets the zero-based index of the record in the input collection passed to the bulk operation,
        /// counted across all batches (not the record's position within its own batch).
        /// </summary>
        public int Index { get; init; }

        /// <summary>
        /// Gets the record ID, if available.
        /// </summary>
        public Guid? RecordId { get; init; }

        /// <summary>
        /// Occurrences of each known target ID in one failed standard-table UpdateMultiple request.
        /// Shared by its row errors. These IDs identify request membership only.
        /// </summary>
        [JsonIgnore]
        public IReadOnlyDictionary<Guid, int>? SharedUpdateTargetCounts { get; init; }

        /// <summary>
        /// Gets the error code.
        /// </summary>
        public int ErrorCode { get; init; }

        /// <summary>
        /// Gets the error message.
        /// </summary>
        public string Message { get; init; } = string.Empty;

        /// <summary>
        /// Gets the field name that caused the error, if identifiable from the error message.
        /// Useful for debugging lookup failures and required field errors.
        /// </summary>
        public string? FieldName { get; init; }

        /// <summary>
        /// Gets a description of the field value that caused the error (sanitized for logging).
        /// For EntityReference: "{LogicalName}:{Id}". For other types: type name only.
        /// Does not contain actual data values to avoid PII in logs.
        /// </summary>
        public string? FieldValueDescription { get; init; }

        /// <summary>
        /// Gets diagnostics identifying which record(s) caused the batch failure.
        /// </summary>
        /// <remarks>
        /// Populated when a batch fails with a "Does Not Exist" error. Contains details
        /// about which record contains the problematic reference and the pattern detected.
        /// </remarks>
        public IReadOnlyList<BatchFailureDiagnostic>? Diagnostics { get; init; }

        /// <summary>
        /// Gets the batch that Dataverse refused as a whole with this one error; null when the error is about this record alone.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RefusedBatch? RefusedBatch { get; init; }
    }
}
