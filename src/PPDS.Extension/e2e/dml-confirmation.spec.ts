import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';

import type { ElectronApplication, Frame, Locator, Page, TestInfo } from '@playwright/test';
import { buildSync } from 'esbuild';

import {
    isConfirmedSql, readControl, readPeerLog, requestDto, writePeerControl, type PeerControl, type PeerLogEntry,
} from './dml-confirmation-host.js';
import { expect, test as base } from './fixtures.js';
import { resetWorkbench } from './workbench-reset.js';

/**
 * DML confirmation in a real VS Code development host (issue #1657).
 *
 * The production extension is loaded unchanged. Its DaemonClient spawns `ppds` from PATH (the
 * worker turns on `ppds.daemon.allowPathFallback`), which here is a shim that starts the deterministic peer in dml-confirmation-host.ts, so every request,
 * `$/cancelRequest` and error response crosses the real vscode-jsonrpc stdio transport. The peer
 * logs each message; dispatch counts and the positive control are read from that log.
 *
 * Button order and defaults (specs/data-explorer.md, "Buttons"). The product lists Show Full
 * Statement first so that VS Code makes it the primary action. What is asserted is the rendered
 * consequence on four of the nine DML modals in cases 1+5 and 1+2, on each surface: case 1+5's
 * first dialog of the Enter run and of the Escape run, and case 1+2's first (long statement,
 * review required) dialog and the dialog shown after the first review. On those four, Show Full
 * Statement is the only primary button and holds focus, and Execute Anyway is neither. The other
 * five (the Cancel-click and positive-control runs of 1+5, the dialog re-shown after the second
 * review and both dialogs of the long positive control in 1+2) are answered but not checked for
 * primary and focus. A real Enter keypress takes the safe path (full statement and review prompt,
 * no confirmed request) on four dialogs per surface: three of the four checked dialogs (case
 * 1+5's Enter run, and case 1+2's first dialog and its dialog after the first review) plus the
 * long positive control's first dialog. The fourth checked dialog, case 1+5's Escape run,
 * receives a real Escape instead, which declines with nothing dispatched. For a long statement
 * no confirmed request reaches the peer before the review step.
 * Every real Enter or Escape is sent only once the dialog's default button holds keyboard focus
 * (pressOnDialog): VS Code's dialog acts on Enter only through the focused button and does not
 * take focus back from a webview, so a key sent without that check can land outside the dialog.
 * What is only recorded, never asserted, is the physical order: the DOM order, each button's
 * left edge on screen and the order the product lists the buttons in (read from dmlSafety.ts).
 * VS Code arranges dialog buttons per platform (on Linux in a left-to-right layout it reverses
 * them, so Execute Anyway is drawn leftmost); that is VS Code's choice, not the product's policy.
 *
 * Limits, stated so a green run is not read as more than it is:
 * - Modal dialogs use VS Code's own in-workbench dialog (`window.dialogStyle: custom`). Native
 *   GTK, Windows and macOS dialogs cannot be driven from Playwright, so native button order and
 *   focus are not observed here.
 * - Case 3a sends the cancel control a synthetic DOM click while the modal is open. A user cannot
 *   click behind a modal; the case exercises the abort code path, not a real user interaction.
 *   Case 3b uses a real pointer click when the cancel control is reachable while the review
 *   prompt is open, and falls back to the same synthetic click when the prompt overlaps it.
 *   Which branch runs depends on the window width: at CI's 1920x1080 screen the Data Explorer
 *   Cancel button was reachable and was clicked; in the narrower default local window VS Code
 *   places the prompt over it and the fallback runs. The `[finding]` line the fallback writes
 *   is an observation about VS Code's prompt placement at that width, not a product defect.
 * - Cases 4a/4b/4c check what specs/data-explorer.md ("Cancelling a request the daemon has not
 *   answered") states: while the peer holds its answer after `$/cancelRequest`, the surface says
 *   "Cancelling… waiting for the daemon" and states no outcome; the final text appears only after
 *   the peer's error is delivered. Cases 4b and 4c show the error data is read: 4b shows the
 *   peer's code and message next to "records may already have been changed", 4c (a
 *   rejected-before-execution code) does not say records may have changed. How long the real
 *   daemon takes to answer a cancelled request is not measured here.
 *
 * No test signs in, reaches Dataverse or runs real DML.
 */

const EXECUTE = 'Execute Anyway';
const SHOW = 'Show Full Statement';
const CONTINUE = 'Continue to Confirmation';

const ACCOUNT_ID = '00000000-0000-0000-0000-00000000e2e1';
const shortSql = (label: string): string => `UPDATE account SET name = 'e2e ${label}' WHERE accountid = '${ACCOUNT_ID}'`;
const SHORT_SQL = shortSql('short');
/** 40 lines: longer than the 24 lines the modal shows whole. The middle marker is in the hidden part. */
const LONG_SQL = [
    "UPDATE account SET description = 'e2e long statement'",
    'WHERE accountid IN (',
    ...Array.from({ length: 36 }, (_, i) => `'00000000-0000-0000-0000-${String(i + 1).padStart(12, '0')}',${i === 18 ? ' -- MIDDLE_MARKER' : ''}`),
    `'${ACCOUNT_ID}'`,
    ') -- END_MARKER',
].join('\n');
// U+2028 and U+2029 never appear raw in this file: a raw one is a line terminator to TypeScript
// and breaks a regex literal. Strings build them from code points; regexes use \p{Zl} (U+2028,
// the only Line_Separator) and \p{Zp} (U+2029, the only Paragraph_Separator) with the u flag.
const LINE_SEPARATOR = String.fromCharCode(0x2028);
const PARAGRAPH_SEPARATOR = String.fromCharCode(0x2029);
const SPECIAL_SQL = `UPDATE account SET name = 'line${LINE_SEPARATOR}separator' WHERE accountid = '${ACCOUNT_ID}' /* paragraph${PARAGRAPH_SEPARATOR}separator bell\u0007 */`;
const SPECIAL_ENVIRONMENT = 'E2E' + LINE_SEPARATOR + 'Env' + PARAGRAPH_SEPARATOR + 'Name\u0007Bell';
const SPECIAL_ENVIRONMENT_VISIBLE = 'E2E<U+2028>Env<U+2029>Name<U+0007>Bell';
/**
 * The hidden characters in SPECIAL_SQL, the visible marker the product must show for each, and the
 * marker attached to the statement's own word. SPECIAL_ENVIRONMENT carries the same characters, so
 * a bare marker anywhere in the dialog proves nothing about the statement; the attached fragment
 * (`line<U+2028>`, `paragraph<U+2029>`, `bell<U+0007>`) can only come from the statement.
 */
const SPECIAL_STATEMENT_CHARS = [
    [LINE_SEPARATOR, '<U+2028>', 'line<U+2028>'],
    [PARAGRAPH_SEPARATOR, '<U+2029>', 'paragraph<U+2029>'],
    ['\u0007', '<U+0007>', 'bell<U+0007>'],
] as const;
/** Characters the product promises never to show raw in a dialog or prompt. */
const RAW_HIDDEN = /[\u0000-\u0008\u000B-\u001F\u007F-\u009F\p{Zl}\p{Zp}]/u;

/** How long the peer holds its error answer after `$/cancelRequest` in cases 4a/4b. */
const HOLD_AFTER_CANCEL_MS = 6_000;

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
            // The peer is reached through the PATH fallback, which is off unless this setting is on.
            settings: { 'window.dialogStyle': 'custom', 'ppds.daemon.allowPathFallback': true },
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

const showHidden = (text: string): string => text.replace(/[\u0000-\u001F\u007F-\u009F\p{Zl}\p{Zp}]/gu,
    char => `\\u${char.charCodeAt(0).toString(16).toUpperCase().padStart(4, '0')}`);

/**
 * Every observation goes to the report annotations, the job log (stdout) and one plain-text file
 * at the root of the Playwright output directory, so a green run keeps a readable record too.
 */
function record(testInfo: TestInfo, line: string): void {
    console.log(line);
    try {
        fs.mkdirSync(testInfo.project.outputDir, { recursive: true });
        fs.appendFileSync(path.join(testInfo.project.outputDir, 'dml-e2e-observations.log'), `${new Date().toISOString()} ${line}\n`);
    } catch {
        // The record on stdout and in the report still stands.
    }
}

function observe(testInfo: TestInfo, label: string, value: unknown): void {
    const description = `${label}: ${showHidden(typeof value === 'string' ? value : JSON.stringify(value))}`;
    testInfo.annotations.push({ type: 'observation', description });
    record(testInfo, `[dml-e2e] ${testInfo.title} :: ${description}`);
}

/** A known product defect seen during a run: kept in the report, the job log and the observations file. */
function recordKnownIssue(testInfo: TestInfo, issue: string, description: string): void {
    testInfo.annotations.push({ type: 'known-issue', description: `${issue}: ${description}` });
    record(testInfo, `[dml-e2e][known-issue ${issue}] ${testInfo.title} :: ${description}`);
}

/** A behaviour seen in the real window that has no issue yet and needs an owner's decision. */
function recordFinding(testInfo: TestInfo, description: string): void {
    testInfo.annotations.push({ type: 'finding', description });
    record(testInfo, `[dml-e2e][finding] ${testInfo.title} :: ${description}`);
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

/** The peer's error response to request `id`, once it has been written to the transport. */
const errorAnswer = (peer: DmlPeer, mark: number, id: PeerLogEntry['id']): PeerLogEntry | undefined =>
    since(peer, mark).find(entry => entry.direction === 'out' && entry.id === id && entry.error !== undefined);

/** The peer's receipt of `$/cancelRequest` for request `id`. */
const cancelReceipt = (peer: DmlPeer, mark: number, id: PeerLogEntry['id']): PeerLogEntry | undefined =>
    since(peer, mark).find(entry => entry.direction === 'in' && entry.method === '$/cancelRequest'
        && (entry.params as { id?: unknown } | undefined)?.id === id);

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
    /** Left edge and width on screen (CSS pixels), from the rendered button's bounding box. */
    x: number | null;
    width: number | null;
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
        const rect = await button.boundingBox();
        buttons.push({ label, primary: !/\bsecondary\b/.test(classes), focused, x: rect ? Math.round(rect.x) : null, width: rect ? Math.round(rect.width) : null });
    }
    return { title, detail, buttons };
}

/** The open dialog's default button: VS Code marks every other dialog button `secondary`. */
const dialogDefaultButton = (page: Page): Locator => dialogBox(page).locator('.dialog-buttons .monaco-button:not(.secondary)');

/**
 * Sends a real key to the open modal dialog once the dialog can receive it: the dialog is visible
 * and its default button holds keyboard focus. VS Code's dialog acts on Enter only through the
 * focused button, and it pulls focus back only from elements of the workbench page itself; focus
 * that moves into a webview stays there, and the dialog then stays open with Enter inert. Checking
 * focus first means a key is never sent to a dialog that cannot receive it, and a failure says
 * where focus was rather than that the key did nothing.
 */
async function pressOnDialog(page: Page, key: 'Enter' | 'Escape'): Promise<void> {
    await expect(dialogBox(page), `a dialog must be open before ${key} is sent`).toBeVisible();
    await expect(dialogDefaultButton(page), `the dialog's default button must hold keyboard focus before ${key} is sent`).toBeFocused();
    await page.keyboard.press(key);
}

async function clickDialogButton(page: Page, label: string): Promise<void> {
    await dialogBox(page).locator('.dialog-buttons .monaco-button')
        .filter({ hasText: new RegExp(`^\\s*${escapeRegExp(label)}\\s*$`) }).first().click();
}

/**
 * The order in which the product passes its buttons to `showWarningMessage`, read from the
 * `const buttons = mustReview ? [...] : [...]` line of src/utils/dmlSafety.ts. This is a static
 * read of the source, recorded next to what the window shows; it is not a runtime observation of
 * the API call, and nothing is asserted on it (the unit tests own the call order).
 */
function productButtonOrder(mustReview: boolean): string[] | 'unparsed' {
    try {
        const source = fs.readFileSync(path.resolve(__dirname, '..', 'src', 'utils', 'dmlSafety.ts'), 'utf8');
        const match = /const buttons = mustReview \? \[([^\]]*)\] : \[([^\]]*)\]/.exec(source);
        if (!match) return 'unparsed';
        const names: Record<string, string> = { DML_SHOW_ACTION: SHOW, DML_CONFIRM_ACTION: EXECUTE };
        return match[mustReview ? 1 : 2].split(',').map(name => name.trim()).filter(Boolean).map(name => names[name] ?? name);
    } catch {
        return 'unparsed';
    }
}

/**
 * Records the button order exactly as the rendered dialog shows it: the DOM order, each button's
 * left edge on screen, and the order the product lists the buttons in. Nothing here is asserted:
 * the physical order is VS Code's platform choice (on Linux in a left-to-right layout it reverses
 * the order, after moving Cancel next to the first listed button), not part of the product's policy.
 */
function recordButtonOrder(dialog: DialogSnapshot, testInfo: TestInfo, mustReview: boolean): void {
    observe(testInfo, 'button order', {
        platform: process.platform,
        productListedOrder: productButtonOrder(mustReview),
        domOrder: dialog.buttons.map(button => button.label),
        screenLeftEdges: dialog.buttons.map(button => ({ label: button.label, x: button.x, width: button.width })),
        primary: dialog.buttons.filter(button => button.primary).map(button => button.label),
        focused: dialog.buttons.filter(button => button.focused).map(button => button.label),
    });
}

/**
 * The policy in specs/data-explorer.md ("Buttons"): the product lists Show Full Statement first so
 * that VS Code makes it the primary (default) action, and Escape or close never executes. This
 * asserts the rendered consequence, whatever the physical order: Show Full Statement is the only
 * primary button and holds keyboard focus, and Execute Anyway (when offered) is neither.
 */
function expectSafeDefault(dialog: DialogSnapshot, testInfo: TestInfo, mustReview: boolean): void {
    recordButtonOrder(dialog, testInfo, mustReview);
    const primary = dialog.buttons.filter(button => button.primary).map(button => button.label);
    const focused = dialog.buttons.filter(button => button.focused).map(button => button.label);
    expect(primary, `${SHOW} must be the only primary (default) button`).toEqual([SHOW]);
    expect(focused, `${SHOW} must hold keyboard focus when the dialog opens`).toEqual([SHOW]);
    const execute = dialog.buttons.find(button => button.label === EXECUTE);
    if (execute) {
        expect(execute.primary, `${EXECUTE} must not be the primary button`).toBe(false);
        expect(execute.focused, `${EXECUTE} must not have focus`).toBe(false);
    }
}

/**
 * A real Enter keypress on the open dialog. It must take the safe path: the dialog closes, the full
 * statement opens with the review prompt, and no confirmed request reaches the peer.
 */
async function expectEnterOpensReview(page: Page, peer: DmlPeer, mark: number, testInfo: TestInfo): Promise<void> {
    await pressOnDialog(page, 'Enter');
    await expect(dialogBox(page), 'Enter should close the dialog by choosing its default button').toBeHidden({ timeout: 10_000 });
    await expect(page.getByRole('tab', { name: /DML to confirm/ }).first(), 'Enter should open the full statement').toBeVisible({ timeout: 10_000 });
    await expect(quickRows(page).filter({ hasText: CONTINUE }), 'Enter should lead to the review prompt').toBeVisible({ timeout: 10_000 });
    await page.waitForTimeout(1_000);
    const counts = dispatches(peer, mark);
    observe(testInfo, 'Enter on the dialog: review prompt open, dispatches', counts);
    expect(counts.confirmed, 'Enter must not dispatch a confirmed request').toBe(0);
}

/** A real Escape keypress on the open dialog declines: the dialog closes and nothing is dispatched. */
async function expectEscapeDeclines(page: Page, run: SurfaceRun, peer: DmlPeer, mark: number, testInfo: TestInfo): Promise<void> {
    await pressOnDialog(page, 'Escape');
    await expect(dialogBox(page), 'Escape should close the dialog').toBeHidden({ timeout: 10_000 });
    await expect.poll(() => run.outcome(), { timeout: 15_000 }).toContain('DML confirmation was declined');
    await page.waitForTimeout(1_000);
    const counts = dispatches(peer, mark);
    observe(testInfo, 'Escape on the dialog: dispatches', counts);
    expect(counts, 'Escape must decline and dispatch nothing confirmed').toEqual({ unconfirmed: 1, confirmed: 0, cancelRequests: 0 });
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

/**
 * Clicks into a Monaco editor of the workbench and waits until it has keyboard focus (Monaco marks
 * its root `focused`), so the shortcuts sent next reach that editor.
 */
async function focusEditor(editor: Locator): Promise<void> {
    await editor.locator('.view-lines').first().click();
    await expect(editor, 'the editor must hold keyboard focus before keys are sent to it').toHaveClass(/\bfocused\b/);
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
    /** True when a pointer click would reach the cancel control (Playwright's actionability and hit-target check). */
    cancelReachable(): Promise<boolean>;
    /**
     * The same control's DOM click event. Synthetic: used only where something covers the control
     * (a modal dialog, or a prompt drawn over it), and always recorded as such by the caller.
     */
    cancelSynthetic(): Promise<void>;
}

async function reachable(control: Locator): Promise<boolean> {
    try {
        await control.click({ trial: true, timeout: 3_000 });
        return true;
    } catch {
        return false;
    }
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
        // A review can leave the full statement active in the other editor group.
        // Finish the group switch before the toolbar click opens a workbench prompt.
        const activateExplorer = async (action: 'History' | 'Execute'): Promise<void> => {
            await explorer.locator('#sql-editor').click();
            await expect.poll(() => explorer.locator('body').evaluate(body => body.ownerDocument.hasFocus()),
                { message: `the Data Explorer webview must hold keyboard focus before ${action} is clicked` }).toBe(true);
            await expect(page.locator('.editor-group-container.active .tab.active'),
                `the Data Explorer must be the active editor before ${action} is clicked`).toContainText('Data Explorer');
        };
        return {
            async run(sql) {
                updateControl(peer, { historySql: sql });
                await activateExplorer('History');
                await explorer.locator('#history-btn').click();
                await expect(quickRows(page).filter({ hasText: 'UPDATE' }).first()).toBeVisible();
                await expect(quickInput(page).locator('input'), 'the history picker must hold keyboard focus before Enter is sent').toBeFocused();
                await page.keyboard.press('Enter');
                await expect(quickInput(page)).toBeHidden();
                // Dismissal can precede loadQuery. Match this selection through its short label,
                // or up to the first line separator for the long and special statements.
                const marker = sql.split(/ WHERE |[\r\n\p{Zl}\p{Zp}]/u, 1)[0];
                await expect(explorer.locator('#sql-editor .view-lines:visible'),
                    'Monaco must render the selected History statement before Execute').toContainText(marker);
                await activateExplorer('Execute');
                await explorer.locator('#execute-btn').click();
                const cancelButton = explorer.locator('#cancel-btn');
                return {
                    outcome: () => explorer.locator('#results-wrapper').innerText(),
                    cancel: () => cancelButton.click(),
                    cancelReachable: () => reachable(cancelButton),
                    cancelSynthetic: () => cancelButton.dispatchEvent('click'),
                };
            },
        };
    },
};

const notebook: Surface = {
    name: 'notebook',
    async open(page, app, peer, testInfo) {
        await runCommand(page, 'PPDS: Open Query in Notebook');
        const codeCell = page.locator('.notebook-editor .code-cell-row').first();
        const cellEditor = codeCell.locator('.monaco-editor').first();
        await expect(cellEditor).toBeVisible({ timeout: 30_000 });
        // The cell's own run button. Its keyboard binding differs by version and platform (current
        // VS Code on Linux binds Ctrl+Enter to Add Code Cell), so the test clicks the button.
        const executeCell = codeCell.locator('[aria-label^="Execute Cell"]').first();
        const interrupt = page.locator('.notebook-editor').locator('[aria-label^="Interrupt"], [aria-label^="Stop Cell Execution"], .codicon-notebook-stop').first();
        return {
            async run(sql) {
                await writeClipboard(app, sql);
                await focusEditor(cellEditor);
                await page.keyboard.press('Control+KeyA');
                await page.keyboard.press('Control+KeyV');
                await answerUnusualLineTerminators(page, testInfo);
                const mark = lastSeq(peer);
                await codeCell.hover();
                await executeCell.click();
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
                    cancelReachable: () => reachable(interrupt),
                    cancelSynthetic: () => interrupt.dispatchEvent('click'),
                };
            },
        };
    },
};

/** What every surface shows at once after a cancel, before the daemon answers (specs/data-explorer.md). */
const CANCEL_PENDING_TEXT = 'Cancelling… waiting for the daemon';
/** Message the peer sends with a structured error that is not a confirmation request (dml-confirmation-host.ts). */
const PEER_FAILURE_MESSAGE = 'E2E peer: the statement failed while the request was being cancelled.';

/**
 * Cancels a request the peer is holding, checks the surface says at once that it is cancelling
 * without stating an outcome, and that it settles on `finalText` only after the peer's answer.
 *
 * vscode-jsonrpc sends `$/cancelRequest` and keeps the request pending until a response arrives;
 * the peer answers only HOLD_AFTER_CANCEL_MS later, with a structured error. If the client (or the
 * product) rejected the request locally at cancel time, `finalText` would already be on screen
 * while the peer is still holding its answer, and this check fails.
 */
async function expectSettlesOnlyAfterDeliveredError(
    run: SurfaceRun, peer: DmlPeer, mark: number, heldId: PeerLogEntry['id'], finalText: string, testInfo: TestInfo,
): Promise<void> {
    const clickedAt = Date.now();
    await run.cancel();
    await expect.poll(() => cancelReceipt(peer, mark, heldId) !== undefined,
        { timeout: 10_000, message: 'the peer received no $/cancelRequest for the held request' }).toBe(true);
    const cancelledAt = cancelReceipt(peer, mark, heldId)?.at ?? 0;
    observe(testInfo, 'transport sent $/cancelRequest for the held request (ms after click)', cancelledAt - clickedAt);

    // Look at the surface in the middle of the window in which the peer still holds its answer.
    const midWindow = cancelledAt + HOLD_AFTER_CANCEL_MS / 2;
    const wait = midWindow - Date.now();
    if (wait > 0) await new Promise(resolve => setTimeout(resolve, wait));
    const pending = await run.outcome();
    const answeredEarly = errorAnswer(peer, mark, heldId);
    observe(testInfo, 'surface while the peer still holds its answer', pending);
    expect(answeredEarly, 'the pending check must happen before the peer answers; the window was missed').toBeUndefined();
    expect(pending, 'the surface settled before the peer answered: the cancel was resolved locally, not by the delivered error')
        .not.toContain(finalText);
    expect(pending, 'the surface did not say at once that the cancel was sent').toContain(CANCEL_PENDING_TEXT);
    for (const outcome of ['Query cancelled', 'No records were changed', 'records may already have been changed']) {
        expect(pending, 'an outcome was stated before the daemon answered').not.toContain(outcome);
    }

    await expect.poll(() => errorAnswer(peer, mark, heldId) !== undefined,
        { timeout: HOLD_AFTER_CANCEL_MS + 10_000, message: 'the peer never answered the held request' }).toBe(true);
    const answeredAt = errorAnswer(peer, mark, heldId)?.at ?? 0;
    await expect.poll(() => run.outcome(), { timeout: 15_000 }).toContain(finalText);
    observe(testInfo, 'surface settled after the structured error was written (ms, upper bound)', Date.now() - answeredAt);
    observe(testInfo, 'peer held the answer after $/cancelRequest (ms)', answeredAt - cancelledAt);
    expect(answeredAt - cancelledAt).toBeGreaterThanOrEqual(HOLD_AFTER_CANCEL_MS - 50);
}

// ── Tests ────────────────────────────────────────────────────────────────────

test.beforeEach(async ({ page, dmlPeer }) => {
    writePeerControl(dmlPeer.stateDir, {});
    await resetWorkbench(page, (observe, message) => expect.poll(observe, { message }).toBe(true));
});

test('case 5: VS Code version displayed by Help: About matches the running host', async ({ page, vscodeApp }, testInfo) => {
    const used = await vscodeApp.evaluate(({ app }) => app.getVersion()) as string;
    await runCommand(page, 'Help: About');
    const about = await readDialog(page);
    const displayed = /Version:\s*(\S+)/.exec(about.detail)?.[1] ?? /Version:\s*(\S+)/.exec(about.title)?.[1];
    observe(testInfo, 'VS Code version (Electron app.getVersion)', used);
    observe(testInfo, 'VS Code version (Help: About)', displayed ?? about.detail);
    expect(displayed).toBe(used);
    await pressOnDialog(page, 'Escape');
});

for (const surface of [dataExplorer, notebook]) {
    test.describe(`${surface.name} DML confirmation`, () => {
        test(`case 1 + 5 (${surface.name}): short statement safe default, Enter reviews, Escape and Cancel decline, Execute Anyway is the positive control`, async ({ page, vscodeApp, dmlPeer }, testInfo) => {
            test.setTimeout(240_000);
            const session = await surface.open(page, vscodeApp, dmlPeer, testInfo);
            // The editor may still show the previous UPDATE when History closes. Check what
            // reached the peer for this opening before answering the confirmation dialog.
            const runShort = async (action: 'Enter' | 'Escape' | 'Cancel' | 'Execute') => {
                const mark = lastSeq(dmlPeer);
                const sql = surface === dataExplorer ? shortSql(action) : SHORT_SQL;
                const run = await session.run(sql);
                const dialog = await readDialog(page);
                if (surface === dataExplorer) {
                    const received = sqlRequests(dmlPeer, mark).map(entry => ({
                        sql: requestDto(entry.params).sql,
                        confirmed: isConfirmedSql(entry),
                    }));
                    observe(testInfo, `History request before ${action}`, received);
                    expect(received, 'History must load the selected statement').toEqual([{ sql, confirmed: false }]);
                }
                return { mark, run, dialog };
            };

            const review = await runShort('Enter');
            const first = review.dialog;
            observe(testInfo, 'short statement dialog', first);
            expect(first.buttons.map(button => button.label)).toEqual(expect.arrayContaining([SHOW, EXECUTE]));
            expectSafeDefault(first, testInfo, false);
            // Real Enter: the default button is the safe one, so the statement opens for review.
            await expectEnterOpensReview(page, dmlPeer, review.mark, testInfo);
            await quickRows(page).filter({ hasText: /^\s*Cancel/ }).first().click();
            await expect.poll(() => review.run.outcome(), { timeout: 15_000 }).toContain('cancelled at the review step');
            await page.waitForTimeout(1_000);
            const afterEnter = dispatches(dmlPeer, review.mark);
            observe(testInfo, 'dispatches after Enter and a cancelled review', afterEnter);
            expect(afterEnter).toEqual({ unconfirmed: 1, confirmed: 0, cancelRequests: 0 });

            // Real Escape declines.
            const escape = await runShort('Escape');
            expectSafeDefault(escape.dialog, testInfo, false);
            await expectEscapeDeclines(page, escape.run, dmlPeer, escape.mark, testInfo);

            // Cancel declines.
            const cancel = await runShort('Cancel');
            await clickDialogButton(page, 'Cancel');
            await expect.poll(() => cancel.run.outcome(), { timeout: 15_000 }).toContain('DML confirmation was declined');
            await page.waitForTimeout(1_000);
            const declined = dispatches(dmlPeer, cancel.mark);
            observe(testInfo, 'dispatches after Cancel', declined);
            expect(declined).toEqual({ unconfirmed: 1, confirmed: 0, cancelRequests: 0 });

            // Positive control: the same observer sees the one confirmed write when the user confirms.
            const execute = await runShort('Execute');
            await clickDialogButton(page, EXECUTE);
            await expect.poll(() => dispatches(dmlPeer, execute.mark).confirmed, { timeout: 15_000 }).toBe(1);
            const confirmedRequest = requestDto(sqlRequests(dmlPeer, execute.mark).find(isConfirmedSql)?.params);
            const control = readControl(dmlPeer.stateDir);
            observe(testInfo, 'positive control confirmed request', confirmedRequest);
            expect(confirmedRequest.sql).toBe(await sentSql(dmlPeer, execute.mark));
            expect(confirmedRequest.environmentUrl).toBe(control.environmentUrl);
            expect(confirmedRequest.profileIdentity).toBe(control.profileIdentity);
            await expect.poll(() => execute.run.outcome(), { timeout: 15_000 }).toContain('affected_rows');
            observe(testInfo, 'positive control outcome', await execute.run.outcome());
            expect(dispatches(dmlPeer, execute.mark)).toEqual({ unconfirmed: 1, confirmed: 1, cancelRequests: 0 });
        });

        test(`case 1 + 2 (${surface.name}): long statement offers no Execute Anyway before the full text, Enter reviews, review prompt persists, nothing runs before review`, async ({ page, vscodeApp, dmlPeer }, testInfo) => {
            test.setTimeout(240_000);
            const session = await surface.open(page, vscodeApp, dmlPeer, testInfo);
            let mark = lastSeq(dmlPeer);
            let run = await session.run(LONG_SQL);
            const sent = await sentSql(dmlPeer, mark);
            observe(testInfo, 'sent statement equals the intended text', sent === LONG_SQL);
            const review = await readDialog(page);
            observe(testInfo, 'long statement first dialog', review);
            const firstLabels = review.buttons.map(button => button.label);
            expect(firstLabels).toContain(SHOW);
            expect(firstLabels).not.toContain(EXECUTE);
            expect(review.detail).toContain('END_MARKER');
            expect(review.detail).not.toContain('MIDDLE_MARKER');
            expectSafeDefault(review, testInfo, true);

            // Real Enter on the first dialog opens the full statement and the review prompt.
            await expectEnterOpensReview(page, dmlPeer, mark, testInfo);
            await expect(quickInput(page)).toBeVisible();
            observe(testInfo, 'review prompt title', await quickInput(page).locator('.quick-input-title').innerText());

            // Focus moves to the opened statement; the review prompt must stay until answered.
            await focusEditor(page.locator('.editor-group-container').nth(1).locator('.monaco-editor').first());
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
            expectSafeDefault(confirm, testInfo, false);
            // Real Enter on the dialog that now offers Execute Anyway still takes the safe path.
            await expectEnterOpensReview(page, dmlPeer, mark, testInfo);
            await quickRows(page).filter({ hasText: CONTINUE }).first().click();
            await readDialog(page);
            await clickDialogButton(page, 'Cancel');
            await expect.poll(() => run.outcome(), { timeout: 15_000 }).toContain('No records were changed');
            await page.waitForTimeout(1_000);
            const counts = dispatches(dmlPeer, mark);
            observe(testInfo, 'dispatches', counts);
            expect(counts).toEqual({ unconfirmed: 1, confirmed: 0, cancelRequests: 0 });

            // Positive control for the long statement: the one confirmed request reaches the peer
            // only after the full statement was opened and the review prompt was shown.
            mark = lastSeq(dmlPeer);
            run = await session.run(LONG_SQL);
            const gate = await readDialog(page);
            expect(gate.buttons.map(button => button.label)).not.toContain(EXECUTE);
            await expectEnterOpensReview(page, dmlPeer, mark, testInfo);
            const reviewShownAt = Date.now();
            expect(dispatches(dmlPeer, mark).confirmed, 'no confirmed request before the review step').toBe(0);
            await quickRows(page).filter({ hasText: CONTINUE }).first().click();
            await readDialog(page);
            await clickDialogButton(page, EXECUTE);
            await expect.poll(() => dispatches(dmlPeer, mark).confirmed, { timeout: 15_000 }).toBe(1);
            const confirmedEntry = sqlRequests(dmlPeer, mark).find(isConfirmedSql);
            observe(testInfo, 'long positive control: confirmed request arrived after the review prompt was shown (ms)',
                (confirmedEntry?.at ?? 0) - reviewShownAt);
            expect(confirmedEntry?.at ?? 0, 'the confirmed request must arrive after the review step').toBeGreaterThan(reviewShownAt);
            expect(requestDto(confirmedEntry?.params).sql).toBe(await sentSql(dmlPeer, mark));
            await expect.poll(() => run.outcome(), { timeout: 15_000 }).toContain('affected_rows');
            const positive = dispatches(dmlPeer, mark);
            observe(testInfo, 'long positive control dispatches', positive);
            expect(positive).toEqual({ unconfirmed: 1, confirmed: 1, cancelRequests: 0 });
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
            // The statement half of the case is checked unconditionally: if the surface dropped or
            // normalised a character before sending, the case fails rather than skipping the check.
            // The environment line carries the same markers, so the statement's rendering is checked
            // only in the statement part of the detail (from its "Statement:" line on), and by the
            // marker attached to the statement's own word.
            expect(dialog.detail, 'the dialog must name the target with visible markers').toContain(`Environment: ${SPECIAL_ENVIRONMENT_VISIBLE}`);
            const statementStart = dialog.detail.search(/^Statement:/m);
            const statementPart = statementStart < 0 ? '' : dialog.detail.slice(statementStart);
            observe(testInfo, 'statement part of the dialog detail', statementPart);
            expect(statementStart, 'the dialog detail must have a "Statement:" section').toBeGreaterThanOrEqual(0);
            expect(statementPart, 'the statement part must not repeat the environment name').not.toContain(SPECIAL_ENVIRONMENT_VISIBLE);
            for (const [char, marker, fragment] of SPECIAL_STATEMENT_CHARS) {
                expect.soft(sent, `the ${surface.name} must send the statement with ${marker} intact`).toContain(char);
                expect.soft(statementPart, `the dialog must show ${fragment} in the statement`).toContain(fragment);
            }
            expect.soft(sent, 'the sent statement must equal the statement the user entered').toBe(SPECIAL_SQL);

            await clickDialogButton(page, SHOW);
            await answerUnusualLineTerminators(page, testInfo);
            await expect(quickInput(page)).toBeVisible();
            const reviewTitle = await quickInput(page).locator('.quick-input-title').innerText();
            observe(testInfo, 'review prompt title rendering', reviewTitle);
            expect(reviewTitle).not.toMatch(RAW_HIDDEN);
            expect(reviewTitle).toContain(SPECIAL_ENVIRONMENT_VISIBLE);
            await focusEditor(page.locator('.editor-group-container').nth(1).locator('.monaco-editor').first());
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
            // Synthetic: the modal overlay blocks pointer input, so no user can click the cancel
            // control here. Its DOM click event exercises the abort path, not a user action.
            await run.cancelSynthetic();
            await expect.poll(() => run.outcome(), { timeout: 15_000 }).toContain('No records were changed');
            observe(testInfo, 'outcome after abort', await run.outcome());
            await page.waitForTimeout(1_000);
            const modalStillOpen = await dialogBox(page).isVisible();
            observe(testInfo, 'warning modal still on screen after abort', modalStillOpen);
            if (modalStillOpen) {
                recordKnownIssue(testInfo, '#1663',
                    `the abandoned DML warning modal stays on screen after the abort in the ${surface.name} (recorded, not asserted as correct)`);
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
            const pointerReachable = await run.cancelReachable();
            observe(testInfo, 'cancel control reachable by a pointer while the review prompt is open', pointerReachable);
            // The branch depends on the window width. At CI's 1920x1080 screen the Data Explorer
            // Cancel button is reachable and gets a real click; in the narrower default local
            // window VS Code places the review prompt over it, so the fallback runs. The fallback's
            // `finding` line records VS Code's prompt placement at that width, not a product defect.
            if (pointerReachable) {
                await run.cancel();
            } else {
                recordFinding(testInfo, `the review prompt is drawn over the ${surface.name} cancel control, so a pointer click cannot reach it `
                    + 'while the review is open; the abort path is exercised with a synthetic DOM click instead');
                await run.cancelSynthetic();
            }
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
                unconfirmed: { kind: 'holdUntilCancelThenError', delayMs: HOLD_AFTER_CANCEL_MS, errorCode: 'Query.DmlConfirmationRequired', confirmationRequired: true },
            });
            const session = await surface.open(page, vscodeApp, dmlPeer, testInfo);
            const mark = lastSeq(dmlPeer);
            const run = await session.run(SHORT_SQL);
            await expect.poll(() => since(dmlPeer, mark).some(entry => entry.note === 'held until $/cancelRequest'), { timeout: 30_000 }).toBe(true);
            const heldId = since(dmlPeer, mark).find(entry => entry.note === 'held until $/cancelRequest')?.id;
            await expectSettlesOnlyAfterDeliveredError(run, dmlPeer, mark, heldId, 'Query cancelled', testInfo);
            const outcome = await run.outcome();
            observe(testInfo, 'surface after the structured error', outcome);
            // The delivered error asks for confirmation; a cancelled request must not open the modal.
            await page.waitForTimeout(1_000);
            await expect(dialogBox(page)).toBeHidden();
            const counts = dispatches(dmlPeer, mark);
            observe(testInfo, 'dispatches', counts);
            expect(counts).toEqual({ unconfirmed: 1, confirmed: 0, cancelRequests: 1 });
        });

        test(`case 4b (${surface.name}): structured error answers a confirmed request the client is cancelling`, async ({ page, vscodeApp, dmlPeer }, testInfo) => {
            updateControl(dmlPeer, {
                confirmed: { kind: 'holdUntilCancelThenError', delayMs: HOLD_AFTER_CANCEL_MS, errorCode: 'Query.ExecutionFailed', confirmationRequired: false },
            });
            const session = await surface.open(page, vscodeApp, dmlPeer, testInfo);
            const mark = lastSeq(dmlPeer);
            const run = await session.run(SHORT_SQL);
            await readDialog(page);
            await clickDialogButton(page, EXECUTE);
            await expect.poll(() => dispatches(dmlPeer, mark).confirmed, { timeout: 15_000 }).toBe(1);
            const heldId = sqlRequests(dmlPeer, mark).find(isConfirmedSql)?.id;
            await expectSettlesOnlyAfterDeliveredError(run, dmlPeer, mark, heldId, 'records may already have been changed', testInfo);
            const outcome = await run.outcome();
            observe(testInfo, 'surface after the structured error', outcome);
            expect(outcome).not.toContain('No records were changed');
            // The delivered error is read: its code and message are shown with the final text.
            expect(outcome).toContain(`Daemon (Query.ExecutionFailed): ${PEER_FAILURE_MESSAGE}`);
            const counts = dispatches(dmlPeer, mark);
            observe(testInfo, 'dispatches', counts);
            expect(counts).toEqual({ unconfirmed: 1, confirmed: 1, cancelRequests: 1 });
        });

        test(`case 4c (${surface.name}): rejected-before-execution error answers a confirmed request the client is cancelling`, async ({ page, vscodeApp, dmlPeer }, testInfo) => {
            updateControl(dmlPeer, {
                confirmed: { kind: 'holdUntilCancelThenError', delayMs: HOLD_AFTER_CANCEL_MS, errorCode: 'Query.ParseError', confirmationRequired: false },
            });
            const session = await surface.open(page, vscodeApp, dmlPeer, testInfo);
            const mark = lastSeq(dmlPeer);
            const run = await session.run(SHORT_SQL);
            await readDialog(page);
            await clickDialogButton(page, EXECUTE);
            await expect.poll(() => dispatches(dmlPeer, mark).confirmed, { timeout: 15_000 }).toBe(1);
            const heldId = sqlRequests(dmlPeer, mark).find(isConfirmedSql)?.id;
            await expectSettlesOnlyAfterDeliveredError(run, dmlPeer, mark, heldId, 'The daemon rejected the confirmed statement before running it.', testInfo);
            const outcome = await run.outcome();
            observe(testInfo, 'surface after the structured error', outcome);
            expect(outcome).toContain(`Daemon (Query.ParseError): ${PEER_FAILURE_MESSAGE}`);
            expect(outcome).not.toContain('records may');
            const counts = dispatches(dmlPeer, mark);
            observe(testInfo, 'dispatches', counts);
            expect(counts).toEqual({ unconfirmed: 1, confirmed: 1, cancelRequests: 1 });
        });
    });
}
