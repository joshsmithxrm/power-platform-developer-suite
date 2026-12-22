# JavaScript Tooling

**Status:** Draft
**Code:** `.nvmrc` | `package.json` | `.github/workflows/` | `src/PPDS.Extension/esbuild.js` | `tests/ci/test_javascript_tooling.py`
**Surfaces:** Development | CI | Extension

## Overview

Defines the repository Node tooling runtime separately from the VS Code extension-host runtime, with blocking compatibility checks and an explicit adoption hold.

## Runtime boundaries

Repository tools use the Node major selected by `.nvmrc`. CI, contributor setup,
and extension packaging share that selection. The prepared Node 26
switch remains unmerged until the maintainer approves the composed migration.
Node 26 reached LTS in release 26.13.0; that prerequisite is satisfied, but it
does not qualify this current-main composition or approve adoption.

VS Code supplies the extension-host runtime. The extension remains compatible
with the declared minimum VS Code 1.116.0, whose Electron 39.8.7 embeds Node
22.22.1. Building with a newer Node version does not raise that minimum. The host
bundle explicitly targets Node 22.22.1; extension API typings remain on Node 22
through the separate typings alignment. Browser bundles retain their own target.

The primary extension build/check job keeps its `extension` name because the
major-dependency merge gate requires that evidence. Full verification runs the extension tests on Node 22. The stable VS Code
E2E lane blocks extension pull requests; Full verification runs both the minimum and stable lanes. Both build with the selected tooling runtime before running
the resulting extension in VS Code's own host.

## Acceptance criteria

| ID | Requirement | Test | Status |
|----|-------------|------|--------|
| AC-01 | Default tooling jobs use `.nvmrc`, and runtime-only configuration changes trigger their validation | `tests/ci/test_javascript_tooling.py::test_tooling_jobs_share_the_declared_runtime` | ✅ |
| AC-02 | The extension bundle targets Node 22.22.1 independently of the tooling version | `src/PPDS.Extension/tools/node-runtime.test.mjs` | ✅ |
| AC-03 | The PR build checks stable VS Code for extension inputs. Full verification tests Node 22 and both supported VS Code lanes. | Full verification | Implemented |
| AC-05 | The extension's declared and resolved top-level Node typings remain on major 22 independently of the tooling runtime | `tests/ci/test_javascript_tooling.py::test_extension_node_typings_preserve_the_host_contract` | ✅ |

Qualification is tied to the candidate head and base recorded in the PR. Before
adoption, the named acceptance tests and applicable hosted lanes must pass on
that composition. Results from an earlier head are retained evidence, not
qualification of a changed integration tree.

## Validation before adoption

Run locked installs, typechecks, lint, production packaging, and extension tests
with the proposed Node runtime.
Confirm the Node 22 compatibility job and both VS Code lanes in CI. A major tooling
version is not evidence that shipped Node APIs or the supported VS Code floor can change.
