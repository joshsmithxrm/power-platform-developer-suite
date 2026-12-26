// No browser types here: the extension host uses this file as well.
import type { PluginTraceInfoDto } from '../../../types.js';

/** The traces the list opens with, what "Load 100 more" adds, and the most rows Dataverse returns to one query. */
export const FIRST_TRACES = 100;
export const MORE_TRACES = 100;
export const MAX_TRACES = 5000;

/** From here on a duration is shown as slow, and the "Slower than 1 s" filter keeps it. */
export const SLOW_MS = 1000;

/** The most characters Dataverse keeps of a plugin's own trace text. It drops the oldest lines to stay below. */
const TRACE_LOG_LIMIT = 10_000;

/** Dataverse stores "Namespace.Class, Assembly, Version=...". The class is what tells two traces apart. */
export function splitTypeName(typeName: string): { className: string; namespace: string } {
    // A generic type has its own commas and dots between brackets.
    const type = typeName.split(/[,[]/)[0].trim();
    const dot = type.lastIndexOf('.');
    return { className: type.slice(dot + 1) || typeName, namespace: dot > 0 ? type.slice(0, dot) : '' };
}

/** The type of a trace without its assembly. The text of a generic type stays whole. */
export function fullTypeName(typeName: string): string {
    return typeName.includes('[') ? typeName : typeName.split(',')[0].trim();
}

/** The table a trace is about. Dataverse writes "none" for a message that has none. */
export function tableOf(trace: { primaryEntity?: string | null }): string | undefined {
    const table = trace.primaryEntity;
    return table && table.toLowerCase() !== 'none' ? table : undefined;
}

/** "Create of ppds_store" */
export function eventText(trace: { messageName?: string | null; primaryEntity?: string | null }): string {
    return [trace.messageName, tableOf(trace)].filter(Boolean).join(' of ');
}

/** When the plugin ran. A trace is written up to half a minute later, so that time is only the second choice. */
export function startedAt(trace: { executionStartTime?: string | null; createdOn: string }): string {
    return trace.executionStartTime || trace.createdOn;
}

/** Newest first. Of traces in the same second, the plugin that caused the others comes first. */
export function newestFirst(traces: readonly PluginTraceInfoDto[]): PluginTraceInfoDto[] {
    const second = (trace: PluginTraceInfoDto): number => Math.floor(Date.parse(startedAt(trace)) / 1000);
    return [...traces].sort((a, b) => second(b) - second(a) || a.depth - b.depth || startedAt(a).localeCompare(startedAt(b)));
}

const STAGES: Readonly<Record<number, string>> = { 10: 'Pre-validation', 20: 'Pre-operation', 30: 'Main operation', 40: 'Post-operation' };

export function stageText(stage: number | null | undefined): string | undefined {
    return stage === null || stage === undefined ? undefined : STAGES[stage] ?? `Stage ${stage}`;
}

export function isAsync(trace: { mode: string }): boolean {
    return trace.mode.toLowerCase().startsWith('async');
}

export function durationText(ms: number | null | undefined): string {
    return ms === null || ms === undefined ? 'not recorded' : `${ms.toLocaleString()} ms`;
}

/** "14:02:11", or "14:02:11.087" with `exact`. */
export function timeText(iso: string, exact = false): string {
    const date = new Date(iso);
    if (Number.isNaN(date.getTime())) return iso;
    return date.toLocaleTimeString(undefined, {
        hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23', ...(exact && { fractionalSecondDigits: 3 as const }),
    });
}

/** "Today, 24 December 2026", as the reader's own settings write a date. */
export function dayText(iso: string, now = new Date()): string {
    const date = new Date(iso);
    if (Number.isNaN(date.getTime())) return iso;
    const day = date.toLocaleDateString(undefined, { day: 'numeric', month: 'long', year: 'numeric' });
    const yesterday = new Date(now.getFullYear(), now.getMonth(), now.getDate() - 1);
    if (date.toDateString() === now.toDateString()) return `Today, ${day}`;
    if (date.toDateString() === yesterday.toDateString()) return `Yesterday, ${day}`;
    return `${date.toLocaleDateString(undefined, { weekday: 'long' })}, ${day}`;
}

export function isTraceLogFull(text: string): boolean {
    // Lines are dropped whole, so a cut text ends up a little below the limit.
    return text.length >= TRACE_LOG_LIMIT * 0.95;
}

export interface TraceCount {
    /** The rows that were read. */
    loaded: number;
    /** The traces Dataverse counts. */
    total: number;
    /** Whether Dataverse gave no count. `total` is then the number of rows. */
    totalIsUnknown: boolean;
    /** The most rows that were asked for. */
    limit: number;
    /** What the filter keeps, such as "with exceptions", or empty without a filter. */
    kept: string;
    /** The rows with an exception. */
    failed: number;
}

/** Whether there are, or may be, older traces than the rows that were read. */
function hasOlder({ loaded, total, totalIsUnknown }: TraceCount): boolean {
    return totalIsUnknown || total > loaded;
}

export function canLoadMore(count: TraceCount): boolean {
    return count.limit < MAX_TRACES && hasOlder(count);
}

/** The count under the list: "Newest 100 of 1,374" and " traces, 9 with exceptions among them.". */
export function traceCountText(count: TraceCount): { amount: string; rest: string } {
    const { loaded, total, totalIsUnknown, failed, kept } = count;
    const n = (value: number): string => value.toLocaleString();
    const noun = Math.max(loaded, total) === 1 ? 'trace' : 'traces';
    const what = kept ? `${noun} ${kept}` : noun;
    if (loaded === 0) return { amount: 'No', rest: ` ${what}` };
    let amount = n(loaded);
    if (totalIsUnknown) amount = `Newest ${amount}`;
    else if (total > loaded) amount = `Newest ${amount} of ${n(total)}`;
    let rest = ` ${what}`;
    if (totalIsUnknown) rest += ', total unknown';
    // With the filter on, every row has one.
    if (failed > 0 && failed < loaded) rest += `, ${n(failed)} with exceptions among them`;
    if (hasOlder(count) && !canLoadMore(count)) rest += `. This is the most the list can hold. Use the filter to see older ones`;
    return { amount, rest: `${rest}.` };
}
