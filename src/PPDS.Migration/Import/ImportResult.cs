using System;
using System.Collections.Generic;
using System.Linq;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// Result of an import operation.
    /// </summary>
    public class ImportResult
    {
        /// <summary>
        /// Gets or sets whether the import was successful.
        /// </summary>
        /// <remarks>
        /// The returned result is authoritative. If the import's own <see cref="ImportOptions.OutputManager"/>
        /// fails during or after <see cref="Progress.IProgressReporter.Complete"/> or the last error callback, and
        /// the failure is swallowed there, the returned result is <c>false</c> with one <c>REPORT_INCOMPLETE</c>
        /// warning even though <c>Complete</c> already received <see cref="MigrationResult.Success"/> = <c>true</c>.
        /// </remarks>
        public bool Success { get; set; }

        /// <summary>
        /// Gets or sets the number of completed tiers. A partially written tier still reports its record outcomes.
        /// </summary>
        public int TiersProcessed { get; set; }

        /// <summary>
        /// Gets or sets the number of records in the source data file.
        /// </summary>
        public int SourceRecordCount { get; set; }

        /// <summary>
        /// Gets or sets the number of records imported.
        /// </summary>
        public int RecordsImported { get; set; }

        // A stop such as losing the connection before dispatch is an import error, not a failed row.
        internal int? StoppedWriteFailureCount { get; set; }

        /// <summary>
        /// Records that were written and then missed a deferred lookup, file upload, state or status change or duplicate
        /// rule publication. Each is counted once, and also in <see cref="RecordsImported"/>. <see cref="Errors"/>
        /// has one entry per failed step.
        /// </summary>
        public int RecordsIncomplete { get; set; }

        /// <summary>
        /// Gets or sets the number of records updated (deferred fields).
        /// </summary>
        public int RecordsUpdated { get; set; }

        /// <summary>Number of primary writes known not to have executed.</summary>
        public int RecordsNotAttempted { get; set; }

        /// <summary>Submitted primary writes awaiting target verification.</summary>
        public int RecordsUnconfirmed { get; set; }

        /// <summary>Number of deferred updates known not to have executed.</summary>
        public int DeferredUpdatesNotAttempted { get; set; }

        /// <summary>Submitted deferred updates awaiting target verification.</summary>
        public int DeferredUpdatesUnconfirmed { get; set; }

        /// <summary>
        /// Gets or sets the number of many-to-many links that were made or already existed.
        /// </summary>
        public int RelationshipsProcessed { get; set; }

        /// <summary>
        /// Gets or sets the number of many-to-many links that were refused, counted like
        /// <see cref="RelationshipsProcessed"/>. One refused request can carry several and gives one error.
        /// </summary>
        public int RelationshipsFailed { get; set; }

        /// <summary>All withheld links, including expected skips for filtered sources and skipped source tables.</summary>
        public int RelationshipsSkipped { get; set; }

        /// <summary>
        /// Gets or sets the import duration.
        /// </summary>
        public TimeSpan Duration { get; set; }

        /// <summary>
        /// Gets or sets the number of records that failed because a deferred lookup could not be resolved.
        /// None of their deferred lookups was set, but their entity-phase write (which never includes
        /// deferred lookups) is not undone and is counted in <see cref="RecordsImported"/>.
        /// Each one has an entry in <see cref="Errors"/>.
        /// </summary>
        public int UnresolvedLookupFailures { get; set; }

        /// <summary>
        /// Gets or sets the number of unresolved lookups that were left unset because
        /// <see cref="ImportOptions.SkipUnresolvedLookups"/> was true. Each one is listed in <see cref="Warnings"/>.
        /// </summary>
        public int UnresolvedLookupsSkipped { get; set; }

        /// <summary>
        /// Gets or sets the duration of Phase 1 (entity import).
        /// </summary>
        public TimeSpan Phase1Duration { get; set; }

        /// <summary>
        /// Gets or sets the duration of Phase 2 (deferred fields).
        /// </summary>
        public TimeSpan Phase2Duration { get; set; }

        /// <summary>
        /// Gets or sets the duration of Phase 3 (M2M relationships).
        /// </summary>
        public TimeSpan Phase3Duration { get; set; }

        /// <summary>
        /// Gets or sets the errors that occurred.
        /// </summary>
        public IReadOnlyList<MigrationError> Errors { get; set; } = Array.Empty<MigrationError>();

        /// <summary>
        /// Gets or sets the results per entity.
        /// </summary>
        public IReadOnlyList<EntityImportResult> EntityResults { get; set; } = Array.Empty<EntityImportResult>();

        /// <summary>
        /// Gets or sets the connection pool statistics at the end of the import.
        /// </summary>
        public PoolStatistics? PoolStatistics { get; set; }

        /// <summary>
        /// Gets or sets the warnings that occurred during import.
        /// </summary>
        public IReadOnlyList<ImportWarning> Warnings { get; set; } = Array.Empty<ImportWarning>();

        /// <summary>
        /// Gets the average records per second.
        /// </summary>
        public double RecordsPerSecond => Duration.TotalSeconds > 0
            ? RecordsImported / Duration.TotalSeconds
            : 0;
    }

    /// <summary>
    /// Result for a single entity import.
    /// </summary>
    public class EntityImportResult
    {
        /// <summary>Rows excluded by table mode or a record filter, never counted as attempts.</summary>
        public int SkippedCount { get; set; }

        /// <summary>An explicit per-table skip, even when the source contains no rows.</summary>
        public bool TableSkipped { get; set; }

        /// <summary>
        /// Later writes were withheld for at least one row, because its first write is uncertain or because only the
        /// number of rows that never ran is known, not which ones.
        /// </summary>
        public bool LaterPhasesSkipped { get; set; }

        /// <summary>
        /// At least one row may or may not have been written. Rows that were rejected or never ran do not set this.
        /// </summary>
        public bool OutcomeUncertain
        {
            get => _outcomeUncertain || UnconfirmedCount > 0;
            set => _outcomeUncertain = value;
        }

        private bool _outcomeUncertain;

        /// <summary>
        /// Gets or sets the entity logical name.
        /// </summary>
        public string EntityLogicalName { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the tier this entity was imported in.
        /// </summary>
        public int TierNumber { get; set; }

        /// <summary>
        /// Gets or sets the number of records imported.
        /// </summary>
        public int RecordCount { get; set; }

        internal List<MigrationError> RejectedBeforeWrite { get; } = new();

        // By record: the columns Dataverse requires for a new record that were sent without their unmapped user.
        internal Dictionary<Guid, IReadOnlyList<string>> RequiredUsersLeftOut { get; } = new();

        internal int PlannedWrites { get; set; }

        /// <summary>
        /// Gets or sets the number of successful imports.
        /// </summary>
        public int SuccessCount { get; set; }

        /// <summary>
        /// Gets or sets the number of failed imports.
        /// </summary>
        public int FailureCount { get; set; }

        /// <summary>Number of entity writes known not to have executed.</summary>
        public int NotAttemptedCount { get; set; }

        /// <summary>Submitted entity writes awaiting target verification.</summary>
        public int UnconfirmedCount => UnansweredCount + Errors.Count(error => error.IsUnconfirmed);

        internal int UnansweredCount { get; set; }

        /// <summary>
        /// Gets or sets the number of records created (for upsert operations).
        /// </summary>
        public int? CreatedCount { get; set; }

        /// <summary>
        /// Gets or sets the number of records updated (for upsert operations).
        /// </summary>
        public int? UpdatedCount { get; set; }

        /// <summary>
        /// Gets or sets the import duration for this entity.
        /// </summary>
        public TimeSpan Duration { get; set; }

        /// <summary>
        /// Gets or sets whether this entity import was successful: no record failed and every record was answered.
        /// </summary>
        public bool Success { get; set; } = true;

        /// <summary>
        /// Gets or sets the errors that occurred during import.
        /// </summary>
        public IReadOnlyList<Progress.MigrationError> Errors { get; set; } = Array.Empty<Progress.MigrationError>();
    }
}
