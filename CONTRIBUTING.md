# Contributing to PPDS

PPDS provides a CLI, TUI, RPC daemon, MCP server, VS Code extension and .NET
libraries for Microsoft Dataverse. You can build, test and submit a fix using
your own tools without a Dataverse account. Start with the [project
structure](#project-structure) or jump to [build and test](#build-and-test).

**Report vulnerabilities privately** using [the security policy](SECURITY.md).
If a change risks wrong results, data loss or a write to the wrong environment,
stop the affected operation and alert a maintainer immediately. Keep credentials,
private environment details and personal information out of reports and logs.

## Prerequisites

Install only what the surface you are changing needs:

| You are changing | You need |
|------------------|----------|
| CLI, TUI, MCP server or a NuGet library | .NET SDK 10.0.115 or a later 10.0.1xx patch (selected by `global.json`), plus the .NET 8 and 9 runtimes to run the test commands below |
| VS Code extension | The .NET SDK above, Node.js 26 (the version in `.nvmrc`) and VS Code |
| TUI snapshot tests | The .NET SDK and Node.js |
| Python scripts under `scripts/` or `tests/` | Python 3 with `pytest` and `pyyaml` |
| PowerShell scripts under `scripts/` | PowerShell 7 |

Building a CLI fix needs only the .NET SDK and Git. Running the tests needs the
.NET 8 and 9 runtimes as well: most test projects target `net8.0;net9.0;net10.0`
and the `PPDS.DocsGen.*` test projects target `net8.0` only, so `dotnet test
PPDS.sln` runs on all three. With only the SDK, test one multi-targeted project
on .NET 10, for example
`dotnet test tests/PPDS.Cli.Tests/PPDS.Cli.Tests.csproj -f net10.0 --filter "Category!=Integration"`.

The Node version above is for repository tooling. The extension itself runs on
the Node bundled with VS Code and must stay compatible with Node 22 and the
minimum VS Code version in `src/PPDS.Extension/package.json`; CI checks both.

## Get the code

```bash
git clone --branch develop https://github.com/joshsmithxrm/power-platform-developer-suite.git
cd power-platform-developer-suite
```

Opening `ppds.code-workspace` in VS Code gives you solution navigation and the
debug configurations below. You can also open the root folder for .NET-only work,
or `src/PPDS.Extension/` for extension-only work.

For a dev container, install Docker and the Dev Container CLI, then run
`./scripts/devcontainer.ps1 up` followed by `./scripts/devcontainer.ps1 shell`
in PowerShell. The helper clones the default branch into a separate Docker
volume on first use. Use the helper before opening the container directly.
It can retry an empty volume after a failed clone. If the volume contains
an incomplete checkout or a different origin, inspect and back up its
contents before repairing it. The helper leaves those files in place.
Subsequent `up` calls leave existing branches and worktrees alone. In
another host terminal, run `./scripts/devcontainer.ps1 sync` to fetch
the public PPDS origin from inside the container. Like the first clone,
this needs network access. It leaves local branches, working files and
stale tracking refs in place.

Inside the volume, keep the clone URL above as `origin` and add your fork
as a separate remote. Even `shell root` requires that exact origin and a
tracked `PPDS.sln` in the main checkout. This does not constrain your
host checkout.

### Worktree dashboard

The optional `dev` shortcut shows local Git status for checkouts under
`.worktrees`. Use Tab to complete a checkout name or `dev status <name>`
for details. Ahead and behind counts use each checkout’s local tracking ref
for `origin/main` or, if absent, `origin/master`. A question mark means
the comparison is unavailable. The dashboard no longer
reads personal workflow files or reports pipeline and PR state. The
`dev pr` shortcut and `scripts/workflow-state.py` have been retired.
To inspect a pull request, run `gh pr view --web` in its worktree or use GitHub.
Existing ignored `.workflow` files stay local and are left untouched.

### Working with existing container changes

Use the direct launcher in the updated checkout. A previously loaded
`dev` function, a personal copy or an older checkout can still start an
older launcher. If you use the optional shortcut, review and dot-source
`./scripts/dev-profile.ps1` again from the updated checkout. It now uses
the adjacent `dev.ps1` without searching personal folders. Container
shortcuts require that same checkout.

The helper no longer provides `send`, `push`, `rebase` or `reset`.
The `dev push` and `dev reset` shortcuts are also retired. Your host
checkout and the container volume are independent. Prefer editing in
the checkout where you plan to commit.

Inside the container, check `git worktree list`, `git status --ignored`
and `git branch -vv`. For an ordinary contribution, start from the
verified `origin/develop` after syncing. For example, at the repository
root, use `git worktree add --no-track -b <feature> .worktrees/<feature> origin/develop`
with a new, simple branch name. Substitute your own names for placeholders.

The picker offers registered direct children of `.worktrees` whose Git
pointers match in both directions. Use `./scripts/devcontainer.ps1 shell root`
on the host to open the main checkout even if a linked checkout is stale.
If a directory is missing from the picker, back it up before inspecting
`git worktree list --porcelain` and the checkout's `.git` file. A copied
folder may still share the original's index. Avoid staging, pruning or
repairing it until you have verified the original checkout and registration.
Create a new worktree and recover intended edits from your backup.

To update an existing private feature branch, first save and back up
your work, including ignored files. Confirm the checkout and intended
base with `git branch --show-current` and `git log --oneline --left-right HEAD...origin/develop`.
Start with a clean worktree. Create a recovery ref with
`git branch <unused-backup-name> HEAD`. If you choose to replay your own
commits, use `git rebase --no-update-refs --no-autostash origin/develop`
on a Git version that supports those options. Stop on errors. For a
conflict, inspect `git status` and use `git rebase --abort` to abandon
an in-progress rebase. Avoid rewriting shared branches.

To move a change between them, use a feature branch on a remote you trust.

1. In the source checkout, check `git status`, stage the intended paths and
   review `git diff --cached` before committing. Check that the branch history
   contains only work you intend to share.
2. Check `git remote get-url --push --all <remote>`. Stop unless there is
   exactly one intended, trusted push destination.
   Preview with `git push --dry-run <remote> HEAD:refs/heads/<new-branch>`.
   If the destination and commits are correct and you have permission, repeat
   without `--dry-run`. Use a new branch name. Stop on rejection.
   Record the source commit ID with `git rev-parse HEAD`.
3. In the other checkout, verify the remote, fetch that branch with
   `git fetch <remote> <new-branch>` and inspect `git log HEAD..FETCH_HEAD`
   and `git diff HEAD...FETCH_HEAD`. Check that `git rev-parse FETCH_HEAD`
   matches the recorded source commit ID. Review that ID in a new directory with
   `git worktree add -b <new-local-branch> <new-directory> <commit-id>`.
   Keep the original branches and any local changes intact.

Use your own authenticated remote only in a trusted checkout. If you do
not have credentials in the container, keep work there local or use the
host for new work. Never mount your host credential store for this purpose.

Setup restores the solution without requiring a host Git identity or a
personal account. Configure your Git identity before committing.

The container uses the fixed `vscode` user (UID and GID 1000) for its named
volumes, independent of the host UID. Workspace, NuGet cache and PPDS
profile volumes persist across rebuilds.
Use them only with trusted code. Existing containers retain their original
mounts. If you see a legacy mount warning, do not enter that container.
Use one container and one host checkout at a time. Named volumes are shared
across checkouts. An older launcher can still remove work from a shared
volume. Stop using older launchers, including from linked checkouts.
Inventory all mounts, including old session volumes and host bind mounts.
Use Docker's volume backup tools to save each volume to a protected
location outside Docker. Check `ppds-workspace`, `ppds-nuget-cache`,
`ppds-auth-cache` and any additional volumes such as the legacy
`ppds-claude-sessions`. Keep session data and profile backups private.
Stop writers before backing up, and verify a restore to separate volumes
before cleanup. Save any work outside the mounted volumes separately.

For a rebuild, verify the container and its mounts in Docker first.
From the host, `./scripts/devcontainer.ps1 down` forcibly removes the
verified container for this checkout, including its writable layer, while
retaining named volumes. If another container uses one of these volumes,
even while stopped, inspect it separately. The helper refuses shared use.
After a successful removal, run `./scripts/devcontainer.ps1 up` from
the updated checkout. Inspect the resulting mounts and use `git status`
in the new container to verify your work. No volume deletion is required.

### Debugging in VS Code

| Debug configuration (F5) | Purpose |
|--------------------------|---------|
| `.NET: Debug TUI` | Launch the interactive TUI |
| `.NET: Debug CLI` | Debug the CLI with custom arguments |
| `.NET: Debug Daemon` | Run the RPC daemon the extension talks to |
| `Extension: Run` | Launch the extension development host |
| `Full-Stack: Daemon + Extension` | Debug both sides of the RPC connection |

## Build and test

After restoring dependencies, start with a local test for the surface you changed.
Unit tests need no Dataverse environment or credentials. Isolate temporary test
homes and configuration so a test cannot change the user's real settings.

### .NET (CLI, TUI, MCP, libraries)

```bash
dotnet build PPDS.sln -v q
dotnet test PPDS.sln --filter "Category!=Integration" -v q

# One test project, which is much faster
dotnet test tests/PPDS.Cli.Tests/PPDS.Cli.Tests.csproj --filter "Category!=Integration"

# TUI logic only
dotnet test PPDS.sln --filter "Category=TuiUnit"
```

To try your build as the installed `ppds` tool, run `pwsh scripts/Install-LocalCli.ps1`.
It packs the CLI and reinstalls it as a global tool.

If a Windows build fails with "used by another process", something (often a
running `ppds` daemon, TUI or VS Code window) holds files under `bin/`. Close it,
or build only the projects you changed, for example
`dotnet build src/PPDS.Cli/PPDS.Cli.csproj -v q`.

### VS Code extension

```bash
npm install --prefix src/PPDS.Extension
npm run typecheck:all --prefix src/PPDS.Extension
npm run ext:lint
npm run ext:test
npm run ext:compile
```

`npm run ext:lint` checks command metadata and runs ESLint. PPDS no longer
configures Git hooks during extension setup. See [older installations](#older-installations)
if an earlier install enabled a hook in your clone.

`npm run ext:compile` runs esbuild, which does not type-check. Run
`typecheck:all` too, or type errors reach CI (and users) unnoticed. CI also runs
the end-to-end suite (`npm run ext:test:e2e`, which downloads VS Code) and an
advisory dead-code check (`npm run dead-code --prefix src/PPDS.Extension`).
To install a dev-versioned build into your own VS Code, run `npm run ext:local`.

See [src/PPDS.Extension/DEVELOPMENT.md](src/PPDS.Extension/DEVELOPMENT.md) for how
the extension is put together and how to add panels and daemon methods.

### TUI snapshot tests

```bash
npm install --prefix tests/PPDS.Tui.E2eTests
dotnet build src/PPDS.Cli/PPDS.Cli.csproj -f net10.0
npm run tui:test
```

Snapshots in `tests/PPDS.Tui.E2eTests/tests/__snapshots__/` are committed
baselines. After an intentional visual change, regenerate them with
`npm run tui:test:update` and commit them with the code that changed them.

### Python scripts and CI policy

```bash
pip install pytest pyyaml
python -m pytest tests/ -q
```

### Checking a running surface

The [verification guide](docs/runbooks/verification.md) covers the CLI,
TUI, extension and MCP server. The tools can use your active profile.
Use the isolated offline setup and leave connected checks to an authorized
maintainer. See [Phase 0](docs/SAFE-SHAKEDOWN.md#phase-0) before any live read.

### Live and integration tests

Leave tests marked `[Trait("Category", "Integration")]` to maintainers. Many
require a real environment and skip when credentials are missing. PR workflows
use no Dataverse credentials and the `Integration Tests` workflow is on hold.
A skip provides no live evidence. Describe the expected behaviour and gaps in
your PR. Maintainers arrange any required [live verification](specs/test-gates.md#proof-before-merge)
with separate permission before merging. Never share credentials or point
untrusted code at an environment.

### Single-file plugin extraction

Changes to plugin extraction are checked by the `single-file-extraction` job in
`.github/workflows/test.yml`, which publishes the real single-file CLI for every
shipped runtime and runs `scripts/ci/smoke_single_file_extraction.py` against it.
The job's steps are the commands to reproduce it locally. The smoke script requires
the account's reference-assembly cache to be absent and never removes an existing
one: use `--allow-existing-cache` for an explicitly reported local warm-cache
check, which does not prove cold creation.

## Writing tests

| Area | Kind of test | Category trait | Notes |
|------|--------------|----------------|-------|
| Application Services | Unit, mocked dependencies | `Unit` | Mock `IDataverseConnectionPool` and `IProgressReporter` |
| Dataverse SDK behaviour | FakeXrmEasy | none needed | In `tests/PPDS.Dataverse.IntegrationTests`, based on `FakeXrmEasyTestsBase`; runs in the unit filter |
| Query engine | Unit, pure functions | `Unit` | Deterministic transforms |
| CLI commands and MCP tools | Unit, mocked services | `Unit` | Handlers are thin; test the service, plus parameter validation |
| TUI logic | Unit | `TuiUnit` | Extracted logic, not Terminal.Gui rendering |
| Extension panels | Vitest | n/a | Message contracts and handler behaviour |
| Live Dataverse | Integration | `Integration` | In `tests/PPDS.LiveTests` |

Tests mirror the source path under `tests/`, and test classes are named
`{ClassUnderTest}Tests`:

```
src/PPDS.Cli/Services/ConnectionService.cs
tests/PPDS.Cli.Tests/Services/ConnectionServiceTests.cs
```

When a test covers an acceptance criterion from a spec in `specs/`, tag it with
`[Trait("AC", "AC-12")]` and reference the test from the spec's AC table.

`codecov.yml` configures a non-informational patch-coverage status for new code
with an 80% target and a 5% threshold, so Codecov reports it as pass or fail. GitHub requires
`build-status` and `test-status`. Review Codecov results alongside them.
`scripts/Test-NewCodeCoverage.ps1` gives a similar local view.

## Older installations

The repository no longer ships a pre-commit hook. Run the [build and test
commands](#build-and-test) for the components you change. If your team used
the old helper to launch local scripts in `scripts/hooks/pre-commit.d`, arrange
to run those scripts separately. Review them first.

Older extension installs could set the repository's `core.hooksPath` to
`scripts/hooks`, replacing a custom local path or masking inherited hooks.
An old setting can still mask other hooks even after the helper is gone.
Updating leaves existing settings in place. Installing from an older branch
can set the path again. Check the values and their sources in the affected
worktree with
`git config --show-origin --show-scope --get-all core.hooksPath`. An unset key
returns no value and exit status 1. Git can still use its default hooks directory.

Keep intentional settings. If you recognize an unwanted entry from an old
install in the repository config, back up that file first. Restore the prior
path from a trusted record, or remove only that exact entry if you know there
was no previous local value. Review the hooks that would take effect first.
Local config can affect all linked worktrees. If the origin or prior path is
unclear, check with whoever manages the hooks before editing anything.

## Making changes

Create a branch from `develop` (`feat/...`, `fix/...` or `chore/...`), keep commits
focused, follow the patterns in the surrounding code, and add or update tests.
`main` is reserved for release promotion, so do not branch from it or target it
for ordinary contributions.

Maintainers follow the shared [contributor lifecycle](docs/CONTRIBUTOR-LIFECYCLE.md)
when choosing where work lands, verifying actual squash credit, and assigning
post-landing communication and source-PR disposition. Whatever tools you use,
you are responsible for understanding the change, having the right to contribute
it and reporting what you actually verified.

### Changes that cross surfaces

If one change touches the same concept in more than one surface (for example a
daemon RPC method in `src/PPDS.Cli/Commands/Serve/Handlers/` and its TypeScript
types in `src/PPDS.Extension/src/types.ts`, or an MCP tool and a CLI command), check:

- Field names and types match on both sides.
- Nullability agrees between the C# DTOs and the TypeScript types.
- Error codes defined in one layer are the ones the other layer handles.
- Default values are the same on every surface.

### Errors and exit codes

Services throw `PpdsException`, or a subclass such as `PpdsNotFoundException` or
`PpdsValidationException`, with a code from `ErrorCodes`. A CLI command catches the
exception and calls `ExceptionMapper`: `Map` builds the structured error it writes
and `ToExitCode` picks the `ExitCodes` value from the exception type or error code
(`Program.cs` does the same for anything a command does not catch). Some commands
catch a specific type first and choose the exit code themselves; the metadata
commands, for example, return `ExitCodes.ValidationError` (8) for
`MetadataValidationException`, which is not a `PpdsException`. So when you change
an error, check both the mapper and the `catch` blocks of the commands that raise
it. Start with `ErrorCodes.cs`, `ExitCodes.cs`, `ExceptionMapper.cs` and
`PpdsException.cs` in `src/PPDS.Cli/Infrastructure/Errors/`.

### Rebasing and `PublicAPI.Unshipped.txt`

`src/PPDS.Auth/PublicAPI.Unshipped.txt` tracks that package's public API. If it
conflicts during a rebase, do not hand-merge it: resolve it with
`git checkout --theirs src/PPDS.Auth/PublicAPI.Unshipped.txt`, finish the rebase
and rebuild. The public API analyzer (RS0016, RS0017) then reports any entry that
is missing or stale, and the IDE code fix adds it. Hand-merged edits produce
phantom API-drift conflicts.

## Pull requests

### What to send

- Bug fixes, tests, documentation fixes and small focused improvements are
  welcome without asking first.
- Open an issue before starting a new feature, a new command or panel, a change
  to public library API, or anything that changes behaviour across surfaces, so
  we can agree on the approach before you invest time.
- Keep each PR focused on one fix or feature. The size report helps reviewers
  plan. Split independently testable changes when that makes them easier to review.

### Do I need a spec?

Not for a bug fix or a small change. Specs in `specs/` describe larger features;
if your change affects one, say so in the PR and a maintainer will update the spec.
If you are proposing a substantial new feature, the issue is the place to discuss
whether it needs one. Maintainers can use the [spec maintenance guide](specs/spec-governance.md#maintaining-specs).

If your bug fix changes behaviour that an existing test or a spec's acceptance
criterion asserts, even one described as deliberate, change the test in the same
PR. Update the acceptance criterion's text too, or point it out in the PR
description so a maintainer can, and say in the PR what changed and why.

### Checks

GitHub requires `build-status`, `test-status` and resolved conversations on
`develop` and `main`. The workflows select suites based on the change. Check
which jobs ran. A passing aggregate alone cannot show that a particular test ran.

Before merging, maintainers also check independent review of the final revision,
code scanning, the Pre-Merge Gate, changelog and any required live results.
They review Codecov, applicable end-to-end tests and automated comments.
See [who merges](docs/MERGE-POLICY.md#who-merges) for the additional safeguards
on outside contributions.

### Process

1. Open the PR against `develop` and fill in the template with a summary, what you
   ran to test it, and any breaking changes. GitHub preselects `main`, so set the
   base explicitly, for example with `gh pr create --base develop`. Put `Closes #N`
   on its own line for each issue the PR resolves. This reference is for human
   readers. GitHub ignores closing keywords on PRs that target a non-default branch
   such as `develop`, so it will not link the issue or close it on merge. Use
   conventional-commit form, `type(scope): summary` (for example `fix(cli): ...` or
   `docs: ...`), for the PR title and for your commit subjects. PRs are
   squash-merged, and the squash commit on `develop` takes its subject from the PR
   title, or from the commit subject when the PR has a single commit.
2. For each package with a user-visible change, add an entry to its
   `src/<package>/CHANGELOG.md` under the right heading (Added, Changed, Fixed and
   so on) of the `## [X.Y.Z] - Unreleased` section near the top, citing the PR or
   issue as `(#NNN)`. Leave the empty `## [Unreleased]` heading above it as it is;
   the release process keeps it empty. Leave version changes to the release process. NuGet
   package versions come from git tags (MinVer). What counts as a breaking change, and which
   release may contain one, is in [docs/VERSIONING.md](docs/VERSIONING.md).
3. In **Breaking changes**, put only `Breaking: no` if nothing breaks. Otherwise
   write `Breaking: yes` followed by the impact and migration steps. Start each
   affected breaking entry with `**Breaking:**`. Ask a maintainer to apply
   `breaking-change` if you cannot. A maintainer can use `internal` only for
   changes with no user-visible effect, never alongside `breaking-change`.
4. Respond to review comments and check CI after revisions. Maintainers
   [verify and squash](docs/MERGE-POLICY.md#maintainer-merge-checklist) the final
   change. After landing on `develop`, an authorized maintainer checks the
   linked issues against their acceptance criteria and closes only those
   resolved, with a reference to the landed change.

Workflow changes must follow the [Actions token permission policy](docs/CI-PERMISSIONS.md).
Never commit secrets (`.env` files, credentials, certificates or key files).

## Code standards

Follow the [architecture principles](specs/CONSTITUTION.md). Trace a request
from its surface through the shared Application Service and back.

- Keep business logic and persistent state in Application Services. Let
  services and libraries handle file I/O and SDK calls. CLI commands, TUI screens, RPC handlers, MCP tools and
  extension panels share that path. Check for duplicated logic and races.
- Use `IDataverseConnectionPool`. Acquire and dispose a client per operation
  inside each parallel branch. Never share a checkout across requests or
  construct `ServiceClient` directly. Prefer `CreateMultiple` and
  `UpdateMultiple` on supported tables. Use FetchXML aggregates for counts.
  `BulkOperationOptions.BatchSize` defaults to 100 records and accepts
  values from 1 through 1,000.
- Pass `CancellationToken` through each async call. Avoid blocking on async
  code and dispose subscriptions and other resources. Services take
  `IProgressReporter` for operations expected to exceed a second. Keep console
  and UI frameworks out of services. CLI stdout carries only data. Send
  diagnostics, progress and status to stderr.
- Throw coded `PpdsException` errors from services. Keep technical details,
  GUIDs and stack traces out of `UserMessage`. Redact secrets before logging.
- Regenerate `src/PPDS.Dataverse/Generated/` with
  `scripts/Generate-EarlyBoundModels.ps1` after authorized schema access.
  Never hand-edit generated entities.
- For SQL value computation, use no code from other projects. Derive expected
  results independently. Maintainers verify changes against real SQL Server.
- In the [extension](src/PPDS.Extension/DEVELOPMENT.md), use `daemonClient.ts`
  with the panel's `environmentUrl` and `profileName` on every call. Handle
  typed messages exhaustively with `assertNever`. Prefer `textContent`, escape
  untrusted HTML and attributes with `escapeHtml` and `escapeAttr`, and use
  `getNonce()` for the Content Security Policy script nonce.
  Open **PPDS: Show Logs** for diagnostics. In the VS Code logs directory,
  look for `exthost/<extensionId>/PPDS.log`. Redact private details before
  sharing excerpts.

For C# in addition:

- Use file-scoped namespaces.
- Use the early-bound entity classes with their `EntityLogicalName` and `Fields.*`
  constants, not late-bound `Entity` and magic strings.
- Add XML documentation to public APIs.
- Avoid hardcoded paths and GUIDs.

The analyzers in `src/PPDS.Analyzers` run on PPDS.Cli and PPDS.Mcp. PPDS001 to
PPDS013 are at suggestion severity, so they show in the IDE but do not fail the
build. PPDS015 (CLI command descriptions) and PPDS016 (MCP tool metadata) are
warnings, and both projects treat warnings as errors, so those do fail it. In
PPDS.Dataverse, PPDS.Migration, PPDS.Auth and PPDS.Plugins, a public type or
member without XML documentation fails the build through the compiler's CS1591,
which `.editorconfig` makes an error there (code under `Generated/` is exempt).

| Pattern | Where to look |
|---------|---------------|
| Connection pooling | `src/PPDS.Dataverse/Pooling/DataverseConnectionPool.cs` |
| Bulk operations | `src/PPDS.Dataverse/BulkOperations/BulkOperationExecutor.cs` |
| Application Services | `src/PPDS.Cli/Services/` |
| Structured errors | `src/PPDS.Cli/Infrastructure/Errors/` |

For a guided tour of the core libraries, see [docs/ONBOARDING.md](docs/ONBOARDING.md).

## Project structure

```
power-platform-developer-suite/
├── src/
│   ├── PPDS.Plugins/      # Plugin registration attributes (net462)
│   ├── PPDS.Dataverse/    # Connection pooling, bulk operations, metadata
│   ├── PPDS.Migration/    # Data migration engine
│   ├── PPDS.Auth/         # Authentication profiles and credential storage
│   ├── PPDS.Query/        # SQL query engine and ADO.NET provider
│   ├── PPDS.Cli/          # CLI, TUI, RPC daemon and Application Services (command: ppds)
│   ├── PPDS.Mcp/          # MCP server
│   ├── PPDS.Analyzers/    # Roslyn analyzers for the project's rules
│   └── PPDS.Extension/    # VS Code extension
├── tests/                 # Test projects, TUI snapshot tests, Python CI tests
├── scripts/               # Build, install and CI helper scripts
├── specs/                 # Feature specifications and the constitution
└── docs/                  # Maintainer and process documentation
```

Each package has its own README: [Plugins](src/PPDS.Plugins/README.md),
[Dataverse](src/PPDS.Dataverse/README.md), [Migration](src/PPDS.Migration/README.md),
[Auth](src/PPDS.Auth/README.md), [Query](src/PPDS.Query/README.md),
[Cli](src/PPDS.Cli/README.md), [Mcp](src/PPDS.Mcp/README.md) and
[Extension](src/PPDS.Extension/README.md).

## Getting help

- Questions: open a [Discussion](https://github.com/joshsmithxrm/power-platform-developer-suite/discussions).
- Bugs: open an [Issue](https://github.com/joshsmithxrm/power-platform-developer-suite/issues).
- Design background: see `specs/`.

## License

By contributing, you agree that your contributions will be licensed under the MIT License.
