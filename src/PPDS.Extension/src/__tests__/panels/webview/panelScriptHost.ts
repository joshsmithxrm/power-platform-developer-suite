/**
 * Just enough of a page to run a panel's webview script in Node: elements by id that record their listeners,
 * the messages the script posts to the host, and a way to send it the host's messages.
 */
import { vi } from 'vitest';

export class FakeElement {
    value = '';
    innerHTML = '';
    textContent = '';
    title = '';
    className = '';
    disabled = false;
    checked = false;
    style: Record<string, string> = {};
    dataset: Record<string, string> = {};
    readonly children: FakeElement[] = [];
    private readonly classes = new Set<string>();
    private readonly listeners: { type: string; fn: (event: unknown) => void; capture: boolean }[] = [];
    readonly classList = {
        add: (name: string) => { this.classes.add(name); },
        remove: (name: string) => { this.classes.delete(name); },
        contains: (name: string) => this.classes.has(name),
        toggle: (name: string, on = !this.classes.has(name)) => { if (on) this.classes.add(name); else this.classes.delete(name); },
    };

    constructor(readonly tagName = 'div') {}

    addEventListener(type: string, fn: (event: unknown) => void, capture = false): void {
        this.listeners.push({ type, fn, capture });
    }

    fire(type: string, event: object = {}, capture?: boolean): void {
        this.listeners
            .filter(l => l.type === type && (capture === undefined || l.capture === capture))
            .forEach(l => l.fn({ preventDefault() {}, stopPropagation() {}, ...event }));
    }

    appendChild(child: FakeElement): FakeElement { this.children.push(child); return child; }
    insertAdjacentElement(): void {}
    setAttribute(): void {}
    removeAttribute(): void {}
    remove(): void {}

    /** Finds appended children by tag name only, for a list such as `input, select, textarea`. */
    querySelector(selector: string): FakeElement | null {
        const tags = selector.split(',').map(s => s.trim());
        return this.children.find(c => tags.includes(c.tagName)) ?? null;
    }

    querySelectorAll(_selector: string): FakeElement[] { return []; }
}

/** Imports the panel's script anew against an empty fake page. Call `vi.unstubAllGlobals()` afterwards. */
export async function runPanelScript(load: () => Promise<unknown>) {
    const elements = new Map<string, FakeElement>();
    const element = (id: string): FakeElement => {
        let found = elements.get(id);
        if (!found) elements.set(id, found = new FakeElement());
        return found;
    };
    const posted: { command: string; [key: string]: unknown }[] = [];
    let onMessage: (event: unknown) => void = () => {};
    vi.stubGlobal('window', {
        origin: 'test',
        addEventListener: (_type: string, fn: (event: unknown) => void) => { onMessage = fn; },
    });
    vi.stubGlobal('document', {
        getElementById: element,
        createElement: (tag: string) => new FakeElement(tag),
        querySelector: () => null,
        addEventListener: () => {},
    });
    vi.stubGlobal('CSS', { escape: (value: string) => value });
    vi.stubGlobal('acquireVsCodeApi', () => ({
        postMessage: (message: { command: string }) => posted.push(message),
        getState: () => undefined,
        setState: () => {},
    }));
    vi.resetModules();
    await load();
    return {
        element,
        posted,
        send: (message: object) => onMessage({ origin: 'test', data: message }),
    };
}
