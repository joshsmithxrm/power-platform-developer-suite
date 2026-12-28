import { afterEach, expect, it, vi } from 'vitest';

import { type FakeElement, runPanelScript } from './panelScriptHost.js';

vi.mock('../../../panels/webview/shared/data-table.js', () => ({ DataTable: class { setItems(): void {} } }));

afterEach(() => vi.unstubAllGlobals());

const texts = (element: FakeElement): string[] => [element.textContent, ...element.children.flatMap(texts)].filter(Boolean);

it('says that the global choices could not be read, and why, until they are read', async () => {
    const page = await runPanelScript(() => import('../../../panels/webview/metadata-browser-panel.js'));
    const list = page.element('entity-list');
    /** What the page adds to the list for a message. */
    const shownAfter = (message: object): string => {
        list.children.length = 0;
        page.send(message);
        return texts(list).join('\n');
    };

    const failed = shownAfter({ command: 'globalChoicesLoaded', choices: [], error: 'Dataverse did not answer in time.' });
    expect(failed).toContain('CHOICES (could not be read)');
    expect(failed).toContain('The global choices could not be read: Dataverse did not answer in time.');

    const read = shownAfter({ command: 'globalChoicesLoaded', choices: [] });
    expect(read).toContain('CHOICES (0)');
    expect(read).not.toContain('could not be read');
});
