# Changelog - PPDS.Migration

All notable changes to PPDS.Migration will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html), under the rules in [docs/VERSIONING.md](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/docs/VERSIONING.md).

## [Unreleased]

## [1.3.0] - Unreleased

### Added

- Add nullable `ExportOptions.MaxRecordsPerEntity` for opt-in bounded primary-row exports. The positive limit is checked before output, never silently truncates and requires paging cookies. A bounded export throws before exporting when `IncludeFileData` is set, when any entity in the schema has relationships or file, image or binary fields, or when an entity's FetchXML filter contains anything other than `filter`, `condition` and `value` elements. The default remains unlimited (#1575).

### Changed

- User mappings now include disabled sources in the source total and report them separately. All-zero Entra IDs count as missing. Exact Entra ID matches take precedence. When matching falls back to a domain name, different known IDs cause an identity conflict. `TieredImporter` refuses unresolved conflicts before writing. Regenerate old files. Explicitly map affected sources or acknowledge the importing user per source. Older readers ignore the new XML markers (#2035, #2108).

- Aligned with PPDS.Dataverse 1.5.0 in the coordinated release and refreshed direct Microsoft.Extensions dependencies to 10.0.14 (#1501, #1502). Refreshed the MSAL cache extension from 4.90.1 to 4.92.0 (#1513).
- **Breaking: `ImportOptions.SkipUnresolvedLookups` is now read, and defaults to `false`.** It was never read: a deferred lookup (self-referencing or circular, set after all records are written) whose referenced record is not part of the import was always left unset without a warning, whatever the option said, and one whose referenced record was in the data but was skipped by a filter or failed its first write was sent (Dataverse rejected it, unreported, unless that record already existed in the target). A deferred lookup is now resolved only when the entity phase of this import wrote the referenced record; it is unresolved when that record is not in the data, was skipped by a record filter, is in an entity with `importMode="skip"`, or its first write failed, even if it already exists in the target (the importer does not query the target). By default, a record with an unresolved one is a failure in `ImportResult.Errors` (phase `ProcessingDeferredFields`, the record's ID in `RecordId`, the lookup and the referenced ID in the message), no deferred update is sent for it, so none of its deferred lookups is set, and `ImportResult.Success` is `false`; its first write, which never includes deferred lookups, is not undone and stays in `RecordsImported`. A record the entity phase did not write (filtered out, or its first write failed) now gets no deferred update at all, whatever the option; one used to be sent. A failure is attributed to a record only by an error naming that record; when an entity's write result cannot be matched to its records (a failure that names no record, a record with no reported outcome, or fewer successes than the records not attributed a failure owe), none of its records counts as written, they get no deferred update, and each deferred lookup they carry is an `UNRESOLVED_LOOKUP_SKIPPED` warning (counted in `UnresolvedLookupsSkipped`, not as an error, so a record whose write failed is not counted as failed twice), whatever the option. With `ContinueOnError = false` the import stops after the entity phase and before anything else (the error that records the stop is classified `UNRESOLVED_LOOKUP` in the error report and the errors file): no deferred lookup is set, no file column is uploaded, no state or status change is applied (records inactive in the source stay active), no post-import handler runs (imported duplicate rules are not published) and no many-to-many association is created; fix the data or set the option and import again (in `Upsert` mode the same records are written again by ID, without duplicates; in `Create` mode a second run fails on records already created and can fail the other records of the same bulk batch). Set `SkipUnresolvedLookups = true` to keep the other writes: the lookup is left unset and the record's other deferred lookups are written, and each lookup left unset is now an `UNRESOLVED_LOOKUP_SKIPPED` warning. `DeferredFieldProcessor.ProcessAsync`, when called directly, treats every record in the context's ID mappings as written, now returns these failures in `PhaseResult.Errors` and, with `ContinueOnError = false`, throws an exception of an internal type before sending any update (catch it as `Exception`). Lookups in the first write are unchanged: they are sent with the referenced ID whatever the option. Additive: `ImportResult.UnresolvedLookupFailures` and `UnresolvedLookupsSkipped`, the same two on `MigrationResult` (printed in the console summary and the JSON completion line), and `ImportWarningCodes.UnresolvedLookupSkipped` (#1709).
- Updated SourceLink build tooling to 10.0.403 (#1498). The bounded-export property is an additive public API change; dependency servicing and version alignment are also included.

### Fixed

- `ParallelExporter.ExportAsync` publishes the archive only after all requested reads and the write succeed. A failed read returns a failure with no output path and names the affected table. A cancelled or failed write preserves any existing archive. A failed completion notification cannot undo a successful replacement. Replacing a file now requires permission to create temporary files in the destination folder. The exporter follows symbolic links and retains the target’s Unix mode or Windows access control (#2087).
- `UserMappingGenerator.GenerateAsync` no longer maps a source user whose Azure AD Object ID, or else domain name, matches more than one enabled target user: before, it kept one of the matching target users in no defined order, and two target users with the same Azure AD Object ID made it throw `ArgumentException`. Such a user is now in the new `UserMappingResult.AmbiguousUsers` (`UserMappingAmbiguity`: the source user, the key that matched and the candidates), and in neither `Mappings` nor `UnmappedUsers`. Domain names are now compared ignoring surrounding white space as well as case, and a blank domain name matches nothing. `UserInfo` gains `BusinessUnitId` and `BusinessUnitName`, read with the users (the user query now also asks for `businessunitid`). The API changes are additions (#2019).
- `OperationClock` reads time through `TimeProvider` instead of a `Stopwatch`, so tests can control it. `Elapsed` and `Start` behave as before: `Elapsed` is zero until `Start` is called (#2128).
- `DataverseSchemaGenerator.GenerateAsync` adds the attribute options to its "Generating schema for N entities..." progress message, as `(include: a,b)` and `(exclude: c)`, so that a caller need not report its own line with them (#2088).
- **Breaking: `CmtSchemaReader` (and so `CmtDataReader`, the exporter and the importer) refuses a per-table or per-field setting it cannot read exactly.** An `importMode`, `disableplugins` or `dateMode` value that is not accepted, an empty value included (`importMode="skipp"`, `importMode=""`, `disableplugins="ture"`, `dateMode="relativ"`), an `etc` that is not a whole number (`etc="1x"`; an empty `etc` is still read as no code), or one of those four attribute names written in another case (`importmode`, `ImportMode`, `disablePlugins`, `datemode`, `ETC`), now throws the new `SchemaAttributeException` (a `FormatException`, code `Validation.SchemaAttributeInvalid`) naming the table, the field for `dateMode`, the attribute as written, the accepted values and the file that was read (for an archive, its `data_schema.xml` and, when known, the archive), before anything is exported or imported. Before, such a value or name was read as no setting: a table meant to be skipped was imported in the import's own mode (Upsert by default), plugins meant to be disabled ran, and dates meant to be shifted were not. A value in another case or with surrounding spaces (`importMode=" SKIP "`, `disableplugins=" true"`, `dateMode=" relative"`) is now read as the value it names. Attributes PPDS does not know are still ignored, and files written by PPDS or CMT read as before. Additive: `CmtDataReader.ReadSchemaAsync` reads only an archive's schema. To migrate, correct the attribute's spelling or value in the schema file, or in the archive's `data_schema.xml` (or correct the schema file and export again) (#2081).
- `MigrationError.RecordIndex` (and `recordIndex` in the import error report) for a record that failed in bulk import is its position among the entity's records sent for import, also when the records went in more than one batch or were grouped by owner for impersonation. Before, it was the position within the record's batch (#1946).
- `CmtDataWriter` writes each table's `importMode` into the archive's `data_schema.xml`, so an export, or a copy, followed by an import applies the schema file's per-table modes: a table marked `skip` is no longer written, and `create` or `update` is no longer replaced by the import's own mode. A table's own `create`, `update` or `upsert` mode now overrides `ImportOptions.Mode`. Before, the attribute was dropped from the archive. The export still includes the records of a table marked `skip`. `TieredImporter` no longer disables the plugin steps of a table marked `skip`, even when the schema sets `disableplugins="true"` on it and `ImportOptions.RespectDisablePluginsSetting` is on; before, those steps were turned off for the run although the table was never written. The new `MigrationResult.SkippedRecordCount` counts the source records of tables marked `skip`, and `ConsoleProgressReporter` shows them as skipped instead of counting them as imported. An archive without the attribute imports as before (#1950).
- The `TEAM_REFERENCE_NOT_IMPORTED` warning now counts a reference to a team that is in the data but whose write failed (or whose write outcome could not be matched to its records): a team counts as written only by the rule deferred lookups use, the records the entity phase actually wrote. Before, any team in the data counted as written, failed or not. What is sent to Dataverse is unchanged (#2069).
- `ImportOptions.ResolveExternalLookups` is documented as having no effect, and setting it is no longer silent. `TieredImporter` never read it and never called `EntityReferenceMapper`. Lookups to records outside the imported data are still not resolved by name and are handled by the other import rules exactly as if the option were not set. When the option is true, the import now adds one warning with the new code `ImportWarningCodes.ResolveExternalLookupsNotSupported` to `ImportResult.Warnings` and reports it once through the progress reporter. `EntityReferenceMapper` is documented as not used by the importer. The API change is an addition (#2060).
- **Breaking: `TieredImporter` resolves only `systemuser` references through `ImportOptions.UserMappings`.** A `team` reference (in `ownerid` or any other lookup) went through the user mapping: with `UseCurrentUserAsDefault` and `CurrentUserId` it became a `systemuser` reference to the current user, with `DefaultUserId` it kept the type `team` with the default user's id, and a team imported in the same run was not remapped. Now it is mapped like any other record reference (the import's ID mapping, otherwise the source ID) and keeps its type; `Mappings`, `DefaultUserId` and the current-user fallback apply to `systemuser` references only (an entry for a team's id is ignored). With `ImpersonateOwners`, a team-owned record is not impersonated (it was impersonated as `DefaultUserId` when one was set); it is written as the connection's identity. Each entity whose records reference a team the import does not write adds one warning with the new code `ImportWarningCodes.TeamReferenceNotImported` (record count and team names, no IDs) to `ImportResult.Warnings` and reports it through the progress reporter; a record whose team does not exist in the target is rejected by Dataverse (#2038).

## [1.2.2] - 2026-10-30

### Security

- Consume PPDS.Dataverse 1.3.2, carrying `System.Security.Cryptography.Pkcs` 10.0.13 and `System.Security.Cryptography.Xml` 8.0.5 through the migration dependency graph.

### Changed

- Refresh Microsoft.Extensions dependencies to 10.0.13, the MSAL cache extension to 4.90.1, and SourceLink build tooling to 10.0.401. Migration formats and public APIs are unchanged.

## [1.2.1] - 2026-09-12

### Security

- **Patched Dataverse security dependency** — now depends on PPDS.Dataverse 1.3.1, which pins `System.Security.Cryptography.Xml` 8.0.4 for the July 2026 high-severity advisories; the obsolete `NU1903` suppression is removed so future high-severity findings remain visible ([#1402](https://github.com/joshsmithxrm/power-platform-developer-suite/pull/1402)).

### Changed

- **Central SQL client pin is authoritative** — removed the redundant local `Microsoft.Data.SqlClient` override so future repository-wide servicing updates cannot silently bypass PPDS.Migration ([#1334](https://github.com/joshsmithxrm/power-platform-developer-suite/pull/1334)).

## [1.2.0] - 2026-06-17

### Added
- **JSON data export format** — `ExportDataFormat.Json` on `ExportOptions` alongside the default CMT XML. `JsonDataWriter` (streaming `Utf8JsonWriter`) emits a single-file PPDS-native payload mirroring the CMT structure (schema metadata, per-entity typed field values, M2M associations), with `AliasedValue` unwrapping for FetchXML-joined attributes. `ParallelExporter` selects the writer from `options.Format`. File-column binaries are not serialized in JSON v1; use CMT format for binary round-trip (#147, #1059).

## [1.1.0] - 2026-04-26

### Added
- `--filter` option for `data schema` command — filter schema generation to specific entities using SQL-like expressions (#502, #948).

## [1.0.0] - 2026-04-18

First stable release. Consolidates features developed across the `1.0.0-beta.1` through `1.0.0-beta.8` series. Targets `net8.0`, `net9.0`, `net10.0`.

### Added

- **Parallel export** — Configurable degree of parallelism with connection-pool backing.
- **Page-level parallelism for single-entity export** — Large entities (default >5000 records) export in parallel via GUID range partitioning. Auto-scales partition count (2–16) by entity size; threshold configurable via `--page-parallel-threshold` ([#503](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/503)).
- **Tiered import** — Automatic dependency resolution using Tarjan's algorithm; circular-reference detection with deferred field processing.
- **M2M relationship import parallelized** — Associations process in parallel using pool DOP; actual `Current/Total` counts instead of `0/0`. Expected 4–8× throughput improvement ([#196](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/196)).
- **M2M import idempotent** — Duplicate association errors treated as success; re-running imports does not fail on existing associations.
- **Deferred field updates use bulk APIs** — Self-referencing lookup updates use `UpdateMultiple` (~60× improvement, ~8 rec/s → ~500 rec/s) ([#196](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/196)).
- **CMT format compatibility** — Produces and consumes `schema.xml` + `data.zip` matching Configuration Migration Tool conventions. Boolean values export as `True`/`False` ([#181](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/181)); schema preserves `<relationships>` section ([#182](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/182)); M2M export shows progress counts with relationship names ([#184](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/184)).
- **CMT parity — handler framework and state transitions** — Entity handler pipeline (10 built-in handlers covering `SystemUser`, `Activity`, `BusinessUnit`, `Opportunity`, `Incident`, `Quote`, `SalesOrder`, `Lead`, `DuplicateRule`, `Product`). Adds state/status transitions (`SetStateRequest`, `WinOpportunityRequest`, etc.), cascading external lookup resolution, and date shifting (absolute, relative, relativeDaily modes) ([#708](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/708)).
- **CMT type aliases** — `number`, `bigint`, `partylist`, and lookup inference from `lookupentity` attribute ([#187](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/187)).
- **Owner impersonation via `CallerId`** — `--impersonate-owners` executes imports as the mapped target owner; unmapped owners fall back to the service principal ([#37](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/37)).
- **File column export and import** — `notes.documentbody` and other file columns export into a `files/` directory inside the ZIP with metadata (filename, MIME type). Import uploads via chunked 4 MB transfers with source→target ID mapping. Controlled by `IncludeFileData` export option (default off) ([#32](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/32)).
- **Filter feedback in export progress** — Progress output lists applied filter conditions and `(filtered)` suffix per entity; warns when a schema contains an empty `<filter>` element ([#501](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/501)).
- **Schema generation** — From Dataverse metadata with metadata-driven field filtering (include custom fields, exclude system fields).
- **User mapping generator** — Cross-environment migrations match by AAD Object ID or domain.
- **Progress reporting** — `IProgressReporter` with console and JSON output; progress output writes to stderr for clean piping ([#76](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/76)).
- **Per-entity import-mode override** — `EntitySchema` supports an `importMode` attribute ([#37](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/37)).
- **Warnings array in `summary.json`** — `ImportResult.Warnings` captures non-fatal issues (column skipped, bulk not supported, schema mismatch, user-mapping fallback, plugin re-enable failed) ([#271](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/271)).
- **Pool statistics in `summary.json`** — `ImportResult.PoolStatistics` captures throttle/retry metrics (`requestsServed`, `throttleEvents`, `totalBackoffTime`, `retriesAttempted`, `retriesSucceeded`) ([#273](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/273)).
- **Error report v1.1 with execution context** — Adds `executionContext` object (CLI/SDK versions, runtime, platform, import mode, option flags) for reproducibility.
- **Bulk operation probe-once optimization** — Detects entity support for bulk operations by probing 1 record first, reducing wasted records for unsupported entities (e.g. `team`). Per-import-session cache.
- **DI integration** — `AddDataverseMigration()` extension method.
- **Security-first design** — Connection string redaction, no PII in logs.

[Unreleased]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Migration-v1.3.0...HEAD
[1.3.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Migration-v1.2.2...Migration-v1.3.0
[1.2.2]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Migration-v1.2.1...Migration-v1.2.2
[1.2.1]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Migration-v1.2.0...Migration-v1.2.1
[1.2.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Migration-v1.1.0...Migration-v1.2.0
[1.1.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Migration-v1.0.0...Migration-v1.1.0
[1.0.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/releases/tag/Migration-v1.0.0
