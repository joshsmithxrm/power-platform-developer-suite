import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';

import type { Frame, Locator, Page } from '@playwright/test';
import { buildSync } from 'esbuild';

import { writePeerControl } from './peer-host.js';
import { expect, test as base } from './fixtures.js';

/** Starts VS Code with the peer in peer-host.ts as its `ppds` daemon. */

export interface DaemonPeer {
    readonly root: string;
    readonly stateDir: string;
    readonly binDir: string;
}

const shellQuote = (value: string): string => `'${value.replace(/'/g, `'\\''`)}'`;

// eslint-disable-next-line @typescript-eslint/no-empty-object-type
export const test = base.extend<{}, { daemonPeer: DaemonPeer }>({
    daemonPeer: [async ({}, use) => {
        // DaemonClient prefers a bundled or debug-built ppds over PATH; either would bypass the peer.
        const extensionPath = path.resolve(__dirname, '..');
        const shadowing = ['ppds', 'ppds.exe'].flatMap(name => [
            path.join(extensionPath, 'bin', name),
            path.join(extensionPath, '..', 'PPDS.Cli', 'bin', 'Debug', 'net8.0', name),
        ]).filter(candidate => fs.existsSync(candidate));
        if (shadowing.length > 0) {
            throw new Error(`The extension would start a built ppds instead of the E2E peer. Delete it, then run the tests again: ${shadowing.join(', ')}`);
        }
        const root = fs.mkdtempSync(path.join(os.tmpdir(), 'ppds-e2e-peer-'));
        const stateDir = path.join(root, 'state');
        const binDir = path.join(root, 'bin');
        fs.mkdirSync(stateDir, { recursive: true });
        fs.mkdirSync(binDir, { recursive: true });
        const bundle = path.join(root, 'peer.cjs');
        buildSync({
            entryPoints: [path.join(__dirname, 'peer-host.ts')], outfile: bundle,
            bundle: true, platform: 'node', format: 'cjs', logLevel: 'silent',
        });
        // `ppds serve` resolves to this shim; it runs the peer with the test runner's Node.
        const start = 'require(process.argv[1]).runPeer(process.argv[2])';
        fs.writeFileSync(path.join(binDir, 'ppds'),
            `#!/bin/sh\nexec ${shellQuote(process.execPath)} -e ${shellQuote(start)} ${shellQuote(bundle)} ${shellQuote(stateDir)}\n`,
            { mode: 0o755 });
        writePeerControl(stateDir, {});
        try {
            await use({ root, stateDir, binDir });
        } finally {
            fs.rmSync(root, { recursive: true, force: true });
        }
    }, { scope: 'worker' }],

    vscodeLaunchOptions: [async ({ daemonPeer }, use) => {
        await use({
            // The peer is reached through the PATH fallback, which is off unless this setting is on.
            settings: { 'window.dialogStyle': 'custom', 'ppds.daemon.allowPathFallback': true },
            env: {
                PATH: `${daemonPeer.binDir}${path.delimiter}${process.env.PATH ?? ''}`,
                // Launched as if from the CLI so VS Code does not replace PATH with a login-shell PATH.
                VSCODE_CLI: '1',
            },
        });
    }, { scope: 'worker' }],
});

const quickRows = (page: Page): Locator => page.locator('.quick-input-widget .monaco-list-row');

export async function runCommand(page: Page, title: string): Promise<void> {
    await page.keyboard.press('Control+Shift+KeyP');
    const input = page.locator('.quick-input-widget input');
    await expect(input).toBeVisible();
    await input.fill(`>${title}`);
    const row = quickRows(page).filter({ hasText: title }).first();
    await expect(row).toBeVisible();
    await row.click();
}

export async function frameWith(page: Page, selector: string, timeout = 30_000): Promise<Frame | undefined> {
    const deadline = Date.now() + timeout;
    while (Date.now() < deadline) {
        for (const frame of page.frames()) {
            try {
                if (await frame.locator(selector).count() > 0) return frame;
            } catch {
                // A detached webview frame; keep looking.
            }
        }
        await page.waitForTimeout(250);
    }
    return undefined;
}
