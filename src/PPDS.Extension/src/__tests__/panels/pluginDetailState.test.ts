import { describe, expect, it, vi } from 'vitest';

import {
    EMPTY_DETAIL_STATE, editableRecord, editSource, receiveDetail, writeSettled,
} from '../../panels/webview/shared/plugin-detail-state.js';
import { PluginFormSession } from '../../panels/webview/shared/plugin-form-session.js';
import type { PluginRecord, PluginWrite, RecordRead } from '../../panels/webview/shared/plugin-messages.js';

const TARGET = { environmentUrl: 'https://a.crm.dynamics.com', profileName: 'dev' };
const step = (over: object = {}) => ({ kind: 'step', detail: { id: 'S', isManaged: false, isCustomizable: true, ...over } }) as PluginRecord;
const read = (nodeId: string, seq: number, record = step()): RecordRead => ({ nodeId, seq, target: TARGET, record });

describe('the record the detail pane holds', () => {
    it('is the newest read of the selected node, whatever order the answers arrive in', () => {
        const held = receiveDetail(EMPTY_DETAIL_STATE, 'S', read('S', 3))!;
        expect(editSource(held, 'S')?.seq).toBe(3);
        expect(receiveDetail(held, 'S', read('S', 2))).toBeUndefined();
        expect(receiveDetail(held, 'S', read('S', 4))?.held?.seq).toBe(4);
        expect(receiveDetail(held, 'S', read('T', 5))).toBeUndefined();
        expect(receiveDetail(EMPTY_DETAIL_STATE, null, read('S', 1))).toBeUndefined();
    });

    it('is dropped by a write that ended after it was read, and so is an older read still on its way', () => {
        const held = receiveDetail(EMPTY_DETAIL_STATE, 'S', read('S', 1))!;
        const settled = writeSettled(held, 3);
        expect(editSource(settled, 'S')).toBeUndefined();
        expect(receiveDetail(settled, 'S', read('S', 2))).toBeUndefined();
        expect(receiveDetail(settled, 'S', read('S', 4))?.held?.seq).toBe(4);
        // A read that started after the write stays, and an older result does not lower the floor.
        expect(writeSettled(receiveDetail(settled, 'S', read('S', 4))!, 2)).toMatchObject({ held: { seq: 4 }, readFloor: 3 });
    });

    it('offers an edit only for the selected node and a record with a form', () => {
        const held = receiveDetail(EMPTY_DETAIL_STATE, 'S', read('S', 1))!;
        expect(editSource(held, 'T')).toBeUndefined();
        expect(editableRecord(step({ isManaged: true, isCustomizable: false }))).toBeUndefined();
        expect(editableRecord(step({ isManaged: true, isCustomizable: true }))).toBeDefined();
        expect(editableRecord({ kind: 'other', detail: {} })).toBeUndefined();
    });
});

describe('an open form', () => {
    const WRITE: PluginWrite = { command: 'updateStep', id: 'S', currentName: 'S', changes: { name: 'T' } };

    function open(editing?: { nodeId: string; seq: number }) {
        const view = { setState: vi.fn(), showMessage: vi.fn(), close: vi.fn() };
        const post = vi.fn();
        const session = new PluginFormSession({ target: TARGET, editing }, view, post);
        const state = () => view.setState.mock.calls.at(-1)?.[0];
        return { view, post, session, state, requestId: () => post.mock.calls.at(-1)![0].requestId as number };
    }

    it('sends the write once, to the target it was opened for, and closes when it is saved', async () => {
        const { session, post, view, state, requestId } = open();
        await session.submit(() => WRITE);
        await session.submit(() => WRITE); // a second click while the first is on its way
        expect(post.mock.calls).toEqual([[{ ...WRITE, target: TARGET, requestId: expect.any(Number) }]]);
        expect(state()).toBe('busy');
        expect(session.settle({ requestId: requestId(), ok: true })).toBe(true);
        expect(view.close).toHaveBeenCalledOnce();
    });

    it('stays open with the reason when the write is refused, and can be sent again', async () => {
        const { session, post, view, state, requestId } = open({ nodeId: 'S', seq: 1 });
        await session.submit(() => WRITE);
        const first = requestId();
        expect(session.settle({ requestId: first, ok: false, message: 'The name is taken.', settledSeq: 2 })).toBe(true);
        expect(view.close).not.toHaveBeenCalled();
        expect(view.showMessage).toHaveBeenLastCalledWith('The name is taken.');
        expect(state()).toBe('ready');
        await session.submit(() => WRITE);
        expect(post).toHaveBeenCalledTimes(2);
        expect(requestId()).toBeGreaterThan(first);
    });

    it('shows what to correct and sends nothing when the form is not complete', async () => {
        const { session, post, view, state } = open();
        await session.submit(() => { throw new Error('Enter a message.'); });
        expect(view.showMessage).toHaveBeenLastCalledWith('Enter a message.');
        expect(state()).toBe('ready');
        expect(post).not.toHaveBeenCalled();
    });

    it('sends nothing when it was closed while its file was read', async () => {
        const { session, post } = open();
        const submitting = session.submit(async () => { session.abandon(); return WRITE; });
        await submitting;
        expect(post).not.toHaveBeenCalled();
    });

    it('ignores another form\'s result, unless that write makes its own record out of date', async () => {
        const { session, view, state, post } = open({ nodeId: 'S', seq: 5 });
        expect(session.settle({ requestId: -1, ok: true, settledSeq: 4 })).toBe(false);
        expect(view.setState).not.toHaveBeenCalled();
        expect(session.settle({ requestId: -1, ok: true, settledSeq: 6 })).toBe(false);
        expect(state()).toBe('outdated');
        expect(view.showMessage).toHaveBeenLastCalledWith('An earlier change was saved after this form opened. Close it and open it again.');
        await session.submit(() => WRITE);
        expect(post).not.toHaveBeenCalled();
    });
});
