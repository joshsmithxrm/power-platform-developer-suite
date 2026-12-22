/**
 * Type-safe wrapper around the VS Code webview API.
 */

interface VsCodeApi<TOutgoing> {
    postMessage(message: TOutgoing): void;
    getState(): unknown;
    setState(state: unknown): void;
}

declare function acquireVsCodeApi<T>(): VsCodeApi<T>;

/** Acquire the VS Code webview API with typed message sending. */
export function getVsCodeApi<TOutgoing extends { command: string }>(): VsCodeApi<TOutgoing> {
    return acquireVsCodeApi<TOutgoing>();
}

/**
 * Handle the extension's messages. VS Code delivers them from the webview's own origin, so a message from any
 * other origin comes from another page and is ignored. So are VS Code's internal messages, which have no `command`.
 */
export function onHostMessage<TIncoming extends { command: string }>(handler: (message: TIncoming) => void): void {
    window.addEventListener('message', (event: MessageEvent<TIncoming | undefined>) => {
        if (event.origin !== window.origin) return;
        const message = event.data;
        if (!message || typeof message !== 'object' || !('command' in message)) return;
        handler(message);
    });
}
