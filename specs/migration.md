# Migration

**Status:** Draft
**Last Updated:** 2026-03-25
**Surfaces:** CLI
**Code:** [src/PPDS.Migration/](../src/PPDS.Migration/)

---

## Overview

The migration system provides high-performance data export and import between Dataverse environments. It uses dependency analysis to determine correct import ordering, handles circular references through deferred field processing, and supports the Configuration Migration Tool (CMT) format for interoperability with Microsoft tooling.

The system achieves full parity with Microsoft's Configuration Migration Tool while surpassing it with bulk APIs, automatic dependency analysis, CLI automation, and connection pooling.

### Goals

- **Performance**: Parallel export with entity-level concurrency; parallel import with tier-level and entity-level parallelism; bulk APIs (`CreateMultiple`/`UpdateMultiple`) that are significantly faster than the `ExecuteMultiple` path CMT uses (see `docs/BULK_OPERATIONS_BENCHMARKS.md`)
- **Correctness**: Dependency-aware import ordering via topological sort; deferred fields for circular references; state machine entity transitions via SDK messages
- **Interoperability**: Full CMT format support including date shifting modes, file column data, and schema attributes
- **Resilience**: Entity-specific handlers for special cases; owner preservation; failure cascading

### Non-Goals

- Solution export/import (handled by Dataverse platform)
- Schema migration or table creation (schema must exist in target)
- Incremental/delta export via change tracking (future — #38)
- Checkpoint/resume for interrupted imports (future — #41)
- Schema compare/diff command (future — #42)

---

## Architecture

```
┌─────────────────────────────────────────────────────────────────────────────────┐
│                            Application Layer                                    │
│               (CLI: ppds data export/import, MCP     )                         │
└────────────────────────────────────┬────────────────────────────────────────────┘
                                     │
         ┌───────────────────────────┴───────────────────────────┐
         │                                                       │
         ▼                                                       ▼
┌─────────────────────────────┐              ┌─────────────────────────────────────┐
│        IExporter            │              │           IImporter                  │
│   ParallelExporter          │              │         TieredImporter               │
│  ┌────────────────────────┐ │              │  ┌─────────────────────────────────┐│
│  │ Entity-level parallel  │ │              │  │ Phase 1: Tiered Entity Import   ││
│  │ FetchXML pagination    │ │              │  │ Phase 2: Deferred Field Update  ││
│  │ M2M relationship export│ │              │  │ Phase 3: State Transitions      ││
│  │ File column download   │ │              │  │ Phase 4: M2M Relationship Create││
│  └────────────────────────┘ │              │  └─────────────────────────────────┘│
└──────────────┬──────────────┘              └───────────┬───────────┬─────────────┘
               │                                         │           │
               │                                         │           ▼
               ▼                                         │  ┌─────────────────────┐
┌─────────────────────────────┐                          │  │  Handler Framework  │
│     ICmtSchemaReader        │                          │  │  ┌───────────────┐  │
│     ICmtDataWriter          │                          │  │  │ IRecordFilter │  │
│  ┌────────────────────────┐ │                          │  │  │ IRecordTrans. │  │
│  │ schema.xml parsing     │ │                          │  │  │ IStateTransit.│  │
│  │ data.zip generation    │ │                          │  │  │ IPostImport   │  │
│  │ files/ directory I/O   │ │                          │  │  └───────────────┘  │
│  └────────────────────────┘ │                          │  └─────────────────────┘
└─────────────────────────────┘                          │
                                                         ▼
                                          ┌─────────────────────────────────────┐
                                          │     IDependencyGraphBuilder         │
                                          │     IExecutionPlanBuilder           │
                                          │     EntityReferenceMapper           │
                                          │     StateTransitionCollection       │
                                          └──────────────────┬──────────────────┘
                                                             │
                                                             ▼
                                          ┌─────────────────────────────────────┐
                                          │     IDataverseConnectionPool        │
                                          │     IBulkOperationExecutor          │
                                          └─────────────────────────────────────┘
```

### Components

| Component | Responsibility |
|-----------|----------------|
| `ParallelExporter` | Parallel data extraction with FetchXML pagination and file column download |
| `TieredImporter` | Four-phase import orchestration with dependency ordering |
| `DependencyGraphBuilder` | Builds dependency graph using Tarjan's SCC algorithm |
| `ExecutionPlanBuilder` | Converts graph to executable plan: each table once, and the lookup columns whose values may have to wait |
| `DeferredFieldProcessor` | Sets the lookups that waited for a record written later in the same import |
| `StateTransitionProcessor` | Applies state/status transitions via SetStateRequest or SDK messages |
| `RelationshipProcessor` | Creates M2M associations after all entities exist |
| `EntityReferenceMapper` | Lookup resolution helper (ID mapping, direct ID check, name-based fallback); not used by the importer (#2060) |
| `StateTransitionCollection` | Thread-safe collection of deferred state transition data |
| `SchemaValidator` | Validates export schema against target environment |
| `BulkOperationProber` | Detects per-entity bulk API support |
| `CmtDataReader/Writer` | CMT format serialization including file column data |
| `CmtSchemaReader/Writer` | CMT schema XML handling with date mode and import mode attributes |
| `PluginStepManager` | Retained SDK service. The importer never changes shared registrations. |
| `FileColumnTransferHelper` | Chunked upload/download for file column data (4MB blocks) |
| `DateShifter` | Applies date offset based on schema `dateMode` and export timestamp |

#### Entity-Specific Handlers

| Handler | Implements | Entity | Behavior |
|---------|-----------|--------|----------|
| `SystemUserHandler` | `IRecordFilter` | `systemuser` | Skip SYSTEM, INTEGRATION, and support users (accessmode 3/5) |
| `BusinessUnitHandler` | `IRecordTransformer` | `businessunit` | Map root BU to target's root BU |
| `ActivityPointerHandler` | `IRecordFilter` | `activitypointer` | Skip base type; only concrete activity types are imported |
| `OpportunityHandler` | `IRecordTransformer`, `IStateTransitionHandler` | `opportunity` | Strip state/status; emit `WinOpportunityRequest` or `LoseOpportunityRequest` |
| `IncidentHandler` | `IRecordTransformer`, `IStateTransitionHandler` | `incident` | Strip state/status; emit `CloseIncidentRequest` |
| `QuoteHandler` | `IRecordTransformer`, `IStateTransitionHandler` | `quote` | Strip state/status; emit `WinQuoteRequest` or `CloseQuoteRequest` |
| `SalesOrderHandler` | `IRecordTransformer`, `IStateTransitionHandler` | `salesorder` | Strip state/status; emit `FulfillSalesOrderRequest` or `CancelSalesOrderRequest` |
| `LeadHandler` | `IRecordTransformer`, `IStateTransitionHandler` | `lead` | Strip state/status; emit `QualifyLeadRequest` (suppress side-effect creation) or `SetStateRequest` for disqualified |
| `DuplicateRuleHandler` | `IRecordTransformer`, `IPostImportHandler` | `duplicaterule` | Remap Entity Type Codes; publish via `PublishDuplicateRuleRequest` after import |
| `ProductHandler` | `IRecordFilter`, `IStateTransitionHandler` | `product` | Track failed parents; cascade skip to children; handle product lifecycle state |

### Dependencies

- Depends on: [connection-pooling.md](./connection-pooling.md) for client management
- Depends on: [bulk-operations.md](./bulk-operations.md) for high-throughput import
- Uses patterns from: [architecture.md](./architecture.md) for progress reporting

---

## Specification

### Core Requirements

1. **Parallel export**: Entities exported concurrently with FetchXML pagination; M2M relationships exported per entity; file column data optionally downloaded
2. **Dependency analysis**: Build topologically sorted tiers using Tarjan's SCC algorithm for cycle detection
3. **Four-phase import**: Entity create (respecting tier order), deferred field update, state transitions, M2M relationships
4. **State machine handling**: Strip `statecode`/`statuscode` from create payloads; collect transition data; apply via `SetStateRequest` for normal entities or specialized SDK messages for state machine entities
5. **Entity-specific handlers**: Extensible handler interfaces for record filtering, transformation, state transitions, and post-import actions
6. **External lookup resolution**: Not implemented. `ImportOptions.ResolveExternalLookups` is accepted and has no effect. When it is set, the import reports one `RESOLVE_EXTERNAL_LOOKUPS_NOT_SUPPORTED` warning (#2060)
7. **Date shifting**: Four modes on schema fields — `absolute`, `relative` (weeks), `relativeDaily` (days), `relativeExact` (exact elapsed time)
8. **File column data**: Opt-in export/import of file column binary data with chunked transfer (4MB blocks)
9. **Per-entity import mode**: Schema-level `importMode` attribute overrides global `ImportOptions.Mode`
10. **Owner impersonation**: Clone pooled client per owner group, set `CallerAADObjectId`, execute that owner's records
11. **CMT format compatibility**: Read/write Microsoft Configuration Migration Tool ZIP archives including new schema attributes
12. **Schema validation**: Detect missing columns in target; optionally skip or fail

### Primary Flows

**Export Flow:**

1. **Parse schema**: Read schema.xml via `ICmtSchemaReader.ReadAsync()`
2. **Parallel entity export**: For each entity concurrently via `Parallel.ForEachAsync()`:
   - Acquire pooled client
   - Build FetchXML with fields from schema
   - Execute paginated queries with paging cookies
   - If `IncludeFileData=true` and field type is `file`, download file data via chunked download and store in `files/{entityname}/{recordid}_{fieldname}.bin`
   - Store records in thread-safe collection
3. **Export M2M relationships**: For each entity with M2M relationships:
   - Query intersect entity for associations
   - Filter to exported source records
   - Group by source ID
4. **Write output**. Create data.zip with data.xml, data_schema.xml, files/ and [Content_Types].xml. If a table or relationship fails, skip file downloads. If any requested read fails, leave the destination untouched. Return `Success = false`, `OutputPath = null` and an error for each failure, with its table name. Deliver one error summary through the progress reporter. Use the logger if the reporter is absent or fails.
   - Write a temporary file beside the final target. The folder must allow file creation. Name the folder if it does not. Follow a symbolic link at the output path and leave the link intact. Apply the prior Unix mode before writing. On Windows use `File.Replace` to retain access control.
   - Check cancellation after the writer returns and before moving the file into place. A failed or cancelled write leaves the old destination intact. Remove the temporary file on failure and report the requested output path. Once replacement succeeds, late cancellation or a failed notification cannot reverse the successful result (#2087).
5. **Record export timestamp**: Store `ExportedAt` in data.xml for date shifting calculations

`ExportOptions.MaxRecordsPerEntity` (CLI `--max-records-per-entity`) optionally sets a positive cap on retained primary rows for each entity. The default is unlimited and preserves existing export behavior. Bounded export skips whole-table count queries and GUID partitioning, pages each entity sequentially, and requests no more than its remaining row budget. Continuation requires a nonempty paging cookie; bounded mode refuses unsupported simple paging before the next query because reducing the page size would change its offsets. An over-budget response, an empty page claiming more records, or a full budget with more records fails the export instead of truncating. Any bounded entity failure prevents all artifact writers from running. Relationship schemas and binary/file expansion are rejected before acquiring a pooled client. The cap does not control server response allocation, request duration or payload bytes; callers requiring a byte budget must validate artifacts separately.

**Schema filters (#47).** A table's `<filter>` in the schema limits which of its records are exported. All filters are checked before the first query, in every export and in `data copy`, and the same records are selected whether the table is read sequentially, in partitions or with a cap. The element can contain, as XML or as XML-encoded text:

- one or more FetchXML `<filter>` elements, which must all match;
- one complete `<fetch>` query on that table, as CMT writes it. Its filters are used. Its columns and order are ignored, because the schema names the columns;
- `<condition>` elements directly, with an optional `type` on the schema's own element.

Filters can be nested with `type` `and` (the default) or `or`. A condition has `attribute`, `operator` and at most one of `value`, `valueof` or child `<value>` elements. PPDS passes the operator on, and Dataverse decides whether it is valid for the column; if it is not, the table fails and no archive is written. Anything else is refused with a message that names the table: a second `<filter>` element on the table, an empty filter or group, text or malformed XML, a query on another table, `<link-entity>`, and `<fetch>` settings that limit the result, such as `top` or `page`. Leave out the `<filter>` element to export every record.

**Import Flow:**

1. **Read data**: Load CMT ZIP via `ICmtDataReader.ReadAsync()` (includes file data if present)
2. **Build dependency graph**: Analyze lookup relationships, detect cycles
3. **Build execution plan**: Topological sort into tiers. Each table is in one tier, and the tables of a cycle are in successive tiers, in an order that keeps required lookups in the first write when one exists. List the lookup columns whose values may have to wait
4. **Resolve entity-specific handlers**: Match registered handlers to entities in the import data
5. **Phase 1 — Entity Import** (sequential tiers, parallel within tier):
   - Validate schema against target environment
   - A lookup is required when the target metadata says `SystemRequired`. Dataverse does not enforce the business-required level on SDK writes, and the archive's required flag covers both, so the flag counts only for columns the target metadata does not describe. A table imported in `Update` mode has no required lookups. Rebuild an archive's plan if this changes a requirement.
   - Refuse, before any write, records that refer to each other through required lookups in a cycle, and a required lookup to a record that the plan writes later. The error names the table and column. A null required lookup is sent as it is.
   - Schedule each table once. When a required lookup names a record of the same table, submit parents before their children and confirm each parent first. Keep source IDs and indices when grouping, and report one result for the table.
   - Before any target writes, refuse a shared plug-in disable request on an active table. Skipped tables have no effect. Run with normal logic by removing `disableplugins=true` or explicitly ignoring it in the SDK.
   - For each tier (sequential):
     - For each entity (parallel, default 4):
       - Resolve per-entity import mode (schema attribute -> global fallback)
       - Apply `IRecordFilter` handlers (skip SYSTEM users, activitypointer base type, failed product children)
       - Apply `IRecordTransformer` handlers (remap root BU, remap duplicate rule ETCs, strip state/status for state machine entities)
       - Apply generic state/status stripping for all entities; collect `StateTransitionData` (default `SetStateRequest` path or handler-provided SDK message)
       - Apply date shifting based on schema field `dateMode` and elapsed time since export
       - Hold a lookup value back only when the record it names is written later in this import. Decide per value, not per column. Decide from the record as it is after its transformers, and keep the value for Phase 2. Send every other value in the first write under the rules in Unresolved lookups, including a null, which clears the lookup. Withhold any row with an unresolved required parent even when optional omission is enabled.
       - If `ImpersonateOwners=true`, group records by owner and clone client with `CallerAADObjectId` per group
       - Execute via bulk API with probe fallback
       - Track ID mappings (source -> target)
6. **Phase 2 — Deferred Fields**:
   - For each entity with deferred fields:
     - Set exactly the values that Phase 1 held back, on rows whose first write is confirmed. This is always an update, so a column must be updatable in the target. One that the target accepts only on create stays unset and is listed as a warning. Stripped owner fields and columns the target never accepts are left out, as in the first write.
     - List each update that Dataverse rejects in `ImportResult.Errors`, with the record and the reason.
     - Execute updates (records still in Active/default state — mutable)
7. **Phase 3 — State Transitions**:
   - Consume `StateTransitionCollection` populated in Phase 1
   - For normal entities: apply `SetStateRequest` where statecode/statuscode differ from defaults
   - For state machine entities: execute specialized SDK messages (`WinOpportunityRequest`, `CloseIncidentRequest`, etc.)
   - Check `IsRecordClosed` before executing close messages to avoid double-closing
   - Apply `IPostImportHandler` actions (publish duplicate rules)
8. **Phase 4 — M2M Relationships**:
   - For each M2M relationship (parallel):
     - Map source/target IDs
     - Execute associate requests
     - Handle duplicates as idempotent success
9. Report entity, deferred and link outcomes separately. Uploads run before state transitions and require a confirmed entity write.

### State Machine Entity Handling

The Dataverse platform blocks `SetStateRequest` for certain entity/state combinations and requires specialized SDK messages instead. These are hard mandatory — the platform throws an error if you attempt `SetStateRequest`.

| Entity | Target State | Required SDK Message |
|--------|-------------|---------------------|
| `incident` | Resolved (1), Canceled (2) | `CloseIncidentRequest` |
| `opportunity` | Won (1) | `WinOpportunityRequest` |
| `opportunity` | Lost (2) | `LoseOpportunityRequest` |
| `quote` | Won (2) | `WinQuoteRequest` |
| `quote` | Closed/Lost (3) | `CloseQuoteRequest` |
| `salesorder` | Fulfilled (3) | `FulfillSalesOrderRequest` |
| `salesorder` | Canceled (2) | `CancelSalesOrderRequest` |
| `lead` | Qualified (1) | `QualifyLeadRequest` (suppress side-effect record creation) |

For all other entities, `SetStateRequest` via `UpdateStateAndStatusForEntity` handles state transitions generically.

**Lead qualification specifics:** `QualifyLeadRequest` supports `CreateAccount`, `CreateContact`, and `CreateOpportunity` boolean parameters. During import, all three are set to `false` — the import data includes those records separately if needed. The qualification only transitions the lead's state.

### External Lookup Resolution

**Not wired (#2060).** No import phase calls `EntityReferenceMapper`. `ImportOptions.ResolveExternalLookups` (CLI `--resolve-lookups`) is accepted and currently has no effect. Lookups to records outside the imported data are not resolved by name and are handled by the other import rules (such as filtering, mapping and deferral) exactly as if the option were not set. When it is set, each import adds one `RESOLVE_EXTERNAL_LOOKUPS_NOT_SUPPORTED` warning to `ImportResult.Warnings` and reports it once as progress. The exit code does not change. The rest of this section describes `EntityReferenceMapper` on its own.

The `EntityReferenceMapper` resolves lookup references using a cascading strategy:

1. **ID Mapping** (fastest, no network): Check `IdMappingCollection` for source->target GUID from records imported in this session
2. **Direct ID check** (single retrieve): Query target environment by source GUID — common for standard reference data (roles, currencies) that share GUIDs across orgs
3. **Name-based resolution** (query by primary name field): Query target by entity-specific match field with results cached in `ConcurrentDictionary`

Entity-specific match fields override the default primary name field:

| Entity | Match Field |
|--------|-------------|
| `transactioncurrency` | `isocurrencycode` |
| `businessunit` | `name` (special handling for root BU) |
| `role` | `name` (scoped to root BU) |
| `uom` / `uomschedule` | `name` |
| All others | Primary name field from entity metadata |

Within `EntityReferenceMapper`, `ImportOptions.ResolveExternalLookups` (default: `false`) gates strategies 2 and 3; when `false`, only strategy 1 runs.

**Unresolved lookups (`ImportOptions.SkipUnresolvedLookups`, default `false`).** User mapping takes priority for immediate lookups. A confirmed write supplies the mapped ID. If this import tried to write the referenced row and could not confirm it, the lookup is unresolved. Otherwise the importer sends the source ID, including for rows outside the data, filtered rows, skipped tables and rows still being processed. Dataverse decides whether the source ID exists. An unresolved immediate lookup rejects its row unless the field is optional and omission is enabled. With stop-on-error, a row rejected for an immediate lookup stops the import before any row of its table is sent. A rejection for a deferred lookup stops it after the primary writes and before any deferred update. With continue-on-error, other rows can still be sent.

A deferred lookup is one held back because the record it names is written later. A user with its own mapping is never held back. The deferred update needs a confirmed write of the record that carries the lookup. The record it names follows the rule above: mapped ID when confirmed, unresolved when tried and not confirmed, otherwise the source ID, or the default user for a user this import did not write. Files, state changes, duplicate-rule publishing and outgoing associations require a confirmed source write. If duplicate rows share an ID and one write is unconfirmed, later phases withhold writes for that ID. The importer counts and lists every withheld link. A skipped source table or filtered source row is an expected skip. An unconfirmed source write or unresolved target makes the import unsuccessful. For a role it did not try to write, the importer checks the target by role ID.

For a written record with an unresolved deferred lookup:

- `false` (default): the record fails. No deferred update is sent for it, so none of its deferred lookups is set; its entity-phase write (which never includes deferred lookups) is not undone and stays counted in `RecordsImported`. One `MigrationError` per record (phase `ProcessingDeferredFields`, the record ID in `RecordId`, each unresolved field and referenced ID in the message) goes to `ImportResult.Errors`; the CLI console shows the message, not the record ID, which is in the `--error-report` error file. `ImportResult.UnresolvedLookupFailures` counts them, `Success` is `false` and the CLI exits 2 (`ExitCodes.Failure`, as for any failed record). With `ContinueOnError = false` all deferred lookups are checked before any is written, and the run stops after Phase 1 with one further error giving the number of failed records and the first one's message (the console shows that error and no completion summary; the error report classifies it `UNRESOLVED_LOOKUP`): no deferred lookup is set, no file column is uploaded, no state transition is applied (records inactive in the source stay active in the target), no post-import handler runs (imported duplicate rules are not published) and no M2M association is created. The user fixes the data or sets the option and imports again: in `Upsert` mode the records are written again by their IDs without duplicates, existing associations count as success and records already in their target state are skipped; in `Create` mode a second run fails on records already created and can fail the other records of the same bulk batch.
- `true`: the unresolved lookup is not written (the field is left as the entity phase left it; no null is sent); the record's other deferred lookups are written. Each skipped lookup is one `UNRESOLVED_LOOKUP_SKIPPED` warning in `ImportResult.Warnings` (and the `--error-report` summary), and `ImportResult.UnresolvedLookupsSkipped` and the completion summary count them.

### Date Shifting

Schema fields can declare a `dateMode` attribute that controls how date values are adjusted during import:

| Mode | Behavior | Use Case |
|------|----------|----------|
| `absolute` | Keep original date value (default) | Production migrations, audit-sensitive data |
| `relative` | Shift by whole weeks elapsed since export | Demo data — "meeting next week" stays next week |
| `relativeDaily` | Shift by whole days elapsed since export | Training data — finer granularity than weekly |
| `relativeExact` | Shift by exact elapsed time since export | Test automation — precise relative offsets |

**Calculation:** `ImportTime - ExportedAt` produces the offset. For `relative`, offset is rounded to nearest week. For `relativeDaily`, rounded to nearest day. For `relativeExact`, applied as-is.

The `ExportedAt` timestamp is already stored in `MigrationData`. The `dateMode` attribute is read from the schema field definition and defaults to `absolute` when absent.

CMT compatibility: `absolute`, `relative`, and `relativeDaily` match CMT's `dateMode` attribute exactly. `relativeExact` is a PPDS extension.

### File Column Data

File columns store binary data (documents, images) in Dataverse. Export and import use the chunked transfer API.

**Export:**
- Controlled by `ExportOptions.IncludeFileData` (default: `false`)
- Files stored in ZIP at `files/{entityname}/{recordid}_{fieldname}.bin`
- Field element in data.xml carries metadata: `value="files/account/abc123_myfilecolumn.bin" filename="report.pdf" mimetype="application/pdf"`
- Download via `InitializeFileBlocksDownloadRequest` -> `DownloadBlockRequest` (4MB chunks) until complete

**Import:**
- Upload via `InitializeFileBlocksUploadRequest` -> `UploadBlockRequest` (4MB chunks) -> `CommitFileBlocksUploadRequest`
- Executed after record creation (file must be associated with an existing record)
- Progress reported per file

**Platform constraints:**
- Chunk size: 4MB (4,194,304 bytes) — Dataverse SDK limit
- Default max file size per column: 32MB (`MaxSizeInKB = 32768`)
- Absolute max file size per column: 10GB (`MaxSizeInKB = 10485760`)
- BYOK (self-managed key) orgs: 128MB max per file, no chunking support

### Per-Entity Import Mode

The schema `<entity>` element supports an optional `importMode` attribute:

```xml
<entity name="account" importMode="upsert" />
<entity name="transactioncurrency" importMode="update" />
<entity name="annotation" importMode="skip" />
```

| Mode | Behavior |
|------|----------|
| `create` | Create only; fail if record exists |
| `update` | Update only; fail if record does not exist |
| `upsert` | Create or update (default) |
| `skip` | Do not import this entity |

When not specified, falls back to `ImportOptions.Mode`. The `skip` mode is a PPDS extension not present in CMT (CMT uses `skipupdate` and `forcecreate` boolean attributes; we normalize to a single enum).

Export writes each table's `importMode` into the archive's `data_schema.xml`, so `data copy` and an export followed by an import apply the schema file's modes. Export still reads and writes the records of a table marked `skip`; the import leaves them out, does not disable that table's plugin steps even when `disableplugins` is set on it, and reports its records as skipped rather than imported. An archive without the attribute (as written before PPDS.Migration 1.3.0) imports every table in `ImportOptions.Mode`.

#### Reading per-table and per-field settings

The settings whose misreading changes what is written are read strictly, from a schema file and from the `data_schema.xml` of a data archive alike (`CmtSchemaReader`, which `CmtDataReader` uses): `importMode`, `disableplugins` and `etc` on `<entity>`, and `dateMode` on `<field>`.

- **Value.** Read in any case, with surrounding white space ignored (`importMode=" SKIP "` is `skip`). Any other value is refused, an empty one included: `importMode="skipp"`, `importMode=""`, `disableplugins="ture"`, `dateMode="relativ"`, `etc="1x"`. An empty `etc` is read as no code, as before. Each attribute is checked wherever it is written, whether or not the import uses it (`etc` is checked also on a table that does not disable plugins).
- **Name.** Read only as spelled above. A name that differs from one of them only by case (`importmode`, `ImportMode`, `disablePlugins`, `datemode`, `ETC`) is refused, with the spelling PPDS reads; it is not ignored and not read as the known attribute.
- **Table names.** Each table logical name may appear only once, ignoring case. Repeated definitions are refused even if they have identical settings. Keep one definition with the intended import mode.
- **Unknown attributes.** Any other attribute (CMT's `skipupdate`, `forcecreate` or `updateCompare`, an attribute of a later version, an attribute in another XML namespace) is ignored, as before. No other near-miss is matched.
- **Refusal.** `SchemaAttributeException` (code `Validation.SchemaAttributeInvalid`), thrown while the schema is read, before any record is exported or imported. The message names the table (and the field for `dateMode`), the attribute as written, the spelling PPDS reads, the accepted values and the file that was read (the schema file's path, or the archive's schema entry and, when known, the archive's path). The CLI reports it as that coded error with exit code 3 from `data export`, `data import`, `data copy`, `data analyze` and `schema compare --data`; `data export`, `data copy` and `data import` read the schema (for an archive, only its schema entry, with `CmtDataReader.ReadSchemaAsync`) before they sign in.

Accepted values: `importMode` `create`, `update`, `upsert`, `skip`; `disableplugins` `true`, `false`, `1`, `0`, `yes`, `no`; `dateMode` `absolute`, `relative`, `relativeDaily`, `relativeExact`; `etc` a whole number. Files written by `CmtSchemaWriter` and `CmtDataWriter`, and CMT files, use only these forms and read as before.

### Conflicting user identities

`ppds data users` includes disabled sources and excludes disabled targets. A matching Entra object ID takes priority. An absent or all-zero ID permits a unique domain fallback. With no exact ID match, a domain candidate with a different known ID from the source is a conflict. A source can be ambiguous and conflicted at once. Return partial success (exit 1) for either, count each source once in `notMappedCount`, and retain valid mappings.

Generated XML records the count and a sorted index of conflicted source IDs to detect accidental edits. Keep both attributes on the root. Place each `identityConflict` and `mapping` directly under the root. Reject nested decisions or misplaced markers. Keep one `identityConflict` per conflicted source. Keep the element when adding a sibling `mapping` with a nonempty target system user ID. Alternatively, set `useCurrentUser="true"` on that element to accept the importing identity for this source. This choice takes precedence over general defaults. Regenerate older files and use an importer that understands these markers.

After reading target metadata and before writing data, validate source references in the planned entities. Skip entities marked for exclusion in the loaded schema. This depends on the archive preserving that setting. Reject unresolved or contradictory choices. Both an explicit mapping and an acknowledgement require a writable owner field when deciding ownership. Refuse either choice if owner stripping would discard it. For an acknowledgement, verify the current user against the single target connection and refuse a mismatch with any supplied importer ID. Scope that verified identity to this operation alone. Preserve ordinary fallback behavior for unrelated references.

A lookup to a user with a decision goes in the first write and is never deferred. The reference mapping cannot apply a decision to a nested activity party or a many-to-many membership. Reject those conflicted references when present in the loaded data. An archive that has already lost a recipient list cannot be repaired from the mapping file. A team reference with the same ID as a conflicted user remains a team.

### Owner Impersonation

When `ImportOptions.ImpersonateOwners = true` and `UserMappings` is provided:

1. Group records by mapped owner (target user ID)
2. For each owner group:
   - Clone the pooled `ServiceClient` via `ServiceClient.Clone()` (lightweight copy)
   - Set `CallerAADObjectId` on the clone (preferred over `CallerId` per Microsoft guidance)
   - Execute that owner's records through the clone
   - Dispose the clone
3. Records whose owner cannot be mapped fall back to the import service principal
4. A record owned by a team is not impersonated: it is written as the import identity, with `ownerid` still the team

**User and team references.** Only `systemuser` references use user mappings and configured user fallback. Without a mapping or fallback, an external user keeps its source ID, including in the owner field. Conflicting identities still require explicit resolution. Teams follow the ordinary lookup rules.

**Limitation:** Within a single `CreateMultiple`/`UpdateMultiple` batch, all records execute under the same impersonation context. Records are grouped by owner before batching.

**Prerequisites:**
- Application User must have `prvActOnBehalfOfAnotherUser` privilege
- Target users must exist and be enabled
- `UserMappings` must be provided (generated via `ppds data users`)

### Activity Pointer Handling

Activity entities use polymorphic inheritance — `activitypointer` is the base type, with concrete types (`email`, `phonecall`, `appointment`, `task`, `letter`, `fax`) inheriting from it.

**Rules:**
- `activitypointer` records are never imported directly — the `ActivityPointerHandler` filter skips them
- Only concrete activity types are imported; Dataverse auto-creates the `activitypointer` record
- `activityparty` records are imported as part of the parent activity entity data, not as a separate entity pass
- Activity entities are ordered after their `regardingobjectid` targets in dependency tiers

### Duplicate Rule ETC Remapping

Entity Type Codes (ETCs) are auto-assigned integers that differ between environments. Duplicate rules reference entities by ETC in their conditions.

**The `DuplicateRuleHandler`:**
1. On import, queries `EntityMetadata` in target to build `logicalName -> ETC` mapping
2. Rewrites `baseentitytypecode` and `matchingentitytypecode` on `duplicaterule` records
3. Imports rules in unpublished state
4. After all records are imported (Phase 3 `IPostImportHandler`), publishes rules via `PublishDuplicateRuleRequest`

### Product Hierarchy Failure Cascading

Product families form parent-child hierarchies via `parentproductid`. The `ProductHandler`:

1. Tracks failed product record IDs in a concurrent set during Phase 1
2. Before importing a product, checks if `parentproductid` references a failed product
3. If parent failed, skips the child and adds its ID to the failed set (cascading)
4. Skips dependent entities (`productpricelevel`, `productassociation`, `dynamicproperty`, `dynamicpropertyassociation`) whose product reference is in the failed set
5. Reports cascaded skips distinctly from failures — includes root cause (parent ID) in skip reason

### Surface-Specific Behavior

#### CLI Surface

New and modified flags for `ppds data import`:

| Flag | Type | Default | Description |
|------|------|---------|-------------|
| `--resolve-lookups` | bool | false | Accepted and currently has no effect except one warning that says so (#2060) |
| `--skip-unresolved-lookups` | bool | false | Omit an unresolved optional lookup and report it. Required lookups still fail. With stop-on-error, a row rejected for an immediate lookup stops the import before any row of its table is sent. A rejection for a deferred lookup stops it after the primary writes and before any deferred update. Also applies to `ppds data copy`. |
| `--impersonate-owners` | bool | false | Preserve ownership via CallerId impersonation |
| `--include-file-data` | bool | false | Export: include file column binary data |

Per-entity import mode and date shifting are schema-level attributes — configured in the schema XML, not via CLI flags.

### Constraints

- Import requires schema to exist in target environment
- Bulk API support varies by entity (probed at runtime)
- Standard tables: all-or-nothing per batch; elastic tables: partial success
- M2M associations created only after all entities exist and state transitions are applied
- A lookup to a record written later in the same import must be deferred, unless Dataverse requires it on create. Then the records are ordered, or the import is refused
- State transitions must happen after deferred fields (closed records have read-only fields)
- File column chunk size is 4MB — Dataverse platform constraint
- Owner impersonation requires `prvActOnBehalfOfAnotherUser` privilege
- `QualifyLeadRequest` side-effect creation is suppressed during import
- Within a bulk API batch, all records share the same impersonation context

### Validation Rules

| Field | Rule | Error |
|-------|------|-------|
| Schema entities | At least 1 required | `ArgumentException` |
| Output path | Must be valid file path | `ArgumentException` |
| Import data | Must have schema and entity data | `InvalidDataException` |
| Target environment | Must have entities defined | `SchemaMismatchException` |
| `importMode` attribute | Must be `create`, `update`, `upsert`, or `skip` (any case, surrounding white space ignored); empty is refused; a name differing only by case is refused | `SchemaAttributeException` |
| `dateMode` attribute | Must be `absolute`, `relative`, `relativeDaily`, or `relativeExact` (same rules) | `SchemaAttributeException` |
| `disableplugins` attribute | Must be `true`, `false`, `1`, `0`, `yes`, or `no` (same rules) | `SchemaAttributeException` |
| `etc` attribute | A whole number when not empty; a name differing only by case is refused | `SchemaAttributeException` |
| `ImpersonateOwners` | Requires `UserMappings` to be set | `InvalidOperationException` |

---

## Acceptance Criteria

| ID | Criterion | Test | Status |
|----|-----------|------|--------|
| AC-01 | Export creates valid CMT ZIP archive with schema, data, and content types | `ParallelExporterTests.ExportCreatesValidZipArchive` | 🔲 |
| AC-02 | Import respects tier ordering from dependency analysis | `TieredImporterTests.ImportRespectsTierOrdering` | 🔲 |
| AC-03 | Each table is planned and written once. Only a lookup value naming a record written later waits for Phase 2, checked against what an update may set. Required lookups stay in the first write, and records no order can write are refused before any write | `CycleImportTests`, `CyclePlanTests` | ✅ |
| AC-04 | M2M relationships created after all entities and state transitions | `RelationshipProcessorTests.CreatesAssociationsAfterStateTransitions` | 🔲 |
| AC-05 | `statecode`/`statuscode` stripped from create payloads for all entities | `TieredImporterTests.StripsStateStatusFromCreatePayload` | 🔲 |
| AC-06 | `SetStateRequest` applied in Phase 3 for entities with non-default state | `StateTransitionProcessorTests.AppliesSetStateForNonDefaultState` | 🔲 |
| AC-07 | `WinOpportunityRequest` issued for opportunity with statecode=1 | `OpportunityHandlerTests.EmitsWinOpportunityForStateCodeOne` | 🔲 |
| AC-08 | `LoseOpportunityRequest` issued for opportunity with statecode=2 | `OpportunityHandlerTests.EmitsLoseOpportunityForStateCodeTwo` | 🔲 |
| AC-09 | `CloseIncidentRequest` issued for incident with statecode=1 or 2 | `IncidentHandlerTests.EmitsCloseIncidentForNonActiveState` | 🔲 |
| AC-10 | `WinQuoteRequest` issued for quote with statecode=2 | `QuoteHandlerTests.EmitsWinQuoteForStateCodeTwo` | 🔲 |
| AC-11 | `CloseQuoteRequest` issued for quote with statecode=3 | `QuoteHandlerTests.EmitsCloseQuoteForStateCodeThree` | 🔲 |
| AC-12 | `FulfillSalesOrderRequest` issued for salesorder with statecode=3 | `SalesOrderHandlerTests.EmitsFulfillForStateCodeThree` | 🔲 |
| AC-13 | `CancelSalesOrderRequest` issued for salesorder with statecode=2 | `SalesOrderHandlerTests.EmitsCancelForStateCodeTwo` | 🔲 |
| AC-14 | `QualifyLeadRequest` issued for lead with statecode=1 with `CreateAccount/Contact/Opportunity=false` | `LeadHandlerTests.EmitsQualifyWithSuppressedSideEffects` | 🔲 |
| AC-15 | Lead disqualification (statecode=2) uses `SetStateRequest`, not `QualifyLeadRequest` | `LeadHandlerTests.UsesSetStateForDisqualified` | 🔲 |
| AC-16 | `IsRecordClosed` check prevents double-closing of already-closed records | `StateTransitionProcessorTests.SkipsAlreadyClosedRecords` | 🔲 |
| AC-17 | `SystemUserHandler` skips records with accessmode 3 (support) and 5 (integration) | `SystemUserHandlerTests.SkipsSupportAndIntegrationUsers` | 🔲 |
| AC-18 | `BusinessUnitHandler` maps root BU GUID to target's root BU | `BusinessUnitHandlerTests.MapsRootBusinessUnit` | 🔲 |
| AC-19 | `ActivityPointerHandler` skips `activitypointer` base type records | `ActivityPointerHandlerTests.SkipsBaseTypeRecords` | 🔲 |
| AC-20 | `DuplicateRuleHandler` remaps ETCs using target environment metadata | `DuplicateRuleHandlerTests.RemapsEntityTypeCodes` | 🔲 |
| AC-21 | `DuplicateRuleHandler` publishes rules via `PublishDuplicateRuleRequest` in Phase 3 | `DuplicateRuleHandlerTests.PublishesRulesPostImport` | 🔲 |
| AC-22 | `ProductHandler` cascades skip to children when parent product fails | `ProductHandlerTests.CascadesSkipToChildren` | 🔲 |
| AC-23 | `ProductHandler` reports cascaded skips with root cause parent ID | `ProductHandlerTests.ReportsRootCauseInSkipReason` | 🔲 |
| AC-24 | External lookup resolution: ID mapping checked first (no network call) | `EntityReferenceMapperTests.ResolvesFromIdMappingFirst` | 🔲 |
| AC-25 | External lookup resolution: direct ID check when not in mapping | `EntityReferenceMapperTests.FallsBackToDirectIdCheck` | 🔲 |
| AC-26 | External lookup resolution: name-based query as final fallback | `EntityReferenceMapperTests.FallsBackToNameBasedQuery` | 🔲 |
| AC-27 | External lookup resolution: results cached (same target queried at most once) | `EntityReferenceMapperTests.CachesResolvedLookups` | 🔲 |
| AC-28 | External lookup resolution: `transactioncurrency` matched by `isocurrencycode` | `EntityReferenceMapperTests.MatchesCurrencyByIsoCode` | 🔲 |
| AC-29 | Date shifting: `absolute` mode preserves original date value | `DateShifterTests.AbsolutePreservesOriginalDate` | 🔲 |
| AC-30 | Date shifting: `relative` mode shifts by whole weeks since export | `DateShifterTests.RelativeShiftsByWeeks` | 🔲 |
| AC-31 | Date shifting: `relativeDaily` mode shifts by whole days since export | `DateShifterTests.RelativeDailyShiftsByDays` | 🔲 |
| AC-32 | Date shifting: `relativeExact` mode shifts by exact elapsed time | `DateShifterTests.RelativeExactShiftsByExactTime` | 🔲 |
| AC-33 | File column export: files stored in `files/{entity}/{recordid}_{field}.bin` in ZIP | `CmtDataWriterTests.WriteAsync_WithFileData_CreatesFilesDirectoryInZip` | ✅ |
| AC-34 | File column export: field element carries `filename` and `mimetype` attributes | `CmtDataWriterTests.WriteAsync_FileColumnValue_WritesMetadataAttributes` | ✅ |
| AC-35 | File column import: chunked upload via 4MB blocks | `FileColumnTransferHelperTests.UploadsInFourMegabyteChunks` | ✅ |
| AC-36 | File column export disabled by default (`IncludeFileData=false`) | `ExportOptionsTests.IncludeFileData_DefaultsFalse` | ✅ |
| AC-37 | Per-entity `importMode` attribute overrides global mode | `TieredImporterTests.PerEntityModeOverridesGlobal` | 🔲 |
| AC-38 | Per-entity `importMode="skip"` excludes entity from import | `TieredImporterTests.SkipModeExcludesEntity` | 🔲 |
| AC-39 | Owner impersonation: records grouped by owner, clone per group with `CallerAADObjectId` | `TieredImporterTests.ImpersonatesViaClonePerOwnerGroup` | 🔲 |
| AC-40 | Owner impersonation: unmapped owners fall back to service principal | `TieredImporterTests.FallsBackToServicePrincipalForUnmappedOwner` | 🔲 |
| AC-41 | Progress reports phase (1-4), entity, record counts, rate, and ETA | `ProgressReporterTests.ReportsAllFourPhases` | 🔲 |
| AC-42 | Schema validation detects missing columns and reports | `SchemaValidatorTests.DetectsMissingColumns` | 🔲 |
| AC-43 | Bulk fallback works for unsupported entities | `BulkOperationProberTests.FallsBackForUnsupportedEntities` | 🔲 |
| AC-44 | Single-entity export uses GUID range partitioning when record count exceeds threshold | `ParallelExporterPartitionTests.UsesPartitioningAboveThreshold` | ✅ |
| AC-45 | Single-entity export uses sequential paging when record count is below threshold | `ParallelExporterPartitionTests.UsesSequentialBelowThreshold` | ✅ |
| AC-46 | GUID partitions cover full space without gaps or overlaps | `GuidPartitionerTests.PartitionsCoverFullGuidSpace` | ✅ |
| AC-47 | Each partition runs on its own pooled connection independently | `ParallelExporterPartitionTests.UsesPartitioningAboveThreshold` | ✅ |
| AC-48 | Progress aggregates across all partitions for a single entity | `ParallelExporterPartitionTests.ProgressAggregatesAcrossPartitions` | ✅ |
| AC-49 | Export progress reports include `FilterApplied` flag per entity | `ProgressEventArgsTests.FilterApplied_DefaultsFalse` | ✅ |
| AC-50 | Export progress shows "(filtered)" suffix when entity has FetchXmlFilter | `ConsoleProgressReporterTests.Report_ExportWithFilter_ShowsFilteredSuffix` | ✅ |
| AC-51 | Export logs filter description on first progress report for filtered entity | `ConsoleProgressReporterTests.Report_ExportWithFilter_ShowsFilterDescription` | ✅ |
| AC-52 | A schema `<filter>` that is empty, malformed, unsupported or on another table stops the export before any query and writes nothing; a valid one selects the same records in every form and every read mode | `ParallelExporterSchemaFilterTests.FilterThatCannotBeApplied_StopsTheExportBeforeAnyQuery`, `EveryFormAndEveryWayOfReading_SelectsTheSameRecords` | ✅ |
| AC-53 | An opt-in positive per-entity export row cap skips count/partition reads, bounds each sequential request by remaining rows, requires a nonempty cookie before continuation, fails closed on row/paging overflow or any entity failure before artifact writing, and rejects declared relationship/binary expansion and fragment-based projection/join expansion before any pool access; CLI parsing preserves the unlimited default and rejects nonpositive caps. | `ParallelExporterBoundedTests.BoundedPagingHonorsRemainingBudget`, `BoundedContinuationWithoutCookieIsRefusedBeforeNextQuery`, `BoundedFilterExpansionRejectedBeforePoolAccess`, `BoundedFailureNeverWritesArtifact`, `OneBoundedEntityFailurePreventsAllWriting`, `BoundedFailureDoesNotInvokeJsonWriter`, `RowBudgetIsPerEntity`, `ExpansionRejectedBeforePoolAccess`; `ExportCommandTests.Parse_MaxRecordsPerEntity_ValidatesPositiveNullableCap` | ✅ |
| AC-54 | An unresolved deferred lookup fails its record by default (no deferred update sent for it, error in the result, `Success=false`, CLI exit 2; a lookup is unresolved when this import tried to write the record it names and could not confirm it, while one to a filtered record is sent; a record the import did not write gets no deferred update, and one whose write could not be attributed has each deferred lookup listed as a warning; with `ContinueOnError=false` no deferred lookup is written); with `SkipUnresolvedLookups=true` only that lookup is left unset and each one is listed and counted; immediate lookups use the user mapping first, then the confirmed ID, fail on attempted writes without confirmation, and otherwise retain the source ID; `data import` and `data copy` default `--skip-unresolved-lookups` to off | `UnresolvedLookupTests`, `UnresolvedLookupReportingTests`, `ImportCommandTests.SkipUnresolvedLookups_IsOffByDefault_AndCanBeTurnedOn`, `CopyCommandTests.SkipUnresolvedLookups_IsOffByDefault_AndCanBeTurnedOn`, `ImportCommandTests.ExitCode_FailedImportIsTwo` | ✅ |
| AC-55 | `ResolveExternalLookups` is accepted and has no effect on filtering, mapping, deferral or the import outcome. When set, each import adds one result warning and reports one progress message. When not set, neither appears. The CLI help says it has no effect | `ResolveExternalLookupsTests`, `ImportCommandTests.ResolveLookups_HelpSaysItHasNoEffect_AndNoLongerPromisesResolution` | ✅ |
| AC-56 | Read and report disabled source users separately. Only enabled targets are eligible. Prefer exact Entra ID matches. Treat all-zero IDs as missing. A domain match between different known IDs is a conflict. | `UserMappingGeneratorTests.GenerateAsync_ReadsDisabledSourceUsers_ButOnlyEnabledTargetUsers`, `UserMappingGeneratorTests.DisabledSource_ExactEntraMatchWinsOverDifferentIdentityWithReusedDomain`, `UserMappingGeneratorTests.ReusedDomain_OneMissingEntraId_MatchesUniqueDomain`, `UserMappingGeneratorTests.ReusedDomain_DifferentNonemptyEntraIds_NoWrongAssignment` | ✅ |
| AC-57 | Return exit 1 for ambiguity or conflict and keep valid mappings. Count each source once in `notMappedCount`. For `data import --user-mapping`, report how many would default to the importer in text and JSON (`defaultToImporterCount`), excluding all conflicts. | `UsersCommandDisabledUsersTests.MixedOutcomes_CountOnce_KeepAmbiguityAndMarkDomainOnlyPairs`, `UsersCommandDisabledUsersTests.MixedOutcomes_AmbiguousConflictIsExcludedFromDefaultCountOnce`, `UserMappingGeneratorTests.MixedSources_WriteOneMarkerPerConflictedSource_AndKeepOrdinaryDefaults` | ✅ |
| AC-58 | Refuse unresolved references before any write. For each affected source require an explicit target or acknowledgement of the verified importer. Reject misplaced decisions, stale callers and choices that cannot be applied. | `UserMappingReaderTests.ReadAsync_RejectsMisplacedConflictDecisions`, `TieredImporterTests.IdentityConflict_StopsBeforeAnyWrites`, `TieredImporterTests.IdentityConflict_OnlyAffectedUsersRequireResolution`, `TieredImporterTests.IdentityConflict_RefusesWhenTheChoiceCannotBeHonored`, `TieredImporterTests.IdentityConflict_SavedMappingBlocksImportUntilAcknowledged` | ✅ |
| AC-59 | Publish an export only after all reads and the write succeed. Preserve the prior file on failure or cancellation before replacement. Keep a published result despite late cancellation or notification errors. Report each failed table and write one CLI JSON result on returned failure. Stop copy before target resolution on failure or cancellation. | `ParallelExporterFailedTableTests`, `ExportCommandFailureTests`, `CopyCommandTests` | ✅ |
| AC-60 | An `importMode`, `disableplugins`, `etc` or `dateMode` value PPDS cannot read, or one of those names written in another case, is refused with `SchemaAttributeException` when a schema file or archive is read, before any record is exported or imported; a value in another case or with surrounding spaces is read; unknown attributes are ignored; released-format files read as before | `SchemaAttributeRulesTests` (PPDS.Migration.Tests), `SchemaAttributeRefusalTests` (PPDS.Cli.Tests) | ✅ |
| AC-61 | Reject duplicate table names in schemas and archives before sign-in or requests, regardless of case or order. | `SchemaAttributeRulesTests`, `SchemaAttributeRefusalTests` (#2110) | ✅ |
| AC-62 | With `ContinueOnError=false`, no table is started after a table with a rejected or unconfirmed row. The rows of the tables not started are counted as not attempted, `TABLES_NOT_STARTED` names them, and a lookup that waits for one of those rows is reported as unresolved while the other written rows get their later steps. (#2312) | `StopOnErrorTests` | ✅ |
| AC-63 | An import or copy with a decimal, floating point or currency value that has more decimal places than the target keeps is refused with `ImportRefusedException` (`NumberWouldBeRounded`) before the first write, naming the table, column and record. Dataverse would round the number and report success. The places come from the column, or for a currency column from the column, the organization or the record's currency; the fewest of any currency count if that currency is missing from the data or the target, if the import sets it only after the amount, or if the import may leave it out. A floating point value that Dataverse returned at the column's places is accepted. Without decimals in any currency value, neither the organization nor the currencies are read. | `DecimalPlacesTests` (#2330) | ✅ |

### Edge Cases

| Scenario | Input | Expected Output |
|----------|-------|-----------------|
| Self-referential entity | account with parentaccountid | Set in Phase 2 when the parent is in the same import, otherwise in the first write |
| Mutual reference | A->B, B->A | Successive tiers. A's lookups to B wait for Phase 2, and B's lookups to A go in the first write |
| No dependencies | 3 independent entities | All in Tier 0, parallel import |
| Missing target column | Export has field X, target missing | `SchemaMismatchException` or warning |
| Duplicate M2M | Same association twice | Second treated as success |
| Record already closed | Opportunity already Won in target | `IsRecordClosed` returns true, skip transition |
| State machine entity with state=0 | Active opportunity | No state transition needed, no SDK message |
| Lead disqualified (state=2) | Lead with statecode=2 | `SetStateRequest`, not `QualifyLeadRequest` |
| Product parent fails, 5 children | Parent create fails | All 5 children skipped with root cause |
| External lookup to nonexistent record | Currency "XYZ" missing | Block the row by default. Only an explicitly optional omission may proceed with a warning. |
| Lookup to a record this import does not write | `parentaccountid` -> account not exported, filtered out or in a skipped entity | Sent with the source ID, with or without `SkipUnresolvedLookups`. Dataverse accepts or rejects it |
| Deferred lookup to a record whose first write failed or was not confirmed | `parentaccountid` -> account in the same import (even if it exists in the target) | Record fails, none of its deferred lookups set (default); with `SkipUnresolvedLookups=true` the lookup is left unset and listed as `UNRESOLVED_LOOKUP_SKIPPED` |
| File column on BYOK org | 128MB limit, no chunking | Single block upload; fail if file > 128MB |
| No dateMode attribute | Field without `dateMode` | Treated as `absolute` (default) |
| Misspelled importMode | `importMode="skipp"`, `importMode=""` or `importmode="skip"` | `SchemaAttributeException` naming the table; nothing exported or imported |
| importMode="skip" on all entities | All entities skipped | Return success with 0 counts |

---

## Core Types

### Handler Interfaces

Each concern is a separate interface. A handler class implements only the interfaces it needs.

```csharp
public interface IRecordFilter
{
    bool CanHandle(string entityLogicalName);
    bool ShouldSkip(Entity record, ImportContext context);
}

public interface IRecordTransformer
{
    bool CanHandle(string entityLogicalName);
    Entity Transform(Entity record, ImportContext context);
}

public interface IStateTransitionHandler
{
    bool CanHandle(string entityLogicalName);
    StateTransitionData? GetTransition(Entity record, ImportContext context);
}

public interface IPostImportHandler
{
    bool CanHandle(string entityLogicalName);
    Task ExecuteAsync(string entityLogicalName, ImportContext context, CancellationToken cancellationToken);
}
```

### StateTransitionCollection

Thread-safe collection populated in Phase 1, consumed in Phase 3.

```csharp
public class StateTransitionCollection
{
    public void Add(string entityName, Guid recordId, StateTransitionData data);
    public IReadOnlyList<StateTransitionData> GetTransitions(string entityName);
    public IEnumerable<string> GetEntityNames();
    public int Count { get; }
}

public class StateTransitionData
{
    public string EntityName { get; init; }
    public Guid RecordId { get; init; }
    public int StateCode { get; init; }
    public int StatusCode { get; init; }
    public string? SdkMessage { get; init; }        // null = SetStateRequest
    public Dictionary<string, object>? MessageData { get; init; }
}
```

### EntityReferenceMapper

Lookup resolution with cascading strategy and caching. Not used by the importer (#2060).

```csharp
public class EntityReferenceMapper
{
    public EntityReferenceMapper(
        IdMappingCollection idMappings,
        IDataverseConnectionPool pool,
        ImportOptions options);

    public async Task<Guid?> ResolveAsync(
        string targetEntityName, Guid sourceId,
        CancellationToken cancellationToken);
}
```

### DateShifter

Applies date offset based on schema field mode and elapsed time since export.

```csharp
public static class DateShifter
{
    public static DateTime? Shift(DateTime? value, DateMode mode, TimeSpan elapsed);
}

public enum DateMode { Absolute, Relative, RelativeDaily, RelativeExact }
```

### FileColumnTransferHelper

Chunked upload/download for file column binary data.

```csharp
public class FileColumnTransferHelper
{
    public async Task<byte[]> DownloadAsync(
        string entityName, Guid recordId, string fieldName,
        CancellationToken cancellationToken);

    public async Task UploadAsync(
        string entityName, Guid recordId, string fieldName,
        byte[] data, string fileName, string mimeType,
        CancellationToken cancellationToken);
}
```

### IExporter

Entry point for data extraction ([`Export/IExporter.cs`](../src/PPDS.Migration/Export/IExporter.cs)).

```csharp
public interface IExporter
{
    Task<ExportResult> ExportAsync(string schemaPath, string outputPath,
        ExportOptions? options = null, IProgressReporter? progress = null,
        CancellationToken cancellationToken = default);
}
```

### IImporter

Entry point for data import ([`Import/IImporter.cs`](../src/PPDS.Migration/Import/IImporter.cs)).

```csharp
public interface IImporter
{
    Task<ImportResult> ImportAsync(string dataPath,
        ImportOptions? options = null, IProgressReporter? progress = null,
        CancellationToken cancellationToken = default);

    Task<ImportResult> ImportAsync(MigrationData data, ExecutionPlan plan,
        ImportOptions? options = null, IProgressReporter? progress = null,
        CancellationToken cancellationToken = default);
}
```

### IDependencyGraphBuilder

Analyzes entity relationships for import ordering ([`Analysis/IDependencyGraphBuilder.cs`](../src/PPDS.Migration/Analysis/IDependencyGraphBuilder.cs)).

```csharp
public interface IDependencyGraphBuilder
{
    DependencyGraph Build(MigrationSchema schema);
}
```

### IExecutionPlanBuilder

Creates executable import plan ([`Analysis/IExecutionPlanBuilder.cs`](../src/PPDS.Migration/Analysis/IExecutionPlanBuilder.cs)).

```csharp
public interface IExecutionPlanBuilder
{
    ExecutionPlan Build(DependencyGraph graph, MigrationSchema schema);
}
```

### ExecutionPlan

Ordered import strategy with deferred fields and state transition awareness.

```csharp
public class ExecutionPlan
{
    public IReadOnlyList<ImportTier> Tiers { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<string>> DeferredFields { get; }
    public IReadOnlyList<RelationshipSchema> ManyToManyRelationships { get; }
}
```

### IProgressReporter

Migration-specific progress with metrics ([`Progress/IProgressReporter.cs`](../src/PPDS.Migration/Progress/IProgressReporter.cs)).

```csharp
public interface IProgressReporter
{
    string OperationName { get; set; }
    void Report(ProgressEventArgs args);
    void Complete(MigrationResult result);
    void Error(Exception exception, string? context = null);
    void Reset();
}
```

`MigrationPhase` enum extended: `Analyzing`, `Exporting`, `Importing`, `ProcessingDeferredFields`, `ApplyingStateTransitions`, `ProcessingRelationships`, `UploadingFiles`, `Complete`, `Error`

### Usage Pattern

```csharp
// Import with CMT parity features
var importer = serviceProvider.GetRequiredService<IImporter>();
var importResult = await importer.ImportAsync(
    "data.zip",
    new ImportOptions
    {
        Mode = ImportMode.Upsert,
        ImpersonateOwners = true,
        UserMappings = userMappings,
        BypassCustomPlugins = CustomLogicBypass.Synchronous,
    },
    new ConsoleProgressReporter());

// Export with file data
var exporter = serviceProvider.GetRequiredService<IExporter>();
var exportResult = await exporter.ExportAsync(
    "schema.xml",
    "data.zip",
    new ExportOptions { IncludeFileData = true },
    new ConsoleProgressReporter());
```

---

## CMT Format

The Configuration Migration Tool format is a ZIP archive containing XML files.

### Archive Structure

```
data.zip
+-- [Content_Types].xml      # OpenXML content types manifest
+-- data.xml                 # Entity records and M2M relationships
+-- data_schema.xml          # Schema: entities, fields, relationships
+-- files/                   # File column binary data (optional)
    +-- {entityname}/
        +-- {recordid}_{fieldname}.bin
```

### Schema XML (data_schema.xml)

```xml
<entities version="1.0" timestamp="2026-01-23T10:30:00Z">
  <entity name="account" displayname="Account" etc="1"
          primaryidfield="accountid" primarynamefield="name"
          disableplugins="false" importMode="upsert">
    <fields>
      <field displayname="Name" name="name" type="string"/>
      <field displayname="Scheduled Start" name="scheduledstart" type="datetime"
             dateMode="relative"/>
      <field displayname="Parent" name="parentaccountid" type="lookup"
             lookupType="account"/>
      <field displayname="Logo" name="entityimage" type="filedata"/>
    </fields>
    <relationships>
      <relationship name="systemuserroles" manyToMany="true"
                    relatedEntityName="role" m2mTargetEntity="role"
                    m2mTargetEntityPrimaryKey="roleid"/>
    </relationships>
    <!-- Optional. Leave it out to export every record. -->
    <filter>
      <filter type="and">
        <condition attribute="statecode" operator="eq" value="0"/>
      </filter>
    </filter>
  </entity>
</entities>
```

### Data XML (data.xml)

```xml
<entities timestamp="2026-01-23T10:30:00Z">
  <entity name="account" displayname="Account">
    <records>
      <record id="00000000-0000-0000-0000-000000000001">
        <field name="accountid" value="00000000-0000-0000-0000-000000000001"/>
        <field name="name" value="Contoso"/>
        <field name="statecode" value="0"/>
        <field name="statuscode" value="1"/>
        <field name="parentaccountid" value="00000000-0000-0000-0000-000000000002"
               lookupentity="account" lookupentityname="Parent Corp"/>
        <field name="entityimage" value="files/account/00000001_entityimage.bin"
               filename="logo.png" mimetype="image/png"/>
      </record>
    </records>
    <m2mrelationships>
      <m2mrelationship sourceid="..." targetentityname="role"
                       m2mrelationshipname="systemuserroles">
        <targetids>
          <targetid>00000000-0000-0000-0000-000000000003</targetid>
        </targetids>
      </m2mrelationship>
    </m2mrelationships>
  </entity>
</entities>
```

#### Value formats

Each value of the types below is written and read in one format per column type, independent of the machine's culture (#1943). `CmtDataReader` refuses an archive holding such a value in another form, or a number outside its type's range, with `ArchiveValueFormatException` (`Validation.ArchiveValueInvalid`) before returning any record; the message names the table, the column (for a record id, `id`; for a many-to-many id, the relationship) and the record's position among the table's records (for a many-to-many id, the entry's position among the table's `m2mrelationship` entries), and repeats no id. `data import` and `data copy` stop with exit code 2 and that message, and write no record; they do not yet report the code (#2118).

| Column type (schema `type`) | Format | Example |
|---|---|---|
| `integer`, `int`, `number`, `bigint`; `picklist`, `optionsetvalue`, `optionset`, `state`, `status` | Optional sign and digits. A leading U+2212 minus sign is read as `-` (earlier PPDS versions wrote it under some cultures) | `-42` |
| `decimal`, `money` | Optional sign and digits with an optional fractional part after `.`. No group separators or exponent. Must fit a .NET decimal exactly. Extra trailing fractional zeros are allowed. `CmtDataReader` returns `money` as `Money`, which Dataverse requires to store the amount. | `-1234.5` |
| `float`, `double` | As `decimal`, with an optional exponent; finite, and not a non-zero literal that underflows to 0 | `1E-05` |
| `boolean`, `bool` | `True`, `False` (any case), `1`, `0` | `True` |
| `datetime` | `yyyy-MM-ddTHH:mm:ss`, up to seven fraction digits, and a zone `Z` or `+hh:mm`/`-hh:mm`; read as that instant in UTC. A value Dataverse returns without a zone (date-only and time-zone-independent columns) is written with its own date and time and `Z`, in XML and JSON, whatever the zone of the exporting machine | `2026-01-15T09:30:00.0000000Z` |
| `guid`, `uniqueidentifier` | 8-4-4-4-12 hexadecimal digits, optionally in braces | `00000000-0000-0000-0000-000000000001` |
| `entityreference`, `lookup`, `customer`, `owner` | The id, as for `guid`, in `value` (or the element's text), and the table in `lookupentity` (required) | `value="00000000-0000-0000-0000-000000000002" lookupentity="account"` |
| Record `id`; many-to-many `sourceid` and `targetid` | As for `guid` | |
| `string`, `memo`, `nvarchar` | The text as written | |

The schema's type decides the format. A `type` on the field itself counts only when the schema has no type from this table for the column, or has a text type. Values marked as lookups are never repeated in an error. White space around an id, a trailing line break included, is refused, and so is a blank `lookupentity`.

Other types are not covered by this table: `file` carries the path of the file in the archive; party-list and multi-select values do not yet round-trip (#2117), and a value of an unknown type is kept as text.

### Format Interfaces

| Interface | Implementation | Purpose |
|-----------|----------------|---------|
| `ICmtSchemaReader` | `CmtSchemaReader` | Parse schema.xml (including `dateMode`, `importMode`, `filedata` type) |
| `ICmtSchemaWriter` | `CmtSchemaWriter` | Generate schema.xml |
| `ICmtDataReader` | `CmtDataReader` | Read data.zip archive (including `files/` directory) |
| `ICmtDataWriter` | `CmtDataWriter` | Write data.zip archive (including `files/` directory) |

---

## Error Handling

### Error Types

| Error | Condition | Recovery |
|-------|-----------|----------|
| `SchemaMismatchException` | Column in export missing from target | Use `SkipMissingColumns=true` to continue |
| `ImportRefusedException` (`NumberWouldBeRounded`) | The target keeps fewer decimal places than a number has | Round the number in the source, raise the precision in the target, or do what the message says about the record's currency |
| `ImportException` | Record-level failure | Captured in `ImportResult.Errors` |
| `StateTransitionException` | Close/qualify message fails | Captured in errors; `ContinueOnError` controls behavior |
| `PoolExhaustedException` | Connection pool depleted | Reduce `MaxParallelEntities` |
| `FileUploadException` | File column upload fails | Captured in errors; record created, file attachment failed |
| Throttle (service protection) | Rate limit hit | Automatic retry via connection pool |

### Recovery Strategies

- **Schema mismatch**: Set `SkipMissingColumns=true` to warn and continue
- **Record failure**: Set `ContinueOnError=true` to process remaining records. With `false`, a table with a rejected or unconfirmed row is the last one started: tables of the same tier that are already being written finish, and no other table is written. The rows of those tables count as not attempted, and the warning `TABLES_NOT_STARTED` names the tables. A written row whose lookup waits for a row of those tables is reported and gets none of its deferred lookups; every other written row still gets its later steps. An unresolved lookup to a row that was rejected or unconfirmed still stops the import before the later phases. When a table ends with an exception, or a row is rejected without `ContinueOnError` in a table that Dataverse cannot write in bulk, the import ends there without later phases, and the tables it did not reach are counted and named in the same way
- **User reference missing**: Provide `UserMappings` or enable `UseCurrentUserAsDefault`
- **State transition failure**: Record exists in default state; the error, with the record and reason, is in `ImportResult.Errors` and sent to `ErrorCallback`; the import is not a success; can be retried manually
- **Rejected association**: the record exists without the link; the error, with the record and reason, is in `ImportResult.Errors` and sent to `ErrorCallback`; the import is not a success, and `data import` and `data copy` exit 2. With `ContinueOnError=false` the first rejection stops the import with an error that does not name the record
- **Deferred lookup unresolved**: by default the record fails and none of its deferred lookups is set (with `ContinueOnError=false` the run stops after Phase 1, so state transitions, file uploads, post-import handlers and M2M associations are not applied either); fix the data or set `SkipUnresolvedLookups=true` (which leaves that lookup unset and lists it as a warning) and re-run in `Upsert` mode
- **Product parent failure**: Children automatically skipped; re-import after fixing parent

### Warning Collection

Non-fatal issues are collected via `IWarningCollector` ([`Progress/IWarningCollector.cs`](../src/PPDS.Migration/Progress/IWarningCollector.cs)):

| Code | Condition |
|------|-----------|
| `BULK_NOT_SUPPORTED` | Entity fell back to individual operations |
| `COLUMN_SKIPPED` | Column in source but not in target |
| `USER_MAPPING_FALLBACK` | User reference fell back to current user |
| `LINK_SOURCE_SKIPPED` | Link withheld because its source row was filtered or its source table was skipped. |
| `REFERENCES_NOT_SENT` | Association withheld because an endpoint was unresolved. |
| `LATER_PHASES_SKIPPED` | Later effects withheld pending verification of ambiguous or unconfirmed outcomes. |
| `LOOKUP_RESOLVED_BY_NAME` | Not emitted, because the importer does not resolve external lookups by name (#2060) |
| `UNRESOLVED_LOOKUP_SKIPPED` | Optional lookup omitted because `SkipUnresolvedLookups=true`, or, whatever the option, because the outcome of the record's entity-phase write could not be matched to its records, or because a lookup that had to wait can be set only on create (one per lookup) |
| `RECORD_SKIPPED_CASCADE` | Record skipped due to parent failure |
| `STATE_TRANSITION_SKIPPED` | Record already in target state |
| `FILE_UPLOAD_FAILED` | File attachment failed but record was created |
| `BYOK_FILE_LIMIT` | File exceeds 128MB BYOK limit |
| `TEAM_REFERENCE_NOT_IMPORTED` | Records reference a team the import does not write; sent with the source team id (one per entity: record count and team names, no ids) |
| `RESOLVE_EXTERNAL_LOOKUPS_NOT_SUPPORTED` | `ResolveExternalLookups` was set and had no effect (one per import) |

### Edge Cases

| Scenario | Expected Behavior |
|----------|-------------------|
| Empty data file | Return success with 0 counts |
| All records fail | Return with `Success=false`, errors populated |
| Circular reference group | Tables in successive tiers; values naming a record written later are set in Phase 2 |
| Duplicate M2M association | Treated as idempotent success (error code 0x80040237) |
| Missing lookup target | Error recorded, `ContinueOnError` controls behavior |
| Double-close attempt | `IsRecordClosed` prevents; warning emitted |
| File column with no data in archive | Field skipped with warning |

---

## Design Decisions

### Why Four-Phase Import?

**Context:** The original three-phase pipeline (entity import, deferred fields, M2M) does not account for state transitions. State machine entities require specialized SDK messages that may reference records from other entities. Deferred field updates must happen while records are still in their Active/default state (closed records have read-only fields).

**Decision:** Four-phase pipeline: Entity Import -> Deferred Fields -> State Transitions -> M2M Relationships.

**Alternatives considered:**
- State transitions per-entity at end of Phase 1: Fails when close messages reference records from later tiers
- State transitions before deferred fields: Fails because closed records have read-only fields that deferred updates need to modify

**Consequences:**
- Positive: All records exist before any cross-entity state transitions
- Positive: All lookups resolved while records are still mutable
- Positive: State transitions happen on fully-formed records
- Negative: One additional pass over imported data

### Why Separate Handler Interfaces?

**Context:** Entity-specific import behavior spans multiple concerns: filtering, transformation, state transitions, post-import actions. A single god-interface forces handlers to stub out methods they don't need.

**Decision:** Four focused interfaces: `IRecordFilter`, `IRecordTransformer`, `IStateTransitionHandler`, `IPostImportHandler`. A handler class implements only what it needs.

**Alternatives considered:**
- Single `IEntityImportHandler` with all methods: Forces stub implementations; harder to test
- Middleware pipeline pattern: Over-engineered for a fixed set of concerns with known ordering

**Consequences:**
- Positive: `SystemUserHandler` is 10 lines (only `IRecordFilter`), not 50 with stubs
- Positive: Each interface testable in isolation
- Positive: New concern types addable without modifying existing interfaces
- Negative: Handler registration requires scanning multiple interface types

### Why Generic State Handling in Orchestrator?

**Context:** ~95% of entities use the same `SetStateRequest` path. Only ~5 entities need specialized SDK messages.

**Decision:** The `TieredImporter` orchestrator owns generic state/status stripping and `SetStateRequest` logic. Entity-specific handlers only registered for the exceptions (opportunity, incident, quote, salesorder, lead).

**Alternatives considered:**
- Default handler registered for all entities: Phantom registrations for hundreds of entities that don't need them
- Every entity must have a handler: Busywork with no benefit

**Consequences:**
- Positive: Handlers stay lean and exceptional
- Positive: No maintenance of handler registrations for standard entities
- Negative: Two code paths (orchestrator generic + handler override) — must be clearly documented

### Why Cascading Lookup Resolution?

**Context:** Cross-environment imports fail when lookup targets exist in the target but with different GUIDs.

**Decision:** Three-strategy cascade in `EntityReferenceMapper`: ID mapping (no network) -> direct ID check -> name-based query. Results cached per target record. The importer does not call it yet, so the option has no effect (#2060).

**Alternatives considered:**
- Pluggable strategy pattern: Only three strategies in a fixed order; over-engineering
- Batch resolution in a separate phase: Adds pipeline complexity for marginal performance gain (caching eliminates repeated queries)

**Consequences:**
- Positive: Single class, predictable behavior, self-contained
- Positive: Cache eliminates repeated queries (e.g., 10,000 records referencing "USD" = 1 query)
- Negative: First encounter of each external lookup adds latency (one query)

### Why Clone-Per-Owner for Impersonation?

**Context:** `CallerId`/`CallerAADObjectId` is a client-level property in the Dataverse SDK. There is no per-request impersonation parameter on `OrganizationRequest`.

**Decision:** Group records by mapped owner, clone `ServiceClient` per group, set `CallerAADObjectId` on clone.

**Alternatives considered:**
- Set/restore `CallerId` on pooled client: Mutates shared state; exception could leak impersonation
- Per-request parameter: Does not exist in the SDK (only Web API has per-request headers)

**Consequences:**
- Positive: No shared state mutation; clone is isolated
- Positive: `CallerAADObjectId` is Microsoft's preferred approach (Entra ID-based)
- Negative: Smaller batches per owner group reduces bulk API efficiency
- Negative: `ServiceClient.Clone()` has lightweight but nonzero cost

### Why CMT Format?

**Context:** Microsoft's Configuration Migration Tool is widely used. Custom formats create vendor lock-in.

**Decision:** Use CMT format for interoperability. Extended with `importMode`, `relativeExact` dateMode, and `files/` directory while maintaining backward compatibility with CMT archives.

**Consequences:**
- Positive: Interoperability with Microsoft tooling
- Positive: Human-readable (XML)
- Positive: PPDS extensions are additive — CMT ignores unknown attributes
- Negative: XML parsing overhead (acceptable for migration scale)

---

## Extension Points

### Adding a New Entity Handler

1. **Create class** in `src/PPDS.Migration/Import/Handlers/`
2. **Implement** one or more handler interfaces (`IRecordFilter`, `IRecordTransformer`, `IStateTransitionHandler`, `IPostImportHandler`)
3. **Implement** `CanHandle(string entityLogicalName)` to return `true` for target entity
4. **Register** in DI container — dispatcher auto-discovers via interface scanning

**Example skeleton:**

```csharp
public class ContractHandler : IRecordTransformer, IStateTransitionHandler
{
    public bool CanHandle(string entityLogicalName)
        => entityLogicalName == EntityNames.Contract;

    public Entity Transform(Entity record, ImportContext context)
    {
        // Strip state/status, remap fields
        return record;
    }

    public StateTransitionData? GetTransition(Entity record, ImportContext context)
    {
        // Return CancelContractRequest data if statecode indicates cancelled
        return null;
    }
}
```

### Adding a New Import Phase

1. **Implement** `IImportPhaseProcessor` in `src/PPDS.Migration/Import/`
2. **Return** `PhaseResult` with metadata
3. **Add** to `TieredImporter.ImportAsync()` pipeline

### Adding a New Format Reader/Writer

1. **Create interfaces** in `src/PPDS.Migration/Formats/`
2. **Implement** reader returning `MigrationData`
3. **Implement** writer accepting `MigrationData`
4. **Register** in DI container

### Adding a New Lookup Resolution Match Field

Add entry to the entity-specific match field dictionary in `EntityReferenceMapper`:

```csharp
private static readonly Dictionary<string, string> MatchFields = new()
{
    ["transactioncurrency"] = "isocurrencycode",
    ["businessunit"] = "name",
    ["role"] = "name",
    // Add new entries here
};
```

---

## Configuration

### ExportOptions

| Setting | Type | Required | Default | Description |
|---------|------|----------|---------|-------------|
| `DegreeOfParallelism` | int | No | CPU x 2 | Entity-level parallelism |
| `PageSize` | int | No | 5000 | Records per FetchXML page |
| `ProgressInterval` | int | No | 100 | Report progress every N records |
| `PageLevelParallelism` | int | No | 0 (auto) | GUID range partitions per entity (0=auto, 1=disabled) |
| `PageLevelParallelismThreshold` | int | No | 5000 | Minimum records before page-level parallelism activates |
| `IncludeFileData` | bool | No | false | Download and include file column binary data |
| `MaxRecordsPerEntity` | int? | No | null (unlimited) | Positive primary-row cap per entity; fails closed instead of truncating and skips counts and partitioning; relationship schemas, image/binary/file columns and `IncludeFileData` are refused before export starts |

### ImportOptions

| Setting | Type | Required | Default | Description |
|---------|------|----------|---------|-------------|
| `Mode` | enum | No | Upsert | Create, Update, or Upsert |
| `UseBulkApis` | bool | No | true | Use CreateMultiple/UpdateMultiple |
| `MaxParallelEntities` | int | No | 4 | Entities per tier parallelism |
| `BypassCustomPlugins` | enum | No | None | Sync/Async/All plugin bypass |
| `BypassPowerAutomateFlows` | bool | No | false | Suppress cloud flows |
| `ContinueOnError` | bool | No | true | Continue on record failure |
| `SkipMissingColumns` | bool | No | false | Warn instead of fail on missing |
| `StripOwnerFields` | bool | No | false | Remove owner-related fields |
| `UserMappings` | collection | No | null | Source->target user mappings |
| `CurrentUserId` | Guid? | No | null | Fallback for unmapped users |
| `RespectDisablePluginsSetting` | bool | No | true | Refuse active tables requesting shared step changes. False ignores the legacy attribute. |
| `SuppressDuplicateDetection` | bool | No | false | Suppress duplicate detection rules |
| `ResolveExternalLookups` | bool | No | false | Accepted and currently has no effect except one `RESOLVE_EXTERNAL_LOOKUPS_NOT_SUPPORTED` warning per import when true (#2060) |
| `SkipUnresolvedLookups` | bool | No | false | Omit an unresolved optional lookup and list it as a warning |
| `ImpersonateOwners` | bool | No | false | Clone client per owner with CallerAADObjectId |
| `ErrorCallback` | Action | No | null | Real-time error streaming (thread-safe) |
| `OutputManager` | ImportOutputManager? | No | null | Checkpoint logging for structured progress |

### SchemaGeneratorOptions

| Setting | Type | Required | Default | Description |
|---------|------|----------|---------|-------------|
| `IncludeAllFields` | bool | No | true | Include all readable fields |
| `IncludeAuditFields` | bool | No | false | Include createdon, createdby, etc. |
| `CustomFieldsOnly` | bool | No | false | Only custom fields |
| `DisablePluginsByDefault` | bool | No | false | Set `disableplugins=true` |
| `IncludeAttributes` | list | No | null | Whitelist specific attributes |
| `ExcludeAttributes` | list | No | null | Blacklist specific attributes |
| `EntityFilters` | dictionary | No | null | FetchXML `<filter>` per entity, stored in the schema as given |

`ppds data schema --filter entity:condition` fills `EntityFilters` from a SQL-like condition (#1923). The condition is translated exactly or refused, naming the part: a closed list of comparisons, `IN`, `LIKE`, `IS NULL` and `BETWEEN` joined by `AND`, `OR`, `NOT` and parentheses; anything else is refused before connecting. After connecting, and before the schema is generated or written, the columns of each filtered table are read and the filter is checked against them: a column the table does not have is refused, and a value compared with a date and time column must be the one form whose meaning does not depend on the user's time zone or culture, by the column's behaviour:

| Date behaviour | Accepted form |
|----------------|---------------|
| User local | UTC date and time `yyyy-MM-ddTHH:mm:ssZ`, optionally with 1 to 7 digits of fractional seconds before the `Z` |
| Date only | Date `yyyy-MM-dd` |
| Time-zone independent | Date and time without a zone `yyyy-MM-ddTHH:mm:ss`, fractional seconds allowed |
| Missing or unknown | No value; `IS [NOT] NULL` only |

`LIKE` on a date and time column is refused. A value compared with a number column must be a number whose meaning does not depend on the number format of the user who runs the export (#2029), whatever the regional settings of the machine that runs `data schema`:

| Column type | Accepted form |
|-------------|---------------|
| Whole number (Integer), big whole number (BigInt) | An optional `-`, then ASCII digits: `1500`, `-3`, `'1500'` |
| Decimal, floating point (Double), currency (Money) | The same, optionally followed by `.` and digits: `1500`, `-3`, `1.5`, `'-0.25'` |

The only sign is `-`: a leading plus is refused, quoted or not. Every value of an `IN` list and both ends of a `BETWEEN` must have the accepted form, also under `NOT`. `IS [NOT] NULL` is accepted on every number column. An accepted value is stored as typed, without its quotes.

| Refused on a number column | Why |
|----------------------------|-----|
| `'+5'`, `'5-'`, `'−5'` (U+2212) | A sign other than a leading `-` |
| `'1,5'`, `'1,000.5'`, `'1 000'`, `'1_000'` | A decimal comma, separator or space. `IN (1,5)` is accepted: it is a list of two values |
| `.5`, `'5.'` | No digits before or after the `.` |
| `1.5`, `1.0`, `'1.000'` on a whole-number column | A decimal point |
| `'1e5'`, `'$5'`, `'0x10'`, `'١٥'`, `'NaN'` | Anything other than ASCII digits |
| `LIKE '15%'`, `NOT LIKE '15%'` | A text pattern |

Unquoted `= 1,5` and `= 1 000` do not parse, and unquoted `+5`, `1e5` and `$5` are not supported literals on any column; these are refused before connecting. Values compared with any column that is neither a number nor a date and time column are stored as typed, so `'+5'`, `'1,5'` and `LIKE '15%'` remain accepted on a text column.

**Limits.** The check looks only at how the value is written. It does not check the column's range or precision, so Dataverse can still refuse an accepted value, and it does not interpret a value by any locale. It does not promise the same rules as #1912; parity with it is left to future work.

**Refusal.** The number check needs the column types, so it runs after the metadata read and before the schema generator starts, generation progress is reported or the schema file is written. The command exits 3 with `Validation.InvalidValue` for `--filter`. The message names the table, the column, its type in words (such as "currency") and the accepted form with an example. It repeats a refused value, but for `LIKE` or `NOT LIKE` it names the `LIKE` operator and not the pattern. One refused filter stops the command, even when the filters of earlier tables pass; no file is created and an existing one is left unchanged. If a table's columns cannot be read, the filter is not accepted either: the command fails with `Query.ExecutionFailed` (exit 2).

**Recovery.** Rewrite the value in the accepted form and run the command again: `'1,5'` as `1.5` if a decimal was meant, `'1 000'` as `1000`, `'+5'` as `5`. Replace `LIKE` on a number column with a comparison, `IN` or `BETWEEN`.

**Compatibility.** Before #2029, values on number columns were stored as typed and `LIKE` was accepted on them. The quoted forms in the table above, unquoted `.5` and `5.`, unquoted `1.5` and `1.0` on a whole-number column, and `LIKE` and `NOT LIKE` are therefore refused where they used to be accepted. The check does not change the XML stored for a filter that is still accepted.

---

## Related Specs

- [connection-pooling.md](./connection-pooling.md) - Provides pooled clients for parallel operations and `CallerAADObjectId` support
- [bulk-operations.md](./bulk-operations.md) - High-throughput record operations
- [architecture.md](./architecture.md) - Progress reporting patterns, error handling
- [authentication.md](./authentication.md) - Credential providers for connection sources

---

## Roadmap

- Incremental export with change tracking (#38)
- Checkpoint and resume for interrupted imports (#41)
- Schema compare/diff command (#42)

---

## Changelog

| Date | Change |
|------|--------|
| 2026-03-25 | CMT parity: 4-phase pipeline, entity handlers, state transitions, external lookups, date shifting, file columns, per-entity import mode, owner impersonation, activity pointer handling, duplicate rule ETC remapping, product hierarchy cascading |
| 2026-03-18 | Merged TUI surface content from tui-migration.md per SL3 |
