import { IMPORT_JOB, readControl, writePeerControl } from './peer-host.js';
import { expect } from './fixtures.js';
import { frameWith, runCommand, test } from './peer-fixtures.js';
import { resetWorkbench } from './workbench-reset.js';

/**
 * Every panel in a real VS Code window, with the stand-in daemon. A panel shows its environment only after it
 * receives the extension's message, so a panel that wrongly refused VS Code's messages fails here.
 */

const PANELS = ['Data Explorer', 'Solutions', 'Import Jobs', 'Plugin Traces', 'Metadata Browser',
    'Connection References', 'Environment Variables', 'Web Resources', 'Plugin Registration'];

test.skip(process.platform === 'win32', 'The peer shim is a POSIX shell script; CI runs this suite on Linux.');

test.beforeEach(async ({ page, daemonPeer }) => {
    writePeerControl(daemonPeer.stateDir, {});
    await resetWorkbench(page, (observe, message) => expect.poll(observe, { message }).toBe(true));
});

for (const panel of PANELS) {
    test(`${panel} shows what the extension sends, and nothing another page sends`, async ({ page, daemonPeer }) => {
        await runCommand(page, `PPDS: Open ${panel}`);
        const frame = await frameWith(page, '#env-picker-name');
        if (!frame) throw new Error(`The ${panel} panel did not open.`);
        const environment = frame.locator('#env-picker-name');
        const name = readControl(daemonPeer.stateDir).environmentName;
        await expect(environment).toContainText(name);

        await frame.evaluate(() => {
            window.addEventListener('message', event => {
                if (event.data?.name === 'Another page') document.body.dataset.from = String(event.origin === window.origin);
            });
        });
        // The VS Code window itself is a page of another origin.
        await page.evaluate(() => {
            for (let i = 0; i < window.length; i += 1) {
                const wrapper = window[i];
                for (let j = 0; j < wrapper.length; j += 1) {
                    wrapper[j].postMessage({ command: 'updateEnvironment', name: 'Another page' }, '*');
                }
            }
        });
        await expect(frame.locator('body')).toHaveAttribute('data-from', 'false');
        await expect(environment).toContainText(name);
    });
}

test('the tooltip of a table cell is the text the cell shows', async ({ page }) => {
    await runCommand(page, 'PPDS: Open Import Jobs');
    const frame = await frameWith(page, 'td[data-row="0"]');
    if (!frame) throw new Error('The Import Jobs table did not load.');
    const cell = frame.locator('td[data-row="0"][data-col="0"]');
    await expect(cell).toHaveText(IMPORT_JOB.solutionName);
    await expect(cell).toHaveAttribute('title', IMPORT_JOB.solutionName);
});
