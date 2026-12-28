import { expect, test } from '@playwright/test';

import { createVsCode } from '../tools/panel-browser-vscode.mjs';
import { EXTENSION, loadPanel, showInPage, showPanel } from '../tools/panel-browser.mjs';

/**
 * What a page still holds after the user picks another environment. The real panel and the real page run in a browser
 * with no window, against a daemon that answers for environment A and then waits. Everything A returns says "Old".
 */

const A = 'https://a.crm.dynamics.com';
const C = 'https://c.crm.dynamics.com';
const DATE = '2026-01-02T03:04:05Z';

// Browsers that are already there: Edge on Windows, Chrome on the CI runners.
test.use({ channel: process.platform === 'win32' ? 'msedge' : 'chrome' });

const resource = { id: 'wr-1', name: 'Old.js', type: 3, typeName: 'Script', fileExtension: 'js', isManaged: false, isTextType: false };
const job = { id: 'job-1', solutionName: 'Old job', status: 'Completed', progress: 100, createdBy: null, createdOn: DATE };
const variable = { schemaName: 'old_variable', displayName: 'Old variable', type: 'String', defaultValue: null, currentValue: 'Old value',
    isManaged: false, isRequired: false, modifiedOn: DATE, hasOverride: true, isMissing: false, description: null, createdOn: DATE };
const trace = { id: 'trace-1', typeName: 'Old.Plugin', messageName: 'Update', primaryEntity: 'account', mode: 'Synchronous',
    operationType: 'Plugin', depth: 1, createdOn: DATE, durationMs: 5, hasException: false, correlationId: null };
const reference = { logicalName: 'old_reference', displayName: 'Old reference', connectorId: 'c', connectionId: 'old-connection',
    isManaged: false, modifiedOn: DATE, connectionStatus: 'Connected', connectorDisplayName: 'Old connector', isBound: true,
    description: null, createdOn: DATE, flows: [], connectionOwner: null, connectionIsShared: null };
const table = { logicalName: 'old_table', schemaName: 'old_Table', displayName: 'Old table', isCustomEntity: true, isManaged: false,
    ownershipType: 'UserOwned', description: null, attributes: [], oneToManyRelationships: [], manyToOneRelationships: [],
    manyToManyRelationships: [], keys: [], privileges: [], globalOptionSets: [] };
const solution = { id: 'solution-1', uniqueName: 'OldSolution', friendlyName: 'Old solution', version: '1.0', isManaged: false };

const ANSWERS = {
    authList: { activeProfile: 'p', profiles: [{ index: 1, name: 'p', isActive: true, environment: null }] },
    envList: { environments: [] },
    envConfigGet: {},
    solutionsList: { solutions: [solution], totalCount: 1 },
    webResourcesList: { resources: [resource], totalCount: 1 },
    webResourcesPublish: { publishedCount: 1 },
    importJobsList: { jobs: [job], totalCount: 1 },
    environmentVariablesList: { variables: [variable], totalCount: 1 },
    environmentVariablesGet: { variable },
    pluginTracesList: { traces: [trace], totalCount: 1 },
    pluginTracesGet: { trace },
    pluginTracesTraceLevel: { level: 'Exception', levelValue: 1 },
    pluginTracesDelete: { deletedCount: 1 },
    pluginTracesSetTraceLevel: { success: true },
    connectionReferencesList: { references: [reference], totalCount: 1 },
    connectionReferencesGet: { reference },
    connectionReferencesBind: { reference },
    metadataEntities: { entities: [table], intersectHiddenCount: 0 },
    metadataEntity: { entity: table },
    metadataGlobalOptionSets: { optionSets: [{ name: 'old_choice', displayName: 'Old choice', optionCount: 0 }] },
};

/** What a list that failed shows. */
const FAILURE = '.error-state, .banner.error';

/** Opens a panel on A and returns what a test needs to switch it to C, whose lists fail once `release` is called. */
async function open(page, name) {
    const { api, state } = createVsCode(EXTENSION);
    const { Panel } = await loadPanel(name, api);
    const calls = [];
    let release;
    let gate;
    let failing = true;
    const daemon = new Proxy({ onDidReconnect: () => ({ dispose() {} }), onDidChangeState: () => ({ dispose() {} }), state: 'ready' }, {
        get: (target, method) => target[method] ?? (async (...args) => {
            calls.push({ method, args });
            if (!(method in ANSWERS)) throw new Error(`The test's daemon has no answer for ${method}`);
            await gate;
            if (failing && args.includes(C)) throw new Error('No answer from C');
            return ANSWERS[method];
        }),
    });
    const problems = [];
    page.on('pageerror', e => problems.push(e.message));
    const host = showPanel(name, Panel, daemon, A, 'Env A');
    host.pickContext = async () => ({ profileName: 'p', url: C, displayName: 'Env C', type: null });
    await showInPage(page, state.panels.at(-1));

    return {
        host, state, calls,
        /** Picks C, and returns while the daemon still owes the answers about it. */
        async switchToC() {
            gate = new Promise(resolve => { release = resolve; });
            await page.locator('#env-picker-btn').click();
            await expect(page.locator('#env-picker-name')).toContainText('Env C');
            await expect(page.locator('#status-text')).toHaveText(/^Loading(\.\.\.|…)$/);
        },
        /** Lets the daemon answer: every list on C fails. */
        async failTheLoad() {
            release();
            await expect(page.locator(FAILURE)).toContainText('No answer from C');
        },
        /** The daemon has recovered: a refresh shows the rows of C, which look the same as those of A. */
        async loadsAgain() {
            failing = false;
            await page.locator('#refresh-btn').click();
            await expect(page.locator('.data-table-row, .solution-row, .entity-row, .grid-item')).toHaveCount(1);
            await expect(page.locator(FAILURE)).toHaveCount(0);
        },
        /** Nothing of A is on the page, not even hidden, and the page's script reported no error. */
        async holdsNothingOfA() {
            await page.waitForTimeout(400); // Longer than every search box waits after the last key.
            expect(await page.locator('body').textContent()).not.toMatch(/Old[ .S]|old_/);
            expect(problems).toEqual([]);
        },
    };
}

/** Runs the check while C is loading and again after its load failed. Then C loads. */
async function inBothStates(page, panel, check) {
    await panel.switchToC();
    await check();
    await panel.holdsNothingOfA();
    await panel.failTheLoad();
    await check();
    await panel.holdsNothingOfA();
    await page.locator('#search-input, #wr-search, #entity-search').fill('');
    await panel.loadsAgain();
}

const search = (page, box = '#search-input') => async () => {
    await page.locator(box).fill('');
    await page.locator(box).fill('ol');
};

test('Web Resources publishes nothing that was selected in the previous environment', async ({ page }) => {
    const panel = await open(page, 'WebResourcesPanel');
    const publish = page.locator('#publish-btn');
    const isDisabled = () => publish.evaluate(button => button.disabled);
    await page.locator('.data-table-row').click();
    expect(await isDisabled()).toBe(false);

    await inBothStates(page, panel, async () => {
        expect(await isDisabled()).toBe(true);
        await publish.evaluate(button => { button.disabled = false; button.click(); button.disabled = true; });
        await search(page, '#wr-search')();
    });
    expect(panel.calls.filter(call => call.method === 'webResourcesPublish')).toEqual([]);
});

test('Import Jobs does not bring the previous rows back', async ({ page }) => {
    const panel = await open(page, 'ImportJobsPanel');
    await expect(page.locator('.data-table-row')).toContainText('Old job');
    await inBothStates(page, panel, search(page));
});

test('Solutions does not bring the previous rows back', async ({ page }) => {
    const panel = await open(page, 'SolutionsPanel');
    await expect(page.locator('.solution-row')).toContainText('Old solution');
    await inBothStates(page, panel, async () => {
        await search(page)();
        await page.locator('#sort-select').selectOption('version');
        await page.locator('#sort-select').selectOption('name');
    });
});

test('Environment Variables closes the details and the edit form', async ({ page }) => {
    const panel = await open(page, 'EnvironmentVariablesPanel');
    await page.locator('.data-table-row').click();
    await expect(page.locator('#detail-pane')).toBeVisible();
    await page.locator('#detail-edit-btn').click();
    await expect(page.locator('#edit-dialog')).toBeVisible();
    await page.locator('#env-picker-btn').evaluate(button => { button.style.zIndex = '99999'; button.style.position = 'relative'; });

    await inBothStates(page, panel, async () => {
        await expect(page.locator('#detail-pane')).toBeHidden();
        await expect(page.locator('#edit-dialog')).toBeHidden();
        await search(page)();
    });
});

test('Environment Variables shows a failed save in the edit form and keeps the list', async ({ page }) => {
    const panel = await open(page, 'EnvironmentVariablesPanel');
    const answers = [{ success: false }, { success: true }];
    panel.host.daemon = new Proxy(panel.host.daemon, { get: (daemon, method) => method === 'environmentVariablesSet'
        ? async () => answers.shift() : daemon[method] });
    await page.locator('.data-table-row').click();
    await page.locator('#detail-edit-btn').click();
    await page.locator('#edit-dialog textarea').fill('New value');
    await page.locator('#edit-dialog-save').click();

    await expect(page.locator('.edit-validation-error')).toHaveText('Failed to save old_variable: it was not found. It may have been deleted.');
    await expect(page.locator('#edit-dialog textarea')).toHaveValue('New value');
    await expect(page.locator('.data-table-row')).toHaveCount(1);

    await page.locator('#edit-dialog-save').click();
    await expect(page.locator('#edit-dialog')).toBeHidden();
});

test('Environment Variables keeps Sync ready when there is nothing to sync', async ({ page }) => {
    const panel = await open(page, 'EnvironmentVariablesPanel');
    await page.locator('#sync-btn').click();
    await expect.poll(() => panel.state.dialogs.map(dialog => dialog.message)).toEqual(['Please select a solution before syncing deployment settings.']);
    await expect(page.locator('#sync-btn')).toBeEnabled();
    await expect(page.locator('#sync-btn')).toHaveText('Sync Settings');
});

for (const name of ['EnvironmentVariablesPanel', 'ConnectionReferencesPanel']) {
    test(`${name} keeps the rows of the new environment when a sync of the previous one fails`, async ({ page }) => {
        const panel = await open(page, name);
        await panel.host.handleMessage({ command: 'filterBySolution', solutionId: 'solution-1' });
        let answer;
        panel.state.answer = dialog => dialog.kind === 'save' ? new Promise(resolve => { answer = resolve; }) : undefined;
        const syncing = panel.host.handleMessage({ command: 'syncDeploymentSettings' });
        await panel.switchToC();
        await panel.failTheLoad();
        await panel.loadsAgain();

        answer('settings.json'); // The test's daemon has no answer for the sync itself, so it fails.
        await syncing;
        await expect(page.locator('#status-text')).toContainText('Sync of Env A failed: The test');
        await expect(page.locator('.data-table-row')).toHaveCount(1);
    });
}

test('Plugin Traces deletes and exports nothing of the previous environment, and drops its filter', async ({ page }) => {
    const panel = await open(page, 'PluginTracesPanel');
    await expect(page.locator('#trace-level')).toHaveText('Exception');
    await page.locator('.grid-item').click();
    await page.locator('#detail').getByRole('button', { name: 'Only this plugin' }).click();
    await expect(page.locator('[data-chip="plugin"]')).toHaveText('Plugin');
    await expect(page.locator('.grid-item')).toHaveCount(1);

    await inBothStates(page, panel, async () => {
        await expect(page.locator('#detail')).toBeHidden();
        await expect(page.locator('[data-chip="plugin"]')).toHaveCount(0);
        await page.locator('#more-btn').click();
        for (const name of [/^Delete selected/, /^Delete all that match/, /^Copy the loaded/, /^Export .* CSV/, /^Export .* JSON/]) {
            await expect(page.getByRole('menuitem', { name })).toHaveAttribute('aria-disabled', 'true');
        }
        await page.keyboard.press('Escape');
    });
    expect(panel.calls.filter(call => call.method === 'pluginTracesList' && call.args.includes(C)).map(call => call.args[0])).toEqual([undefined, undefined]);
    expect(panel.calls.filter(call => call.method === 'pluginTracesDelete')).toEqual([]);
});

test('Plugin Traces sets the trace level where the question said, and says so after a switch', async ({ page }) => {
    const panel = await open(page, 'PluginTracesPanel');
    await expect(page.locator('#trace-level')).toHaveText('Exception');
    let answer;
    panel.state.answer = dialog => dialog.items.includes('Set to All') ? new Promise(resolve => { answer = resolve; }) : undefined;
    const setting = panel.host.handleMessage({ command: 'setTraceLevel', level: 'All' });
    await panel.switchToC();
    answer('Set to All');
    await panel.failTheLoad();
    await setting;
    expect(panel.calls.filter(call => call.method === 'pluginTracesSetTraceLevel').map(call => call.args)).toEqual([['All', A, 'p', A]]);
    expect(panel.state.dialogs.map(dialog => dialog.detail ?? dialog.message)).toEqual([
        'Environment: Env A (no saved type)\nProfile: p', "Tracing is set to 'All' (environment: Env A)"]);
});

test('Metadata Browser drops the selected table', async ({ page }) => {
    const panel = await open(page, 'MetadataBrowserPanel');
    await page.locator('.entity-row').click();
    await expect(page.locator('#entity-breadcrumb')).toContainText('Old table');

    // The choices are optional: when they fail, the list is empty and only the tables' error shows.
    await inBothStates(page, panel, async () => {
        await expect(page.locator('#entity-breadcrumb')).toBeHidden();
        await expect(page.locator('.tab-button')).toHaveCount(0);
        await page.locator('#new-column-btn').evaluate(button => button.click());
        await search(page, '#entity-search')();
    });
    expect(panel.state.dialogs).toEqual([]);
});

test('Connection References says that no status could be read, and why (#2633)', async ({ page }) => {
    const panel = await open(page, 'ConnectionReferencesPanel');
    const notice = page.locator('#connection-status-error');
    await expect(page.locator('.data-table-row')).toHaveCount(1);
    await expect(notice).toBeHidden();
    const daemon = panel.host.daemon;
    const refused = method => async (...args) => ({ ...await daemon[method](...args), connectionStatusError: 'Status: <b>Forbidden</b>.' });
    panel.host.daemon = new Proxy(daemon, { get: (_, method) => ['connectionReferencesList', 'connectionReferencesGet'].includes(method)
        ? refused(method) : daemon[method] });

    await page.locator('#refresh-btn').click();
    await expect(notice).toHaveText('The status of the connections could not be read. Status: <b>Forbidden</b>.');
    await page.locator('.data-table-row').click();
    await expect(page.locator('.cr-detail-card')).toContainText('The status could not be read. Status: <b>Forbidden</b>.');

    panel.host.daemon = daemon;
    await page.locator('#refresh-btn').click();
    await expect(page.locator('.data-table-row')).toHaveCount(1);
    await expect(notice).toBeHidden();
});

test('Connection References names the environment of a bind that finishes after the switch', async ({ page }) => {
    const panel = await open(page, 'ConnectionReferencesPanel');
    await page.locator('.data-table-row').click();
    await expect(page.locator('.cr-bind-btn')).toBeVisible();
    let bound;
    panel.host.daemon = new Proxy(panel.host.daemon, { get: (daemon, method) => method === 'connectionReferencesBind'
        ? () => new Promise(resolve => { bound = () => resolve({ reference }); }) : daemon[method] });
    const binding = panel.host.handleMessage({ command: 'bindConnection', logicalName: 'old_reference', connectionId: 'x' });

    await inBothStates(page, panel, async () => {
        bound();
        await binding;
        await search(page)();
    });
    expect(panel.state.dialogs.map(dialog => dialog.message)).toEqual(['Connection bound to old_reference in Env A.']);
});

// The daemon leaves out what it does not know.
const { connectionIsShared: _unknown, ...unknownSharing } = reference;
for (const { title, answer, shown } of [
    { title: 'leaves Shared out when the daemon does not know', answer: unknownSharing, shown: 0 },
    { title: 'says that a connection is not shared', answer: { ...reference, connectionIsShared: false }, shown: 1 },
]) {
    test(`Connection References ${title}`, async ({ page }) => {
        const panel = await open(page, 'ConnectionReferencesPanel');
        const daemon = panel.host.daemon;
        panel.host.daemon = new Proxy(daemon, { get: (_, method) => method === 'connectionReferencesGet'
            ? async () => ({ reference: answer }) : daemon[method] });
        await page.locator('.data-table-row').click();
        await expect(page.locator('.cr-detail-item', { hasText: 'Managed:' })).toBeVisible();
        await expect(page.locator('.cr-detail-item', { hasText: 'Shared:' })).toHaveCount(shown);
    });
}
