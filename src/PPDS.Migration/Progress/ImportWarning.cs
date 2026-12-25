namespace PPDS.Migration.Progress
{
    /// <summary>
    /// Represents a warning that occurred during import.
    /// </summary>
    public class ImportWarning
    {
        /// <summary>
        /// Gets or sets the warning code.
        /// </summary>
        /// <remarks>
        /// Standard codes:
        /// <list type="bullet">
        ///   <item><c>BULK_NOT_SUPPORTED</c> - Entity fell back to individual operations</item>
        ///   <item><c>COLUMN_SKIPPED</c> - Column in source but not in target</item>
        ///   <item><c>SCHEMA_MISMATCH</c> - Non-fatal schema differences</item>
        ///   <item><c>USER_MAPPING_FALLBACK</c> - Records came with a user who is not in the user mapping</item>
        ///   <item><c>TEAM_REFERENCE_NOT_IMPORTED</c> - Records reference a team the import does not write</item>
        ///   <item><c>TABLES_NOT_STARTED</c> - Tables not written because an earlier table had a failed row</item>
        ///   <item><c>INACTIVE_IN_TARGET</c> - Records that are active in the source were left inactive in the target</item>
        ///   <item><c>SKIP_UPDATE_IGNORED</c> - Tables marked "Do not update existing records" are updated anyway</item>
        ///   <item><c>STATE_NOT_SET</c> - Records have a state in the source that the import does not set</item>
        ///   <item><c>DEFAULT_ON_CREATE</c> - Records have no value for a column that Dataverse fills in a new record</item>
        ///   <item><c>PLUGIN_REENABLE_FAILED</c> - Failed to re-enable plugin steps</item>
        /// </list>
        /// </remarks>
        public string Code { get; init; } = string.Empty;

        /// <summary>
        /// Gets or sets the human-readable warning message.
        /// </summary>
        public string Message { get; init; } = string.Empty;

        /// <summary>
        /// Gets or sets the affected entity (optional).
        /// </summary>
        public string? Entity { get; init; }

        /// <summary>
        /// Gets or sets the impact assessment (optional).
        /// </summary>
        /// <example>"20 records affected", "Reduced throughput"</example>
        public string? Impact { get; init; }
    }

    /// <summary>
    /// Standard warning codes for import operations.
    /// </summary>
    public static class ImportWarningCodes
    {
        /// <summary>
        /// Later writes withheld: for the unconfirmed rows of one table, or, without a table name, for every written row
        /// because the import failed while it was still writing tables.
        /// </summary>
        public const string LaterPhasesSkipped = "LATER_PHASES_SKIPPED";

        /// <summary>
        /// Tables not written, because the import failed before them or because an earlier table had a failed or
        /// unconfirmed row and ContinueOnError is off.
        /// </summary>
        public const string TablesNotStarted = "TABLES_NOT_STARTED";

        /// <summary>The source of an association was filtered or its table was skipped.</summary>
        public const string SourceSkipped = "LINK_SOURCE_SKIPPED";

        /// <summary>A requested association had an unresolved endpoint.</summary>
        public const string ReferencesNotSent = "REFERENCES_NOT_SENT";

        /// <summary>Entity does not support bulk operations, fell back to individual operations.</summary>
        public const string BulkNotSupported = "BULK_NOT_SUPPORTED";

        /// <summary>Column in source but not in target (skipped).</summary>
        public const string ColumnSkipped = "COLUMN_SKIPPED";

        /// <summary>Non-fatal schema differences detected.</summary>
        public const string SchemaMismatch = "SCHEMA_MISMATCH";

        /// <summary>
        /// Records came with a user who is not in the user mapping, and were sent without that user. Existing records
        /// kept their owner and their values. New records belong to the importing user. In any other such column no value
        /// was sent, and Dataverse may have filled one in. At most two warnings per table,
        /// one for owners and one for other user columns, with the number of written records and no ids.
        /// </summary>
        public const string UserMappingFallback = "USER_MAPPING_FALLBACK";

        /// <summary>
        /// Records reference a team that the import does not write; the team reference was sent with the
        /// source team id. One warning per entity, with the record count and the team names, no ids.
        /// </summary>
        public const string TeamReferenceNotImported = "TEAM_REFERENCE_NOT_IMPORTED";

        /// <summary>Failed to re-enable plugin steps after import.</summary>
        public const string PluginReenableFailed = "PLUGIN_REENABLE_FAILED";

        /// <summary>
        /// M2M role mapping was skipped because no matching role could be found in the target environment.
        /// Emitted by RelationshipProcessor when cross-environment role lookup by ID fails.
        /// </summary>
        public const string RoleMappingSkipped = "ROLE_MAPPING_SKIPPED";

        /// <summary>
        /// A deferred lookup was left unset, either because it could not be resolved and
        /// <see cref="Import.ImportOptions.SkipUnresolvedLookups"/> is true, or, whatever that option,
        /// because the outcome of the record's entity-phase write could not be matched to its records,
        /// so it is not known whether the record was written. One warning per lookup.
        /// </summary>
        public const string UnresolvedLookupSkipped = "UNRESOLVED_LOOKUP_SKIPPED";

        /// <summary>
        /// Records are active in the source but not in the target, and kept their state and status reason there. One warning
        /// per table with their number and the number of active records, and one per record.
        /// </summary>
        public const string InactiveInTarget = "INACTIVE_IN_TARGET";

        /// <summary>
        /// The package marks tables with the Configuration Migration Tool's setting "Do not update existing records"
        /// (<c>skipupdate</c>), which the import does not apply. One warning that names the tables.
        /// </summary>
        public const string SkipUpdateIgnored = "SKIP_UPDATE_IGNORED";

        /// <summary>
        /// Written records have a state in the source that the import does not set, such as an active quote or an invoiced
        /// order. One warning per table with their number and the number of written records.
        /// </summary>
        public const string StateNotSet = "STATE_NOT_SET";

        /// <summary>
        /// Written records have no value for a choice or yes/no column that has a default in the target, and a new record gets
        /// that default. One warning per table with their number, the number of written records and the columns. None if all
        /// records of the table existed already.
        /// </summary>
        public const string DefaultOnCreate = "DEFAULT_ON_CREATE";
    }
}
