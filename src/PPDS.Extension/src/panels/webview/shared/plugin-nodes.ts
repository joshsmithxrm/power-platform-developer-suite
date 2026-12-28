/** Ids of the Plugins tree's nodes, and which actions each node offers. */
import type { PluginDetailTarget, PluginNodeType, PluginTreeNode, ReadableNodeType, StepHandler } from './plugin-messages.js';

/** The Plugins tree's node id for a service endpoint or webhook (the daemon's id is a bare GUID). */
export function serviceEndpointNodeId(endpointId: string): string {
    return `serviceendpoint:${endpointId}`;
}

/** The record id of a tree node: tree ids are a GUID or `prefix:GUID` (for example `serviceendpoint:<id>`). */
export function recordIdOf(nodeId: string): string {
    const colon = nodeId.indexOf(':');
    return colon >= 0 ? nodeId.slice(colon + 1) : nodeId;
}

const READABLE_NODE_TYPES: ReadonlySet<PluginNodeType> = new Set<ReadableNodeType>([
    'package', 'assembly', 'type', 'step', 'image', 'serviceEndpoint', 'customApi',
]);

/** Whether the daemon can read this node's record for the detail pane. */
export function isReadableNodeType(nodeType: PluginNodeType): nodeType is ReadableNodeType {
    return READABLE_NODE_TYPES.has(nodeType);
}

/** Whether two targets are the same environment and profile. A missing target matches nothing. */
export function sameTarget(a: PluginDetailTarget | null | undefined, b: PluginDetailTarget | null | undefined): boolean {
    return !!a && !!b && a.environmentUrl === b.environmentUrl && a.profileName === b.profileName;
}

/** What a step registered on this node runs, or undefined when a step cannot be registered on it. */
export function stepHandlerOf(node: PluginTreeNode | null | undefined): StepHandler | undefined {
    switch (node?.nodeType) {
        case 'type': return { type: 'pluginType', id: recordIdOf(node.id) };
        case 'serviceEndpoint': return { type: 'serviceEndpoint', id: recordIdOf(node.id) };
        default: return undefined;
    }
}

/** The items of the panel's Register menu. */
export type RegisterAction = 'assembly' | 'package' | 'step' | 'image' | 'assemblyContent' | 'packageContent' | 'webhook' | 'serviceEndpoint';

/** Whether a Register menu item applies to the selected node. Without an environment, none does. */
export function registerActionApplies(
    action: RegisterAction, selected: PluginTreeNode | null | undefined, target: PluginDetailTarget | null,
): boolean {
    if (!target) return false;
    switch (action) {
        case 'assembly':
        case 'package':
        case 'webhook':
        case 'serviceEndpoint': return true;
        case 'step': return stepHandlerOf(selected) !== undefined;
        case 'image': return selected?.nodeType === 'step';
        case 'assemblyContent': return selected?.nodeType === 'assembly';
        case 'packageContent': return selected?.nodeType === 'package';
    }
}
