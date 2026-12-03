# Connection References

**Status:** Implemented
**Last Updated:** 2026-03-18
**Code:** [src/PPDS.Dataverse/Services/IConnectionReferenceService.cs](../src/PPDS.Dataverse/Services/IConnectionReferenceService.cs) | [src/PPDS.Extension/src/panels/ConnectionReferencesPanel.ts](../src/PPDS.Extension/src/panels/ConnectionReferencesPanel.ts) | [src/PPDS.Cli/Tui/Screens/ConnectionReferencesScreen.cs](../src/PPDS.Cli/Tui/Screens/ConnectionReferencesScreen.cs)
**Surfaces:** CLI, TUI, Extension, MCP

---

## Overview

View connection references in an environment, see which Power Platform connections they're bound to (with health status via Connections API), understand flow dependencies, and detect orphaned references. Key tool for connection health monitoring and deployment troubleshooting.

### Goals

- **Connection health visibility:** Surface connection status from Power Platform Connections API alongside Dataverse connection reference data
- **Dependency analysis:** Show which cloud flows depend on each connection reference
- **Orphan detection:** Identify connection references with no bound connection or flows with missing references
- **Multi-surface consistency:** Same data and operations via VS Code, TUI, MCP, and CLI (Constitution A1, A2)

### Non-Goals

- Connection creation or management (Power Platform admin operations)
- Connector registration or custom connector management

---

## Architecture

```
┌──────────────────────────────────────────────────────┐
│                   UI Surfaces (thin)                  │
│  ┌───────────┐  ┌─────────┐  ┌──────┐  ┌─────────┐ │
│  │  VS Code  │  │   TUI   │  │ MCP  │  │   CLI   │ │
│  │  Webview  │  │ Screen  │  │ Tool │  │ Command │ │
│  └─────┬─────┘  └────┬────┘  └──┬───┘  └────┬────┘ │
│   JSON-RPC        Direct     Direct       Direct     │
│  ┌─────▼──────────────▼──────────▼────────────▼────┐ │
│  │        IConnectionReferenceService               │ │
│  │    ListAsync, GetAsync, GetFlowsUsingAsync,      │ │
│  │    AnalyzeAsync                                  │ │
│  ├──────────────────────────────────────────────────┤ │
│  │  IConnectionService (Power Platform API)         │ │
│  │  IFlowService                                    │ │
│  └─────────────────────┬───────────────────────────┘ │
│                        │                              │
│  ┌─────────────────────▼───────────────────────────┐ │
│  │  IDataverseConnectionPool + IPowerPlatformToken  │ │
│  └──────────────────────────────────────────────────┘ │
└──────────────────────────────────────────────────────┘
```

### Components

| Component | Responsibility |
|-----------|----------------|
| `IConnectionReferenceService` | Domain service — ListAsync, GetAsync, GetFlowsUsingAsync, AnalyzeAsync |
| `IConnectionService` | Power Platform API integration — connection status via `service.powerapps.com` |
| `IFlowService` | Flow dependency resolution — ListAsync |
| `ConnectionReferencesPanel.ts` | VS Code webview panel — table, detail pane, solution filter, orphan analysis |
| `ConnectionReferencesScreen.cs` | TUI screen — data table, detail/analyze dialogs, hotkeys |
| `ConnectionReferencesListTool.cs` | MCP tool — structured listing with connection status |
| `ConnectionReferencesGetTool.cs` | MCP tool — full detail with flows and connection info |
| `ConnectionReferencesAnalyzeTool.cs` | MCP tool — orphan detection |

### Dependencies

- Depends on: [connection-pooling.md](./connection-pooling.md) for pooled Dataverse clients
- Depends on: [architecture.md](./architecture.md) for Application Service boundary
- Uses patterns from: [CONSTITUTION.md](./CONSTITUTION.md) — A1, A2, D1, D4

---

## Specification

### Service Layer

**RPC Endpoints:**

| Method | Request | Response |
|--------|---------|----------|
| `connectionReferences/list` | `{ solutionId?, environmentUrl? }` | `{ references: ConnectionReferenceInfo[] }` |
| `connectionReferences/get` | `{ logicalName, environmentUrl? }` | `{ reference: ConnectionReferenceDetail, flows: FlowInfo[], connection?: ConnectionInfo }` |
| `connectionReferences/analyze` | `{ environmentUrl? }` | `{ orphanedReferences: [], orphanedFlows: [] }` |
| `connectionReferences/bind` | `{ logicalName, connectionId, environmentUrl? }` | `{ reference: ConnectionReferenceDetail }` |
| `connections/list` | `{ connectorId?, environmentUrl? }` | `{ connections: ConnectionInfo[] }` |

**ConnectionReferenceInfo fields:** logicalName, displayName, connectorId, connectionId, isManaged, modifiedOn, connectionStatus (Connected/Error/Unknown), connectorDisplayName

**Note:** `connections/list` uses Power Platform API (`service.powerapps.com`), not Dataverse SDK. Requires `IPowerPlatformTokenProvider`. SPN auth has limited access — graceful degradation: panel loads without connection status, shows "N/A" instead.

**Target environment:** The Power Platform API is addressed by environment ID. The daemon's connection methods resolve the ID for the call's own URL on every call: the profile's saved ID when the saved environment is that URL, otherwise the one environment discovery returns with that URL. A call is never answered from another environment. Discovery cost: the daemon first reads its `env/list` result for the profile if that is less than five minutes old and not empty; otherwise the call sends one Global Discovery request (one per call: panel load, detail, picker or bind) and does not keep the result. A URL missing from a cached list is refused without discovering again, so an environment created within the last five minutes is refused until the cached list expires; the user tries again after that. When no ID can be resolved, `connections/list` is refused (`Connection.DiscoveryFailed` when discovery fails, `Connection.AmbiguousEnvironment` when discovery returns more than one environment with the URL, `Connection.EnvironmentNotFound` otherwise) and list/get show connection status "N/A". `connectionReferences/bind` with a connection looks it up in the target environment before writing: it refuses with `Operation.NotFound` a connection the target does not have, and with the error's own code when the ID cannot be resolved or the Connections API fails (a 401 or 403 gives `Auth.InsufficientPermissions`, the code `connections/list` gives for the same answer); clearing a binding is not checked. A daemon provider holds an `IConnectionService` only for the saved environment's URL (#1827).

### Extension Surface

- **viewType:** `ppds.connectionReferences`
- **Layout:** Three-zone with virtual table + detail pane on row click
- **Table columns:** Display Name, Logical Name, Connector, Connection Status (color-coded), Managed, Modified On
- **Default sort:** logicalName ascending
- **Solution filter:** Dropdown in toolbar (persisted across sessions)
- **Detail view (on row click):** Connection details (status, owner, shared/personal), dependent flows (clickable), orphan indicator
- **Actions:** Refresh (Ctrl+R), solution filter, analyze (orphan detection), Open in Maker, environment picker with theming
- **Graceful degradation:** SPN auth — connection status column shows "N/A", panel otherwise fully functional

### TUI Surface

- **Class:** `ConnectionReferencesScreen` extending `TuiScreenBase`
- **Hotkeys:** Ctrl+R (refresh), Enter (detail dialog), Ctrl+A (analyze), Ctrl+F (filter by solution), Ctrl+O (open in Maker)
- **Dialogs:** `ConnectionReferenceDetailDialog`, `OrphanAnalysisDialog`

### MCP Surface

| Tool | Input | Output |
|------|-------|--------|
| `ppds_connection_references_list` | `{ solutionId?, environmentUrl? }` | List with connection status |
| `ppds_connection_references_get` | `{ logicalName }` | Full detail with flows and connection info |
| `ppds_connection_references_analyze` | `{ environmentUrl? }` | Orphaned references and flows |

---

## Acceptance Criteria

| ID | Criterion | Test | Status |
|----|-----------|------|--------|
| AC-CR-01 | `connectionReferences/list` returns references with optional solution filter | TBD | ✅ |
| AC-CR-02 | Connection status populated from Power Platform Connections API | TBD | ✅ |
| AC-CR-03 | Graceful degradation when Connections API unavailable (SPN) — panel loads, status shows N/A | TBD | ✅ |
| AC-CR-04 | VS Code panel displays table with color-coded connection status | TBD | ✅ |
| AC-CR-05 | Solution filter persists selection to globalState with panel-specific key | TBD | 🔲 |
| AC-CR-06 | Row click shows detail pane with connection info, dependent flows, orphan status | TBD | ✅ |
| AC-CR-07 | Analyze action identifies orphaned references and flows | TBD | ✅ |
| AC-CR-08 | TUI ConnectionReferencesScreen displays same data and operations | TBD | ✅ |
| AC-CR-09 | MCP ppds_connection_references_analyze returns structured orphan analysis | TBD | ✅ |
| AC-CR-10 | Open in Maker uses `buildMakerUrl()` (not inline URL construction) | TBD | 🔲 |
| AC-CR-11 | Panel unit tests cover message handling, environment switching, data loading | TBD | 🔲 |
| AC-CR-12 | Connection picker dialog binds a connection to a CR via `connectionReferences/bind`; picker dropdown is filtered by connector ID; managed CRs disable the Change action; clearing the dropdown unbinds | `ConnectionReferenceServiceTests.BindAsync_*` | ✅ |
| AC-CR-13 | A daemon provider for URL X never holds a connection service for another environment; the connection methods resolve the environment ID for the call's URL on every call (saved ID for the saved URL, else discovery) and refuse with a code when it cannot be resolved; bind refuses, before writing, a connection the target does not have or cannot be checked; the picker shows a refusal (#1827) | `DaemonConnectionPoolManagerTests.CreateProviderFromSources_For*`, `ConnectionsTargetEnvironmentRpcTests`, `ConnectionTargetResolverTests`, `connectionReferencesPickerRefusal.test.ts` | ✅ |

---

## Design Decisions

### Why Connections API (BAPI) for connection status?

**Context:** Panel could show only Dataverse data (connection reference records without connection health).

**Decision:** Include connection status from Power Platform API and detail pane with dependent flows. The connection picker was initially deferred but landed in v1.2 (issue #592, AC-CR-12).

**Rationale:** `IConnectionService` already exists. Without status, panel shows raw connector IDs — low value. SPN graceful degradation keeps panel functional for all auth methods.

### Why bind via Dataverse update, not the Connections API?

**Context:** A connection reference's binding is an attribute (`connectionid`) on the Dataverse `connectionreference` entity. We could plausibly route a bind through the Power Apps API, but that API only manages Connections — not the binding back to a CR.

**Decision:** `BindAsync` writes directly to `connectionreference.connectionid` through `IDataverseConnectionPool`. The Connections API is only read on the picker side (to populate the dropdown and surface connector/status/owner).

**Rationale:** Single source of truth (Dataverse), no double-write, and works with the same auth path as every other Dataverse operation. Before writing, the daemon checks through the Connections API that the connection belongs to the target environment (#1827). Where that API is denied (SPN), binding a connection is therefore refused, because it cannot be shown to belong to the target; clearing a binding still succeeds under SPN.

### Why orphan detection as a dedicated analyze action?

**Context:** Could surface orphan indicators inline on every load, or provide a separate analysis action.

**Decision:** Separate `analyze` action that identifies orphaned references (no connection) and orphaned flows (missing connection reference).

**Rationale:** Orphan analysis requires cross-referencing flows, connections, and connection references — heavier than a standard list. Making it explicit avoids slow default loads while providing high-value diagnostic capability.

---

## Changelog

| Date | Change |
|------|--------|
| 2026-03-18 | Extracted from panel-parity.md per SL1 |

---

## Related Specs

- [architecture.md](./architecture.md) — Application Service boundary
- [connection-pooling.md](./connection-pooling.md) — Dataverse connection management
- [CONSTITUTION.md](./CONSTITUTION.md) — Governing principles
