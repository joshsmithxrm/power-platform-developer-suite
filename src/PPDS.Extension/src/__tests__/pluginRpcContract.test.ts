import * as fs from 'fs';
import * as path from 'path';

import { beforeEach, describe, expect, it, vi } from 'vitest';

// Parameter-level contract between the extension's DaemonClient and the daemon (#1730). The
// fixture lists the exact params each client method sends; the .NET side
// (ExtensionRpcContractTests) checks the same fixture against the handlers' declared parameters.

const mockConnection = vi.hoisted(() => ({
    listen: vi.fn(),
    sendRequest: vi.fn(),
    onNotification: vi.fn(),
    dispose: vi.fn(),
}));
const ui = vi.hoisted(() => ({ quickPick: [] as unknown[], inputBox: [] as unknown[] }));

vi.mock('vscode', () => ({
    ProgressLocation: { Notification: 15 },
    QuickPickItemKind: { Separator: -1 },
    workspace: { getConfiguration: () => ({ get: (key: string, fallback: unknown) => (key === 'daemon.allowPathFallback' ? true : fallback) }) },
    EventEmitter: class { event = vi.fn(); fire = vi.fn(); dispose = vi.fn(); },
    window: {
        showErrorMessage: vi.fn(),
        showInformationMessage: vi.fn(),
        withProgress: (_options: unknown, task: () => unknown) => task(),
        showQuickPick: vi.fn((items: Array<{ manual?: boolean }>) =>
            Promise.resolve(ui.quickPick.shift() === 'manual' ? items.find(i => i.manual) : items.find(i => !('manual' in i) && 'profileName' in i))),
        showInputBox: vi.fn(() => Promise.resolve(ui.inputBox.shift())),
    },
}));
vi.mock('vscode-jsonrpc/node', () => ({
    // The start-up handshake is answered here, so sendRequest sees only the requests under test.
    createMessageConnection: vi.fn(() => ({
        ...mockConnection,
        sendRequest: (method: string, ...rest: unknown[]) =>
            method === 'daemon/hello'
                ? Promise.resolve({ protocolVersion: 1, capabilities: [], daemonVersion: '2.0.0-test' })
                : mockConnection.sendRequest(method, ...rest),
    })),
    StreamMessageReader: vi.fn(),
    StreamMessageWriter: vi.fn(),
    RequestType: class { constructor(public method: string, public paramStructures?: unknown) {} },
    ParameterStructures: { byPosition: 1, byName: 2, auto: 0 },
}));
vi.mock('child_process', () => ({
    spawn: vi.fn(() => ({
        stdout: { on: vi.fn() }, stdin: { on: vi.fn() }, stderr: { on: vi.fn() },
        on: vi.fn(), removeListener: vi.fn(), kill: vi.fn(),
    })),
}));

import { DaemonClient } from '../daemonClient.js';
import { showContextPicker } from '../panels/environmentPicker.js';

interface ContractRequest { client: string; method: string; params: Record<string, unknown> }

const FIXTURE = path.resolve(__dirname, '../../../../tests/fixtures/rpc-contracts/extension-plugin-requests.json');
const requests = (JSON.parse(fs.readFileSync(FIXTURE, 'utf8')) as { requests: ContractRequest[] }).requests;

/** Calls the client method a request belongs to with the values the request carries. */
function send(client: DaemonClient, request: ContractRequest): Promise<unknown> {
    const p = request.params as Record<string, any>;
    const env = p.environmentUrl as string | undefined;
    const profile = p.profileName as string | undefined;
    switch (request.client) {
        case 'pluginsRegisterAssembly': return client.pluginsRegisterAssembly({ id: p.id }, p.content, undefined, env, profile);
        case 'pluginsRegisterPackage': return client.pluginsRegisterPackage({ id: p.id }, p.content, undefined, env, profile);
        case 'pluginsToggleStep': return client.pluginsToggleStep(p.id, p.enabled, env, profile);
        case 'pluginsUnregister': return client.pluginsUnregister(p.type, p.id, p.force, env, profile);
        case 'pluginsDownloadBinary': return client.pluginsDownloadBinary(p.type, p.id, env, profile);
        case 'serviceEndpointsUnregister': return client.serviceEndpointsUnregister(p.id, p.force, env, profile);
        case 'customApisUnregister': return client.customApisUnregister(p.id, p.force, env, profile);
        case 'envConfigSet': return client.envConfigSet({ environmentUrl: p.environmentUrl });
        default: throw new Error(`No client call for ${request.client}`);
    }
}

describe('extension → daemon plugin request contract', () => {
    let client: DaemonClient;

    beforeEach(async () => {
        vi.clearAllMocks();
        client = new DaemonClient('/test/extension', { trace: vi.fn(), debug: vi.fn(), info: vi.fn(), warn: vi.fn(), error: vi.fn() } as never);
        mockConnection.sendRequest.mockResolvedValue({ activeProfile: null, activeProfileIndex: null, profiles: [], saved: true });
        await client.authList(); // connect once so each call below is the only request it sends
        mockConnection.sendRequest.mockClear();
    });

    it('the fixture covers every method the plugin tree commands and binary update call', () => {
        expect(requests.map(r => r.method)).toEqual(expect.arrayContaining([
            'plugins/registerAssembly', 'plugins/registerPackage', 'plugins/toggleStep', 'plugins/unregister',
            'plugins/downloadBinary', 'serviceEndpoints/unregister', 'customApis/unregister', 'env/config/set',
        ]));
    });

    it.each(requests.map(r => [r.method, r] as const))('%s is sent with exactly the contract params', async (_method, request) => {
        await send(client, request);
        expect(mockConnection.sendRequest).toHaveBeenCalledExactlyOnceWith(request.method, request.params);
    });

    it('the environment picker saves a typed URL with env/config/set and no undeclared profileName', async () => {
        const daemon = {
            authList: vi.fn().mockResolvedValue({ activeProfile: 'dev', profiles: [{ index: 1, name: 'dev', identity: 'u' }] }),
            envList: vi.fn().mockResolvedValue({ environments: [] }),
            envConfigSet: vi.fn().mockResolvedValue({ saved: true }),
        };
        ui.quickPick.push('manual', 'profile');
        ui.inputBox.push(' https://contract.crm.dynamics.com ');

        const result = await showContextPicker(daemon as unknown as DaemonClient);

        const contract = requests.find(r => r.method === 'env/config/set')!;
        expect(daemon.envConfigSet).toHaveBeenCalledExactlyOnceWith(contract.params);
        expect(result).toMatchObject({ profileName: 'dev', url: 'https://contract.crm.dynamics.com' });
    });
});
