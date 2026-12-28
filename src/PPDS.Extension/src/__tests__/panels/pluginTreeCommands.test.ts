import { afterEach, describe, expect, it, vi } from 'vitest';
import * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { PluginsPanel } from '../../panels/PluginsPanel.js';
import { registerPluginTreeCommands } from '../../commands/pluginTreeCommands.js';

// The plugin tree's context-menu commands (#1730): each runs in the Plugin Registration panel the
// right-clicked node belongs to (its id is in the node's context), names that panel's environment
// and profile in a modal before a write, and sends the write to that captured target.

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
                    asWebviewUri: (uri: string) => uri, cspSource: 'test:', postMessage: vi.fn(), html: '',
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
const OTHER_ENV = 'https://other-env.crm.dynamics.com';
const STEP_ID = '11111111-1111-1111-1111-111111111111';
const ASM_ID = '22222222-2222-2222-2222-222222222222';
const PKG_ID = '55555555-5555-5555-5555-555555555555';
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
        envConfigGet: vi.fn().mockResolvedValue({ resolvedType: 'Development' }),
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

/** Opens a Plugin Registration panel on its own environment and profile, active or not. */
function openPanel(daemon: ReturnType<typeof fakeDaemon>, active = true, env = PANEL_ENV, profile = 'panel-profile', envName = 'Panel Env'): any {
    const panel: any = PluginsPanel.show({} as vscode.Uri, daemon as unknown as DaemonClient, env, envName);
    panel.profileName = profile;
    panel.environmentType = 'Development';
    host.panels.at(-1).active = active;
    opened.push(panel);
    return panel;
}

function commands(): Map<string, (...args: unknown[]) => unknown> {
    registerPluginTreeCommands({ subscriptions: [] } as unknown as vscode.ExtensionContext);
    return host.commands;
}

/** Runs a tree command on a node of `panel`, with the context its webview gives the node. */
const run = (command: string, panel: any, node: Record<string, unknown>) =>
    commands().get(command)!({ panelId: panel.panelId, environmentUrl: panel.environmentUrl, profileName: panel.profileName, ...node });

const confirmWith = (answer: string | undefined) =>
    vi.mocked(vscode.window.showWarningMessage).mockResolvedValue(answer as never);
const posted = () => host.panels.at(-1).webview.postMessage.mock.calls.map((call: any[]) => call[0]);
const lastQuestion = () => String(vi.mocked(vscode.window.showWarningMessage).mock.calls.at(-1)?.[0]);
/** A daemon refusal as vscode-jsonrpc delivers it: the structured code is in `data`. */
const refusal = (code: string, message: string) => Object.assign(new Error(message), { data: { code, message } });

describe('plugin tree context-menu commands', () => {
    it('registers every command, none of them a stub', () => {
        const registered = commands();
        expect([...registered.keys()].sort()).toEqual([
            'ppds.pluginTreeDisableStep', 'ppds.pluginTreeDownload', 'ppds.pluginTreeEnableStep', 'ppds.pluginTreeRegisterImage',
            'ppds.pluginTreeRegisterStep', 'ppds.pluginTreeUnregister', 'ppds.pluginTreeUpdate',
        ]);
    });

    it('puts the panel id on the page, for the webview to put in each node\'s context', () => {
        const panel = openPanel(fakeDaemon());
        expect(host.panels.at(-1).webview.html).toContain(`<body data-panel-id="${panel.panelId}">`);
    });

    it('Disable Step asks with the panel environment and profile, then sends the toggle to that target', async () => {
        const daemon = fakeDaemon();
        const panel = openPanel(daemon);
        confirmWith('Disable');

        await run('ppds.pluginTreeDisableStep', panel, { nodeId: STEP_ID, nodeType: 'step', nodeName: 'Contoso: Update of account' });

        const [question, options, button] = vi.mocked(vscode.window.showWarningMessage).mock.calls[0];
        expect(question).toContain('Disable step "Contoso: Update of account"?');
        expect(question).toContain(`Panel Env (${PANEL_ENV})`);
        expect(question).toContain('profile "panel-profile", no saved type');
        expect(options).toEqual({ modal: true });
        expect(button).toBe('Disable');
        expect(daemon.pluginsToggleStep).toHaveBeenCalledExactlyOnceWith(STEP_ID, false, PANEL_ENV, 'panel-profile', PANEL_ENV);
        expect(posted().at(-1)).toEqual({ command: 'stepToggled', nodeId: STEP_ID, isEnabled: false });
    });

    it('Enable Step sends enabled=true', async () => {
        const daemon = fakeDaemon();
        const panel = openPanel(daemon);
        confirmWith('Enable');

        await run('ppds.pluginTreeEnableStep', panel, { nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });

        expect(daemon.pluginsToggleStep).toHaveBeenCalledExactlyOnceWith(STEP_ID, true, PANEL_ENV, 'panel-profile', PANEL_ENV);
    });

    it('sends nothing when the confirmation is dismissed', async () => {
        const daemon = fakeDaemon();
        const panel = openPanel(daemon);
        confirmWith(undefined);

        await run('ppds.pluginTreeDisableStep', panel, { nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });
        await run('ppds.pluginTreeUnregister', panel, { nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });

        expect(daemon.pluginsToggleStep).not.toHaveBeenCalled();
        expect(daemon.pluginsUnregister).not.toHaveBeenCalled();
    });

    it.each([
        ['ppds.pluginTreeDisableStep', 'Disable', false], ['ppds.pluginTreeEnableStep', 'Enable', true],
    ])('%s goes to the environment its question named when the panel moves meanwhile, and says so', async (command, label, enabled) => {
        const daemon = fakeDaemon();
        const panel = openPanel(daemon);
        vi.mocked(vscode.window.showWarningMessage).mockImplementation((async () => {
            panel.environmentUrl = OTHER_ENV;
            panel.profileName = 'other-profile';
            return label;
        }) as never);

        await run(command, panel, { nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });

        expect(daemon.pluginsToggleStep).toHaveBeenCalledExactlyOnceWith(STEP_ID, enabled, PANEL_ENV, 'panel-profile', PANEL_ENV);
        expect(posted()).toEqual([]);
        expect(vscode.window.showInformationMessage).toHaveBeenCalledExactlyOnceWith(
            `Done: ${label} step "S". Environment: Panel Env (${PANEL_ENV}), profile "panel-profile"`);
    });

    it.each([
        ['ppds.pluginTreeDisableStep', 'Disable'], ['ppds.pluginTreeUnregister', 'Unregister'],
    ])('%s asks with the saved type of the environment it writes to when the panel moves before the question', async (command, label) => {
        const daemon = fakeDaemon();
        const panel = openPanel(daemon);
        daemon.envConfigGet.mockImplementation(async (url: string) => {
            Object.assign(panel, { environmentUrl: OTHER_ENV, environmentType: 'Sandbox' });
            return { type: url === PANEL_ENV ? 'Production' : 'Sandbox' };
        });
        confirmWith(label);

        await run(command, panel, { nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });

        expect(lastQuestion()).toContain(`Environment: Panel Env (${PANEL_ENV}), profile "panel-profile", Production`);
    });

    it('sends the write to the environment captured at confirmation, even if the panel switches meanwhile', async () => {
        const daemon = fakeDaemon();
        const panel = openPanel(daemon);
        vi.mocked(vscode.window.showWarningMessage).mockImplementation((async () => {
            panel.environmentUrl = 'https://other.crm.dynamics.com';
            return 'Unregister';
        }) as never);

        await run('ppds.pluginTreeUnregister', panel, { nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });

        expect(daemon.pluginsUnregister).toHaveBeenCalledExactlyOnceWith('step', STEP_ID, false, PANEL_ENV, 'panel-profile', PANEL_ENV);
    });

    it('Unregister on a package says what goes with it, and never cascades to steps', async () => {
        const daemon = fakeDaemon();
        const panel = openPanel(daemon);
        confirmWith('Unregister');

        await run('ppds.pluginTreeUnregister', panel, { nodeId: PKG_ID, nodeType: 'package', nodeName: 'Contoso' });

        expect(lastQuestion()).toContain('Unregister package "Contoso" with its assemblies and their plug-in types? This cannot be undone.');
        expect(daemon.pluginsUnregister).toHaveBeenCalledExactlyOnceWith('package', PKG_ID, false, PANEL_ENV, 'panel-profile', PANEL_ENV);
    });

    it('Unregister on an assembly says its plug-in types go with it, never cascades, and removes the node', async () => {
        const daemon = fakeDaemon();
        const panel = openPanel(daemon);
        confirmWith('Unregister');

        await run('ppds.pluginTreeUnregister', panel, { nodeId: ASM_ID, nodeType: 'assembly', nodeName: 'Contoso.Plugins (1.0.0.0)' });

        expect(lastQuestion()).toContain('Unregister assembly "Contoso.Plugins (1.0.0.0)" and its plug-in types? This cannot be undone.');
        expect(lastQuestion()).toContain(PANEL_ENV);
        expect(daemon.pluginsUnregister).toHaveBeenCalledExactlyOnceWith('assembly', ASM_ID, false, PANEL_ENV, 'panel-profile', PANEL_ENV);
        expect(posted()).toContainEqual({ command: 'nodeRemoved', nodeId: ASM_ID });
    });

    it('Unregister on a step names only the step', async () => {
        const panel = openPanel(fakeDaemon());
        confirmWith('Unregister');

        await run('ppds.pluginTreeUnregister', panel, { nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });

        expect(lastQuestion()).toContain('Unregister step "S"? This cannot be undone.');
    });

    it('Unregister on a service endpoint or custom API node uses their own methods with the record id', async () => {
        const daemon = fakeDaemon();
        const panel = openPanel(daemon);
        confirmWith('Unregister');

        await run('ppds.pluginTreeUnregister', panel, { nodeId: `serviceendpoint:${SE_ID}`, nodeType: 'serviceEndpoint', nodeName: 'Hook' });
        await run('ppds.pluginTreeUnregister', panel, { nodeId: `customapi:${API_ID}`, nodeType: 'customApi', nodeName: 'new_Api' });

        expect(daemon.serviceEndpointsUnregister).toHaveBeenCalledExactlyOnceWith(SE_ID, false, PANEL_ENV, 'panel-profile', PANEL_ENV);
        expect(daemon.customApisUnregister).toHaveBeenCalledExactlyOnceWith(API_ID, false, PANEL_ENV, 'panel-profile', PANEL_ENV);
        expect(daemon.pluginsUnregister).not.toHaveBeenCalled();
        expect(posted()).toContainEqual({ command: 'nodeRemoved', nodeId: `serviceendpoint:${SE_ID}` });
    });

    it('reports a failed unregister with the daemon\'s message instead of removing the node', async () => {
        const daemon = fakeDaemon({ pluginsUnregister: vi.fn().mockRejectedValue(new Error('Assembly is managed')) });
        const panel = openPanel(daemon);
        confirmWith('Unregister');

        await run('ppds.pluginTreeUnregister', panel, { nodeId: ASM_ID, nodeType: 'assembly', nodeName: 'A' });

        expect(posted()).toContainEqual({ command: 'actionError', message: 'Failed to unregister assembly "A": Assembly is managed' });
        expect(posted().filter((m: any) => m.command === 'nodeRemoved')).toEqual([]);
    });

    it.each([
        ['step', STEP_ID, 'Plugin.HasChildren', 'step "S": it has images. Unregister those images first.'],
        ['package', PKG_ID, 'Plugin.HasChildren', 'package "S": steps are registered on its plug-in types. Unregister those steps first.'],
        ['assembly', ASM_ID, 'Plugin.HasChildren', 'assembly "S": steps are registered on its plug-in types. Unregister those steps first.'],
        ['serviceEndpoint', `serviceendpoint:${SE_ID}`, 'ServiceEndpoint.HasDependents', 'service endpoint "S": steps are registered on it. Unregister those steps first.'],
        ['customApi', `customapi:${API_ID}`, 'CustomApi.HasDependents', 'custom API "S": it has request parameters or response properties, which the panel does not delete with it.'],
    ])('words a has-children refusal of a %s by its code, without the CLI\'s --cascade advice', async (nodeType, nodeId, code, expected) => {
        const rejected = vi.fn().mockRejectedValue(refusal(code, 'Cannot unregister. Use --cascade to cascade delete.'));
        const daemon = fakeDaemon({ pluginsUnregister: rejected, serviceEndpointsUnregister: rejected, customApisUnregister: rejected });
        const panel = openPanel(daemon);
        confirmWith('Unregister');

        await run('ppds.pluginTreeUnregister', panel, { nodeId, nodeType, nodeName: 'S' });

        expect(posted()).toContainEqual({ command: 'actionError', message: `Failed to unregister ${expected}` });
        expect(JSON.stringify(posted())).not.toContain('--cascade');
    });

    it.each([['package', PKG_ID], ['assembly', ASM_ID], ['type', STEP_ID]])('names the custom API whose hidden step is in the way of a %s', async (nodeType, nodeId) => {
        const error = Object.assign(new Error(`Hidden steps are in the way (${STEP_ID}). Remove it with 'ppds custom-apis unregister'.`), {
            data: { code: 'Plugin.HasHiddenSteps', target: '"CustomApi \'new_Echo\' implementation" of Contoso.Api' },
        });
        const panel = openPanel(fakeDaemon({ pluginsUnregister: vi.fn().mockRejectedValue(error) }));
        confirmWith('Unregister');

        await run('ppds.pluginTreeUnregister', panel, { nodeId, nodeType, nodeName: 'S' });

        expect(posted().find((m: any) => m.command === 'actionError').message).toContain(
            '"S": a hidden step is in the way: "CustomApi \'new_Echo\' implementation" of Contoso.Api. Dataverse makes such a step for each custom API. Unregister that custom API first.');
        expect(posted().filter((m: any) => m.command === 'nodeRemoved')).toEqual([]);
    });

    it.each([['package', PKG_ID, 'one of its plug-in types'], ['type', STEP_ID, 'it']])('names the data provider that uses a %s', async (nodeType, nodeId, used) => {
        const error = Object.assign(new Error('Try \'ppds data-providers unregister\'. --cascade does not help.'), { data: { code: 'Plugin.InUse', target: '"Contoso data" uses Contoso.Plugin' } });
        const panel = openPanel(fakeDaemon({ pluginsUnregister: vi.fn().mockRejectedValue(error) }));
        confirmWith('Unregister');

        await run('ppds.pluginTreeUnregister', panel, { nodeId, nodeType, nodeName: 'S' });

        expect(posted().find((m: any) => m.command === 'actionError').message).toContain(
            `"S": a data provider still uses ${used}: "Contoso data" uses Contoso.Plugin. Nothing was deleted. Remove or change that data provider first.`);
    });

    it.each([
        ['package', PKG_ID, 'it or one of its plug-in types'], ['assembly', ASM_ID, 'it or one of its plug-in types'], ['type', STEP_ID, 'it'],
    ])('says that nothing was deleted when something else uses a %s', async (nodeType, nodeId, used) => {
        const panel = openPanel(fakeDaemon({ pluginsUnregister: vi.fn().mockRejectedValue(refusal('Plugin.InUse', `Dataverse said: PluginType(${STEP_ID})`)) }));
        confirmWith('Unregister');

        await run('ppds.pluginTreeUnregister', panel, { nodeId, nodeType, nodeName: 'S' });

        expect(posted().find((m: any) => m.command === 'actionError').message).toContain(
            `"S": something else still uses ${used}, for example a workflow. Nothing was deleted. Remove or change that first.`);
        expect(posted().filter((m: any) => m.command === 'nodeRemoved')).toEqual([]);
    });

    it.each([
        ['assembly', ASM_ID, 'Plugin.NotFound', `Assembly with ID ${ASM_ID} not found.`],
        ['serviceEndpoint', `serviceendpoint:${SE_ID}`, 'ServiceEndpoint.NotFound', `Service endpoint with ID '${SE_ID}' was not found.`],
        ['customApi', `customapi:${API_ID}`, 'CustomApi.NotFound', `Custom API with ID '${API_ID}' was not found.`],
    ])('words a not-found refusal of a %s by name and says to refresh the tree', async (nodeType, nodeId, code, daemonMessage) => {
        const rejected = vi.fn().mockRejectedValue(refusal(code, daemonMessage));
        const daemon = fakeDaemon({ pluginsUnregister: rejected, serviceEndpointsUnregister: rejected, customApisUnregister: rejected });
        const panel = openPanel(daemon);
        confirmWith('Unregister');

        await run('ppds.pluginTreeUnregister', panel, { nodeId, nodeType, nodeName: 'Gone' });

        expect(posted()).toContainEqual({
            command: 'actionError',
            message: expect.stringMatching(/ "Gone": it no longer exists in this environment\. Refresh the tree\.$/),
        });
    });

    const packageOwned = `Cannot unregister assembly: Contoso.Plugins. Assembly is owned by plugin package ${PKG_ID}. `
        + `Unregister the owning package instead: ppds plugins unregister package ${PKG_ID} --cascade.`;

    it('words an assembly-in-a-package refusal with the package name from the tree, without an id or a CLI line', async () => {
        const daemon = fakeDaemon({
            pluginsList: vi.fn().mockResolvedValue({
                assemblies: [], serviceEndpoints: [], customApis: [], dataSources: [],
                packages: [{ id: PKG_ID, name: 'Contoso.Package', assemblies: [{ id: ASM_ID, name: 'Contoso.Plugins', types: [] }] }],
            }),
            pluginsUnregister: vi.fn().mockRejectedValue(refusal('Operation.NotSupported', packageOwned)),
        });
        const panel = openPanel(daemon);
        await panel.loadTree();
        confirmWith('Unregister');

        await run('ppds.pluginTreeUnregister', panel, { nodeId: ASM_ID, nodeType: 'assembly', nodeName: 'Contoso.Plugins' });

        expect(posted()).toContainEqual({
            command: 'actionError',
            message: 'Failed to unregister assembly "Contoso.Plugins": it belongs to plug-in package "Contoso.Package". Update or unregister the package instead.',
        });
    });

    it('words an assembly-in-a-package refusal without a name when the tree does not have the package', async () => {
        const daemon = fakeDaemon({ pluginsUnregister: vi.fn().mockRejectedValue(refusal('Operation.NotSupported', packageOwned)) });
        const panel = openPanel(daemon);
        confirmWith('Unregister');

        await run('ppds.pluginTreeUnregister', panel, { nodeId: ASM_ID, nodeType: 'assembly', nodeName: 'Contoso.Plugins' });

        expect(posted()).toContainEqual({
            command: 'actionError',
            message: 'Failed to unregister assembly "Contoso.Plugins": it belongs to a plug-in package. Update or unregister the package instead.',
        });
    });

    it('shows another refusal holding an id as a generic sentence with its code', async () => {
        const daemon = fakeDaemon({ pluginsUnregister: vi.fn().mockRejectedValue(refusal('Plugin.Other', `Step ${STEP_ID} is locked.`)) });
        const panel = openPanel(daemon);
        confirmWith('Unregister');

        await run('ppds.pluginTreeUnregister', panel, { nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });

        expect(posted()).toContainEqual({ command: 'actionError', message: 'Failed to unregister step "S": the daemon refused it (Plugin.Other).' });
    });

    it('shows an internal error without its correlation id', async () => {
        const internal = refusal('Operation.Internal', `Internal error in PluginsUnregisterAsync. CorrelationId: ${SE_ID}.`);
        const daemon = fakeDaemon({ pluginsUnregister: vi.fn().mockRejectedValue(internal) });
        const panel = openPanel(daemon);
        confirmWith('Unregister');

        await run('ppds.pluginTreeUnregister', panel, { nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });

        expect(posted()).toContainEqual({
            command: 'actionError',
            message: 'Failed to unregister step "S": the daemon reported an internal error (Operation.Internal). Its log has the details.',
        });
    });

    it('lets no GUID-shaped text reach the panel from any of the three unregister methods', async () => {
        const messages: Array<[string, string]> = [
            ['Plugin.NotFound', `Step with ID ${STEP_ID} not found.`],
            ['Operation.NotSupported', packageOwned],
            ['Plugin.HasChildren', `Cannot unregister step ${STEP_ID}. Use --cascade to cascade delete all images.`],
            ['ServiceEndpoint.NotFound', `Service endpoint with ID '${SE_ID}' was not found.`],
            ['CustomApi.NotFound', `Custom API with ID '${API_ID}' was not found.`],
            ['Operation.Internal', `Internal error in CustomApisUnregisterAsync. CorrelationId: ${API_ID}.`],
            ['Some.FutureCode', `Record {${ASM_ID}} could not be removed.`],
        ];
        const nodes = [
            { nodeId: STEP_ID, nodeType: 'step' },
            { nodeId: ASM_ID, nodeType: 'assembly' },
            { nodeId: `serviceendpoint:${SE_ID}`, nodeType: 'serviceEndpoint' },
            { nodeId: `customapi:${API_ID}`, nodeType: 'customApi' },
        ];
        for (const [code, message] of messages) {
            const rejected = vi.fn().mockRejectedValue(refusal(code, message));
            const panel = openPanel(fakeDaemon({ pluginsUnregister: rejected, serviceEndpointsUnregister: rejected, customApisUnregister: rejected }));
            confirmWith('Unregister');
            for (const node of nodes) await run('ppds.pluginTreeUnregister', panel, { ...node, nodeName: 'N' });

            const errors = posted().filter((m: any) => m.command === 'actionError');
            expect(errors).toHaveLength(nodes.length);
            for (const error of errors) expect(error.message).not.toMatch(/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/i);
            panel.dispose(); // stay under the panel limit
            opened.splice(opened.indexOf(panel), 1);
        }
    });

    it('Download Binary reads from the panel environment and saves where the user chose', async () => {
        const daemon = fakeDaemon();
        const panel = openPanel(daemon);
        vi.mocked(vscode.window.showSaveDialog).mockResolvedValue({ fsPath: '/tmp/out.dll' } as never);

        await run('ppds.pluginTreeDownload', panel, { nodeId: ASM_ID, nodeType: 'assembly', nodeName: 'A' });

        expect(daemon.pluginsDownloadBinary).toHaveBeenCalledExactlyOnceWith('assembly', ASM_ID, PANEL_ENV, 'panel-profile');
        expect(vi.mocked(vscode.workspace.fs).writeFile.mock.calls).toHaveLength(1);
    });

    it('refuses an action the node type does not support, without asking or sending', async () => {
        const daemon = fakeDaemon();
        const panel = openPanel(daemon);

        await run('ppds.pluginTreeDisableStep', panel, { nodeId: ASM_ID, nodeType: 'assembly', nodeName: 'A' });
        await run('ppds.pluginTreeUnregister', panel, { nodeId: '__group__msg_Update', nodeType: 'messageGroup', nodeName: 'Update' });
        await run('ppds.pluginTreeRegisterStep', panel, { nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });
        await run('ppds.pluginTreeRegisterImage', panel, { nodeId: ASM_ID, nodeType: 'assembly', nodeName: 'A' });
        await run('ppds.pluginTreeUpdate', panel, { nodeId: ASM_ID, nodeType: 'assembly', nodeName: 'A' });

        expect(daemon.pluginsToggleStep).not.toHaveBeenCalled();
        expect(daemon.pluginsUnregister).not.toHaveBeenCalled();
        expect(posted()).toEqual([]);
        expect(vscode.window.showWarningMessage).toHaveBeenCalledTimes(5);
        expect(vscode.window.showWarningMessage).toHaveBeenCalledWith('This action does not apply to assembly nodes.');
    });

    it('sends nothing for a node context without a panel id', async () => {
        const daemon = fakeDaemon();
        openPanel(daemon);

        await commands().get('ppds.pluginTreeDisableStep')!({ nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });

        expect(daemon.pluginsToggleStep).not.toHaveBeenCalled();
        expect(vscode.window.showWarningMessage).toHaveBeenCalledWith('Right-click a node in a Plugin Registration panel to use this command.');
    });

    it('refuses with a message, and sends nothing, when the node\'s panel has been closed', async () => {
        const daemon = fakeDaemon();
        const closed = openPanel(daemon);
        const other = fakeDaemon();
        openPanel(other);
        closed.dispose();
        opened.splice(opened.indexOf(closed), 1);
        confirmWith('Disable');

        await run('ppds.pluginTreeDisableStep', closed, { nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });

        expect(daemon.pluginsToggleStep).not.toHaveBeenCalled();
        expect(other.pluginsToggleStep).not.toHaveBeenCalled();
        expect(vscode.window.showWarningMessage).toHaveBeenCalledExactlyOnceWith(
            `Plugin Registration #${closed.panelId} has been closed, so nothing was done. Open the panel again and retry.`);
    });

    it('acts in the node\'s own panel, not the active one, and its confirmation names that panel\'s environment and profile', async () => {
        const ownDaemon = fakeDaemon();
        const activeDaemon = fakeDaemon();
        const own = openPanel(ownDaemon, false, PANEL_ENV, 'panel-profile', 'Panel Env');
        openPanel(activeDaemon, true, OTHER_ENV, 'other-profile', 'Other Env');
        confirmWith('Disable');

        await run('ppds.pluginTreeDisableStep', own, { nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });

        expect(lastQuestion()).toContain(`Panel Env (${PANEL_ENV}), profile "panel-profile"`);
        expect(lastQuestion()).not.toContain(OTHER_ENV);
        expect(ownDaemon.pluginsToggleStep).toHaveBeenCalledExactlyOnceWith(STEP_ID, false, PANEL_ENV, 'panel-profile', PANEL_ENV);
        expect(activeDaemon.pluginsToggleStep).not.toHaveBeenCalled();
    });
});

describe('a node read from another environment or profile than its panel is in now', () => {
    it.each([
        ['environment', { environmentUrl: OTHER_ENV }], ['profile', { profileName: 'another' }], ['unknown target', { environmentUrl: undefined }],
    ])('is refused for every command: %s', async (_what, from) => {
        const daemon = fakeDaemon();
        const panel = openPanel(daemon);
        confirmWith('Unregister');

        for (const command of commands().keys()) {
            const nodeType = command === 'ppds.pluginTreeDownload' ? 'assembly' : command === 'ppds.pluginTreeRegisterStep' ? 'type' : 'step';
            await run(command, panel, { nodeId: STEP_ID, nodeType, nodeName: 'S', ...from });
        }

        for (const method of [daemon.pluginsToggleStep, daemon.pluginsUnregister, daemon.pluginsDownloadBinary, daemon.pluginsGet]) {
            expect(method).not.toHaveBeenCalled();
        }
        expect(posted()).toEqual([]);
        expect(vscode.window.showWarningMessage).toHaveBeenCalledTimes(7);
        expect(lastQuestion()).toBe(
            'The panel has moved to another environment or profile. Nothing was changed. Use the command again once the tree has loaded.');
    });
});

describe('the commands that open a form', () => {
    const STEP = {
        id: STEP_ID, name: 'S', message: 'Update', primaryEntity: 'account', stage: 'PostOperation', mode: 'Synchronous', executionOrder: 1,
        isEnabled: true, deployment: 'ServerOnly', asyncAutoDelete: false, hasSecureConfiguration: false, isManaged: false, isCustomizable: true,
    };

    it.each([
        ['ppds.pluginTreeRegisterStep', 'type', 'step'],
        ['ppds.pluginTreeRegisterStep', 'serviceEndpoint', 'step'],
        ['ppds.pluginTreeRegisterImage', 'step', 'image'],
    ])('%s on a %s asks its page for the %s form', async (command, nodeType, form) => {
        const panel = openPanel(fakeDaemon());
        await run(command, panel, { nodeId: STEP_ID, nodeType, nodeName: 'N' });
        expect(posted()).toEqual([{ command: 'showRegisterForm', form, nodeId: STEP_ID }]);
    });

    it('Update reads the record from the panel environment and opens the form with it', async () => {
        const daemon = fakeDaemon({ pluginsGet: vi.fn().mockResolvedValue({ step: STEP }) });
        const panel = openPanel(daemon);

        await run('ppds.pluginTreeUpdate', panel, { nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });

        expect(daemon.pluginsGet).toHaveBeenCalledExactlyOnceWith('step', STEP_ID, PANEL_ENV, 'panel-profile');
        expect(posted()).toEqual([{
            command: 'showUpdateForm', nodeId: STEP_ID, seq: 1, record: { kind: 'step', detail: STEP },
            target: { environmentUrl: PANEL_ENV, profileName: 'panel-profile' },
        }]);
    });

    it('Update opens no form for a managed step that cannot be customized, and says why', async () => {
        const locked = { ...STEP, isManaged: true, isCustomizable: false };
        const panel = openPanel(fakeDaemon({ pluginsGet: vi.fn().mockResolvedValue({ step: locked }) }));

        await run('ppds.pluginTreeUpdate', panel, { nodeId: STEP_ID, nodeType: 'step', nodeName: 'S' });

        expect(posted()).toEqual([{ command: 'actionError', message: 'step "S" cannot be changed here: it is managed and cannot be customized.' }]);
    });
});
