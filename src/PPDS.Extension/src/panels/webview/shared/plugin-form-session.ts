/**
 * An open form's exchange with the host. A form stays open until the service accepts the write: it is
 * locked while the write runs, closes on success, and otherwise shows why with everything the person
 * typed still in it.
 *
 * It is separate from the form's elements so the tests can drive it.
 */
import type { FormResult, PluginDetailTarget, PluginWrite, PluginWriteMessage } from './plugin-messages.js';

/** `outdated`: the form can only be closed, because what it was filled from has changed since. */
export type FormState = 'ready' | 'busy' | 'outdated';

export interface FormView {
    setState(state: FormState): void;
    /** Replaces the message in the form; empty clears it. */
    showMessage(text: string): void;
    close(): void;
}

/** What the form was opened for. `editing` is set on an edit form: the record it was filled from. */
export interface FormSource {
    target: PluginDetailTarget;
    editing?: { nodeId: string; seq: number };
}

/** The first request id. A reloaded page starts from a later one, so it never takes an old page's result. */
let lastRequestId = Date.now();

export class PluginFormSession {
    private state: FormState = 'ready';
    private pending: number | undefined;
    private abandoned = false;

    constructor(
        readonly source: FormSource,
        private readonly view: FormView,
        private readonly post: (message: PluginWriteMessage) => void,
    ) {}

    /** Whether the form is being read or its write is on its way, so its outcome is not known yet. */
    get isBusy(): boolean {
        return this.state === 'busy';
    }

    /** Sends the write `build` returns. When it throws, the form shows the error and nothing is sent. */
    async submit(build: () => PluginWrite | Promise<PluginWrite>): Promise<void> {
        if (this.state !== 'ready') return;
        this.view.showMessage('');
        this.setState('busy');
        let write: PluginWrite;
        try {
            write = await build();
        } catch (error) {
            this.view.showMessage(error instanceof Error ? error.message : String(error));
            this.setState('ready');
            return;
        }
        if (this.abandoned) return;
        this.pending = ++lastRequestId;
        this.post({ ...write, requestId: this.pending, target: this.source.target });
    }

    /** The form was closed: a write still being read from it is not sent. */
    abandon(): void {
        this.abandoned = true;
    }

    /** Applies a write's result. Returns whether it was this form's. */
    settle(result: FormResult): boolean {
        if (this.pending === undefined || result.requestId !== this.pending) {
            this.checkOutdated(result.settledSeq);
            return false;
        }
        this.pending = undefined;
        if (result.ok) {
            this.view.close();
        } else {
            this.view.showMessage(result.message ?? '');
            this.setState('ready');
        }
        return true;
    }

    /** Another write ended after this form's record was read, so saving from it could undo that write. */
    private checkOutdated(settledSeq: number | undefined): void {
        const { editing } = this.source;
        if (this.state !== 'ready' || !editing || settledSeq === undefined || editing.seq >= settledSeq) return;
        this.setState('outdated');
        this.view.showMessage('An earlier change was saved after this form opened. Close it and open it again.');
    }

    private setState(state: FormState): void {
        this.state = state;
        this.view.setState(state);
    }
}
