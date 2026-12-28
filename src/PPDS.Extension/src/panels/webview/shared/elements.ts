/** Builds elements from text, never from markup, so that nothing a trace holds is read as HTML. */

type Child = Node | string | null | undefined | false;

interface ElementOptions {
    class?: string;
    title?: string;
    attributes?: Record<string, string | undefined>;
    onClick?: (event: MouseEvent) => void;
}

export function el<K extends keyof HTMLElementTagNameMap>(tag: K, options: ElementOptions = {}, ...children: Child[]): HTMLElementTagNameMap[K] {
    const element = document.createElement(tag);
    if (options.class) element.className = options.class;
    if (options.title) element.title = options.title;
    for (const [name, value] of Object.entries(options.attributes ?? {})) {
        if (value !== undefined) element.setAttribute(name, value);
    }
    if (options.onClick) element.addEventListener('click', options.onClick as EventListener);
    element.append(...children.filter((child): child is Node | string => !!child));
    return element;
}

/** An icon of VS Code's own set, which the package brings along. It says nothing that the text beside it does not. */
export function icon(name: string, className = ''): HTMLElement {
    return el('span', { class: `codicon codicon-${name} ${className}`.trim(), attributes: { 'aria-hidden': 'true' } });
}

type ButtonOptions = ElementOptions & { icon?: string; label?: string };

/** A plain button. `label` names one that shows only an icon. */
export function button(text: string, onClick: (event: MouseEvent) => void, options: ButtonOptions = {}): HTMLButtonElement {
    const { icon: name, label, ...rest } = options;
    return el('button', {
        class: 'button', ...rest, onClick, title: rest.title ?? label,
        attributes: { type: 'button', 'aria-label': label, ...rest.attributes },
    }, name && icon(name), text);
}

/** The element with this ID, which the page always has. */
export function byId<T extends HTMLElement = HTMLElement>(id: string): T {
    const element = document.getElementById(id);
    if (!element) throw new Error(`The page has no #${id}.`);
    return element as T;
}
