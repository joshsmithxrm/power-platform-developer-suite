import { describe, expect, it } from 'vitest';

import type { PluginsListResponse } from '../../daemonClient.js';
import { buildPluginTree } from '../../panels/pluginTreeData.js';
import type { PluginTreeNode } from '../../panels/webview/shared/plugin-messages.js';
import { registerActionApplies, sameTarget } from '../../panels/webview/shared/plugin-nodes.js';
import {
    ancestorsOf, expandableIds, findNode, flattenTree, treeSummary, viewRoots, withoutNode, type PluginTreeFilter,
} from '../../panels/webview/shared/plugin-tree-view.js';

const step = (id: string, message: string, entity: string, over: object = {}) => ({
    id, name: `Step ${id}`, message, entity, stage: 'PostOperation', mode: 'Synchronous', executionOrder: 1, isEnabled: true, images: [], ...over,
});
const image = (id: string, imageType: string) => ({ id, name: `Image ${id}`, entityAlias: id, imageType });
const parameter = { id: 'p1', uniqueName: 'Amount', type: 'Integer', isManaged: false };

const PLUGINS = {
    packages: [{ id: 'pkg', name: 'Contoso.Package', version: '1.0.0', assemblies: [{ id: 'a2', name: 'Packaged', types: [] }] }],
    assemblies: [
        { id: 'a2', name: 'Packaged', types: [] },
        {
            id: 'a1', name: 'Contoso', version: '1.0.0.0', types: [{
                id: 't1', typeName: 'Contoso.Plugin', steps: [
                    // The names say nothing about the message or table, which is what broke the grouping (#2275).
                    step('s1', 'Update', 'account', { images: [image('i1', 'PreImage'), image('i2', 'Both')] }),
                    step('s2', 'update', 'Account', { isEnabled: false }),
                    step('s3', 'Publish', 'none'),
                ],
            }],
        },
        { id: 'a3', name: 'Microsoft.Something', types: [{ id: 't3', typeName: 'M', steps: [] }] },
    ],
    serviceEndpoints: [
        { id: 'e1', name: 'orders', contractType: 'Queue', isWebhook: false, authType: 'SASKey', isManaged: false, steps: [step('s4', 'Create', 'contact')] },
        { id: 'e2', name: 'hook', contractType: 'Webhook', isWebhook: true, authType: 'WebhookKey', isManaged: false, steps: [] },
    ],
    customApis: [{ id: 'c1', uniqueName: 'new_Api', displayName: 'Api', isFunction: true, isManaged: false, requestParameters: [parameter], responseProperties: [] }],
    dataSources: [{ id: 'd1', name: 'source', isManaged: false }],
} as unknown as PluginsListResponse;
const PROVIDERS = [
    { id: 'v1', name: 'in source', dataSourceId: 'd1', isManaged: false }, { id: 'v2', name: 'alone', dataSourceId: 'other', isManaged: false },
] as unknown as Parameters<typeof buildPluginTree>[1];

const data = buildPluginTree(PLUGINS, PROVIDERS);
const NO_FILTER: PluginTreeFilter = { hideDisabled: false, hideMicrosoft: false, search: '' };
/** The tree as names, to compare its shape. */
const outline = (nodes: readonly PluginTreeNode[]): unknown[] =>
    nodes.map(n => n.children?.length ? { [n.name]: outline(n.children) } : n.name);

describe('the tree the panel builds', () => {
    it('has every level under each root, images included (#2274), with nothing left to load', () => {
        expect(outline(data.assemblies)).toEqual([
            { 'Contoso (1.0.0.0)': [{ 'Contoso.Plugin': [{ 'Step s1': ['Image i1', 'Image i2'] }, 'Step s2', 'Step s3'] }] },
            { 'Microsoft.Something': ['M'] },
        ]);
        expect(findNode(data, 'i2')).toMatchObject({ nodeType: 'image', badge: 'Pre and Post' });
        expect(outline(data.packages)).toEqual([{ 'Contoso.Package (1.0.0)': ['Packaged'] }]);
        expect(outline(data.serviceEndpoints)).toEqual([{ orders: ['Step s4'] }, 'hook']);
        expect(outline(data.dataSources)).toEqual([{ source: ['in source'] }, 'alone']);
    });

    it('leaves out only the package\'s own assembly, not another one with its name', () => {
        const other = { id: 'old', name: 'Packaged', version: '0.9.0.0', types: [{ id: 't9', typeName: 'Old.Plugin', steps: [step('s9', 'Update', 'account')] }] };
        const tree = buildPluginTree({ ...PLUGINS, assemblies: [...PLUGINS.assemblies, other] }, PROVIDERS);
        expect(tree.assemblies.map(a => a.id)).toEqual(['a1', 'a3', 'old']);
        expect(findNode(tree, 's9')).toBeDefined();
    });

    it('opens a custom API with parameters, which carry their own detail (#2276)', () => {
        expect(outline(data.customApis)).toEqual([{ Api: ['Amount'] }]);
        expect(findNode(data, 'customapiparameter:p1')).toMatchObject({ nodeType: 'customApiParameter', detail: parameter });
    });

    it('counts what it shows', () => {
        expect(treeSummary(data, NO_FILTER)).toBe('1 package \u2014 2 assemblies \u2014 1 webhook \u2014 1 service endpoint \u2014 1 custom API \u2014 2 data sources');
    });
});

describe('the Message and Entity views (#2275)', () => {
    const groups = (mode: 'message' | 'entity') => outline(viewRoots(data, mode).filter(n => n.nodeType.endsWith('Group')));

    it('group every step, a service endpoint\'s included, by its message and table', () => {
        expect(groups('message')).toEqual([
            { Create: [{ contact: ['Step s4'] }] },
            { Publish: [{ 'Global (no entity)': ['Step s3'] }] },
            { Update: [{ account: [{ 'Step s1': ['Image i1', 'Image i2'] }, 'Step s2'] }] },
        ]);
        expect(groups('entity')).toEqual([
            { account: [{ Update: [{ 'Step s1': ['Image i1', 'Image i2'] }, 'Step s2'] }] },
            { contact: [{ Create: ['Step s4'] }] },
            { 'Global (no entity)': [{ Publish: ['Step s3'] }] },
        ]);
    });

    it('show each step once, and still list the endpoints', () => {
        const ids = expandableIds(viewRoots(data, 'message'));
        const rows = flattenTree(viewRoots(data, 'message'), new Set(ids), NO_FILTER).map(row => row.node.id);
        expect(rows.filter(id => id === 's4')).toHaveLength(1);
        expect(rows).toEqual(expect.arrayContaining(['serviceendpoint:e1', 'serviceendpoint:e2', 'customapi:c1']));
    });
});

describe('visible rows', () => {
    const rows = (filter: Partial<PluginTreeFilter>, expanded: string[] = []) =>
        flattenTree(viewRoots(data, 'assembly'), new Set(expanded), { ...NO_FILTER, ...filter }).map(row => `${row.depth} ${row.node.id}`);

    it('are the children of expanded nodes, indented', () => {
        expect(rows({}, ['a1', 't1']).slice(1, 6)).toEqual(['0 a1', '1 t1', '2 s1', '2 s2', '2 s3']);
    });

    it('leave out disabled steps and Microsoft assemblies when asked', () => {
        expect(rows({ hideDisabled: true }, ['a1', 't1'])).not.toContain('2 s2');
        expect(rows({ hideMicrosoft: true })).not.toContain('0 a3');
    });

    it('leave out what is Microsoft\'s of every kind, and the counts say so', () => {
        const api = (id: string, uniqueName: string, over: object) =>
            ({ id, uniqueName, displayName: uniqueName, isManaged: true, requestParameters: [], responseProperties: [], ...over });
        const endpoint = (id: string, name: string) => ({ id, name, contractType: 'Queue', isWebhook: false, isManaged: true, steps: [] });
        const tree = buildPluginTree({
            packages: [{ id: 'k1', name: 'mspp_Microsoft.Pages', assemblies: [] }, { id: 'k2', name: 'ppds_Demo', assemblies: [] }],
            assemblies: [
                { id: 'a1', name: 'Microsoft.Something', version: '1.0', types: [] },
                { id: 'a2', name: 'Microsoft.Crm.ServiceBus', version: '9.0', types: [] },
            ],
            serviceEndpoints: [endpoint('e1', 'Managed Data Lake'), endpoint('e2', 'partner queue')],
            customApis: [
                api('c1', 'AddFeedback', { pluginTypeName: 'Microsoft.PowerApps.AddFeedbackPlugin' }), api('c2', 'AIReply', {}), api('c3', 'msdyn_CreateEntity', {}),
                api('c4', 'isv_Quote', { pluginTypeName: 'Isv.Quote' }), api('c5', 'isv_Event', {}), api('c6', 'new_Own', { isManaged: false }),
            ],
            dataSources: [{ id: 'd1', name: 'Insights Store Data Source' }, { id: 'd2', name: 'Orders' }],
        } as unknown as PluginsListResponse, [
            { id: 'v1', name: 'Insights Store Data Provider', dataSourceName: 'msdyn_datalakeds', isManaged: true },
            { id: 'v2', name: 'Partner Data Provider', dataSourceName: 'isv_orders', isManaged: true },
        ]);
        const filter = { ...NO_FILTER, hideMicrosoft: true };
        expect(flattenTree(viewRoots(tree, 'assembly'), new Set(), filter).map(row => row.node.id)).toEqual([
            'k2', 'a2', 'serviceendpoint:e2', 'customapi:c4', 'customapi:c5', 'customapi:c6', 'datasource:d2', 'dataprovider:v2',
        ]);
        expect(treeSummary(tree, filter)).toBe('1 of 2 packages \u2014 1 of 2 assemblies \u2014 1 of 2 service endpoints'
            + ' \u2014 3 of 6 custom APIs \u2014 2 of 4 data sources (Microsoft hidden)');
    });

    it('show a search\'s matches with their parents open', () => {
        expect(rows({ search: 'image i1' })).toEqual(['0 a1', '1 t1', '2 s1', '3 i1']);
    });

    it('show what is below a search\'s match when it is opened', () => {
        const ids = (expanded: string[]) => flattenTree(viewRoots(data, 'assembly'), new Set(expanded), { ...NO_FILTER, search: 'contoso.plugin' }).map(row => row.node.id);
        expect(ids([])).toEqual(['a1', 't1']);
        expect(ids(['t1'])).toEqual(['a1', 't1', 's1', 's2', 's3']);
    });
});

describe('finding and removing nodes', () => {
    it('finds the parents of a node in the view on screen', () => {
        expect(ancestorsOf(viewRoots(data, 'assembly'), 'i1')).toEqual(['a1', 't1', 's1']);
        expect(ancestorsOf(viewRoots(data, 'message'), 's1')).toEqual(['__group__message/update', '__group__message/update/account']);
        expect(ancestorsOf(viewRoots(data, 'message'), 'a1')).toBeUndefined();
    });

    it('removes a node with what is below it, and leaves the original data alone', () => {
        const without = withoutNode(data, 't1');
        expect(findNode(without, 's1')).toBeUndefined();
        expect(findNode(without, 'a1')?.children).toEqual([]);
        expect(findNode(data, 's1')).toBeDefined();
    });
});

describe('the Register menu', () => {
    const target = { environmentUrl: 'https://a.crm.dynamics.com' };
    const actions = ['step', 'image', 'assemblyContent', 'packageContent', 'webhook', 'serviceEndpoint'] as const;
    const offered = (id: string | null, at: typeof target | null = target) => actions.filter(a => registerActionApplies(a, findNode(data, id), at));

    it.each([
        ['t1', ['step']], ['serviceendpoint:e1', ['step']], ['s1', ['image']], ['a1', ['assemblyContent']], ['pkg', ['packageContent']], ['customapi:c1', []],
    ])('offers for %s: %j, besides a new endpoint', (id, expected) => {
        expect(offered(id)).toEqual([...expected, 'webhook', 'serviceEndpoint']);
    });

    it('offers nothing without an environment', () => {
        expect(offered('t1', null)).toEqual([]);
    });
});

it('treats a target as the same only when environment and profile both match, and a missing one as no match', () => {
    const a = { environmentUrl: 'https://a', profileName: 'dev' };
    expect(sameTarget(a, { ...a })).toBe(true);
    expect(sameTarget(a, { ...a, profileName: 'x' })).toBe(false);
    expect(sameTarget(a, { environmentUrl: 'https://a' })).toBe(false);
    expect(sameTarget(null, null)).toBe(false);
});
