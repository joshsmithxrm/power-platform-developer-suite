import { afterEach, describe, expect, it, vi } from 'vitest';

import { runPanelScript } from './panelScriptHost.js';

const table = vi.hoisted(() => ({ columns: [] as { key: string; sortValue?: (row: unknown) => string | number }[] }));

vi.mock('../../../panels/webview/shared/data-table.js', () => ({
    DataTable: class {
        constructor(options: { columns: typeof table.columns }) { table.columns = options.columns; }
    },
}));
vi.mock('../../../panels/webview/shared/solution-filter.js', () => ({
    SolutionFilter: class {},
}));

const panels: [string, string[], () => Promise<unknown>][] = [
    ['Web Resources', ['createdOn', 'modifiedOn'], () => import('../../../panels/webview/web-resources-panel.js')],
    ['Environment Variables', ['modifiedOn'], () => import('../../../panels/webview/environment-variables-panel.js')],
    ['Connection References', ['modifiedOn'], () => import('../../../panels/webview/connection-references-panel.js')],
];

// The text shown starts with the name of the month, so these need a sort value to sort by date.
describe('date columns of the list panels', () => {
    afterEach(() => vi.unstubAllGlobals());

    it.each(panels)('%s sorts %j by date', async (_panel, keys, load) => {
        await runPanelScript(load);
        const dates = ['2026-01-05T09:00:00Z', '2024-12-05T09:00:00Z', null, '2025-04-05T09:00:00Z'];

        for (const key of keys) {
            const column = table.columns.find(c => c.key === key)!;
            const values = dates.map(date => column.sortValue?.({ [key]: date }));
            expect(values.sort()).toEqual(['', '2024-12-05T09:00:00Z', '2025-04-05T09:00:00Z', '2026-01-05T09:00:00Z']);
        }
    });
});
