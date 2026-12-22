import { afterEach, describe, expect, it, vi } from 'vitest';
import * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { showContextPicker } from '../../panels/environmentPicker.js';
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
        showErrorMessage: vi.fn(),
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
const OTHER_ENV = 'https://b.crm.dynamics.com';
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

/** What showBinaryUpdateForm posts, with the target of the tree the panel showed last. */
const upload = (entityType: 'assembly' | 'package', id: string) => ({
    command: 'uploadBinary', entityType, id, fileName: 'Contoso.Plugins.dll', content: 'TVqQ',
    target: posted().filter((m: any) => m.command === 'treeLoaded').at(-1)?.target ?? null,
});

describe('Plugins panel binary upload sends the selected record id (#2142)', () => {
    it.each([
        ['assembly', ASSEMBLY_ID, 'pluginsRegisterAssembly'],
        ['package', PACKAGE_ID, 'pluginsRegisterPackage'],
    ] as const)('an %s upload reaches the daemon with that id, in the environment its tree came from', async (entityType, id, method) => {
        const { panel, daemon } = pluginsPanel();
        await panel.loadTree();

        await panel.handleMessage(upload(entityType, id));

        expect(errors()).toEqual([]);
        expect(daemon[method]).toHaveBeenCalledExactlyOnceWith({ id }, 'TVqQ', undefined, ENV, undefined);
    });

    it('strips a type prefix from a node id', async () => {
        const { panel, daemon } = pluginsPanel();
        await panel.loadTree();

        await panel.handleMessage(upload('assembly', `assembly:${ASSEMBLY_ID}`));

        expect(daemon.pluginsRegisterAssembly.mock.calls[0][0]).toEqual({ id: ASSEMBLY_ID });
    });

    it('with no selected node it reports an error and calls nothing', async () => {
        const { panel, daemon } = pluginsPanel();
        await panel.loadTree();

        await panel.handleMessage(upload('assembly', ''));

        expect(daemon.pluginsRegisterAssembly).not.toHaveBeenCalled();
        expect(errors()).toEqual(['Failed to update assembly: select the assembly or package to update in the tree first']);
    });
});

describe('Plugins panel binary upload goes only where its record was listed (#2164)', () => {
    it.each([
        ['assembly', ASSEMBLY_ID], ['package', PACKAGE_ID],
    ] as const)('refuses an %s upload while the panel is switching environments, before the new tree has loaded', async (entityType, id) => {
        const { panel, daemon } = pluginsPanel();
        await panel.loadTree();
        const form = upload(entityType, id);
        // The switch sets the new environment, then waits for its settings: the old tree is still on screen.
        let finishSwitch!: (config: object) => void;
        daemon.envConfigGet.mockReturnValueOnce(new Promise(resolve => { finishSwitch = resolve; }));
        vi.mocked(showContextPicker).mockResolvedValue({ url: OTHER_ENV, displayName: 'B', type: null, profileName: undefined } as never);
        const switching = panel.handleMessage({ command: 'requestEnvironmentList' });
        await vi.waitFor(() => expect(panel.environmentUrl).toBe(OTHER_ENV));

        await panel.handleMessage(form);

        expect(daemon.pluginsRegisterAssembly).not.toHaveBeenCalled();
        expect(daemon.pluginsRegisterPackage).not.toHaveBeenCalled();
        expect(String(vi.mocked(vscode.window.showErrorMessage).mock.calls[0]?.[0])).toContain(`The ${entityType} was not updated: the panel has moved`);
        finishSwitch({});
        await switching;
    });

    it('refuses an upload from a form left open across a completed switch', async () => {
        const { panel, daemon } = pluginsPanel();
        await panel.loadTree();
        const form = upload('assembly', ASSEMBLY_ID);
        vi.mocked(showContextPicker).mockResolvedValue({ url: OTHER_ENV, displayName: 'B', type: null, profileName: undefined } as never);
        await panel.handleMessage({ command: 'requestEnvironmentList' });

        await panel.handleMessage(form);
        expect(daemon.pluginsRegisterAssembly).not.toHaveBeenCalled();

        // The same record selected in the tree loaded since does go to that environment.
        await panel.handleMessage(upload('assembly', ASSEMBLY_ID));
        expect(daemon.pluginsRegisterAssembly.mock.calls.map(call => call[3])).toEqual([OTHER_ENV]);
    });

    it('refuses an upload when only the profile changed, or when no tree was loaded', async () => {
        const { panel, daemon } = pluginsPanel();
        await panel.loadTree();
        const form = upload('assembly', ASSEMBLY_ID);
        panel.profileName = 'another';

        await panel.handleMessage(form);
        await panel.handleMessage({ ...form, target: null });

        expect(daemon.pluginsRegisterAssembly).not.toHaveBeenCalled();
        expect(vscode.window.showErrorMessage).toHaveBeenCalledTimes(2);
    });
});
