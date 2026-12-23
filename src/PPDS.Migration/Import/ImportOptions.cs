using System;
using PPDS.Dataverse.BulkOperations;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// Options for import operations.
    /// </summary>
    public class ImportOptions
    {
        private int _maxParallelEntities = 4;
        /// <summary>
        /// Gets or sets whether to use modern bulk APIs (CreateMultiple, etc.).
        /// Default: true
        /// </summary>
        public bool UseBulkApis { get; set; } = true;

        /// <summary>
        /// Gets or sets which custom business logic to bypass during import.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Requires the <c>prvBypassCustomBusinessLogic</c> privilege.
        /// By default, only users with the System Administrator security role have this privilege.
        /// </para>
        /// <para>
        /// This bypasses custom plugins and workflows only. Microsoft's core system plugins
        /// and workflows included in Microsoft-published solutions are NOT bypassed.
        /// </para>
        /// <para>
        /// Does not affect Power Automate flows. Use <see cref="BypassPowerAutomateFlows"/> for that.
        /// </para>
        /// </remarks>
        public CustomLogicBypass BypassCustomPlugins { get; set; } = CustomLogicBypass.None;

        /// <summary>
        /// Gets or sets whether to bypass Power Automate flows.
        /// Default: false
        /// </summary>
        public bool BypassPowerAutomateFlows { get; set; } = false;

        /// <summary>
        /// Gets or sets whether to continue on individual record failures. When false, no further rows are sent to
        /// any table after a row was rejected or left unconfirmed. Requests already sent finish. Tables that were written
        /// completely still get their later steps (deferred lookups, files, state changes and links), unless a warning in
        /// <see cref="ImportResult.Warnings"/> says that these were skipped.
        /// Default: true
        /// </summary>
        public bool ContinueOnError { get; set; } = true;

        /// <summary>
        /// Gets or sets the maximum parallel entities within a tier.
        /// Must be at least 1.
        /// Default: 4
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">Thrown when value is less than 1.</exception>
        public int MaxParallelEntities
        {
            get => _maxParallelEntities;
            set
            {
                if (value < 1)
                    throw new ArgumentOutOfRangeException(nameof(value), value, "MaxParallelEntities must be at least 1.");
                _maxParallelEntities = value;
            }
        }

        /// <summary>
        /// Gets or sets the import mode.
        /// Default: Upsert
        /// </summary>
        public ImportMode Mode { get; set; } = ImportMode.Upsert;

        /// <summary>
        /// Gets or sets whether to suppress duplicate detection.
        /// Default: false
        /// </summary>
        public bool SuppressDuplicateDetection { get; set; } = false;

        /// <summary>
        /// Gets or sets the user mappings for remapping user references.
        /// Mappings and configured fallbacks apply to owners and other user references.
        /// </summary>
        public UserMappingCollection? UserMappings { get; set; }

        /// <summary>
        /// When true (default), refuse an active table requesting shared plug-in changes.
        /// Set false to ignore that legacy setting and run normal logic.
        /// </summary>
        public bool RespectDisablePluginsSetting { get; set; } = true;

        /// <summary>
        /// Gets or sets whether to strip owner-related fields during import.
        /// When true, removes ownerid, createdby, modifiedby, and related fields,
        /// allowing Dataverse to assign the current user as owner.
        /// Use this when importing data to a different environment where source
        /// users don't exist.
        /// Default: false
        /// </summary>
        public bool StripOwnerFields { get; set; } = false;

        /// <summary>
        /// Gets or sets whether to skip columns that exist in exported data but not in the target environment.
        /// </summary>
        /// <remarks>
        /// <para>
        /// When false (default), import fails with a detailed report of missing columns.
        /// This prevents silent data loss and helps identify schema drift between environments.
        /// </para>
        /// <para>
        /// When true, missing columns are logged as warnings and skipped during import.
        /// Use this when intentionally importing to an environment with different schema.
        /// </para>
        /// </remarks>
        public bool SkipMissingColumns { get; set; } = false;

        /// <summary>
        /// Gets or sets the current user's ID for fallback when user mappings can't resolve a reference.
        /// </summary>
        /// <remarks>
        /// <para>
        /// When <see cref="UserMappings"/> has <see cref="UserMappingCollection.UseCurrentUserAsDefault"/> set to true,
        /// and a user column other than the owner cannot be resolved through explicit mappings, this ID is used as the
        /// fallback. An owner does not need it: see <see cref="UserMappingCollection.UseCurrentUserAsDefault"/>.
        /// </para>
        /// <para>
        /// This should be set to the WhoAmI user ID of the importing service principal or user.
        /// If not set and UseCurrentUserAsDefault is true, unmapped user references other than the owner will be left unchanged.
        /// A per-source identity conflict acknowledgement requires verification against the target.
        /// Any supplied ID must agree with the verified caller for that operation.
        /// </para>
        /// </remarks>
        public Guid? CurrentUserId { get; set; }

        // A copy without a general fallback still needs the target identity for
        // individually acknowledged conflicts. Keep it scoped to this invocation.
        internal Guid? AcknowledgedUserId { get; private set; }

        internal ImportOptions WithAcknowledgedUser(Guid id)
        {
            var scoped = (ImportOptions)MemberwiseClone();
            scoped.AcknowledgedUserId = id;
            return scoped;
        }

        /// <summary>
        /// Gets or sets the callback for streaming errors as they occur.
        /// </summary>
        /// <remarks>
        /// <para>
        /// When set, this callback is invoked immediately when an error occurs during import.
        /// This allows real-time error streaming (e.g., to a .errors.jsonl file) so errors
        /// are not lost if the import is cancelled.
        /// </para>
        /// <para>
        /// The callback is invoked on multiple threads concurrently, so implementations
        /// must be thread-safe.
        /// </para>
        /// </remarks>
        public Action<MigrationError>? ErrorCallback { get; set; }

        /// <summary>
        /// Gets or sets the output manager for checkpoint logging during import.
        /// </summary>
        /// <remarks>
        /// When set, tier starts, entity completions, and phase transitions are logged
        /// to the progress file, providing a structured record of import progress.
        /// </remarks>
        public ImportOutputManager? OutputManager { get; set; }

        /// <summary>
        /// Gets or sets whether to resolve lookups to records outside the imported data by querying the
        /// target environment. This setting is accepted but currently has no effect.
        /// Default: false
        /// </summary>
        /// <remarks>
        /// When true, the import adds one <see cref="Progress.ImportWarningCodes.ResolveExternalLookupsNotSupported"/>
        /// warning to <see cref="ImportResult.Warnings"/> and reports it once as progress. Lookups to records
        /// outside the imported data are not resolved by name and are handled by the other import rules
        /// (such as filtering, mapping and deferral) exactly as when this is false.
        /// </remarks>
        public bool ResolveExternalLookups { get; set; } = false;

        /// <summary>
        /// Gets or sets whether an optional lookup the importer cannot resolve is left unset and reported
        /// instead of failing the record.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A deferred lookup (one that names a record written later in the same import, set after all records
        /// are written) is unresolved when the write of the record it names was tried and not confirmed. A record the entity phase did not
        /// write gets no deferred update, whatever this setting. When the outcome of a write cannot be
        /// matched to its records (a failure that names no record, a record with no reported outcome, or
        /// too few successes), none of its records counts as written: they get no deferred update, and each deferred
        /// lookup they carry is listed in <see cref="ImportResult.Warnings"/> and counted in
        /// <see cref="ImportResult.UnresolvedLookupsSkipped"/>, whatever this setting.
        /// </para>
        /// <para>
        /// When false (default), each record with an unresolved deferred lookup is a failure in
        /// <see cref="ImportResult.Errors"/> and none of its deferred lookups is set; the record's
        /// entity-phase write, which never includes deferred lookups, is not undone. If
        /// <see cref="ContinueOnError"/> is false, the import stops after the entity phase: no deferred
        /// lookup, file upload, state transition, post-import handler or many-to-many association is applied.
        /// The exception is an import that had already stopped at an earlier failed row: when every unresolved
        /// lookup waits for a table that was therefore not started, the other written records get those steps.
        /// </para>
        /// <para>
        /// When true, an unresolved optional lookup is omitted, the record's other deferred lookups are set,
        /// and each skipped lookup is listed in <see cref="ImportResult.Warnings"/> and counted in
        /// <see cref="ImportResult.UnresolvedLookupsSkipped"/>.
        /// </para>
        /// <para>
        /// Immediate lookups use user mappings first, then confirmed writes. An attempted but unconfirmed
        /// write leaves the lookup unresolved. All other references keep their source ID.
        /// Required references cannot be skipped. An unresolved immediate reference fails its row before
        /// submission unless it is optional and this setting allows it to be omitted. With
        /// <see cref="ContinueOnError"/> false, this stops preparation before any row of the table is sent.
        /// </para>
        /// Default: false
        /// </remarks>
        public bool SkipUnresolvedLookups { get; set; } = false;

        /// <summary>
        /// Gets or sets whether to impersonate record owners during import.
        /// When true, each record is written as its mapped owner in the target, by setting <c>CallerId</c>
        /// (the owner's <c>systemuserid</c>) on the pooled client. Records without a mapped owner are written
        /// as the signed-in user.
        /// Default: false
        /// </summary>
        public bool ImpersonateOwners { get; set; } = false;
    }

    /// <summary>
    /// Import mode for handling records.
    /// </summary>
    public enum ImportMode
    {
        /// <summary>Create new records only. Fails if record exists.</summary>
        Create,

        /// <summary>Update existing records only. Fails if record doesn't exist.</summary>
        Update,

        /// <summary>Create or update records as needed.</summary>
        Upsert,

        /// <summary>Skip this entity entirely during import.</summary>
        Skip
    }
}
