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

        // The one rule for "written in this run", used by the deferred lookups and the team-reference
        // warning: the record has an ID mapping and, when the entity phase recorded its writes, its write
        // did not fail and its outcome is known. A record a filter skipped or whose write failed is not.
        internal bool TryGetWrittenId(string entityName, Guid id, out Guid newId) =>
            IdMappings.TryGetNewId(entityName, id, out newId)
            && (WrittenRecords == null || WrittenRecords.Contains(entityName, id));

        // External authorization and independent verification belong to one target-bound import.
        // Never persist the evidence on reusable options, or treat it as permission to mutate the source.
        private readonly ConcurrentDictionary<(string Entity, Guid Source), Guid> _authorizedReferences = new();
        private readonly ConcurrentDictionary<(string Entity, Guid Source), Guid> _verifiedReferences = new();

        internal void AuthorizeExternalReference(string entityName, Guid sourceId, Guid targetId) =>
            RecordReference(_authorizedReferences, entityName, sourceId, targetId);

        // The caller must independently verify the expected identity in the destination. Existence alone
        // is insufficient. Missing evidence (including an unsuccessful verification) remains unresolved.
        internal void VerifyExternalReference(string entityName, Guid sourceId, Guid targetId) =>
            RecordReference(_verifiedReferences, entityName, sourceId, targetId);

        private static void RecordReference(ConcurrentDictionary<(string Entity, Guid Source), Guid> evidence,
            string entityName, Guid sourceId, Guid targetId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(entityName);
            if (sourceId == Guid.Empty || targetId == Guid.Empty)
                throw new ArgumentException("Reference evidence requires nonempty source and target IDs.");
            // Conflicting identities must never let an arbitrary first or last match win.
            evidence.AddOrUpdate((entityName.ToLowerInvariant(), sourceId), targetId,
                (_, previous) => previous == targetId ? previous : Guid.Empty);
        }

        internal bool TryGetReferenceId(string entityName, Guid id, out Guid newId)
        {
            if (TryGetWrittenId(entityName, id, out newId))
                return true;

            newId = Guid.Empty;
            var key = (entityName.ToLowerInvariant(), id);
            if (WrittenRecords?.IsUnknown(entityName, id) == true ||
                WrittenRecords?.HasExcludedSibling(entityName, id) == true ||
                !_authorizedReferences.TryGetValue(key, out var authorized) || authorized == Guid.Empty ||
                !_verifiedReferences.TryGetValue(key, out var verified) || verified != authorized)
                return false;

            // Mapping intent cannot establish proof or silently override a different verified user.
            if (key.Item1 == "systemuser" && Options.UserMappings is { } users &&
                users.Mappings.TryGetValue(id, out var mapping) && mapping.TargetUserId != verified)
                return false;

            newId = verified;
            return true;
        }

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
