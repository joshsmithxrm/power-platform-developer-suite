import * as vscode from 'vscode';
import { type CancellationToken, CancellationTokenSource, ResponseError } from 'vscode-jsonrpc/node';

import type { DaemonClient } from '../daemonClient.js';
import { profileSelector, selectorIdentity, selectorLabel } from '../utils/profileSelector.js';
import type { DiagnosticItem, QueryResultResponse } from '../types.js';
import { showQueryHistory } from '../commands/queryHistoryCommand.js';
import { handleAuthError, isAuthError } from '../utils/errorUtils.js';
import { showErrorWithReport } from '../utils/errorNotify.js';
import { queryDefaultTop } from '../utils/config.js';
import {
    type DmlConfirmation, type DmlConfirmationOptions, type DmlTarget, UNCONFIRMED_DML_SAFETY, confirmDmlExecution, describeCancelledConfirmedError, describeDmlFailure,
    describeUnshownConfirmedResult, dmlMayHaveApplied, dmlRefusalMessage, dmlServerMessage, dmlWriteTargets, isDmlConfirmationRequired,
    CANCEL_PENDING, CANCEL_PENDING_CONFIRMED, CANCEL_PENDING_LOCAL, DML_SUBMITTED_MAY_HAVE_APPLIED as SUBMITTED_MAY_HAVE_APPLIED,
} from '../utils/dmlSafety.js';

import { getNonce } from './webviewUtils.js';
import { WebviewPanelBase } from './WebviewPanelBase.js';
import { getEnvironmentPickerHtml } from './environmentPicker.js';
import type { QueryPanelWebviewToHost, QueryPanelHostToWebview } from './webview/shared/message-types.js';
import { assertNever } from './webview/shared/assert-never.js';

/**
 * The profile a panel is opened for: from a notebook, with the opaque identity it pinned; from a
 * tree node, by the name or index the daemon resolves (`profileSelector`), without an identity.
 */
interface CapturedQueryProfile {
    profileName: string;
    profileIdentity?: string;
}

/** Environment and profile of one execution, frozen when it starts. */
interface CapturedQueryTarget extends DmlTarget {
    readonly environmentUrl?: string;
    readonly profileName?: string;
    readonly profileIdentity?: string;
    /** True when the panel itself carries a notebook-captured profile identity. */
    readonly capturedProfile: boolean;
}

const AUTH_RETRY_NOTICE = 'An earlier confirmed attempt of this statement failed with an authentication error after it was submitted, '
    + 'so it may have partly applied. Check the data before confirming it again.';

/**
 * Who an execution's answer belongs to when it arrives: still the panel's current execution, or
 * not (a newer execution replaced it, the panel was closed, or the panel's environment or profile
 * changed while it ran). Only a current answer updates panel state or posts its result.
 */
type AnswerOwner = 'current' | 'replaced' | 'closed' | 'switched';

const SWITCHED_NOT_SHOWN = 'Not shown: the panel\'s environment or profile changed while this query was running. Run it again for the current environment.';
const SWITCHED_PAGE_NOT_SHOWN = 'Not shown: the panel\'s environment or profile changed while the next page was loading. Run the query again for the current environment.';
const NO_PAGE_FOR_TARGET = 'Load More is not available: there is no result for the panel\'s current environment and profile. Run the query again.';
const LOAD_MORE_CANCELLED = 'Load More cancelled. The rows already loaded are kept.';

export class QueryPanel extends WebviewPanelBase<QueryPanelWebviewToHost, QueryPanelHostToWebview> {
    private static instances: QueryPanel[] = [];
    private static nextId = 1;
    private readonly panelId: number;

    private static readonly MAX_PANELS = 10;
    private static readonly MAX_CLIENT_RECORDS = 5_000;

    /**
     * Returns the number of open QueryPanel instances.
     * Used by diagnostic commands for panel state inspection.
     */
    static get instanceCount(): number {
        return QueryPanel.instances.length;
    }

    static show(extensionUri: vscode.Uri, daemon: DaemonClient, initialSql?: string, envUrl?: string, envDisplayName?: string, profile?: CapturedQueryProfile): QueryPanel {
        if (QueryPanel.instances.length >= QueryPanel.MAX_PANELS) {
            const oldest = QueryPanel.instances[0];
            oldest.panel?.reveal();
            const normalized = (url: string | undefined): string | undefined => url?.replace(/\/+$/, '').toLowerCase();
            if ((envUrl && normalized(oldest.environmentUrl) !== normalized(envUrl))
                || (profile && (oldest.profileIdentity !== profile.profileIdentity || oldest.profileName !== profile.profileName))) {
                void vscode.window.showWarningMessage('Close a Data Explorer panel before opening another. The existing panel uses a different environment or profile.');
                return oldest;
            }
            if (initialSql) {
                oldest.postMessage({ command: 'loadQuery', sql: initialSql });
            }
            return oldest;
        }
        const panel = new QueryPanel(extensionUri, daemon, initialSql, envUrl, envDisplayName, profile);
        return panel;
    }

    private queryCts: CancellationTokenSource | undefined;
    /**
     * The execution that has not ended yet, whether it is the confirmed request of a DML statement,
     * and whether its request is still with the daemon (false once answered, for example while the
     * profile is pinned or the confirmation is open).
     */
    private activeExecution: { readonly token: CancellationToken; readonly confirmed: boolean; awaitingDaemon: boolean } | undefined;
    private allRecords: Record<string, unknown>[] = [];
    private lastResult: QueryResultResponse | undefined;
    private lastSql: string | undefined;
    private lastUseTds = false;
    /** Language used for the last query (for loadMore to use the same execution path). */
    private lastLanguage = 'sql';
    /** True when the last result came from a confirmed (DML-capable) execution; such results are never paged. */
    private lastWasConfirmedDml = false;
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
                await this.executeQuery(message.sql, false, message.useTds, message.language);
                break;
            case 'showFetchXml':
                await this.showFetchXml(message.sql);
                break;
            case 'loadMore':
                await this.loadMore(message.pagingCookie, message.page);
                break;
            case 'explainQuery':
                await this.explainQuery(message.sql);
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
                await vscode.commands.executeCommand('ppds.openQueryInNotebook', message.sql);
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
            case 'requestCompletions': {
                const requestId = message.requestId;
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
                void this.initEnvironment();
                break;
            case 'webviewError':
                this.logWebviewError(message.error, message.stack);
                break;
            case 'cancelQuery':
                this.cancelQuery();
                break;
            case 'convertQuery': {
                const { sql, toLanguage } = message;
                try {
                    let converted: string;
                    if (toLanguage === 'xml') {
                        // SQL → FetchXML: use daemon's explain endpoint (fetchXml field has clean XML)
                        const result = await this.daemon.queryExplain({
                            sql,
                            ...this.queryTarget,
                        });
                        converted = result.fetchXml ?? result.plan;
                    } else {
                        // FetchXML → SQL: use client-side transpiler
                        const { FetchXmlToSqlTranspiler } = await import('../utils/fetchXmlToSql.js');
                        const transpiler = new FetchXmlToSqlTranspiler();
                        const result = transpiler.transpile(sql);
                        if (!result.success) {
                            throw new Error(result.error || 'Transpilation failed');
                        }
                        converted = result.sql;
                    }
                    this.postMessage({
                        command: 'queryConverted',
                        content: converted,
                        language: toLanguage,
                    });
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
                    await this.executeQuery(this.lastSql, false, this.lastUseTds, this.lastLanguage);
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
                    this.postMessage({ command: 'updateEnvironment', name: env.displayName, url: env.url, profileName: selectorLabel(this.profileName), envType: this.environmentType, envColor: this.environmentColor });
                    this.updatePanelTitle(this.panelId, QueryPanel.instances.length > 1);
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
        this.lastUseTds = false;
        this.lastResult = undefined;
        this.allRecords = [];
        // super.dispose() has its own _disposed guard to prevent re-entrancy
        super.dispose();
    }

    /** Forgets the last statement and its result, so Refresh, Load More and Export have nothing to replay. */
    private clearLastResult(): void {
        this.lastSql = undefined;
        this.lastUseTds = false;
        this.lastLanguage = 'sql';
        this.lastWasConfirmedDml = false;
        this.lastResult = undefined;
        this.lastResultTarget = undefined;
        this.allRecords = [];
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
            const message = !active.awaitingDaemon ? CANCEL_PENDING_LOCAL : active.confirmed ? CANCEL_PENDING_CONFIRMED : CANCEL_PENDING;
            this.postMessage({ command: 'queryCancelling', message });
        }
    }

    /** Target of one execution: captured once, used for its request, its modal and its confirmed request. */
    private captureTarget(): CapturedQueryTarget {
        return Object.freeze({
            environmentUrl: this.environmentUrl, profileName: this.profileName, profileIdentity: this.profileIdentity,
            environmentName: this.environmentDisplayName, environmentType: this.environmentType,
            capturedProfile: this.profileIdentity !== undefined,
        });
    }

    private static sameTarget(a: CapturedQueryTarget, b: CapturedQueryTarget): boolean {
        return a.environmentUrl === b.environmentUrl && a.profileName === b.profileName && a.profileIdentity === b.profileIdentity;
    }

    /**
     * True only when the daemon's own resolution of `profileName` (ProfileCollection.GetByNameOrIndex:
     * "[N…]" and integers as an index, anything else as a case-insensitive name) is the active
     * profile. No aliases such as "Profile N"; anything ambiguous is refused.
     */
    private static resolvesToActiveProfile(profileName: string, who: { index: number; name: string | null }): boolean {
        const bracket = /^\[\s*([+-]?\d+)\s*\]/.exec(profileName);
        if (profileName.startsWith('[')) return bracket !== null && QueryPanel.sameIndex(bracket[1], who.index);
        if (/^\s*[+-]?\d+\s*$/.test(profileName)) return QueryPanel.sameIndex(profileName, who.index);
        return who.name !== null && who.name.toUpperCase() === profileName.toUpperCase();
    }

    /** An integer string the daemon parses as an index (Int32 only; anything else is refused). */
    private static sameIndex(value: string, index: number): boolean {
        const parsed = Number(value.trim());
        return Number.isSafeInteger(parsed) && parsed >= -2147483648 && parsed <= 2147483647 && parsed === index;
    }

    /**
     * Pins the profile of a DML confirmation by its opaque identity, as notebooks do, so a renamed
     * or re-pointed profile name cannot redirect the confirmed request. Returns why it cannot be
     * pinned when the environment URL or the profile cannot be resolved.
     */
    private async pinTarget(target: CapturedQueryTarget): Promise<CapturedQueryTarget | string> {
        if (!target.environmentUrl) return 'the environment URL of this panel is not known, so the statement cannot be confirmed. Select an environment, then run it again';
        if (target.profileIdentity) return target;
        const shown = selectorIdentity(target.profileName);
        if (shown) return Object.freeze({ ...target, profileIdentity: shown });
        if (!target.profileName) return 'the profile of this panel is not known yet, so the statement cannot be confirmed. Wait for the panel to show its profile, then run it again';
        let who: Awaited<ReturnType<DaemonClient['authWho']>>;
        try {
            who = await this.daemon.authWho();
        } catch (error) {
            return `the profile ${target.profileName} could not be resolved (${error instanceof Error ? error.message : String(error)}), so the statement cannot be confirmed`;
        }
        if (!who.profileIdentity) return 'this daemon does not report a profile identity, so the statement cannot be pinned to a profile. Update the PPDS daemon, then run it again';
        if (!QueryPanel.resolvesToActiveProfile(target.profileName, who)) {
            return `the profile ${target.profileName} is not the active profile, and only the active profile can be pinned by identity. Make it the active profile in PPDS Profiles, then run the statement again`;
        }
        return Object.freeze({ ...target, profileIdentity: who.profileIdentity });
    }

    /**
     * Executes one statement. `confirmedTarget` is set only by the confirmation below, for the
     * target that the modal named; every other entry (Execute, refresh, re-authentication retry)
     * starts unconfirmed with a freshly captured target, so a confirmation never outlives its request.
     * `notice` is shown in that new attempt's confirmation (for example after a partial attempt).
     */
    private async executeQuery(
        sql: string, isRetry = false, useTds?: boolean, language?: string, confirmedTarget?: CapturedQueryTarget, notice?: string,
    ): Promise<void> {
        // Cancel any in-flight query and create a fresh token
        this.queryCts?.cancel();
        this.queryCts?.dispose();
        this.queryCts = new CancellationTokenSource();
        const token = this.queryCts.token;
        const isConfirmed = confirmedTarget !== undefined;
        const target = confirmedTarget ?? this.captureTarget();
        const request = { environmentUrl: target.environmentUrl, profileName: target.profileName, profileIdentity: target.profileIdentity };
        this.activeExecution = { token, confirmed: isConfirmed, awaitingDaemon: true };
        const sameTarget = this.captureEnvironment();
        const owner = (): AnswerOwner => {
            if (this.abortSignal.aborted) return 'closed';
            if (this.queryCts?.token !== token) return 'replaced';
            return sameTarget() ? 'current' : 'switched';
        };
        const targetName = target.environmentName || target.environmentUrl || 'the previous environment';

        try {
            this.postMessage({ command: 'executionStarted' });
            const defaultTop = queryDefaultTop();
            const tds = useTds ?? false;

            let result: QueryResultResponse;
            if (language === 'xml') {
                result = await this.daemon.queryFetch({ fetchXml: sql, top: defaultTop, ...request }, token);
            } else {
                result = await this.daemon.querySql({ sql, top: defaultTop, useTds: tds, ...request, dmlSafety: { isConfirmed } }, token);
            }
            // A late answer never posts its result or updates panel state (#1662); the answer to a
            // confirmed request still says what happened to the statement.
            const answeredFor = owner();
            if (answeredFor !== 'current') {
                this.reportUnshownResult(answeredFor, isConfirmed ? result : undefined, targetName);
                return;
            }
            this.lastSql = sql;
            this.lastUseTds = tds;
            this.lastLanguage = language ?? 'sql';
            // Only a confirmed execution can have run DML. Its result is never paged: load-more
            // replays lastSql, and a DML statement must not be replayed outside this confirmation.
            this.lastWasConfirmedDml = isConfirmed;
            if (isConfirmed && result.moreRecords) {
                result = {
                    ...result, moreRecords: false, pagingCookie: null,
                    warnings: [...(result.warnings ?? []), 'Load More is not available for the result of a DML statement. Run a SELECT to page through records.'],
                };
            }
            this.lastResult = result;
            this.lastResultTarget = { name: target.environmentName || target.environmentUrl || 'the active environment', current: sameTarget };
            this.allRecords = [...result.records];
            const dmlFailure = describeDmlFailure(result, { confirmedDml: isConfirmed });
            this.postMessage({
                command: 'queryResult',
                data: result,
                ...(dmlFailure ? { dmlFailure } : {}),
            });
        } catch (error) {
            // The daemon has answered: a cancel from here on has no request of this execution to wait for.
            if (this.activeExecution?.token === token) this.activeExecution.awaitingDaemon = false;
            const answeredFor = owner();
            if (answeredFor === 'replaced' || answeredFor === 'closed') {
                // A newer execution owns the webview state now, or there is no webview. Both cancelled
                // this request. A confirmed request still says it was submitted, in a separate notice;
                // the daemon's answer is read: it can show the request was rejected before execution.
                if (isConfirmed) {
                    const note = answeredFor === 'replaced'
                        ? `It was sent to ${targetName}; a newer execution replaced it.`
                        : `It was sent to ${targetName}; the Data Explorer panel was closed.`;
                    void vscode.window.showWarningMessage(`Data Explorer: ${describeCancelledConfirmedError(error, note)}`);
                }
                return;
            }
            // Said whenever the answer to a confirmed request is shown under a target it did not run on.
            const switchedNote = `This answer is for ${targetName}: the panel's environment or profile changed while the confirmed statement ran.`;
            if (token.isCancellationRequested) {
                if (isConfirmed) {
                    const text = describeCancelledConfirmedError(error);
                    this.postMessage({ command: 'queryError', error: answeredFor === 'switched' ? `${text}\n${switchedNote}` : text });
                } else {
                    this.postMessage({ command: 'queryCancelled' });
                }
                return;
            }
            if (answeredFor === 'switched') {
                // The webview still shows this execution, now under another target: end it without
                // the answer's data, retry or confirmation. A confirmed request still says what
                // happened to it.
                const refusal = dmlRefusalMessage(error);
                const msg = error instanceof Error ? error.message : String(error);
                const outcome = refusal ?? `${msg}${dmlMayHaveApplied(error) ? `\n${SUBMITTED_MAY_HAVE_APPLIED}` : ''}`;
                this.postMessage({
                    command: 'queryError',
                    error: isConfirmed ? `${outcome}\n${switchedNote}` : SWITCHED_NOT_SHOWN,
                });
                return;
            }

            // Check for DML safety errors from the daemon
            if (error instanceof ResponseError) {
                // DML confirmation required — prompt the user (once per execution; a confirmed
                // request that is still refused is shown as an error, never re-prompted).
                if (!isConfirmed && isDmlConfirmationRequired(error)) {
                    await this.confirmAndExecute(sql, isRetry, useTds, language, target, token, {
                        serverMessage: dmlServerMessage(error), writeTargets: dmlWriteTargets(error), notice,
                    });
                    return;
                }

                // DML refused (no WHERE, protected or cross-environment target, shakedown) — show error
                const refusal = dmlRefusalMessage(error);
                if (refusal) {
                    this.postMessage({ command: 'queryError', error: refusal });
                    return;
                }
            }

            const msg = error instanceof Error ? error.message : String(error);
            const reachedExecution = isConfirmed && dmlMayHaveApplied(error);
            const submittedNote = reachedExecution ? `\n${SUBMITTED_MAY_HAVE_APPLIED}` : '';

            if (target.capturedProfile && isAuthError(error)) {
                this.postMessage({ command: 'queryError', error: `${msg}\nAuthentication failed for the captured notebook profile on ${target.environmentUrl}. Confirm the intended profile in PPDS Profiles, re-authenticate it, then run the query again.${submittedNote}` });
                return;
            }

            // The retry is always unconfirmed: a DML statement goes back through the daemon's
            // guard and a fresh modal for the target captured by that new attempt.
            if (await handleAuthError(this.daemon, error, isRetry, () =>
                this.executeQuery(sql, true, useTds, language, undefined, reachedExecution ? AUTH_RETRY_NOTICE : undefined),
            target.profileName)) {
                return;
            }

            const errorData = error instanceof ResponseError
                ? error.data as { diagnostics?: DiagnosticItem[] } | undefined
                : undefined;
            const diagnostics = Array.isArray(errorData?.diagnostics) ? errorData.diagnostics : undefined;
            this.postMessage({ command: 'queryError', error: msg + submittedNote, diagnostics });
        } finally {
            if (this.activeExecution?.token === token) this.activeExecution = undefined;
        }
    }

    /**
     * A result arrived for an execution that is no longer the panel's current one. Its data is never
     * posted and panel state is not touched. The result of a confirmed request (`confirmedResult`)
     * still says what happened to the statement: in the webview when it still shows this execution
     * (the target changed), otherwise in a notification. A replaced or closed unconfirmed query ends
     * silently; a switched one ends its view with a "not shown" message.
     */
    private reportUnshownResult(owner: Exclude<AnswerOwner, 'current'>, confirmedResult: QueryResultResponse | undefined, targetName: string): void {
        if (owner === 'switched') {
            this.postMessage({
                command: 'queryError',
                error: confirmedResult
                    ? describeUnshownConfirmedResult(confirmedResult, `It ran on ${targetName}; its result is not shown because the panel's environment or profile changed while it ran.`)
                    : SWITCHED_NOT_SHOWN,
            });
            return;
        }
        if (!confirmedResult) return;
        const note = owner === 'replaced'
            ? `It ran on ${targetName}; a newer execution replaced it, so its result is not shown.`
            : `It ran on ${targetName}; the Data Explorer panel was closed, so its result is not shown.`;
        void vscode.window.showWarningMessage(`Data Explorer: ${describeUnshownConfirmedResult(confirmedResult, note)}`);
    }

    /** Asks for one confirmation for `sql` on `target`, then sends the one confirmed request for that pair. */
    private async confirmAndExecute(
        sql: string, isRetry: boolean, useTds: boolean | undefined, language: string | undefined,
        target: CapturedQueryTarget, token: CancellationToken, options: Omit<DmlConfirmationOptions, 'signal'>,
    ): Promise<void> {
        const superseded = (): boolean => this.abortSignal.aborted || this.queryCts?.token !== token;
        const pinned = await this.pinTarget(target);
        if (superseded()) return;
        if (token.isCancellationRequested) {
            this.postMessage({ command: 'queryCancelled', message: 'Query cancelled. No records were changed.' });
            return;
        }
        if (typeof pinned === 'string') {
            this.postMessage({ command: 'queryError', error: `Not executed: ${pinned}. No records were changed.` });
            return;
        }
        const abort = new AbortController();
        const onDispose = (): void => abort.abort();
        this.abortSignal.addEventListener('abort', onDispose, { once: true });
        const cancellation = token.onCancellationRequested(() => abort.abort());
        let answer: DmlConfirmation;
        try {
            answer = await confirmDmlExecution(sql, { ...pinned, profileName: selectorLabel(pinned.profileName) }, { ...options, signal: abort.signal });
        } finally {
            cancellation.dispose();
            this.abortSignal.removeEventListener('abort', onDispose);
        }
        // A superseded confirmation never posts over the newer execution.
        if (superseded()) return;
        if (token.isCancellationRequested) {
            this.postMessage({ command: 'queryCancelled', message: 'Query cancelled. No records were changed.' });
            return;
        }
        switch (answer.kind) {
            case 'confirmed':
                break;
            case 'aborted':
                this.postMessage({ command: 'queryCancelled', message: 'Query cancelled. No records were changed.' });
                return;
            case 'declined':
                this.postMessage({ command: 'queryCancelled', message: answer.message });
                return;
            case 'failed':
                this.postMessage({ command: 'queryError', error: answer.message });
                return;
            default: {
                const unexpected: never = answer;
                this.postMessage({ command: 'queryError', error: `Not executed: unexpected confirmation result ${JSON.stringify(unexpected)}. No records were changed.` });
                return;
            }
        }
        if (!QueryPanel.sameTarget(target, this.captureTarget())) {
            this.postMessage({
                command: 'queryError',
                error: `Not executed: the panel's environment or profile changed while the confirmation for ${target.environmentName || target.environmentUrl || 'the previous environment'} was open. No records were changed. Run the statement again to confirm it for the current environment.`,
            });
            return;
        }
        await this.executeQuery(sql, isRetry, useTds, language, pinned);
    }

    private async showFetchXml(sql: string): Promise<void> {
        try {
            const result = await this.daemon.queryExplain({ sql, ...this.queryTarget });
            if (result.plan) {
                const { ExplainDocumentProvider } = await import('../providers/explainDocumentProvider.js');
                if (ExplainDocumentProvider.instance) {
                    await ExplainDocumentProvider.instance.show(result.plan, 'xml');
                } else {
                    const doc = await vscode.workspace.openTextDocument({ content: result.plan, language: 'xml' });
                    await vscode.window.showTextDocument(doc, vscode.ViewColumn.Beside);
                }
            }
        } catch (error) {
            const msg = error instanceof Error ? error.message : String(error);
            void showErrorWithReport(`FetchXML preview failed: ${msg}`);
        }
    }

    private async explainQuery(sql: string): Promise<void> {
        try {
            const result = await this.daemon.queryExplain({ sql, ...this.queryTarget });
            const language = result.format === 'fetchxml' ? 'xml' : 'plaintext';
            const { ExplainDocumentProvider } = await import('../providers/explainDocumentProvider.js');
            if (ExplainDocumentProvider.instance) {
                await ExplainDocumentProvider.instance.show(result.plan, language);
            } else {
                // Fallback if provider not registered
                const doc = await vscode.workspace.openTextDocument({ content: result.plan, language });
                await vscode.window.showTextDocument(doc, vscode.ViewColumn.Beside);
            }
        } catch (error) {
            const msg = error instanceof Error ? error.message : String(error);
            void showErrorWithReport(`EXPLAIN failed: ${msg}`);
        }
    }

    private async loadMore(pagingCookie: string, page: number): Promise<void> {
        if (!this.lastResult || !this.lastSql) {
            // Nothing to page for this target, for example after an environment or profile switch (#2025).
            this.postMessage({ command: 'queryError', error: NO_PAGE_FOR_TARGET });
            return;
        }
        if (this.lastWasConfirmedDml) {
            this.postMessage({ command: 'queryError', error: 'Load More is not available for the result of a DML statement. Run a SELECT to page through records.' });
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

            let result: QueryResultResponse;
            if (this.lastLanguage === 'xml') {
                result = await this.daemon.queryFetch({
                    fetchXml: this.lastSql,
                    page,
                    pagingCookie,
                    ...this.queryTarget,
                }, pageToken);
            } else {
                result = await this.daemon.querySql({
                    sql: this.lastSql,
                    page,
                    pagingCookie,
                    useTds: this.lastUseTds,
                    ...this.queryTarget,
                    // Never confirmed: a page request must not be able to execute DML.
                    dmlSafety: { ...UNCONFIRMED_DML_SAFETY },
                }, pageToken);
            }
            if (!stillWanted()) return;

            if (this.allRecords.length + result.records.length > QueryPanel.MAX_CLIENT_RECORDS) {
                this.postMessage({
                    command: 'queryError',
                    error: `Record limit reached (${QueryPanel.MAX_CLIENT_RECORDS.toLocaleString()}). Export your results for larger datasets.`,
                });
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
                const result = await this.daemon.queryExport(exportParams);
                await vscode.env.clipboard.writeText(result.content);
                vscode.window.showInformationMessage(`Copied ${result.rowCount} rows from ${source.name} to clipboard`);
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
            const result = await this.daemon.queryExport(exportParams);

            if (isClipboard) {
                await vscode.env.clipboard.writeText(result.content);
                vscode.window.showInformationMessage(`Copied ${result.rowCount} rows from ${source.name} to clipboard`);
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
                vscode.window.showInformationMessage(`Exported ${result.rowCount} rows from ${source.name} to ${uri.fsPath}`);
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
            // An export runs as the profile whose rows are shown. A notebook's profile has its identity beside its name.
            profileName: this.profileIdentity ? `${this.profileName}#${this.profileIdentity}` : this.profileName,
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

<div class="data-source-banner" id="data-source-banner" style="display:none"></div>

<div class="dml-failure-banner error-state" id="dml-failure-banner" role="alert" style="display:none"></div>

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
