# Verify a running PPDS surface

Use this optional guide to reproduce behaviour on a specific build. For a
small contribution, start with the [offline test matrix](../../CONTRIBUTING.md#build-and-test)
and report any gaps. Maintainers remain responsible for
[proof before merge](../../specs/test-gates.md#proof-before-merge), including
live checks before formal review when required.

| Change | Check |
|---|---|
| CLI command or output | [CLI](#cli) with help, success, empty and invalid inputs |
| TUI screen, input or rendering | [TUI](#tui) in a real PTY, including interaction |
| VS Code panel, queries, data or daemon RPC | [Extension](#extension), including actual panel interaction, plus the relevant CLI and service tests |
| MCP tools and server | [MCP](#mcp) through a client |
| Shared Application Services | Trace all callers and check each affected surface |
| Hooks, settings, scripts or guidance | [Tooling](#tooling) with synthetic fixtures |

## Before launching

Use a trusted revision, isolated test home and temporary PPDS configuration
(`PPDS_CONFIG_DIR`). Exclude inherited accounts, credentials, cached clients,
target overrides and personal settings. Use an isolated test account or
sandbox if necessary. A blank configuration alone does not isolate OS
credential stores. Keep screenshots and logs private. Choose a fresh,
absolute `TEMP` directory outside the checkout for exported evidence. The
harnesses also create session state beside the tools. Use a disposable
workspace you control, with no existing sessions or stale process files.
Use `close` only after verifying that the daemon is healthy and belongs to
your session. Never run it as a recovery step on stale or uncertain state.
Both harnesses can signal a process named by a stale session file during
`launch` or `close`. The operating system may have reused that identifier.
If a daemon exits unexpectedly, leave its session untouched and start from
a fresh isolated workspace. Check ownership again before any cleanup.

Use the [.NET and Node prerequisites](../../CONTRIBUTING.md#prerequisites).
For offline checks, prevent external access and use prepared SDKs and
dependencies. Restore, builds, the extension host and browser installation
can require downloads. Stop if a prerequisite is missing. For connected
reads, complete [Phase 0](../SAFE-SHAKEDOWN.md#phase-0) before **any**
network probe or client launch. Use the built binary directly or put `--`
before application arguments in `dotnet run --project src/PPDS.Cli -- ...`.
The optional host hook sees shell commands, not what scripts and long-lived
processes do later. Never use a wrapper to avoid a refusal. Live write
tests are separate. This guide grants no permission for them. Plan them
with [live test design](#live-test-design).

Run relevant unit tests first. For example, with dependencies prepared:

```bash
dotnet test tests/PPDS.Cli.Tests/PPDS.Cli.Tests.csproj -f net10.0 --filter "Category!=Integration" -v q
dotnet test tests/PPDS.Cli.Tests/PPDS.Cli.Tests.csproj -f net10.0 --filter "Category=TuiUnit" -v q
npm run ext:test
dotnet test tests/PPDS.Mcp.Tests/PPDS.Mcp.Tests.csproj -f net10.0 --filter "Category!=Integration" -v q
```

## Bash portability

Examples use Bash from the project root, including Git Bash on Windows.
PowerShell cmdlets such as `Test-Path` cannot run there. Use `[ -e path ]`,
`ls` or Python. Run PowerShell scripts under `pwsh`. In inline Python,
use forward slashes or a raw string for Windows paths. Otherwise `\t`
becomes a tab and `\U` can start a Unicode escape.

```bash
python -c "from pathlib import Path; print(Path('specs/README.md').is_file())"
```

## Recording evidence

Record the revision, platform, affected surface, test command or interaction,
expected and observed results and limitations. Example only:

| Check | Observation | Assessment |
|---|---|---|
| CLI invalid input | Exit 3, empty stdout, argument diagnostic on stderr | Expected |
| TUI focus | Tab moved from editor to grid, Escape restored focus | Expected |
| Extension | Panel opened but results never appeared within 30 s | Failed |
| MCP | Client unavailable | Untested |

For visual changes inspect the actual screenshot. Investigate failed
background tasks. If a harness cannot drive an interaction, describe the
missing capability and a possible improvement, and mark it untested.
Retest affected cases on the corrected revision. Provide only sanitized
evidence. Leave out addresses, identities, private paths and raw results.

## CLI

```bash
dotnet build src/PPDS.Cli/PPDS.Cli.csproj -f net10.0 -v q
src/PPDS.Cli/bin/Debug/net10.0/ppds --help
src/PPDS.Cli/bin/Debug/net10.0/ppds query sql --help
```

On Windows the apphost is `ppds.exe`. Confirm the new option appears.
Use the same build with an unknown command, missing arguments and no
profile. For supported commands test plain and `--output-format json`.
Parse stdout separately and check diagnostics and progress on stderr.
Record each process exit status before piping or running the next command.
[ExitCodes.cs](../../src/PPDS.Cli/Infrastructure/Errors/ExitCodes.cs)
defines 0 success, 1 partial success, 2 failure, 3 invalid arguments,
4 connection, 5 authentication, 6 missing resource, 7 mapping required,
8 validation, 9 forbidden, 10 precondition failed, 11 confirmation required
and 12 incomplete. Respect confirmation and target checks.

## TUI

Tool: `tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs` (`@microsoft/tui-test` +
the bundled PTY dependency). It runs `ppds interactive` in a 120x30 PTY behind a background
daemon; you read rows as text instead of interpreting screenshots.

- It launches `src/PPDS.Cli/bin/Debug/net10.0/ppds.exe`, so it currently
  works only on Windows. `launch --build` runs
  `dotnet build src/PPDS.Cli/PPDS.Cli.csproj -f net10.0` first.
- `launch` with a live session prints "TUI is already running". The old process remains active even if the build succeeded. Close your own session before rebuilding.
- The daemon exits after 30 minutes without a request.
- Session and log files live next to the tool
  (`.tui-verify-session.json`, `.tui-verify-daemon.log`); read the log before closing.

### Worked example

Start disconnected in the isolated workspace. Rendering needs Playwright Chromium.
For a connected exercise start a separate approved run after Phase 0.

```bash
# Phase A: build, launch, confirm it rendered
node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs launch --build
node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs wait "PPDS" 15000
node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs text 0

node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs rows
node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs key "alt+t"
node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs text 2
node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs key "escape"
node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs close
```

For the connected example only, repeat the first three commands in the authorized setup.
Inspect the active profile and environment on row 28. Only if authorized
to change selectors, use Alt+P or Alt+E, inspect the highlighted identity
and verify it before confirming with Enter. Never accept the first result
blindly. Verify the actual selected target again before querying. Inspect menu items before using Enter. The labels and row numbers below are examples.

```bash
# Phase B: drive the changed screen. This connected example requires Phase 0.
node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs key "alt+t"    # Tools menu
node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs key "enter"    # SQL Query (first item)
node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs wait "SQL Query" 5000
node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs text 2         # [ 1: SQL Query - <env name> ] [+]
node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs key "ctrl+a"   # select the pre-filled query
node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs type "SELECT TOP 10 name FROM account"
node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs text 4
```

Inspect the complete query and target before executing the approved read.
Use synthetic accounts only. Then check the returned count against the seed.

```bash
node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs key "F5"
node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs wait "rows" 30000
node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs text 24        # "Returned 10 rows in 298ms via Dataverse"
node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs render "$TEMP/tui-sql.png"

# Phase C: cleanup
node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs close
```

The SQL editor opens pre-filled with
`SELECT TOP 100 accountid, name, createdon FROM account`, and `type` inserts
at the cursor; read rows 4-9 to confirm the editor holds what you expect
before pressing F5.

### Commands

| Command | Purpose |
|---------|---------|
| `launch [--build]` | Start the TUI in a PTY; `--build` compiles first |
| `close` | Close the owned PTY and daemon |
| `text <row>` | Print one row, 0-29 |
| `key "<combo>"` | Send a keystroke (100ms settle) |
| `type "<text>"` | Type text, 30ms per character |
| `wait "<text>" [ms]` | Poll all rows until the text appears (default 10000) |
| `screenshot <file.json>` | Write `serialize()` output (text + colour shifts) as JSON |
| `render <file.png>` | Render the current screen to a PNG (headless Chromium + xterm.js) and print JSON with the path and the serialize payload |
| `rows` | Print the dimensions (`120x30`) |

Use the private `TEMP` directory for both `screenshot` and `render`. The
terminal state in stdout and JSON can contain sensitive data. Review images,
metadata and logs privately. For Marketplace images, follow the separate
[release criteria](../../specs/marketplace-listing.md).

### Keys

The tool accepts modifiers `ctrl`, `alt`, `shift` and the named keys
`enter`, `tab`, `escape`, `up`, `down`, `left`, `right`, `backspace`,
`delete`, `space`, `F1`-`F12`, or a single character.

- Modifiers are dropped on named keys, so `shift+tab` sends a plain Tab.
- `ctrl+<letter>` sends the control character; `shift` is ignored with it,
  so Ctrl+Shift shortcuts cannot be sent. Use the menu or the F-key
  alternative.

| Combo | PPDS TUI action |
|-------|-----------------|
| `tab` | Next widget |
| `enter` / `escape` | Activate / close dialog or cancel a running query |
| `alt+f`, `alt+t`, `alt+h` | File, Tools, Help menus |
| `alt+q` | Query menu (SQL Query screen) |
| `alt+p` / `alt+e` | Profile / environment selector |
| `up` / `down` | Lists, menus, tree views |
| `ctrl+t` / `ctrl+w` | New SQL Query tab / close tab |
| `ctrl+q` | Quit immediately, no confirmation |
| `F1` / `F12` | Keyboard shortcuts / error log |
| `F5` | Execute query |
| `F6` | Toggle focus between editor and results |
| `F7` / `F8` / `F9` | Execution plan / history / FetchXML |
| `F10` / `F11` | Toggle TDS Read Replica / FetchXML input |

Query menu, top to bottom: Execute, Show FetchXML, Show Execution Plan,
History, (separator), Filter Results, (separator), FetchXML Input,
TDS Read Replica.

### Screen layout (120x30, SQL Query screen)

| Rows | Content |
|------|---------|
| 0 | Title bar: "PPDS - Power Platform Developer Suite" |
| 1 | Menu bar: File, Query (SQL Query screen only), Tools, Help |
| 2 | Tab bar |
| 3 | Screen title (e.g. "SQL Query - Env Name") |
| 4-9 | Query editor |
| 10 | Splitter |
| 11-23 | Results table |
| 24 | Query status label ("Ready", "Mode: TDS Read Replica...", errors) |
| 25 | Inner frame border |
| 26 | (empty) |
| 27 | Error/notification bar |
| 28 | "Profile: ... Environment: ..." |
| 29 | Bottom border |

To inspect every row locally, only with synthetic data and private terminal output:

```bash
for i in $(seq 0 29); do echo "Row $i: $(node tests/PPDS.Tui.E2eTests/tools/tui-verify.mjs text $i)"; done
```

### When interactive verification is required

Verify interactions for changes in `src/PPDS.Cli/Tui/`, including
layout, widgets, borders, keyboard handlers, focus order, status bar, menu
items, dialogs, error messages. Service and data changes need the checks for their callers and the applicable live proof.

### Error recovery (TUI)

Only use `close` with a healthy daemon that you have verified belongs to
your session. If the process exited, ownership is uncertain or health
cannot be established, leave the session untouched. Use a fresh isolated
workspace for the next launch.

- After a failed launch, inspect the private daemon log in
  `tests/PPDS.Tui.E2eTests/tools/.tui-verify-daemon.log`. Check the build,
  subcommand and PTY dependencies before starting a new session.
- If `wait` times out and the daemon is healthy, use `text 0` and nearby
  rows to identify the current screen. If a read fails, stop and check
  the log. Extend the timeout only if the expected screen is still loading.

---

## Extension

Tool: `src/PPDS.Extension/tools/webview-cdp.mjs` (`@playwright/test` +
`@vscode/test-electron`). It drives a VS Code window through a background
daemon.

- A first launch can download VS Code. The extension loads
  from source (`--extensionDevelopmentPath`).
- `launch --build` runs `npm run compile` in `src/PPDS.Extension`, then
  `dotnet build src/PPDS.Cli/PPDS.Cli.csproj -c Debug` for the daemon.
  CSS changes need `--build` too: esbuild bundles the CSS, and webviews do
  not hot-reload it.
- `launch` with a live session prints "already running" and does not
  relaunch, so `close` before a rebuild.
- `launch --vsix <file>` installs a packaged VSIX into the session extensions
  directory instead. Start with a fresh session.
- `--session <name>` distinguishes instances.
  Use the same name for each command. Avoid `close --all` on shared machines.

**Always pass `--ext "power-platform-developer-suite"`** to `eval`, `click`,
`type`, `select`, `text` and `wait`. VS Code may have other webviews open
(walkthrough, settings); without `--ext` you can act on the wrong one.

### Worked example

This example is **connected**. Complete Phase 0 first. Use an exclusive
test workspace, a single PPDS webview and synthetic data.

```bash
node src/PPDS.Extension/tools/webview-cdp.mjs launch --build
```

In the isolated VS Code window, open the command palette manually. Find
`PPDS: Open Data Explorer`. Confirm the exact command and its context before
pressing Enter. Stop if the choice is ambiguous. The harness's `command`
helper runs the first fuzzy match automatically, so this step stays manual.

```bash
# Phase A: inspect the active panel before editing
node src/PPDS.Extension/tools/webview-cdp.mjs wait --ext "power-platform-developer-suite"
node src/PPDS.Extension/tools/webview-cdp.mjs connect
node src/PPDS.Extension/tools/webview-cdp.mjs screenshot "$TEMP/data-explorer.png"
node src/PPDS.Extension/tools/webview-cdp.mjs logs --channel "PPDS"
```

Verify the frame, target and current editor before replacing its text. Stop if any is ambiguous.

```bash
# Phase B: prepare an approved synthetic read
node src/PPDS.Extension/tools/webview-cdp.mjs eval 'monaco.editor.getEditors()[0].setValue("SELECT TOP 5 name FROM account")' --ext "power-platform-developer-suite"
node src/PPDS.Extension/tools/webview-cdp.mjs eval 'monaco.editor.getEditors()[0].getValue()' --ext "power-platform-developer-suite"
```

Confirm only the expected read is present and the panel targets the
approved fixture. Check completion and results before taking the screenshot.

```bash
node src/PPDS.Extension/tools/webview-cdp.mjs click "#execute-btn" --ext "power-platform-developer-suite"
node src/PPDS.Extension/tools/webview-cdp.mjs screenshot "$TEMP/after-query.png"
node src/PPDS.Extension/tools/webview-cdp.mjs logs

# Phase C: cleanup
node src/PPDS.Extension/tools/webview-cdp.mjs close
```

Inspect the screenshot and logs locally. Screenshots include the whole window.

Interaction checks are required for query, data and panel changes, including `SqlQueryService`, `RpcMethodHandler`, `QueryPanel`,
`query-panel.ts`, and anything under data rendering or panel interactions.

### Commands

| Command | Purpose |
|---------|---------|
| `launch [workspace] [--build] [--vsix file]` | Start VS Code with the extension (90s timeout) |
| `close [--all]` | Shut down VS Code and the daemon |
| `connect` | List webview frames: index, extension id, title, `*` if visible |
| `command "<title>"` | Open the command palette, type the title, press Enter on the first match |
| `wait [ms] [--ext id]` | Wait for a webview to appear (default 30000) |
| `screenshot <file.png>` | Capture the whole VS Code window (`--page`/`--ext`/`--target` are ignored) |
| `eval "<js>"` | Evaluate JS in the webview (or the workbench with `--page`); prints the JSON result |
| `text "<selector>"` | Print an element's `textContent` |
| `click "<selector>" [--right]` | Click (right-click with `--right`) |
| `type "<selector>" "<text>"` | Fill an input; falls back to click + Ctrl+A + typing |
| `select "<selector>" "<value>"` | Choose a `<select>` option |
| `key "<combo>"` | Press keys on whatever has focus in the window (`--page`/`--ext` do not apply) |
| `mouse <mousedown\|mousemove\|mouseup> <x> <y>` | Raw mouse event at window coordinates |
| `logs [--channel name]` | Console log of the window, or an output channel's log file |
| `notebook run` / `notebook run-all` | Run the focused cell / all cells |
| `download <publisher.name> <version>` | Fetch a Marketplace VSIX into the current directory, for `launch --vsix` |

Targeting flags for `eval`, `text`, `click`, `type`, `select`:
`--ext <id>` filters by extension id. `--target <N|active>` selects by
index after filtering or uses the single visible webview. `--page` targets
the VS Code workbench, including the sidebar, tabs, menus and palette.

Key names: `Enter`, `Escape`, `Tab`, `Backspace`, `Delete`, `ArrowUp`,
`ArrowDown`, `ArrowLeft`, `ArrowRight`, `space` (case-insensitive) or any
Playwright key name; modifiers `ctrl`, `shift`, `alt`, `meta`. `up`/`down`
are not mapped; use `arrowup`/`arrowdown`.

### Command titles

The palette shows each command as `PPDS: <title>` (category `PPDS` in
`src/PPDS.Extension/package.json`). Panels: `PPDS: Open Data Explorer`,
`PPDS: Open Notebooks`, `PPDS: New Notebook`, `PPDS: Open Solutions`,
`PPDS: Open Import Jobs`, `PPDS: Open Plugin Traces`,
`PPDS: Open Plugin Registration`, `PPDS: Open Metadata Browser`,
`PPDS: Open Connection References`, `PPDS: Open Environment Variables`,
`PPDS: Open Web Resources`. Other useful ones: `PPDS: Show Logs`,
`PPDS: Restart Daemon`, `PPDS: Select Profile`, and the
`PPDS Debug: Daemon Status` / `Extension State` / `Tree View State` /
`Panel State` diagnostics. Check `package.json` for other commands.
The helper presses Enter on the first fuzzy match. Panel titles can also
belong to tree-context commands ending in `ForEnv`. Use the manual palette
procedure above when more than one command could match.

### Patterns

Each snippet below is a separate example. Never paste the block as a
sequence. Only use trusted expressions and synthetic data. Never inspect
secrets with `eval`. Check focus before any shortcut and review each cell
before a notebook run. Do not execute an unreviewed notebook or change
a shared clipboard.

```bash
# Monaco: `type` does NOT work on the Monaco editor. Use eval.
node src/PPDS.Extension/tools/webview-cdp.mjs eval 'monaco.editor.getEditors()[0].setValue("SELECT TOP 10 name FROM account")' --ext "power-platform-developer-suite"
node src/PPDS.Extension/tools/webview-cdp.mjs eval 'monaco.editor.getEditors()[0].getValue()' --ext "power-platform-developer-suite"

# Context menu on a result cell, then pick Copy
node src/PPDS.Extension/tools/webview-cdp.mjs click "td[data-row='1']" --right --ext "power-platform-developer-suite"
node src/PPDS.Extension/tools/webview-cdp.mjs screenshot "$TEMP/context-menu.png"
node src/PPDS.Extension/tools/webview-cdp.mjs click ".context-menu [data-action='copy']" --ext "power-platform-developer-suite"

# Keyboard shortcut / command palette
node src/PPDS.Extension/tools/webview-cdp.mjs key "ctrl+shift+p"
node src/PPDS.Extension/tools/webview-cdp.mjs key "Escape"

# One approved synthetic notebook cell
node src/PPDS.Extension/tools/webview-cdp.mjs notebook run
```

**Notebooks:** use `notebook run`, which clicks the cell's run button.
Running a cell through `command "Notebook: ..."` opens the palette and
takes focus from the cell, and `key "ctrl+enter"` may trigger
`executeAndInsertBelow` depending on keybinding context. (`notebook run`
falls back to the palette only when it cannot find the button.)

### Logs

- `logs` prints the window's console messages captured since launch
  (`.webview-cdp-console-<session>.log` next to the tool; deleted on
  `close`, so read it first).
- `logs --channel "PPDS"` prints every `PPDS.log` under the session profile
  (`src/PPDS.Extension/tools/.webview-cdp-profile-<session>/logs/`). The
  profile persists across launches, so output can include earlier runs.
- The `PPDS` LogOutputChannel writes to
  `<user-data-dir>/logs/<window>/exthost/JoshSmithXRM.power-platform-developer-suite/PPDS.log`.
  Numbered files such as `1-CodeLens.log` belong to core VS Code services.

### When a screenshot is required

Required for changes to rendered UI: CSS, layout, theme variables, message
wiring (postMessage/onMessage), HTML templates, DOM structure. Also exercise changed registrations, handlers, error paths and enablement conditions where relevant.

### Error recovery (Extension)

- If launch fails or hangs, inspect the build output and private log files.
  Use `logs` or `close` only if you have verified the daemon is healthy and
  belongs to your session. Otherwise, leave the session untouched and use
  a fresh isolated workspace.

---

## MCP

```bash
dotnet build src/PPDS.Mcp/PPDS.Mcp.csproj -f net10.0 -v q
src/PPDS.Mcp/bin/Debug/net10.0/ppds-mcp-server --version --read-only
```

`--version` anywhere prints the version and exits 0 before validating
arguments or starting the host. Otherwise, unknown or invalid arguments
and combining both access modes produce an error on stderr and exit 3
before hosting. Set logging with `--log-level <level>` or
`--log-level=<level>`. The default is Warning unless
`PPDS_MCP_LOG_LEVEL` specifies a valid level.

The server starts read-only. Only the exact standalone `--allow-writes`
switch enables write mode. It does not override other protections. Verify
mode selection with isolated fixtures.
SQL remains SELECT-only in both modes. Check that a refused write in a
read-only session returns `Environment.ReadOnly` and ends with
“Writes are refused unless the server is started with --allow-writes.”

Test the protocol with an actual client.
[FormsProtocolTests](../../tests/PPDS.Mcp.Tests/Tools/FormsProtocolTests.cs)
uses `McpClientFactory` and `StreamClientTransport` with isolated services.
Complete `initialize` and the `notifications/initialized` notification before
`tools/list` or `tools/call`. Check argument
schemas, valid and invalid inputs, `content`, `isError` and useful diagnostics.
After startup, stdout carries JSON-RPC only. Logs belong on stderr.

For authorized live reads only, use the built server in an isolated MCP
client after Phase 0. Obtain permission before changing any persistent
client settings. Pass the bare `--read-only` flag. Never enable writes
for this exercise. Pin the approved `--profile` and `--environment` URL at
startup. Without `--allowed-env`, switching is disabled. If separately
authorized, repeat that flag only for approved URLs. A different
terminal's profile switch does not retarget an existing server. Confirm
the actual session identity, test valid reads and a safe invalid input,
and stop the server afterwards.

## Tooling

Use Python and pytest against the relevant files. These examples cover
registration paths, shell rules, signing-key protection, command decisions,
the launcher and documentation. Review tests before running them. Use
temporary homes and synthetic profiles and clear inherited credentials.

```bash
python -m pytest tests/test_hook_paths.py tests/test_settings_shell_rules.py tests/test_snk_protect.py -q -p no:cacheprovider
python -m pytest tests/hooks/test_shakedown_safety.py tests/hooks/test_shakedown_safety_launcher.py -q -p no:cacheprovider
python -m pytest tests/test_skill_bash_portability.py tests/test_metadata_canonical_nouns.py -q -p no:cacheprovider
```

Check that `.claude/settings.json` parses and its registered commands
resolve from the worktree root. `snk-protect.py` handles Edit and Write.
The safety launcher handles Bash and PowerShell. For synthetic hook
envelopes, assert the precise refusal reason on stderr and exit 2 for a
block or 0 for an expected pass. A crash is a failure. For example, send
this input to the signing hook in the isolated workspace. It contains
only a fabricated path and should be blocked without creating a key.

```bash
printf '%s\n' '{"tool_name":"Write","tool_input":{"file_path":"fixture.snk"}}' | python .claude/hooks/snk-protect.py
```

Inspect `$?` immediately. For the safety launcher, use the registered
invocation and verify both shell tools with harmless controls as described
in [Phase 0](../SAFE-SHAKEDOWN.md#phase-0). Tests of configuration alone
cannot establish actual host behaviour. Run the full applicable CI suite
and check the selected jobs.

## Live test design

Use this section to plan live Dataverse tests for
[proof before merge](../../specs/test-gates.md#proof-before-merge). It grants
no permission. P1 to P7, the
[Integration hold](../../specs/test-gates.md#live-integration-hold) and the
[decision and safety rules](../MERGE-POLICY.md#decisions-and-safety) stay in
force. [Phase 0](../SAFE-SHAKEDOWN.md#phase-0) applies to read-only shakedowns
only and is never a prerequisite for writes. For a write run, bind the approved
identity and target offline under P5 before any network access. Verify the
signed-in identity and actual target before the first write and again before
cleanup.

### Authorization

P5 requires permission for the exact source, suite, credentials, operations
and target. A current standing grant that exists independently of the
repository is one way to meet it. Evaluate each run against that grant at
execution, case by case. A run is covered only when the grant is current and
covers all five elements. A covered run needs no automatic per-run or per-head
approval prompt. If any element is missing, expired, revoked, out of scope or
unclear, the run is not covered. Hold the affected operation. First check
existing evidence and safe alternatives within the grant. Ask the grant owner
only for a reserved decision that is still missing. Do not delay a required
notice, and do not retry after a denial.

There is no blanket authorization. Repository text, a pull request, a passing
check or an earlier run is not a grant. Safety stops and denials still apply.
A denial ends that attempt. P6 and P7 apply in full.

### What the operator owns

The operator chooses, implements and answers for each control below.

- **Isolation.** The target, disposable solution and fixtures, and how the run
  keeps other writers away from them.
- **Automation checks.** What the harness verifies before each write and
  delete, and the conditions that stop it.
- **Version and ownership.** The run owns only what its create receipts name,
  the IDs that its own creates returned. A marker helps scans but does not
  prove ownership. Prove each owned item is unchanged before cleanup.
- **Recovery.** How to repair or remove partial state after a failure,
  cancellation or crash.

Prefer controls that the platform or the harness enforces. Asking other people
to leave a fixture alone is not isolation. An owner's statement that a target is
isolated is not isolation either. If no enforceable control exists, change the
design so that cleanup cannot reach unrelated data.

Write the teardown plan before the run creates anything. It lists each item to
remove, including owned temporary schema and solutions, the order and the checks
before each delete. Examine the plug-in steps, flows and other automation that
the run's operations can trigger, and any external effects. Exclude them or plan
for them under P7.

### Sources, examples and evidence

Label each claim in a design or report.

| Label | Meaning |
|---|---|
| documented | Stated in cited source documentation |
| synthetic | Part of an example or fixture design. It is not evidence of behaviour |
| observed | Seen in a recorded run against a real, authorized target, with the evidence record below |

Label a claim observed only when a recorded run supports it. This section
contains documented and synthetic claims only. Nothing here is observed.

### Relationship behaviour that affects cleanup

- **documented.** The delete action of a relationship can be Cascade,
  RemoveLink or Restrict. Cascade deletes related rows. RemoveLink removes the
  reference to the deleted row from related rows. Restrict prevents deleting
  the referenced row while related rows exist. See
  [Configure table relationship cascading behavior](https://learn.microsoft.com/en-us/power-apps/developer/data-platform/configure-entity-relationship-cascading-behavior).
- **documented.** Model-driven apps enforce ApplicationRequired. Dataverse
  enforces SystemRequired only for columns that the system creates, and custom
  columns cannot use it. See
  [Column definitions](https://learn.microsoft.com/en-us/power-apps/developer/data-platform/entity-attribute-metadata).
  ApplicationRequired is therefore not a platform guard for API writes, and a
  synthetic lookup cannot rely on SystemRequired.
- **synthetic.** A cleanup race follows from RemoveLink. A run confirms that
  its parent row has only owned dependents. Another writer then links an
  unrelated row to that parent. The run deletes the parent, and the platform
  clears the lookup on the unrelated row. A version check on the parent may
  still pass, because the new link changed the dependent row, not the parent.

A delete can also follow other relationships of the parent table, including
system relationships. Check every relationship of the table, not only the one
under test. Restrict protects only the relationship that carries it. Control
every path a delete can reach, including schema teardown such as deleting a
synthetic table or column. Version checks and a scan before the delete are not
enough alone. Before any delete that could reach unrelated rows, choose one
enforceable answer.

1. Use Restrict on the synthetic relationship and control every other path.
   Delete owned dependents first, each by receipt after rechecking its version,
   then delete the parent. A refused delete is not proof of an unknown
   dependent. Investigate the cause without removing links or retrying.
2. Run in an exclusive disposable environment that no other writer can reach,
   under an approved lifecycle (P7).
3. Otherwise do not delete the parent. If safe teardown cannot be assured
   before the run, redesign before provisioning anything. Try every other
   authorized design before asking the maintainer for a reserved decision. If
   the gap is discovered after creation, do not remove the parent row or the
   disposable solution. Record the affected leftovers and escalate them under
   P6.

On every outcome, including failure and cancellation, recheck versions and run
a cleanup scan independent of the run's own records. Remove owned temporary
schema or a solution only when its contents are exactly the receipted items.
Never remove a solution with unknown or unowned contents.

### Example with a temporary web resource

This synthetic example suits a change that creates, updates and deletes web
resources.

- **documented.** New and deleted customizations are published automatically.
  Later updates to existing user interface components follow different rules.
  Only published customizations are included when a solution is exported. See
  [Publish customizations](https://learn.microsoft.com/en-us/power-apps/developer/model-driven-apps/publish-customizations).
- **documented.** Creating or deleting a component publishes it automatically.
  While a component is published, a standard Retrieve and RetrieveUnpublished
  return the same values. They differ only after an unpublished update. See the
  Remarks of
  [RetrieveUnpublishedRequest](https://learn.microsoft.com/en-us/dotnet/api/microsoft.crm.sdk.messages.retrieveunpublishedrequest?view=dataverse-sdk-latest).

Not sending a publish request therefore does not keep a new web resource
unpublished. Plan for apps and users of the target to load the content from
the create onwards, and for the delete to take effect for them at once. A
solution export leaves out unpublished drafts, so it is not evidence of the
draft.

Before requesting permission, trace the whole lifecycle in the teardown plan:
the create and anything it adds implicitly, such as solution membership, each
edit, the delete and cleanup, who can see the content and when, automation
that the operations can trigger, exposure of the name and content, retention
of anything left behind, and failure and recovery at each step. If the trace
cannot show a safe teardown, do not create anything. Redesign before
provisioning. Put every reserved decision known at that point into one
request. P7 applies to the create and to the delete. Explicit prior maintainer
approval and the affected owner's permission must cover both before the
create. P5 still applies at execution, and this preflight grants nothing.
Preparing a request never delays a required stop or notice.

Write these expected comment values into the plan, with A the initial comment
and B its replacement. They follow from the documented claims above. Only a
recorded run can make them observed.

| After | Draft (RetrieveUnpublished) | Published (standard Retrieve) |
|---|---|---|
| Create | A | A |
| Edit, not published | B | A |
| Rejected invalid update | B | A |

1. Only after that coverage, create a JavaScript web resource whose content is
   only comment A, in the run's disposable solution, with a unique name that
   carries the run marker. Record its receipt.
2. Never send a publish request, such as PublishXml or PublishAllXml. Do not
   add the web resource to a form, site map, app or any other component, and
   do not reference it from anything.
3. Read it back with two separate SDK calls, each independent of PPDS:
   RetrieveUnpublished for the draft and a standard Retrieve for the published
   content. Expect A from both. Compare name, type and solution membership
   with the planned values.
4. Replace A with comment B. Read back the same way and expect draft B and
   published A. Check the published value rather than inferring it from the
   missing publish request.
5. For controlled failure, send one invalid update that the platform should
   refuse. Check the error, then read back the unchanged pair: draft B and
   published A.
6. Before cleanup, recheck the identity, target, receipt and version, and check
   the dependencies of the web resource. Do not assume the delete itself can be
   made conditional on the version. When conditional deletion is not
   supported, require enforceable protection from unnoticed changes, including
   changes by concurrent writers, between the check and the delete. Delete it
   only if the P7 coverage of the delete is still current, that protection
   holds, all match and nothing depends on it.
7. If teardown cannot be shown safe after the create, do not delete it. Leave
   it unchanged, record it as a leftover and escalate it under P6 and P7.
   Holding is not approval to keep it. Keeping it after that escalation needs
   its own decision.

An unexpected effect stops the affected operations before their next step,
including further edits and the delete. Examples are a value other than the
expected pair, a reference or dependency that the run did not create, or
automation outside the plan. Escalate at once and hold the item as in step 7.
A create whose response is lost can leave a published item without a receipt.
Locate it only with an independent read, never delete it by its marker alone,
and escalate it.

### Example with a deferred lookup update

This synthetic example suits a change that sets a lookup in a later pass, as an
import does when the parent may not exist yet.

1. Create dedicated synthetic parent and dependent tables in the disposable
   solution, with a Restrict lookup. No other test uses them. Schema changes
   follow P6.
2. Create parent rows and dependent rows with an empty lookup. Record receipts,
   versions and counts.
3. Run the deferred update. Read each dependent back separately and expect the
   ID of its parent.
4. For cancellation, start a second batch and cancel it before its deferred
   update. Cancellation can race with the work. Read back every owned row and
   reconcile the actual counts of rows written and links set with the report.
   Complete or remove only owned rows.
5. For the safe Restrict case, expect deleting a linked owned parent to be
   refused.
6. Keep destructive verification, such as deleting a parent to see RemoveLink
   clear a lookup, as an isolated alternative inside disposable fixtures that
   no other writer can reach (answer 2 above).
7. For cleanup, delete owned dependents, then parents, each by receipt after
   rechecking its version. Then remove the synthetic tables and solution as
   planned.

### Evidence record

Copy this record to the pull request for each live run. Use neutral labels.
Leave out secrets, addresses, identities, grant content and raw results.

```text
Commit:
Suite and operations:
Target (neutral label):
Authorization: covered at execution yes/no (no grant content)
Isolation and fixtures:
Expected result and its label:
Observed result:
Independent check:
Counts created, changed, refused and removed:
Controlled failures and cancellation:
Cleanup, leftover scan and residual state:
Gaps and escalations:
```

### Escalation

Stop and escalate to the maintainer on an access denial, a target or identity
mismatch, an unexplained or uncertain delete refusal, a version or ownership
mismatch, an unknown linked row, a leftover after cleanup or doubt about
coverage. A refusal that a controlled failure case expects is a test result,
distinct from an access denial. Record it without escalating. Do not
retry through another route. For wrong data, data loss or a write outside the
fixtures, follow the
[decision and safety rules](../MERGE-POLICY.md#decisions-and-safety).
