/** The controls that help fill in a message, a table or a list of columns. The rules are in shared/plugin-choices.ts. */
import { choiceMatches, hasColumn, withColumn } from '../shared/plugin-choices.js';
import type { Choice } from '../shared/plugin-messages.js';

import { button, checkbox, field, note, textInput } from './form-controls.js';

let nextListId = 0;

/** Offers matching names while the person types in `input`. Returns the field with its label. */
export function suggestingField(label: string, input: HTMLInputElement, load: () => Promise<readonly Choice[]>): HTMLDivElement {
    const list = document.createElement('datalist');
    list.id = `plugin-choices-${++nextListId}`;
    input.setAttribute('list', list.id);
    input.autocomplete = 'off';
    const problem = note('');
    problem.hidden = true;
    load().then(
        choices => list.append(...choices.map(choice => {
            const option = document.createElement('option');
            option.value = choice.value;
            if (choice.label) option.label = choice.label;
            return option;
        })),
        (error: unknown) => {
            problem.textContent = `No suggestions, but the name can be typed: ${error instanceof Error ? error.message : String(error)}`;
            problem.hidden = false;
        },
    );
    const element = field(label, input);
    element.append(list, problem);
    return element;
}

export interface ColumnPicker {
    /** The field with its label, the button and the list. */
    element: HTMLElement;
    /** Applies a change to the table, or to whether the field can be used. */
    refresh(): void;
}

/**
 * A comma-separated field with a list to tick columns in. `table` is the table to choose from now;
 * without one there is nothing to choose, and `noTable` says so.
 */
export function columnPicker(
    label: string, area: HTMLTextAreaElement, table: () => string | undefined, noTable: string,
    load: (table: string) => Promise<readonly Choice[]>,
): ColumnPicker {
    const list = document.createElement('div');
    list.className = 'column-list';
    list.setAttribute('role', 'group');
    list.setAttribute('aria-label', 'Columns');
    const search = textInput();
    search.placeholder = 'Search columns';
    search.setAttribute('aria-label', 'Search columns');
    const status = note('');
    status.setAttribute('role', 'status');
    const panel = document.createElement('div');
    panel.className = 'column-picker';
    panel.append(search, status, list);
    const toggle = button('Choose Columns\u2026', 'secondary', () => {
        if (openTable === undefined) void open();
        else close();
    });
    toggle.classList.add('column-picker-toggle');

    const stale = note('');
    stale.setAttribute('role', 'status');
    stale.hidden = true;
    /** The table the field's columns were last chosen or typed for. */
    let chosenFor = table();
    const showStale = (): void => {
        const now = table();
        stale.hidden = !area.value.trim() || !chosenFor || !now || now === chosenFor;
        if (!stale.hidden) stale.textContent = `These columns were chosen for ${chosenFor}. Check that ${now} has them.`;
    };
    const columnsChanged = (): void => {
        chosenFor = table();
        showStale();
    };

    /** The table whose columns are listed; undefined while the list is closed. */
    let openTable: string | undefined;
    let rows: { choice: Choice; box: HTMLInputElement; row: HTMLElement }[] = [];

    const close = (): void => {
        openTable = undefined;
        rows = [];
        panel.hidden = true;
        toggle.setAttribute('aria-expanded', 'false');
    };
    const filter = (): void => {
        for (const { choice, row } of rows) row.hidden = !choiceMatches(choice, search.value);
        status.textContent = rows.some(({ row }) => !row.hidden) ? '' : 'No columns found.';
    };
    const showChosen = (): void => {
        for (const { choice, box } of rows) box.checked = hasColumn(area.value, choice.value);
    };
    const open = async (): Promise<void> => {
        const wanted = table();
        if (!wanted) return;
        openTable = wanted;
        search.value = '';
        list.replaceChildren();
        status.textContent = 'Loading columns\u2026';
        panel.hidden = false;
        toggle.setAttribute('aria-expanded', 'true');
        search.focus();
        try {
            const choices = await load(wanted);
            // Closed, or another table's list opened, meanwhile.
            if (openTable !== wanted || rows.length > 0) return;
            rows = choices.map(choice => {
                const box = checkbox(false);
                box.addEventListener('change', () => {
                    area.value = withColumn(area.value, choice.value, box.checked);
                    columnsChanged();
                });
                const row = document.createElement('label');
                row.className = 'column-row';
                const name = document.createElement('span');
                name.textContent = choice.label ? `${choice.value} (${choice.label})` : choice.value;
                row.append(box, name);
                return { choice, box, row };
            });
            list.replaceChildren(...rows.map(({ row }) => row));
            showChosen();
            filter();
        } catch (error) {
            if (openTable === wanted) status.textContent = `The columns could not be read: ${error instanceof Error ? error.message : String(error)}`;
        }
    };
    search.addEventListener('input', filter);
    area.addEventListener('input', () => {
        showChosen();
        columnsChanged();
    });
    // Escape closes the list and not the form around it.
    panel.addEventListener('keydown', event => {
        if (event.key !== 'Escape') return;
        event.stopPropagation();
        close();
        toggle.focus();
    });
    close();

    const element = document.createElement('div');
    element.className = 'column-field';
    element.append(field(label, area), stale, toggle, panel);
    return {
        element,
        refresh: () => {
            const now = table();
            showStale();
            toggle.disabled = area.disabled || !now;
            toggle.title = now || area.disabled ? '' : noTable;
            if (openTable !== undefined && (toggle.disabled || openTable !== now)) close();
        },
    };
}
