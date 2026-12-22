import { afterEach, describe, expect, it, vi } from 'vitest';

import { onHostMessage } from '../../../panels/webview/shared/vscode-api.js';

describe('onHostMessage', () => {
    afterEach(() => vi.unstubAllGlobals());

    const origin = 'vscode-webview://panel';

    function receive(event: { origin: string; data: unknown }): unknown[] {
        let listener: ((event: unknown) => void) | undefined;
        vi.stubGlobal('window', { origin, addEventListener: (_: string, l: typeof listener) => { listener = l; } });
        const received: unknown[] = [];
        onHostMessage(message => received.push(message));
        listener!(event);
        return received;
    }

    it('passes on a command from the webview\'s own origin', () => {
        const data = { command: 'loading' };
        expect(receive({ origin, data })).toEqual([data]);
    });

    it.each(['https://example.test', 'vscode-webview://other', 'null', ''])('ignores a command from origin "%s"', from => {
        expect(receive({ origin: from, data: { command: 'loading' } })).toEqual([]);
    });

    it.each([undefined, null, 'text', { type: 'internal' }])('ignores %j, which has no command', data => {
        expect(receive({ origin, data })).toEqual([]);
    });
});
