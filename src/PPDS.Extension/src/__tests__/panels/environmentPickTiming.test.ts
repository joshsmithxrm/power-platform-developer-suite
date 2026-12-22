import { afterEach, describe, expect, it, vi } from 'vitest';
import { window } from 'vscode';
import type * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { ConnectionReferencesPanel } from '../../panels/ConnectionReferencesPanel.js';
import { EnvironmentVariablesPanel } from '../../panels/EnvironmentVariablesPanel.js';
import { ImportJobsPanel } from '../../panels/ImportJobsPanel.js';
import { PluginsPanel } from '../../panels/PluginsPanel.js';
import { QueryPanel } from '../../panels/QueryPanel.js';
import { WebResourcesPanel } from '../../panels/WebResourcesPanel.js';
import { showContextPicker } from '../../panels/environmentPicker.js';
import type { WebResourceFileSystemProvider } from '../../providers/WebResourceFileSystemProvider.js';

// What a panel shows and keeps when the user picks an environment while the daemon still owes an answer:
// #2123, an answer about the pick itself; #2122, one that the panel asked for while it was starting.

const host = vi.hoisted(() => ({ panels: [] as any[] }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1 },
    ProgressLocation: { Notification: 15 },
    CancellationTokenSource: class { token = { isCancellationRequested: false }; cancel = vi.fn(); dispose = vi.fn(); },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/'), parse: (value: string) => value },
    env: { clipboard: { writeText: vi.fn() }, openExternal: vi.fn() },
    window: {
        showInformationMessage: vi.fn(), showWarningMessage: vi.fn(), showErrorMessage: vi.fn(), showSaveDialog: vi.fn(),
        withProgress: (_options: unknown, task: (...args: unknown[]) => unknown) => task({}, { onCancellationRequested: () => ({ dispose: vi.fn() }) }),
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
    workspace: { getConfiguration: () => ({ get: (_key: string, fallback: unknown) => fallback }) },
}));
vi.mock('../../panels/environmentPicker.js', () => ({ getEnvironmentPickerHtml: () => '', showContextPicker: vi.fn() }));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));
vi.mock('../../commands/queryHistoryCommand.js', () => ({ showQueryHistory: vi.fn() }));

const FILE = { fsPath: 'f' } as vscode.Uri;
const DEFAULT_SOLUTION = 'fd140aaf-4df4-11dd-bd17-0019b9312238';
const A = 'https://a.crm.dynamics.com';
const C = 'https://c.crm.dynamics.com';
const PICK = { profileName: 'q', url: C, displayName: 'Env C', type: null };

type Held = 'authList' | 'envList' | 'envConfigGet';

/** A daemon that answers at once, except for the next call of a method after `hold`. */
function fakeDaemon() {
    const gates = new Map<Held, Promise<void>>();
    const hold = (name: Held): (() => void) => {
        let release!: () => void;
        gates.set(name, new Promise<void>(resolve => { release = resolve; }));
        return release;
    };
    const answer = <TArgs extends unknown[]>(name: Held, value: (...args: TArgs) => unknown) => vi.fn(async (...args: TArgs) => {
        const gate = gates.get(name);
        gates.delete(name);
        await gate;
        return value(...args);
    });
    const daemon = {
        onDidReconnect: vi.fn(() => ({ dispose: vi.fn() })),
        authList: answer('authList', () => ({
            activeProfile: 'p', profiles: [{ index: 1, name: 'p', isActive: true, environment: null }, { index: 2, name: 'q', isActive: false, environment: null }],
        })),
        envList: answer('envList', () => ({ environments: [{ apiUrl: A, environmentId: 'id-a' }, { apiUrl: C, environmentId: 'id-c' }] })),
        envConfigGet: answer('envConfigGet', (url: string) => url === A
            ? { resolvedColor: 'Red', resolvedType: 'Development' }
            : { resolvedColor: 'Blue', resolvedType: 'Production' }),
        importJobsList: vi.fn(async () => ({ jobs: [], totalCount: 0 })),
        pluginsList: vi.fn(async () => ({ assemblies: [], packages: [] })),
        dataProvidersList: vi.fn(async () => ({ dataProviders: [], dataSources: [] })),
        solutionsList: vi.fn(async () => ({ solutions: [] })),
        webResourcesList: vi.fn(async () => ({ resources: [], totalCount: 0 })),
        environmentVariablesList: vi.fn(async () => ({ variables: [], totalCount: 0 })),
        connectionReferencesList: vi.fn(async () => ({ references: [], totalCount: 0 })),
        environmentVariablesSyncDeploymentSettings: vi.fn(async () => ({ filePath: 'f', environmentVariables: { added: 1, removed: 2, preserved: 3 }, connectionReferences: { added: 4, removed: 5, preserved: 6 } })),
        querySql: vi.fn(async () => ({ success: true, columns: [], records: [], count: 0, moreRecords: false, pagingCookie: null, executionTimeMs: 1 })),
    };
    return { daemon, hold };
}

const uri = 'test:' as unknown as vscode.Uri;
const context = { globalState: { get: (_key: string, fallback: unknown) => fallback, update: vi.fn() } } as unknown as vscode.ExtensionContext;
const fsp = { registerEnvironment: vi.fn(), openWebResource: vi.fn(), onDidSaveWebResource: vi.fn(() => ({ dispose: vi.fn() })) };

const query = (daemon: DaemonClient) => QueryPanel.show(uri, daemon, undefined, A, 'Env A');
const importJobs = (daemon: DaemonClient) => ImportJobsPanel.show(uri, daemon, A, 'Env A');
const plugins = (daemon: DaemonClient) => PluginsPanel.show(uri, daemon, A, 'Env A');
const variables = (daemon: DaemonClient) => EnvironmentVariablesPanel.show(uri, daemon, context, A, 'Env A');
const references = (daemon: DaemonClient) => ConnectionReferencesPanel.show(uri, daemon, A, 'Env A');
const webResources = (daemon: DaemonClient) => WebResourcesPanel.show(uri, daemon, context, A, 'Env A', fsp as unknown as WebResourceFileSystemProvider);

const opened: { dispose(): void }[] = [];
afterEach(() => {
    for (const panel of opened.splice(0)) panel.dispose();
    host.panels.length = 0;
    vi.clearAllMocks();
    vi.mocked(window.showSaveDialog).mockReset(); // An answer that a test did not use must not reach the next one.
});

function open(show: (daemon: DaemonClient) => unknown) {
    const { daemon, hold } = fakeDaemon();
    const panel = show(daemon as unknown as DaemonClient) as any;
    opened.push(panel);
    const webviewPanel = host.panels.at(-1);
    const posted = (): any[] => webviewPanel.webview.postMessage.mock.calls.map((call: any[]) => call[0]);
    return {
        panel, daemon, hold, posted,
        title: (): string => webviewPanel.title,
        toolbar: () => posted().filter(message => message.command === 'updateEnvironment').at(-1),
        pick: (): Promise<void> => {
            vi.mocked(showContextPicker).mockResolvedValueOnce(PICK);
            return panel.handleMessage({ command: 'requestEnvironmentList' });
        },
    };
}

const settle = () => new Promise<void>(resolve => setTimeout(resolve, 0));

describe('a pick is shown before the daemon has answered (#2123)', () => {
    /** A started panel on A, whose next call of `held` stays unanswered. */
    async function started(show: (daemon: DaemonClient) => unknown, held: Held) {
        const owner = open(show);
        await owner.panel.handleMessage({ command: 'ready' });
        await vi.waitFor(() => expect(owner.toolbar()).toMatchObject({ name: 'Env A', envColor: 'Red' }));
        await settle();
        return { ...owner, release: owner.hold(held) };
    }

    it.each<[string, (daemon: DaemonClient) => unknown, Held]>([
        ['Data Explorer, configuration', query, 'envConfigGet'],
        ['Import Jobs, configuration', importJobs, 'envConfigGet'],
        ['Import Jobs, environment list', importJobs, 'envList'],
        ['Plugins, environment list', plugins, 'envList'],
    ])('%s', async (_name, show, held) => {
        const { panel, pick, toolbar, title, release } = await started(show, held);

        const picking = pick();
        await settle();
        expect(toolbar()).toMatchObject({ name: 'Env C', profileName: 'q', envType: null, envColor: null });
        expect(title()).toContain('q \u00B7 Env C');

        release();
        await picking;
        expect(toolbar()).toMatchObject({ name: 'Env C', profileName: 'q', envType: 'Production', envColor: 'Blue' });
        expect(panel.environmentUrl).toBe(C);
    });

    it('takes the rows of the previous environment off the page at once', async () => {
        const jobs = await started(importJobs, 'envList');
        const picking = jobs.pick();
        await settle();
        expect(jobs.posted().at(-1)).toEqual({ command: 'loading', environmentChanged: true });
        jobs.release();
        await picking;

        const tree = await started(plugins, 'envList');
        const pickingInTree = tree.pick();
        await settle();
        expect(tree.posted().at(-1)).toEqual({ command: 'loading', target: { environmentUrl: C, profileName: 'q' } });
        tree.release();
        await pickingInTree;
    });

    it.each<[string, (daemon: DaemonClient) => unknown, string | null]>([
        ['Environment Variables', variables, null],
        ['Connection References', references, DEFAULT_SOLUTION],
    ])('%s syncs no solution of the previous environment in the new one', async (_name, show, solutionOfC) => {
        const { panel, daemon, pick, posted, release } = await started(show, 'envList');
        const sent = daemon.environmentVariablesSyncDeploymentSettings;
        await panel.handleMessage({ command: 'filterBySolution', solutionId: 'solution-of-a' });

        // Started on A, but the file is chosen after the pick: still A and its solution.
        let choose!: (file: vscode.Uri) => void;
        vi.mocked(window.showSaveDialog).mockReturnValueOnce(new Promise(resolve => { choose = resolve; }));
        const syncing = panel.handleMessage({ command: 'syncDeploymentSettings' });
        const picking = pick();
        await settle();
        choose(FILE);
        await syncing;
        expect(sent.mock.calls).toEqual([['solution-of-a', 'f', A, 'p', expect.anything()]]);
        expect(posted().at(-1)).toEqual({ command: 'syncEnded', text: 'Sync of Env A complete.  Env vars: +1 -2 =3  Connection refs: +4 -5 =6' });

        // Started while the daemon still owes the answer about C.
        sent.mockClear();
        vi.mocked(window.showSaveDialog).mockResolvedValueOnce(FILE);
        await panel.handleMessage({ command: 'syncDeploymentSettings' });
        expect(sent.mock.calls).toEqual(solutionOfC === null ? [] : [[solutionOfC, 'f', C, 'q', expect.anything()]]);

        release();
        await picking;
    });

    it.each<[string, (daemon: DaemonClient) => unknown, boolean, string]>([
        ['Environment Variables', variables, false, 'Sync of Env A failed: No access'],
        ['Environment Variables', variables, true, 'Sync of Env A cancelled: it timed out or you cancelled it.'],
        ['Connection References', references, false, 'Sync of Env A failed: No access'],
        ['Connection References', references, true, 'Sync of Env A cancelled: it timed out or you cancelled it.'],
    ])('%s: after a pick, “$3” names the environment of the sync', async (_name, show, cancelled, text) => {
        const { panel, daemon, pick, posted, release } = await started(show, 'envList');
        await panel.handleMessage({ command: 'filterBySolution', solutionId: 'solution-of-a' });
        let end!: () => void;
        const ended = new Promise<void>(resolve => { end = resolve; });
        daemon.environmentVariablesSyncDeploymentSettings.mockImplementationOnce(async (...args: any[]) => {
            await ended;
            if (cancelled) args[4].cancel();
            throw new Error('No access');
        });
        vi.mocked(window.showSaveDialog).mockResolvedValueOnce(FILE);

        const syncing = panel.handleMessage({ command: 'syncDeploymentSettings' });
        const picking = pick();
        await settle();
        end();
        await syncing;
        expect(posted().at(-1)).toEqual({ command: 'syncEnded', text });

        release();
        await picking;
    });

    it('opens no web resource under the id of the previous environment', async () => {
        const { panel, pick, release } = await started(webResources, 'envList');
        expect(fsp.registerEnvironment).toHaveBeenLastCalledWith('id-a', A, 'p');

        const picking = pick();
        await settle();
        await panel.handleMessage({ command: 'openWebResource', id: '1', name: 'a.js', isTextType: true, webResourceType: 3 });
        // With id-a, documents that are open from A would save to C.
        expect(fsp.openWebResource).not.toHaveBeenCalled();

        release();
        await picking;
        expect(fsp.registerEnvironment.mock.calls.filter(call => call[0] === 'id-a').map(call => call[1])).toEqual([A]);
        expect(fsp.registerEnvironment).toHaveBeenLastCalledWith('id-c', C, 'q');
    });
});

describe('a pick made while the panel starts is not overwritten by the start (#2122)', () => {
    it.each<[string, (daemon: DaemonClient) => unknown, Held]>([
        ['Data Explorer, profile list', query, 'authList'],
        ['Data Explorer, configuration', query, 'envConfigGet'],
        ['Import Jobs, profile list', importJobs, 'authList'],
        ['Import Jobs, environment list', importJobs, 'envList'],
        ['Import Jobs, configuration', importJobs, 'envConfigGet'],
    ])('%s', async (_name, show, held) => {
        const { panel, daemon, hold, pick, posted, toolbar, title } = open(show);
        const release = hold(held);
        const starting = panel.handleMessage({ command: 'ready' });
        await vi.waitFor(() => expect(daemon[held]).toHaveBeenCalled());

        await pick();
        const picked = posted().length;
        release();
        await starting;
        await settle();

        expect(panel).toMatchObject({
            profileName: 'q', environmentUrl: C, environmentDisplayName: 'Env C', environmentType: 'Production', environmentColor: 'Blue',
        });
        expect(posted()).toHaveLength(picked);
        expect(toolbar()).toMatchObject({ name: 'Env C', profileName: 'q', envType: 'Production', envColor: 'Blue' });
        expect(title()).toContain('q \u00B7 Env C');
        if (show === importJobs) {
            expect(panel.environmentId).toBe('id-c');
            expect(daemon.importJobsList.mock.calls).toEqual([[undefined, C, 'q']]);
        } else {
            await panel.handleMessage({ command: 'executeQuery', sql: 'SELECT name FROM account', language: 'sql' });
            expect(daemon.querySql.mock.calls).toEqual([[expect.objectContaining({ environmentUrl: C, profileName: 'q' }), expect.anything()]]);
        }
    });
});
