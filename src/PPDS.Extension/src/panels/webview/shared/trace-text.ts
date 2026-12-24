// No browser types here: the extension host uses this file as well.

/** The traces the list opens with, what "Load more" adds, and the most rows Dataverse returns to one query. */
export const FIRST_TRACES = 100;
export const MORE_TRACES = 500;
export const MAX_TRACES = 5000;

/** Dataverse stores "Namespace.Class, Assembly, Version=...". The class is what tells two traces apart. */
export function splitTypeName(typeName: string): { className: string; namespace: string } {
    // A generic type has its own commas and dots between brackets.
    const type = typeName.split(/[,[]/)[0].trim();
    const dot = type.lastIndexOf('.');
    return { className: type.slice(dot + 1) || typeName, namespace: dot > 0 ? type.slice(0, dot) : '' };
}

export interface TraceCount {
    /** The rows that were read. */
    loaded: number;
    /** The traces Dataverse counts. The daemon gives the number of rows when the count failed. */
    total: number;
    /** The most rows that were asked for. */
    limit: number;
    /** Whether a filter limits what was asked for. */
    filtered: boolean;
}

/** Whether there are, or may be, older traces than the rows that were read. */
export function hasOlder({ loaded, total, limit }: TraceCount): boolean {
    return total > loaded || loaded >= limit;
}

export function canLoadMore(count: TraceCount): boolean {
    return count.limit < MAX_TRACES && hasOlder(count);
}

/** The count under the list. `found`: the rows that match the search, which looks only in the rows that were read. */
export function traceCountText(count: TraceCount, found?: number): string {
    const { loaded, total, filtered } = count;
    if (loaded === 0) return filtered ? 'No traces match the filter' : 'No plugin traces found';
    const n = (value: number): string => value.toLocaleString();
    const older = hasOlder(count);
    let text = older ? `newest ${n(loaded)}` : n(loaded);
    if (total > loaded) text += ` of ${n(total)}`;
    text += Math.max(loaded, total) === 1 ? ' trace' : ' traces';
    if (filtered) text += Math.max(loaded, total) === 1 ? ' that matches the filter' : ' that match the filter';
    if (older && total <= loaded) text += ', there may be more';
    if (older && !canLoadMore(count)) text += ` (the list holds ${n(MAX_TRACES)} at most; use the filter to see older ones)`;
    if (found !== undefined) return `${n(found)} found in ${older ? 'the ' : ''}${text}`;
    return text[0].toUpperCase() + text.slice(1);
}
