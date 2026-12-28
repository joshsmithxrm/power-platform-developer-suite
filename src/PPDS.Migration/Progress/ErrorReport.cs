using System;
using System.Collections.Generic;
using PPDS.Dataverse.BulkOperations;

namespace PPDS.Migration.Progress
{
    /// <summary>
    /// Comprehensive error report for import operations.
    /// </summary>
    internal class ImportErrorReport
    {
        /// <summary>
        /// Gets or sets the schema version of this report.
        /// Version history:
        /// - 1.0: Initial schema
        /// - 1.1: Added ExecutionContext for version/environment diagnostics
        /// </summary>
        public string Version { get; set; } = "1.1";

        /// <summary>
        /// Gets or sets the timestamp when this report was generated.
        /// </summary>
        public DateTime GeneratedAt { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// Gets or sets the source data file path.
        /// </summary>
        public string? SourceFile { get; set; }

        /// <summary>
        /// Gets or sets the target environment URL.
        /// </summary>
        public string? TargetEnvironment { get; set; }

        /// <summary>
        /// Gets or sets the execution context for diagnostic purposes.
        /// Added in schema version 1.1.
        /// </summary>
        public ImportExecutionContext? ExecutionContext { get; set; }

        /// <summary>
        /// Gets or sets the import summary statistics.
        /// </summary>
        public ImportErrorSummary Summary { get; set; } = new();

        /// <summary>
        /// Gets or sets the per-entity error summaries.
        /// </summary>
        public List<EntityErrorSummary> EntitiesSummary { get; set; } = new();

        /// <summary>
        /// Gets or sets all detailed errors.
        /// </summary>
        public List<DetailedError> Errors { get; set; } = new();

        /// <summary>
        /// Gets or sets the retry manifest for failed records.
        /// </summary>
        public RetryManifest? RetryManifest { get; set; }
    }

    /// <summary>
    /// Execution context capturing version and environment information for diagnostics.
    /// Helps correlate import issues to specific CLI/SDK versions.
    /// </summary>
    public class ImportExecutionContext
    {
        /// <summary>
        /// Gets or sets the CLI tool version (e.g., "1.2.3").
        /// </summary>
        public string CliVersion { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the SDK version (PPDS.Dataverse, e.g., "1.2.3").
        /// </summary>
        public string SdkVersion { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the .NET runtime version (e.g., "8.0.1").
        /// </summary>
        public string RuntimeVersion { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the platform description (e.g., "Windows 10.0.22631").
        /// </summary>
        public string Platform { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the import mode used (e.g., "Create", "Update", "Upsert").
        /// </summary>
        public string ImportMode { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets whether owner fields were stripped during import.
        /// </summary>
        public bool StripOwnerFields { get; set; }

        /// <summary>
        /// Gets or sets whether plugins were bypassed during import.
        /// </summary>
        public bool BypassPlugins { get; set; }

        /// <summary>
        /// Gets or sets whether a user mapping file was provided.
        /// </summary>
        public bool UserMappingProvided { get; set; }
    }

    /// <summary>
    /// Summary statistics for an import operation.
    /// </summary>
    internal class ImportErrorSummary
    {
        /// <summary>
        /// Gets or sets the total number of records attempted.
        /// </summary>
        public int TotalRecords { get; set; }

        /// <summary>
        /// Gets or sets the number of successful records.
        /// </summary>
        public int SuccessCount { get; set; }

        /// <summary>
        /// Gets or sets the number of records with a failure, each counted once:
        /// <see cref="RecordsFailed"/> plus <see cref="RecordsIncomplete"/>.
        /// </summary>
        public int FailureCount { get; set; }

        /// <summary>Records whose own write was rejected.</summary>
        public int RecordsFailed { get; set; }

        /// <summary>
        /// Records that were written, and are counted in <see cref="RecordsImported"/>, but missed a deferred lookup,
        /// file upload, state or status change or duplicate rule publication.
        /// </summary>
        public int? RecordsIncomplete { get; set; }

        /// <summary>
        /// Gets or sets writes known not to have run, excluded from the attempted total.
        /// </summary>
        public int? NotAttemptedCount { get; set; }

        /// <summary>Confirmed primary writes.</summary>
        public int RecordsImported { get; set; }

        /// <summary>Confirmed deferred updates.</summary>
        public int RecordsUpdated { get; set; }

        /// <summary>Primary writes awaiting verification.</summary>
        public int? RecordsUnconfirmed { get; set; }

        /// <summary>Deferred updates awaiting verification.</summary>
        public int? DeferredUpdatesUnconfirmed { get; set; }

        /// <summary>Primary writes known not to have run.</summary>
        public int? RecordsNotAttempted { get; set; }

        /// <summary>Deferred updates known not to have run.</summary>
        public int? DeferredUpdatesNotAttempted { get; set; }

        /// <summary>Confirmed associations, excluded from record totals.</summary>
        public int? RelationshipsProcessed { get; set; }

        /// <summary>All withheld links, including expected skips.</summary>
        public int? RelationshipsSkipped { get; set; }

        /// <summary>Rejected associations, excluded from record totals.</summary>
        public int? RelationshipsFailed { get; set; }

        /// <summary>
        /// Gets or sets the total import duration.
        /// </summary>
        public TimeSpan Duration { get; set; }

        /// <summary>
        /// Gets or sets error patterns and their counts.
        /// Keys are pattern names (e.g., "MISSING_USER"), values are occurrence counts.
        /// </summary>
        public Dictionary<string, int> ErrorPatterns { get; set; } = new();
    }

    /// <summary>
    /// Per-entity error summary.
    /// </summary>
    internal class EntityErrorSummary
    {
        /// <summary>
        /// Gets or sets the entity logical name.
        /// </summary>
        public string EntityLogicalName { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the total records for this entity.
        /// </summary>
        public int TotalRecords { get; set; }

        /// <summary>
        /// Gets or sets the number of records of this entity with a failure, each counted once.
        /// </summary>
        public int FailureCount { get; set; }

        /// <summary>
        /// Gets or sets the most common error messages for this entity.
        /// </summary>
        public List<string> TopErrors { get; set; } = new();
    }

    /// <summary>
    /// Detailed error information for a single record.
    /// </summary>
    internal class DetailedError
    {
        /// <summary>
        /// Gets or sets the import phase that failed, by the name of its <see cref="MigrationPhase"/>.
        /// </summary>
        public string Phase { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the entity logical name.
        /// </summary>
        public string EntityLogicalName { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the record ID (GUID).
        /// </summary>
        public Guid? RecordId { get; set; }

        /// <summary>
        /// Gets or sets the record index: the zero-based position of the record among the records
        /// of its entity sent for import (after record filters), across all batches.
        /// </summary>
        public int? RecordIndex { get; set; }

        /// <summary>
        /// Gets or sets the Dataverse error code.
        /// </summary>
        public int? ErrorCode { get; set; }

        /// <summary>The effective write operation, when known.</summary>
        public string? Operation { get; set; }

        /// <summary>True when the target must be verified before retrying this write.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsUnconfirmed { get; init; }

        /// <summary>
        /// Gets or sets the error message.
        /// </summary>
        public string Message { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the detected error pattern (e.g., "MISSING_USER").
        /// </summary>
        public string? Pattern { get; set; }

        /// <summary>
        /// Gets or sets the timestamp when the error occurred.
        /// </summary>
        public DateTime Timestamp { get; set; }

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
    }

    /// <summary>
    /// Manifest of failed records for retry operations.
    /// Can be used as input filter for subsequent import.
    /// </summary>
    internal class RetryManifest
    {
        /// <summary>
        /// Gets or sets the schema version of this manifest.
        /// </summary>
        public string Version { get; set; } = "1.0";

        /// <summary>
        /// Gets or sets the timestamp when this manifest was generated.
        /// </summary>
        public DateTime GeneratedAt { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// Gets or sets the source file this manifest was generated from.
        /// </summary>
        public string? SourceFile { get; set; }

        /// <summary>
        /// Gets or sets the failed record IDs grouped by entity.
        /// </summary>
        public Dictionary<string, List<Guid>> FailedRecordsByEntity { get; set; } = new();
    }
}
