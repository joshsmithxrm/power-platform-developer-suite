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
});
