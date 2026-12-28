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

## The stand-in daemon

`peer-fixtures.ts` starts VS Code with `peer-host.ts` as its `ppds`: a JSON-RPC peer with fixed answers. The
production extension is loaded unchanged. Its daemon client finds the peer on `PATH`, which the setting
`ppds.daemon.allowPathFallback` allows; `VSCODE_CLI=1` keeps VS Code from replacing the test `PATH`.

The extension prefers a bundled (`bin/ppds`) or debug-built CLI over the peer, so the tests fail when one exists. A
Debug build of the solution creates the second one. Delete the file that the error names, then run the tests again.

The tests are skipped on Windows, where the POSIX start script cannot run. No test signs in or reaches Dataverse.

## Panel tests

`panels.spec.ts` opens each of the nine panels in the real window, with the same stand-in daemon, and checks that
the panel shows the environment the extension sends it. It then posts a message to the panel from the VS Code
window's own page, which has another origin, and checks that the panel ignores it. One more test checks a table
cell's tooltip. VS Code in the browser and remote windows are not covered.

## Page tests

`environment-switch.spec.mjs` runs the real panels and their real pages in a browser with no window, without VS Code
and with a daemon that is part of the test. It checks that a page keeps nothing of the previous environment after a
switch. It uses the browser that is already installed, Edge on Windows and Chrome elsewhere, and also runs on Windows:
`npm run test:e2e -- environment-switch`.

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
