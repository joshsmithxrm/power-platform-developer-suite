import * as vscode from 'vscode';
import { CancellationTokenSource } from 'vscode-jsonrpc/node';

import type { DaemonClient } from '../daemonClient.js';
import type { QueryResultResponse } from '../types.js';
import { isAuthError } from '../utils/errorUtils.js';
import { showErrorWithReport } from '../utils/errorNotify.js';
import { profileSelector } from '../utils/profileSelector.js';
import {
    UNCONFIRMED_DML_SAFETY, confirmDmlExecution, describeBoundConnection, describeCancelledConfirmedError, describeDmlFailure, describePossibleWriteTargets, describeUnshownConfirmedResult,
    dmlMayHaveApplied, dmlRefusalMessage, dmlServerMessage, dmlWriteTargets, dmlWriteTargetsForDisplay, isDmlConfirmationRequired, unambiguousText, visibleLine, withoutLinkSyntax,
    CANCEL_PENDING, CANCEL_PENDING_CONFIRMED,
    DML_SUBMITTED_MAY_HAVE_APPLIED as SUBMITTED_MAY_HAVE_APPLIED, DML_SUBMITTED_THEN_CANCELLED as SUBMITTED_THEN_CANCELLED,
} from '../utils/dmlSafety.js';

import { renderResultsHtml } from './notebookResultRenderer.js';

const AUTO_SWITCH_THRESHOLD = 30;

export interface NotebookExecutionContext {
    readonly environmentUrl: string;
    readonly environmentName: string;
    readonly environmentType: string;
    readonly profileName: string;
    /** Authentication metadata only; never persisted in the notebook. */
    readonly profileIdentity: string;
}

interface PendingRun {
    cells: vscode.NotebookCell[];
    complete: () => void;
}

interface NotebookRun {
    readonly id: number;
    cancelled: boolean;
    context?: NotebookExecutionContext;
}

interface NotebookState {
    readonly notebook: vscode.NotebookDocument;
    readonly queue: PendingRun[];
    active?: NotebookRun;
    processing: boolean;
    binding: string | undefined;
    acknowledgement?: string;
    acknowledgementTarget?: string;
}

interface CellExecutionState {
    readonly run: NotebookRun;
    readonly abort: AbortController;
    readonly cts: CancellationTokenSource;
}

/** stop names why the rest of the run must not execute (shown on each skipped cell). */
interface CellOutcome {
    readonly stop?: string;
}

interface CachedCellResult {
    readonly result: QueryResultResponse;
    readonly context: NotebookExecutionContext;
    readonly executedAt: string;
}

/** URL validation never falls back to a different environment. The daemon owns access checks. */
function normalizeEnvironmentUrl(value: string): string {
    const url = new URL(value);
    if (!['https:', 'http:'].includes(url.protocol) || url.username || url.password || url.search || url.hash) {
        throw new Error('Notebook environment must be an organization URL without credentials, query, or fragment.');
    }
    return url.toString().replace(/\/+$/, '');
}

function bindingUrl(notebook: vscode.NotebookDocument): string | undefined {
    const value: unknown = notebook.metadata?.environmentUrl;
    return typeof value === 'string' && value.trim() ? value.trim() : undefined;
}

/** The notebook's file name, as a notification names it. */
function notebookLabel(notebook: vscode.NotebookDocument): string {
    const path = notebook.uri.path;
    return path.slice(path.lastIndexOf('/') + 1) || notebook.uri.toString();
}

/** What the daemon answered to a confirmed request; `cancelled` says whether it had been cancelled by then. */
type ConfirmedAnswer = { readonly result: QueryResultResponse } | { readonly error: unknown; readonly cancelled: boolean };

/** A confirmed request that the daemon has not answered yet, or whose answer is still being written to its cell. */
interface WaitingConfirmedRequest {
    /** Set as soon as the daemon answers; a later failure to display the answer never changes it. */
    answer?: ConfirmedAnswer;
    /** Set once the answer was reported outside the cell, so it is reported at most once. */
    answerReported?: boolean;
    readonly notebook: vscode.NotebookDocument;
    readonly context: NotebookExecutionContext;
    /** What the daemon reported in the confirmation request the user confirmed, untrimmed, for display only. */
    readonly writeTargets: ReturnType<typeof dmlWriteTargets>;
    /** Resolves once the request has settled and its outcome has been reported. Never rejects. */
    readonly reported: Promise<void>;
    readonly markReported: () => void;
}

function trackConfirmedRequest(
    notebook: vscode.NotebookDocument, context: NotebookExecutionContext, writeTargets: WaitingConfirmedRequest['writeTargets'],
): WaitingConfirmedRequest {
    let markReported!: () => void;
    const reported = new Promise<void>(resolve => { markReported = resolve; });
    return { notebook, context, writeTargets, reported, markReported };
}

/**
 * Parts of a message about a confirmed request: `where` is the environment of its connection, `targets`
 * says which environments it could write to, and `show` prepares daemon text for display.
 */
type ConfirmedRequestText = (where: string, targets: string, show: (text: string) => string) => string;

export class DataverseNotebookController implements vscode.Disposable {
    private readonly controller: vscode.NotebookController;
    private readonly disposables: vscode.Disposable[] = [];
    private readonly statusBarItem: vscode.StatusBarItem;
    private readonly states = new Map<string, NotebookState>();
    private readonly cellResults = new Map<string, CachedCellResult>();
    private readonly activeExecutions = new Map<string, CellExecutionState>();
    private readonly environmentTypes = new Map<string, string>();
    private readonly waitingConfirmed = new Set<WaitingConfirmedRequest>();
    private sessionDefault: { url: string; name: string } | undefined;
    private executionOrder = 0;
    private runSequence = 0;
    private disposed = false;
    /** Set as soon as the extension starts to shut down, which is before VS Code disposes this controller. */
    private shuttingDown = false;
    private shutdownReports: Promise<void> | undefined;

    /** `log` is the PPDS log channel; the answer to a confirmed request whose cell is gone is written there. */
    constructor(private readonly daemon: DaemonClient, private readonly log?: vscode.LogOutputChannel) {
        this.controller = vscode.notebooks.createNotebookController('ppdsnb-controller', 'ppdsnb', 'Power Platform Developer Suite');
        this.controller.supportedLanguages = ['sql', 'fetchxml'];
        this.controller.supportsExecutionOrder = true;
        this.controller.executeHandler = this.executeHandler.bind(this);
        this.controller.interruptHandler = this.interruptHandler.bind(this);
        this.statusBarItem = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Right, 100);
        this.statusBarItem.command = 'ppds.selectNotebookEnvironment';

        this.disposables.push(
            vscode.window.onDidChangeActiveNotebookEditor(editor => this.updateStatusBarVisibility(editor)),
            vscode.workspace.onDidOpenNotebookDocument(notebook => {
                if (notebook.notebookType === 'ppdsnb') this.updateStatusBarVisibility(vscode.window.activeNotebookEditor);
            }),
            vscode.workspace.onDidChangeNotebookDocument(event => {
                if (event.notebook.notebookType === 'ppdsnb') {
                    this.syncBinding(this.getState(event.notebook));
                    this.updateStatusBarVisibility(vscode.window.activeNotebookEditor);
                }
            }),
            vscode.workspace.onDidCloseNotebookDocument(notebook => {
                if (notebook.notebookType !== 'ppdsnb') return;
                this.interruptHandler(notebook);
                this.states.delete(notebook.uri.toString());
                for (const cell of notebook.getCells()) this.cellResults.delete(cell.document.uri.toString());
                this.updateStatusBarVisibility(vscode.window.activeNotebookEditor);
            }),
        );
        this.registerAutoSwitchListener();
        this.updateStatusBarVisibility(vscode.window.activeNotebookEditor);
    }

    private getState(notebook: vscode.NotebookDocument): NotebookState {
        const key = notebook.uri.toString();
        let state = this.states.get(key);
        if (!state) {
            state = { notebook, queue: [], processing: false, binding: bindingUrl(notebook) };
            this.states.set(key, state);
        }
        return state;
    }

    private syncBinding(state: NotebookState): void {
        const binding = bindingUrl(state.notebook);
        if (state.binding !== binding) {
            state.binding = binding;
            state.acknowledgement = undefined;
            state.acknowledgementTarget = undefined;
        }
    }

    async selectEnvironment(notebook = vscode.window.activeNotebookEditor?.notebook): Promise<void> {
        if (!notebook || notebook.notebookType !== 'ppdsnb') return;
        try {
            // Capture the originating document before opening asynchronous UI.
            const profile = await this.daemon.authWho();
            const envResult = await this.daemon.envList(undefined, undefined, profileSelector(profile));
            const items = [
                { label: 'Use session default', description: profile.environment?.displayName ?? 'No default selected', detail: profile.environment?.url, apiUrl: undefined as string | undefined, id: undefined as string | undefined },
                ...envResult.environments.map(env => ({
                    label: env.friendlyName, description: env.type ?? 'Unknown', detail: env.apiUrl,
                    apiUrl: env.apiUrl, id: env.environmentId ?? env.id,
                })),
            ];
            const selected = await vscode.window.showQuickPick(items, {
                placeHolder: 'Select Dataverse environment for this notebook', ignoreFocusOut: true,
            });
            if (!selected || notebook.isClosed || this.disposed) return;
            if (selected.apiUrl) this.environmentTypes.set(normalizeEnvironmentUrl(selected.apiUrl), selected.description);
            const edit = new vscode.WorkspaceEdit();
            edit.set(notebook.uri, [vscode.NotebookEdit.updateNotebookMetadata({
                ...notebook.metadata,
                environmentId: selected.id,
                environmentName: selected.apiUrl ? selected.label : undefined,
                environmentUrl: selected.apiUrl ? normalizeEnvironmentUrl(selected.apiUrl) : undefined,
            })]);
            await vscode.workspace.applyEdit(edit);
            this.syncBinding(this.getState(notebook));
            this.updateStatusBarVisibility(vscode.window.activeNotebookEditor);
        } catch (error) {
            void showErrorWithReport(`Failed to select environment: ${error instanceof Error ? error.message : String(error)}`);
        }
    }

    async getNotebookQueryContext(notebook: vscode.NotebookDocument): Promise<NotebookExecutionContext> {
        return this.states.get(notebook.uri.toString())?.active?.context ?? this.resolveNotebookContext(notebook);
    }

    /** Also used by completion and conversion so they never use another notebook's binding. */
    async resolveNotebookContext(notebook: vscode.NotebookDocument, promptIfMissing = false): Promise<NotebookExecutionContext> {
        let requestedUrl = bindingUrl(notebook);
        const profile = await this.daemon.authWho();
        const profileName = profile.name ?? String(profile.index);
        if (!profile.profileIdentity) throw new Error('Notebook isolation requires an updated PPDS daemon. Restart the daemon with this release before running.');
        const sessionDefault = profile.environment?.url
            ? { url: profile.environment.url, name: profile.environment.displayName || profile.environment.url }
            : undefined;
        this.sessionDefault = sessionDefault;
        if (!requestedUrl && !sessionDefault && promptIfMissing) {
            await this.selectEnvironment(notebook);
            requestedUrl = bindingUrl(notebook);
        }
        const effectiveUrl = requestedUrl ?? sessionDefault?.url;
        if (!effectiveUrl) throw new Error('No environment selected. Choose a notebook binding or a session default.');
        const environmentUrl = normalizeEnvironmentUrl(effectiveUrl);
        const environments = await this.daemon.envList(undefined, undefined, profileSelector(profile));
        const environment = environments.environments.find(env => normalizeEnvironmentUrl(env.apiUrl) === environmentUrl);
        const config = await this.daemon.envConfigGet(environmentUrl);
        const defaultMatches = profile.environment?.url && normalizeEnvironmentUrl(profile.environment.url) === environmentUrl;
        const environmentType = config.type || environment?.type
            || (defaultMatches ? profile.environment?.type : undefined) || config.resolvedType || 'Unknown';
        const environmentName = config.label || environment?.friendlyName
            || (defaultMatches ? profile.environment?.displayName : undefined) || environmentUrl;
        this.environmentTypes.set(environmentUrl, environmentType);
        return Object.freeze({
            environmentUrl, environmentName, environmentType, profileName,
            profileIdentity: profile.profileIdentity,
        });
    }

    updateStatusBarVisibility(editor: vscode.NotebookEditor | undefined): void {
        if (editor?.notebook.notebookType !== 'ppdsnb') {
            this.statusBarItem.hide();
            return;
        }
        const notebook = editor.notebook;
        const state = this.states.get(notebook.uri.toString());
        const bound = bindingUrl(notebook);
        const name = typeof notebook.metadata?.environmentName === 'string' ? notebook.metadata.environmentName : bound;
        const type = bound ? this.environmentTypes.get(bound.replace(/\/+$/, '')) ?? 'Unknown' : undefined;
        const selection = bound ? `${name || bound} · ${type}` : `Session default${this.sessionDefault ? `: ${this.sessionDefault.name}` : ''}`;
        const running = state?.active?.context;
        this.statusBarItem.text = `$(database) ${selection}${running ? ` · Running on ${running.environmentName}` : ''}`;
        this.statusBarItem.tooltip = `${bound ?? this.sessionDefault?.url ?? 'No default selected'}\nClick to change this notebook's binding.${running ? `\nCurrent run: ${running.environmentName} · ${running.environmentType}\n${running.environmentUrl}\nBinding changes apply to the next run.` : ''}`;
        this.statusBarItem.show();
    }

    private executeHandler(cells: vscode.NotebookCell[], notebook: vscode.NotebookDocument): Promise<void> {
        if (this.disposed || notebook.isClosed) return Promise.resolve();
        const state = this.getState(notebook);
        return new Promise<void>(complete => {
            state.queue.push({ cells: cells.filter(cell => cell.kind === vscode.NotebookCellKind.Code), complete });
            void this.processQueue(state);
        });
    }

    private ownsRun(state: NotebookState, run: NotebookRun): boolean {
        return !this.shuttingDown && this.states.get(state.notebook.uri.toString()) === state && state.active === run;
    }

    private async processQueue(state: NotebookState): Promise<void> {
        if (state.processing) return;
        state.processing = true;
        try {
            while (state.queue.length && !this.disposed && !state.notebook.isClosed) {
                const pending = state.queue.shift()!;
                if (pending.cells.length === 0) {
                    pending.complete();
                    continue;
                }
                const run: NotebookRun = { id: ++this.runSequence, cancelled: false };
                state.active = run;
                for (const cell of pending.cells) this.cellResults.delete(cell.document.uri.toString());
                try {
                    this.syncBinding(state);
                    const initialBinding = state.binding;
                    run.context = await this.resolveNotebookContext(state.notebook, true);
                    if (!this.ownsRun(state, run) || run.cancelled) continue;
                    const key = JSON.stringify([run.context.profileIdentity, run.context.environmentUrl, run.context.environmentType]);
                    if (state.acknowledgementTarget !== key) state.acknowledgement = undefined;
                    state.acknowledgementTarget = key;
                    const protectedTarget = ['production', 'unknown', ''].includes(run.context.environmentType.toLowerCase());
                    if (protectedTarget && state.acknowledgement !== key) {
                        const answer = await vscode.window.showWarningMessage(
                            `Run this notebook on ${run.context.environmentName} (${run.context.environmentType})?\n${run.context.environmentUrl}`,
                            { modal: true }, 'Run on this environment',
                        );
                        if (answer !== 'Run on this environment' || !this.ownsRun(state, run) || run.cancelled) continue;
                        if (initialBinding === bindingUrl(state.notebook)) state.acknowledgement = key;
                    }
                    this.updateStatusBarVisibility(vscode.window.activeNotebookEditor);
                    for (const [index, cell] of pending.cells.entries()) {
                        if (!this.ownsRun(state, run) || run.cancelled || state.notebook.isClosed) break;
                        const outcome = await this.executeCell(cell, state, run, run.context);
                        if (outcome.stop) {
                            // A declined, refused, failed or cancelled DML cell stops the rest of this run (Run All included).
                            await this.markNotRun(pending.cells.slice(index + 1), state, run, run.context, outcome.stop);
                            break;
                        }
                    }
                } catch (error) {
                    const cell = pending.cells[0];
                    if (cell && this.ownsRun(state, run) && !run.cancelled) {
                        const execution = this.controller.createNotebookCellExecution(cell);
                        execution.start(Date.now());
                        const outputs = run.context ? this.contextOutputs(run.context, new Date().toISOString()) : [];
                        await execution.replaceOutput([...outputs, this.errorOutput(error)]);
                        execution.end(false, Date.now());
                    }
                } finally {
                    if (state.active === run) state.active = undefined;
                    pending.complete();
                    this.updateStatusBarVisibility(vscode.window.activeNotebookEditor);
                }
            }
        } finally {
            state.processing = false;
        }
    }

    private interruptHandler(notebook: vscode.NotebookDocument): void {
        const state = this.states.get(notebook.uri.toString());
        if (!state) return;
        if (state.active) state.active.cancelled = true;
        for (const pending of state.queue.splice(0)) pending.complete();
        for (const entry of this.activeExecutions.values()) {
            if (entry.run === state.active) {
                entry.abort.abort();
                entry.cts.cancel();
            }
        }
    }

    /**
     * Message about a confirmed request whose cell is gone, the same for the PPDS log and the
     * notification, always on one line. Hidden characters and line breaks in names (AC-DML-13) and daemon
     * text, and link syntax anywhere in the message, are shown as <U+XXXX>; a note says so when any were.
     */
    private confirmedRequestMessage({ notebook, context, writeTargets }: WaitingConfirmedRequest, text: ConfirmedRequestText): string {
        const changed = { value: false };
        const line = (value: string): string => visibleLine(unambiguousText(value, changed), changed);
        const where = describeBoundConnection(context.environmentName, context.environmentUrl, line);
        const targets = describePossibleWriteTargets(context.environmentName, writeTargets, line);
        // Line breaks in names and daemon text are already visible: those left only separate the message's own parts.
        const body = text(where, targets, line).replace(/\n/g, ' ');
        const message = withoutLinkSyntax(visibleLine(`PPDS notebook ${line(notebookLabel(notebook))}: ${body}`, changed), changed);
        return changed.value ? `${message} Some characters, such as those that are invisible, reorder text or form links, are shown as <U+XXXX>.` : message;
    }

    /** Why a cell can no longer show its answer. */
    private goneReason(): string {
        return this.shuttingDown ? 'the extension shut down' : 'the notebook was closed';
    }

    /**
     * States the daemon's answer to a confirmed request whose cell is gone, because the notebook was
     * closed or the extension is shutting down. It is always written to the PPDS log, and shown as a
     * notification unless the extension is shutting down: a notification cannot be relied on then.
     * Does nothing when there is no answer yet or it was already reported. `displaying` says that the
     * answer is being written to the cell right now, so whether it was shown is not known.
     */
    private reportUnshownConfirmedAnswer(request: WaitingConfirmedRequest, displaying = false): void {
        const { answer } = request;
        if (!answer || request.answerReported) return;
        request.answerReported = true;
        const gone = displaying ? `${this.goneReason()} while its answer was being displayed` : this.goneReason();
        // The daemon's error is read by the same rules as for an open notebook.
        const message = this.confirmedRequestMessage(request, (where, targets, show) => 'result' in answer
            ? describeUnshownConfirmedResult(answer.result, `It was sent to ${where}; ${gone}${displaying ? '' : ', so its result is not shown'}. ${targets}`, show)
            : describeCancelledConfirmedError(answer.error, `It was sent to ${where}; ${gone}. ${targets}`, show, answer.cancelled));
        try {
            this.log?.warn(message);
        } catch {
            // The log channel may already be closed during shutdown.
        }
        if (!this.shuttingDown) void vscode.window.showWarningMessage(message);
    }

    /**
     * Marks the extension as shutting down and writes one PPDS log line for each confirmed request the
     * daemon has not answered yet, both synchronously. Called when the extension deactivates, before the
     * daemon client stops the daemon: if no answer arrives before the process ends, this line is the only
     * record. The result resolves once each of those requests has settled and its outcome is logged, so
     * the caller must keep the log open until then. Later calls log nothing and return the same result.
     *
     * A request the daemon has answered, but whose answer is still being written to its cell, gets its
     * answer logged here instead. It is not waited for: that write may never finish during shutdown.
     */
    logWaitingConfirmedRequests(): Promise<void> {
        this.shuttingDown = true;
        if (this.shutdownReports) return this.shutdownReports;
        const unsettled = [...this.waitingConfirmed];
        const waitingNow = unsettled.filter(request => !request.answer);
        this.shutdownReports = Promise.all(waitingNow.map(waiting => waiting.reported)).then(() => undefined);
        for (const request of unsettled) this.reportUnshownConfirmedAnswer(request, true);
        for (const waiting of waitingNow) {
            const message = this.confirmedRequestMessage(waiting, (where, targets) => `a confirmed statement sent to ${where} `
                + 'was still waiting for the daemon when the extension shut down. The daemon stops with the extension, so the statement '
                + `may have run fully, partly or not at all. ${targets} Check the data before running it again.`);
            try {
                this.log?.warn(message);
            } catch {
                // The log channel may already be closed.
            }
        }
        return this.shutdownReports;
    }

    private contextOutputs(context: NotebookExecutionContext, executedAt: string): vscode.NotebookCellOutput[] {
        return [new vscode.NotebookCellOutput([vscode.NotebookCellOutputItem.text(
            `${context.environmentName} · ${context.environmentType}\n${context.environmentUrl}\nExecuted ${executedAt}`, 'text/plain',
        )])];
    }

    private errorOutput(error: unknown): vscode.NotebookCellOutput {
        return new vscode.NotebookCellOutput([vscode.NotebookCellOutputItem.error(error instanceof Error ? error : new Error(String(error)))]);
    }

    private async executeCell(cell: vscode.NotebookCell, state: NotebookState, run: NotebookRun, context: NotebookExecutionContext): Promise<CellOutcome> {
        const execution = this.controller.createNotebookCellExecution(cell);
        execution.executionOrder = ++this.executionOrder;
        const startedAt = Date.now();
        const executedAt = new Date(startedAt).toISOString();
        execution.start(startedAt);
        const cellUri = cell.document.uri.toString();
        this.cellResults.delete(cellUri);
        const entry: CellExecutionState = { run, abort: new AbortController(), cts: new CancellationTokenSource() };
        this.activeExecutions.set(cellUri, entry);
        const tokenDisposable = execution.token.onCancellationRequested(() => {
            entry.abort.abort();
            entry.cts.cancel();
        });
        const ownsExecution = (): boolean => this.ownsRun(state, run) && this.activeExecutions.get(cellUri) === entry;
        let waiting: WaitingConfirmedRequest | undefined;
        const writeOutputs = async (outputs: vscode.NotebookCellOutput[]): Promise<void> => {
            if (!ownsExecution()) return;
            const answered = waiting?.answer ? waiting : undefined;
            try {
                await execution.replaceOutput([...this.contextOutputs(context, executedAt), ...outputs]);
            } catch (error) {
                // A cell that went away while the daemon's answer was written to it says nothing about the statement.
                if (!answered || ownsExecution()) throw error;
                this.reportUnshownConfirmedAnswer(answered);
            }
        };
        const writeOutput = (output: vscode.NotebookCellOutput): Promise<void> => writeOutputs([output]);
        const textOutput = (text: string): vscode.NotebookCellOutput =>
            new vscode.NotebookCellOutput([vscode.NotebookCellOutputItem.text(text, 'text/plain')]);
        let success = false;
        /** Set once the daemon has said this cell is DML; any non-success after that stops the run. */
        let isDml = false;
        let confirmedDml = false;
        /** Set while a request of this cell waits for the daemon, so a cancel says at once that it was sent. */
        let awaitingDaemon = false;
        const ask = async <T>(request: () => Promise<T>): Promise<T> => {
            awaitingDaemon = true;
            try {
                return await request();
            } finally {
                awaitingDaemon = false;
            }
        };
        const onAbort = (): void => {
            // A closed notebook has no cell to tell; disposal is excluded by ownsExecution.
            if (awaitingDaemon && !state.notebook.isClosed) void writeOutput(textOutput(confirmedDml ? CANCEL_PENDING_CONFIRMED : CANCEL_PENDING));
        };
        entry.abort.signal.addEventListener('abort', onAbort, { once: true });
        const completed: CellOutcome = {};
        const stopIfDml = (reason: string): CellOutcome => isDml ? { stop: reason } : completed;
        try {
            // Read once: the modal and the confirmed request use exactly this text and this run's context.
            const content = cell.document.getText().trim();
            if (!content) {
                await writeOutput(textOutput('Empty query'));
                success = true;
                return completed;
            }
            const isFetchXml = ['fetchxml', 'xml'].includes(cell.document.languageId) || this.looksLikeFetchXml(content);
            const target = { environmentUrl: context.environmentUrl, profileName: context.profileName, profileIdentity: context.profileIdentity };
            const cancelled = (): boolean => entry.abort.signal.aborted || run.cancelled;
            let result: QueryResultResponse;
            if (isFetchXml) {
                result = await ask(() => this.daemon.queryFetch({ fetchXml: content, ...target }, entry.cts.token));
            } else {
                // Same flow as the Data Explorer: always send unconfirmed safety options so the
                // daemon's DML guard runs; confirm only when the daemon says the statement needs it.
                try {
                    result = await ask(() => this.daemon.querySql({ sql: content, ...target, dmlSafety: { ...UNCONFIRMED_DML_SAFETY } }, entry.cts.token));
                } catch (error) {
                    if (cancelled() || !isDmlConfirmationRequired(error)) throw error;
                    isDml = true;
                    const refusal = await this.awaitDmlConfirmation(content, context, error, entry, cancelled, ownsExecution, writeOutput);
                    if (refusal) return refusal;
                    // One confirmed request for this text and target. A second confirmation-required
                    // answer is not re-prompted; it surfaces as an error below.
                    confirmedDml = true;
                    waiting = trackConfirmedRequest(state.notebook, context, dmlWriteTargetsForDisplay(error));
                    this.waitingConfirmed.add(waiting);
                    try {
                        result = await ask(() => this.daemon.querySql({ sql: content, ...target, dmlSafety: { isConfirmed: true } }, entry.cts.token));
                        waiting.answer = { result };
                    } catch (answer) {
                        waiting.answer = { error: answer, cancelled: cancelled() || !ownsExecution() };
                        throw answer;
                    }
                }
            }
            if (cancelled() && !confirmedDml) {
                await writeOutput(textOutput('Query cancelled'));
                return stopIfDml('an earlier DML cell was cancelled');
            }
            if (!ownsExecution()) {
                // The notebook was closed or the extension is shutting down: the cell is gone, the outcome is still stated.
                if (waiting) this.reportUnshownConfirmedAnswer(waiting);
                return completed;
            }
            this.cellResults.set(cellUri, { result, context, executedAt });
            const table = new vscode.NotebookCellOutput([
                vscode.NotebookCellOutputItem.text(renderResultsHtml(result, context.environmentUrl), 'text/html'),
            ]);
            const dmlFailure = describeDmlFailure(result, { confirmedDml });
            const failureOutputs = dmlFailure ? [this.errorOutput(new Error(dmlFailure))] : [];
            if (cancelled()) {
                // The confirmed request had already been answered: keep what came back.
                await writeOutputs([textOutput(`${SUBMITTED_THEN_CANCELLED} The daemon's response is shown below.`), ...failureOutputs, table]);
                return { stop: 'an earlier DML cell was cancelled after it was submitted' };
            }
            await writeOutputs([...failureOutputs, table]);
            success = result.success && !dmlFailure;
            if (dmlFailure) return { stop: 'rows failed in an earlier DML cell' };
            if (!success) return stopIfDml('an earlier DML cell did not succeed');
        } catch (error) {
            if (waiting && !ownsExecution()) {
                // The notebook was closed or the extension is shutting down (both cancel the request). What is
                // reported is the daemon's answer, not `error`, which can also come from the cell.
                this.reportUnshownConfirmedAnswer(waiting);
                return stopIfDml('an earlier DML cell was cancelled');
            }
            if (entry.abort.signal.aborted || run.cancelled) {
                // The daemon's answer is read: it can show the confirmed request was rejected before execution.
                await writeOutput(textOutput(confirmedDml ? describeCancelledConfirmedError(error) : 'Query cancelled'));
                return stopIfDml('an earlier DML cell was cancelled');
            }
            if (!ownsExecution()) return completed;
            const refusal = dmlRefusalMessage(error);
            if (refusal) {
                await writeOutput(this.errorOutput(new Error(refusal)));
                return { stop: 'the DML safety guard refused an earlier cell' };
            }
            if (isAuthError(error)) {
                // Name/index may have been reused since this run captured its profile.
                // Recovery must never invalidate whichever profile now owns that alias.
                const message = error instanceof Error ? error.message : String(error);
                await writeOutput(this.errorOutput(new Error(
                    `${message}\nAuthentication failed for the profile captured by this run (${context.profileName}) on ${context.environmentName}. Confirm the intended profile in PPDS Profiles, re-authenticate it, then run the cell again.`
                    + (confirmedDml && dmlMayHaveApplied(error) ? `\n${SUBMITTED_MAY_HAVE_APPLIED}` : ''),
                )));
                return stopIfDml('an earlier DML cell failed');
            }
            await writeOutputs([this.errorOutput(error), ...(confirmedDml && dmlMayHaveApplied(error) ? [textOutput(SUBMITTED_MAY_HAVE_APPLIED)] : [])]);
            return stopIfDml('an earlier DML cell failed');
        } finally {
            // Any report of the confirmed answer has been written by now: shutdown may close the log.
            if (waiting) {
                this.waitingConfirmed.delete(waiting);
                waiting.markReported();
            }
            entry.abort.signal.removeEventListener('abort', onAbort);
            if (this.activeExecutions.get(cellUri) === entry) this.activeExecutions.delete(cellUri);
            tokenDisposable.dispose();
            entry.cts.dispose();
            execution.end(success, Date.now());
        }
        return completed;
    }

    /**
     * Shows the DML confirmation for `content` on `context`. Resolves undefined only when the user
     * chose Execute Anyway and the execution is still owned and not cancelled; otherwise the outcome.
     */
    private async awaitDmlConfirmation(
        content: string, context: NotebookExecutionContext, error: unknown, entry: CellExecutionState,
        cancelled: () => boolean, ownsExecution: () => boolean, write: (output: vscode.NotebookCellOutput) => Promise<void>,
    ): Promise<CellOutcome | undefined> {
        const text = (value: string): vscode.NotebookCellOutput => new vscode.NotebookCellOutput([vscode.NotebookCellOutputItem.text(value, 'text/plain')]);
        if (!ownsExecution()) return {};
        await write(text('Waiting for DML confirmation…'));
        const options = { serverMessage: dmlServerMessage(error), writeTargets: dmlWriteTargets(error), signal: entry.abort.signal };
        const answer = await confirmDmlExecution(content, context, options);
        if (cancelled() || answer.kind === 'aborted') {
            await write(text('Query cancelled. No records were changed.'));
            return { stop: 'an earlier DML cell was cancelled' };
        }
        if (!ownsExecution()) return {};
        if (answer.kind === 'confirmed') return undefined;
        await write(answer.kind === 'declined' ? text(answer.message) : this.errorOutput(new Error(answer.message)));
        return { stop: answer.kind === 'declined' ? 'a DML confirmation in an earlier cell was declined' : 'the DML confirmation in an earlier cell could not be completed' };
    }

    /**
     * Marks the cells a run did not reach after a DML cell stopped it. Each cell is checked
     * for ownership on its own, always ends its execution, and a failure on one cell is
     * contained to that cell (it never reaches the run's generic error handler).
     */
    private async markNotRun(
        cells: readonly vscode.NotebookCell[], state: NotebookState, run: NotebookRun, context: NotebookExecutionContext, reason: string,
    ): Promise<void> {
        const executedAt = new Date().toISOString();
        for (const cell of cells) {
            if (!this.ownsRun(state, run) || run.cancelled || state.notebook.isClosed) return;
            this.cellResults.delete(cell.document.uri.toString());
            let execution: vscode.NotebookCellExecution | undefined;
            try {
                execution = this.controller.createNotebookCellExecution(cell);
                execution.start(Date.now());
                await execution.replaceOutput([...this.contextOutputs(context, executedAt), new vscode.NotebookCellOutput([
                    vscode.NotebookCellOutputItem.text(`Not run: this run stopped because ${reason}.`, 'text/plain'),
                ])]);
            } catch {
                // The cell left the notebook or the notebook is closing; nothing to mark.
            } finally {
                try {
                    execution?.end(false, Date.now());
                } catch {
                    // Already ended by VS Code (cell removed).
                }
            }
        }
    }

    private looksLikeFetchXml(content: string): boolean {
        const trimmed = content.trimStart().toLowerCase();
        return trimmed.startsWith('<fetch') || trimmed.startsWith('<?xml');
    }
    // ========== AUTO LANGUAGE SWITCHING ==========

    private autoSwitchTimer: ReturnType<typeof setTimeout> | undefined;
    private static readonly AUTO_SWITCH_DEBOUNCE_MS = 100;

    private registerAutoSwitchListener(): void {
        this.disposables.push(
            vscode.workspace.onDidChangeTextDocument(event => {
                if (event.document.uri.scheme !== 'vscode-notebook-cell') return;

                const notebook = vscode.workspace.notebookDocuments.find(
                    nb => nb.notebookType === 'ppdsnb' &&
                          nb.getCells().some(c => c.document.uri.toString() === event.document.uri.toString())
                );
                if (!notebook) return;

                const content = event.document.getText().trim();
                if (!content) return;

                let contentToAnalyze: string;
                if (event.contentChanges.length === 1) {
                    const change = event.contentChanges[0];
                    if (change && change.text.length > AUTO_SWITCH_THRESHOLD && change.text.trim().length > 0) {
                        contentToAnalyze = change.text.trim();
                    } else if (content.length <= AUTO_SWITCH_THRESHOLD) {
                        contentToAnalyze = content;
                    } else {
                        return;
                    }
                } else if (content.length <= AUTO_SWITCH_THRESHOLD) {
                    contentToAnalyze = content;
                } else {
                    return;
                }

                const currentLanguage = event.document.languageId;
                // Heuristic: content starting with '<' is likely FetchXML.
                // May misfire for SQL with leading comments, but user can manually toggle.
                const shouldBeFetchXml = contentToAnalyze.charAt(0) === '<';

                const targetLanguage = shouldBeFetchXml ? 'fetchxml' : 'sql';
                if (currentLanguage === targetLanguage) return;

                // Debounce to avoid flicker during rapid typing
                clearTimeout(this.autoSwitchTimer);
                this.autoSwitchTimer = setTimeout(() => {
                    void vscode.languages.setTextDocumentLanguage(event.document, targetLanguage);
                }, DataverseNotebookController.AUTO_SWITCH_DEBOUNCE_MS);
            })
        );
    }

    // ========== EXPORT SUPPORT ==========

    getCellResults(cellUri: string): QueryResultResponse | undefined {
        return this.cellResults.get(cellUri)?.result;
    }

    getCellExecutionContext(cellUri: string): { context: NotebookExecutionContext; executedAt: string } | undefined {
        const cached = this.cellResults.get(cellUri);
        return cached ? { context: cached.context, executedAt: cached.executedAt } : undefined;
    }

    hasCellResults(cellUri: string): boolean {
        return this.cellResults.has(cellUri);
    }

    // ========== DISPOSAL ==========

    dispose(): void {
        this.disposed = true;
        this.shuttingDown = true;
        for (const state of this.states.values()) this.interruptHandler(state.notebook);
        this.states.clear();
        this.environmentTypes.clear();
        clearTimeout(this.autoSwitchTimer);
        this.cellResults.clear();
        this.controller.dispose();
        this.statusBarItem.dispose();
        for (const d of this.disposables) d.dispose();
    }
}
