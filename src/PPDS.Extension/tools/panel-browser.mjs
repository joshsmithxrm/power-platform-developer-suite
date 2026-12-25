/**
 * Opens a real PPDS panel in a browser with no window: the real page, the real panel code and the real daemon,
 * without VS Code. See docs/runbooks/verification.md#extension.
 */
import { execFile } from 'node:child_process';
import { cpSync, existsSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs';
import { rm } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { parseArgs, promisify } from 'node:util';
import { compileFunction } from 'node:vm';

import { build } from 'esbuild';

import { createVsCode, FILES_ORIGIN } from './panel-browser-vscode.mjs';

export const EXTENSION = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const CLI_BUILD = path.join(EXTENSION, '..', 'PPDS.Cli', 'bin', 'Debug', 'net10.0');
const PPDS = process.platform === 'win32' ? 'ppds.exe' : 'ppds';
const PAGE = 'https://panel.test/';
const BLOCK_SIGN_IN = 'PPDS.BlockInteractiveSignIn';

/**
 * Variables that would choose a profile, environment or credential other than the ones the check names.
 * The rest stay: PPDS_SHAKEDOWN keeps the daemon read-only, and PPDS_CONFIG_DIR keeps it on an isolated store.
 */
const OTHER_TARGETS = ['PPDS_PROFILE', 'PPDS_ENVIRONMENT_URL', 'PPDS_CLIENT_ID', 'PPDS_CLIENT_SECRET', 'PPDS_TENANT_ID',
    'PPDS_CLOUD', 'PPDS_SPN_SECRET', 'PPDS_TEST_CLIENT_SECRET'];

export function dropOtherTargets(environment) {
    for (const name of OTHER_TARGETS) delete environment[name];
}

/**
 * Waits until the panel has finished its first load, and throws when it shows an error, reported one, or is still loading.
 *
 * @param {import('@playwright/test').Page} page
 * @param {{dialogs: {kind: string, message: string}[]}} vscode
 * @param {string[]} errors
 */
export async function waitUntilLoaded(page, vscode, errors, timeout = 120_000) {
    const status = page.locator('#status-text');
    try {
        await status.filter({ hasNotText: /loading/i }).waitFor({ timeout });
        // The Metadata Browser's status changes when its choices arrive, while its tables are still loading.
        await page.locator('.loading-state:visible').first().waitFor({ state: 'hidden', timeout });
    } catch {
        throw new Error(`The panel is still loading after ${timeout / 1000} seconds: ${await status.textContent()}`);
    }
    const problems = [...await page.locator('.error-state:visible, [role="alert"]:visible').allTextContents(),
        ...vscode.dialogs.filter(d => d.kind === 'error').map(d => d.message), ...errors];
    if (problems.length) throw new Error(`The panel shows an error: ${problems.join('\n')}`);
}

/** Bundles one panel and the daemon client, and loads them with the VS Code stand-in. */
export async function loadPanel(panel, vscode) {
    const bundle = await build({
        stdin: {
            contents: `export { ${panel} as Panel } from './src/panels/${panel}.ts'; export { DaemonClient } from './src/daemonClient.ts';`,
            resolveDir: EXTENSION,
            loader: 'ts',
        },
        bundle: true,
        platform: 'node',
        format: 'cjs',
        external: ['vscode'],
        write: false,
        logLevel: 'silent',
    });
    const module = { exports: {} };
    const load = createRequire(path.join(EXTENSION, 'package.json'));
    compileFunction(bundle.outputFiles[0].text, ['require', 'module', 'exports'])(
        id => (id === 'vscode' ? vscode : load(id)), module, module.exports);
    return module.exports;
}

/** Calls a panel's own `show`, whose arguments differ between panels. */
export function showPanel(name, Panel, daemon, environmentUrl, environmentName) {
    const saved = new Map();
    const context = { globalState: {
        get: (key, fallback) => (saved.has(key) ? saved.get(key) : fallback),
        update: async (key, value) => { saved.set(key, value); },
    } };
    const before = name === 'QueryPanel' ? [undefined]
        : ['EnvironmentVariablesPanel', 'WebResourcesPanel'].includes(name) ? [context] : [];
    return Panel.show({ fsPath: EXTENSION }, daemon, ...before, environmentUrl, environmentName);
}

/**
 * Copies the built CLI to a folder of its own and turns interactive sign-in off in the copy, so a check uses a
 * saved sign-in or fails. It never opens a browser or waits for a device code.
 */
function copyCli() {
    if (!existsSync(path.join(CLI_BUILD, PPDS))) {
        throw new Error('ppds is not built. Run: dotnet build src/PPDS.Cli/PPDS.Cli.csproj -f net10.0');
    }
    const folder = mkdtempSync(path.join(tmpdir(), 'ppds-panel-'));
    const bin = path.join(folder, 'bin');
    cpSync(CLI_BUILD, bin, { recursive: true });
    const file = path.join(bin, 'ppds.runtimeconfig.json');
    const config = JSON.parse(readFileSync(file, 'utf8'));
    (config.runtimeOptions.configProperties ??= {})[BLOCK_SIGN_IN] = true;
    writeFileSync(file, JSON.stringify(config, null, 2));
    return { folder, ppds: path.join(bin, PPDS) };
}

/**
 * Shows a panel's page in a browser page and carries the messages between it and the panel code.
 *
 * @param {import('@playwright/test').Page} page
 * @param {object} webview The panel from `createVsCode`'s `state.panels`.
 */
export async function showInPage(page, webview) {
    await page.exposeFunction('__toHost', message => { webview.receive(message); });
    await page.addInitScript(() => {
        let saved;
        window.acquireVsCodeApi = () => ({
            postMessage: message => window.__toHost(JSON.parse(JSON.stringify(message))),
            getState: () => saved,
            setState: value => (saved = value),
        });
    });
    webview.deliver = message => page.evaluate(
        data => { window.dispatchEvent(new MessageEvent('message', { data, origin: window.origin })); }, JSON.parse(JSON.stringify(message)));
    await page.route(PAGE, route => route.fulfill({ contentType: 'text/html', body: webview.webview.html }));
    await page.route(`${FILES_ORIGIN}/**`, route => {
        const file = path.join(EXTENSION, decodeURIComponent(new URL(route.request().url()).pathname));
        return existsSync(file)
            ? route.fulfill({ path: file, headers: { 'access-control-allow-origin': '*' } })
            : route.fulfill({ status: 404 });
    });
    await page.goto(PAGE);
}

/**
 * Opens a panel against a live environment. Close it in a `finally`.
 *
 * @param {object} options
 * @param {string} options.panel The panel class, for example `SolutionsPanel`.
 * @param {string} options.profile The profile the panel must be on. It has to be the active one.
 * @param {string} options.environmentUrl The environment the panel must be on.
 * @param {string} [options.environmentName] The name the panel shows for it.
 * @param {{width: number, height: number}} [options.viewport]
 */
export async function openPanel({ panel: name, profile, environmentUrl, environmentName = environmentUrl,
    viewport = { width: 1200, height: 900 } }) {
    if (!/^\w+Panel$/.test(name ?? '') || !existsSync(path.join(EXTENSION, 'src', 'panels', `${name}.ts`))) {
        throw new Error(`There is no panel called ${name}. Use a class name from src/panels, such as SolutionsPanel.`);
    }
    if (!profile || !environmentUrl) throw new Error('Name the profile and the environment.');
    if (!existsSync(path.join(EXTENSION, 'dist', 'extension.js'))) {
        throw new Error('The extension is not built. Run: npm run ext:compile');
    }
    dropOtherTargets(process.env); // The daemon inherits this process's variables.

    const { api, state } = createVsCode(EXTENSION);
    const errors = [];
    const log = [];
    const keep = level => (...parts) => { log.push(`${level} ${parts.join(' ')}`); };
    const closers = [];
    const close = async () => {
        for (const closer of closers.splice(0).reverse()) {
            await Promise.resolve().then(closer).catch(e => errors.push(`close: ${e.message}`));
        }
    };

    try {
        const { Panel, DaemonClient } = await loadPanel(name, api);
        const cli = copyCli();
        // Windows holds the copied files until the daemon has exited.
        closers.push(() => rm(cli.folder, { recursive: true, force: true, maxRetries: 20, retryDelay: 250 }));
        const daemon = new DaemonClient(cli.folder, {
            trace: keep('trace'), debug: keep('debug'), info: keep('info'), warn: keep('warn'), error: keep('error'),
            append() {}, appendLine: keep('line'), show() {},
        });
        closers.push(() => daemon.dispose());

        const { chromium } = await import('@playwright/test');
        // Windows always has Edge. Elsewhere this uses Playwright's own Chromium.
        const browser = await chromium.launch({ headless: true, ...(process.platform === 'win32' && { channel: 'msedge' }) });
        closers.push(() => browser.close());
        const page = await browser.newPage({ viewport });
        page.on('pageerror', e => errors.push(e.message));
        page.on('console', m => { if (m.type() === 'error') errors.push(m.text()); });

        const host = showPanel(name, Panel, daemon, environmentUrl, environmentName);
        const webview = state.panels.at(-1);
        closers.push(() => webview.dispose());
        await showInPage(page, webview);

        const target = page.locator('#env-picker-name');
        try {
            await target.filter({ hasText: environmentName }).waitFor({ timeout: 90_000 });
        } catch {
            throw new Error(`${name} did not connect. It shows "${await target.textContent()}". ` +
                [...errors, ...state.dialogs.map(d => d.message), ...log.filter(l => /^(warn|error)/.test(l))].slice(-5).join('\n'));
        }
        if (host.profileName !== profile || host.environmentUrl !== environmentUrl) {
            throw new Error(`${name} is on ${host.profileName} and ${host.environmentUrl}, not ${profile} and ${environmentUrl}`);
        }

        /** Runs a ppds command with the same build, profile and environment as the panel. */
        const ppds = async (...args) => (await promisify(execFile)(
            cli.ppds, [...args, '--profile', profile, '--environment', environmentUrl],
            { encoding: 'utf8', timeout: 180_000, windowsHide: true, maxBuffer: 100_000_000 })).stdout;

        const loaded = timeout => waitUntilLoaded(page, state, errors, timeout);

        return { page, Panel, host, daemon, vscode: state, errors, log, loaded, ppds, close };
    } catch (e) {
        await close();
        throw e;
    }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
    const { positionals: [panel], values } = parseArgs({ allowPositionals: true, options: {
        profile: { type: 'string' }, environment: { type: 'string' }, screenshot: { type: 'string' },
    } });
    const opened = await openPanel({ panel, profile: values.profile, environmentUrl: values.environment });
    try {
        await opened.loaded();
        console.log(await opened.page.locator('#status-text').textContent());
    } catch (e) {
        console.error(e.message);
        process.exitCode = 1;
    } finally {
        if (values.screenshot) await opened.page.screenshot({ path: values.screenshot });
        await opened.close();
    }
}
