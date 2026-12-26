---
name: ppds-webresources
description: Manage Dataverse web resources with PPDS — pull JavaScript, CSS, HTML, XML and SVG web resources to a local folder with tracking metadata, edit locally, push changes back with conflict detection, and publish. Use when the user wants to download web resources for editing, sync local script changes to Dataverse, publish a web resource, or get its Maker portal URL. Read ppds-core first for auth and safety rules.
license: MIT
metadata:
  ppds_cli_version_tested: "2.0.0-rc.3"
  ppds_mcp_version_tested: "2.0.0-rc.3"
---

# PPDS Web Resources — pull, edit, push, publish

Exact flags: [references/cli-webresources.md](references/cli-webresources.md).

**Surface routing**: everything here is CLI-only. The MCP server has no tools for
web resources: without a shell, say so and give the user the command.

## The edit loop

```bash
# 1. Pull to a local folder (writes tracking metadata for conflict detection)
ppds webresources pull ./webres --solution MySolution --type js --strip-prefix

# 2. Edit files locally with normal tooling

# 3. Preview the push (still queries the server for conflicts)
ppds webresources push ./webres --dry-run

# 4. After the user has approved the preview: push + publish (apps see the change only then)
ppds webresources push ./webres --publish
```

Key behaviors:

- `pull` filters: `--solution`, `--type` (`text`, `image`, `data`, or a
  specific type like `js`, `css`, `html`), `--name` (partial match). PNG and
  other binary images are not downloaded.
- `--strip-prefix` removes the publisher prefix from local paths
  (`new_/scripts/app.js` → `scripts/app.js`); the prefix is restored on push.
- `push` detects **server conflicts** (someone edited since your pull) and
  **environment mismatch** (folder pulled from a different environment than
  the current connection), and refuses both. On a conflict
  (`WebResource.Conflict`), pull into a second folder, put your edits into the
  files there, and push that folder. The first folder stays refused: pulling
  into it again keeps your edited files, and `--overwrite` there discards them.
- Two options override one check each, only if the user accepts it:
  `--overwrite-conflicts` replaces the other person's edits, and
  `--allow-other-environment` pushes to an environment the folder did not come
  from. CLI 1.x has one `--force` for both.
- `push` exits 12 when Dataverse did not answer an upload or the publish: the message
  names the web resources that may have changed. Look at them in the environment
  before you push again.
- Text must be UTF-8. `push` sends nothing if a changed file is not, and names every
  such file. Convert it from its old encoding, usually Windows-1252, and check the
  special characters. Never read it as UTF-8 and save it again: each special
  character becomes `�`, and `push` accepts the file then.
- If the web resource itself is stored in an old encoding, `get` refuses it, and
  `pull` names it, pulls the others and exits 1. To repair it, get the user's
  approval, run `ppds webresources update` with a correctly converted file, and
  publish: `get` reads the published version and refuses it until then.
- CLI 1.x damages these characters without a message, so a folder pulled with it can
  already contain `�`. Take the characters from the original; do not guess or
  delete them.
- `push --dry-run` is the preview step the safety model requires.
- Publishing alone (no content change): `ppds webresources publish <names>`.
- Single-file writes without the tracked folder: `ppds webresources create
  <file> --name <logical-name>` (new — `--name` is required, e.g.
  `--name new_/scripts/app.js`) and `ppds webresources update <name> <file>`
  (existing). The pull/push loop is still preferred for ongoing edits — it adds
  conflict detection — but these are the right tool for a one-off create/update.
  They and `publish` have no preview: get the user's approval for the exact change.
- Browse/read: `ppds webresources list "<name-pattern>"`,
  `ppds webresources get <name>`, `ppds webresources url <name>`.

## Common mistakes (do not invent these)

| Wrong | Correct |
|-------|---------|
| `ppds webresources upload <file>` | single file: `ppds webresources create <file> --name <logical-name>` (new) or `update <name> <file>` (existing); for ongoing edits, `pull`/edit/`push` the folder |
| `ppds webresources push --file app.js` | push takes the tracked **folder**: `ppds webresources push ./webres` |
| Forgetting publish | `push --publish`, or `ppds webresources publish <names>` afterward |
| `--web-resource-type 3` (numeric API codes) | human types: `--type js`, `--type css`, ... |
| Editing managed web resources | nothing refuses it, and it leaves an unmanaged customization in that environment — change them in the unmanaged source solution |
| `ppds webresources get` or `push` for a PNG or other binary file | `get` refuses it (`WebResource.NotEditable`) and `push` skips it. To replace one: `ppds webresources update <name> <file>`, then `ppds webresources publish <name>` |

## Skill boundaries

| Need | Use instead |
|------|-------------|
| Ship web resources to another environment | ppds-solutions-alm (solution export/import) |
| Forms that reference these scripts | ppds-metadata (`ppds forms ...`) |
| Auth, environment selection, error codes | ppds-core |
