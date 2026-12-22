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
    PluginDetailTarget,
    PluginTreeData,
    PluginTreeNode,
    PluginEntityChild,
} from './webview/shared/message-types.js';
import { assertNever } from './webview/shared/assert-never.js';
import { pluginRpcFields } from './webview/shared/plugin-form-fields.js';
import { isServiceEndpointEntityType, requireEndpointUpdateTarget, serviceEndpointNodeId, serviceEndpointRpcFields } from './webview/shared/service-endpoint-form.js';

export class PluginsPanel extends WebviewPanelBase<PluginsPanelWebviewToHost, PluginsPanelHostToWebview> {
    private static instances: PluginsPanel[] = [];
    private static nextId = 1;
    private readonly panelId: number;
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
            case 'toggleStep':
                await this.handleToggle(message.id, message.enabled);
                break;
            case 'unregister':
                await this.handleUnregister(message);
                break;
            case 'downloadBinary':
                await this.handleDownload(message);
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

    private async handleToggle(id: string, enabled: boolean): Promise<void> {
        const sameEnvironment = this.captureEnvironment();
        try {
            await vscode.window.withProgress(
                { location: vscode.ProgressLocation.Notification, title: `${enabled ? 'Enabling' : 'Disabling'} step...` },
                async () => {
                    await this.daemon.pluginsToggleStep(id, enabled, this.environmentUrl, this.profileName);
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
            const result = await this.daemon.pluginsGet('step', id, this.environmentUrl, this.profileName);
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

    private async handleUnregister(message: Extract<PluginsPanelWebviewToHost, { command: 'unregister' }>): Promise<void> {
        const { entityType, id, force } = message;

        const confirm = await vscode.window.showWarningMessage(
            `Unregister ${entityType} '${id}'? This cannot be undone.`,
            { modal: true },
            'Unregister',
        );
        if (confirm !== 'Unregister') return;

        try {
            await vscode.window.withProgress(
                { location: vscode.ProgressLocation.Notification, title: `Unregistering ${entityType}...` },
                async () => {
                    await this.daemon.pluginsUnregister(entityType, id, force, this.environmentUrl, this.profileName);
                }
            );
            this.postMessage({ command: 'nodeRemoved', nodeId: id });
        } catch (error) {
            const msg = error instanceof Error ? error.message : String(error);
            this.postMessage({ command: 'error', message: `Failed to unregister: ${msg}` });
        }
    }

    private async handleDownload(message: Extract<PluginsPanelWebviewToHost, { command: 'downloadBinary' }>): Promise<void> {
        const { entityType, id } = message;

        try {
            const result = await vscode.window.withProgress(
                { location: vscode.ProgressLocation.Notification, title: 'Downloading binary...' },
                async () => this.daemon.pluginsDownloadBinary(entityType, id, this.environmentUrl, this.profileName)
            );

            const uri = await vscode.window.showSaveDialog({
                defaultUri: vscode.Uri.file(result.fileName),
                filters: { 'DLL Files': ['dll'], 'All Files': ['*'] },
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
     * has an assembly with the same id, so an upload is refused once the panel has moved (#2164).
     */
    private async handleUpload(message: Extract<PluginsPanelWebviewToHost, { command: 'uploadBinary' }>): Promise<void> {
        const { entityType, content, target } = message;
        if (!target || target.environmentUrl !== this.environmentUrl || target.profileName !== this.profileName) {
            void vscode.window.showErrorMessage(
                `The ${entityType} was not updated: the panel has moved to another environment or profile since its tree was loaded. Select the ${entityType} again.`);
            return;
        }

        try {
            const record = { id: uploadTargetId(message.id) };
            const { environmentUrl, profileName } = target;
            await vscode.window.withProgress(
                { location: vscode.ProgressLocation.Notification, title: `Updating ${entityType}...` },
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

        try {
            await vscode.window.withProgress(
                { location: vscode.ProgressLocation.Notification, title: `Registering ${entityType}...` },
                async () => {
                    if (isServiceEndpointEntityType(entityType)) {
                        await this.daemon.serviceEndpointsRegister(
                            serviceEndpointRpcFields(entityType, fields, false), this.environmentUrl, this.profileName);
                        return;
                    }
                    switch (entityType) {
                        case 'step':
                            await this.daemon.pluginsRegisterStep(pluginRpcFields('step', fields, parentId), this.environmentUrl, this.profileName);
                            break;
                        case 'image':
                            await this.daemon.pluginsRegisterImage(pluginRpcFields('image', fields, parentId), this.environmentUrl, this.profileName);
                            break;
                        case 'customApi':
                            await this.daemon.customApisRegister(fields, this.environmentUrl, this.profileName);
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
        const target = 'target' in message ? message.target : undefined;
        const sameEnvironment = this.captureEnvironment();

        try {
            await vscode.window.withProgress(
                { location: vscode.ProgressLocation.Notification, title: `Updating ${entityType}...` },
                async () => {
                    if (isServiceEndpointEntityType(entityType)) {
                        requireEndpointUpdateTarget(target, this.environmentUrl, this.profileName);
                        await this.daemon.serviceEndpointsUpdate(
                            id, serviceEndpointRpcFields(entityType, fields, true), target.environmentUrl, target.profileName);
                        return;
                    }
                    switch (entityType) {
                        case 'step':
                            await this.daemon.pluginsUpdateStep(id, pluginRpcFields('step', fields, undefined, true), this.environmentUrl, this.profileName);
                            break;
                        case 'image':
                            await this.daemon.pluginsUpdateImage(id, pluginRpcFields('image', fields, undefined, true), this.environmentUrl, this.profileName);
                            break;
                        case 'customApi':
                            await this.daemon.customApisUpdate(id, fields, this.environmentUrl, this.profileName);
                            break;
                        default:
                            throw new Error(`Unknown entity type for update: ${entityType}`);
                    }
                }
            );
        } catch (error) {
            // The outcome of a write is always reported, even after an environment switch.
            const msg = error instanceof Error ? error.message : String(error);
            const endpoint = isServiceEndpointEntityType(entityType)
                ? { nodeId: serviceEndpointNodeId(id), seq: this.nextDetailSeq(), retry: sameEnvironment() }
                : undefined;
            this.postMessage({ command: 'error', message: `Failed to update ${entityType}: ${msg}`, endpoint });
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
<body>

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
    const value = typeof nodeId === 'string' ? nodeId.trim() : '';
    // Tree node ids may carry a type prefix ("assembly:<id>"), as in loadDetail.
    const colonIdx = value.indexOf(':');
    const id = colonIdx >= 0 ? value.slice(colonIdx + 1) : value;
    if (!id) {
        throw new Error('select the assembly or package to update in the tree first');
    }
    return id;
}
