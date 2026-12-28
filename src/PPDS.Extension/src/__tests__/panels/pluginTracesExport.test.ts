import { afterEach, expect, it, vi } from 'vitest';
import type * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { PluginTracesPanel } from '../../panels/PluginTracesPanel.js';

const host = vi.hoisted(() => ({ writeText: vi.fn(), post: vi.fn() }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1 },
    ThemeIcon: class {},
    CancellationTokenSource: class { token = {}; cancel = vi.fn(); dispose = vi.fn(); },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/') },
    env: { clipboard: { writeText: host.writeText } },
    window: {
        showInformationMessage: vi.fn(),
        createWebviewPanel: () => ({
            reveal: vi.fn(), dispose: vi.fn(), title: '', onDidDispose: () => ({ dispose: vi.fn() }),
            webview: { asWebviewUri: (uri: string) => uri, cspSource: 'test:', postMessage: host.post, onDidReceiveMessage: () => ({ dispose: vi.fn() }) },
        }),
    },
}));
vi.mock('../../panels/environmentPicker.js', () => ({ getEnvironmentPickerHtml: () => '', getEnvironmentButtonHtml: () => '', showContextPicker: vi.fn() }));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));

let panel: any;
afterEach(() => { panel.dispose(); });

it('exports an empty duration for a trace without one, and 0ms for one that took no time', async () => {
    // The daemon leaves out every field that has no value.
    const trace = { typeName: 'A', mode: 'Synchronous', operationType: 'Plugin', depth: 1, createdOn: '2026-12-23T10:00:00Z', hasException: false };
    const daemon = {
        onDidReconnect: () => ({ dispose: vi.fn() }),
        onDidChangeState: () => ({ dispose: vi.fn() }),
        pluginTracesList: async () => ({ traces: [{ ...trace, id: '1' }, { ...trace, id: '2', durationMs: 0, executionStartTime: '2026-12-23T09:59:42.087Z', stepStage: 20 }], totalCount: 7 }),
        pluginTracesTraceLevel: async () => ({ level: 'All', levelValue: 2 }),
    } as unknown as DaemonClient;
    panel = PluginTracesPanel.show('test:' as unknown as vscode.Uri, daemon, 'https://a.crm.dynamics.com', 'Env A');
    await panel.handleMessage({ command: 'refresh' });

    await panel.handleMessage({ command: 'exportTraces', format: 'clipboard' });

    expect(host.writeText.mock.calls[0][0].split('\n')).toEqual([
        'Time,Plugin,Entity,Message,Mode,Duration,Status,Started,Stage of the step,Depth,Correlation ID',
        '2026-12-23T10:00:00Z,A,,,Synchronous,,Success,,,1,',
        '2026-12-23T10:00:00Z,A,,,Synchronous,0ms,Success,2026-12-23T09:59:42.087Z,Pre-operation,1,',
    ]);
    // The page can hold fewer traces than there are, and the export says so.
    expect(host.post).toHaveBeenLastCalledWith({ command: 'notice', text: 'Copied the 2 traces loaded here of 7, as CSV.' });
});
