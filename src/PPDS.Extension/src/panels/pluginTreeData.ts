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

// Microsoft's records in an environment, by what the daemon's lists hold. None of them has a publisher.

/** Microsoft's prefixes. Every other publisher's customizations need a prefix, so a name without one is Microsoft's too. */
function isMicrosoftName(name: string): boolean {
    return !name.includes('_') || /^(msdyn[a-z]*|mspp|msft|cascadeasync)_/i.test(name);
}

function isMicrosoftAssembly(name: string): boolean {
    return /^microsoft\./i.test(name) && name.toLowerCase() !== 'microsoft.crm.servicebus';
}

function isMicrosoftApi(api: CustomApi): boolean {
    // Some of Microsoft's run no plug-in type that the environment shows.
    return api.isManaged && (api.pluginTypeName ? /^microsoft\./i.test(api.pluginTypeName) : isMicrosoftName(api.uniqueName));
}

function isMicrosoftProvider(provider: DataProvider): boolean {
    return provider.isManaged && (!provider.dataSourceName || isMicrosoftName(provider.dataSourceName));
}

/** "Insights Store Data Source" and "Insights Store Data Provider" are one pair. */
function pairName(name: string): string {
    return name.toLowerCase().replace(/ (data provider|data source|dp|ds)$/, '');
}

/** The managed endpoint that Dataverse brings along. Another managed endpoint can be any publisher's. */
const MICROSOFT_ENDPOINT = 'Managed Data Lake';

export function assemblyNodeId(assembly: PluginAssemblyInfoDto): string {
    return assembly.id ?? `assembly:${assembly.name}`;
}

function assemblyNode(assembly: PluginAssemblyInfoDto): PluginTreeNode {
    return {
        id: assemblyNodeId(assembly),
        name: versioned(assembly),
        nodeType: 'assembly',
        isMicrosoft: isMicrosoftAssembly(assembly.name),
        children: assembly.types.map(type => ({
            id: type.id ?? `type:${type.typeName}`,
            name: type.typeName,
            nodeType: 'type',
            children: type.steps.map(stepNode),
        })),
    };
}

type CustomApi = PluginsListResponse['customApis'][number];
type DataProvider = DataProvidersListResponse['providers'][number];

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
        isMicrosoft: isMicrosoftApi(api),
        badge: api.isFunction ? 'Function' : undefined,
        children: [
            ...api.requestParameters.map(member('customApiParameter')),
            ...api.responseProperties.map(member('customApiProperty')),
        ],
    };
}

function dataProviderNode(provider: DataProvider): PluginTreeNode {
    return {
        id: `dataprovider:${provider.id}`,
        name: provider.name,
        nodeType: 'dataProvider',
        isManaged: provider.isManaged,
        isMicrosoft: isMicrosoftProvider(provider),
        detail: provider,
    };
}

export function buildPluginTree(plugins: PluginsListResponse, providers: DataProvidersListResponse['providers']): PluginTreeData {
    const packages: PluginTreeNode[] = plugins.packages.map(pkg => ({
        id: pkg.id ?? `package:${pkg.name}`,
        name: versioned(pkg),
        nodeType: 'package',
        isMicrosoft: pkg.name.toLowerCase().startsWith('mspp_microsoft'),
        children: pkg.assemblies.map(assemblyNode),
    }));

    // plugins/list also returns a package's assemblies on their own; they are shown once, in the package.
    // Another assembly can have the same name, so they are compared by id.
    const packaged = new Set(plugins.packages.flatMap(pkg => pkg.assemblies.map(a => a.id ?? a.name)));
    const assemblies = plugins.assemblies.filter(a => !packaged.has(a.id ?? a.name)).map(assemblyNode);

    const serviceEndpoints: PluginTreeNode[] = plugins.serviceEndpoints.map(endpoint => ({
        id: serviceEndpointNodeId(endpoint.id),
        name: endpoint.name,
        nodeType: 'serviceEndpoint',
        isManaged: endpoint.isManaged,
        isMicrosoft: endpoint.isManaged && endpoint.name === MICROSOFT_ENDPOINT,
        badge: endpoint.isWebhook ? 'Webhook' : endpoint.contractType,
        contractType: endpoint.contractType,
        children: endpoint.steps.map(stepNode),
    }));

    const customApis = plugins.customApis.map(customApiNode);

    const sourceIds = new Set(plugins.dataSources.map(source => source.id));
    // The list of data sources has only names, so a source is known by its provider.
    const microsoftPairs = new Set(providers.filter(isMicrosoftProvider).map(p => pairName(p.name)));
    const isMicrosoftSource = (source: { id: string; name: string }): boolean => {
        const own = providers.filter(p => p.dataSourceId === source.id);
        return own.length > 0 ? own.every(isMicrosoftProvider) : microsoftPairs.has(pairName(source.name));
    };
    const dataSources: PluginTreeNode[] = [
        ...plugins.dataSources.map((source): PluginTreeNode => ({
            id: `datasource:${source.id}`,
            name: source.name,
            nodeType: 'dataSource',
            isMicrosoft: isMicrosoftSource(source),
            detail: source,
            children: providers.filter(p => p.dataSourceId === source.id).map(dataProviderNode),
        })),
        // Providers whose data source is not in the list.
        ...providers.filter(p => !p.dataSourceId || !sourceIds.has(p.dataSourceId)).map(dataProviderNode),
    ];

    return { assemblies, packages, serviceEndpoints, customApis, dataSources };
}
