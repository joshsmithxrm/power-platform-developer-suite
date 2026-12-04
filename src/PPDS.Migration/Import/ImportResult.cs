using System;
using System.Collections.Generic;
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
        public bool Success { get; set; }

        /// <summary>
        /// Gets or sets the number of tiers processed.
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

        /// <summary>
        /// Gets or sets the number of records updated (deferred fields).
        /// </summary>
        public int RecordsUpdated { get; set; }

        /// <summary>
        /// Gets or sets the number of record writes of the entity phase that got no answer from Dataverse (for example
        /// a batch that timed out): they may or may not have been written, and are counted neither in
        /// <see cref="RecordsImported"/> nor as failures. The import is not successful when this is above zero.
        /// </summary>
        public int RecordsNotAttempted { get; set; }

        /// <summary>
        /// Gets or sets the number of deferred-lookup updates that got no answer from Dataverse: they may or may not
        /// have been applied, and are not counted in <see cref="RecordsUpdated"/>. The import is not successful when
        /// this is above zero.
        /// </summary>
        public int DeferredUpdatesNotAttempted { get; set; }

        /// <summary>
        /// Gets or sets the number of relationships processed.
        /// </summary>
        public int RelationshipsProcessed { get; set; }

        /// <summary>
        /// Gets or sets the number of relationship failures.
        /// </summary>
        public int RelationshipsFailed { get; set; }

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

        /// <summary>
        /// Gets or sets the number of successful imports.
        /// </summary>
        public int SuccessCount { get; set; }

        /// <summary>
        /// Gets or sets the number of failed imports.
        /// </summary>
        public int FailureCount { get; set; }

        /// <summary>
        /// Gets or sets the number of records sent that got no answer from Dataverse: they may or may not have been
        /// written. <see cref="SuccessCount"/> + <see cref="FailureCount"/> + this is the number of records sent
        /// (after record filters).
        /// </summary>
        public int NotAttemptedCount { get; set; }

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
