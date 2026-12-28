import type { PluginTraceInfoDto } from '../types.js';

import { stageText } from './webview/shared/trace-text.js';

/** The first seven columns are those the export has always had. */
const HEADERS = ['Time', 'Plugin', 'Entity', 'Message', 'Mode', 'Duration', 'Status', 'Started', 'Stage of the step', 'Depth', 'Correlation ID'];

export function tracesToCsv(traces: readonly PluginTraceInfoDto[]): string {
    const rows = traces.map(t => [
        t.createdOn,
        t.typeName,
        t.primaryEntity ?? '',
        t.messageName ?? '',
        t.mode,
        t.durationMs === null || t.durationMs === undefined ? '' : `${t.durationMs}ms`,
        t.hasException ? 'Exception' : 'Success',
        t.executionStartTime ?? '',
        stageText(t.stepStage) ?? '',
        String(t.depth),
        t.correlationId ?? '',
    ]);
    return [HEADERS, ...rows].map(row => row.map(quote).join(',')).join('\n');
}

function quote(value: string): string {
    return /[",\r\n]/.test(value) ? `"${value.replace(/"/g, '""')}"` : value;
}
