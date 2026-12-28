import { afterEach, describe, expect, it, vi } from 'vitest';
import type * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { ImportJobsPanel } from '../../panels/ImportJobsPanel.js';
import { QueryPanel } from '../../panels/QueryPanel.js';

// #2076: a manually entered URL is accepted before its best-effort envConfigSet is answered. The
// most recently accepted choice wins, whatever order the saves finish in. These tests drive the
// real showContextPicker (environmentPicker.js is not mocked); every prompt and every save is
// answered by the test, so no order depends on time.

const host = vi.hoisted(() => {
    /** Hands each pushed value to one `next()` call, whichever comes first. */
    function channel<T>() {
        const ready: T[] = [];
        const waiting: ((value: T) => void)[] = [];
        return {
            push(value: T): void {
                const taker = waiting.shift();
                if (taker) taker(value);
                else ready.push(value);
            },
            next: (): Promise<T> => ready.length > 0 ? Promise.resolve(ready.shift()!) : new Promise<T>(resolve => waiting.push(resolve)),
            clear(): void { ready.length = 0; waiting.length = 0; },
        };
    }
    interface Prompt { title: string; items: any[]; answer: (value: unknown) => void }
    const prompts = channel<Prompt>();
    const ask = (title: string, items: any[]) => new Promise<any>(answer => prompts.push({ title, items, answer }));
    return { channel, prompts, ask, panels: [] as any[] };
});
vi.mock('vscode', () => ({
    ViewColumn: { One: 1, Beside: 2 },
    ProgressLocation: { Notification: 15 },
    QuickPickItemKind: { Separator: -1, Default: 0 },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/') },
    env: { clipboard: { writeText: vi.fn() }, openExternal: vi.fn() },
    window: {
        withProgress: (_options: unknown, task: () => unknown) => task(),
        showQuickPick: (items: any[], options: { title: string }) => host.ask(options.title, items),
        showInputBox: (options: { title: string }) => host.ask(options.title, []),
        showInformationMessage: vi.fn(), showWarningMessage: vi.fn(), showErrorMessage: vi.fn(),
        createWebviewPanel: () => {
            const panel = {
                reveal: vi.fn(), dispose: vi.fn(), title: '', onDidDispose: vi.fn(() => ({ dispose: vi.fn() })),
                webview: {
                    asWebviewUri: (uri: string) => uri, cspSource: 'test:', postMessage: vi.fn(),
                    onDidReceiveMessage: vi.fn(() => ({ dispose: vi.fn() })),
                },
            };
            host.panels.push(panel);
            return panel;
        },
    },
    workspace: { getConfiguration: () => ({ get: (_key: string, fallback: unknown) => fallback }) },
}));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));
vi.mock('../../commands/queryHistoryCommand.js', () => ({ showQueryHistory: vi.fn() }));

const ENV_A = 'https://a.crm.dynamics.com';
const ENV_B = 'https://b.crm.dynamics.com';
const ENV_C = 'https://c.crm.dynamics.com';
const SQL = 'SELECT name FROM account';
const LIST_TITLE = 'Select Profile & Environment';
const URL_TITLE = 'Dataverse Environment URL';
const PROFILE_TITLE = 'Connect with which profile?';

interface Save { resolve: (value: unknown) => void; reject: (reason: unknown) => void }
type Outcome = 'success' | 'failure';

const environment = (name: string, url: string) => ({ friendlyName: name, apiUrl: url, url, environmentId: `id-${name}`, type: 'Sandbox', region: null });

function fakeDaemon() {
    const saves = host.channel<Save>();
    const daemon = {
        onDidReconnect: vi.fn(() => ({ dispose: vi.fn() })),
        authList: vi.fn(async () => ({
            activeProfile: 'p',
            profiles: [{ index: 1, name: 'p', isActive: true, environment: null }, { index: 2, name: 'empty', isActive: false, environment: null }],
        })),
        envList: vi.fn(async (_filter: unknown, _force: unknown, profile: string) => ({
            environments: profile === 'empty' ? [] : [environment('Env A', ENV_A), environment('Env C', ENV_C)],
        })),
        envConfigGet: vi.fn(async (url: string) => ({ resolvedColor: url === ENV_C ? 'Blue' : 'Red', resolvedType: 'Development' })),
        envConfigSet: vi.fn((_params: unknown) => new Promise((resolve, reject) => saves.push({ resolve, reject }))),
        importJobsList: vi.fn(async () => ({ jobs: [], totalCount: 0 })),
        querySql: vi.fn(async () => ({
            success: true, entityName: 'account', columns: [], records: [{ name: 'Contoso' }], count: 1, totalCount: null,
            moreRecords: false, pagingCookie: null, pageNumber: 1, isAggregate: false, executedFetchXml: null, executionTimeMs: 1,
        })),
    };
    return { daemon, saves };
}

const opened: { dispose(): void }[] = [];

/** Opens a real panel on ENV_A with profile `p`. */
function open(show: (daemon: DaemonClient) => unknown) {
    const { daemon, saves } = fakeDaemon();
    const panel = show(daemon as unknown as DaemonClient) as any;
    opened.push(panel);
    panel.profileName = 'p';
    const webviewPanel = host.panels.at(-1);
    const posted = (): any[] => webviewPanel.webview.postMessage.mock.calls.map((call: any[]) => call[0]);
    return {
        panel, daemon, saves, posted,
        /** The environments the toolbar named. It names each choice at once, and again with its colour. */
        named: (): string[] => posted().filter(message => message.command === 'updateEnvironment').map(message => message.name)
            .filter((name, index, names) => name !== names[index - 1]),
        toolbar: (): string[] => posted().filter(message => message.command === 'updateEnvironment').map(message => message.name),
        /** Everything a superseded choice could disturb: target, title, messages, results and daemon calls. */
        snapshot: () => ({
            url: panel.environmentUrl, name: panel.environmentDisplayName, profile: panel.profileName,
            type: panel.environmentType, color: panel.environmentColor, id: panel.environmentId,
            title: webviewPanel.title, posted: posted(),
            lastSql: panel.lastSql, rows: panel.allRecords && [...panel.allRecords],
            calls: Object.fromEntries(Object.entries(daemon).map(([name, rpc]) => [name, rpc.mock.calls.length])),
        }),
    };
}
type Owner = ReturnType<typeof open>;

const openQuery = (): Owner => open(daemon => QueryPanel.show('test:' as unknown as vscode.Uri, daemon, undefined, ENV_A, 'Env A'));
const openImportJobs = (): Owner => open(daemon => ImportJobsPanel.show({} as vscode.Uri, daemon, ENV_A, 'Env A'));

async function prompt(title: string) {
    const next = await host.prompts.next();
    expect(next.title).toBe(title);
    return next;
}

function pick(items: any[], matches: (item: any) => boolean): any {
    const item = items.find(matches);
    expect(item).toBeDefined();
    return item;
}

async function openPicker(owner: Owner) {
    const done: Promise<void> = owner.panel.handleMessage({ command: 'requestEnvironmentList' });
    return { done, list: await prompt(LIST_TITLE) };
}

const listed = (items: any[], url: string): any => pick(items, item => item.url === url && item.profileName === 'p');

/** Accepts a listed environment and waits until the panel has applied it. */
async function acceptListed(owner: Owner, url: string): Promise<void> {
    const { done, list } = await openPicker(owner);
    list.answer(listed(list.items, url));
    await done;
}

/** Enters `url` manually and accepts profile `p`; returns with the save sent and unanswered. */
async function acceptManual(owner: Owner, url: string): Promise<{ done: Promise<void>; settle: (outcome: Outcome) => void }> {
    const { done, list } = await openPicker(owner);
    list.answer(pick(list.items, item => item.manual));
    (await prompt(URL_TITLE)).answer(url);
    const profile = await prompt(PROFILE_TITLE);
    profile.answer(pick(profile.items, item => item.profileName === 'p'));
    const save = await owner.saves.next();
    expect(owner.daemon.envConfigSet).toHaveBeenLastCalledWith({ environmentUrl: url });
    return { done, settle: outcome => outcome === 'success' ? save.resolve({}) : save.reject(new Error('save failed')) };
}

afterEach(() => {
    for (const panel of opened.splice(0)) panel.dispose();
    host.panels.length = 0;
    host.prompts.clear();
});

describe.each([
    { owner: 'QueryPanel', openOwner: openQuery },
    { owner: 'WebviewPanelBase (Import Jobs)', openOwner: openImportJobs },
])('$owner: the most recently accepted environment choice wins (#2076)', ({ openOwner }) => {
    describe.each<Outcome>(['success', 'failure'])('when the manual URL save ends in %s', outcome => {
        it('a save answered after a later choice was applied changes nothing', async () => {
            const owner = openOwner();
            const manual = await acceptManual(owner, ENV_B);
            await acceptListed(owner, ENV_C);
            const applied = owner.snapshot();
            expect(applied).toMatchObject({ url: ENV_C, name: 'Env C', type: 'Sandbox', color: 'Blue' });
            expect(applied.title).toContain('Env C');

            manual.settle(outcome);
            await manual.done;

            expect(owner.snapshot()).toEqual(applied);
            expect(owner.named()).toEqual(['Env C']);
            expect(owner.daemon.envConfigSet).toHaveBeenCalledTimes(1);
        });

        it('a save answered in the same turn as a later choice is accepted does not win over it', async () => {
            const owner = openOwner();
            const manual = await acceptManual(owner, ENV_B);
            const later = await openPicker(owner);
            manual.settle(outcome);
            later.list.answer(listed(later.list.items, ENV_C));
            await Promise.all([manual.done, later.done]);

            expect(owner.snapshot()).toMatchObject({ url: ENV_C, name: 'Env C', type: 'Sandbox', color: 'Blue' });
            expect(owner.named()).toEqual(['Env C']);
        });

        it('of two manual URLs the later one wins when its save is answered last', async () => {
            const owner = openOwner();
            const first = await acceptManual(owner, ENV_B);
            const second = await acceptManual(owner, ENV_C);
            const waiting = owner.snapshot();
            first.settle(outcome);
            await first.done;
            expect(owner.snapshot()).toEqual(waiting);

            second.settle(outcome);
            await second.done;
            expect(owner.snapshot()).toMatchObject({ url: ENV_C, name: ENV_C, color: 'Blue' });
            expect(owner.named()).toEqual([ENV_C]);
            expect(owner.daemon.envConfigSet).toHaveBeenCalledTimes(2);
        });

        it('of two manual URLs the later one wins when its save is answered first', async () => {
            const owner = openOwner();
            const first = await acceptManual(owner, ENV_B);
            const second = await acceptManual(owner, ENV_C);
            second.settle(outcome);
            await second.done;
            const applied = owner.snapshot();
            expect(applied).toMatchObject({ url: ENV_C, color: 'Blue' });

            first.settle(outcome);
            await first.done;
            expect(owner.snapshot()).toEqual(applied);
        });

        it.each<{ step: string; cancel: (list: Awaited<ReturnType<typeof prompt>>) => Promise<void> }>([
            { step: 'at the environment list', cancel: async list => list.answer(undefined) },
            { step: 'by choosing an entry without an environment', cancel: async list => list.answer(pick(list.items, item => item.profileName === 'empty')) },
            { step: 'at the URL', cancel: async list => {
                list.answer(pick(list.items, item => item.manual));
                (await prompt(URL_TITLE)).answer(undefined);
            } },
            { step: 'at the profile', cancel: async list => {
                list.answer(pick(list.items, item => item.manual));
                (await prompt(URL_TITLE)).answer(ENV_C);
                (await prompt(PROFILE_TITLE)).answer(undefined);
            } },
        ])('a later picker cancelled $step does not replace the accepted manual URL', async ({ cancel }) => {
            const owner = openOwner();
            const manual = await acceptManual(owner, ENV_B);
            const later = await openPicker(owner);
            await cancel(later.list);
            await later.done;
            // The save is still awaited before the choice is applied.
            expect(owner.panel.environmentUrl).toBe(ENV_A);
            expect(owner.named()).toEqual([]);

            manual.settle(outcome);
            await manual.done;
            expect(owner.snapshot()).toMatchObject({ url: ENV_B, name: ENV_B, profile: 'p', color: 'Red' });
            expect(owner.named()).toEqual([ENV_B]);
            expect(owner.daemon.envConfigSet).toHaveBeenCalledTimes(1);
        });

        it('a later choice in another panel does not replace this panel\'s accepted manual URL', async () => {
            const owner = openOwner();
            const other = openQuery();
            const manual = await acceptManual(owner, ENV_B);
            await acceptListed(other, ENV_C);
            const otherApplied = other.snapshot();

            manual.settle(outcome);
            await manual.done;
            expect(owner.snapshot()).toMatchObject({ url: ENV_B, name: ENV_B });
            expect(owner.named()).toEqual([ENV_B]);
            expect(otherApplied).toMatchObject({ url: ENV_C, name: 'Env C' });
            expect(other.snapshot()).toEqual(otherApplied);
        });
    });
});

describe.each<Outcome>(['success', 'failure'])('QueryPanel: results after a superseded manual URL save ends in %s (#2076)', outcome => {
    it('keeps the results of the environment chosen later', async () => {
        const owner = openQuery();
        const manual = await acceptManual(owner, ENV_B);
        await acceptListed(owner, ENV_C);
        await owner.panel.handleMessage({ command: 'executeQuery', sql: SQL, language: 'sql' });
        const withResults = owner.snapshot();
        expect(withResults).toMatchObject({ url: ENV_C, lastSql: SQL, rows: [{ name: 'Contoso' }] });

        manual.settle(outcome);
        await manual.done;
        expect(owner.snapshot()).toEqual(withResults);
    });

    it('keeps the results on screen when the later choice is the panel\'s current target', async () => {
        const owner = openQuery();
        await owner.panel.handleMessage({ command: 'executeQuery', sql: SQL, language: 'sql' });
        const manual = await acceptManual(owner, ENV_B);
        await acceptListed(owner, ENV_A);

        manual.settle(outcome);
        await manual.done;
        expect(owner.snapshot()).toMatchObject({ url: ENV_A, lastSql: SQL, rows: [{ name: 'Contoso' }] });
        expect(owner.posted().map(message => message.command)).not.toContain('resultsCleared');
    });
});

// Display names are not necessarily valid daemon selectors (#1659).
describe('panel profile selection', () => {
    const profiles = [
        { index: 2, name: null, isActive: true, environment: null },
        { index: 4, name: 'Profile 2', isActive: false, environment: null },
        { index: 5, name: '2', isActive: false, environment: null },
    ];

    function setProfiles(owner: Owner, index = 2) {
        const entries = profiles.map(p => ({ ...p, isActive: p.index === index }));
        const list = { activeProfile: entries.find(p => p.isActive)?.name ?? null, activeProfileIndex: index, profiles: entries };
        owner.daemon.authList = vi.fn().mockResolvedValue(list);
    }

    it.each([[2, '[2]'], [4, 'Profile 2'], [5, '[5]']] as const)(
        'opens Data Explorer and Import Jobs on active profile %i', async (index, selector) => {
            const query = openQuery();
            const jobs = openImportJobs();
            for (const owner of [query, jobs]) {
                setProfiles(owner, index);
                await owner.panel.handleMessage({ command: 'ready' });
            }
            await query.panel.handleMessage({ command: 'executeQuery', sql: SQL, language: 'sql' });
            expect(query.daemon.querySql).toHaveBeenCalledWith(expect.objectContaining({ profileName: selector }), expect.anything());
            expect(jobs.daemon.importJobsList).toHaveBeenCalledWith(undefined, ENV_A, selector);
        },
    );

    it('retains a listed profile across a repeat ready message and the next query', async () => {
        const owner = openQuery();
        setProfiles(owner);
        const { done, list } = await openPicker(owner);
        list.answer(list.items.filter(item => item.url === ENV_C)[2]);
        await done;
        expect(owner.snapshot().type).toBe('Sandbox');
        const before = owner.toolbar().length;
        let finish!: (config: { resolvedColor: string; resolvedType: string }) => void;
        owner.daemon.envConfigGet.mockReturnValueOnce(new Promise(resolve => { finish = resolve; }));
        const ready = owner.panel.handleMessage({ command: 'ready' });
        await vi.waitFor(() => expect(owner.daemon.envConfigGet).toHaveBeenCalledTimes(2));
        finish({ resolvedColor: 'Green', resolvedType: 'Development' });
        await ready;
        await vi.waitFor(() => expect(owner.toolbar()).toHaveLength(before + 1));
        expect(owner.snapshot()).toMatchObject({ type: 'Sandbox', color: 'Green' });
        await owner.panel.handleMessage({ command: 'executeQuery', sql: SQL, language: 'sql' });
        expect(owner.daemon.querySql).toHaveBeenCalledWith(
            expect.objectContaining({ environmentUrl: ENV_C, profileName: '[5]' }), expect.anything(),
        );
    });

    it('separates discovered environments and the active marker even with identical URLs', async () => {
        const owner = openImportJobs();
        setProfiles(owner);
        const { done, list } = await openPicker(owner);
        const choices = list.items.filter(item => item.url === ENV_C);
        list.answer(choices[0]);
        await done;
        expect(owner.daemon.envList.mock.calls.slice(0, 3).map(call => call[2])).toEqual(['[2]', 'Profile 2', '[5]']);
        expect(choices.map(item => item.profileName)).toEqual(['[2]', 'Profile 2', '[5]']);
        expect(list.items.filter(item => item.kind === -1).map(item => item.label))
            .toEqual(['[2] (active)', 'Profile 2', '[5] 2']);
        expect(owner.daemon.importJobsList).toHaveBeenCalledWith(undefined, ENV_C, '[2]');
    });

    it('keeps the unnamed selector when discovery falls back to the saved environment', async () => {
        const owner = openImportJobs();
        owner.daemon.authList = vi.fn().mockResolvedValue({
            activeProfile: null, activeProfileIndex: 2, profiles: [
                { ...profiles[0], environment: { displayName: 'Saved', url: ENV_C, environmentId: 'c' } },
            ],
        });
        owner.daemon.envList.mockRejectedValueOnce(new Error('Offline'));
        const { done, list } = await openPicker(owner);
        list.answer(pick(list.items, item => item.url === ENV_C));
        await done;
        expect(owner.daemon.importJobsList).toHaveBeenLastCalledWith(undefined, ENV_C, '[2]');
    });

    it('keeps the chosen selector through a manual URL save and a panel reload', async () => {
        const owner = openImportJobs();
        setProfiles(owner);
        const { done, list } = await openPicker(owner);
        list.answer(pick(list.items, item => item.manual));
        (await prompt(URL_TITLE)).answer(ENV_C);
        const profile = await prompt(PROFILE_TITLE);
        profile.answer(profile.items[2]);
        (await owner.saves.next()).resolve({});
        await done;
        expect(profile.items.map(item => item.label)).toEqual(['[2]', 'Profile 2', '[5] 2']);
        expect(owner.daemon.envConfigSet).toHaveBeenCalledExactlyOnceWith({ environmentUrl: ENV_C });
        expect(owner.daemon.importJobsList).toHaveBeenLastCalledWith(undefined, ENV_C, '[5]');
        await owner.panel.handleMessage({ command: 'ready' });
        expect(owner.daemon.importJobsList).toHaveBeenLastCalledWith(undefined, ENV_C, '[5]');
    });

    it.each([
        { label: 'Data Explorer', create: openQuery },
        { label: 'Import Jobs', create: openImportJobs },
    ])('ignores initialization that answers after a pick in $label', async ({ create }) => {
        const owner = create();
        let resolve!: (value: unknown) => void;
        const delayed = new Promise<unknown>(done => { resolve = done; });
        setProfiles(owner);
        const initial = owner.daemon.authList;
        owner.daemon.authList = vi.fn().mockReturnValueOnce(delayed).mockImplementation(initial);
        const ready = owner.panel.handleMessage({ command: 'ready' });
        const { done, list } = await openPicker(owner);
        list.answer(list.items.filter(item => item.url === ENV_C)[1]);
        await done;
        expect(owner.snapshot().profile).toBe('Profile 2');
        resolve({ profiles: [{ name: 'different', index: 7, isActive: true }] });
        await ready;
        expect(owner.snapshot()).toMatchObject({ profile: 'Profile 2', url: ENV_C });
    });
});
