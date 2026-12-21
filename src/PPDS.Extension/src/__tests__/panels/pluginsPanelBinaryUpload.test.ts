import { afterEach, describe, expect, it, vi } from 'vitest';
import * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { PluginsPanel } from '../../panels/PluginsPanel.js';

// GH #2142: the "Update Assembly Binary" and "Update Package Binary" forms upload a new file for the node
// the user selected. The host must send that record's id to the daemon, which requires a name or an id.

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

const ENV = 'https://a.crm.dynamics.com';
const ASSEMBLY_ID = '0f8fad5b-d9cb-469f-a165-70867728950e';
const PACKAGE_ID = '7c9e6679-7425-40de-944b-e07fc1f90ae7';

const panels: { dispose(): void }[] = [];
afterEach(() => {
    for (const panel of panels.splice(0)) panel.dispose();
    host.panels.length = 0;
    vi.resetAllMocks();
});

const posted = () => host.panels.at(-1).webview.postMessage.mock.calls.map((call: any[]) => call[0]);
const errors = () => posted().filter((m: any) => m.command === 'error').map((m: any) => m.message);

function pluginsPanel() {
    const daemon = {
        onDidReconnect: vi.fn(() => ({ dispose: vi.fn() })),
        authList: vi.fn().mockResolvedValue({ profiles: [] }),
        envList: vi.fn().mockResolvedValue({ environments: [] }),
        envConfigGet: vi.fn().mockResolvedValue({}),
        pluginsList: vi.fn().mockResolvedValue({ assemblies: [], packages: [], serviceEndpoints: [], customApis: [], dataSources: [] }),
        dataProvidersList: vi.fn().mockResolvedValue({ providers: [] }),
        pluginsGet: vi.fn((type: string) => Promise.resolve(type === 'package'
            ? { package: { id: PACKAGE_ID, name: 'Contoso.Package' } }
            : { assembly: { id: ASSEMBLY_ID, name: 'Contoso.Plugins' } })),
        pluginsRegisterAssembly: vi.fn().mockResolvedValue({ id: ASSEMBLY_ID }),
        pluginsRegisterPackage: vi.fn().mockResolvedValue({ id: PACKAGE_ID }),
    };
    const panel: any = PluginsPanel.show({} as vscode.Uri, daemon as unknown as DaemonClient, ENV, 'A');
    panels.push(panel);
    vi.mocked(vscode.window.showWarningMessage).mockResolvedValue('Upload' as never);
    return { panel, daemon };
}

describe('Plugins panel binary upload sends the selected record id (#2142)', () => {
    it('Update Assembly Binary: the webview message reaches the daemon with the selected assembly id', async () => {
        const { panel, daemon } = pluginsPanel();

        // Exactly what showBinaryUpdateForm('assembly', selectedNodeId) posts.
        await panel.handleMessage({
            command: 'registerEntity', entityType: 'assembly', parentId: ASSEMBLY_ID,
            fields: { id: ASSEMBLY_ID, fileName: 'Contoso.Plugins.dll', content: 'TVqQ' },
        });

        expect(errors()).toEqual([]);
        expect(daemon.pluginsRegisterAssembly).toHaveBeenCalledTimes(1);
        const [target, content, solutionName, environmentUrl] = daemon.pluginsRegisterAssembly.mock.calls[0];
        expect(target).toEqual({ id: ASSEMBLY_ID });
        expect(content).toBe('TVqQ');
        expect(solutionName).toBeUndefined();
        expect(environmentUrl).toBe(ENV);
    });

    it('Update Package Binary: the webview message reaches the daemon with the selected package id', async () => {
        const { panel, daemon } = pluginsPanel();

        await panel.handleMessage({
            command: 'registerEntity', entityType: 'package', parentId: PACKAGE_ID,
            fields: { id: PACKAGE_ID, fileName: 'Contoso.Plugins.1.0.1.nupkg', content: 'UEsD' },
        });

        expect(errors()).toEqual([]);
        expect(daemon.pluginsRegisterPackage).toHaveBeenCalledTimes(1);
        const [target, content] = daemon.pluginsRegisterPackage.mock.calls[0];
        expect(target).toEqual({ id: PACKAGE_ID });
        expect(content).toBe('UEsD');
    });

    it('updateEntity for an assembly sends the id of the node being updated', async () => {
        const { panel, daemon } = pluginsPanel();

        await panel.handleMessage({ command: 'updateEntity', entityType: 'assembly', id: ASSEMBLY_ID, fields: { content: 'TVqQ' } });

        expect(errors()).toEqual([]);
        expect(daemon.pluginsRegisterAssembly.mock.calls[0][0]).toEqual({ id: ASSEMBLY_ID });
    });

    it('strips a type prefix from a node id', async () => {
        const { panel, daemon } = pluginsPanel();

        await panel.handleMessage({
            command: 'registerEntity', entityType: 'assembly', parentId: `assembly:${ASSEMBLY_ID}`, fields: { content: 'TVqQ' },
        });

        expect(daemon.pluginsRegisterAssembly.mock.calls[0][0]).toEqual({ id: ASSEMBLY_ID });
    });

    it('with no selected node it reports an error and calls nothing', async () => {
        const { panel, daemon } = pluginsPanel();

        await panel.handleMessage({ command: 'registerEntity', entityType: 'assembly', parentId: '', fields: { id: '', content: 'TVqQ' } });

        expect(daemon.pluginsRegisterAssembly).not.toHaveBeenCalled();
        expect(errors()).toEqual(['Failed to update assembly: select the assembly in the tree first.']);
    });
});
