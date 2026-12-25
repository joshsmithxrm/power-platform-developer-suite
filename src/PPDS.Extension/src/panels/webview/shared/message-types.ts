/**
 * Typed message protocols for VS Code webview panels.
 * These discriminated unions are shared between the host (TypeScript, Node.js)
 * and webview (TypeScript, browser) to ensure type-safe communication.
 */

// Import daemon response types that appear in message payloads
import type { QueryResultResponse, CompletionItemDto, MetadataEntityDetailDto, WebResourceInfoDto, MetadataGlobalChoiceSummaryDto, MetadataOptionSetDto, MetadataAuthoringResult, MetadataDeleteResult } from '../../../types.js';
import type { SentTopN } from './result-status.js';

/**
 * The panel is loading its list. With `environmentChanged` it does so for another environment, and the page first
 * drops everything it holds of the previous one.
 */
export type LoadingMessage = { command: 'loading'; environmentChanged?: true };

// ── Query Panel ─────────────────────────────────────────────────────────────

/** Messages the Query Panel webview sends to the extension host. */
export type QueryPanelWebviewToHost =
    | { command: 'ready' }
    | { command: 'executeQuery'; sql: string; language?: string; topN?: number | null }
    | { command: 'loadMore'; pagingCookie: string | null; page: number }
    | { command: 'exportResults'; format?: string }
    | { command: 'saveQuery'; sql: string; language: string }
    | { command: 'loadQueryFromFile' }
    | { command: 'openInNotebook'; sql: string }
    /** Asks for the Top N row limit; current is the one in use. */
    | { command: 'requestTopN'; current: number | null }
    | { command: 'showHistory' }
    | { command: 'copyToClipboard'; text: string }
    | { command: 'openRecordUrl'; url: string }
    | { command: 'requestClipboard' }
    | { command: 'requestCompletions'; requestId: number; sql: string; cursorOffset: number; language: string }
    | { command: 'requestValidation'; requestId: number; sql: string; language: string }
    | { command: 'webviewError'; error: string; stack?: string }
    | { command: 'cancelQuery' }
    /** Clear was clicked: the webview has dropped its result, and the host forgets it too. */
    | { command: 'clearResults' }
    | { command: 'convertQuery'; sql: string; toLanguage: string }
    | { command: 'refresh' }
    | { command: 'requestEnvironmentList' };

/** Messages the extension host sends to the Query Panel webview. */
export type QueryPanelHostToWebview =
    | { command: 'loadQuery'; sql: string }
    | { command: 'updateEnvironment'; name: string; url: string | null; profileName?: string; envType: string | null; envColor: string | null }
    | { command: 'executionStarted' }
    | { command: 'queryResult'; data: QueryResultResponse; sentTopN?: SentTopN }
    /** `message` replaces "Query cancelled" when the user did not ask to cancel, such as after Clear. */
    | { command: 'queryCancelled'; message?: string }
    /** The cancel was sent to the daemon, which has not answered yet; message states no outcome. */
    | { command: 'queryCancelling'; message: string }
    | { command: 'queryError'; error: string; diagnostics?: Array<{ start: number; length: number; severity: string; message: string }> }
    | { command: 'appendResults'; data: QueryResultResponse }
    /** The panel's environment or profile changed: the previous target's rows and paging state are dropped; message says why. */
    | { command: 'resultsCleared'; message: string }
    /** Cancel stopped a Load More page request: the rows already loaded stay and Load More is offered again. */
    | { command: 'loadMoreCancelled'; message: string; atLimit?: boolean }
    | { command: 'clipboardContent'; text: string }
    /** The Top N row limit the user entered; null switches it off. */
    | { command: 'topNEntered'; topN: number | null }
    | { command: 'completionResult'; requestId: number; items: CompletionItemDto[] }
    | { command: 'validationResult'; requestId: number; diagnostics: Array<{ start: number; length: number; severity: string; message: string }> }
    | { command: 'daemonReconnected' }
    | { command: 'queryConverted'; content: string; language: string }
    | { command: 'conversionFailed'; error: string; language: string };

// ── Solutions Panel ─────────────────────────────────────────────────────────

/** Serialized solution data sent to the webview. */
export interface SolutionViewDto {
    id: string;
    uniqueName: string;
    friendlyName: string;
    version: string;
    publisherName: string;
    isManaged: boolean;
    description: string;
    createdOn: string | null;
    modifiedOn: string | null;
    installedOn: string | null;
    isVisible: boolean;
    isApiManaged: boolean;
}

/** Component group sent after expanding a solution. */
export interface ComponentGroupDto {
    typeName: string;
    components: {
        objectId: string;
        isMetadata: boolean;
        logicalName?: string;
        schemaName?: string;
        displayName?: string;
        rootComponentBehavior: number;
    }[];
}

/** Messages the Solutions Panel webview sends to the extension host. */
export type SolutionsPanelWebviewToHost =
    | { command: 'ready' }
    | { command: 'requestEnvironmentList' }
    | { command: 'refresh' }
    | { command: 'expandSolution'; uniqueName: string }
    | { command: 'collapseSolution'; uniqueName: string }
    | { command: 'copyToClipboard'; text: string }
    | { command: 'openInMaker'; solutionId?: string }
    | { command: 'setVisibilityFilter'; includeInternal: boolean }
    | { command: 'webviewError'; error: string; stack?: string };

/** Messages the extension host sends to the Solutions Panel webview. */
export type SolutionsPanelHostToWebview =
    | { command: 'updateEnvironment'; name: string; profileName?: string; envType: string | null; envColor: string | null }
    | { command: 'solutionsLoaded'; solutions: SolutionViewDto[]; totalCount: number; filtersApplied: string[] }
    | { command: 'componentsLoading'; uniqueName: string }
    | { command: 'componentsLoaded'; uniqueName: string; groups: ComponentGroupDto[] }
    | LoadingMessage
    | { command: 'error'; message: string }
    | { command: 'daemonReconnected' };

// ── Import Jobs Panel ─────────────────────────────────────────────────────

/** Import job info as sent to the webview for table display. */
export interface ImportJobViewDto {
    id: string;
    solutionName: string | null;
    status: string;
    progress: number;
    createdBy: string | null;
    createdOn: string | null;
    startedOn: string | null;
    completedOn: string | null;
    duration: string | null;
    operationContext: string | null;
}

/** Messages the Import Jobs Panel webview sends to the extension host. */
export type ImportJobsPanelWebviewToHost =
    | { command: 'ready' }
    | { command: 'refresh' }
    | { command: 'viewImportLog'; id: string }
    | { command: 'requestEnvironmentList' }
    | { command: 'openInMaker' }
    | { command: 'copyToClipboard'; text: string }
    | { command: 'webviewError'; error: string; stack?: string };

/** Messages the extension host sends to the Import Jobs Panel webview. */
export type ImportJobsPanelHostToWebview =
    | { command: 'updateEnvironment'; name: string; profileName?: string; envType: string | null; envColor: string | null }
    | { command: 'importJobsLoaded'; jobs: ImportJobViewDto[]; totalCount: number }
    /** What the import's own result says, once a job was opened. */
    | { command: 'importJobResult'; id: string; status: string; reason: string | null }
    | LoadingMessage
    | { command: 'error'; message: string }
    | { command: 'daemonReconnected' };

// ── Plugin Traces Panel ──────────────────────────────────────────────────

/** Plugin trace info as sent to the webview for table display. */
export interface PluginTraceViewDto {
    id: string;
    typeName: string;
    messageName: string | null;
    primaryEntity: string | null;
    mode: string;
    operationType: string;
    depth: number;
    createdOn: string;
    durationMs: number | null;
    hasException: boolean;
    correlationId: string | null;
}

/** Plugin trace detail for the detail pane. */
export interface PluginTraceDetailViewDto extends PluginTraceViewDto {
    constructorDurationMs: number | null;
    executionStartTime: string | null;
    exceptionDetails: string | null;
    messageBlock: string | null;
    configuration: string | null;
    secureConfiguration: string | null;
    requestId: string | null;
    // Additional fields (PT-01 through PT-09)
    constructorStartTime: string | null;
    isSystemCreated: boolean;
    createdById: string | null;
    createdOnBehalfById: string | null;
    pluginStepId: string | null;
    persistenceKey: string | null;
    organizationId: string | null;
    profile: string | null;
}

/** Timeline node for the waterfall visualization. */
export interface TimelineNodeViewDto {
    traceId: string;
    typeName: string;
    messageName: string | null;
    depth: number;
    durationMs: number | null;
    hasException: boolean;
    offsetPercent: number;
    widthPercent: number;
    hierarchyDepth: number;
    children: TimelineNodeViewDto[];
}

/** Advanced query builder condition. */
export interface QueryConditionViewDto {
    id: string;
    enabled: boolean;
    field: string;
    operator: string;
    value: string;
}

/** Full advanced query sent from the query builder. */
export interface AdvancedQueryViewDto {
    quickFilterIds: string[];
    conditions: QueryConditionViewDto[];
}

/** Messages the Plugin Traces Panel webview sends to the extension host. */
export type PluginTracesPanelWebviewToHost =
    | { command: 'ready' }
    | { command: 'refresh' }
    | { command: 'loadMore' }
    | { command: 'applyAdvancedFilter'; query: AdvancedQueryViewDto }
    | { command: 'selectTrace'; id: string }
    | { command: 'loadTimeline'; correlationId: string }
    | { command: 'deleteTraces'; ids: string[] }
    | { command: 'deleteOlderThan'; days: number }
    | { command: 'requestTraceLevel' }
    | { command: 'setTraceLevel'; level: string }
    | { command: 'setAutoRefresh'; intervalSeconds: number | null }
    | { command: 'requestEnvironmentList' }
    | { command: 'openInMaker' }
    | { command: 'exportTraces'; format: string }
    | { command: 'persistState'; key: string; value: unknown }
    | { command: 'copyToClipboard'; text: string }
    | { command: 'webviewError'; error: string; stack?: string };

/** Messages the extension host sends to the Plugin Traces Panel webview. */
export type PluginTracesPanelHostToWebview =
    | { command: 'updateEnvironment'; name: string; profileName?: string; envType: string | null; envColor: string | null }
    /** `limit`: the most traces that were asked for. `filtered`: whether a filter was sent with the request. */
    | { command: 'tracesLoaded'; traces: PluginTraceViewDto[]; totalCount: number; limit: number; filtered: boolean }
    | { command: 'traceDetailLoaded'; trace: PluginTraceDetailViewDto }
    | { command: 'timelineLoaded'; nodes: TimelineNodeViewDto[] }
    | { command: 'traceLevelLoaded'; level: string; levelValue: number }
    | { command: 'deleteComplete'; deletedCount: number }
    | { command: 'selectTraceById'; id: string }
    /** Something other than the list failed, so the list stays. `closeDetail`: the details of the chosen trace are missing. */
    | { command: 'requestFailed'; message: string; closeDetail?: boolean }
    | LoadingMessage
    | { command: 'error'; message: string }
    | { command: 'daemonReconnected' };

// ── Metadata Browser Panel ─────────────────────────────────────────────

/** Entity summary as sent to the webview for the entity list. */
export interface MetadataEntityViewDto {
    logicalName: string;
    schemaName: string;
    displayName: string;
    isCustomEntity: boolean;
    isManaged: boolean;
    ownershipType: string | null;
    description: string | null;
}

/** Messages the Metadata Browser Panel webview sends to the extension host. */
export type MetadataBrowserPanelWebviewToHost =
    | { command: 'ready' }
    | { command: 'refresh' }
    | { command: 'setIncludeIntersect'; includeIntersect: boolean }
    | { command: 'selectEntity'; logicalName: string }
    | { command: 'selectGlobalChoice'; name: string }
    | { command: 'requestEnvironmentList' }
    | { command: 'openInMaker'; entityLogicalName?: string }
    | { command: 'copyToClipboard'; text: string }
    | { command: 'createTable' }
    | { command: 'deleteTable'; entityLogicalName: string }
    | { command: 'createColumn'; entityLogicalName: string }
    | { command: 'deleteColumn'; entityLogicalName: string; columnLogicalName: string }
    | { command: 'webviewError'; error: string; stack?: string };

/** Messages the extension host sends to the Metadata Browser Panel webview. */
export type MetadataBrowserPanelHostToWebview =
    | { command: 'updateEnvironment'; name: string; profileName?: string; envType: string | null; envColor: string | null }
    | { command: 'entitiesLoaded'; entities: MetadataEntityViewDto[]; intersectHiddenCount: number }
    /** `error` is why the choices could not be read; `choices` is then empty. */
    | { command: 'globalChoicesLoaded'; choices: MetadataGlobalChoiceSummaryDto[]; error?: string }
    | { command: 'globalChoiceDetailLoaded'; choice: MetadataOptionSetDto }
    | { command: 'entityDetailLoaded'; entity: MetadataEntityDetailDto }
    | { command: 'entityDetailLoading'; logicalName: string }
    | { command: 'globalChoiceDetailLoading'; name: string }
    | { command: 'authoringResult'; result: MetadataAuthoringResult }
    | { command: 'deleteResult'; result: MetadataDeleteResult }
    | LoadingMessage
    | { command: 'error'; message: string }
    | { command: 'daemonReconnected' };

// ── Connection References Panel ──────────────────────────────────────────

/** Connection reference info as sent to the webview for table display. */
export interface ConnectionReferenceViewDto {
    logicalName: string;
    displayName: string | null;
    connectorId: string | null;
    connectionId: string | null;
    isManaged: boolean;
    modifiedOn: string | null;
    connectionStatus: string;
    connectorDisplayName: string | null;
    /** Number of flows using this connection reference. */
    flowCount?: number;
    /** True if the CR is unbound or has orphaned flows (health warning). */
    hasHealthWarning?: boolean;
}

/** Connection reference detail sent when a row is selected. */
export interface ConnectionReferenceDetailViewDto extends ConnectionReferenceViewDto {
    description: string | null;
    isBound: boolean;
    createdOn: string | null;
    flows: { flowId: string; uniqueName: string; displayName: string | null; state: string | null }[];
    connectionOwner: string | null;
    connectionIsShared: boolean | null;
    /** Why the connection's status could not be read. */
    connectionStatusError?: string;
}

/** Analysis result sent after running orphan analysis. */
export interface ConnectionReferencesAnalyzeViewDto {
    orphanedReferences: { logicalName: string; displayName: string | null; connectorId: string | null }[];
    orphanedFlows: { uniqueName: string; displayName: string | null; missingReference: string | null }[];
    totalReferences: number;
    totalFlows: number;
}

/** Solution option used by the solution filter dropdown. */
export interface SolutionOptionDto {
    id: string;
    uniqueName: string;
    friendlyName: string;
}

/** Connection option rendered in the connection picker dropdown (issue #592). */
export interface ConnectionPickerOptionDto {
    connectionId: string;
    displayName: string | null;
    connectorId: string;
    connectorDisplayName: string | null;
    status: string;
    isShared: boolean;
    createdBy: string | null;
}

/** Messages the Connection References Panel webview sends to the extension host. */
export type ConnectionReferencesPanelWebviewToHost =
    | { command: 'ready' }
    | { command: 'refresh' }
    | { command: 'selectReference'; logicalName: string }
    | { command: 'getDetail'; logicalName: string }
    | { command: 'analyze' }
    | { command: 'filterBySolution'; solutionId: string | null }
    | { command: 'setIncludeInactive'; includeInactive: boolean }
    | { command: 'requestSolutionList' }
    | { command: 'requestEnvironmentList' }
    | { command: 'openInMaker' }
    | { command: 'openFlowInMaker'; url: string }
    | { command: 'syncDeploymentSettings' }
    | { command: 'copyToClipboard'; text: string }
    | { command: 'requestConnections'; logicalName: string; connectorId: string | null }
    | { command: 'bindConnection'; logicalName: string; connectionId: string | null }
    | { command: 'webviewError'; error: string; stack?: string };

/** Messages the extension host sends to the Connection References Panel webview. */
export type ConnectionReferencesPanelHostToWebview =
    | { command: 'updateEnvironment'; name: string; profileName?: string; envType: string | null; envColor: string | null }
    | LoadingMessage
    | { command: 'connectionReferencesLoaded'; references: ConnectionReferenceViewDto[]; totalCount: number; filtersApplied: string[]; connectionStatusError?: string }
    | { command: 'connectionReferenceDetailLoaded'; detail: ConnectionReferenceDetailViewDto; environmentId: string | null }
    | { command: 'analyzeResult'; result: ConnectionReferencesAnalyzeViewDto }
    | { command: 'solutionListLoaded'; solutions: SolutionOptionDto[]; selectedSolutionId: string | null }
    /** How a sync of deployment settings ended. The text names its environment, which may not be the one the page shows. */
    | { command: 'syncEnded'; text: string }
    | { command: 'connectionsLoaded'; logicalName: string; connections: ConnectionPickerOptionDto[] }
    | { command: 'bindCancelled' }
    | { command: 'connectionsLoadFailed'; logicalName: string; message: string }
    | { command: 'connectionBound'; detail: ConnectionReferenceDetailViewDto; environmentId: string | null }
    | { command: 'error'; message: string }
    | { command: 'daemonReconnected' };

// ── Environment Variables Panel ──────────────────────────────────────────

/** Environment variable info as sent to the webview for table display. */
export interface EnvironmentVariableViewDto {
    schemaName: string;
    displayName: string | null;
    type: string;
    defaultValue: string | null;
    currentValue: string | null;
    isManaged: boolean;
    isRequired: boolean;
    modifiedOn: string | null;
    hasOverride: boolean;
    isMissing: boolean;
}

/** Environment variable detail sent when a row is selected. */
export interface EnvironmentVariableDetailViewDto extends EnvironmentVariableViewDto {
    description: string | null;
    createdOn: string | null;
}

/** Messages the Environment Variables Panel webview sends to the extension host. */
export type EnvironmentVariablesPanelWebviewToHost =
    | { command: 'ready' }
    | { command: 'refresh' }
    | { command: 'selectVariable'; schemaName: string }
    | { command: 'editVariable'; schemaName: string }
    | { command: 'saveVariable'; schemaName: string; value: string }
    | { command: 'filterBySolution'; solutionId: string | null }
    | { command: 'requestSolutionList' }
    | { command: 'exportDeploymentSettings' }
    | { command: 'syncDeploymentSettings' }
    | { command: 'setIncludeInactive'; includeInactive: boolean }
    | { command: 'requestEnvironmentList' }
    | { command: 'openInMaker' }
    | { command: 'copyToClipboard'; text: string }
    | { command: 'webviewError'; error: string; stack?: string };

/** Messages the extension host sends to the Environment Variables Panel webview. */
export type EnvironmentVariablesPanelHostToWebview =
    | { command: 'updateEnvironment'; name: string; profileName?: string; envType: string | null; envColor: string | null }
    | LoadingMessage
    | { command: 'environmentVariablesLoaded'; variables: EnvironmentVariableViewDto[]; totalCount: number; filtersApplied: string[] }
    | { command: 'environmentVariableDetailLoaded'; detail: EnvironmentVariableDetailViewDto }
    | { command: 'editVariableDialog'; schemaName: string; displayName: string | null; type: string; currentValue: string | null }
    | { command: 'variableSaved'; schemaName: string }
    /** The save failed or its outcome is unknown. The edit dialog stays open with the new value. */
    | { command: 'variableNotSaved'; schemaName: string; message: string }
    | { command: 'solutionListLoaded'; solutions: SolutionOptionDto[]; selectedSolutionId: string | null }
    | { command: 'deploymentSettingsExported'; filePath: string }
    /** How a sync of deployment settings ended. The text names its environment, which may not be the one the page shows. */
    | { command: 'syncEnded'; text: string }
    | { command: 'error'; message: string }
    | { command: 'daemonReconnected' };

// ── Web Resources Panel ──────────────────────────────────────────────────

/** Messages the Web Resources Panel webview sends to the extension host. */
export type WebResourcesPanelWebviewToHost =
    | { command: 'ready' }
    | { command: 'refresh' }
    | { command: 'requestEnvironmentList' }
    | { command: 'requestSolutionList' }
    | { command: 'selectSolution'; solutionId: string | null }
    | { command: 'toggleTextOnly'; textOnly: boolean }
    | { command: 'openWebResource'; id: string; name: string; isTextType: boolean; webResourceType: number }
    | { command: 'publishSelected'; ids: string[] }
    | { command: 'publishAll' }
    | { command: 'openInMaker' }
    | { command: 'serverSearch'; term: string }
    | { command: 'copyToClipboard'; text: string }
    | { command: 'webviewError'; error: string; stack?: string };

/** Messages the extension host sends to the Web Resources Panel webview. */
export type WebResourcesPanelHostToWebview =
    | { command: 'updateEnvironment'; name: string; profileName?: string; envType: string | null; envColor: string | null }
    | { command: 'solutionListLoaded'; solutions: SolutionOptionDto[] }
    | { command: 'webResourcesLoaded'; resources: WebResourceInfoDto[]; requestId: number; totalCount: number }
    | { command: 'webResourcesPage'; resources: WebResourceInfoDto[]; requestId: number; loadedSoFar: number; totalCount: number }
    | { command: 'webResourcesLoadComplete'; requestId: number; totalCount: number }
    | LoadingMessage
    | { command: 'error'; message: string }
    | { command: 'filterState'; solutionId: string | null; textOnly: boolean }
    | { command: 'publishResult'; count: number; error?: string }
    | { command: 'daemonReconnected' };

// The Plugins Panel's messages are in plugin-messages.ts.
