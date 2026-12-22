---
name: ppds-core
description: Install, authenticate, and safely operate the Power Platform Developer Suite (PPDS) CLI and MCP server against Microsoft Dataverse — auth profiles, environment selection, the environment-safety model, and error interpretation. Use when the user wants to connect to Dataverse with PPDS, set up `ppds` or `ppds-mcp-server`, manage auth profiles or environments, decide between the PPDS CLI and MCP surfaces, or interpret a PPDS error or exit code. Load this skill first before any other ppds-* skill.
license: MIT
metadata:
  ppds_cli_version_tested: "1.4.2"
  ppds_mcp_version_tested: "1.2.2"
---

# PPDS Core — connect, select, stay safe

PPDS (Power Platform Developer Suite) is a typed CLI, an MCP server, a VS Code
extension and NuGet libraries over Microsoft Dataverse. Docs:
https://joshsmithxrm.github.io/ppds-docs/

```bash
dotnet tool install -g PPDS.Cli   # CLI: `ppds`   (update: dotnet tool update -g PPDS.Cli)
dotnet tool install -g PPDS.Mcp   # MCP server: `ppds-mcp-server`
```

Verify: `ppds --version`. These skills describe PPDS **2.0**. The flag tables
in `references/cli-*.md` were captured from published CLI **1.4.2** and MCP
**1.2.2** ([provenance](references/candidate-provenance.json)): where they differ
from the installed `--help`, the help is right.

## Surface routing (applies to every ppds-* skill)

**The CLI is the primary surface for terminal agents.** Use the MCP server
instead when either holds:

1. The host has no shell (an MCP-only client), or
2. You want protocol-level session safety the shell cannot give you —
   `--read-only` (every write rejected for the session) and `--allowed-env`
   (environment switching locked to an allowlist). Setup:
   [references/mcp-server.md](references/mcp-server.md).

Where an MCP tool mirrors a CLI command this package names it, e.g.
`ppds env list` ↔ `ppds_env_list`. The captured public MCP server (1.2.2) exposes 41
tools — the authoritative list is
[references/mcp-tools.md](references/mcp-tools.md). The CLI surface is wider;
anything without an MCP tool routes to the CLI.

## Authentication profiles

Profiles are stored per machine; the CLI, MCP server and VS Code extension share them.
All methods and exact flags: [references/cli-auth.md](references/cli-auth.md).

```bash
ppds auth create --name dev                    # interactive browser (default)
ppds auth create --name dev --deviceCode      # headless / SSH / containers
ppds auth create --name ci --applicationId <app-id> --clientSecret <secret> --tenant <tenant-id>
```

Also supported: certificate file/store (`--certificateDiskPath` /
`--certificateThumbprint`), `--managedIdentity`, and workload identity
federation (`--githubFederated`, `--azureDevOpsFederated`).

**CI jobs** need no profile: set all of `PPDS_CLIENT_ID`, `PPDS_CLIENT_SECRET`,
`PPDS_TENANT_ID` and `PPDS_ENVIRONMENT_URL`. They win over the active profile.

Manage: `ppds auth list`, `ppds auth select --index <n>` (or `--name <n>`),
`ppds auth who`, `ppds auth update`, `ppds auth delete`, `ppds auth clear`.

## Environment selection

A profile has one selected environment; commands accept per-call overrides.
Exact flags: [references/cli-env.md](references/cli-env.md).

```bash
ppds env list --filter contoso          # discover (name/URL/ID, partial ok)
ppds env select --environment <url-or-name>
ppds env who                            # identity + selected environment
```

Per-call override on most commands: `--environment <url>` and `--profile <name>`.
Spell them out (short aliases vary). `ppds org ...` is an alias for `ppds env ...`.
A mistyped option or an empty target is refused with exit code 3; nothing is sent.

## The safety model — hard rules

These rules are not style; agents must follow them.

1. **Know your target before any mutation.** Run `ppds env who` (CLI) or
   `ppds_auth_who` (MCP) and state the environment to the user before the
   first write of a session. `ppds env config <url> --show` prints its type:
   `Production`, `Sandbox`, `Development`, `Test` or `Trial`; no `Type` line means
   `Unknown`. **Treat `Unknown` like `Production`: get the user's approval for
   the exact change. Do not count on PPDS to ask; not every command does.**
   Every command that writes, except the `ppds data` commands, refuses such an
   environment without `--confirm-env <url>`: add it only after that approval.

2. **Multi-environment confirmation.** When a session has touched more than
   one environment, or a command carries an explicit `--environment`
   override, restate the exact target (URL, not nickname) and get the user's
   confirmation before executing any mutation.

3. **Preview before you execute.** Most PPDS mutation surfaces have a
   `--dry-run` preview: use it, show the user the result, then execute.
   `ppds data update --dry-run`, `ppds plugins deploy --dry-run`,
   `ppds plugin-traces delete --dry-run`, and friends. Only add `--confirm` /
   `--force` after the user has seen the preview and approved it. A "go ahead"
   given before the preview is not that approval. Where no `--dry-run` exists —
   notably `ppds data import`, `ppds data copy`, `ppds solutions import` —
   import into a sandbox first and lean on the rule 1–2 confirmation gates; for
   data moves, `ppds data analyze --schema <schema.xml>` previews dependencies.

4. **MCP sessions get pinned.** Launch `ppds-mcp-server` with `--read-only`
   for analysis sessions, and `--allowed-env <url>` (repeatable) when
   switching must be possible. No `--allowed-env` flags means
   `ppds_env_select` is disabled — that is a feature, not a bug.

5. **Never bypass a refusal.** Exit code 9 (Forbidden), exit code 11
   (ConfirmationRequired), `Safety.ShakedownActive` —
   these are answers, not obstacles. Surface them to the user.

## Reading PPDS output

- **stdout is data, stderr is status.** Pipe-safe by design. Parse stdout;
  show stderr to humans.
- Machine-readable: `--output-format Json`, spelled out (before CLI 2.0, `-f` can be `--file`).
  It changes only the output: a command still writes its files and still asks.
- Quiet/verbose: `-q` warnings+errors only; `-v` debug; `--debug` trace.
- Non-zero exits carry a structured JSON error envelope on stderr with an
  `error.code` like `Connection.Throttled`. Exit codes 0–12 and per-code
  agent actions: [references/error-codes.md](references/error-codes.md).

## Common mistakes (do not invent these)

| Wrong | Correct |
|-------|---------|
| `ppds env select <name>` (positional) | `ppds env select --environment <name>` — the flag is required |
| `ppds auth select 1` | `ppds auth select --index 1` |
| `ppds auth login` / `ppds login` | `ppds auth create` (first time) or `ppds auth select` (existing) |
| `ppds env switch` | `ppds env select --environment <name>` |
| `--format json` / `--json` | `--output-format Json` |
| `pac auth create` patterns (e.g. `--url`) | PPDS is not PAC CLI — check [references/cli-auth.md](references/cli-auth.md) |

## Where to go next

| Need | Skill |
|------|-------|
| Read data: SQL / FetchXML queries, history | ppds-query |
| Plugin registration, deployment, trace debugging | ppds-plugins |
| Solutions, import jobs, env vars, connection refs | ppds-solutions-alm |
| Tables, columns, relationships, keys, choices, views, forms | ppds-metadata |
| Change data: update, delete, load, export/import/copy | ppds-data |
| Web resources pull/push/publish | ppds-webresources |
| Users, roles, diagnostics | [references/cli-users.md](references/cli-users.md), [references/cli-roles.md](references/cli-roles.md), [references/cli-logs.md](references/cli-logs.md) |
| Model-driven apps, data sources/providers, flows | no dedicated skill yet — `ppds model-driven-app`, `ppds data-sources`, `ppds data-providers`, `ppds flows`, or `ppds api request` |
| Anything else (raw Web API escape hatch) | `ppds api request` — prefer a typed command when one exists |
