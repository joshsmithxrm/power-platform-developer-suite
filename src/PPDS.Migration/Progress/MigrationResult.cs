using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using PPDS.Migration.Import;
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

        // Source totals include filtered rows, and SuccessCount also includes later phases.
        internal int? RecordsImported { get; set; }

        /// <summary>
        /// Gets or sets the total records processed.
        /// </summary>
        public int RecordsProcessed { get; set; }

        /// <summary>
        /// Gets or sets the count of successful operations.
        /// </summary>
        public int SuccessCount { get; set; }

        /// <summary>
        /// Gets or sets the count of failed operations. One record can have more than one. See
        /// <see cref="EntityFailureCount"/> and <see cref="RecordsIncomplete"/> for the number of records.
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
        /// Gets or sets the number of M2M links that were refused. One refused request can carry several.
        /// Only populated for import operations; null otherwise.
        /// </summary>
        public int? RelationshipsFailed { get; set; }

        /// <summary>All withheld links, including expected skips for filtered sources and skipped source tables.</summary>
        public int? RelationshipsSkipped { get; set; }

        /// <summary>Rows excluded by a record filter rather than by per-table skip.</summary>
        public int? FilteredRecordCount { get; set; }

        /// <summary>Rejected entity rows excluding later phases.</summary>
        public int? EntityFailureCount { get; set; }

        /// <summary>
        /// Records that were written and then missed a deferred lookup, file upload, state or status change or duplicate
        /// rule publication. Each is counted once, and also in the imported records.
        /// Only populated for import operations; null otherwise.
        /// </summary>
        public int? RecordsIncomplete { get; set; }

        /// <summary>
        /// Tables that were read from the data file with no records. Only populated for import operations.
        /// </summary>
        public IReadOnlyList<string> EmptyTables { get; set; } = Array.Empty<string>();

        /// <summary>
        /// Tables marked <c>importMode="skip"</c>, with or without records. Only populated for import operations.
        /// </summary>
        public IReadOnlyList<string> SkippedTables { get; set; } = Array.Empty<string>();

        /// <summary>
        /// Gets or sets the number of records that failed because a deferred lookup could not be resolved.
        /// They are included in <see cref="FailureCount"/>; their entity-phase write is not undone.
        /// Only populated for import operations; null otherwise.
        /// </summary>
        public int? UnresolvedLookupFailures { get; set; }

        /// <summary>
        /// Gets or sets the number of record writes known not to have run.
        /// </summary>
        public int? NotAttemptedCount { get; set; }

        /// <summary>Number of deferred updates known not to have run.</summary>
        public int? DeferredUpdatesNotAttempted { get; set; }

        /// <summary>Number of primary writes awaiting confirmation in the target.</summary>
        public int? RecordsUnconfirmed { get; set; }

        /// <summary>Number of deferred writes awaiting confirmation in the target.</summary>
        public int? DeferredUpdatesUnconfirmed { get; set; }

        internal int UnconfirmedCount => Math.Max(
            RecordsUnconfirmed.GetValueOrDefault() + DeferredUpdatesUnconfirmed.GetValueOrDefault(),
            Errors?.Count(error => error.IsUnconfirmed) ?? 0);

        /// <summary>
        /// Gets or sets the number of unresolved lookups left unset instead of failing the record.
        /// Only populated for import operations; null otherwise.
        /// </summary>
        public int? UnresolvedLookupsSkipped { get; set; }

        /// <summary>
        /// Gets or sets the number of source records in tables marked <c>importMode="skip"</c>:
        /// read from the data file and counted in <see cref="SourceRecordCount"/>, but never written.
        /// Only populated for import operations when such a table has records; null otherwise.
        /// </summary>
        public int? SkippedRecordCount { get; set; }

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
        /// <summary>True if the write outcome must be verified in the target before retrying.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsUnconfirmed { get; init; }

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
        /// Gets or sets fields in the failed batch whose reference IDs match IDs in the fault.
        /// A match alone does not establish why a write failed.
        /// </summary>
        public IReadOnlyList<BatchFailureDiagnostic>? Diagnostics { get; set; }

        /// <summary>
        /// Gets or sets the batch that Dataverse refused as a whole with this one error; null when the error is about this
        /// record alone.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public RefusedBatch? RefusedBatch { get; set; }

        /// <summary>
        /// The error pattern the importer assigned to this error. When set, error reports use it instead
        /// of classifying the message text.
        /// </summary>
        internal string? Pattern { get; set; }

        /// <summary>The effective write operation, when known.</summary>
        internal string? Operation { get; set; }

        /// <summary>
        /// A client release failure during primary or deferred writes is a run-level diagnostic.
        /// Keep the error in the report stream without treating it as a failed record.
        /// Internal and never serialized.
        /// </summary>
        [JsonIgnore]
        internal bool CleanupDiagnostic { get; set; }

        // The strict lookup stop follows the affected rows. Neither this line nor client cleanup
        // can turn a confirmed write into a row rejection or a retry candidate.
        internal bool IsRunDiagnostic => CleanupDiagnostic || this is
        {
            Phase: MigrationPhase.Importing, Pattern: UnresolvedLookupException.ErrorPattern,
            RecordId: null, RecordIndex: null
        };

        internal bool IsRecordFailure => !IsUnconfirmed && !IsRunDiagnostic &&
            Phase != MigrationPhase.ProcessingRelationships;

        // The record itself was written. A step that runs after all records are written failed for it.
        internal bool IsLaterStepFailure => IsRecordFailure && Phase is MigrationPhase.ProcessingDeferredFields
            or MigrationPhase.ProcessingStateTransitions or MigrationPhase.ProcessingFiles;
    }

    /// <summary>
    /// Counts the records behind a list of errors. One record can have several errors, and a record that was written
    /// and then missed a later step is incomplete, not failed.
    /// </summary>
    internal sealed class FailedRecordCount
    {
        private readonly HashSet<(string Table, Guid Id)> _incomplete = new();
        private int _incompleteWithoutId;

        /// <summary>Rejected writes. Each error is one source row, even if two rows share an id.</summary>
        internal int Failed { get; private set; }

        /// <summary>Records that were written and then missed at least one later step.</summary>
        internal int Incomplete => _incomplete.Count + _incompleteWithoutId;

        internal void Add(MigrationError error)
        {
            if (!error.IsRecordFailure)
                return;
            if (!error.IsLaterStepFailure)
                Failed++;
            else if (error.RecordId is { } id)
                _incomplete.Add(((error.EntityLogicalName ?? string.Empty).ToLowerInvariant(), id));
            // A post-import handler that failed for a whole table names no record, so it says nothing about how many.
            else if (error.Phase != MigrationPhase.ProcessingStateTransitions)
                _incompleteWithoutId++;
        }

        internal static FailedRecordCount Of(IEnumerable<MigrationError> errors)
        {
            var count = new FailedRecordCount();
            foreach (var error in errors)
                count.Add(error);
            return count;
        }
    }
}
