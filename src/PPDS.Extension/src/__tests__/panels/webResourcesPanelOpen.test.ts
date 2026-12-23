import { afterEach, describe, expect, it, vi } from 'vitest';
import type * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { WebResourcesPanel } from '../../panels/WebResourcesPanel.js';
import { WebResourceFileSystemProvider } from '../../providers/WebResourceFileSystemProvider.js';

const host = vi.hoisted(() => ({ error: vi.fn(), openDocument: vi.fn(), showDocument: vi.fn() }));
vi.mock('vscode', () => {
    const disposable = () => ({ dispose: vi.fn() });
    return {
        ViewColumn: { One: 1 },
        Uri: {
            joinPath: (...parts: unknown[]) => parts.join('/'),
            parse: (text: string) => ({ toString: () => text, path: text, query: '' }),
            from: (parts: { path: string; query?: string }) => ({ ...parts, query: parts.query ?? '', toString: () => parts.path }),
        },
        EventEmitter: class { event = disposable; fire = vi.fn(); dispose = vi.fn(); },
        FileType: { File: 1 },
        FileChangeType: { Changed: 1 },
        // As VS Code does: an address becomes the text of the error.
        FileSystemError: class extends Error {
            static FileNotFound = (messageOrUri: unknown) => new this(String(messageOrUri));
            static Unavailable = (messageOrUri: unknown) => new this(String(messageOrUri));
        },
        env: { clipboard: { writeText: vi.fn() }, openExternal: vi.fn() },
        languages: { setTextDocumentLanguage: vi.fn() },
        workspace: {
            textDocuments: [],
            openTextDocument: host.openDocument,
            onDidChangeTextDocument: disposable, onDidCloseTextDocument: disposable, onDidSaveTextDocument: disposable,
        },
        window: {
            showInformationMessage: vi.fn(),
            showErrorMessage: host.error,
            showTextDocument: host.showDocument,
            createWebviewPanel: vi.fn(() => ({
                reveal: vi.fn(), dispose: vi.fn(), title: '', onDidDispose: vi.fn(disposable),
                webview: { asWebviewUri: (uri: string) => uri, cspSource: 'test:', postMessage: vi.fn(), onDidReceiveMessage: vi.fn(disposable) },
            })),
        },
    };
});
vi.mock('../../panels/environmentPicker.js', () => ({ getEnvironmentPickerHtml: () => '', showContextPicker: vi.fn() }));

const ENV = 'https://a.crm.dynamics.com';
const opened: { dispose(): void }[] = [];

afterEach(() => {
    for (const item of opened.splice(0)) item.dispose();
    vi.clearAllMocks();
});

function openPanel(webResourcesGet: ReturnType<typeof vi.fn>) {
    const daemon = {
        onDidReconnect: vi.fn(() => ({ dispose: vi.fn() })),
        profilesInvalidate: vi.fn().mockResolvedValue({ profileName: 'B', invalidated: true }),
        webResourcesGet,
    };
    const context = { globalState: { get: (_key: string, fallback: unknown) => fallback } } as unknown as vscode.ExtensionContext;
    const provider = new WebResourceFileSystemProvider(daemon as unknown as DaemonClient);
    const panel: any = WebResourcesPanel.show({} as vscode.Uri, daemon as unknown as DaemonClient, context, ENV, 'Env A', provider, 'B');
    panel.environmentId = 'env-1';
    opened.push(panel, provider);
    return { daemon, open: () => panel.handleMessage({ command: 'openWebResource', id: 'wr-1', name: 'app.js', isTextType: true, webResourceType: 3 }) };
}

/** GH #2097: the click did nothing, and the reason was only in the console. */
describe('Opening a web resource that cannot be read', () => {
    it('shows the reason and opens nothing', async () => {
        const { daemon, open } = openPanel(vi.fn().mockRejectedValue(new Error('Dataverse did not answer in time.')));

        await open();

        expect(host.error).toHaveBeenCalledExactlyOnceWith('Could not open "app.js": Dataverse did not answer in time.');
        expect(daemon.profilesInvalidate).not.toHaveBeenCalled();
        expect(host.openDocument).not.toHaveBeenCalled();
    });

    it('says that it no longer exists, and does not show its address', async () => {
        const { open } = openPanel(vi.fn().mockResolvedValue({}));

        await open();

        expect(host.error).toHaveBeenCalledExactlyOnceWith(
            'Could not open "app.js": "app.js" no longer exists in this environment. Refresh the list of web resources.');
        expect(host.openDocument).not.toHaveBeenCalled();
    });

    it('offers to sign in again, for the profile of the panel, and says why when that does not help', async () => {
        const { daemon, open } = openPanel(vi.fn().mockRejectedValue(new Error('token expired')));
        host.error.mockResolvedValueOnce('Re-authenticate');

        await open();

        expect(daemon.profilesInvalidate).toHaveBeenCalledExactlyOnceWith('B');
        expect(host.error.mock.calls.map((call: unknown[]) => call[0])).toEqual(['Session expired. Re-authenticate?', 'Could not open "app.js": token expired']);
        expect(host.openDocument).not.toHaveBeenCalled();
    });

    it('opens it after signing in again', async () => {
        const content = { resource: { id: 'wr-1', name: 'app.js', webResourceType: 3, content: 'x', modifiedOn: '2026-01-01T00:00:00Z' } };
        const { open } = openPanel(vi.fn().mockRejectedValueOnce(new Error('token expired')).mockResolvedValueOnce(content).mockResolvedValue(content));
        host.error.mockResolvedValueOnce('Re-authenticate');
        host.openDocument.mockResolvedValue({ languageId: 'javascript' });

        await open();

        expect(host.error).toHaveBeenCalledTimes(1);
        expect(host.openDocument).toHaveBeenCalledTimes(1);
    });
});
