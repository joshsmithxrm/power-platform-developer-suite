/** Builds the Plugins panel's tree from the daemon's lists. Every node's children are in it. */
import type { DataProvidersListResponse, PluginAssemblyInfoDto, PluginsListResponse, PluginStepInfoDto } from '../daemonClient.js';

import type { PluginTreeData, PluginTreeNode } from './webview/shared/plugin-messages.js';
import { serviceEndpointNodeId } from './webview/shared/plugin-nodes.js';

const IMAGE_BADGES: Readonly<Record<string, string>> = { PreImage: 'Pre', PostImage: 'Post', Both: 'Pre and Post' };

function stepNode(step: PluginStepInfoDto): PluginTreeNode {
    return {
        id: step.id ?? `step:${step.name}`,
        name: step.name,
        nodeType: 'step',
        isEnabled: step.isEnabled,
        step: { message: step.message, entity: step.entity },
        children: step.images.map(image => ({
            id: image.id ?? `image:${image.name}`,
            name: image.name,
            nodeType: 'image',
            badge: IMAGE_BADGES[image.imageType] ?? image.imageType,
        })),
    };
}

function versioned(record: { name: string; version?: string }): string {
    return record.version ? `${record.name} (${record.version})` : record.name;
}

export function assemblyNodeId(assembly: PluginAssemblyInfoDto): string {
    return assembly.id ?? `assembly:${assembly.name}`;
}

function assemblyNode(assembly: PluginAssemblyInfoDto): PluginTreeNode {
    return {
        id: assemblyNodeId(assembly),
        name: versioned(assembly),
        nodeType: 'assembly',
        children: assembly.types.map(type => ({
            id: type.id ?? `type:${type.typeName}`,
            name: type.typeName,
            nodeType: 'type',
            children: type.steps.map(stepNode),
        })),
    };
}

type CustomApi = PluginsListResponse['customApis'][number];

function customApiNode(api: CustomApi): PluginTreeNode {
    const member = (nodeType: 'customApiParameter' | 'customApiProperty') =>
        (parameter: CustomApi['requestParameters'][number]): PluginTreeNode => ({
            id: `${nodeType.toLowerCase()}:${parameter.id}`,
            name: parameter.uniqueName,
            nodeType,
            badge: parameter.type,
            isManaged: parameter.isManaged,
            detail: parameter,
        });
    return {
        id: `customapi:${api.id}`,
        name: api.displayName || api.uniqueName,
        nodeType: 'customApi',
        isManaged: api.isManaged,
        badge: api.isFunction ? 'Function' : undefined,
        children: [
            ...api.requestParameters.map(member('customApiParameter')),
            ...api.responseProperties.map(member('customApiProperty')),
        ],
    };
}

function dataProviderNode(provider: DataProvidersListResponse['providers'][number]): PluginTreeNode {
    return {
        id: `dataprovider:${provider.id}`,
        name: provider.name,
        nodeType: 'dataProvider',
        isManaged: provider.isManaged,
        detail: provider,
    };
}

function count(items: readonly unknown[], one: string, many = `${one}s`): string[] {
    return items.length === 0 ? [] : [`${items.length} ${items.length === 1 ? one : many}`];
}

export function buildPluginTree(plugins: PluginsListResponse, providers: DataProvidersListResponse['providers']): PluginTreeData {
    const packages: PluginTreeNode[] = plugins.packages.map(pkg => ({
        id: pkg.id ?? `package:${pkg.name}`,
        name: versioned(pkg),
        nodeType: 'package',
        children: pkg.assemblies.map(assemblyNode),
    }));

    // plugins/list also returns a package's assemblies on their own; they are shown once, in the package.
    const packaged = new Set(plugins.packages.flatMap(pkg => pkg.assemblies.map(a => a.name)));
    const assemblies = plugins.assemblies.filter(a => !packaged.has(a.name)).map(assemblyNode);

    const serviceEndpoints: PluginTreeNode[] = plugins.serviceEndpoints.map(endpoint => ({
        id: serviceEndpointNodeId(endpoint.id),
        name: endpoint.name,
        nodeType: 'serviceEndpoint',
        isManaged: endpoint.isManaged,
        badge: endpoint.isWebhook ? 'Webhook' : endpoint.contractType,
        contractType: endpoint.contractType,
        children: endpoint.steps.map(stepNode),
    }));

    const customApis = plugins.customApis.map(customApiNode);

    const sourceIds = new Set(plugins.dataSources.map(source => source.id));
    const dataSources: PluginTreeNode[] = [
        ...plugins.dataSources.map((source): PluginTreeNode => ({
            id: `datasource:${source.id}`,
            name: source.name,
            nodeType: 'dataSource',
            detail: source,
            children: providers.filter(p => p.dataSourceId === source.id).map(dataProviderNode),
        })),
        // Providers whose data source is not in the list.
        ...providers.filter(p => !p.dataSourceId || !sourceIds.has(p.dataSourceId)).map(dataProviderNode),
    ];

    const summary = [
        ...count(packages, 'package'),
        ...count(assemblies, 'assembly', 'assemblies'),
        ...count(plugins.serviceEndpoints.filter(e => e.isWebhook), 'webhook'),
        ...count(plugins.serviceEndpoints.filter(e => !e.isWebhook), 'service endpoint'),
        ...count(customApis, 'custom API'),
        ...count(dataSources, 'data source'),
    ];

    return {
        assemblies, packages, serviceEndpoints, customApis, dataSources,
        statusSummary: summary.length > 0 ? summary.join(' \u2014 ') : 'No registrations',
    };
}
