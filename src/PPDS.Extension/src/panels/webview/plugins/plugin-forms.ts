/**
 * The Plugins panel's form dialog: one at a time, open until the service accepts the write
 * (plugin-form-session.ts). Each form fills the dialog and returns how to read a write from it.
 */
import type { FormResult, PluginDetailTarget, PluginWrite, PluginWriteMessage } from '../shared/plugin-messages.js';
import { PluginFormSession, type FormSource, type FormState } from '../shared/plugin-form-session.js';
import { sameTarget } from '../shared/plugin-nodes.js';

import { button } from './form-controls.js';

/** Reads the write to send from the form. It throws, with what to correct, when the form is not complete. */
export type ReadForm = () => PluginWrite | Promise<PluginWrite>;

export interface FormDefinition {
    title: string;
    submitLabel: string;
    source: FormSource;
    /** Adds the form's fields and returns how to read them. */
    fill(content: HTMLElement): ReadForm;
}

export class PluginForms {
    private open: { session: PluginFormSession; dialog: HTMLElement; opener: Element | null } | undefined;

    constructor(private readonly post: (message: PluginWriteMessage) => void) {}

    get isOpen(): boolean {
        return this.open !== undefined;
    }

    /** Opens a form. Nothing happens while another one is open. */
    show(definition: FormDefinition): void {
        if (this.open) return;

        const overlay = document.createElement('div');
        overlay.className = 'modal-overlay';
        const modal = document.createElement('div');
        modal.className = 'modal-dialog';
        modal.setAttribute('role', 'dialog');
        modal.setAttribute('aria-modal', 'true');
        modal.setAttribute('aria-label', definition.title);

        const header = document.createElement('div');
        header.className = 'modal-header';
        const title = document.createElement('h3');
        title.textContent = definition.title;
        const closeButton = document.createElement('button');
        closeButton.type = 'button';
        closeButton.className = 'modal-close';
        closeButton.textContent = '\u00D7';
        closeButton.setAttribute('aria-label', 'Close');
        closeButton.addEventListener('click', () => this.dismiss());
        header.append(title, closeButton);

        const content = document.createElement('div');
        content.className = 'modal-content';
        // A disabled fieldset disables everything in it, and leaves each field's own state as it was.
        const fields = document.createElement('fieldset');
        fields.className = 'form-fields';
        const read = definition.fill(fields);

        const message = document.createElement('p');
        message.className = 'form-message';
        message.setAttribute('role', 'alert');

        const actions = document.createElement('div');
        actions.className = 'form-actions';
        const submit = button(definition.submitLabel, 'primary', () => void session.submit(read));
        const cancel = button('Cancel', 'secondary', () => this.dismiss());
        actions.append(submit, cancel);
        content.appendChild(fields);

        const footer = document.createElement('div');
        footer.className = 'modal-footer';
        footer.append(message, actions);
        modal.append(header, content, footer);
        overlay.appendChild(modal);

        const session = new PluginFormSession(definition.source, {
            setState: (state: FormState) => {
                fields.disabled = state !== 'ready';
                submit.disabled = state !== 'ready';
                submit.textContent = state === 'busy' ? 'Working\u2026' : definition.submitLabel;
                cancel.disabled = state === 'busy';
                closeButton.disabled = state === 'busy';
            },
            showMessage: text => { message.textContent = text; },
            close: () => this.close(),
        }, this.post);

        this.open = { session, dialog: overlay, opener: document.activeElement };
        document.body.appendChild(overlay);
        fields.querySelector<HTMLElement>('input:not(:disabled), select:not(:disabled), textarea:not(:disabled)')?.focus();
    }

    /** Closes the form as the person asked, unless its write is on its way. */
    dismiss(): void {
        if (!this.open?.session.isBusy) this.close();
    }

    /** Closes the form when it was opened for another environment or profile. */
    closeUnless(target: PluginDetailTarget | null): void {
        if (this.open && !sameTarget(this.open.session.source.target, target)) this.close();
    }

    /** Applies a write's result to the open form. Returns whether it was that form's. */
    settle(result: FormResult): boolean {
        return this.open?.session.settle(result) ?? false;
    }

    private close(): void {
        if (!this.open) return;
        const { session, dialog, opener } = this.open;
        this.open = undefined;
        session.abandon();
        dialog.remove();
        if (opener instanceof HTMLElement && opener.isConnected) opener.focus();
    }
}
