import { expect, test } from '@playwright/test';

import { createVsCode } from '../tools/panel-browser-vscode.mjs';
import { EXTENSION, loadPanel, showInPage, showPanel } from '../tools/panel-browser.mjs';

/** Web Resources with a very large list (#2632): the real panel and page, in a browser with no window. */

const ENV = 'https://a.crm.dynamics.com';
const COUNT = 20_314;

// Browsers that are already there: Edge on Windows, Chrome on the CI runners.
test.use({ channel: process.platform === 'win32' ? 'msedge' : 'chrome' });

// Not in the order of their names, as from Dataverse.
const RESOURCES = Array.from({ length: COUNT }, (_, i) => {
    const n = (i * 7919) % COUNT;
    return {
        id: `id-${n}`, name: `sample_/scripts/area${n % 40}/file${n}.js`, displayName: `File ${n}`, type: 3, typeName: 'JScript',
        isManaged: n % 2 === 0, isTextType: true, createdBy: 'Sample', createdOn: '2026-01-02T03:04:05Z',
        modifiedBy: 'Sample', modifiedOn: '2026-01-02T03:04:05Z',
    };
});

async function open(page) {
    const { api, state } = createVsCode(EXTENSION);
    const { Panel } = await loadPanel('WebResourcesPanel', api);
    const answers = {
        authList: () => ({ activeProfile: 'p', profiles: [{ index: 1, name: 'p', isActive: true, environment: null }] }),
        envConfigGet: () => ({}),
        solutionsList: () => ({ solutions: [], totalCount: 0 }),
        webResourcesList: () => ({ resources: RESOURCES, totalCount: COUNT }),
    };
    const daemon = new Proxy({ onDidReconnect: () => ({ dispose() {} }) }, {
        get: (target, method) => target[method] ?? (async (...args) => answers[method](...args)),
    });
    await page.addInitScript(() => {
        window.longest = 0;
        window.blocked = 0;
        new PerformanceObserver(list => list.getEntries().forEach(entry => {
            window.longest = Math.max(window.longest, entry.duration);
            window.blocked += entry.duration;
        })).observe({ type: 'longtask', buffered: true });
    });
    showPanel('WebResourcesPanel', Panel, daemon, ENV, 'Env A');
    await showInPage(page, state.panels.at(-1));
    return state.panels.at(-1);
}

// It took more than 50 seconds, all of them without an answer to a click, when every page of 250 drew the list anew.
test('The page reacts while 20,000 web resources load', async ({ page }) => {
    await open(page);
    await expect(page.locator('.data-table-row').first()).toBeVisible();
    await page.locator('#wr-search').fill('file12345.js');
    await expect(page.locator('.data-table-row')).toHaveCount(1);
    await expect(page.locator('.data-table-row')).toHaveAttribute('data-id', 'id-12345');
    await expect(page.locator('#status-text')).toContainText(`1 of ${COUNT} web resources`);

    const { longest, blocked } = await page.evaluate(() => ({ longest: window.longest, blocked: window.blocked }));
    // Far above what it needs (0.1 and 0.2 seconds), so that a slow computer passes, and far below what it took.
    expect(longest).toBeLessThan(1_000);
    expect(blocked).toBeLessThan(5_000);
});

test('The list keeps its place while more web resources arrive, and says how many have', async ({ page }) => {
    const panel = await open(page);
    const status = page.locator('#status-text');
    await expect(status).toHaveText(/^20314 web resources — 20314 text/);
    const send = message => panel.deliver({ requestId: 1_000, totalCount: 1_000, ...message });
    await send({ command: 'webResourcesLoaded', resources: RESOURCES.slice(0, 500) });
    await expect(status).toContainText('Loading... 500 of 1,000');
    await page.locator('.data-table-scroll').evaluate(list => { list.scrollTop = 3_000; });

    await send({ command: 'webResourcesPage', resources: RESOURCES.slice(500, 750), loadedSoFar: 750 });
    await expect(status).toContainText('Loading... 750 of 1,000');
    expect(await page.locator('.data-table-scroll').evaluate(list => list.scrollTop)).toBe(3_000);

    await send({ command: 'webResourcesPage', resources: RESOURCES.slice(750, 1_000), loadedSoFar: 1_000 });
    await send({ command: 'webResourcesLoadComplete' });
    await expect(status).toHaveText(/^1000 web resources — 1000 text/);
    expect(await page.locator('.data-table-scroll').evaluate(list => list.scrollTop)).toBe(3_000);
    await expect(page.locator('.data-table-row').nth(30)).toBeInViewport();
});
