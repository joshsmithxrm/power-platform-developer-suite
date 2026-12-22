# Extension E2E tests

The suite launches the compiled extension in an isolated VS Code development host. `npm run test:e2e` always compiles the extension first.

`VSCODE_E2E_VERSION` controls the downloaded VS Code build:

- `minimum` resolves the minimum version from `package.json` `engines.vscode`.
- `stable` (the default) resolves the current stable release.
- An exact version such as `1.116.0` tests that release directly.
- `insiders` is available for investigation but is not part of CI.

Extension pull requests build and drive `stable`; Full verification does the same for `minimum` and `stable`. Both use the tooling version in the repository's `.nvmrc` under `xvfb`. VS Code supplies the extension-host runtime: the minimum supported VS Code 1.116.0 embeds Node 22.22.1. The host bundle targets that runtime, and a separate Node 22 unit-test job checks compatibility. The harness uses a fresh user-data, extension, and workspace directory, and disables PPDS daemon auto-start so local state and credentials cannot affect smoke results.

Playwright assertion retries remain disabled. In CI only, the harness retries once when VS Code opens but the workbench fails to become ready within 60 seconds, a documented Electron UI-startup boundary. Test assertion failures are never retried. Traces and screenshots are retained on failure and uploaded by the workflow.

## Blocking CI gate

The stable lane gates extension changes through `build-status`. Full verification runs both minimum and stable and retains diagnostics on failure.

## DML confirmation tests

`dml-confirmation.spec.ts` runs with the Playwright suite and drives the DML confirmation
flow (`confirmDmlExecution`) in the Data Explorer and in a notebook, using the real modal
dialog, review quick pick and full-statement editor. The production extension is loaded
unchanged. Its daemon client spawns `ppds` from `PATH`, which the spec allows with the setting
`ppds.daemon.allowPathFallback`; for this spec `PATH` starts with a temporary shim that runs
`dml-confirmation-host.ts`, a deterministic JSON-RPC peer that answers the `daemon/hello` handshake. Requests,
`$/cancelRequest` notifications and error responses therefore cross the real
`vscode-jsonrpc` stdio transport. The peer answers from a control file the test writes and
logs every message, and the tests count unconfirmed requests, confirmed requests (the only
requests that could write) and cancellations from that log. A positive control confirms one
statement and checks that the log shows exactly one confirmed request, so the "no confirmed
request" assertions elsewhere are meaningful.

The spec runs in its own worker with three launch additions, set through the worker option
`vscodeLaunchOptions` in `fixtures.ts`: `window.dialogStyle` is `custom`, because native
dialogs cannot be driven from Playwright, `ppds.daemon.allowPathFallback` is on, so the peer on
`PATH` is started, and `VSCODE_CLI=1`, so VS Code keeps the test `PATH`
instead of resolving a login-shell environment. The spec fails, rather than skips, when a
bundled (`bin/ppds`) or debug-built CLI would take precedence over the peer. It is skipped on
Windows, where the POSIX shim cannot run. No test signs in, reaches Dataverse or runs real DML.

### Button order: what is asserted and what is only recorded

`specs/data-explorer.md` ("Buttons") says the product lists Show Full Statement first so that
VS Code makes it the primary action, and that Escape or closing the dialog never executes. The
tests assert that policy's rendered consequence on both surfaces, but not on every DML modal.
Cases 1+5 and 1+2 show nine DML modals per surface; four of them are checked for primary and
focus: case 1+5's first dialog of the Enter run and of the Escape run, and case 1+2's first
(long statement, review required) dialog and the dialog shown after the first review. The other
five (the Cancel-click and positive-control runs of 1+5, the dialog re-shown after the second
review and both dialogs of the long positive control in 1+2) are answered but not checked for
primary and focus.

- On the four checked dialogs, Show Full Statement is the only primary (default) button and has
  keyboard focus; Execute Anyway, when offered, is neither.
- A real Enter keypress takes the safe path on four dialogs per surface: three of the four
  checked dialogs (case 1+5's Enter run, and case 1+2's first dialog and its dialog after the
  first review) plus the long positive control's first dialog. The full statement opens with
  the review prompt and no confirmed request reaches the peer.
- The fourth checked dialog, case 1+5's Escape run, receives a real Escape keypress instead; it
  declines, and nothing confirmed is dispatched.
- For a long statement, no confirmed request reaches the peer before the review step; the
  long-statement positive control checks that its one confirmed request arrives after the
  review prompt was shown.
- Every real Enter or Escape keypress on a dialog (including Help: About in case 5) is sent only
  once the dialog is visible and its default button holds keyboard focus. VS Code's dialog acts
  on Enter only through the focused button, and it does not take focus back from a webview: if
  focus moves into the Data Explorer after the dialog opens, Enter does nothing and the dialog
  stays open. A failure of that check names focus, not the key. For the same reason the Data
  Explorer webview is given focus, and made the active editor, before Execute is clicked.

The physical order is only recorded, never asserted: each dialog's `button order` observation
holds the DOM order, each button's left edge and width on screen, the primary and focused
buttons, and the order the product lists the buttons in (read from `src/utils/dmlSafety.ts`,
not observed at runtime). VS Code arranges dialog buttons per platform. On Linux in a
left-to-right layout it moves Cancel next to the first listed button and reverses the row, so
Execute Anyway is drawn leftmost and Show Full Statement rightmost. That is VS Code's platform
behaviour, not a product defect, and the tests do not expect any particular physical position.

### What the DML tests do not cover

- **Native dialogs.** Button order, primary and focus are checked only in VS Code's custom
  in-workbench dialog. The default native dialog (GTK, Windows, macOS each order buttons their
  own way) is never observed; that needs a manual check in a real window on each platform.
- **Synthetic clicks.** A modal dialog blocks pointer input, so case 3a (abort while the
  warning modal is open) sends the cancel control its DOM click event. No user can do that; the
  case exercises the abort code path, not a user action. Case 3b checks first whether a pointer
  click can reach the cancel control while the review prompt is open, and clicks it for real
  if so; otherwise it records a `finding` line and uses the DOM click event too. Which branch
  runs depends on the window width. In CI, under a 1920x1080 xvfb screen, the Data Explorer
  Cancel button was reachable and was clicked. In the narrower default local window, VS Code
  places the review prompt over that button and the fallback branch runs. That `finding` line
  is an observation about VS Code's prompt placement at one width, not a product defect. The
  notebook Interrupt control has been reachable in every run so far.
- **Error data on a cancelled request (cases 4a/4b/4c): the peer only.** The peer holds the
  request, receives `$/cancelRequest`, and answers that id with a structured error six seconds
  later. In the middle of that window the tests assert that the surface says "Cancelling…
  waiting for the daemon" and states no outcome; it settles only after the answer, so a local
  rejection at cancel time would fail them. Case 4b checks that the peer's code and message are
  shown with "records may already have been changed"; case 4c answers with `Query.ParseError`
  and checks that records are not said to have changed. How long the real daemon takes to
  answer a cancelled request, and what it answers, is not observed here.
- **Statement characters (case 2).** The sent statement must equal the intended one and contain
  U+2028, U+2029 and U+0007. The dialog's statement part (from its `Statement:` line on) must
  show each marker attached to the statement's own word: `line<U+2028>`, `paragraph<U+2029>`,
  `bell<U+0007>`. The target name carries the same three characters, so a bare marker anywhere
  in the dialog would not prove the statement is rendered; the target name is checked
  separately in the dialog's environment line, the dialog title and the review prompt title. If
  a surface drops or normalises a character, the case fails; the check is never skipped.

### Records a green run keeps

Each test records `observation` annotations (dialog text, button order and geometry, rendered
titles, dispatch counts after Enter, Escape and Cancel, timings, the VS Code version). Every
observation is written to the report, to stdout (the CI job log) and to
`test-results/dml-e2e-observations.log`. In hosted CI the report and `test-results` folders are
uploaded only when the job fails, so a green CI run keeps the job log only; the report and the
observations file of a green run exist only on the machine that ran it. A product defect that
has an issue, such as a warning modal left on screen after an abort (#1663), is recorded as a
`[dml-e2e][known-issue #1663]` line and annotation, not asserted as correct. Other behaviour
seen in the real window that has no issue is recorded as a `[dml-e2e][finding]` line. Today
the only such line comes from case 3b's fallback branch, which records where VS Code placed the
review prompt at a narrow window width (see above); it does not report a product defect.

## Panel tests

`panels.spec.ts` opens each of the nine panels in the real window, with the same stand-in daemon, and checks that
the panel shows the environment the extension sends it. It then posts a message to the panel from the VS Code
window's own page, which has another origin, and checks that the panel ignores it. One more test checks a table
cell's tooltip. VS Code in the browser and remote windows are not covered.

## Native notebook host tests

Run `npm run test:notebook-host` for the current stable VS Code host. Set
`VSCODE_E2E_VERSION=minimum` to test the minimum declared in `engines.vscode`.
The runner downloads the selected host and uses temporary workspace, user-data,
extension, and PPDS config directories. AI features are disabled in the temporary
settings, including customization migration and plugin discovery. Windows child
hosts receive temporary user-profile and app-data directories; Linux child hosts
receive temporary XDG application directories without overriding HOME. A test-only extension loads the production serializer and controller
with an in-memory daemon, so these tests require no Dataverse credentials and
make no live Dataverse requests.

Coverage includes concurrent native SQL/FetchXML executions, captured bindings
and authentication identity, output attribution and record links, scoped
interruption and queues, and legacy file loading plus saved-binding reload. Unit tests
cover picker cancellation and Production/Unknown acknowledgement dialogs.
Passing host tests does not substitute for an authorized live sandbox check.

The `extension-e2e` job runs this suite under xvfb on the stable host for pull requests, and on the
minimum and stable hosts in Full verification, after the Playwright smoke suite, even if smoke assertions fail.
The native step has an eight-minute timeout inside the existing 25-minute job.
On failure, the seven-day diagnostics artifact includes `notebook-host.log`,
`notebook-host/host-run.json`, and available native VS Code logs from the temporary
profile. No live Dataverse credentials or fixtures are used.
