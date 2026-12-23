---
name: ppds-metadata
description: Browse and author Dataverse schema with PPDS — list entities/tables, inspect attributes/columns and relationships, create or update tables, columns, relationships, alternate keys, and global choices/option sets, compare schemas across environments, and adjust views and forms. Use when the user wants to know what columns or relationships an entity has, create or modify a table or column, manage option sets or keys, diff schema between environments, or edit a view or form definition. Read ppds-core first for auth and safety rules.
license: MIT
metadata:
  ppds_cli_version_tested: "2.0.0-rc.1"
  ppds_mcp_version_tested: "2.0.0-rc.1"
---

# PPDS Metadata — schema as a first-class surface

Exact flags: [references/cli-metadata.md](references/cli-metadata.md),
[references/cli-schema.md](references/cli-schema.md),
[references/cli-views.md](references/cli-views.md),
[references/cli-forms.md](references/cli-forms.md).

**Surface routing**: browsing is CLI or MCP. **Creating and changing** tables,
columns, relationships, keys, choices, views and forms is **CLI-only**, under
`ppds metadata`, `ppds views` and `ppds forms`. Without a shell, say that you
cannot make the change.

## Browsing schema

```bash
ppds metadata entities --output-format Json     # all tables
ppds metadata entity account                    # full metadata for one table
ppds metadata attributes account                # columns, types
ppds metadata relationships account             # 1:N, N:1, N:N
ppds metadata keys account                      # alternate keys
ppds metadata optionsets                        # global choices
ppds metadata optionset <name>
```

MCP equivalents: `ppds_metadata_entities`, `ppds_metadata_entity`,
`ppds_data_schema` (per-entity field list with option values).

## Authoring schema (mutations — safety model applies)

Get the user's approval for the exact change before you run it, also in a sandbox,
and also for publishing. The authoring verbs hang off the noun subgroups; see
[references/cli-metadata.md](references/cli-metadata.md) for each
subcommand's exact flags before generating a command — column/table creation
has many typed options.

```bash
ppds metadata entity create --help        # check real flags first
ppds metadata attribute create --help
ppds metadata relationship create --help
ppds metadata key create --help
```

A write that times out or is cancelled may still finish in Dataverse: look at the
table before you try again. If only `--publish` failed, the change is saved.

After metadata changes, publish: `ppds metadata publish <names>` (alias for
`ppds publish --type entity`).

## Cross-environment schema comparison

```bash
ppds schema compare --source-env <source-url> --target-env <target-url>
ppds schema compare --data ./data.zip --environment <target-url>   # a data package
```

Use this before solution import to spot drift between source and target. The
highest severity decides the exit code: 0 for none or Info, 1 for Warning, 8 for
Error. The last two are results, not failed runs.

## Views and forms (maker-portal gap fillers)

Saved queries (views) and system forms are editable from the CLI — column
layout, sort, filter, raw FetchXML on views; tabs/sections/fields on forms.
These write **savedquery/systemform** records. Get the user's approval for the
change, the profile and the environment first. A managed view can accept an unmanaged-layer edit when its
managed properties allow it; `View.ManagedComponentNotEditable` reports a
rejected write, not a universal ban on managed components.

For view projections, qualified related columns, concurrent edits, draft
verification, app selections, and the Timeline fix, read
[references/metadata-editing.md](references/metadata-editing.md). Inspect the
draft before retrying a verification or partial-write error; a failed command
does not prove that no write occurred. Publish only the intended table/app.

```bash
ppds views list --entity account
ppds views set-filter --entity account --view "Active Accounts" --filter-file ./filter.xml
ppds forms list --entity account
```

## Common mistakes (do not invent these)

| Wrong | Correct |
|-------|---------|
| `ppds metadata list-entities` | `ppds metadata entities` |
| `ppds metadata entity account --attributes` | `ppds metadata attributes account` |
| `ppds metadata table`, `ppds metadata column`, `ppds metadata choice` | `ppds metadata entity`, `ppds metadata attribute`, `ppds metadata optionset` — CLI 2.0 refuses the old names |
| `ppds metadata create-table` | `ppds metadata entity create ...` (check `--help` for flags) |
| Assuming every managed view rejects edits | check managed properties; inspect any draft change before publishing |
| Forgetting publish | metadata edits need `ppds metadata publish <names>` (or `ppds publish`) to take effect in apps |

## Skill boundaries

| Need | Use instead |
|------|-------------|
| The data inside the tables | ppds-query (reads), ppds-data (changes) |
| Ship schema changes to another environment | ppds-solutions-alm |
| Web resource files referenced by forms | ppds-webresources |
| Auth, environment selection, error codes | ppds-core |
