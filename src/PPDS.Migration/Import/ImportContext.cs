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
            foreach (var (table, rows) in Data.EntityData)
            {
                if (!_inputIds.TryGetValue(table, out var ids))
                    _inputIds[table] = ids = new HashSet<Guid>();
                foreach (var row in rows)
                    ids.Add(row.Id);
            }

            foreach (var tier in Plan.Tiers)
            {
                foreach (var table in tier.Entities)
                {
                    if (Data.Schema.GetEntity(table)?.ImportMode != ImportMode.Skip)
                        _pendingTables.TryAdd(table, 0);
                }
            }
        }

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
        public StateTransitionCollection StateTransitions { get; } = new();

        // The records the entity phase wrote; set by TieredImporter. When null (a context built
        // without an entity phase), a deferred lookup is resolved by the ID mappings alone.
        internal WrittenRecordSet? WrittenRecords { get; set; }

        internal LookupSchedule? Lookups { get; set; }

        // The one rule for "written in this run", used by the deferred lookups and the team-reference
        // warning: the record has an ID mapping and, when the entity phase recorded its writes, its write
        // did not fail and its outcome is known. A record a filter skipped or whose write failed is not.
        internal bool TryGetWrittenId(string entityName, Guid id, out Guid newId) =>
            IdMappings.TryGetNewId(entityName, id, out newId)
            && (WrittenRecords == null || WrittenRecords.Contains(entityName, id));

        private readonly Dictionary<string, HashSet<Guid>> _inputIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _pendingTables = new(StringComparer.OrdinalIgnoreCase);

        internal bool ContainsInputRecord(string table, Guid id) =>
            _inputIds.TryGetValue(table, out var ids) && ids.Contains(id);

        internal bool IsPending(string table, Guid id) =>
            _pendingTables.ContainsKey(table) && WrittenRecords?.IsExcluded(table, id) != true &&
            WrittenRecords?.IsUnknown(table, id) != true;

        internal void FinishTable(string table) => _pendingTables.TryRemove(table, out _);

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

        /// <summary>
        /// Gets or sets the warning collector shared across the import pipeline.
        /// Phase processors write non-fatal warnings here (e.g., skipped role mappings)
        /// so <see cref="Import.TieredImporter"/> can surface them in the final result.
        /// Defaults to a local <see cref="WarningCollector"/> so phase tests do not need to wire it.
        /// </summary>
        public IWarningCollector Warnings { get; set; } = new WarningCollector();

        /// <summary>
        /// Gets or sets the source Entity Type Code to logical name mapping.
        /// Used by DuplicateRuleHandler to remap baseentitytypecode and matchingentitytypecode fields.
        /// Key is the source ETC (int), value is the entity logical name.
        /// </summary>
        public Dictionary<int, string>? SourceEntityTypeCodes { get; set; }

        /// <summary>
        /// Gets or sets the target logical name to Entity Type Code mapping.
        /// Used by DuplicateRuleHandler to remap baseentitytypecode and matchingentitytypecode fields.
        /// Key is the entity logical name, value is the target ETC (int).
        /// </summary>
        public Dictionary<string, int>? TargetEntityTypeCodes { get; set; }
    }
}
