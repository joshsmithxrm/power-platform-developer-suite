import { afterEach, describe, expect, it, vi } from 'vitest';

import { FakeElement, runPanelScript } from './panelScriptHost.js';

const table = vi.hoisted(() => ({ options: undefined as any }));

vi.mock('../../../panels/webview/shared/data-table.js', () => ({
    DataTable: class {
        constructor(options: unknown) { table.options = options; }
        setItems(): void {}
        clearSelection(): void {}
        forget(): void {}
    },
}));
vi.mock('../../../panels/webview/shared/solution-filter.js', () => ({
    SolutionFilter: class { setSolutions(): void {} setSelectedId(): void {} },
}));

const resources = [1, 2, 3].map(n => ({ id: `id-${n}`, name: `ppds_/script${n}.js`, typeName: 'JavaScript', isTextType: true }));

async function open() {
    const page = await runPanelScript(() => import('../../../panels/webview/web-resources-panel.js'));
    page.send({ command: 'webResourcesLoaded', resources, requestId: 1, totalCount: 3 });
    const content = page.element('content');
    return {
        clickRow: (index: number) => table.options.onRowClick(resources[index]),
        /** A click on the name link, in the order the browser calls the listeners: the row is inside `content`. */
        clickName: (index: number) => {
            const link = new FakeElement('span');
            link.dataset = { wrId: resources[index].id, wrName: resources[index].name, wrText: 'true', wrType: '3' };
            let stopped = false;
            const event = { target: { closest: () => link }, stopPropagation: () => { stopped = true; } };
            content.fire('click', event, true);
            if (stopped) return;
            table.options.onRowClick(resources[index]);
            content.fire('click', event, false);
        },
        highlighted: () => resources.filter(r => table.options.rowClassName?.(r) === 'selected').map(r => r.id),
        publish: () => {
            page.element('publish-btn').fire('click');
            return page.posted.find(m => m.command === 'publishSelected')?.ids;
        },
        button: page.element('publish-btn'),
        posted: page.posted,
    };
}

describe('Web Resources panel selection', () => {
    afterEach(() => vi.unstubAllGlobals());

    it('publishes exactly the rows that are highlighted, and says how many on the button', async () => {
        const panel = await open();

        panel.clickRow(0);
        panel.clickRow(1);

        expect(panel.highlighted()).toEqual(['id-1', 'id-2']);
        expect(panel.button.textContent).toBe('Publish (2)');
        expect(panel.publish()).toEqual(['id-1', 'id-2']);
    });

    it('does not select a web resource that was only opened', async () => {
        const panel = await open();

        panel.clickName(0);
        panel.clickRow(2);

        expect(panel.posted).toContainEqual(expect.objectContaining({ command: 'openWebResource', id: 'id-1' }));
        expect(panel.publish()).toEqual(['id-3']);
    });
});
