import { afterEach, describe, expect, it, vi } from 'vitest';
import type * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { ImportJobsPanel } from '../../panels/ImportJobsPanel.js';
import { showContextPicker } from '../../panels/environmentPicker.js';

const host = vi.hoisted(() => ({ panels: [] as any[], error: vi.fn() }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1 },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/') },
    env: { clipboard: { writeText: vi.fn() }, openExternal: vi.fn() },
    window: {
        showInformationMessage: vi.fn(),
        showErrorMessage: host.error,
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

const ENV_A = 'https://a.crm.dynamics.com';
const ENV_B = 'https://b.crm.dynamics.com';
const noJobs = { jobs: [], totalCount: 0 };

const panels: { dispose(): void }[] = [];

afterEach(() => {
    for (const panel of panels.splice(0)) panel.dispose();
    host.panels.length = 0;
    vi.resetAllMocks();
});

/** A fake daemon with two profiles: A is active, B is not. */
function twoProfileDaemon(importJobsList: ReturnType<typeof vi.fn>, activeProfiles = [
    { index: 1, name: 'A', isActive: true, environment: { url: ENV_A, displayName: 'Env A' } },
    { index: 2, name: 'B', isActive: false, environment: { url: ENV_B, displayName: 'Env B' } },
]) {
    return {
        onDidReconnect: vi.fn(() => ({ dispose: vi.fn() })),
        authList: vi.fn().mockResolvedValue({ profiles: activeProfiles }),
        authWho: vi.fn().mockResolvedValue({ name: 'A', index: 1 }),
        profilesInvalidate: vi.fn().mockResolvedValue({ profileName: 'x', invalidated: true }),
        envList: vi.fn().mockResolvedValue({ environments: [] }),
        envConfigGet: vi.fn().mockResolvedValue({}),
        importJobsList,
    };
}

function openPanel(daemon: ReturnType<typeof twoProfileDaemon>): any {
    const panel: any = ImportJobsPanel.show({} as vscode.Uri, daemon as unknown as DaemonClient);
    panels.push(panel);
    return panel;
}

describe('Re-authenticate from a panel', () => {
    it('invalidates the panel profile B, not the active profile A, and retries on B', async () => {
        const importJobsList = vi.fn()
            .mockResolvedValueOnce(noJobs) // initial load on the active profile A
            .mockRejectedValueOnce(new Error('token expired')) // load after switching the panel to B
            .mockResolvedValueOnce(noJobs); // retry after re-authentication
        const daemon = twoProfileDaemon(importJobsList);
        const panel = openPanel(daemon);
        host.error.mockResolvedValue('Re-authenticate');
        vi.mocked(showContextPicker).mockResolvedValue({ profileName: 'B', url: ENV_B, displayName: 'Env B', type: null });

        await panel.handleMessage({ command: 'ready' });
        await panel.handleMessage({ command: 'requestEnvironmentList' });

        expect(host.error).toHaveBeenCalledTimes(1);
        expect(daemon.profilesInvalidate).toHaveBeenCalledTimes(1);
        expect(daemon.profilesInvalidate).toHaveBeenCalledWith('B');
        expect(daemon.profilesInvalidate).not.toHaveBeenCalledWith('A');
        const profilesSent = importJobsList.mock.calls.map((call: unknown[]) => call[2]);
        expect(profilesSent).toEqual(['A', 'B', 'B']);
    });

    it('invalidates the active profile when the panel was opened without a profile', async () => {
        const importJobsList = vi.fn()
            .mockRejectedValueOnce(new Error('token expired'))
            .mockResolvedValueOnce(noJobs);
        const daemon = twoProfileDaemon(importJobsList, []);
        const panel = openPanel(daemon);
        host.error.mockResolvedValue('Re-authenticate');

        await panel.handleMessage({ command: 'ready' });

        expect(daemon.authWho).toHaveBeenCalledTimes(1);
        expect(daemon.profilesInvalidate).toHaveBeenCalledWith('A');
    });
});
