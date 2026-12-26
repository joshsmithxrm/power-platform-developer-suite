import { button, byId, el, icon } from '../shared/elements.js';
import { openMenu } from '../shared/menu.js';
import { SINCE_LABELS, type TraceFilterView, type TraceSince } from '../shared/trace-filter.js';
import { splitTypeName } from '../shared/trace-text.js';

/** How long the search waits for the next key. Each search is a question to Dataverse. */
const SEARCH_DELAY_MS = 400;

/** The search box and the chips. They only show the filter and report the one the user wants instead. */
export class FilterRow {
    private filter: TraceFilterView;
    private readonly search = byId<HTMLInputElement>('search-input');
    private readonly chips = byId('chips');
    private timer: ReturnType<typeof setTimeout> | undefined;

    constructor(filter: TraceFilterView, private readonly onChange: (filter: TraceFilterView) => void) {
        this.filter = filter;
        this.search.addEventListener('input', () => {
            clearTimeout(this.timer);
            this.timer = setTimeout(() => this.applySearch(), SEARCH_DELAY_MS);
        });
        this.search.addEventListener('keydown', event => {
            if (event.key === 'Enter') this.applySearch();
            else if (event.key === 'Escape' && this.search.value) {
                this.search.value = '';
                this.applySearch();
            } else return;
            event.stopPropagation();
        });
        this.show(filter);
    }

    /** Shows a filter that was set from outside, such as from a row's menu. A text not yet searched for is dropped. */
    show(filter: TraceFilterView): void {
        clearTimeout(this.timer);
        this.filter = filter;
        if (this.search.value.trim() !== filter.search) this.search.value = filter.search;
        this.drawChips();
    }

    private applySearch(): void {
        clearTimeout(this.timer);
        const search = this.search.value.trim();
        if (search === this.filter.search) return;
        // Both are about the plugin, and the chip would keep out what the text finds.
        this.change({ search, ...(search && { plugin: undefined }) });
    }

    private change(part: Partial<TraceFilterView>): void {
        this.filter = { ...this.filter, ...part };
        this.drawChips();
        this.onChange(this.filter);
    }

    private drawChips(): void {
        const { exceptions, slow, since, plugin, message, table, operation } = this.filter;
        const focused = (document.activeElement as HTMLElement | null)?.dataset.chip;
        const time = this.toggle('since', SINCE_LABELS[since], since !== 'any', () => openMenu(time, 'Time', [
            ...(Object.entries(SINCE_LABELS) as [TraceSince, string][]).map(([id, label]) => ({
                label, checked: id === since, run: () => this.change({ since: id }),
            })),
        ]));
        time.removeAttribute('aria-pressed');
        time.setAttribute('aria-haspopup', 'menu');
        time.title = 'When the trace was written. A daily job in Dataverse deletes traces that are older than 24 hours.';
        time.append(icon('chevron-down'));
        this.chips.replaceChildren(
            this.toggle('exceptions', 'Exceptions', exceptions, () => this.change({ exceptions: !exceptions }), 'error'),
            this.toggle('slow', 'Slower than 1 s', slow, () => this.change({ slow: !slow })),
            time,
            ...[
                plugin && this.removable('plugin', splitTypeName(plugin).className, 'Only the plugin'),
                message && this.removable('message', message, 'Only the message'),
                table && this.removable('table', table, 'Only the table'),
                operation && this.removable('operation', 'One operation', 'Only the traces with the correlation ID', operation),
            ].filter((chip): chip is HTMLButtonElement => !!chip),
        );
        if (focused) this.chips.querySelector<HTMLElement>(`[data-chip="${focused}"]`)?.focus();
    }

    private toggle(id: string, label: string, isOn: boolean, onClick: () => void, name?: string): HTMLButtonElement {
        return button(label, onClick, { class: isOn ? 'chip on' : 'chip', icon: name, attributes: { 'aria-pressed': String(isOn), 'data-chip': id } });
    }

    private removable(key: 'plugin' | 'message' | 'table' | 'operation', label: string, what: string, value = label): HTMLButtonElement {
        const chip = button('', () => {
            this.change({ [key]: undefined });
            this.search.focus();
        }, { class: 'chip on', title: `${what} ${value}. Click to remove it.`, attributes: { 'data-chip': key } });
        chip.append(el('span', { class: 'chip-text' }, label), icon('close'));
        return chip;
    }
}
