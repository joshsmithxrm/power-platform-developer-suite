import * as vscode from 'vscode';

import type { DaemonClient } from '../daemonClient.js';
import { describeWriteError, savedTypeOf, type WriteTarget as PanelTarget } from '../utils/confirmedWrite.js';
import { handleAuthError } from '../utils/errorUtils.js';
import { PLUGIN_REGISTRATION_DOCS_URL } from '../constants/docsUrls.js';
import { selectorLabel } from '../utils/profileSelector.js';

import { WebviewPanelBase } from './WebviewPanelBase.js';
import { getNonce } from './webviewUtils.js';
import { getEnvironmentPickerHtml } from './environmentPicker.js';
import { nodeLabel, unregisterFailure, writeFailure } from './pluginFailures.js';
import { assemblyNodeId, buildPluginTree } from './pluginTreeData.js';
import { planWrite, type WritePlan } from './pluginWrites.js';
import type {
    Choice,
    ChoiceQuery,
    ChoiceRequest,
    PluginDetailTarget,
    PluginRecord,
    PluginsPanelHostToWebview,
    PluginsPanelWebviewToHost,
    PluginWriteMessage,
    ReadableNodeType,
} from './webview/shared/plugin-messages.js';
import { assertNever } from './webview/shared/assert-never.js';
import { editableRecord } from './webview/shared/plugin-detail-state.js';
import { recordIdOf, sameTarget } from './webview/shared/plugin-nodes.js';

/** An action offered on a plugin tree node's context menu (`webview/context` in package.json). */
export type PluginTreeAction = 'registerStep' | 'registerImage' | 'update' | 'enableStep' | 'disableStep' | 'unregister' | 'download';

/** The `data-vscode-context` of a plugin tree node, as VS Code passes it to a context-menu command. */
export interface PluginTreeNodeContext {
    /** The id of the Plugin Registration panel the node belongs to (`data-panel-id` on its body). */
    panelId?: unknown;
    /** The environment and profile the node was read from. */
    environmentUrl?: unknown;
    profileName?: unknown;
    nodeId?: unknown;
    nodeType?: unknown;
    nodeName?: unknown;
}

/** The environment and profile a write goes to, captured before the user confirms it, with its name on screen. */
interface WriteTarget extends PluginDetailTarget {
    displayName: string | undefined;
}

/** Node types `plugins/unregister` accepts, as the tree names them. */
const PLUGIN_UNREGISTER_TYPES = new Set(['package', 'assembly', 'type', 'step', 'image']);

const STEP_IS_GONE = 'The step of this trace is not in this list. It may have been unregistered.';

/** Shown when the panel's environment or profile is no longer the one a form or a node came from. */
const PANEL_MOVED = 'The panel has moved to another environment or profile. Nothing was changed.';

/**
 * A package's detail. Dataverse keeps the version a package was first registered with, whatever is
 * uploaded later, so the version is labelled as that.
 */
function packageDetail({ version, ...rest }: Record<string, unknown>): Record<string, unknown> {
    return { ...rest, versionWhenFirstRegistered: version };
}

export class PluginsPanel extends WebviewPanelBase<PluginsPanelWebviewToHost, PluginsPanelHostToWebview> {
    private static instances: PluginsPanel[] = [];
    private static nextId = 1;
    private readonly panelId: number;
    /** The name of the package each package-owned assembly node belongs to, from the last tree load. */
    private readonly packageOfAssembly = new Map<string, string>();
    private seq = 0;
    /** The step to select in the first tree. */
    private stepToShow: string | undefined;

    private static readonly MAX_PANELS = 5;

    protected readonly panelLabel = 'Plugin Registration';

    /**
     * Returns the number of open PluginsPanel instances.
     * Used by diagnostic commands for panel state inspection.
     */
    static get instanceCount(): number {
        return PluginsPanel.instances.length;
    }

    static show(extensionUri: vscode.Uri, daemon: DaemonClient, environmentUrl?: string, environmentDisplayName?: string, profileName?: string): PluginsPanel | undefined {
        if (PluginsPanel.instances.length >= PluginsPanel.MAX_PANELS) {
            return PluginsPanel.showOpenPanel(PluginsPanel.instances, environmentUrl, environmentDisplayName, profileName);
        }
        const panel = new PluginsPanel(extensionUri, daemon, environmentUrl, environmentDisplayName, profileName);
        return panel;
    }

    /** Shows a step for another panel, in an open panel on the same environment and profile, or else in a new one. */
    static showStep(
        extensionUri: vscode.Uri, daemon: DaemonClient, on: PanelTarget, stepId: string, from: { label: string; panel: vscode.WebviewPanel },
    ): void {
        const open = PluginsPanel.findOpenPanel(PluginsPanel.instances, on.environmentUrl, on.profileName);
        const panel = open ?? PluginsPanel.show(extensionUri, daemon, on.environmentUrl, on.environmentName, on.profileName);
        if (!panel) return;
        panel.showOpenedFrom(from.label, from.panel);
        if (open) void panel.loadTree(stepId, false, STEP_IS_GONE);
        else panel.stepToShow = stepId; // Its page is not there yet.
    }

    /**
     * Runs a plugin tree context-menu command in the Plugin Registration panel the node belongs to.
     * VS Code passes only the node's `data-vscode-context`, which carries that panel's id, so the
     * command acts with that panel's own profile and environment, whichever panel is active.
     * Without a node, or when that panel has been closed, nothing is sent.
     */
    static async runTreeCommand(action: PluginTreeAction, context: PluginTreeNodeContext | undefined): Promise<void> {
        const nodeId = typeof context?.nodeId === 'string' ? context.nodeId : '';
        const nodeType = typeof context?.nodeType === 'string' ? context.nodeType : '';
        const nodeName = typeof context?.nodeName === 'string' && context.nodeName ? context.nodeName : nodeId;
        if (typeof context?.panelId !== 'number' || !nodeId || !nodeType) {
            void vscode.window.showWarningMessage('Right-click a node in a Plugin Registration panel to use this command.');
            return;
        }
        const panelId = context.panelId;
        const panel = PluginsPanel.instances.find(p => p.panelId === panelId);
        if (!panel) {
            void vscode.window.showWarningMessage(`Plugin Registration #${panelId} has been closed, so nothing was done. Open the panel again and retry.`);
            return;
        }
        const { environmentUrl, profileName } = context;
        if (environmentUrl !== panel.environmentUrl || profileName !== panel.profileName) {
            void vscode.window.showWarningMessage(`${PANEL_MOVED} Use the command again once the tree has loaded.`);
            return;
        }
        await panel.runTreeAction(action, nodeId, nodeType, nodeName);
    }

    private async runTreeAction(action: PluginTreeAction, nodeId: string, nodeType: string, nodeName: string): Promise<void> {
        switch (action) {
            case 'registerStep':
                if (nodeType !== 'type' && nodeType !== 'serviceEndpoint') break;
                this.postMessage({ command: 'showRegisterForm', form: 'step', nodeId });
                return;
            case 'registerImage':
                if (nodeType !== 'step') break;
                this.postMessage({ command: 'showRegisterForm', form: 'image', nodeId });
                return;
            case 'update':
                if (nodeType !== 'step' && nodeType !== 'image' && nodeType !== 'serviceEndpoint') break;
                await this.openUpdateForm(nodeId, nodeType, nodeName);
                return;
            case 'enableStep':
            case 'disableStep':
                if (nodeType !== 'step') break;
                await this.handleToggle(nodeId, action === 'enableStep', nodeName);
                return;
            case 'unregister':
                if (!PLUGIN_UNREGISTER_TYPES.has(nodeType) && nodeType !== 'serviceEndpoint' && nodeType !== 'customApi') break;
                await this.handleUnregister(nodeId, nodeType, nodeName);
                return;
            case 'download':
                if (nodeType !== 'assembly' && nodeType !== 'package') break;
                await this.handleDownload(nodeId, nodeType);
                return;
            default:
                assertNever(action);
        }
        void vscode.window.showWarningMessage(`This action does not apply to ${nodeLabel(nodeType)} nodes.`);
    }

    /** "name (url)" for an environment, and the profile, for a confirmation. */
    private describeTarget(target: WriteTarget): string {
        const name = target.displayName && target.displayName !== target.environmentUrl
            ? `${target.displayName} (${target.environmentUrl})`
            : target.environmentUrl;
        return target.profileName ? `${name}, profile "${selectorLabel(target.profileName)}"` : name;
    }

    /** The panel's environment and profile now, or undefined (with a message) when it has none. */
    private captureWriteTarget(): WriteTarget | undefined {
        if (!this.environmentUrl) {
            void vscode.window.showErrorMessage('This Plugin Registration panel has no environment. Choose one with the environment picker first.');
            return undefined;
        }
        return { ...this.currentTarget()!, displayName: this.environmentDisplayName };
    }

    /** The environment and profile the panel reads from now, or null when it has no environment. */
    private currentTarget(): PluginDetailTarget | null {
        return this.environmentUrl ? { environmentUrl: this.environmentUrl, profileName: this.profileName } : null;
    }

    /**
     * Asks the user to confirm a write in a modal that names the environment, its saved type and the profile.
     * Returns the target captured before the question, which the write must use, or undefined when
     * the user did not confirm.
     */
    private async confirmWrite(question: string, confirmLabel: string, captured?: WriteTarget): Promise<WriteTarget | undefined> {
        const target = captured ?? this.captureWriteTarget();
        if (!target) return undefined;
        const savedType = await savedTypeOf(this.daemon, target.environmentUrl);
        const choice = await vscode.window.showWarningMessage(
            `${question}\n\nEnvironment: ${this.describeTarget(target)}, ${savedType}`,
            { modal: true },
            confirmLabel,
        );
        return choice === confirmLabel ? target : undefined;
    }

    /**
     * Announces a write that succeeded after the panel had moved from `target`, whose tree is no longer
     * on screen to show it. Returns whether the panel is still there.
     */
    private isStillAt(target: WriteTarget, done: string): boolean {
        if (sameTarget(target, this.currentTarget())) return true;
        void vscode.window.showInformationMessage(`Done: ${done}. Environment: ${this.describeTarget(target)}`);
        return false;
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

        this.panelId = PluginsPanel.nextId++;
        PluginsPanel.instances.push(this);

        const panel = vscode.window.createWebviewPanel(
            'ppds.plugins',
            `Plugin Registration #${this.panelId}`,
            vscode.ViewColumn.One,
            {
                enableScripts: true,
                // A half-filled form, and the outcome of a write, outlive a switch to another editor tab.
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

    protected async handleMessage(message: PluginsPanelWebviewToHost): Promise<void> {
        switch (message.command) {
            case 'ready':
                await this.initializePanel(this.daemon, this.panelId, PluginsPanel.instances.length > 1);
                break;
            case 'goBack':
                this.goBack();
                break;
            case 'selectNode':
                await this.loadDetail(message.nodeId, message.nodeType);
                break;
            case 'registerStep':
            case 'updateStep':
            case 'registerImage':
            case 'updateImage':
            case 'registerAssembly':
            case 'registerPackage':
            case 'updateAssemblyContent':
            case 'updatePackageContent':
            case 'registerServiceEndpoint':
            case 'updateServiceEndpoint':
                await this.handleWrite(message);
                break;
            case 'loadChoices':
                await this.loadChoices(message);
                break;
            case 'requestEnvironmentList':
                await this.handleEnvironmentPickerClick(this.daemon, this.panelId, PluginsPanel.instances.length > 1);
                break;
            case 'openHelp':
                await vscode.env.openExternal(vscode.Uri.parse(PLUGIN_REGISTRATION_DOCS_URL));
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
        void this.loadTree();
    }

    override dispose(): void {
        const idx = PluginsPanel.instances.indexOf(this);
        if (idx >= 0) PluginsPanel.instances.splice(idx, 1);
        super.dispose();
    }

    protected override async onInitialized(): Promise<void> {
        const stepId = this.stepToShow;
        this.stepToShow = undefined;
        await this.loadTree(stepId, false, stepId && STEP_IS_GONE);
    }

    protected override showLoading(): void {
        this.postMessage({ command: 'loading', target: this.currentTarget() });
    }

    protected override async onEnvironmentChanged(): Promise<void> {
        this.stepToShow = undefined;
        await this.loadTree();
    }

    /**
     * Reads the tree again. `selectNodeId`: the item to select in it, such as one just registered. `ifMissing`: what to
     * say when the tree does not have it.
     */
    private async loadTree(selectNodeId?: string, isRetry = false, ifMissing?: string): Promise<void> {
        const isCurrent = this.beginRequest('tree');
        const target = this.currentTarget();
        try {
            this.postMessage({ command: 'loading', target });

            // plugins/list returns all domain data in a single consolidated call
            const [plugins, dataProviders] = await Promise.all([
                this.daemon.pluginsList(target?.environmentUrl, this.profileName),
                this.daemon.dataProvidersList(undefined, target?.environmentUrl, this.profileName),
            ]);
            if (!isCurrent()) return;

            this.packageOfAssembly.clear();
            for (const pkg of plugins.packages) {
                for (const asm of pkg.assemblies) this.packageOfAssembly.set(assemblyNodeId(asm), pkg.name);
            }
            this.postMessage({ command: 'treeLoaded', target, data: buildPluginTree(plugins, dataProviders.providers), selectNodeId, ifMissing });
        } catch (error) {
            if (!isCurrent()) return;
            const msg = error instanceof Error ? error.message : String(error);

            if (await handleAuthError(this.daemon, error, isRetry, () => this.loadTree(selectNodeId, true, ifMissing), this.profileName)) {
                return;
            }
            if (!isCurrent()) return;

            this.postMessage({ command: 'error', message: msg });
        }
    }

    private async loadDetail(nodeId: string, nodeType: ReadableNodeType): Promise<void> {
        const isCurrent = this.beginRequest('detail');
        const seq = this.nextSeq();
        try {
            const target = this.currentTarget();
            if (!target) throw new Error('Select an environment to load the detail.');
            const record = await this.readRecord(nodeId, nodeType, target);
            if (!isCurrent()) return;
            this.postMessage({ command: 'detailLoaded', nodeId, seq, target, record });
        } catch (error) {
            if (!isCurrent()) return;
            const msg = error instanceof Error ? error.message : String(error);
            this.postMessage({ command: 'detailError', nodeId, message: `Failed to load detail: ${msg}` });
        }
    }

    /** Answers a form's picker. A list comes only from where the form's own data was read. */
    private async loadChoices({ requestId, target, query }: ChoiceRequest): Promise<void> {
        try {
            if (!sameTarget(target, this.currentTarget())) throw new Error('The panel has moved to another environment or profile.');
            this.postMessage({ command: 'choicesLoaded', requestId, choices: await this.readChoices(query, target) });
        } catch (error) {
            this.postMessage({ command: 'choicesLoaded', requestId, error: error instanceof Error ? error.message : String(error) });
        }
    }

    private async readChoices(query: ChoiceQuery, { environmentUrl, profileName }: PluginDetailTarget): Promise<Choice[]> {
        const named = (value: string, label: string): Choice => label && label !== value ? { value, label } : { value };
        switch (query.list) {
            case 'messages':
                return (await this.daemon.pluginsMessages(environmentUrl, profileName)).messages.map(value => ({ value }));
            case 'tables':
                return (await this.daemon.metadataEntities(environmentUrl, false, profileName)).entities
                    .map(table => named(table.logicalName, table.displayName));
            case 'solutions':
                return (await this.daemon.solutionsList(undefined, false, environmentUrl, undefined, profileName)).solutions
                    .map(solution => named(solution.uniqueName, solution.friendlyName));
            case 'columns':
                return (await this.daemon.pluginsEntityAttributes(query.table, environmentUrl, profileName)).attributes
                    .map(column => named(column.logicalName, column.displayName));
            default:
                return assertNever(query);
        }
    }

    /** Reads a node's record from `target`. */
    private async readRecord(nodeId: string, nodeType: ReadableNodeType, target: PluginDetailTarget): Promise<PluginRecord> {
        const id = recordIdOf(nodeId);
        const { environmentUrl, profileName } = target;
        if (nodeType === 'customApi') {
            return { kind: 'other', detail: (await this.daemon.customApisGet(id, environmentUrl, profileName)).api };
        }
        if (nodeType === 'serviceEndpoint') {
            return { kind: 'serviceEndpoint', detail: (await this.daemon.serviceEndpointsGet(id, environmentUrl, profileName)).endpoint };
        }
        const result = await this.daemon.pluginsGet(nodeType, id, environmentUrl, profileName);
        if (nodeType === 'step' && result.step) return { kind: 'step', detail: result.step };
        if (nodeType === 'image' && result.image) return { kind: 'image', detail: result.image };
        const detail = result.assembly ?? (result.package && packageDetail(result.package)) ?? result.pluginType;
        if (!detail) throw new Error(`The daemon returned no ${nodeLabel(nodeType)}.`);
        return { kind: 'other', detail };
    }

    /** "Update..." on a node: reads its record now and opens the edit form with it. */
    private async openUpdateForm(nodeId: string, nodeType: 'step' | 'image' | 'serviceEndpoint', nodeName: string): Promise<void> {
        const target = this.currentTarget();
        if (!target) return;
        const isCurrent = this.beginRequest('updateForm');
        const seq = this.nextSeq();
        try {
            const read = await this.readRecord(nodeId, nodeType, target);
            if (!isCurrent()) return;
            const record = editableRecord(read);
            if (!record) {
                const why = read.kind === 'serviceEndpoint' ? 'the panel has no form for this kind of endpoint' : 'it is managed and cannot be customized';
                this.postMessage({ command: 'actionError', message: `${nodeLabel(nodeType)} "${nodeName}" cannot be changed here: ${why}.` });
                return;
            }
            this.postMessage({ command: 'showUpdateForm', nodeId, seq, target, record });
        } catch (error) {
            if (!isCurrent()) return;
            this.postMessage({ command: 'actionError', message: `Failed to open ${nodeLabel(nodeType)} "${nodeName}": ${writeFailure(error)}` });
        }
    }

    /**
     * The next number in the order of reads and writes: a read takes one when it starts, a write when
     * it ends. The webview compares them to refuse a record read before a write (plugin-detail-state.ts).
     */
    private nextSeq(): number {
        return ++this.seq;
    }

    private async handleToggle(id: string, enabled: boolean, nodeName: string): Promise<void> {
        const verb = enabled ? 'Enable' : 'Disable';
        const target = await this.confirmWrite(`${verb} step "${nodeName}"?`, verb);
        if (!target) return;
        try {
            await vscode.window.withProgress(
                { location: vscode.ProgressLocation.Notification, title: `${enabled ? 'Enabling' : 'Disabling'} step...` },
                async () => {
                    await this.daemon.pluginsToggleStep(recordIdOf(id), enabled, target.environmentUrl, target.profileName, target.environmentUrl);
                }
            );
        } catch (error) {
            // The outcome of a write is always reported, even after an environment switch.
            this.postMessage({ command: 'actionError', message: `Failed to ${verb.toLowerCase()} step "${nodeName}": ${describeWriteError(error, writeFailure)}` });
            return;
        }
        if (this.isStillAt(target, `${verb} step "${nodeName}"`)) this.postMessage({ command: 'stepToggled', nodeId: id, isEnabled: enabled });
    }

    /**
     * Unregisters a tree node. Never forces a cascade (`force` is false): the daemon refuses a
     * package or assembly whose plug-in types have steps, a type with steps, a step with images, a
     * service endpoint with steps and a custom API with parameters. A package or assembly without
     * steps is removed together with what it contains, and the confirmation says so.
     */
    private async handleUnregister(nodeId: string, nodeType: string, nodeName: string): Promise<void> {
        const id = recordIdOf(nodeId);
        const label = nodeLabel(nodeType);
        const contents = nodeType === 'package' ? ' with its assemblies and their plug-in types' : nodeType === 'assembly' ? ' and its plug-in types' : '';
        const what = `${label} "${nodeName}"${contents}`;
        const target = await this.confirmWrite(`Unregister ${what}? This cannot be undone.`, 'Unregister');
        if (!target) return;

        try {
            await vscode.window.withProgress(
                { location: vscode.ProgressLocation.Notification, title: `Unregistering ${label}...` },
                async () => {
                    if (nodeType === 'serviceEndpoint') {
                        await this.daemon.serviceEndpointsUnregister(id, false, target.environmentUrl, target.profileName, target.environmentUrl);
                    } else if (nodeType === 'customApi') {
                        await this.daemon.customApisUnregister(id, false, target.environmentUrl, target.profileName, target.environmentUrl);
                    } else {
                        await this.daemon.pluginsUnregister(nodeType, id, false, target.environmentUrl, target.profileName, target.environmentUrl);
                    }
                }
            );
            if (this.isStillAt(target, `Unregister ${what}`)) this.postMessage({ command: 'nodeRemoved', nodeId });
        } catch (error) {
            this.postMessage({ command: 'actionError', message: `Failed to unregister ${label} "${nodeName}": ${describeWriteError(error, e => unregisterFailure(nodeType, e, this.packageOfAssembly.get(nodeId)))}` });
        }
    }

    private async handleDownload(nodeId: string, entityType: 'assembly' | 'package'): Promise<void> {
        const id = recordIdOf(nodeId);
        const environmentUrl = this.environmentUrl;
        const profileName = this.profileName;

        try {
            const result = await vscode.window.withProgress(
                { location: vscode.ProgressLocation.Notification, title: 'Downloading binary...' },
                async () => this.daemon.pluginsDownloadBinary(entityType, id, environmentUrl, profileName)
            );

            const uri = await vscode.window.showSaveDialog({
                defaultUri: vscode.Uri.file(result.fileName),
                filters: entityType === 'package'
                    ? { 'NuGet Packages': ['nupkg'], 'All Files': ['*'] }
                    : { 'DLL Files': ['dll'], 'All Files': ['*'] },
            });
            if (!uri) return;

            const bytes = Buffer.from(result.content, 'base64');
            await vscode.workspace.fs.writeFile(uri, bytes);
            vscode.window.showInformationMessage(`Downloaded to ${uri.fsPath}`);
        } catch (error) {
            this.postMessage({ command: 'actionError', message: `Failed to download binary: ${writeFailure(error)}` });
        }
    }

    /**
     * Runs a form's write and always answers it with one `formResult`. The form's data came from
     * `message.target`, so that must still be the panel's environment and profile; the confirmation
     * names it and the write goes to it, whatever the panel moves to meanwhile (#2164).
     */
    private async handleWrite(message: PluginWriteMessage): Promise<void> {
        const { requestId } = message;
        const refuse = (reason?: string): void => this.postMessage({ command: 'formResult', requestId, ok: false, message: reason });
        const moved = `${PANEL_MOVED} Close this form and open it again.`;
        if (!sameTarget(message.target, this.currentTarget())) {
            refuse(moved);
            return;
        }
        const target: WriteTarget = { ...message.target, displayName: this.environmentDisplayName };

        let plan: WritePlan;
        try {
            plan = await planWrite(message, this.daemon, target);
        } catch (error) {
            refuse(writeFailure(error));
            return;
        }
        if (!sameTarget(target, this.currentTarget())) {
            refuse(moved);
            return;
        }
        const question = plan.remark ? `${plan.question}\n\n${plan.remark}` : plan.question;
        if (!await this.confirmWrite(question, plan.confirmLabel, target)) {
            refuse();
            return;
        }

        let written: Awaited<ReturnType<WritePlan['send']>>;
        try {
            written = await vscode.window.withProgress(
                { location: vscode.ProgressLocation.Notification, title: plan.progress },
                () => plan.send(target),
            );
        } catch (error) {
            // The outcome of a write is always reported, even after an environment switch. The service can
            // also fail after it has written, so what was read before is out of date either way.
            this.postMessage({ command: 'formResult', requestId, ok: false, message: describeWriteError(error, writeFailure), settledSeq: this.nextSeq() });
            return;
        }
        this.postMessage({ command: 'formResult', requestId, ok: true, settledSeq: this.nextSeq() });
        const { nodeId, notice } = typeof written === 'string' ? { nodeId: written, notice: undefined } : written;
        if (notice) void vscode.window.showWarningMessage(notice);
        if (this.isStillAt(target, plan.question.replace(/\?$/, ''))) await this.loadTree(nodeId);
    }

    getHtmlContent(webview: vscode.Webview): string {
        const toolkitUri = webview.asWebviewUri(
            vscode.Uri.joinPath(this.extensionUri, 'node_modules', '@vscode', 'webview-ui-toolkit', 'dist', 'toolkit.min.js')
        ).toString();
        const panelJsUri = webview.asWebviewUri(
            vscode.Uri.joinPath(this.extensionUri, 'dist', 'plugins-panel.js')
        ).toString();
        const panelCssUri = webview.asWebviewUri(
            vscode.Uri.joinPath(this.extensionUri, 'dist', 'plugins-panel.css')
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
<body data-panel-id="${this.panelId}">

<div class="toolbar">
    <vscode-button id="refresh-btn" appearance="secondary" title="Refresh plugin registrations">Refresh</vscode-button>
    <vscode-button id="expand-all-btn" appearance="secondary" title="Expand all nodes">Expand All</vscode-button>
    <vscode-button id="collapse-all-btn" appearance="secondary" title="Collapse all nodes">Collapse All</vscode-button>
    <span class="toolbar-spacer"></span>
    <input type="text" id="search-input" class="toolbar-search" placeholder="Search registrations..." title="Filter by name, message, or entity" />
    <div class="view-mode-group">
        <vscode-button id="view-mode-assembly" class="view-mode-btn active" appearance="secondary" title="View by assembly">Assembly</vscode-button>
        <vscode-button id="view-mode-message" class="view-mode-btn" appearance="secondary" title="View by message">Message</vscode-button>
        <vscode-button id="view-mode-entity" class="view-mode-btn" appearance="secondary" title="View by entity">Entity</vscode-button>
    </div>
    <label class="toolbar-checkbox" title="Hide disabled steps">
        <input type="checkbox" id="hide-disabled-check" /> <span>Hide Disabled</span>
    </label>
    <label class="toolbar-checkbox" title="Hide what belongs to Microsoft: assemblies, packages, service endpoints, custom APIs and data sources">
        <input type="checkbox" id="hide-microsoft-check" /> <span>Hide Microsoft</span>
    </label>
    ${getEnvironmentPickerHtml()}
</div>

<div id="action-error" class="action-error" role="alert" hidden>
    <span id="action-error-text"></span>
    <button type="button" id="action-error-dismiss" title="Dismiss" aria-label="Dismiss this message">×</button>
</div>
<div class="content">
    <div id="tree-container" class="tree-pane">
        <div class="empty-state" id="empty-state">Loading plugin registrations...</div>
    </div>
    <div id="detail-panel" class="detail-pane"></div>
</div>

<div class="status-bar">
    <span id="status-text">Loading...</span>
</div>

<script nonce="${nonce}" src="${panelJsUri}"></script>
</body>
</html>`;
    }
}
