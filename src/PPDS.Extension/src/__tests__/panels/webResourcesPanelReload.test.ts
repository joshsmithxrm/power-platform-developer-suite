import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { WebResourcesPanel } from '../../panels/WebResourcesPanel.js';

const host = vi.hoisted(() => ({ post: vi.fn() }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1 },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/') },
    window: {
        showWarningMessage: async (_question: string, _options: unknown, ...buttons: string[]) => buttons[0],
        createWebviewPanel: vi.fn(() => ({
            reveal: vi.fn(), dispose: vi.fn(), title: '', onDidDispose: () => ({ dispose: vi.fn() }),
            webview: { asWebviewUri: (uri: string) => uri, cspSource: 'test:', postMessage: host.post, onDidReceiveMessage: () => ({ dispose: vi.fn() }) },
        })),
    },
}));
vi.mock('../../panels/environmentPicker.js', () => ({ getEnvironmentPickerHtml: () => '', showContextPicker: vi.fn() }));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));
// The question before a write has its own tests (protectedWrites.test.ts).
vi.mock('../../utils/confirmedWrite.js', () => ({
    askToWrite: async () => true,
    sendWrite: (_target: unknown, _question: string, _button: string, send: (confirm: string) => unknown) => send('confirmed'),
    describeWriteError: String,
}));

const BEFORE = '2026-01-01T00:00:00Z';
const AFTER = '2026-02-02T00:00:00Z';

let panel: any;
let modifiedOn: string;
let saved: () => void;
let reconnected: () => void;
beforeEach(() => { vi.clearAllMocks(); modifiedOn = BEFORE; });
afterEach(() => panel?.dispose());

const posted = () => host.post.mock.calls.map(c => c[0]);
const shown = () => posted().filter(m => m.command === 'webResourcesLoaded').map(m => m.resources[0].modifiedOn);

async function openPanel() {
    const publish = async () => { modifiedOn = AFTER; return { publishedCount: 1 }; };
    const daemon = {
        onDidReconnect: (fn: () => void) => { reconnected = fn; return { dispose: vi.fn() }; },
        webResourcesList: async () => ({ resources: [{ id: 'wr-1', name: 'app.js', modifiedOn }], totalCount: 1 }),
        webResourcesPublish: publish,
        webResourcesPublishAll: publish,
    };
    const provider = { onDidSaveWebResource: (fn: () => void) => { saved = fn; return { dispose: vi.fn() }; }, registerEnvironment: vi.fn() };
    const context = { globalState: { get: (_key: string, fallback: unknown) => fallback, update: vi.fn() } };
    panel = WebResourcesPanel.show({} as vscode.Uri, daemon as unknown as DaemonClient, context as unknown as vscode.ExtensionContext,
        'https://a.crm.dynamics.com', 'A', provider as never, 'main');
    await panel.handleMessage({ command: 'refresh' });
    expect(shown()).toEqual([BEFORE]);
}

describe('Web Resources reads its list again', () => {
    it.each([
        ['after Publish', () => panel.handleMessage({ command: 'publishSelected', ids: ['wr-1'] })],
        ['after Publish All', () => panel.handleMessage({ command: 'publishAll' })],
        ['after a save or publish in the editor', () => { modifiedOn = AFTER; saved(); }],
        ['after the daemon reconnected', () => { modifiedOn = AFTER; reconnected(); }],
    ])('%s', async (_when, change) => {
        await openPanel();
        await change();
        await vi.waitFor(() => expect(shown()).toEqual([BEFORE, AFTER]));
    });

    it('and keeps the result of Publish on screen, after the new list', async () => {
        await openPanel();
        await panel.handleMessage({ command: 'publishSelected', ids: ['wr-1'] });
        expect(posted().at(-1)).toEqual({ command: 'publishResult', count: 1 });
    });
});
