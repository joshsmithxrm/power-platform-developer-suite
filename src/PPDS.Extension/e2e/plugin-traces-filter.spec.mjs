import { expect, test } from '@playwright/test';

import { createVsCode } from '../tools/panel-browser-vscode.mjs';
import { EXTENSION, loadPanel, showInPage, showPanel } from '../tools/panel-browser.mjs';

/** The filter and the selection of Plugin Traces: the real panel and page, in a browser with no window. */

const ENV = 'https://a.crm.dynamics.com';

// Browsers that are already there: Edge on Windows, Chrome on the CI runners.
test.use({ channel: process.platform === 'win32' ? 'msedge' : 'chrome' });

const trace = (id, typeName) => ({ id, typeName, messageName: 'Update', primaryEntity: 'account', mode: 'Sync', operationType: 'Plugin',
    depth: 1, createdOn: '2026-01-02T03:04:05Z', durationMs: 5, hasException: false, correlationId: 'c' });
const TRACES = [trace('a', 'Trace.A'), trace('b', 'Trace.B')];
const node = t => ({ traceId: t.id, typeName: t.typeName, messageName: 'Update', depth: 1, durationMs: 5, hasException: false,
    offsetPercent: 0, widthPercent: 50, hierarchyDepth: 0, children: [] });

async function open(page) {
    const { api, state } = createVsCode(EXTENSION);
    const { Panel } = await loadPanel('PluginTracesPanel', api);
    const calls = [];
    const answers = {
        authList: () => ({ activeProfile: 'p', profiles: [{ index: 1, name: 'p', isActive: true, environment: null }] }),
        envConfigGet: () => ({}),
        pluginTracesList: () => ({ traces: TRACES, totalCount: 2 }),
        pluginTracesGet: id => ({ trace: TRACES.find(t => t.id === id) ?? trace(id, id) }),
        pluginTracesTimeline: () => ({ nodes: [...TRACES, trace('c', 'Trace.C')].map(node) }),
        pluginTracesTraceLevel: () => ({ level: 'Exception', levelValue: 1 }),
        pluginTracesDelete: () => ({ deletedCount: 1 }),
    };
    const daemon = new Proxy({ onDidReconnect: () => ({ dispose() {} }) }, {
        get: (target, method) => target[method] ?? (async (...args) => { calls.push({ method, args }); return answers[method](...args); }),
    });
    showPanel('PluginTracesPanel', Panel, daemon, ENV, 'Env A');
    state.answer = dialog => dialog.items.includes('Delete') ? 'Delete' : undefined;
    await showInPage(page, state.panels.at(-1));
    await expect(page.locator('.data-table-row')).toHaveCount(2);
    return { state, answers, args: method => calls.filter(call => call.method === method).map(call => call.args) };
}

const deleteSelected = page => page.locator('#delete-selected').evaluate(button => button.click());

test('Delete selected deletes the trace that was chosen in the timeline', async ({ page }) => {
    const panel = await open(page);
    await page.locator('.data-table-row[data-id="a"]').click();
    await page.locator('.detail-tab[data-tab="timeline"]').click();
    await page.locator('#tab-timeline').getByTitle('Trace.B').click();
    await expect(page.locator('.data-table-row.selected')).toHaveAttribute('data-id', 'b');

    await deleteSelected(page);
    await expect.poll(() => panel.args('pluginTracesDelete').map(([ids]) => ids)).toEqual([['b']]);
});

test('Delete selected deletes nothing when the trace of the timeline is not in the list', async ({ page }) => {
    const panel = await open(page);
    await page.locator('.data-table-row[data-id="a"]').click();
    await page.locator('.detail-tab[data-tab="timeline"]').click();
    await page.locator('#tab-timeline').getByTitle('Trace.C').click();
    await expect(page.locator('.data-table-row.selected')).toHaveCount(0);

    await deleteSelected(page);
    await page.waitForTimeout(200);
    expect(panel.args('pluginTracesDelete')).toEqual([]);
});

test('The question names the trace that it deletes', async ({ page }) => {
    const panel = await open(page);
    const [time] = await page.locator('.data-table-row[data-id="b"] td').nth(1).allTextContents();
    await page.locator('.data-table-row[data-id="b"]').click();
    await deleteSelected(page);
    await expect.poll(() => panel.state.dialogs.map(dialog => dialog.message)).toEqual([`Delete the trace of Trace.B (Update of account) from ${time}?`]);
});

for (const [what, method, act] of [
    ['the trace level', 'pluginTracesTraceLevel', page => page.locator('#refresh-btn').click()],
    ['the details', 'pluginTracesGet', page => page.locator('.data-table-row[data-id="b"]').click()],
    ['the timeline', 'pluginTracesTimeline', page => page.locator('.detail-tab[data-tab="timeline"]').click()],
    ['a delete', 'pluginTracesDelete', page => deleteSelected(page)],
]) {
    test(`A failure of ${what} leaves the list and its selection on the page`, async ({ page }) => {
        const panel = await open(page);
        await page.locator('.data-table-row[data-id="a"]').click();
        await expect(page.locator('#detail-pane')).toBeVisible();
        const answer = panel.answers[method];
        panel.answers[method] = () => { throw new Error('refused'); };
        await act(page);
        await expect(page.locator('#request-error')).toContainText('refused');
        await expect(page.locator('.data-table-row')).toHaveCount(2);
        const highlighted = await page.locator('.data-table-row.selected').getAttribute('data-id');
        expect(highlighted).toBe(method === 'pluginTracesGet' ? 'b' : 'a');
        if (method === 'pluginTracesGet') await expect(page.locator('#detail-pane')).toBeHidden(); // It showed the other trace.

        panel.answers[method] = answer;
        await deleteSelected(page);
        await expect.poll(() => panel.args('pluginTracesDelete').at(-1)?.[0]).toEqual([highlighted]);
        await expect(page.locator('#request-error')).toBeEmpty(); // The list is read again after the delete.
    });
}

test('A trace of the timeline far down a long list is scrolled to', async ({ page }) => {
    const panel = await open(page);
    const many = Array.from({ length: 500 }, (_, i) => trace(`t${i}`, `Trace.${i}`));
    panel.answers.pluginTracesList = () => ({ traces: many, totalCount: 500 });
    panel.answers.pluginTracesTimeline = () => ({ nodes: [node(many[400])] });
    await page.locator('#refresh-btn').click();
    await page.locator('.data-table-row[data-id="t0"]').click();
    await page.locator('.detail-tab[data-tab="timeline"]').click();
    await page.locator('#tab-timeline').getByTitle('Trace.400').click();
    await expect(page.locator('.data-table-row.selected')).toHaveAttribute('data-id', 't400');
    await expect(page.locator('.data-table-row.selected')).toBeInViewport();
});

test('The count is honest, and Load more adds older traces without losing the place', async ({ page }) => {
    const panel = await open(page);
    const status = page.locator('#status-text');
    const more = page.locator('#load-more-btn');
    await expect(status).toHaveText('2 traces');
    await expect(more).toBeHidden();

    const all = Array.from({ length: 1374 }, (_, i) => trace(`t${i}`, `Contoso.Plugins.Trace${i}, Contoso, Version=1.0.0.0`));
    panel.answers.pluginTracesList = (_filter, top) => ({ traces: all.slice(0, top), totalCount: all.length });
    await page.locator('#refresh-btn').click();
    await expect(status).toHaveText(/^Newest 100 of 1.?374 traces$/);
    const cells = page.locator('.data-table-row[data-id="t0"] td');
    await expect(cells.nth(1)).toHaveText(/:05/);
    await expect(cells.nth(4)).toHaveText('Trace0 Contoso.Plugins');

    const list = page.locator('.data-table-scroll');
    await list.evaluate(element => { element.scrollTop = 1500; });
    await more.click();
    await expect(status).toHaveText(/^Newest 600 of 1.?374 traces$/);
    expect(await list.evaluate(element => element.scrollTop)).toBe(1500);

    await page.locator('#search-input').fill('trace599');
    await expect(status).toHaveText(/^1 found in the newest 600 of 1.?374 traces$/);
    await page.locator('#search-input').fill('');

    const answer = panel.answers.pluginTracesList;
    panel.answers.pluginTracesList = () => { throw new Error('refused'); };
    await more.click();
    await expect(page.locator('#request-error')).toContainText('refused');
    await expect(status).toHaveText(/^Newest 600/);
    await expect(more).toBeEnabled();
    panel.answers.pluginTracesList = answer;
    await more.click();
    await more.click();
    await expect(status).toHaveText(/^1.?374 traces$/);
    await expect(more).toBeHidden();
});

test('A list that fails leaves nothing to delete, export or search', async ({ page }) => {
    const panel = await open(page);
    await page.locator('.data-table-row[data-id="a"]').click();
    panel.answers.pluginTracesList = () => { throw new Error('refused'); };
    await page.locator('#refresh-btn').click();
    await expect(page.locator('.error-state')).toHaveText('refused');

    await deleteSelected(page);
    await page.locator('#search-input').fill('trace');
    await page.waitForTimeout(400);
    await expect(page.locator('.data-table-row')).toHaveCount(0);
    expect(panel.args('pluginTracesDelete')).toEqual([]);

    // The selection comes back with its row, and Delete selected acts on it again.
    panel.answers.pluginTracesList = () => ({ traces: TRACES, totalCount: 2 });
    await page.locator('#refresh-btn').click();
    await expect(page.locator('.data-table-row.selected')).toHaveAttribute('data-id', 'a');
    await deleteSelected(page);
    await expect.poll(() => panel.args('pluginTracesDelete').map(([ids]) => ids)).toEqual([['a']]);
});

test('Every change of a condition applies by itself, once', async ({ page }) => {
    const panel = await open(page);
    const last = () => panel.args('pluginTracesList').at(-1)[0];
    await page.locator('#filter-panel-header').click();
    await page.locator('.filter-panel-tab[data-filter-tab="advanced"]').click();
    await page.locator('#add-condition-btn').click();
    const row = page.locator('.filter-condition-row');

    await row.locator('.condition-field').selectOption('Mode');
    await row.locator('.condition-value').selectOption('Sync');
    await expect.poll(last).toEqual({ mode: 'Sync' });
    await row.locator('.condition-operator').selectOption('Not Equals');
    await expect.poll(last).toEqual({ mode: 'Async' });

    await row.locator('.condition-field').selectOption('Created On');
    await expect.poll(last).toEqual({});
    await row.locator('.condition-operator').selectOption('Less Than');
    await row.locator('.condition-value').fill('2026-11-25T09:30');
    await expect.poll(last).toEqual({ endDate: new Date('2026-11-25T09:30').toISOString() });

    await row.locator('.condition-enabled').uncheck();
    await expect.poll(last).toEqual({});
    await row.locator('.condition-enabled').check();
    await expect.poll(async () => 'endDate' in last()).toBe(true);
    await row.locator('.remove-condition-btn').click();
    await expect.poll(last).toEqual({});

    const before = panel.args('pluginTracesList').length;
    await page.locator('#add-condition-btn').click();
    await row.locator('.condition-value').fill('Contoso');
    await row.locator('.condition-value').press('Enter');
    await page.waitForTimeout(600);
    expect(panel.args('pluginTracesList').slice(before).map(([filter]) => filter)).toEqual([{ typeName: 'Contoso' }]);
});
