/**
 * #1860: the Plugins panel's webhook and Service Bus forms must reach the daemon's
 * serviceEndpoints/register and serviceEndpoints/update methods.
 *
 * Each case builds the message with the same builder the webview's form calls on submit
 * (webhookFormMessage / serviceBusFormMessage), passes it to the host's real message handler,
 * and checks the exact named parameters handed to a fake daemon client. Nothing leaves the process.
 */
import { readFileSync } from 'node:fs';
import { resolve } from 'path';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { PluginsPanel } from '../../panels/PluginsPanel.js';
import {
    REGISTER_PARAMETERS,
    SERVICE_BUS_FORM_FIELDS,
    UPDATE_PARAMETERS,
    WEBHOOK_FORM_FIELDS,
    webhookAuthSelect,
    serviceBusSelects,
    webhookSecretFields,
    serviceBusFieldAccess,
    serviceBusFormMessage,
    serviceBusMessageFormatOptions,
    serviceEndpointEditTarget,
    webhookFieldAccess,
    webhookFormMessage,
    type ServiceBusContract,
    type ServiceBusFormField,
    type ServiceBusFormValues,
    type WebhookFormField,
} from '../../panels/webview/shared/service-endpoint-form.js';
import {
    EMPTY_DETAIL_STATE,
    receiveDetail,
    serviceEndpointEditSource,
    clearDetailSelection,
    endpointEditPosted,
    endpointWriteFinished,
    recoverEndpointUpdate,
    type PluginSelection,
} from '../../panels/webview/shared/plugin-detail-state.js';

const host = vi.hoisted(() => ({ panels: [] as any[], confirm: true }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1 },
    ProgressLocation: { Notification: 15 },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/') },
    env: { clipboard: { writeText: vi.fn() }, openExternal: vi.fn() },
    window: {
        showInformationMessage: vi.fn(),
        // Accepts every confirmation; the confirmation itself is covered in pluginTreeCommands.test.ts.
        showWarningMessage: (_message: string, _options: unknown, accept: string) => Promise.resolve(host.confirm ? accept : undefined),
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
const TARGET = { environmentUrl: ENV };
const ENDPOINT_ID = '11111111-2222-3333-4444-555555555555';

const panels: { dispose(): void }[] = [];
afterEach(() => {
    for (const panel of panels.splice(0)) panel.dispose();
    host.panels.length = 0;
    vi.resetAllMocks();
});

function fakeDaemon() {
    return {
        onDidReconnect: vi.fn(() => ({ dispose: vi.fn() })),
        authList: vi.fn().mockResolvedValue({ profiles: [] }),
        envList: vi.fn().mockResolvedValue({ environments: [] }),
        envConfigGet: vi.fn().mockResolvedValue({}),
        pluginsList: vi.fn().mockResolvedValue({ assemblies: [], packages: [], serviceEndpoints: [], customApis: [], dataSources: [] }),
        dataProvidersList: vi.fn().mockResolvedValue({ providers: [] }),
        serviceEndpointsRegister: vi.fn().mockResolvedValue({ id: ENDPOINT_ID }),
        serviceEndpointsUpdate: vi.fn().mockResolvedValue({ id: ENDPOINT_ID }),
        serviceEndpointsGet: vi.fn().mockResolvedValue({ endpoint: { id: ENDPOINT_ID, name: 'renamed' } }),
        pluginsGet: vi.fn().mockRejectedValue(new Error('pluginsGet must not be used for a service endpoint')),
    };
}

function open() {
    const daemon = fakeDaemon();
    const panel: any = PluginsPanel.show({} as vscode.Uri, daemon as unknown as DaemonClient, ENV, 'A');
    panels.push(panel);
    const errors = () => host.panels.at(-1).webview.postMessage.mock.calls
        .map((call: any[]) => call[0])
        .filter((m: any) => m.command === 'error')
        .map((m: any) => m.message);
    return { daemon, panel, errors };
}

// ── The daemon's declared parameters, read from the handler source ───────────

const HANDLER = resolve(__dirname,
    '../../../../PPDS.Cli/Commands/Serve/Handlers/RpcMethodHandler.ServiceEndpoints.cs');

/** Parameter names of the [JsonRpcMethod(method)] handler, split into required and optional. */
function daemonParameters(method: string): { required: string[]; all: string[] } {
    const source = readFileSync(HANDLER, 'utf8');
    const start = source.indexOf(`[JsonRpcMethod("${method}")]`);
    expect(start, `handler for ${method}`).toBeGreaterThanOrEqual(0);
    const open = source.indexOf('(', source.indexOf('public', start));
    const close = source.indexOf(')', open);
    const params = source.slice(open + 1, close)
        .split('\n').map(line => line.replace(/\/\/.*$/, '').trim()).join(' ')
        .split(',').map(p => p.trim()).filter(Boolean)
        .filter(p => !p.startsWith('CancellationToken'));
    const parsed = params.map(p => {
        const [decl] = p.split('=');
        const name = decl.trim().split(/\s+/).at(-1)!;
        return { name, required: !p.includes('=') };
    });
    return { required: parsed.filter(p => p.required).map(p => p.name), all: parsed.map(p => p.name) };
}

const REGISTER = daemonParameters('serviceEndpoints/register');
const UPDATE = daemonParameters('serviceEndpoints/update');

/** Every name sent is a parameter the daemon method declares (it rejects others), and every required one is present. */
function expectAcceptedByDaemon(contract: { required: string[]; all: string[] }, sent: Record<string, unknown>): void {
    for (const key of Object.keys(sent)) expect(contract.all, `daemon declares '${key}'`).toContain(key);
    for (const key of contract.required) expect(sent, `daemon requires '${key}'`).toHaveProperty(key);
}

describe('daemon contract read from source', () => {
    it('finds the register and update parameters', () => {
        expect(REGISTER.required).toEqual(['name', 'contractType']);
        expect(REGISTER.all).toEqual(expect.arrayContaining(['url', 'authType', 'authValue', 'namespaceAddress', 'path', 'sasKeyName', 'sasKey', 'sasToken', 'messageFormat', 'userClaim']));
        expect(UPDATE.required).toEqual(['id']);
        expect(UPDATE.all).toEqual(['id', 'name', 'description', 'url', 'authType', 'authValue', 'environmentUrl', 'profileName']);
    });

    it('matches the parameter lists the forms are built from', () => {
        const clientAdded = ['environmentUrl', 'profileName'];
        expect([...REGISTER_PARAMETERS].sort()).toEqual(REGISTER.all.filter(p => !clientAdded.includes(p)).sort());
        expect([...UPDATE_PARAMETERS].sort()).toEqual(UPDATE.all.filter(p => p !== 'id' && !clientAdded.includes(p)).sort());
    });
});

// ── Webhook ──────────────────────────────────────────────────────────────────

describe('Plugins panel webhook form reaches serviceEndpoints (#1860)', () => {
    it('registers a WebhookKey webhook', async () => {
        const { daemon, panel, errors } = open();
        const message = webhookFormMessage({
            name: ' hook ', url: ' https://example.test/hook ', authType: 'WebhookKey', webhookKey: 'k3y', pairs: [],
        });

        await panel.handleMessage(message);

        expect(errors()).toEqual([]);
        expect(daemon.serviceEndpointsRegister).toHaveBeenCalledTimes(1);
        const [fields, env, profile] = daemon.serviceEndpointsRegister.mock.calls[0];
        expect(fields).toEqual({
            name: 'hook', contractType: 'Webhook', url: 'https://example.test/hook', authType: 'WebhookKey', authValue: 'k3y',
        });
        expect(env).toBe(ENV);
        expect(profile).toBe(panel.profileName);
        expectAcceptedByDaemon(REGISTER, { ...fields, environmentUrl: env });
    });

    it('registers an HttpHeader webhook with its pairs as the settings document, escaped', async () => {
        const { daemon, panel, errors } = open();
        const message = webhookFormMessage({
            name: 'hook', url: 'https://example.test/hook', authType: 'HttpHeader', webhookKey: 'ignored',
            pairs: [{ key: ' x-api-key ', value: ' a"b<c>&d ' }, { key: '', value: '' }, { key: 'x-two', value: '2' }],
        });

        await panel.handleMessage(message);

        expect(errors()).toEqual([]);
        const [fields] = daemon.serviceEndpointsRegister.mock.calls[0];
        expect(fields).toEqual({
            name: 'hook', contractType: 'Webhook', url: 'https://example.test/hook', authType: 'HttpHeader',
            authValue: '<settings><setting name="x-api-key" value="a&quot;b&lt;c&gt;&amp;d" /><setting name="x-two" value="2" /></settings>',
        });
        expectAcceptedByDaemon(REGISTER, fields);
    });

    it('updates a webhook through serviceEndpoints/update with the endpoint id', async () => {
        const { daemon, panel, errors } = open();
        const message = webhookFormMessage({
            name: 'renamed', url: 'https://example.test/v2', authType: 'HttpQueryString', webhookKey: '',
            pairs: [{ key: 'code', value: 'abc' }],
        }, { id: ENDPOINT_ID, target: TARGET, storedAuthType: 'WebhookKey' });

        await panel.handleMessage(message);

        expect(errors()).toEqual([]);
        expect(daemon.serviceEndpointsRegister).not.toHaveBeenCalled();
        expect(daemon.serviceEndpointsUpdate).toHaveBeenCalledTimes(1);
        const [id, fields, env, profile] = daemon.serviceEndpointsUpdate.mock.calls[0];
        expect(id).toBe(ENDPOINT_ID);
        expect(fields).toEqual({
            name: 'renamed', url: 'https://example.test/v2', authType: 'HttpQueryString',
            authValue: '<settings><setting name="code" value="abc" /></settings>',
        });
        expect(env).toBe(ENV);
        expect(profile).toBe(panel.profileName);
        expectAcceptedByDaemon(UPDATE, { id, ...fields, environmentUrl: env });
        // The refreshed node is read back as a service endpoint, not through plugins/get.
        expect(daemon.serviceEndpointsGet).toHaveBeenCalledWith(ENDPOINT_ID, ENV, panel.profileName);
        expect(daemon.pluginsGet).not.toHaveBeenCalled();
    });

    it('does not send a blank webhook key on update, so the stored secret is not cleared', async () => {
        const { daemon, panel, errors } = open();
        await panel.handleMessage(webhookFormMessage({
            name: 'hook', url: 'https://example.test/hook', authType: 'WebhookKey', webhookKey: '', pairs: [],
        }, { id: ENDPOINT_ID, target: TARGET, storedAuthType: 'WebhookKey' }));

        expect(errors()).toEqual([]);
        expect(daemon.serviceEndpointsUpdate.mock.calls[0][1]).toEqual({
            name: 'hook', url: 'https://example.test/hook',
        });
    });
});

// ── Service Bus: queue, topic, event hub ─────────────────────────────────────

const CONTRACTS: { contract: ServiceBusContract; contractType: string; messageFormat: string }[] = [
    { contract: 'queue', contractType: 'Queue', messageFormat: 'BinaryXML' },
    { contract: 'topic', contractType: 'Topic', messageFormat: 'BinaryXML' },
    { contract: 'eventhub', contractType: 'EventHub', messageFormat: 'TextXML' },
];
const SAS_KEY = 'A'.repeat(44);

function serviceBusValues(contract: ServiceBusContract, overrides: Partial<ServiceBusFormValues> = {}): ServiceBusFormValues {
    // The form's message format select offers exactly these options; use the first (the form's own list).
    const formats = serviceBusMessageFormatOptions(contract);
    return {
        name: ` ${contract}-endpoint `,
        namespaceAddress: ' sb://contoso.servicebus.windows.net/ ',
        path: ` ${contract}-path `,
        authType: 'SASKey',
        sasKeyName: ' RootManageSharedAccessKey ',
        sasKey: ` ${SAS_KEY} `,
        sasToken: '',
        messageFormat: formats[0].value,
        userClaim: 'UserId',
        description: ' about it ',
        ...overrides,
    };
}

describe('Plugins panel Service Bus form reaches serviceEndpoints (#1860)', () => {
    for (const { contract, contractType, messageFormat } of CONTRACTS) {
        it(`registers a ${contract} endpoint with contractType ${contractType}`, async () => {
            const { daemon, panel, errors } = open();

            await panel.handleMessage(serviceBusFormMessage(contract, serviceBusValues(contract)));

            expect(errors()).toEqual([]);
            expect(daemon.serviceEndpointsRegister).toHaveBeenCalledTimes(1);
            const [fields, env, profile] = daemon.serviceEndpointsRegister.mock.calls[0];
            expect(fields).toEqual({
                name: `${contract}-endpoint`,
                contractType,
                namespaceAddress: 'sb://contoso.servicebus.windows.net/',
                path: `${contract}-path`,
                authType: 'SASKey',
                messageFormat,
                userClaim: 'UserId',
                sasKeyName: 'RootManageSharedAccessKey',
                sasKey: SAS_KEY,
            });
            expect(env).toBe(ENV);
            expect(profile).toBe(panel.profileName);
            expectAcceptedByDaemon(REGISTER, { ...fields, environmentUrl: env });
        });

        it(`registers a ${contract} endpoint with a SAS token`, async () => {
            const { daemon, panel, errors } = open();

            await panel.handleMessage(serviceBusFormMessage(contract, serviceBusValues(contract, {
                authType: 'SASToken', sasKeyName: 'unused', sasKey: 'unused', sasToken: ' SharedAccessSignature sr=x ',
            })));

            expect(errors()).toEqual([]);
            const [fields] = daemon.serviceEndpointsRegister.mock.calls[0];
            expect(fields).toMatchObject({ contractType, authType: 'SASToken', sasToken: 'SharedAccessSignature sr=x' });
            expect(fields).not.toHaveProperty('sasKey');
            expect(fields).not.toHaveProperty('sasKeyName');
            expectAcceptedByDaemon(REGISTER, fields);
        });

        it(`updates a ${contract} endpoint with only the parameters serviceEndpoints/update declares`, async () => {
            const { daemon, panel, errors } = open();

            await panel.handleMessage(serviceBusFormMessage(contract, serviceBusValues(contract), { id: ENDPOINT_ID, target: TARGET }));

            expect(errors()).toEqual([]);
            expect(daemon.serviceEndpointsRegister).not.toHaveBeenCalled();
            expect(daemon.serviceEndpointsUpdate).toHaveBeenCalledTimes(1);
            const [id, fields, env, profile] = daemon.serviceEndpointsUpdate.mock.calls[0];
            expect(id).toBe(ENDPOINT_ID);
            expect(fields).toEqual({ name: `${contract}-endpoint`, description: 'about it' });
            expect(env).toBe(ENV);
            expect(profile).toBe(panel.profileName);
            expectAcceptedByDaemon(UPDATE, { id, ...fields, environmentUrl: env });
            expect(daemon.serviceEndpointsGet).toHaveBeenCalledWith(ENDPOINT_ID, ENV, panel.profileName);
        });
    }

    it('offers message formats valued with the names the daemon maps', () => {
        expect(serviceBusMessageFormatOptions('queue').map(o => o.value)).toEqual(['BinaryXML', 'TextXML', 'Json']);
        expect(serviceBusMessageFormatOptions('topic').map(o => o.value)).toEqual(['BinaryXML', 'TextXML', 'Json']);
        expect(serviceBusMessageFormatOptions('eventhub').map(o => o.value)).toEqual(['TextXML', 'Json']);
    });
});

// ── Round 2: the edit action, hidden create fields, read-only edit fields, refreshed node id ──

const QUEUE_ID = 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee';
/** serviceEndpoints/get and plugins/list DTOs as the daemon returns them (no secrets, no SAS key name). */
const WEBHOOK_DTO = {
    id: ENDPOINT_ID, name: 'hook', contractType: 'Webhook', isWebhook: true,
    url: 'https://example.test/hook', authType: 'WebhookKey', isManaged: false,
};
const QUEUE_DTO = {
    id: QUEUE_ID, name: 'orders', description: 'old text', contractType: 'Queue', isWebhook: false,
    namespaceAddress: 'sb://contoso.servicebus.windows.net/', path: 'orders', authType: 'SASKey',
    messageFormat: 'BinaryXML', userClaim: 'UserId', isManaged: false,
};

/** A panel whose tree holds the two endpoints; returns the tree the webview received. */
async function openWithTree() {
    const opened = open();
    opened.daemon.pluginsList.mockResolvedValue({
        assemblies: [], packages: [], customApis: [], dataSources: [], serviceEndpoints: [WEBHOOK_DTO, QUEUE_DTO],
    });
    opened.daemon.serviceEndpointsGet.mockImplementation(async (id: string) =>
        ({ endpoint: id === QUEUE_ID ? { ...QUEUE_DTO } : { ...WEBHOOK_DTO } }));
    await opened.panel.loadTree();
    const posted = () => host.panels.at(-1).webview.postMessage.mock.calls.map((call: any[]) => call[0]);
    const tree = posted().filter((m: any) => m.command === 'treeLoaded').at(-1).data;
    return { ...opened, posted, tree };
}

/**
 * The user's path up to the form: select the tree node (the webview posts selectNode), receive the
 * detail the host loads, and take the edit action the detail pane offers for it.
 */
async function selectAndEdit(ctx: Awaited<ReturnType<typeof openWithTree>>, nodeName: string) {
    const node = ctx.tree.serviceEndpoints.find((n: any) => n.name === nodeName);
    await ctx.panel.handleMessage({ command: 'selectNode', nodeId: node.id, nodeType: node.nodeType });
    const message = ctx.posted().filter((m: any) => m.command === 'detailLoaded').at(-1);
    const state = receiveDetail(EMPTY_DETAIL_STATE, node.id, message)!;
    return { node, ...serviceEndpointEditSource(state, node.id)! };
}

describe('Plugins panel service endpoint edit action (#1860 round 2)', () => {
    it('updates a webhook from its tree node and refreshes that same node', async () => {
        const ctx = await openWithTree();
        const { node, detail, target, readTarget } = await selectAndEdit(ctx, 'hook');
        expect(node.nodeType).toBe('serviceEndpoint');
        expect(target).toEqual({ form: 'webhook' });

        // The edit form is prefilled from the detail; the user renames it and leaves the key blank.
        ctx.daemon.serviceEndpointsGet.mockResolvedValueOnce({ endpoint: { ...WEBHOOK_DTO, name: 'hook-renamed' } });
        await ctx.panel.handleMessage(webhookFormMessage({
            name: 'hook-renamed', url: String(detail.url), authType: String(detail.authType), webhookKey: '', pairs: [],
        }, { id: String(detail.id), target: readTarget, storedAuthType: String(detail.authType) }));

        expect(ctx.errors()).toEqual([]);
        expect(ctx.daemon.serviceEndpointsUpdate).toHaveBeenCalledTimes(1);
        const [id, fields, env, profile] = ctx.daemon.serviceEndpointsUpdate.mock.calls[0];
        expect(id).toBe(ENDPOINT_ID);
        expect(fields).toEqual({ name: 'hook-renamed', url: 'https://example.test/hook' });
        expect(env).toBe(ENV);
        expect(profile).toBe(ctx.panel.profileName);
        expectAcceptedByDaemon(UPDATE, { id, ...fields, environmentUrl: env });

        const updated = ctx.posted().filter((m: any) => m.command === 'nodeUpdated');
        expect(updated).toEqual([{ command: 'nodeUpdated', node: { id: node.id, name: 'hook-renamed', nodeType: 'serviceEndpoint' } }]);
        expect(node.id).toBe(`serviceendpoint:${ENDPOINT_ID}`);
    });

    it('updates a queue from its tree node: read-only fields never reach the RPC, and that node is refreshed', async () => {
        const ctx = await openWithTree();
        const { node, detail, target, readTarget } = await selectAndEdit(ctx, 'orders');
        expect(target).toEqual({ form: 'serviceBus', contract: 'queue' });

        // The edit form shows the locked fields with their existing values (and blank secret inputs);
        // even if their inputs held other values, saving must not send them.
        ctx.daemon.serviceEndpointsGet.mockResolvedValueOnce({ endpoint: { ...QUEUE_DTO, name: 'orders-v2' } });
        await ctx.panel.handleMessage(serviceBusFormMessage('queue', {
            name: 'orders-v2',
            namespaceAddress: 'sb://changed.servicebus.windows.net/',
            path: 'changed',
            authType: 'SASToken',
            sasKeyName: 'changed',
            sasKey: 'B'.repeat(44),
            sasToken: 'SharedAccessSignature sr=changed',
            messageFormat: 'Json',
            userClaim: 'None',
            description: 'new text',
        }, { id: String(detail.id), target: readTarget }));

        expect(ctx.errors()).toEqual([]);
        const [id, fields, env] = ctx.daemon.serviceEndpointsUpdate.mock.calls[0];
        expect(id).toBe(QUEUE_ID);
        expect(fields).toEqual({ name: 'orders-v2', description: 'new text' });
        expectAcceptedByDaemon(UPDATE, { id, ...fields, environmentUrl: env });

        const updated = ctx.posted().filter((m: any) => m.command === 'nodeUpdated');
        expect(updated).toEqual([{ command: 'nodeUpdated', node: { id: node.id, name: 'orders-v2', nodeType: 'serviceEndpoint' } }]);
        expect(node.id).toBe(`serviceendpoint:${QUEUE_ID}`);
    });

    it('drops a read-only field even when the posted update message carries it', async () => {
        const { daemon, panel, errors } = open();

        await panel.handleMessage({
            command: 'updateEntity', entityType: 'serviceendpoint_topic', target: TARGET, id: QUEUE_ID,
            fields: {
                name: 'n', description: 'd', namespaceAddress: 'sb://x/', path: 'p', authType: 'SASKey',
                sasKeyName: 'k', sasKey: 'B'.repeat(44), sasToken: 't', messageFormat: 'Json', userClaim: 'None',
            },
        });

        expect(errors()).toEqual([]);
        expect(daemon.serviceEndpointsUpdate.mock.calls[0][1]).toEqual({ name: 'n', description: 'd' });
    });

    it('registers a queue without the description the create form hides, even when the message carries one', async () => {
        const { daemon, panel, errors } = open();

        // As the form would build it if a description were typed: the builder leaves it out.
        const built = serviceBusFormMessage('queue', serviceBusValues('queue', { description: 'typed anyway' }));
        expect(built.fields).not.toHaveProperty('description');
        await panel.handleMessage(built);
        // And as a message carrying it (an older webview): the host still leaves it out.
        await panel.handleMessage({ ...built, fields: { ...built.fields, description: 'smuggled' } });

        expect(errors()).toEqual([]);
        expect(daemon.serviceEndpointsRegister).toHaveBeenCalledTimes(2);
        for (const [fields] of daemon.serviceEndpointsRegister.mock.calls) {
            expect(fields).not.toHaveProperty('description');
            expectAcceptedByDaemon(REGISTER, fields);
        }
    });

    it('offers no edit action for contracts the panel has no form for, or without an id', () => {
        expect(serviceEndpointEditTarget({ ...QUEUE_DTO, contractType: 'OneWay' })).toBeUndefined();
        expect(serviceEndpointEditTarget({ ...QUEUE_DTO, contractType: 'TwoWay' })).toBeUndefined();
        expect(serviceEndpointEditTarget({ ...QUEUE_DTO, id: '' })).toBeUndefined();
        expect(serviceEndpointEditTarget({ ...QUEUE_DTO, contractType: 'Topic' })).toEqual({ form: 'serviceBus', contract: 'topic' });
        expect(serviceEndpointEditTarget({ ...QUEUE_DTO, contractType: 'EventHub' })).toEqual({ form: 'serviceBus', contract: 'eventhub' });
    });
});

describe('Service endpoint update target', () => {
    it.each(['same', 'environment', 'profile', 'missing'] as const)('handles a %s target at save', async change => {
        const ctx = await openWithTree();
        ctx.panel.profileName = 'first';
        const { detail, readTarget } = await selectAndEdit(ctx, 'orders');
        expect(readTarget).toEqual({ environmentUrl: ENV, profileName: 'first' });
        expect(ctx.daemon.serviceEndpointsGet).toHaveBeenCalledWith(QUEUE_ID, ENV, 'first');
        const message = serviceBusFormMessage('queue', serviceBusEditValues(detail, { name: 'renamed' }), {
            id: String(detail.id), target: readTarget,
        });
        expect(message).toMatchObject({ command: 'updateEntity', target: readTarget });
        if (change === 'environment') ctx.panel.environmentUrl = 'https://b.example.test';
        if (change === 'profile') ctx.panel.profileName = 'second';
        if (change === 'missing') Reflect.deleteProperty(message, 'target');
        ctx.daemon.serviceEndpointsGet.mockClear();
        await ctx.panel.handleMessage(message);

        if (change === 'same') {
            expect(ctx.errors()).toEqual([]);
            expect(ctx.daemon.serviceEndpointsUpdate).toHaveBeenCalledWith(
                QUEUE_ID, { name: 'renamed', description: 'old text' }, ENV, 'first');
            expect(ctx.daemon.serviceEndpointsGet).toHaveBeenCalledWith(QUEUE_ID, ENV, 'first');
            expect(ctx.posted().at(-1)).toMatchObject({ command: 'detailLoaded', target: readTarget });
        } else {
            expect(ctx.daemon.serviceEndpointsUpdate).not.toHaveBeenCalled();
            expect(ctx.daemon.serviceEndpointsGet).not.toHaveBeenCalled();
            expect(ctx.errors()).toEqual(['Failed to update serviceendpoint_queue: The panel has moved to another environment or profile since the form was opened. Nothing was changed. Select the endpoint again.']);
        }
    });

    it('stamps the target used to start a detail read', async () => {
        const ctx = await openWithTree();
        const reading = deferred<{ endpoint: typeof QUEUE_DTO }>();
        ctx.daemon.serviceEndpointsGet.mockReturnValueOnce(reading.promise);
        ctx.panel.profileName = 'reader';
        const selecting = selectAndEdit(ctx, 'orders');
        expect(ctx.daemon.serviceEndpointsGet).toHaveBeenCalledWith(QUEUE_ID, ENV, 'reader');
        ctx.panel.profileName = 'other';
        reading.resolve({ endpoint: QUEUE_DTO });
        expect((await selecting).readTarget).toEqual({ environmentUrl: ENV, profileName: 'reader' });
    });

    it('reads the saved record from the write target after a switch during the write', async () => {
        const ctx = await openWithTree();
        const { detail, readTarget } = await selectAndEdit(ctx, 'orders');
        ctx.daemon.serviceEndpointsGet.mockClear();
        ctx.daemon.serviceEndpointsUpdate.mockImplementationOnce(async () => {
            ctx.panel.environmentUrl = 'https://b.example.test';
            ctx.panel.profileName = 'second';
            ctx.panel.invalidateRequests();
            return { id: QUEUE_ID };
        });
        await ctx.panel.handleMessage(serviceBusFormMessage('queue', serviceBusEditValues(detail, { name: 'renamed' }), {
            id: QUEUE_ID, target: readTarget,
        }));
        expect(ctx.daemon.serviceEndpointsGet).toHaveBeenCalledWith(QUEUE_ID, ENV, undefined);
        expect(ctx.posted().filter((m: any) => m.command === 'nodeUpdated')).toEqual([]);
    });
});

describe('Webhook edit credentials', () => {
    const edit = { id: ENDPOINT_ID, target: TARGET, storedAuthType: 'NotSpecified' };
    const values = { name: 'renamed', url: 'https://example.test', webhookKey: ' ', pairs: [] };

    it.each(['WebhookKey', 'HttpHeader', 'HttpQueryString'])('requires credentials when changing to %s', async authType => {
        expect(() => webhookFormMessage({ ...values, authType }, edit)).toThrow(/secret/);
        const ctx = open();
        await ctx.panel.handleMessage({ command: 'updateEntity', entityType: 'webhook', id: ENDPOINT_ID,
            target: TARGET, fields: { name: values.name, authType, value: ' ', keyValuePairs: [] } });
        expect(ctx.errors()).toEqual(['Failed to update webhook: Enter a secret for the new auth type.']);
        expect(ctx.daemon.serviceEndpointsUpdate).not.toHaveBeenCalled();
    });

    it.each(['HttpHeader', 'HttpQueryString'])('rejects a value without a key on create and edit for %s', authType => {
        const input = { ...values, authType, pairs: [{ key: '  ', value: 'secret' }] };
        expect(() => webhookFormMessage(input)).toThrow(/key and a value/);
        expect(() => webhookFormMessage(input, { ...edit, storedAuthType: authType })).toThrow(/key and a value/);
        expect(webhookSecretFields(authType, authType).pairHint).toMatch(/not shown.*empty.*replace them all/i);
        expect(webhookSecretFields(authType, 'WebhookKey').pairHint).toBe('');
    });

    it.each(['HttpHeader', 'HttpQueryString'])('rejects an incomplete %s row even alongside a complete pair', async authType => {
        const ctx = open();
        const pairs = [{ key: 'one', value: 'secret' }, { key: 'two', value: '  ' }];
        const input = { ...values, authType, pairs };
        for (const source of [undefined, edit, { ...edit, storedAuthType: authType }]) {
            expect.soft(() => webhookFormMessage(input, source)).toThrow(/key and a value/);
        }
        const fields = { name: input.name, url: input.url, authType, keyValuePairs: pairs };
        await ctx.panel.handleMessage({ command: 'registerEntity', entityType: 'webhook', fields });
        await ctx.panel.handleMessage({ command: 'updateEntity', entityType: 'webhook', id: ENDPOINT_ID, target: TARGET, fields });
        expect(ctx.errors()).toEqual([
            'Failed to register webhook: Enter a key and a value for each pair.',
            'Failed to update webhook: Enter a key and a value for each pair.',
        ]);
        expect(ctx.daemon.serviceEndpointsRegister).not.toHaveBeenCalled();
        expect(ctx.daemon.serviceEndpointsUpdate).not.toHaveBeenCalled();
    });

    it('refuses an update carrying a secret without its auth type', async () => {
        const ctx = open();
        await ctx.panel.handleMessage({ command: 'updateEntity', entityType: 'webhook', id: ENDPOINT_ID,
            target: TARGET, fields: { name: values.name, value: 'new key' } });
        expect(ctx.errors()).toEqual(['Failed to update webhook: Select the auth type for the new secret.']);
        expect(ctx.daemon.serviceEndpointsUpdate).not.toHaveBeenCalled();
    });

    it('keeps an unlisted auth type on rename', () => {
        const [options, selected] = webhookAuthSelect({ authType: 'NotSpecified' });
        expect(options).toContainEqual({ value: 'NotSpecified', label: 'NotSpecified' });
        expect(selected).toBe('NotSpecified');
        const message = webhookFormMessage({ ...values, authType: selected }, edit);
        expect(message.fields).toEqual({ name: values.name, url: values.url });
    });

    it('offers to keep a stored key only for an unchanged WebhookKey', () => {
        expect(webhookSecretFields('WebhookKey', 'WebhookKey').keyPlaceholder).toMatch(/keep the stored key/);
        expect(webhookSecretFields('WebhookKey', 'HttpHeader').keyPlaceholder).toBe('');
        expect(webhookSecretFields('HttpHeader', 'WebhookKey').keyPlaceholder).toBe('');
    });

    it('replaces an unchanged type’s key with its authType', async () => {
        const ctx = open();
        const message = webhookFormMessage({ ...values, authType: 'WebhookKey', webhookKey: 'new key' },
            { ...edit, storedAuthType: 'WebhookKey' });
        expect(message.fields.authType).toBe('WebhookKey');
        await ctx.panel.handleMessage(message);
        expect(ctx.daemon.serviceEndpointsUpdate).toHaveBeenCalledWith(ENDPOINT_ID,
            { name: values.name, url: values.url, authType: 'WebhookKey', authValue: 'new key' }, ENV, undefined);
    });
});

describe('Stored select values', () => {
    it.each([
        ['userClaim', 'UserInfo'], ['authType', 'ACS'], ['messageFormat', 'BinaryXML'],
        ['userClaim', undefined], ['authType', null], ['messageFormat', undefined],
    ] as const)('shows %s as stored (%s)', (field, stored) => {
        const [options, selected] = serviceBusSelects('eventhub', { [field]: stored })[field];
        expect(selected).toBe(stored ?? '');
        expect(options.find(option => option.value === selected)?.label).toBe(stored ?? 'Not set');
    });
});

describe('Service endpoint form field access (#1860 round 2)', () => {
    function accessOf<F extends string>(fields: readonly F[], fn: (f: F, isUpdate: boolean) => string, isUpdate: boolean) {
        return Object.fromEntries(fields.map(f => [f, fn(f, isUpdate)])) as Record<string, string>;
    }

    it('hides on the Service Bus create form exactly the fields register cannot save', () => {
        const access = accessOf(Object.keys(SERVICE_BUS_FORM_FIELDS) as ServiceBusFormField[], serviceBusFieldAccess, false);
        expect(Object.keys(access).filter(f => access[f] === 'hidden')).toEqual(['description']);
        expect(Object.keys(access).filter(f => access[f] === 'readOnly')).toEqual([]);
    });

    it('locks on the Service Bus edit form every field update cannot save, and the auth type that goes with them', () => {
        const access = accessOf(Object.keys(SERVICE_BUS_FORM_FIELDS) as ServiceBusFormField[], serviceBusFieldAccess, true);
        expect(Object.keys(access).filter(f => access[f] === 'editable')).toEqual(['name', 'description']);
        expect(Object.keys(access).filter(f => access[f] === 'readOnly')).toEqual([
            'namespaceAddress', 'path', 'authType', 'sasKeyName', 'sasKey', 'sasToken', 'messageFormat', 'userClaim',
        ]);
    });

    it('hides and locks nothing on the webhook forms: register and update can save every field', () => {
        for (const isUpdate of [false, true]) {
            const access = accessOf(Object.keys(WEBHOOK_FORM_FIELDS) as WebhookFormField[], webhookFieldAccess, isUpdate);
            expect(Object.values(access).every(a => a === 'editable')).toBe(true);
        }
    });
});

// ── Round 3: the detail after a save, and late responses ─────────────────────

function deferred<T = void>() {
    let resolve!: (value: T) => void;
    const promise = new Promise<T>(res => { resolve = res; });
    return { promise, resolve };
}

const TOPIC_ID = 'cccccccc-0000-0000-0000-000000000003';
const HUB_ID = 'dddddddd-0000-0000-0000-000000000004';

/**
 * A panel over a fake daemon that keeps the endpoint records: update writes the fields it was given
 * (as the daemon would), get and list read the stored record. A read can be held with hold(id).
 */
async function openWithStore() {
    const opened = open();
    const store = new Map<string, Record<string, unknown>>([
        [ENDPOINT_ID, { ...WEBHOOK_DTO }],
        [QUEUE_ID, { ...QUEUE_DTO }],
        [TOPIC_ID, { ...QUEUE_DTO, id: TOPIC_ID, name: 'events', contractType: 'Topic', path: 'events' }],
        [HUB_ID, { ...QUEUE_DTO, id: HUB_ID, name: 'telemetry', contractType: 'EventHub', path: 'telemetry', messageFormat: 'Json' }],
    ]);
    let held: { id: string; gate: Promise<void> } | null = null;
    opened.daemon.pluginsList.mockImplementation(async () => ({
        assemblies: [], packages: [], customApis: [], dataSources: [], serviceEndpoints: [...store.values()].map(r => ({ ...r })),
    }));
    opened.daemon.serviceEndpointsGet.mockImplementation(async (id: string) => {
        const endpoint = { ...store.get(id)! };
        if (held && held.id === id) { const { gate } = held; held = null; await gate; }
        return { endpoint };
    });
    opened.daemon.serviceEndpointsUpdate.mockImplementation(async (id: string, fields: Record<string, unknown>) => {
        const record = store.get(id)!;
        for (const key of ['name', 'description', 'url', 'authType'] as const) {
            if (fields[key] !== undefined) record[key] = fields[key];
        }
        return { id };
    });
    await opened.panel.loadTree();
    /** Holds the next serviceEndpoints/get for id until the returned function is called. */
    const hold = (id: string) => { const d = deferred(); held = { id, gate: d.promise }; return d.resolve; };
    return { ...opened, store, hold, posted: () => host.panels.at(-1).webview.postMessage.mock.calls.map((call: any[]) => call[0]) };
}

/**
 * The webview's side, applying the host's messages in order with the same shared functions
 * plugins-panel.ts calls (receiveDetail for detailLoaded; serviceEndpointEditSource for the Update action).
 */
function webview(ctx: Awaited<ReturnType<typeof openWithStore>>) {
    const selection: PluginSelection = { selectedNodeId: null, detailState: EMPTY_DETAIL_STATE };
    let recovery: Promise<void> | undefined;
    let delivered = 0;
    const treeNames = new Map<string, string>();
    const nodes = new Map<string, any>();
    const deliver = () => {
        const messages = ctx.posted();
        for (; delivered < messages.length; delivered++) {
            const m = messages[delivered];
            if (m.command === 'treeLoaded') {
                for (const n of m.data.serviceEndpoints) { treeNames.set(n.id, n.name); nodes.set(n.name, n); }
            } else if (m.command === 'nodeUpdated' && treeNames.has(m.node.id)) {
                treeNames.set(m.node.id, m.node.name);
            } else if (m.command === 'endpointWriteFinished') {
                selection.detailState = endpointWriteFinished(selection.detailState, m.nodeId, m.seq);
            } else if ((m.command === 'error' || m.command === 'endpointEditCancelled') && m.endpoint) {
                const read = recoverEndpointUpdate(selection, m.endpoint);
                if (read) recovery = ctx.panel.handleMessage(read);
            } else if (m.command === 'detailLoaded') {
                selection.detailState = receiveDetail(selection.detailState, selection.selectedNodeId, m) ?? selection.detailState;
            }
        }
    };
    const selectMessage = (node: any) => ({ command: 'selectNode', nodeId: node.id, nodeType: node.nodeType });
    return {
        node: (name: string) => { deliver(); return nodes.get(name); },
        /** The user clicks a tree node: the webview marks it selected and posts selectNode. */
        click(node: any): Promise<void> { deliver(); selection.selectedNodeId = node.id; return ctx.panel.handleMessage(selectMessage(node)); },
        /** As click, but the selectNode message has not reached the host yet; call the result to send it. */
        clickNotYetSent(node: any): () => Promise<void> { deliver(); selection.selectedNodeId = node.id; return () => ctx.panel.handleMessage(selectMessage(node)); },
        /** The user presses Update: what the form opens with (undefined: no Update action). */
        openEdit() { deliver(); return serviceEndpointEditSource(selection.detailState, selection.selectedNodeId); },
        /** The user presses Save on the form: the message it posts goes to the host. */
        async save(message: ReturnType<typeof webhookFormMessage>): Promise<void> {
            deliver();
            if (message.command !== 'updateEntity') throw new Error('Expected an edit');
            selection.detailState = endpointEditPosted(selection.detailState, serviceEndpointNodeIdOf(message.id));
            await ctx.panel.handleMessage(message);
            deliver();
            await recovery;
        },
        changeEnvironment() { clearDetailSelection(selection); },
        selectedNode() { return selection.selectedNodeId; },
        detailSeq() { deliver(); return selection.detailState.seq; },
        shownDetail() { deliver(); return selection.detailState.detail; },
        treeName(nodeId: string) { deliver(); return treeNames.get(nodeId); },
    };
}

/** The Service Bus edit form's inputs as it fills them from a detail (secrets blank), with the user's changes. */
function serviceBusEditValues(detail: Record<string, unknown>, changes: Partial<ServiceBusFormValues>): ServiceBusFormValues {
    return {
        name: String(detail['name'] ?? ''), namespaceAddress: String(detail['namespaceAddress'] ?? ''), path: String(detail['path'] ?? ''),
        authType: String(detail['authType'] ?? 'SASKey'), sasKeyName: '', sasKey: '', sasToken: '',
        messageFormat: String(detail['messageFormat'] ?? ''), userClaim: String(detail['userClaim'] ?? 'None'),
        description: String(detail['description'] ?? ''),
        ...changes,
    };
}

describe('Plugins panel service endpoint detail after a save (#1860 round 3)', () => {
    it('ignores a pre-save read of the selected node delivered after its read-back', async () => {
        const ctx = await openWithStore();
        const ui = webview(ctx);
        const node = ui.node('orders');
        await ui.click(node);
        const first = ui.openEdit()!;
        const seq = ui.detailSeq();
        const release = ctx.hold(QUEUE_ID);
        const reading = ui.click(node);
        const saving = ui.save(serviceBusFormMessage('queue', serviceBusEditValues(first.detail, { name: 'renamed' }),
            { id: QUEUE_ID, target: first.readTarget }));
        expect(ui.openEdit()).toBeUndefined();
        expect(ui.detailSeq()).toBe(seq);
        await saving;
        expect(ui.openEdit()?.detail.name).toBe('renamed');
        release();
        await reading;
        expect(ctx.posted().at(-1)).toMatchObject({ command: 'detailLoaded', detail: { name: 'orders' } });
        expect(ui.openEdit()?.detail.name).toBe('renamed');
    });

    it('ignores a same-node detail arriving while the write is pending', async () => {
        const ctx = await openWithStore();
        const ui = webview(ctx);
        const node = ui.node('hook');
        await ui.click(node);
        const first = ui.openEdit()!;
        const release = ctx.hold(ENDPOINT_ID);
        const reading = ui.click(node);
        const write = deferred<{ id: string }>();
        ctx.daemon.serviceEndpointsUpdate.mockReturnValueOnce(write.promise);
        const saving = ui.save(webhookFormMessage({
            name: 'saved', url: String(first.detail.url), authType: 'WebhookKey', webhookKey: '', pairs: [],
        }, { id: ENDPOINT_ID, target: first.readTarget, storedAuthType: 'WebhookKey' }));
        release();
        await reading;
        expect(ui.openEdit()).toBeUndefined();
        ctx.store.get(ENDPOINT_ID)!.name = 'saved';
        write.resolve({ id: ENDPOINT_ID });
        await saving;
        expect(ui.openEdit()?.detail.name).toBe('saved');
    });

    it('clears the selection and edit source on environment change until another read completes', async () => {
        const ctx = await openWithStore();
        const ui = webview(ctx);
        const node = ui.node('orders');
        await ui.click(node);
        expect(ui.openEdit()?.detail.name).toBe('orders');
        ui.changeEnvironment();
        expect(ui.selectedNode()).toBeNull();
        expect(ui.shownDetail()).toBeNull();
        expect(ui.openEdit()).toBeUndefined();
        ctx.store.get(QUEUE_ID)!.name = 'new environment';
        const reading = ui.click(node);
        expect(ui.openEdit()).toBeUndefined();
        await reading;
        expect(ui.openEdit()?.detail.name).toBe('new environment');
    });

    it.each(['refused', 'dismissed', 'write failed'] as const)('restores the edit action from a fresh read when the update is %s', async outcome => {
        const ctx = await openWithStore();
        const ui = webview(ctx);
        await ui.click(ui.node('orders'));
        const first = ui.openEdit()!;
        ctx.store.get(QUEUE_ID)!.name = 'current name';
        ctx.daemon.serviceEndpointsUpdate.mockRejectedValueOnce(new Error('write error'));
        const target = outcome === 'refused' ? { environmentUrl: 'https://elsewhere.test' } : first.readTarget;
        host.confirm = outcome !== 'dismissed';
        try {
            await ui.save(serviceBusFormMessage('queue', serviceBusEditValues(first.detail, { name: 'changed' }), { id: QUEUE_ID, target }));
        } finally {
            host.confirm = true;
        }
        expect(ctx.daemon.serviceEndpointsUpdate).toHaveBeenCalledTimes(outcome === 'write failed' ? 1 : 0);
        if (outcome === 'dismissed') expect(ctx.errors()).toEqual([]);
        else expect(ctx.errors()[0]).toMatch(outcome === 'refused' ? /another environment/ : /write error/);
        expect(ui.openEdit()?.detail.name).toBe('current name');
    });

    it.each(['succeeds', 'fails'] as const)('drops the old record read after a panel reload during the save when the read-back %s', async outcome => {
        const ctx = await openWithStore();
        const ui = webview(ctx);
        const node = ui.node('orders');
        await ui.click(node);
        const first = ui.openEdit()!;
        const write = deferred<{ id: string }>();
        ctx.daemon.serviceEndpointsUpdate.mockReturnValueOnce(write.promise);
        const saving = ui.save(serviceBusFormMessage('queue', serviceBusEditValues(first.detail, { name: 'saved' }), { id: QUEUE_ID, target: first.readTarget }));
        ui.changeEnvironment();
        await ui.click(node);
        expect(ui.openEdit()?.detail.name).toBe('orders');
        if (outcome === 'fails') ctx.daemon.serviceEndpointsGet.mockRejectedValueOnce(new Error('read error'));
        ctx.store.get(QUEUE_ID)!.name = 'saved';
        write.resolve({ id: QUEUE_ID });
        await saving;
        expect(ui.openEdit()?.detail.name).toBe(outcome === 'fails' ? undefined : 'saved');
        await ui.click(node);
        expect(ui.openEdit()?.detail.name).toBe('saved');
    });

    it('reports a saved change when only the read-back fails and reopens it after reselection', async () => {
        const ctx = await openWithStore();
        const ui = webview(ctx);
        const node = ui.node('orders');
        await ui.click(node);
        const first = ui.openEdit()!;
        const release = ctx.hold(QUEUE_ID);
        const reading = ui.click(node);
        ctx.daemon.serviceEndpointsGet.mockRejectedValueOnce(new Error('read error'));
        await ui.save(serviceBusFormMessage('queue', serviceBusEditValues(first.detail, { name: 'saved' }), { id: QUEUE_ID, target: first.readTarget }));
        expect(ctx.errors()).toEqual(['The change was saved, but the record could not be read again: read error. Select it again.']);
        release();
        await reading;
        expect(ui.openEdit()).toBeUndefined();
        await ui.click(node);
        expect(ui.openEdit()?.detail.name).toBe('saved');
    });

    it('a second edit of a queue starts from the saved record: rename, reopen, change only the description', async () => {
        const ctx = await openWithStore();
        const ui = webview(ctx);
        await ui.click(ui.node('orders'));

        const first = ui.openEdit()!;
        expect(first.target).toEqual({ form: 'serviceBus', contract: 'queue' });
        expect(first.detail['name']).toBe('orders');
        await ui.save(serviceBusFormMessage('queue', serviceBusEditValues(first.detail, { name: 'orders-v2' }), { id: String(first.detail['id']), target: first.readTarget }));

        const second = ui.openEdit()!;
        // Soft, so a stale form also shows what the second save would send.
        expect.soft(second.detail['name']).toBe('orders-v2');
        await ui.save(serviceBusFormMessage('queue', serviceBusEditValues(second.detail, { description: 'second edit' }), { id: String(second.detail['id']), target: second.readTarget }));

        expect(ctx.errors()).toEqual([]);
        const calls = ctx.daemon.serviceEndpointsUpdate.mock.calls.map((c: any[]) => [c[0], c[1]]);
        expect(calls).toEqual([
            [QUEUE_ID, { name: 'orders-v2', description: 'old text' }],
            [QUEUE_ID, { name: 'orders-v2', description: 'second edit' }],
        ]);
        expect(ctx.store.get(QUEUE_ID)).toMatchObject({ name: 'orders-v2', description: 'second edit' });
        expect(ui.shownDetail()).toMatchObject({ id: QUEUE_ID, name: 'orders-v2', description: 'second edit' });
        expect(ui.openEdit()!.detail).toMatchObject({ name: 'orders-v2', description: 'second edit' });
        expect(ui.treeName(serviceEndpointNodeIdOf(QUEUE_ID))).toBe('orders-v2');
    });

    it('reopening a webhook after Save shows the saved values', async () => {
        const ctx = await openWithStore();
        const ui = webview(ctx);
        await ui.click(ui.node('hook'));

        const first = ui.openEdit()!;
        expect(first.target).toEqual({ form: 'webhook' });
        await ui.save(webhookFormMessage({
            name: 'hook-v2', url: 'https://example.test/v2', authType: String(first.detail['authType']), webhookKey: '', pairs: [],
        }, { id: String(first.detail['id']), target: first.readTarget, storedAuthType: String(first.detail.authType) }));

        expect(ctx.errors()).toEqual([]);
        const reopened = ui.openEdit()!;
        expect(reopened.target).toEqual({ form: 'webhook' });
        expect(reopened.detail).toMatchObject({ id: ENDPOINT_ID, name: 'hook-v2', url: 'https://example.test/v2' });
        expect(ui.shownDetail()).toMatchObject({ name: 'hook-v2', url: 'https://example.test/v2' });
    });

    for (const { name, id, contract } of [
        { name: 'events', id: TOPIC_ID, contract: 'topic' as const },
        { name: 'telemetry', id: HUB_ID, contract: 'eventhub' as const },
    ]) {
        it(`reopening a ${contract} after Save shows the saved values`, async () => {
            const ctx = await openWithStore();
            const ui = webview(ctx);
            await ui.click(ui.node(name));

            const first = ui.openEdit()!;
            expect(first.target).toEqual({ form: 'serviceBus', contract });
            await ui.save(serviceBusFormMessage(contract,
                serviceBusEditValues(first.detail, { name: `${name}-v2`, description: 'saved' }), { id: String(first.detail['id']), target: first.readTarget }));

            expect(ctx.errors()).toEqual([]);
            const reopened = ui.openEdit()!;
            expect(reopened.target).toEqual({ form: 'serviceBus', contract });
            expect(reopened.detail).toMatchObject({ id, name: `${name}-v2`, description: 'saved' });
            expect(ui.shownDetail()).toMatchObject({ id, name: `${name}-v2`, description: 'saved' });
        });
    }

    it('a late read-back of A does not replace B, selected meanwhile; A\'s tree name still updates', async () => {
        const ctx = await openWithStore();
        const ui = webview(ctx);
        await ui.click(ui.node('orders'));
        const a = ui.openEdit()!;

        // Save A; hold its read-back (the second get for A).
        const releaseReadBack = ctx.hold(QUEUE_ID);
        const saving = ui.save(serviceBusFormMessage('queue', serviceBusEditValues(a.detail, { name: 'orders-v2' }), { id: QUEUE_ID, target: a.readTarget }));
        await new Promise(resolve => setTimeout(resolve, 0));
        expect(ctx.daemon.serviceEndpointsUpdate).toHaveBeenCalledTimes(1);

        expect(ui.openEdit()).toBeUndefined();

        // Select B before A's read-back resolves; B's detail arrives.
        await ui.click(ui.node('hook'));
        expect(ui.shownDetail()).toMatchObject({ id: ENDPOINT_ID, name: 'hook' });

        releaseReadBack();
        await saving;

        expect(ctx.errors()).toEqual([]);
        expect(ui.shownDetail()).toMatchObject({ id: ENDPOINT_ID, name: 'hook' });
        const edit = ui.openEdit()!;
        expect(edit.target).toEqual({ form: 'webhook' });
        expect(edit.detail).toMatchObject({ id: ENDPOINT_ID, name: 'hook' });
        expect(ui.treeName(serviceEndpointNodeIdOf(QUEUE_ID))).toBe('orders-v2');
    });

    it('a late detail load for A, arriving after B is selected, does not replace B\'s detail', async () => {
        const ctx = await openWithStore();
        const ui = webview(ctx);

        // Select A; its detail load is slow.
        const releaseA = ctx.hold(QUEUE_ID);
        const loadingA = ui.click(ui.node('orders'));

        // The user selects B; the host answers A before B's selectNode reaches it.
        const sendSelectB = ui.clickNotYetSent(ui.node('hook'));
        releaseA();
        await loadingA;
        expect(ctx.posted().filter((m: any) => m.command === 'detailLoaded').map((m: any) => m.detail.id)).toEqual([QUEUE_ID]);
        expect(ui.shownDetail()).toBeNull();
        expect(ui.openEdit()).toBeUndefined();

        await sendSelectB();
        expect(ui.shownDetail()).toMatchObject({ id: ENDPOINT_ID, name: 'hook' });
        expect(ui.openEdit()!.target).toEqual({ form: 'webhook' });
    });
});

function serviceEndpointNodeIdOf(id: string): string {
    return `serviceendpoint:${id}`;
}

// ── Unknown entity types still fail ──────────────────────────────────────────

describe('Plugins panel unknown entity type', () => {
    it('refuses registration with the existing error and calls no daemon method', async () => {
        const { daemon, panel, errors } = open();

        await panel.handleMessage({ command: 'registerEntity', entityType: 'serviceendpoint_bogus', fields: { name: 'x' } });

        expect(errors()).toEqual(['Failed to register serviceendpoint_bogus: Unknown entity type for registration: serviceendpoint_bogus']);
        expect(daemon.serviceEndpointsRegister).not.toHaveBeenCalled();
    });

    it('refuses update with the existing error and calls no daemon method', async () => {
        const { daemon, panel, errors } = open();

        await panel.handleMessage({ command: 'updateEntity', entityType: 'serviceendpoint_bogus', id: ENDPOINT_ID, fields: { name: 'x' } });

        expect(errors()).toEqual(['Failed to update serviceendpoint_bogus: Unknown entity type for update: serviceendpoint_bogus']);
        expect(daemon.serviceEndpointsUpdate).not.toHaveBeenCalled();
    });
});
