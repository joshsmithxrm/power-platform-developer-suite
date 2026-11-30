/**
 * #1860: the Plugins panel's webhook and Service Bus forms must reach the daemon's
 * serviceEndpoints/register and serviceEndpoints/update methods.
 *
 * Each case builds the message with the same builder the webview's form calls on submit
 * (webhookFormMessage / serviceBusFormMessage), passes it to the host's real message handler,
 * and checks the exact named parameters handed to a fake daemon client. Nothing leaves the process.
 */
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { PluginsPanel } from '../../panels/PluginsPanel.js';
import {
    serviceBusFormMessage,
    serviceBusMessageFormatOptions,
    webhookFormMessage,
    type ServiceBusContract,
    type ServiceBusFormValues,
} from '../../panels/webview/shared/service-endpoint-form.js';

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

const HANDLER = fileURLToPath(new URL(
    '../../../../PPDS.Cli/Commands/Serve/Handlers/RpcMethodHandler.ServiceEndpoints.cs', import.meta.url));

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
            pairs: [{ key: ' x-api-key ', value: ' a"b<c>&d ' }, { key: '', value: 'dropped' }, { key: 'x-two', value: '2' }],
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
        }, ENDPOINT_ID);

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
        }, ENDPOINT_ID));

        expect(errors()).toEqual([]);
        expect(daemon.serviceEndpointsUpdate.mock.calls[0][1]).toEqual({
            name: 'hook', url: 'https://example.test/hook', authType: 'WebhookKey',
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

            await panel.handleMessage(serviceBusFormMessage(contract, serviceBusValues(contract), ENDPOINT_ID));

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
