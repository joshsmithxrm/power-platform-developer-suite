import * as fs from 'fs';
import * as path from 'path';

import { describe, expect, it } from 'vitest';

// Command contributions in package.json against the commands the extension registers (#1730).

interface CommandContribution { command: string; title: string; category?: string }
interface MenuEntry { command: string; when?: string }
interface Manifest {
    contributes: {
        commands: CommandContribution[];
        menus: Record<string, MenuEntry[]>;
    };
}

const ROOT = path.resolve(__dirname, '../..');
const manifest = JSON.parse(fs.readFileSync(path.join(ROOT, 'package.json'), 'utf8')) as Manifest;
const declared = manifest.contributes.commands;
const hiddenFromPalette = new Set(
    (manifest.contributes.menus['commandPalette'] ?? []).filter(m => m.when === 'false').map(m => m.command));

/** Commands whose handler needs the tree or webview node they were invoked on. */
const ITEM_ONLY = [
    'ppds.selectProfile', 'ppds.deleteProfile', 'ppds.renameProfile', 'ppds.invalidateProfile',
    'ppds.moveProfileUp', 'ppds.moveProfileDown',
    'ppds.setDefaultEnvironment', 'ppds.testConnection', 'ppds.copyEnvironmentUrl', 'ppds.removeEnvironment',
    'ppds.openDataExplorerForEnv', 'ppds.openSolutionsForEnv', 'ppds.openImportJobsForEnv',
    'ppds.openPluginTracesForEnv', 'ppds.openMetadataBrowserForEnv', 'ppds.openConnectionReferencesForEnv',
    'ppds.openEnvironmentVariablesForEnv', 'ppds.openWebResourcesForEnv', 'ppds.openPluginsForEnv',
    'ppds.pluginTreeEnableStep', 'ppds.pluginTreeDisableStep', 'ppds.pluginTreeUnregister', 'ppds.pluginTreeDownload',
];

function sourceFiles(dir: string): string[] {
    return fs.readdirSync(dir, { withFileTypes: true }).flatMap(entry => {
        const full = path.join(dir, entry.name);
        if (entry.isDirectory()) return entry.name === '__tests__' ? [] : sourceFiles(full);
        return entry.name.endsWith('.ts') && !entry.name.endsWith('.test.ts') ? [full] : [];
    });
}

/** Command ids the extension registers: `registerCommand('ppds.x'` calls and the plugin tree command map. */
function registeredCommands(): Set<string> {
    const ids = new Set<string>();
    for (const file of sourceFiles(path.join(ROOT, 'src'))) {
        const text = fs.readFileSync(file, 'utf8');
        for (const match of text.matchAll(/registerCommand\(\s*'(ppds\.[\w.]+)'/g)) ids.add(match[1]);
        if (file.endsWith('pluginTreeCommands.ts')) {
            for (const match of text.matchAll(/'(ppds\.pluginTree\w+)':/g)) ids.add(match[1]);
        }
    }
    return ids;
}

describe('package.json command contributions', () => {
    it('no two commands shown in the Command Palette have the same category and title', () => {
        const visible = declared.filter(c => !hiddenFromPalette.has(c.command));
        const byLabel = new Map<string, string[]>();
        for (const c of visible) {
            const label = `${c.category ?? ''}: ${c.title}`;
            byLabel.set(label, [...(byLabel.get(label) ?? []), c.command]);
        }
        const duplicates = [...byLabel.entries()].filter(([, ids]) => ids.length > 1);
        expect(duplicates).toEqual([]);
    });

    it('hides every command that needs a tree or webview node from the Command Palette', () => {
        expect(ITEM_ONLY.filter(id => !hiddenFromPalette.has(id))).toEqual([]);
    });

    it('declares every command the extension registers, and registers every declared command', () => {
        const registered = registeredCommands();
        const declaredIds = new Set(declared.map(c => c.command));
        expect([...registered].filter(id => !declaredIds.has(id)).sort()).toEqual([]);
        expect([...declaredIds].filter(id => !registered.has(id)).sort()).toEqual([]);
    });

    it('every menu entry names a declared command', () => {
        const declaredIds = new Set(declared.map(c => c.command));
        const unknown = Object.values(manifest.contributes.menus).flat().filter(m => !declaredIds.has(m.command));
        expect(unknown).toEqual([]);
    });

    it('has no command that only duplicates New Notebook', () => {
        expect(declared.map(c => c.command)).not.toContain('ppds.openNotebooks');
        expect(registeredCommands()).not.toContain('ppds.openNotebooks');
    });

    it('offers Unregister and Download only on plugin tree nodes the handlers support', () => {
        const webview = manifest.contributes.menus['webview/context'];
        const when = (id: string) => webview.find(m => m.command === id)?.when ?? '';
        const typeRegex = (id: string) => new RegExp(/nodeType =~ \/(.+)\//.exec(when(id))![1]);
        for (const type of ['package', 'assembly', 'type', 'step', 'image', 'serviceEndpoint', 'customApi']) {
            expect(typeRegex('ppds.pluginTreeUnregister').test(type)).toBe(true);
        }
        for (const type of ['dataSource', 'dataProvider', 'messageGroup', 'entityGroup']) {
            expect(typeRegex('ppds.pluginTreeUnregister').test(type)).toBe(false);
        }
        expect(['assembly', 'package', 'step', 'messageGroup'].filter(t => typeRegex('ppds.pluginTreeDownload').test(t)))
            .toEqual(['assembly', 'package']);
    });
});
