/**
 * How the Plugins panel arranges its tree: the three views, the filters, and which rows are visible.
 * Pure functions, called by the webview and by the tests.
 */
import type { PluginNodeType, PluginTreeData, PluginTreeNode } from './plugin-messages.js';

export type PluginViewMode = 'assembly' | 'message' | 'entity';

export interface PluginTreeFilter {
    hideDisabled: boolean;
    hideMicrosoft: boolean;
    /** Lower case; empty for no search. */
    search: string;
}

export interface FlatNode {
    node: PluginTreeNode;
    depth: number;
    expanded: boolean;
}

/** The tree data's root arrays, in display order. */
function rootsOf(data: PluginTreeData): PluginTreeNode[] {
    return [...data.packages, ...data.assemblies, ...data.serviceEndpoints, ...data.customApis, ...data.dataSources];
}

function collectSteps(nodes: readonly PluginTreeNode[]): PluginTreeNode[] {
    return nodes.flatMap(node => [...(node.nodeType === 'step' ? [node] : []), ...collectSteps(node.children ?? [])]);
}

interface Group {
    /** Lower case, so spellings that differ only in case fall together. */
    key: string;
    /** The first spelling seen. */
    label: string;
    steps: PluginTreeNode[];
}

const GROUP_BY = {
    message: (step: PluginTreeNode) => step.step?.message || '(no message)',
    entity: (step: PluginTreeNode) => {
        const entity = step.step?.entity ?? '';
        return entity === '' || entity.toLowerCase() === 'none' ? 'Global (no entity)' : entity;
    },
} as const;

function groupSteps(steps: readonly PluginTreeNode[], by: keyof typeof GROUP_BY): Group[] {
    const groups = new Map<string, Group>();
    for (const step of steps) {
        const label = GROUP_BY[by](step);
        const key = label.toLowerCase();
        const group = groups.get(key);
        if (group) group.steps.push(step);
        else groups.set(key, { key, label, steps: [step] });
    }
    return [...groups.values()].sort((a, b) => a.label.localeCompare(b.label));
}

function groupNodes(steps: readonly PluginTreeNode[], outer: 'message' | 'entity'): PluginTreeNode[] {
    const inner = outer === 'message' ? 'entity' : 'message';
    const nodeType: Record<'message' | 'entity', PluginNodeType> = { message: 'messageGroup', entity: 'entityGroup' };
    return groupSteps(steps, outer).map(group => ({
        // The prefix keeps a group's id apart from every record's.
        id: `__group__${outer}/${group.key}`,
        name: group.label,
        nodeType: nodeType[outer],
        children: groupSteps(group.steps, inner).map(sub => ({
            id: `__group__${outer}/${group.key}/${sub.key}`,
            name: sub.label,
            nodeType: nodeType[inner],
            children: sub.steps,
        })),
    }));
}

/**
 * The roots of a view. The Assembly view shows the data as it is. The Message and Entity views group
 * every step, a service endpoint's included, by the message and table the daemon returned for it,
 * then list the endpoints (their steps are in the groups), custom APIs and data sources.
 */
export function viewRoots(data: PluginTreeData, mode: PluginViewMode): PluginTreeNode[] {
    if (mode === 'assembly') return rootsOf(data);
    return [
        ...groupNodes(collectSteps([...data.packages, ...data.assemblies, ...data.serviceEndpoints]), mode),
        ...data.serviceEndpoints.map(endpoint => ({ ...endpoint, children: [] })),
        ...data.customApis,
        ...data.dataSources,
    ];
}

/** Whether the filters leave this node in the tree, whatever its descendants are. */
function passesFilters(node: PluginTreeNode, filter: PluginTreeFilter): boolean {
    if (filter.hideDisabled && node.nodeType === 'step' && node.isEnabled === false) return false;
    return !(filter.hideMicrosoft && node.isMicrosoft);
}

/** The counts under the tree: "2 packages \u2014 336 custom APIs". What "Hide Microsoft" leaves out is said. */
export function treeSummary(data: PluginTreeData, filter: PluginTreeFilter): string {
    let hidden = false;
    const count = (nodes: readonly PluginTreeNode[], one: string, many = `${one}s`): string[] => {
        if (nodes.length === 0) return [];
        const left = nodes.filter(node => passesFilters(node, filter)).length;
        if (left < nodes.length) hidden = true;
        return [`${left < nodes.length ? `${left} of ` : ''}${nodes.length} ${nodes.length === 1 ? one : many}`];
    };
    const isWebhook = (endpoint: PluginTreeNode): boolean => endpoint.contractType === 'Webhook';
    const parts = [
        ...count(data.packages, 'package'),
        ...count(data.assemblies, 'assembly', 'assemblies'),
        ...count(data.serviceEndpoints.filter(isWebhook), 'webhook'),
        ...count(data.serviceEndpoints.filter(e => !isWebhook(e)), 'service endpoint'),
        ...count(data.customApis, 'custom API'),
        ...count(data.dataSources, 'data source'),
    ];
    if (parts.length === 0) return 'No registrations';
    return parts.join(' \u2014 ') + (hidden ? ' (Microsoft hidden)' : '');
}

function matchesSearch(node: PluginTreeNode, search: string): boolean {
    return node.name.toLowerCase().includes(search) || (node.children ?? []).some(child => matchesSearch(child, search));
}

/**
 * The rows of a view, in order: the nodes the filters leave, below expanded parents. A search also
 * opens every parent of a match, and leaves everything below a match to be opened.
 */
export function flattenTree(
    nodes: readonly PluginTreeNode[], expandedIds: ReadonlySet<string>, filter: PluginTreeFilter, depth = 0,
): FlatNode[] {
    const rows: FlatNode[] = [];
    for (const node of nodes) {
        if (!passesFilters(node, filter)) continue;
        if (filter.search && !matchesSearch(node, filter.search)) continue;
        const children = node.children ?? [];
        const isMatch = node.name.toLowerCase().includes(filter.search);
        const openedBySearch = !isMatch && children.some(child => matchesSearch(child, filter.search));
        const expanded = expandedIds.has(node.id) || openedBySearch;
        rows.push({ node, depth, expanded });
        if (expanded) rows.push(...flattenTree(children, expandedIds, isMatch ? { ...filter, search: '' } : filter, depth + 1));
    }
    return rows;
}

/** The ids of every node that has children. */
export function expandableIds(nodes: readonly PluginTreeNode[]): string[] {
    return nodes.flatMap(node => node.children?.length ? [node.id, ...expandableIds(node.children)] : []);
}

/** The ids of a node's ancestors in a view, outermost first, or undefined when the view does not have it. */
export function ancestorsOf(nodes: readonly PluginTreeNode[], id: string): string[] | undefined {
    for (const node of nodes) {
        if (node.id === id) return [];
        const below = ancestorsOf(node.children ?? [], id);
        if (below) return [node.id, ...below];
    }
    return undefined;
}

/** A record's node anywhere in the tree data. */
export function findNode(data: PluginTreeData | null, id: string | null): PluginTreeNode | undefined {
    if (!data || id === null) return undefined;
    const find = (nodes: readonly PluginTreeNode[]): PluginTreeNode | undefined => {
        for (const node of nodes) {
            const found = node.id === id ? node : find(node.children ?? []);
            if (found) return found;
        }
        return undefined;
    };
    return find(rootsOf(data));
}

/** The tree data without a node (and what is below it). */
export function withoutNode(data: PluginTreeData, id: string): PluginTreeData {
    const prune = (nodes: readonly PluginTreeNode[]): PluginTreeNode[] => nodes
        .filter(node => node.id !== id)
        .map(node => node.children ? { ...node, children: prune(node.children) } : node);
    return {
        ...data,
        assemblies: prune(data.assemblies),
        packages: prune(data.packages),
        serviceEndpoints: prune(data.serviceEndpoints),
        customApis: prune(data.customApis),
        dataSources: prune(data.dataSources),
    };
}
