import { expect, test } from '@playwright/test';

import { createVsCode } from '../tools/panel-browser-vscode.mjs';
import { EXTENSION, loadPanel, showInPage, showPanel } from '../tools/panel-browser.mjs';

/** What the Metadata Browser tells about a table: the real panel and page, in a browser with no window. */

test.use({ channel: process.platform === 'win32' ? 'msedge' : 'chrome', viewport: { width: 1500, height: 900 } });

const TABLE = { logicalName: 'account', schemaName: 'Account', displayName: 'Account', isCustomEntity: false, isManaged: true, ownershipType: 'UserOwned', objectTypeCode: 1 };
const column = (logicalName, over) => ({ logicalName, displayName: logicalName, attributeType: 'String', isCustomAttribute: false, requiredLevel: 'None', ...over });
const DETAIL = {
    ...TABLE, primaryIdAttribute: 'accountid', primaryNameAttribute: 'name', entitySetName: 'accounts', pluralName: 'Accounts', isAuditEnabled: false, isValidForQueue: true,
    attributes: [column('name', { requiredLevel: 'ApplicationRequired' }), column('primarycontactid', { attributeType: 'Lookup', targets: ['contact'] })],
    oneToManyRelationships: [{ schemaName: 'account_orders', referencingEntity: 'order', referencingAttribute: 'accountid', cascadeDelete: 'RemoveLink',
        cascadeAssign: 'Cascade', cascadeShare: 'Active', cascadeUnshare: 'UserOwned', cascadeReparent: 'NoCascade' }],
    manyToOneRelationships: [], manyToManyRelationships: [], keys: [], privileges: [], globalOptionSets: [],
};

async function openAccount(page) {
    const { api, state } = createVsCode(EXTENSION);
    const { Panel } = await loadPanel('MetadataBrowserPanel', api);
    const answers = {
        authList: () => ({ activeProfile: 'p', profiles: [{ index: 1, name: 'p', isActive: true, environment: null }] }),
        envConfigGet: () => ({}),
        metadataEntities: () => ({ entities: [TABLE, { ...TABLE, logicalName: 'contact', schemaName: 'Contact', displayName: 'Contact' }] }),
        metadataGlobalOptionSets: () => ({ optionSets: [{ name: 'color', displayName: 'Color', optionCount: 1 }] }),
        metadataEntity: () => ({ entity: DETAIL }),
    };
    const daemon = new Proxy({ onDidReconnect: () => ({ dispose() {} }) }, { get: (target, method) => target[method] ?? (async (...args) => answers[method](...args)) });
    showPanel('MetadataBrowserPanel', Panel, daemon, 'https://a.crm.dynamics.com', 'Env A');
    await showInPage(page, state.panels.at(-1));

    await page.locator('.entity-row[data-name="account"]').click();
    return answers;
}

test('A table shows its facts, cascade rules, lookup targets and plain words', async ({ page }) => {
    await openAccount(page);
    await page.locator('#tab-bar').getByText('Attributes').click();
    const cells = id => page.locator(`.data-table-row[data-id="${id}"] td`);
    await expect(cells('primarycontactid')).toHaveText(['primarycontactid', 'primarycontactid', 'Lookup', 'contact', 'Optional', 'No', '\u2014', '\u2014']);
    await expect(cells('name').nth(4)).toHaveText('Business required');

    await page.locator('#tab-bar').getByText('1:N').click();
    await expect(cells('account_orders')).toHaveText(
        ['account_orders', 'order', 'accountid', 'RemoveLink', 'Cascade', 'Active', 'UserOwned', 'NoCascade', '\u2014']);

    const cut = await page.locator('.data-table th').evaluateAll(heads => heads.filter(head => head.scrollWidth > head.clientWidth).map(head => head.textContent));
    expect(cut).toEqual([]);

    await page.locator('#tab-bar').getByText('Config').click();
    const facts = Object.fromEntries(await page.locator('.config-grid-wrapper tr').evaluateAll(rows => rows.map(row => [...row.cells].map(cell => cell.textContent))));
    expect(facts).toMatchObject({
        'Schema Name': 'Account', 'Primary Id Column': 'accountid', 'Primary Name Column': 'name', 'Entity Set Name': 'accounts',
        'Ownership': 'UserOwned', 'Object Type Code': '1', 'Audit Enabled': 'No', 'Valid for Queue': 'Yes',
    });

    await page.locator('#entity-search').fill('contact');
    await expect(page.locator('#filter-count')).toHaveText('1 of 3 entities and choices');
    await expect(page.locator('#status-text')).toContainText('1 of 2 entities');
});

test('A search does not draw its table into the tab that was opened meanwhile', async ({ page }) => {
    await openAccount(page);
    await page.locator('#tab-bar').getByText('Attributes').click();
    // Both at once, so that the tab changes within the pause that the search waits for.
    await page.evaluate(() => {
        const search = document.querySelector('.tab-search-input');
        search.value = 'name';
        search.dispatchEvent(new Event('input'));
        [...document.querySelectorAll('#tab-bar *')].find(tab => tab.textContent === '1:N').click();
    });
    await page.waitForTimeout(400);
    await expect(page.locator('#tab-content table')).toHaveCount(1);
    await expect(page.locator('.data-table-row')).toHaveAttribute('data-id', 'account_orders');

    // The search is still there when its tab opens again.
    await page.locator('#tab-bar').getByText('Attributes').click();
    await expect(page.locator('.tab-search-input')).toHaveValue('name');
    await expect(page.locator('.data-table-row')).toHaveAttribute('data-id', 'name');
});

test('In a narrow panel the columns can be read, and the details of a column stay in view', async ({ page }) => {
    await page.setViewportSize({ width: 700, height: 700 });
    await openAccount(page);
    for (const tab of await page.locator('#tab-bar .tab-button').all()) await expect(tab).toBeInViewport({ ratio: 1 });
    for (const tab of ['Attributes', '1:N']) {
        await page.locator('#tab-bar').getByText(tab).click();
        const cut = await page.locator('.data-table th').evaluateAll(heads => heads.filter(head => head.scrollWidth > head.clientWidth).map(head => head.textContent));
        expect(cut, tab).toEqual([]);
    }
    await page.locator('#tab-bar').getByText('Attributes').click();
    await page.locator('.data-table-row').first().click();
    await page.locator('.attribute-table').evaluate(table => { for (let e = table; e; e = e.parentElement) e.scrollLeft = 9999; });
    const pane = await page.locator('.attr-properties-panel').boundingBox();
    expect(pane.x + pane.width).toBeLessThanOrEqual(700);
    expect(pane.x + pane.width).toBeGreaterThan(660);
});

test('Refresh loads the open table or choice again, and lets go of a table that is gone', async ({ page }) => {
    const answers = await openAccount(page);
    const refresh = page.locator('#refresh-btn');
    await page.locator('#tab-bar').getByText('Attributes').click();
    await expect(page.locator('.data-table-row')).toHaveCount(2);

    answers.metadataEntity = () => ({ entity: { ...DETAIL, attributes: [column('added'), ...DETAIL.attributes] } });
    await refresh.click();
    await expect(page.locator('.data-table-row')).toHaveCount(3); // Fresh, and in the same tab.

    // A refresh that fails, and one that works again.
    const list = answers.metadataEntities;
    answers.metadataEntities = () => { throw new Error('No connection'); };
    await refresh.click();
    await expect(page.locator('#tab-content')).toHaveText('No connection');
    answers.metadataEntities = list;
    await refresh.click();
    await expect(page.locator('.data-table-row')).toHaveCount(3);

    answers.metadataEntities = () => ({ entities: [{ ...TABLE, logicalName: 'contact' }] });
    await refresh.click();
    await expect(page.locator('#tab-content')).toHaveText('Select an entity to view details');
    await expect(page.locator('#tab-bar')).toBeEmpty();

    answers.metadataGlobalOptionSet = () => ({ optionSet: { name: 'color', displayName: 'Color', options: [{ value: 1, label: 'Red' }] } });
    await page.locator('.choice-row[data-name="color"], [data-name="color"]').first().click();
    await expect(page.locator('#tab-content')).toContainText('Red');
    answers.metadataGlobalOptionSet = () => ({ optionSet: { name: 'color', displayName: 'Color', options: [{ value: 1, label: 'Blue' }] } });
    await refresh.click();
    await expect(page.locator('#tab-content')).toContainText('Blue');
});
