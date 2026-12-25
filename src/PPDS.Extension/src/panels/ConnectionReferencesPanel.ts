import * as vscode from 'vscode';
import { CancellationTokenSource } from 'vscode-jsonrpc/node';

import type { DaemonClient } from '../daemonClient.js';
import { describeWriteError, sendWrite } from '../utils/confirmedWrite.js';
import type { SyncStatisticsDto } from '../types.js';
import { handleAuthError } from '../utils/errorUtils.js';
import { showErrorWithReport } from '../utils/errorNotify.js';
import { buildMakerUrl } from '../commands/browserCommands.js';

import { WebviewPanelBase } from './WebviewPanelBase.js';
import { getNonce } from './webviewUtils.js';
import { getEnvironmentPickerHtml } from './environmentPicker.js';
import type { ConnectionReferencesPanelWebviewToHost, ConnectionReferencesPanelHostToWebview } from './webview/shared/message-types.js';
import { assertNever } from './webview/shared/assert-never.js';

/** Default Solution GUID — always present in every environment. */
const DEFAULT_SOLUTION_ID = 'fd140aaf-4df4-11dd-bd17-0019b9312238';

const SYNC_TIMEOUT_MS = 60_000;

export class ConnectionReferencesPanel extends WebviewPanelBase<ConnectionReferencesPanelWebviewToHost, ConnectionReferencesPanelHostToWebview> {
    private static instances: ConnectionReferencesPanel[] = [];
    private static nextId = 1;
    private readonly panelId: number;

    private static readonly MAX_PANELS = 5;

    protected readonly panelLabel = 'Connection References';

    /** Current solution filter (CR-09: defaults to Default Solution GUID). */
    private solutionFilter: string | null = DEFAULT_SOLUTION_ID;
    /** Include inactive CRs (V-16). */
    private includeInactive = false;
    /** AbortController for cancelling in-flight list requests (CR-11). */
    private _loadAbortController: AbortController | null = null;

    /**
     * Returns the number of open ConnectionReferencesPanel instances.
     * Used by diagnostic commands for panel state inspection.
     */
    static get instanceCount(): number {
        return ConnectionReferencesPanel.instances.length;
    }

    static show(extensionUri: vscode.Uri, daemon: DaemonClient, envUrl?: string, envDisplayName?: string, profileName?: string): ConnectionReferencesPanel | undefined {
        if (ConnectionReferencesPanel.instances.length >= ConnectionReferencesPanel.MAX_PANELS) {
            return ConnectionReferencesPanel.showOpenPanel(ConnectionReferencesPanel.instances, envUrl, envDisplayName, profileName);
        }
        const panel = new ConnectionReferencesPanel(extensionUri, daemon, envUrl, envDisplayName, profileName);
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

        this.panelId = ConnectionReferencesPanel.nextId++;
        ConnectionReferencesPanel.instances.push(this);

        const panel = vscode.window.createWebviewPanel(
            'ppds.connectionReferences',
            `Connection References #${this.panelId}`,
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

    protected async handleMessage(message: ConnectionReferencesPanelWebviewToHost): Promise<void> {
        switch (message.command) {
            case 'ready':
                await this.initializePanel(this.daemon, this.panelId, ConnectionReferencesPanel.instances.length > 1);
                break;
            case 'refresh':
                await this.loadConnectionReferences();
                break;
            case 'selectReference':
                await this.loadConnectionReferenceDetail(message.logicalName);
                break;
            case 'getDetail':
                await this.loadConnectionReferenceDetail(message.logicalName);
                break;
            case 'analyze':
                await this.runAnalysis();
                break;
            case 'filterBySolution':
                this.solutionFilter = message.solutionId;
                this.abortPendingLoad();
                await this.loadConnectionReferences();
                break;
            case 'setIncludeInactive':
                this.includeInactive = message.includeInactive;
                this.abortPendingLoad();
                await this.loadConnectionReferences();
                break;
            case 'requestSolutionList':
                await this.loadSolutionList();
                break;
            case 'requestEnvironmentList':
                await this.handleEnvironmentPickerClick(this.daemon, this.panelId, ConnectionReferencesPanel.instances.length > 1);
                break;
            case 'openInMaker':
                await this.openInMaker();
                break;
            case 'openFlowInMaker':
                await vscode.env.openExternal(vscode.Uri.parse(message.url));
                break;
            case 'syncDeploymentSettings':
                await this.syncDeploymentSettings();
                break;
            case 'requestConnections':
                await this.loadConnectionsForPicker(message.logicalName, message.connectorId);
                break;
            case 'bindConnection':
                await this.bindConnection(message.logicalName, message.connectionId);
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

    /** Cancel any in-flight list request (CR-11). */
    private abortPendingLoad(): void {
        if (this._loadAbortController) {
            this._loadAbortController.abort();
            this._loadAbortController = null;
        }
    }

    protected override onDaemonReconnected(): void {
        void this.loadConnectionReferences();
    }

    override dispose(): void {
        this.abortPendingLoad();
        const idx = ConnectionReferencesPanel.instances.indexOf(this);
        if (idx >= 0) ConnectionReferencesPanel.instances.splice(idx, 1);
        super.dispose();
    }

    protected override async onInitialized(): Promise<void> {
        await this.loadConnectionReferences();
    }

    protected override showLoading(): void {
        // The chosen solution belongs to the previous environment. The default one has the same id everywhere (CR-09).
        this.solutionFilter = DEFAULT_SOLUTION_ID;
        super.showLoading();
    }

    protected override async onEnvironmentChanged(): Promise<void> {
        void this.loadSolutionList();
        await this.loadConnectionReferences();
    }

    private async loadConnectionReferences(isRetry = false): Promise<void> {
        // CR-11: abort any previous in-flight request
        this.abortPendingLoad();
        this._loadAbortController = new AbortController();
        const signal = this._loadAbortController.signal;
        const isCurrent = this.beginRequest('list');

        try {
            this.postMessage({ command: 'loading' });
            const result = await this.daemon.connectionReferencesList(
                this.solutionFilter ?? undefined,
                this.environmentUrl,
                this.includeInactive,
                this.profileName,
            );

            // Drop the result if the request was aborted or the environment changed meanwhile
            if (signal.aborted || !isCurrent()) return;

            this.postMessage({
                command: 'connectionReferencesLoaded',
                references: result.references.map(r => ({
                    logicalName: r.logicalName,
                    displayName: r.displayName,
                    connectorId: r.connectorId,
                    connectionId: r.connectionId,
                    isManaged: r.isManaged,
                    modifiedOn: r.modifiedOn,
                    connectionStatus: r.connectionStatus,
                    connectorDisplayName: r.connectorDisplayName,
                    // CR-05: flag unbound CRs as health warnings
                    hasHealthWarning: !r.connectionId || r.connectionStatus?.toLowerCase() === 'error',
                })),
                totalCount: result.totalCount ?? result.references.length,
                filtersApplied: result.filtersApplied ?? [],
                connectionStatusError: result.connectionStatusError,
            });
        } catch (error) {
            if (signal.aborted || !isCurrent()) return;
            const msg = error instanceof Error ? error.message : String(error);

            if (await handleAuthError(this.daemon, error, isRetry, () => this.loadConnectionReferences(true), this.profileName)) {
                return;
            }
            if (!isCurrent()) return;

            this.postMessage({ command: 'error', message: msg });
        }
    }

    private async loadConnectionReferenceDetail(logicalName: string): Promise<void> {
        const isCurrent = this.beginRequest(`detail:${logicalName}`); // Several rows can be open.
        try {
            const result = await this.daemon.connectionReferencesGet(logicalName, this.environmentUrl, this.profileName);
            if (!isCurrent()) return;
            const ref = result.reference;
            this.postMessage({
                command: 'connectionReferenceDetailLoaded',
                environmentId: this.environmentId,
                detail: {
                    logicalName: ref.logicalName,
                    displayName: ref.displayName,
                    connectorId: ref.connectorId,
                    connectionId: ref.connectionId,
                    isManaged: ref.isManaged,
                    modifiedOn: ref.modifiedOn,
                    connectionStatus: ref.connectionStatus,
                    connectorDisplayName: ref.connectorDisplayName,
                    description: ref.description,
                    isBound: ref.isBound,
                    createdOn: ref.createdOn,
                    flows: ref.flows.map(f => ({
                        flowId: f.flowId,
                        uniqueName: f.uniqueName,
                        displayName: f.displayName,
                        state: f.state,
                    })),
                    connectionOwner: ref.connectionOwner,
                    connectionIsShared: ref.connectionIsShared,
                    connectionStatusError: result.connectionStatusError,
                    // Propagate flow count to the detail DTO for status colum update
                    flowCount: ref.flows.length,
                    hasHealthWarning: !ref.isBound || ref.connectionStatus?.toLowerCase() === 'error',
                },
            });
        } catch (error) {
            if (!isCurrent()) return;
            const msg = error instanceof Error ? error.message : String(error);
            this.postMessage({ command: 'error', message: `Failed to load detail: ${msg}` });
        }
    }

    private async runAnalysis(): Promise<void> {
        const isCurrent = this.beginRequest('list'); // The analysis takes the place of the list.
        try {
            this.postMessage({ command: 'loading' });
            const result = await this.daemon.connectionReferencesAnalyze(this.environmentUrl, this.profileName);
            if (!isCurrent()) return;
            this.postMessage({
                command: 'analyzeResult',
                result: {
                    orphanedReferences: result.orphanedReferences.map(r => ({
                        logicalName: r.logicalName,
                        displayName: r.displayName,
                        connectorId: r.connectorId,
                    })),
                    orphanedFlows: result.orphanedFlows.map(f => ({
                        uniqueName: f.uniqueName,
                        displayName: f.displayName,
                        missingReference: f.missingReference,
                    })),
                    totalReferences: result.totalReferences,
                    totalFlows: result.totalFlows,
                },
            });
        } catch (error) {
            if (!isCurrent()) return;
            const msg = error instanceof Error ? error.message : String(error);
            this.postMessage({ command: 'error', message: `Analysis failed: ${msg}` });
        }
    }

    private async loadSolutionList(): Promise<void> {
        const isCurrent = this.beginRequest('solutionList');
        try {
            const result = await this.daemon.solutionsList(undefined, false, this.environmentUrl, undefined, this.profileName);
            if (!isCurrent()) return;
            this.postMessage({
                command: 'solutionListLoaded',
                solutions: result.solutions.map(s => ({
                    id: s.id,
                    uniqueName: s.uniqueName,
                    friendlyName: s.friendlyName,
                })),
                selectedSolutionId: this.solutionFilter,
            });
        } catch (error) {
            if (!isCurrent()) return;
            const msg = error instanceof Error ? error.message : String(error);
            this.postMessage({ command: 'error', message: `Failed to load solutions: ${msg}` });
        }
    }

    private async syncDeploymentSettings(): Promise<void> {
        const counts = (c: SyncStatisticsDto): string => `+${c.added} -${c.removed} =${c.preserved}`;
        // The user can pick another environment before the file is chosen. The sync is for the one it was started on.
        const { solutionFilter, environmentUrl, profileName } = this;
        const environment = this.environmentDisplayName ?? environmentUrl;
        if (!solutionFilter) {
            vscode.window.showWarningMessage('Please select a solution before syncing deployment settings.');
            return;
        }

        const defaultUri = vscode.workspace.workspaceFolders?.[0]?.uri;
        const uri = await vscode.window.showSaveDialog({
            defaultUri: defaultUri ? vscode.Uri.joinPath(defaultUri, 'deployment-settings.json') : undefined,
            filters: { 'JSON Files': ['json'] },
            title: 'Sync Deployment Settings \u2014 Save To',
        });

        if (!uri) return;

        const cts = new CancellationTokenSource();
        const timeout = setTimeout(() => cts.cancel(), SYNC_TIMEOUT_MS);

        try {
            const result = await vscode.window.withProgress(
                {
                    location: vscode.ProgressLocation.Notification,
                    title: `Syncing deployment settings of ${environment}…`,
                    cancellable: true,
                },
                async (_progress, progressToken) => {
                    const tokenDisposable = progressToken.onCancellationRequested(() => cts.cancel());
                    try {
                        return await this.daemon.environmentVariablesSyncDeploymentSettings(
                            solutionFilter,
                            uri.fsPath,
                            environmentUrl,
                            profileName,
                            cts.token,
                        );
                    } finally {
                        tokenDisposable.dispose();
                    }
                },
            );

            this.postMessage({
                command: 'syncEnded',
                text: `Sync of ${environment} complete.  Env vars: ${counts(result.environmentVariables)}  Connection refs: ${counts(result.connectionReferences)}`,
            });
        } catch (error) {
            if (cts.token.isCancellationRequested) {
                this.postMessage({ command: 'syncEnded', text: `Sync of ${environment} cancelled: it timed out or you cancelled it.` });
                return;
            }
            const msg = error instanceof Error ? error.message : String(error);
            this.postMessage({ command: 'syncEnded', text: `Sync of ${environment} failed: ${msg}` });
        } finally {
            clearTimeout(timeout);
            cts.dispose();
        }
    }

    private async loadConnectionsForPicker(logicalName: string, connectorId: string | null): Promise<void> {
        const isCurrent = this.beginRequest('connections');
        try {
            const result = await this.daemon.connectionsList(
                connectorId ?? undefined,
                this.environmentUrl,
                this.profileName,
            );
            if (!isCurrent()) return;
            this.postMessage({
                command: 'connectionsLoaded',
                logicalName,
                connections: result.connections.map(c => ({
                    connectionId: c.connectionId,
                    displayName: c.displayName,
                    connectorId: c.connectorId,
                    connectorDisplayName: c.connectorDisplayName,
                    status: c.status,
                    isShared: c.isShared,
                    createdBy: c.createdBy,
                })),
            });
        } catch (error) {
            if (!isCurrent()) return;
            const msg = error instanceof Error ? error.message : String(error);
            // Shown inside the open picker, which would otherwise stay on its loading state (#1827).
            this.postMessage({ command: 'connectionsLoadFailed', logicalName, message: `Failed to load connections: ${msg}` });
        }
    }

    private async bindConnection(logicalName: string, connectionId: string | null): Promise<void> {
        const sameEnvironment = this.captureEnvironment();
        const target = this.writeTarget();
        const environment = target.environmentName;
        try {
            const result = await sendWrite(
                target,
                connectionId ? `Bind a connection to ${logicalName}?` : `Clear the connection of ${logicalName}?`,
                connectionId ? 'Bind' : 'Clear',
                confirm => this.daemon.connectionReferencesBind(logicalName, connectionId, target.environmentUrl, target.profileName, confirm),
            );
            if (result === 'cancelled') {
                if (sameEnvironment()) this.postMessage({ command: 'bindCancelled' });
                return;
            }
            const ref = result.reference;
            if (!sameEnvironment()) {
                // The page shows another environment, which may have a reference with this name too.
                void vscode.window.showInformationMessage(`Connection ${ref.isBound ? 'bound to' : 'cleared on'} ${ref.logicalName} in ${environment}.`);
                return;
            }
            this.postMessage({
                command: 'connectionBound',
                environmentId: this.environmentId,
                detail: {
                    logicalName: ref.logicalName,
                    displayName: ref.displayName,
                    connectorId: ref.connectorId,
                    connectionId: ref.connectionId,
                    isManaged: ref.isManaged,
                    modifiedOn: ref.modifiedOn,
                    connectionStatus: ref.connectionStatus,
                    connectorDisplayName: ref.connectorDisplayName,
                    description: ref.description,
                    isBound: ref.isBound,
                    createdOn: ref.createdOn,
                    flows: ref.flows.map(f => ({
                        flowId: f.flowId,
                        uniqueName: f.uniqueName,
                        displayName: f.displayName,
                        state: f.state,
                    })),
                    connectionOwner: ref.connectionOwner,
                    connectionIsShared: ref.connectionIsShared,
                    flowCount: ref.flows.length,
                    hasHealthWarning: !ref.isBound || ref.connectionStatus?.toLowerCase() === 'error',
                },
            });
        } catch (error) {
            const msg = describeWriteError(error);
            if (!sameEnvironment()) {
                void showErrorWithReport(`Failed to bind a connection to ${logicalName} in ${environment}: ${msg}`);
                return;
            }
            this.postMessage({ command: 'error', message: `Failed to bind connection: ${msg}` });
        }
    }

    private async openInMaker(): Promise<void> {
        if (this.environmentId) {
            const url = buildMakerUrl(this.environmentId, '/connections');
            await vscode.env.openExternal(vscode.Uri.parse(url));
        } else {
            vscode.window.showInformationMessage('Environment ID not available \u2014 cannot open Maker Portal.');
        }
    }

    getHtmlContent(webview: vscode.Webview): string {
        const toolkitUri = webview.asWebviewUri(
            vscode.Uri.joinPath(this.extensionUri, 'node_modules', '@vscode', 'webview-ui-toolkit', 'dist', 'toolkit.min.js')
        ).toString();
        const panelJsUri = webview.asWebviewUri(
            vscode.Uri.joinPath(this.extensionUri, 'dist', 'connection-references-panel.js')
        ).toString();
        const panelCssUri = webview.asWebviewUri(
            vscode.Uri.joinPath(this.extensionUri, 'dist', 'connection-references-panel.css')
        ).toString();
        const nonce = getNonce();

        return `<!DOCTYPE html>
<html lang="en">
<head>
    <meta charset="UTF-8">
    <!-- 'unsafe-inline' is required by @vscode/webview-ui-toolkit for dynamic styles -->
    <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src ${webview.cspSource} 'unsafe-inline'; script-src 'nonce-${nonce}'; font-src ${webview.cspSource};">
    <meta name="viewport" content="width=device-width, initial-scale=1.0">
    <link rel="stylesheet" href="${panelCssUri}">
    <script type="module" nonce="${nonce}" src="${toolkitUri}"></script>
</head>
<body>

<div id="reconnect-banner" style="display:none; background: var(--vscode-inputValidation-infoBackground, #063b49); color: var(--vscode-foreground); padding: 6px 12px; text-align: center; font-size: 12px;">
    Connection restored. Data may be stale. <a href="#" id="reconnect-refresh" style="color: var(--vscode-textLink-foreground);">Refresh</a>
</div>

<div class="toolbar">
    <vscode-button id="refresh-btn" appearance="secondary" title="Refresh connection references">Refresh</vscode-button>
    <vscode-button id="analyze-btn" appearance="secondary" title="Analyze orphaned references">Analyze</vscode-button>
    <vscode-button id="sync-btn" appearance="secondary" title="Sync deployment settings for connection references">Sync Deployment Settings</vscode-button>
    <vscode-button id="maker-btn" appearance="secondary" title="Open Connections in Maker Portal">Maker Portal</vscode-button>
    <span class="toolbar-spacer"></span>
    <input id="search-input" type="text" placeholder="Search connection references..." class="toolbar-search" />
    <div id="solution-filter-container" class="solution-filter-container"></div>
    <div class="toolbar-segmented" id="inactive-toggle" title="Active = enabled in Dataverse (statecode 0). 'All' includes deactivated references.">
        <button class="seg-btn seg-active" id="seg-active" data-value="active" title="Show only enabled connection references">Active Only</button>
        <button class="seg-btn" id="seg-all" data-value="all" title="Include deactivated connection references">All</button>
    </div>
    ${getEnvironmentPickerHtml()}
</div>

<div id="connection-status-error" role="status" style="display:none; background: var(--vscode-inputValidation-warningBackground, #352a05); border-bottom: 1px solid var(--vscode-inputValidation-warningBorder, #b89500); color: var(--vscode-foreground); padding: 6px 12px; font-size: 12px;"></div>

<div class="content" id="content">
    <div class="empty-state" id="empty-state">Loading connection references...</div>
</div>

<div class="status-bar">
    <span id="status-text">Loading...</span>
</div>

<script nonce="${nonce}" src="${panelJsUri}"></script>
</body>
</html>`;
    }
}
