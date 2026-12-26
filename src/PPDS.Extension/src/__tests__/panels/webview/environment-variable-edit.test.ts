import { afterEach, describe, expect, it, vi } from 'vitest';

import { runPanelScript } from './panelScriptHost.js';

vi.mock('../../../panels/webview/shared/data-table.js', () => ({
    DataTable: class { setItems(): void {} forget(): void {} },
}));
vi.mock('../../../panels/webview/shared/solution-filter.js', () => ({
    SolutionFilter: class { setSolutions(): void {} setSelectedId(): void {} },
}));

async function edit(currentValue: string | null, type = 'String') {
    const page = await runPanelScript(() => import('../../../panels/webview/environment-variables-panel.js'));
    page.send({ command: 'editVariableDialog', schemaName: 'ppds_text', displayName: 'Text', type, currentValue });
    const container = page.element('edit-dialog-input-container');
    return {
        container,
        textArea: container.querySelector('textarea'),
        select: container.querySelector('select'),
        save: () => {
            page.element('edit-dialog-save').fire('click');
            return page.posted.find(m => m.command === 'saveVariable')?.value;
        },
    };
}

describe('Environment Variables edit form', () => {
    afterEach(() => vi.unstubAllGlobals());

    // A one-line input removes line breaks from its value, so a text value needs a text area.
    it.each(['first line\nsecond line', '\nstarts with a line break', 'first line\r\nsecond line'])(
        'sends back an unchanged text value as it was: %j', async value => {
            const form = await edit(value);

            expect(form.container.innerHTML).not.toContain('<input');
            // What a browser's text area makes of the value
            form.textArea!.value = form.textArea!.value.replace(/\r\n/g, '\n');
            expect(form.save()).toBe(value);
        });

    it.each([
        ['yes', 'yes'], ['Yes', 'yes'], ['true', 'yes'], ['True', 'yes'],
        ['no', 'no'], ['NO', 'no'], ['false', 'no'],
    ])('opens a Yes/No variable that is "%s" as "%s", and Save sends that', async (currentValue, expected) => {
        const form = await edit(currentValue, 'Boolean');

        expect(form.select?.value).toBe(expected);
        expect(form.select?.children.map(o => o.value)).toEqual(['yes', 'no']);
        expect(form.save()).toBe(expected);
    });

    it.each([[null, '(no current value)'], ['<b>on</b>', '<b>on</b> (not yes or no)']])(
        'shows a Yes/No value that is neither (%s) and saves only what the user chose', async (currentValue, text) => {
            const form = await edit(currentValue, 'Boolean');

            expect(form.select?.children[0]).toMatchObject({ value: '', textContent: text, disabled: true });
            expect(form.select?.value).toBe('');
            expect(form.container.innerHTML).toBe('');
            expect(form.save()).toBeUndefined();

            form.select!.value = 'yes';
            expect(form.save()).toBe('yes');
        });
});
