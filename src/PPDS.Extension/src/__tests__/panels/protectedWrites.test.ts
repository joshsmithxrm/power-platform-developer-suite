import { readFileSync } from 'node:fs';
import { join } from 'node:path';

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type * as vscode from 'vscode';
import { ErrorCodes, ResponseError } from 'vscode-jsonrpc/node';

import type { DaemonClient } from '../../daemonClient.js';
import { ConnectionReferencesPanel } from '../../panels/ConnectionReferencesPanel.js';
import { EnvironmentVariablesPanel } from '../../panels/EnvironmentVariablesPanel.js';
import { MetadataBrowserPanel } from '../../panels/MetadataBrowserPanel.js';
import { PluginTracesPanel } from '../../panels/PluginTracesPanel.js';
import { WebResourcesPanel } from '../../panels/WebResourcesPanel.js';
import { showErrorWithReport } from '../../utils/errorNotify.js';

// Every write of a panel, against a daemon that has the environment saved as Production (#1722, #1728). The panel shows
// another type, as it does when discovery lists the environment as a Sandbox: the question must not. The writes of
// the Plugins panel are in pluginsPanelWrites.test.ts and pluginTreeCommands.test.ts, a save of a web resource in
// WebResourceFileSystemProvider.test.ts.

const host = vi.hoisted(() => ({ ask: vi.fn(), info: vi.fn(), input: vi.fn(), pick: vi.fn(), panels: [] as any[] }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1 },
    ThemeIcon: class {},
    CancellationTokenSource: class { token = {}; cancel = vi.fn(); dispose = vi.fn(); },
    ProgressLocation: { Notification: 15 },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/') },
    env: { clipboard: { writeText: vi.fn() }, openExternal: vi.fn() },
    window: {
        showWarningMessage: host.ask, showInformationMessage: host.info, showInputBox: host.input, showQuickPick: host.pick, showErrorMessage: vi.fn(),
        createWebviewPanel: () => {
            const panel = {
                reveal: vi.fn(), dispose: vi.fn(), title: '', onDidDispose: () => ({ dispose: vi.fn() }),
                webview: { asWebviewUri: (uri: string) => uri, cspSource: 'test:', postMessage: vi.fn(), onDidReceiveMessage: () => ({ dispose: vi.fn() }) },
            };
            host.panels.push(panel);
            return panel;
        },
    },
}));
vi.mock('../../panels/environmentPicker.js', () => ({ getEnvironmentPickerHtml: () => '', getEnvironmentButtonHtml: () => '', showContextPicker: vi.fn() }));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));

/** What vscode-jsonrpc rejects an open request with when the daemon ends. */
const LOST = new ResponseError(ErrorCodes.PendingResponseRejected, 'Pending response rejected since connection got disposed');
const uri = 'test:' as unknown as vscode.Uri;
const context = { globalState: { get: (_key: string, fallback: unknown) => fallback, update: vi.fn() } } as unknown as vscode.ExtensionContext;
const references = (daemon: DaemonClient, url: string) => ConnectionReferencesPanel.show(uri, daemon, url, 'Env A');
const variables = (daemon: DaemonClient, url: string) => EnvironmentVariablesPanel.show(uri, daemon, context, url, 'Env A');
const resources = (daemon: DaemonClient, url: string) => WebResourcesPanel.show(uri, daemon, context, url, 'Env A');
const traces = (daemon: DaemonClient, url: string) => PluginTracesPanel.show(uri, daemon, url, 'Env A');
const metadata = (daemon: DaemonClient, url: string) => MetadataBrowserPanel.show(uri, daemon, url, 'Env A');

/** What the user does, the client method it ends in, the question, and whether a second time asks again. */
const WRITES: [string, (daemon: DaemonClient, url: string) => unknown, object, keyof DaemonClient, string, 'once' | 'every time'][] = [
    ['bind a connection', references, { command: 'bindConnection', logicalName: 'r', connectionId: 'c' }, 'connectionReferencesBind', 'Bind a connection to r?', 'once'],
    ['clear a connection', references, { command: 'bindConnection', logicalName: 'r', connectionId: null }, 'connectionReferencesBind', 'Clear the connection of r?', 'once'],
    ['save a variable', variables, { command: 'saveVariable', schemaName: 'v', value: '1' }, 'environmentVariablesSet', 'Change the value of v?', 'once'],
    ['publish the selection', resources, { command: 'publishSelected', ids: ['1', '2'] }, 'webResourcesPublish', 'Publish 2 web resources?', 'every time'],
    ['publish all', resources, { command: 'publishAll' }, 'webResourcesPublishAll', 'Publish all customizations? This publishes everything, not just web resources.', 'every time'],
    ['delete traces', traces, { command: 'deleteTraces', ids: ['1'] }, 'pluginTracesDelete', 'Delete the selected trace? This cannot be undone.', 'every time'],
    ['delete old traces', traces, { command: 'deleteOlder' }, 'pluginTracesDelete', 'Delete 3 traces older than 7 days? This cannot be undone.', 'every time'],
    ['set the trace level', traces, { command: 'setTraceLevel', level: 'Off' }, 'pluginTracesSetTraceLevel', 
        "Set tracing to 'Off' in Env A? No plugin writes a trace then. The traces that are there stay.", 'every time'],
    ['trace everything', traces, { command: 'setTraceLevel', level: 'All' }, 'pluginTracesSetTraceLevel',
        "Set tracing to 'All' in Env A? Every run of a plugin writes a trace then. This uses storage and slows the environment a little. Turn it off when you are done.", 'every time'],
    ['create a table', metadata, { command: 'createTable' }, 'metadataCreateTable', 'Create table typed?', 'once'],
    ['create a column', metadata, { command: 'createColumn', entityLogicalName: 't' }, 'metadataCreateColumn', 'Create column typed in t?', 'once'],
    ['delete a table', metadata, { command: 'deleteTable', entityLogicalName: 't' }, 'metadataDeleteTable', 'Delete table t? This cannot be undone.', 'every time'],
    ['delete a column', metadata, { command: 'deleteColumn', entityLogicalName: 't', columnLogicalName: 'c' }, 'metadataDeleteColumn', 'Delete column c of t? This cannot be undone.', 'every time'],
];
const METHODS = new Set<string>(WRITES.map(([, , , method]) => method));

let environments = 0;
let panel: any;
/** A panel on an environment that no other test has confirmed. */
function open(
    show: (daemon: DaemonClient, url: string) => unknown,
    { savedType = 'Production', outcome }: { savedType?: string | null; outcome?: () => unknown } = {},
) {
    const url = `https://a${environments++}.crm.dynamics.com`;
    const sent: unknown[][] = [];
    const daemon = new Proxy({}, {
        get: (_target, name: string) => name === 'onDidReconnect' || name === 'onDidChangeState' ? () => ({ dispose: vi.fn() }) : async (...args: unknown[]) => {
            if (name === 'envConfigGet') return { environmentUrl: args[0], ...(args[0] === url && savedType ? { type: savedType } : {}), resolvedType: 'Sandbox' };
            if (!METHODS.has(name)) return { references: [], variables: [], resources: [], traces: [{ id: 'x', typeName: 'A.B', createdOn: '2026-12-24T10:00:00Z', depth: 1 }], entities: [], optionSets: [], totalCount: name === 'pluginTracesList' ? 3 : 0 };
            sent.push([name, ...args]);
            if (args.at(-1) !== url || args.at(-2) !== 'p') {
                throw new ResponseError(-32000, 'refused', { code: 'Environment.ConfirmationRequired', protectedEnvironment: { url, type: savedType } });
            }
            if (outcome) return outcome();
            return { success: true, reference: { logicalName: 'r', isBound: true, flows: [] }, publishedCount: 2, deletedCount: 1 };
        },
    });
    panel = show(daemon as DaemonClient, url);
    panel.profileName = 'p';
    panel.environmentType = 'Sandbox';
    return { url, sent, confirmed: () => sent.filter(args => args.at(-1) === url && args.at(-2) === 'p' && args.at(-3) === url) };
}

beforeEach(() => {
    host.ask.mockImplementation(async (_question: string, _options: unknown, button: string) => button);
    host.input.mockResolvedValue('typed');
    // One mock answers every list: the name of a picked item, or the age of the traces to delete.
    host.pick.mockImplementation(async (items: unknown) => (Array.isArray(items) && items.find(item => item?.hours === 168)) || 'picked');
});
afterEach(() => {
    panel.dispose();
    vi.resetAllMocks();
});

describe.each(WRITES)('%s in Production', (_what, show, message, method, question, times) => {
    it('asks with the environment in the question, and writes there although the panel moves meanwhile', async () => {
        const { url, confirmed } = open(show);
        host.ask.mockImplementationOnce(async (_question: string, _options: unknown, button: string) => {
            Object.assign(panel, { environmentUrl: 'https://b.crm.dynamics.com', environmentDisplayName: 'Env B', profileName: 'q' });
            panel.invalidateRequests();
            return button;
        });

        await panel.handleMessage(message);

        expect(host.ask).toHaveBeenCalledTimes(1);
        expect(host.ask.mock.calls[0][0]).toBe(question);
        expect(host.ask.mock.calls[0][1]).toMatchObject({ modal: true });
        expect(host.ask.mock.calls[0][1].detail).toContain('Environment: Env A (Production)\nProfile: p');
        expect(confirmed()).toHaveLength(1);
        expect(confirmed()[0].slice(-3)).toEqual([url, 'p', url]);
        // The page shows Env B by then, so the result says where it happened.
        expect(host.info).toHaveBeenCalledExactlyOnceWith(expect.stringContaining('Env A'));
    });

    it('says so when the environment has no saved type, whatever the panel shows', async () => {
        const { confirmed } = open(show, { savedType: null });
        await panel.handleMessage(message);
        expect(host.ask.mock.calls[0][1].detail).toContain('Environment: Env A (no saved type)\nProfile: p');
        expect(confirmed()).toHaveLength(1);
    });

    it('writes nothing without a yes, and is not refused for good', async () => {
        const { sent, confirmed } = open(show);
        host.ask.mockResolvedValueOnce(undefined);
        await panel.handleMessage(message);
        expect(confirmed()).toEqual([]);
        expect(sent.every(args => args.at(-1) === undefined)).toBe(true);

        await panel.handleMessage(message);
        expect(confirmed()).toHaveLength(1);
    });

    it(`asks ${times}`, async () => {
        const { confirmed } = open(show);
        await panel.handleMessage(message);
        await panel.handleMessage(message);
        expect(confirmed()).toHaveLength(2);
        expect(host.ask).toHaveBeenCalledTimes(times === 'once' ? 1 : 2);
        expect(method).toBe(confirmed()[0][0]);
    });
});

describe.each(WRITES)('%s when the daemon ends before it answers', (_what, show, message) => {
    const lost = 'so the change may have been made. Check it before you try again.';
    const loseIt = (): never => { throw LOST; };

    it('says on the page that the change may have been made, and does not send it again', async () => {
        const { confirmed } = open(show, { outcome: loseIt });
        await panel.handleMessage(message);
        expect(confirmed()).toHaveLength(1);
        const texts = host.panels.at(-1).webview.postMessage.mock.calls.map(([sent]: any[]) => sent.message ?? sent.error ?? sent.text).filter(Boolean);
        expect(texts).toEqual([expect.stringContaining(lost)]);
        expect(showErrorWithReport).not.toHaveBeenCalled();
    });

    it('says it in a notification with the environment when the panel has moved', async () => {
        open(show, { outcome: () => {
            Object.assign(panel, { environmentUrl: 'https://b.crm.dynamics.com', environmentDisplayName: 'Env B' });
            panel.invalidateRequests();
            return loseIt();
        } });
        await panel.handleMessage(message);
        expect(showErrorWithReport).toHaveBeenCalledExactlyOnceWith(expect.stringContaining(lost));
        expect(showErrorWithReport).toHaveBeenCalledWith(expect.stringContaining('Env A'));
    });
});

it('reports a variable that was not found as not saved, and does not close the dialog', async () => {
    open(variables, { outcome: () => ({ success: false }) });
    await panel.handleMessage({ command: 'saveVariable', schemaName: 'v', value: '1' });
    const posted = host.panels.at(-1).webview.postMessage.mock.calls.map(([sent]: any[]) => sent);
    expect(posted).toEqual([{ command: 'variableNotSaved', schemaName: 'v', message: 'Failed to save v: it was not found. It may have been deleted.' }]);
});

it('covers every write that the client can confirm', () => {
    const client = readFileSync(join(__dirname, '../../daemonClient.ts'), 'utf8');
    const all = [...client.matchAll(/async (\w+)\([^)]*confirmEnvironment\?: string/g)].map(match => match[1]);
    const elsewhere = /^(plugins|serviceEndpoints|customApis|webResourcesUpdate$)/;
    expect(all.length).toBeGreaterThan(20);
    expect(all.filter(name => !METHODS.has(name) && !elsewhere.test(name))).toEqual([]);
    open(traces);
});
