import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { QueryPanel } from '../../panels/QueryPanel.js';
import { hasNextPage, rowCountText, type PagingState } from '../../panels/webview/shared/result-status.js';

const host = vi.hoisted(() => ({ inputBox: vi.fn(), postMessage: vi.fn(), info: vi.fn(), copy: vi.fn(), authError: vi.fn() }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1, Beside: 2 },
    CancellationTokenSource: class {
        token = { isCancellationRequested: false };
        cancel(): void { this.token.isCancellationRequested = true; }
        dispose(): void { /* nothing to release */ }
    },
    env: { clipboard: { writeText: host.copy } },
    workspace: { getConfiguration: () => ({ get: (_key: string, fallback: unknown) => fallback }) },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/') },
    window: {
        showInputBox: host.inputBox,
        showInformationMessage: host.info,
        createWebviewPanel: () => ({
            reveal: vi.fn(), dispose: vi.fn(), onDidDispose: () => ({ dispose: vi.fn() }), title: '',
            webview: { asWebviewUri: (uri: string) => uri, cspSource: 'test:', postMessage: host.postMessage, onDidReceiveMessage: () => ({ dispose: vi.fn() }) },
        }),
    },
}));
vi.mock('../../panels/environmentPicker.js', () => ({ getEnvironmentPickerHtml: () => '', showContextPicker: vi.fn() }));
vi.mock('../../utils/errorUtils.js', () => ({ isAuthError: () => false, handleAuthError: host.authError }));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));
vi.mock('../../commands/queryHistoryCommand.js', () => ({ showQueryHistory: vi.fn() }));

describe('Data Explorer Top N', () => {
    let panel: any;

    async function ask(current: number | null, entered: string | undefined): Promise<unknown[]> {
        const daemon = { onDidReconnect: () => ({ dispose: vi.fn() }), authList: vi.fn().mockResolvedValue({ profiles: [] }) };
        panel = QueryPanel.show('test:' as unknown as vscode.Uri, daemon as unknown as DaemonClient, undefined, 'https://a.example.test', 'A',
            { profileName: 'p', profileIdentity: 'id' });
        host.inputBox.mockResolvedValue(entered);
        host.postMessage.mockClear();
        await panel.handleMessage({ command: 'requestTopN', current });
        return host.postMessage.mock.calls.map(call => call[0] as unknown);
    }

    afterEach(() => { panel?.dispose(); host.inputBox.mockReset(); });

    it.each([
        [null, '25', [{ command: 'topNEntered', topN: 25 }]],
        [25, ' 10 ', [{ command: 'topNEntered', topN: 10 }]],
        [25, '', [{ command: 'topNEntered', topN: null }]],
        [25, undefined, []],
    ])('with %s in use, entering %j sends %j', async (current, entered, expected) => {
        expect(await ask(current, entered)).toEqual(expected);
        expect(host.inputBox).toHaveBeenCalledWith(expect.objectContaining({ value: current?.toString() ?? '' }));
    });

    it('accepts only a whole number of 1 or more, or nothing', async () => {
        await ask(null, undefined);
        const { validateInput } = host.inputBox.mock.calls[0][0] as { validateInput: (value: string) => string | undefined };

        for (const valid of ['', ' ', '1', ' 10 ', '5000']) expect(validateInput(valid), valid).toBeUndefined();
        for (const invalid of ['0', '-1', '1.5', '10abc', 'ten', '1 0', '9999999999']) expect(validateInput(invalid), invalid).toBeTypeOf('string');
    });
});

const fetchPage = (fetchXml: string, pagingCookie: string | null = null): PagingState =>
    ({ moreRecords: true, queryMode: 'dataverse', pagingCookie, executedFetchXml: fetchXml });
const complete: PagingState = { moreRecords: false, queryMode: 'dataverse' };
const grouped = '<fetch aggregate="true"><entity name="account"><attribute name="name" groupby="true" alias="n" />';

describe('a limited result', () => {
    it.each([
        [1, complete, undefined, '1 row'],
        [100, { moreRecords: true, queryMode: 'tds' }, undefined, '100 rows (more available)'],
        [100, fetchPage('<fetch>', 'cookie'), undefined, '100 rows (more available)'],
        [100, fetchPage('<fetch distinct="true">'), undefined, '100 rows (more available; add an order to the query to load more)'],
        [10, complete, { topN: 10, language: 'sql' }, '10 rows (limited by Top N: 10)'],
        [3, complete, { topN: 10, language: 'sql' }, '3 rows (Top N: 10)'],
        [100, fetchPage('<fetch>', 'cookie'), { topN: 10, language: 'xml' }, '100 rows (more available; Top N applies only to SQL)'],
    ])('%i rows, paging: %j, Top N: %j reads "%s"', (rows, paging, sent, expected) => {
        expect(rowCountText(rows, paging, sent)).toBe(expected);
    });

    const answer = { success: true, columns: [], records: Array.from({ length: 10 }, (_, i) => ({ name: `${i}` })), count: 10, moreRecords: false, pagingCookie: null, pageNumber: 1, isAggregate: false, executionTimeMs: 1 };
    let panel: any;
    let daemon: any;

    async function run(message: Record<string, unknown>): Promise<any> {
        host.postMessage.mockClear();
        await panel.handleMessage(message);
        return host.postMessage.mock.calls.map(call => call[0]).find(posted => posted.command === 'queryResult');
    }

    beforeEach(() => {
        daemon = {
            onDidReconnect: () => ({ dispose: vi.fn() }), authList: vi.fn().mockResolvedValue({ profiles: [] }),
            querySql: vi.fn().mockResolvedValue(answer), queryFetch: vi.fn().mockResolvedValue({ ...answer, moreRecords: true, pagingCookie: 'cookie' }),
            queryExport: vi.fn().mockResolvedValue({ content: '', format: 'tsv', rowCount: 10, moreRecords: false }),
        };
        panel = QueryPanel.show('test:' as unknown as vscode.Uri, daemon as DaemonClient, undefined, 'https://a.example.test', 'A',
            { profileName: 'p', profileIdentity: 'id' });
    });
    afterEach(() => { panel?.dispose(); host.info.mockReset(); });

    it('names the Top N that the query was sent with, also after Refresh and in the export message', async () => {
        const sentTopN = { topN: 10, language: 'sql' };
        expect(await run({ command: 'executeQuery', sql: 'SELECT TOP 10 name FROM account', language: 'sql', topN: 10 })).toMatchObject({ sentTopN });

        // This one fails, so Refresh runs the first query again.
        daemon.querySql.mockRejectedValueOnce(new Error('refused'));
        await run({ command: 'executeQuery', sql: 'SELECT nope FROM account', language: 'sql', topN: null });
        expect(await run({ command: 'refresh' })).toMatchObject({ sentTopN });

        await panel.exportResults('clipboard');
        expect(host.info).toHaveBeenCalledWith('Copied 10 rows from A to clipboard. Limited by Top N: 10.');
    });

    it('says nothing when Top N was off', async () => {
        await run({ command: 'executeQuery', sql: 'SELECT TOP 10 name FROM account', language: 'sql', topN: 10 });
        expect(await run({ command: 'executeQuery', sql: 'SELECT name FROM account', language: 'sql', topN: null })).not.toHaveProperty('sentTopN');

        await panel.exportResults('clipboard');
        expect(host.info).toHaveBeenCalledWith('Copied 10 rows from A to clipboard');
    });

    it('keeps the Top N of a query that is retried after a new sign-in', async () => {
        const expired = Object.assign(new Error('Session expired'), { data: { code: 'Auth.Expired' } });
        let retry: (() => Promise<void>) | undefined;
        host.authError.mockImplementationOnce(async (_daemon: unknown, _error: unknown, _isRetry: boolean, again: () => Promise<void>) => { retry = again; return true; });
        daemon.querySql.mockRejectedValueOnce(expired);
        await run({ command: 'executeQuery', sql: 'SELECT TOP 10 name FROM account', language: 'sql', topN: 10 });

        // Another query runs while the question to sign in again is open.
        await run({ command: 'executeQuery', sql: 'SELECT TOP 3 name FROM contact', language: 'sql', topN: 3 });
        host.postMessage.mockClear();
        await retry!();

        expect(host.postMessage).toHaveBeenCalledWith(expect.objectContaining({ command: 'queryResult', sentTopN: { topN: 10, language: 'sql' } }));
    });

    it('reads the next page of a grouped query without a paging cookie', async () => {
        await run({ command: 'executeQuery', sql: '<fetch aggregate="true" />', language: 'xml', topN: null });
        await run({ command: 'loadMore', pagingCookie: null, page: 2 });

        expect(daemon.queryFetch).toHaveBeenLastCalledWith(expect.objectContaining({ page: 2, pagingCookie: undefined }), expect.anything());
        expect(host.postMessage).toHaveBeenCalledWith(expect.objectContaining({ command: 'appendResults' }));
    });

    it('keeps the loaded rows when the next page would pass the limit of the panel', async () => {
        const page = { ...answer, records: Array.from({ length: 5000 }, () => ({ name: 'a' })), moreRecords: true, pagingCookie: 'cookie' };
        daemon.queryFetch.mockResolvedValue(page);
        await run({ command: 'executeQuery', sql: '<fetch count="5000" />', language: 'xml', topN: null });
        await run({ command: 'loadMore', pagingCookie: 'cookie', page: 2 });

        expect(host.postMessage).toHaveBeenLastCalledWith({ command: 'loadMoreCancelled', atLimit: true, message: expect.stringContaining('at most 5,000 rows') });
        await panel.exportResults('clipboard');
        expect(daemon.queryExport).toHaveBeenCalledOnce();
    });

    it('asks for every FetchXML page with the size of the first', async () => {
        const fetchXml = '<fetch><entity name="account" /></fetch>';
        await run({ command: 'executeQuery', sql: fetchXml, language: 'xml', topN: null });
        await run({ command: 'loadMore', pagingCookie: 'cookie', page: 2 });

        expect(daemon.queryFetch).toHaveBeenNthCalledWith(1, expect.objectContaining({ fetchXml, top: 100 }), expect.anything());
        expect(daemon.queryFetch).toHaveBeenNthCalledWith(2, expect.objectContaining({ fetchXml, top: 100, page: 2, pagingCookie: 'cookie' }), expect.anything());
    });
});

describe('Load More', () => {
    it.each([
        [fetchPage('<fetch>', 'cookie'), true],
        [{ ...fetchPage('<fetch>', 'cookie'), moreRecords: false }, false],
        [{ moreRecords: true, queryMode: 'tds' }, false],
        [fetchPage(grouped + '<order alias="n" /></entity></fetch>'), true],
        [fetchPage(grouped + '</entity></fetch>'), false],
        [fetchPage(grouped + '<!-- <order alias="n" /> --></entity></fetch>'), false],
        [fetchPage('<fetch distinct="true"><entity name="account"><attribute name="orderid" /></entity></fetch>'), false],
    ])('for %j is offered: %s', (data, offered) => {
        expect(hasNextPage(data)).toBe(offered);
    });
});

// VS Code runs webviews in a sandbox where these return at once without showing anything.
it('no webview script uses prompt, confirm or alert', () => {
    const root = join(__dirname, '../../panels/webview');
    const used = readdirSync(root, { recursive: true, encoding: 'utf8' })
        .filter(file => file.endsWith('.ts'))
        .filter(file => /(?<![\w.'])(?:window\.)?(?:prompt|confirm|alert)\(/.test(readFileSync(join(root, file), 'utf8').replace(/\/\/.*$/gm, '')));

    expect(used).toEqual([]);
});
