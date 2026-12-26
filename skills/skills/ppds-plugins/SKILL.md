---
name: ppds-plugins
description: Register, deploy, and debug Dataverse plugins declaratively with PPDS — attribute-driven registration ([PluginStep]/[PluginImage]/[CustomApi]), the extract → diff → deploy loop, assembly management, Custom APIs, service endpoints, and plugin trace log debugging (list/get/timeline). Use when the user wants to register or deploy a plugin assembly, sync plugin steps from code, diagnose a plugin error or performance problem, read plugin trace logs, or manage Custom APIs. Read ppds-core first for auth and safety rules.
license: MIT
metadata:
  ppds_cli_version_tested: "2.0.0-rc.3"
  ppds_mcp_version_tested: "2.0.0-rc.3"
---

# PPDS Plugins — registration as code, traces as evidence

PPDS replaces Plugin Registration Tool clicks with attributes on the plugin
class. Registration metadata is **extracted from the compiled assembly**,
reviewed as JSON, diffed against the environment, and deployed
deterministically. Attribute reference (all properties, verified):
[references/plugin-attributes.md](references/plugin-attributes.md). Exact
CLI flags: [references/cli-plugins.md](references/cli-plugins.md).

**Surface routing**: deploying, trace settings and deleting traces are CLI-only.
Without a shell you can read: `ppds_plugins_list`, `ppds_plugins_get`,
`ppds_plugin_traces_list`, `ppds_plugin_traces_get`,
`ppds_plugin_traces_timeline`.

## The declarative loop

```bash
# 0. Code: decorate plugin classes with [PluginStep] / [PluginImage] / [CustomApi]
#    (PPDS.Plugins NuGet package, net462) and build.

# 1. Extract attribute metadata from the assembly to JSON
ppds plugins extract --input bin/Release/net462/MyPlugins.dll --output registrations.json

# 2. Diff against what the environment actually has
ppds plugins diff --config registrations.json

# 3. Preview the deployment (always before the real run — safety model rule 3)
ppds plugins deploy --config registrations.json --dry-run

# 4. Deploy (after the user has seen and approved the preview)
ppds plugins deploy --config registrations.json

# 5. Verify
ppds plugins list --assembly MyPlugins
```

For NuGet package framework selection, identity validation, and reference-cache
troubleshooting, read
[references/plugin-packages.md](references/plugin-packages.md).

Key facts:

- `deploy` takes `--config registrations.json` (**required**) — it does not
  take an assembly path. `extract` is the step that reads the DLL.
- **Look at `"version"` in `registrations.json` before you deploy.** A new file gets
  2.0, and an existing file keeps what it has.
  - **2.0:** a setting that the file leaves out, except secure configuration, is
    **reset to the PPDS default**, even if somebody set it in Dataverse. `--clean`
    deletes only images. A step that is not in the file stays, and the deploy exits
    1 until the step is removed with `ppds plugins unregister step <step-id>`
    (`--cascade` if it has images).
  - **1.0, or no version:** a setting that the file leaves out stays as it is.
    `--clean` deletes the steps that are not in the file.
  - `extract --registration-version 1.0` or `2.0` chooses it. Changing it for an
    existing file is the user's decision: show them the `--dry-run` first.
- Run `--dry-run` with `--clean` first: it deletes.
- `extract` merges into an existing file, and `--overwrite` replaces it.
- `diff` exits 0 when all matches, 1 when something differs, and 12 when it could
  not compare everything: then the result is unknown, not "no differences".
- `--solution <unique-name>` on extract/deploy adds components to a solution.
- Step-level management, each change with the user's approval: `ppds plugins enable` /
  `ppds plugins disable` / `ppds plugins unregister`, `ppds plugins update`
  (assembly bytes, or one step or image), `ppds plugins download`, `ppds plugins clean` (only deletes: under 2.0
  images, under 1.0 steps and types left empty),
  `ppds plugins get`.
- Custom APIs declared via `[CustomApi]` deploy in the same loop; manual
  management exists under `ppds custom-apis`
  ([references/cli-custom-apis.md](references/cli-custom-apis.md)) and
  `ppds service-endpoints`
  ([references/cli-service-endpoints.md](references/cli-service-endpoints.md)).

## Trace debugging recipe

Plugin trace logs are the evidence. Filters:
[references/cli-plugin-traces.md](references/cli-plugin-traces.md).

```bash
# 1. Note the current setting (off, exception or all). Changing it is a write to the
#    environment: ask the user first
ppds plugin-traces settings get
ppds plugin-traces settings set all

# 2. Reproduce the failing operation (e.g. the Update that misbehaves)

# 3. Find the trace
ppds plugin-traces list --errors-only --last-hour --entity account
ppds plugin-traces list --type AccountUpdatePlugin --message Update --top 20

# 4. Read it — message block + exception detail
ppds plugin-traces get <trace-id>

# 5. See the whole transaction as a tree (correlation ID — finds chained/
#    nested plugin executions and the slow step)
ppds plugin-traces timeline <trace-id>
ppds plugin-traces related <trace-id>          # flat list, same correlation

# 6. Put back the setting of step 1 (all is noisy and costs storage)
ppds plugin-traces settings set <previous-value>

# Housekeeping (destructive: run it without --dry-run only after the user has approved
# the preview; durations like 7d, 24h, 30m)
ppds plugin-traces delete --older-than 7d --dry-run
```

Useful list filters: `--mode sync|async`, `--min-duration <ms>` (find slow
steps), `--since/--until` (ISO 8601), `--correlation-id`, `--step-id`,
`--record account/<guid>`, `--recursive` (nested depth >1 only). To export the
list, `plugin-traces list` takes `--output-format Json` or `Csv`.

## Common mistakes (do not invent these)

| Wrong | Correct |
|-------|---------|
| `ppds plugins deploy --assembly My.dll` | `extract --input My.dll` first, then `deploy --config registrations.json` |
| `ppds plugins deploy --file registrations.json` | the flag is `--config` |
| `ppds plugins register --assembly ...` for updates | `register` is first-time direct registration, and refuses a step or image that exists; the maintained loop is extract → diff → deploy |
| `ppds plugin-traces list --query "..."` / `--filter-xml` | `--filter <json-file>`, or the typed flags (`--entity`, `--message`, `--errors-only`, ...) |
| `ppds traces ...` | the group is `ppds plugin-traces` |
| Leaving trace level at `all` | after debugging, put back what `ppds plugin-traces settings get` showed before |

## Skill boundaries

| Need | Use instead |
|------|-------------|
| Query the data a plugin wrote (verify behavior) | ppds-query |
| Add the plugin's solution to ALM flow, import/export | ppds-solutions-alm |
| Entity/attribute metadata the plugin depends on | ppds-metadata |
| Auth, environment selection, error-code meanings | ppds-core |
