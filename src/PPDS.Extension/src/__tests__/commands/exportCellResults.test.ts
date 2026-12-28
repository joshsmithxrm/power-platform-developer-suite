import { describe, expect, it, vi } from 'vitest';

import type { DataverseNotebookController } from '../../notebooks/DataverseNotebookController.js';
import { exportCellResults } from '../../commands/notebookCommands.js';

const host = vi.hoisted(() => ({ information: vi.fn(), writeFile: vi.fn() }));
vi.mock('vscode', () => ({
    NotebookCellKind: { Code: 2 },
    Uri: { file: (path: string) => ({ fsPath: path }) },
    window: {
        activeNotebookEditor: {
            notebook: { notebookType: 'ppdsnb', cellAt: () => ({ kind: 2, document: { uri: { toString: () => 'cell' } } }) },
            selections: [{ start: 0 }],
        },
        showInformationMessage: host.information,
        showWarningMessage: vi.fn(),
        showSaveDialog: () => Promise.resolve({ fsPath: 'rows.out' }),
    },
    workspace: { fs: { writeFile: host.writeFile } },
}));

describe('Exporting a notebook cell', () => {
    it.each([
        ['csv', true, 'Exported 1 rows to rows.out. The query has more rows than this cell returned.'],
        ['json', true, 'Exported 1 rows to rows.out. The query has more rows than this cell returned.'],
        ['csv', false, 'Exported 1 rows to rows.out'],
    ] as const)('as %s with more rows = %s says "%s"', async (format, moreRecords, message) => {
        host.information.mockClear();
        const controller = {
            getCellResults: () => ({ columns: [{ logicalName: 'name' }], records: [{ name: 'Contoso' }], moreRecords }),
            getCellExecutionContext: () => undefined,
        };

        await exportCellResults(controller as unknown as DataverseNotebookController, format);

        expect(host.writeFile).toHaveBeenCalled();
        expect(host.information).toHaveBeenCalledWith(message);
    });

    it.each([
        ['csv', '"name","c.name","c.jobtitle"\n"Contoso","Anna","Buyer"'],
        ['json', '[{"name":"Contoso","c.name":"Anna","c.jobtitle":"Buyer"}]'],
    ] as const)('as %s keeps a joined column apart from the main one of that name', async (format, expected) => {
        host.writeFile.mockClear();
        const controller = {
            getCellResults: () => ({
                columns: [{ logicalName: 'name' }, { logicalName: 'name', linkedEntityAlias: 'c' }, { logicalName: 'jobtitle', linkedEntityAlias: 'c' }],
                records: [{ 'name': 'Contoso', 'c.name': 'Anna', 'c.jobtitle': 'Buyer' }],
            }),
            getCellExecutionContext: () => undefined,
        };

        await exportCellResults(controller as unknown as DataverseNotebookController, format);

        const written = new TextDecoder().decode(host.writeFile.mock.calls[0][1] as Uint8Array);
        expect(format === 'json' ? JSON.stringify(JSON.parse(written)) : written).toBe(expected);
    });
});
