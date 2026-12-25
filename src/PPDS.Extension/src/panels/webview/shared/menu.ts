import { el, icon } from './elements.js';

export type MenuItem = 'separator' | {
    label: string;
    icon?: string;
    /** Whether the choice is the current one. Undefined for an action. */
    checked?: boolean;
    /** Why the item can't be used. It stays in the menu and says so. */
    disabled?: string;
    run: () => void;
};

let close: (() => void) | undefined;
let openAnchor: HTMLElement | undefined;

/** Closes the open menu, if there is one. */
export function closeMenu(): void {
    close?.();
}

/**
 * Opens a menu below an element or at a point. Arrow keys, Home, End, Enter and Escape work, and the focus goes back
 * to where it was. A second click on the element closes the menu.
 */
export function openMenu(at: HTMLElement | { x: number; y: number }, label: string, items: readonly MenuItem[]): void {
    const anchor = at instanceof HTMLElement ? at : undefined;
    const isSecondClick = close && anchor && openAnchor === anchor;
    closeMenu();
    if (isSecondClick) return;
    const before = document.activeElement as HTMLElement | null;
    const listeners = new AbortController();
    const end = (restoreFocus: boolean): void => {
        if (close !== closeThis) return;
        close = undefined;
        openAnchor = undefined;
        listeners.abort();
        menu.remove();
        anchor?.setAttribute('aria-expanded', 'false');
        if (restoreFocus) before?.focus({ preventScroll: true });
    };
    const closeThis = (): void => end(true);

    const buttons: HTMLButtonElement[] = [];
    const menu = el('div', { class: 'menu', attributes: { role: 'menu', 'aria-label': label } });
    for (const item of items) {
        if (item === 'separator') {
            menu.append(el('div', { class: 'menu-separator', attributes: { role: 'separator' } }));
            continue;
        }
        const entry = el('button', {
            class: 'menu-item',
            title: item.disabled,
            attributes: {
                type: 'button', tabindex: '-1',
                role: item.checked === undefined ? 'menuitem' : 'menuitemradio',
                'aria-checked': item.checked?.toString(),
                'aria-disabled': item.disabled && 'true',
            },
            onClick: () => {
                if (item.disabled) return;
                end(true);
                item.run();
            },
        }, icon(item.checked ? 'check' : item.icon ?? 'blank'), el('span', {}, item.label),
        item.disabled && el('span', { class: 'menu-note' }, item.disabled));
        buttons.push(entry);
        menu.append(entry);
    }

    menu.addEventListener('keydown', event => {
        const now = buttons.indexOf(document.activeElement as HTMLButtonElement);
        const to = ({
            ArrowDown: (now + 1) % buttons.length, ArrowUp: (now - 1 + buttons.length) % buttons.length, Home: 0, End: buttons.length - 1,
        } as Record<string, number>)[event.key];
        if (to !== undefined) buttons[to].focus();
        else if (event.key === 'Escape' || event.key === 'Tab') end(true);
        else return;
        event.preventDefault();
        event.stopPropagation();
    }, { signal: listeners.signal });
    document.addEventListener('mousedown', event => {
        if (!menu.contains(event.target as Node) && !anchor?.contains(event.target as Node)) end(false);
    }, { capture: true, signal: listeners.signal });
    window.addEventListener('blur', () => end(false), { signal: listeners.signal });
    window.addEventListener('resize', () => end(false), { signal: listeners.signal });

    close = closeThis;
    openAnchor = anchor;
    document.body.append(menu);
    const box = anchor?.getBoundingClientRect();
    const { x, y } = box ? { x: box.left, y: box.bottom + 2 } : at as { x: number; y: number };
    const size = menu.getBoundingClientRect();
    menu.style.left = `${Math.max(4, Math.min(x, window.innerWidth - size.width - 4))}px`;
    menu.style.top = `${Math.max(4, Math.min(y, window.innerHeight - size.height - 4))}px`;
    anchor?.setAttribute('aria-expanded', 'true');
    (buttons[items.filter(i => i !== 'separator').findIndex(i => i.checked)] ?? buttons[0])?.focus();
}
