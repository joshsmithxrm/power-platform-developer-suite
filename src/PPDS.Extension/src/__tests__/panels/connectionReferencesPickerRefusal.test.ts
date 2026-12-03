import { afterEach, describe, expect, it, vi } from 'vitest';
import type * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { ConnectionReferencesPanel } from '../../panels/ConnectionReferencesPanel.js';

const host = vi.hoisted(() => ({ panels: [] as any[] }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1 },
    ProgressLocation: { Notification: 15 },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/') },
    env: { clipboard: { writeText: vi.fn() }, openExternal: vi.fn() },
    window: {
        showInformationMessage: vi.fn(),
        showWarningMessage: vi.fn(),
        withProgress: (_options: unknown, task: (progress: unknown, token: unknown) => unknown) =>
            task({}, { onCancellationRequested: () => ({ dispose: vi.fn() }) }),
        createWebviewPanel: vi.fn(() => {
            const panel = {
                reveal: vi.fn(), dispose: vi.fn(), title: '', onDidDispose: vi.fn(() => ({ dispose: vi.fn() })),
                webview: {
                    asWebviewUri: (uri: string) => uri, cspSource: 'test:', postMessage: vi.fn(),
                    onDidReceiveMessage: vi.fn(() => ({ dispose: vi.fn() })),
                },
            };
            host.panels.push(panel);
            return panel;
        }),
    },
}));
vi.mock('../../panels/environmentPicker.js', () => ({ getEnvironmentPickerHtml: () => '', showContextPicker: vi.fn() }));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));

const panels: { dispose(): void }[] = [];
afterEach(() => {
    for (const panel of panels.splice(0)) panel.dispose();
    host.panels.length = 0;
    vi.resetAllMocks();
});

const posted = () => host.panels.at(-1).webview.postMessage.mock.calls.map((call: any[]) => call[0]);

// #1827: when the daemon refuses connections/list, the open picker is told why instead of staying on its spinner.
describe('Connection References picker: a refused connection list', () => {
    it('posts connectionsLoadFailed for the picker that asked, with the daemon\'s message', async () => {
        const daemon = {
            onDidReconnect: vi.fn(() => ({ dispose: vi.fn() })),
            authList: vi.fn().mockResolvedValue({ profiles: [] }),
            envList: vi.fn().mockResolvedValue({ environments: [] }),
            envConfigGet: vi.fn().mockResolvedValue({}),
            connectionReferencesList: vi.fn().mockResolvedValue({ references: [], totalCount: 0 }),
            connectionsList: vi.fn().mockRejectedValue(new Error('environment ID is not known')),
        };
        const panel: any = ConnectionReferencesPanel.show(
            {} as vscode.Uri, daemon as unknown as DaemonClient, 'https://b.crm.dynamics.com', 'B');
        panels.push(panel);

        await panel.handleMessage({ command: 'requestConnections', logicalName: 'cr_test', connectorId: null });

        expect(posted().filter((m: any) => m.command === 'connectionsLoadFailed')).toEqual([
            { command: 'connectionsLoadFailed', logicalName: 'cr_test', message: 'Failed to load connections: environment ID is not known' },
        ]);
        expect(posted().filter((m: any) => m.command === 'connectionsLoaded')).toEqual([]);
    });
});
