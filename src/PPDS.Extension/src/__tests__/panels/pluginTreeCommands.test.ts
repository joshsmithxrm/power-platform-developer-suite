import { afterEach, describe, expect, it, vi } from 'vitest';
import * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { PluginsPanel } from '../../panels/PluginsPanel.js';
import { registerPluginTreeCommands } from '../../commands/pluginTreeCommands.js';

// The plugin tree's context-menu commands (#1730): each runs in the right-clicked (active) Plugin
// Registration panel, names that panel's environment and profile in a modal before a write, and
// sends the write to that captured target.

const host = vi.hoisted(() => ({
    panels: [] as any[],
    commands: new Map<string, (...args: unknown[]) => unknown>(),
}));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1 },
    ProgressLocation: { Notification: 15 },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/'), file: (p: string) => ({ fsPath: p }) },
    env: { clipboard: { writeText: vi.fn() }, openExternal: vi.fn() },
    commands: {
        registerCommand: vi.fn((id: string, handler: (...args: unknown[]) => unknown) => {
            host.commands.set(id, handler);
            return { dispose: vi.fn() };
        }),
    },
    workspace: { fs: { writeFile: vi.fn(() => Promise.resolve()) } },
    window: {
        showInformationMessage: vi.fn(),
        showErrorMessage: vi.fn(),
        showWarningMessage: vi.fn(),
        showSaveDialog: vi.fn(),
        withProgress: (_options: unknown, task: (progress: unknown, token: unknown) => unknown) =>
            task({}, { onCancellationRequested: () => ({ dispose: vi.fn() }) }),
        createWebviewPanel: vi.fn(() => {
            const panel = {
                active: false,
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

const PANEL_ENV = 'https://panel-env.crm.dynamics.com';
const STEP_ID = '11111111-1111-1111-1111-111111111111';
const ASM_ID = '22222222-2222-2222-2222-222222222222';
const SE_ID = '33333333-3333-3333-3333-333333333333';
const API_ID = '44444444-4444-4444-4444-444444444444';

const opened: PluginsPanel[] = [];
afterEach(() => {
    for (const panel of opened.splice(0)) panel.dispose();
    host.panels.length = 0;
    host.commands.clear();
    vi.clearAllMocks();
});

function fakeDaemon(extra: Record<string, unknown> = {}) {
    return {
        onDidReconnect: vi.fn(() => ({ dispose: vi.fn() })),
        pluginsList: vi.fn().mockResolvedValue({ assemblies: [], packages: [], serviceEndpoints: [], customApis: [], dataSources: [] }),
        dataProvidersList: vi.fn().mockResolvedValue({ providers: [] }),
        pluginsToggleStep: vi.fn().mockResolvedValue({ id: STEP_ID, enabled: false }),
        pluginsGet: vi.fn().mockResolvedValue({ step: { name: 'Step' } }),
        pluginsUnregister: vi.fn().mockResolvedValue({ totalDeleted: 1 }),
        serviceEndpointsUnregister: vi.fn().mockResolvedValue({ success: true }),
        customApisUnregister: vi.fn().mockResolvedValue({ success: true }),
        pluginsDownloadBinary: vi.fn().mockResolvedValue({ content: 'AAEC', fileName: 'Contoso.Plugins.dll' }),
        pluginsRegisterAssembly: vi.fn().mockResolvedValue({ id: ASM_ID }),
        pluginsRegisterPackage: vi.fn().mockResolvedValue({ id: ASM_ID }),
        ...extra,
    };
}

/** Opens a Plugin Registration panel on its own environment and profile and makes it the active one. */
function openPanel(daemon: ReturnType<typeof fakeDaemon>, active = true): any {
    const panel: any = PluginsPanel.show({} as vscode.Uri, daemon as unknown as DaemonClient, PANEL_ENV, 'Panel Env');
    panel.profileName = 'panel-profile';
    host.panels.at(-1).active = active;
    opened.push(panel);
    return panel;
}

function commands(): Map<string, (...args: unknown[]) => unknown> {
    registerPluginTreeCommands({ subscriptions: [] } as unknown as vscode.ExtensionContext);
    return host.commands;
}

const confirmWith = (answer: string | undefined) =>
    vi.mocked(vscode.window.showWarningMessage).mockResolvedValue(answer as never);
const posted = () => host.panels.at(-1).webview.postMessage.mock.calls.map((call: any[]) => call[0]);
const lastQuestion = () => String(vi.mocked(vscode.window.showWarningMessage).mock.calls.at(-1)?.[0]);

describe('plugin tree context-menu commands', () => {
    it('registers all four commands, none of them a stub', () => {
        const registered = commands();
        expect([...registered.keys()].sort()).toEqual([
            'ppds.pluginTreeDisableStep', 'ppds.pluginTreeDownload', 'ppds.pluginTreeEnableStep', 'ppds.pluginTreeUnregister',
        ]);
    });

    it('Disable Step asks with the panel environment and profile, then sends the toggle to that target', async () => {
        const daemon = fakeDaemon();
        openPanel(daemon);
        confirmWith('Disable');

        await commands().get('ppds.pluginTreeDisableStep')!({ nodeId: STEP_ID, nodeType: 'step', nodeName: 'Contoso: Update of account' });

        const [question, options, button] = vi.mocked(vscode.window.showWarningMessage).mock.calls[0];
        expect(question).toContain('Disable step "Contoso: Update of account"?');
        expect(question).toContain(`Panel Env (${PANEL_ENV})`);
        expect(question).toContain('profile "panel-profile"');
        expect(options).toEqual({ modal: true });
        expect(button).toBe('Disable');
        expect(daemon.pluginsToggleStep).toHaveBeenCalledExactlyOnceWith(STEP_ID, false, PANEL_ENV, 'panel-profile');
        expect(posted().filter((m: any) => m.command === 'nodeUpdated')).toHaveLength(1);
    });

    it('Enable Step sends enabled=true', async () => {
        const daemon = fakeDaemon();
        openPanel(daemon);
        confirmWith('Enable');

        await commands().get('ppds.pluginTreeEnableStep')!({ nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });

        expect(daemon.pluginsToggleStep).toHaveBeenCalledExactlyOnceWith(STEP_ID, true, PANEL_ENV, 'panel-profile');
    });

    it('sends nothing when the confirmation is dismissed', async () => {
        const daemon = fakeDaemon();
        openPanel(daemon);
        confirmWith(undefined);

        await commands().get('ppds.pluginTreeDisableStep')!({ nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });
        await commands().get('ppds.pluginTreeUnregister')!({ nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });

        expect(daemon.pluginsToggleStep).not.toHaveBeenCalled();
        expect(daemon.pluginsUnregister).not.toHaveBeenCalled();
    });

    it('sends the write to the environment captured at confirmation, even if the panel switches meanwhile', async () => {
        const daemon = fakeDaemon();
        const panel = openPanel(daemon);
        vi.mocked(vscode.window.showWarningMessage).mockImplementation((async () => {
            panel.environmentUrl = 'https://other.crm.dynamics.com';
            return 'Unregister';
        }) as never);

        await commands().get('ppds.pluginTreeUnregister')!({ nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });

        expect(daemon.pluginsUnregister).toHaveBeenCalledExactlyOnceWith('step', STEP_ID, false, PANEL_ENV, 'panel-profile');
    });

    it('Unregister names the node and environment, never cascades, and removes the node', async () => {
        const daemon = fakeDaemon();
        openPanel(daemon);
        confirmWith('Unregister');

        await commands().get('ppds.pluginTreeUnregister')!({ nodeId: ASM_ID, nodeType: 'assembly', nodeName: 'Contoso.Plugins (1.0.0.0)' });

        expect(lastQuestion()).toContain('Unregister assembly "Contoso.Plugins (1.0.0.0)"? This cannot be undone.');
        expect(lastQuestion()).toContain(PANEL_ENV);
        expect(daemon.pluginsUnregister).toHaveBeenCalledExactlyOnceWith('assembly', ASM_ID, false, PANEL_ENV, 'panel-profile');
        expect(posted()).toContainEqual({ command: 'nodeRemoved', nodeId: ASM_ID });
    });

    it('Unregister on a service endpoint or custom API node uses their own methods with the record id', async () => {
        const daemon = fakeDaemon();
        openPanel(daemon);
        confirmWith('Unregister');

        await commands().get('ppds.pluginTreeUnregister')!({ nodeId: `serviceendpoint:${SE_ID}`, nodeType: 'serviceEndpoint', nodeName: 'Hook' });
        await commands().get('ppds.pluginTreeUnregister')!({ nodeId: `customapi:${API_ID}`, nodeType: 'customApi', nodeName: 'new_Api' });

        expect(daemon.serviceEndpointsUnregister).toHaveBeenCalledExactlyOnceWith(SE_ID, false, PANEL_ENV, 'panel-profile');
        expect(daemon.customApisUnregister).toHaveBeenCalledExactlyOnceWith(API_ID, false, PANEL_ENV, 'panel-profile');
        expect(daemon.pluginsUnregister).not.toHaveBeenCalled();
        expect(posted()).toContainEqual({ command: 'nodeRemoved', nodeId: `serviceendpoint:${SE_ID}` });
    });

    it('reports a refused unregister instead of removing the node', async () => {
        const daemon = fakeDaemon({ pluginsUnregister: vi.fn().mockRejectedValue(new Error('Assembly has 2 plug-in types')) });
        openPanel(daemon);
        confirmWith('Unregister');

        await commands().get('ppds.pluginTreeUnregister')!({ nodeId: ASM_ID, nodeType: 'assembly', nodeName: 'A' });

        expect(posted()).toContainEqual({ command: 'error', message: 'Failed to unregister assembly "A": Assembly has 2 plug-in types' });
        expect(posted().filter((m: any) => m.command === 'nodeRemoved')).toEqual([]);
    });

    it('Download Binary reads from the panel environment and saves where the user chose', async () => {
        const daemon = fakeDaemon();
        openPanel(daemon);
        vi.mocked(vscode.window.showSaveDialog).mockResolvedValue({ fsPath: '/tmp/out.dll' } as never);

        await commands().get('ppds.pluginTreeDownload')!({ nodeId: ASM_ID, nodeType: 'assembly', nodeName: 'A' });

        expect(daemon.pluginsDownloadBinary).toHaveBeenCalledExactlyOnceWith('assembly', ASM_ID, PANEL_ENV, 'panel-profile');
        expect(vi.mocked(vscode.workspace.fs).writeFile.mock.calls).toHaveLength(1);
    });

    it('refuses an action the node type does not support, without asking or sending', async () => {
        const daemon = fakeDaemon();
        openPanel(daemon);

        await commands().get('ppds.pluginTreeDisableStep')!({ nodeId: ASM_ID, nodeType: 'assembly', nodeName: 'A' });
        await commands().get('ppds.pluginTreeUnregister')!({ nodeId: '__group__msg_Update', nodeType: 'messageGroup', nodeName: 'Update' });

        expect(daemon.pluginsToggleStep).not.toHaveBeenCalled();
        expect(daemon.pluginsUnregister).not.toHaveBeenCalled();
        expect(vscode.window.showWarningMessage).toHaveBeenCalledWith('This action does not apply to assembly nodes.');
    });

    it('sends nothing without an active Plugin Registration panel', async () => {
        const daemon = fakeDaemon();
        openPanel(daemon, false);

        await commands().get('ppds.pluginTreeDisableStep')!({ nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });

        expect(daemon.pluginsToggleStep).not.toHaveBeenCalled();
        expect(vscode.window.showWarningMessage).toHaveBeenCalledWith('Right-click a node in a Plugin Registration panel to use this command.');
    });

    it('runs in the active panel, not another open one', async () => {
        const inactive = fakeDaemon();
        const active = fakeDaemon();
        openPanel(inactive, false);
        openPanel(active, true);
        confirmWith('Disable');

        await commands().get('ppds.pluginTreeDisableStep')!({ nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });

        expect(active.pluginsToggleStep).toHaveBeenCalledOnce();
        expect(inactive.pluginsToggleStep).not.toHaveBeenCalled();
    });
});

describe('Update Assembly / Package Binary', () => {
    it('sends the selected assembly\'s name with the content, after a confirmation naming it and the environment', async () => {
        const daemon = fakeDaemon({ pluginsGet: vi.fn().mockResolvedValue({ assembly: { id: ASM_ID, name: 'Contoso.Plugins' } }) });
        const panel = openPanel(daemon);
        confirmWith('Upload');

        await panel.handleMessage({
            command: 'registerEntity', entityType: 'assembly', parentId: ASM_ID,
            fields: { id: ASM_ID, fileName: 'Contoso.Plugins.dll', content: 'TVqQAAMA' },
        });

        expect(daemon.pluginsGet).toHaveBeenCalledWith('assembly', ASM_ID, PANEL_ENV, 'panel-profile');
        expect(lastQuestion()).toContain('Upload "Contoso.Plugins.dll" as the new content of assembly "Contoso.Plugins"?');
        expect(lastQuestion()).toContain(PANEL_ENV);
        expect(daemon.pluginsRegisterAssembly).toHaveBeenCalledExactlyOnceWith(
            'Contoso.Plugins', 'TVqQAAMA', undefined, PANEL_ENV, 'panel-profile');
    });

    it('sends the selected package\'s name to registerPackage', async () => {
        const daemon = fakeDaemon({ pluginsGet: vi.fn().mockResolvedValue({ package: { id: ASM_ID, name: 'Contoso.Package' } }) });
        const panel = openPanel(daemon);
        confirmWith('Upload');

        await panel.handleMessage({
            command: 'registerEntity', entityType: 'package', parentId: ASM_ID,
            fields: { id: ASM_ID, fileName: 'Contoso.Package.1.0.0.nupkg', content: 'UEsDBA==' },
        });

        expect(daemon.pluginsRegisterPackage).toHaveBeenCalledExactlyOnceWith(
            'Contoso.Package', 'UEsDBA==', undefined, PANEL_ENV, 'panel-profile');
    });

    it('uploads nothing when the selected node is not an assembly', async () => {
        const daemon = fakeDaemon({ pluginsGet: vi.fn().mockResolvedValue({ step: { name: 'S' } }) });
        const panel = openPanel(daemon);
        confirmWith('Upload');

        await panel.handleMessage({
            command: 'registerEntity', entityType: 'assembly', parentId: STEP_ID,
            fields: { id: STEP_ID, fileName: 'x.dll', content: 'TVqQ' },
        });

        expect(daemon.pluginsRegisterAssembly).not.toHaveBeenCalled();
        expect(vscode.window.showWarningMessage).not.toHaveBeenCalled();
        expect(posted()).toContainEqual({ command: 'error', message: 'Failed to update assembly: select the assembly in the tree first.' });
    });
});
