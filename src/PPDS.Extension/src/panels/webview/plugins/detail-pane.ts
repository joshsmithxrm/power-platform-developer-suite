/** The Plugins panel's detail pane: a record's values, and its Update action. */
import { button } from './form-controls.js';

/** "executionOrder" as "Execution Order". */
function formatKey(key: string): string {
    return key
        .replace(/([a-z\d])([A-Z])/g, '$1 $2')
        .replace(/([A-Z]+)([A-Z][a-z])/g, '$1 $2')
        .replace(/^./, c => c.toUpperCase());
}

/** A value as text, or undefined to leave it out. */
function formatValue(value: unknown): string | undefined {
    if (value === null || value === undefined || value === '') return undefined;
    if (typeof value === 'boolean') return value ? 'Yes' : 'No';
    if (typeof value === 'string') {
        if (!/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}/.test(value)) return value;
        const date = new Date(value);
        return Number.isNaN(date.getTime()) ? value : date.toLocaleString();
    }
    if (typeof value === 'number') return String(value);
    if (Array.isArray(value)) {
        // The records in a list, such as a custom API's parameters, by their names.
        const names = value.map((item: unknown) => typeof item === 'object' && item !== null
            ? (item as { uniqueName?: unknown; name?: unknown }).uniqueName ?? (item as { name?: unknown }).name
            : item);
        return names.length > 0 ? names.filter(name => name !== undefined).map(String).join(', ') : undefined;
    }
    return undefined;
}

export class DetailPane {
    constructor(private readonly pane: HTMLElement) {}

    clear(): void {
        this.pane.replaceChildren();
        this.pane.classList.remove('visible');
    }

    /** Shows a record. `update` is its edit action, when the panel has a form for it. */
    show(detail: object, update?: { label: string; run: () => void }): void {
        const table = document.createElement('table');
        table.className = 'detail-table';
        for (const [key, value] of Object.entries(detail)) {
            const text = formatValue(value);
            if (text === undefined) continue;
            const row = table.insertRow();
            const keyCell = row.insertCell();
            keyCell.className = 'detail-key';
            keyCell.textContent = formatKey(key);
            const valueCell = row.insertCell();
            valueCell.className = 'detail-value';
            valueCell.textContent = text;
        }
        this.pane.replaceChildren(table);
        if (update) {
            const actions = document.createElement('div');
            actions.className = 'form-actions detail-actions';
            actions.appendChild(button(update.label, 'primary', update.run));
            this.pane.prepend(actions);
        }
        this.pane.classList.add('visible');
    }

    /** Removes the Update action, so it never opens a record that is out of date or no longer selected. */
    removeActions(): void {
        this.pane.querySelectorAll('.detail-actions').forEach(element => element.remove());
    }

    showError(message: string): void {
        const element = document.createElement('div');
        element.className = 'error-state';
        element.textContent = message;
        this.pane.replaceChildren(element);
        this.pane.classList.add('visible');
    }
}
