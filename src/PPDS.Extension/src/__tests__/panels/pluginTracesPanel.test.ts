import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type * as vscode from 'vscode';
import { ResponseError } from 'vscode-jsonrpc/node';

import type { DaemonClient } from '../../daemonClient.js';
import { MetadataBrowserPanel } from '../../panels/MetadataBrowserPanel.js';
import { PluginsPanel } from '../../panels/PluginsPanel.js';
import { PluginTracesPanel } from '../../panels/PluginTracesPanel.js';
import { NO_FILTER } from '../../panels/webview/shared/trace-filter.js';

// What the Plugin Traces screen deletes, how it opens a step or a table and comes back, and what it says when the
// background process ends or a sign-in is over. The questions before a write are in protectedWrites.test.ts.

const host = vi.hoisted(() => ({ panels: [] as any[], ask: vi.fn(), pick: vi.fn(), info: vi.fn() }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1 },
    ThemeIcon: class {},
    CancellationTokenSource: class { token = {}; cancel = vi.fn(); dispose = vi.fn(); },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/') },
    window: {
        showWarningMessage: host.ask, showInformationMessage: host.info, showErrorMessage: vi.fn(), showQuickPick: host.pick,
        createWebviewPanel: () => {
            const panel: any = {
                reveal: vi.fn(), title: '',
                onDidDispose: (run: () => void) => { panel.close = run; return { dispose: vi.fn() }; }, dispose: vi.fn(),
                webview: {
                    asWebviewUri: (uri: string) => uri, cspSource: 'test:', postMessage: vi.fn(),
                    onDidReceiveMessage: (receive: (message: unknown) => void) => { panel.receive = receive; return { dispose: vi.fn() }; },
                },
            };
            host.panels.push(panel);
            return panel;
        },
    },
}));
vi.mock('../../panels/environmentPicker.js', () => ({ getEnvironmentPickerHtml: () => '', getEnvironmentButtonHtml: () => '', showContextPicker: vi.fn() }));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));

const ENV = 'https://a.crm.dynamics.com';
const uri = 'test:' as unknown as vscode.Uri;
const TRACE = {
    id: 't1', typeName: 'Contoso.Plugins.StoreValidate, Contoso, Version=1.0.0.0', messageName: 'Create', primaryEntity: 'ppds_store', depth: 1,
    mode: 'Synchronous', operationType: 'Plugin', hasException: true, createdOn: '2026-12-24T14:02:11Z',
};
const answers: Record<string, (...args: any[]) => unknown> = {};
const calls: [string, unknown[]][] = [];
let changeState: (state: string) => void;
const target: Record<string, unknown> = {
    state: 'ready', showLog: vi.fn(), onDidReconnect: () => ({ dispose: vi.fn() }),
    onDidChangeState: (run: typeof changeState) => { changeState = run; return { dispose: vi.fn() }; },
};
const daemon = new Proxy(target, {
    get: (_target, name: string) => name in target ? target[name] : async (...args: unknown[]) => {
        calls.push([name, args]);
        if (!answers[name]) throw new Error(`no answer for ${name}`);
        return answers[name](...args);
    },
}) as unknown as DaemonClient;
const argsOf = (name: string) => calls.filter(([called]) => called === name).map(([, args]) => args);
const posted = (panel: any, command: string) => panel.webview.postMessage.mock.calls.map(([message]: any[]) => message).filter((m: any) => m.command === command);
const flush = () => new Promise<void>(resolve => setTimeout(resolve, 0));

let traces: any;
beforeEach(async () => {
    target.state = 'ready';
    Object.assign(answers, {
        authList: () => ({ profiles: [{ index: 1, name: 'main', isActive: true, environment: null }] }),
        envList: () => ({ environments: [] }),
        envConfigGet: () => ({}),
        pluginTracesList: () => ({ traces: [TRACE], totalCount: 12, stepsRead: true }),
        pluginTracesTraceLevel: () => ({ level: 'All', levelValue: 2 }),
        pluginTracesDelete: () => ({ deletedCount: 12 }),
        profilesInvalidate: () => ({}),
        pluginsList: () => ({ assemblies: [], packages: [], serviceEndpoints: [], customApis: [], dataSources: [] }),
        dataProvidersList: () => ({ providers: [] }),
        metadataEntities: () => ({ entities: [], intersectHiddenCount: 0 }),
        metadataGlobalOptionSets: () => ({ optionSets: [] }),
    });
    host.ask.mockImplementation(async (_question: string, _options: unknown, button: string) => button);
    traces = PluginTracesPanel.show(uri, daemon, ENV, 'Env A', 'main');
    await traces.handleMessage({ command: 'refresh' });
    calls.length = 0;
});
afterEach(() => {
    for (const panel of host.panels.splice(0)) panel.close();
    calls.length = 0;
    vi.clearAllMocks();
});

it('is named after the environment, and after the profile too when two panels show the same one', () => {
    traces.updatePanelTitle();
    expect(host.panels[0].title).toBe('Plugin Traces · Env A');
    const second: any = PluginTracesPanel.show(uri, daemon, ENV, 'Env A', 'other');
    second.updatePanelTitle();
    expect(host.panels[1].title).toBe('Plugin Traces · Env A (other)');
});

describe('deleting', () => {
    it('names the one trace it is about', async () => {
        await traces.handleMessage({ command: 'deleteTraces', ids: ['t1'] });
        expect(host.ask.mock.calls[0][0]).toMatch(/^Delete the trace of Contoso\.Plugins\.StoreValidate \(Create of ppds_store\) from .+\? This cannot be undone\.$/);
        expect(argsOf('pluginTracesDelete')).toEqual([[{ ids: ['t1'] }, ENV, 'main', ENV]]);
    });

    it('deletes what the filter keeps, up to the newest trace on the page, after it counted the same', async () => {
        await traces.handleMessage({ command: 'setFilter', filter: { ...NO_FILTER, exceptions: true, plugin: TRACE.typeName } });
        calls.length = 0;
        await traces.handleMessage({ command: 'deleteMatching' });

        const filter = { typeName: 'Contoso.Plugins.StoreValidate', hasException: true, endDate: '2026-12-24T14:02:12.000Z' };
        expect(argsOf('pluginTracesList')[0].slice(0, 4)).toEqual([{ ...filter, exactNames: true }, 1, ENV, 'main']);
        expect(host.ask.mock.calls[0][0]).toBe('Delete 12 traces with exceptions, of StoreValidate? This cannot be undone.');
        expect(argsOf('pluginTracesDelete')).toEqual([[{ filter }, ENV, 'main', ENV]]);
        expect(posted(host.panels[0], 'notice')).toEqual([{ command: 'notice', failed: false, text: 'Deleted 12 traces.' }]);
    });

    it.each([
        ['no filter', NO_FILTER],
        // A delete compares names whole, so it would not delete what the page shows.
        ['a text in the search box', { ...NO_FILTER, search: 'Store', exceptions: true }],
    ])('deletes nothing with %s', async (_what, filter) => {
        await traces.handleMessage({ command: 'setFilter', filter });
        await traces.handleMessage({ command: 'deleteMatching' });
        expect(host.ask).not.toHaveBeenCalled();
        expect(argsOf('pluginTracesDelete')).toEqual([]);
    });

    it('asks for an age, and deletes nothing when there are none that old', async () => {
        host.pick.mockImplementation(async (items: any[]) => items.find(item => item.hours === 24));
        answers.pluginTracesList = () => ({ traces: [], totalCount: 0 });
        await traces.handleMessage({ command: 'deleteOlder' });
        expect(posted(host.panels[0], 'notice')).toEqual([{ command: 'notice', text: 'There are no traces older than 1 day.' }]);
        expect(argsOf('pluginTracesDelete')).toEqual([]);
    });

    it('deletes nothing when the traces could not be counted', async () => {
        host.pick.mockImplementation(async (items: any[]) => items[0]);
        answers.pluginTracesList = () => { throw new Error('refused'); };
        await traces.handleMessage({ command: 'deleteOlder' });
        expect(posted(host.panels[0], 'notice')).toEqual([expect.objectContaining({ failed: true, text: expect.stringContaining('refused') })]);
        expect(host.ask).not.toHaveBeenCalled();
        expect(argsOf('pluginTracesDelete')).toEqual([]);
    });

    it('says "all traces" when Dataverse gave no count, and never the number of rows it read', async () => {
        host.pick.mockImplementation(async (items: any[]) => items[0]);
        answers.pluginTracesList = () => ({ traces: [TRACE], totalCount: 1, totalIsUnknown: true });
        await traces.handleMessage({ command: 'deleteOlder' });
        expect(host.ask.mock.calls[0][0]).toBe('Delete all traces older than 1 hour? This cannot be undone.');
    });
});

describe('while a delete runs', () => {
    let end: (answer?: Error) => void;
    beforeEach(() => {
        answers.pluginTracesDelete = () => new Promise((resolve, reject) => { end = error => error ? reject(error) : resolve({ deletedCount: 380 }); });
    });
    /** The promise is wrapped, or the caller would wait for the delete. */
    const start = async (): Promise<{ running: Promise<void> }> => {
        host.pick.mockImplementation(async (items: any[]) => items[0]);
        const running = traces.handleMessage({ command: 'deleteOlder' });
        await vi.waitFor(() => expect(argsOf('pluginTracesDelete')).toHaveLength(1));
        return { running };
    };
    const says = (panel: any) => posted(panel, 'deleting').at(-1)?.what;

    it('says what it deletes until it has ended, and refuses every other delete before it asks', async () => {
        const { running } = await start();
        expect(says(host.panels[0])).toBe('12 traces older than 1 hour');
        await traces.handleMessage({ command: 'setFilter', filter: { ...NO_FILTER, exceptions: true } });
        for (const command of [{ command: 'deleteOlder' }, { command: 'deleteMatching' }, { command: 'deleteTraces', ids: ['t1'] }]) {
            await traces.handleMessage(command);
            expect(posted(host.panels[0], 'notice').at(-1).text).toContain('a delete is still running in Env A');
        }
        expect(host.ask).toHaveBeenCalledTimes(1);

        end();
        await running;
        expect(says(host.panels[0])).toBeNull();
        expect(posted(host.panels[0], 'notice').at(-1).text).toBe('Deleted 380 traces.');
        const next = traces.handleMessage({ command: 'deleteTraces', ids: ['t1'] });
        await vi.waitFor(() => expect(argsOf('pluginTracesDelete')).toHaveLength(2));
        end();
        await next;
    });

    it('allows the next one after a failure', async () => {
        const { running } = await start();
        end(new Error('refused'));
        await running;
        expect(says(host.panels[0])).toBeNull();
        expect(posted(host.panels[0], 'notice').at(-1)).toMatchObject({ failed: true });
        const next = traces.handleMessage({ command: 'deleteTraces', ids: ['t1'] });
        await vi.waitFor(() => expect(argsOf('pluginTracesDelete')).toHaveLength(2));
        end();
        await next;
    });

    it('still refuses in a panel that was opened after the first was closed, which then says how it ended', async () => {
        const { running } = await start();
        host.panels[0].close();
        const reopened: any = PluginTracesPanel.show(uri, daemon, `${ENV}/`, 'Env A', 'main');
        host.panels[1].receive({ command: 'ready' });
        await vi.waitFor(() => expect(says(host.panels[1])).toBe('12 traces older than 1 hour'));
        await reopened.handleMessage({ command: 'deleteTraces', ids: ['t1'] });
        expect(argsOf('pluginTracesDelete')).toHaveLength(1);

        end();
        await running;
        expect(says(host.panels[1])).toBeNull();
        expect(posted(host.panels[1], 'notice').at(-1).text).toBe('Deleted 380 traces.');
        expect(host.info).not.toHaveBeenCalled();
    });

    it('says in a notification how it ended when no panel is open there any more', async () => {
        const { running } = await start();
        host.panels[0].close();
        end();
        await running;
        expect(host.info).toHaveBeenCalledExactlyOnceWith('Deleted 380 traces (environment: Env A)');
    });

    it('says it once when the panel has moved to another profile on the same environment', async () => {
        const { running } = await start();
        traces.profileName = 'other';
        end();
        await running;
        expect(posted(host.panels[0], 'notice').at(-1).text).toBe('Deleted 380 traces.');
        expect(host.info).not.toHaveBeenCalled();
    });

    it('does not stand in the way of another environment', async () => {
        const { running } = await start();
        const other: any = PluginTracesPanel.show(uri, daemon, 'https://b.crm.dynamics.com', 'Env B', 'main');
        const endFirst = end;
        const second = other.handleMessage({ command: 'deleteTraces', ids: ['t1'] });
        await vi.waitFor(() => expect(argsOf('pluginTracesDelete')).toHaveLength(2));
        end();
        endFirst();
        await Promise.all([running, second]);
        expect(posted(host.panels[1], 'notice').at(-1).text).toBe('Deleted 380 traces.');
    });

    it('sends only one of two that were asked about at the same time', async () => {
        const second: any = PluginTracesPanel.show(uri, daemon, ENV, 'Env A', 'main');
        const both = [traces, second].map(panel => panel.handleMessage({ command: 'deleteTraces', ids: ['t1'] }));
        await vi.waitFor(() => expect(host.ask).toHaveBeenCalledTimes(2));
        await flush();
        end();
        await Promise.all(both);
        expect(argsOf('pluginTracesDelete')).toHaveLength(1);
    });
});

describe.each([
    ['the step', PluginsPanel as any, { command: 'openStep', stepId: 's1' }, 'treeLoaded', { selectNodeId: 's1' }],
    ['the table', MetadataBrowserPanel as any, { command: 'openTable', table: 'ppds_store' }, 'showTable', { logicalName: 'ppds_store' }],
])('opening %s of a trace', (_what, Panel, message, command, expected) => {
    it('opens a panel on the same environment and profile, which selects it and leads back', async () => {
        await traces.handleMessage(message);
        const opened = host.panels[1];
        expect(Panel.instances[0]).toMatchObject({ environmentUrl: ENV, profileName: 'main' });
        opened.receive({ command: 'ready' });
        await vi.waitFor(() => expect(posted(opened, command)).toEqual([expect.objectContaining(expected)]));
        expect(posted(opened, 'openedFrom').at(-1)).toMatchObject({ label: 'Plugin Traces' });

        opened.receive({ command: 'goBack' });
        await vi.waitFor(() => expect(host.panels[0].reveal).toHaveBeenCalled());
    });

    it('uses the panel that is open there, and never one on another environment or profile', async () => {
        const show = (url: string, profile: string) => Panel.show(uri, daemon, url, 'Env', profile);
        show('https://b.crm.dynamics.com', 'main');
        show(ENV, 'other');
        show(ENV, 'main');
        for (const panel of host.panels.slice(1)) panel.receive({ command: 'ready' });
        await flush(); await flush();
        for (const panel of host.panels.slice(1)) panel.webview.postMessage.mockClear();

        await traces.handleMessage(message);
        await vi.waitFor(() => expect(posted(host.panels[3], command)).toHaveLength(1));
        expect(host.panels).toHaveLength(4);
        expect(host.panels.slice(1, 3).flatMap(panel => posted(panel, command))).toEqual([]);
        expect(host.panels.map(panel => panel.reveal.mock.calls.length > 0)).toEqual([false, false, false, true]);
    });
});

describe('when something is wrong', () => {
    it('says that the background process ended, and that it runs again', () => {
        changeState('error');
        changeState('ready');
        expect(host.panels[0].webview.postMessage.mock.calls.slice(-2)).toEqual([[{ command: 'daemonStopped' }], [{ command: 'daemonReconnected' }]]);
    });

    it('offers to sign in again, and drops the old sign-in of the panel\'s own profile then', async () => {
        const list = answers.pluginTracesList;
        answers.pluginTracesList = () => { throw new ResponseError(-32000, 'Sign in again.', { code: 'Auth.Expired' }); };
        await traces.handleMessage({ command: 'refresh' });
        expect(posted(host.panels[0], 'loadFailed').at(-1).failure).toMatchObject({ kind: 'signIn', expired: true });

        answers.pluginTracesList = list;
        await traces.handleMessage({ command: 'signInAgain' });
        expect(argsOf('profilesInvalidate')).toEqual([['main']]);
        expect(host.panels[0].webview.postMessage).toHaveBeenLastCalledWith(expect.objectContaining({ command: 'tracesLoaded' }));
    });

    it('shows no trace level when it could not be read', async () => {
        answers.pluginTracesTraceLevel = () => { throw new Error('refused'); };
        await traces.handleMessage({ command: 'refresh' });
        await flush();
        expect(posted(host.panels[0], 'traceLevelLoaded').at(-1)).toEqual({ command: 'traceLevelLoaded', level: null });
    });
});
