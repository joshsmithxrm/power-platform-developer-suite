import { expect, test } from '@playwright/test';

import { createVsCode } from '../tools/panel-browser-vscode.mjs';
import { EXTENSION, loadPanel, showInPage, showPanel } from '../tools/panel-browser.mjs';

/** The Plugin Traces screen: the real panel and page, in a browser with no window. */

const ENV = 'https://a.crm.dynamics.com';

// Browsers that are already there: Edge on Windows, Chrome on the CI runners.
test.use({ channel: process.platform === 'win32' ? 'msedge' : 'chrome' });

const trace = (id, className, more = {}) => ({ id, typeName: `Contoso.Plugins.${className}, Contoso, Version=1.0.0.0`, messageName: 'Update',
    primaryEntity: 'account', mode: 'Synchronous', operationType: 'Plugin', depth: 1, createdOn: '2026-01-02T03:04:05Z', durationMs: 5,
    hasException: false, correlationId: 'c', pluginStepId: 's', stepStage: 20, ...more });
const TRACES = [trace('a', 'First'), trace('b', 'Second')];
const node = t => ({ traceId: t.id, typeName: t.typeName, messageName: 'Update', primaryEntity: 'account', createdOn: t.createdOn, depth: 1,
    durationMs: 5, hasException: false, offsetPercent: 0, widthPercent: 50, hierarchyDepth: 0, children: [] });

async function open(page, given = {}) {
    const { api, state } = createVsCode(EXTENSION);
    const { Panel } = await loadPanel('PluginTracesPanel', api);
    const calls = [];
    const answers = {
        authList: () => ({ activeProfile: 'p', profiles: [{ index: 1, name: 'p', isActive: true, environment: null }] }),
        envConfigGet: () => ({}),
        pluginTracesList: () => ({ traces: TRACES, totalCount: 2, stepsRead: true }),
        pluginTracesGet: id => ({ trace: { ...(TRACES.find(t => t.id === id) ?? trace(id, id)), stepFound: true, stepOrder: 1, messageBlock: 'one\r\ntwo' } }),
        pluginTracesTimeline: () => ({ nodes: [...TRACES, trace('c', 'Third')].map(node) }),
        pluginTracesTraceLevel: () => ({ level: 'Exception', levelValue: 1 }),
        pluginTracesDelete: () => ({ deletedCount: 1 }),
        ...given,
    };
    const daemonState = {};
    const daemon = new Proxy({
        state: 'ready', onDidReconnect: () => ({ dispose() {} }), onDidChangeState: run => { daemonState.change = run; return { dispose() {} }; },
    }, { get: (target, method) => target[method] ?? (async (...args) => { calls.push({ method, args }); return answers[method](...args); }) });
    const problems = [];
    page.on('pageerror', e => problems.push(e.message));
    showPanel('PluginTracesPanel', Panel, daemon, ENV, 'Env A');
    state.answer = dialog => dialog.items.includes('Delete') ? 'Delete' : undefined;
    await showInPage(page, state.panels.at(-1));
    await expect(page.locator('#status-text')).not.toHaveText(/Loading/);
    return { state, answers, problems, daemonState, args: method => calls.filter(call => call.method === method).map(call => call.args) };
}

const row = (page, name) => page.locator('.grid-item', { hasText: name });
const status = page => page.locator('#status-text');
const more = page => page.locator('#load-more');
const openOperation = async page => {
    await row(page, 'First').click();
    await page.getByRole('tab', { name: 'Operation' }).click();
};
const deleteWithKey = async page => {
    await page.locator('#trace-list').focus();
    await page.keyboard.press('Delete');
};
const deleted = panel => panel.args('pluginTracesDelete').map(([which]) => which);

test('Delete acts on the trace that was chosen in the operation', async ({ page }) => {
    const panel = await open(page);
    await openOperation(page);
    await page.locator('.operation-row', { hasText: 'Second' }).click();
    await expect(page.locator('.grid-item.selected')).toContainText('Second');
    await expect(page.locator('#detail h2')).toHaveText('Second');

    await deleteWithKey(page);
    await expect.poll(() => deleted(panel)).toEqual([{ ids: ['b'] }]);
});

test('Delete does nothing when the trace of the operation is not in the list', async ({ page }) => {
    const panel = await open(page);
    await openOperation(page);
    await page.locator('.operation-row', { hasText: 'Third' }).click();
    await expect(page.locator('.grid-item.selected')).toHaveCount(0);

    await deleteWithKey(page);
    await page.waitForTimeout(200);
    expect(deleted(panel)).toEqual([]);
});

test('The question names the trace that it deletes', async ({ page }) => {
    const panel = await open(page);
    await row(page, 'Second').click();
    const time = await row(page, 'Second').locator('.cell-time').textContent();
    await deleteWithKey(page);
    await expect.poll(() => panel.state.dialogs.map(dialog => dialog.message)).toEqual([
        expect.stringMatching(/^Delete the trace of Contoso\.Plugins\.Second \(Update of account\) from .*\? This cannot be undone\.$/)]);
    expect(time).toMatch(/:05$/);
});

for (const [what, method, act, where] of [
    ['the trace level', 'pluginTracesTraceLevel', page => page.locator('#refresh-btn').click(), ['#trace-level', 'not known']],
    ['the details', 'pluginTracesGet', page => row(page, 'Second').click(), ['#detail', 'refused']],
    ['the operation', 'pluginTracesTimeline', page => openOperation(page), ['#tab-panel', 'refused']],
    ['a refresh', 'pluginTracesList', page => page.locator('#refresh-btn').click(), ['#banner', 'refused The list below is from']],
    ['a delete', 'pluginTracesDelete', page => deleteWithKey(page), ['#notice', 'refused']],
]) {
    test(`A failure of ${what} leaves the list and its selection on the page`, async ({ page }) => {
        const panel = await open(page);
        if (method !== 'pluginTracesTimeline') await row(page, 'First').click();
        const answer = panel.answers[method];
        panel.answers[method] = () => { throw new Error('refused'); };
        await act(page);
        await expect(page.locator(where[0])).toContainText(where[1]);
        await expect(page.locator('.grid-item')).toHaveCount(2);
        const highlighted = method === 'pluginTracesGet' ? 'Second' : 'First';
        await expect(page.locator('.grid-item.selected')).toContainText(highlighted);

        panel.answers[method] = answer;
        await deleteWithKey(page);
        await expect.poll(() => deleted(panel).at(-1)).toEqual({ ids: [highlighted === 'First' ? 'a' : 'b'] });
        await expect(page.locator('#notice')).toContainText('Deleted 1 trace.');
        await expect(page.locator('#banner')).toBeHidden(); // The list is read again after the delete.
        expect(panel.problems).toEqual([]);
    });
}

test('A delete that takes long is said until it ends, and the menu offers no other one meanwhile', async ({ page }) => {
    let end;
    await open(page, { pluginTracesDelete: () => new Promise(resolve => { end = () => resolve({ deletedCount: 1 }); }) });
    await row(page, 'First').click();
    await deleteWithKey(page);
    await expect(page.locator('#deleting')).toContainText(/^Deleting the trace of Contoso\.Plugins\.First .*…$/);
    await page.locator('#more-btn').click();
    for (const name of [/^Delete selected/, /^Delete older/, /^Delete all/]) {
        await expect(page.getByRole('menuitem', { name })).toContainText('A delete is running');
    }
    await page.keyboard.press('Escape');
    end();
    await expect(page.locator('#deleting')).toBeEmpty();
    await expect(page.locator('#notice')).toContainText('Deleted 1 trace.');
});

test('A trace of the operation far down a long list is scrolled to, and only the rows in view are drawn', async ({ page }) => {
    const many = Array.from({ length: 500 }, (_, i) => trace(`t${i}`, `Number${i}`));
    await open(page, { pluginTracesList: () => ({ traces: many, totalCount: 500 }), pluginTracesTimeline: () => ({ nodes: [node(many[400])] }) });
    expect(await page.locator('.grid-item').count()).toBeLessThan(80);
    await page.locator('.grid-item').first().click();
    await page.getByRole('tab', { name: 'Operation' }).click();
    await page.locator('.operation-row').click();
    await expect(page.locator('.grid-item.selected')).toContainText('Number400');
    await expect(page.locator('.grid-item.selected')).toBeInViewport({ ratio: 1 });
});

test('The number under the list says how many traces there are, and Load more adds to them', async ({ page }) => {
    const panel = await open(page);
    await expect(status(page)).toContainText('2 traces.');
    await expect(more(page)).toHaveCount(0);

    const all = Array.from({ length: 250 }, (_, i) => trace(`t${i}`, `Number${i}`));
    panel.answers.pluginTracesList = (_filter, top) => ({ traces: all.slice(0, top), totalCount: all.length });
    await page.locator('#refresh-btn').click();
    await expect(status(page)).toContainText('Newest 100 of 250 traces.');

    const list = page.locator('#trace-list');
    await list.evaluate(element => { element.scrollTop = 1500; });
    await more(page).click();
    await expect(status(page)).toContainText('Newest 200 of 250 traces.');
    expect(await list.evaluate(element => element.scrollTop)).toBe(1500);

    const answer = panel.answers.pluginTracesList;
    panel.answers.pluginTracesList = () => { throw new Error('refused'); };
    await more(page).click();
    await expect(page.locator('#banner')).toContainText('refused');
    await expect(status(page)).toContainText('Newest 200 of 250 traces.');
    panel.answers.pluginTracesList = answer;
    await more(page).click();
    await expect(status(page)).toContainText('250 traces.');
    await expect(more(page)).toHaveCount(0);
    await expect(page.locator('#banner')).toBeHidden();
});

test('The search box and the chips ask Dataverse, once for each change', async ({ page }) => {
    const panel = await open(page);
    const filters = () => panel.args('pluginTracesList').slice(1).map(([filter]) => filter);
    await page.locator('#search-input').pressSequentially('Fir', { delay: 20 });
    await expect.poll(filters).toEqual([{ typeNameContains: 'Fir' }]);
    await page.getByRole('button', { name: 'Exceptions' }).click();
    await expect.poll(() => filters().at(-1)).toEqual({ typeNameContains: 'Fir', hasException: true });
    await expect(page.getByRole('button', { name: 'Exceptions' })).toHaveAttribute('aria-pressed', 'true');

    // The name of one plugin replaces the text, which is about the plugin as well.
    await row(page, 'First').click({ button: 'right' });
    await page.getByRole('menuitem', { name: 'Only the plugin First' }).click();
    await expect.poll(() => filters().at(-1)).toEqual({ typeName: 'Contoso.Plugins.First', exactNames: true, hasException: true });
    await expect(page.locator('#search-input')).toHaveValue('');

    await page.getByRole('button', { name: 'Clear the filter' }).click();
    await expect.poll(() => filters().at(-1)).toEqual(undefined);
    await expect(page.locator('.chip.on')).toHaveCount(0);
    expect(filters()).toHaveLength(4);

    await page.getByRole('button', { name: 'Any time' }).click();
    await page.getByRole('menuitemradio', { name: 'Last hour' }).click();
    await expect.poll(() => Object.keys(filters().at(-1) ?? {})).toEqual(['startDate']);
});

test('The whole screen works with the keyboard', async ({ page }) => {
    const panel = await open(page);
    const focused = () => page.evaluate(() => document.activeElement.id);
    const stops = [];
    for (let i = 0; i < 12 && stops.at(-1) !== 'trace-list'; i++) {
        await page.keyboard.press('Tab');
        stops.push(await focused());
    }
    expect(stops.slice(0, 5)).toEqual(['env-picker-btn', 'refresh-btn', 'trace-level-btn', 'more-btn', 'search-input']);
    expect(stops.at(-1)).toBe('trace-list');

    await page.keyboard.press('ArrowDown');
    await page.keyboard.press('ArrowDown');
    await expect(page.locator('.grid-item.selected')).toContainText('Second');
    await expect(page.locator('#detail')).toBeHidden();
    await page.keyboard.press('Enter');
    await expect(page.locator('#detail h2')).toHaveText('Second');
    expect(await focused()).toBe('trace-list');
    await page.keyboard.press('ArrowUp');
    await expect(page.locator('#detail h2')).toHaveText('First');

    await page.getByRole('tab', { name: 'Trace log' }).focus();
    await page.keyboard.press('ArrowRight');
    await expect(page.getByRole('tab', { name: 'Operation' })).toBeFocused();
    await expect(page.locator('.operation-row')).toHaveCount(3);
    await page.keyboard.press('Escape');
    await expect(page.locator('#detail')).toBeHidden();
    expect(await focused()).toBe('trace-list');

    await page.keyboard.press('Control+a');
    await expect(page.locator('.grid-item.selected')).toHaveCount(2);
    await page.locator('#more-btn').focus();
    await page.keyboard.press('Enter');
    await page.keyboard.press('End');
    await expect(page.getByRole('menuitem', { name: /^Delete all that match/ })).toBeFocused();
    await expect(page.getByRole('menuitem', { name: 'Delete selected (2)…' })).not.toHaveAttribute('aria-disabled', 'true');
    await page.keyboard.press('Escape');
    expect(await focused()).toBe('more-btn');
    expect(panel.args('pluginTracesDelete')).toEqual([]);
    expect(panel.problems).toEqual([]);
});

test('Nothing from a trace is read as markup', async ({ page }) => {
    const bad = '<img src=x onerror="document.title=1"><b id="injected">';
    const evil = trace('a', 'First', { typeName: bad, messageName: bad, primaryEntity: bad, mode: bad, hasException: true });
    await open(page, {
        pluginTracesList: () => ({ traces: [evil], totalCount: 1 }),
        pluginTracesGet: () => ({ trace: { ...evil, exceptionDetails: `${bad}\r\nat ${bad}`, messageBlock: bad, stepName: bad, configuration: bad, createdByName: bad } }),
        pluginTracesTimeline: () => ({ nodes: [node(evil)] }),
    });
    await page.locator('.grid-item').click();
    for (const tab of await page.getByRole('tab').all()) {
        await tab.click();
        await expect(page.locator('#injected, #tab-panel img')).toHaveCount(0);
    }
    await page.locator('.grid-item').click({ button: 'right' });
    await expect(page.locator('#injected, img')).toHaveCount(0);
});

for (const [level, title] of [
    ['Off', 'No traces, because tracing is off in Env A'],
    ['Exception', 'No plugin has failed in Env A'],
    ['All', 'No plugin has written a trace in Env A'],
]) {
    test(`An empty list says why when tracing is '${level}'`, async ({ page }) => {
        await open(page, { pluginTracesList: () => ({ traces: [], totalCount: 0 }), pluginTracesTraceLevel: () => ({ level, levelValue: 0 }) });
        await expect(page.locator('#list-state')).toContainText(title);
    });
}

test('A background process that ended is said once, and stays said after its restart until the list is read again', async ({ page }) => {
    const panel = await open(page);
    panel.daemonState.change('error');
    await expect(page.locator('#banner')).toContainText('PPDS stopped working');
    panel.daemonState.change('ready');
    await expect(page.locator('#banner')).toContainText('was restarted at');
    await expect(page.locator('.grid-item')).toHaveCount(2);
    await page.getByRole('button', { name: 'Reload this screen' }).click();
    await expect(page.locator('#banner')).toBeHidden();
});
