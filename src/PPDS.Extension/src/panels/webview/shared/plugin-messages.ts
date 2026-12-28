/**
 * The Plugins panel's messages between its webview and the extension host.
 *
 * Every write has its own message with its own exact fields, so a form, the host and the daemon's
 * parameters cannot drift apart without failing the type check. The host turns each into the
 * daemon's parameters in `pluginWrites.ts`.
 */
import type {
    PluginImageDetail,
    PluginImageResetField,
    PluginImageType,
    PluginStepDeployment,
    PluginStepDetail,
    PluginStepMode,
    PluginStepResetField,
    PluginStepStage,
    ServiceBusMessageFormat,
    ServiceBusUserClaim,
    ServiceEndpointDetail,
    WebhookAuthType,
} from '../../../types.js';
import type { OpenedFromMessage } from './message-types.js';

/** The environment and profile that data was read from, and the only ones a write from it may go to. */
export interface PluginDetailTarget {
    environmentUrl: string;
    profileName?: string;
}

// ── Writes ───────────────────────────────────────────────────────────────────

/** What a step runs: a plug-in type, or a webhook or service endpoint. `id` is the bare record id. */
export interface StepHandler {
    type: 'pluginType' | 'serviceEndpoint';
    id: string;
}

export interface StepRegistration {
    message: string;
    /** `none` for a step without a table. */
    entity: string;
    secondaryEntity?: string;
    stage: PluginStepStage;
    mode: PluginStepMode;
    executionOrder: number;
    deployment: PluginStepDeployment;
    /** Left out: the service names the step. */
    name?: string;
    description?: string;
    filteringAttributes?: string;
    unsecureConfiguration?: string;
    secureConfiguration?: string;
    asyncAutoDelete?: boolean;
    canBeBypassed?: boolean;
    canUseReadOnlyConnection?: boolean;
}

/** Only what the person changed. `resetFields` names the optional values they cleared. */
export interface StepChanges {
    name?: string;
    stage?: PluginStepStage;
    mode?: PluginStepMode;
    executionOrder?: number;
    deployment?: PluginStepDeployment;
    description?: string;
    filteringAttributes?: string;
    unsecureConfiguration?: string;
    asyncAutoDelete?: boolean;
    canBeBypassed?: boolean;
    canUseReadOnlyConnection?: boolean;
    resetFields?: PluginStepResetField[];
}

export interface ImageRegistration {
    name: string;
    imageType: PluginImageType;
    entityAlias: string;
    /** Left out: every column. */
    attributes?: string;
    description?: string;
    /** Left out: the service infers it from the step's message. */
    messagePropertyName?: string;
}

/** Only what the person changed. `resetFields` names the optional values they cleared. */
export interface ImageChanges {
    name?: string;
    imageType?: PluginImageType;
    entityAlias?: string;
    attributes?: string;
    description?: string;
    messagePropertyName?: string;
    resetFields?: PluginImageResetField[];
}

export type ServiceBusContract = 'queue' | 'topic' | 'eventhub';

export interface KeyValuePair {
    key: string;
    value: string;
}

/** A webhook's credentials, in the shape its authentication type takes. */
export type WebhookSecret =
    | { authType: Extract<WebhookAuthType, 'WebhookKey'>; key: string }
    | { authType: Exclude<WebhookAuthType, 'WebhookKey'>; pairs: KeyValuePair[] };

export type ServiceBusSecret =
    | { authType: 'SASKey'; sasKeyName: string; sasKey: string }
    | { authType: 'SASToken'; sasToken: string };

export type EndpointRegistration =
    | { kind: 'webhook'; name: string; url: string; secret: WebhookSecret }
    | {
        kind: ServiceBusContract; name: string; namespaceAddress: string; path: string;
        secret: ServiceBusSecret; messageFormat: ServiceBusMessageFormat; userClaim: ServiceBusUserClaim;
    };

export type EndpointChanges =
    /** `secret` is left out to keep the stored one. */
    | { kind: 'webhook'; name: string; url: string; secret?: WebhookSecret }
    | { kind: ServiceBusContract; name: string; description: string };

/** One message per write. `currentName` is the record's name before the change, for the confirmation. */
export type PluginWrite =
    | { command: 'registerStep'; handler: StepHandler; step: StepRegistration }
    | { command: 'updateStep'; id: string; currentName: string; changes: StepChanges }
    | { command: 'registerImage'; stepId: string; image: ImageRegistration }
    | { command: 'updateImage'; id: string; currentName: string; changes: ImageChanges }
    | { command: 'registerAssembly'; fileName: string; content: string }
    | { command: 'registerPackage'; fileName: string; content: string; solutionName: string }
    | { command: 'updateAssemblyContent'; id: string; fileName: string; content: string }
    | { command: 'updatePackageContent'; id: string; fileName: string; content: string }
    | { command: 'registerServiceEndpoint'; endpoint: EndpointRegistration }
    | { command: 'updateServiceEndpoint'; id: string; currentName: string; changes: EndpointChanges };

/** `requestId` pairs the write with its `formResult`; `target` is where the form's data was read from. */
export type PluginWriteMessage = PluginWrite & { requestId: number; target: PluginDetailTarget };

// ── What the forms' pickers offer ───────────────────────────────────────────

/** A list a form can offer: every message, every table, every unmanaged solution, or one table's columns. */
export type ChoiceQuery = { list: 'messages' } | { list: 'tables' } | { list: 'solutions' } | { list: 'columns'; table: string };

/** A name to choose. `label`: its display name, where it has another one. */
export interface Choice { value: string; label?: string }

/** `requestId` pairs the request with its result; `target` is where the form's data was read from. */
export interface ChoiceRequest { requestId: number; target: PluginDetailTarget; query: ChoiceQuery }

export type ChoiceResult = { requestId: number } & ({ choices: Choice[] } | { error: string });

// ── Records shown in the detail pane ─────────────────────────────────────────

export type EditableRecord =
    | { kind: 'step'; detail: PluginStepDetail }
    | { kind: 'image'; detail: PluginImageDetail }
    | { kind: 'serviceEndpoint'; detail: ServiceEndpointDetail };

/** A record read from the daemon. `other` is one the panel shows but has no form for. */
export type PluginRecord = EditableRecord | { kind: 'other'; detail: object };

/** A record, the tree node it belongs to, where it was read from, and when its read started. */
export interface RecordRead<R extends PluginRecord = PluginRecord> {
    nodeId: string;
    /** Taken when the read starts, so a later number is a newer read (see plugin-detail-state.ts). */
    seq: number;
    target: PluginDetailTarget;
    record: R;
}

// ── The tree ─────────────────────────────────────────────────────────────────

/** Nodes whose record the daemon can read. */
export type ReadableNodeType = 'package' | 'assembly' | 'type' | 'step' | 'image' | 'serviceEndpoint' | 'customApi';

export type PluginNodeType =
    | ReadableNodeType
    | 'customApiParameter' | 'customApiProperty' | 'dataSource' | 'dataProvider'
    /** Made by the Message and Entity views; not records. */
    | 'messageGroup' | 'entityGroup';

/** A single node in the plugin tree. */
export interface PluginTreeNode {
    id: string;
    name: string;
    nodeType: PluginNodeType;
    badge?: string;
    isEnabled?: boolean;
    isManaged?: boolean;
    /** Part of Microsoft's own solutions, as far as the lists tell. "Hide Microsoft" leaves it out. */
    isMicrosoft?: boolean;
    children?: PluginTreeNode[];
    /** A step's message and table, which the Message and Entity views group by. */
    step?: { message: string; entity: string };
    /** A service endpoint's contract, as the daemon names it (`Webhook`, `Queue`, ...). */
    contractType?: string;
    /** What the detail pane shows for a node the daemon has no read for. */
    detail?: object;
}

/** Tree data sent on every load, with every node's children. */
export interface PluginTreeData {
    assemblies: PluginTreeNode[];
    packages: PluginTreeNode[];
    serviceEndpoints: PluginTreeNode[];
    customApis: PluginTreeNode[];
    dataSources: PluginTreeNode[];
}

// ── Messages ─────────────────────────────────────────────────────────────────

/** Messages the Plugins Panel webview sends to the extension host. */
export type PluginsPanelWebviewToHost =
    | { command: 'ready' }
    | { command: 'goBack' }
    | { command: 'selectNode'; nodeId: string; nodeType: ReadableNodeType }
    // Enable, disable, unregister and download are tree context-menu commands
    // (`ppds.pluginTree*`), run by PluginsPanel.runTreeCommand, not webview messages.
    | PluginWriteMessage
    | ({ command: 'loadChoices' } & ChoiceRequest)
    | { command: 'requestEnvironmentList' }
    | { command: 'openHelp' }
    | { command: 'webviewError'; error: string; stack?: string }
    | { command: 'copyToClipboard'; text: string };

/** How a write ended. No `message` with `ok: false`: the person did not confirm it. */
export interface FormResult {
    requestId: number;
    ok: boolean;
    message?: string;
    /** Set once a write was sent: a record whose read started before this is out of date. */
    settledSeq?: number;
}

/** Messages the extension host sends to the Plugins Panel webview. */
export type PluginsPanelHostToWebview =
    | { command: 'updateEnvironment'; name: string; profileName?: string; envType: string | null; envColor: string | null }
    /** The tree is being read from `target` (null: the panel has no environment). */
    | { command: 'loading'; target: PluginDetailTarget | null }
    | OpenedFromMessage
    /** `selectNodeId`: the item to select, such as one just registered. `ifMissing`: what to say when it is not there. */
    | { command: 'treeLoaded'; target: PluginDetailTarget | null; data: PluginTreeData; selectNodeId?: string; ifMissing?: string }
    /** The tree could not be loaded. Every other failure is an `actionError`, which leaves the tree alone. */
    | { command: 'error'; message: string }
    | { command: 'actionError'; message: string }
    | ({ command: 'formResult' } & FormResult)
    | ({ command: 'choicesLoaded' } & ChoiceResult)
    | { command: 'stepToggled'; nodeId: string; isEnabled: boolean }
    | { command: 'nodeRemoved'; nodeId: string }
    | ({ command: 'detailLoaded' } & RecordRead)
    | { command: 'detailError'; nodeId: string; message: string }
    /** The tree's right-click menu asked for a form. */
    | { command: 'showRegisterForm'; form: 'step' | 'image'; nodeId: string }
    | ({ command: 'showUpdateForm' } & RecordRead<EditableRecord>)
    | { command: 'daemonReconnected' };
