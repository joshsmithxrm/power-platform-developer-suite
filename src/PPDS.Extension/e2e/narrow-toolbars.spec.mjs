import { expect, test } from '@playwright/test';

import { createVsCode } from '../tools/panel-browser-vscode.mjs';
import { EXTENSION, loadPanel, showInPage, showPanel } from '../tools/panel-browser.mjs';

/** The toolbars and headings at half the width of a screen: the real panels and pages, in a browser with no window. */

test.use({ channel: process.platform === 'win32' ? 'msedge' : 'chrome', viewport: { width: 640, height: 700 } });

const DAY = '2026-12-23T10:00:00Z';
const LISTS = {
    connectionReferencesList: { references: [{ logicalName: 'a_b', connectionStatus: 'Unbound', modifiedOn: DAY }], totalCount: 1, filtersApplied: [] },
    environmentVariablesList: { variables: [{ schemaName: 'a_b', type: 'String', modifiedOn: DAY }], totalCount: 1, filtersApplied: [] },
    importJobsList: { jobs: [{ id: '1', solutionName: 'S', status: 'Completed', progress: 100, createdOn: DAY }], totalCount: 1 },
    pluginTracesList: { traces: [{ id: '1', typeName: 'A.B, A', mode: 'Synchronous', operationType: 'Plugin', depth: 1, createdOn: DAY }], totalCount: 1 },
    webResourcesList: { resources: [{ id: '1', name: 'a.js', type: 3, typeName: 'JavaScript', isTextType: true, modifiedOn: DAY }], totalCount: 1 },
    solutionsList: { solutions: [] },
    pluginTracesGet: { trace: { id: '1', typeName: 'A.B, A', mode: 'Synchronous', operationType: 'Plugin', depth: 1, createdOn: DAY } },
    envConfigGet: {},
    authList: { activeProfile: 'p', profiles: [{ index: 1, name: 'p', isActive: true, environment: null }] },
};
const WITH_ROWS = ['ImportJobsPanel', 'PluginTracesPanel', 'ConnectionReferencesPanel', 'EnvironmentVariablesPanel', 'WebResourcesPanel'];

async function open(page, name) {
    const { api, state } = createVsCode(EXTENSION);
    const { Panel } = await loadPanel(name, api);
    const daemon = new Proxy({ onDidReconnect: () => ({ dispose() {} }), onDidChangeState: () => ({ dispose() {} }) }, { get: (target, method) => target[method] ?? (async () => LISTS[method] ?? Promise.reject(new Error('no daemon'))) });
    showPanel(name, Panel, daemon, 'https://a.crm.dynamics.com', 'Env A');
    await showInPage(page, state.panels.at(-1));
    await expect(page.locator('.toolbar').first()).toBeVisible();
}

for (const name of ['QueryPanel', 'SolutionsPanel', 'ImportJobsPanel', 'PluginTracesPanel', 'MetadataBrowserPanel',
    'ConnectionReferencesPanel', 'EnvironmentVariablesPanel', 'WebResourcesPanel', 'PluginsPanel']) {
    test(`${name}: nothing is squeezed, overlaps or is cut off`, async ({ page }) => {
        await open(page, name);

        if (WITH_ROWS.includes(name)) await expect(page.locator('.data-table-row, .grid-item')).toHaveCount(1);
        // Close to the width of VS Code's own font.
        await page.addStyleTag({ content: 'body, th { font-family: "Segoe UI", Arial, sans-serif !important; }' });
        expect(await page.locator('th').evaluateAll(heads => heads.filter(head => head.scrollWidth > head.clientWidth).map(head => head.textContent))).toEqual([]);
        const broken = await page.locator('.toolbar').first().evaluate(bar => [...bar.querySelectorAll('*')].filter(part => {
            const box = part.getBoundingClientRect();
            if (!box.width || !box.height) return false;
            const squeezed = getComputedStyle(part).overflowX === 'hidden' && part.scrollWidth > part.clientWidth + 1;
            const twoLines = part.localName === 'vscode-button' && box.height > 34;
            return squeezed || twoLines || box.right > innerWidth;
        }).map(part => part.id || part.className || part.textContent.trim()));
        expect(broken).toEqual([]);
        // The rest of the page makes room for a toolbar of several lines.
        expect(await page.evaluate(() => [document.documentElement.scrollHeight - innerHeight, document.documentElement.scrollWidth - innerWidth])).toEqual([0, 0]);
        await expect(page.locator('.status-bar')).toBeInViewport({ ratio: 1 });
    });
}

test('PluginTracesPanel: every tab of an open trace is in view', async ({ page }) => {
    await open(page, 'PluginTracesPanel');
    await page.locator('.grid-item').click();
    await expect(page.getByRole('button', { name: 'Close the details' })).toBeInViewport({ ratio: 1 });
    await expect(page.locator('.tab')).toHaveCount(3);
    for (const tab of await page.locator('.tab').all()) await expect(tab).toBeInViewport({ ratio: 1 });
});

test('ConnectionReferencesPanel: an analysis that fails says so in place of "Loading..."', async ({ page }) => {
    await open(page, 'ConnectionReferencesPanel');
    await expect(page.locator('.data-table-row')).toHaveCount(1);
    await page.locator('#analyze-btn').click();
    await expect(page.locator('#content')).toHaveText('Analysis failed: no daemon');
});
