// No browser types here: the extension host uses this file as well.

/**
 * Format an ISO date string into a human-readable local date and time (no seconds).
 * Returns empty string for falsy input; returns the raw string if parsing fails.
 * Example output: "Dec 11, 2025, 4:00 AM"
 */
export function formatDateTime(isoString: string | null | undefined): string {
    return format(isoString);
}

/** As `formatDateTime`, with seconds: "Dec 11, 2025, 4:00:07 AM". */
export function formatDateTimeSeconds(isoString: string | null | undefined): string {
    return format(isoString, { second: '2-digit' });
}

function format(isoString: string | null | undefined, more?: Intl.DateTimeFormatOptions): string {
    if (!isoString) return '';
    try {
        return new Date(isoString).toLocaleString(undefined, {
            year: 'numeric', month: 'short', day: 'numeric',
            hour: '2-digit', minute: '2-digit', ...more,
        });
    } catch {
        return isoString;
    }
}
