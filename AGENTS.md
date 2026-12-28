# PPDS agent guide

PPDS is a .NET and TypeScript developer platform for Microsoft Dataverse: a CLI, a VS Code extension, an MCP server, agent skills and NuGet libraries.
Business logic lives in Application Services (`src/PPDS.Cli/Services/` and the libraries under `src/`). CLI commands, the extension's RPC daemon and MCP tools are thin adapters over them.

You need no Dataverse environment and no credentials to build, test and send a change.
Run nothing against a live environment unless the person you work for asks for it and names a development environment they are allowed to test in. Never use production.

## Build and test

| Surface | Commands |
|---------|----------|
| .NET (CLI, MCP, libraries) | `dotnet build PPDS.sln -v q`, then `dotnet test PPDS.sln --filter "Category!=Integration" -v q` (the tests also need the .NET 8 and 9 runtimes) |
| One test project, SDK only | `dotnet test tests/PPDS.Cli.Tests/PPDS.Cli.Tests.csproj -f net10.0 --filter "Category!=Integration"` |
| VS Code extension | `npm ci --prefix src/PPDS.Extension`, then `npm run typecheck:all --prefix src/PPDS.Extension`, `npm run ext:lint`, `npm run ext:test` |
| Extension end to end | `npm run ext:test:e2e` (downloads VS Code) |
| Python scripts and CI policy | `pip install pytest pyyaml`, then `python -m pytest tests/ -q` |
| Website and skills | [website/README.md](website/README.md) and [skills/CONTRIBUTING.md](skills/CONTRIBUTING.md) |

`npm run ext:compile` runs esbuild only and does not type-check, so always run `typecheck:all` as well.
Most `Category=Integration` tests need a live environment and skip without credentials. Leave those to maintainers. If you change the daemon, run `dotnet test tests/PPDS.Cli.DaemonTests -c Release`, which needs no environment and which no workflow runs. They start the daemon from the Release build.

## Rules the code will not tell you

These rules apply to all code. A change that breaks one is a defect, not a matter of style.

- Put business logic and persistent state in an Application Service, never in a CLI command, RPC handler, MCP tool or extension panel. Every surface must share one code path.
- Do not read or write files from command handlers or tools. Call a service.
- Never construct `ServiceClient`. Use `IDataverseConnectionPool`: get a pooled client inside each parallel branch and dispose it there. One client held across parallel or repeated awaited calls serialises the work.
- In loops, use the bulk APIs (`CreateMultiple`, `UpdateMultiple`) on supported tables, and count with a FetchXML aggregate instead of retrieving records.
- CLI stdout carries only data. Status, progress and diagnostics go to stderr.
- Never hide, cut off or filter data silently. Show "X of Y" with the reason, offer a way to see the rest, and return the total from the service so that every surface can say it. Left-out secrets are counted but stay hidden.
- A running session keeps its own profile and environment. The saved active profile is only the default for new sessions, and an MCP session changes environment only within its `--allowed-env` list.
- Services throw `PpdsException` with a code from `ErrorCodes`, never a raw exception. Keep GUIDs, stack traces and secrets out of `UserMessage`.
- Never log a secret (client secret, password, certificate password, token). Redact secrets before logging or tracing.
- Accept `IProgressReporter` for anything likely to take more than a second. Services never write to the console.
- Pass the `CancellationToken` through every async call, and never block on async code (`.Result`, `.GetAwaiter().GetResult()`).
- Dispose what you create: every `IDisposable`, subscription, event handler and timer.
- Start a process without a shell. Use `shell: true` only with a comment that says why it is needed.
- Never hand-edit `src/PPDS.Cli/Dataverse/Generated/`. `scripts/Generate-EarlyBoundModels.ps1` regenerates it by reading a live environment, so leave that to maintainers.
- Never replace `src/PPDS.Plugins/PPDS.Plugins.snk`. It is public on purpose, and a new key breaks every assembly built against PPDS.Plugins.
- In the extension, call the daemon through `daemonClient.ts` with the panel's `environmentUrl` and `profileName`, and never put untrusted data into `innerHTML`: use `textContent`, or `escapeHtml` and `escapeAttr`. Name a panel with a plural noun if it lists things (Solutions, Plugin Traces) and with a tool name if it does more (Data Explorer, Metadata Browser).

Most of these have a Roslyn analyzer in `src/PPDS.Analyzers` (PPDS001 to PPDS013). The analyzers run only on PPDS.Cli and PPDS.Mcp, and at suggestion severity, so the build will not stop you.
PPDS015 and PPDS016 (CLI and MCP descriptions) do fail the build, and so does public API without XML documentation in PPDS.Dataverse, PPDS.Migration, PPDS.Auth and PPDS.Plugins.

## Before you open a pull request

- Add or update tests, and say in the pull request what you ran and what you did not.
- For a user-visible change, add an entry under `## [X.Y.Z] - Unreleased`, not under the empty `## [Unreleased]`. PPDS.Cli, PPDS.Mcp, PPDS.Dataverse and PPDS.Migration share the root `CHANGELOG.md`: use the `### <package>` heading of each one you changed. The extension and PPDS.Plugins have `src/<package>/CHANGELOG.md`.
- Title the pull request `type(scope): summary`, and write `Breaking: no` or `Breaking: yes` in the template.
- A bug fix or small change needs no issue first. Open an issue before starting a new feature.
- The required checks are `build-status` and `test-status`. The rest of the process is in [CONTRIBUTING.md](CONTRIBUTING.md#pull-requests).

## Code Review Rules

- For changes that can write to Dataverse, verify which environment receives the write and which records or metadata it can affect. Flag any path that can act on a different environment or a broader set of targets than the caller selected. If the target cannot be determined, the operation must stop before writing.
- For a regression test, check that its setup reaches the behavior named by the test and that its assertions distinguish the defect from the fix. Flag a test that would also pass with the defect present, including one that passes because an earlier validation fails.

## Further reading

- [Contributing](CONTRIBUTING.md): setup, writing tests, errors and exit codes, pull requests
- [Design notes](docs/design): why pooling, sign-in, data migration, metadata changes, plug-in registration files and the daemon protocol work the way they do
- [Extension development](src/PPDS.Extension/DEVELOPMENT.md)
- [Brand assets and product language](docs/BRAND.md)
- [Operating rules](docs/maintainers/MERGE-POLICY.md)
- [Reporting security issues](SECURITY.md)
