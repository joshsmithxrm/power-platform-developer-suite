# Changelog

All notable changes to this package are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this package
adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html): MAJOR =
skill renames/removals, MINOR = new skills or capabilities, PATCH = fixes.

## [0.2.0] - Unreleased

### Changed

- The flag tables, the MCP tool list and the tested versions come from the published
  release candidate, CLI and MCP `2.0.0-rc.3`: 257 commands and 15 tools.
- The core skill says that a browser sign-in ends after 5 minutes, and what
  `ppds auth clear` removes: the profiles, every saved secret of the user account, and saved
  sign-ins.
  The solutions skill says that `Completed` in `ppds import-jobs list` does not mean
  that the import succeeded.
- `ppds data update` and `ppds data delete` name a refused record with
  `Data.RowRefused`, no longer with a number of Dataverse. The core skill also says
  what to do when an address cannot be reached.
- Query results and originals of views, forms and sitemaps are saved with `--output`,
  which writes UTF-8 in every shell.
- SQL is one read-only SELECT that Dataverse runs itself, as in CLI 2.0. The
  query skill no longer teaches SQL that writes, `WITH`, queries across
  environments, query plans or SQL-to-FetchXML conversion, and sends changes
  to `ppds data update` and `ppds data delete`. The SQL dialect reference
  is removed.
- The four renamed command groups have their current names: `ppds plugin-traces`,
  `ppds import-jobs`, `ppds environment-variables` and
  `ppds connection-references`. CLI 2.0 refuses the old names.
- Examples use long options where CLI 2.0 changed what the short one means.
- JSON output is described as CLI 2.0 writes it: one envelope on stdout, also for an
  error. The skills said that errors go to stderr, which was wrong. They also name
  the two cases without an envelope: a mistyped command line, and `ppds api request`.
- `ppds data schema` can leave out tables and exits 1 then. The data skill says to
  look at which ones before exporting.
- CLI 2.0 writes to a sandbox, developer or trial environment without a saved type
  and does not ask. The skills tell an agent to get the user's approval before every
  write, whatever the type of the environment.
- `ppds data import --resolve-lookups` is gone from the data skill, because CLI 2.0
  refuses it. The skill says who owns a record whose owner is not in the file of
  `--user-mapping`.
- `ppds webresources push` exits 12 when Dataverse did not answer an upload or the
  publish.
- `ppds webresources update` replaces a PNG or another binary file. The skill said
  that it refuses one, which was wrong: only `get` does, and `push` skips it.
- The web resources skill says what happens to text that is not UTF-8, and how to
  convert it without losing characters.
- The core skill explains more error codes of CLI 2.0, such as
  `Operation.WriteNotConfirmed`, `Operation.Timeout` and
  `MetadataAuthoring.DependencyConflict`. The skills say what
  `ppds import-jobs wait` and `ppds schema compare` mean with each exit code.
- The core skill no longer tells an agent to retry a write after a lost connection.
  It says how to see what a failed command had already done.
- `ppds plugins deploy` exits 12 when Dataverse did not confirm a write, and always
  gives the code of a failed assembly.
- The skills describe CLI 2.0: managed imports that keep customizations,
  `import-jobs wait` failing with the import, the two options that replace
  `webresources push --force`, `--confirm-env` for writes to a protected environment, exit
  code 12, new error codes, and the sign-in variables for CI jobs.
- The MCP server only reads, with 15 tools, as in 2.0. The skills name only those
  and use the CLI for everything else. An agent without a shell says that it
  cannot make a change, and gives the command to run.
- `--max-affected` on `ppds data update` and `ppds data delete`, and
  `--skip-unmapped` on `ppds data load`, replace `--limit` and `--force`.
- The plugins skill explains registration version 2.0, which new
  `registrations.json` files have: settings that the file leaves out are reset,
  and `--clean` deletes only images.
- Examples that move something between environments name the source or the target
  in every command. Without that, `ppds data import` could write to the source.

### Removed

- The old names `metadata table`, `metadata column` and `metadata choice`, which
  CLI 2.0 refuses.
- Mentions of the terminal UI, which PPDS 2.0 no longer has.

## [0.1.2] - 2026-10-30

### Changed

- Re-captured 271 CLI command nodes and 41 MCP tools from public NuGet
  CLI `1.4.2` and MCP `1.2.2`, release commit
  `60dbd696d28c79447fe6490924a462c91f9b2d35`. Regenerated references
  and verified all seven tested-version pins using the real public tools;
  retained package URLs, package/binary hashes, and source provenance.
  Help bodies and MCP names/descriptions match the reviewed simulation.
- Added four regression scenarios for complete view payloads, managed-view
  verification recovery, net48 acceptance, and unsafe reference-cache advice.
  The free harness validates their structure; semantic model runs are separate.

### Fixed

- Pin Linux static checks, release recapture, and opt-in live evals to Ubuntu
  24.04, which has setup-python artifacts
  for the documented Python 3.8 floor; Ubuntu 26.04 setup fails before evals.
- Preserve required static-check names independently of the runner image.
- Include public capture provenance in the core skill's references so copy-only
  installs retain it; reject relative links outside the installed skills tree.
- Correct view terminology to `savedquery`, qualify managed-layer editing,
  and document complete view payloads, related-column identities, intended
  draft verification, partial-write inspection, and scoped publication.
- Explain the CLI maintenance release's `net48` package acceptance,
  supported-framework and signing requirements for loose assemblies, package
  identity validation, and protected reference-cache recovery.
- Document the bounded Timeline FormXML validation correction without
  promising support for arbitrary unknown control parameters.

The full manual public-artifact recapture ran at equal semantic versions.
It used only CLI help/version and MCP initialize/tools/list in an empty
configuration; no paid evaluations or Dataverse operations were performed.

## [0.1.1] - 2026-06-17

Re-captured against **PPDS CLI 1.2.0 stable** (previously 1.2.0-rc.6). The
released surface is byte-identical to rc.6 — no command or flag changes — so
this is a version-alignment refresh.

### Changed

- `metadata.ppds_cli_version_tested` bumped to `1.2.0` across all seven skills;
  `captured-help/` and the generated references regenerated from 1.2.0 stable.
- README, DESIGN, and `ppds-core` drop the `--prerelease` install guidance now
  that 1.2.0 ships stable; stale `1.2.0-rc.6` references updated.
- MCP pin unchanged (`ppds_mcp_server` still self-reports `1.0.0.0`).

## [0.1.0] - 2026-06-17

Initial public release — seven PPDS skills generated against the 1.2.0 CLI
surface (flag tables captured at 1.2.0-rc.6) and PPDS.Mcp server 1.0.0.

### Added

- `ppds-core` — install, auth profiles, environment selection, the safety
  model, error/exit-code interpretation, CLI↔MCP routing.
- `ppds-query` — SQL→FetchXML engine, guarded DML, FetchXML fallback,
  explain/history, TDS routing.
- `ppds-plugins` — declarative plugin registration, Custom APIs, plugin trace
  debugging.
- `ppds-solutions-alm` — solution export/import, import jobs, environment
  variables, connection references, deployment settings.
- `ppds-metadata` — tables, columns, relationships, keys, choices; schema
  compare; views and forms.
- `ppds-data` — bulk export/import/copy, CSV load, bulk update/delete/truncate,
  user mapping.
- `ppds-webresources` — pull/edit/push/publish loop with conflict detection.
- `captured-help/` verbatim CLI/MCP surface, the `evals/check_skills.py` static
  authoring gate, and the `evals/live/` behavioral eval suite.

[0.1.2]: https://github.com/joshsmithxrm/ppds-skills/releases/tag/v0.1.2
[0.1.1]: https://github.com/joshsmithxrm/ppds-skills/releases/tag/v0.1.1
[0.1.0]: https://github.com/joshsmithxrm/ppds-skills/releases/tag/v0.1.0
