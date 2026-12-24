---
name: ppds-solutions-alm
description: Dataverse solution ALM with PPDS — export/import solutions, watch import jobs, inspect components, manage environment variables and connection references, and generate/sync/validate deployment settings files for target environments. Use when the user wants to export or import a solution, move customizations between environments, check why a solution import failed, fix orphaned connection references, set environment variables, or prepare deployment settings for a pipeline. Read ppds-core first for auth and safety rules.
license: MIT
metadata:
  ppds_cli_version_tested: "2.0.0-rc.3"
  ppds_mcp_version_tested: "2.0.0-rc.3"
---

# PPDS Solutions ALM — move customizations, keep the receipts

Exact flags: [references/cli-solutions.md](references/cli-solutions.md),
[references/cli-import-jobs.md](references/cli-import-jobs.md),
[references/cli-environment-variables.md](references/cli-environment-variables.md),
[references/cli-connection-references.md](references/cli-connection-references.md),
[references/cli-deployment-settings.md](references/cli-deployment-settings.md),
[references/cli-connections.md](references/cli-connections.md),
[references/cli-publish.md](references/cli-publish.md).

**Surface routing**: everything here is CLI. Without a shell you can only list
solutions and what is in them: `ppds_solutions_list`,
`ppds_solutions_components`. For the rest, say that it needs the CLI.

## Solution round-trip

```bash
# In the source
ppds solutions list --environment <source-url> --output-format Json
ppds solutions get MySolution --environment <source-url>
ppds solutions components MySolution --environment <source-url>   # what's inside
ppds solutions url MySolution --environment <source-url>          # Maker portal deep link
ppds solutions export MySolution --managed --environment <source-url> --output ./out/MySolution_managed.zip

# In the target, with the user's approval; `wait` exits 0 only if the import succeeded
ppds solutions import ./out/MySolution_managed.zip --environment <target-url>
ppds import-jobs wait <job-id> --timeout 30 --environment <target-url>

# Publish everything, in the environment with the unmanaged changes, with the user's approval
ppds solutions publish --environment <url>
```

- **Name the environment in every command.** Without `--environment`, a command uses
  the selected one, which is easily the wrong one of the two.
- Import is a **mutation against the target** — safety model rules apply:
  state the target URL, get the user's approval, also for a sandbox, then run. If
  the target is protected, the import needs `--confirm-env <target-url>` and
  otherwise exits 11 with nothing imported. Protected means saved as Production,
  or with no saved type unless Dataverse reports a sandbox, developer or trial
  environment. Pipelines to production need it too.
- A managed import keeps unmanaged customizations in the target. Add
  `--overwrite` only if the user wants them replaced. An unmanaged import always
  replaces the components it contains. (CLI 1.x overwrites by default.)
- `export` defaults unmanaged; `--managed` for the deployable artifact.
  `--allow-outside-workspace` is required to write outside the working dir.
- `wait` exits 2 when the import failed and 12 when it stopped waiting: then the
  import can still be running, so wait again and do not import again.
- Import failed? `ppds import-jobs list --environment <target-url> --output-format Json`, then
  `ppds import-jobs get <id> --environment <target-url>` for the reason
  (`ppds import-jobs data` in the same way for the raw result XML).
- `Completed` in `import-jobs list` means only that the import came to its end. Whether it
  succeeded is the `status` of `import-jobs get`: `Succeeded`, `Failed`, `Unknown` or
  `In Progress`. Never report `Unknown` as a success.
  `Ended early` in the list does not prove a failure either.

## Target-environment configuration

```bash
# Environment variables (the supported way to vary config per environment). `set` writes:
# get the user's approval for the value and the environment first
ppds environment-variables list --environment <target-url> --output-format Json
ppds environment-variables set <schema-name> "<value>" --environment <target-url>

# Connection references — find ones with no connection bound (import breaker)
ppds connection-references list --unbound --environment <target-url>
ppds connection-references analyze --environment <target-url>   # flow ↔ connection-reference map
ppds connections list --environment <target-url>                # available connections to bind

# Cloud flows are on or off as in the solution; `ppds flows --help` shows how to switch them,
# with the user's approval
ppds flows list --solution MySolution --environment <target-url>

# Deployment settings files (for pac/pipeline-style deployments). `generate`, and
# `sync` for the entries it adds, write the source's own values: put the target's values
# into the file before you use it
ppds deployment-settings generate --solution MySolution --environment <source-url> --output ./deploy/target.json
ppds deployment-settings sync --solution MySolution --environment <source-url> --file ./deploy/target.json
ppds deployment-settings validate --solution MySolution --environment <source-url> --file ./deploy/target.json
```

## Common mistakes (do not invent these)

| Wrong | Correct |
|-------|---------|
| `ppds solutions export --name MySolution` | positional: `ppds solutions export MySolution` |
| `ppds solutions import --path file.zip` | positional: `ppds solutions import file.zip` |
| `ppds solutions import --async --max-async-wait-time` (pac style) | import returns a job; `ppds import-jobs wait <id>` does the waiting |
| `ppds env-vars` / `ppds envvars` | the group is `ppds environment-variables` |
| `ppds connection-references update --connection <id>` | binding connections is not a CLI write today — `analyze`/`list` diagnose; bind in the Maker portal |
| `ppds solutions checker` / `clone` / `pack` | not in this CLI — use `pac` for those; PPDS covers list/get/export/import/components/publish/url |

## Skill boundaries

| Need | Use instead |
|------|-------------|
| Reference data / records that ship with the solution | ppds-data |
| Plugin assemblies inside the solution | ppds-plugins |
| Entity/column changes before export | ppds-metadata |
| Web resources inside the solution | ppds-webresources |
| Auth, environment selection, error codes | ppds-core |
