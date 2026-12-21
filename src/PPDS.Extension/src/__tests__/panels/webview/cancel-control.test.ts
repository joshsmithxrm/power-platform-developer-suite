import { describe, expect, it } from 'vitest';

import { escapeCancels, setCancelling } from '../../../panels/webview/shared/cancel-control.js';

describe('Data Explorer Cancel control', () => {
    it('shows that it was used while cancelling, and is restored afterwards', () => {
        const control = { disabled: false, textContent: 'Cancel' as string | null };
        setCancelling(control, true);
        expect(control).toEqual({ disabled: true, textContent: 'Cancelling…' });
        setCancelling(control, false);
        expect(control).toEqual({ disabled: false, textContent: 'Cancel' });
    });

    it('lets Escape cancel only while executing and before the Cancel control was used', () => {
        const control = { disabled: false, textContent: 'Cancel' as string | null };
        expect(escapeCancels(false, control)).toBe(false);
        expect(escapeCancels(true, control)).toBe(true);
        setCancelling(control, true);
        expect(escapeCancels(true, control)).toBe(false);
    });
});
