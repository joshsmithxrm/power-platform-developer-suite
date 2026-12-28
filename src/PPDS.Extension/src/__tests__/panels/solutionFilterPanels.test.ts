import { afterEach, describe, expect, it, vi } from 'vitest';
import type * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { ConnectionReferencesPanel } from '../../panels/ConnectionReferencesPanel.js';
import { EnvironmentVariablesPanel } from '../../panels/EnvironmentVariablesPanel.js';
import { showContextPicker } from '../../panels/environmentPicker.js';

/** #2295: what the two panels filter and sync by must be the solution their picker shows, in the environment it belongs to. */

const host = vi.hoisted(() => ({ panels: [] as any[] }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1 },
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/') },
    env: { clipboard: { writeText: vi.fn() }, openExternal: vi.fn() },
    window: {
        showInformationMessage: vi.fn(),
        createWebviewPanel: vi.fn(() => {
            const panel = {
                reveal: vi.fn(), dispose: vi.fn(), title: '', onDidDispose: vi.fn(() => ({ dispose: vi.fn() })),
                webview: {
                    asWebviewUri: (uri: string) => uri, cspSource: 'test:', postMessage: vi.fn(),
                    onDidReceiveMessage: vi.fn(() => ({ dispose: vi.fn() })),
                },
            };
            host.panels.push(panel);
            return panel;
        }),
    },
}));
vi.mock('../../panels/environmentPicker.js', () => ({ getEnvironmentPickerHtml: () => '', showContextPicker: vi.fn() }));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));

const ENV_A = 'https://a.crm.dynamics.com';
const ENV_B = 'https://b.crm.dynamics.com';
const CHOSEN = 'aaaaaaaa-1111-2222-3333-444444444444';
const DEFAULT_SOLUTION = 'fd140aaf-4df4-11dd-bd17-0019b9312238';
const flush = () => new Promise<void>(resolve => setTimeout(resolve, 0));

const panels: { dispose(): void }[] = [];
afterEach(() => {
    for (const panel of panels.splice(0)) panel.dispose();
    host.panels.length = 0;
    vi.resetAllMocks();
});

function open(kind: 'variables' | 'references', stored: Record<string, unknown> = {}) {
    const daemon = {
        onDidReconnect: vi.fn(() => ({ dispose: vi.fn() })),
        authList: vi.fn().mockResolvedValue({ profiles: [{ index: 1, name: 'main', isActive: true, environment: null }] }),
        envList: vi.fn().mockResolvedValue({ environments: [] }),
        envConfigGet: vi.fn().mockResolvedValue({}),
        solutionsList: vi.fn().mockResolvedValue({ solutions: [{ id: CHOSEN, uniqueName: 'chosen', friendlyName: 'Chosen' }] }),
        environmentVariablesList: vi.fn().mockResolvedValue({ variables: [], totalCount: 0 }),
        connectionReferencesList: vi.fn().mockResolvedValue({ references: [], totalCount: 0 }),
    };
    const context = {
        globalState: {
            get: (key: string, fallback: unknown) => stored[key] ?? fallback,
            update: (key: string, value: unknown) => { stored[key] = value; return Promise.resolve(); },
        },
    } as unknown as vscode.ExtensionContext;
    const uri = {} as vscode.Uri;
    const client = daemon as unknown as DaemonClient;
    const panel: any = kind === 'variables'
        ? EnvironmentVariablesPanel.show(uri, client, context, ENV_A, 'A')
        : ConnectionReferencesPanel.show(uri, client, ENV_A, 'A');
    panels.push(panel);
    const webview = host.panels[host.panels.length - 1].webview;
    const list = kind === 'variables' ? daemon.environmentVariablesList : daemon.connectionReferencesList;
    return {
        panel, daemon, stored,
        listedBy: () => list.mock.calls.map((call: any[]) => [call[0], call[1]]),
        shown: () => webview.postMessage.mock.calls.map((call: any[]) => call[0])
            .filter((m: any) => m.command === 'solutionListLoaded').map((m: any) => m.selectedSolutionId),
    };
}

async function switchToB(panel: any) {
    vi.mocked(showContextPicker).mockResolvedValue({ profileName: 'p', url: ENV_B, displayName: 'B', type: null });
    await panel.handleMessage({ command: 'requestEnvironmentList' });
    await flush();
}

describe('solution filter in the Connection References and Environment Variables panels', () => {
    it('opens Environment Variables on the solution chosen before in the same environment, and shows it', async () => {
        const first = open('variables');
        await first.panel.handleMessage({ command: 'ready' });
        await first.panel.handleMessage({ command: 'filterBySolution', solutionId: CHOSEN });

        const second = open('variables', first.stored);
        await second.panel.handleMessage({ command: 'ready' });
        await flush();

        expect(second.listedBy()).toEqual([[CHOSEN, ENV_A]]);
        expect(second.shown().at(-1)).toBe(CHOSEN);
    });

    it.each([
        ['another environment', { environmentUrl: ENV_B, solutionId: CHOSEN }],
        ['an earlier version, which did not say which environment', CHOSEN],
    ])('ignores a choice remembered from %s', async (_from, value) => {
        const { panel, listedBy } = open('variables', { 'ppds.environmentVariables.solutionFilter': value });
        await panel.handleMessage({ command: 'ready' });

        expect(listedBy()).toEqual([[undefined, ENV_A]]);
    });

    it.each([
        ['variables', undefined, null],
        ['references', DEFAULT_SOLUTION, DEFAULT_SOLUTION],
    ] as const)('after an environment change, %s lists by its default and offers the new environment\'s solutions', async (kind, filter, shownId) => {
        const { panel, daemon, listedBy, shown } = open(kind);
        await panel.handleMessage({ command: 'ready' });
        await panel.handleMessage({ command: 'filterBySolution', solutionId: CHOSEN });

        await switchToB(panel);

        expect(listedBy().at(-1)).toEqual([filter, ENV_B]);
        expect(daemon.solutionsList.mock.calls.at(-1)![2]).toBe(ENV_B);
        expect(shown().at(-1)).toBe(shownId);
    });
});
