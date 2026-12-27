# Contributing to PPDS

PPDS provides a CLI, RPC daemon, MCP server, VS Code extension and .NET
libraries for Microsoft Dataverse. You can build, test and submit a fix using
your own tools without a Dataverse account.

The build and test commands and the rules the code will not tell you are in
[AGENTS.md](AGENTS.md). It is one page, written for people and for coding
agents, and agents load it by themselves. This guide covers the rest: setup,
writing tests and sending a pull request.

**Report vulnerabilities privately** using [the security policy](SECURITY.md).
If a change risks wrong results, data loss or a write to the wrong environment,
stop the affected operation and alert a maintainer immediately. Keep credentials,
private environment details and personal information out of reports and logs.

## Prerequisites

Install only what the surface you are changing needs:

| You are changing | You need |
|------------------|----------|
| CLI, MCP server or a NuGet library | .NET SDK 10.0.115 or a later 10.0.1xx patch (selected by `global.json`), plus the .NET 8 and 9 runtimes to run the full test command |
| VS Code extension | The .NET SDK above, Node.js 26 (the version in `.nvmrc`) and VS Code |
| Python scripts under `scripts/` or `tests/` | Python 3 with `pytest` and `pyyaml` |
| PowerShell scripts under `scripts/` | PowerShell 7 |

Building a CLI fix needs only the .NET SDK and Git. Running the tests needs the
.NET 8 and 9 runtimes as well: most test projects target `net8.0;net9.0;net10.0`
and the `PPDS.DocsGen.*` test projects target `net8.0` only, so `dotnet test
PPDS.sln` runs on all three. With only the SDK, test one multi-targeted project
on .NET 10 with `-f net10.0`.

The Node version above is for repository tooling. The extension itself runs on
the Node bundled with VS Code and must stay compatible with Node 22 and the
minimum VS Code version in `src/PPDS.Extension/package.json`; CI checks both.

## Get the code

```bash
git clone https://github.com/joshsmithxrm/power-platform-developer-suite.git
cd power-platform-developer-suite
```

Opening `ppds.code-workspace` in VS Code gives you solution navigation and the
debug configurations below. You can also open the root folder for .NET-only work,
or `src/PPDS.Extension/` for extension-only work.

| Debug configuration (F5) | Purpose |
|--------------------------|---------|
| `.NET: Debug CLI` | Debug the CLI with custom arguments |
| `.NET: Debug Daemon` | Run the RPC daemon the extension talks to |
| `Extension: Run` | Launch the extension development host |
| `Full-Stack: Daemon + Extension` | Debug both sides of the RPC connection |

## Build and test

The commands for each surface are in [AGENTS.md](AGENTS.md#build-and-test).
Start with a local test for the surface you changed. Unit tests need no
Dataverse environment or credentials. Isolate temporary test homes and
configuration so a test cannot change the user's real settings.

- **Try your build as the installed tool.** `pwsh scripts/Install-LocalCli.ps1`
  packs the CLI and reinstalls it as the global `ppds` tool.
- **"Used by another process" on Windows.** Something, often a running `ppds`
  daemon or a VS Code window, holds files under `bin/`. Close it, or build only
  the projects you changed, for example `dotnet build src/PPDS.Cli/PPDS.Cli.csproj -v q`.
- **Extension.** `npm run ext:lint` checks command metadata and runs ESLint.
  CI also runs an advisory dead-code check (`npm run dead-code --prefix src/PPDS.Extension`).
  To install a dev-versioned build into your own VS Code, run `npm run ext:local`.
  [src/PPDS.Extension/DEVELOPMENT.md](src/PPDS.Extension/DEVELOPMENT.md) explains
  how the extension is put together and how to add panels and daemon methods.
- **Plugin extraction.** The `single-file-extraction` job in
  `.github/workflows/full-verification.yml` checks it against the real
  single-file CLI. The job's steps are the commands to reproduce it locally.
  Its smoke script needs the account's reference-assembly cache to be absent
  and never removes one; `--allow-existing-cache` gives a warm-cache check only.

### Checking a running surface

The [verification guide](docs/maintainers/runbooks/verification.md) covers the CLI,
extension and MCP server. The tools can use your active profile.
Use the isolated offline setup and leave connected checks to an authorized
maintainer. See [Phase 0](docs/maintainers/SAFE-SHAKEDOWN.md#phase-0) before any live read.

### Live and integration tests

Most tests marked `[Trait("Category", "Integration")]` require a real environment
and skip when credentials are missing. Leave those to maintainers. No workflow
uses Dataverse credentials, and a skip provides no live evidence. The daemon
tests in `tests/PPDS.Cli.DaemonTests` have the same category but need no
environment, and no workflow runs them. Run them when you change the daemon.

A change that affects what PPDS reads from or writes to Dataverse is tested
against a real development environment before it merges. If you have one, say
what you ran and what you saw. If you don't, say so and a maintainer will
[run it](docs/maintainers/test-gates.md#live-proof) after reviewing your code. Never share
credentials.

## Writing tests

| Area | Kind of test | Category trait | Notes |
|------|--------------|----------------|-------|
| Application Services | Unit, mocked dependencies | `Unit` | Mock `IDataverseConnectionPool` and `IProgressReporter` |
| Dataverse SDK behaviour | FakeXrmEasy | none needed | In `tests/PPDS.Dataverse.IntegrationTests`, based on `FakeXrmEasyTestsBase`; runs in the unit filter |
| SQL and FetchXML text | Unit, pure functions | `Unit` | Checks and changes to a query before it is sent |
| CLI commands and MCP tools | Unit, mocked services | `Unit` | Handlers are thin; test the service, plus parameter validation |
| Extension panels | Vitest | n/a | Message contracts and handler behaviour |
| Live Dataverse | Integration | `Integration` | In `tests/PPDS.LiveTests` |
| Data export, import and load | Live script | n/a | `tests/live/data_round_trip.py`, run [before every release](docs/maintainers/runbooks/release.md#data-round-trip) |

Tests mirror the source path under `tests/`, and test classes are named
`{ClassUnderTest}Tests`:

```
src/PPDS.Cli/Services/ConnectionService.cs
tests/PPDS.Cli.Tests/Services/ConnectionServiceTests.cs
```

Codecov reports patch coverage for new code as pass or fail, with an 80% target
and a 5% threshold (`codecov.yml`). `scripts/Test-NewCodeCoverage.ps1` gives a
similar local view.

## Making changes

Create a branch from `main` (`feat/...`, `fix/...` or `chore/...`), keep commits
focused, follow the patterns in the surrounding code, and add or update tests.

Whatever tools you use, you are responsible for understanding the change, having
the right to contribute it and reporting what you actually verified. Maintainers
follow the [contributor lifecycle](docs/maintainers/CONTRIBUTOR-LIFECYCLE.md) so that your
work lands with your credit.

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
and `ToExitCode` returns the exit code of that error's code (`Program.cs` does the
same for anything a command does not catch). `ErrorExitCodes.cs` has the exit code of
every error code. A new code needs a row there, and a command that writes an error
itself returns the exit code of that row; `ExitCodeContractTests` checks both, and
writes the website's table when you run it with `PPDS_WRITE_DOCS=1`.

PPDS.Auth, PPDS.Dataverse and PPDS.Migration do not know `PpdsException`. When the
user can correct what went wrong, they put the code in the exception:
`Data = { [ErrorCodeData.Key] = "Profile.NotFound" }`. Without it, an
`InvalidOperationException` is reported as `Operation.Internal`, a defect in PPDS.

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
- Keep each PR focused on one fix or feature. Split independently testable
  changes when that makes them easier to review.

### Do I need a design first?

Not for a bug fix or a small change. If you are proposing a substantial new
feature, discuss the design in its issue before you write the code. The
[design notes](docs/design) explain why the main parts work the way they do.
If your change goes against one of them, say so in the PR and update the note.

If your bug fix changes behaviour that an existing test asserts, even one
described as deliberate, change the test in the same PR, and say in the PR
what changed and why.

### Checks

GitHub requires `build-status`, `test-status` and resolved conversations on
`main`. The workflows select suites based on the change. Check
which jobs ran. A passing aggregate alone cannot show that a particular test ran.

The [operating rules](docs/maintainers/MERGE-POLICY.md) cover the rest. The maintainer decides on outside contributions.

### Process

1. Open the PR against `main` and fill in the template with a summary, what you
   ran to test it, and any breaking changes. Put `Closes #N` on its own line for
   each issue the PR resolves, or `Refs #N` if work remains. Use
   conventional-commit form, `type(scope): summary` (for example `fix(cli): ...`
   or `docs: ...`), for the PR title and your commit subjects. PRs are
   squash-merged, and the squash commit takes its subject from the PR title, or
   from the commit subject when the PR has a single commit.
2. For each package with a user-visible change, add an entry to the changelog
   under the right heading (Added, Changed, Fixed and so on) of the
   `## [X.Y.Z] - Unreleased` section near the top, citing the PR or issue as
   `(#NNN)`. Leave the empty `## [Unreleased]` heading above it as it is.
   PPDS.Cli, PPDS.Mcp, PPDS.Dataverse and PPDS.Migration share the root
   [CHANGELOG.md](CHANGELOG.md), where each has its own `### <package>` heading.
   PPDS.Auth is a part of the CLI and the MCP server, so its changes go under
   theirs. The extension and PPDS.Plugins have a `src/<package>/CHANGELOG.md`.
   Leave version changes to the release process; versions come from git tags,
   and the `0.0.0` in the extension's `package.json` stays. What counts as
   a breaking change, and which release may contain one, is in
   [docs/VERSIONING.md](docs/VERSIONING.md).
3. In **Breaking changes**, put only `Breaking: no` if nothing breaks. Otherwise
   write `Breaking: yes` followed by the impact and migration steps. Start each
   affected breaking entry with `**Breaking:**`. In the root changelog and the
   extension's, such an entry can only be in the section of a new major version.
   Ask a maintainer to apply `breaking-change` if you cannot. A maintainer can use `internal` only for
   changes with no user-visible effect, never alongside `breaking-change`.
4. Respond to review comments and check CI after revisions. Maintainers
   [verify and squash](docs/maintainers/MERGE-POLICY.md#every-change) the final
   change.

Workflow changes must follow the [Actions token permission policy](docs/maintainers/CI-PERMISSIONS.md).
Never commit secrets (`.env` files, credentials, certificates or key files).

## Code standards

The rules are in [AGENTS.md](AGENTS.md#rules-the-code-will-not-tell-you), and
the reasons behind the main designs are in the [design notes](docs/design).
Trace a request from its surface through the shared Application Service and back.
In addition:

- `BulkOperationOptions.BatchSize` defaults to 100 records and accepts values
  from 1 through 1,000.
- In the extension, handle typed messages exhaustively with `assertNever`,
  prefer `textContent`, and use `getNonce()` for the Content Security Policy
  script nonce. For diagnostics, open **PPDS: Show Logs**, or look for
  `exthost/<extensionId>/PPDS.log` in the VS Code logs directory. Redact private
  details before sharing excerpts.
- In C#, use file-scoped namespaces, add XML documentation to public APIs,
  avoid hardcoded paths and GUIDs, and use the early-bound entity classes with
  their `EntityLogicalName` and `Fields.*` constants, not late-bound `Entity`
  and magic strings.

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
│   ├── PPDS.Cli/          # CLI, RPC daemon and Application Services (command: ppds)
│   ├── PPDS.Mcp/          # MCP server
│   ├── PPDS.Analyzers/    # Roslyn analyzers for the project's rules
│   └── PPDS.Extension/    # VS Code extension
├── tests/                 # Test projects, Python CI tests
├── scripts/               # Build, install and CI helper scripts
├── skills/                # PPDS Skills for coding agents
├── website/               # The documentation site
└── docs/                  # Design notes, maintainer and process documentation
```

Each package has its own README: [Plugins](src/PPDS.Plugins/README.md),
[Dataverse](src/PPDS.Dataverse/README.md), [Migration](src/PPDS.Migration/README.md),
[Auth](src/PPDS.Auth/README.md), [Cli](src/PPDS.Cli/README.md),
[Mcp](src/PPDS.Mcp/README.md) and [Extension](src/PPDS.Extension/README.md).

## Getting help

- Questions: open a [Discussion](https://github.com/joshsmithxrm/power-platform-developer-suite/discussions).
- Bugs: open an [Issue](https://github.com/joshsmithxrm/power-platform-developer-suite/issues).
- Design background: see the [design notes](docs/design).

## License

By contributing, you agree that your contributions will be licensed under the MIT License.
