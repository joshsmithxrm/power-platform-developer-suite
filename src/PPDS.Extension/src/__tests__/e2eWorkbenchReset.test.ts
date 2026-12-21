import { describe, expect, it } from 'vitest';

import {
    DIALOG,
    DIALOG_BUTTONS,
    EDITOR_TABS,
    QUICK_INPUT,
    QUICK_INPUT_FIELD,
    QUICK_INPUT_FOCUSED_FIELD,
    resetWorkbench,
    type ResetLocator,
    type ResetPage,
    type WaitUntil,
} from '../../e2e/workbench-reset.js';

const PALETTE_ROWS = '.quick-input-widget .monaco-list-row';
const CLOSE_ALL = 'View: Close All Editors';
/** Observations allowed before a wait gives up. The fake advances one step per observation; no clock is involved. */
const MAX_OBSERVATIONS = 20;

interface FakeLocator extends ResetLocator {
    fill(text: string): Promise<void>;
    filter(options: { hasText: RegExp }): FakeLocator;
    first(): FakeLocator;
}

interface FakePage extends ResetPage {
    locator(selector: string): FakeLocator;
}

type Reset = (page: FakePage, waitUntil: WaitUntil) => Promise<void>;

interface FakeEditor {
    readonly title: string;
    /** Closing asks about unsaved changes first. */
    readonly dirty?: boolean;
    /** Closing has no effect. */
    readonly stuck?: boolean;
    /** Closing opens a modal with these buttons instead. */
    readonly modalOnClose?: readonly string[];
    /** A quick input opens once the editor has closed. */
    readonly quickInputOnClose?: boolean;
}

interface FakeDialog {
    readonly buttons: readonly string[];
    readonly onAnswer?: (label: string) => void;
}

/** `inert`: still drawn, but closing, so it takes neither focus nor text. */
type QuickInputState = 'hidden' | 'focused' | 'unfocused' | 'inert';

interface InitialState {
    readonly editors?: readonly FakeEditor[];
    readonly dialogs?: readonly (readonly string[])[];
    readonly quickInput?: QuickInputState;
    /** The quick input stays open when it loses focus, as the DML review prompt does. */
    readonly quickInputPersists?: boolean;
    /** Focus moves from the previous test's last action that have not landed yet. */
    readonly pendingFocusMoves?: number;
}

function fakeLocator(parts: Partial<FakeLocator>): FakeLocator {
    const unsupported = (): never => {
        throw new Error('The fake workbench does not support this locator call.');
    };
    const locator: FakeLocator = {
        allInnerTexts: unsupported,
        click: unsupported,
        count: unsupported,
        fill: unsupported,
        filter: unsupported,
        first: () => locator,
        focus: unsupported,
        isVisible: unsupported,
        ...parts,
    };
    return locator;
}

/** Ordered state of one VS Code window. Effects of an action land on later steps, never at once. */
class FakeWorkbench {
    /** Every key with where it landed, every dialog answer and every close request, in order. */
    public readonly log: string[] = [];
    public readonly page: FakePage;
    public quickInput: QuickInputState;
    private editors: FakeEditor[];
    private readonly dialogs: FakeDialog[];
    private readonly effects: (() => void)[] = [];
    private quickInputPersists: boolean;
    private pendingFocusMoves: number;

    public constructor(initial: InitialState = {}) {
        this.editors = [...initial.editors ?? []];
        this.dialogs = (initial.dialogs ?? []).map(buttons => ({ buttons }));
        this.quickInput = initial.quickInput ?? 'hidden';
        this.quickInputPersists = initial.quickInputPersists ?? false;
        this.pendingFocusMoves = initial.pendingFocusMoves ?? 0;
        this.page = {
            keyboard: { press: async key => this.press(key) },
            locator: selector => this.locator(selector),
        };
    }

    public get openEditors(): string[] {
        return this.editors.map(editor => editor.title);
    }

    public get dialogOpen(): boolean {
        return this.dialogs.length > 0;
    }

    public readonly waitUntil: WaitUntil = async (observe, message) => {
        for (let observation = 0; observation < MAX_OBSERVATIONS; observation += 1) {
            if (await observe()) return;
            this.step();
        }
        throw new Error(message);
    };

    private step(): void {
        this.effects.shift()?.();
        if (this.quickInput === 'inert') {
            this.quickInput = 'hidden';
        } else if (this.quickInput === 'focused' && this.pendingFocusMoves > 0) {
            this.pendingFocusMoves -= 1;
            this.quickInput = this.quickInputPersists ? 'unfocused' : 'inert';
        }
    }

    private press(key: string): void {
        const target = this.dialogOpen ? 'dialog' : this.quickInput === 'focused' ? 'quick input' : 'workbench';
        this.log.push(`key ${key} -> ${target}`);
        if (key === 'Escape' && target === 'quick input') this.quickInput = 'hidden';
        if (key === 'Control+Shift+KeyP' && target === 'workbench') this.quickInput = 'focused';
    }

    private requestClose(editor: FakeEditor): void {
        this.log.push(`close ${editor.title}`);
        const remove = (): void => {
            this.editors = this.editors.filter(candidate => candidate !== editor);
            if (editor.quickInputOnClose) {
                this.quickInput = 'unfocused';
                this.quickInputPersists = true;
            }
        };
        if (editor.stuck) return;
        const { modalOnClose } = editor;
        if (modalOnClose) {
            this.effects.push(() => this.dialogs.push({ buttons: modalOnClose }));
        } else if (editor.dirty) {
            this.effects.push(() => this.dialogs.push({
                buttons: ['Save', "Don't Save", 'Cancel'],
                onAnswer: label => {
                    if (label === "Don't Save") this.effects.push(remove);
                },
            }));
        } else {
            this.effects.push(remove);
        }
    }

    private answer(label: string): void {
        this.log.push(`answer ${label}`);
        this.dialogs.shift()?.onAnswer?.(label);
    }

    private async fill(): Promise<void> {
        const seen = new Set<string>();
        for (let observation = 0; observation < MAX_OBSERVATIONS; observation += 1) {
            this.step();
            if (this.quickInput === 'focused') return;
            seen.add(this.quickInput);
        }
        throw new Error(`fill timed out: the input was ${[...seen].join(', then ')}`);
    }

    private locator(selector: string): FakeLocator {
        switch (selector) {
            case DIALOG:
                return fakeLocator({ isVisible: async () => this.dialogOpen });
            case DIALOG_BUTTONS:
                return fakeLocator({
                    allInnerTexts: async () => [...this.dialogs[0]?.buttons ?? []],
                    filter: ({ hasText }) => fakeLocator({
                        click: async () => {
                            const label = this.dialogs[0]?.buttons.find(button => hasText.test(button));
                            if (label === undefined) throw new Error(`No dialog button matches ${String(hasText)}.`);
                            this.answer(label);
                        },
                    }),
                });
            case QUICK_INPUT:
                return fakeLocator({ isVisible: async () => this.quickInput !== 'hidden' });
            case QUICK_INPUT_FIELD:
                return fakeLocator({
                    fill: async () => this.fill(),
                    focus: async () => {
                        if (this.quickInput === 'unfocused') this.quickInput = 'focused';
                    },
                    isVisible: async () => this.quickInput !== 'hidden',
                });
            case QUICK_INPUT_FOCUSED_FIELD:
                return fakeLocator({ count: async () => this.quickInput === 'focused' ? 1 : 0 });
            case PALETTE_ROWS:
                return fakeLocator({
                    filter: () => fakeLocator({
                        click: async () => {
                            this.quickInput = 'hidden';
                            this.editors = [];
                        },
                    }),
                });
            case EDITOR_TABS:
                return fakeLocator({
                    allInnerTexts: async () => this.openEditors,
                    click: async options => {
                        if (this.dialogOpen) throw new Error('A modal dialog intercepts the click.');
                        if (options?.button === 'middle') this.requestClose(this.editors[0]);
                    },
                    count: async () => this.editors.length,
                });
            default:
                throw new Error(`The fake workbench does not know the selector ${selector}`);
        }
    }
}

/** The reset as it was before the fix, up to the step that failed in CI: it depends on the palette keeping focus. */
const paletteReset: Reset = async (page, waitUntil) => {
    await page.keyboard.press('Escape');
    await page.keyboard.press('Control+Shift+KeyP');
    const input = page.locator(QUICK_INPUT_FIELD);
    await waitUntil(() => input.isVisible(), 'the palette did not open');
    await input.fill(`>${CLOSE_ALL}`);
    await page.locator(PALETTE_ROWS).filter({ hasText: new RegExp(CLOSE_ALL) }).first().click();
};

/** Red control: assign `paletteReset` here and the "closes the previous editors" test must fail. */
const reset: Reset = resetWorkbench;

/** What case 1+5 leaves behind in the Data Explorer, in tab order. */
const PREVIOUS_EDITORS: readonly FakeEditor[] = [{ title: 'Data Explorer' }, { title: 'DML to confirm' }];

function expectEmpty(workbench: FakeWorkbench): void {
    expect(workbench.openEditors).toEqual([]);
    expect(workbench.quickInput).toBe('hidden');
    expect(workbench.dialogOpen).toBe(false);
}

describe('E2E workbench reset', () => {
    it('closes the previous editors while a focus move from the last action is still pending', async () => {
        const workbench = new FakeWorkbench({ editors: PREVIOUS_EDITORS, pendingFocusMoves: 1 });

        await reset(workbench.page, workbench.waitUntil);

        expectEmpty(workbench);
        expect(workbench.log).toEqual(['close Data Explorer', 'close DML to confirm']);
    });

    it('negative control: the palette-based reset fails from that same state and leaves both editors open', async () => {
        const workbench = new FakeWorkbench({ editors: PREVIOUS_EDITORS, pendingFocusMoves: 1 });

        await expect(paletteReset(workbench.page, workbench.waitUntil)).rejects.toThrow('the input was inert, then hidden');

        expect(workbench.openEditors).toEqual(['Data Explorer', 'DML to confirm']);
        expect(workbench.quickInput).toBe('hidden');
    });

    it('negative control: the palette-based reset works in the fake when no focus move is pending', async () => {
        const workbench = new FakeWorkbench({ editors: PREVIOUS_EDITORS });

        await paletteReset(workbench.page, workbench.waitUntil);

        expectEmpty(workbench);
    });

    it('sends nothing to a workbench that is already empty', async () => {
        const workbench = new FakeWorkbench();

        await reset(workbench.page, workbench.waitUntil);

        expectEmpty(workbench);
        expect(workbench.log).toEqual([]);
    });

    it('waits for an inert quick input to go away without sending it a key', async () => {
        const workbench = new FakeWorkbench({ editors: PREVIOUS_EDITORS, quickInput: 'inert' });

        await reset(workbench.page, workbench.waitUntil);

        expectEmpty(workbench);
        expect(workbench.log).toEqual(['close Data Explorer', 'close DML to confirm']);
    });

    it('sends Escape to a leftover review prompt only once the prompt holds focus again', async () => {
        const workbench = new FakeWorkbench({
            editors: PREVIOUS_EDITORS, quickInput: 'unfocused', quickInputPersists: true, pendingFocusMoves: 1,
        });

        await reset(workbench.page, workbench.waitUntil);

        expectEmpty(workbench);
        expect(workbench.log).toEqual(['key Escape -> quick input', 'close Data Explorer', 'close DML to confirm']);
    });

    it('discards unsaved changes through the save prompt', async () => {
        const workbench = new FakeWorkbench({ editors: [{ title: 'Untitled-1.ppdsnb', dirty: true }, { title: 'DML to confirm' }] });

        await reset(workbench.page, workbench.waitUntil);

        expectEmpty(workbench);
        expect(workbench.log).toEqual(['close Untitled-1.ppdsnb', "answer Don't Save", 'close DML to confirm']);
    });

    it('declines a leftover DML confirmation and acknowledges the dialog queued behind it', async () => {
        const workbench = new FakeWorkbench({
            editors: PREVIOUS_EDITORS,
            dialogs: [['Execute Anyway', 'Cancel', 'Show Full Statement'], ['Copy', 'OK']],
        });

        await reset(workbench.page, workbench.waitUntil);

        expectEmpty(workbench);
        expect(workbench.log).toEqual(['answer Cancel', 'answer OK', 'close Data Explorer', 'close DML to confirm']);
    });

    it('fails on a leftover dialog it does not recognise, without answering it or closing editors', async () => {
        const workbench = new FakeWorkbench({ editors: PREVIOUS_EDITORS, dialogs: [['Restart Now', 'Later']] });

        await expect(reset(workbench.page, workbench.waitUntil)).rejects.toThrow('unexpected dialog with buttons [Restart Now, Later]');

        expect(workbench.log).toEqual([]);
        expect(workbench.dialogOpen).toBe(true);
        expect(workbench.openEditors).toEqual(['Data Explorer', 'DML to confirm']);
    });

    it('fails on a DML confirmation that opens while editors are closing, without answering it', async () => {
        const workbench = new FakeWorkbench({
            editors: [{ title: 'Data Explorer', modalOnClose: ['Execute Anyway', 'Cancel', 'Show Full Statement'] }],
        });

        await expect(reset(workbench.page, workbench.waitUntil)).rejects.toThrow('unexpected dialog with buttons [Execute Anyway');

        expect(workbench.log).toEqual(['close Data Explorer']);
        expect(workbench.dialogOpen).toBe(true);
    });

    it('fails, naming the editor, when an editor stays open', async () => {
        const workbench = new FakeWorkbench({ editors: [{ title: 'Data Explorer' }, { title: 'DML to confirm', stuck: true }] });

        await expect(reset(workbench.page, workbench.waitUntil)).rejects.toThrow('the editor "DML to confirm" did not close');

        expect(workbench.openEditors).toEqual(['DML to confirm']);
    });

    it('fails when a quick input is open after the last editor closed', async () => {
        const workbench = new FakeWorkbench({ editors: [{ title: 'Data Explorer', quickInputOnClose: true }] });

        await expect(reset(workbench.page, workbench.waitUntil)).rejects.toThrow('still open after the reset');
    });
});
