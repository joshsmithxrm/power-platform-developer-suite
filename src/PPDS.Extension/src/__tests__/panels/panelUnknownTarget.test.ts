import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { ConnectionReferencesPanel } from '../../panels/ConnectionReferencesPanel.js';
import { EnvironmentVariablesPanel } from '../../panels/EnvironmentVariablesPanel.js';
import { ImportJobsPanel } from '../../panels/ImportJobsPanel.js';
import { MetadataBrowserPanel } from '../../panels/MetadataBrowserPanel.js';
import { PluginTracesPanel } from '../../panels/PluginTracesPanel.js';
import { QueryPanel } from '../../panels/QueryPanel.js';
import { SolutionsPanel } from '../../panels/SolutionsPanel.js';
import { WebResourcesPanel } from '../../panels/WebResourcesPanel.js';

// #2156, #2075: a panel that could not read the profile list knows no profile and no environment. A request
// without them would act on whichever profile is active by then, so the panel must not send one.

const host = vi.hoisted(() => ({ panels: [] as any[], warning: vi.fn(), information: vi.fn() }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1 },
    ThemeIcon: class {},
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/') },
    env: { clipboard: { writeText: vi.fn() }, openExternal: vi.fn() },
    CancellationTokenSource: class { token = { isCancellationRequested: false, onCancellationRequested: vi.fn() }; cancel = vi.fn(); dispose = vi.fn(); },
    window: {
        showInformationMessage: host.information, showWarningMessage: host.warning, showErrorMessage: vi.fn(),
        createWebviewPanel: vi.fn(() => {
            const panel: any = {
                reveal: vi.fn(), dispose: vi.fn(), title: '', onDidDispose: vi.fn(() => ({ dispose: vi.fn() })),
                webview: {
                    asWebviewUri: (uri: string) => uri, cspSource: 'test:', postMessage: vi.fn(),
                    onDidReceiveMessage: vi.fn((receive: (message: unknown) => void) => { panel.receive = receive; return { dispose: vi.fn() }; }),
                },
            };
            host.panels.push(panel);
            return panel;
        }),
    },
    workspace: { getConfiguration: () => ({ get: (_key: string, fallback: unknown) => fallback }) },
}));
vi.mock('../../panels/environmentPicker.js', () => ({ getEnvironmentPickerHtml: () => '', getEnvironmentButtonHtml: () => '', showContextPicker: vi.fn() }));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));
vi.mock('../../commands/queryHistoryCommand.js', () => ({ showQueryHistory: vi.fn() }));

const ENV = 'https://a.crm.dynamics.com';
const IDENTITY = 'a1'.repeat(32);
const LIST = { profiles: [{ index: 1, name: 'main', profileIdentity: IDENTITY, isActive: true, environment: { url: ENV, displayName: 'Org A', environmentId: 'id-a' } }] };
const uri = 'test:' as unknown as vscode.Uri;
const context = { globalState: { get: (_key: string, fallback: unknown) => fallback, update: vi.fn() } } as unknown as vscode.ExtensionContext;
const flush = () => new Promise<void>(resolve => setTimeout(resolve, 0));

/** Every daemon request the panel made, except reading the profile list. */
const requests: [string, unknown[]][] = [];
const authList = vi.fn();
/** Settles when the daemon answers the request that was just made. */
let answered: (name: string) => Promise<void> = () => Promise.resolve();
let reconnect: () => void = () => undefined;
const daemon = new Proxy({}, {
    get: (_target, name: string) => {
        if (name === 'authList') return authList;
        if (name === 'onDidReconnect') return (run: () => void) => { reconnect = run; return { dispose: vi.fn() }; };
        if (name === 'onDidChangeState') return () => ({ dispose: vi.fn() });
        return (...args: unknown[]) => {
            requests.push([name, args]);
            return answered(name).then(() => ({ environments: [], solutions: [], traces: [], variables: [], resources: [], entities: [], globalChoices: [], jobs: [], references: [], items: [], totalCount: 0 }));
        };
    },
}) as unknown as DaemonClient;

const opened: { dispose(): void }[] = [];
beforeEach(() => {
    host.warning.mockResolvedValue(undefined);
    vi.spyOn(console, 'debug').mockImplementation(() => undefined);
});
afterEach(() => {
    for (const panel of opened.splice(0)) panel.dispose();
    host.panels.length = 0;
    requests.length = 0;
    answered = () => Promise.resolve();
    vi.restoreAllMocks();
    vi.resetAllMocks();
});

async function send(message: unknown): Promise<void> {
    host.panels[0].receive(message);
    await flush();
}

describe.each([
    ['set the trace level', () => PluginTracesPanel.show(uri, daemon), { command: 'setTraceLevel', level: 'All' }],
    ['delete traces', () => PluginTracesPanel.show(uri, daemon), { command: 'deleteTraces', ids: ['1'] }],
    ['delete old traces', () => PluginTracesPanel.show(uri, daemon), { command: 'deleteOlder' }],
    ['save an environment variable', () => EnvironmentVariablesPanel.show(uri, daemon, context), { command: 'saveVariable', schemaName: 'x', value: '1' }],
    ['publish everything', () => WebResourcesPanel.show(uri, daemon, context), { command: 'publishAll' }],
    ['create a table', () => MetadataBrowserPanel.show(uri, daemon), { command: 'createTable' }],
    ['run a query', () => QueryPanel.show(uri, daemon), { command: 'executeQuery', sql: 'SELECT 1', language: 'sql' }],
    ['refresh', () => PluginTracesPanel.show(uri, daemon), { command: 'refresh' }],
] as [string, () => { dispose(): void } | undefined, { command: string }][])('a panel that could not read the profile list, asked to %s', (_what, show, message) => {
    async function openWithoutList(): Promise<void> {
        authList.mockRejectedValue(new Error('not reachable'));
        opened.push(show()!);
        await send({ command: 'ready' });
        expect(authList).toHaveBeenCalledTimes(1);
        expect(requests).toEqual([]);
    }

    it('sends nothing and says so while the list cannot be read', async () => {
        await openWithoutList();
        await send(message);
        expect(authList).toHaveBeenCalledTimes(2);
        expect(requests).toEqual([]);
        expect(host.warning).toHaveBeenCalledExactlyOnceWith(
            'Nothing was done, because this panel does not know its profile and environment. Choose an environment in the panel, then try again.');
    });

    it('shows its profile and environment once the list can be read, before it acts', async () => {
        await openWithoutList();
        authList.mockResolvedValue(LIST);
        await send(message);

        expect(host.panels[0].title).toMatch(/^Plugin Traces \u00B7 Org A$|main \u00B7 Org A/);
        if (message.command === 'refresh') {
            expect(host.warning).not.toHaveBeenCalled();
        } else {
            expect(host.warning).toHaveBeenCalledExactlyOnceWith(
                'Nothing was done, because this panel had not read its profile and environment. It now uses Org A with profile "main". Check them, then try again.');
        }
        expect(requests.map(([name]) => name).filter(name => /delete|set(?!s)|publish|create|query/i.test(name))).toEqual([]);
    });
});

/** The messages a page sends by itself while it loads, in its order: the calls outside every function in its script. */
function sentOnLoad(page: string): { command: string }[] {
    const script = readFileSync(resolve(__dirname, '../../panels/webview', `${page}.ts`), 'utf8');
    return [...script.matchAll(/^vscode\.postMessage\(\{ command: '(\w+)' \}\);/gm)].map(match => ({ command: match[1] }));
}

describe.each([
    ['connection-references-panel', () => ConnectionReferencesPanel.show(uri, daemon), true],
    ['environment-variables-panel', () => EnvironmentVariablesPanel.show(uri, daemon, context), true],
    ['import-jobs-panel', () => ImportJobsPanel.show(uri, daemon), false],
    ['metadata-browser-panel', () => MetadataBrowserPanel.show(uri, daemon), false],
    ['plugin-traces-panel', () => PluginTracesPanel.show(uri, daemon), false],
    ['query-panel', () => QueryPanel.show(uri, daemon), false],
    ['solutions-panel', () => SolutionsPanel.show(uri, daemon), false],
    ['web-resources-panel', () => WebResourcesPanel.show(uri, daemon, context), true],
] as [string, () => { dispose(): void } | undefined, boolean][])('%s, with the messages its page sends as it loads', (page, show, asksForSolutions) => {
    async function open(): Promise<void> {
        const messages = sentOnLoad(page);
        expect(messages.at(-1)).toEqual({ command: 'ready' });
        expect(messages.some(message => message.command === 'requestSolutionList')).toBe(asksForSolutions);
        opened.push(show()!);
        for (const message of messages) host.panels[0].receive(message);
        await flush();
        await flush();
    }
    const solutionRequests = () => requests.filter(([name]) => name === 'solutionsList').map(([, args]) => JSON.stringify(args));

    it('opens for the active profile without a warning, and gets its solution list', async () => {
        authList.mockResolvedValue(LIST);
        await open();

        expect(host.warning).not.toHaveBeenCalled();
        expect(host.panels[0].title).toMatch(/^Plugin Traces \u00B7 Org A$|main \u00B7 Org A/);
        if (asksForSolutions) expect(solutionRequests()).not.toEqual([]);
        for (const request of solutionRequests()) {
            expect(request).toContain(ENV);
            expect(request).toContain(`main#${IDENTITY}`);
        }
    });

    it('shows no warning when the profile list cannot be read, and gets its solution list from the next start', async () => {
        authList.mockRejectedValue(new Error('not reachable'));
        await open();
        expect(host.warning).not.toHaveBeenCalled();
        expect(requests).toEqual([]);

        authList.mockResolvedValue(LIST);
        await send({ command: 'refresh' });
        expect(host.warning).not.toHaveBeenCalled();
        if (asksForSolutions) expect(solutionRequests()).not.toEqual([]);
    });
});

describe('Web Resources with a remembered solution that this environment does not have', () => {
    it('loads the list without it, as the filter shows', async () => {
        authList.mockResolvedValue(LIST);
        const remembered = { globalState: {
            get: (key: string, fallback: unknown) => key === 'ppds.webResources.solutionId' ? 'elsewhere' : fallback, update: vi.fn(),
        } } as unknown as vscode.ExtensionContext;
        opened.push(WebResourcesPanel.show(uri, daemon, remembered)!);
        // The daemon answers one request after the other, so the first solution list arrives well before the second.
        let last = Promise.resolve();
        answered = () => last = last.then(flush);
        for (const message of sentOnLoad('web-resources-panel')) host.panels[0].receive(message);
        await vi.waitFor(() => expect(requests.map(([name]) => name)).toContain('webResourcesList'));
        for (let i = 0; i < 5; i++) await flush();

        const lists = requests.filter(([name]) => name === 'webResourcesList').map(([, args]) => args[0]);
        expect(lists).toEqual([undefined]);
        expect(host.panels[0].webview.postMessage).toHaveBeenCalledWith(expect.objectContaining({ command: 'filterState', solutionId: null }));
    });
});

describe('Data Explorer without a known profile', () => {
    it('completes nothing, because the daemon would read the active profile\'s environment', async () => {
        authList.mockRejectedValue(new Error('not reachable'));
        opened.push(QueryPanel.show(uri, daemon)!);
        await send({ command: 'ready' });
        await send({ command: 'requestCompletions', requestId: 7, sql: 'SELECT ', cursorOffset: 7, language: 'sql' });

        expect(requests).toEqual([]);
        expect(host.panels[0].webview.postMessage).toHaveBeenCalledWith({ command: 'completionResult', requestId: 7, items: [] });
        expect(host.warning).not.toHaveBeenCalled();
    });
});

describe('Clear in a Data Explorer that does not know its profile', () => {
    it('gives no warning, because it only empties the panel', async () => {
        authList.mockRejectedValue(new Error('not reachable'));
        opened.push(QueryPanel.show(uri, daemon)!);
        await send({ command: 'ready' });
        await send({ command: 'clearResults' });
        expect(host.warning).not.toHaveBeenCalled();
        expect(authList).toHaveBeenCalledTimes(1);
    });
});

describe('a panel that is still reading the profile list', () => {
    it('runs a query after that, on the profile and environment it shows', async () => {
        let answer!: (list: unknown) => void;
        authList.mockReturnValue(new Promise(resolve => { answer = resolve; }));
        opened.push(QueryPanel.show(uri, daemon)!);
        await send({ command: 'ready' });
        await send({ command: 'executeQuery', sql: 'SELECT name FROM account', language: 'sql' });
        expect(requests).toEqual([]);

        answer(LIST);
        await flush();
        const [, args] = requests.find(([name]) => name === 'querySql')!;
        expect(JSON.stringify(args)).toContain(`main#${IDENTITY}`);
        expect(JSON.stringify(args)).toContain(ENV);
        expect(host.warning).not.toHaveBeenCalled();
    });
});

describe('a panel that could not read the profile list, after the daemon reconnects', () => {
    it('reads the list again instead of loading without a profile', async () => {
        authList.mockRejectedValue(new Error('not reachable'));
        opened.push(PluginTracesPanel.show(uri, daemon)!);
        await send({ command: 'ready' });
        reconnect();
        await flush();
        expect(authList).toHaveBeenCalledTimes(2);
        expect(requests).toEqual([]);
    });
});
