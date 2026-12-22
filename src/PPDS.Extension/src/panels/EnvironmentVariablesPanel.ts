import * as vscode from 'vscode';
import { CancellationTokenSource } from 'vscode-jsonrpc/node';

import type { DaemonClient } from '../daemonClient.js';
import { describeWriteError, sendWrite } from '../utils/confirmedWrite.js';
import type { SyncStatisticsDto } from '../types.js';
import { handleAuthError } from '../utils/errorUtils.js';
import { buildMakerUrl } from '../commands/browserCommands.js';

import { WebviewPanelBase } from './WebviewPanelBase.js';
import { getNonce } from './webviewUtils.js';
import { getEnvironmentPickerHtml } from './environmentPicker.js';
import type { EnvironmentVariablesPanelWebviewToHost, EnvironmentVariablesPanelHostToWebview } from './webview/shared/message-types.js';
import { assertNever } from './webview/shared/assert-never.js';

const SYNC_TIMEOUT_MS = 60_000;

const REMEMBERED_SOLUTION_KEY = 'ppds.environmentVariables.solutionFilter';

export class EnvironmentVariablesPanel extends WebviewPanelBase<EnvironmentVariablesPanelWebviewToHost, EnvironmentVariablesPanelHostToWebview> {
    private static instances: EnvironmentVariablesPanel[] = [];
    private static nextId = 1;
    private readonly panelId: number;

    private static readonly MAX_PANELS = 5;

    protected readonly panelLabel = 'Environment Variables';

    private solutionFilter: string | null = null;
    private includeInactive = false;

    /**
     * Returns the number of open EnvironmentVariablesPanel instances.
     * Used by diagnostic commands for panel state inspection.
     */
    static get instanceCount(): number {
        return EnvironmentVariablesPanel.instances.length;
    }

    static show(extensionUri: vscode.Uri, daemon: DaemonClient, context: vscode.ExtensionContext, envUrl?: string, envDisplayName?: string, profileName?: string): EnvironmentVariablesPanel | undefined {
        if (EnvironmentVariablesPanel.instances.length >= EnvironmentVariablesPanel.MAX_PANELS) {
            return EnvironmentVariablesPanel.showOpenPanel(EnvironmentVariablesPanel.instances, envUrl, envDisplayName, profileName);
        }
        const panel = new EnvironmentVariablesPanel(extensionUri, daemon, context, envUrl, envDisplayName, profileName);
        return panel;
    }

    private constructor(
        private readonly extensionUri: vscode.Uri,
        private readonly daemon: DaemonClient,
        private readonly context: vscode.ExtensionContext,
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

        this.panelId = EnvironmentVariablesPanel.nextId++;
        EnvironmentVariablesPanel.instances.push(this);

        const panel = vscode.window.createWebviewPanel(
            'ppds.environmentVariables',
            `Environment Variables #${this.panelId}`,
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

    protected async handleMessage(message: EnvironmentVariablesPanelWebviewToHost): Promise<void> {
        switch (message.command) {
            case 'ready':
                await this.initializePanel(this.daemon, this.panelId, EnvironmentVariablesPanel.instances.length > 1);
                break;
            case 'refresh':
                await this.loadEnvironmentVariables();
                break;
            case 'selectVariable':
                await this.loadEnvironmentVariableDetail(message.schemaName);
                break;
            case 'editVariable':
                await this.startEditVariable(message.schemaName);
                break;
            case 'saveVariable':
                await this.saveEnvironmentVariable(message.schemaName, message.value);
                break;
            case 'filterBySolution':
                this.solutionFilter = message.solutionId;
                this.rememberSolution();
                await this.loadEnvironmentVariables();
                break;
            case 'requestSolutionList':
                await this.loadSolutionList();
                break;
            case 'exportDeploymentSettings':
                await this.exportDeploymentSettings();
                break;
            case 'syncDeploymentSettings':
                await this.syncDeploymentSettings();
                break;
            case 'setIncludeInactive':
                this.includeInactive = message.includeInactive;
                await this.loadEnvironmentVariables();
                break;
            case 'requestEnvironmentList':
                await this.handleEnvironmentPickerClick(this.daemon, this.panelId, EnvironmentVariablesPanel.instances.length > 1);
                break;
            case 'openInMaker':
                await this.openInMaker();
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

    protected override onDaemonReconnected(): void {
        void this.loadEnvironmentVariables();
    }

    override dispose(): void {
        const idx = EnvironmentVariablesPanel.instances.indexOf(this);
        if (idx >= 0) EnvironmentVariablesPanel.instances.splice(idx, 1);
        super.dispose();
    }

    protected override async onInitialized(): Promise<void> {
        // A solution id means something only in the environment it was chosen in.
        const remembered = this.context.globalState.get<{ environmentUrl?: string; solutionId?: string } | string | null>(REMEMBERED_SOLUTION_KEY, null);
        if (remembered && typeof remembered === 'object' && remembered.solutionId && remembered.environmentUrl === this.environmentUrl) {
            this.solutionFilter = remembered.solutionId;
            void this.loadSolutionList(); // The picker must show the solution the list is filtered by.
        }
        await this.loadEnvironmentVariables();
    }

    private rememberSolution(): void {
        void this.context.globalState.update(REMEMBERED_SOLUTION_KEY,
            this.solutionFilter ? { environmentUrl: this.environmentUrl, solutionId: this.solutionFilter } : null);
    }

    protected override showLoading(): void {
        // The chosen solution belongs to the previous environment.
        this.solutionFilter = null;
        this.rememberSolution();
        super.showLoading();
    }

    protected override async onEnvironmentChanged(): Promise<void> {
        void this.loadSolutionList();
        await this.loadEnvironmentVariables();
    }

    private async loadEnvironmentVariables(isRetry = false): Promise<void> {
        const isCurrent = this.beginRequest('list');
        try {
            this.postMessage({ command: 'loading' });
            const result = await this.daemon.environmentVariablesList(
                this.solutionFilter ?? undefined,
                this.environmentUrl,
                this.includeInactive,
                this.profileName,
            );
            if (!isCurrent()) return;

            this.postMessage({
                command: 'environmentVariablesLoaded',
                variables: result.variables.map(v => ({
                    schemaName: v.schemaName,
                    displayName: v.displayName,
                    type: v.type,
                    defaultValue: v.defaultValue,
                    currentValue: v.currentValue,
                    isManaged: v.isManaged,
                    isRequired: v.isRequired,
                    modifiedOn: v.modifiedOn,
                    hasOverride: v.hasOverride,
                    isMissing: v.isMissing,
                })),
                totalCount: result.totalCount,
                filtersApplied: result.filtersApplied ?? [],
            });
        } catch (error) {
            if (!isCurrent()) return;
            const msg = error instanceof Error ? error.message : String(error);

            if (await handleAuthError(this.daemon, error, isRetry, () => this.loadEnvironmentVariables(true), this.profileName)) {
                return;
            }
            if (!isCurrent()) return;

            this.postMessage({ command: 'error', message: msg });
        }
    }

    private async loadEnvironmentVariableDetail(schemaName: string): Promise<void> {
        const isCurrent = this.beginRequest('detail');
        try {
            const result = await this.daemon.environmentVariablesGet(schemaName, this.environmentUrl, this.profileName);
            if (!isCurrent()) return;
            const v = result.variable;
            this.postMessage({
                command: 'environmentVariableDetailLoaded',
                detail: {
                    schemaName: v.schemaName,
                    displayName: v.displayName,
                    type: v.type,
                    defaultValue: v.defaultValue,
                    currentValue: v.currentValue,
                    isManaged: v.isManaged,
                    isRequired: v.isRequired,
                    modifiedOn: v.modifiedOn,
                    hasOverride: v.hasOverride,
                    isMissing: v.isMissing,
                    description: v.description,
                    createdOn: v.createdOn,
                },
            });
        } catch (error) {
            if (!isCurrent()) return;
            const msg = error instanceof Error ? error.message : String(error);
            this.postMessage({ command: 'error', message: `Failed to load detail: ${msg}` });
        }
    }

    private async startEditVariable(schemaName: string): Promise<void> {
        const isCurrent = this.beginRequest('edit');
        try {
            const result = await this.daemon.environmentVariablesGet(schemaName, this.environmentUrl, this.profileName);
            if (!isCurrent()) return;
            const v = result.variable;
            this.postMessage({
                command: 'editVariableDialog',
                schemaName: v.schemaName,
                displayName: v.displayName,
                type: v.type,
                currentValue: v.currentValue,
            });
        } catch (error) {
            if (!isCurrent()) return;
            const msg = error instanceof Error ? error.message : String(error);
            this.postMessage({ command: 'error', message: `Failed to load variable for editing: ${msg}` });
        }
    }

    private async saveEnvironmentVariable(schemaName: string, value: string): Promise<void> {
        const target = this.writeTarget();
        try {
            const result = await sendWrite(target, `Change the value of ${schemaName}?`, 'Change',
                confirm => this.daemon.environmentVariablesSet(schemaName, value, target.environmentUrl, target.profileName, confirm));
            if (result === 'cancelled') return; // The edit dialog stays open with the new value.
            if (!result.success) throw new Error('it was not found. It may have been deleted.');
            if (this.movedFrom(target, `Saved ${schemaName}`)) return;
            this.postMessage({ command: 'variableSaved', schemaName });
            await this.loadEnvironmentVariables();
        } catch (error) {
            const msg = describeWriteError(error);
            if (this.movedFrom(target, `Failed to save ${schemaName}: ${msg}`, true)) return;
            this.postMessage({ command: 'variableNotSaved', schemaName, message: `Failed to save ${schemaName}: ${msg}` });
        }
    }

    private async exportDeploymentSettings(): Promise<void> {
        try {
            const result = await this.daemon.environmentVariablesList(
                this.solutionFilter ?? undefined,
                this.environmentUrl,
                undefined,
                this.profileName,
            );

            const settings = {
                EnvironmentVariables: result.variables.map(v => ({
                    SchemaName: v.schemaName,
                    Value: v.currentValue ?? v.defaultValue ?? '',
                })),
            };

            const content = JSON.stringify(settings, null, 2);
            const defaultUri = vscode.workspace.workspaceFolders?.[0]?.uri;
            const uri = await vscode.window.showSaveDialog({
                defaultUri: defaultUri ? vscode.Uri.joinPath(defaultUri, 'deployment-settings.json') : undefined,
                filters: { 'JSON Files': ['json'] },
                title: 'Export Deployment Settings',
            });

            if (uri) {
                await vscode.workspace.fs.writeFile(uri, Buffer.from(content, 'utf-8'));
                this.postMessage({ command: 'deploymentSettingsExported', filePath: uri.fsPath });
            }
        } catch (error) {
            const msg = error instanceof Error ? error.message : String(error);
            this.postMessage({ command: 'error', message: `Export failed: ${msg}` });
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
            title: 'Sync Deployment Settings — Save To',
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

    private async openInMaker(): Promise<void> {
        if (this.environmentId) {
            const url = buildMakerUrl(this.environmentId, '/solutions/environmentvariables');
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
            vscode.Uri.joinPath(this.extensionUri, 'dist', 'environment-variables-panel.js')
        ).toString();
        const panelCssUri = webview.asWebviewUri(
            vscode.Uri.joinPath(this.extensionUri, 'dist', 'environment-variables-panel.css')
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
    <vscode-button id="refresh-btn" appearance="secondary" title="Refresh environment variables">Refresh</vscode-button>
    <vscode-button id="export-btn" appearance="secondary" title="Export deployment settings">Export</vscode-button>
    <vscode-button id="sync-btn" appearance="secondary" title="Sync deployment settings">Sync Settings</vscode-button>
    <vscode-button id="maker-btn" appearance="secondary" title="Open Environment Variables in Maker Portal">Maker Portal</vscode-button>
    <span class="toolbar-spacer"></span>
    <input id="search-input" type="text" placeholder="Search variables..." class="toolbar-search" />
    <div id="solution-filter-container" class="solution-filter-container"></div>
    <div class="toolbar-toggle" id="inactive-toggle" title="Active = enabled in Dataverse (statecode 0). Toggle to include deactivated variables.">
        <span id="inactive-toggle-label">Active Only</span>
    </div>
    ${getEnvironmentPickerHtml()}
</div>

<div class="content" id="content">
    <div class="empty-state" id="empty-state">Loading environment variables...</div>
</div>

<div class="detail-pane" id="detail-pane" style="display: none;">
    <div class="detail-header">
        <span id="detail-title">Environment Variable Detail</span>
        <button class="detail-close-btn" id="detail-close" title="Close detail">\u00D7</button>
    </div>
    <div class="detail-content" id="detail-content"></div>
</div>

<div id="edit-dialog" class="edit-dialog-overlay" style="display: none;">
    <div class="edit-dialog">
        <div class="edit-dialog-header">
            <span id="edit-dialog-title">Edit Variable</span>
            <button class="detail-close-btn" id="edit-dialog-close" title="Close">\u00D7</button>
        </div>
        <div class="edit-dialog-body">
            <div id="edit-dialog-input-container"></div>
        </div>
        <div class="edit-dialog-footer">
            <vscode-button id="edit-dialog-save" appearance="primary">Save</vscode-button>
            <vscode-button id="edit-dialog-cancel" appearance="secondary">Cancel</vscode-button>
        </div>
    </div>
</div>

<div class="status-bar">
    <span id="status-text">Loading...</span>
</div>

<script nonce="${nonce}" src="${panelJsUri}"></script>
</body>
</html>`;
    }
}
