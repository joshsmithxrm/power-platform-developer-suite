/**
 * Returns the shared VS Code window to an empty workbench between tests: no dialog, no quick
 * input, no editor.
 *
 * Editors are closed with a middle click on their tabs, not through the command palette or a
 * shortcut. Both of those need keyboard focus to stay put after the previous test's last action;
 * a pointer click on a tab does not, cannot run another command, and cannot reach past a modal.
 * The only key sent is Escape, and only while a leftover quick input holds keyboard focus.
 *
 * This module has no Playwright import, so its unit test can drive it with a fake window.
 */

export const DIALOG = '.monaco-dialog-box';
export const DIALOG_BUTTONS = '.monaco-dialog-box .dialog-buttons .monaco-button';
export const QUICK_INPUT = '.quick-input-widget';
export const QUICK_INPUT_FIELD = '.quick-input-widget input';
export const QUICK_INPUT_FOCUSED_FIELD = '.quick-input-widget input:focus';
export const EDITOR_TABS = '.editor-group-container .tab';

/** The part of Playwright's Locator the reset uses. */
export interface ResetLocator {
    allInnerTexts(): Promise<string[]>;
    click(options?: { button?: 'middle' }): Promise<void>;
    count(): Promise<number>;
    filter(options: { hasText: RegExp }): ResetLocator;
    first(): ResetLocator;
    focus(): Promise<void>;
    isVisible(): Promise<boolean>;
}

/** The part of Playwright's Page the reset uses. */
export interface ResetPage {
    readonly keyboard: { press(key: string): Promise<void> };
    locator(selector: string): ResetLocator;
}

/** Repeats `observe` until it returns true; rejects with `message` when the runner's bound is reached. */
export type WaitUntil = (observe: () => Promise<boolean>, message: string) => Promise<void>;

/** Answers that decline or acknowledge a dialog an earlier test left open, in order of preference. */
const DISMISS = ['Cancel', 'Ignore', 'OK'];
/** The only answer given while editors are closing: it identifies VS Code's unsaved-changes prompt. */
const DISCARD = ["Don't Save"];

/**
 * True when no dialog is open. Otherwise clicks the first of `answers` the dialog offers and
 * returns false, so the caller looks again. Throws, touching nothing, when it offers none of them.
 */
async function dialogSettled(page: ResetPage, answers: readonly string[]): Promise<boolean> {
    if (!await page.locator(DIALOG).isVisible()) return true;
    const labels = (await page.locator(DIALOG_BUTTONS).allInnerTexts()).map(label => label.trim());
    if (labels.length === 0) return false; // The dialog closed between the two reads.
    const answer = answers.find(candidate => labels.includes(candidate));
    if (answer === undefined) {
        throw new Error(`Workbench reset: unexpected dialog with buttons [${labels.join(', ')}]; it was not answered.`);
    }
    // Matched by label, never by position: a replaced dialog must not get a click on another button.
    await page.locator(DIALOG_BUTTONS).filter({ hasText: new RegExp(`^\\s*${answer}\\s*$`) }).first().click();
    return false;
}

/** True when no quick input is open. Otherwise moves it one step towards closing and returns false. */
async function quickInputSettled(page: ResetPage): Promise<boolean> {
    if (!await page.locator(QUICK_INPUT).isVisible()) return true;
    if (await page.locator(QUICK_INPUT_FOCUSED_FIELD).count() > 0) await page.keyboard.press('Escape');
    else await page.locator(QUICK_INPUT_FIELD).focus();
    return false;
}

async function closeEditors(page: ResetPage, waitUntil: WaitUntil): Promise<void> {
    const tabs = page.locator(EDITOR_TABS);
    for (let titles = await tabs.allInnerTexts(); titles.length > 0; titles = await tabs.allInnerTexts()) {
        const open = titles.length;
        await tabs.first().click({ button: 'middle' });
        await waitUntil(async () => await dialogSettled(page, DISCARD) && await tabs.count() < open,
            `Workbench reset: the editor "${titles[0].trim()}" did not close`);
    }
}

export async function resetWorkbench(page: ResetPage, waitUntil: WaitUntil): Promise<void> {
    await waitUntil(() => dialogSettled(page, DISMISS), 'Workbench reset: a leftover dialog did not close');
    await waitUntil(() => quickInputSettled(page), 'Workbench reset: a leftover quick input did not close');
    await closeEditors(page, waitUntil);
    await waitUntil(async () => !await page.locator(DIALOG).isVisible()
        && !await page.locator(QUICK_INPUT).isVisible()
        && await page.locator(EDITOR_TABS).count() === 0,
    'Workbench reset: a dialog, quick input or editor is still open after the reset');
}
