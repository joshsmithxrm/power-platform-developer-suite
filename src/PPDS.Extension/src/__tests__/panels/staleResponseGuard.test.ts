import { afterEach, describe, expect, it, vi } from 'vitest';
import type * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { ConnectionReferencesPanel } from '../../panels/ConnectionReferencesPanel.js';
import { EnvironmentVariablesPanel } from '../../panels/EnvironmentVariablesPanel.js';
import { ImportJobsPanel } from '../../panels/ImportJobsPanel.js';
import { MetadataBrowserPanel } from '../../panels/MetadataBrowserPanel.js';
import { PluginTracesPanel } from '../../panels/PluginTracesPanel.js';
import { SolutionsPanel } from '../../panels/SolutionsPanel.js';
import { showContextPicker } from '../../panels/environmentPicker.js';

const host = vi.hoisted(() => ({ panels: [] as any[] }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1 },
    ThemeIcon: class {},
    CancellationTokenSource: class { token = {}; cancel = vi.fn(); dispose = vi.fn(); },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/') },
    env: { clipboard: { writeText: vi.fn() }, openExternal: vi.fn() },
    window: {
        showInformationMessage: vi.fn(),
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
vi.mock('../../panels/environmentPicker.js', () => ({ getEnvironmentPickerHtml: () => '', getEnvironmentButtonHtml: () => '', showContextPicker: vi.fn() }));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));

const ENV_A = 'https://a.crm.dynamics.com';
const ENV_B = 'https://b.crm.dynamics.com';

interface Deferred<T> { promise: Promise<T>; resolve: (value: T) => void; reject: (reason: unknown) => void }
function deferred<T = any>(): Deferred<T> {
    let resolve!: (value: T) => void;
    let reject!: (reason: unknown) => void;
    const promise = new Promise<T>((res, rej) => { resolve = res; reject = rej; });
    return { promise, resolve, reject };
}

const flush = () => new Promise<void>(resolve => setTimeout(resolve, 0));

function job(id: string) {
    return {
        id, solutionName: id, status: 'Succeeded', progress: 100, createdBy: 'a', createdOn: '', startedOn: '',
        completedOn: '', duration: '', operationContext: null,
    };
}
const jobs = (...ids: string[]) => ({ jobs: ids.map(job), totalCount: ids.length });

const toEnv = (url: string) => ({ profileName: 'p', url, displayName: url, type: null }) as never;

const panels: { dispose(): void }[] = [];

afterEach(() => {
    for (const panel of panels.splice(0)) panel.dispose();
    host.panels.length = 0;
    vi.resetAllMocks();
});

function baseDaemon<T extends Record<string, unknown>>(extra: T) {
    return {
        onDidReconnect: vi.fn(() => ({ dispose: vi.fn() })),
        onDidChangeState: vi.fn(() => ({ dispose: vi.fn() })),
        authList: vi.fn().mockResolvedValue({ profiles: [{ index: 1, name: 'main', isActive: true, environment: null }] }),
        envList: vi.fn().mockResolvedValue({ environments: [] }),
        envConfigGet: vi.fn().mockResolvedValue({}),
        ...extra,
    };
}

function messagesOf(webviewIndex = host.panels.length - 1) {
    const webview = host.panels[webviewIndex].webview;
    return () => webview.postMessage.mock.calls.map((call: any[]) => call[0]);
}

function importJobsPanel(importJobsList: ReturnType<typeof vi.fn>, extra: Record<string, unknown> = {}) {
    const daemon = baseDaemon({ importJobsList, ...extra });
    const panel: any = ImportJobsPanel.show({} as vscode.Uri, daemon as unknown as DaemonClient, ENV_A, 'A');
    panels.push(panel);
    const posted = messagesOf();
    const loaded = () => posted().filter((m: any) => m.command === 'importJobsLoaded').map((m: any) => m.jobs.map((j: any) => j.id));
    return { panel, daemon, posted, loaded };
}

describe('WebviewPanelBase stale response guard', () => {
    it('drops a slow list response for the previous environment after an environment switch', async () => {
        const oldLoad = deferred();
        const { panel, loaded } = importJobsPanel(vi.fn()
            .mockReturnValueOnce(oldLoad.promise)
            .mockResolvedValueOnce(jobs('new-job')));
        vi.mocked(showContextPicker).mockResolvedValue(toEnv(ENV_B));

        void panel.handleMessage({ command: 'ready' });
        await flush();
        await panel.handleMessage({ command: 'requestEnvironmentList' });
        expect(loaded()).toEqual([['new-job']]);

        oldLoad.resolve(jobs('old-job'));
        await flush();
        expect(loaded()).toEqual([['new-job']]);
    });

    it('drops an old-environment response that lands during the picker awaits, before the reload starts', async () => {
        // Only the environment check can drop this one: no newer load has started yet.
        const oldLoad = deferred();
        const envList = deferred();
        const { panel, loaded, daemon } = importJobsPanel(vi.fn()
            .mockReturnValueOnce(oldLoad.promise)
            .mockResolvedValueOnce(jobs('new-job')));
        daemon.envList.mockReturnValue(envList.promise);
        vi.mocked(showContextPicker).mockResolvedValue(toEnv(ENV_B));

        void panel.handleMessage({ command: 'refresh' });
        await flush();
        const picking = panel.handleMessage({ command: 'requestEnvironmentList' });
        await flush();
        expect(daemon.importJobsList).toHaveBeenCalledTimes(1);

        oldLoad.resolve(jobs('old-job'));
        await flush();
        expect(loaded()).toEqual([]);

        envList.resolve({ environments: [] });
        await picking;
        expect(loaded()).toEqual([['new-job']]);
    });

    it('drops an out-of-order response from an earlier request in the same environment', async () => {
        const first = deferred();
        const second = deferred();
        const { panel, loaded } = importJobsPanel(vi.fn().mockReturnValueOnce(first.promise).mockReturnValueOnce(second.promise));

        void panel.handleMessage({ command: 'refresh' });
        void panel.handleMessage({ command: 'refresh' });
        await flush();
        second.resolve(jobs('second'));
        await flush();
        first.resolve(jobs('first'));
        await flush();

        expect(loaded()).toEqual([['second']]);
    });

    it('drops a response that arrives after the panel is disposed', async () => {
        const pending = deferred();
        const { panel, loaded } = importJobsPanel(vi.fn().mockReturnValueOnce(pending.promise));

        void panel.handleMessage({ command: 'refresh' });
        await flush();
        panel.dispose();
        pending.resolve(jobs('late'));
        await flush();

        expect(loaded()).toEqual([]);
    });

    it('does not post an error from a request for the previous environment', async () => {
        const oldLoad = deferred();
        const { panel, posted } = importJobsPanel(vi.fn()
            .mockReturnValueOnce(oldLoad.promise)
            .mockResolvedValueOnce(jobs('new-job')));
        vi.mocked(showContextPicker).mockResolvedValue(toEnv(ENV_B));

        void panel.handleMessage({ command: 'refresh' });
        await flush();
        await panel.handleMessage({ command: 'requestEnvironmentList' });
        oldLoad.reject(new Error('old environment failed'));
        await flush();

        expect(posted().filter((m: any) => m.command === 'error')).toEqual([]);
    });

    it('shows only the latest load when the user switches away and back while the first load is in flight', async () => {
        const loadA1 = deferred();
        const loadB = deferred();
        const { panel, loaded, daemon } = importJobsPanel(vi.fn()
            .mockReturnValueOnce(loadA1.promise)
            .mockReturnValueOnce(loadB.promise)
            .mockResolvedValueOnce(jobs('a-second')));

        void panel.handleMessage({ command: 'refresh' });
        await flush();
        vi.mocked(showContextPicker).mockResolvedValueOnce(toEnv(ENV_B));
        void panel.handleMessage({ command: 'requestEnvironmentList' });
        await flush();
        vi.mocked(showContextPicker).mockResolvedValueOnce(toEnv(ENV_A));
        await panel.handleMessage({ command: 'requestEnvironmentList' });
        expect(daemon.importJobsList).toHaveBeenCalledTimes(3);
        expect(loaded()).toEqual([['a-second']]);

        // The first load targeted the same environment as the current one, but is still stale.
        loadA1.resolve(jobs('a-first'));
        loadB.resolve(jobs('b'));
        await flush();
        expect(loaded()).toEqual([['a-second']]);
    });
});

describe('WebviewPanelBase environment picker: two quick picks (#2076)', () => {
    const ENV_C = 'https://c.crm.dynamics.com';

    it('a late config answer for the first pick changes neither the panel state, the title nor the toolbar', async () => {
        const configB = deferred();
        const { panel, daemon, posted } = importJobsPanel(vi.fn().mockResolvedValue(jobs('job')));
        daemon.envConfigGet.mockImplementation((url: string) => url === ENV_B ? configB.promise : Promise.resolve({ resolvedColor: 'Blue' }));
        vi.mocked(showContextPicker).mockResolvedValueOnce(toEnv(ENV_B)).mockResolvedValueOnce(toEnv(ENV_C));

        const first = panel.handleMessage({ command: 'requestEnvironmentList' });
        await vi.waitFor(() => expect(daemon.envConfigGet).toHaveBeenCalledWith(ENV_B));
        await panel.handleMessage({ command: 'requestEnvironmentList' });
        const loadsAfterSecond = daemon.importJobsList.mock.calls.length;
        const postedAfterSecond = posted().length;
        configB.resolve({ resolvedColor: 'Red', resolvedType: 'Development' });
        await first;

        expect(panel.environmentUrl).toBe(ENV_C);
        expect(panel.environmentType).toBeNull();
        expect(panel.environmentColor).toBe('Blue');
        expect(host.panels.at(-1).title).toContain(ENV_C);
        const toolbar = posted().filter((m: any) => m.command === 'updateEnvironment');
        expect(toolbar.at(-1)).toMatchObject({ name: ENV_C, envType: null, envColor: 'Blue' });
        expect(posted()).toHaveLength(postedAfterSecond);
        // The stale pick does not reload the panel's data either.
        expect(daemon.importJobsList.mock.calls.length).toBe(loadsAfterSecond);
    });

    it('a late environment id for the first pick does not replace the second pick\'s', async () => {
        const envListB = deferred();
        const { panel, daemon, posted } = importJobsPanel(vi.fn().mockResolvedValue(jobs('job')));
        daemon.envList.mockReturnValueOnce(envListB.promise).mockResolvedValueOnce({ environments: [{ apiUrl: ENV_C, environmentId: 'id-c' }] });
        vi.mocked(showContextPicker).mockResolvedValueOnce(toEnv(ENV_B)).mockResolvedValueOnce(toEnv(ENV_C));

        const first = panel.handleMessage({ command: 'requestEnvironmentList' });
        await vi.waitFor(() => expect(daemon.envList).toHaveBeenCalledTimes(1));
        await panel.handleMessage({ command: 'requestEnvironmentList' });
        envListB.resolve({ environments: [{ apiUrl: ENV_B, environmentId: 'id-b' }] });
        await first;

        expect(panel.environmentId).toBe('id-c');
        expect(posted().filter((m: any) => m.command === 'updateEnvironment').map((m: any) => m.name)).toEqual([ENV_B, ENV_C, ENV_C]);
    });

    describe('of the same environment', () => {
        /** Each pick is named at once, without the colour and type that the daemon still has to send. */
        const pickedTwice = [[null, null], [null, null]];

        /** Picks the panel's own environment twice; both config answers are held until the test releases them. */
        async function pickTwice() {
            const configs = [deferred(), deferred()];
            const { panel, daemon, posted } = importJobsPanel(vi.fn().mockResolvedValue(jobs('job')));
            panel.environmentColor = 'Green';
            daemon.envConfigGet.mockReturnValueOnce(configs[0].promise).mockReturnValueOnce(configs[1].promise);
            vi.mocked(showContextPicker).mockResolvedValueOnce(toEnv(ENV_A)).mockResolvedValueOnce(toEnv(ENV_A));
            const first: Promise<void> = panel.handleMessage({ command: 'requestEnvironmentList' });
            await vi.waitFor(() => expect(daemon.envConfigGet).toHaveBeenCalledTimes(1));
            const second: Promise<void> = panel.handleMessage({ command: 'requestEnvironmentList' });
            await vi.waitFor(() => expect(daemon.envConfigGet).toHaveBeenCalledTimes(2));
            const toolbar = () => posted().filter((m: any) => m.command === 'updateEnvironment').map((m: any) => [m.envType, m.envColor]);
            return { panel, daemon, configs, first, second, toolbar };
        }

        it('a late success of the first pick changes neither the panel state nor the toolbar, and reloads nothing', async () => {
            const { panel, daemon, configs, first, second, toolbar } = await pickTwice();
            configs[1].resolve({ resolvedColor: 'Blue' });
            await second;
            configs[0].resolve({ resolvedColor: 'Red', resolvedType: 'Development' });
            await first;

            expect(toolbar()).toEqual([...pickedTwice, [null, 'Blue']]);
            expect(panel.environmentType).toBeNull();
            expect(panel.environmentColor).toBe('Blue');
            expect(daemon.importJobsList).toHaveBeenCalledTimes(1);
        });

        it('a late rejection of the first pick does not clear the second pick\'s colour or type', async () => {
            const { panel, daemon, configs, first, second, toolbar } = await pickTwice();
            configs[1].resolve({ resolvedColor: 'Blue', resolvedType: 'Production' });
            await second;
            configs[0].reject(new Error('late failure'));
            await first;

            expect(toolbar()).toEqual([...pickedTwice, ['Production', 'Blue']]);
            expect(panel.environmentType).toBe('Production');
            expect(panel.environmentColor).toBe('Blue');
            expect(daemon.importJobsList).toHaveBeenCalledTimes(1);
        });

        it('a rejection of the second pick still updates the toolbar without a colour and reloads, and the first pick\'s late success does not replace it', async () => {
            const { panel, daemon, configs, first, second, toolbar } = await pickTwice();
            configs[1].reject(new Error('current failure'));
            await second;
            expect(toolbar()).toEqual([...pickedTwice, [null, null]]);
            expect(daemon.importJobsList).toHaveBeenCalledTimes(1);
            configs[0].resolve({ resolvedColor: 'Red', resolvedType: 'Development' });
            await first;

            expect(toolbar()).toEqual([...pickedTwice, [null, null]]);
            expect(panel.environmentType).toBeNull();
            expect(panel.environmentColor).toBeNull();
            expect(daemon.importJobsList).toHaveBeenCalledTimes(1);
        });
    });
});

describe('per-item scopes', () => {
    it('loads components for every expanded solution, not only the last one', async () => {
        const solutionsComponents = vi.fn().mockImplementation(async (name: string) => ({
            components: [{ objectId: name, isMetadata: false, logicalName: name, schemaName: name, displayName: name, rootComponentBehavior: 0, componentType: 1, componentTypeName: 'Entity' }],
        }));
        const daemon = baseDaemon({ solutionsList: vi.fn().mockResolvedValue({ solutions: [] }), solutionsComponents });
        const panel: any = SolutionsPanel.show({} as vscode.Uri, daemon as unknown as DaemonClient, ENV_A, 'A');
        panels.push(panel);
        const posted = messagesOf();

        await Promise.all([
            panel.handleMessage({ command: 'expandSolution', uniqueName: 'A' }),
            panel.handleMessage({ command: 'expandSolution', uniqueName: 'B' }),
        ]);

        const loaded = posted().filter((m: any) => m.command === 'componentsLoaded').map((m: any) => m.uniqueName).sort();
        expect(loaded).toEqual(['A', 'B']);
    });

    it('does not open the edit dialog with the previous environment\'s value, and a later save still works', async () => {
        const oldGet = deferred();
        const environmentVariablesGet = vi.fn().mockReturnValueOnce(oldGet.promise);
        const environmentVariablesSet = vi.fn().mockResolvedValue({ success: true });
        const daemon = baseDaemon({
            environmentVariablesGet, environmentVariablesSet,
            environmentVariablesList: vi.fn().mockResolvedValue({ variables: [], totalCount: 0 }),
        });
        const context = { globalState: { get: (_k: string, d: unknown) => d, update: vi.fn() } };
        const panel: any = EnvironmentVariablesPanel.show(
            {} as vscode.Uri, daemon as unknown as DaemonClient, context as unknown as vscode.ExtensionContext, ENV_A, 'A');
        panels.push(panel);
        const posted = messagesOf();
        vi.mocked(showContextPicker).mockResolvedValue(toEnv(ENV_B));

        void panel.handleMessage({ command: 'editVariable', schemaName: 'ppds_secret' });
        await flush();
        await panel.handleMessage({ command: 'requestEnvironmentList' });
        oldGet.resolve({ variable: { schemaName: 'ppds_secret', displayName: 'x', type: 'String', currentValue: 'old-env-value' } });
        await flush();
        await panel.handleMessage({ command: 'saveVariable', schemaName: 'ppds_secret', value: 'new-value' });

        expect(posted().filter((m: any) => m.command === 'editVariableDialog')).toEqual([]);
        expect(environmentVariablesSet).toHaveBeenCalledWith('ppds_secret', 'new-value', ENV_B, 'p', undefined);
        expect(posted().some((m: any) => m.command === 'variableSaved')).toBe(true);
    });
});

describe('what the page shows now', () => {
    const show = (Panel: any, extra: Record<string, unknown>) => {
        const panel = Panel.show({}, baseDaemon(extra), ENV_A, 'A');
        panels.push(panel);
        return { panel, posted: messagesOf() };
    };
    const commands = (posted: () => any[], ...names: string[]) => posted().map(m => m.command).filter(c => names.includes(c));

    it.each([
        ['a table', 'a choice', { command: 'selectEntity', logicalName: 'account' }, { command: 'selectGlobalChoice', name: 'color' }, 'globalChoiceDetailLoaded'],
        ['a choice', 'a table', { command: 'selectGlobalChoice', name: 'color' }, { command: 'selectEntity', logicalName: 'account' }, 'entityDetailLoaded'],
    ])('a slow answer for %s does not replace %s that was selected after it', async (_first, _second, first, second, shown) => {
        const table = deferred();
        const choice = deferred();
        const { panel, posted } = show(MetadataBrowserPanel, { metadataEntity: () => table.promise, metadataGlobalOptionSet: () => choice.promise });

        void panel.handleMessage(first);
        void panel.handleMessage(second);
        const [early, late] = first.command === 'selectEntity' ? [choice, table] : [table, choice];
        early.resolve({ entity: {}, optionSet: {} });
        await flush();
        late.resolve({ entity: {}, optionSet: {} });
        await flush();

        expect(commands(posted, 'entityDetailLoaded', 'globalChoiceDetailLoaded')).toEqual([shown]);
    });

    it('the traces of a slow operation do not land in the trace that was opened after it', async () => {
        const timeline = deferred();
        const { panel, posted } = show(PluginTracesPanel, { pluginTracesGet: async (id: string) => ({ trace: { id, correlationId: id === '1' ? 'c1' : undefined } }), pluginTracesTimeline: () => timeline.promise });

        await panel.handleMessage({ command: 'selectTrace', id: '1' });
        await panel.handleMessage({ command: 'selectTrace', id: '2' });
        timeline.resolve({ nodes: [] });
        await flush();

        expect(commands(posted, 'traceDetailLoaded', 'operationLoaded')).toEqual(['traceDetailLoaded', 'traceDetailLoaded']);
    });

    it.each([
        ['analysis', 'refresh', ['analyze', 'refresh'], 'connectionReferencesLoaded'],
        ['refresh', 'analysis', ['refresh', 'analyze'], 'analyzeResult'],
    ])('a slow %s does not replace the %s of connection references that was asked for after it', async (_first, _second, [first, second], shown) => {
        const list = deferred();
        const analysis = deferred();
        const { panel, posted } = show(ConnectionReferencesPanel, { connectionReferencesList: () => list.promise, connectionReferencesAnalyze: () => analysis.promise });
        const answerList = () => list.resolve({ references: [], totalCount: 0 });
        const answerAnalysis = () => analysis.resolve({ orphanedReferences: [], orphanedFlows: [], totalReferences: 0, totalFlows: 0 });

        void panel.handleMessage({ command: first });
        void panel.handleMessage({ command: second });
        for (const answer of first === 'analyze' ? [answerList, answerAnalysis] : [answerAnalysis, answerList]) {
            answer();
            await flush();
        }

        expect(commands(posted, 'connectionReferencesLoaded', 'analyzeResult')).toEqual([shown]);
    });

    it('shows the details of every opened connection reference, not only the last one', async () => {
        const answers: Record<string, Deferred<any>> = { a: deferred(), b: deferred() };
        const { panel, posted } = show(ConnectionReferencesPanel, { connectionReferencesGet: (name: string) => answers[name].promise });

        void panel.handleMessage({ command: 'getDetail', logicalName: 'a' });
        void panel.handleMessage({ command: 'getDetail', logicalName: 'b' });
        for (const name of ['b', 'a']) answers[name].resolve({ reference: { logicalName: name, flows: [] } });
        await flush();

        expect(posted().filter((m: any) => m.command === 'connectionReferenceDetailLoaded').map((m: any) => m.detail.logicalName).sort()).toEqual(['a', 'b']);
    });
});
