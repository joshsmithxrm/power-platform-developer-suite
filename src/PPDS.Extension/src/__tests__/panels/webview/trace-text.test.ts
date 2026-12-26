import { describe, expect, it } from 'vitest';

import {
    canLoadMore, dayText, eventText, newestFirst, splitTypeName, stageText, tableOf, traceCountText, type TraceCount,
} from '../../../panels/webview/shared/trace-text.js';
import type { PluginTraceInfoDto } from '../../../types.js';

const count = (loaded: number, total: number, more: Partial<TraceCount> = {}): TraceCount =>
    ({ loaded, total, totalIsUnknown: false, limit: 100, kept: '', failed: 0, ...more });
const n = (value: number) => value.toLocaleString();

describe('the trace count', () => {
    it.each([
        ['every trace', count(42, 42), '42 traces.', false],
        ['one trace', count(1, 1), '1 trace.', false],
        ['no trace', count(0, 0), 'No traces', false],
        ['the newest of more', count(100, 1374), `Newest 100 of ${n(1374)} traces.`, true],
        ['a full list that is all there is', count(100, 100), '100 traces.', false],
        ['the failed ones among them', count(100, 1374, { failed: 9 }), `Newest 100 of ${n(1374)} traces, 9 with exceptions among them.`, true],
        ['every match of a filter', count(3, 3, { kept: 'with exceptions', failed: 3 }), '3 traces with exceptions.', false],
        ['the newest matches of a filter', count(100, 250, { kept: 'slower than 1 s' }), 'Newest 100 of 250 traces slower than 1 s.', true],
        ['a list without a total', count(100, 100, { totalIsUnknown: true }), 'Newest 100 traces, total unknown.', true],
    ])('says it shows %s', (_what, given, text, more) => {
        const { amount, rest } = traceCountText(given);
        expect(amount + rest).toBe(text);
        expect(canLoadMore(given)).toBe(more);
    });

    it('stops at the most rows Dataverse returns, and says so', () => {
        const full = count(5000, 60000, { limit: 5000 });
        expect(canLoadMore(full)).toBe(false);
        expect(traceCountText(full).rest).toContain('This is the most the list can hold. Use the filter to see older ones');
    });
});

it.each([
    ['Contoso.Plugins.AccountPlugin, Contoso.Plugins, Version=1.0.0.0, Culture=neutral', 'AccountPlugin', 'Contoso.Plugins'],
    ['Contoso.Plugins.AccountPlugin', 'AccountPlugin', 'Contoso.Plugins'],
    ['AccountPlugin', 'AccountPlugin', ''],
    ['Contoso.Base`1[[System.String, mscorlib]], Contoso', 'Base`1', 'Contoso'],
    ['', '', ''],
])('splits the type name %s', (typeName, className, namespace) => {
    expect(splitTypeName(typeName)).toEqual({ className, namespace });
});

it('puts the plugin that caused the others of the same second first, and orders by the start, not by when the trace was written', () => {
    const trace = (id: string, depth: number, started: string | null, createdOn = '2026-12-24T14:03:00Z') =>
        ({ id, depth, createdOn, executionStartTime: started }) as PluginTraceInfoDto;
    const order = newestFirst([
        trace('child', 2, '2026-12-24T14:02:11.10Z'),
        trace('older', 1, '2026-12-24T14:02:10.99Z', '2026-12-24T14:09:00Z'),
        trace('parent', 1, '2026-12-24T14:02:11.89Z'),
        trace('without a start', 1, null, '2026-12-24T14:02:30Z'),
    ]);
    expect(order.map(t => t.id)).toEqual(['without a start', 'parent', 'child', 'older']);
});

it('names a stage, also one it does not know, and never makes one up', () => {
    expect([10, 20, 30, 40, 5, undefined, null].map(stageText)).toEqual([
        'Pre-validation', 'Pre-operation', 'Main operation', 'Post-operation', 'Stage 5', undefined, undefined]);
});

it('knows a message without a table', () => {
    expect(tableOf({ primaryEntity: 'none' })).toBeUndefined();
    expect(eventText({ messageName: 'WhoAmI', primaryEntity: 'none' })).toBe('WhoAmI');
    expect(eventText({ messageName: 'Create', primaryEntity: 'ppds_store' })).toBe('Create of ppds_store');
});

it('names today and yesterday, also over the end of a month', () => {
    const now = new Date(2027, 0, 1, 0, 30);
    expect(dayText(new Date(2027, 0, 1, 0, 5).toISOString(), now)).toMatch(/^Today, /);
    expect(dayText(new Date(2026, 11, 31, 23, 59).toISOString(), now)).toMatch(/^Yesterday, /);
    expect(dayText(new Date(2026, 11, 30, 12).toISOString(), now)).not.toMatch(/^(Today|Yesterday)/);
});
