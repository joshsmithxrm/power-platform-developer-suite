import { afterEach, describe, expect, it, vi } from 'vitest';
import type * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { QueryPanel } from '../../panels/QueryPanel.js';
import { SolutionsPanel } from '../../panels/SolutionsPanel.js';
import { WebResourcesPanel } from '../../panels/WebResourcesPanel.js';
import type { WebResourceFileSystemProvider } from '../../providers/WebResourceFileSystemProvider.js';
import type { ProfileInfo } from '../../types.js';

// #1727: a panel opened from an environment node uses the node's profile, not the active one.
// #1826: a panel's environment id belongs to the panel's own URL, never to the active profile's
// saved environment, so two panels on different environments never share an id.

const host = vi.hoisted(() => ({ panels: [] as any[] }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1 },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/') },
    env: { clipboard: { writeText: vi.fn() }, openExternal: vi.fn() },
    window: {
        showInformationMessage: vi.fn(), showWarningMessage: vi.fn(), showErrorMessage: vi.fn(),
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
    workspace: { getConfiguration: () => ({ get: (_key: string, fallback: unknown) => fallback }) },
}));
vi.mock('../../panels/environmentPicker.js', () => ({ getEnvironmentPickerHtml: () => '', showContextPicker: vi.fn() }));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));
vi.mock('../../commands/queryHistoryCommand.js', () => ({ showQueryHistory: vi.fn() }));

const X = 'https://x.crm.dynamics.com';
const Y = 'https://y.crm.dynamics.com';

function profile(overrides: Partial<ProfileInfo>): ProfileInfo {
    return {
        index: 1, name: 'main', identity: 'u@contoso.com', authMethod: 'DeviceCode', cloud: 'Public',
        environment: null, isActive: false, createdAt: null, lastUsedAt: null, ...overrides,
    };
}

/** Active profile "main" with saved environment Y (id-y); profile "test-b" with saved environment X (id-x-saved). */
const PROFILES = [
    profile({ index: 1, name: 'main', isActive: true, environment: { url: Y, displayName: 'Y Org', environmentId: 'id-y' } }),
    profile({ index: 2, name: 'test-b', environment: { url: X, displayName: 'X Org', environmentId: 'id-x-saved' } }),
];

function daemonFor(environments: { apiUrl: string; environmentId: string }[] = [{ apiUrl: X, environmentId: 'id-x' }, { apiUrl: Y, environmentId: 'id-y' }]) {
    return {
        onDidReconnect: vi.fn(() => ({ dispose: vi.fn() })),
        authList: vi.fn().mockResolvedValue({ activeProfile: 'main', profiles: PROFILES }),
        envList: vi.fn().mockResolvedValue({ environments: environments.map(e => ({ ...e, url: null, friendlyName: e.apiUrl })) }),
        envConfigGet: vi.fn().mockResolvedValue({}),
        solutionsList: vi.fn().mockResolvedValue({ solutions: [] }),
        webResourcesList: vi.fn().mockResolvedValue({ resources: [], totalCount: 0 }),
        querySql: vi.fn().mockResolvedValue({ success: true, columns: [], records: [], count: 0, moreRecords: false, pagingCookie: null, executionTimeMs: 1 }),
    };
}

const opened: { dispose(): void }[] = [];
afterEach(() => {
    for (const panel of opened.splice(0)) panel.dispose();
    host.panels.length = 0;
    vi.clearAllMocks();
});

const uri = 'test:' as unknown as vscode.Uri;
const context = { globalState: { get: (_key: string, fallback: unknown) => fallback, update: vi.fn() } } as unknown as vscode.ExtensionContext;

async function ready(panel: any): Promise<any> {
    opened.push(panel);
    await panel.handleMessage({ command: 'ready' });
    return panel;
}

describe('a panel keeps the exact profile it was opened for (#2156)', () => {
    const identity = 'a1'.repeat(32);
    const shown = profile({ index: 2, name: 'test-b', profileIdentity: identity, environment: { url: X, displayName: 'X Org', environmentId: 'id-x-saved' } });

    it.each([
        ['for a tree node', `test-b#${identity}`, false],
        ['for the active profile', undefined, true],
    ])('sends the identity with its requests and shows only the name, opened %s', async (_how, preset, isActive) => {
        const daemon = daemonFor();
        daemon.authList.mockResolvedValue({ activeProfile: 'test-b', profiles: [{ ...shown, isActive }] });
        await ready(SolutionsPanel.show(uri, daemon as unknown as DaemonClient, X, 'X Org', preset));

        expect(daemon.solutionsList.mock.calls[0]).toContain(`test-b#${identity}`);
        const panel = host.panels[0];
        expect(panel.title).toContain('test-b \u00B7 X Org');
        const texts = [panel.title, ...panel.webview.postMessage.mock.calls.map((call: unknown[]) => JSON.stringify(call[0]))];
        expect(texts.join('\n')).toContain('"profileName":"test-b"');
        expect(texts.join('\n')).not.toContain(identity);
    });
});

describe('a panel opened for an environment (#1826)', () => {
    it('takes its environment id from its own URL, not from the active profile\'s saved environment', async () => {
        const daemon = daemonFor();
        const panel = await ready(SolutionsPanel.show(uri, daemon as unknown as DaemonClient, X, 'X Org'));
        expect(panel.environmentId).toBe('id-x');
        expect(panel.environmentUrl).toBe(X);
    });

    it('selects the exact organization path when the saved target differs only by case', async () => {
        const saved = 'https://org.example.invalid:8443/OrgA';
        const target = 'https://org.example.invalid:8443/orga';
        const daemon = daemonFor([
            { apiUrl: saved, environmentId: 'saved-id' },
            { apiUrl: target + '/', environmentId: 'panel-id' },
        ]);
        daemon.authList.mockResolvedValue({
            activeProfile: 'main',
            profiles: [profile({ isActive: true, environment: { url: saved, displayName: 'Saved', environmentId: 'saved-id' } })],
        });
        const panel = await ready(SolutionsPanel.show(uri, daemon as unknown as DaemonClient, target, 'Target'));
        expect(panel.environmentId).toBe('panel-id');
    });

    it('carries no id rather than another environment\'s when its own cannot be resolved', async () => {
        const daemon = daemonFor([{ apiUrl: Y, environmentId: 'id-y' }]);
        const panel = await ready(SolutionsPanel.show(uri, daemon as unknown as DaemonClient, X, 'X Org'));
        expect(panel.environmentId).toBeNull();
    });

    it('carries no id rather than guess when two listed environments share its URL with different ids', async () => {
        const daemon = daemonFor([{ apiUrl: X, environmentId: 'id-x' }, { apiUrl: `${X}/`, environmentId: 'id-x-other' }]);
        const panel = await ready(SolutionsPanel.show(uri, daemon as unknown as DaemonClient, X, 'X Org'));
        expect(panel.environmentId).toBeNull();
    });

    it('resolves the id when the same environment is listed twice', async () => {
        const daemon = daemonFor([{ apiUrl: X, environmentId: 'id-x' }, { apiUrl: X, environmentId: 'id-x' }]);
        const panel = await ready(SolutionsPanel.show(uri, daemon as unknown as DaemonClient, X, 'X Org'));
        expect(panel.environmentId).toBe('id-x');
    });

    it('still uses the saved id when the panel is on the profile\'s saved environment', async () => {
        const daemon = daemonFor();
        const panel = await ready(SolutionsPanel.show(uri, daemon as unknown as DaemonClient, `${Y}/`, 'Y Org'));
        expect(panel.environmentId).toBe('id-y');
        expect(daemon.envList).not.toHaveBeenCalled();
    });

    it('two Web Resources panels on different environments register different ids, so neither redirects the other\'s documents', async () => {
        const daemon = daemonFor();
        const fsp = { registerEnvironment: vi.fn(), onDidSaveWebResource: vi.fn(() => ({ dispose: vi.fn() })) };
        const provider = fsp as unknown as WebResourceFileSystemProvider;
        await ready(WebResourcesPanel.show(uri, daemon as unknown as DaemonClient, context, X, 'X Org', provider));
        await ready(WebResourcesPanel.show(uri, daemon as unknown as DaemonClient, context, undefined, undefined, provider));
        expect(fsp.registerEnvironment.mock.calls).toEqual([['id-x', X, 'main'], ['id-y', Y, 'main']]);
    });
});

describe('a Web Resources panel opened from a non-active profile\'s environment node (#1727)', () => {
    it('hands the node\'s profile to the document provider, so documents are read, saved and published with it', async () => {
        const daemon = daemonFor();
        const fsp = {
            registerEnvironment: vi.fn(), openWebResource: vi.fn().mockResolvedValue(undefined),
            onDidSaveWebResource: vi.fn(() => ({ dispose: vi.fn() })),
        };
        const provider = fsp as unknown as WebResourceFileSystemProvider;
        const panel = await ready(WebResourcesPanel.show(uri, daemon as unknown as DaemonClient, context, Y, 'Y Org', provider, 'test-b'));
        await panel.handleMessage({ command: 'openWebResource', id: 'wr-1', name: 'new_script.js', webResourceType: 3 });
        expect(fsp.registerEnvironment.mock.calls).toEqual([['id-y', Y, 'test-b']]);
        expect(fsp.openWebResource.mock.calls).toEqual([['id-y', Y, 'wr-1', 'new_script.js', 3, 'test-b']]);
    });
});

describe('a panel opened from a non-active profile\'s environment node (#1727)', () => {
    it('keeps the node\'s profile: title, requests and environment lookup use it, not the active profile', async () => {
        const daemon = daemonFor();
        const panel = await ready(SolutionsPanel.show(uri, daemon as unknown as DaemonClient, X, 'X Org', 'test-b'));
        expect(panel.profileName).toBe('test-b');
        expect(host.panels.at(-1).title).toBe('test-b · X Org — Solutions');
        expect(host.panels.at(-1).webview.postMessage).toHaveBeenCalledWith(expect.objectContaining({ command: 'updateEnvironment', profileName: 'test-b' }));
        expect(daemon.solutionsList.mock.calls.at(-1)).toEqual([undefined, true, X, false, 'test-b']);
        // The node's profile has X as its saved environment, so its saved id is used.
        expect(panel.environmentId).toBe('id-x-saved');
    });

    it('looks the id up with the node\'s profile when the environment is not that profile\'s saved one', async () => {
        const daemon = daemonFor();
        const panel = await ready(SolutionsPanel.show(uri, daemon as unknown as DaemonClient, Y, 'Y Org', 'test-b'));
        expect(daemon.envList).toHaveBeenCalledWith(undefined, undefined, 'test-b');
        expect(panel.environmentId).toBe('id-y');
    });

    it('Data Explorer keeps the node\'s profile and sends it with the query', async () => {
        const daemon = daemonFor();
        const panel = await ready(QueryPanel.show(uri, daemon as unknown as DaemonClient, undefined, X, 'X Org', { profileName: 'test-b' }));
        expect(panel.profileName).toBe('test-b');
        expect(host.panels.at(-1).title).toBe('test-b · X Org — Data Explorer');
        await panel.handleMessage({ command: 'executeQuery', sql: 'SELECT name FROM account', language: 'sql' });
        const request = daemon.querySql.mock.lastCall?.[0];
        expect(request).toMatchObject({ environmentUrl: X, profileName: 'test-b' });
        expect(request?.profileIdentity).toBeUndefined();
    });

    it('a panel opened without a profile still follows the active profile', async () => {
        const daemon = daemonFor();
        const panel = await ready(SolutionsPanel.show(uri, daemon as unknown as DaemonClient, X, 'X Org'));
        expect(panel.profileName).toBe('main');
    });
});
