---
name: ppds-data
description: Bulk Dataverse data operations with PPDS — schema-driven export/import (CMT-compatible), direct environment-to-environment copy, CSV load, bulk update/delete, truncate, user mapping, and dependency analysis. Use when the user wants to move records between environments, seed reference data, export data to a ZIP, load a CSV into a table, bulk-delete records, or migrate data with lookup and owner remapping. Read ppds-core first for auth and safety rules.
license: MIT
metadata:
  ppds_cli_version_tested: "2.0.0-rc.1"
  ppds_mcp_version_tested: "2.0.0-rc.1"
---

# PPDS Data — bulk movement with a schema, not a script

Exact flags for every command (export/import/copy/analyze/schema/users/load/
update/delete/truncate): [references/cli-data.md](references/cli-data.md).

**Surface routing**: everything here is **CLI-only**. Without a shell you can look
at a table's columns (`ppds_data_schema`) and count or read records
(`ppds_query_sql`), but not change them: say so. SQL is read-only everywhere: it
finds records, and the commands here change them.

## The migration loop

```bash
# 1. Generate the schema. Exit code 1: it lacks tables. Tell the user which (JSON: data.entitiesNotRead) before step 3
ppds data schema --entities account,contact --environment <source-url> --output ./schema.xml

# 2. Understand dependency order / lookups before moving anything
ppds data analyze --schema ./schema.xml

# 3. Export from source
ppds data export --schema ./schema.xml --environment <source-url> --output ./data.zip

# 4. Map users source → target (service accounts, departed users)
ppds data users --source-env <source-url> --target-env <target-url> --output ./usermap.xml

# 5. Import to target — STOP: get the user's approval for this import and target first
ppds data import --data ./data.zip --environment <target-url> --user-mapping ./usermap.xml --mode Upsert
```

Without `--environment`, a command uses the selected environment, so step 5 could
write to the source: name it in every step. The same move without the ZIP, with the
same approval: `ppds data copy --schema ./schema.xml --source-env <source-url> --target-env <target-url>`.

Import facts worth knowing (all real flags, see reference):

- `--mode Create|Update|Upsert` (default Upsert). To leave a table out, set
  `importMode="skip"` on it in the schema.
- `--bypass-plugins <sync|async|all>` (needs `prvBypassCustomBusinessLogic`)
  and `--bypass-flows` — for clean reference-data loads; leave off otherwise.
- `--skip-unresolved-lookups` leaves out optional lookups it cannot resolve and
  reports each one. A lookup to a record outside the data is sent with its source ID.
- `import` and `copy` refuse elastic tables (exit code 3, nothing written). To go
  on without such a table, set `importMode="skip"` on it.
- `--user-mapping`: if its file lacks an owner, a new record goes to the user who runs
  the command, and an existing one keeps its owner (CLI 1.x `import` takes it over).
- Also `--skip-missing-columns`, `--strip-owner-fields`; with a mapping `--impersonate-owners`.
- The commands that write stop at the first error; `--continue-on-error` goes on.
  Without it, one refused record fails its whole batch in `import`, `copy`, `load`
  and `update`, so more can fail than the bad records. `delete` and `truncate` stop
  at that record; the ones before it are already deleted.
- `import --error-report <path>` streams per-record failures to `.errors.jsonl`. Give
  each run a new path: existing reports are never overwritten.
- Tell the user the warnings. Exit code 1 means records failed: report "X of Y". Exit
  code 12 means a write got no answer: check the target before retrying.
- Export format: `--format Cmt` (default, CMT-compatible) or `Json`.
- Throughput: multiple app-user profiles multiply API quota. `import` and
  `export` take `--profile app1,app2,app3`; `copy` takes `--target-profile app1,app2`
  (one `--source-profile`). Import has no parallelism flags; `export` takes
  `--parallel`, `--batch-size`, `--page-parallel`; `copy` takes the first two.

## Targeted bulk operations

`load` / `update` / `delete` / `truncate` are single-entity and filter- or
file-driven. Preview each with `--dry-run`, and run it only after the user has seen
the preview and approved it: `load` without `--dry-run`, `update` / `delete` with
`--reviewed` (next section), `truncate` with `--force`. In a protected environment, `import`,
`copy` (for its target), `load` and `truncate` also need `--confirm-env <url>`.

```bash
# CSV → table; upsert on an alternate key so re-runs don't duplicate rows
ppds data load --file products.csv --entity new_product --key new_productcode --dry-run
#   --generate-mapping / --mapping for column maps; without --key it creates every row.

# Bulk field change by filter (deactivate = set statecode) — the direct route
ppds data update --entity account --filter "statecode = 0" --set "statecode=1" --dry-run

# Bulk delete by filter (preview the matched rows first)
ppds data delete --entity task --filter "statecode = 1" --dry-run

# Wipe an ENTIRE table — DANGEROUS, no undo
ppds data truncate --entity new_stagingrow --dry-run
```

`--max-affected <n>` on `update` and `delete` changes nothing if more than `n`
records match: set it to the number the user expects.

For a criteria-based bulk field change, use `ppds data update --filter --set`.
`ppds query sql "UPDATE ..."` is refused. `truncate` is the command behind
"wipe this table" asks — never run it without naming the
entity, the record count (`ppds query sql "SELECT COUNT(*) FROM <entity>"`),
and the environment to the user, then getting explicit confirmation.

A filter that PPDS cannot express exactly is refused before any record is read;
select the records with a query instead, as below.

## Correct records that a query selects

Use this when a join or a subquery decides which records are wrong.
`--reviewed` and `--output` need CLI 2.0; check `ppds data update --help`.

```bash
# 1. Ids and new values (for a delete, only ids), into a new file. Not with >, which damages ö and € in PowerShell.
ppds query sql "SELECT c.contactid, 'Former customer' AS jobtitle FROM contact c JOIN account a ON c.parentcustomerid = a.accountid WHERE a.statecode = 1" --output-format Csv --output fix.csv
# 2. Preview: every record with its current and new value, and a reviewCode
ppds data update --entity contact --file fix.csv --dry-run --output-format Json
```

3. Show the user the environment, the records and both values. Get approval for
   this change; approval to update is not approval to delete.
4. Run step 1 again into a second file and compare. If the rows differ, start
   over: the review code covers the listed records, and cannot see that a
   related record, such as the parent account, changed.
5. Run the command of step 2 with `--reviewed <reviewCode>` in place of
   `--dry-run`. The code also confirms a protected environment. If it exits with
   `Operation.SelectionChanged`, nothing was written and `data.changedRecords` names
   the records known to differ: go back to step 1. Never switch to `--force`,
   which compares nothing.
6. Check the result with a query that also counts records that should not change.

If step 1 fails with `Query.ResultIncomplete`, there are more rows than the
default limit: raise `--top`. If you gave `--top` and stderr says that the row
limit cut the result, the file is incomplete: raise it and start over.

## Common mistakes (do not invent these)

| Wrong | Correct |
|-------|---------|
| `ppds data export --entity account` | exports are schema-driven: `--schema schema.xml` (generate with `ppds data schema`) |
| `ppds data import ./data.zip` (positional) | `ppds data import --data ./data.zip` |
| `--dry-run` on `data import` | does not exist — validate with `data analyze` and, with the user's approval, import into a sandbox first |
| `ppds query sql "DELETE FROM x"` for "clear the table" | `ppds data truncate` (purpose-built) — and confirm with the human |
| CMT (`DataMigrationUtility`) flag names | PPDS flags differ — check [references/cli-data.md](references/cli-data.md) |

## Skill boundaries

| Need | Use instead |
|------|-------------|
| Ad-hoc queries, counts | ppds-query |
| What columns/lookups an entity has | ppds-metadata |
| Moving customizations (not data) | ppds-solutions-alm |
| Auth, environment selection, error codes | ppds-core |
