import * as vscode from 'vscode';
import { type CancellationToken, CancellationTokenSource, ResponseError } from 'vscode-jsonrpc/node';

import type { DaemonClient } from '../daemonClient.js';
import { profileSelector, selectorLabel } from '../utils/profileSelector.js';
import type { DiagnosticItem, QueryResultResponse } from '../types.js';
import { showQueryHistory } from '../commands/queryHistoryCommand.js';
import { handleAuthError, isAuthError } from '../utils/errorUtils.js';
import { showErrorWithReport } from '../utils/errorNotify.js';
import { queryDefaultTop } from '../utils/config.js';
import { CANCEL_PENDING, CANCEL_PENDING_LOCAL } from '../utils/cancelText.js';

import { getNonce } from './webviewUtils.js';
import { WebviewPanelBase } from './WebviewPanelBase.js';
import { getEnvironmentPickerHtml } from './environmentPicker.js';
import type { QueryPanelWebviewToHost, QueryPanelHostToWebview } from './webview/shared/message-types.js';
import { assertNever } from './webview/shared/assert-never.js';
import { topNNote, type SentTopN } from './webview/shared/result-status.js';

/**
 * The profile a panel is opened for: from a notebook, with the opaque identity it pinned; from a
 * tree node, by the name or index the daemon resolves (`profileSelector`), without an identity.
 */
interface CapturedQueryProfile {
    profileName: string;
    profileIdentity?: string;
}

/** The one form for a profile: a notebook gives the identity beside the name, the tree inside it. */
function boundSelector(profile: CapturedQueryProfile): string {
    return profile.profileIdentity ? `${selectorLabel(profile.profileName)}#${profile.profileIdentity}` : profile.profileName;
}

/** Environment and profile of one execution, frozen when it starts. */
interface CapturedQueryTarget {
    readonly environmentName?: string;
    readonly environmentUrl?: string;
    readonly profileName?: string;
    readonly profileIdentity?: string;
    /** True when the panel itself carries a notebook-captured profile identity. */
    readonly capturedProfile: boolean;
}

/**
 * Who an execution's answer belongs to when it arrives: still the panel's current execution, or
 * not (`gone`: a newer execution replaced it or the panel was closed; `switched`: the panel's environment
 * or profile changed while it ran). Only a current answer updates panel state or posts its result.
 */
type AnswerOwner = 'current' | 'gone' | 'switched';

const SWITCHED_NOT_SHOWN = 'Not shown: the panel\'s environment or profile changed while this query was running. Run it again for the current environment.';
const SWITCHED_PAGE_NOT_SHOWN = 'Not shown: the panel\'s environment or profile changed while the next page was loading. Run the query again for the current environment.';
const NO_PAGE_FOR_TARGET = 'Load More is not available: there is no result for the panel\'s current environment and profile. Run the query again.';
/** Said with an export: whether the row limit cut it short, and the menu's Top N that the query was sent with. */
const partial = (result: { rowCount: number; moreRecords?: boolean }, sent: SentTopN | undefined): string => {
    const note = sent?.language === 'xml' ? '' : topNNote(sent, result.rowCount);
    const notes = [
        result.moreRecords ? `The query has more rows; an export holds at most ${result.rowCount}.` : '',
        note ? `${note[0].toUpperCase()}${note.slice(1)}.` : '',
    ].filter(Boolean);
    return notes.length > 0 ? `. ${notes.join(' ')}` : '';
};
const MAX_CLIENT_RECORDS = 5_000;
const LOAD_MORE_LIMIT = `The panel shows at most ${MAX_CLIENT_RECORDS.toLocaleString('en-US')} rows. The rows already loaded are kept. Export reads up to 100,000 rows.`;
const LOAD_MORE_CANCELLED = 'Load More cancelled. The rows already loaded are kept.';

export class QueryPanel extends WebviewPanelBase<QueryPanelWebviewToHost, QueryPanelHostToWebview> {
    private static instances: QueryPanel[] = [];
    private static nextId = 1;
    private readonly panelId: number;

    private static readonly MAX_PANELS = 10;

    /**
     * Returns the number of open QueryPanel instances.
     * Used by diagnostic commands for panel state inspection.
     */
    static get instanceCount(): number {
        return QueryPanel.instances.length;
    }

    static show(extensionUri: vscode.Uri, daemon: DaemonClient, initialSql?: string, envUrl?: string, envDisplayName?: string, profile?: CapturedQueryProfile): QueryPanel | undefined {
        if (QueryPanel.instances.length >= QueryPanel.MAX_PANELS) {
            const open = QueryPanel.showOpenPanel(QueryPanel.instances, envUrl, envDisplayName, profile && boundSelector(profile));
            if (open && initialSql) {
                open.postMessage({ command: 'loadQuery', sql: initialSql });
            }
            return open;
        }
        const panel = new QueryPanel(extensionUri, daemon, initialSql, envUrl, envDisplayName, profile);
        return panel;
    }

    private queryCts: CancellationTokenSource | undefined;
    /**
     * The execution that has not ended yet, and whether its request is still with the daemon (false once
     * answered, for example while a sign-in prompt is open).
     */
    private activeExecution: { readonly token: CancellationToken; awaitingDaemon: boolean } | undefined;
    private allRecords: Record<string, unknown>[] = [];
    private lastResult: QueryResultResponse | undefined;
    private lastSql: string | undefined;
    /** Language of the last query; only FetchXML has result pages. */
    private lastLanguage = 'sql';
    /** The menu's Top N that the last result was sent with. The query text already has it applied. */
    private lastTopN: SentTopN | undefined;
    /** Rows per page of the last result; every page must ask for the same number. */
    private lastPageSize: number | undefined;
    /**
     * Where the last result came from: the environment name, and a check that is false once the
     * panel's environment or profile changed. Load More and Export act only while it holds (#2025).
     */
    private lastResultTarget: { readonly name: string; readonly current: () => boolean } | undefined;
    /** The Load More page request the daemon has not answered yet; Cancel cancels it (#2025). */
    private pageCts: CancellationTokenSource | undefined;
    protected readonly panelLabel = 'Data Explorer';
    private readonly initialSql: string | undefined;
    private profileIdentity: string | undefined;

    protected override get profileSelector(): string | undefined {
        return this.profileName && boundSelector({ profileName: this.profileName, profileIdentity: this.profileIdentity });
    }

    private get queryTarget(): { environmentUrl?: string; profileName?: string; profileIdentity?: string } {
        return { environmentUrl: this.environmentUrl, profileName: this.profileName, profileIdentity: this.profileIdentity };
    }

    private constructor(
        private readonly extensionUri: vscode.Uri,
        private readonly daemon: DaemonClient,
        initialSql?: string,
        initialEnvUrl?: string,
        initialEnvDisplayName?: string,
        initialProfile?: CapturedQueryProfile,
    ) {
        super();
        this.presetProfile(initialProfile?.profileName);
        this.profileIdentity = initialProfile?.profileIdentity;

        // Pre-set environment if provided (from tree context menu)
        if (initialEnvUrl) {
            this.environmentUrl = initialEnvUrl;
            this.environmentDisplayName = initialEnvDisplayName ?? initialEnvUrl;
        }

        this.panelId = QueryPanel.nextId++;
        QueryPanel.instances.push(this);
        this.initialSql = initialSql;

        const panel = vscode.window.createWebviewPanel(
            'ppds.dataExplorer',
            'Data Explorer #' + this.panelId,
            vscode.ViewColumn.One,
            {
                enableScripts: true,
                enableFindWidget: true,
                retainContextWhenHidden: true,
                localResourceRoots: [
                    vscode.Uri.joinPath(extensionUri, 'node_modules'),
                    vscode.Uri.joinPath(extensionUri, 'dist'),
                ],
            }
        );

        panel.webview.html = this.getHtmlContent(panel.webview);
        this.initPanel(panel);
        this.subscribeToDaemonReconnect(this.daemon);
    }

    protected async handleMessage(message: QueryPanelWebviewToHost): Promise<void> {
        switch (message.command) {
            case 'executeQuery':
                await this.executeQuery(message.sql, false, message.language,
                    message.topN ? { topN: message.topN, language: message.language ?? 'sql' } : undefined);
                break;
            case 'loadMore':
                await this.loadMore(message.pagingCookie, message.page);
                break;
            case 'exportResults':
                await this.exportResults(message.format);
                break;
            case 'saveQuery':
                await this.saveQuery(message.sql, message.language);
                break;
            case 'loadQueryFromFile':
                await this.loadQueryFromFile();
                break;
            case 'openInNotebook':
                await vscode.commands.executeCommand('ppds.openQueryInNotebook', message.sql, this.environmentDisplayName, this.environmentUrl);
                break;
            case 'showHistory': {
                const sql = await showQueryHistory(this.daemon);
                if (sql) {
                    this.postMessage({ command: 'loadQuery', sql });
                }
                break;
            }
            case 'copyToClipboard':
                await vscode.env.clipboard.writeText(message.text);
                break;
            case 'openRecordUrl': {
                const parsed = vscode.Uri.parse(message.url);
                if (parsed.scheme === 'https' || parsed.scheme === 'http') {
                    await vscode.env.openExternal(parsed);
                }
                break;
            }
            case 'requestClipboard': {
                const clipText = await vscode.env.clipboard.readText();
                this.postMessage({ command: 'clipboardContent', text: clipText });
                break;
            }
            case 'requestTopN': {
                const input = await vscode.window.showInputBox({
                    title: 'Top N',
                    prompt: 'Rows that SQL queries return. FetchXML queries ignore it. Leave empty to switch Top N off.',
                    value: message.current?.toString() ?? '',
                    validateInput: value => /^\s*(?:0*[1-9]\d{0,8}\s*)?$/.test(value) ? undefined : 'Enter a whole number of 1 or more.',
                });
                if (input === undefined) break;
                this.postMessage({ command: 'topNEntered', topN: input.trim() === '' ? null : Number(input) });
                break;
            }
            case 'requestCompletions': {
                const requestId = message.requestId;
                if (!this.hasTarget) { // The daemon would read the tables and columns of the active profile's environment.
                    this.postMessage({ command: 'completionResult', requestId, items: [] });
                    break;
                }
                try {
                    const result = await this.daemon.queryComplete({
                        sql: message.sql,
                        cursorOffset: message.cursorOffset,
                        language: message.language,
                        ...this.queryTarget,
                    });
                    this.postMessage({ command: 'completionResult', requestId, items: result.items });
                } catch (err) {
                    // eslint-disable-next-line no-console -- non-critical: IntelliSense unavailable
                    console.warn(`[PPDS] IntelliSense error: ${err instanceof Error ? err.message : String(err)}`);
                    this.postMessage({ command: 'completionResult', requestId, items: [] });
                }
                break;
            }
            case 'requestValidation': {
                const requestId = message.requestId;
                try {
                    const result = await this.daemon.queryValidate({
                        sql: message.sql,
                        language: message.language,
                    });
                    this.postMessage({ command: 'validationResult', requestId, diagnostics: result.diagnostics });
                } catch {
                    this.postMessage({ command: 'validationResult', requestId, diagnostics: [] });
                }
                break;
            }
            case 'ready':
                if (this.initialSql) {
                    this.postMessage({ command: 'loadQuery', sql: this.initialSql });
                }
                // Initialize environment from active profile
                void this.initialize(() => this.initEnvironment());
                break;
            case 'webviewError':
                this.logWebviewError(message.error, message.stack);
                break;
            case 'cancelQuery':
                this.cancelQuery();
                break;
            case 'clearResults':
                this.clearResults();
                break;
            case 'convertQuery': {
                const { sql, toLanguage } = message;
                if (toLanguage === 'xml') {
                    void vscode.window.showWarningMessage('SQL cannot be converted to FetchXML. To write FetchXML, clear the editor first.');
                    break;
                }
                try {
                    // FetchXML → SQL: use client-side transpiler
                    const { FetchXmlToSqlTranspiler } = await import('../utils/fetchXmlToSql.js');
                    const transpiler = new FetchXmlToSqlTranspiler();
                    const result = transpiler.transpile(sql);
                    if (!result.success) {
                        throw new Error(result.error || 'Transpilation failed');
                    }
                    this.postMessage({
                        command: 'queryConverted',
                        content: result.sql,
                        language: toLanguage,
                    });
                    if (result.warnings.length > 0) {
                        void vscode.window.showWarningMessage(`Converted with warnings: ${result.warnings.map(w => w.message).join(' ')}`);
                    }
                } catch (error) {
                    const msg = error instanceof Error ? error.message : String(error);
                    vscode.window.showWarningMessage(`Conversion failed: ${msg}`);
                    this.postMessage({
                        command: 'conversionFailed',
                        error: msg,
                        language: toLanguage,
                    });
                }
                break;
            }
            case 'refresh':
                if (this.lastSql) {
                    await this.executeQuery(this.lastSql, false, this.lastLanguage, this.lastTopN);
                }
                break;
            case 'requestEnvironmentList': {
                const env = await this.pickContext(this.daemon);
                if (env) {
                    const before = this.captureTarget();
                    this.presetProfile(env.profileName);
                    this.profileIdentity = undefined;
                    this.environmentUrl = env.url;
                    this.environmentDisplayName = env.displayName;
                    this.environmentType = env.type;
                    this.environmentColor = null;
                    // Queries go to the new target from here on, so it is named before the daemon answers (#2123).
                    this.showQueryTarget();
                    // An answer for the previous target must not land on the new one (#1662), and
                    // Load More and Export must not replay the previous result on it (#2025).
                    if (!QueryPanel.sameTarget(before, this.captureTarget())) {
                        this.invalidateRequests();
                        this.clearLastResult();
                        this.postMessage({ command: 'resultsCleared', message: `The environment or profile changed. Run a query to see results for ${env.displayName}.` });
                    }
                    // Any later pick, also of the same target, makes this one stale: its config answer must
                    // not set the colour or type, nor update the toolbar (#2076). The scope orders picks
                    // only; queries and results of an unchanged target stay current.
                    const pickCurrent = this.beginRequest('environmentPick');
                    let config: Awaited<ReturnType<DaemonClient['envConfigGet']>> | undefined;
                    try {
                        config = await this.daemon.envConfigGet(env.url);
                    } catch (err) {
                        // eslint-disable-next-line no-console -- non-critical: color accent unavailable
                        console.warn(`[PPDS] Failed to fetch environment color: ${err instanceof Error ? err.message : String(err)}`);
                    }
                    if (!pickCurrent()) break;
                    this.environmentColor = config?.resolvedColor ?? null;
                    if (!this.environmentType && config?.resolvedType) {
                        this.environmentType = config.resolvedType;
                    }
                    this.showQueryTarget();
                }
                break;
            }
            default:
                assertNever(message);
        }
    }

    override dispose(): void {
        // Guard: super.dispose() checks _disposed, but we must also guard
        // the instances splice to prevent re-entrant onDidDispose removing
        // the wrong panel (splice(-1, 1) removes last element).
        const idx = QueryPanel.instances.indexOf(this);
        if (idx >= 0) QueryPanel.instances.splice(idx, 1);
        this.queryCts?.cancel();
        this.queryCts?.dispose();
        this.pageCts?.cancel();
        this.lastSql = undefined;
        this.lastResult = undefined;
        this.allRecords = [];
        // super.dispose() has its own _disposed guard to prevent re-entrancy
        super.dispose();
    }

    /** Forgets the last statement and its result, so Refresh, Load More and Export have nothing to replay. */
    private clearLastResult(): void {
        this.lastSql = undefined;
        this.lastLanguage = 'sql';
        this.lastTopN = undefined;
        this.lastResult = undefined;
        this.lastResultTarget = undefined;
        this.allRecords = [];
    }

    /**
     * Clear was clicked. A Load More page belongs to the cleared result, so it is cancelled and not shown when it
     * still arrives. A query that is running keeps running: its answer is a new result.
     */
    private clearResults(): void {
        this.clearLastResult();
        const page = this.pageCts;
        if (!page) return;
        this.pageCts = undefined;
        page.cancel();
        // While a new query runs, the webview shows that one.
        if (!this.activeExecution) this.postMessage({ command: 'queryCancelled', message: 'Run a query to see results' });
    }

    // QueryPanel uses its own initEnvironment() flow — these hooks are unused
    protected override async onInitialized(): Promise<void> { /* no-op */ }
    protected override async onEnvironmentChanged(): Promise<void> { /* no-op */ }

    private async loadInitialColor(url: string, current: () => boolean): Promise<void> {
        try {
            const config = await this.daemon.envConfigGet(url);
            if (!current()) return;
            this.environmentColor = config.resolvedColor ?? null;
            if (!this.environmentType && config.resolvedType) {
                this.environmentType = config.resolvedType;
            }
        } catch (err) {
            if (!current()) return;
            // eslint-disable-next-line no-console -- non-critical: color accent unavailable
            console.warn(`[PPDS] Failed to fetch environment color: ${err instanceof Error ? err.message : String(err)}`);
            this.environmentColor = null;
        }
    }

    private async initEnvironment(): Promise<void> {
        // A later pick owns the panel, including when it targets the same URL.
        const current = this.beginRequest('environmentPick');
        try {
            if (!this.profileIdentity && !this.isProfilePreset) {
                const list = await this.daemon.authList();
                if (!current()) return;
                const active = list.profiles.find(p => p.isActive);
                this.profileName = active ? profileSelector(active) : list.activeProfile ?? undefined;
                if (!this.environmentUrl && active?.environment) {
                    this.environmentUrl = active.environment.url;
                    this.environmentDisplayName = active.environment.displayName;
                }
            }
            if (!this.isProfilePreset) this.environmentType = null;
        } catch (err) {
            if (!current()) return;
            // eslint-disable-next-line no-console -- expected when no profile is active
            console.debug(`[PPDS] initEnvironment: ${err instanceof Error ? err.message : String(err)}`);
        }
        if (this.environmentUrl) {
            await this.loadInitialColor(this.environmentUrl, current);
            if (!current()) return;
        }
        this.showQueryTarget();
    }

    /** Names the panel's profile and environment in its title and toolbar. */
    private showQueryTarget(): void {
        this.postMessage({ command: 'updateEnvironment', name: this.environmentDisplayName ?? 'No environment', url: this.environmentUrl ?? null, profileName: selectorLabel(this.profileName), envType: this.environmentType, envColor: this.environmentColor });
        this.updatePanelTitle(this.panelId, QueryPanel.instances.length > 1);
    }

    /**
     * Sends the cancel to the daemon and says at once that it was sent. The final text comes with
     * the daemon's answer to the cancelled request; nothing here states an outcome.
     */
    private cancelQuery(): void {
        const active = this.activeExecution;
        // With no execution running, the Cancel control belongs to a Load More page request (#2025).
        const page = this.pageCts;
        if (!active && page) {
            if (page.token.isCancellationRequested) return;
            page.cancel();
            this.postMessage({ command: 'queryCancelling', message: CANCEL_PENDING });
            return;
        }
        const cts = this.queryCts;
        if (!cts || cts.token.isCancellationRequested) return;
        cts.cancel();
        if (active?.token === cts.token) {
            const message = active.awaitingDaemon ? CANCEL_PENDING : CANCEL_PENDING_LOCAL;
            this.postMessage({ command: 'queryCancelling', message });
        }
    }

    /** Target of one execution, captured once when it starts. */
    private captureTarget(): CapturedQueryTarget {
        return Object.freeze({
            environmentUrl: this.environmentUrl, profileName: this.profileName, profileIdentity: this.profileIdentity,
            environmentName: this.environmentDisplayName,
            capturedProfile: this.profileIdentity !== undefined,
        });
    }

    private static sameTarget(a: CapturedQueryTarget, b: CapturedQueryTarget): boolean {
        return a.environmentUrl === b.environmentUrl && a.profileName === b.profileName && a.profileIdentity === b.profileIdentity;
    }

    /** Executes one query on the panel's target. `isRetry` is set for the one attempt after a new sign-in. */
    private async executeQuery(sql: string, isRetry = false, language?: string, sentTopN?: SentTopN): Promise<void> {
        // Cancel any in-flight query and create a fresh token
        this.queryCts?.cancel();
        this.queryCts?.dispose();
        this.queryCts = new CancellationTokenSource();
        const token = this.queryCts.token;
        const target = this.captureTarget();
        const request = { environmentUrl: target.environmentUrl, profileName: target.profileName, profileIdentity: target.profileIdentity };
        this.activeExecution = { token, awaitingDaemon: true };
        const sameTarget = this.captureEnvironment();
        const owner = (): AnswerOwner => {
            if (this.abortSignal.aborted || this.queryCts?.token !== token) return 'gone';
            return sameTarget() ? 'current' : 'switched';
        };

        try {
            this.postMessage({ command: 'executionStarted' });
            const defaultTop = queryDefaultTop();

            const result = language === 'xml'
                ? await this.daemon.queryFetch({ fetchXml: sql, top: defaultTop, ...request }, token)
                : await this.daemon.querySql({ sql, top: defaultTop, ...request }, token);
            // A late answer never posts its result or updates panel state (#1662).
            const answeredFor = owner();
            if (answeredFor !== 'current') {
                if (answeredFor === 'switched') this.postMessage({ command: 'queryError', error: SWITCHED_NOT_SHOWN });
                return;
            }
            this.lastSql = sql;
            this.lastLanguage = language ?? 'sql';
            this.lastTopN = sentTopN;
            this.lastPageSize = defaultTop;
            this.lastResult = result;
            this.lastResultTarget = { name: target.environmentName || target.environmentUrl || 'the active environment', current: sameTarget };
            this.allRecords = [...result.records];
            this.postMessage({ command: 'queryResult', data: result, ...(sentTopN ? { sentTopN } : {}) });
        } catch (error) {
            // The daemon has answered: a cancel from here on has no request of this execution to wait for.
            if (this.activeExecution?.token === token) this.activeExecution.awaitingDaemon = false;
            const answeredFor = owner();
            // A newer execution owns the webview state now, or there is no webview.
            if (answeredFor === 'gone') return;
            if (token.isCancellationRequested) {
                this.postMessage({ command: 'queryCancelled' });
                return;
            }
            if (answeredFor === 'switched') {
                // The webview still shows this execution, now under another target: end it without the answer's data or a retry.
                this.postMessage({ command: 'queryError', error: SWITCHED_NOT_SHOWN });
                return;
            }

            const msg = error instanceof Error ? error.message : String(error);
            if (target.capturedProfile && isAuthError(error)) {
                this.postMessage({ command: 'queryError', error: `${msg}\nAuthentication failed for the captured notebook profile on ${target.environmentUrl}. Confirm the intended profile in PPDS Profiles, re-authenticate it, then run the query again.` });
                return;
            }

            if (await handleAuthError(this.daemon, error, isRetry, () => this.executeQuery(sql, true, language, sentTopN), target.profileName)) {
                return;
            }

            const errorData = error instanceof ResponseError
                ? error.data as { diagnostics?: DiagnosticItem[] } | undefined
                : undefined;
            const diagnostics = Array.isArray(errorData?.diagnostics) ? errorData.diagnostics : undefined;
            this.postMessage({ command: 'queryError', error: msg, diagnostics });
        } finally {
            if (this.activeExecution?.token === token) this.activeExecution = undefined;
        }
    }

    private async loadMore(pagingCookie: string | null, page: number): Promise<void> {
        if (!this.lastResult || !this.lastSql || this.lastLanguage !== 'xml') {
            // SQL has no result pages; nothing to page for this target, for example after an environment or profile switch (#2025).
            this.postMessage({ command: 'queryError', error: NO_PAGE_FOR_TARGET });
            return;
        }
        // The result came from another target: its query and paging cookie are not sent to this one (#2025).
        if (!this.lastResultTarget?.current()) {
            this.postMessage({ command: 'queryError', error: NO_PAGE_FOR_TARGET });
            return;
        }
        // A page is part of the last execution: a newer execution or a target change makes it late (#1662).
        const execution = this.queryCts?.token;
        const sameTarget = this.captureEnvironment();
        // Cancel stops this page request (#2025).
        this.pageCts?.cancel();
        const pageCts = new CancellationTokenSource();
        this.pageCts = pageCts;
        const pageToken = pageCts.token;
        /** True when the page may still be shown; otherwise ends the webview's wait as needed and returns false. */
        const stillWanted = (): boolean => {
            if (this.abortSignal.aborted || this.queryCts?.token !== execution || this.pageCts !== pageCts) return false;
            if (!sameTarget()) {
                this.postMessage({ command: 'queryError', error: SWITCHED_PAGE_NOT_SHOWN });
                return false;
            }
            if (pageToken.isCancellationRequested) {
                this.postMessage({ command: 'loadMoreCancelled', message: LOAD_MORE_CANCELLED });
                return false;
            }
            return true;
        };
        try {
            this.postMessage({ command: 'executionStarted' });

            const result = await this.daemon.queryFetch({
                fetchXml: this.lastSql,
                top: this.lastPageSize,
                page,
                pagingCookie: pagingCookie ?? undefined,
                ...this.queryTarget,
            }, pageToken);
            if (!stillWanted()) return;

            if (this.allRecords.length + result.records.length > MAX_CLIENT_RECORDS) {
                this.postMessage({ command: 'loadMoreCancelled', atLimit: true, message: LOAD_MORE_LIMIT });
                return;
            }

            this.lastResult = result;
            this.allRecords.push(...result.records);
            this.postMessage({ command: 'appendResults', data: result });
        } catch (error) {
            if (!stillWanted()) return;
            const msg = error instanceof Error ? error.message : String(error);
            this.postMessage({ command: 'queryError', error: msg });
        } finally {
            if (this.pageCts === pageCts) this.pageCts = undefined;
            pageCts.dispose();
        }
    }

    private async exportResults(preselectedFormat?: string): Promise<void> {
        // Export re-runs the last statement: only on the target the result on screen came from (#2025).
        const source = this.lastResultTarget;
        if (!this.lastResult || this.allRecords.length === 0 || !this.lastSql || !source?.current()) {
            vscode.window.showWarningMessage(`No results to export for ${this.environmentDisplayName || this.environmentUrl || 'the active environment'}. Run a query first.`);
            return;
        }

        // If clipboard was selected from dropdown, copy immediately
        if (preselectedFormat === 'clipboard') {
            try {
                const exportParams = this.buildExportParams('tsv', true);
                const sentTopN = this.lastTopN;
                const result = await this.daemon.queryExport(exportParams);
                await vscode.env.clipboard.writeText(result.content);
                vscode.window.showInformationMessage(`Copied ${result.rowCount} rows from ${source.name} to clipboard${partial(result, sentTopN)}`);
            } catch (error) {
                const msg = error instanceof Error ? error.message : String(error);
                void showErrorWithReport(`Export failed: ${msg}`);
            }
            return;
        }

        // Resolve format: use preselected from dropdown or show QuickPick
        let format: string;
        let isClipboard = false;
        if (preselectedFormat && ['csv', 'tsv', 'json'].includes(preselectedFormat)) {
            format = preselectedFormat;
        } else {
            const formatPick = await vscode.window.showQuickPick([
                { label: 'CSV', description: 'Comma-separated values', format: 'csv', isClipboard: false },
                { label: 'TSV', description: 'Tab-separated values', format: 'tsv', isClipboard: false },
                { label: 'JSON', description: 'JSON array', format: 'json', isClipboard: false },
                { label: 'Clipboard', description: 'Copy as TSV to clipboard', format: 'tsv', isClipboard: true },
            ], {
                title: `Export ${this.allRecords.length} rows from ${source.name}`,
                placeHolder: 'Select export format',
            });
            if (!formatPick) return;
            format = formatPick.format;
            isClipboard = formatPick.isClipboard;
        }

        // Headers toggle — skip for JSON (always keyed objects)
        let includeHeaders = true;
        if (format !== 'json') {
            const headersPick = await vscode.window.showQuickPick([
                { label: 'Include column headers', includeHeaders: true },
                { label: 'Data only (no headers)', includeHeaders: false },
            ], {
                title: 'Column Headers',
                placeHolder: 'Include headers in export?',
            });
            if (!headersPick) return;
            includeHeaders = headersPick.includeHeaders;
        }

        // The options were open: the target or the result may have changed meanwhile.
        if (this.lastResultTarget !== source || !source.current()) {
            vscode.window.showWarningMessage('Export not started: the panel\'s environment, profile or result changed while the export options were open. Choose Export again.');
            return;
        }

        try {
            const exportParams = this.buildExportParams(format, includeHeaders);
            const sentTopN = this.lastTopN;
            const result = await this.daemon.queryExport(exportParams);

            if (isClipboard) {
                await vscode.env.clipboard.writeText(result.content);
                vscode.window.showInformationMessage(`Copied ${result.rowCount} rows from ${source.name} to clipboard${partial(result, sentTopN)}`);
                return;
            }

            const fileExt = format === 'tsv' ? 'tsv' : format === 'json' ? 'json' : 'csv';
            const filterName = format === 'tsv' ? 'TSV Files' : format === 'json' ? 'JSON Files' : 'CSV Files';

            const uri = await vscode.window.showSaveDialog({
                defaultUri: vscode.Uri.file(`query_results.${fileExt}`),
                filters: { [filterName]: [fileExt] },
            });
            if (uri) {
                await vscode.workspace.fs.writeFile(uri, new TextEncoder().encode(result.content));
                vscode.window.showInformationMessage(`Exported ${result.rowCount} rows from ${source.name} to ${uri.fsPath}${partial(result, sentTopN)}`);
            }
        } catch (error) {
            const msg = error instanceof Error ? error.message : String(error);
            void showErrorWithReport(`Export failed: ${msg}`);
        }
    }

    private buildExportParams(format: string, includeHeaders: boolean): Parameters<typeof this.daemon.queryExport>[0] {
        const params: Parameters<typeof this.daemon.queryExport>[0] = {
            sql: this.lastSql!,
            format,
            includeHeaders,
            environmentUrl: this.environmentUrl,
            profileName: this.profileSelector, // The profile whose rows are shown (#2075).
        };
        if (this.lastLanguage === 'xml') {
            params.fetchXml = this.lastSql!;
            params.sql = '';
        }
        return params;
    }

    private async saveQuery(sql: string, language: string): Promise<void> {
        if (!sql.trim()) {
            vscode.window.showWarningMessage('No query to save.');
            return;
        }
        const ext = language === 'xml' ? 'xml' : 'sql';
        const filterName = language === 'xml' ? 'FetchXML Files' : 'SQL Files';
        const uri = await vscode.window.showSaveDialog({
            defaultUri: vscode.Uri.file(`query.${ext}`),
            filters: { [filterName]: [ext] },
        });
        if (uri) {
            await vscode.workspace.fs.writeFile(uri, new TextEncoder().encode(sql));
            vscode.window.showInformationMessage(`Query saved to ${uri.fsPath}`);
        }
    }

    private async loadQueryFromFile(): Promise<void> {
        const uris = await vscode.window.showOpenDialog({
            filters: { 'Query Files': ['sql', 'xml', 'fetchxml'] },
            canSelectMany: false,
        });
        if (uris && uris.length > 0) {
            const content = new TextDecoder().decode(await vscode.workspace.fs.readFile(uris[0]));
            this.postMessage({ command: 'loadQuery', sql: content });
        }
    }

    getHtmlContent(webview: vscode.Webview): string {
        const toolkitUri = webview.asWebviewUri(
            vscode.Uri.joinPath(this.extensionUri, 'node_modules', '@vscode', 'webview-ui-toolkit', 'dist', 'toolkit.min.js')
        ).toString();
        const monacoUri = webview.asWebviewUri(
            vscode.Uri.joinPath(this.extensionUri, 'dist', 'monaco-editor.js')
        ).toString();
        const monacoCssUri = webview.asWebviewUri(
            vscode.Uri.joinPath(this.extensionUri, 'dist', 'monaco-editor.css')
        ).toString();
        const workerUri = webview.asWebviewUri(
            vscode.Uri.joinPath(this.extensionUri, 'dist', 'editor.worker.js')
        ).toString();
        const queryPanelJsUri = webview.asWebviewUri(
            vscode.Uri.joinPath(this.extensionUri, 'dist', 'query-panel.js')
        ).toString();
        const queryPanelCssUri = webview.asWebviewUri(
            vscode.Uri.joinPath(this.extensionUri, 'dist', 'query-panel.css')
        ).toString();
        const nonce = getNonce();

        return `<!DOCTYPE html>
<html lang="en">
<head>
    <meta charset="UTF-8">
    <!-- 'unsafe-inline' is required by @vscode/webview-ui-toolkit for dynamic styles -->
    <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src ${webview.cspSource} 'unsafe-inline'; script-src 'nonce-${nonce}'; font-src ${webview.cspSource}; worker-src blob:;">
    <meta name="viewport" content="width=device-width, initial-scale=1.0">
    <link rel="stylesheet" href="${queryPanelCssUri}">
    <script type="module" nonce="${nonce}" src="${toolkitUri}"></script>
    <link rel="stylesheet" href="${monacoCssUri}">
    <script nonce="${nonce}">self.__MONACO_WORKER_URL__ = '${workerUri}';</script>
    <script nonce="${nonce}" src="${monacoUri}"></script>
</head>
<body>

<div class="toolbar">
    <vscode-button id="execute-btn" appearance="primary">Execute</vscode-button>
    <vscode-button id="cancel-btn" appearance="secondary" style="display:none;" title="Cancel query (Escape)">Cancel</vscode-button>
    <vscode-button id="clear-btn" appearance="secondary" title="Clear editor and results">Clear</vscode-button>
    <vscode-button id="import-btn" appearance="secondary" title="Import query from file">Import</vscode-button>
    <vscode-button id="export-btn" appearance="secondary" title="Export results or save query">Export \u25BE</vscode-button>
    <vscode-button id="history-btn" appearance="secondary" title="Query history (Ctrl+Shift+H)">History</vscode-button>
    <vscode-button id="more-btn" appearance="icon" title="More actions">
        <span class="codicon codicon-ellipsis"></span>
    </vscode-button>
    <span class="toolbar-spacer"></span>
    ${getEnvironmentPickerHtml()}
</div>

<div id="reconnect-banner" style="display:none; background: var(--vscode-inputValidation-infoBackground, #063b49); color: var(--vscode-foreground); padding: 6px 12px; text-align: center; font-size: 12px;">
    Connection restored. Data may be stale. <a href="#" id="reconnect-refresh" style="color: var(--vscode-textLink-foreground);">Refresh</a>
</div>

<div class="editor-container">
    <div class="editor-wrapper">
        <div id="sql-editor"></div>
        <div class="lang-toggle" id="lang-toggle">
            <button class="lang-seg active" data-lang="sql">SQL</button>
            <button class="lang-seg" data-lang="xml">FetchXML</button>
        </div>
    </div>
</div>

<div class="resize-handle" id="resize-handle"></div>

<div class="filter-bar" id="filter-bar">
    <span class="codicon codicon-filter"></span>
    <input type="text" id="filter-input" placeholder="Search results..." />
    <span id="filter-count"></span>
</div>

<div class="transpile-warning-banner" id="transpile-warning-banner" style="display:none"></div>


<div class="results-wrapper" id="results-wrapper">
    <div class="empty-state" id="empty-state">Run a query to see results</div>
</div>

<div class="load-more-bar" id="load-more-bar" style="display:none">
    <vscode-button id="load-more-btn" appearance="secondary">Load More</vscode-button>
</div>

<div class="status-bar">
    <span id="status-text">Ready</span>
    <span id="row-count"></span>
    <span id="execution-time"></span>
    <span id="copy-hint" style="margin-left:auto;"></span>
</div>

<script nonce="${nonce}" src="${queryPanelJsUri}"></script>
</body>
</html>`;
    }
}
