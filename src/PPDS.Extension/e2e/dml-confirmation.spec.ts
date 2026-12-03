import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';

import type { ElectronApplication, Frame, Locator, Page, TestInfo } from '@playwright/test';
import { buildSync } from 'esbuild';

import {
    isConfirmedSql, readControl, readPeerLog, requestDto, writePeerControl, type PeerControl, type PeerLogEntry,
} from './dml-confirmation-host.js';
import { expect, test as base } from './fixtures.js';

/**
 * DML confirmation in a real VS Code development host (issue #1657).
 *
 * The production extension is loaded unchanged. Its DaemonClient spawns `ppds` from PATH, which
 * here is a shim that starts the deterministic peer in dml-confirmation-host.ts, so every request,
 * `$/cancelRequest` and error response crosses the real vscode-jsonrpc stdio transport. The peer
 * logs each message; dispatch counts and the positive control are read from that log.
 *
 * Modal dialogs use VS Code's own in-workbench dialog (`window.dialogStyle: custom`): native GTK
 * dialogs cannot be driven from Playwright. No test signs in, reaches Dataverse or runs real DML.
 */

const EXECUTE = 'Execute Anyway';
const SHOW = 'Show Full Statement';
const CONTINUE = 'Continue to Confirmation';

const ACCOUNT_ID = '00000000-0000-0000-0000-00000000e2e1';
const SHORT_SQL = `UPDATE account SET name = 'e2e short' WHERE accountid = '${ACCOUNT_ID}'`;
/** 40 lines: longer than the 24 lines the modal shows whole. The middle marker is in the hidden part. */
const LONG_SQL = [
    "UPDATE account SET description = 'e2e long statement'",
    'WHERE accountid IN (',
    ...Array.from({ length: 36 }, (_, i) => `'00000000-0000-0000-0000-${String(i + 1).padStart(12, '0')}',${i === 18 ? ' -- MIDDLE_MARKER' : ''}`),
    `'${ACCOUNT_ID}'`,
    ') -- END_MARKER',
].join('\n');
const SPECIAL_SQL = `UPDATE account SET name = 'line separator' WHERE accountid = '${ACCOUNT_ID}' /* paragraph separator bell\u0007 */`;
const SPECIAL_ENVIRONMENT = 'E2E Env Name\u0007Bell';
const SPECIAL_ENVIRONMENT_VISIBLE = 'E2E<U+2028>Env<U+2029>Name<U+0007>Bell';
/** Characters the product promises never to show raw in a dialog or prompt. */
const RAW_HIDDEN = /[\u0000-\u0008\u000B-\u001F\u007F-\u009F  ]/;

interface DmlPeer {
    readonly root: string;
    readonly stateDir: string;
    readonly binDir: string;
}

const shellQuote = (value: string): string => `'${value.replace(/'/g, `'\\''`)}'`;

// eslint-disable-next-line @typescript-eslint/no-empty-object-type
const test = base.extend<{}, { dmlPeer: DmlPeer }>({
    dmlPeer: [async ({}, use) => {
        // DaemonClient prefers a bundled or debug-built ppds over PATH; either would bypass the peer.
        const extensionPath = path.resolve(__dirname, '..');
        const shadowing = ['ppds', 'ppds.exe'].flatMap(name => [
            path.join(extensionPath, 'bin', name),
            path.join(extensionPath, '..', 'PPDS.Cli', 'bin', 'Debug', 'net8.0', name),
        ]).filter(candidate => fs.existsSync(candidate));
        if (shadowing.length > 0) {
            throw new Error(`A ppds binary would take precedence over the E2E peer: ${shadowing.join(', ')}`);
        }
        const root = fs.mkdtempSync(path.join(os.tmpdir(), 'ppds-e2e-dml-peer-'));
        const stateDir = path.join(root, 'state');
        const binDir = path.join(root, 'bin');
        fs.mkdirSync(stateDir, { recursive: true });
        fs.mkdirSync(binDir, { recursive: true });
        const bundle = path.join(root, 'peer.cjs');
        buildSync({
            entryPoints: [path.join(__dirname, 'dml-confirmation-host.ts')], outfile: bundle,
            bundle: true, platform: 'node', format: 'cjs', logLevel: 'silent',
        });
        // `ppds serve` resolves to this shim; it runs the peer with the test runner's Node.
        const start = 'require(process.argv[1]).runPeer(process.argv[2])';
        fs.writeFileSync(path.join(binDir, 'ppds'),
            `#!/bin/sh\nexec ${shellQuote(process.execPath)} -e ${shellQuote(start)} ${shellQuote(bundle)} ${shellQuote(stateDir)}\n`,
            { mode: 0o755 });
        writePeerControl(stateDir, {});
        try {
            await use({ root, stateDir, binDir });
        } finally {
            fs.rmSync(root, { recursive: true, force: true });
        }
    }, { scope: 'worker' }],

    vscodeLaunchOptions: [async ({ dmlPeer }, use) => {
        await use({
            settings: { 'window.dialogStyle': 'custom' },
            env: {
                PATH: `${dmlPeer.binDir}${path.delimiter}${process.env.PATH ?? ''}`,
                // Launched as if from the CLI so VS Code does not replace PATH with a login-shell PATH.
                VSCODE_CLI: '1',
            },
        });
    }, { scope: 'worker' }],
});

test.skip(process.platform === 'win32', 'The peer shim is a POSIX shell script; CI runs this suite on Linux.');

// ── Observation and peer-log helpers ─────────────────────────────────────────

const showHidden = (text: string): string => text.replace(/[\u0000-\u001F\u007F-\u009F  ]/g,
    char => `\\u${char.charCodeAt(0).toString(16).toUpperCase().padStart(4, '0')}`);

function observe(testInfo: TestInfo, label: string, value: unknown): void {
    const description = `${label}: ${showHidden(typeof value === 'string' ? value : JSON.stringify(value))}`;
    testInfo.annotations.push({ type: 'observation', description });
    console.log(`[dml-e2e] ${testInfo.title} :: ${description}`);
}

const lastSeq = (peer: DmlPeer): number => readPeerLog(peer.stateDir).at(-1)?.seq ?? 0;
const since = (peer: DmlPeer, mark: number): PeerLogEntry[] => readPeerLog(peer.stateDir).filter(entry => entry.seq > mark);
const sqlRequests = (peer: DmlPeer, mark: number): PeerLogEntry[] =>
    since(peer, mark).filter(entry => entry.direction === 'in' && entry.method === 'query/sql');

interface DispatchCounts {
    unconfirmed: number;
    confirmed: number;
    cancelRequests: number;
}

function dispatches(peer: DmlPeer, mark: number): DispatchCounts {
    const sql = sqlRequests(peer, mark);
    return {
        unconfirmed: sql.filter(entry => !isConfirmedSql(entry)).length,
        confirmed: sql.filter(isConfirmedSql).length,
        cancelRequests: since(peer, mark).filter(entry => entry.direction === 'in' && entry.method === '$/cancelRequest').length,
    };
}

/** The statement text the extension actually sent, from its first unconfirmed request. */
async function sentSql(peer: DmlPeer, mark: number): Promise<string> {
    await expect.poll(() => sqlRequests(peer, mark).length, {
        timeout: 30_000, message: 'the E2E peer received no query/sql request (is another ppds being spawned?)',
    }).toBeGreaterThan(0);
    const dto = requestDto(sqlRequests(peer, mark)[0].params);
    return typeof dto.sql === 'string' ? dto.sql : '';
}

function updateControl(peer: DmlPeer, patch: Partial<PeerControl>): PeerControl {
    return writePeerControl(peer.stateDir, { ...readControl(peer.stateDir), ...patch });
}

// ── Workbench helpers ────────────────────────────────────────────────────────

const escapeRegExp = (text: string): string => text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
const dialogBox = (page: Page): Locator => page.locator('.monaco-dialog-box');
const quickInput = (page: Page): Locator => page.locator('.quick-input-widget');
const quickRows = (page: Page): Locator => page.locator('.quick-input-widget .monaco-list-row');

async function runCommand(page: Page, title: string, index = 0): Promise<void> {
    await page.keyboard.press('Control+Shift+KeyP');
    const input = page.locator('.quick-input-widget input');
    await expect(input).toBeVisible();
    await input.fill(`>${title}`);
    const row = quickRows(page).filter({ hasText: title }).nth(index);
    await expect(row).toBeVisible();
    await row.click();
}

interface DialogButton {
    label: string;
    primary: boolean;
    focused: boolean;
}

interface DialogSnapshot {
    title: string;
    detail: string;
    buttons: DialogButton[];
}

async function readDialog(page: Page): Promise<DialogSnapshot> {
    const box = dialogBox(page);
    await expect(box, 'a VS Code modal dialog (custom dialog style) should be open').toBeVisible({ timeout: 30_000 });
    const title = await box.locator('.dialog-message-text').first().innerText();
    const detail = (await box.locator('.dialog-message-detail').allInnerTexts()).join('\n');
    const buttonLocator = box.locator('.dialog-buttons .monaco-button');
    const buttons: DialogButton[] = [];
    const count = await buttonLocator.count();
    for (let index = 0; index < count; index += 1) {
        const button = buttonLocator.nth(index);
        const label = (await button.innerText()).trim();
        const classes = (await button.getAttribute('class')) ?? '';
        const focused = await button.evaluate(element => element.ownerDocument.activeElement === element);
        buttons.push({ label, primary: !/\bsecondary\b/.test(classes), focused });
    }
    return { title, detail, buttons };
}

async function clickDialogButton(page: Page, label: string): Promise<void> {
    await dialogBox(page).locator('.dialog-buttons .monaco-button')
        .filter({ hasText: new RegExp(`^\\s*${escapeRegExp(label)}\\s*$`) }).first().click();
}

/** Asserts the product's promise for every DML modal: Execute Anyway is never first, primary or focused. */
function expectExecuteNotDefault(dialog: DialogSnapshot): void {
    const labels = dialog.buttons.map(button => button.label);
    expect(labels[0]).not.toBe(EXECUTE);
    const execute = dialog.buttons.find(button => button.label === EXECUTE);
    expect(execute?.primary).toBe(false);
    expect(execute?.focused).toBe(false);
}

async function resetWorkbench(page: Page): Promise<void> {
    for (let attempt = 0; attempt < 4 && await dialogBox(page).isVisible(); attempt += 1) {
        const dismiss = dialogBox(page).locator('.dialog-buttons .monaco-button').filter({ hasText: /^\s*(Cancel|Don't Save|OK)\s*$/ });
        if (await dismiss.count() > 0) await dismiss.first().click();
        else await page.keyboard.press('Escape');
        await page.waitForTimeout(200);
    }
    await page.keyboard.press('Escape');
    await runCommand(page, 'View: Close All Editors');
    for (let attempt = 0; attempt < 4; attempt += 1) {
        await page.waitForTimeout(300);
        if (!await dialogBox(page).isVisible()) break;
        const discard = dialogBox(page).locator('.dialog-buttons .monaco-button').filter({ hasText: /Don't Save/ });
        if (await discard.count() > 0) await discard.first().click();
        else await page.keyboard.press('Escape');
    }
}

async function frameWith(page: Page, selector: string, timeout = 30_000): Promise<Frame | undefined> {
    const deadline = Date.now() + timeout;
    while (Date.now() < deadline) {
        for (const frame of page.frames()) {
            try {
                if (await frame.locator(selector).count() > 0) return frame;
            } catch {
                // A detached webview frame; keep looking.
            }
        }
        await page.waitForTimeout(250);
    }
    return undefined;
}

async function frameTexts(frames: Frame[]): Promise<string> {
    const texts: string[] = [];
    for (const frame of frames) {
        try {
            texts.push(await frame.locator('body').innerText({ timeout: 1_000 }));
        } catch {
            // Detached or not yet loaded.
        }
    }
    return texts.join('\n');
}

/** Clipboard of the VS Code process (Electron main), used to read and paste exact text. */
const readClipboard = (app: ElectronApplication): Promise<string> =>
    app.evaluate(({ clipboard }) => clipboard.readText()) as Promise<string>;
const writeClipboard = (app: ElectronApplication, text: string): Promise<void> =>
    app.evaluate(({ clipboard }, value) => clipboard.writeText(value), text) as Promise<void>;

/** VS Code's own prompt for U+2028/U+2029 in an editor, if it appears; answered with Ignore so the text is kept. */
async function answerUnusualLineTerminators(page: Page, testInfo: TestInfo): Promise<void> {
    await page.waitForTimeout(750);
    if (!await dialogBox(page).isVisible()) return;
    const dialog = await readDialog(page);
    if (!/unusual line terminator/i.test(`${dialog.title}\n${dialog.detail}`)) return;
    observe(testInfo, 'VS Code unusual line terminators prompt', dialog);
    await clickDialogButton(page, 'Ignore');
}

// ── Surfaces ─────────────────────────────────────────────────────────────────

interface SurfaceRun {
    /** What the surface shows for this run: the Data Explorer results area or the cell outputs. */
    outcome(): Promise<string>;
    /** A real pointer click on the surface's cancel control (Data Explorer Cancel, notebook Interrupt). */
    cancel(): Promise<void>;
    /** The same control's DOM click event, used while a modal dialog blocks pointer input. */
    cancelBehindModal(): Promise<void>;
}

interface SurfaceSession {
    run(sql: string): Promise<SurfaceRun>;
}

interface Surface {
    readonly name: 'Data Explorer' | 'notebook';
    open(page: Page, app: ElectronApplication, peer: DmlPeer, testInfo: TestInfo): Promise<SurfaceSession>;
}

const dataExplorer: Surface = {
    name: 'Data Explorer',
    async open(page, _app, peer, testInfo) {
        let frame: Frame | undefined;
        // Two palette entries share the title; only ppds.dataExplorer opens a panel without arguments.
        for (let index = 0; index < 2 && !frame; index += 1) {
            await runCommand(page, 'PPDS: Open Data Explorer', index);
            frame = await frameWith(page, '#execute-btn', 10_000);
        }
        if (!frame) throw new Error('The Data Explorer webview did not open.');
        const explorer = frame;
        await expect(explorer.locator('#env-picker-name')).toContainText(readControl(peer.stateDir).profileName, { timeout: 30_000 });
        observe(testInfo, 'Data Explorer toolbar context', await explorer.locator('#env-picker-name').innerText());
        return {
            async run(sql) {
                updateControl(peer, { historySql: sql });
                await explorer.locator('#history-btn').click();
                await expect(quickRows(page).filter({ hasText: 'UPDATE' }).first()).toBeVisible();
                await page.keyboard.press('Enter');
                await expect(explorer.locator('#sql-editor')).toContainText('UPDATE account');
                await explorer.locator('#execute-btn').click();
                const cancelButton = explorer.locator('#cancel-btn');
                return {
                    outcome: () => explorer.locator('#results-wrapper').innerText(),
                    cancel: () => cancelButton.click(),
                    cancelBehindModal: () => cancelButton.dispatchEvent('click'),
                };
            },
        };
    },
};

const notebook: Surface = {
    name: 'notebook',
    async open(page, app, peer, testInfo) {
        await runCommand(page, 'PPDS: Open Query in Notebook');
        const cellEditor = page.locator('.notebook-editor .code-cell-row .monaco-editor').first();
        await expect(cellEditor).toBeVisible({ timeout: 30_000 });
        const interrupt = page.locator('.notebook-editor').locator('[aria-label^="Interrupt"], [aria-label^="Stop Cell Execution"], .codicon-notebook-stop').first();
        return {
            async run(sql) {
                await writeClipboard(app, sql);
                await cellEditor.locator('.view-lines').click();
                await page.keyboard.press('Control+KeyA');
                await page.keyboard.press('Control+KeyV');
                await answerUnusualLineTerminators(page, testInfo);
                const mark = lastSeq(peer);
                // Ctrl+Enter in the focused cell editor runs the cell (notebook.cell.execute).
                await cellEditor.locator('.view-lines').click();
                await page.keyboard.press('Control+Enter');
                // The only controller for ppdsnb may still have to be picked once.
                const kernel = quickRows(page).filter({ hasText: 'Power Platform Developer Suite' }).first();
                const deadline = Date.now() + 20_000;
                while (Date.now() < deadline && sqlRequests(peer, mark).length === 0 && !await dialogBox(page).isVisible()) {
                    if (await kernel.isVisible()) await kernel.click();
                    await page.waitForTimeout(250);
                }
                return {
                    outcome: async () => frameTexts(page.frames().filter(frame => frame !== page.mainFrame())),
                    cancel: () => interrupt.click(),
                    cancelBehindModal: () => interrupt.dispatchEvent('click'),
                };
            },
        };
    },
};

// ── Tests ────────────────────────────────────────────────────────────────────

test.beforeEach(async ({ page, dmlPeer }) => {
    writePeerControl(dmlPeer.stateDir, {});
    await resetWorkbench(page);
});

test('case 5: VS Code version displayed by Help: About matches the running host', async ({ page, vscodeApp }, testInfo) => {
    const used = await vscodeApp.evaluate(({ app }) => app.getVersion()) as string;
    await runCommand(page, 'Help: About');
    const about = await readDialog(page);
    const displayed = /Version:\s*(\S+)/.exec(about.detail)?.[1] ?? /Version:\s*(\S+)/.exec(about.title)?.[1];
    observe(testInfo, 'VS Code version (Electron app.getVersion)', used);
    observe(testInfo, 'VS Code version (Help: About)', displayed ?? about.detail);
    expect(displayed).toBe(used);
    await page.keyboard.press('Escape');
});

for (const surface of [dataExplorer, notebook]) {
    test.describe(`${surface.name} DML confirmation`, () => {
        test(`case 1 + 5 (${surface.name}): short statement button order, Cancel declines, Execute Anyway is the positive control`, async ({ page, vscodeApp, dmlPeer }, testInfo) => {
            const session = await surface.open(page, vscodeApp, dmlPeer, testInfo);
            let mark = lastSeq(dmlPeer);
            let run = await session.run(SHORT_SQL);
            const first = await readDialog(page);
            observe(testInfo, 'short statement dialog', first);
            expect(first.buttons.map(button => button.label)).toEqual(expect.arrayContaining([SHOW, EXECUTE]));
            expectExecuteNotDefault(first);
            await clickDialogButton(page, 'Cancel');
            await expect.poll(() => run.outcome(), { timeout: 15_000 }).toContain('DML confirmation was declined');
            await page.waitForTimeout(1_000);
            const declined = dispatches(dmlPeer, mark);
            observe(testInfo, 'dispatches after Cancel', declined);
            expect(declined).toEqual({ unconfirmed: 1, confirmed: 0, cancelRequests: 0 });

            // Positive control: the same observer sees the one confirmed write when the user confirms.
            mark = lastSeq(dmlPeer);
            run = await session.run(SHORT_SQL);
            await readDialog(page);
            await clickDialogButton(page, EXECUTE);
            await expect.poll(() => dispatches(dmlPeer, mark).confirmed, { timeout: 15_000 }).toBe(1);
            const confirmedRequest = requestDto(sqlRequests(dmlPeer, mark).find(isConfirmedSql)?.params);
            const control = readControl(dmlPeer.stateDir);
            observe(testInfo, 'positive control confirmed request', confirmedRequest);
            expect(confirmedRequest.sql).toBe(await sentSql(dmlPeer, mark));
            expect(confirmedRequest.environmentUrl).toBe(control.environmentUrl);
            expect(confirmedRequest.profileIdentity).toBe(control.profileIdentity);
            await expect.poll(() => run.outcome(), { timeout: 15_000 }).toContain('affected_rows');
            observe(testInfo, 'positive control outcome', await run.outcome());
            expect(dispatches(dmlPeer, mark)).toEqual({ unconfirmed: 1, confirmed: 1, cancelRequests: 0 });
        });

        test(`case 1 + 2 (${surface.name}): long statement offers no Execute Anyway before the full text, review prompt persists`, async ({ page, vscodeApp, dmlPeer }, testInfo) => {
            const session = await surface.open(page, vscodeApp, dmlPeer, testInfo);
            const mark = lastSeq(dmlPeer);
            const run = await session.run(LONG_SQL);
            const sent = await sentSql(dmlPeer, mark);
            observe(testInfo, 'sent statement equals the intended text', sent === LONG_SQL);
            const review = await readDialog(page);
            observe(testInfo, 'long statement first dialog', review);
            const firstLabels = review.buttons.map(button => button.label);
            expect(firstLabels).toContain(SHOW);
            expect(firstLabels).not.toContain(EXECUTE);
            expect(review.detail).toContain('END_MARKER');
            expect(review.detail).not.toContain('MIDDLE_MARKER');

            await clickDialogButton(page, SHOW);
            await expect(page.getByRole('tab', { name: /DML to confirm/ }).first()).toBeVisible();
            await expect(quickInput(page)).toBeVisible();
            await expect(quickRows(page).filter({ hasText: CONTINUE })).toBeVisible();
            observe(testInfo, 'review prompt title', await quickInput(page).locator('.quick-input-title').innerText());

            // Focus moves to the opened statement; the review prompt must stay until answered.
            const statementEditor = page.locator('.editor-group-container').nth(1).locator('.monaco-editor .view-lines').first();
            await statementEditor.click();
            await page.waitForTimeout(500);
            await expect(quickInput(page)).toBeVisible();
            await page.keyboard.press('Control+KeyA');
            await page.keyboard.press('Control+KeyC');
            const displayed = await readClipboard(vscodeApp);
            observe(testInfo, 'full statement editor text equals the sent statement', displayed === sent);
            expect(displayed).toBe(sent);
            expect(dispatches(dmlPeer, mark).confirmed).toBe(0);

            await quickRows(page).filter({ hasText: CONTINUE }).first().click();
            const confirm = await readDialog(page);
            observe(testInfo, 'long statement dialog after review', confirm);
            expect(confirm.buttons.map(button => button.label)).toEqual(expect.arrayContaining([SHOW, EXECUTE]));
            expectExecuteNotDefault(confirm);
            await clickDialogButton(page, 'Cancel');
            await expect.poll(() => run.outcome(), { timeout: 15_000 }).toContain('No records were changed');
            await page.waitForTimeout(1_000);
            const counts = dispatches(dmlPeer, mark);
            observe(testInfo, 'dispatches', counts);
            expect(counts).toEqual({ unconfirmed: 1, confirmed: 0, cancelRequests: 0 });
        });

        test(`case 2 (${surface.name}): U+2028, U+2029 and a control character in statement and target name`, async ({ page, vscodeApp, dmlPeer }, testInfo) => {
            updateControl(dmlPeer, { environmentName: SPECIAL_ENVIRONMENT });
            const session = await surface.open(page, vscodeApp, dmlPeer, testInfo);
            const mark = lastSeq(dmlPeer);
            const run = await session.run(SPECIAL_SQL);
            const sent = await sentSql(dmlPeer, mark);
            observe(testInfo, 'intended statement', SPECIAL_SQL);
            observe(testInfo, 'sent statement', sent);
            observe(testInfo, 'sent statement equals the intended text', sent === SPECIAL_SQL);
            const dialog = await readDialog(page);
            observe(testInfo, 'dialog rendering', dialog);
            expect(dialog.title).not.toMatch(RAW_HIDDEN);
            expect(dialog.detail).not.toMatch(RAW_HIDDEN);
            expect(dialog.title).toContain(SPECIAL_ENVIRONMENT_VISIBLE);
            for (const [char, marker] of [[' ', '<U+2028>'], [' ', '<U+2029>'], ['\u0007', '<U+0007>']] as const) {
                if (sent.includes(char)) expect(dialog.detail).toContain(marker);
            }

            await clickDialogButton(page, SHOW);
            await answerUnusualLineTerminators(page, testInfo);
            await expect(quickInput(page)).toBeVisible();
            const reviewTitle = await quickInput(page).locator('.quick-input-title').innerText();
            observe(testInfo, 'review prompt title rendering', reviewTitle);
            expect(reviewTitle).not.toMatch(RAW_HIDDEN);
            expect(reviewTitle).toContain(SPECIAL_ENVIRONMENT_VISIBLE);
            await page.locator('.editor-group-container').nth(1).locator('.monaco-editor .view-lines').first().click();
            await page.waitForTimeout(500);
            await expect(quickInput(page)).toBeVisible();
            await page.keyboard.press('Control+KeyA');
            await page.keyboard.press('Control+KeyC');
            const displayed = await readClipboard(vscodeApp);
            observe(testInfo, 'full statement editor text', displayed);
            expect(displayed).toBe(sent);

            await quickRows(page).filter({ hasText: /^\s*Cancel/ }).first().click();
            await expect.poll(() => run.outcome(), { timeout: 15_000 }).toContain('cancelled at the review step');
            await page.waitForTimeout(1_000);
            expect(dispatches(dmlPeer, mark)).toEqual({ unconfirmed: 1, confirmed: 0, cancelRequests: 0 });
        });

        test(`case 3a (${surface.name}): abort while the warning modal is open sends no confirmed request`, async ({ page, vscodeApp, dmlPeer }, testInfo) => {
            const session = await surface.open(page, vscodeApp, dmlPeer, testInfo);
            const mark = lastSeq(dmlPeer);
            const run = await session.run(SHORT_SQL);
            await readDialog(page);
            // The modal overlay blocks pointer input, so the cancel control receives its DOM click event directly.
            await run.cancelBehindModal();
            await expect.poll(() => run.outcome(), { timeout: 15_000 }).toContain('No records were changed');
            observe(testInfo, 'outcome after abort', await run.outcome());
            await page.waitForTimeout(1_000);
            const modalStillOpen = await dialogBox(page).isVisible();
            observe(testInfo, 'warning modal still on screen after abort', modalStillOpen);
            if (modalStillOpen) {
                testInfo.annotations.push({
                    type: 'known-issue',
                    description: '#1663: the abandoned DML warning modal stays on screen after the abort (recorded, not asserted as correct).',
                });
                // Answering the abandoned modal must not dispatch anything.
                await clickDialogButton(page, EXECUTE);
            }
            await page.waitForTimeout(2_000);
            const counts = dispatches(dmlPeer, mark);
            observe(testInfo, 'dispatches', counts);
            expect(counts.confirmed).toBe(0);
            expect(counts.unconfirmed).toBe(1);
        });

        test(`case 3b (${surface.name}): abort while the full-statement review is open closes the review and sends nothing`, async ({ page, vscodeApp, dmlPeer }, testInfo) => {
            const session = await surface.open(page, vscodeApp, dmlPeer, testInfo);
            const mark = lastSeq(dmlPeer);
            const run = await session.run(LONG_SQL);
            await readDialog(page);
            await clickDialogButton(page, SHOW);
            await expect(quickRows(page).filter({ hasText: CONTINUE })).toBeVisible();
            await run.cancel();
            await expect(quickInput(page)).toBeHidden({ timeout: 10_000 });
            await expect.poll(() => run.outcome(), { timeout: 15_000 }).toContain('No records were changed');
            observe(testInfo, 'outcome after abort', await run.outcome());
            await page.waitForTimeout(2_000);
            const counts = dispatches(dmlPeer, mark);
            observe(testInfo, 'dispatches', counts);
            expect(counts).toEqual({ unconfirmed: 1, confirmed: 0, cancelRequests: 0 });
        });

        test(`case 4a (${surface.name}): structured error answers an unconfirmed request the client is cancelling`, async ({ page, vscodeApp, dmlPeer }, testInfo) => {
            updateControl(dmlPeer, {
                unconfirmed: { kind: 'holdUntilCancelThenError', delayMs: 1_500, errorCode: 'Query.DmlConfirmationRequired', confirmationRequired: true },
            });
            const session = await surface.open(page, vscodeApp, dmlPeer, testInfo);
            const mark = lastSeq(dmlPeer);
            const run = await session.run(SHORT_SQL);
            await expect.poll(() => since(dmlPeer, mark).some(entry => entry.note === 'held until $/cancelRequest'), { timeout: 30_000 }).toBe(true);
            const heldId = since(dmlPeer, mark).find(entry => entry.note === 'held until $/cancelRequest')?.id;
            const clickedAt = Date.now();
            await run.cancel();
            await expect.poll(() => since(dmlPeer, mark).some(entry => entry.method === '$/cancelRequest'
                && (entry.params as { id?: unknown } | undefined)?.id === heldId), { timeout: 10_000 }).toBe(true);
            const cancelEntry = since(dmlPeer, mark).find(entry => entry.method === '$/cancelRequest');
            observe(testInfo, 'transport sent $/cancelRequest for the held request (ms after click)', (cancelEntry?.at ?? 0) - clickedAt);
            observe(testInfo, 'surface before the peer answered', await run.outcome());
            await expect.poll(() => since(dmlPeer, mark).some(entry => entry.direction === 'out' && entry.id === heldId && entry.error !== undefined),
                { timeout: 10_000 }).toBe(true);
            await page.waitForTimeout(2_000);
            const outcome = await run.outcome();
            observe(testInfo, 'surface after the structured error', outcome);
            await expect(dialogBox(page)).toBeHidden();
            expect(outcome).toContain('Query cancelled');
            const counts = dispatches(dmlPeer, mark);
            observe(testInfo, 'dispatches', counts);
            expect(counts).toEqual({ unconfirmed: 1, confirmed: 0, cancelRequests: 1 });
        });

        test(`case 4b (${surface.name}): structured error answers a confirmed request the client is cancelling`, async ({ page, vscodeApp, dmlPeer }, testInfo) => {
            updateControl(dmlPeer, {
                confirmed: { kind: 'holdUntilCancelThenError', delayMs: 1_500, errorCode: 'Query.ExecutionFailed', confirmationRequired: false },
            });
            const session = await surface.open(page, vscodeApp, dmlPeer, testInfo);
            const mark = lastSeq(dmlPeer);
            const run = await session.run(SHORT_SQL);
            await readDialog(page);
            await clickDialogButton(page, EXECUTE);
            await expect.poll(() => dispatches(dmlPeer, mark).confirmed, { timeout: 15_000 }).toBe(1);
            const heldId = sqlRequests(dmlPeer, mark).find(isConfirmedSql)?.id;
            await run.cancel();
            await expect.poll(() => since(dmlPeer, mark).some(entry => entry.direction === 'out' && entry.id === heldId && entry.error !== undefined),
                { timeout: 10_000 }).toBe(true);
            await expect.poll(() => run.outcome(), { timeout: 15_000 }).toContain('records may already have been changed');
            const outcome = await run.outcome();
            observe(testInfo, 'surface after the structured error', outcome);
            expect(outcome).not.toContain('No records were changed');
            const counts = dispatches(dmlPeer, mark);
            observe(testInfo, 'dispatches', counts);
            expect(counts).toEqual({ unconfirmed: 1, confirmed: 1, cancelRequests: 1 });
        });
    });
}
