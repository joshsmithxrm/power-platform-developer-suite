import { button, el, icon } from './elements.js';

export interface GridColumn<T> {
    id: string;
    label: string;
    /** A CSS grid track, such as "84px" or "minmax(110px, 2fr)". */
    width: string;
    alignRight?: boolean;
    title?: string;
    render: (item: T) => Node | string;
    /** Sorts ascending. A column without it can't be sorted by. */
    compare?: (a: T, b: T) => number;
}

export interface GridSort {
    column: string;
    descending: boolean;
}

interface GridListOptions<T> {
    label: string;
    columns: readonly GridColumn<T>[];
    idOf: (item: T) => string;
    /** The whole row in words, for a screen reader. */
    describe: (item: T) => string;
    rowClass: (item: T) => string;
    rowTitle: (item: T) => string;
    /** The heading an item stands under. Shown only in the order the items were given in. */
    headingOf: (item: T) => string;
    /** The selection changed. `current` is the row the keyboard is on. */
    onSelect: (current: T, how: 'mouse' | 'keyboard') => void;
    /** Enter on a row. */
    onOpen: (item: T) => void;
    onMenu: (item: T, at: { x: number; y: number }) => void;
    onSort: (sort: GridSort | null) => void;
}

/** Every row and heading is this high, which the style sheet sets as well. So a scroll position gives the rows to draw. */
const ROW_HEIGHT = 27;
const EXTRA_ROWS = 12;

type Entry<T> = { heading: string } | { item: T; index: number };

let nextId = 1;

/**
 * A list of any length that draws only the rows in view. It is one stop for the Tab key: the arrow keys, Page Up and
 * Down, Home and End move in it, Shift extends the selection, and Ctrl+A selects every row.
 */
export class GridList<T> {
    private items: T[] = [];
    private sorted: T[] = [];
    private entries: Entry<T>[] = [];
    private entryOfItem: number[] = [];
    private sort: GridSort | null = null;
    private current: string | null = null;
    private anchor: string | null = null;
    private readonly selected = new Set<string>();
    private readonly prefix = `grid-${nextId++}-`;
    private readonly head: HTMLElement;
    private readonly body = el('div', { class: 'grid-body', attributes: { role: 'rowgroup' } });

    constructor(private readonly grid: HTMLElement, private readonly options: GridListOptions<T>) {
        grid.classList.add('grid');
        grid.tabIndex = 0;
        for (const [name, value] of Object.entries({
            role: 'grid', 'aria-label': options.label, 'aria-multiselectable': 'true', 'aria-colcount': String(options.columns.length),
        })) grid.setAttribute(name, value);
        grid.style.setProperty('--grid-columns', options.columns.map(c => c.width).join(' '));
        this.head = el('div', { class: 'grid-row grid-head', attributes: { role: 'row' } });
        grid.append(this.head, this.body);
        this.drawHead();

        grid.addEventListener('scroll', () => this.draw());
        new ResizeObserver(() => this.draw()).observe(grid);
        grid.addEventListener('keydown', event => this.onKey(event));
        this.body.addEventListener('click', event => {
            const item = this.itemAt(event.target);
            if (item === undefined) return;
            this.choose(this.sorted.indexOf(item), { extend: event.shiftKey, toggle: event.ctrlKey || event.metaKey }, 'mouse');
        });
        // Also for the menu key, which the browser reports on the list itself.
        grid.addEventListener('contextmenu', event => event.preventDefault());
        this.body.addEventListener('contextmenu', event => {
            const item = this.itemAt(event.target);
            if (item === undefined) return;
            if (!this.selected.has(options.idOf(item))) this.mark(this.sorted.indexOf(item), {});
            options.onMenu(item, { x: event.clientX, y: event.clientY });
        });
    }

    /** Shows these items in this order, or in the order of the column the user chose. The selection keeps what is still there. */
    setItems(items: readonly T[]): void {
        this.items = [...items];
        const ids = new Set(items.map(this.options.idOf));
        for (const id of this.selected) if (!ids.has(id)) this.selected.delete(id);
        if (this.current && !ids.has(this.current)) this.current = null;
        if (this.anchor && !ids.has(this.anchor)) this.anchor = null;
        this.arrange();
    }

    get selectedItems(): T[] {
        return this.sorted.filter(item => this.selected.has(this.options.idOf(item)));
    }

    get size(): number {
        return this.items.length;
    }

    /** Selects one item and scrolls to it, without telling `onSelect`. Returns whether it is in the list. */
    show(id: string): boolean {
        const index = this.sorted.findIndex(item => this.options.idOf(item) === id);
        if (index >= 0) this.mark(index, {});
        return index >= 0;
    }

    /** Scrolls to an item, whether it is selected or not. */
    reveal(id: string): void {
        const index = this.indexOf(id);
        if (index >= 0) this.scrollTo(index);
        this.draw();
    }

    clearSelection(): void {
        this.selected.clear();
        this.draw();
    }

    setSort(sort: GridSort | null): void {
        this.sort = sort;
        this.drawHead();
        this.arrange();
        this.grid.scrollTop = 0;
        this.options.onSort(sort);
    }

    private arrange(): void {
        const { sort } = this;
        const compare = sort && this.options.columns.find(c => c.id === sort.column)?.compare;
        this.sorted = compare ? [...this.items].sort((a, b) => (sort.descending ? compare(b, a) : compare(a, b))) : this.items;
        this.entries = [];
        this.entryOfItem = [];
        let heading: string | undefined;
        for (const [index, item] of this.sorted.entries()) {
            const own = compare ? undefined : this.options.headingOf(item);
            if (own !== undefined && own !== heading) this.entries.push({ heading: heading = own });
            this.entryOfItem.push(this.entries.length);
            this.entries.push({ item, index });
        }
        this.grid.setAttribute('aria-rowcount', String(this.entries.length + 1));
        this.body.style.height = `${this.entries.length * ROW_HEIGHT}px`;
        this.draw();
    }

    private drawHead(): void {
        this.head.replaceChildren(...this.options.columns.map(column => {
            const sorted = this.sort?.column === column.id ? this.sort : undefined;
            const cell = el('div', {
                class: column.alignRight ? 'grid-cell right' : 'grid-cell', title: column.title,
                attributes: { role: 'columnheader', 'aria-sort': sorted && (sorted.descending ? 'descending' : 'ascending') },
            });
            if (!column.compare) cell.append(column.label);
            else {
                // The keyboard sorts with the button above the list, so that Tab does not stop at every column.
                cell.append(button(column.label, () => {
                    this.setSort(!sorted ? { column: column.id, descending: true } : sorted.descending ? { ...sorted, descending: false } : null);
                }, { class: 'grid-sort', attributes: { tabindex: '-1' } }));
                if (sorted) cell.append(icon(sorted.descending ? 'arrow-down' : 'arrow-up'));
            }
            return cell;
        }));
    }

    private draw(): void {
        const first = Math.max(0, Math.floor(this.grid.scrollTop / ROW_HEIGHT) - EXTRA_ROWS);
        const last = Math.min(this.entries.length, Math.ceil((this.grid.scrollTop + this.grid.clientHeight) / ROW_HEIGHT) + EXTRA_ROWS);
        const rows: HTMLElement[] = [];
        for (let i = first; i < last; i++) rows.push(this.drawEntry(this.entries[i], i));
        this.body.replaceChildren(...rows);
        if (this.current && rows.some(row => row.id === this.prefix + this.current)) {
            this.grid.setAttribute('aria-activedescendant', this.prefix + this.current);
        } else this.grid.removeAttribute('aria-activedescendant');
    }

    private drawEntry(entry: Entry<T>, position: number): HTMLElement {
        const attributes = { role: 'row', 'aria-rowindex': String(position + 2) };
        const style = `${position * ROW_HEIGHT}px`;
        if ('heading' in entry) {
            const row = el('div', { class: 'grid-row grid-heading', attributes },
                el('div', { class: 'grid-cell', attributes: { role: 'gridcell' } }, entry.heading));
            row.style.top = style;
            return row;
        }
        const { idOf, rowClass, rowTitle, describe, columns } = this.options;
        const id = idOf(entry.item);
        const isSelected = this.selected.has(id);
        const row = el('div', {
            class: ['grid-row', 'grid-item', rowClass(entry.item), isSelected && 'selected', id === this.current && 'current'].filter(Boolean).join(' '),
            title: rowTitle(entry.item),
            attributes: { ...attributes, id: this.prefix + id, 'aria-selected': String(isSelected), 'aria-label': describe(entry.item), 'data-index': String(entry.index) },
        }, ...columns.map(column => el('div', {
            class: `grid-cell cell-${column.id}${column.alignRight ? ' right' : ''}`, attributes: { role: 'gridcell' },
        }, column.render(entry.item))));
        row.style.top = style;
        return row;
    }

    private itemAt(target: EventTarget | null): T | undefined {
        const index = (target as HTMLElement).closest<HTMLElement>('.grid-item')?.dataset.index;
        return index === undefined ? undefined : this.sorted[Number(index)];
    }

    private indexOf(id: string | null): number {
        return id === null ? -1 : this.sorted.findIndex(item => this.options.idOf(item) === id);
    }

    /** Moves the current row and the selection, and scrolls the row into view. */
    private mark(index: number, { extend = false, toggle = false }): void {
        const id = this.options.idOf(this.sorted[index]);
        if (toggle) {
            if (!this.selected.delete(id)) this.selected.add(id);
        } else {
            this.selected.clear();
            const from = extend ? this.indexOf(this.anchor) : -1;
            const [low, high] = from < 0 ? [index, index] : [Math.min(from, index), Math.max(from, index)];
            for (let i = low; i <= high; i++) this.selected.add(this.options.idOf(this.sorted[i]));
        }
        if (!extend || this.anchor === null) this.anchor = id;
        this.current = id;
        this.scrollTo(index);
        this.draw();
    }

    private scrollTo(index: number): void {
        const top = this.entryOfItem[index] * ROW_HEIGHT;
        const visible = this.grid.clientHeight - this.head.offsetHeight;
        // The first row of a day brings the day's heading with it.
        const above = 'heading' in (this.entries[this.entryOfItem[index] - 1] ?? {}) ? ROW_HEIGHT : 0;
        if (top - above < this.grid.scrollTop) this.grid.scrollTop = top - above;
        else if (top + ROW_HEIGHT > this.grid.scrollTop + visible) this.grid.scrollTop = top + ROW_HEIGHT - visible;
    }

    private choose(index: number, how: { extend?: boolean; toggle?: boolean }, by: 'mouse' | 'keyboard'): void {
        this.mark(index, how);
        this.options.onSelect(this.sorted[index], by);
    }

    private onKey(event: KeyboardEvent): void {
        if (event.target !== this.grid || this.sorted.length === 0) return;
        const now = this.indexOf(this.current);
        const last = this.sorted.length - 1;
        const page = Math.max(1, Math.floor((this.grid.clientHeight - this.head.offsetHeight) / ROW_HEIGHT) - 1);
        const to = ({ ArrowDown: now + 1, ArrowUp: now - 1, PageDown: now + page, PageUp: now - page, Home: 0, End: last } as Record<string, number>)[event.key];
        if (to !== undefined) {
            this.choose(Math.max(0, Math.min(last, to)), { extend: event.shiftKey }, 'keyboard');
        } else if (event.key === 'a' && (event.ctrlKey || event.metaKey)) {
            for (const item of this.sorted) this.selected.add(this.options.idOf(item));
            if (now < 0) this.current = this.options.idOf(this.sorted[0]);
            this.draw();
            this.options.onSelect(this.sorted[Math.max(0, now)], 'keyboard');
        } else if (event.key === ' ' && now >= 0) {
            this.choose(now, { toggle: true }, 'keyboard');
        } else if (event.key === 'Enter' && now >= 0) {
            this.options.onOpen(this.sorted[now]);
        } else if ((event.key === 'ContextMenu' || (event.key === 'F10' && event.shiftKey)) && now >= 0) {
            const row = document.getElementById(this.prefix + this.current)?.getBoundingClientRect() ?? this.grid.getBoundingClientRect();
            this.options.onMenu(this.sorted[now], { x: row.left + 40, y: row.top + ROW_HEIGHT });
        } else return;
        event.preventDefault();
        event.stopPropagation();
    }
}
