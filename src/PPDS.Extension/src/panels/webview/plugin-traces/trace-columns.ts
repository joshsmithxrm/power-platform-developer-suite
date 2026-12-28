import type { PluginTraceInfoDto } from '../../../types.js';
import { el, icon } from '../shared/elements.js';
import type { GridColumn } from '../shared/grid-list.js';
import { durationText, isAsync, SLOW_MS, splitTypeName, stageText, startedAt, tableOf, timeText } from '../shared/trace-text.js';

/** A bar this many pixels wide stands for the longest duration in the list. */
const BAR_WIDTH = 46;

const byText = (text: (trace: PluginTraceInfoDto) => string | null | undefined) =>
    (a: PluginTraceInfoDto, b: PluginTraceInfoDto): number => (text(a) ?? '').localeCompare(text(b) ?? '');
const byNumber = (value: (trace: PluginTraceInfoDto) => number | null | undefined) =>
    (a: PluginTraceInfoDto, b: PluginTraceInfoDto): number => (value(a) ?? -1) - (value(b) ?? -1);

/** The state of a trace: a failed one and one without an exception differ in shape as well as in colour. */
export function statusIcon(trace: { hasException: boolean }): HTMLElement {
    const status = icon(trace.hasException ? 'error' : 'pass', trace.hasException ? 'failed' : 'passed');
    status.title = trace.hasException ? 'Ended with an exception' : 'Ended without an exception';
    return status;
}

export function durationClass(ms: number | null | undefined): string {
    return (ms ?? 0) > SLOW_MS ? 'slow' : '';
}

/** `longest` and `stepsRead` are about the list as a whole and change with it. */
export function traceColumns(list: { longest: number; stepsRead: boolean }): GridColumn<PluginTraceInfoDto>[] {
    return [
        { id: 'status', label: '', width: '34px', render: statusIcon },
        { id: 'time', label: 'Time', width: '84px', title: 'When the plugin started', render: t => timeText(startedAt(t)), compare: byText(startedAt) },
        {
            id: 'plugin', label: 'Plugin', width: 'minmax(110px, 1.7fr)', render: t => splitTypeName(t.typeName).className,
            compare: byText(t => splitTypeName(t.typeName).className),
        },
        { id: 'message', label: 'Message', width: 'minmax(84px, 0.8fr)', render: t => t.messageName ?? '', compare: byText(t => t.messageName) },
        {
            id: 'table', label: 'Table', width: 'minmax(96px, 1.4fr)',
            render: t => tableOf(t) ?? el('span', { class: 'dim' }, 'no table'), compare: byText(tableOf),
        },
        {
            id: 'stage', label: 'Stage of the step', width: '124px',
            title: 'From the step as it is registered now. A trace does not record its stage.',
            render: t => stageText(t.stepStage) ?? el('span', {
                class: 'dim',
                title: !t.pluginStepId ? 'The trace names no step' : list.stepsRead ? 'The step is no longer registered' : 'The steps could not be read',
            }, 'not known'),
            compare: byNumber(t => t.stepStage),
        },
        { id: 'mode', label: 'Mode', width: '62px', render: t => isAsync(t) ? 'Async' : 'Sync', compare: byText(t => t.mode) },
        { id: 'depth', label: 'Depth', width: '56px', alignRight: true, title: '1 for a plugin that a user or an app started, 2 for one that it started, and so on', render: t => String(t.depth), compare: byNumber(t => t.depth) },
        {
            id: 'duration', label: 'Duration', width: '142px',
            render: t => {
                const known = t.durationMs !== null && t.durationMs !== undefined;
                const bar = el('span', { class: 'bar', attributes: { 'aria-hidden': 'true' } });
                bar.style.width = `${Math.max(2, Math.round((t.durationMs ?? 0) / Math.max(1, list.longest) * BAR_WIDTH))}px`;
                return el('span', { class: known ? durationClass(t.durationMs) : 'dim' }, durationText(t.durationMs), known && bar);
            },
            compare: byNumber(t => t.durationMs),
        },
    ];
}
