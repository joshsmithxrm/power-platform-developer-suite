---
name: ppds-core
description: Install, authenticate, and safely operate the Power Platform Developer Suite (PPDS) CLI and MCP server against Microsoft Dataverse — auth profiles, environment selection, the environment-safety model, and error interpretation. Use when the user wants to connect to Dataverse with PPDS, set up `ppds` or `ppds-mcp-server`, manage auth profiles or environments, decide between the PPDS CLI and MCP surfaces, or interpret a PPDS error or exit code. Load this skill first before any other ppds-* skill.
license: MIT
metadata:
  ppds_cli_version_tested: "2.0.0-rc.3"
  ppds_mcp_version_tested: "2.0.0-rc.3"
---

# PPDS Core — connect, select, stay safe

PPDS (Power Platform Developer Suite) is a typed CLI, an MCP server, a VS Code
extension and NuGet libraries over Microsoft Dataverse. Docs:
https://joshsmithxrm.github.io/power-platform-developer-suite/

```bash
dotnet tool install -g PPDS.Cli   # CLI: `ppds`   (update: dotnet tool update -g PPDS.Cli)
dotnet tool install -g PPDS.Mcp   # MCP server: `ppds-mcp-server`
```

Verify: `ppds --version`. These skills describe PPDS **2.0**. The flag tables
in `references/cli-*.md` were captured from the published packages of the versions
in the header of this file ([provenance](references/candidate-provenance.json)):
where they differ from the installed `--help`, the help is right.

## Surface routing (applies to every ppds-* skill)

**Use the CLI if you have a shell.** It does everything. The MCP server is for
hosts without one: it only reads, with 15 tools for environments, queries, table
metadata, plug-ins, plug-in traces and solutions. Setup and the list:
[references/mcp-server.md](references/mcp-server.md).

**If you have only MCP, you cannot change anything.** Say so plainly, and give the
user the `ppds` command to run. Never look for a way around it.

## Authentication profiles

Profiles are stored per machine; the CLI, MCP server and VS Code extension share them.
All methods and exact flags: [references/cli-auth.md](references/cli-auth.md).

```bash
ppds auth create --name dev                    # browser (default): warn the user first, it opens a window and ends after 5 minutes
ppds auth create --name dev --deviceCode      # headless / SSH / containers
ppds auth create --name ci --applicationId <app-id> --clientSecret <secret> --tenant <tenant-id>
```

Also supported: certificate file/store (`--certificateDiskPath` /
`--certificateThumbprint`), `--managedIdentity`, and workload identity
federation (`--githubFederated`, `--azureDevOpsFederated`).

**CI jobs** need no profile: set all of `PPDS_CLIENT_ID`, `PPDS_CLIENT_SECRET`,
`PPDS_TENANT_ID` and `PPDS_ENVIRONMENT_URL`. They win over the active profile.

Manage: `ppds auth list`, `ppds auth select --index <n>` (or `--name <n>`), `ppds auth who`, `ppds auth update`, `ppds auth delete`.
**Never run `ppds auth clear` to fix a sign-in problem:** it removes the profiles, every saved secret of the user account, and saved sign-ins, on macOS and Linux also those used with another `PPDS_CONFIG_DIR`. Only the user can ask for it.

## Environment selection

A profile has one selected environment; commands accept per-call overrides.
Exact flags: [references/cli-env.md](references/cli-env.md).

```bash
ppds env list --filter contoso          # discover (name/URL/ID, partial ok)
ppds env select --environment <url-or-name>
ppds env who                            # identity + selected environment
```

Per-call override on most commands: `--environment <url>` and `--profile <name>`.
Spell options out. CLI 2.0 gave short ones a single meaning (`-e` is always
`--environment`, never `--entity`) and refuses the old meanings.
`ppds org ...` is an alias for `ppds env ...`.
A mistyped option or an empty target is refused with exit code 3; nothing is sent.

## The safety model — hard rules

These rules are not style; agents must follow them.

1. **Get the user's approval for the exact change before every write, whatever the
   type of the environment.** First run `ppds env who` (CLI) or `ppds_auth_who` (MCP)
   and tell the user the environment. `ppds env config <url> --show` prints its type;
   no `Type` line means that none is saved. PPDS does not ask for you: it refuses a
   write without `--confirm-env <url>` (exit code 11) only if the saved type is
   `Production` or `Unknown`, or if none is saved and Dataverse does not report a
   sandbox, developer or trial environment. Add `--confirm-env` only after the
   approval. `--force` does not replace that option; `--reviewed` of `ppds data update`
   and `delete` does. Never change or remove the type with `ppds env config` to get
   past the question.

2. **Multi-environment confirmation.** When a session has touched more than
   one environment, or a command carries an explicit `--environment`
   override, restate the exact target (URL, not nickname) and get the user's
   confirmation before executing any mutation.

3. **Preview before you execute.** Most PPDS mutation surfaces have a
   `--dry-run` preview: use it, show the user the result, then execute.
   `ppds data update --dry-run`, `ppds plugins deploy --dry-run`,
   `ppds plugin-traces delete --dry-run`, and friends. Only add `--force` /
   `--confirm-env` after the user has seen the preview and approved it. A "go
   ahead" given before the preview is not that approval. Without `--dry-run` —
   notably `ppds data import`, `ppds data copy`, `ppds solutions import` —
   say what will be written, and import into a sandbox first, with the user's
   approval for each of the two imports. For data moves,
   `ppds data analyze --schema <schema.xml>` previews dependencies.

4. **MCP sessions stay in their environment.** `ppds_env_select` works only for
   the URLs that the user listed with `--allowed-env`. If it refuses, that is on
   purpose: tell the user.

5. **Never bypass a refusal.** Exit code 9 (Forbidden), exit code 11
   (ConfirmationRequired), `Safety.ShakedownActive` —
   these are answers, not obstacles. Surface them to the user. Exit code 12 means
   that a write may have been made: look at the environment before you repeat it.

## Reading PPDS output

- **stdout is data, stderr is status.** Pipe-safe by design. Parse stdout;
  show stderr to humans.
- Machine-readable: `--output-format Json`, spelled out (before CLI 2.0, `-f` can be `--file`).
  It changes only the output: a command still writes its files and still asks.
  The result is in `data`. Before CLI 2.0, `auth`, `env` and `data` commands had no envelope.
- Quiet/verbose: `-q` warnings+errors only; `-v` debug; `--debug` trace.
- With JSON output, a failure is a JSON envelope on stdout with an
  `error.code` like `Connection.Throttled`; a mistyped command line gives only
  text and exit code 3. Test the exit code before you parse. Exit codes 0–12 and
  per-code agent actions: [references/error-codes.md](references/error-codes.md).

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
