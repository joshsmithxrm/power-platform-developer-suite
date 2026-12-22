import * as vscode from 'vscode';

import type { DaemonClient, PluginAssemblyInfoDto } from '../daemonClient.js';
import { handleAuthError } from '../utils/errorUtils.js';
import { PLUGIN_REGISTRATION_DOCS_URL } from '../constants/docsUrls.js';

import { WebviewPanelBase } from './WebviewPanelBase.js';
import { getNonce } from './webviewUtils.js';
import { getEnvironmentPickerHtml } from './environmentPicker.js';
import type {
    PluginsPanelWebviewToHost,
    PluginsPanelHostToWebview,
    EndpointRead,
    PluginDetailTarget,
    PluginTreeData,
    PluginTreeNode,
    PluginEntityChild,
} from './webview/shared/message-types.js';
import { assertNever } from './webview/shared/assert-never.js';
import { pluginRpcFields } from './webview/shared/plugin-form-fields.js';
import { isServiceEndpointEntityType, requireEndpointUpdateTarget, serviceEndpointNodeId, serviceEndpointRpcFields } from './webview/shared/service-endpoint-form.js';

/** An action offered on a plugin tree node's context menu (`webview/context` in package.json). */
export type PluginTreeAction = 'enableStep' | 'disableStep' | 'unregister' | 'download';

/** The `data-vscode-context` of a plugin tree node, as VS Code passes it to a context-menu command. */
export interface PluginTreeNodeContext {
    /** The id of the Plugin Registration panel the node belongs to (`data-panel-id` on its body). */
    panelId?: unknown;
    nodeId?: unknown;
    nodeType?: unknown;
    nodeName?: unknown;
}

/** The environment and profile a write goes to, captured when the user confirms it. */
interface WriteTarget {
    environmentUrl: string;
    profileName: string | undefined;
}

/** Node types `plugins/unregister` accepts, as the tree names them. */
const PLUGIN_UNREGISTER_TYPES = new Set(['package', 'assembly', 'type', 'step', 'image']);

/** Whether a register or update form can send this entity type (besides assembly and package binaries). */
function isFormEntityType(entityType: string): boolean {
    return entityType === 'step' || entityType === 'image' || entityType === 'customApi' || isServiceEndpointEntityType(entityType);
}

/** The name a form submitted, for a confirmation, or the record id when it has none. */
function formName(fields: Record<string, unknown>, fallback: string): string {
    const name = fields['name'];
    return typeof name === 'string' && name ? name : fallback;
}

/** The record id of a tree node: tree ids are a GUID or `prefix:GUID` (for example `serviceendpoint:<id>`). */
function recordIdOf(nodeId: string): string {
    const colon = nodeId.indexOf(':');
    return colon >= 0 ? nodeId.slice(colon + 1) : nodeId;
}

/** Daemon error codes for an unregister refused because the record still has children (`force` is false). */
const HAS_CHILDREN_CODES = new Set(['Plugin.HasChildren', 'ServiceEndpoint.HasDependents', 'CustomApi.HasDependents']);

/** The panel's wording for that refusal, by node type: the daemon's own message tells CLI users to use --force. */
const HAS_CHILDREN_REASONS: Readonly<Record<string, string>> = {
    package: 'it still contains plug-in assemblies, which the panel does not delete with it.',
    assembly: 'steps are registered on its plug-in types. Unregister those steps first.',
    type: 'steps are registered on it. Unregister those steps first.',
    step: 'it has images. Unregister those images first.',
    serviceEndpoint: 'steps are registered on it. Unregister those steps first.',
    customApi: 'it has request parameters or response properties, which the panel does not delete with it.',
};

/** Daemon error codes for an unregister of a record that no longer exists. */
const NOT_FOUND_CODES = new Set(['Plugin.NotFound', 'Operation.NotFound', 'ServiceEndpoint.NotFound', 'CustomApi.NotFound']);

/** GUID-shaped text: record and correlation ids, which the panel does not show. */
const GUID_PATTERN = /[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/i;

/**
 * Why an unregister failed, in the panel's words. Refusals the panel knows are worded by their
 * code: the daemon's messages are written for the CLI and carry record ids and `ppds ... --force`
 * command lines. Any other message is shown as it is, unless it holds an id; then a generic
 * sentence with the code is shown instead.
 */
function unregisterFailure(nodeType: string, error: unknown, packageName: string | undefined): string {
    const data: unknown = typeof error === 'object' && error !== null ? (error as { data?: unknown }).data : undefined;
    const rawCode = typeof data === 'object' && data !== null ? (data as { code?: unknown }).code : undefined;
    const code = typeof rawCode === 'string' ? rawCode : undefined;
    const hasChildren = HAS_CHILDREN_REASONS[nodeType];
    if (code !== undefined && hasChildren !== undefined && HAS_CHILDREN_CODES.has(code)) return hasChildren;
    if (code !== undefined && NOT_FOUND_CODES.has(code)) return 'it no longer exists in this environment. Refresh the tree.';
    if (code === 'Operation.NotSupported' && nodeType === 'assembly') {
        const pkg = packageName ? `plug-in package "${packageName}"` : 'a plug-in package';
        return `it belongs to ${pkg}. Update or unregister the package instead.`;
    }
    const message = error instanceof Error ? error.message : String(error);
    if (!GUID_PATTERN.test(message)) return message;
    return code === 'Operation.Internal'
        ? 'the daemon reported an internal error (Operation.Internal). Its log has the details.'
        : `the daemon refused it (${code ?? 'no error code'}).`;
}

function nodeLabel(nodeType: string): string {
    switch (nodeType) {
        case 'serviceEndpoint':
        case 'serviceendpoint_queue':
        case 'serviceendpoint_topic':
        case 'serviceendpoint_eventhub': return 'service endpoint';
        case 'customApi': return 'custom API';
        case 'type': return 'plug-in type';
        default: return nodeType;
    }
}

export class PluginsPanel extends WebviewPanelBase<PluginsPanelWebviewToHost, PluginsPanelHostToWebview> {
    private static instances: PluginsPanel[] = [];
    private static nextId = 1;
    private readonly panelId: number;
    /** The name of the package each package-owned assembly node belongs to, from the last tree load. */
    private readonly packageOfAssembly = new Map<string, string>();
    private detailSeq = 0;

    private static readonly MAX_PANELS = 5;

    protected readonly panelLabel = 'Plugin Registration';

    /**
     * Returns the number of open PluginsPanel instances.
     * Used by diagnostic commands for panel state inspection.
     */
    static get instanceCount(): number {
        return PluginsPanel.instances.length;
    }

    static show(extensionUri: vscode.Uri, daemon: DaemonClient, environmentUrl?: string, environmentDisplayName?: string, profileName?: string): PluginsPanel {
        if (PluginsPanel.instances.length >= PluginsPanel.MAX_PANELS) {
            const oldest = PluginsPanel.instances[0];
            oldest.panel?.reveal();
            return oldest;
        }
        const panel = new PluginsPanel(extensionUri, daemon, environmentUrl, environmentDisplayName, profileName);
        return panel;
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
        await panel.runTreeAction(action, nodeId, nodeType, nodeName);
    }

    private async runTreeAction(action: PluginTreeAction, nodeId: string, nodeType: string, nodeName: string): Promise<void> {
        switch (action) {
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

    /** "name (url)" for the panel's environment, and the profile, for a confirmation. */
    private describeTarget(target: WriteTarget): string {
        const name = this.environmentDisplayName && this.environmentDisplayName !== target.environmentUrl
            ? `${this.environmentDisplayName} (${target.environmentUrl})`
            : target.environmentUrl;
        return target.profileName ? `${name}, profile "${target.profileName}"` : name;
    }

    /** The panel's environment and profile now, or undefined (with a message) when it has none. */
    private captureWriteTarget(): WriteTarget | undefined {
        if (!this.environmentUrl) {
            void vscode.window.showErrorMessage('This Plugin Registration panel has no environment. Choose one with the environment picker first.');
            return undefined;
        }
        return { environmentUrl: this.environmentUrl, profileName: this.profileName };
    }

    /**
     * Asks the user to confirm a write in a modal that names the panel's environment and profile.
     * Returns the target captured before the question, which the write must use, or undefined when
     * the user did not confirm.
     */
    private async confirmWrite(question: string, confirmLabel: string, captured?: WriteTarget): Promise<WriteTarget | undefined> {
        const target = captured ?? this.captureWriteTarget();
        if (!target) return undefined;
        const choice = await vscode.window.showWarningMessage(
            `${question}\n\nEnvironment: ${this.describeTarget(target)}`,
            { modal: true },
            confirmLabel,
        );
        return choice === confirmLabel ? target : undefined;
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
                retainContextWhenHidden: false,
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
            case 'setViewMode':
                // client-side view mode — no server round-trip needed
                break;
            case 'expandNode':
                await this.loadChildren(message.nodeId, message.nodeType);
                break;
            case 'selectNode':
                await this.loadDetail(message.nodeId, message.nodeType);
                break;
            case 'search':
                // client-side filtering — no server round-trip needed
                break;
            case 'applyFilter':
                // client-side filtering — no server round-trip needed
                break;
            case 'registerEntity':
                await this.handleRegister(message);
                break;
            case 'uploadBinary':
                await this.handleUpload(message);
                break;
            case 'updateEntity':
                await this.handleUpdate(message);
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
        await this.loadTree();
    }

    protected override async onEnvironmentChanged(): Promise<void> {
        await this.loadTree();
    }

    private async loadTree(isRetry = false): Promise<void> {
        const isCurrent = this.beginRequest('tree');
        const target = this.environmentUrl ? { environmentUrl: this.environmentUrl, profileName: this.profileName } : null;
        try {
            this.postMessage({ command: 'loading' });

            // plugins/list now returns all domain data in a single consolidated call
            const [pluginsResult, dataProvidersResult] = await Promise.all([
                this.daemon.pluginsList(this.environmentUrl, this.profileName),
                this.daemon.dataProvidersList(undefined, this.environmentUrl, this.profileName),
            ]);
            if (!isCurrent()) return;

            const data = this.buildTreeData(pluginsResult, dataProvidersResult);

            this.postMessage({ command: 'treeLoaded', data, target });
        } catch (error) {
            if (!isCurrent()) return;
            const msg = error instanceof Error ? error.message : String(error);

            if (await handleAuthError(this.daemon, error, isRetry, () => this.loadTree(true), this.profileName)) {
                return;
            }
            if (!isCurrent()) return;

            this.postMessage({ command: 'error', message: msg });
        }
    }

    private buildTreeData(
        pluginsResult: Awaited<ReturnType<DaemonClient['pluginsList']>>,
        dataProvidersResult: Awaited<ReturnType<DaemonClient['dataProvidersList']>>,
    ): PluginTreeData {
        // Collect assembly names that already appear under a package to avoid duplication
        const packagedAssemblyNames = new Set<string>(
            pluginsResult.packages.flatMap(pkg => pkg.assemblies.map(a => a.name))
        );

        // Build assemblies tree nodes — skip any assembly already nested under a package
        const assemblies: PluginTreeNode[] = pluginsResult.assemblies
            .filter(asm => !packagedAssemblyNames.has(asm.name))
            .map(asm => ({
                id: asm.id ?? `assembly:${asm.name}`,
                name: `${asm.name}${asm.version ? ` (${asm.version})` : ''}`,
                nodeType: 'assembly',
                hasChildren: asm.types.length > 0,
                children: asm.types.map(t => ({
                    id: t.id ?? `type:${t.typeName}`,
                    name: t.typeName,
                    nodeType: 'type',
                    hasChildren: t.steps.length > 0,
                    children: t.steps.map(s => ({
                        id: s.id ?? `step:${s.name}`,
                        name: s.name,
                        nodeType: 'step',
                        isEnabled: s.isEnabled,
                        badge: s.isEnabled ? undefined : 'Disabled',
                    })),
                })),
            }));

        // Build packages tree nodes
        const mapAssemblyNode = (asm: PluginAssemblyInfoDto): PluginTreeNode => ({
            id: asm.id ?? `assembly:${asm.name}`,
            name: `${asm.name}${asm.version ? ` (${asm.version})` : ''}`,
            nodeType: 'assembly',
            hasChildren: asm.types.length > 0,
            children: asm.types.map(t => ({
                id: t.id ?? `type:${t.typeName}`,
                name: t.typeName,
                nodeType: 'type',
                hasChildren: t.steps.length > 0,
                children: t.steps.map(s => ({
                    id: s.id ?? `step:${s.name}`,
                    name: s.name,
                    nodeType: 'step',
                    isEnabled: s.isEnabled,
                    badge: s.isEnabled ? undefined : 'Disabled',
                })),
            })),
        });

        this.packageOfAssembly.clear();
        for (const pkg of pluginsResult.packages) {
            for (const asm of pkg.assemblies) this.packageOfAssembly.set(asm.id ?? `assembly:${asm.name}`, pkg.name);
        }

        const packages: PluginTreeNode[] = pluginsResult.packages.map(pkg => ({
            id: pkg.id ?? `package:${pkg.name}`,
            name: `${pkg.name}${pkg.version ? ` (${pkg.version})` : ''}`,
            nodeType: 'package',
            hasChildren: pkg.assemblies.length > 0,
            children: pkg.assemblies.map(mapAssemblyNode),
        }));

        // Build service endpoints tree nodes (from consolidated plugins/list response)
        const serviceEndpoints: PluginTreeNode[] = pluginsResult.serviceEndpoints.map(ep => ({
            id: serviceEndpointNodeId(ep.id),
            name: ep.name,
            nodeType: 'serviceEndpoint',
            isManaged: ep.isManaged,
            badge: ep.isWebhook ? 'Webhook' : ep.contractType,
        }));

        // Build custom APIs tree nodes (from consolidated plugins/list response)
        const customApis: PluginTreeNode[] = pluginsResult.customApis.map(api => ({
            id: `customapi:${api.id}`,
            name: api.displayName || api.uniqueName,
            nodeType: 'customApi',
            isManaged: api.isManaged,
            badge: api.isFunction ? 'Function' : undefined,
            hasChildren: (api.requestParameters.length + api.responseProperties.length) > 0,
        }));

        // Build data sources tree nodes (from consolidated plugins/list response, with data providers as children)
        const dataSources: PluginTreeNode[] = pluginsResult.dataSources.map(ds => {
            const providers = dataProvidersResult.providers.filter(p => p.dataSourceId === ds.id);
            return {
                id: `datasource:${ds.id}`,
                name: ds.name,
                nodeType: 'dataSource',
                isManaged: false,
                hasChildren: providers.length > 0,
                children: providers.map(p => ({
                    id: `dataprovider:${p.id}`,
                    name: p.name,
                    nodeType: 'dataProvider',
                    isManaged: p.isManaged,
                })),
            };
        });

        // Add orphaned data providers (no matching data source)
        const orphanedProviders = dataProvidersResult.providers.filter(
            p => !p.dataSourceId || !pluginsResult.dataSources.some(ds => ds.id === p.dataSourceId)
        );
        for (const p of orphanedProviders) {
            dataSources.push({
                id: `dataprovider:${p.id}`,
                name: p.name,
                nodeType: 'dataProvider',
                isManaged: p.isManaged,
            });
        }

        // Build descriptive status summary
        const summaryParts: string[] = [];
        if (packages.length > 0) summaryParts.push(`${packages.length} package${packages.length !== 1 ? 's' : ''}`);
        if (assemblies.length > 0) summaryParts.push(`${assemblies.length} assembl${assemblies.length !== 1 ? 'ies' : 'y'}`);
        const webhookCount = serviceEndpoints.filter(se => se.badge === 'Webhook').length;
        const otherEndpointCount = serviceEndpoints.length - webhookCount;
        if (webhookCount > 0) summaryParts.push(`${webhookCount} webhook${webhookCount !== 1 ? 's' : ''}`);
        if (otherEndpointCount > 0) summaryParts.push(`${otherEndpointCount} service endpoint${otherEndpointCount !== 1 ? 's' : ''}`);
        if (customApis.length > 0) summaryParts.push(`${customApis.length} custom API${customApis.length !== 1 ? 's' : ''}`);
        if (dataSources.length > 0) summaryParts.push(`${dataSources.length} data source${dataSources.length !== 1 ? 's' : ''}`);
        const statusSummary = summaryParts.length > 0 ? summaryParts.join(' \u2014 ') : 'No registrations';

        return {
            assemblies,
            packages,
            serviceEndpoints,
            customApis,
            dataSources,
            statusSummary,
        };
    }

    private async loadChildren(nodeId: string, nodeType: string): Promise<void> {
        const isCurrent = this.beginRequest(`children:${nodeId}`);
        try {
            // Extract type and id from composite nodeId (e.g. "assembly:some-name" → type="assembly", id="some-name")
            const colonIdx = nodeId.indexOf(':');
            const id = colonIdx >= 0 ? nodeId.slice(colonIdx + 1) : nodeId;

            const result = await this.daemon.pluginsGet(nodeType, id, this.environmentUrl, this.profileName);
            if (!isCurrent()) return;
            // Map type to property name ('type' nodeType maps to 'pluginType' property)
            const propName = nodeType === 'type' ? 'pluginType' : nodeType;
            const entity = (result as unknown as Record<string, unknown>)[propName] as Record<string, unknown> | undefined;

            // Build child nodes from entity data
            const children: PluginTreeNode[] = [];
            const childArray = entity?.['children'];
            if (Array.isArray(childArray)) {
                for (const child of childArray) {
                    if (child && typeof child === 'object') {
                        const c = child as PluginEntityChild;
                        children.push({
                            id: String(c.id ?? ''),
                            name: String(c.name ?? c.typeName ?? c.id ?? ''),
                            nodeType: String(c.nodeType ?? nodeType),
                            isEnabled: typeof c.isEnabled === 'boolean' ? c.isEnabled : undefined,
                            isManaged: typeof c.isManaged === 'boolean' ? c.isManaged : undefined,
                            hasChildren: typeof c.hasChildren === 'boolean' ? c.hasChildren : false,
                        });
                    }
                }
            }

            this.postMessage({ command: 'childrenLoaded', parentId: nodeId, children });
        } catch (error) {
            if (!isCurrent()) return;
            const msg = error instanceof Error ? error.message : String(error);
            this.postMessage({ command: 'error', message: `Failed to load children: ${msg}` });
        }
    }

    private async loadDetail(nodeId: string, nodeType: string): Promise<void> {
        const isCurrent = this.beginRequest('detail');
        const seq = this.nextDetailSeq();
        try {
            if (!this.environmentUrl) throw new Error('Select an environment to load the detail.');
            const target = { environmentUrl: this.environmentUrl, profileName: this.profileName };
            const colonIdx = nodeId.indexOf(':');
            const id = colonIdx >= 0 ? nodeId.slice(colonIdx + 1) : nodeId;

            let entity: Record<string, unknown>;

            if (nodeType === 'customApi') {
                const result = await this.daemon.customApisGet(id, target.environmentUrl, target.profileName);
                if (!isCurrent()) return;
                entity = result.api as unknown as Record<string, unknown>;
            } else if (nodeType === 'serviceEndpoint' || nodeType === 'webhook') {
                const result = await this.daemon.serviceEndpointsGet(id, target.environmentUrl, target.profileName);
                if (!isCurrent()) return;
                entity = result.endpoint as unknown as Record<string, unknown>;
            } else if (nodeType === 'dataSource' || nodeType === 'dataProvider') {
                // No dedicated get endpoint — skip detail load
                return;
            } else {
                const result = await this.daemon.pluginsGet(nodeType, id, target.environmentUrl, target.profileName);
                if (!isCurrent()) return;
                // Extract entity from type-specific property
                entity = result.assembly ?? result.package ?? result.pluginType ?? result.step ?? result.image ?? {};
            }

            this.postMessage({ command: 'detailLoaded', detail: entity, nodeId, seq, target });
        } catch (error) {
            if (!isCurrent()) return;
            const msg = error instanceof Error ? error.message : String(error);
            this.postMessage({ command: 'detailError', message: `Failed to load detail: ${msg}` });
        }
    }

    /**
     * Sequence number for a detail read, taken when the read starts. The webview keeps a detail only
     * if it is for the selected node and newer than the one it holds (plugin-detail-state.ts).
     */
    private nextDetailSeq(): number {
        return ++this.detailSeq;
    }

    private async handleToggle(id: string, enabled: boolean, nodeName: string): Promise<void> {
        const sameEnvironment = this.captureEnvironment();
        const verb = enabled ? 'Enable' : 'Disable';
        const target = await this.confirmWrite(`${verb} step "${nodeName}"?`, verb);
        if (!target) return;
        try {
            await vscode.window.withProgress(
                { location: vscode.ProgressLocation.Notification, title: `${enabled ? 'Enabling' : 'Disabling'} step...` },
                async () => {
                    await this.daemon.pluginsToggleStep(recordIdOf(id), enabled, target.environmentUrl, target.profileName);
                }
            );
        } catch (error) {
            // The outcome of a write is always reported, even after an environment switch.
            const msg = error instanceof Error ? error.message : String(error);
            this.postMessage({ command: 'error', message: `Failed to toggle step: ${msg}` });
            return;
        }

        // Only the refreshed view of the node is guarded: reload it for the updated state.
        const isCurrent = this.beginRequest(`refresh:${id}`);
        try {
            const result = await this.daemon.pluginsGet('step', recordIdOf(id), target.environmentUrl, target.profileName);
            if (!sameEnvironment() || !isCurrent()) return;
            const entity = result.step;
            this.postMessage({
                command: 'nodeUpdated',
                node: {
                    id: id,
                    name: String(entity?.['name'] ?? id),
                    nodeType: 'step',
                    isEnabled: enabled,
                },
            });
        } catch (error) {
            if (!sameEnvironment() || !isCurrent()) return;
            const msg = error instanceof Error ? error.message : String(error);
            this.postMessage({ command: 'error', message: `Failed to toggle step: ${msg}` });
        }
    }

    /**
     * Unregisters a tree node. Never forces a cascade (`force` is false): the daemon refuses a
     * package with assemblies, an assembly whose plug-in types have steps, a type with steps, a step
     * with images, a service endpoint with steps and a custom API with parameters. An assembly
     * without steps is removed together with its plug-in types, and the confirmation says so.
     */
    private async handleUnregister(nodeId: string, nodeType: string, nodeName: string): Promise<void> {
        const id = recordIdOf(nodeId);
        const label = nodeLabel(nodeType);
        const what = nodeType === 'assembly' ? `assembly "${nodeName}" and its plug-in types` : `${label} "${nodeName}"`;
        const target = await this.confirmWrite(`Unregister ${what}? This cannot be undone.`, 'Unregister');
        if (!target) return;

        try {
            await vscode.window.withProgress(
                { location: vscode.ProgressLocation.Notification, title: `Unregistering ${label}...` },
                async () => {
                    if (nodeType === 'serviceEndpoint') {
                        await this.daemon.serviceEndpointsUnregister(id, false, target.environmentUrl, target.profileName);
                    } else if (nodeType === 'customApi') {
                        await this.daemon.customApisUnregister(id, false, target.environmentUrl, target.profileName);
                    } else {
                        await this.daemon.pluginsUnregister(nodeType, id, false, target.environmentUrl, target.profileName);
                    }
                }
            );
            this.postMessage({ command: 'nodeRemoved', nodeId });
        } catch (error) {
            this.postMessage({ command: 'error', message: `Failed to unregister ${label} "${nodeName}": ${unregisterFailure(nodeType, error, this.packageOfAssembly.get(nodeId))}` });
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
            const msg = error instanceof Error ? error.message : String(error);
            this.postMessage({ command: 'error', message: `Failed to download binary: ${msg}` });
        }
    }

    /**
     * "Update Assembly Binary" and "Update Package Binary": replaces the binary of the record the user
     * selected. The id goes to the daemon, so it updates that record and never another one with the same
     * name, and only to the environment and profile the record was listed from: another environment often
     * has an assembly with the same id, so an upload is refused once the panel has moved (#2164). The
     * record is read only to name it in the confirmation.
     */
    private async handleUpload(message: Extract<PluginsPanelWebviewToHost, { command: 'uploadBinary' }>): Promise<void> {
        const { entityType, fileName, content, target } = message;
        if (!target || target.environmentUrl !== this.environmentUrl || target.profileName !== this.profileName) {
            void vscode.window.showErrorMessage(
                `The ${entityType} was not updated: the panel has moved to another environment or profile since its tree was loaded. Select the ${entityType} again.`);
            return;
        }

        try {
            const record = { id: uploadTargetId(message.id) };
            const { environmentUrl, profileName } = target;
            const found = await this.daemon.pluginsGet(entityType, record.id, environmentUrl, profileName);
            const selected = entityType === 'assembly' ? found.assembly : found.package;
            const name = selected?.['name'];
            if (typeof name !== 'string' || !name) {
                throw new Error('it was not found. Refresh the tree and select it again');
            }
            if (entityType === 'assembly' && selected?.['packageId']) {
                this.postMessage({ command: 'error', message: `Assembly "${name}" belongs to a plug-in package. Select the package and use Update Package Binary instead.` });
                return;
            }
            const confirmed = await this.confirmWrite(
                `Upload "${fileName}" as the new content of ${entityType} "${name}"?`, 'Upload', { environmentUrl, profileName });
            if (!confirmed) return;

            await vscode.window.withProgress(
                { location: vscode.ProgressLocation.Notification, title: `Updating ${entityType} ${name}...` },
                async () => {
                    if (entityType === 'assembly') {
                        await this.daemon.pluginsRegisterAssembly(record, content, undefined, environmentUrl, profileName);
                    } else {
                        await this.daemon.pluginsRegisterPackage(record, content, undefined, environmentUrl, profileName);
                    }
                }
            );
            await this.loadTree();
        } catch (error) {
            const msg = error instanceof Error ? error.message : String(error);
            this.postMessage({ command: 'error', message: `Failed to update ${entityType}: ${msg}` });
        }
    }

    private async handleRegister(message: Extract<PluginsPanelWebviewToHost, { command: 'registerEntity' }>): Promise<void> {
        const { entityType, fields, parentId } = message;

        if (!isFormEntityType(entityType)) {
            this.postMessage({ command: 'error', message: `Failed to register ${entityType}: Unknown entity type for registration: ${entityType}` });
            return;
        }
        const target = await this.confirmWrite(`Register a new ${nodeLabel(entityType)}?`, 'Register');
        if (!target) return;

        try {
            await vscode.window.withProgress(
                { location: vscode.ProgressLocation.Notification, title: `Registering ${entityType}...` },
                async () => {
                    if (isServiceEndpointEntityType(entityType)) {
                        await this.daemon.serviceEndpointsRegister(
                            serviceEndpointRpcFields(entityType, fields, false), target.environmentUrl, target.profileName);
                        return;
                    }
                    switch (entityType) {
                        case 'step':
                            await this.daemon.pluginsRegisterStep(pluginRpcFields('step', fields, parentId), target.environmentUrl, target.profileName);
                            break;
                        case 'image':
                            await this.daemon.pluginsRegisterImage(pluginRpcFields('image', fields, parentId), target.environmentUrl, target.profileName);
                            break;
                        case 'customApi':
                            await this.daemon.customApisRegister(fields, target.environmentUrl, target.profileName);
                            break;
                        default:
                            throw new Error(`Unknown entity type for registration: ${entityType}`);
                    }
                }
            );

            // Reload tree to reflect new registration
            await this.loadTree();
        } catch (error) {
            const msg = error instanceof Error ? error.message : String(error);
            this.postMessage({ command: 'error', message: `Failed to register ${entityType}: ${msg}` });
        }
    }

    private async handleUpdate(message: Extract<PluginsPanelWebviewToHost, { command: 'updateEntity' }>): Promise<void> {
        const { entityType, id, fields } = message;
        const sameEnvironment = this.captureEnvironment();
        // The webview dropped the endpoint's record when it posted the edit, and reads it again on this.
        const endpointRead = (): EndpointRead | undefined => isServiceEndpointEntityType(entityType)
            ? { nodeId: serviceEndpointNodeId(id), seq: this.nextDetailSeq(), retry: sameEnvironment() }
            : undefined;

        if (!isFormEntityType(entityType)) {
            this.postMessage({ command: 'error', message: `Failed to update ${entityType}: Unknown entity type for update: ${entityType}` });
            return;
        }

        // An endpoint's edit form carries the target its record was read from. It must still be the
        // panel's, so the confirmation names it and the write goes to it.
        let readFrom: PluginDetailTarget | undefined;
        if (isServiceEndpointEntityType(entityType)) {
            try {
                readFrom = 'target' in message ? message.target : undefined;
                requireEndpointUpdateTarget(readFrom, this.environmentUrl, this.profileName);
            } catch (error) {
                const msg = error instanceof Error ? error.message : String(error);
                this.postMessage({ command: 'error', message: `Failed to update ${entityType}: ${msg}`, endpoint: endpointRead() });
                return;
            }
        }
        const target = await this.confirmWrite(`Update ${nodeLabel(entityType)} "${formName(fields, id)}"?`, 'Update',
            readFrom && { environmentUrl: readFrom.environmentUrl, profileName: readFrom.profileName });
        if (!target) {
            const endpoint = endpointRead();
            if (endpoint) this.postMessage({ command: 'endpointEditCancelled', endpoint });
            return;
        }

        try {
            await vscode.window.withProgress(
                { location: vscode.ProgressLocation.Notification, title: `Updating ${entityType}...` },
                async () => {
                    if (isServiceEndpointEntityType(entityType)) {
                        await this.daemon.serviceEndpointsUpdate(
                            id, serviceEndpointRpcFields(entityType, fields, true), target.environmentUrl, target.profileName);
                        return;
                    }
                    switch (entityType) {
                        case 'step':
                            await this.daemon.pluginsUpdateStep(id, pluginRpcFields('step', fields, undefined, true), target.environmentUrl, target.profileName);
                            break;
                        case 'image':
                            await this.daemon.pluginsUpdateImage(id, pluginRpcFields('image', fields, undefined, true), target.environmentUrl, target.profileName);
                            break;
                        case 'customApi':
                            await this.daemon.customApisUpdate(id, fields, target.environmentUrl, target.profileName);
                            break;
                        default:
                            throw new Error(`Unknown entity type for update: ${entityType}`);
                    }
                }
            );
        } catch (error) {
            // The outcome of a write is always reported, even after an environment switch.
            const msg = error instanceof Error ? error.message : String(error);
            this.postMessage({ command: 'error', message: `Failed to update ${entityType}: ${msg}`, endpoint: endpointRead() });
            return;
        }

        await this.refreshAfterUpdate(entityType, id, sameEnvironment, target);
    }

    /** Reads the updated record back and refreshes its tree node (and, for a service endpoint, its detail). */
    private async refreshAfterUpdate(entityType: string, id: string, sameEnvironment: () => boolean, target?: PluginDetailTarget): Promise<void> {
        // Only the refreshed view of the node is guarded.
        const isCurrent = this.beginRequest(`refresh:${id}`);
        // Taken before the read-back starts, so it outranks any detail read that began before the save.
        const seq = this.nextDetailSeq();
        if (isServiceEndpointEntityType(entityType) && sameEnvironment()) {
            this.postMessage({ command: 'endpointWriteFinished', nodeId: serviceEndpointNodeId(id), seq });
        }
        try {
            // Reload detail for the updated node, routing through the correct endpoint
            let updatedEntity: Record<string, unknown> | null;
            const isServiceEndpoint = isServiceEndpointEntityType(entityType);
            if (entityType === 'customApi') {
                const result = await this.daemon.customApisGet(id, this.environmentUrl, this.profileName);
                updatedEntity = result.api as unknown as Record<string, unknown>;
            } else if (isServiceEndpoint && target) {
                const result = await this.daemon.serviceEndpointsGet(id, target.environmentUrl, target.profileName);
                updatedEntity = result.endpoint as unknown as Record<string, unknown>;
            } else {
                const result = await this.daemon.pluginsGet(entityType, id, this.environmentUrl, this.profileName);
                updatedEntity = result.assembly ?? result.package ?? result.pluginType ?? result.step ?? result.image ?? null;
            }
            if (!sameEnvironment() || !isCurrent()) return;
            this.postMessage({
                command: 'nodeUpdated',
                node: {
                    // A service endpoint update carries the daemon's GUID; its tree node is keyed serviceendpoint:<GUID>.
                    id: isServiceEndpoint ? serviceEndpointNodeId(id) : id,
                    name: String(updatedEntity?.['name'] ?? id),
                    // Service endpoint tree nodes all carry the 'serviceEndpoint' node type.
                    nodeType: isServiceEndpoint ? 'serviceEndpoint' : entityType,
                },
            });
            if (isServiceEndpoint && target && updatedEntity) {
                // The saved record becomes the node's detail (and the next edit's source) if that node
                // is still selected; the webview ignores it otherwise (plugin-detail-state.ts).
                this.postMessage({ command: 'detailLoaded', detail: updatedEntity, nodeId: serviceEndpointNodeId(id), seq, target });
            }
        } catch (error) {
            if (!sameEnvironment() || !isCurrent()) return;
            const msg = error instanceof Error ? error.message : String(error);
            if (isServiceEndpointEntityType(entityType)) {
                this.postMessage({ command: 'error', endpoint: { nodeId: serviceEndpointNodeId(id), seq, retry: false },
                    message: `The change was saved, but the record could not be read again: ${msg}. Select it again.` });
            } else {
                this.postMessage({ command: 'error', message: `Failed to update ${entityType}: ${msg}` });
            }
        }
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

<div id="reconnect-banner" style="display:none; background: var(--vscode-inputValidation-infoBackground, #063b49); color: var(--vscode-foreground); padding: 6px 12px; text-align: center; font-size: 12px;">
    Connection restored. Data may be stale. <a href="#" id="reconnect-refresh" style="color: var(--vscode-textLink-foreground);">Refresh</a>
</div>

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
        <input type="checkbox" id="hide-hidden-check" /> <span>Hide Disabled</span>
    </label>
    <label class="toolbar-checkbox" title="Hide Microsoft-managed assemblies">
        <input type="checkbox" id="hide-microsoft-check" /> <span>Hide Microsoft</span>
    </label>
    ${getEnvironmentPickerHtml()}
</div>

<div id="endpoint-error" role="alert" hidden></div>
<div class="content">
    <div id="tree-container" class="tree-pane">
        <div class="empty-state" id="empty-state">Loading plugin registrations...</div>
    </div>
    <div id="resize-handle" class="resize-handle"></div>
    <div id="detail-panel" class="detail-pane">
        <div class="detail-tabs-bar">
            <button class="detail-tab active" data-tab="details">Details</button>
            <button class="detail-tab" data-tab="steps">Steps</button>
            <button class="detail-tab" data-tab="images">Images</button>
        </div>
        <div class="detail-tab-content" id="tab-details"></div>
        <div class="detail-tab-content" id="tab-steps"></div>
        <div class="detail-tab-content" id="tab-images"></div>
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

/** The record id of the selected tree node an assembly or package upload replaces. */
function uploadTargetId(nodeId: unknown): string {
    const id = typeof nodeId === 'string' ? recordIdOf(nodeId.trim()) : '';
    if (!id) {
        throw new Error('select the assembly or package to update in the tree first');
    }
    return id;
}
