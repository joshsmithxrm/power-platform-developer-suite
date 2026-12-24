import { afterEach, expect, it, vi } from 'vitest';
import type * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { PluginTracesPanel } from '../../panels/PluginTracesPanel.js';

const host = vi.hoisted(() => ({ post: vi.fn(), ask: vi.fn() }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1 },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/') },
    window: {
        showErrorMessage: host.ask,
        createWebviewPanel: () => ({
            reveal: vi.fn(), dispose: vi.fn(), title: '', onDidDispose: () => ({ dispose: vi.fn() }),
            webview: { asWebviewUri: (uri: string) => uri, cspSource: 'test:', postMessage: host.post, onDidReceiveMessage: () => ({ dispose: vi.fn() }) },
        }),
    },
}));
vi.mock('../../panels/environmentPicker.js', () => ({ getEnvironmentPickerHtml: () => '', showContextPicker: vi.fn() }));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));

const REFUSAL = "The filter's filter.mode must be Synchronous or Asynchronous (or Sync or Async); nothing was listed.";
const pluginTracesList = vi.fn();
const daemon = { onDidReconnect: () => ({ dispose: vi.fn() }), pluginTracesList } as unknown as DaemonClient;
let panel: any;
afterEach(() => { panel.dispose(); vi.resetAllMocks(); });

it('shows why the daemon refused a filter, in place of the traces', async () => {
    panel = PluginTracesPanel.show('test:' as unknown as vscode.Uri, daemon, 'https://a.crm.dynamics.com', 'Env A');
    pluginTracesList.mockRejectedValue(new Error(REFUSAL));
    const mode = { id: '1', enabled: true, field: 'Mode', operator: 'Equals', value: 'Sideways' };

    await panel.handleMessage({ command: 'applyAdvancedFilter', query: { quickFilterIds: [], conditions: [mode] } });

    expect(pluginTracesList.mock.calls[0][0]).toEqual({ mode: 'Sideways' });
    expect(host.post).toHaveBeenLastCalledWith({ command: 'error', message: REFUSAL });
    expect(host.post).not.toHaveBeenCalledWith(expect.objectContaining({ command: 'tracesLoaded' }));
});

it('shows why a filter cannot apply and asks the daemon for nothing, also when it refreshes', async () => {
    panel = PluginTracesPanel.show('test:' as unknown as vscode.Uri, daemon, 'https://a.crm.dynamics.com', 'Env A');
    const name = (value: string) => ({ id: value, enabled: true, field: 'Plugin Name', operator: 'Contains', value });

    await panel.handleMessage({ command: 'applyAdvancedFilter', query: { quickFilterIds: [], conditions: [name('A'), name('B')] } });
    await panel.handleMessage({ command: 'refresh' });

    expect(pluginTracesList).not.toHaveBeenCalled();
    expect(host.post).toHaveBeenLastCalledWith({ command: 'error', message: expect.stringContaining('two different values for Plugin Name') });
});

it('loads more traces with the same filter, and keeps the list when that fails', async () => {
    panel = PluginTracesPanel.show('test:' as unknown as vscode.Uri, daemon, 'https://a.crm.dynamics.com', 'Env A');
    const trace = { id: '1', typeName: 'A.B', createdOn: '2026-11-25T10:00:00Z' };
    pluginTracesList.mockResolvedValue({ traces: [trace], totalCount: 1374 });
    const asked = () => pluginTracesList.mock.calls.map(([filter, top]) => [filter, top]);
    const sync = { quickFilterIds: ['sync'], conditions: [] };

    await panel.handleMessage({ command: 'applyAdvancedFilter', query: sync });
    expect(host.post).toHaveBeenCalledWith(expect.objectContaining({ command: 'tracesLoaded', totalCount: 1374, limit: 100, filtered: true }));

    host.post.mockClear();
    pluginTracesList.mockRejectedValueOnce(new Error('refused'));
    await panel.handleMessage({ command: 'loadMore' });
    expect(host.post.mock.calls).toEqual([[{ command: 'requestFailed', message: 'Failed to load more traces: refused' }]]);
    expect(panel.lastLoadedTraces).toHaveLength(1);

    host.post.mockClear();
    await panel.handleMessage({ command: 'loadMore' });
    expect(host.post).toHaveBeenCalledWith(expect.objectContaining({ command: 'tracesLoaded', limit: 600 }));
    expect(host.post).not.toHaveBeenCalledWith({ command: 'loading' });

    // A refresh keeps the longer list; another filter starts again.
    await panel.handleMessage({ command: 'refresh' });
    await panel.handleMessage({ command: 'applyAdvancedFilter', query: { quickFilterIds: [], conditions: [] } });
    expect(asked()).toEqual([[{ mode: 'Sync' }, 100], [{ mode: 'Sync' }, 600], [{ mode: 'Sync' }, 600], [{ mode: 'Sync' }, 600], [{}, 100]]);
    expect(host.post).toHaveBeenCalledWith(expect.objectContaining({ command: 'tracesLoaded', limit: 100, filtered: false }));
});

it('keeps Last Hour the last hour when the list refreshes', async () => {
    vi.useFakeTimers({ now: new Date('2026-11-25T10:00:00Z') });
    try {
        panel = PluginTracesPanel.show('test:' as unknown as vscode.Uri, daemon, 'https://a.crm.dynamics.com', 'Env A');
        await panel.handleMessage({ command: 'applyAdvancedFilter', query: { quickFilterIds: ['last-hour'], conditions: [] } });
        vi.setSystemTime(new Date('2026-11-25T12:00:00Z'));
        await panel.handleMessage({ command: 'refresh' });
        expect(pluginTracesList.mock.calls.map(([filter]) => filter)).toEqual([{ startDate: '2026-11-25T09:00:00.000Z' }, { startDate: '2026-11-25T11:00:00.000Z' }]);
    } finally {
        vi.useRealTimers();
    }
});

it('still loads more when the list is refreshed meanwhile', async () => {
    panel = PluginTracesPanel.show('test:' as unknown as vscode.Uri, daemon, 'https://a.crm.dynamics.com', 'Env A');
    const answers: (() => void)[] = [];
    pluginTracesList.mockImplementation(() => new Promise(resolve => { answers.push(() => resolve({ traces: [], totalCount: 1374 })); }));

    const more = panel.handleMessage({ command: 'loadMore' });
    const refresh = panel.handleMessage({ command: 'refresh' });
    answers.forEach(answer => answer());
    await Promise.all([more, refresh]);

    expect(pluginTracesList.mock.calls.map(([, top]) => top)).toEqual([600, 600]);
    expect(host.post).toHaveBeenCalledWith(expect.objectContaining({ command: 'tracesLoaded', limit: 600 }));
});

it('refreshes by itself only when no answer is on its way, so that a slow one gets through', async () => {
    vi.useFakeTimers();
    try {
        panel = PluginTracesPanel.show('test:' as unknown as vscode.Uri, daemon, 'https://a.crm.dynamics.com', 'Env A');
        pluginTracesList.mockImplementation(() => new Promise(resolve => { setTimeout(() => resolve({ traces: [], totalCount: 1374 }), 12_000); }));
        panel.setupAutoRefresh(5);
        const more = panel.handleMessage({ command: 'loadMore' });

        await vi.advanceTimersByTimeAsync(12_000);
        await more;
        expect(pluginTracesList).toHaveBeenCalledTimes(1);
        expect(host.post).toHaveBeenCalledWith(expect.objectContaining({ command: 'tracesLoaded', limit: 600 }));

        await vi.advanceTimersByTimeAsync(5_000);
        expect(pluginTracesList).toHaveBeenCalledTimes(2);
    } finally {
        vi.useRealTimers();
    }
});

it.each([
    ['an answer that never comes', () => new Promise(() => { /* never */ })],
    ['a sign-in question that stays open', () => Promise.reject(new Error('The token has expired'))],
])('goes on refreshing by itself after %s', async (_what, answer) => {
    vi.useFakeTimers();
    try {
        panel = PluginTracesPanel.show('test:' as unknown as vscode.Uri, daemon, 'https://a.crm.dynamics.com', 'Env A');
        host.ask.mockImplementation(() => new Promise(() => { /* nobody answers */ }));
        pluginTracesList.mockImplementationOnce(answer).mockImplementationOnce(answer).mockResolvedValue({ traces: [], totalCount: 0 });
        panel.setupAutoRefresh(5);
        void panel.handleMessage({ command: 'refresh' });

        await vi.advanceTimersByTimeAsync(115_000);
        expect(pluginTracesList).toHaveBeenCalledTimes(1);
        await vi.advanceTimersByTimeAsync(5_000);
        expect(pluginTracesList).toHaveBeenCalledTimes(2);

        // A refresh by hand does not wait, and after its answer auto refresh is back at once.
        await panel.handleMessage({ command: 'refresh' });
        await vi.advanceTimersByTimeAsync(5_000);
        expect(pluginTracesList).toHaveBeenCalledTimes(4);
    } finally {
        vi.useRealTimers();
    }
});
