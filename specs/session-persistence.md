# Session Persistence

**Status:** Draft
**Last Updated:** 2026-03-23
**Code:** [src/PPDS.Extension/src/panels/](../src/PPDS.Extension/src/panels/)
**Surfaces:** Extension

## Overview

The Environment Variables panel remembers the selected solution between sessions in VS Code.

## Specification

**EnvironmentVariablesPanel** changes:
1. Add `context: vscode.ExtensionContext` parameter to constructor and `show()` factory
2. Restore `solutionFilter` from `context.globalState.get<string | null>('ppds.environmentVariables.solutionFilter', null)` in constructor
3. Save on change: `context.globalState.update('ppds.environmentVariables.solutionFilter', this.solutionFilter)` in `filterBySolution` handler
4. Clear on environment change: `context.globalState.update('ppds.environmentVariables.solutionFilter', null)` in `onEnvironmentChanged`

This matches the WebResourcesPanel pattern exactly.

## Acceptance Criteria

| ID | Criterion | Test | Status |
|----|-----------|------|--------|
| AC-12 | Extension EnvironmentVariablesPanel restores solution filter from `globalState` on creation | `EnvironmentVariablesPanelTests.RestoresSolutionFilter` | 🔲 |
| AC-13 | Extension EnvironmentVariablesPanel saves solution filter to `globalState` on change | `EnvironmentVariablesPanelTests.SavesSolutionFilter` | 🔲 |
| AC-14 | Extension EnvironmentVariablesPanel clears solution filter on environment change | `EnvironmentVariablesPanelTests.ClearsSolutionFilterOnEnvChange` | 🔲 |
