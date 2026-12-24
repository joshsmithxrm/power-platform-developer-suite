import type * as vscode from 'vscode';

/**
 * The address with https in place of http, because the access token goes with every request. A loopback address and a
 * text that is no address come back unchanged. The daemon applies the same rule; the extension needs it to compare
 * addresses and to show the one that is used.
 */
export function secureEnvironmentUrl(value: string): string {
    let url: URL;
    try {
        url = new URL(value);
    } catch {
        return value;
    }
    if (url.protocol !== 'http:' || /^(localhost|127\.[\d.]+|\[::1\])$/.test(url.hostname)) return value;

    url.protocol = 'https:';
    return value.trimEnd().endsWith('/') ? url.toString() : url.toString().replace(/\/+$/, '');
}

/** {@link secureEnvironmentUrl} for an address that the user typed, with a message when it was changed. */
export function acceptEnvironmentUrl(value: string, window: Pick<typeof vscode.window, 'showInformationMessage'>): string {
    const secured = secureEnvironmentUrl(value);
    if (secured !== value) {
        void window.showInformationMessage(`PPDS uses ${secured} instead of the http address, because http is not encrypted.`);
    }
    return secured;
}
