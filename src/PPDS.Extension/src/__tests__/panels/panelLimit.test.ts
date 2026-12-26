import { afterEach, describe, expect, it, vi } from 'vitest';
import type * as vscode from 'vscode';

import type { DaemonClient } from '../../daemonClient.js';
import { ConnectionReferencesPanel } from '../../panels/ConnectionReferencesPanel.js';
import { EnvironmentVariablesPanel } from '../../panels/EnvironmentVariablesPanel.js';
import { ImportJobsPanel } from '../../panels/ImportJobsPanel.js';
import { MetadataBrowserPanel } from '../../panels/MetadataBrowserPanel.js';
import { PluginsPanel } from '../../panels/PluginsPanel.js';
import { PluginTracesPanel } from '../../panels/PluginTracesPanel.js';
import { QueryPanel } from '../../panels/QueryPanel.js';
import { SolutionsPanel } from '../../panels/SolutionsPanel.js';
import { WebResourcesPanel } from '../../panels/WebResourcesPanel.js';

// #2034: with the most panels of a kind open, opening another one must never show a panel of a
// different environment or profile, because its writes would go to the wrong place.

const host = vi.hoisted(() => ({ panels: [] as any[], warning: vi.fn() }));
vi.mock('vscode', () => ({
    ViewColumn: { One: 1 },
    ThemeIcon: class {},
    Uri: { joinPath: (...parts: unknown[]) => parts.join('/') },
    env: { clipboard: { writeText: vi.fn() }, openExternal: vi.fn() },
    window: {
        showInformationMessage: vi.fn(), showWarningMessage: host.warning, showErrorMessage: vi.fn(),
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
    workspace: { getConfiguration: () => ({ get: (_key: string, fallback: unknown) => fallback }) },
}));
vi.mock('../../panels/environmentPicker.js', () => ({ getEnvironmentPickerHtml: () => '', getEnvironmentButtonHtml: () => '', showContextPicker: vi.fn() }));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));
vi.mock('../../commands/queryHistoryCommand.js', () => ({ showQueryHistory: vi.fn() }));

const A = 'https://a.crm.dynamics.com';
const B = 'https://b.crm.dynamics.com';
const uri = 'test:' as unknown as vscode.Uri;
const daemon = { onDidReconnect: vi.fn(() => ({ dispose: vi.fn() })), onDidChangeState: vi.fn(() => ({ dispose: vi.fn() })) } as unknown as DaemonClient;
const context = { globalState: { get: (_key: string, fallback: unknown) => fallback, update: vi.fn() } } as unknown as vscode.ExtensionContext;

type Show = (url?: string, name?: string, profile?: string) => { dispose(): void } | undefined;
const KINDS: [label: string, limit: number, show: Show][] = [
    ['Solutions', 5, (...to) => SolutionsPanel.show(uri, daemon, ...to)],
    ['Import Jobs', 5, (...to) => ImportJobsPanel.show(uri, daemon, ...to)],
    ['Plugin Traces', 5, (...to) => PluginTracesPanel.show(uri, daemon, ...to)],
    ['Connection References', 5, (...to) => ConnectionReferencesPanel.show(uri, daemon, ...to)],
    ['Environment Variables', 5, (...to) => EnvironmentVariablesPanel.show(uri, daemon, context, ...to)],
    ['Web Resources', 5, (url, name, profile) => WebResourcesPanel.show(uri, daemon, context, url, name, undefined, profile)],
    ['Plugin Registration', 5, (...to) => PluginsPanel.show(uri, daemon, ...to)],
    ['Metadata Browser', 5, (...to) => MetadataBrowserPanel.show(uri, daemon, ...to)],
    ['Data Explorer', 10, (url, name, profile) => QueryPanel.show(uri, daemon, undefined, url, name, profile ? { profileName: profile } : undefined)],
];

const opened: ({ dispose(): void } | undefined)[] = [];
afterEach(() => {
    for (const panel of opened.splice(0)) panel?.dispose();
    host.panels.length = 0;
    vi.clearAllMocks();
});

const IDENTITY = 'a1'.repeat(32);
const OTHER = 'b2'.repeat(32);

const revealed = (): number[] => host.panels.flatMap((panel, i) => panel.reveal.mock.calls.length > 0 ? [i] : []);

describe.each(KINDS)('%s with the most panels open', (label, limit, show) => {
    /** Fills the limit: the last panel is on B, all others are on A. */
    function fill(): void {
        for (let i = 0; i < limit; i++) opened.push(i === limit - 1 ? show(B, 'Org B', 'main') : show(A, 'Org A', 'main'));
        for (const panel of host.panels) panel.reveal.mockClear();
        expect(host.warning).not.toHaveBeenCalled();
    }

    it('brings the panel of that environment and profile forward, not the oldest', () => {
        fill();
        expect(show(`${B}/`, 'Org B', 'main')).toBe(opened[limit - 1]);
        expect(revealed()).toEqual([limit - 1]);
        expect(host.panels).toHaveLength(limit);
        expect(host.warning).not.toHaveBeenCalled();
    });

    it.each([
        ['another environment', ['https://c.crm.dynamics.com', 'Org C', 'main'], ', and none is on Org C with profile "main"'],
        ['another profile', [B, 'Org B', 'other'], ', and none is on Org B with profile "other"'],
        ['the active profile, which is not known yet', [], ''],
    ] as [string, Parameters<Show>, string][])('says so for %s, and shows no other panel', (_case, to, requested) => {
        fill();
        expect(show(...to)).toBeUndefined();
        expect(revealed()).toEqual([]);
        expect(host.panels).toHaveLength(limit);
        expect(host.warning).toHaveBeenCalledExactlyOnceWith(
            `${limit} ${label} panels are open, which is the most at once${requested}. Close one of them, then try again.`);
    });
});

describe('Data Explorer with the most panels open, some from the tree and some from a notebook', () => {
    const fromTree = (name: string, identity: string) => ({ profileName: `${name}#${identity}` });
    const fromNotebook = (name: string, identity: string) => ({ profileName: name, profileIdentity: identity });
    const show = (url: string, profile: { profileName: string; profileIdentity?: string }) =>
        QueryPanel.show(uri, daemon, undefined, url, 'Org', profile);

    function fill(): void {
        opened.push(show(A, fromTree('main', IDENTITY)), show(B, fromNotebook('main', IDENTITY)));
        while (opened.length < 10) opened.push(show('https://c.crm.dynamics.com', fromTree('main', IDENTITY)));
        for (const panel of host.panels) panel.reveal.mockClear();
    }

    it.each([
        ['a notebook finds the panel from the tree', A, fromNotebook('main', IDENTITY), 0],
        ['the tree finds the panel from a notebook', B, fromTree('main', IDENTITY), 1],
        ['the tree finds the panel from a notebook after a rename', B, fromTree('renamed', IDENTITY), 1],
        ['a notebook finds the panel from the tree after a rename', A, fromNotebook('renamed', IDENTITY), 0],
    ])('%s', (_case, url, profile, index) => {
        fill();
        expect(show(url, profile)).toBe(opened[index]);
        expect(revealed()).toEqual([index]);
        expect(host.warning).not.toHaveBeenCalled();
    });

    it.each([
        ['the tree', fromTree('main', OTHER)],
        ['a notebook', fromNotebook('main', OTHER)],
    ])('another account under the same name, from %s, gets no panel, and the message shows only the name', (_from, profile) => {
        fill();
        expect(show(A, profile)).toBeUndefined();
        expect(revealed()).toEqual([]);
        expect(host.warning).toHaveBeenCalledExactlyOnceWith(
            '10 Data Explorer panels are open, which is the most at once, and none is on Org with profile "main". Close one of them, then try again.');
    });
});
