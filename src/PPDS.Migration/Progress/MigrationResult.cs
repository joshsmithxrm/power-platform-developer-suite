using System;
using System.Collections.Generic;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Pooling;

namespace PPDS.Migration.Progress
{
    /// <summary>
    /// Result of a migration operation.
    /// </summary>
    public class MigrationResult
    {
        /// <summary>
        /// Gets or sets whether the operation was successful.
        /// </summary>
        public bool Success { get; set; }

        /// <summary>
        /// Gets or sets the number of records in the source data file.
        /// </summary>
        public int? SourceRecordCount { get; set; }

        /// <summary>
        /// Gets or sets the total records processed.
        /// </summary>
        public int RecordsProcessed { get; set; }

        /// <summary>
        /// Gets or sets the count of successful operations.
        /// </summary>
        public int SuccessCount { get; set; }

        /// <summary>
        /// Gets or sets the number of entity records confirmed as written, without deferred updates and M2M
        /// relationships. Null when the producer does not set it.
        /// </summary>
        internal int? EntityRecordsImported { get; set; }

        /// <summary>
        /// Gets or sets the count of failed operations.
        /// </summary>
        public int FailureCount { get; set; }

        /// <summary>
        /// Gets or sets the operation duration.
        /// </summary>
        public TimeSpan Duration { get; set; }

        /// <summary>
        /// Gets or sets the errors encountered.
        /// </summary>
        public IReadOnlyList<MigrationError> Errors { get; set; } = Array.Empty<MigrationError>();

        /// <summary>
        /// Gets or sets the number of records created during upsert operations.
        /// Only populated for upsert mode; null for create/update modes.
        /// </summary>
        public int? CreatedCount { get; set; }

        /// <summary>
        /// Gets or sets the number of records updated during upsert operations.
        /// Only populated for upsert mode; null for create/update modes.
        /// </summary>
        public int? UpdatedCount { get; set; }

        /// <summary>
        /// Gets or sets the number of M2M (many-to-many) relationship records processed.
        /// Only populated for import operations; null otherwise.
        /// </summary>
        public int? M2MCount { get; set; }

        /// <summary>
        /// Gets or sets the number of M2M relationship failures.
        /// Only populated for import operations; null otherwise.
        /// </summary>
        public int? RelationshipsFailed { get; set; }

        /// <summary>
        /// Gets or sets the number of records that failed because a deferred lookup could not be resolved.
        /// They are included in <see cref="FailureCount"/>; their entity-phase write is not undone.
        /// Only populated for import operations; null otherwise.
        /// </summary>
        public int? UnresolvedLookupFailures { get; set; }

        /// <summary>
        /// Gets or sets the number of record writes that got no answer from Dataverse (for example a batch that timed
        /// out): they may or may not have been written, and are counted neither in <see cref="SuccessCount"/> nor in
        /// <see cref="FailureCount"/>; <see cref="RecordsProcessed"/> includes them, and the operation is not successful.
        /// Only populated for import operations when above zero; null otherwise.
        /// </summary>
        public int? NotAttemptedCount { get; set; }

        /// <summary>
        /// Gets or sets the number of deferred-lookup updates that got no answer from Dataverse: they may or may not
        /// have been applied. Counted like <see cref="NotAttemptedCount"/>. Only populated for import operations when
        /// above zero; null otherwise.
        /// </summary>
        public int? DeferredUpdatesNotAttempted { get; set; }

        /// <summary>
        /// Gets or sets the number of unresolved lookups left unset instead of failing the record.
        /// Only populated for import operations; null otherwise.
        /// </summary>
        public int? UnresolvedLookupsSkipped { get; set; }

        /// <summary>
        /// Gets or sets the connection pool statistics at the end of the operation.
        /// </summary>
        public PoolStatistics? PoolStatistics { get; set; }

        /// <summary>
        /// Gets the average records per second.
        /// </summary>
        public double RecordsPerSecond => Duration.TotalSeconds > 0
            ? RecordsProcessed / Duration.TotalSeconds
            : 0;
    }

    /// <summary>
    /// Error information from a migration operation.
    /// Contains RecordId (GUID) for correlation but no record data to avoid PII exposure.
    /// </summary>
    public class MigrationError
    {
        /// <summary>
        /// Gets or sets the phase where the error occurred.
        /// </summary>
        public MigrationPhase Phase { get; set; }

        /// <summary>
        /// Gets or sets the entity logical name.
        /// </summary>
        public string? EntityLogicalName { get; set; }

        /// <summary>
        /// Gets or sets the record index: the zero-based position of the record among the records
        /// of its entity sent for import (after record filters), across all batches.
        /// </summary>
        public int? RecordIndex { get; set; }

        /// <summary>
        /// Gets or sets the record ID (GUID).
        /// This is a unique identifier, not PII.
        /// </summary>
        public Guid? RecordId { get; set; }

        /// <summary>
        /// Gets or sets the Dataverse error code.
        /// </summary>
        public int? ErrorCode { get; set; }

        /// <summary>
        /// Gets or sets a safe error message (no PII).
        /// </summary>
        public string Message { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the timestamp when the error occurred.
        /// </summary>
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// Gets or sets diagnostics identifying which record(s) caused the batch failure.
        /// </summary>
        /// <remarks>
        /// Populated when a batch fails with a "Does Not Exist" error. Contains details
        /// about which record contains the problematic reference and the pattern detected.
        /// </remarks>
        public IReadOnlyList<BatchFailureDiagnostic>? Diagnostics { get; set; }

        /// <summary>
        /// The error pattern the importer assigned to this error. When set, error reports use it instead
        /// of classifying the message text.
        /// </summary>
        internal string? Pattern { get; set; }
    }
}
