import { readdirSync, readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { listFiles } from '@vscode/vsce';
import { expect, it } from 'vitest';

const { builds } = createRequire(import.meta.url)('../esbuild.js');
const root = fileURLToPath(new URL('..', import.meta.url));
const panels = readdirSync(path.join(root, 'src/panels'), { recursive: true }).filter(file => file.endsWith('.ts'))
    .map(file => ({ file, code: readFileSync(path.join(root, 'src/panels', file), 'utf8') }));

/** The files that a panel loads: `joinPath(this.extensionUri, 'dist', 'x.js')`. The release checks read the same calls. */
const loaded = [...new Set(panels.flatMap(({ code }) =>
    [...code.matchAll(/joinPath\(this\.extensionUri,((?:\s*'[^']+',?)+)\s*\)/g)]
        .map(([, segments]) => [...segments.matchAll(/'([^']+)'/g)].map(([, segment]) => segment).join('/'))))];

it('reads every file that a panel loads', () => {
    const calls = panels.flatMap(({ code }) => code.match(/joinPath\(\s*this\.extensionUri\b/g) ?? []);
    const read = panels.flatMap(({ code }) => code.match(/joinPath\(this\.extensionUri,(?:\s*'[^']+',?)+\s*\)/g) ?? []);
    expect(read.length).toBe(calls.length);
    // Another way to name a file would pass unseen here and in the release checks.
    expect(panels.filter(({ code }) => code.includes('asWebviewUri(') && !code.includes('joinPath(this.extensionUri')).map(({ file }) => file)).toEqual([]);
    expect(loaded).toContain('dist/plugin-traces-panel.js');
});

// 1.9.1 left the button library out, and VS Code says nothing: the panels opened without their buttons.
it('packs every file that a panel loads', { timeout: 60_000 }, async () => {
    const packed = await listFiles({ cwd: root });
    // dist/ is there only after a build. esbuild writes the styles that a script imports beside it.
    const built = builds.flatMap(({ outfile }) => [outfile, outfile.replace(/\.js$/, '.css')]);
    expect(loaded.filter(file => !packed.includes(file) && !built.includes(file))).toEqual([]);
});

it('packs nothing else of the libraries than the button library and the license texts', { timeout: 60_000 }, async () => {
    const packed = await listFiles({ cwd: root });
    expect(packed.filter(file => file.startsWith('node_modules/')).sort()).toEqual([
        'node_modules/@vscode/codicons/LICENSE',
        'node_modules/@vscode/codicons/LICENSE-CODE',
        'node_modules/@vscode/webview-ui-toolkit/LICENSE',
        'node_modules/@vscode/webview-ui-toolkit/NOTICES',
        'node_modules/@vscode/webview-ui-toolkit/dist/toolkit.min.js',
    ]);
});
