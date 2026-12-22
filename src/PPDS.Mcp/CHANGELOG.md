# Changelog

All notable changes to the PPDS.Mcp package will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html), under the rules in [docs/VERSIONING.md](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/docs/VERSIONING.md).

## [Unreleased]

## [1.3.0] - Unreleased

### Changed

- From 2.0.0 the CLI, the MCP server, PPDS.Dataverse and PPDS.Migration are released together with one version, so the next version of this package is 2.0.0.
- **Breaking: `ppds_query_sql` runs one read-only SELECT, which Dataverse executes itself** (#2301). Results are Dataverse's own. Statements that write are refused with `Query.TdsIncompatible`. `WITH`, scripts and statements over two environments are not supported, no `...name` columns are added (select `statecodename` for a label), and `executedFetchXml` is not returned for SQL. A `TOP` larger than `maxRows` is lowered to it.
- **Breaking: every tool refuses an argument name it does not declare, and a name given more than once** (#2240, #2024). Before, a misspelt name was ignored and the last value of a repeated one was used, so a filter or a safety argument could be dropped without a word. The call now ends with `errorCode` `Validation.InvalidValue`, the name in `context.field` and the names the tool takes, and nothing runs. Names are case-sensitive.
- Tools that read word a refusal by Dataverse with code they share with the daemon (#2414, #2418). The reason has no record IDs and no server stack trace, and a missing privilege is named with what to do. The error codes are the same as before.
- `ppds_query_fetch` returns the values of a joined table that has no alias in the FetchXML, and the columns of `<all-attributes/>` on a joined table. The values were empty and the columns missing, without an error (#2456).
- Captured startup authentication/target defaults. Allowed switches affect future calls in that session without changing global defaults; creating or replacing startup authentication requires a server restart.
- **Breaking: `ppds-mcp-server` refuses any argument it does not accept, instead of ignoring it.** A misspelled `--read-only` (`--readonly`, `--Read-Only`, `--read-only=true`) used to be ignored and the server started read-write; `--environment=<url>` was ignored too. The server now stops before reading any request, writes a message naming the argument and the accepted ones to stderr and exits with code 3. Also refused: a positional argument, an unknown option, the `--name=value` form of `--profile`, `--environment` and `--allowed-env`, a missing value, a repeated argument other than `--allowed-env`, a differently cased `--log-level`, and a value not valid for its option, such as a misplaced option in any kind of dash (`--allowed-env -read-only`, `--allowed-env –read-only`). `--profile` now takes only a profile name as `ppds auth create --name` accepts it, or an index `1` or `[1]`. Refused although they used to start: the displayed form `[1] Name` (it selected profile 1 whatever the name said, so `[1] read-only` started profile 1 writable; pass `1`, `[1]` or the name), `[1]` followed by anything else (`[1]x`), an index with a sign or spaces (`+1`, ` 1`, `[ 1]`), and a profile name the rule refuses, such as one edited by hand into the profile file or created before the rule existed; rename such a profile with `ppds auth name`, or pass its index. A valid `--profile` that matches no profile now gets an error naming it instead of "No active profile configured". `--environment` and `--allowed-env` take only an absolute http or https URL without credentials, query or fragment (as the server already required later), whose host is a DNS name or IP address, with at most one path segment (an on-premises organisation name of ASCII letters, digits, `.`, `_` and `-` that starts with a letter or digit), and with no whitespace, tab or other control character, zero-width character or non-ASCII dash anywhere. Refused although they used to start: a URL with spaces around it (` https://org.crm.dynamics.com`), a URL followed by text (`https://org.crm.dynamics.com/ --read-only`, which started read-write), a URL whose path is a merged option or has more than one segment or an escaped or other character (`https://org.crm.dynamics.com/--read-only`, `http://server/org/x`, `https://org.crm.dynamics.com/%20x`), a URL containing a control or zero-width character, and a host that is not a DNS name or IP address (`https://--read-only/`, `http://-read-only`, which started read-write). `--log-level` takes only a level name or its number 0 to 6: padded, signed or comma-separated values that used to be accepted, and values that are not a level (which used to fall back silently), are refused; `PPDS_MCP_LOG_LEVEL` is read as before. To migrate, pass only `--profile <name>`, `--environment <url>`, `--allowed-env <url>`, `--read-only`, `--log-level <level>` or `--log-level=<level>`, and `--version`, spelled exactly, in your MCP client configuration (#1718).
- Custom code that embeds or implements the MCP tool assembly's types, or the CLI types it uses, is affected by signature changes: `IMcpConnectionPoolManager` is removed, and the CLI types listed in the guide changed too. Rebuild and adapt such code; the [custom .NET embedding migration guide](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/docs/releases/v1.8.0.md#custom-net-embedding-migration) lists each change.
- The server no longer ships `PPDS.Query.dll`, because the `PPDS.Query` package is retired (#2301). Its tools and results are unchanged.
- Updated to consume CLI 1.5.0 and the coordinated library/runtime dependency refresh, including Microsoft.Extensions.Hosting 10.0.14 (#1501), MSAL 4.92.0 (#1513) and System.Text.Json 10.0.14 (#1565).

### Removed

- **Breaking (read before upgrading): the MCP server only reads, with 15 tools.** 26 tools are gone: every one that wrote, and those that listed what the CLI lists as well. A call to one is refused with `errorCode` `Operation.NotSupported` and a message that says what to use instead. `--read-only` is still accepted and changes nothing, so an MCP client configuration that passes it needs no change. An agent that writes runs the CLI. The table is also in the [upgrade guide](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/website/docs/guides/upgrade-to-2.0.md#removed-mcp-tools).

  | Removed tool | What to do |
  |---|---|
  | `ppds_connection_references_analyze` | Use `ppds connection-references analyze`. |
  | `ppds_connection_references_get` | Use `ppds connection-references get`. |
  | `ppds_connection_references_list` | Use `ppds connection-references list`. |
  | `ppds_custom_apis_list` | Use `ppds custom-apis list`. |
  | `ppds_data_analyze` | Use the tool `ppds_query_sql` to count records and read a few, and `ppds_metadata_entity` for the table's columns. |
  | `ppds_data_providers_list` | Use `ppds data-providers list`, and `ppds data-sources list` for the data sources. |
  | `ppds_environment_variables_get` | Use `ppds environment-variables get`. |
  | `ppds_environment_variables_list` | Use `ppds environment-variables list`. |
  | `ppds_environment_variables_set` | Use `ppds environment-variables set`. |
  | `ppds_import_jobs_get` | Use `ppds import-jobs get`. |
  | `ppds_import_jobs_list` | Use `ppds import-jobs list`. |
  | `ppds_metadata_add_column` | Use `ppds metadata attribute create`. |
  | `ppds_metadata_add_option_value` | Use `ppds metadata optionset add-option` for a global choice, and `ppds metadata attribute add-option` for a column's own options. |
  | `ppds_metadata_create_choice` | Use `ppds metadata optionset create`. |
  | `ppds_metadata_create_key` | Use `ppds metadata key create`. |
  | `ppds_metadata_create_relationship` | Use `ppds metadata relationship create`. |
  | `ppds_metadata_create_table` | Use `ppds metadata entity create`. |
  | `ppds_metadata_update_choice` | Use `ppds metadata optionset update`. |
  | `ppds_metadata_update_column` | Use `ppds metadata attribute update`. |
  | `ppds_metadata_update_relationship` | Use `ppds metadata relationship update`. |
  | `ppds_metadata_update_table` | Use `ppds metadata entity update`. |
  | `ppds_plugin_traces_delete` | Use `ppds plugin-traces delete`. It deletes by id or by age and has no filter: find the ids with `ppds plugin-traces list`, which has filters. |
  | `ppds_service_endpoints_list` | Use `ppds service-endpoints list`. |
  | `ppds_web_resources_get` | Use `ppds webresources get`. |
  | `ppds_web_resources_list` | Use `ppds webresources list`. |
  | `ppds_web_resources_publish` | Use `ppds webresources publish`. |

- An unused connection pool cache (`McpConnectionPoolManager`). No tool used it, so tool behaviour does not change.

### Fixed

- **Breaking for clients that match `Operation.Internal` on a refused read: the answer now says why.** `ppds_query_fetch`, `ppds_data_schema` and `ppds_metadata_entity` answered "An internal error occurred", so an agent could not correct its request. They now report `Query.ExecutionFailed` with Dataverse's reason, `Query.InvalidFetchXml` for FetchXML that cannot be read, and, for the two tools that take a table, `Operation.NotFound` for one that does not exist. The tools that list or show plug-in traces, plug-ins, solutions and tables give the reason too; `ppds_plugin_traces_list`, `ppds_solutions_list` and `ppds_solutions_components` keep their error code. When a saved sign-in is missing or cannot be read, every tool says how to sign in, with `Auth.InteractiveSignInBlocked` or `Auth.TokenCacheUnavailable` (#2357).
- `ppds_plugin_traces_list` says that its name filters match a part of a name (#2364).
- **`ppds_plugin_traces_list` with `errorsOnly` lists only failed traces** (#2364). Before, it also listed the successful ones.
- **Breaking: the tools that read by record id refuse a damaged id before they connect** (#1949). .NET's GUID parser read `+ccccccc-…` as `0ccccccc-…`, the id of another record. An id is 36 characters, hexadecimal digits with hyphens as 8-4-4-4-12, optionally in one pair of braces; the all-zero id is refused. The error is now `Validation.InvalidValue` with the argument in `context.field` and the rule in the message, where it was a general error without a reason. This covers `ppds_plugin_traces_get`, `ppds_plugin_traces_timeline`, `ppds_plugins_get` and `ppds_solutions_components`.
- **Breaking: `ppds_plugin_traces_get` answers `Operation.NotFound` for a trace that does not exist.** Before, it passed on Dataverse's own error.
- When a tool refuses an argument, the client gets the error code and the message. Before, it got only the SDK's "An error occurred invoking" text (#1823, #1939).
- `ppds_query_fetch` says in `moreRecords` when there are more rows than `maxRows`. It reported the first 100 rows as the complete result. FetchXML with its own `count` runs; it failed, because the tool added a `top` to it.
- **Breaking: a tool never runs as another user than the profile's** (#2155). A sign-in with another account is refused with `Auth.WrongAccount`.
- Set `PPDS_NO_INTERACTIVE_SIGN_IN=1` to keep the MCP server from prompting for sign-in. (#2265)
- **Breaking for step and image names that match more than one record:** `ppds_plugins_get` with type `step` or `image` and a name returned whichever matching record Dataverse sent first. Now it reads the first page of matches and, when there is more than one, fails with the structured `Validation.InvalidValue` error, as the CLI does: the message lists up to 20 candidate ids (with each step's message, table and plugin type, or each image's parent step) and how many others there are, and `context` carries `candidateIds` (the listed ids, comma-separated), `matchCount` and `moreMatches`. The name is matched by Dataverse's equality condition, so case, accents and trailing spaces follow the environment's comparison rules. A name that matches one record or none, and an id, behave as before (#1714).
- **Breaking for assembly, plugin type and package names that match more than one record:** `ppds_plugins_get` with type `assembly`, `type` or `package` and a name returned whichever matching record Dataverse sent first, so side-by-side assembly versions, or plugin types of one name in two assemblies, could return the wrong record. Now it fails with the structured `Validation.InvalidValue` error and the same `context` as for step and image names; the message lists each candidate assembly with its version, each plugin type with its assembly name and version, and each package with its unique name and version. A package name first matches the unique name and only then the display name, as in the CLI. A name that matches one record or none, and an id, behave as before (#2018).
- **Breaking for clients that match `Operation.Internal`: the session's own errors now say what is wrong and what to do** (#2487, #2065). They were all "An internal error occurred".
  - `ppds_env_list` with a profile that does not sign in as a user (a certificate or a client secret, for example): `Operation.NotSupported`, with the environment of the session and those it may switch to.
  - `ppds_env_select` for an environment that is not given with `--allowed-env`: `Operation.NotSupported`, with the allowed ones and how to add one. A failed connection is `Connection.Failed`, and a failed lookup by name is `Connection.DiscoveryFailed`; the server logs the reason, with secrets redacted. A sign-in that was refused keeps its own code, such as `Auth.InteractiveSignInBlocked`.
  - Every tool in a session that started without a profile: `Auth.NoActiveProfile`, `Auth.ProfileNotFound` for an unknown `--profile`, or `Validation.ProfilesFileInvalid`. The server also logs this once when it starts. A session without an environment: `Connection.EnvironmentNotFound`.
- A missing target in `ppds_env_select` is reported as `Connection.EnvironmentNotFound`, and a missing trace in `ppds_plugin_traces_get` as `Operation.NotFound`, instead of `Operation.Internal` (#1719).
- `ppds_query_sql` refuses SQL text with the character U+FFFF, which the parser took for the end of the text: the conditions after it were left out, so more rows were returned (#1955).
- An `environments.json` that PPDS cannot read (for example a `type` written as a number) is reported, by tools that pass the failure to the shared error helper, as `Validation.EnvironmentConfigInvalid` with a message that names the file, the entry and the field, instead of the generic `Operation.Internal` (#1829).
- A `profiles.json` that cannot be read is no longer deleted. The server reads profiles once, when it starts: with an unreadable file it now starts without a profile and keeps the file's error (which names the file and says what to do) as its start-up error, reported by every tool the way a missing profile is (before, the file was deleted and the server started with no profiles); the file is left unchanged. For now a client sees, with no profile or with an unreadable profiles file, only the generic `Operation.Internal` error from each tool call, and the start-up error is not logged; reporting it with its own code is tracked in #2065. A profile change made by the CLI or the extension after start-up is still not seen until the server restarts. The shared error helper reports `Validation.ProfilesFileInvalid` and `Profile.ChangedElsewhere` with their messages instead of `Operation.Internal`, for a tool that passes it such a failure; no tool reads or saves profiles after start-up today (#1828, #2001).
- Auth inspection reports the actual session target after `--environment` overrides and allowed environment switches, matching subsequent operations.
- **Breaking: `ppds_env_select` resolves a name only by an exact match.** The environment's full URL, host, unique name, URL name, organization ID or display name, in any case. Before, text that was only part of one environment's URL or display name selected it (`Next` selected the environment named `Next QA`) and, if `--allowed-env` listed it, switched the session to it. Such text is now refused with `errorCode` `Connection.EnvironmentNotFound`, and the message lists the near matches by name and URL. A name more than one environment carries is refused with `Connection.AmbiguousEnvironment`, listing them by name and URL; before, it was reported as `Operation.Internal`. Nothing is resolved or switched in either case. `--environment` and `--allowed-env` are URLs compared exactly, unchanged. A data-safety fix under docs/VERSIONING.md 3.4: a client that relied on a partial name must pass the exact name or the URL (#1834).
- Captured profile/target snapshots and pool identity prevent external default changes or reused profile names from redirecting in-flight operations.

### Security

- Rejected disallowed or malformed environment URLs before direct authenticated resolution. Name-based selection now uses discovery only, then enforces the session allowlist; final switching rechecks the resolved target.

## [1.2.2] - 2026-10-30

### Security

- Refresh the bundled runtime graph with `System.Security.Cryptography.Pkcs` 10.0.13, `System.Security.Cryptography.Xml` 8.0.5, and MessagePack 2.5.307 through StreamJsonRpc 2.26.150.

### Changed

- Consume CLI 1.4.2, Auth 1.1.2, Dataverse 1.3.2, Migration 1.2.2, Query 1.0.2, and Plugins 3.0.1, with Microsoft.Extensions.Hosting 10.0.13. This is runtime and dependency servicing; the MCP tool surface is unchanged.

## [1.2.1] - 2026-09-12

### Changed

- **Runtime packages refreshed for the coordinated patch train** — consumes Auth 1.1.1, Dataverse 1.3.1, Migration 1.2.1, Query 1.0.1, and CLI 1.4.1, carrying `System.Security.Cryptography.Xml` 8.0.4 through the MCP runtime dependency graph ([#1402](https://github.com/joshsmithxrm/power-platform-developer-suite/pull/1402)).

## [1.2.0] - 2026-07-15

### Added

- **`metadata_entity` attributes now include `attributeOf`** — each returned attribute carries the logical name of the attribute it extends when it is an auxiliary (lookup name/yomi) companion, and omits the field for real attributes. This lets agents deterministically distinguish schema plumbing from real, queryable columns without display-name heuristics ([#1368](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1368)).

## [1.1.0] - 2026-07-14

### Added

- **`ppds-mcp-server --version` prints the package version and exits** — previously the flag was documented in the README's bug-report instructions but unhandled: the server started normally and blocked silently waiting for MCP protocol messages on stdin. `--version` anywhere in the argument list now short-circuits startup, prints the MinVer-resolved version to stdout, and exits 0 ([#1273](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1273), [#1324](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1324)).

### Fixed

- **MCP `initialize` handshake now reports the real package version** — `serverInfo.version` previously reported the fixed `AssemblyVersion` (`1.0.0.0`) regardless of the installed package; it now reports the MinVer-stamped package version (e.g. `1.0.2-alpha.0.5`) with the `+<sha>` build-metadata suffix stripped ([#1273](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1273)).

## [1.0.1] - 2026-06-17

### Added

- **Publish requirement surfaced on metadata column updates** — `MetadataUpdateColumnResult` now carries `RequiresPublish` and `PublishHint`, so MCP clients are told when a column change must be published and given the exact `ppds metadata publish <entity>` command ([#1016](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1016)).

## [1.0.0] - 2026-04-18

First stable release. Consolidates features developed across `1.0.0-beta.1` and `1.0.0-beta.2`.

### Added

- **MCP server for Power Platform** — Exposes Dataverse capabilities to MCP-compatible AI assistants (Claude Code, Claude Desktop, etc.). Distributed as a .NET tool (`ppds-mcp-server`) installable via `dotnet tool install -g PPDS.Mcp`.
- **Query tools** — SQL query execution via the PPDS.Query engine (ScriptDom parser, FetchXML generator) and FetchXML execution tools.
- **Metadata tools** — `ppds_metadata_entities` and entity metadata exploration for AI-driven schema understanding.
- **Metadata authoring tools** — Schema CRUD across tables, columns, relationships, choices, and alternate keys with dry-run support ([#764](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/764), [#766](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/766)).
- **Plugin registration tools** — `ppds_plugins_get` plus expanded `ppds_plugins_list` with assembly, package, type, step, and image lookup; `ppds_plugin_traces_delete` with age-based and filter-based cleanup ([#615](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/615), [#657](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/657)).
- **Service endpoints, custom APIs, data providers** — `ppds_service_endpoints_list`, `ppds_custom_apis_list`, `ppds_data_providers_list` for webhook, API, and virtual-entity provider discovery ([#657](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/657)).
- **Connection References and Environment Variables tools** — `ppds_connection_references_list/get/analyze`, `ppds_environment_variables_list/get/set` ([#617](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/617)).
- **Web Resources tools** — `ppds_web_resources_list/get/publish` for content access and publishing ([#618](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/618)).
- **Solutions and Metadata Browser tools** — `ppds_solutions_list`, `ppds_solutions_components` for discovery and analysis ([#610](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/610), [#616](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/616)).
- **Session locking and security** — `--profile`, `--environment`, `--read-only`, and `--allowed-env` flags for session isolation and DML protection; metadata authoring tools honor `--read-only` and refuse mutations when set ([#764](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/764)); selecting the already-active environment via `ppds_env_select` is a no-op and does not re-trigger the allowlist check ([#868](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/868)).
- **DI-based architecture** — Injected `ProfileStore` and auth services; all PPDS.Auth authentication methods supported (interactive browser, device code, service principal, etc.).
- **`ListResult<T>` pagination model** — All list tools return `totalCount`, `wasTruncated`, and `filtersApplied` per Constitution I4 (no silent truncation) ([#651](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/651)).
- **Structured MCP error responses** — All tool exceptions now surface `errorCode`, `userMessage`, and `context`, giving MCP clients machine-readable failure details ([#868](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/868)).
- **Configurable log level** — `--log-level` flag and `PPDS_MCP_LOG_LEVEL` environment variable let operators adjust server verbosity without rebuilding ([#868](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/868)).

[Unreleased]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Mcp-v1.3.0...HEAD
[1.3.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Mcp-v1.2.2...Mcp-v1.3.0
[1.2.2]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Mcp-v1.2.1...Mcp-v1.2.2
[1.2.1]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Mcp-v1.2.0...Mcp-v1.2.1
[1.2.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Mcp-v1.1.0...Mcp-v1.2.0
[1.1.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Mcp-v1.0.1...Mcp-v1.1.0
[1.0.1]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Mcp-v1.0.0...Mcp-v1.0.1
[1.0.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/releases/tag/Mcp-v1.0.0
