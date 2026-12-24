import { expect, test } from '@playwright/test';

import { createVsCode } from '../tools/panel-browser-vscode.mjs';
import { EXTENSION, loadPanel, showInPage, showPanel } from '../tools/panel-browser.mjs';

/** What Import Jobs says about how an import ended: the real panel and page, in a browser with no window. */

test.use({ channel: process.platform === 'win32' ? 'msedge' : 'chrome' });

const job = (id, status, progress) => ({ id, solutionName: id, status, progress, createdOn: '2026-01-02T03:04:05Z' });
const RESULTS = {
    good: { status: 'Succeeded' },
    bad: { status: 'Failed', reason: 'No "site map".' },
    odd: { status: 'Unknown', reason: 'The job has no readable result.' },
    running: { status: 'In Progress' },
};

test('An opened job shows the result of the import, and the others only how far they came', async ({ page }) => {
    const { api, state } = createVsCode(EXTENSION);
    const opened = [];
    api.workspace.openTextDocument = async ({ content }) => { opened.push(content); return {}; };
    api.window.showTextDocument = async () => undefined;
    const { Panel } = await loadPanel('ImportJobsPanel', api);
    let jobs = [job('good', 'Completed', 100), job('bad', 'Completed', 100), job('odd', 'Ended early', 84), job('running', 'In Progress', 10), job('other', 'Completed', 100)];
    const answers = {
        authList: () => ({ activeProfile: 'p', profiles: [{ index: 1, name: 'p', isActive: true, environment: null }] }),
        envConfigGet: () => ({}),
        importJobsList: () => ({ jobs, totalCount: jobs.length }),
        importJobsGet: id => ({ job: { ...job(id, '', 100), ...RESULTS[id], data: `<job id="${id}"/>` } }),
    };
    const daemon = new Proxy({ onDidReconnect: () => ({ dispose() {} }) }, { get: (target, method) => target[method] ?? (async (...args) => answers[method](...args)) });
    showPanel('ImportJobsPanel', Panel, daemon, 'https://a.crm.dynamics.com', 'Env A');
    await showInPage(page, state.panels.at(-1));

    const badge = id => page.locator(`.data-table-row[data-id="${id}"] .status-badge`);
    await expect(page.locator('#status-text')).toHaveText('5 import jobs \u2014 3 completed \u2014 1 ended early \u2014 1 in progress');
    await expect(badge('bad')).toHaveText('Completed');

    for (const [id, { status, reason }] of Object.entries(RESULTS)) {
        await page.locator(`.data-table-row[data-id="${id}"]`).click();
        await expect(badge(id)).toHaveText(status);
        if (reason) await expect(badge(id)).toHaveAttribute('title', reason);
    }
    await expect.poll(() => opened.length).toBe(4);
    await expect(badge('other')).toHaveText('Completed');
    await expect(page.locator('#status-text')).toHaveText(
        '5 import jobs \u2014 1 completed \u2014 1 succeeded \u2014 1 failed \u2014 1 unknown \u2014 1 in progress');

    // A result stays after a refresh. A job that was still running has none to keep.
    jobs = jobs.map(j => j.id === 'running' ? job('running', 'Completed', 100) : j);
    await page.locator('#refresh-btn').click();
    await expect(badge('running')).toHaveText('Completed');
    await expect(badge('bad')).toHaveText('Failed');
});
