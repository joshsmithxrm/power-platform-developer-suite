---
sidebar_position: 1
title: CLI Overview
description: Command-line interface reference for PPDS
---

# CLI Overview

`ppds` is the Power Platform Developer Suite command-line tool. It packages Dataverse data operations, metadata authoring, plugin registration, solution lifecycle, query execution, and ALM utilities behind one cohesive CLI. Run `ppds --help` to list commands or `ppds auth --help` to explore authentication options. Earlier builds opened a terminal UI (TUI) when you ran `ppds` alone. PPDS 2.0 retires the TUI and the `interactive` command. See [Installation](/docs/getting-started/installation) to get the tool on your PATH.

## Global Syntax

```bash
ppds <command> [subcommand] [options]
```

| Option | Description |
|--------|-------------|
| `--help`, `-h` | Show help for the root command or any subcommand |
| `--version` | Print version information |
| `--output-format`, `-f` | Output format (`Text` or `Json`) on commands that produce data |
| `--quiet`, `-q` | Show only warnings and errors |
| `--verbose`, `-v` | Show detailed output including debug messages |
| `--debug` | Show trace-level diagnostic output |
| `--correlation-id` | Correlation ID for distributed tracing |

`--quiet`, `--verbose`, and `--debug` are mutually exclusive. Data-producing commands that connect to Dataverse also accept `--profile` / `-p` to pick an auth profile and `--environment` / `-e` to override the profile's bound environment.

## Command Groups

| Group | Purpose |
|-------|---------|
| `api` | Send raw requests to the Dataverse Web API |
| `auth` | Manage authentication profiles |
| `env` | Manage environment selection (alias: `org`) |
| `data` | Export, import, copy, analyze, load, update, delete, truncate records |
| `query` | Run FetchXML and read-only SQL queries |
| `metadata` | Browse and author tables, columns, relationships, keys and choices |
| `schema` | Compare schemas across environments and data packages |
| `solutions` | List, get, export, import, publish solutions |
| `import-jobs` | Monitor solution import jobs |
| `environment-variables` | Manage environment variables |
| `plugins` | Plugin registration management |
| `plugin-traces` | Query and manage plugin trace logs |
| `custom-apis` | Manage Custom APIs and parameters |
| `service-endpoints` | Service endpoint and webhook management |
| `data-providers` | Virtual entity data provider management |
| `data-sources` | Virtual entity data source management |
| `model-driven-app` | Manage the navigation and components of model-driven apps |
| `views` | Inspect and edit views |
| `forms` | Inspect and edit forms |
| `webresources` | Manage web resources |
| `publish` | Publish customizations (web resources, entities, or all) |
| `flows` | Manage Power Automate cloud flows |
| `connections` | Manage Power Platform connections (Power Apps Admin API) |
| `connection-references` | Manage connection references with orphan detection |
| `deployment-settings` | Generate, sync, and validate deployment settings files |
| `users` | Manage system users |
| `roles` | Manage security roles |
| `logs` | Show recent PPDS log entries or bundle diagnostics for a bug report |
| `docs` | Open the documentation site in a browser |
| `version` | Print version information |

## Core Groups with Examples

### `auth`

Subcommands: `create`, `list`, `select`, `delete`, `update`, `name`, `clear`, `who`.

```bash
# Interactive browser sign-in, bound to a specific environment
ppds auth create --name Dev --environment https://contoso-dev.crm.dynamics.com

# Service principal for CI
ppds auth create --name CI \
  --environment https://contoso.crm.dynamics.com \
  --applicationId <app-guid> \
  --clientSecret <secret> \
  --tenant <tenant-guid>

# Show the active profile and token state
ppds auth who
```

### `env`

Subcommands: `list`, `select`, `who`, `config`, `type`. Also available as `ppds org ...`.

```bash
# Discover environments you can access
ppds env list --filter contoso

# Switch the active environment on the current profile
ppds env select --environment https://contoso-uat.crm.dynamics.com

# Verify the connection and show org IDs via WhoAmI
ppds env who
```

### `data`

Subcommands: `export`, `import`, `copy`, `analyze`, `schema`, `users`, `load`, `update`, `delete`, `truncate`.

```bash
# Schema-driven export to a ZIP
ppds data export --schema ./schema.xml --output ./exports/prod.zip

# CSV load with auto-mapping and pooled service principals
ppds data load --file ./accounts.csv --entity account \
  --profile app1,app2,app3 --dry-run
```

### `query`

Subcommands: `fetch`, `sql`, `history`.

```bash
# Read-only SQL, which Dataverse runs itself
ppds query sql "SELECT name, revenue FROM account WHERE statecode = 0" --top 100

# Execute a saved FetchXML file and save the rows as CSV
ppds query fetch --file ./queries/active-accounts.xml -f csv --output accounts.csv
```

`--output` writes UTF-8 in every shell and does not replace a file that exists. With `>`, PowerShell can damage characters such as `ö` and `€`.

### `metadata`

To browse: `entities`, `entity`, `attributes`, `relationships`, `keys`, `optionsets`, `optionset`. To create, update or delete: the subcommands of `entity`, `attribute`, `relationship`, `optionset` and `key`. `publish` publishes tables.

```bash
# List custom entities matching a fragment
ppds metadata entities --filter new_ --custom-only

# Inspect a single entity's attributes
ppds metadata attributes account --type Lookup
```

### `solutions`

Subcommands: `list`, `get`, `export`, `import`, `components`, `publish`, `url`.

```bash
# List unmanaged solutions
ppds solutions list --filter contoso

# Export as managed and import elsewhere
ppds solutions export ContosoCore --managed --output ./dist/ContosoCore_managed.zip
ppds solutions import ./dist/ContosoCore_managed.zip --overwrite

# A Production environment also needs its address
ppds solutions import ./dist/ContosoCore_managed.zip --confirm-env https://contoso.crm.dynamics.com
```

### `plugins`

Subcommands: `extract`, `deploy`, `register`, `diff`, `list`, `get`, `clean`, `download`, `update`, `unregister`, `enable`, `disable`.

```bash
# Extract [PluginStep]/[PluginImage] attributes from an assembly to JSON
ppds plugins extract --input ./bin/Release/Contoso.Plugins.dll

# Preview deployment drift without writing
ppds plugins deploy --config ./registrations.json --solution ContosoCore --dry-run
```

### `custom-apis`

Subcommands: `list`, `get`, `register`, `update`, `unregister`, `add-parameter`, `update-parameter`, `remove-parameter`, `set-plugin`.

```bash
# List Custom APIs in a solution
ppds custom-apis list --solution ContosoCore

# Register a new Custom API
ppds custom-apis register contoso_DoThing --display-name "Do Thing" \
  --assembly Contoso.Plugins --plugin Contoso.Plugins.DoThing
```

## What changed since 1.x

The [upgrade guide](../../guides/upgrade-to-2.0.md) lists the commands and options that 2.0 removes or renames. The [changelog](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/CHANGELOG.md) has every change.

## Authentication via Environment Variables (CI/CD)

Starting with CLI 2.0.0, connecting commands with all four required variables and no `--profile` use the supplied credentials and URL, even with a saved active profile. No profile file is required.

| Variable | Purpose |
|----------|---------|
| `PPDS_CLIENT_ID` | Application (client) ID |
| `PPDS_CLIENT_SECRET` | Client secret |
| `PPDS_TENANT_ID` | Entra tenant ID |
| `PPDS_ENVIRONMENT_URL` | Full Dataverse URL (must include `https://`) |
| `PPDS_NO_INTERACTIVE_SIGN_IN` | Set to `1` to block interactive sign-in. Unset, empty, `0`, or `false` allows it. |
| `PPDS_CLOUD` | Optional cloud: `Public` (default), `UsGov`, `UsGovHigh`, `UsGovDod`, `China` |

Setting only one to three required variables is an error. With all four set, the CLI refuses a `--profile` whose client-secret identity or effective target conflicts with the variables. If given, `--environment` must be the full URL matching `PPDS_ENVIRONMENT_URL`. See the [authentication guide](/docs/guides/authentication).

## Next Steps

- [Authentication](/docs/guides/authentication) — create profiles, service principal setup, federated auth
- [Libraries Overview](/docs/reference/libraries) — the libraries the CLI is built on
