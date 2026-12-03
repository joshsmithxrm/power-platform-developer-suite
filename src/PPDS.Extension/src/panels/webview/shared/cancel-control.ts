/** The parts of the Data Explorer's Cancel control that the cancel state changes. */
export interface CancelControl {
    disabled: boolean;
    textContent: string | null;
}

/** Marks the Cancel control as used (label "Cancelling…", disabled) or restores it. */
export function setCancelling(control: CancelControl, cancelling: boolean): void {
    control.disabled = cancelling;
    control.textContent = cancelling ? 'Cancelling…' : 'Cancel';
}

/** Escape cancels only while a query is executing and its Cancel control has not been used yet. */
export function escapeCancels(isExecuting: boolean, control: CancelControl): boolean {
    return isExecuting && !control.disabled;
}
