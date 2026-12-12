using System;
using System.Collections.Generic;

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
        /// Gets the number of failed operations.
        /// </summary>
        public int FailureCount { get; init; }

        /// <summary>
        /// Gets the number of records for which no answer was received, counted neither as succeeded nor as failed.
        /// For a batch cancelled or timed out after it was sent, such a record's outcome is unknown: it may have been
        /// written.
        /// </summary>
        /// <remarks>
        /// Two cases give such records. With <see cref="BulkOperationOptions.ContinueOnError"/> off, Dataverse stops a
        /// batch at its first fault and does not run the requests after it, so they have no response and were not
        /// written. When a batch is cancelled before its answer arrives, or its request times out in a way that
        /// surfaces as a cancellation (<see cref="System.OperationCanceledException"/>, including
        /// <see cref="System.Threading.Tasks.TaskCanceledException"/>), none of its records has a response, and for a
        /// batch already sent their outcome is unknown. A timeout that surfaces as <see cref="System.TimeoutException"/>
        /// counts the whole batch as failed instead.
        /// For a result returned by <see cref="BulkOperationExecutor"/>, <see cref="SuccessCount"/> +
        /// <see cref="FailureCount"/> + <see cref="NotAttemptedCount"/> is the number of records passed to the operation.
        /// </remarks>
        public int NotAttemptedCount { get; init; }

        /// <summary>
        /// Gets a value indicating whether the operation's cancellation token stopped at least one batch before its
        /// answer arrived. The records of such batches are counted in <see cref="NotAttemptedCount"/>. False when every
        /// batch was answered before the cancellation, and when records went unanswered for another reason (a fault
        /// with <see cref="BulkOperationOptions.ContinueOnError"/> off, or a time-out that surfaces as a cancellation
        /// while the token is not cancelled).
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
        /// Gets a value indicating whether all operations succeeded: none failed and none went unanswered
        /// (<see cref="NotAttemptedCount"/>).
        /// </summary>
        public bool IsSuccess => FailureCount == 0 && NotAttemptedCount == 0;

        /// <summary>
        /// Gets the total number of operations attempted and answered (<see cref="SuccessCount"/> plus
        /// <see cref="FailureCount"/>); it does not include <see cref="NotAttemptedCount"/>.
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
        /// Gets the zero-based index of the record in the input collection passed to the bulk operation,
        /// counted across all batches (not the record's position within its own batch).
        /// </summary>
        public int Index { get; init; }

        /// <summary>
        /// Gets the record ID, if available.
        /// </summary>
        public Guid? RecordId { get; init; }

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
    }
}
