using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// Shared context passed to all import phases.
    /// Contains the data, plan, options, and shared state needed for import operations.
    /// </summary>
    public class ImportContext
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="ImportContext"/> class.
        /// </summary>
        /// <param name="data">The migration data containing records to import.</param>
        /// <param name="plan">The execution plan defining tier order and deferred fields.</param>
        /// <param name="options">The import options.</param>
        /// <param name="idMappings">The shared ID mapping collection.</param>
        /// <param name="targetFieldMetadata">The target environment field metadata.</param>
        /// <param name="progress">Optional progress reporter.</param>
        public ImportContext(
            MigrationData data,
            ExecutionPlan plan,
            ImportOptions options,
            IdMappingCollection idMappings,
            FieldMetadataCollection targetFieldMetadata,
            IProgressReporter? progress = null)
        {
            Data = data ?? throw new ArgumentNullException(nameof(data));
            Plan = plan ?? throw new ArgumentNullException(nameof(plan));
            Options = options ?? throw new ArgumentNullException(nameof(options));
            IdMappings = idMappings ?? throw new ArgumentNullException(nameof(idMappings));
            TargetFieldMetadata = targetFieldMetadata ?? throw new ArgumentNullException(nameof(targetFieldMetadata));
            Progress = progress ?? IProgressReporter.Silent;
            TrackedProgress = Progress;
        }

        /// <summary>How far relative dates move, the same for every table (<see cref="DateShiftPlan"/>).</summary>
        internal TimeSpan DateShift { get; set; }

        /// <summary>
        /// Gets the migration data containing records to import.
        /// </summary>
        public MigrationData Data { get; }

        /// <summary>
        /// Gets the execution plan defining tier order and deferred fields.
        /// </summary>
        public ExecutionPlan Plan { get; }

        /// <summary>
        /// Gets the import options.
        /// </summary>
        public ImportOptions Options { get; }

        /// <summary>
        /// Gets the shared ID mapping collection.
        /// This is populated during entity import and read during deferred field and relationship processing.
        /// Thread-safe for concurrent access.
        /// </summary>
        public IdMappingCollection IdMappings { get; }

        /// <summary>
        /// Gets the target environment field metadata.
        /// Used to validate which fields are valid for create/update operations.
        /// </summary>
        public FieldMetadataCollection TargetFieldMetadata { get; }

        /// <summary>
        /// Gets the progress reporter (never null; defaults to <see cref="IProgressReporter.Silent"/>).
        /// This is the same object the caller passed in, never a wrapper, so handlers, filters and
        /// transformers can cast it to the caller's reporter type.
        /// </summary>
        public IProgressReporter Progress { get; }

        /// <summary>
        /// Gets or sets the target environment's root business unit ID.
        /// Used by BusinessUnitHandler to remap the root BU during import.
        /// </summary>
        public Guid? TargetRootBusinessUnitId { get; set; }

        /// <summary>
        /// Gets or sets the optional output manager for checkpoint logging.
        /// When set, tier starts, entity completions, and phase transitions are logged to the progress file.
        /// </summary>
        public ImportOutputManager? OutputManager { get; set; }

        /// <summary>
        /// Gets the collection of state transitions to apply after record import.
        /// Thread-safe for concurrent access during parallel import.
        /// </summary>
        internal StateTransitionCollection StateTransitions { get; } = new();

        // By table, the status reason of each written record that is active in the file, by its ID there. The first write
        // leaves it out. Only one worker at a time writes a table, so the inner dictionary needs no lock.
        internal ConcurrentDictionary<string, Dictionary<Guid, int>> ActiveStatusReasons { get; } = new(StringComparer.OrdinalIgnoreCase);

        // By table, how many records were written, and how many of them have a state in the file that the import does not set.
        internal ConcurrentDictionary<string, (string States, int NotSet, int Written)> StatesNotSet { get; } = new(StringComparer.OrdinalIgnoreCase);

        // The records the entity phase wrote; set by TieredImporter. When null (a context built
        // without an entity phase), a deferred lookup is resolved by the ID mappings alone.
        internal WrittenRecordSet? WrittenRecords { get; set; }

        internal LookupSchedule? Lookups { get; set; }

        // Records sent without a user who is not in the user mapping.
        internal UserFallbackTally UserFallbacks { get; } = new();

        // Written records without a value for a column that Dataverse fills in a new record.
        internal CreateDefaultTally CreateDefaults { get; } = new();

        // The one rule for "written in this run", used by the deferred lookups and the team-reference
        // warning: the record has an ID mapping and, when the entity phase recorded its writes, its write
        // did not fail and its outcome is known. A record a filter skipped or whose write failed is not.
        internal bool TryGetWrittenId(string entityName, Guid id, out Guid newId) =>
            IdMappings.TryGetNewId(entityName, id, out newId)
            && (WrittenRecords == null || WrittenRecords.Contains(entityName, id));

        // Set by TieredImporter. Records which exceptions this import's observers threw and whether a file
        // rejection is settled. When null (a context built without the importer), phases report and invoke
        // the error callback directly, as before. Setting it also sets TrackedProgress; Progress never changes.
        private ObserverFailureTracker? _observerFailures;

        internal ObserverFailureTracker? ObserverFailures
        {
            get => _observerFailures;
            set
            {
                _observerFailures = value;
                TrackedProgress = value?.Track(Progress) ?? Progress;
            }
        }

        // Internal only, never handed to public code. The file, state-transition and relationship phases
        // and the importer's Complete call report through it, so an exception the caller's reporter throws
        // there is recorded by reference in ObserverFailures. It forwards every call to Progress unchanged.
        // Without ObserverFailures it is Progress itself.
        internal IProgressReporter TrackedProgress { get; private set; }

        // Set by TieredImporter, one per import. The relationship phase adds each settled association
        // outcome here before notifying, so an interrupted import still reports it. Null outside the importer.
        internal RelationshipTally? RelationshipOutcomes { get; set; }

        // Set by TieredImporter, one per import. The deferred phase records each confirmed update and each
        // unresolved lookup it finds with ContinueOnError, so an interrupted import still reports them. Null
        // outside the importer.
        internal DeferredTally? DeferredOutcomes { get; set; }

        // What each later step has done so far, so an interrupted import can say what it did not do.
        internal StepTally FileUploads { get; } = new();
        internal StepTally StatusReasons { get; } = new();
        internal StepTally StateChanges { get; } = new();
        internal StepTally Links { get; } = new();

        // The same for the table that a post-import handler is working on. The importer starts a new one for each table.
        internal StepTally Publications { get; set; } = new();

        // True once a row of any table failed and ContinueOnError is off, or the sign-in is lost: the entity phase sends no further write.
        private volatile bool _writesStopped;
        internal bool WritesStopped => _writesStopped;
        internal void StopWrites() => _writesStopped = true;

        // The exception the file or relationship phase stopped with, after it recorded the rejection as an error that
        // names the record. Matched by reference.
        internal Exception? RejectionStop { get; set; }

        // Failures of a post-import handler that do not stop it. The importer adds them to its errors.
        internal ConcurrentQueue<MigrationError> HandlerErrors { get; } = new();

        /// <summary>
        /// Gets or sets the warning collector shared across the import pipeline.
        /// Phase processors write non-fatal warnings here (e.g., skipped role mappings)
        /// so <see cref="Import.TieredImporter"/> can surface them in the final result.
        /// Defaults to a local <see cref="WarningCollector"/> so phase tests do not need to wire it.
        /// </summary>
        public IWarningCollector Warnings { get; set; } = new WarningCollector();
    }
}
