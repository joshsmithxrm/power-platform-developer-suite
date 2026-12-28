// No browser types here: the extension host uses this file as well.
import type { TraceFilterDto } from '../../../types.js';

import { fullTypeName, SLOW_MS, splitTypeName } from './trace-text.js';

export type TraceSince = 'any' | '15m' | '1h' | '6h' | 'today' | '24h';

/** What the list is asked for. The screen opens with none of it. */
export interface TraceFilterView {
    /** Part of the plugin's name. */
    search: string;
    exceptions: boolean;
    slow: boolean;
    since: TraceSince;
    /** The type name as a trace has it. It and `search` replace each other. */
    plugin?: string;
    message?: string;
    table?: string;
    /** The correlation ID that all traces of one operation have. */
    operation?: string;
}

export const NO_FILTER: TraceFilterView = { search: '', exceptions: false, slow: false, since: 'any' };

export const SINCE_LABELS: Readonly<Record<TraceSince, string>> = {
    any: 'Any time', '15m': 'Last 15 minutes', '1h': 'Last hour', '6h': 'Last 6 hours', today: 'Today', '24h': 'Last 24 hours',
};

const MINUTES: Partial<Record<TraceSince, number>> = { '15m': 15, '1h': 60, '6h': 360, '24h': 1440 };

function startOf(since: TraceSince, now: Date): string | undefined {
    if (since === 'today') return new Date(now.getFullYear(), now.getMonth(), now.getDate()).toISOString();
    const minutes = MINUTES[since];
    return minutes === undefined ? undefined : new Date(now.getTime() - minutes * 60_000).toISOString();
}

/** The conditions the daemon gets, or undefined for every trace. Built for each request, so that "Last hour" moves on. */
export function toTraceFilter(view: TraceFilterView, now = new Date()): TraceFilterDto | undefined {
    const startDate = startOf(view.since, now);
    const search = view.search.trim();
    const names = {
        ...(view.plugin && { typeName: fullTypeName(view.plugin) }),
        ...(view.message && { messageName: view.message }),
        ...(view.table && { primaryEntity: view.table }),
    };
    const filter: TraceFilterDto = {
        ...names,
        ...(Object.keys(names).length > 0 && { exactNames: true }),
        ...(search && { typeNameContains: search }),
        ...(view.exceptions && { hasException: true }),
        ...(view.slow && { minDurationMs: SLOW_MS }),
        ...(startDate && { startDate }),
        ...(view.operation && { correlationId: view.operation }),
    };
    return Object.keys(filter).length > 0 ? filter : undefined;
}

/** What the filter keeps, to follow the word "traces". Empty without a filter. */
export function describeFilter(view: TraceFilterView): string {
    const parts = [
        view.exceptions && 'with exceptions',
        view.plugin && `of ${splitTypeName(view.plugin).className}`,
        view.search.trim() && `with "${view.search.trim()}" in the plugin's name`,
        view.message && `for the message ${view.message}`,
        view.table && `on the table ${view.table}`,
        view.operation && 'of one operation',
        view.slow && 'slower than 1 s',
        view.since !== 'any' && (view.since === 'today' ? 'from today' : `from the ${SINCE_LABELS[view.since].toLowerCase()}`),
    ];
    return parts.filter(Boolean).join(', ');
}

/** Why "Delete all that match the filter" is not offered, or undefined when it is. */
export function whyNotDeleteMatching(view: TraceFilterView): string | undefined {
    if (toTraceFilter(view) === undefined) return 'Set a filter first';
    // A delete compares names whole, so that it never removes more than was named.
    return view.search.trim() ? 'Not with a text in the search box: use "Only this plugin"' : undefined;
}
