# Versioning

How PPDS packages are versioned, what counts as a breaking change, and how changes are announced.

## 1. Packages and versions

Versions follow Semantic Versioning 2.0.0, applied to the contract in section 2.

| Tag prefix | What gets the version | Notes |
|---|---|---|
| `v` | PPDS.Cli (CLI, daemon), PPDS.Mcp, PPDS.Dataverse and PPDS.Migration | One shared version, released together |
| `Extension-v` | VS Code extension | Bundles exactly one CLI, from the `v` tag on the same commit |
| `Plugins-v` | PPDS.Plugins | Strong-named; its assembly identity changes only with its major |

1.1 The four packages with the shared version are always released together, also when only one of them changed. When the contract of one of them breaks, all four take a new major. The extension and PPDS.Plugins take a new major when their own contract breaks.

1.2 PPDS.Auth and PPDS.Query are not published any more; their 1.x versions on nuget.org are the last. PPDS.Auth is now a part of the CLI and the MCP server and has no contract of its own.

1.3 A version number that has been tagged is never used again, whether or not it was published.

1.4 A PPDS release is named after the shared version (for example "PPDS 2.0"). Its release notes name the versions of the extension and PPDS.Plugins that belong to it.

1.5 Odd and even minor versions select the Marketplace channel for the extension only: an odd minor is a pre-release, an even minor is stable. No other package gives the minor's parity a meaning; pre-releases of the other packages carry a pre-release label.

1.6 A stable tag may share a commit with its own release candidate tags: the stable release is the last candidate that passed.

## 2. What the contract is

| Surface | Contract | Not contract |
|---|---|---|
| CLI | Command paths; long option names; short aliases; exit codes and their meanings; for JSON output: the envelope, field names and types, and error codes | Wording of messages; the layout of text output; anything on stderr other than the error code |
| MCP server | Tool names; input schemas; result field names and types; error codes; server arguments | Tool descriptions |
| Extension | Command identifiers; settings keys; the notebook file format; the URI scheme of its editors | Panel layout |
| Daemon protocol | None. It is private to an extension and the CLI it bundles, and carries a protocol version that both sides check | |
| Libraries | The public API recorded in each package's API baseline files | Anything not in the baseline |
| CLI and MCP assemblies | None. They are tools, not libraries | |
| Files | The `version` field and schema of the plugin registration file and the CSV mapping file; the JSON envelope version | |
| SQL | A statement returns or changes what its text says, or fails with a clear error | A result that was silently wrong |

## 3. What may change in a patch, a minor and a major

3.1 A patch fixes behaviour so that it matches the contract. It adds nothing and removes nothing.

3.2 A minor may add: commands, options, fields, tools, API members, deprecation notices.

3.3 Only a major removes or changes something in the contract.

Rules 3.1 to 3.3 are applied to every pull request: its description carries the required "Breaking" line, a pull request that is breaking carries the `breaking-change` label, and whoever prepares a release looks for that label before choosing the version. In the changelog of the shared version, an entry that starts with "Breaking" can only be in the section of a new major version. An entry that ships earlier under 3.4 or 3.5 names that rule, as "docs/VERSIONING.md 3.4". The Changelog Check and the Python tests check this, and a `v` tag that does not follow it is not published.

3.4 A data-safety fix is the exception to 3.1 to 3.3. A change that stops PPDS writing wrong data, changing rows the statement did not select, writing to the wrong environment, or returning a silently wrong result may ship in any release, even when it refuses something that was accepted before. It always comes with an advisory (section 6).

Rule 3.4 applies to the refusals that keep PPDS from losing or mixing up saved profiles, such as keeping an unreadable `profiles.json` unchanged when all profiles are cleared. They are a data-safety fix and need an advisory at release ([maintainer decision](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/2001#issuecomment-7651924258)).

3.5 Raising a floor (dropping a target framework, raising the minimum VS Code version or the minimum C library version) is a breaking change, with one exception: a target framework that its vendor no longer supports may be dropped in a minor release, if the release before it announced the drop. Adding a target framework is a minor change. PPDS.Dataverse, PPDS.Migration, PPDS.Cli and PPDS.Mcp keep net8.0 and net9.0 beside net10.0 in PPDS 2.0 and drop them in a later release under this rule ([maintainer decision](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1739#issuecomment-7020932723): "Keep in 2.0; drop later").

3.6 Exit codes and error codes are append-only within a major. Each error code has one exit code, in `src/PPDS.Cli/Infrastructure/Errors/ErrorExitCodes.cs`; the website's [table](../website/docs/reference/exit-codes.md) is written from it, and a test compares the two. Changing which code a command returns for an existing outcome is a breaking change, unless it moves a user error out of the internal-error code.

3.7 Within a major of its file format, the plugin registration file and the CSV mapping file change only additively, in every CLI release, including a new CLI major. Each value of their `version` field keeps its meaning. Removing a property or an accepted value, or making a property required, is made only in a new major of the file format, which has its own schema (3.8) ([#1747](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1747)). Within a CLI major, a later release accepts every file an earlier release of it accepted, except under 3.4. This is not a promise that every later CLI major reads every format major. Frozen example files in the unit tests must keep loading, and must keep validating against the schema of their format major and the root schema (3.8). They are never edited, only added to, and they guard only the values they contain.

3.8 Each major of those two file formats has its own JSON schema on the `main` branch, at `https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/main/schemas/v<major>/<name>.schema.json`. The schema's `$id`, and the `$schema` value the CLI writes into a file, are that URL for the major of the file's `version` (a registration file with no version is major 1). The URL does not change with a CLI release, including a new CLI major, and the schema behind it changes only additively (3.7). The root schemas, directly under `schemas/`, stay at the URLs that earlier releases wrote and cover every version of their format, but the CLI no longer writes those URLs. The CLI deserializes a file's `$schema` value with the rest of the file, but neither fetches it nor uses it to select the format, so a file that names another location is read as before ([maintainer decision, 2026-12-12](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1747#issuecomment-7650449869)).

3.9 The JSON output of the CLI has one envelope, with a `version`. Adding a field does not change the version. Removing a field, moving it or changing its type does, and that is made only in a major of the CLI (3.3). The version is then the number of that major, so CLI 2.x writes `2.0`. Renaming an error code does not change the version, although it is made only in a major too (3.3). A major that changes nothing in the JSON output keeps the version ([#1711](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1711)).

## 4. Deprecation and removal

4.1 Something in the contract is removed or changed only in a major. The release notes for that major list each removal and change in a "read before upgrading" section, with what to use instead.

4.2 Where a replacement exists before the major, the old form prints a deprecation notice that names the replacement (CLI: on stderr; MCP: a warning in the result; extension: a notification).

4.3 Publish a removal date or waiting period only after verifying that the maintainer explicitly approved that timing for that specific removal and that the decision is still current.

## 5. Compatibility between packages

5.1 An extension release bundles one CLI from the same commit. A stable extension never bundles a pre-release CLI.

5.2 The extension checks the daemon's protocol version when it connects and refuses a daemon with a different one. It does not fall back to a `ppds` found on PATH unless a setting says so.

5.3 PPDS.Migration depends on exactly the PPDS.Dataverse version of the same release, which is published before it. It uses internals of PPDS.Dataverse, so no other version is safe.

## 6. Data-correctness advisories

6.1 When a released version returns wrong data or writes data the user did not ask for, the fix is announced in an advisory that lists the affected versions, the fixed version, what to check, and a workaround. The advisory is published in three places: a pinned issue, a notice in the README and the docs, and the release notes. When the defect fits the format of a GitHub security advisory, one is published as well.

6.2 The maintainer marks the affected NuGet versions deprecated. Versions are never unlisted.

## 7. Support

7.1 The current major of each package receives fixes. Earlier majors receive none; their users are directed to the advisory and the current major.

7.2 A release is made when its gates pass, not because time has passed. A data-safety or security fix that is merged and still unreleased past the targets in the security policy opens a check-in issue.

## 8. Public API baselines

8.1 Every published library records its public API in baseline files, and a build that changes the API without changing the baseline fails. `PublicAPI.Shipped.txt` is the API of the last stable release, and `PublicAPI.Unshipped.txt` lists what was added since then and, marked `*REMOVED*`, what was removed. Generated code is left out. After a merge conflict in `PublicAPI.Unshipped.txt`, take one side and let the build say what is missing or too much.

A type is public when a person who builds on the library needs it: the documents name it, or it is a parameter, a result or an exception of something they name. What only PPDS itself uses is internal, and the CLI, the MCP server and the tests see it through `InternalsVisibleTo` ([#1738](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1738)).

8.2 The baseline is rolled over on each stable tag of that package.

## 9. Decisions in documents

9.1 For an exception, identify the rule that permits it and show how the change meets its conditions. Where a maintainer decision is required, verify the specific approval and preserve its evidence. Include user impact and migration steps in public release information. Keep private communications out of public records.

9.2 Every release tag and every publication needs the maintainer's explicit approval, given for that release. The request names the tags and their commit, and the approval covers only those. After that, an agent session may push exactly those tags, with the maintainer's account for that step only. It may also re-run failed publishing jobs and create the GitHub releases of that release when the request named both, as the [runbook](maintainers/runbooks/release.md#who-does-what) describes. An approval does not carry over to another version, tag or commit, and nothing is tagged or published because a check passed or a milestone is finished. Hiding or deprecating a published package needs an approval of its own.

## Not yet enforced

The rules above are the policy. The checks below are not built yet; until one is, its rule is applied in review.

| Rule | Not built yet | Issue |
|---|---|---|
| 3.1 to 3.3 | The version of a release is checked against the entries that the shared changelog marks as breaking, not against the `breaking-change` label; the [runbook](maintainers/runbooks/release.md#1-prepare) has the search for it. The versions of the extension and PPDS.Plugins are not checked. The Changelog Check, which compares the "Breaking" statement, the label and the entry, is not a required status check, so a failure does not stop a merge | [#1789](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1789) |
| 3.7 | The frozen example files catch a change only to the values they contain, and no check compares the registration or mapping schema with the schema of the previous CLI release or refuses an edit to a frozen file | None yet |
| 7.2 | The security policy states no targets for releasing a merged fix, and nothing opens the check-in issue | [#1791](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1791) |
| 8.2 | Nothing rolls the baseline over when a stable version is tagged. The [runbook](maintainers/runbooks/docs-release.md#separate-product-baseline-review) has the steps | None yet |
