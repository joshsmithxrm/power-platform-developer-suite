# Changelog

All notable changes to the PPDS.Mcp package will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html), under the rules in [docs/VERSIONING.md](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/docs/VERSIONING.md).

## [Unreleased]

## [1.3.0] - Unreleased

### Added

- **Bounded Main-form authoring** - `ppds_forms_list`, `ppds_forms_get`, `ppds_forms_add_field` and `ppds_forms_publish` add inspection, an existing column in an existing section, verified draft saves and explicit table-scoped publication. Stable IDs and a fresh unpublished draft fingerprint support write-free preview and stale-draft preflight; results retain completed and uncertain phases. The catalog grows from 41 to 45 tools (#1215, partial).
- `ppds_forms_add_field` results gain `controlId`: the planned id on a dry run, or the id submitted in the draft write. It is omitted when the field was already in the section or the draft write failed; when the write outcome is unknown or verification failed, the id is unconfirmed (#1601).
- `ppds_metadata_update_choice` returns `validationMessages` (`BASE_LANGUAGE_LABEL_ONLY` label notices) and, on a dry run, `globalChoiceNameChecked: false`; `ppds_metadata_update_table` and `ppds_metadata_update_column` return `validationMessages`. Their label parameters are described as written in the organization's base language. Labels written by the MCP tools are written in the organisation's base language and read back, as on the CLI: a label not stored as sent fails with `WRITE_NOT_CONFIRMED` (#1604, #1699).

### Changed

- **The MCP server never lowers an environment's write protection.** No MCP tool changes environment configuration; the shared service now refuses a change that weakens protection on the MCP host with `Environment.ProtectionLoweringRefused`, acknowledged or not, so no future tool can. The refusal for an unconfirmed write (`Environment.ConfirmationRequired`) no longer names the `ppds env config ... --type` command. Not breaking: no tool's inputs or results change (#1829).
- `ppds_metadata_update_choice` and `ppds_metadata_add_option_value` report a global choice name that exists in no spelling with `errorCode` `Operation.NotFound` and the message `Global choice '<name>' not found.`; before they returned `Operation.Internal`. Other failures keep their codes (#1759).
- **Breaking:** `ppds_forms_publish` reports a failure with no more specific code while reading or checking the form before publishing with `errorCode` `Forms.PublicationPreparationFailed` (nothing was written or published) instead of `Forms.PublicationFailed`; errors that have their own code, such as `Forms.FormNotFound` or `Forms.StaleDraft`, keep it. The tool no longer returns `Forms.PublicationFailed`. A failed publication itself is still reported in the result's `entityPublication` phase, unchanged. A client that matched `Forms.PublicationFailed` from this tool must match the new code (#1654).
- Captured startup authentication/target defaults. Allowed switches affect future calls in that session without changing global defaults; creating or replacing startup authentication requires a server restart.
- **Breaking (read before upgrading): `ppds-mcp-server` is read-only unless started with `--allow-writes`.** Before, the server could write unless `--read-only` was given. Now, without `--allow-writes`, every writing tool is refused with `errorCode` `Environment.ReadOnly` and a message that ends "Writes are refused unless the server is started with --allow-writes.", and nothing is sent to Dataverse: the ten `ppds_metadata_*` authoring tools, `ppds_environment_variables_set`, `ppds_plugin_traces_delete`, `ppds_web_resources_publish`, `ppds_forms_add_field` (a `dryRun: true` preview still runs), `ppds_forms_publish`, and INSERT, UPDATE and DELETE in `ppds_query_sql`. `ppds_query_sql` runs only SELECT in either mode: with `--allow-writes` an INSERT, UPDATE or DELETE is still never run (#2085). `--allow-writes` is a switch with no value; `--read-only` is still accepted and means the default, and giving both refuses start-up. The write mode is fixed when the server starts; no tool call changes it. **Every MCP client configuration that expects the agent to write must add `--allow-writes`** to its `args`; a configuration that passes `--read-only`, or expects no writes, needs no change. What is sent to Dataverse by an allowed call is unchanged (#1786).
- **Breaking: `ppds-mcp-server` refuses any argument it does not accept, instead of ignoring it.** A misspelled `--read-only` (`--readonly`, `--Read-Only`, `--read-only=true`) used to be ignored and the server started read-write; `--environment=<url>` was ignored too. The server now stops before reading any request, writes a message naming the argument and the accepted ones to stderr and exits with code 3. Also refused: a positional argument, an unknown option, the `--name=value` form of `--profile`, `--environment` and `--allowed-env`, a missing value, a repeated argument other than `--allowed-env`, a differently cased `--log-level`, and a value not valid for its option, such as a misplaced option in any kind of dash (`--allowed-env -read-only`, `--allowed-env –read-only`). `--profile` now takes only a profile name as `ppds auth create --name` accepts it, or an index `1` or `[1]`. Refused although they used to start: the displayed form `[1] Name` (it selected profile 1 whatever the name said, so `[1] read-only` started profile 1 writable; pass `1`, `[1]` or the name), `[1]` followed by anything else (`[1]x`), an index with a sign or spaces (`+1`, ` 1`, `[ 1]`), and a profile name the rule refuses, such as one edited by hand into the profile file or created before the rule existed; rename such a profile with `ppds auth name`, or pass its index. A valid `--profile` that matches no profile now gets an error naming it instead of "No active profile configured". `--environment` and `--allowed-env` take only an absolute http or https URL without credentials, query or fragment (as the server already required later), whose host is a DNS name or IP address, with at most one path segment (an on-premises organisation name of ASCII letters, digits, `.`, `_` and `-` that starts with a letter or digit), and with no whitespace, tab or other control character, zero-width character or non-ASCII dash anywhere. Refused although they used to start: a URL with spaces around it (` https://org.crm.dynamics.com`), a URL followed by text (`https://org.crm.dynamics.com/ --read-only`, which started read-write), a URL whose path is a merged option or has more than one segment or an escaped or other character (`https://org.crm.dynamics.com/--read-only`, `http://server/org/x`, `https://org.crm.dynamics.com/%20x`), a URL containing a control or zero-width character, and a host that is not a DNS name or IP address (`https://--read-only/`, `http://-read-only`, which started read-write). `--log-level` takes only a level name or its number 0 to 6: padded, signed or comma-separated values that used to be accepted, and values that are not a level (which used to fall back silently), are refused; `PPDS_MCP_LOG_LEVEL` is read as before. To migrate, pass only `--profile <name>`, `--environment <url>`, `--allowed-env <url>`, `--allow-writes`, `--read-only`, `--log-level <level>` or `--log-level=<level>`, and `--version`, spelled exactly, in your MCP client configuration (#1718).
- Form writes require `confirmEnvironment` when effective protection requires acknowledgement. `--allowed-env` permits switching but does not authorize writes; `--read-only` rejects covered form mutations. Publication separately requires `confirmPublishEntity`, publishes all pending customizations for that table and verifies only the selected form (#1015, partial).
- Custom code that embeds or implements the MCP tool assembly's types, or the CLI types it uses, is affected by signature changes: `IMcpConnectionPoolManager` gains `GetOrCreateCapturedPoolAsync`, and the CLI types listed in the guide changed too. Rebuild and adapt such code; the [custom .NET embedding migration guide](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/docs/releases/v1.8.0.md#custom-net-embedding-migration) lists each change.
- Updated to consume CLI 1.5.0 and the coordinated library/runtime dependency refresh, including Microsoft.Extensions.Hosting 10.0.14 (#1501), MSAL 4.92.0 (#1513) and System.Text.Json 10.0.14 (#1565).
- `ppds_metadata_update_table`, `ppds_metadata_create_table` and `ppds_metadata_add_option_value` share the CLI metadata service's earlier return of pooled connections before cache invalidation, option-colour and publication follow-ups, so these calls can complete with one available pooled connection. Separate requests can still complete partially if a later step fails.
- `ppds_metadata_update_column` can change the display name and description of State, Status and unique-identifier (GUID) columns, including a table's primary ID; any other setting on these columns is rejected (#1550, #1559).

### Fixed

- **Breaking for `olderThanDays` outside 1 to 36500:** `ppds_plugin_traces_delete` with `olderThanDays` deletes only traces created strictly before the cut-off (now in UTC less the age, floored to the whole second), compared with `lt` on the full date and time instead of `on-or-before`, which Microsoft documents as comparing with a date. A value outside 1 to 36500 is refused with the structured `Validation.InvalidValue` error before the tool connects; a value below 1 used to be refused with a plain argument error, and one above the range was accepted, or failed with an unhandled error when too large to convert (#1920).
- **Breaking for step and image names that match more than one record:** `ppds_plugins_get` with type `step` or `image` and a name returned whichever matching record Dataverse sent first. Now it reads the first page of matches and, when there is more than one, fails with the structured `Validation.InvalidValue` error, as the CLI does: the message lists up to 20 candidate ids (with each step's message, table and plugin type, or each image's parent step) and how many others there are, and `context` carries `candidateIds` (the listed ids, comma-separated), `matchCount` and `moreMatches`. The name is matched by Dataverse's equality condition, so case, accents and trailing spaces follow the environment's comparison rules. A name that matches one record or none, and an id, behave as before (#1714).
- Global-choice creation preserves omitted versus explicit-zero values and returns existing service warnings in additive validationMessages output (#1530). Explicit out-of-range values remain unchanged.
- Metadata option-add reports Connection.Timeout for normalized pool acquisition timeouts. The colour now travels on the insert itself; a failed or cancelled colour read-back afterwards is reported as `WRITE_NOT_CONFIRMED` (#1604). For failures before or during the insert, CLI timeout/cancellation exits remain 4/2; a timeout or cancellation during the colour read-back is `WRITE_NOT_CONFIRMED` (CLI exit 2). Raw service errors outside normalization retain their existing generic fallback.
- `ppds_metadata_update_choice` and `ppds_metadata_add_option_value` accept a global choice name that differs from the stored name only by case, through the shared CLI metadata service. The stored name is looked up only when Dataverse reports the option set as not found; other errors are unchanged. If several stored names match by case the call fails with `INVALID_CONSTRAINT`, as the CLI does. Recognition checks the Dataverse fault code `0x80040217` first and falls back to the English server message. That fault code was observed live for a mis-cased and for an unknown global choice name on an English-base and on a French-base organisation, with the message text in English on both (#1535, #1604, #1699).
- Metadata validation failures from the shared metadata service are reported with their own error code, message and `context.field` instead of the generic `Operation.Internal` (#1604).
- **Breaking for `ppds_environment_variables_set` on a missing variable:** it now fails with `errorCode` `Operation.NotFound` (as the CLI does) instead of returning a result with `success: false`; check for that error code instead. Not breaking otherwise: a write refused in a `--read-only` session (the ten metadata writers, `ppds_environment_variables_set`, `ppds_plugin_traces_delete`, `ppds_web_resources_publish`, SQL DML in `ppds_query_sql`) is reported as `Environment.ReadOnly` with a message saying the session is read-only, and a missing target in `ppds_env_select` (`Connection.EnvironmentNotFound`), `ppds_environment_variables_get`, `ppds_connection_references_get`, `ppds_import_jobs_get`, `ppds_plugin_traces_get` (`Operation.NotFound`) and `ppds_web_resources_get` with `published: true` (`WebResource.NotFound`) with its not-found code, all instead of `Operation.Internal` (for `published: false`, see the #2010 entry below). What is sent to Dataverse, and when a write is refused, are unchanged (#1719).
- **Breaking for `ppds_web_resources_get` clients that match `Operation.Internal` on a timed-out or throttled read.** `ppds_web_resources_get` with `published: false` (the default) reports a missing web resource as `WebResource.NotFound`, with the id in `context`, and a failed read on either path with its own code (`Connection.Throttled`, `Connection.Timeout`, `Connection.Failed`, `Auth.Expired`, `Auth.InsufficientPermissions`, or `External.ServiceUnavailable` for another Dataverse error) instead of `Operation.Internal`: the shared service now tells Dataverse's "does not exist" answer apart from a failed read. A timeout changes from `Operation.Internal` to `Connection.Timeout`, and throttling changes from `Operation.Internal` to `Connection.Throttled`. Clients that detect or retry either failure by matching `Operation.Internal` must match the new codes instead, and should wait before retrying a throttled read (#2010).
- **Breaking for `ppds_web_resources_get` clients that treat a result without `content` as an empty text resource.** A web resource that exists but whose content does not come back (a text resource, or one whose type the reply does not state, returned without content; a null published reply; a null, wrongly typed or entity-less unpublished reply) now fails with `errorCode` `External.ServiceUnavailable` instead of returning a result with `isTextType: true` and no `content`, or `WebResource.NotFound`. A missing web resource is still `WebResource.NotFound`, a binary resource is still a metadata-only result with a `note`, and empty text is returned as `content: ""`. Retry on `External.ServiceUnavailable`; do not treat it as a missing or empty resource (#2084).
- An `environments.json` that PPDS cannot read (for example a `type` written as a number) is reported, by tools that pass the failure to the shared error helper, as `Validation.EnvironmentConfigInvalid` with a message that names the file, the entry and the field, instead of the generic `Operation.Internal` (#1829).
- Colour on `ppds_metadata_add_option_value` is now stored; a colour that cannot be confirmed by reading it back returns `WRITE_NOT_CONFIRMED` (#1604).
- `ppds_forms_add_field` gives a repeated placement of a column its own control id (`<column>1`, `<column>2`, …, skipping other columns' logical names) instead of duplicating an existing id. Existing controls are untouched (#1601).
- When `confirmEnvironment` is required because the environment has no saved type, the error now adds that the environment is treated as Production and how to record its type. The error code is unchanged (#1533).
- Auth inspection reports the actual session target after `--environment` overrides and allowed environment switches, matching subsequent operations.
- **Breaking: `ppds_env_select` resolves a name only by an exact match.** The environment's full URL, host, unique name, URL name, organization ID or display name, in any case. Before, text that was only part of one environment's URL or display name selected it (`Next` selected the environment named `Next QA`) and, if `--allowed-env` listed it, switched the session to it. Such text is now refused with `errorCode` `Connection.EnvironmentNotFound`, and the message lists the near matches by name and URL. A name more than one environment carries is refused with `Connection.AmbiguousEnvironment`, listing them by name and URL; before, it was reported as `Operation.Internal`. Nothing is resolved or switched in either case. `--environment` and `--allowed-env` are URLs compared exactly, unchanged. A data-safety fix under docs/VERSIONING.md 3.4: a client that relied on a partial name must pass the exact name or the URL (#1834).
- Captured profile/target snapshots and pool identity prevent external default changes or reused profile names from redirecting in-flight operations.

### Security

- Metadata option-color failures (colour read-back failures now use `WRITE_NOT_CONFIRMED`, #1604) return structured MCP errors whose bounded service-owned messages omit SDK diagnostic text. Synthetic read/write checks cover fake ClientSecret and Bearer details; initial raw-failure fallback and covered cancellation/acquisition behavior remain. No repository-wide or log-privacy guarantee is implied.
- The CLI metadata service's fixed, diagnostic-free messages for covered SDK/catalog read failures also reach MCP `userMessage` text through `ppds_metadata_add_option_value` and `ppds_metadata_update_column` (primary ID labels). Error codes are unchanged.

- Rejected disallowed or malformed environment URLs before direct authenticated resolution. Name-based selection now uses discovery only, then enforces the session allowlist; final switching rechecks the resolved target.

### Limitations

- Draft fingerprints are preflight checks, not atomic concurrency protection; avoid concurrent editors and inspect applied/unknown phases before retrying. General FormXML/layout authoring is outside this increment, and an unmanaged solution does not bypass locked managed properties.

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
