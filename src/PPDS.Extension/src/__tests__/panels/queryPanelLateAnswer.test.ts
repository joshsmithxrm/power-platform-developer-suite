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

const host = vi.hoisted(() => ({
    panels: [] as any[], warning: vi.fn(), error: vi.fn(), quickPick: vi.fn(), info: vi.fn(), saveDialog: vi.fn(), clipboard: vi.fn(), writeFile: vi.fn(),
}));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1, Beside: 2 },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/'), parse: (value: string) => ({ scheme: new URL(value).protocol.replace(':', '') }), file: (path: string) => ({ fsPath: path }) },
    env: { clipboard: { writeText: host.clipboard } },
    window: {
        showWarningMessage: host.warning, showErrorMessage: host.error, showQuickPick: host.quickPick, showTextDocument: vi.fn(),
        showInformationMessage: host.info, showSaveDialog: host.saveDialog,
        createWebviewPanel: vi.fn(() => {
            const panel = { reveal: vi.fn(), dispose: vi.fn(), onDidDispose: vi.fn(() => ({ dispose: vi.fn() })), title: '',
                webview: { asWebviewUri: (uri: string) => uri, cspSource: 'test:', postMessage: vi.fn(),
                    onDidReceiveMessage: vi.fn(() => ({ dispose: vi.fn() })) } };
            host.panels.push(panel);
            return panel;
        }),
    },
    workspace: { getConfiguration: () => ({ get: (_key: string, fallback: unknown) => fallback }), openTextDocument: vi.fn(async () => ({})), fs: { writeFile: host.writeFile } },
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
// Only FetchXML has result pages.
const FETCH = '<fetch><entity name="account"/></fetch>';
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
        queryExport: vi.fn().mockResolvedValue({ content: 'name\r\nContoso', rowCount: 1, format: 'csv' }),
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
    host.info.mockReset();
    host.saveDialog.mockReset();
    host.clipboard.mockReset();
    host.writeFile.mockReset();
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
        await panel.handleMessage({ command: 'executeQuery', sql: FETCH, language: 'xml' });
        let page!: Held;
        daemon.queryFetch.mockImplementation((params: any) => params.page
            ? new Promise((resolve, reject) => { page = { resolve, reject }; })
            : Promise.resolve(response()));
        daemon.querySql.mockResolvedValue(response({ records: [{ fullname: 'Newer' }] }));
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
        await panel.handleMessage({ command: 'executeQuery', sql: FETCH, language: 'xml' });
        let page!: Held;
        daemon.queryFetch.mockImplementation(() => new Promise((resolve, reject) => { page = { resolve, reject }; }));
        const loading = panel.handleMessage({ command: 'loadMore', pagingCookie: 'cookie', page: 2 });
        await vi.waitFor(() => expect(page).toBeDefined());
        await switchTo(panel, OTHER_ENV);
        page.resolve(response({ records: [{ name: 'Page 2' }] }));
        await loading;
        expect(commands(posted())).not.toContain('appendResults');
        expect(posted().at(-1)).toEqual({ command: 'queryError', error: expect.stringContaining('changed while the next page was loading') });
        // The switch itself cleared the previous target's rows (#2025); the late page adds none.
        expect(panel.allRecords).toEqual([]);
    });
});

// #2025: the last result belongs to the target it came from. A switch made before Load More or
// Export is clicked clears it, and Cancel stops a Load More page request.
const CLEARED = 'The environment or profile changed. Run a query to see results for Other Env.';

describe('Data Explorer: Load More and Export after the panel switched environment or profile', () => {
    async function runPagedQuery(panel: any, daemon: any): Promise<void> {
        daemon.queryFetch.mockResolvedValueOnce(response({ records: [{ name: 'From Target' }], moreRecords: true, pagingCookie: 'target-cookie' }));
        await panel.handleMessage({ command: 'executeQuery', sql: FETCH, language: 'xml' });
    }

    it('a switch clears the last result and tells the webview to drop its rows and paging state', async () => {
        const { panel, daemon, posted } = setupPanel();
        await runPagedQuery(panel, daemon);
        const beforeSwitch = posted().length;
        await switchTo(panel, OTHER_ENV);
        expect(posted().slice(beforeSwitch)).toContainEqual({ command: 'resultsCleared', message: CLEARED });
        expect(panel.lastSql).toBeUndefined();
        expect(panel.lastResult).toBeUndefined();
        expect(panel.allRecords).toEqual([]);
    });

    it('a profile switch on the same environment clears the last result too', async () => {
        const { panel, daemon, posted } = setupPanel(false);
        await runPagedQuery(panel, daemon);
        await switchTo(panel, { url: ENV, profileName: 'q', displayName: 'Target Env' });
        expect(commands(posted())).toContain('resultsCleared');
        expect(panel.allRecords).toEqual([]);
    });

    it('picking the same environment and profile again keeps the result', async () => {
        const { panel, daemon, posted } = setupPanel(false);
        await runPagedQuery(panel, daemon);
        await switchTo(panel, { url: ENV, profileName: 'p', displayName: 'Target Env' });
        expect(commands(posted())).not.toContain('resultsCleared');
        expect(panel.allRecords).toEqual([{ name: 'From Target' }]);
    });

    it('Load More after a switch sends no page request to the new target and appends nothing', async () => {
        const { panel, daemon, posted } = setupPanel();
        await runPagedQuery(panel, daemon);
        await switchTo(panel, OTHER_ENV);
        daemon.querySql.mockClear();
        daemon.queryFetch.mockClear();
        const afterSwitch = posted().length;
        await panel.handleMessage({ command: 'loadMore', pagingCookie: 'target-cookie', page: 2 });
        expect(daemon.querySql).not.toHaveBeenCalled();
        expect(daemon.queryFetch).not.toHaveBeenCalled();
        expect(commands(posted().slice(afterSwitch))).not.toContain('appendResults');
        expect(commands(posted().slice(afterSwitch))).not.toContain('executionStarted');
        expect(panel.allRecords).toEqual([]);
    });

    it('rows of two targets never share one grid: after a switch only the new target\'s rows are kept and paged', async () => {
        const { panel, daemon, posted } = setupPanel();
        await runPagedQuery(panel, daemon);
        await switchTo(panel, OTHER_ENV);
        daemon.queryFetch.mockResolvedValueOnce(response({ records: [{ name: 'From Other' }], moreRecords: true, pagingCookie: 'other-cookie' }));
        await panel.handleMessage({ command: 'executeQuery', sql: FETCH, language: 'xml' });
        daemon.queryFetch.mockResolvedValueOnce(response({ records: [{ name: 'From Other, page 2' }] }));
        await panel.handleMessage({ command: 'loadMore', pagingCookie: 'other-cookie', page: 2 });
        expect(daemon.queryFetch).toHaveBeenLastCalledWith(expect.objectContaining({ page: 2, pagingCookie: 'other-cookie', environmentUrl: OTHER }), expect.anything());
        expect(panel.allRecords).toEqual([{ name: 'From Other' }, { name: 'From Other, page 2' }]);
        const rows = posted().filter(message => message.command === 'queryResult' || message.command === 'appendResults')
            .flatMap(message => message.data.records.map((record: any) => record.name));
        const lastResultIndex = rows.lastIndexOf('From Other');
        expect(rows.slice(lastResultIndex)).toEqual(['From Other', 'From Other, page 2']);
    });

    it('Export after a switch is refused with a message and sends nothing to the new target', async () => {
        const { panel, daemon } = setupPanel();
        await runPagedQuery(panel, daemon);
        await switchTo(panel, OTHER_ENV);
        await panel.handleMessage({ command: 'exportResults', format: 'csv' });
        await panel.handleMessage({ command: 'exportResults', format: 'clipboard' });
        await panel.handleMessage({ command: 'exportResults' });
        expect(daemon.queryExport).not.toHaveBeenCalled();
        expect(host.quickPick).not.toHaveBeenCalled();
        expect(host.warning).toHaveBeenCalledWith('No results to export for Other Env. Run a query first.');
    });

    it('Export names the environment of the result in the picker title and the completion message, and exports from it', async () => {
        const { panel, daemon } = setupPanel(false);
        await runPagedQuery(panel, daemon);
        host.quickPick.mockImplementationOnce(async (items: any[]) => items[0]).mockImplementationOnce(async (items: any[]) => items[0]);
        host.saveDialog.mockResolvedValue({ fsPath: 'query_results.csv' });
        await panel.handleMessage({ command: 'exportResults' });
        expect(host.quickPick.mock.calls[0][1].title).toBe('Export 1 rows from Target Env');
        expect(daemon.queryExport).toHaveBeenCalledWith(expect.objectContaining({ fetchXml: FETCH, environmentUrl: ENV, profileName: 'p' }));
        expect(host.info).toHaveBeenLastCalledWith('Exported 1 rows from Target Env to query_results.csv');
    });

    it.each([
        ['opened from a notebook', true, 'p#id'],
        ['opened for a profile', false, `dev#${'a1'.repeat(32)}`],
    ])('Load More and Export name the profile the rows came from, by identity, in a panel %s (#2075)', async (_how, captured, sent) => {
        const { panel, daemon } = setupPanel(captured);
        if (!captured) panel.profileName = sent;
        await runPagedQuery(panel, daemon);
        await panel.handleMessage({ command: 'loadMore', pagingCookie: 'cookie', page: 2 });
        const more = daemon.queryFetch.mock.calls.at(-1)[0];
        expect(more).toMatchObject(captured ? { page: 2, profileIdentity: 'id' } : { page: 2, profileName: sent });
        await panel.handleMessage({ command: 'exportResults', format: 'clipboard' });
        expect(daemon.queryExport).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ profileName: sent }));
    });

    it('Copy to clipboard names the environment of the result', async () => {
        const { panel, daemon } = setupPanel(false);
        await runPagedQuery(panel, daemon);
        await panel.handleMessage({ command: 'exportResults', format: 'clipboard' });
        expect(daemon.queryExport).toHaveBeenCalledWith(expect.objectContaining({ environmentUrl: ENV }));
        expect(host.info).toHaveBeenLastCalledWith('Copied 1 rows from Target Env to clipboard');
    });

    it('Export does not start when the target changes while its options are open', async () => {
        const { panel, daemon } = setupPanel(false);
        await runPagedQuery(panel, daemon);
        host.quickPick.mockImplementationOnce(async (items: any[]) => {
            await switchTo(panel, OTHER_ENV);
            return items[0];
        }).mockImplementationOnce(async (items: any[]) => items[0]);
        await panel.handleMessage({ command: 'exportResults' });
        expect(daemon.queryExport).not.toHaveBeenCalled();
        expect(host.warning).toHaveBeenLastCalledWith(expect.stringContaining('Export not started'));
    });
});

describe('Data Explorer: Cancel during Load More', () => {
    async function holdPage(panel: any, daemon: any): Promise<{ page: () => Held; token: () => any; loading: Promise<void> }> {
        daemon.queryFetch.mockResolvedValueOnce(response({ records: [{ name: 'Page 1' }], moreRecords: true, pagingCookie: 'cookie' }));
        await panel.handleMessage({ command: 'executeQuery', sql: FETCH, language: 'xml' });
        let page: Held | undefined;
        let token: any;
        daemon.queryFetch.mockImplementation((_params: any, cancellation: any) => {
            token = cancellation;
            return new Promise((resolve, reject) => { page = { resolve, reject }; });
        });
        const loading = panel.handleMessage({ command: 'loadMore', pagingCookie: 'cookie', page: 2 });
        await vi.waitFor(() => expect(page).toBeDefined());
        return { page: () => page!, token: () => token, loading };
    }

    it('cancels the page request, says so at once, and does not append a page that arrives later', async () => {
        const { panel, daemon, posted } = setupPanel();
        const held = await holdPage(panel, daemon);
        expect(held.token()).toBeDefined();
        expect(held.token().isCancellationRequested).toBe(false);
        const beforeCancel = posted().length;
        await panel.handleMessage({ command: 'cancelQuery' });
        expect(held.token().isCancellationRequested).toBe(true);
        expect(posted().slice(beforeCancel)).toEqual([{ command: 'queryCancelling', message: expect.stringContaining('Cancelling') }]);
        held.page().resolve(response({ records: [{ name: 'Page 2' }] }));
        await held.loading;
        expect(commands(posted())).not.toContain('appendResults');
        expect(posted().at(-1)).toEqual({ command: 'loadMoreCancelled', message: expect.stringContaining('Load More cancelled') });
        expect(panel.allRecords).toEqual([{ name: 'Page 1' }]);
    });

    it('ends as cancelled when the daemon answers the cancelled page request with a cancel', async () => {
        const { panel, daemon, posted } = setupPanel();
        const held = await holdPage(panel, daemon);
        await panel.handleMessage({ command: 'cancelQuery' });
        held.page().reject(new ResponseError(-32800, 'The request was cancelled.'));
        await held.loading;
        expect(posted().at(-1)).toEqual({ command: 'loadMoreCancelled', message: expect.stringContaining('Load More cancelled') });
        expect(panel.allRecords).toEqual([{ name: 'Page 1' }]);
    });

    it('a page that arrives without a cancel is appended', async () => {
        const { panel, daemon, posted } = setupPanel();
        const held = await holdPage(panel, daemon);
        held.page().resolve(response({ records: [{ name: 'Page 2' }] }));
        await held.loading;
        expect(posted().at(-1)).toMatchObject({ command: 'appendResults', data: { records: [{ name: 'Page 2' }] } });
        expect(panel.allRecords).toEqual([{ name: 'Page 1' }, { name: 'Page 2' }]);
        // Nothing is left to cancel once the page has arrived.
        const afterPage = posted().length;
        await panel.handleMessage({ command: 'cancelQuery' });
        expect(posted().slice(afterPage)).toEqual([]);
    });
});

// #2076: with two quick picks, the first pick's environment config answer can arrive after the
// second pick's. It must not name the first environment in the toolbar, nor give its colour or
// type to the second, whose type the DML confirmation shows.
describe('Data Explorer: two quick environment picks whose config answers arrive in the opposite order', () => {
    const B = { url: 'https://b.crm.dynamics.com', profileName: 'p', displayName: 'Env B', type: null };
    const C = { url: 'https://c.crm.dynamics.com', profileName: 'p', displayName: 'Env C', type: null };

    /** Picks B, then C; B's config answer is held until C's pick has finished, then released. */
    async function pickBThenC(panel: any, daemon: any): Promise<void> {
        let releaseB!: (config: unknown) => void;
        daemon.envConfigGet.mockImplementation((url: string) => url === B.url
            ? new Promise(resolve => { releaseB = resolve; })
            : Promise.resolve({ resolvedColor: 'Blue' }));
        vi.mocked(showContextPicker).mockResolvedValueOnce(B).mockResolvedValueOnce(C);
        const first = panel.handleMessage({ command: 'requestEnvironmentList' });
        await vi.waitFor(() => expect(daemon.envConfigGet).toHaveBeenCalledWith(B.url));
        await panel.handleMessage({ command: 'requestEnvironmentList' });
        releaseB({ resolvedColor: 'Red', resolvedType: 'Development' });
        await first;
    }

    it('the toolbar and the panel state stay on the second pick', async () => {
        const { panel, daemon, posted } = setupPanel(false);
        await pickBThenC(panel, daemon);
        expect(panel.environmentUrl).toBe(C.url);
        expect(panel.environmentType).toBeNull();
        expect(panel.environmentColor).toBe('Blue');
        const toolbar = posted().filter(message => message.command === 'updateEnvironment');
        expect(toolbar.at(-1)).toEqual({ command: 'updateEnvironment', name: 'Env C', url: C.url, profileName: 'p', envType: null, envColor: 'Blue' });
        expect(toolbar.map(message => message.name)).not.toContain('Env B');
        expect(host.panels.at(-1).title).toContain('Env C');
    });

    it('the write confirmation shows the second environment with its own (unknown) type, and the statement goes there', async () => {
        const { panel, daemon } = setupPanel(false);
        await pickBThenC(panel, daemon);
        daemon.querySql.mockRejectedValueOnce(confirmationRequired());
        host.warning.mockResolvedValue(undefined);
        await panel.handleMessage({ command: 'executeQuery', sql: DML, language: 'sql' });
        expect(daemon.querySql).toHaveBeenCalledWith(expect.objectContaining({ environmentUrl: C.url }), expect.anything());
        const modals = host.warning.mock.calls.filter(call => call[1]?.modal === true);
        expect(modals).toHaveLength(1);
        const detail: string = modals[0][1].detail;
        expect(detail).toContain('Environment: Env C (type unknown)');
        expect(detail).toContain(`URL: ${C.url}`);
        expect(detail).not.toContain('Development');
    });

    it('picks whose config answers arrive in order still show the latest pick', async () => {
        const { panel, daemon, posted } = setupPanel(false);
        daemon.envConfigGet.mockImplementation(async (url: string) => (url === B.url ? { resolvedColor: 'Red', resolvedType: 'Development' } : { resolvedColor: 'Blue' }));
        vi.mocked(showContextPicker).mockResolvedValueOnce(B).mockResolvedValueOnce(C);
        await panel.handleMessage({ command: 'requestEnvironmentList' });
        await panel.handleMessage({ command: 'requestEnvironmentList' });
        expect(posted().filter(message => message.command === 'updateEnvironment').map(message => [message.name, message.envType, message.envColor]))
            .toEqual([['Env B', 'Development', 'Red'], ['Env C', null, 'Blue']]);
        expect(panel.environmentType).toBeNull();
    });
});

// #2076: picking the current target again keeps its queries and results, but still makes the
// config answer of an earlier pick of that target stale.
describe('Data Explorer: the same environment picked twice in quick succession', () => {
    const SAME = { url: ENV, profileName: 'p', displayName: 'Target Env', type: null };
    interface HeldConfig { resolve: (config: unknown) => void; reject: (error: unknown) => void }

    /** Picks the panel's own target twice; both config answers are held until the test releases them. */
    async function pickTwice(panel: any, daemon: any): Promise<{ configs: HeldConfig[]; first: Promise<void>; second: Promise<void> }> {
        const configs: HeldConfig[] = [];
        daemon.envConfigGet.mockImplementation(() => new Promise((resolve, reject) => { configs.push({ resolve, reject }); }));
        vi.mocked(showContextPicker).mockResolvedValueOnce(SAME).mockResolvedValueOnce(SAME);
        const first = panel.handleMessage({ command: 'requestEnvironmentList' });
        await vi.waitFor(() => expect(configs).toHaveLength(1));
        const second = panel.handleMessage({ command: 'requestEnvironmentList' });
        await vi.waitFor(() => expect(configs).toHaveLength(2));
        return { configs, first, second };
    }
    const toolbar = (messages: any[]): any[] => messages.filter(message => message.command === 'updateEnvironment')
        .map(message => [message.envType, message.envColor]);

    it('a late success of the first pick changes neither the toolbar, the panel state nor the write confirmation', async () => {
        const { panel, daemon, posted } = setupPanel(false);
        const { configs, first, second } = await pickTwice(panel, daemon);
        configs[1].resolve({ resolvedColor: 'Blue' });
        await second;
        configs[0].resolve({ resolvedColor: 'Red', resolvedType: 'Development' });
        await first;
        expect(toolbar(posted())).toEqual([[null, 'Blue']]);
        expect(panel.environmentType).toBeNull();
        expect(panel.environmentColor).toBe('Blue');

        daemon.querySql.mockRejectedValueOnce(confirmationRequired());
        host.warning.mockResolvedValue(undefined);
        await panel.handleMessage({ command: 'executeQuery', sql: DML, language: 'sql' });
        const modals = host.warning.mock.calls.filter(call => call[1]?.modal === true);
        expect(modals).toHaveLength(1);
        expect(modals[0][1].detail).toContain('Environment: Target Env (type unknown)');
    });

    it('a late rejection of the first pick does not clear the second pick\'s colour or type', async () => {
        const { panel, daemon, posted } = setupPanel(false);
        const { configs, first, second } = await pickTwice(panel, daemon);
        configs[1].resolve({ resolvedColor: 'Blue', resolvedType: 'Production' });
        await second;
        configs[0].reject(new Error('late failure'));
        await first;
        expect(toolbar(posted())).toEqual([['Production', 'Blue']]);
        expect(panel.environmentType).toBe('Production');
        expect(panel.environmentColor).toBe('Blue');
    });

    it('a rejection of the second pick still updates the toolbar without a colour, and the first pick\'s late success does not replace it', async () => {
        const { panel, daemon, posted } = setupPanel(false);
        panel.environmentColor = 'Green';
        const { configs, first, second } = await pickTwice(panel, daemon);
        configs[1].reject(new Error('current failure'));
        await second;
        expect(toolbar(posted())).toEqual([[null, null]]);
        configs[0].resolve({ resolvedColor: 'Red', resolvedType: 'Development' });
        await first;
        expect(toolbar(posted())).toEqual([[null, null]]);
        expect(panel.environmentType).toBeNull();
        expect(panel.environmentColor).toBeNull();
    });

    it('the result on screen is kept and Load More still pages it', async () => {
        const { panel, daemon, posted } = setupPanel(false);
        daemon.queryFetch.mockResolvedValueOnce(response({ records: [{ name: 'Page 1' }], moreRecords: true, pagingCookie: 'cookie' }));
        await panel.handleMessage({ command: 'executeQuery', sql: FETCH, language: 'xml' });
        const { configs, first, second } = await pickTwice(panel, daemon);
        configs[1].resolve({ resolvedColor: 'Blue' });
        await second;
        configs[0].resolve({ resolvedColor: 'Red' });
        await first;
        expect(commands(posted())).not.toContain('resultsCleared');
        expect(panel.allRecords).toEqual([{ name: 'Page 1' }]);
        daemon.queryFetch.mockResolvedValueOnce(response({ records: [{ name: 'Page 2' }] }));
        await panel.handleMessage({ command: 'loadMore', pagingCookie: 'cookie', page: 2 });
        expect(posted().at(-1)).toMatchObject({ command: 'appendResults' });
        expect(panel.allRecords).toEqual([{ name: 'Page 1' }, { name: 'Page 2' }]);
    });

    it('a query that was running during both picks still shows its result', async () => {
        const { panel, daemon, posted } = setupPanel(false);
        const held = holdAnswer(daemon, FIRST);
        const query = panel.handleMessage({ command: 'executeQuery', sql: FIRST, language: 'sql' });
        await vi.waitFor(() => expect(held.sent()).toBe(true));
        const { configs, first, second } = await pickTwice(panel, daemon);
        configs[1].resolve({ resolvedColor: 'Blue' });
        await second;
        configs[0].resolve({ resolvedColor: 'Red' });
        await first;
        held.answer().resolve(response());
        await query;
        expect(posted().at(-1)).toMatchObject({ command: 'queryResult', data: { records: [{ name: 'Contoso' }] } });
        expect(panel.lastSql).toBe(FIRST);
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
