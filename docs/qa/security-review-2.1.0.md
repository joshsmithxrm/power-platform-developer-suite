# PPDS 2.1.0: security review

**Date:** 2026-12-26
**Reviewer:** Claude, for the maintainer. A second reader checked this file and the fix.
**Reviewed commit:** `02666b3a0615201772f906a6f8fe2491b7cb72f6` on `main`, compared with `v2.0.2` (`92db4de3c`): 14 pull requests, 401 files. What merged later is under "Changes after the reviewed commit".

The [release runbook](../maintainers/runbooks/release.md) asks for this review before a stable release with a new minor version. It is not an approval to release.

## Result

**One finding needed a fix before 2.1.0, and the fix is in 2.1.0.** Nothing else in this review is a reason to hold 2.1.0.

| Severity | Findings |
|----------|----------|
| Critical | 0 |
| High | 1, fixed in 2.1.0. It is older than 2.1.0: see [below](#dotnet-started-in-the-current-folder) |
| Medium | 0 |
| Low | See "Known limits" below |

A few low-severity points that are not public were reported to the maintainer privately, as [SECURITY.md](../../SECURITY.md) asks. They are not listed or counted here.

### dotnet started in the current folder

`ppds version --update` and `ppds logs dump` started `dotnet` in the current folder. dotnet follows the `global.json` and `nuget.config` it finds there, and both can decide which program runs or is installed. So a folder from someone else could run code as the user who ran one of these two commands in it. Both now start `dotnet` in the user's home folder.

Found by reading, then seen with released versions and harmless stand-ins on Linux and Windows. The same stand-ins had no effect on a build with the fix. The [notice](../../website/docs/reference/releases/dotnet-current-folder.md) has the affected versions.

## Scope

What 2.1.0 changes in the CLI, the MCP server, PPDS.Dataverse, PPDS.Migration and PPDS for VS Code, and in the workflows that publish them. The [review for 2.0.0](security-review-2.0.0.md) covers the rest. The security fixes of 2.0.2 have their own reviews and notices.

## Method

This was a reading of the changes, organised by area, with the most time on sign-in, confirmation before writes, the daemon, the new Plugin Traces screen, files and publishing. Generated reference pages, lock files and test code were only skimmed. The finding was tried against released programs. No Dataverse environment was attacked or changed.

## Changes after the reviewed commit

- **#2660** (`12231b91`) reads later pages of some FetchXML queries by page number, without the paging cookie. It only reads from Dataverse. The names it takes from a query go into a metadata request as values, not into query text. Nothing found.
- **#2663** (`0e87b9489`) adds an order by the id of the linked rows to FetchXML queries that link a table to its many side, and reads those pages by number too. It only reads, and it changes the order of the rows, not the filter or the columns. Names from the query and from Dataverse go into the query as XML attributes, which are escaped, and into metadata requests as values. If Dataverse does not describe a linked table, a later page is refused. `--paging-cookie` without `--page` is refused before anything is sent. Nothing found.
- **#2662** changes only the two changelogs, no code. Nothing found.
- **#2664** (`a549f38e5`) no longer reports a FetchXML result as complete when Dataverse may have cut it at 50,000 rows. It only reads: it sets whether more rows may follow, and an empty page after that row is an error. The message names the table, the page and the reason, no data. Nothing found.
- **#2667** (`3ca87398f`) lets the read tools of the MCP server show PPDS's own message about a query page that it did not send or read to its end. Before, the client got a general text, or only Dataverse's reason. Where the message quotes Dataverse, the quote goes through the same filter as other refusals: record ids, stack traces and values after known secret names are left out. Every other exception is handled as before. Tried with awkward texts: nothing reaches the client that a refused read did not already show. Nothing found.
- **#2670** (`2169dd690`) shows a warning when nuget.org has one for the installed version. It only informs: it starts no program and installs nothing. It asks `api.nuget.org` over `https` in the background, once a day, or again with the next command when it got no answer, also from the MCP server, and sends only the package name. An index page at another address is refused, and the size of an answer is limited. In the terminal, the text from nuget.org is one line without control or invisible characters. An agent that uses the MCP server gets PPDS's own sentences, not that text. Version numbers are checked before they become part of a command. Tried with hostile answers. Nothing that holds up the release. For a global tool, or one installed with `--tool-path`, it says to run the update in the home folder, for the reason [above](#dotnet-started-in-the-current-folder). A local tool can only be updated in the folder of its tool manifest, and `dotnet` follows the files there.

## Areas

### Sign-in, profiles and stored secrets

- A new profile's secret is stored only after the sign-in worked. A failed `auth create` no longer removes a secret that another profile uses.
- A name that fits one profile and the index of another is refused, also by the MCP server.
- With sign-in through environment variables, a different `--environment` is refused.
- A host typed without `https://` is accepted only if it is a whole Dataverse host name, and is used with `https`.

Read: `Commands/Auth/`, `Commands/Env/`, `Services/Profile/`, `Services/Environment/` and `Infrastructure/ProfileServiceFactory.cs` in `src/PPDS.Cli/`.

### Confirmation before writes

- `env config` with a host without `https://` now protects that environment. Before, the entry had no effect.
- Lowering the protection of an environment compares the same form of the address as the check before a write does.
- The new `data create` asks for the same confirmation as `data update`. `--force` skips the question about the record, not the one about the environment.
- The changed plug-in, metadata, form, view and app commands still confirm before they write.
- `data import` now also applies `--bypass-plugins` and `--bypass-flows` to state changes. It writes the status reason of a record only if this import wrote that record.

Read: the commands under `src/PPDS.Cli/Commands/` that changed, and the services they call.

### Daemon

- The protocol goes from version 4 to 5. A client with another version is refused, as before.
- The new filter fields for plug-in traces are escaped where they go into a query. The delete request refuses fields that it doesn't know, so a filter that an older daemon would ignore can't widen a delete.
- When connections can't be listed, the client gets a general reason. The raw answer stays in the log.

Read: `src/PPDS.Cli/Commands/Serve/`, `src/PPDS.Cli/Services/PluginTraceService.cs`.

### PPDS for VS Code

- The new Plugin Traces screen shows text from Dataverse: messages, exceptions, configuration. It is always set as text, never as HTML.
- The content security policy still blocks everything by default. It newly allows fonts from the extension's own folder, for icons.
- A step's secure configuration is hidden until the user asks for it.
- "Delete all matching" needs a filter, counts first, and names the number and the environment in the question. Traces that arrive after the list was read are not deleted. The delete goes to the environment that the question named.
- An unreadable notebook now gives an error. Before, saving it replaced its content.

Read: the changed files under `src/PPDS.Extension/src/`, mainly `panels/`, `notebooks/` and `utils/`.

### MCP server

- No tool was added and none writes to Dataverse. The only change of its own is the refusal of an ambiguous profile.

Read: `src/PPDS.Mcp/`.

### SQL

- The check that accepts exactly one `SELECT` is unchanged. SQL that the extension makes from FetchXML goes through the same check.

Read: `src/PPDS.Cli/Services/Query/`, `src/PPDS.Extension/src/utils/fetchXmlToSql.ts`.

### Files and archives

- An export now keeps the names of files from file columns. They are data in the archive only: the path of each file is still made from the record and the column.
- Plug-in assemblies are still read as metadata, and their code is not run.

Read: `src/PPDS.Migration/`, `src/PPDS.Cli/Plugins/`, `src/PPDS.Cli/CsvLoader/`.

### Links and programs that PPDS starts

- Links to the maker portal contain the real environment ID, and are left out or refused when it is not known.
- PPDS starts the shell, `dotnet` and the browser helper by full path. The only change needed was the folder in which `dotnet` starts.

Read: every place under `src/` that starts a process.

### Publishing workflows

- One `v` tag now publishes the packages and the extension. The extension is published for stable versions only.
- Its version comes from the tag. Before the upload, the workflow checks that the commit is on `main`, passed Full verification and has a dated changelog, and that each package contains the CLI of the same commit.
- Only the upload job can request an identity for the Marketplace. It runs in the `release` environment, which accepts release tags only, and does not build.
- The rule that restricts creating, changing and deleting release tags is active and covers `v*`.

Read: the changed files in `.github/workflows/` and `scripts/ci/`, and the live tag rule. The maintainer's tools read the settings of the `release` environment.

### Dependencies

- One new runtime dependency: `@vscode/codicons` 0.0.45, Microsoft's icon font for VS Code. No .NET package was added or updated.

## Checks

All on 2026-12-26 on Linux at the reviewed commit, unless the table says otherwise.

| Check | Result |
|-------|--------|
| `dotnet list package --vulnerable --include-transitive` for the CLI, MCP server, PPDS.Dataverse, PPDS.Migration, PPDS.Auth and PPDS.Plugins | No known vulnerable package |
| `npm audit` for the extension, with and without development tools | 0 |
| `npm audit` for the website | 34 high, all from one package, `domutils`, used to build the site. The site is not part of a PPDS package |
| CLI tests for sign-in, profiles, confirmation, SQL, redaction, files, updates, web resources, traces, the daemon and data commands, .NET 10 | 4,536 passed, 7 skipped |
| MCP server tests without the integration category, .NET 10 | 1,019 passed, 2 skipped |
| Sign-in tests (`PPDS.Auth.Tests`) without the integration category, .NET 10 | 1,023 passed, 7 skipped |
| Extension unit tests | 1,618 passed |
| Python tests, workflow permissions and release checks included | 1,323 passed, 16 skipped |
| Tests for the fix, Linux (.NET 10) and Windows (.NET 8, 9 and 10) | Passed with the fix. The two that cover the folder fail without it |
| The finding with stand-ins, Linux and Windows 11 | Released versions ran them. A build with the fix did not |
| Open CodeQL alerts | None with a security severity. 153 warnings and notes about code quality, all older than the changes in 2.1.0. The ten in sign-in, protection, daemon and file code that looked most relevant were read: none is a security fault |
| Build, test and CodeQL workflows at the reviewed commit | Passed |

## Known limits

These are public already and are accepted for 2.1.0:

- **CSV and spreadsheets.** PPDS does not change exported values that a spreadsheet could read as a formula. The export of the new Plugin Traces screen is no exception. Check a CSV file from data you don't trust before you open it in one.
- **Certificate files on Windows.** PPDS copies a certificate file to the Windows key and certificate stores to use it. #2401 changes this and is not merged.
- **Secrets on the command line.** A secret given as an option can end up in the shell history. SECURITY.md describes the alternative.
- **Unsigned programs.** The native CLI programs have checksums but no code-signing certificate.

## Not covered

- Code that merges after the reviewed commit, except what "Changes after the reviewed commit" names. It needs its own look before the release.
- Attacks on a live environment, and runs on macOS. On Windows, only the finding and its fix were tried.
- The source of third-party packages, beyond known advisories.
- The published packages themselves. The release workflows check those after upload.

## Follow-ups

None blocks 2.1.0.

1. Merge #2401 once a sign-in with a certificate file has been tested.
2. Update `domutils` in the website.
3. Decide whether CSV exports should neutralise formulas.
