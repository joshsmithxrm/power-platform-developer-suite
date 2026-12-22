import { afterEach, describe, expect, it, vi } from 'vitest';
import { ErrorCodes, ResponseError } from 'vscode-jsonrpc/node';
import * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { PluginsPanel } from '../../panels/PluginsPanel.js';
import type { ChoiceQuery, PluginDetailTarget, PluginWrite } from '../../panels/webview/shared/plugin-messages.js';

// What the Plugins panel does with each write its forms post: it asks, naming the environment, sends
// exactly the daemon's parameters to the environment and profile the form was opened for, and answers
// the form once. The daemon client here is a fake, so nothing leaves the process.

const host = vi.hoisted(() => ({ panels: [] as any[] }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1 },
    ProgressLocation: { Notification: 15 },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/') },
    window: {
        showWarningMessage: vi.fn(), showInformationMessage: vi.fn(),
        withProgress: (_options: unknown, task: () => unknown) => task(),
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

const TARGET: PluginDetailTarget = { environmentUrl: 'https://a.crm.dynamics.com', profileName: 'dev' };
const TO = [TARGET.environmentUrl, TARGET.profileName] as const;
const ID = '11111111-1111-1111-1111-111111111111';
const NEW_ID = '99999999-9999-9999-9999-999999999999';

const opened: PluginsPanel[] = [];
afterEach(() => {
    for (const panel of opened.splice(0)) panel.dispose();
    host.panels.length = 0;
    vi.clearAllMocks();
});

const WRITES = [
    'pluginsRegisterStep', 'pluginsUpdateStep', 'pluginsRegisterImage', 'pluginsUpdateImage', 'pluginsRegisterNewAssembly', 'pluginsRegisterAssembly',
    'pluginsRegisterNewPackage', 'pluginsRegisterPackage', 'serviceEndpointsRegister', 'serviceEndpointsUpdate',
] as const;

function open(answer: 'confirm' | 'dismiss' = 'confirm') {
    const daemon = {
        onDidReconnect: vi.fn(() => ({ dispose: vi.fn() })),
        // Saved as Production, though the panel shows what discovery lists.
        envConfigGet: vi.fn(async (url: string) => url === TARGET.environmentUrl ? { type: 'Production', resolvedType: 'Sandbox' } : {}),
        pluginsList: vi.fn().mockResolvedValue({ assemblies: [], packages: [], serviceEndpoints: [], customApis: [], dataSources: [] }),
        dataProvidersList: vi.fn().mockResolvedValue({ providers: [] }),
        pluginsMessages: vi.fn().mockResolvedValue({ messages: ['Create', 'Update'] }),
        metadataEntities: vi.fn().mockResolvedValue({ entities: [{ logicalName: 'account', displayName: 'Account' }, { logicalName: 'new_x', displayName: '' }] }),
        pluginsEntityAttributes: vi.fn().mockResolvedValue({ attributes: [{ logicalName: 'name', displayName: 'Account Name' }, { logicalName: 'fax', displayName: 'fax' }] }),
        pluginsResolveNewPackage: vi.fn().mockResolvedValue({ registeredName: 'dev_C', underOtherPublishers: [] }),
        solutionsList: vi.fn().mockResolvedValue({ solutions: [{ uniqueName: 'Core', friendlyName: 'Contoso Core' }] }),
        pluginsGet: vi.fn(async (type: string): Promise<object> => ({ [type]: { id: ID, name: `Contoso ${type}` } })),
        ...Object.fromEntries(WRITES.map(name => [name, vi.fn().mockResolvedValue({ id: NEW_ID, unclassifiedTypeNames: [], pluginTypeCount: 1 })])) as Record<typeof WRITES[number], ReturnType<typeof vi.fn>>,
    };
    const panel: any = PluginsPanel.show({} as vscode.Uri, daemon as unknown as DaemonClient, TARGET.environmentUrl, 'Dev');
    panel.profileName = TARGET.profileName;
    panel.environmentType = 'Sandbox';
    opened.push(panel);
    const ask = vi.mocked(vscode.window.showWarningMessage);
    ask.mockImplementation((async (_question: string, _options: unknown, label: string) => answer === 'confirm' ? label : undefined) as never);
    return {
        daemon, panel, ask,
        save: (write: PluginWrite, target = TARGET): Promise<void> => panel.handleMessage({ ...write, requestId: 7, target }),
        posted: (): any[] => host.panels.at(-1).webview.postMessage.mock.calls.map((call: any[]) => call[0]),
        sent: () => WRITES.flatMap(name => daemon[name].mock.calls.map(args => [name, ...args])),
    };
}

const STEP = {
    message: 'Update', entity: 'account', stage: 'PostOperation', mode: 'Asynchronous', executionOrder: 3, deployment: 'ServerOnly', name: 'S',
} as const;

/** Each write, the question it asks, the daemon call it makes, and the tree node selected afterwards. */
const CASES: [string, PluginWrite, string, unknown[], string][] = [
    ['registers a step on a plug-in type',
        { command: 'registerStep', handler: { type: 'pluginType', id: ID }, step: STEP }, 'Register a new step for Update of account?',
        ['pluginsRegisterStep', { ...STEP, eventHandlerId: ID, eventHandlerType: 'pluginType' }, ...TO, TO[0]], NEW_ID],
    ['registers a step without a table on a service endpoint',
        { command: 'registerStep', handler: { type: 'serviceEndpoint', id: ID }, step: { ...STEP, entity: 'none' } }, 'Register a new step for Update?',
        ['pluginsRegisterStep', { ...STEP, entity: 'none', eventHandlerId: ID, eventHandlerType: 'serviceEndpoint' }, ...TO, TO[0]], NEW_ID],
    ['updates a step: the daemon calls the execution order rank',
        { command: 'updateStep', id: ID, currentName: 'S', changes: { executionOrder: 5, resetFields: ['description'] } }, 'Update step "S"?',
        ['pluginsUpdateStep', ID, { rank: 5, resetFields: ['description'] }, ...TO, TO[0]], ID],
    ['registers an image',
        { command: 'registerImage', stepId: ID, image: { name: 'pre', imageType: 'PreImage', entityAlias: 'pre', attributes: 'name' } },
        'Register a new image "pre"?',
        ['pluginsRegisterImage', { name: 'pre', imageType: 'PreImage', entityAlias: 'pre', attributes: 'name', stepId: ID }, ...TO, TO[0]], NEW_ID],
    ['updates an image: the daemon calls its columns imageAttributes',
        { command: 'updateImage', id: ID, currentName: 'pre', changes: { attributes: 'name,telephone1' } }, 'Update image "pre"?',
        ['pluginsUpdateImage', ID, { imageAttributes: 'name,telephone1' }, ...TO, TO[0]], ID],
    ['registers an assembly for the first time',
        { command: 'registerAssembly', fileName: 'C.dll', content: 'TVqQ' }, 'Register the assembly in "C.dll", with every plug-in class in it?',
        ['pluginsRegisterNewAssembly', 'TVqQ', ...TO, TO[0]], NEW_ID],
    ['registers a package for the first time, under the name the question shows',
        { command: 'registerPackage', fileName: 'C.nupkg', content: 'UEsD', solutionName: 'Core' },
        'Register "C.nupkg" in solution "Core" under the permanent name "dev_C"?',
        ['pluginsRegisterNewPackage', 'UEsD', 'Core', 'dev_C', ...TO, TO[0]], NEW_ID],
    ['uploads an assembly to the selected record',
        { command: 'updateAssemblyContent', id: ID, fileName: 'C.dll', content: 'TVqQ' }, 'Upload "C.dll" as the new content of assembly "Contoso assembly"?',
        ['pluginsRegisterAssembly', { id: ID }, 'TVqQ', undefined, ...TO, TO[0]], NEW_ID],
    ['uploads a package to the selected record',
        { command: 'updatePackageContent', id: ID, fileName: 'C.nupkg', content: 'UEsD' }, 'Upload "C.nupkg" as the new content of package "Contoso package"?',
        ['pluginsRegisterPackage', { id: ID }, 'UEsD', undefined, ...TO, TO[0]], NEW_ID],
    ['registers a webhook',
        { command: 'registerServiceEndpoint', endpoint: { kind: 'webhook', name: 'hook', url: 'https://x.test', secret: { authType: 'WebhookKey', key: 'k' } } },
        'Register a new webhook "hook"?',
        ['serviceEndpointsRegister', { contractType: 'Webhook', name: 'hook', url: 'https://x.test', authType: 'WebhookKey', authValue: 'k' }, ...TO, TO[0]],
        `serviceendpoint:${NEW_ID}`],
    ['updates a queue',
        { command: 'updateServiceEndpoint', id: ID, currentName: 'orders', changes: { kind: 'queue', name: 'orders2', description: '' } },
        'Update service endpoint "orders"?',
        ['serviceEndpointsUpdate', ID, { name: 'orders2', description: '' }, ...TO, TO[0]], `serviceendpoint:${ID}`],
];

describe('the Plugins panel\'s writes', () => {
    it.each(CASES)('%s', async (_what, write, question, call, selectNodeId) => {
        const { save, sent, ask, posted } = open();

        await save(write);

        expect(ask.mock.calls.map(args => args[0])).toEqual([`${question}\n\nEnvironment: Dev (${TO[0]}), profile "dev", Production`]);
        expect(sent()).toEqual([call]);
        // The form is answered before the tree is read again, and the item is selected in that tree.
        const messages = posted();
        expect(messages.map(m => m.command)).toEqual(['formResult', 'loading', 'treeLoaded']);
        expect(messages[0]).toEqual({ command: 'formResult', requestId: 7, ok: true, settledSeq: 1 });
        expect(messages[2]).toMatchObject({ target: TARGET, selectNodeId });
        expect(vscode.window.showInformationMessage).not.toHaveBeenCalled();
    });

    it.each(CASES)('sends nothing unless confirmed, and lets the form go on: %s', async (_what, write) => {
        const { save, sent, posted } = open('dismiss');
        await save(write);
        expect(sent()).toEqual([]);
        expect(posted()).toEqual([{ command: 'formResult', requestId: 7, ok: false, message: undefined }]);
    });

    it.each(CASES)('asks and sends nothing when the panel left the form\'s environment or profile: %s', async (_what, write) => {
        const { save, sent, ask, daemon, posted } = open();
        await save(write, { ...TARGET, environmentUrl: 'https://b.crm.dynamics.com' });
        await save(write, { ...TARGET, profileName: 'other' });
        await save(write, { environmentUrl: TARGET.environmentUrl });
        expect(sent()).toEqual([]);
        expect(ask).not.toHaveBeenCalled();
        expect(daemon.pluginsGet).not.toHaveBeenCalled();
        expect(daemon.pluginsResolveNewPackage).not.toHaveBeenCalled();
        expect(posted()).toEqual(Array(3).fill({
            command: 'formResult', requestId: 7, ok: false,
            message: 'The panel has moved to another environment or profile. Nothing was changed. Close this form and open it again.',
        }));
    });

    it.each(CASES)('goes to the environment the question named when the panel moves while it is open: %s', async (_what, write, question, call) => {
        const { save, sent, ask, panel, posted } = open();
        ask.mockImplementation((async (_q: string, _o: unknown, label: string) => {
            panel.environmentUrl = 'https://b.crm.dynamics.com';
            panel.profileName = 'other';
            return label;
        }) as never);
        await save(write);
        expect(sent()).toEqual([call]);
        // The outcome is reported, and the other environment's tree is left alone.
        expect(posted()).toEqual([{ command: 'formResult', requestId: 7, ok: true, settledSeq: 1 }]);
        expect(vscode.window.showInformationMessage).toHaveBeenCalledExactlyOnceWith(
            `Done: ${question.slice(0, -1)}. Environment: Dev (${TO[0]}), profile "dev"`);
    });

    it('keeps the page, with its form and the outcome of a write, while another editor tab is in front', () => {
        open();
        const options = vi.mocked(vscode.window.createWebviewPanel).mock.calls.at(-1)?.[3];
        expect(options?.retainContextWhenHidden).toBe(true);
    });

    it('sends no upload when the panel moves while its record is read', async () => {
        const { save, sent, ask, panel, daemon, posted } = open();
        daemon.pluginsGet.mockImplementation(async () => {
            panel.environmentUrl = 'https://b.crm.dynamics.com';
            return { assembly: { id: ID, name: 'C' } };
        });
        await save({ command: 'updateAssemblyContent', id: ID, fileName: 'C.dll', content: 'TVqQ' });
        expect(ask).not.toHaveBeenCalled();
        expect(sent()).toEqual([]);
        expect(posted()[0]).toMatchObject({ ok: false, message: expect.stringContaining('The panel has moved') });
    });

    it('says that a change may have been made when the daemon ends before it answers', async () => {
        const lost = new ResponseError(ErrorCodes.PendingResponseRejected, 'Pending response rejected since connection got disposed');
        const { save, daemon, panel, posted } = open();
        const toggle = vi.fn().mockRejectedValue(lost);
        const unregister = vi.fn().mockRejectedValue(lost);
        Object.assign(daemon, { pluginsToggleStep: toggle, pluginsUnregister: unregister });
        daemon.pluginsUpdateStep.mockRejectedValue(lost);

        await save({ command: 'updateStep', id: ID, currentName: 'S', changes: { executionOrder: 5 } });
        await panel.runTreeAction('disableStep', ID, 'step', 'S');
        await panel.runTreeAction('unregister', ID, 'step', 'S');

        expect(posted().map(m => m.message)).toEqual(Array(3).fill(expect.stringContaining('the change may have been made. Check it before you try again.')));
        for (const method of [toggle, unregister, daemon.pluginsUpdateStep]) expect(method).toHaveBeenCalledTimes(1);
    });

    it('says which classes a new assembly was registered without', async () => {
        const { save, daemon, ask, posted } = open();
        daemon.pluginsRegisterNewAssembly.mockResolvedValue({ id: NEW_ID, unclassifiedTypeNames: ['C.One', 'C.Two'] });
        await save({ command: 'registerAssembly', fileName: 'C.dll', content: 'TVqQ' });
        expect(ask.mock.calls.at(-1)).toEqual([expect.stringContaining('registered without these classes: C.One, C.Two.')]);
        expect(posted().at(-1)).toMatchObject({ command: 'treeLoaded', selectNodeId: NEW_ID });
    });

    const NEW_PACKAGE = { command: 'registerPackage', fileName: 'C.nupkg', content: 'UEsD', solutionName: 'Core' } as const;

    it('asks nothing and sends nothing when the package is already registered', async () => {
        const { save, sent, ask, daemon, posted } = open();
        daemon.pluginsResolveNewPackage.mockRejectedValue(new Error('Package \'C\' is already registered as \'dev_C\'.'));
        await save(NEW_PACKAGE);
        expect(daemon.pluginsResolveNewPackage.mock.calls).toEqual([['UEsD', 'Core', ...TO]]);
        expect(ask).not.toHaveBeenCalled();
        expect(sent()).toEqual([]);
        expect(posted()).toEqual([{ command: 'formResult', requestId: 7, ok: false, message: 'Package \'C\' is already registered as \'dev_C\'.' }]);
    });

    it('says in the question when the package is registered under another publisher', async () => {
        const { save, sent, ask, daemon } = open();
        daemon.pluginsResolveNewPackage.mockResolvedValue({ registeredName: 'dev_C', underOtherPublishers: ['other_C'] });
        await save(NEW_PACKAGE);
        expect(ask.mock.calls[0]?.[0]).toBe('Register "C.nupkg" in solution "Core" under the permanent name "dev_C"?\n\n'
            + `"other_C" is already registered. This adds another package next to it.\n\nEnvironment: Dev (${TO[0]}), profile "dev", Production`);
        expect(sent()).toHaveLength(1);
    });

    it.each([
        ['has no plug-in types', { pluginTypeCount: 0 }, 'Package "dev_C" is registered, but it has no plug-in types'],
        ['was created but not read back', { pluginTypeCount: null, readBackProblem: `Package ${ID} differs.` },
            'Package "dev_C" was created, but it could not be checked afterwards: Package differs.'],
    ])('says when a new package %s, and still shows it', async (_what, response, notice) => {
        const { save, daemon, ask, posted } = open();
        daemon.pluginsRegisterNewPackage.mockResolvedValue({ id: NEW_ID, ...response });
        await save(NEW_PACKAGE);
        expect(ask.mock.calls.at(-1)).toEqual([expect.stringContaining(notice)]);
        expect(posted()[0]).toMatchObject({ command: 'formResult', ok: true });
        expect(posted().at(-1)).toMatchObject({ command: 'treeLoaded', selectNodeId: NEW_ID });
    });

    it.each([
        [{ assembly: { name: 'C', packageId: NEW_ID } },
            'Assembly "C" belongs to a plug-in package. Select the package and use Update Package Binary instead.'],
        [{ step: { name: 'S' } }, 'Select the assembly in the tree first.'],
    ])('refuses an assembly upload to %j before asking', async (record, message) => {
        const { save, sent, ask, daemon, posted } = open();
        daemon.pluginsGet.mockResolvedValue(record);
        await save({ command: 'updateAssemblyContent', id: ID, fileName: 'C.dll', content: 'TVqQ' });
        expect(ask).not.toHaveBeenCalled();
        expect(sent()).toEqual([]);
        expect(posted()).toEqual([{ command: 'formResult', requestId: 7, ok: false, message }]);
    });

    it.each([
        ['the service\'s reason, without its ids', { data: { code: 'Plugin.NotFound' } }, `Plugin step (${ID}) was not found.`, 'Plugin step was not found.'],
        ['an internal error in the panel\'s words', { data: { code: 'Operation.Internal' } }, 'Internal error in PluginsUpdateStepAsync.',
            'The daemon reported an internal error (Operation.Internal). Its log has the details.'],
    ])('answers a refused write with %s, and says earlier reads are out of date', async (_what, extra, reason, message) => {
        const { save, daemon, posted } = open();
        daemon.pluginsUpdateStep.mockRejectedValue(Object.assign(new Error(reason), extra));
        await save({ command: 'updateStep', id: ID, currentName: 'S', changes: { name: 'T' } });
        expect(posted()).toEqual([{ command: 'formResult', requestId: 7, ok: false, message, settledSeq: 1 }]);
    });
});

describe('records the Plugins panel reads', () => {
    it.each([
        ['step', { kind: 'step', detail: { id: ID, name: 'Contoso step' } }],
        ['image', { kind: 'image', detail: { id: ID, name: 'Contoso image' } }],
        ['assembly', { kind: 'other', detail: { id: ID, name: 'Contoso assembly' } }],
    ])('sends a selected %s with where and when it was read', async (nodeType, record) => {
        const { panel, posted } = open();
        await panel.handleMessage({ command: 'selectNode', nodeId: `x:${ID}`, nodeType });
        expect(posted()).toEqual([{ command: 'detailLoaded', nodeId: `x:${ID}`, seq: 1, target: TARGET, record }]);
    });

    it('names the node a failed read was for', async () => {
        const { panel, daemon, posted } = open();
        daemon.pluginsGet.mockRejectedValue(new Error('gone'));
        await panel.handleMessage({ command: 'selectNode', nodeId: ID, nodeType: 'step' });
        expect(posted()).toEqual([{ command: 'detailError', nodeId: ID, message: 'Failed to load detail: gone' }]);
    });
});

describe('what the pickers offer', () => {
    const ask = async (query: ChoiceQuery, target = TARGET, prepare?: (daemon: ReturnType<typeof open>['daemon']) => void) => {
        const { panel, daemon, posted } = open();
        prepare?.(daemon);
        await panel.handleMessage({ command: 'loadChoices', requestId: 3, target, query });
        return { daemon, answers: posted().filter(message => message.command === 'choicesLoaded') };
    };

    it('reads messages, tables and columns from the environment and profile of the form', async () => {
        const messages = await ask({ list: 'messages' });
        expect(messages.daemon.pluginsMessages.mock.calls).toEqual([[...TO]]);
        expect(messages.answers).toEqual([{ command: 'choicesLoaded', requestId: 3, choices: [{ value: 'Create' }, { value: 'Update' }] }]);

        const tables = await ask({ list: 'tables' });
        expect(tables.daemon.metadataEntities.mock.calls).toEqual([[TARGET.environmentUrl, false, TARGET.profileName]]);
        expect(tables.answers[0].choices).toEqual([{ value: 'account', label: 'Account' }, { value: 'new_x' }]);

        const solutions = await ask({ list: 'solutions' });
        expect(solutions.daemon.solutionsList.mock.calls).toEqual([[undefined, false, TARGET.environmentUrl, undefined, TARGET.profileName]]);
        expect(solutions.answers[0].choices).toEqual([{ value: 'Core', label: 'Contoso Core' }]);

        const columns = await ask({ list: 'columns', table: 'account' });
        expect(columns.daemon.pluginsEntityAttributes.mock.calls).toEqual([['account', ...TO]]);
        expect(columns.answers[0].choices).toEqual([{ value: 'name', label: 'Account Name' }, { value: 'fax' }]);
    });

    it('reads nothing once the panel has moved to another environment', async () => {
        const { daemon, answers } = await ask({ list: 'columns', table: 'account' }, { ...TARGET, environmentUrl: 'https://b.crm.dynamics.com' });
        expect(daemon.pluginsEntityAttributes).not.toHaveBeenCalled();
        expect(answers).toEqual([{ command: 'choicesLoaded', requestId: 3, error: 'The panel has moved to another environment or profile.' }]);
    });

    it('answers with the reason when a list cannot be read', async () => {
        const { answers } = await ask({ list: 'columns', table: 'nope' }, TARGET,
            daemon => daemon.pluginsEntityAttributes.mockRejectedValue(new Error('No such table.')));
        expect(answers).toEqual([{ command: 'choicesLoaded', requestId: 3, error: 'No such table.' }]);
    });
});
