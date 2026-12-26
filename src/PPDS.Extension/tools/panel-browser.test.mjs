import { existsSync, readdirSync } from 'node:fs';
import path from 'node:path';

import { expect, it } from 'vitest';

import { createVsCode, FILES_ORIGIN } from './panel-browser-vscode.mjs';
import { dropOtherTargets, EXTENSION, loadPanel, openPanel, showPanel, waitUntilLoaded } from './panel-browser.mjs';

const panels = readdirSync(path.join(EXTENSION, 'src', 'panels'))
    .filter(f => f.endsWith('Panel.ts')).map(f => path.basename(f, '.ts'));

it('finds the panels', () => expect(panels).toContain('SolutionsPanel'));

it.each(panels)('opens %s without VS Code', async name => {
    const { api, state } = createVsCode(EXTENSION);
    const { Panel } = await loadPanel(name, api);
    const daemon = { onDidReconnect: () => ({ dispose() {} }), onDidChangeState: () => ({ dispose() {} }) };

    const host = showPanel(name, Panel, daemon, 'https://example.crm.dynamics.com', 'Example');

    expect(state.panels).toHaveLength(1);
    expect(host.environmentUrl).toBe('https://example.crm.dynamics.com');
    const { html } = state.panels[0].webview;
    expect(html).toContain('id="env-picker-name"');
    expect(html).toContain('id="status-text"');
    expect(html).toContain(`src="${FILES_ORIGIN}/dist/`);
    state.panels[0].dispose();
});

it('records each question and gives it the scripted answer', async () => {
    const { api, state } = createVsCode(EXTENSION);
    expect(await api.window.showWarningMessage('Delete?', { modal: true, detail: 'Gone.' }, 'Delete')).toBeUndefined();
    state.answer = dialog => dialog.items[0];
    expect(await api.window.showWarningMessage('Delete?', { modal: true }, 'Delete')).toBe('Delete');
    expect(state.dialogs).toEqual([
        { kind: 'warning', message: 'Delete?', detail: 'Gone.', modal: true, items: ['Delete'], answer: undefined },
        { kind: 'warning', message: 'Delete?', detail: undefined, modal: true, items: ['Delete'], answer: 'Delete' },
    ]);
});

it('keeps read-only mode and an isolated store, and drops what would choose another target', () => {
    const environment = { PATH: 'p', PPDS_SHAKEDOWN: '1', PPDS_CONFIG_DIR: 'isolated', PPDS_PROFILE: 'x',
        PPDS_ENVIRONMENT_URL: 'x', PPDS_CLIENT_ID: 'x', PPDS_CLIENT_SECRET: 'x', PPDS_TENANT_ID: 'x', PPDS_CLOUD: 'x',
        PPDS_SPN_SECRET: 'x', PPDS_TEST_CLIENT_SECRET: 'x' };
    dropOtherTargets(environment);
    expect(environment).toEqual({ PATH: 'p', PPDS_SHAKEDOWN: '1', PPDS_CONFIG_DIR: 'isolated' });
});

it('fails a panel that shows an error, reports one, or never finishes loading', async () => {
    const hiddenBanner = { text: '', visible: false }; // The Query panel's page always holds one.
    const wait = (stuck, inner) => ({ ...inner, waitFor: async () => { if (stuck) throw new Error('timeout'); } });
    const page = (statusLoading, shown = [], listLoading = false) => ({ locator: selector => selector.startsWith('.error-state')
        ? { allTextContents: async () => [hiddenBanner, ...shown.map(text => ({ text, visible: true }))]
            .filter(e => e.visible || !selector.endsWith(':visible')).map(e => e.text) }
        : { first: () => wait(selector.startsWith('.loading-state') && listLoading), filter: () => wait(statusLoading),
            textContent: async () => 'Loading...' } });
    const quiet = { dialogs: [{ kind: 'information', message: 'Done' }] };
    await waitUntilLoaded(page(false), quiet, []);
    await expect(waitUntilLoaded(page(true), quiet, [])).rejects.toThrow('still loading');
    await expect(waitUntilLoaded(page(false, [], true), quiet, [])).rejects.toThrow('still loading');
    await expect(waitUntilLoaded(page(false, ['Refused']), quiet, [])).rejects.toThrow('Refused');
    await expect(waitUntilLoaded(page(false), { dialogs: [{ kind: 'error', message: 'Failed' }] }, [])).rejects.toThrow('Failed');
    await expect(waitUntilLoaded(page(false), quiet, ['Script error'])).rejects.toThrow('Script error');
});

it('refuses an unknown panel and a missing target before starting anything', async () => {
    await expect(openPanel({ panel: 'NoSuchPanel', profile: 'p', environmentUrl: 'https://e' })).rejects.toThrow('There is no panel');
    await expect(openPanel({ panel: 'SolutionsPanel', profile: 'p' })).rejects.toThrow('Name the profile');
    expect(existsSync(path.join(EXTENSION, 'src', 'panels', 'NoSuchPanel.ts'))).toBe(false);
});
