# PPDS 2.0.0: security review

**Date:** 2026-12-23
**Reviewer:** Claude, for the maintainer. A second reader checks this file in its pull request.
**Reviewed commit:** `c24528616172f562f913123bc431929f688823bb` on `main`. Since `v2.0.0-rc.1` (`e848c3714`), four pull requests changed what ships: #2548, #2553, #2554 and #2555. The main review was done at `ea5be6293`, and the last three were read as separate changes after that. #2566 changed the sign-in code later and is covered below.

The [release runbook](../maintainers/runbooks/release.md) asks for this review before a stable release with a new major version. It is not an approval to release.

## Result

**No finding in this review is a reason to hold 2.0.0.** Nothing was rated above low.

| Severity | Findings |
|----------|----------|
| Critical | 0 |
| High | 0 |
| Medium | 0 |
| Low | See "Known limits" below |

A few low-severity points that are not public were reported to the maintainer privately, as [SECURITY.md](../../SECURITY.md) asks. They are not listed or counted here.

## Scope

The review covers what 2.0.0 ships: the CLI, the MCP server, PPDS.Dataverse, PPDS.Migration, PPDS.Plugins, PPDS for VS Code and the skills. The changes since these stable releases got the most attention:

| Package | Compared with |
|---------|---------------|
| CLI, PPDS for VS Code | `Cli-v1.4.3` and `Extension-v1.6.3` (`4b6bf9617`) |
| MCP server, PPDS.Migration, PPDS.Query | `Mcp-v1.2.2`, `Migration-v1.2.2`, `Query-v1.0.2` (`60dbd696d`) |
| PPDS.Dataverse, PPDS.Auth, PPDS.Plugins | `Dataverse-v1.4.0`, `Auth-v1.2.0`, `Plugins-v3.1.0` (`3b29a0f80`) |

2.0 removes code as well: the terminal interface, the SQL engine and the ADO.NET provider are gone, and PPDS.Auth is no longer a public package. That leaves less to attack.

## Method

This was a reading of the source, organised by area. It was not a line-by-line reading of the whole difference, which is about 1,180 files under `src/`. Automated checks are listed under "Checks". No Dataverse environment was used and no attack was tried against a running program.

## Changes after the release candidate

- **#2548** gives the update script for Linux and macOS the right line endings.
- **#2553** and **#2555** change which error code and message a failed read or write reports. When PPDS can't connect to read the type of an environment, the write now ends with a connection error instead of a question. It still writes nothing.
- **#2554** adds the readme to the MCP server package.

Two more were open and were read as proposed. Neither changes product code: **#2560** (`05e3e439f`) sets the extension version to 1.9.1 and updates two changelogs, and **#2556** (`a06d894ba`) updates the skill texts and the captured command help. For #2556, the hand-written texts were read and the captured help was sampled. #2557, the release pull request, was not reviewed.

**#2566** changes where sign-in tokens are kept on macOS and what `ppds auth clear` removes. The author of this review wrote it, so its security check is the review by the second reader in that pull request.

### Up to 2.0.0-rc.3

On 2026-12-24 a separate review looked at the changes to signing in between the reviewed commit and `62ceb2837`. It found nothing that blocks 2.0.0. It also checked how the panels changed since then insert values into their HTML, and found nothing. `v2.0.0-rc.3` (`865b6a509`) follows directly after that commit and only sets the version of the extension to 1.9.2.

## Areas

### Sign-in and stored secrets

- Client secrets and passwords go to the credential store of the operating system. On Linux they are saved as plain text only if the user asks for it, in a file only that user can read.
- The token cache uses the protection of the platform. On Linux without a keyring it is a file only the user can read, and PPDS warns about it.
- `ppds auth clear` removes the profiles, the tokens and the stored credentials, also the tokens in the macOS Keychain or the Linux keyring (#2566). It says so when something could not be removed.
- A sign-in that returns another account than the profile's is refused.
- Sign-in through environment variables needs all four variables and an `https` address.
- Error text from a sign-in with a client secret, a certificate or a managed identity is redacted before it is shown.

Read: `src/PPDS.Auth/Credentials/`, `src/PPDS.Auth/EnvironmentVariableAuth.cs`, and parts of `src/PPDS.Auth/Profiles/`.

### Confirmation before writes

- A write to a protected environment needs a confirmation that names that environment. An environment of unknown type counts as protected.
- If the target or the configuration can't be read, the write is refused.
- In a CI job PPDS never prompts, so an unconfirmed write is refused.
- `ppds api request` asks for confirmation for every method except GET, HEAD and OPTIONS, and it can't be pointed at another host.
- A test lists every CLI command and fails when a new one is not classified. Another checks the writing commands.

Read: `src/PPDS.Cli/Services/Environment/`, `src/PPDS.Cli/Services/WebApi/`.

### Daemon

- It talks only to the program that started it, over standard input and output. It opens no network port.
- Every method that writes to Dataverse goes through the same confirmation before it writes.
- Protocol tracing is off, because secrets pass through the protocol. An unexpected error in a request that works with Dataverse reaches the client as a general message with an identifier.

Read: `src/PPDS.Cli/Commands/Serve/`.

### PPDS for VS Code

- It starts the daemon that comes with the extension. It uses a `ppds` from `PATH` only after the user turns that on in the user settings; a workspace can't.
- The extension does not declare support for untrusted workspaces, so VS Code keeps it off in Restricted Mode.
- Every panel has a content security policy that blocks everything by default and allows only scripts with a one-time code. Inline styles are allowed, because the interface toolkit needs them.
- The review searched the panels and the notebook for places that build HTML and checked those without visible escaping. It found no value from Dataverse that is inserted unescaped.
- A panel keeps its own profile and environment, and a write goes to the environment shown when the user was asked.

Read: `src/PPDS.Extension/src/`, mainly `daemonClient.ts`, `panels/`, `notebooks/`, `providers/` and `utils/confirmedWrite.ts`.

### MCP server

- It has 15 tools, and none writes to Dataverse. Its sessions are always read-only.
- The profile is fixed at start. The environment can change only to the one at start or to one in `--allowed-env`.
- Unknown start-up options stop the server, and unknown tool arguments are refused.

Read: `src/PPDS.Mcp/`.

### SQL

- PPDS parses the statement and accepts exactly one `SELECT`. It refuses statements that write and the functions that run a query elsewhere.
- The connection to Dataverse is encrypted and the server certificate is checked.

This replaces the 1.x SQL engine, which is the subject of the published advisory [GHSA-h89r-wgvv-63vm](https://github.com/joshsmithxrm/power-platform-developer-suite/security/advisories/GHSA-h89r-wgvv-63vm).

Read: `src/PPDS.Cli/Services/Query/`, `src/PPDS.Cli/Dataverse/Query/`.

### Files and archives

- Plug-in packages are checked for paths that leave the target folder before anything is extracted. This closes LOW-1 of the [1.3.0 review](security-review-cli-1.3.0-mcp-1.1.0.md).
- Plug-in assemblies are read as metadata. Their code is not run.
- The cache of reference assemblies is private to the user, and its owner and permissions are checked.
- Migration archives are read in memory. Names inside an archive are not used as paths on disk.

Read: `src/PPDS.Cli/Plugins/Extraction/`, `src/PPDS.Cli/Infrastructure/Output/`, `src/PPDS.Migration/Formats/`, and the commands that write files.

### Publishing workflows

- NuGet and Marketplace uploads use short-lived identities instead of stored keys. Only the upload jobs can request one, and those jobs do not build or test.
- The NuGet upload checks that the packages are the ones this run built, by hash, before it signs in.
- Upload jobs run in the `release` environment, which accepts release tags only. A ruleset restricts creating, changing and deleting those tags.
- A release needs a commit on `main` with a passing Full verification run.
- No workflow that runs for a pull request can publish or change the repository. The most it can write is code scanning results.

Read: all files in `.github/workflows/`, and the live settings of the `release` environment and the tag ruleset.

## Checks

All on 2026-12-23, on Windows for local runs. The dependency checks, the MCP server and sign-in tests and the nightly verification ran at `ea5be6293`. The three changes after it touch no dependency, no sign-in code and no MCP server code. The CLI tests ran at the reviewed commit.

| Check | Result |
|-------|--------|
| `dotnet list package --vulnerable --include-transitive` for the six .NET projects that ship or are built into a package | No known vulnerable package |
| `npm audit --omit=dev` for the extension | 0 |
| `npm audit` for the extension, with development tools | 8 (1 high, 7 moderate), in build, lint and test tools. None is a runtime dependency of the extension |
| `npm audit` for the website | 33 high, all from one package, `domutils`, used to build the site. The site is not part of a PPDS package |
| Open CodeQL alerts with a security severity | None |
| CLI tests for confirmation, SQL, redaction, files, extraction, updates, web resources and data commands, .NET 10 | 2,908 passed, 4 skipped |
| MCP server tests without the integration category, .NET 10 | 1,011 passed, 2 skipped |
| Sign-in tests (`PPDS.Auth.Tests`) without the integration category, .NET 10 | 995 passed, 1 skipped |
| Workflow permission tests | 33 passed |
| [Nightly verification](https://github.com/joshsmithxrm/power-platform-developer-suite/actions/runs/51307708241) at `ea5be6293` | Passed |

## Known limits

These are public already and are accepted for 2.0.0:

- **CSV and spreadsheets.** PPDS does not change exported values that a spreadsheet could read as a formula. Check a CSV file from data you don't trust before you open it in one. This is INFO-1 of the 1.3.0 review.
- **Certificate files on Windows.** PPDS copies a certificate file to the Windows key and certificate stores to use it. #2401 changes this and is not merged.
- **Secrets on the command line.** A secret given as an option can end up in the shell history. SECURITY.md describes the alternative.
- **Unsigned programs.** The native CLI programs have checksums but no code-signing certificate.

## Not covered

- Code that merges after the reviewed commit, except what "Changes after the release candidate" names. It needs its own look before the release.
- Behaviour against a live environment, and tests on Linux or macOS by the reviewer. The nightly run covers Linux and Windows tests.
- The source of third-party packages, beyond known advisories.
- The published packages themselves. The release workflows check those after upload.

## Follow-ups

None blocks 2.0.0.

1. Merge #2401 once a sign-in with a certificate file has been tested.
2. Update `domutils` in the website and the affected development tools of the extension.
3. Decide whether CSV exports should neutralise formulas.
