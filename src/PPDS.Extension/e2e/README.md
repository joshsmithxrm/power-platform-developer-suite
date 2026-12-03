# Extension E2E tests

The suite launches the compiled extension in an isolated VS Code development host. `npm run test:e2e` always compiles the extension first.

`VSCODE_E2E_VERSION` controls the downloaded VS Code build:

- `minimum` resolves the minimum version from `package.json` `engines.vscode`.
- `stable` (the default) resolves the current stable release.
- An exact version such as `1.116.0` tests that release directly.
- `insiders` is available for investigation but is not part of CI.

CI builds and drives both `minimum` and `stable` with the tooling version in the repository's `.nvmrc` under `xvfb`. VS Code supplies the extension-host runtime: the minimum supported VS Code 1.116.0 embeds Node 22.22.1. The host bundle targets that runtime, and a separate Node 22 unit-test job checks compatibility. The harness uses a fresh user-data, extension, and workspace directory, and disables PPDS daemon auto-start so local state and credentials cannot affect smoke results.

Playwright assertion retries remain disabled. In CI only, the harness retries once when VS Code opens but the workbench fails to become ready within 60 seconds, a documented Electron UI-startup boundary. Test assertion failures are never retried. Traces and screenshots are retained on failure and uploaded by the workflow.

## Blocking CI gate

The monitored ramp was promoted to a blocking gate after four consecutive clean declared-minimum/stable matrix runs, including pull-request and `main` runs, completed without consuming the startup retry. A failure in either lane now fails `build-status`. Traces and screenshots are still uploaded on failure so a blocking failure retains its diagnostics.

## DML confirmation tests

`dml-confirmation.spec.ts` runs with the Playwright suite and drives the DML confirmation
flow (`confirmDmlExecution`) in the Data Explorer and in a notebook, using the real modal
dialog, review quick pick and full-statement editor. The production extension is loaded
unchanged. Its daemon client spawns `ppds` from `PATH`; for this spec `PATH` starts with a
temporary shim that runs `dml-confirmation-host.ts`, a deterministic JSON-RPC peer. Requests,
`$/cancelRequest` notifications and error responses therefore cross the real
`vscode-jsonrpc` stdio transport. The peer answers from a control file the test writes and
logs every message, and the tests count unconfirmed requests, confirmed requests (the only
requests that could write) and cancellations from that log. A positive control confirms one
statement and checks that the log shows exactly one confirmed request, so the "no confirmed
request" assertions elsewhere are meaningful.

The spec runs in its own worker with two launch additions, set through the worker option
`vscodeLaunchOptions` in `fixtures.ts`: `window.dialogStyle` is `custom`, because native
dialogs cannot be driven from Playwright, and `VSCODE_CLI=1`, so VS Code keeps the test `PATH`
instead of resolving a login-shell environment. The spec fails, rather than skips, when a
bundled (`bin/ppds`) or debug-built CLI would take precedence over the peer. It is skipped on
Windows, where the POSIX shim cannot run. No test signs in, reaches Dataverse or runs real DML.

While a modal dialog is open it blocks pointer input, so the abort-during-modal cases send the
cancel control its DOM click event directly. A modal that stays on screen after an abort is
recorded as a `known-issue` annotation for #1663, not asserted as correct. Each test also
records `observation` annotations (dialog text and button order, rendered titles, dispatch
counts, the VS Code version) in the report and on stdout.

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

The blocking `extension-e2e` CI matrix runs this suite under xvfb on both minimum
and stable hosts after the Playwright smoke suite, even if smoke assertions fail.
The native step has an eight-minute timeout inside the existing 25-minute job.
On failure, the seven-day diagnostics artifact includes `notebook-host.log`,
`notebook-host/host-run.json`, and available native VS Code logs from the temporary
profile. No live Dataverse credentials or fixtures are used.
