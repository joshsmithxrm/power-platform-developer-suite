import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';

import { afterEach, describe, expect, it, vi } from 'vitest';
import type * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { QueryPanel } from '../../panels/QueryPanel.js';

const host = vi.hoisted(() => ({ inputBox: vi.fn(), postMessage: vi.fn() }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1, Beside: 2 },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/') },
    window: {
        showInputBox: host.inputBox,
        createWebviewPanel: () => ({
            reveal: vi.fn(), dispose: vi.fn(), onDidDispose: () => ({ dispose: vi.fn() }), title: '',
            webview: { asWebviewUri: (uri: string) => uri, cspSource: 'test:', postMessage: host.postMessage, onDidReceiveMessage: () => ({ dispose: vi.fn() }) },
        }),
    },
}));
vi.mock('../../panels/environmentPicker.js', () => ({ getEnvironmentPickerHtml: () => '', showContextPicker: vi.fn() }));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));
vi.mock('../../commands/queryHistoryCommand.js', () => ({ showQueryHistory: vi.fn() }));

describe('Data Explorer Top N', () => {
    let panel: any;

    async function ask(current: number | null, entered: string | undefined): Promise<unknown[]> {
        const daemon = { onDidReconnect: () => ({ dispose: vi.fn() }), authList: vi.fn().mockResolvedValue({ profiles: [] }) };
        panel = QueryPanel.show('test:' as unknown as vscode.Uri, daemon as unknown as DaemonClient, undefined, 'https://a.example.test', 'A',
            { profileName: 'p', profileIdentity: 'id' });
        host.inputBox.mockResolvedValue(entered);
        host.postMessage.mockClear();
        await panel.handleMessage({ command: 'requestTopN', current });
        return host.postMessage.mock.calls.map(call => call[0] as unknown);
    }

    afterEach(() => { panel?.dispose(); host.inputBox.mockReset(); });

    it.each([
        [null, '25', [{ command: 'topNEntered', topN: 25 }]],
        [25, ' 10 ', [{ command: 'topNEntered', topN: 10 }]],
        [25, '', [{ command: 'topNEntered', topN: null }]],
        [25, undefined, []],
    ])('with %s in use, entering %j sends %j', async (current, entered, expected) => {
        expect(await ask(current, entered)).toEqual(expected);
        expect(host.inputBox).toHaveBeenCalledWith(expect.objectContaining({ value: current?.toString() ?? '' }));
    });

    it('accepts only a whole number of 1 or more, or nothing', async () => {
        await ask(null, undefined);
        const { validateInput } = host.inputBox.mock.calls[0][0] as { validateInput: (value: string) => string | undefined };

        for (const valid of ['', ' ', '1', ' 10 ', '5000']) expect(validateInput(valid), valid).toBeUndefined();
        for (const invalid of ['0', '-1', '1.5', '10abc', 'ten', '1 0', '9999999999']) expect(validateInput(invalid), invalid).toBeTypeOf('string');
    });
});

// VS Code runs webviews in a sandbox where these return at once without showing anything.
it('no webview script uses prompt, confirm or alert', () => {
    const root = join(__dirname, '../../panels/webview');
    const used = readdirSync(root, { recursive: true, encoding: 'utf8' })
        .filter(file => file.endsWith('.ts'))
        .filter(file => /(?<![\w.'])(?:window\.)?(?:prompt|confirm|alert)\(/.test(readFileSync(join(root, file), 'utf8').replace(/\/\/.*$/gm, '')));

    expect(used).toEqual([]);
});
