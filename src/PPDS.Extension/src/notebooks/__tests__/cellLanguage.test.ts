import { afterEach, beforeEach, expect, it, vi } from 'vitest';

const host = vi.hoisted(() => ({ change: undefined as undefined | ((event: unknown) => void), setLanguage: vi.fn(), notebooks: [] as unknown[] }));
vi.mock('vscode', () => {
    const none = () => ({ dispose: vi.fn() });
    return {
        NotebookCellKind: { Markup: 1, Code: 2 },
        StatusBarAlignment: { Right: 2 },
        notebooks: { createNotebookController: () => ({ dispose: vi.fn() }) },
        languages: { setTextDocumentLanguage: host.setLanguage },
        window: { createStatusBarItem: () => ({ show: vi.fn(), hide: vi.fn(), dispose: vi.fn() }), onDidChangeActiveNotebookEditor: none },
        workspace: {
            get notebookDocuments() { return host.notebooks; },
            onDidOpenNotebookDocument: none, onDidChangeNotebookDocument: none, onDidCloseNotebookDocument: none,
            onDidChangeTextDocument: (fn: (event: unknown) => void) => { host.change = fn; return none(); },
        },
    };
});
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));

import { DataverseNotebookController } from '../DataverseNotebookController.js';

let controller: DataverseNotebookController;
beforeEach(() => {
    vi.useFakeTimers();
    host.setLanguage.mockClear();
    controller = new DataverseNotebookController({} as never);
});
afterEach(() => { controller.dispose(); vi.useRealTimers(); });

/** The text of a cell after an edit put `inserted` into it. */
function edit(kind: number, languageId: string, text: string, inserted: string): void {
    const document = { uri: { scheme: 'vscode-notebook-cell', toString: () => 'vscode-notebook-cell:/a/0' }, languageId, getText: () => text };
    host.notebooks = [{ notebookType: 'ppdsnb', getCells: () => [{ kind, document }] }];
    host.change!({ document, contentChanges: [{ text: inserted }] });
    vi.runAllTimers();
}

it('switches an SQL cell when a FetchXML query is pasted into it', () => {
    const fetchXml = '<fetch><entity name="account" /></fetch>';
    edit(2, 'sql', fetchXml, fetchXml);
    expect(host.setLanguage).toHaveBeenCalledWith(expect.anything(), 'fetchxml');
});

it('leaves a Markdown cell alone while a heading is typed', () => {
    edit(1, 'markdown', '# Steps', 's');
    expect(host.setLanguage).not.toHaveBeenCalled();
});

it('leaves a FetchXML cell alone when a record id is pasted into a condition', () => {
    const id = '6f1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d';
    edit(2, 'fetchxml', `<fetch><entity name="contact"><filter><condition attribute="parentcustomerid" operator="eq" value="${id}" /></filter></entity></fetch>`, id);
    expect(host.setLanguage).not.toHaveBeenCalled();
});

it('switches a FetchXML cell when an SQL query replaces its text', () => {
    const sql = 'SELECT name FROM account WHERE statecode = 0';
    edit(2, 'fetchxml', sql, sql);
    expect(host.setLanguage).toHaveBeenCalledWith(expect.anything(), 'sql');
});
