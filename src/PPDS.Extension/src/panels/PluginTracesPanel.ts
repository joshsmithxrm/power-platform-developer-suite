import * as vscode from 'vscode';

import type { DaemonClient } from '../daemonClient.js';
import type { PluginTraceDetailDto, PluginTraceInfoDto, TraceFilterDto } from '../types.js';
import { askToWrite, describeWriteError, type WriteTarget } from '../utils/confirmedWrite.js';
import { daemonErrorCode, isAuthError, isCancelled } from '../utils/errorUtils.js';

import { getEnvironmentButtonHtml } from './environmentPicker.js';
import { MetadataBrowserPanel } from './MetadataBrowserPanel.js';
import { PluginsPanel } from './PluginsPanel.js';
import { organizationUrlKey, WebviewPanelBase } from './WebviewPanelBase.js';
import { getNonce } from './webviewUtils.js';
import { assertNever } from './webview/shared/assert-never.js';
import { formatDateTimeSeconds } from './webview/shared/format-date.js';
import type { PluginTracesPanelHostToWebview, PluginTracesPanelWebviewToHost, TraceLoadFailure } from './webview/shared/message-types.js';
import { describeFilter, NO_FILTER, toTraceFilter, whyNotDeleteMatching, type TraceFilterView } from './webview/shared/trace-filter.js';
import { eventText, FIRST_TRACES, fullTypeName, MAX_TRACES, MORE_TRACES, stageText, startedAt } from './webview/shared/trace-text.js';
import { tracesToCsv } from './traceExport.js';

/** How long auto refresh waits for an answer that is on its way. */
const LIST_WAIT_MS = 120_000;

/** The ages that "Delete older than…" offers, in hours. Dataverse removes traces after about a day by itself. */
const DELETE_AGES: readonly (readonly [string, number])[] = [['1 hour', 1], ['6 hours', 6], ['12 hours', 12], ['1 day', 24], ['7 days', 168]];

const LEVEL_EFFECTS: Readonly<Record<string, string>> = {
    Off: 'No plugin writes a trace then. The traces that are there stay.',
    Exception: 'Only a plugin that fails writes a trace then.',
    All: 'Every run of a plugin writes a trace then. This uses storage and slows the environment a little. Turn it off when you are done.',
};

const count = (n: number): string => `${n.toLocaleString()} ${n === 1 ? 'trace' : 'traces'}`;
/** One key for every way to write the address of an environment. */
const environmentKey = (url: string | undefined): string => organizationUrlKey(url) ?? '';
const messageOf = (error: unknown): string => error instanceof Error ? error.message : String(error);

export class PluginTracesPanel extends WebviewPanelBase<PluginTracesPanelWebviewToHost, PluginTracesPanelHostToWebview> {
    private static instances: PluginTracesPanel[] = [];
    private static nextId = 1;
    private readonly panelId: number;

    private static readonly MAX_PANELS = 5;
    /** What is being deleted now, by environment. It outlives the panel that asked, as the delete does. */
    private static readonly deletes = new Map<string, string>();

    protected readonly panelLabel = 'Plugin Traces';

    private filter: TraceFilterView = NO_FILTER;
    private autoRefreshTimer: ReturnType<typeof setInterval> | null = null;
    /** The rows on the page, and how many there are in all. */
    private traces: PluginTraceInfoDto[] = [];
    private total: { count: number; isUnknown: boolean } = { count: 0, isUnknown: false };
    /** The trace whose detail is open. It can have left the list since. */
    private openTrace: PluginTraceDetailDto | undefined;
    /** The most traces the list asks for. "Load 100 more" raises it. */
    private limit = FIRST_TRACES;
    /** The limit of the list on the page. It is lower than `limit` while "Load 100 more" waits for its answer. */
    private shownLimit = FIRST_TRACES;
    /** The newest request for the list, until it ends. */
    private listRequest: { startedAt: number; cancel: vscode.CancellationTokenSource } | null = null;
    private hasLoaded = false;

    /**
     * Returns the number of open PluginTracesPanel instances.
     * Used by diagnostic commands for panel state inspection.
     */
    static get instanceCount(): number {
        return PluginTracesPanel.instances.length;
    }

    static show(extensionUri: vscode.Uri, daemon: DaemonClient, envUrl?: string, envDisplayName?: string, profileName?: string): PluginTracesPanel | undefined {
        if (PluginTracesPanel.instances.length >= PluginTracesPanel.MAX_PANELS) {
            return PluginTracesPanel.showOpenPanel(PluginTracesPanel.instances, envUrl, envDisplayName, profileName);
        }
        const panel = new PluginTracesPanel(extensionUri, daemon, envUrl, envDisplayName, profileName);
        return panel;
    }

    private constructor(
        private readonly extensionUri: vscode.Uri,
        private readonly daemon: DaemonClient,
        initialEnvUrl?: string,
        initialEnvDisplayName?: string,
        initialProfileName?: string,
    ) {
        super();

        if (initialEnvUrl) {
            this.environmentUrl = initialEnvUrl;
            this.environmentDisplayName = initialEnvDisplayName ?? initialEnvUrl;
        }
        this.presetProfile(initialProfileName);

        this.panelId = PluginTracesPanel.nextId++;
        PluginTracesPanel.instances.push(this);

        const panel = vscode.window.createWebviewPanel(
            'ppds.pluginTraces',
            this.panelLabel,
            vscode.ViewColumn.One,
            {
                enableScripts: true,
                enableFindWidget: true,
                retainContextWhenHidden: true,
                localResourceRoots: [vscode.Uri.joinPath(extensionUri, 'dist')],
            }
        );
        panel.iconPath = new vscode.ThemeIcon('debug-stackframe');

        panel.webview.html = this.getHtmlContent(panel.webview);
        this.initPanel(panel);
        this.subscribeToDaemonReconnect(this.daemon);
        this.disposables.push(this.daemon.onDidChangeState(state => {
            // Before the first list, the failed start of the panel says it.
            if (state === 'error' && this.hasLoaded) this.postMessage({ command: 'daemonStopped' });
            else if (state === 'ready') this.postMessage({ command: 'daemonReconnected' });
        }));
    }

    protected async handleMessage(message: PluginTracesPanelWebviewToHost): Promise<void> {
        switch (message.command) {
            case 'ready':
                await this.initializePanel(this.daemon, this.panelId, PluginTracesPanel.instances.length > 1);
                break;
            case 'refresh':
                await this.loadTraces(this.hasLoaded ? 'again' : 'new');
                break;
            case 'loadMore':
                this.limit = Math.min(this.shownLimit + MORE_TRACES, MAX_TRACES);
                await this.loadTraces('more');
                break;
            case 'cancelLoad':
                this.listRequest?.cancel.cancel();
                break;
            case 'setFilter':
                this.filter = message.filter;
                this.limit = FIRST_TRACES;
                await this.loadTraces('new');
                break;
            case 'selectTrace':
                await this.loadTraceDetail(message.id);
                break;
            case 'deleteTraces':
                await this.deleteByIds(message.ids);
                break;
            case 'deleteOlder':
                await this.deleteOlder();
                break;
            case 'deleteMatching':
                await this.deleteMatching();
                break;
            case 'setTraceLevel':
                await this.setTraceLevel(message.level);
                break;
            case 'setAutoRefresh':
                this.setupAutoRefresh(message.intervalSeconds);
                break;
            case 'openStep':
                if (this.panel) PluginsPanel.showStep(this.extensionUri, this.daemon, this.writeTarget(), message.stepId, { label: this.panelLabel, panel: this.panel });
                break;
            case 'openTable':
                if (this.panel) MetadataBrowserPanel.showTable(this.extensionUri, this.daemon, this.writeTarget(), message.table, { label: this.panelLabel, panel: this.panel });
                break;
            case 'signInAgain':
                await this.signInAgain();
                break;
            case 'showLog':
                this.daemon.showLog();
                break;
            case 'requestEnvironmentList':
                await this.handleEnvironmentPickerClick(this.daemon, this.panelId, PluginTracesPanel.instances.length > 1);
                break;
            case 'openInMaker':
                await this.openInMaker();
                break;
            case 'exportTraces':
                await this.exportTraces(message.format);
                break;
            case 'copyToClipboard':
                this.handleCopyToClipboard(message.text);
                break;
            case 'webviewError':
                this.logWebviewError(message.error, message.stack);
                break;
            default:
                assertNever(message);
        }
    }

    /** The base class reports a failed start as an error text. The page shows it as it shows a failed load. */
    protected override postMessage(message: PluginTracesPanelHostToWebview | { command: 'error'; message: string }): void {
        super.postMessage(message.command === 'error' ? { command: 'loadFailed', failure: this.failureOf(new Error(message.message)) } : message);
    }

    /** The page offers to read the list again. What it shows stays until then, unless it shows nothing yet. */
    protected override onDaemonReconnected(): void {
        if (!this.hasLoaded) void this.loadTraces('new');
    }

    override dispose(): void {
        this.setupAutoRefresh(null);
        this.listRequest?.cancel.cancel();
        const idx = PluginTracesPanel.instances.indexOf(this);
        if (idx >= 0) PluginTracesPanel.instances.splice(idx, 1);
        super.dispose();
    }

    protected override updatePanelTitle(_panelId: number, _multipleInstances: boolean): void {
        if (!this.panel) return;
        const same = PluginTracesPanel.instances.filter(p => p !== this && p.environmentUrl === this.environmentUrl);
        // The profile tells apart two panels on the same environment.
        const profile = same.length > 0 && this.profileName ? ` (${this.profileName})` : '';
        this.panel.title = [this.panelLabel, this.environmentDisplayName].filter(Boolean).join(' · ') + profile;
    }

    protected override showLoading(): void {
        this.forgetTraces();
        this.openTrace = undefined;
        // What was asked of the previous environment, such as one of its operations, means nothing in this one.
        this.filter = NO_FILTER;
        super.showLoading();
    }

    protected override async onInitialized(): Promise<void> {
        this.showDeleting();
        await this.loadTraces('new');
    }

    protected override async onEnvironmentChanged(): Promise<void> {
        this.limit = FIRST_TRACES;
        this.showDeleting();
        await this.loadTraces('new');
    }

    private forgetTraces(): void {
        this.traces = [];
        this.total = { count: 0, isUnknown: false };
        this.hasLoaded = false;
    }

    private async openInMaker(): Promise<void> {
        if (!this.environmentUrl) return;
        const url = `${this.environmentUrl.replace(/\/+$/, '')}/main.aspx?pagetype=entitylist&etn=plugintracelog`;
        await vscode.env.openExternal(vscode.Uri.parse(url));
    }

    /**
     * Reads the newest traces, up to `limit`. The rows on the page stay while the same list is read `again` or with
     * `more` of it. For a `new` question they go, because they would look like its answer.
     */
    private async loadTraces(how: 'new' | 'again' | 'more'): Promise<void> {
        const isCurrent = this.beginRequest('list');
        const limit = this.limit;
        const request = { startedAt: Date.now(), cancel: new vscode.CancellationTokenSource() };
        this.listRequest = request;
        try {
            if (how === 'new') this.forgetTraces(); // The page shows no rows now, so an export has none either.
            this.postMessage({ command: 'loading', keepRows: how !== 'new' });
            void this.loadTraceLevel();
            const result = await this.daemon.pluginTracesList(
                toTraceFilter(this.filter), limit, this.environmentUrl, this.profileName, request.cancel.token);
            if (!isCurrent()) return;

            this.traces = result.traces;
            this.total = { count: result.totalCount ?? result.traces.length, isUnknown: result.totalIsUnknown ?? false };
            this.shownLimit = limit;
            this.hasLoaded = true;
            this.postMessage({
                command: 'tracesLoaded', traces: this.traces, totalCount: this.total.count, totalIsUnknown: this.total.isUnknown,
                stepsRead: result.stepsRead ?? false, limit,
            });
        } catch (error) {
            if (!isCurrent()) return;
            this.limit = this.shownLimit;
            this.postMessage({ command: 'loadFailed', failure: this.failureOf(error) });
        } finally {
            if (this.listRequest === request) this.listRequest = null;
            request.cancel.dispose();
        }
    }

    private failureOf(error: unknown): TraceLoadFailure {
        const message = messageOf(error);
        if (isCancelled(error)) return { kind: 'cancelled' };
        if (this.daemon.state === 'error') return { kind: 'daemon', message };
        if (isAuthError(error)) return { kind: 'signIn', expired: daemonErrorCode(error) === 'Auth.Expired', message };
        return { kind: 'failed', message };
    }

    /** Drops the saved sign-in of the panel's profile, so that the next request signs in anew. */
    private async signInAgain(): Promise<void> {
        try {
            if (this.profileName) await this.daemon.profilesInvalidate(this.profileName);
        } catch {
            // The next request then says what is wrong.
        }
        await this.loadTraces(this.hasLoaded ? 'again' : 'new');
    }

    private async loadTraceDetail(id: string): Promise<void> {
        const isCurrent = this.beginRequest('detail');
        this.beginRequest('operation'); // One still on its way belongs to the trace shown before.
        try {
            const { trace } = await this.daemon.pluginTracesGet(id, this.environmentUrl, this.profileName);
            if (!isCurrent()) return;
            this.openTrace = trace;
            this.postMessage({ command: 'traceDetailLoaded', trace });
            if (trace.correlationId) void this.loadOperation(id, trace.correlationId);
        } catch (error) {
            if (!isCurrent()) return;
            this.postMessage({ command: 'traceDetailFailed', id, message: messageOf(error) });
        }
    }

    private async loadOperation(id: string, correlationId: string): Promise<void> {
        const isCurrent = this.beginRequest('operation');
        try {
            const { nodes } = await this.daemon.pluginTracesTimeline(correlationId, this.environmentUrl, this.profileName);
            if (isCurrent()) this.postMessage({ command: 'operationLoaded', id, nodes });
        } catch (error) {
            if (isCurrent()) this.postMessage({ command: 'operationFailed', id, message: messageOf(error) });
        }
    }

    /** Names a trace as the list shows it, so that the user can tell which one a question is about. */
    private describeTrace(id: string): string {
        const trace = this.traces.find(t => t.id === id) ?? (this.openTrace?.id === id ? this.openTrace : undefined);
        if (!trace) return 'the selected trace';
        const event = eventText(trace);
        return `the trace of ${fullTypeName(trace.typeName)}${event && ` (${event})`} from ${formatDateTimeSeconds(startedAt(trace))}`;
    }

    private async deleteByIds(ids: string[]): Promise<void> {
        if (ids.length === 0) return;
        const target = this.writeTarget();
        if (this.isDeleting(target)) return;
        await this.confirmAndDelete(ids.length === 1 ? this.describeTrace(ids[0]) : count(ids.length), { ids }, target);
    }

    private async deleteOlder(): Promise<void> {
        const target = this.writeTarget();
        if (this.isDeleting(target)) return;
        const age = await vscode.window.showQuickPick(
            DELETE_AGES.map(([label, hours]) => ({ label: `Older than ${label}`, hours })),
            { title: `Delete plugin traces in ${target.environmentName}`, placeHolder: 'The next step says how many there are, and asks' },
        );
        if (!age) return;
        const filter = { endDate: new Date(Date.now() - age.hours * 3_600_000).toISOString() };
        await this.countAndDelete(filter, age.label.toLowerCase(), target);
    }

    /**
     * Deletes what the filter keeps, up to the newest trace on the page. One that is written while the question is
     * open was not on the page and stays.
     */
    private async deleteMatching(): Promise<void> {
        if (whyNotDeleteMatching(this.filter) || this.traces.length === 0) return;
        const target = this.writeTarget();
        if (this.isDeleting(target)) return;
        const { exactNames: _alwaysInADelete, ...filter } = toTraceFilter(this.filter) ?? {};
        const newest = Math.max(...this.traces.map(t => Date.parse(t.createdOn)));
        await this.countAndDelete({ ...filter, endDate: new Date(newest + 1000).toISOString() }, describeFilter(this.filter), target);
    }

    private async countAndDelete(filter: TraceFilterDto, which: string, target: WriteTarget): Promise<void> {
        const isSame = this.captureEnvironment();
        let found: string;
        try {
            // The delete compares names whole, so the count does too.
            const result = await this.daemon.pluginTracesList({ ...filter, exactNames: true }, 1, target.environmentUrl, target.profileName);
            if (!isSame()) return;
            if (result.traces.length === 0) {
                this.postMessage({ command: 'notice', text: `There are no traces ${which}.` });
                return;
            }
            found = result.totalIsUnknown ? 'all traces' : count(result.totalCount ?? result.traces.length);
        } catch (error) {
            if (isSame()) this.postMessage({ command: 'notice', failed: true, text: `Nothing was deleted, because the traces could not be counted. ${messageOf(error)}` });
            return;
        }
        await this.confirmAndDelete(`${found} ${which}`, { filter }, target);
    }

    /** Whether a delete runs in this environment, which the page then says. A second one could remove what the first still counts. */
    private isDeleting(target: WriteTarget): boolean {
        const running = PluginTracesPanel.deletes.get(environmentKey(target.environmentUrl));
        if (!running) return false;
        const text = `Nothing more was deleted, because a delete is still running in ${target.environmentName}. Wait until it has ended.`;
        if (!this.movedFrom(target, text)) this.postMessage({ command: 'notice', text });
        return true;
    }

    /** Tells the page which delete runs in its environment, or that none does. */
    private showDeleting(): void {
        this.postMessage({ command: 'deleting', what: PluginTracesPanel.deletes.get(environmentKey(this.environmentUrl)) ?? null });
    }

    private async confirmAndDelete(what: string, which: { ids: string[] } | { filter: TraceFilterDto }, target: WriteTarget): Promise<void> {
        if (!await askToWrite(this.daemon, target, `Delete ${what}? This cannot be undone.`, 'Delete')) return;
        // Another panel can have started one while the question was open.
        if (this.isDeleting(target)) return;
        const key = environmentKey(target.environmentUrl);
        const panelsThere = (): PluginTracesPanel[] => PluginTracesPanel.instances.filter(p => environmentKey(p.environmentUrl) === key);
        PluginTracesPanel.deletes.set(key, what);
        for (const panel of panelsThere()) panel.showDeleting();
        let outcome: string;
        let failed = false;
        try {
            const { deletedCount } = await this.daemon.pluginTracesDelete(which, target.environmentUrl, target.profileName, target.environmentUrl);
            outcome = `Deleted ${count(deletedCount)}`;
        } catch (error) {
            outcome = `Could not delete the traces: ${describeWriteError(error)}`;
            failed = true;
        } finally {
            PluginTracesPanel.deletes.delete(key);
        }
        // This panel can have been closed or moved meanwhile, and another one opened.
        const panels = panelsThere();
        if (!PluginTracesPanel.instances.includes(this)) {
            if (panels.length === 0) this.notifyAbout(target, outcome, failed);
        } else {
            this.movedFrom(target, outcome, failed);
        }
        // They read the list again also after a failure: some of the traces can be gone.
        await Promise.all(panels.map(panel => {
            panel.showDeleting();
            panel.postMessage({ command: 'notice', failed, text: failed ? outcome : `${outcome}.` });
            return panel.loadTraces(panel.hasLoaded ? 'again' : 'new');
        }));
    }

    private async loadTraceLevel(): Promise<void> {
        const isCurrent = this.beginRequest('traceLevel');
        let level: string | null = null;
        try {
            ({ level } = await this.daemon.pluginTracesTraceLevel(this.environmentUrl, this.profileName));
        } catch {
            // The button then says that the setting could not be read. Reading traces does not need it.
        }
        if (isCurrent()) this.postMessage({ command: 'traceLevelLoaded', level });
    }

    private async setTraceLevel(level: string): Promise<void> {
        const target = this.writeTarget();
        if (!await askToWrite(this.daemon, target, `Set tracing to '${level}' in ${target.environmentName}? ${LEVEL_EFFECTS[level] ?? ''}`.trim(), `Set to ${level}`)) return;
        try {
            await this.daemon.pluginTracesSetTraceLevel(level, target.environmentUrl, target.profileName, target.environmentUrl);
            if (this.movedFrom(target, `Tracing is set to '${level}'`)) return;
            this.postMessage({ command: 'notice', text: `Tracing is set to '${level}'.` });
        } catch (error) {
            const outcome = `Could not set tracing to '${level}': ${describeWriteError(error)}`;
            if (this.movedFrom(target, outcome, true)) return;
            this.postMessage({ command: 'notice', failed: true, text: outcome });
        }
        await this.loadTraceLevel();
    }

    private setupAutoRefresh(seconds: number | null): void {
        if (this.autoRefreshTimer !== null) {
            clearInterval(this.autoRefreshTimer);
            this.autoRefreshTimer = null;
        }
        if (seconds !== null && seconds > 0) {
            this.autoRefreshTimer = setInterval(() => {
                // An answer that takes longer than the interval would otherwise be overtaken every time. One may never
                // come, or wait for a sign-in that nobody finishes, so the wait has an end.
                if (this.listRequest && Date.now() - this.listRequest.startedAt < LIST_WAIT_MS) return;
                // Without a list there is a failure on the page, which waits for the user.
                if (this.hasLoaded) void this.loadTraces('again');
            }, seconds * 1000);
        }
    }

    private async exportTraces(format: 'csv' | 'json' | 'clipboard'): Promise<void> {
        const { traces, total } = this;
        if (traces.length === 0) {
            this.postMessage({ command: 'notice', text: 'There are no traces on this page to export.' });
            return;
        }
        // The export holds what the page holds, so it says when there are more.
        const isPart = total.isUnknown || total.count > traces.length;
        const exported = isPart
            ? `the ${count(traces.length)} loaded here${total.isUnknown ? ', and there may be more' : ` of ${total.count.toLocaleString()}`}`
            : count(traces.length);

        if (format === 'clipboard') {
            await vscode.env.clipboard.writeText(tracesToCsv(traces));
            this.postMessage({ command: 'notice', text: `Copied ${exported}, as CSV.` });
            return;
        }
        const uri = await vscode.window.showSaveDialog({
            filters: format === 'csv' ? { 'CSV Files': ['csv'] } : { 'JSON Files': ['json'] },
            defaultUri: vscode.Uri.file(`plugin-traces.${format}`),
        });
        if (!uri) return;
        const text = format === 'csv' ? tracesToCsv(traces) : JSON.stringify(traces.map(t => ({ ...t, stepStage: stageText(t.stepStage) })), null, 2);
        const isSame = this.captureEnvironment();
        try {
            await vscode.workspace.fs.writeFile(uri, Buffer.from(text, 'utf-8'));
            if (isSame()) this.postMessage({ command: 'notice', text: `Exported ${exported}, to ${uri.fsPath}` });
        } catch (error) {
            if (isSame()) this.postMessage({ command: 'notice', failed: true, text: `Could not write ${uri.fsPath}: ${messageOf(error)}` });
        }
    }

    getHtmlContent(webview: vscode.Webview): string {
        const panelJsUri = webview.asWebviewUri(
            vscode.Uri.joinPath(this.extensionUri, 'dist', 'plugin-traces-panel.js')
        ).toString();
        const panelCssUri = webview.asWebviewUri(
            vscode.Uri.joinPath(this.extensionUri, 'dist', 'plugin-traces-panel.css')
        ).toString();
        const nonce = getNonce();

        return `<!DOCTYPE html>
<html lang="en">
<head>
    <meta charset="UTF-8">
    <!-- 'unsafe-inline' is for the positions and widths that the script sets on elements. -->
    <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src ${webview.cspSource} 'unsafe-inline'; script-src 'nonce-${nonce}'; font-src ${webview.cspSource};">
    <meta name="viewport" content="width=device-width, initial-scale=1.0">
    <title>Plugin Traces</title>
    <link rel="stylesheet" href="${panelCssUri}">
</head>
<body class="redesigned">

<div class="toolbar" role="toolbar" aria-label="Plugin traces">
    ${getEnvironmentButtonHtml()}
    <span class="toolbar-divider"></span>
    <button type="button" class="button" id="refresh-btn"><span class="codicon codicon-refresh" aria-hidden="true"></span>Refresh</button>
    <span class="dim" id="trace-level-label">Tracing:</span>
    <button type="button" class="button" id="trace-level-btn" aria-haspopup="menu" aria-labelledby="trace-level-label trace-level">
        <span id="trace-level">…</span><span class="codicon codicon-chevron-down" aria-hidden="true"></span>
    </button>
    <span class="toolbar-spacer"></span>
    <button type="button" class="button ghost" id="more-btn" aria-haspopup="menu" aria-label="More actions" title="More actions"><span class="codicon codicon-ellipsis" aria-hidden="true"></span></button>
</div>

<div class="filter-row" role="search" aria-label="Filter the traces">
    <span class="search-box">
        <span class="codicon codicon-search" aria-hidden="true"></span>
        <input type="text" id="search-input" placeholder="Plugin name" aria-label="Plugin name" title="Finds traces in the whole environment whose plugin name contains this text" spellcheck="false">
    </span>
    <span id="chips" class="chips"></span>
    <span class="toolbar-spacer"></span>
    <button type="button" class="sort-label" id="sort-btn" aria-haspopup="menu" title="Sort the traces that are loaded"></button>
</div>

<div id="banner" hidden></div>
<div id="deleting" class="notice" role="status"></div>
<div id="notice" class="notice" role="status"></div>

<main class="split">
    <div class="list-area">
        <div id="trace-list"></div>
        <div id="list-state" hidden></div>
    </div>
    <div id="splitter" role="separator" aria-orientation="horizontal" aria-label="Height of the details" tabindex="0" hidden></div>
    <section id="detail" aria-label="Details of the trace" hidden></section>
</main>

<div class="status-bar">
    <span id="status-text">Loading…</span>
    <span class="toolbar-spacer"></span>
    <span id="loaded-at"></span>
</div>

<script nonce="${nonce}" src="${panelJsUri}"></script>
</body>
</html>`;
    }
}
