# Docs Generation

**Status:** Draft
**Last Updated:** 2026-12-14
**Code:** [scripts/docs-gen/](../scripts/docs-gen/), [src/PPDS.Analyzers/Rules/](../src/PPDS.Analyzers/Rules/), [.github/workflows/docs-smoke.yml](../.github/workflows/docs-smoke.yml), [.github/workflows/docs-release.yml](../.github/workflows/docs-release.yml)
**Surfaces:** CLI | Libraries | MCP | Extension

---

## Overview

Generates reference documentation for CLI command groups, five PPDS libraries (Auth, Dataverse, Migration, Plugins and Query), MCP tools, and VS Code extension commands from product metadata. Library reflection has an opt-in manifest route covering all thirteen package/framework pairs, with explicit missing-summary notes and retained framework variants. Build-time checks (the compiler's CS1591 and the PPDS analyzers) enforce annotation policy separately; release automation prepares companion documentation for review.

### Goals

- **Zero factual drift** between product source and reference docs on every tagged release
- **Build-time enforcement** — local and CI builds enforce required annotations through .NET compilation and extension lint
- **Curated public surface** — library reference covers types that consumers actually call; implementation-detail types are hidden via `[EditorBrowsable(Never)]`
- **Compile-verified code samples** — every fenced C# block in guides compiles against the current product build
- **Self-serve contributions** — generator source lives next to product source; contributors change product and docs in one commit

### Non-Goals

- Auto-generated narrative content (guides, tutorials) — those stay hand-authored
- Release notes generation — per-package `CHANGELOG.md` files already cover this
- Versioned docs snapshots (Docusaurus `docs-version`)
- Translation / i18n
- TUI screen-by-screen reference (deferred pending demand)

---

## Architecture

```
ppds monorepo                                                      ppds-docs repo
┌─────────────────────────────────────────────────────────────┐    ┌────────────────────────┐
│  src/                                                       │    │                        │
│   PPDS.{Auth,Dataverse,Migration,Plugins,Query}      │    │  docs/reference/       │
│   PPDS.Cli/Commands/**          (System.CommandLine)        │    │    cli/{group}/*.md    │
│   PPDS.Mcp/Tools/**                        ([McpServerTool])│    │    libraries/{pkg}/*.md│
│   PPDS.Extension/package.json              (contributes)    │    │    mcp/{tool}/*.md     │
│   PPDS.Analyzers/Rules/                                     │    │    extension/          │
│     CliCommandNeedsDescriptionAnalyzer     (PPDS015)        │    │      commands.md       │
│     McpToolNeedsMetadataAnalyzer           (PPDS016)        │    │                        │
│                                                             │    │  docs/guides/*.md      │
│                                                             │    │   (fenced C# blocks)   │
│  scripts/docs-gen/                                          │    │                        │
│    cli-reflect/    (C# tool → markdown)                     │──▶ │                        │
│    libs-reflect/   (MetadataLoadContext → markdown)               │──▶ │                        │
│    mcp-reflect/    (C# tool → markdown)                     │──▶ │                        │
│    ext-reflect/    (Node, reads package.json)               │──▶ │                        │
│    smoke/          (extracts fenced C#, compiles)           │◀── │                        │
│    lint-extension-contributions.js                          │    │                        │
│                                                             │    │                        │
│  PublicAPI.{Shipped,Unshipped}.txt per library              │    │                        │
│                                                             │    │                        │
│  .github/workflows/                                         │    │                        │
│    docs-smoke.yml    (PR gate + tag trigger)                │◀── │ (workflow_call)        │
│    docs-release.yml  (tag → cross-repo PR via GitHub App)   │──▶ │ (pull_request)         │
└─────────────────────────────────────────────────────────────┘    └────────────────────────┘
```

### Components

| Component | Responsibility |
|-----------|----------------|
| Compiler CS1591 | Fails the build if a public type/member in the four libraries lacks XML documentation: `.editorconfig` sets CS1591 to `error` for `src/{PPDS.Dataverse,PPDS.Migration,PPDS.Auth,PPDS.Plugins}/**.cs` and back to `none` for `**/Generated/**.cs` |
| `PPDS015 CliCommandNeedsDescription` | Analyzer: fails build if a `System.CommandLine.Command`, `Option<T>`, or `Argument<T>` creation expression lacks a non-empty Description (via 2-arg `Command` ctor or object initializer) |
| `PPDS016 McpToolNeedsMetadata` | Analyzer: fails build if a method with `[McpServerTool]` lacks `Name` or `Description` |
| `Microsoft.CodeAnalysis.PublicApiAnalyzers` | Vendored: enforces `PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt` baseline convention (RS0016, RS0017) |
| `scripts/docs-gen/cli-reflect` | C# console tool: loads the built CLI assembly in an `AssemblyLoadContext`, invokes every `public static Command Create()` on `*CommandGroup` types, walks the resulting `Command.Subcommands` tree → one markdown file per leaf command plus per-group index |
| `scripts/docs-gen/libs-reflect` | C# console tool using `MetadataLoadContext`: reads built library metadata and XML docs without executing product code; emits customer-facing pages and explicit missing-summary notes. Opt-in manifest mode validates five-library/thirteen-framework inputs and retains all framework variants. |
| `scripts/docs-gen/mcp-reflect` | C# console tool: enumerates `[McpServerTool]` methods → markdown per tool |
| `scripts/docs-gen/ext-reflect` | Node script: reads `src/PPDS.Extension/package.json` `contributes` → `extension/commands.md` table |
| `scripts/docs-gen/smoke` | C# console tool: extracts fenced `csharp` blocks from a ppds-docs checkout and `dotnet build`s them against current assemblies |
| `scripts/docs-gen/lint-extension-contributions.js` | Extension lint checks each `contributes.commands[]` entry for `command`, `title` and `category` |
| `.github/workflows/docs-smoke.yml` | Runs `smoke` on ppds-docs PRs and on this repo's release tags |
| `.github/workflows/docs-release.yml` | On `v*` tag: runs all four generators, opens cross-repo PR via GitHub App installation token |

### Dependencies

- Depends on: [analyzers.md](./analyzers.md) — extends PPDS.Analyzers with two new rules (PPDS015-PPDS016)
- Depends on: [cli.md](./cli.md) — the command tree cli-reflect walks
- Depends on: [mcp.md](./mcp.md) — the tool registry mcp-reflect enumerates
- Uses: [Microsoft.CodeAnalysis.PublicApiAnalyzers](https://www.nuget.org/packages/Microsoft.CodeAnalysis.PublicApiAnalyzers/) — vendored public-surface detection
- Uses: GitHub App (PPDS Docs Bot) installed on both `ppds` and `ppds-docs` — short-lived installation tokens for cross-repo PR

Note on Constitution A1/A2: generators are tooling, not Application Services. They contain no business logic, never connect to Dataverse, and are out of the service-pattern's scope by construction.

---

## Specification

### Core Requirements

The five-library reference input contract includes Query. The historical
four-library annotation/baseline rollout below is a separate authoring policy;
this coverage change does not expand or claim completion of that rollout.

1. **Curated public-API annotation.** Every public type and member in PPDS.Dataverse, PPDS.Migration, PPDS.Auth, and PPDS.Plugins must have an XML documentation comment; by convention that is a `/// <summary>`, which the reference generators use as the description. `[EditorBrowsable(Never)]` hides a type or member from IntelliSense and from customer pages but does not replace the comment. Generated code under `Generated/` is exempt. Enforced at build time by the compiler's CS1591, which `.editorconfig` makes an error in these four libraries; CS1591 checks only that a doc comment exists (`<remarks>` or `<inheritdoc/>` alone satisfies it), so the `<summary>` convention is a review concern. The rule applies to everything in the baseline (Phase 0) and to every future addition (drift check).
2. **Public-surface baseline.** Each of the four libraries has committed `PublicAPI.Shipped.txt` and `PublicAPI.Unshipped.txt` files. Any change to the public surface requires a corresponding baseline update or the build fails.
3. **CLI command annotation.** Every `System.CommandLine.Command`, `Option<T>`, and `Argument<T>` creation site in the CLI factory code must supply a non-empty Description — for `Command`, via the 2-arg constructor `Command(name, description)` or via an object initializer `Description = "..."`; for `Option<T>` / `Argument<T>`, only via object initializer since their constructors take only name/aliases. Enforced at build time by PPDS015.
4. **MCP tool annotation.** Every method annotated `[McpServerTool]` must supply `Name` and `Description`. Enforced at build time.
5. **Extension contribution annotation.** Each `contributes.commands` entry in `src/PPDS.Extension/package.json` must supply nonempty `command`, `title` and `category` strings. The extension's `npm run lint` checks the manifest before ESLint, including in the CI extension build.
6. **Reference generation.** Four generators emit markdown into a well-defined output tree matching the ppds-docs layout under `docs/reference/`.
7. **Code-sample smoke test.** A CI job compiles every fenced `csharp` code block in ppds-docs against current product assemblies. A failure fails the ppds-docs PR and fails this repo's release pipeline.
8. **Cross-repo release PR.** On each `v*` tag in this repo, a GitHub Actions workflow runs all four generators, commits the output to a branch in ppds-docs, and opens a pull request. Authentication uses a GitHub App installation token. No auto-merge; human approval gates the merge.
9. **MDX-safe output.** Generated markdown must parse under Docusaurus strict MDX. Normative escape rule applied uniformly across all four generators:
   - **Every type reference in body text renders as inline code** (single-backtick), produced via `MdxEscape.InlineCode`. Inline code blocks are parsed verbatim by MDX, so `` `Task<T>` `` is safe.
   - **Only free-form prose from XML-doc `<summary>` bodies** goes through `MdxEscape.Prose`, which HTML-entity-encodes `<` and `>` outside code fences.
   - No generator emits a bare angle-bracket type reference anywhere in body text. No exceptions; no surface-specific deviations.
10. **Terminology.** Generated output uses "PPDS libraries" for the five library packages collectively, never "SDK" (which the codebase reserves for Microsoft's Dataverse SDK). Enforced by a generator unit test that scans generated markdown for the regex `\bSDK\b` in any heading or prose; occurrences must appear only in code fences or quoted Microsoft docs references.

### Primary Flows

**Developer adds a public type to PPDS.Dataverse:**

1. Developer writes `public class NewThing { public void Do() {} }` with no XML docs
2. Developer runs `dotnet build`
3. CS1591 fires: `error CS1591: Missing XML comment for publicly visible type or member 'NewThing'`
4. RS0016 fires (PublicApiAnalyzers): `error RS0016: NewThing not declared in PublicAPI.Unshipped.txt`
5. Developer adds `/// <summary>` comment explaining purpose and adds line to `PublicAPI.Unshipped.txt`
6. Build passes; `Do()` member without summary still fails CS1591 — developer adds summary
7. PR diff shows the Unshipped.txt addition — reviewer sees exactly what public surface is growing

**Release tag ships docs:**

1. Maintainer tags `v1.1.0`
2. `docs-release.yml` fires on tag push
3. The existing workflow builds CLI and MCP at net10.0 into one assembly directory. This is not the complete thirteen-framework library route.
4. Workflow runs `cli-reflect`, ordinary single-directory `libs-reflect`, `mcp-reflect` and `ext-reflect` sequentially. A complete stable library handoff separately uses the reviewed opt-in coverage manifest described below; this change does not activate that route in the workflow.
5. Workflow obtains GitHub App installation token
6. **Ppds-docs PR:** Clones `ppds-docs main`; writes generated output under `docs/reference/`; commits on branch `release/v1.1.0-ref-{run_id}` (run-id suffix makes each branch unique, avoiding stale-branch collisions); opens PR: `chore(reference): regenerate for v1.1.0`. PR body includes surface-change summary from `PublicAPI.Shipped.txt` diff (added/removed/changed counts + first 20 entries of each).
7. **Baseline rollover PR:** In this repo, workflow creates a second branch `release/v1.1.0-baseline-rollover`, moves all entries from each library's `PublicAPI.Unshipped.txt` into its `PublicAPI.Shipped.txt` (sorted, deduplicated), clears Unshipped to empty, opens PR: `chore(release): v1.1.0 baseline rollover`.
8. Human reviews both PRs and merges.

**Rollover race safety:** If a new `v*` tag fires before the previous rollover PR merges, the new rollover PR will contain the accumulated Unshipped entries from both releases. This is correct (the contract is "Unshipped is empty after rollover PR merges," not "after tag fires"). The release workflow detects and fails if the current `main` of this repo has an open rollover PR from a prior tag — the maintainer must merge or close it before proceeding.

**Release workflow dry-run mode:**

Triggered by `workflow_dispatch` with input `dry_run=true`. Runs steps 3-4 normally, but instead of opening PRs:

- Prints the generated file tree to the job log (relative paths, byte counts)
- Prints the PR body that would be sent (surface-change summary)
- Prints the baseline rollover diff that would be applied
- Uploads the generated output as a workflow artifact so a human can inspect before the real run

Dry-run does not require the GitHub App token (no cross-repo writes). Used for CI-side validation and by `AC-19`.

**Docs guide PR modifies a code sample:**

1. Contributor edits `ppds-docs/docs/guides/authentication.md`, changes a fenced `csharp` block
2. Contributor opens PR in ppds-docs
3. `ppds-docs`'s workflow calls this repo's `docs-smoke.yml` via `workflow_call` (pinned to `main`)
4. `smoke` tool checks out this repo, builds libraries + CLI assemblies, extracts every `csharp` block from the docs PR branch, writes each to a temporary `.csproj`, runs `dotnet build`
5. Any compile failure fails the check with a pointer to the offending file and line
6. Contributor fixes the sample or the product; re-push re-runs the smoke

### Surface-Specific Behavior

#### CLI Surface (`cli-reflect`)

- Input: `PPDS.Cli.dll` (built in Release) loaded in a real `AssemblyLoadContext` (not `MetadataLoadContext`); each `public static Command Create()` method on a public `*CommandGroup` type is invoked and the returned `System.CommandLine.Command` is walked for metadata
- Output: `docs/reference/cli/{group}/{command}.md` + `docs/reference/cli/{group}/_index.md`
- Group name: the root `Command.Name` returned by the `Create()` factory. Per-group markdown files cover the group's direct subcommands; nested subgroups are out of scope for v1 (no consumer uses them in current CLI source)
- Per-command fields emitted: name, description, arguments (name, description, required — inferred from absence of `DefaultValueFactory`), options (long name from `Command.Name`, short name from the first dash-prefixed alias, type display from `Option<T>` generic argument, default from `DefaultValue` property where set)
- Filter: subcommands with `Command.Hidden = true` (System.CommandLine's built-in hide flag) are skipped; factory types or methods annotated `[EditorBrowsable(Never)]` are skipped at the group level
- MDX escaping: applies Core Requirement 9 — type references render as inline code; prose from descriptions passes through `MdxEscape.Prose`
- Trust boundary: the generator invokes product factory code; all CLI factories must be side-effect-free (construct Commands and return — no DI registration, no I/O). PPDS CLI factories adhere to this by construction

#### Libraries Surface (`libs-reflect`)

- Ordinary input: built `PPDS.{Auth,Dataverse,Migration,Plugins,Query}.dll` files and adjacent `.xml` docs in one `--assemblies` directory. Query is included by default. This mode does not establish coverage of every package TFM.
- Reflection: `System.Reflection.MetadataLoadContext` reads assembly metadata without executing product constructors or service code. XML documentation is parsed separately; this is not a Roslyn source walker.
- Ordinary output: `docs/reference/libraries/{package}/{namespace}/{type}.md` and a per-package `_index.md`.
- Coverage: every exported type is inventoried in manifest mode, including hidden types. Customer pages omit `[EditorBrowsable(Never)]` types and members, accessor methods, and compiler-generated/record-synthesized members. This is not a claim of complete CLR signature compatibility.
- Missing summaries: retain customer-facing types and members with an explicit unavailable-summary note and a diagnostic. Do not invent documentation or silently drop a public type because annotation is missing. This fallback does not relax the CS1591 authoring policy.
- Per-type fields: summary or fallback, namespace, assembly, kind, base type, implemented interfaces, and included public members with summaries or fallback notes and signatures.
- Cross-references: package indexes link type pages; external type references render as inline code. MDX escaping follows Core Requirement 9.
- XML docs: support summary, parameter and return text plus supported inline XML elements. Resolved `inheritdoc` uses the available inheritance documentation; an unresolved target remains an explicit inherited-from pointer and diagnostic. Cross-type hyperlinks and a complete C# source-signature reconstruction are not promised.

**Opt-in complete library coverage:**

Invoke `libs-reflect --coverage-manifest <json> --output <new-directory>` without
`--assemblies` or `--packages`. The schema-1 manifest must contain exactly thirteen
pairs: Auth, Dataverse, Migration and Query at net8.0, net9.0 and net10.0, plus
Plugins at net462. Each entry binds a package, TFM, relative DLL path, actual DLL
SHA-256 and adjacent XML-doc SHA-256. See
[`library-coverage-manifest.example.json`](../scripts/docs-gen/library-coverage-manifest.example.json)
for the shape; placeholder hashes are rejected.

Validate every input before reflection, then validate reflected assembly names,
target frameworks and exported-type/page inventories before writing output.
Reject missing/duplicate/unexpected pairs, hash or identity mismatches, escaping
paths, reparse links on manifest/input/output paths or their existing ancestors,
existing output directories and generated-path collisions. Cancellation before
reflection or output prevents that stage. Recheck the output ancestor chain
before creating it. These path checks do not establish filesystem isolation
against a concurrent external writer.

Retain per-framework pages under `by-framework/<tfm>/`. Canonical package/type
paths preserve identical content with a framework-availability note; differing
content links every retained framework variant, including nested and escaped
filenames. Never let a later TFM silently overwrite a different earlier page.
Every emitted Markdown page retains the standard generator banner.

`coverage-evidence.json` records manifest/input hashes, reflected identities,
per-framework exported-type inventories, diagnostics and output file hashes.
Its claim is source-reflection coverage of the supplied bytes. Public package
authenticity, source provenance, resolver closure, actual runtime captures and
stable publication are separate evidence. Synthetic matrix tests prove runner
behavior, not actual generation of all thirteen released product inputs.

The default release workflow remains unchanged and does not invoke this opt-in
route automatically. The integration owner must compose its output with authored
Docs changes, review removed/renamed generated paths, preserve candidate history,
and adopt actual coverage/stable-provenance receipts separately under Docs
`validation/`. The writing helper overlays reference files; it does not establish
stale-page removal or update provenance automatically. A write failure may leave
partial staging output with no completed receipt; there is no automatic cleanup
or resume, and publication remains a separately reviewed operation.

#### MCP Surface (`mcp-reflect`)

- Input: `PPDS.Mcp.dll` + reflection over `[McpServerTool]`-attributed methods
- Output: `docs/reference/mcp/tools/{tool-name}.md` + `docs/reference/mcp/_index.md`
- Per-tool fields: tool name, description, input schema (parameters, types, required flags, descriptions from `[Description]` attributes on parameters), output schema (if declared)
- Example invocation: emitted only when the tool's class or method carries a `[McpToolExample]` attribute (new attribute introduced in this spec, ~20 LOC addition to PPDS.Mcp). If absent, the example section is omitted — not placeholder-filled
- Index: categorized list grouping tools by domain (auth, environment, query, plugin-traces, etc.) based on their namespace
- MDX escaping: applies Core Requirement 9

#### Extension Surface (`ext-reflect`)

- Input: `src/PPDS.Extension/package.json`
- Output: `docs/reference/extension/commands.md` (single file — flat command table)
- Columns: command ID, title, category, default keybinding (if any), palette visibility (`when` clause summary)
- Also emits: `docs/reference/extension/configuration.md` (contribution `configuration` section) and `docs/reference/extension/views.md` (views and view containers)

### Constraints

- All generators emit reproducible output: same source → byte-identical markdown, so release PRs have clean diffs
- No generator depends on network or Dataverse credentials — everything reflects over local source and compiled assemblies
- Generated files are never hand-edited in ppds-docs; they carry a top-of-file banner: `<!-- Auto-generated by scripts/docs-gen/{tool} — edits will be overwritten on next release. -->`
- Generator C# tools may reference PPDS library assemblies but must not instantiate services requiring Dataverse connections

(The ~300 LOC per-generator target is a design heuristic, not an enforced constraint — see Design Decisions.)

### Validation Rules

| Field | Rule | Error |
|-------|------|-------|
| `PublicAPI.Shipped.txt` | Must be UTF-8, LF line endings, sorted ascending | RS0019 |
| `PublicAPI.Unshipped.txt` | Same as Shipped. May accumulate entries on main; must be empty only after the release-rollover PR merges | RS0024 |
| Generated markdown banner | First line matches `<!-- Auto-generated by scripts/docs-gen/` | Smoke: regeneration drift detected |
| Cross-repo PR title | Must start with `chore(reference):` | Release workflow rejects |

---

## Acceptance Criteria

Test projects follow the convention `tests/PPDS.DocsGen.{Surface}.Tests/` for generators and smoke, `tests/PPDS.Analyzers.Tests/` for analyzer rules (existing project), and `tests/PPDS.DocsGen.Workflow.Tests/` for workflow orchestration logic (e.g., rollover diff assembly, app-token helper).

| ID | Criterion | Test | Status |
|----|-----------|------|--------|
| AC-01 | The four library projects are configured so that a public type or member without an XML doc comment fails the build: CS1591 is `error` for their sources and no project file suppresses or overrides it. The tests check the configuration files only; the proof that the build fails is a library build with a summary removed (done for all four on 2026-11-19 when the mechanism was introduced) | `tests/ci/test_xml_doc_enforcement.py::test_cs1591_is_an_error_in_each_library`, `test_no_later_section_lowers_cs1591_for_library_sources`, `test_library_projects_generate_docs_without_overriding_the_severity` | ✅ |
| AC-02 | Retired 2026-11-19: merged into AC-01, since CS1591 reports undocumented members and types alike | — | — |
| AC-03 | Retired 2026-11-19: CS1591 has no `[EditorBrowsable(Never)]` exemption, so hidden public API also needs a summary (Core Requirement 1) | — | — |
| AC-04 | A fully documented library builds without CS1591 errors | No dedicated test; the CI .NET build (`build.yml`, `dotnet build` of the solution) builds the four libraries with CS1591 as an error on every PR that touches C#, project files or `.editorconfig` | ❌ |
| AC-05 | Retired 2026-11-19: CS1591 has no `[GeneratedCode]` exemption; generated code is exempted by path instead (AC-06) | — | — |
| AC-06 | Files under a `Generated/` folder are exempt: `.editorconfig` sets CS1591 to `none` for `**/Generated/**.cs` in a section after the library section | `tests/ci/test_xml_doc_enforcement.py::test_generated_code_stays_exempt_after_the_library_section` | ✅ |
| AC-07 | PublicApiAnalyzers (RS0016) fails build when a new public type is not listed in `PublicAPI.Unshipped.txt` in each of the four library projects (Dataverse, Migration, Auth, Plugins) | `PPDS.DocsGen.Workflow.Tests/PublicApiBaselineTests.FailsOnUnbaselinedAddition` (parametrized over all four libs) | 🔲 |
| AC-08 | PPDS015 fails build for a `new System.CommandLine.Command(name)` creation expression (single-arg ctor, no description) with no object-initializer `Description = "..."` assignment | `PPDS.Analyzers.Tests/CliCommandNeedsDescriptionAnalyzerTests.PPDS015_FlagsCommandWithoutDescription` | 🔲 |
| AC-09 | PPDS015 allows a `Command` constructed with its 2-arg `Command(name, description)` ctor where the description is a non-empty string; also allows any Command-family ctor (e.g. `RootCommand(description)`) that passes a non-empty string to a parameter named `description` | `PPDS.Analyzers.Tests/CliCommandNeedsDescriptionAnalyzerTests.PPDS015_AllowsCommandWithCtorDescription` + `.PPDS015_AllowsRootCommandWithSingleDescriptionArgument` | 🔲 |
| AC-10 | PPDS015 allows `Command`, `Option<T>`, and `Argument<T>` creation expressions that set `Description = "..."` via an object initializer with a non-empty string | `PPDS.Analyzers.Tests/CliCommandNeedsDescriptionAnalyzerTests.PPDS015_AllowsCommandWithInitializerDescription` + `.PPDS015_AllowsOptionWithInitializerDescription` + `.PPDS015_AllowsArgumentWithInitializerDescription` | 🔲 |
| AC-11 | PPDS016 fails build for a method `[McpServerTool]` with no `Name` argument | `PPDS.Analyzers.Tests/McpToolNeedsMetadataAnalyzerTests.FlagsMissingName` | 🔲 |
| AC-12 | PPDS016 fails build for a method `[McpServerTool]` with no `Description` argument | `PPDS.Analyzers.Tests/McpToolNeedsMetadataAnalyzerTests.FlagsMissingDescription` | 🔲 |
| AC-13 | `lint-extension-contributions.js` exits non-zero when a `contributes.commands` entry lacks `title` | `PPDS.DocsGen.Extension.Tests/LintExtensionContributionsTests.FailsOnMissingTitle` | 🔲 |
| AC-14 | `lint-extension-contributions.js` exits non-zero when a `contributes.commands` entry lacks `category` | `PPDS.DocsGen.Extension.Tests/LintExtensionContributionsTests.FailsOnMissingCategory` | 🔲 |
| AC-15 | `cli-reflect` emits one markdown file per System.CommandLine leaf command plus per-group `_index.md`, with members ordered alphabetically within each kind (commands alphabetical within a group; arguments in declaration order; options alphabetical by long name), matching a golden-file fixture byte-for-byte under the .NET SDK pinned in `global.json` | `PPDS.DocsGen.Cli.Tests/CliReflectTests.EmitsExpectedMarkdownForFixtureCommandTree` | 🔲 |
| AC-16 | `libs-reflect` emits customer-facing public types even when summaries are unavailable, with explicit fallback notes for undocumented types/members; excludes `[EditorBrowsable(Never)]` types from pages and preserves alphabetical ordering and golden output. | `PPDS.DocsGen.Libs.Tests/LibsReflectTests.EmitsCustomerFacingTypesIncludingUndocumentedFallbacks`; `EmitsDiagnosticForUndocumentedType`; `SkipsEditorBrowsableNeverSilently` | ✅ |
| AC-17 | `mcp-reflect` emits one markdown file per `[McpServerTool]` method with name, description, input schema; tools ordered alphabetically within category; matches a golden-file fixture byte-for-byte under the .NET SDK pinned in `global.json` | `PPDS.DocsGen.Mcp.Tests/McpReflectTests.EmitsExpectedMarkdownForFixtureToolSet` | 🔲 |
| AC-18 | `ext-reflect` emits `commands.md` from a fixture `package.json` with one row per `contributes.commands` entry, ordered alphabetically by command ID, matching a golden-file fixture byte-for-byte | `PPDS.DocsGen.Extension.Tests/ExtReflectTests.EmitsExpectedCommandsTable` | 🔲 |
| AC-19 | All four generators are deterministic: running each twice on the same input produces byte-identical output, under the .NET SDK pinned in `global.json` | `PPDS.DocsGen.*.Tests/*.DeterministicOutputAcrossRuns` (one per generator) | 🔲 |
| AC-20 | `smoke` compiles a fenced `csharp` block extracted from a guide against current product assemblies and reports success | `PPDS.DocsGen.Smoke.Tests/SmokeTests.CompilesValidFencedBlock` | 🔲 |
| AC-21 | `smoke` fails with file-and-line diagnostics when a fenced block references a nonexistent type | `PPDS.DocsGen.Smoke.Tests/SmokeTests.ReportsCompileErrorWithLocation` | 🔲 |
| AC-22 | `smoke` honors `// ignore-smoke` marker on the opening fence line and excludes that block from compilation | `PPDS.DocsGen.Smoke.Tests/SmokeTests.HonorsIgnoreMarker` | 🔲 |
| AC-23 | Generated markdown parses under Docusaurus strict MDX for fixture inputs covering (a) simple generics (`Task<T>`, `List<int>`, `Dictionary<K, V>`), (b) deeply-nested generics (`List<Dictionary<string, Task<T>>>`), and (c) a `<see cref="..."/>` inside prose whose target is a generic type, rendered as inline code within a surrounding sentence — all four generators' outputs tested | `PPDS.DocsGen.Workflow.Tests/MdxParseTests.StrictMdxAcceptsGeneratedReference` | 🔲 |
| AC-24 | Generated output does not contain the bare word "SDK" in prose or headings outside of quoted Microsoft references or code fences (enforces Core Requirement 10) | `PPDS.DocsGen.Workflow.Tests/TerminologyTests.NoSdkInProse` | 🔲 |
| AC-25 | `docs-release.yml` in dry-run mode (workflow_dispatch with `dry_run=true`) produces the expected file tree, a PR body summary, and a baseline rollover diff — all visible as workflow artifacts, without opening any PR | `PPDS.DocsGen.Workflow.Tests/DocsReleaseWorkflowTests.DryRunProducesExpectedArtifacts` | 🔲 |
| AC-26 | `docs-release.yml` rollover logic moves all entries from each library's `PublicAPI.Unshipped.txt` into `PublicAPI.Shipped.txt` (sorted, deduplicated) and clears Unshipped to empty | `PPDS.DocsGen.Workflow.Tests/DocsReleaseWorkflowTests.RolloverMovesUnshippedEntries` | 🔲 |
| AC-27 | `docs-release.yml` checks every page of open PRs and aborts when a prior baseline rollover PR exists, listing the matching PRs. GitHub/API failures or malformed responses also abort; only a successful complete query without matching PRs permits continuation. | `PPDS.DocsGen.Workflow.Tests/DocsReleaseWorkflowTests.AbortsOnOpenPriorRolloverPr`; `tests/ci/test_rollover_guard.py::test_blocks_rollover_beyond_first_hundred`, `test_allows_only_after_all_pages_are_checked`, `test_empty_success_is_clean`, `test_api_failures_fail_closed`, `test_late_page_failure_fails_closed`, `test_invalid_api_responses_fail_closed`, `test_malformed_later_page_fails_closed`, `test_non_200_success_status_fails_closed` | ✅ |
| AC-28 | After Phase 0 completes, `dotnet build` of each of the four library projects produces zero errors with CS1591 as an error (all four, via `.editorconfig`) and RS0016/RS0017 as errors (via `WarningsAsErrors` in each library that references PublicApiAnalyzers; today only PPDS.Auth) | No automated test yet; checked by building each library (the CS1591 part was clean for all four on 2026-11-19, see Phase 0 Rollout Status) | 🔲 |
| AC-29 | `Microsoft.CodeAnalysis.PublicApiAnalyzers` returns zero RS0016/RS0017 diagnostics against the committed source of each of the four library projects — gated by Phase 0 completion across all four libs (Phase 0 is currently pilot-only: PPDS.Auth has baselines; PPDS.Dataverse / PPDS.Migration / PPDS.Plugins baselines are pending). AC tracked at 🔲 until all four libs reach zero-diagnostic state. | No automated test yet | 🔲 |
| AC-30 | `docs-smoke.yml` runs as `workflow_call` from a caller repository, accepts the caller's docs path as input, and fails the check with stdout pointing at the offending block when compilation fails | `PPDS.DocsGen.Workflow.Tests/DocsSmokeWorkflowTests.FailsOnBadBlockViaWorkflowCall` | 🔲 |
| AC-31 | The CLI reflector exits nonzero without writing output when the input cannot load, a command factory fails, or no command pages are generated; valid inputs still emit reference pages successfully. | `PPDS.DocsGen.Cli.Tests/CliReflectProcessTests` | ✅ |
| AC-32 | Release reference generation selects a runtime compatible with the workflow's net10.0 input assemblies, even when .NET 8 is also installed. | `tests/ci/test_docs_release_workflow.py::test_reflectors_use_runtime_compatible_with_net10_input` | ✅ |
| AC-33 | MCP input reference omits server-injected `CancellationToken` and `IProgress<ProgressNotificationValue>` parameters while retaining real user inputs and deterministic golden output. | `PPDS.DocsGen.Mcp.Tests/McpReflectTests.ExcludesServerInjectedParameters`; `EmitsExpectedMarkdownForFixtureToolSet` | ✅ |
| AC-34 | Complete manifest mode accepts all thirteen required package/framework pairs, including Query, and refuses missing or duplicate pairs before reflection. | `PPDS.DocsGen.Libs.Tests/LibraryCoverageTests.CompleteCoverageAndFailureBoundaries` | ✅ |
| AC-35 | Manifest mode verifies every DLL/XML hash before reflection and rejects reflected assembly-name/TFM mismatches before output; a late invalid input cannot leave partial generated output. | `PPDS.DocsGen.Libs.Tests/LibraryCoverageTests.CompleteCoverageAndFailureBoundaries` | ✅ |
| AC-36 | Manifest mode refuses existing output, escaping input paths and reparse-linked manifest files/roots/output ancestors; missing output components under unlinked ancestors are allowed. Cancellation before reflection produces no output. | `PPDS.DocsGen.Libs.Tests/LibraryCoverageTests.CompleteCoverageAndFailureBoundaries` (ancestor-link cases use simulated attributes) | ✅ |
| AC-37 | Differing framework pages are retained separately and canonical links resolve to every variant, including nested generic-name filenames requiring URI escaping. | `PPDS.DocsGen.Libs.Tests/LibraryCoverageTests.CompleteCoverageAndFailureBoundaries` | ✅ |
| AC-38 | Coverage inventory includes hidden exported types without customer pages, includes every visible fixture type with a page and explicit missing-summary fallback, and refuses a missing visible page. | `PPDS.DocsGen.Libs.Tests/LibraryCoverageTests.CompleteCoverageAndFailureBoundaries`; `PPDS.DocsGen.Libs.Tests/LibsReflectTests.EmitsDiagnosticForUndocumentedType` | ✅ |
| AC-39 | A completed coverage receipt identifies source reflection, records all thirteen supplied pairs and hashes every emitted file consistently with its actual bytes. | `PPDS.DocsGen.Libs.Tests/LibraryCoverageTests.CompleteCoverageAndFailureBoundaries` | ✅ |
| AC-40 | Every coverage Markdown page retains the standard generator banner as its first line, including canonical common-content pages; a generated input without the required banner is refused before output. | `PPDS.DocsGen.Libs.Tests/LibraryCoverageTests.CompleteCoverageAndFailureBoundaries` | ✅ |
| AC-41 | Nested public types retain their complete declaring-type chain and generic arity in page filenames; shared leaf names produce distinct inventory pages and URI-safe index links, while unresolved path collisions still refuse output. | `PPDS.DocsGen.Libs.Tests/LibsReflectTests.NestedTypesWithSharedLeafNames_KeepDistinctPagesAndResolvableLinks` | ✅ |
| AC-42 | Inherited documentation for overloaded indexers matches the index-parameter signature; an unmatched or ambiguous ancestor remains unresolved instead of borrowing another overload's summary. | `PPDS.DocsGen.Libs.Tests/XmlDocIndexInheritdocTests.ResolvesOverloadedIndexerByParameterSignature`; `UnmatchedIndexerDoesNotInheritAnotherOverloadsSummary` | ✅ |

Status key: ✅ covered by passing test · ⚠️ test exists but failing · ❌ no test yet · 🔲 not yet implemented

AC-16 and AC-34 through AC-42 are backed by passing library-generator fixture
tests. The thirteen-input runner matrix uses synthetic bytes with injected
metadata; actual reflection assertions use a compiled test fixture. These passing
source-contract tests do not qualify thirteen real product TFMs, released package
authenticity, complete resolver closure, final Docs composition or publication.
The full-checkout generator run on 2026-11-12 passed all 19 tests, including the 26-check coverage fixture, banner regressions, nested declaration paths/summaries and overloaded-indexer inheritance. The broader domain stays Draft; unrelated historical AC statuses are not promoted.

### Edge Cases

| Scenario | Input | Expected Output |
|----------|-------|-----------------|
| Public type inherits from a documented base | `class B : A { }` with no summary on B | CS1591 fires — inheritance doesn't cascade summaries |
| Generic type parameter | `Task<T>` referenced in prose | MDX parses without error; HTML-entity escaping in prose, inline-code in fenced blocks |
| `[EditorBrowsable(Never)]` on a member | Member hidden, type documented | Type appears in reference; hidden member absent |
| Fenced block using internal-only API | Guide references `internal class Helper` | Smoke test compile fails with CS0122 (inaccessible) — legitimate failure |
| Fenced block with `// ignore-smoke` comment on opening fence | ` ```csharp // ignore-smoke ` as opening fence | Smoke test skips this block; generator emits metadata noting skipped count (AC-22) |
| Library with no documented public types | Public types lack summaries | Emit customer-facing pages with explicit unavailable-summary notes. Hidden types stay out of pages. Ordinary reflection may produce an empty index if no visible types exist; complete manifest mode still requires a nonempty exported-type inventory. |
| Command Description assigned on a separate statement after `new Command(name)` | `var c = new Command("foo"); c.Description = "...";` | PPDS015 inspects the creation expression only; separate-statement assignment is not tracked. The PPDS CLI convention is to pass Description in the 2-arg ctor or object initializer, and no current factory uses the separate-statement pattern. |
| Positional record parameter without a `<param>` tag | `public sealed record R(string Name);` with only a `<summary>` | Not mechanically checked: CS1591 does not report positional record parameters. Document each with a `<param>` tag on the record; reviewers enforce it |
| PR moves Unshipped entries to Shipped without tagging | Developer manually edits Shipped in a non-release PR | Not mechanically prevented — treated as a code-review concern. The release workflow is the conventional mover; manual moves are discouraged but legal. |

---

## Core Types

### IReferenceGenerator

Shared contract across the three C#-based generators (`cli-reflect`, `libs-reflect`, `mcp-reflect`). The Node-based `ext-reflect` does not implement this interface — its input is JSON rather than a .NET assembly — but follows the same input/output shape conceptually.

```csharp
public interface IReferenceGenerator
{
    Task<GenerationResult> GenerateAsync(GenerationInput input, CancellationToken ct);
}

public record GenerationInput(string SourceAssemblyPath, string OutputRoot);
public record GenerationResult(IReadOnlyList<GeneratedFile> Files, IReadOnlyList<string> Diagnostics);
public record GeneratedFile(string RelativePath, string Contents);
```

### MdxEscape

Shared utility used by all generators to produce MDX-safe markdown.

```csharp
public static class MdxEscape
{
    public static string Prose(string raw);     // < → &lt;, > → &gt; outside code fences / inline-code spans
    public static string InlineCode(string raw); // adaptive delimiter: (maxBacktickRun+1) backticks;
                                                 // pads leading/trailing space if content starts/ends
                                                 // with a backtick so CommonMark parses correctly
}
```

### Usage Pattern

```csharp
var generator = new CliReferenceGenerator();
var input = new GenerationInput("artifacts/PPDS.Cli.dll", "out/reference/cli");
var result = await generator.GenerateAsync(input, ct);
foreach (var file in result.Files) File.WriteAllText(Path.Combine(input.OutputRoot, file.RelativePath), file.Contents);
```

---

## Error Handling

### Error Types

| Diagnostic | Condition | Recovery |
|------------|-----------|----------|
| CS1591 | Public type/member missing XML documentation | Add `/// <summary>`, or make the type or member `internal` |
| RS0016 | New public API not in Unshipped.txt | Add entry to `PublicAPI.Unshipped.txt` |
| RS0017 | Public API signature changed without baseline update | Update Shipped/Unshipped accordingly |
| PPDS015 | CLI command missing Description | Set `Description` via attribute, initializer, or ctor |
| PPDS016 | MCP tool missing Name or Description | Add to `[McpServerTool(Name = "...", Description = "...")]` |
| Library summary unavailable | Customer-facing type/member has no usable XML summary | Emit an explicit unavailable-summary note and diagnostic; fix authoring separately |
| Library coverage input/identity/path failure | Complete manifest contract cannot be established | Exit nonzero before generated output; correct the supplied inputs or choose a fresh output path without weakening the contract |
| Smoke compile failure | Fenced block doesn't compile | Fix the sample or the product surface it references |
| Release: app-token acquisition failure | GitHub App installation revoked or network error | Retry; rotate the app installation if persistent |
| Release: cross-repo push failure | Unique branch name collision (extremely rare — run_id suffix) | Re-run; if recurring, check for workflow retries spawning same run_id |
| Release: open prior rollover PR on main | Previous release's rollover PR not yet merged | Merge or close the open rollover PR, then re-run the release workflow (AC-27) |
| Release: rollover query cannot complete | API error, later-page failure, or malformed response | Abort with a diagnostic; never report an unverified result as no open rollover PRs (AC-27) |
| MDX parse failure in generated output | Generator emitted unescaped angle-bracket type reference in prose | Fix the generator — regression of AC-23; the MDX test fixture should reproduce |

### Recovery Strategies

- **Build or lint failure.** Correct the reported violation and rerun the affected checks. CI requires the selected build jobs to pass.
- **Release workflow failure:** PR is not created; maintainer re-runs the workflow manually after fixing the underlying issue. No partial output is pushed to ppds-docs.
- **Smoke test failure:** PR in ppds-docs cannot merge; contributor fixes the sample. If the product changed in a breaking way, a paired PR in this repo fixes both simultaneously.

### Edge Cases

| Scenario | Expected Behavior |
|----------|-------------------|
| Empty `PublicAPI.Unshipped.txt` on main between releases | Expected state; release workflow empties it after moving entries to Shipped |
| Generator called with missing source assembly | Exit code 2 with clear message: `error: {assembly} not found — run 'dotnet build' first` |
| Reflection encounters a type loaded from a referenced assembly | Skip; generator only documents types in its target assembly |
| Docs site builds with `strict` disabled temporarily | Smoke test still enforces strict; this is a build-time-only concern |

---

## Design Decisions

### Why Curated Public Surface (Option D) over Blanket Annotation?

**Context:** The four libraries have 0% XML-doc coverage across ~200 public types. Blanket annotation would take 33-200 hours of writing and produce a mix of deep and rote summaries. Consumers of these packages import a narrow customer-facing API, not the entire public surface.

**Decision:** Identify the customer-facing public surface (interfaces, main services, attributes, credential providers — ~30-60 types) and annotate those thoroughly. Mark non-customer-facing public types `[EditorBrowsable(Never)]` (or make them `internal` where safe). Annotation remains the authoring policy. Reflection still includes undocumented customer-facing types and members with explicit unavailable-summary notes, so a documentation gap does not silently remove an API from reference pages.

**Alternatives considered:**

- **Blanket annotation (Option A):** Rejected — 33-200 hours, many low-value summaries, defeats the goal of "useful" docs
- **Defer libraries entirely (Option B):** Rejected — libraries are arguably the hardest surface to navigate without docs; ducking the problem compounds debt
- **Lightweight surface listing (Option C):** Rejected — publishes an actively worse product (type names without meaning) and creates sunk cost that never gets replaced

**Consequences:**

- Positive: consumers get genuinely useful docs for the API they actually call; IntelliSense also improves
- Positive: analyzer enforcement keeps the curated surface true forever
- Negative: requires an upfront triage pass per library to separate customer-facing from implementation detail
- Negative: `[EditorBrowsable(Never)]` is not the same as `internal` — those types remain callable by advanced consumers who know they exist. Acceptable; they stay out of the "supported surface" but aren't hidden from determined users

### Why PublicApiAnalyzers over Custom Snapshot Tooling?

**Context:** Need to detect public-surface changes and enforce that they're intentional.

**Decision:** Adopt `Microsoft.CodeAnalysis.PublicApiAnalyzers` (`PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt` convention).

**Alternatives considered:**

- **Custom Roslyn snapshot + diff:** Rejected — reinvents the wheel; weaker edge-case handling than a package used by Roslyn, dotnet/runtime, ASP.NET Core, EF Core, Serilog, NodaTime
- **CS1591 "missing XML doc" warning treated as error:** Rejected — forces blanket annotation, incompatible with Option D
- **Honor system + code review:** Rejected — already failed (current state = 0% coverage)

**Consequences:**

- Positive: battle-tested; every addition/removal/signature change detected with well-understood semantics
- Positive: the baseline diff in a PR IS the changelog — reviewers see exactly what surface is growing
- Negative: mass-refactors (rename, move) produce paired remove+add lines in the baseline file; reviewers must eyeball that pairs match
- Negative: one-time baseline-generation step needed for each of the four libraries (auto-generated in minutes via the analyzer's code-fix suggestion)

### Why Metadata Reflection over DocFX + DocFxMarkdownGen?

**Context:** Need to emit markdown reference from library public surface.

**Decision:** Use `System.Reflection.MetadataLoadContext` over built library DLLs and adjacent XML documentation in `scripts/docs-gen/libs-reflect`. This reads metadata without invoking product code. Roslyn remains part of analyzer and smoke-compilation tooling, not this library reflector. The optional coverage runner checks supplied hashes and reflected identities; dependency-resolver closure and package authenticity require separate evidence.

**Alternatives considered:**

- **DocFX + DocFxMarkdownGen:** Rejected — DocFxMarkdownGen is a single-contributor GitHub project with meaningful abandonment risk. DocFX itself produces richer output (inheritance diagrams, cross-links), but those features aren't needed for Phase 1.
- **DocFX native markdown output:** Rejected — experimental and less polished; doesn't integrate cleanly with our output layout.
- **Fork DocFxMarkdownGen into the repo:** Rejected — vendoring a less-active tool for a secondary concern adds surface area we'd have to maintain anyway.

**Consequences:**

- Positive: consistent architecture across all three C# generators — one mental model, one test harness, one contribution pattern
- Positive: we own MDX escaping precisely; no fighting a third-party tool's output
- Positive: no abandonment risk
- Negative: less polished output in Phase 1 (no inheritance diagrams, thinner cross-linking); acceptable trade for Phase 1, can layer on later
- Negative: we have to write type-walking logic ourselves; cost absorbed by sharing infrastructure with the other generators

### Why CI-Only Smoke Test (No Test Project)?

**Context:** Fenced-block compilation is inherently a cross-repo concern — the blocks live in ppds-docs, the product lives here.

**Decision:** Implement as a GitHub Actions workflow (`docs-smoke.yml`) that checks out both repositories and runs a small extraction-and-compile tool. No dedicated test project.

**Alternatives considered:**

- **`tests/PPDS.Docs.Smoke.Tests/` project in this repo:** Rejected — a test project would run in unit-test-time CI but still require the cross-repo checkout; adds ceremony without value
- **Test project in ppds-docs that consumes this repo via NuGet:** Rejected — PR against unreleased product changes couldn't be smoke-tested, because the NuGet package lags

**Consequences:**

- Positive: minimal footprint; no new project scaffolding
- Positive: smoke works on in-flight changes in either repo via `workflow_call`
- Negative: slightly harder to run locally than a test project; mitigation is `scripts/docs-gen/smoke` runnable standalone with a repo path argument

### Why GitHub App over Fine-Grained PAT?

**Context:** Cross-repo PR from ppds → ppds-docs requires credentials.

**Decision:** Install a GitHub App (PPDS Docs Bot) on both repositories; workflow obtains a short-lived installation token per run.

**Alternatives considered:**

- **Fine-grained PAT with 90-day rotation:** Rejected — rotation burden forever; secret lives in Actions secrets with real-world exposure
- **`GITHUB_TOKEN`:** Rejected — default cross-repo permission is read-only; chaining via `repository_dispatch` is brittle

**Consequences:**

- Positive: no secret rotation burden — tokens auto-rotate per run
- Positive: follows the pattern Dependabot, Renovate, Changesets use
- Negative: one-time setup — create app, install on both repos, store app ID + private key as Actions secrets
- Negative: app private key is still a secret that must be rotated if compromised; acceptable because compromise is detectable (audit log) and remediation is re-creating the app

### Why One Spec, Not Multiple?

**Context:** Seven components (four generators + analyzer rules + smoke test + release workflow) could each become its own spec.

**Decision:** Single spec covering the docs-generation domain; surface-specific behavior in surface sections per Constitution SL1 (one spec per domain) and SL3 (surface-specific behavior lives in surface sections within the domain spec).

**Alternatives considered:**

- **One spec per generator:** Rejected — fragments a single domain across files; shared infrastructure (analyzer rules, PublicApiAnalyzers setup, GitHub App, MDX escape utility) would force per-generator specs to duplicate or cross-reference each other, against SL1's intent

**Consequences:**

- Positive: one reviewable document; one file to keep current
- Negative: longer than average spec; acceptable because the components share so much infrastructure that splitting them would duplicate sections

### Why a ~300 LOC Per-Generator Target?

**Context:** Complexity in a generator is debt — every line is something the next contributor has to understand before making a confident change.

**Decision:** Aim for ~300 LOC (hard upper of ~400) per generator, but do not enforce as a constraint.

**Alternatives considered:**

- **No target:** Rejected — generators would accrete edge cases until they become unreviewable
- **Enforce as CI check (line-count assertion):** Rejected — cliff-edge enforcement punishes legitimate complexity; reviewers are better positioned to judge

**Consequences:**

- Positive: keeps generators readable; pushes complex output formatting into shared utilities (MdxEscape, banner helpers)
- Negative: occasional friction when a real-world edge case needs 30 more lines; handled by reviewer judgment

### Why "Libraries" Over "SDK"?

**Context:** The parent session's v1-docs-plan.md used "SDK reference" for PPDS.Dataverse et al. But `NoSdkInPresentationAnalyzer.cs` in this repo treats "SDK" as Microsoft's Dataverse SDK (the thing PPDS wraps). Mixing the term for both creates confusion for users who encounter both in docs.

**Decision:** Use "PPDS libraries" (or just "libraries" when context is clear) for the five library packages collectively. Reserve "SDK" for Microsoft's Dataverse SDK. Docs site path is `docs/reference/libraries/` not `/sdk/`.

**Alternatives considered:**

- **Keep "SDK" for PPDS libraries:** Rejected — conflates with Microsoft's SDK
- **"Packages":** Rejected — matches NuGet terminology but ambiguous in prose

**Consequences:**

- Positive: terminology is unambiguous across product, docs, and conversation
- Negative: requires one-time rename of existing `docs/reference/sdk/` paths in ppds-docs; absorbed into this project when generators start emitting into `libraries/`

---

## Extension Points

### Adding a New Reference Surface

If a future surface needs reference generation (e.g., a new TUI help system, a GraphQL schema):

1. **Create generator:** `scripts/docs-gen/{surface}-reflect/` — implement `IReferenceGenerator`
2. **Emit markdown:** output under `docs/reference/{surface}/` in ppds-docs
3. **Wire into release workflow:** add generator step to `.github/workflows/docs-release.yml`
4. **Add drift-check rule (if needed):** new analyzer in `src/PPDS.Analyzers/Rules/` for any new metadata the generator depends on
5. **Tests:** `tests/PPDS.DocsGen.{Surface}Reflect.Tests/` with fixture inputs

**Example skeleton:**

```csharp
public class TuiReferenceGenerator : IReferenceGenerator
{
    public async Task<GenerationResult> GenerateAsync(GenerationInput input, CancellationToken ct)
    {
        // Walk surface, emit markdown, return result
    }
}
```

---

## Configuration

| Setting | Type | Required | Default | Description |
|---------|------|----------|---------|-------------|
| `PPDS_DOCS_APP_ID` | string | Yes (release workflow only) | — | GitHub App ID for cross-repo PR |
| `PPDS_DOCS_APP_PRIVATE_KEY` | secret | Yes (release workflow only) | — | PEM-encoded private key for the App |
| `PPDS_DOCS_OUTPUT_ROOT` | path | No | `docs/reference/` | Override generator output root (for local dev) |
| `PPDS_DOCS_SMOKE_PPDS_SHA` | string | No | `main` | Git ref of ppds that `smoke` checks out and builds against. Set by `ppds-docs`'s caller workflow via `workflow_call` inputs: PR-triggered smokes pass `main` (latest product surface); release-triggered smokes pass the release tag SHA. |
| `dotnet_diagnostic.CS1591.severity` | string | No | `error` for `src/{PPDS.Dataverse,PPDS.Migration,PPDS.Auth,PPDS.Plugins}/**.cs` and `none` for `**/Generated/**.cs`, both in the root `.editorconfig` | Set in `.editorconfig`, not via `<WarningsAsErrors>CS1591`, because a command-line `/warnaserror:CS1591` overrides the Generated section's `none`; the spec expects the four libs to keep it as error |

PPDS.Auth, the only library that references `Microsoft.CodeAnalysis.PublicApiAnalyzers` today, adds:

```xml
<WarningsAsErrors>$(WarningsAsErrors);RS0016;RS0017</WarningsAsErrors>
```

PPDS.Migration also sets `TreatWarningsAsErrors`. The libraries do not load PPDS.Analyzers, so PPDS015/PPDS016 do not run in them; those rules apply to PPDS.Cli and PPDS.Mcp, which reference the analyzer project and set `TreatWarningsAsErrors`.

The .NET SDK version is pinned in `global.json` at the repository root with `rollForward: latestPatch`. Golden-fixture ACs (AC-15–AC-19) depend on this pin for reproducibility; feature-level SDK bumps (e.g. 10.0.x → 10.1.x) can change reflection member ordering and source-generator output, which would flake the goldens. Update the pin deliberately when intentionally moving to a new feature band.

---

## Operations

### GitHub App (PPDS Docs Bot)

| Property | Value |
|----------|-------|
| Owner | Josh Smith (repo admin) |
| App installed on | `power-platform-developer-suite` and `ppds-docs` |
| Scope | Pull-request write on `ppds-docs` only; nothing else |
| App ID storage | GitHub Actions secret `PPDS_DOCS_APP_ID` in `power-platform-developer-suite` |
| Private key storage | GitHub Actions secret `PPDS_DOCS_APP_PRIVATE_KEY` in `power-platform-developer-suite` |
| Token lifetime | Installation tokens auto-rotate per workflow run (no long-lived secret material leaves the App) |
| Rotation policy | Annual rotation; immediate rotation on any suspicion of compromise |
| Revocation playbook | GitHub App settings page → Generate new private key → update `PPDS_DOCS_APP_PRIVATE_KEY` in Actions secrets → previous key invalidated immediately by GitHub (no workflow downtime because the new key starts being used on the next run) |
| Audit trail | GitHub App installation's audit log + per-PR commit attribution (`ppds-docs-bot[bot]` author) |

### Phase 0 Rollout Status (as of 2026-11-19)

| Library | `PublicAPI.Shipped.txt` committed | CS1591-clean |
|---------|-----------------------------------|---------------|
| PPDS.Auth | ✅ (pilot) | ✅ |
| PPDS.Dataverse | ❌ | ✅ |
| PPDS.Migration | ❌ | ✅ |
| PPDS.Plugins | ❌ | ✅ |

AC-28 and AC-29 stay ungated until all four libraries reach pass state. The phased rollout is tracked outside this spec; completion flips both ACs to ✅ simultaneously.

---

## Related Specs

- [analyzers.md](./analyzers.md) — extended with PPDS015-PPDS016
- [architecture.md](./architecture.md) — generators respect the service-pattern constraint (no business logic in scripts)
- [cli.md](./cli.md) — surface that `cli-reflect` documents
- [mcp.md](./mcp.md) — surface that `mcp-reflect` documents

---

## Changelog

| Date | Change |
|------|--------|
| 2026-12-14 | Run command metadata validation in extension lint independently of local Git hooks. |
| 2026-11-19 | Retire the dormant PPDS014 analyzer (it reported only in the four libraries, which never loaded the analyzers); enforce XML documentation with the compiler's CS1591 as an error in the four libraries via `.editorconfig`, keeping `Generated/` exempt. Rewrite AC-01 and AC-06 against `tests/ci/test_xml_doc_enforcement.py` (configuration checks); reopen AC-04 against the CI build; retire AC-02, AC-03 and AC-05; correct AC-28, AC-29 and the Configuration block to what the project files contain and drop references to a workflow test class that was never written. `[EditorBrowsable(Never)]` no longer substitutes for a summary, and positional record parameters are no longer machine-checked. |
| 2026-11-12 | Align library reflection with MetadataLoadContext and explicit missing-summary fallback; add five-library/thirteen-framework opt-in manifest, inventory and variant contract; update AC-16 to its passing renamed test and add fixture-backed AC-34 through AC-39 and the banner regression contract AC-40. Preserve separate product-capture/publication evidence and historical analyzer rollout scope. |
| 2026-04-18 | Initial spec |
| 2026-04-18 | Retarget PPDS015 + `cli-reflect` from Spectre to System.CommandLine; add Operations section (GitHub App runbook, Phase 0 status table); pin .NET SDK via `global.json` for reproducible goldens; strengthen AC-15–19 (alphabetical member ordering + SDK pin), AC-23 (nested generics + `<see cref>` in prose), AC-29 (RS0016 zero-diagnostic gate); add inheritdoc resolution to `libs-reflect` (in-scope) with explicit non-goals for cross-type hyperlinks, overload disambiguation, and generic-arity round-trip |

---

## Roadmap

- Inheritance diagrams in library reference (requires DocFX or manual tree-walk — Phase 1 skips)
- Auto-generated example code per tool/command (requires `[Example]` attribute pattern — future)
- Versioned docs snapshots (Docusaurus `docs-version`) when a v2 release ships
- TUI screen-by-screen reference generator (deferred until demand emerges)
- Code-fix providers for PPDS015-PPDS016 and CS1591 (auto-insert `/// <summary>` templates) — home at `src/PPDS.Analyzers.CodeFixes/`
