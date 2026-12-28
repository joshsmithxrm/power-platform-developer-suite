import { beforeEach, describe, expect, it, vi, type Mock } from 'vitest';

const host = vi.hoisted((): { editor?: unknown; warning: Mock; replace: Mock; setLanguage: Mock } => ({ warning: vi.fn(), replace: vi.fn(), setLanguage: vi.fn() }));
vi.mock('vscode', () => ({
    NotebookCellKind: { Code: 2 },
    Range: class {},
    WorkspaceEdit: class { replace = host.replace; },
    languages: { setTextDocumentLanguage: host.setLanguage },
    window: { get activeNotebookEditor() { return host.editor; }, showWarningMessage: host.warning },
    workspace: { applyEdit: vi.fn().mockResolvedValue(true) },
}));

import { toggleCellLanguage } from '../../commands/notebookCommands.js';

describe('Notebook language button', () => {
    beforeEach(() => vi.clearAllMocks());

    it.each([
        ['', undefined],
        ['<link-entity name="contact" from="a" to="b" alias="c"><filter><condition attribute="x" operator="eq" value="1"/></filter></link-entity>',
            'The SQL leaves out the filter on the joined table c'],
    ])('says what the SQL leaves out (%s)', async (inner, warning) => {
        const document = { languageId: 'fetchxml', uri: 'cell', positionAt: vi.fn(), getText: () => `<fetch><entity name="account">${inner}</entity></fetch>` };
        host.editor = { notebook: { notebookType: 'ppdsnb', cellAt: () => ({ kind: 2, document }) }, selections: [{ start: 0 }] };

        await toggleCellLanguage();

        expect(host.replace).toHaveBeenCalledWith('cell', expect.anything(), expect.stringContaining('FROM account'));
        expect(host.setLanguage).toHaveBeenCalledWith(document, 'sql');
        if (warning) expect(host.warning).toHaveBeenCalledWith(expect.stringContaining(warning));
        else expect(host.warning).not.toHaveBeenCalled();
    });
});
