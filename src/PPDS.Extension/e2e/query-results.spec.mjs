import { expect, test } from '@playwright/test';

import { createVsCode } from '../tools/panel-browser-vscode.mjs';
import { EXTENSION, loadPanel, showInPage, showPanel } from '../tools/panel-browser.mjs';

/** The results grid of the Data Explorer, with the real page in a browser that has no window and an answer made up here. */

// Browsers that are already there: Edge on Windows, Chrome on the CI runners.
test.use({ channel: process.platform === 'win32' ? 'msedge' : 'chrome' });

const column = (logicalName, linkedEntityAlias = null) => ({ logicalName, alias: null, displayName: null, dataType: 'String', linkedEntityAlias });

test('A joined column is shown, sorted, filtered and copied as its own, not as the main one of that name', async ({ page }) => {
    const { api, state } = createVsCode(EXTENSION);
    const { Panel } = await loadPanel('QueryPanel', api);
    const daemon = new Proxy({ onDidReconnect: () => ({ dispose() {} }) }, { get: (target, method) => target[method] ?? (async () => ({ profiles: [], environments: [] })) });
    showPanel('QueryPanel', Panel, daemon, 'https://a.crm.dynamics.com', 'Env A');
    const webview = state.panels.at(-1);
    await showInPage(page, webview);

    await webview.deliver({ command: 'queryResult', data: {
        success: true, entityName: 'account', count: 2, totalCount: null, moreRecords: false, pagingCookie: null, pageNumber: 1,
        isAggregate: false, executedFetchXml: null, executionTimeMs: 1,
        columns: [column('name'), column('name', 'c'), column('jobtitle', 'c')],
        records: [
            { 'name': 'Contoso', 'c.name': 'Zoe', 'c.jobtitle': 'Buyer' },
            { 'name': 'Fabrikam', 'c.name': 'Anna', 'c.jobtitle': 'Seller' },
        ],
    } });

    const rows = page.locator('.results-table tbody tr');
    await expect(page.locator('.results-table th')).toHaveText(['name', 'c.name', 'c.jobtitle']);
    await expect(rows.nth(0).locator('td')).toHaveText(['Contoso', 'Zoe', 'Buyer']);

    await page.locator('.results-table th').nth(1).click();
    await expect(rows.nth(0).locator('td')).toHaveText(['Fabrikam', 'Anna', 'Seller']);

    await rows.nth(0).locator('td').nth(0).click();
    await rows.nth(1).locator('td').nth(2).click({ modifiers: ['Shift'] });
    await page.keyboard.press('Control+c');
    await expect.poll(() => state.clipboard).toBe('name\tc.name\tc.jobtitle\nFabrikam\tAnna\tSeller\nContoso\tZoe\tBuyer');

    await page.keyboard.press('/');
    await page.locator('#filter-input').fill('zoe');
    await expect(rows).toHaveCount(1);
});

test('After Clear, Export and Refresh do not run the cleared query again (#2074)', async ({ page }) => {
    const { api, state } = createVsCode(EXTENSION);
    const { Panel } = await loadPanel('QueryPanel', api);
    const calls = [];
    const queryResult = {
        success: true, entityName: 'account', count: 1, totalCount: null, moreRecords: false, pagingCookie: null, pageNumber: 1,
        isAggregate: false, executedFetchXml: null, executionTimeMs: 1, columns: [column('name')], records: [{ name: 'Contoso' }],
    };
    const target = {
        onDidReconnect: () => ({ dispose() {} }),
        authList: async () => ({ profiles: [{ index: 1, name: 'main', isActive: true, environment: { url: 'https://a.crm.dynamics.com', displayName: 'Env A' } }] }),
        querySql: async ({ sql }) => { calls.push(sql); return queryResult; },
        queryExport: async () => { calls.push('export'); return { content: 'name', rowCount: 1, format: 'csv' }; },
    };
    const daemon = new Proxy(target, { get: (known, method) => known[method] ?? (async () => ({ items: [], diagnostics: [] })) });
    const sql = 'SELECT name FROM account';
    showPanel('QueryPanel', Panel, daemon, 'https://a.crm.dynamics.com', 'Env A');
    const webview = state.panels.at(-1);
    await showInPage(page, webview);
    await expect(page.locator('#env-picker-name')).toContainText('Env A');

    await webview.deliver({ command: 'loadQuery', sql });
    await page.locator('#execute-btn').click();
    await expect(page.locator('.results-table tbody tr')).toHaveCount(1);
    expect(calls).toEqual([sql]);

    await page.locator('#clear-btn').click();
    await expect(page.locator('#empty-state, .empty-state')).toHaveText('Run a query to see results');
    await page.locator('#export-btn').click();
    await page.getByText('Results as CSV').click();
    await expect.poll(() => state.dialogs.map(dialog => dialog.message)).toEqual(['No results to export for Env A. Run a query first.']);
    await webview.deliver({ command: 'daemonReconnected' });
    await page.locator('#reconnect-refresh').click();
    await expect(page.locator('#reconnect-banner')).toBeHidden();
    await webview.deliver({ command: 'loadQuery', sql });
    await page.locator('#execute-btn').click();
    await expect(page.locator('.results-table tbody tr')).toHaveCount(1);
    expect(calls, 'Refresh and Export sent nothing').toEqual([sql, sql]);
});

test('Clear while Load More runs ends the wait and shows the empty grid (#2074)', async ({ page }) => {
    const { api, state } = createVsCode(EXTENSION);
    const { Panel } = await loadPanel('QueryPanel', api);
    const pageRequests = [];
    const target = {
        onDidReconnect: () => ({ dispose() {} }),
        authList: async () => ({ profiles: [{ index: 1, name: 'main', isActive: true, environment: { url: 'https://a.crm.dynamics.com', displayName: 'Env A' } }] }),
        queryFetch: params => params.page > 1
            ? new Promise((_, reject) => { pageRequests.push(reject); })
            : Promise.resolve({
                success: true, entityName: 'account', count: 1, totalCount: null, moreRecords: true, pagingCookie: 'cookie', pageNumber: 1,
                isAggregate: false, queryMode: 'dataverse', executedFetchXml: null, executionTimeMs: 1, columns: [column('name')], records: [{ name: 'Contoso' }],
            }),
    };
    const daemon = new Proxy(target, { get: (known, method) => known[method] ?? (async () => ({ items: [], diagnostics: [] })) });
    showPanel('QueryPanel', Panel, daemon, 'https://a.crm.dynamics.com', 'Env A');
    const webview = state.panels.at(-1);
    await showInPage(page, webview);
    await expect(page.locator('#env-picker-name')).toContainText('Env A');
    await webview.deliver({ command: 'loadQuery', sql: '<fetch><entity name="account"><attribute name="name"/><order attribute="name"/></entity></fetch>' });
    await page.locator('#execute-btn').click();
    await expect(page.locator('.results-table tbody tr')).toHaveCount(1);

    await page.locator('#load-more-btn').click();
    await expect.poll(() => pageRequests.length).toBe(1);
    await expect(page.locator('#execute-btn')).toBeHidden();
    await page.locator('#clear-btn').click();
    await expect(page.locator('#execute-btn')).toBeVisible();
    await expect(page.locator('.empty-state')).toHaveText('Run a query to see results');
    await expect(page.locator('#status-text')).toHaveText('Ready');

    // The daemon's answer to the cancelled request comes later and changes nothing.
    pageRequests[0](new Error('The request was cancelled.'));
    await expect(page.locator('.empty-state')).toHaveText('Run a query to see results');
});
