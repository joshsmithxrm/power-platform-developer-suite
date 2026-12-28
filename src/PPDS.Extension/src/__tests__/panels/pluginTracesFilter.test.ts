import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type * as vscode from 'vscode';
import { ResponseError } from 'vscode-jsonrpc/node';

import type { DaemonClient } from '../../daemonClient.js';
import { PluginTracesPanel } from '../../panels/PluginTracesPanel.js';
import { NO_FILTER, type TraceFilterView } from '../../panels/webview/shared/trace-filter.js';

// What the list asks the daemon for, and what the page keeps while it waits or when the answer is a failure.

const host = vi.hoisted(() => ({ post: vi.fn(), cancelled: [] as object[] }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1 },
    ThemeIcon: class {},
    CancellationTokenSource: class { token = {}; cancel = () => { host.cancelled.push(this.token); }; dispose = vi.fn(); },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/') },
    window: {
        createWebviewPanel: () => ({
            reveal: vi.fn(), dispose: vi.fn(), title: '', onDidDispose: () => ({ dispose: vi.fn() }),
            webview: { asWebviewUri: (uri: string) => uri, cspSource: 'test:', postMessage: host.post, onDidReceiveMessage: () => ({ dispose: vi.fn() }) },
        }),
    },
}));
vi.mock('../../panels/environmentPicker.js', () => ({ getEnvironmentPickerHtml: () => '', getEnvironmentButtonHtml: () => '', showContextPicker: vi.fn() }));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));

const REFUSAL = "The filter's filter.startDate must be a date; nothing was listed.";
const pluginTracesList = vi.fn();
const daemon = {
    onDidReconnect: () => ({ dispose: vi.fn() }), onDidChangeState: () => ({ dispose: vi.fn() }), state: 'ready', pluginTracesList,
    pluginTracesTraceLevel: () => new Promise(() => { /* not what is tested here */ }),
} as unknown as DaemonClient;
const trace = { id: '1', typeName: 'A.B', createdOn: '2026-11-25T10:00:00Z', depth: 1 };
const setFilter = (part: Partial<TraceFilterView>) => panel.handleMessage({ command: 'setFilter', filter: { ...NO_FILTER, ...part } });
const posted = (command: string) => host.post.mock.calls.map(([message]) => message).filter(message => message.command === command);
const asked = () => pluginTracesList.mock.calls.map(([filter, top]) => [filter, top]);

let panel: any;
beforeEach(() => {
    panel = PluginTracesPanel.show('test:' as unknown as vscode.Uri, daemon, 'https://a.crm.dynamics.com', 'Env A');
    pluginTracesList.mockResolvedValue({ traces: [trace], totalCount: 1374 });
});
afterEach(() => {
    panel.dispose();
    host.cancelled.length = 0;
    vi.useRealTimers();
    vi.resetAllMocks();
});

it('asks for the filter in the environment of the panel, and shows why the daemon refused it', async () => {
    pluginTracesList.mockRejectedValue(new Error(REFUSAL));
    await setFilter({ exceptions: true, slow: true });

    expect(pluginTracesList.mock.calls[0].slice(0, 3)).toEqual([{ hasException: true, minDurationMs: 1000 }, 100, 'https://a.crm.dynamics.com']);
    expect(host.post).toHaveBeenLastCalledWith({ command: 'loadFailed', failure: { kind: 'failed', message: REFUSAL } });
    expect(posted('tracesLoaded')).toEqual([]);
});

it('loads more traces with the same filter, and keeps the list when that fails', async () => {
    await setFilter({ exceptions: true });
    expect(posted('tracesLoaded').at(-1)).toMatchObject({ totalCount: 1374, totalIsUnknown: false, limit: 100 });
    expect(posted('loading').at(-1)).toMatchObject({ keepRows: false });

    pluginTracesList.mockRejectedValueOnce(new Error('refused'));
    await panel.handleMessage({ command: 'loadMore' });
    expect(posted('loading').at(-1)).toMatchObject({ keepRows: true });
    expect(posted('loadFailed')).toEqual([{ command: 'loadFailed', failure: { kind: 'failed', message: 'refused' } }]);
    expect(panel.traces).toHaveLength(1);

    // Asking again asks for the same 200, not for 300. A refresh keeps the longer list, and another filter starts anew.
    await panel.handleMessage({ command: 'loadMore' });
    await panel.handleMessage({ command: 'refresh' });
    await setFilter({});
    const exceptions = { hasException: true };
    expect(asked()).toEqual([[exceptions, 100], [exceptions, 200], [exceptions, 200], [exceptions, 200], [undefined, 100]]);
    expect(posted('tracesLoaded').map(message => message.limit)).toEqual([100, 200, 200, 100]);
});

it('says so when Dataverse gave no total', async () => {
    pluginTracesList.mockResolvedValue({ traces: [trace], totalCount: 1, totalIsUnknown: true, stepsRead: true });
    await panel.handleMessage({ command: 'refresh' });
    expect(posted('tracesLoaded')[0]).toMatchObject({ totalIsUnknown: true, stepsRead: true });
});

it('keeps the last hour the last hour when the list refreshes', async () => {
    vi.useFakeTimers({ now: new Date('2026-11-25T10:00:00Z') });
    await setFilter({ since: '1h' });
    vi.setSystemTime(new Date('2026-11-25T12:00:00Z'));
    await panel.handleMessage({ command: 'refresh' });
    expect(asked().map(([filter]) => filter)).toEqual([{ startDate: '2026-11-25T09:00:00.000Z' }, { startDate: '2026-11-25T11:00:00.000Z' }]);
});

it('still loads more when the list is refreshed meanwhile', async () => {
    const answers: (() => void)[] = [];
    pluginTracesList.mockImplementation(() => new Promise(resolve => { answers.push(() => resolve({ traces: [], totalCount: 1374 })); }));
    const more = panel.handleMessage({ command: 'loadMore' });
    const refresh = panel.handleMessage({ command: 'refresh' });
    answers.forEach(answer => answer());
    await Promise.all([more, refresh]);

    expect(asked().map(([, top]) => top)).toEqual([200, 200]);
    expect(posted('tracesLoaded').map(message => message.limit)).toEqual([200]);
});

it('cancels the request itself, and says that it was cancelled', async () => {
    let fail!: (error: unknown) => void;
    pluginTracesList.mockImplementation(() => new Promise((_resolve, reject) => { fail = reject; }));
    const loading = panel.handleMessage({ command: 'refresh' });
    await panel.handleMessage({ command: 'cancelLoad' });
    expect(host.cancelled).toEqual([pluginTracesList.mock.calls[0][4]]);
    fail(new ResponseError(-32800, 'The operation was cancelled.')); // What the daemon answers a cancelled request with.
    await loading;
    expect(posted('loadFailed')).toEqual([{ command: 'loadFailed', failure: { kind: 'cancelled' } }]);
});

describe('auto refresh', () => {
    beforeEach(async () => {
        await panel.handleMessage({ command: 'refresh' });
        pluginTracesList.mockClear();
        vi.useFakeTimers();
        await panel.handleMessage({ command: 'setAutoRefresh', intervalSeconds: 5 });
    });

    it('waits while an answer is on its way, so that a slow one gets through', async () => {
        pluginTracesList.mockImplementation(() => new Promise(resolve => { setTimeout(() => resolve({ traces: [], totalCount: 1374 }), 12_000); }));
        const more = panel.handleMessage({ command: 'loadMore' });
        await vi.advanceTimersByTimeAsync(12_000);
        await more;
        expect(pluginTracesList).toHaveBeenCalledTimes(1);
        expect(posted('tracesLoaded').at(-1)).toMatchObject({ limit: 200 });

        await vi.advanceTimersByTimeAsync(5_000);
        expect(pluginTracesList).toHaveBeenCalledTimes(2);
    });

    it('goes on after an answer that never comes', async () => {
        pluginTracesList.mockImplementationOnce(() => new Promise(() => { /* never */ }));
        void panel.handleMessage({ command: 'refresh' });
        await vi.advanceTimersByTimeAsync(115_000);
        expect(pluginTracesList).toHaveBeenCalledTimes(1);
        await vi.advanceTimersByTimeAsync(5_000);
        expect(pluginTracesList).toHaveBeenCalledTimes(2);
    });

    it('asks nothing while the page shows a failure in place of a list', async () => {
        pluginTracesList.mockRejectedValueOnce(new Error('refused'));
        await setFilter({ exceptions: true });
        await vi.advanceTimersByTimeAsync(20_000);
        expect(pluginTracesList).toHaveBeenCalledTimes(1);
    });
});
