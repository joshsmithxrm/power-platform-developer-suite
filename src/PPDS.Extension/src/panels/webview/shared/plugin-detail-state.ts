/**
 * Which record the Plugins panel's detail pane (and its Update action) holds.
 *
 * The host stamps every record it sends with the tree node it belongs to and a sequence number taken
 * when the read started, and every finished write with one taken when the write ended. The webview
 * keeps a record only when it is for the node selected now, was read later than the one it already
 * holds, and was read after the last write ended. So a late response never replaces a newer
 * selection's record, and a read that started before a save never replaces, or is edited instead of,
 * the saved record.
 *
 * The webview and the tests both call these functions.
 */
import type { EditableRecord, PluginRecord, RecordRead } from './plugin-messages.js';
import { serviceEndpointForm } from './service-endpoint-form.js';

export interface PluginDetailState {
    readonly held: RecordRead | null;
    /** A read that started before this is out of date: a write has ended since. */
    readonly readFloor: number;
}

export const EMPTY_DETAIL_STATE: PluginDetailState = { held: null, readFloor: 0 };

/** The state after a detailLoaded message, or undefined when the message must be ignored. */
export function receiveDetail(
    state: PluginDetailState, selectedNodeId: string | null, read: RecordRead,
): PluginDetailState | undefined {
    if (read.nodeId !== selectedNodeId || read.seq < state.readFloor) return undefined;
    if (state.held && read.seq <= state.held.seq) return undefined;
    return { ...state, held: read };
}

/** A write ended at `settledSeq`: a record read before then is dropped, and any still on its way is refused. */
export function writeSettled(state: PluginDetailState, settledSeq: number): PluginDetailState {
    const readFloor = Math.max(state.readFloor, settledSeq);
    return { held: state.held && state.held.seq >= readFloor ? state.held : null, readFloor };
}

/** The record as one the panel has an edit form for, or undefined: a locked managed record, or no form. */
export function editableRecord(record: PluginRecord): EditableRecord | undefined {
    switch (record.kind) {
        case 'step':
        case 'image':
            return record.detail.isManaged && !record.detail.isCustomizable ? undefined : record;
        case 'serviceEndpoint':
            return serviceEndpointForm(record.detail) ? record : undefined;
        case 'other':
            return undefined;
    }
}

/** What the detail pane's Update action opens when clicked: the record held for the node selected now. */
export function editSource(state: PluginDetailState, selectedNodeId: string | null): RecordRead<EditableRecord> | undefined {
    if (!state.held || state.held.nodeId !== selectedNodeId) return undefined;
    const record = editableRecord(state.held.record);
    return record && { ...state.held, record };
}
