import { afterEach, describe, expect, it, vi } from 'vitest';

import { runPanelScript } from './panelScriptHost.js';

// The records as the daemon sends them: { value, formatted } for every value that Dataverse formats.
const date = (value: string, formatted: string) => ({ value, formatted });
const rows = [
    { name: 'B', createdon: date('2025-12-01T10:00:00Z', '12/1/2025 10:00 AM'), revenue: { value: 900, formatted: '$900.00' }, rating: { value: 3, formatted: 'Cold' } },
    { name: 'C', createdon: date('2026-02-01T10:00:00Z', '2/1/2026 10:00 AM'), revenue: { value: 10000, formatted: '$10,000.00' }, rating: { value: 1, formatted: 'Hot' } },
    { name: 'A', createdon: date('2026-11-01T10:00:00Z', '11/1/2026 10:00 AM'), revenue: { value: 2000, formatted: '$2,000.00' }, rating: { value: 2, formatted: 'Warm' } },
];
const columns = ['name', 'createdon', 'revenue', 'rating'].map(logicalName => ({ logicalName }));
const result = (records: unknown[]) => ({ success: true, columns, records, count: records.length, moreRecords: false, pageNumber: 1 });

async function open(records: unknown[] = rows) {
    vi.useFakeTimers();
    const page = await runPanelScript(() => import('../../../panels/webview/query-panel.js'));
    page.send({ command: 'queryResult', data: result(records) });
    const wrapper = page.element('results-wrapper');
    return {
        ...page,
        /** The first column of the rows drawn, from the top. */
        names: () => [...wrapper.innerHTML.matchAll(/<td data-row="\d+" data-col="0">([^<]*)</g)].map(m => m[1]),
        clickHeading: (col: number) => wrapper.fire('mousedown', { target: { closest: () => ({ dataset: { col: String(col) } }) } }),
        filter: (term: string) => {
            page.element('filter-input').value = term;
            page.element('filter-input').fire('input');
            vi.advanceTimersByTime(200);
        },
    };
}

describe('Data Explorer grid sorting', () => {
    afterEach(() => { vi.useRealTimers(); vi.unstubAllGlobals(); });

    it.each([
        ['a date column by date', 1, ['B', 'C', 'A']],
        ['a money column by amount', 2, ['B', 'A', 'C']],
        ['a choice column by its label', 3, ['B', 'C', 'A']],
    ])('sorts %s', async (_what, col, expected) => {
        const grid = await open();

        grid.clickHeading(col);

        expect(grid.names()).toEqual(expected);
    });

    it('keeps the filter when a heading is clicked', async () => {
        const grid = await open();
        grid.filter('$900');

        grid.clickHeading(0);

        expect(grid.names()).toEqual(['B']);
    });

    it('keeps the order that the arrow shows after Load More', async () => {
        const grid = await open([{ name: 'M' }, { name: 'C' }]);
        grid.clickHeading(0);

        grid.send({ command: 'appendResults', data: result([{ name: 'A' }]) });

        expect(grid.names()).toEqual(['A', 'C', 'M']);
    });
});
