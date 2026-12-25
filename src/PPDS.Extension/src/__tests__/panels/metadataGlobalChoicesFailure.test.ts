import { afterEach, expect, it, vi } from 'vitest';
import type * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { MetadataBrowserPanel } from '../../panels/MetadataBrowserPanel.js';

const host = vi.hoisted(() => ({ post: vi.fn(), message: vi.fn() }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1 },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/') },
    window: {
        showErrorMessage: host.message, showWarningMessage: host.message,
        createWebviewPanel: vi.fn(() => ({
            reveal: vi.fn(), dispose: vi.fn(), title: '', onDidDispose: () => ({ dispose: vi.fn() }),
            webview: { asWebviewUri: (uri: string) => uri, cspSource: 'test:', postMessage: host.post, onDidReceiveMessage: () => ({ dispose: vi.fn() }) },
        })),
    },
}));
vi.mock('../../panels/environmentPicker.js', () => ({ getEnvironmentPickerHtml: () => '', showContextPicker: vi.fn() }));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: host.message }));

let panel: any;
afterEach(() => panel?.dispose());

it('sends the reason when the global choices could not be read, and keeps the tables', async () => {
    const daemon = {
        onDidReconnect: () => ({ dispose: vi.fn() }),
        metadataEntities: vi.fn().mockResolvedValue({ entities: [], intersectHiddenCount: 0 }),
        metadataGlobalOptionSets: vi.fn().mockRejectedValue(new Error('Dataverse did not answer in time.')),
    };
    panel = MetadataBrowserPanel.show({} as vscode.Uri, daemon as unknown as DaemonClient, 'https://a.crm.dynamics.com', 'A');
    await panel.handleMessage({ command: 'refresh' });

    await vi.waitFor(() => expect(host.post).toHaveBeenCalledWith(
        { command: 'globalChoicesLoaded', choices: [], error: 'Dataverse did not answer in time.' }));
    expect(host.post).toHaveBeenCalledWith(expect.objectContaining({ command: 'entitiesLoaded' }));
    // This message would clear the open detail tab.
    expect(host.post).not.toHaveBeenCalledWith(expect.objectContaining({ command: 'error' }));
});
