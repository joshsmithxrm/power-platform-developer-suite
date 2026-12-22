import { afterEach, describe, expect, it, vi } from 'vitest';
import * as vscode from 'vscode';
import { ResponseError } from 'vscode-jsonrpc/node';

import type { DaemonClient } from '../../daemonClient.js';
import { QueryPanel } from '../../panels/QueryPanel.js';
import type { QueryResultResponse } from '../../types.js';

const host = vi.hoisted(() => ({ panels: [] as any[], warning: vi.fn(), error: vi.fn(), quickPick: vi.fn() }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1, Beside: 2 },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/'), parse: (value: string) => ({ scheme: new URL(value).protocol.replace(':', '') }) },
    window: {
        showWarningMessage: host.warning, showErrorMessage: host.error, showQuickPick: host.quickPick, showTextDocument: vi.fn(),
        createWebviewPanel: vi.fn(() => {
            const panel = { reveal: vi.fn(), dispose: vi.fn(), onDidDispose: vi.fn(() => ({ dispose: vi.fn() })),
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

function response(overrides: Partial<QueryResultResponse> = {}): QueryResultResponse {
    return {
        success: true, entityName: 'account', columns: [], records: [{ name: 'Contoso' }], count: 1, totalCount: null,
        moreRecords: false, pagingCookie: null, pageNumber: 1, isAggregate: false, executedFetchXml: null, executionTimeMs: 1,
        ...overrides,
    };
}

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
    // initEnvironment is not run in these tests; a non-captured panel shows the active profile's name.
    if (!captured) panel.profileName = 'p';
    panels.push(panel);
    const webview = host.panels.at(-1).webview;
    return { panel, daemon, posted: () => webview.postMessage.mock.calls.map((call: any[]) => call[0]) };
}

afterEach(() => {
    for (const panel of panels.splice(0)) panel.dispose();
    host.panels.length = 0;
    // mockReset, not clearAllMocks: answers from one test must not leak into the next.
    host.warning.mockReset();
    host.error.mockReset();
    host.quickPick.mockReset();
    vi.clearAllMocks();
});

describe('Data Explorer: running a query', () => {
    it('shows why a statement that writes is refused, asks nothing and sends it once', async () => {
        const { panel, daemon, posted } = setupPanel();
        const refusal = 'SQL is read-only. Only one SELECT statement can run.';
        daemon.querySql.mockRejectedValue(new ResponseError(-32000, refusal, { code: 'Query.TdsIncompatible', message: refusal }));
        await panel.handleMessage({ command: 'executeQuery', sql: 'DELETE FROM account WHERE name = 1', language: 'sql' });
        expect(posted().at(-1)).toMatchObject({ command: 'queryError', error: refusal });
        expect(host.warning).not.toHaveBeenCalled();
        expect(daemon.querySql).toHaveBeenCalledTimes(1);
    });

    it('says only that it is cancelling when the daemon has already answered', async () => {
        const { panel, daemon, posted } = setupPanel(false);
        let answer!: (choice: string | undefined) => void;
        daemon.querySql.mockRejectedValue(new Error('token expired'));
        host.error.mockImplementation(() => new Promise(resolve => { answer = resolve; }));
        const running = panel.handleMessage({ command: 'executeQuery', sql: 'SELECT name FROM account', language: 'sql' });
        await vi.waitFor(() => expect(host.error).toHaveBeenCalledTimes(1));
        await panel.handleMessage({ command: 'cancelQuery' });
        expect(posted().at(-1)).toEqual({ command: 'queryCancelling', message: 'Cancelling…' });
        answer(undefined);
        await running;
    });


    it('re-authentication invalidates the panel profile B, not the active profile A', async () => {
        const { panel, daemon } = setupPanel(false);
        panel.profileName = 'B';
        daemon.authWho.mockResolvedValue({ name: 'A', index: 1, profileIdentity: 'id-a' });
        daemon.querySql.mockRejectedValueOnce(new Error('token expired')).mockResolvedValueOnce(response());
        host.error.mockResolvedValue('Re-authenticate');
        await panel.handleMessage({ command: 'executeQuery', sql: 'SELECT name FROM account', language: 'sql' });
        expect(daemon.profilesInvalidate.mock.calls).toEqual([['B']]);
        expect(daemon.querySql.mock.calls.map((call: any[]) => call[0].profileName)).toEqual(['B', 'B']);
    });

    it('SQL has no result pages, so load more sends nothing and says why', async () => {
        const { panel, daemon, posted } = setupPanel();
        await panel.handleMessage({ command: 'executeQuery', sql: 'SELECT name FROM account', language: 'sql' });
        await panel.handleMessage({ command: 'loadMore', pagingCookie: 'cookie', page: 2 });
        expect(daemon.querySql).toHaveBeenCalledTimes(1);
        expect(posted().at(-1)).toMatchObject({ command: 'queryError', error: expect.stringContaining('Load More is not available') });
    });

    it('says at once that the cancel was sent, then says the query was cancelled', async () => {
        const { panel, daemon, posted } = setupPanel();
        let reject!: (error: unknown) => void;
        daemon.querySql.mockImplementation(() => new Promise((_resolve, fail) => { reject = fail; }));
        const running = panel.handleMessage({ command: 'executeQuery', sql: 'SELECT name FROM account', language: 'sql' });
        await vi.waitFor(() => expect(daemon.querySql).toHaveBeenCalledTimes(1));
        await panel.handleMessage({ command: 'cancelQuery' });
        expect(posted().at(-1)).toEqual({ command: 'queryCancelling', message: 'Cancelling… waiting for the daemon to answer the cancelled request.' });
        // A second cancel while the daemon has not answered posts nothing more.
        await panel.handleMessage({ command: 'cancelQuery' });
        expect(posted().filter(message => message.command === 'queryCancelling')).toHaveLength(1);
        reject(new ResponseError(-32800, 'The request was cancelled.'));
        await running;
        expect(posted().at(-1)).toEqual({ command: 'queryCancelled' });
    });

    it('posts no cancelling state when nothing is running', async () => {
        const { panel, posted } = setupPanel();
        await panel.handleMessage({ command: 'executeQuery', sql: 'SELECT name FROM account', language: 'sql' });
        const before = posted().length;
        await panel.handleMessage({ command: 'cancelQuery' });
        expect(posted().slice(before)).toEqual([]);
    });
});
