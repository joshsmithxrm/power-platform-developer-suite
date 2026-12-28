import { afterEach, describe, expect, it, vi } from 'vitest';

import { runPanelScript } from './panelScriptHost.js';

type Reference = { logicalName: string };
const table = vi.hoisted(() => ({ items: [] as Reference[] }));

vi.mock('../../../panels/webview/shared/data-table.js', () => ({
    DataTable: class {
        setItems(items: Reference[]): void { table.items = items; }
        getItems(): Reference[] { return table.items; }
        forget(): void {}
    },
}));
vi.mock('../../../panels/webview/shared/solution-filter.js', () => ({
    SolutionFilter: class { setSolutions(): void {} setSelectedId(): void {} },
}));

const references = Array.from({ length: 150 }, (_, i) => ({
    logicalName: `ppds_ref_${String(i).padStart(3, '0')}`, connectionId: 'c1', connectionStatus: 'Connected',
}));

async function open() {
    vi.useFakeTimers();
    const page = await runPanelScript(() => import('../../../panels/webview/connection-references-panel.js'));
    page.send({ command: 'connectionReferencesLoaded', references, totalCount: references.length, filtersApplied: [] });
    return {
        ...page,
        search: (term: string) => {
            page.element('search-input').value = term;
            page.element('search-input').fire('input');
            vi.advanceTimersByTime(200);
        },
    };
}

describe('Connection References search', () => {
    afterEach(() => { vi.useRealTimers(); vi.unstubAllGlobals(); });

    // The table draws only the rows in view, so it has to hold the matches alone.
    it('gives the table the matching references, also ones far down the list', async () => {
        const panel = await open();

        panel.search('ref_140');

        expect(table.items.map(r => r.logicalName)).toEqual(['ppds_ref_140']);

        panel.search('');

        expect(table.items).toHaveLength(150);
    });

    it('keeps the references that the search hides when one of the others is bound', async () => {
        const panel = await open();
        panel.search('ref_140');

        panel.send({ command: 'connectionBound', detail: { logicalName: 'ppds_ref_140', connectionId: 'c2', connectionStatus: 'Connected', isBound: true, flows: [] } });
        panel.search('');

        expect(table.items).toHaveLength(150);
    });
});
