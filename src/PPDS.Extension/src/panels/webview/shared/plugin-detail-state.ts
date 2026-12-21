/**
 * Which detail the Plugins panel's detail pane (and its Update action) holds.
 *
 * The host stamps every detail it sends with the tree node it belongs to and a sequence number
 * taken when the read started. The webview keeps a detail only when it is for the node selected now
 * and was read later than the detail it already holds, so a late response (an earlier detail load,
 * or an update's read-back) never replaces a newer selection's detail, and a read that started
 * before a save never replaces the record read back after it.
 *
 * The webview and the tests both call these functions.
 */
import { serviceEndpointEditTarget } from './service-endpoint-form.js';
import type { PluginDetailTarget } from './message-types.js';

export interface PluginDetailState {
    /** Tree node id the held detail belongs to. */
    readonly nodeId: string | null;
    readonly target: PluginDetailTarget | null;
    readonly detail: Record<string, unknown> | null;
    /** Sequence number of the held detail's read (0: none). */
    readonly seq: number;
    /** Earliest allowed read per edited endpoint; Infinity while the write is in progress. */
    readonly readFloor?: ReadonlyMap<string, number>;
}

export const EMPTY_DETAIL_STATE: PluginDetailState = { nodeId: null, target: null, detail: null, seq: 0 };

export interface PluginSelection {
    selectedNodeId: string | null;
    detailState: PluginDetailState;
}

export function clearDetailSelection(selection: PluginSelection): void {
    selection.selectedNodeId = null;
    selection.detailState = EMPTY_DETAIL_STATE;
}

/** Disable editing until the endpoint has been read after the write settles. */
export function endpointEditPosted(state: PluginDetailState, nodeId: string): PluginDetailState {
    const readFloor = new Map(state.readFloor).set(nodeId, Infinity);
    return state.nodeId === nodeId
        ? { ...EMPTY_DETAIL_STATE, seq: state.seq, readFloor }
        : { ...state, readFloor };
}

/**
 * The write settled at `seq`. A record of that endpoint read before then is dropped too: a panel reload
 * during the write clears the floor, so an old read can have been accepted since.
 */
export function endpointWriteFinished(state: PluginDetailState, nodeId: string, seq: number): PluginDetailState {
    const readFloor = new Map(state.readFloor).set(nodeId, seq);
    return state.nodeId === nodeId && state.seq < seq
        ? { ...EMPTY_DETAIL_STATE, seq: state.seq, readFloor }
        : { ...state, readFloor };
}

export function recoverEndpointUpdate(selection: PluginSelection, error: { nodeId: string; seq: number; retry: boolean }) {
    if (!error.retry) return undefined;
    selection.detailState = endpointWriteFinished(selection.detailState, error.nodeId, error.seq);
    if (selection.selectedNodeId === error.nodeId) {
        return { command: 'selectNode', nodeId: error.nodeId, nodeType: 'serviceEndpoint' } as const;
    }
    return undefined;
}

export interface DetailMessage {
    target: PluginDetailTarget;
    detail: Record<string, unknown>;
    nodeId?: string;
    seq?: number;
}

/**
 * The state after a detailLoaded message, or undefined when the message must be ignored:
 * it is for a node other than the one selected now, or it was read before the held detail.
 */
export function receiveDetail(
    state: PluginDetailState,
    selectedNodeId: string | null,
    message: DetailMessage,
): PluginDetailState | undefined {
    if (message.nodeId !== undefined && message.nodeId !== selectedNodeId) return undefined;
    const nodeId = message.nodeId ?? selectedNodeId;
    const floor = nodeId === null ? undefined : state.readFloor?.get(nodeId);
    if (floor !== undefined && (message.seq ?? 0) < floor) return undefined;
    if (message.seq !== undefined && message.seq <= state.seq) return undefined;
    const readFloor = new Map(state.readFloor);
    if (nodeId !== null) readFloor.delete(nodeId);
    return {
        nodeId,
        readFloor,
        detail: message.detail,
        target: message.target,
        seq: message.seq ?? state.seq,
    };
}

/** The detail an edit form may open from: only the one held for the node selected now. */
export function detailForSelection(
    state: PluginDetailState,
    selectedNodeId: string | null,
): Record<string, unknown> | undefined {
    return state.nodeId !== null && state.nodeId === selectedNodeId && state.detail ? state.detail : undefined;
}

/**
 * What the detail pane's Update action opens when clicked: the edit form for the selected service
 * endpoint, prefilled from the detail held for it now (after a save, the record read back).
 */
export function serviceEndpointEditSource(
    state: PluginDetailState,
    selectedNodeId: string | null,
): { detail: Record<string, unknown>; readTarget: PluginDetailTarget; target: NonNullable<ReturnType<typeof serviceEndpointEditTarget>> } | undefined {
    const detail = detailForSelection(state, selectedNodeId);
    const target = serviceEndpointEditTarget(detail);
    return detail && target && state.target ? { detail, target, readTarget: state.target } : undefined;
}
