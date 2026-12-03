import { afterEach, describe, expect, it, vi } from 'vitest';
import * as vscode from 'vscode';
import { ResponseError } from 'vscode-jsonrpc/node';

import type { DaemonClient } from '../../daemonClient.js';
import { QueryPanel } from '../../panels/QueryPanel.js';
import { showContextPicker } from '../../panels/environmentPicker.js';
import type { QueryResultResponse } from '../../types.js';

// #1662: the answer to an earlier Data Explorer execution never posts over a newer execution or
// onto another environment or profile, and the late answer to a confirmed write still says what
// happened to the statement.

const host = vi.hoisted(() => ({ panels: [] as any[], warning: vi.fn(), error: vi.fn(), quickPick: vi.fn() }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1, Beside: 2 },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/'), parse: (value: string) => ({ scheme: new URL(value).protocol.replace(':', '') }) },
    window: {
        showWarningMessage: host.warning, showErrorMessage: host.error, showQuickPick: host.quickPick, showTextDocument: vi.fn(),
        createWebviewPanel: vi.fn(() => {
            const panel = { reveal: vi.fn(), dispose: vi.fn(), onDidDispose: vi.fn(() => ({ dispose: vi.fn() })), title: '',
                webview: { asWebviewUri: (uri: string) => uri, cspSource: 'test:', postMessage: vi.fn(),
                    onDidReceiveMessage: vi.fn(() => ({ dispose: vi.fn() })) } };
            host.panels.push(panel);
            return panel;
        }),
    },
    workspace: { getConfiguration: () => ({ get: (_key: string, fallback: unknown) => fallback }), openTextDocument: vi.fn(async () => ({})) },
}));
vi.mock('../../panels/environmentPicker.js', () => ({ getEnvironmentPickerHtml: () => '', showContextPicker: vi.fn() }));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));
vi.mock('../../commands/queryHistoryCommand.js', () => ({ showQueryHistory: vi.fn() }));

const ENV = 'https://target.crm.dynamics.com';
const OTHER = 'https://other.crm.dynamics.com';
const CONFIRM = 'Execute Anyway';
const DML = 'DELETE FROM account WHERE name = 1';
const FIRST = 'SELECT name FROM account';
const SECOND = 'SELECT fullname FROM contact';
const NOT_SHOWN = 'Not shown: the panel\'s environment or profile changed while this query was running. Run it again for the current environment.';

function response(overrides: Partial<QueryResultResponse> = {}): QueryResultResponse {
    return {
        success: true, entityName: 'account', columns: [], records: [{ name: 'Contoso' }], count: 1, totalCount: null,
        moreRecords: false, pagingCookie: null, pageNumber: 1, isAggregate: false, executedFetchXml: null, executionTimeMs: 1,
        ...overrides,
    };
}

const confirmationRequired = () => new ResponseError(-32000, 'DML operations require --confirm to execute.', {
    code: 'Query.DmlConfirmationRequired', message: 'DML operations require --confirm to execute.', dmlConfirmationRequired: true,
});

interface Held { resolve: (value: QueryResultResponse) => void; reject: (error: unknown) => void }

const panels: QueryPanel[] = [];
function setupPanel(captured = true): { panel: any; daemon: any; posted: () => any[] } {
    const daemon = {
        onDidReconnect: vi.fn(() => ({ dispose: vi.fn() })),
        authList: vi.fn().mockResolvedValue({ profiles: [] }),
        authWho: vi.fn().mockResolvedValue({ name: 'p', index: 1, profileIdentity: 'id-p' }),
        profilesInvalidate: vi.fn().mockResolvedValue({}),
        envConfigGet: vi.fn().mockResolvedValue({ resolvedType: 'Production' }),
        querySql: vi.fn().mockResolvedValue(response()), queryFetch: vi.fn().mockResolvedValue(response()),
    };
    const panel: any = QueryPanel.show('test:' as unknown as vscode.Uri, daemon as unknown as DaemonClient, undefined, ENV, 'Target Env',
        captured ? { profileName: 'p', profileIdentity: 'id' } : undefined);
    panel.environmentType = 'Production';
    if (!captured) panel.profileName = 'p';
    panels.push(panel);
    const webview = host.panels.at(-1).webview;
    return { panel, daemon, posted: () => webview.postMessage.mock.calls.map((call: any[]) => call[0]) };
}

/**
 * The daemon answers `sql` (or the confirmed request of a DML statement) only when the test says
 * so; every other statement is answered at once.
 */
function holdAnswer(daemon: any, held: string, other: () => QueryResultResponse = () => response({ records: [{ fullname: 'Newer' }] })): { answer: () => Held; sent: () => boolean } {
    let pending: Held | undefined;
    daemon.querySql.mockImplementation((params: any) => {
        if (params.sql === held) {
            if (/^\s*delete/i.test(params.sql) && params.dmlSafety?.isConfirmed !== true) return Promise.reject(confirmationRequired());
            return new Promise<QueryResultResponse>((resolve, reject) => { pending = { resolve, reject }; });
        }
        return Promise.resolve(other());
    });
    return { answer: () => pending!, sent: () => pending !== undefined };
}

async function switchTo(panel: any, choice: { url: string; profileName: string; displayName: string }): Promise<void> {
    vi.mocked(showContextPicker).mockResolvedValueOnce({ ...choice, type: 'Sandbox' });
    await panel.handleMessage({ command: 'requestEnvironmentList' });
}

const OTHER_ENV = { url: OTHER, profileName: 'p', displayName: 'Other Env' };
const commands = (messages: any[]): string[] => messages.map(message => message.command);

afterEach(() => {
    for (const panel of panels.splice(0)) panel.dispose();
    host.panels.length = 0;
    host.warning.mockReset();
    host.error.mockReset();
    host.quickPick.mockReset();
    vi.mocked(showContextPicker).mockReset();
    vi.clearAllMocks();
});

describe('Data Explorer: an answer that arrives after a newer execution started', () => {
    it('a late success posts nothing over the newer result and leaves the panel state of the newer execution', async () => {
        const { panel, daemon, posted } = setupPanel();
        const held = holdAnswer(daemon, FIRST);
        const first = panel.handleMessage({ command: 'executeQuery', sql: FIRST, language: 'sql' });
        await vi.waitFor(() => expect(held.sent()).toBe(true));
        await panel.handleMessage({ command: 'executeQuery', sql: SECOND, language: 'sql' });
        expect(posted().at(-1)).toMatchObject({ command: 'queryResult', data: { records: [{ fullname: 'Newer' }] } });
        const afterSecond = posted().length;
        held.answer().resolve(response({ records: [{ name: 'Late' }], moreRecords: true, pagingCookie: 'late-cookie' }));
        await first;
        expect(posted().slice(afterSecond)).toEqual([]);
        expect(panel.lastSql).toBe(SECOND);
        expect(panel.lastResult.records).toEqual([{ fullname: 'Newer' }]);
        expect(panel.allRecords).toEqual([{ fullname: 'Newer' }]);
    });

    it('a late error posts nothing over the newer result', async () => {
        const { panel, daemon, posted } = setupPanel();
        const held = holdAnswer(daemon, FIRST);
        const first = panel.handleMessage({ command: 'executeQuery', sql: FIRST, language: 'sql' });
        await vi.waitFor(() => expect(held.sent()).toBe(true));
        await panel.handleMessage({ command: 'executeQuery', sql: SECOND, language: 'sql' });
        const afterSecond = posted().length;
        held.answer().reject(new ResponseError(-32000, 'Parse failed', { code: 'Query.ParseError', diagnostics: [{ message: 'x' }] }));
        await first;
        expect(posted().slice(afterSecond)).toEqual([]);
        expect(panel.lastSql).toBe(SECOND);
    });

    it('a late cancel answer posts nothing over the newer result', async () => {
        const { panel, daemon, posted } = setupPanel();
        const held = holdAnswer(daemon, FIRST);
        const first = panel.handleMessage({ command: 'executeQuery', sql: FIRST, language: 'sql' });
        await vi.waitFor(() => expect(held.sent()).toBe(true));
        await panel.handleMessage({ command: 'cancelQuery' });
        await panel.handleMessage({ command: 'executeQuery', sql: SECOND, language: 'sql' });
        const afterSecond = posted().length;
        held.answer().reject(new ResponseError(-32800, 'The request was cancelled.'));
        await first;
        expect(posted().slice(afterSecond)).toEqual([]);
        expect(posted().at(-1).command).toBe('queryResult');
    });

    it('the late success of a confirmed DML statement is not posted, and a notification says it completed', async () => {
        const { panel, daemon, posted } = setupPanel();
        const held = holdAnswer(daemon, DML);
        host.warning.mockResolvedValue(CONFIRM);
        const first = panel.handleMessage({ command: 'executeQuery', sql: DML, language: 'sql' });
        await vi.waitFor(() => expect(held.sent()).toBe(true));
        await panel.handleMessage({ command: 'executeQuery', sql: SECOND, language: 'sql' });
        const afterSecond = posted().length;
        held.answer().resolve(response({ records: [{ affected_rows: 3, failed_rows: 0 }] }));
        await first;
        expect(posted().slice(afterSecond)).toEqual([]);
        expect(panel.lastSql).toBe(SECOND);
        expect(panel.lastWasConfirmedDml).toBe(false);
        expect(host.warning).toHaveBeenLastCalledWith(
            'Data Explorer: The confirmed statement completed: 3 row(s) affected. It ran on Target Env; a newer execution replaced it, so its result is not shown.');
    });

    it('the late result of a confirmed DML statement with failed rows says so in the notification', async () => {
        const { panel, daemon } = setupPanel();
        const held = holdAnswer(daemon, DML);
        host.warning.mockResolvedValue(CONFIRM);
        const first = panel.handleMessage({ command: 'executeQuery', sql: DML, language: 'sql' });
        await vi.waitFor(() => expect(held.sent()).toBe(true));
        await panel.handleMessage({ command: 'executeQuery', sql: SECOND, language: 'sql' });
        held.answer().resolve(response({ success: false, records: [], affectedRows: 1, failedRows: 2, dmlError: 'Record is locked.' }));
        await first;
        const notice: string = host.warning.mock.calls.at(-1)![0];
        expect(notice).toContain('The confirmed statement ran with failures. It ran on Target Env; a newer execution replaced it, so its result is not shown.');
        expect(notice).toContain('DML failed: 2 row(s) failed, 1 row(s) succeeded.\nRecord is locked.');
        expect(notice).toContain('Check the data before running it again.');
    });

    it('a late page of Load More is not appended to the newer result', async () => {
        const { panel, daemon, posted } = setupPanel();
        await panel.handleMessage({ command: 'executeQuery', sql: FIRST, language: 'sql' });
        let page!: Held;
        daemon.querySql.mockImplementation((params: any) => params.page
            ? new Promise((resolve, reject) => { page = { resolve, reject }; })
            : Promise.resolve(response({ records: [{ fullname: 'Newer' }] })));
        const loading = panel.handleMessage({ command: 'loadMore', pagingCookie: 'cookie', page: 2 });
        await vi.waitFor(() => expect(page).toBeDefined());
        await panel.handleMessage({ command: 'executeQuery', sql: SECOND, language: 'sql' });
        const afterSecond = posted().length;
        page.resolve(response({ records: [{ name: 'Page 2' }] }));
        await loading;
        expect(posted().slice(afterSecond)).toEqual([]);
        expect(panel.allRecords).toEqual([{ fullname: 'Newer' }]);
    });
});

describe('Data Explorer: an answer that arrives after the panel switched environment or profile', () => {
    it('a late success is not shown and does not become the panel\'s last result', async () => {
        const { panel, daemon, posted } = setupPanel();
        const held = holdAnswer(daemon, FIRST);
        const first = panel.handleMessage({ command: 'executeQuery', sql: FIRST, language: 'sql' });
        await vi.waitFor(() => expect(held.sent()).toBe(true));
        await switchTo(panel, OTHER_ENV);
        const afterSwitch = posted().length;
        held.answer().resolve(response({ records: [{ name: 'Old environment' }], moreRecords: true, pagingCookie: 'old' }));
        await first;
        expect(posted().slice(afterSwitch)).toEqual([{ command: 'queryError', error: NOT_SHOWN }]);
        expect(panel.lastSql).toBeUndefined();
        expect(panel.lastResult).toBeUndefined();
    });

    it('a late success is not shown after a profile switch on the same environment', async () => {
        const { panel, daemon, posted } = setupPanel(false);
        const held = holdAnswer(daemon, FIRST);
        const first = panel.handleMessage({ command: 'executeQuery', sql: FIRST, language: 'sql' });
        await vi.waitFor(() => expect(held.sent()).toBe(true));
        await switchTo(panel, { url: ENV, profileName: 'q', displayName: 'Target Env' });
        held.answer().resolve(response());
        await first;
        expect(commands(posted())).not.toContain('queryResult');
        expect(posted().at(-1)).toEqual({ command: 'queryError', error: NOT_SHOWN });
    });

    it('shows the result when the same environment and profile are picked again', async () => {
        const { panel, daemon, posted } = setupPanel(false);
        const held = holdAnswer(daemon, FIRST);
        const first = panel.handleMessage({ command: 'executeQuery', sql: FIRST, language: 'sql' });
        await vi.waitFor(() => expect(held.sent()).toBe(true));
        await switchTo(panel, { url: ENV, profileName: 'p', displayName: 'Target Env' });
        held.answer().resolve(response());
        await first;
        expect(posted().at(-1)).toMatchObject({ command: 'queryResult' });
        expect(panel.lastSql).toBe(FIRST);
    });

    it('a late error is not shown with its diagnostics', async () => {
        const { panel, daemon, posted } = setupPanel();
        const held = holdAnswer(daemon, FIRST);
        const first = panel.handleMessage({ command: 'executeQuery', sql: FIRST, language: 'sql' });
        await vi.waitFor(() => expect(held.sent()).toBe(true));
        await switchTo(panel, OTHER_ENV);
        const afterSwitch = posted().length;
        held.answer().reject(new ResponseError(-32000, 'Parse failed', { code: 'Query.ParseError', diagnostics: [{ message: 'x' }] }));
        await first;
        expect(posted().slice(afterSwitch)).toEqual([{ command: 'queryError', error: NOT_SHOWN }]);
    });

    it('a late authentication error does not re-run the statement on the new environment', async () => {
        const { panel, daemon, posted } = setupPanel(false);
        const held = holdAnswer(daemon, FIRST);
        host.error.mockResolvedValue('Re-authenticate');
        const first = panel.handleMessage({ command: 'executeQuery', sql: FIRST, language: 'sql' });
        await vi.waitFor(() => expect(held.sent()).toBe(true));
        await switchTo(panel, OTHER_ENV);
        held.answer().reject(new Error('401 Unauthorized'));
        await first;
        expect(daemon.querySql).toHaveBeenCalledTimes(1);
        expect(host.error).not.toHaveBeenCalled();
        expect(posted().at(-1)).toEqual({ command: 'queryError', error: NOT_SHOWN });
    });

    it('a late "confirmation required" answer opens no confirmation for the previous environment', async () => {
        const { panel, daemon, posted } = setupPanel();
        let reject!: (error: unknown) => void;
        daemon.querySql.mockImplementation(() => new Promise((_resolve, fail) => { reject = fail; }));
        host.warning.mockResolvedValue(CONFIRM);
        const first = panel.handleMessage({ command: 'executeQuery', sql: DML, language: 'sql' });
        await vi.waitFor(() => expect(daemon.querySql).toHaveBeenCalledTimes(1));
        await switchTo(panel, OTHER_ENV);
        reject(confirmationRequired());
        await first;
        expect(host.warning.mock.calls.filter(call => call[1]?.modal === true)).toHaveLength(0);
        expect(daemon.querySql).toHaveBeenCalledTimes(1);
        expect(posted().at(-1)).toEqual({ command: 'queryError', error: NOT_SHOWN });
    });

    it('a late cancel answer still ends the execution as cancelled', async () => {
        const { panel, daemon, posted } = setupPanel();
        const held = holdAnswer(daemon, FIRST);
        const first = panel.handleMessage({ command: 'executeQuery', sql: FIRST, language: 'sql' });
        await vi.waitFor(() => expect(held.sent()).toBe(true));
        await panel.handleMessage({ command: 'cancelQuery' });
        await switchTo(panel, OTHER_ENV);
        held.answer().reject(new ResponseError(-32800, 'The request was cancelled.'));
        await first;
        expect(posted().at(-1)).toEqual({ command: 'queryCancelled' });
        expect(panel.lastSql).toBeUndefined();
    });

    it('a cancelled confirmed DML statement answered after the switch names the environment it was sent to', async () => {
        const { panel, daemon, posted } = setupPanel();
        const held = holdAnswer(daemon, DML);
        host.warning.mockResolvedValue(CONFIRM);
        const first = panel.handleMessage({ command: 'executeQuery', sql: DML, language: 'sql' });
        await vi.waitFor(() => expect(held.sent()).toBe(true));
        await panel.handleMessage({ command: 'cancelQuery' });
        await switchTo(panel, OTHER_ENV);
        held.answer().reject(new ResponseError(-32800, 'The request was cancelled.'));
        await first;
        const final = posted().at(-1);
        expect(final.command).toBe('queryError');
        expect(final.error).toContain('Cancelled after the confirmed statement was submitted: records may already have been changed.');
        expect(final.error).toContain('Daemon: The request was cancelled.');
        expect(final.error).toMatch(/\nThis answer is for Target Env: the panel's environment or profile changed while the confirmed statement ran\.$/);
    });

    it('in a panel opened from a notebook, picking the same environment and profile releases the pinned profile, so the answer is not shown', async () => {
        const { panel, daemon, posted } = setupPanel(true);
        const held = holdAnswer(daemon, FIRST);
        const first = panel.handleMessage({ command: 'executeQuery', sql: FIRST, language: 'sql' });
        await vi.waitFor(() => expect(held.sent()).toBe(true));
        await switchTo(panel, { url: ENV, profileName: 'p', displayName: 'Target Env' });
        held.answer().resolve(response());
        await first;
        expect(posted().at(-1)).toEqual({ command: 'queryError', error: NOT_SHOWN });
    });

    it('the late success of a confirmed DML statement says it completed on the previous environment, without its result', async () => {
        const { panel, daemon, posted } = setupPanel();
        const held = holdAnswer(daemon, DML);
        host.warning.mockResolvedValue(CONFIRM);
        const first = panel.handleMessage({ command: 'executeQuery', sql: DML, language: 'sql' });
        await vi.waitFor(() => expect(held.sent()).toBe(true));
        await switchTo(panel, OTHER_ENV);
        held.answer().resolve(response({ records: [{ affected_rows: 1, failed_rows: 0 }] }));
        await first;
        expect(commands(posted())).not.toContain('queryResult');
        expect(posted().at(-1)).toEqual({
            command: 'queryError',
            error: 'The confirmed statement completed: 1 row(s) affected. It ran on Target Env; its result is not shown because the panel\'s environment or profile changed while it ran.',
        });
        expect(panel.lastSql).toBeUndefined();
    });

    it('the late error of a confirmed DML statement says it may have partly applied on the previous environment, without retrying', async () => {
        const { panel, daemon, posted } = setupPanel();
        const held = holdAnswer(daemon, DML);
        host.warning.mockResolvedValue(CONFIRM);
        const first = panel.handleMessage({ command: 'executeQuery', sql: DML, language: 'sql' });
        await vi.waitFor(() => expect(held.sent()).toBe(true));
        await switchTo(panel, OTHER_ENV);
        held.answer().reject(new ResponseError(-32000, 'The statement failed.', { code: 'Query.ExecutionFailed', diagnostics: [{ message: 'x' }] }));
        await first;
        expect(posted().at(-1)).toEqual({
            command: 'queryError',
            error: 'The statement failed.\nThe confirmed statement had been submitted, so it may have partly applied. Check the data before running it again.\n'
                + 'This answer is for Target Env: the panel\'s environment or profile changed while the confirmed statement ran.',
        });
        expect(daemon.querySql).toHaveBeenCalledTimes(2);
    });

    it('a late page of Load More is not appended after the switch', async () => {
        const { panel, daemon, posted } = setupPanel();
        await panel.handleMessage({ command: 'executeQuery', sql: FIRST, language: 'sql' });
        let page!: Held;
        daemon.querySql.mockImplementation(() => new Promise((resolve, reject) => { page = { resolve, reject }; }));
        const loading = panel.handleMessage({ command: 'loadMore', pagingCookie: 'cookie', page: 2 });
        await vi.waitFor(() => expect(page).toBeDefined());
        await switchTo(panel, OTHER_ENV);
        page.resolve(response({ records: [{ name: 'Page 2' }] }));
        await loading;
        expect(commands(posted())).not.toContain('appendResults');
        expect(posted().at(-1)).toEqual({ command: 'queryError', error: expect.stringContaining('changed while the next page was loading') });
        expect(panel.allRecords).toEqual([{ name: 'Contoso' }]);
    });
});

describe('Data Explorer: an answer that arrives after the panel was closed', () => {
    it('the late success of a confirmed DML statement still says it completed', async () => {
        const { panel, daemon } = setupPanel();
        const held = holdAnswer(daemon, DML);
        host.warning.mockResolvedValue(CONFIRM);
        const first = panel.handleMessage({ command: 'executeQuery', sql: DML, language: 'sql' });
        await vi.waitFor(() => expect(held.sent()).toBe(true));
        panel.dispose();
        held.answer().resolve(response({ records: [{ affected_rows: 2, failed_rows: 0 }] }));
        await first;
        expect(host.warning).toHaveBeenLastCalledWith(
            'Data Explorer: The confirmed statement completed: 2 row(s) affected. It ran on Target Env; the Data Explorer panel was closed, so its result is not shown.');
    });

    it('the late error of a confirmed DML statement still says records may have changed', async () => {
        const { panel, daemon } = setupPanel();
        const held = holdAnswer(daemon, DML);
        host.warning.mockResolvedValue(CONFIRM);
        const first = panel.handleMessage({ command: 'executeQuery', sql: DML, language: 'sql' });
        await vi.waitFor(() => expect(held.sent()).toBe(true));
        panel.dispose();
        held.answer().reject(new ResponseError(-32800, 'The request was cancelled.'));
        await first;
        const notice: string = host.warning.mock.calls.at(-1)![0];
        expect(notice).toContain('Data Explorer: Cancelled after the confirmed statement was submitted: records may already have been changed. It was sent to Target Env; the Data Explorer panel was closed.');
        expect(notice).toContain('Daemon: The request was cancelled.');
    });
});
