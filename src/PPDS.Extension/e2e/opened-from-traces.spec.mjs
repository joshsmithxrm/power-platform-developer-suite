import { expect, test } from '@playwright/test';

import { createVsCode } from '../tools/panel-browser-vscode.mjs';
import { EXTENSION, loadPanel, showInPage, showPanel } from '../tools/panel-browser.mjs';

/** Plugin Registration and the Metadata Browser when Plugin Traces opens them at a step or a table, in a browser with no window. */

const ENV = 'https://a.crm.dynamics.com';

test.use({ channel: process.platform === 'win32' ? 'msedge' : 'chrome' });

const step = (id, name, isEnabled) => ({ id, name, message: 'Update', entity: 'account', stage: 'PreOperation', mode: 'Synchronous', executionOrder: 1, isEnabled, images: [] });
const assembly = (name, ...steps) => ({ id: name, name, version: '1.0.0.0', types: [{ id: `${name}-type`, typeName: `${name}.Type`, steps }] });
const table = (logicalName, isCustomEntity) => ({ logicalName, schemaName: logicalName, displayName: logicalName, isCustomEntity, isManaged: false, ownershipType: 'UserOwned' });
const ANSWERS = {
    authList: () => ({ activeProfile: 'p', profiles: [{ index: 1, name: 'p', isActive: true, environment: null }] }),
    envConfigGet: () => ({}),
    pluginsList: () => ({ assemblies: [assembly('Contoso', step('on', 'Enabled step', true)), assembly('Microsoft.Thing', step('off', 'Disabled step', false))],
        packages: [], serviceEndpoints: [], customApis: [], dataSources: [] }),
    dataProvidersList: () => ({ providers: [] }),
    metadataEntities: () => ({ entities: [table('account', false), table('ppds_store', true)], intersectHiddenCount: 1 }),
    metadataGlobalOptionSets: () => ({ optionSets: [] }),
    metadataEntity: name => ({ entity: { ...table(name, false), attributes: [], oneToManyRelationships: [], manyToOneRelationships: [], manyToManyRelationships: [], keys: [], privileges: [], globalOptionSets: [] } }),
};

/** Opens the panel by itself, then as a panel of traces would open it at a record. */
async function open(page, name) {
    const { api, state } = createVsCode(EXTENSION);
    const { Panel } = await loadPanel(name, api);
    const calls = [];
    const daemon = new Proxy({ onDidReconnect: () => ({ dispose() {} }) }, {
        get: (target, method) => target[method] ?? (async (...args) => { calls.push([method, ...args]); return (ANSWERS[method] ?? (() => { throw new Error('no answer'); }))(...args); }),
    });
    const host = showPanel(name, Panel, daemon, ENV, 'Env A');
    await showInPage(page, state.panels.at(-1));
    await expect(page.locator('#status-text')).not.toHaveText(/Loading/);
    let isBack = false;
    let close;
    const traces = { reveal: () => { isBack = true; }, onDidDispose: run => { close = run; return { dispose() {} }; } };
    const on = { environmentUrl: ENV, environmentName: 'Env A', profileName: host.profileName };
    return { Panel, calls, isBack: () => isBack, close: () => close(), showStep: id => Panel.showStep(undefined, daemon, on, id, { label: 'Plugin Traces', panel: traces }),
        showTable: table => Panel.showTable(undefined, daemon, on, table, { label: 'Plugin Traces', panel: traces }) };
}

test('A step is selected although a search and both filters hide it, and the link leads back', async ({ page }) => {
    const panel = await open(page, 'PluginsPanel');
    await page.locator('#hide-disabled-check').check();
    await page.locator('#hide-microsoft-check').check();
    await page.locator('#search-input').fill('Enabled');

    panel.showStep('off');
    const selected = page.locator('.tree-pane .selected');
    await expect(selected).toContainText('Disabled step');
    await expect(selected).toBeInViewport();
    await expect(page.locator('#hide-disabled-check')).not.toBeChecked();
    await expect(page.locator('#action-error')).toBeHidden();

    await page.getByRole('button', { name: '← Back to Plugin Traces' }).click();
    await expect.poll(panel.isBack).toBe(true);
    panel.close();
    await expect(page.locator('#back-link')).toHaveCount(0);
});

test('A step that is gone is said, and the filters stay', async ({ page }) => {
    const panel = await open(page, 'PluginsPanel');
    await page.locator('#hide-disabled-check').check();
    panel.showStep('gone');
    await expect(page.locator('#action-error')).toContainText('The step of this trace is not in this list');
    await expect(page.locator('#hide-disabled-check')).toBeChecked();
});

test('A table is selected although a search and the filter hide it, also one that is not in the list', async ({ page }) => {
    const panel = await open(page, 'MetadataBrowserPanel');
    await page.locator('#entity-search').fill('store');
    await expect(page.locator('.entity-row')).toHaveCount(1);

    panel.showTable('account');
    await expect(page.locator('.entity-row.selected')).toHaveAttribute('data-name', 'account');
    await expect(page.locator('#entity-breadcrumb')).toContainText('account');
    await expect(page.locator('#back-link')).toBeVisible();

    panel.showTable('ppds_store_contact');
    await expect(page.locator('#entity-breadcrumb')).toContainText('ppds_store_contact');
});
