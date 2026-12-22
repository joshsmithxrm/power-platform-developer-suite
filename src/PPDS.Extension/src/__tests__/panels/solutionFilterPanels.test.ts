import { afterEach, expect, it, vi } from 'vitest';
import * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { EnvironmentVariablesPanel } from '../../panels/EnvironmentVariablesPanel.js';

/** #2295: the panel must list and sync by the solution its picker shows, and a new panel's picker shows none. */

vi.mock('vscode', () => ({
    ViewColumn: { One: 1 },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/') },
    env: { clipboard: { writeText: vi.fn() }, openExternal: vi.fn() },
    window: {
        showWarningMessage: vi.fn(),
        showSaveDialog: vi.fn(),
        createWebviewPanel: vi.fn(() => ({
            reveal: vi.fn(), dispose: vi.fn(), title: '', onDidDispose: vi.fn(() => ({ dispose: vi.fn() })),
            webview: {
                asWebviewUri: (uri: string) => uri, cspSource: 'test:', postMessage: vi.fn(),
                onDidReceiveMessage: vi.fn(() => ({ dispose: vi.fn() })),
            },
        })),
    },
    workspace: { workspaceFolders: undefined },
}));
vi.mock('../../panels/environmentPicker.js', () => ({ getEnvironmentPickerHtml: () => '', showEnvironmentPicker: vi.fn(), showContextPicker: vi.fn() }));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));

const ENV = 'https://a.crm.dynamics.com';
const CHOSEN = 'aaaaaaaa-1111-2222-3333-444444444444';

const panels: { dispose(): void }[] = [];
afterEach(() => { for (const panel of panels.splice(0)) panel.dispose(); });

function open(stored: Record<string, unknown>) {
    const daemon = {
        onDidReconnect: vi.fn(() => ({ dispose: vi.fn() })),
        authList: vi.fn().mockResolvedValue({ profiles: [] }),
        envList: vi.fn().mockResolvedValue({ environments: [] }),
        envConfigGet: vi.fn().mockResolvedValue({}),
        environmentVariablesList: vi.fn().mockResolvedValue({ variables: [], totalCount: 0 }),
    };
    const context = {
        globalState: {
            get: (key: string, fallback: unknown) => stored[key] ?? fallback,
            update: (key: string, value: unknown) => { stored[key] = value; return Promise.resolve(); },
        },
    } as unknown as vscode.ExtensionContext;
    const panel: any = EnvironmentVariablesPanel.show({} as vscode.Uri, daemon as unknown as DaemonClient, context, ENV, 'A');
    panels.push(panel);
    return { panel, listedBy: () => daemon.environmentVariablesList.mock.calls.map((call: any[]) => [call[0], call[1]]) };
}

it('a new Environment Variables panel ignores the solution remembered from the last one, and Sync asks for one', async () => {
    const stored: Record<string, unknown> = {};
    const first = open(stored);
    await first.panel.handleMessage({ command: 'filterBySolution', solutionId: CHOSEN });
    expect(first.listedBy()).toEqual([[CHOSEN, ENV]]);

    const second = open(stored);
    await second.panel.handleMessage({ command: 'ready' });
    await second.panel.handleMessage({ command: 'syncDeploymentSettings' });

    expect(second.listedBy()).toEqual([[undefined, ENV]]);
    expect(vscode.window.showWarningMessage).toHaveBeenCalledWith('Please select a solution before syncing deployment settings.');
    expect(vscode.window.showSaveDialog).not.toHaveBeenCalled();
});
