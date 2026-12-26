import { describe, expect, it } from 'vitest';

import { describeFilter, NO_FILTER, toTraceFilter, whyNotDeleteMatching, type TraceFilterView } from '../../../panels/webview/shared/trace-filter.js';

const view = (part: Partial<TraceFilterView>): TraceFilterView => ({ ...NO_FILTER, ...part });
const NOW = new Date('2026-12-24T14:03:00Z');

describe('the trace filter', () => {
    it.each<[string, Partial<TraceFilterView>, object | undefined, string]>([
        ['nothing', {}, undefined, ''],
        ['spaces in the search box', { search: '  ' }, undefined, ''],
        ['a text', { search: ' Store ' }, { typeNameContains: 'Store' }, 'with "Store" in the plugin\'s name'],
        ['exceptions', { exceptions: true }, { hasException: true }, 'with exceptions'],
        ['slow ones', { slow: true }, { minDurationMs: 1000 }, 'slower than 1 s'],
        ['the last 15 minutes', { since: '15m' }, { startDate: '2026-12-24T13:48:00.000Z' }, 'from the last 15 minutes'],
        ['the last 24 hours', { since: '24h' }, { startDate: '2026-12-23T14:03:00.000Z' }, 'from the last 24 hours'],
        ['one plugin', { plugin: 'Contoso.Store, Contoso, Version=1.0.0.0' }, { typeName: 'Contoso.Store', exactNames: true }, 'of Store'],
        ['one message and table', { message: 'Create', table: 'contact' }, { messageName: 'Create', primaryEntity: 'contact', exactNames: true }, 'for the message Create, on the table contact'],
        ['one operation', { operation: 'c1' }, { correlationId: 'c1' }, 'of one operation'],
    ])('asks for %s, and says so', (_what, part, expected, words) => {
        expect(toTraceFilter(view(part), NOW)).toEqual(expected);
        expect(describeFilter(view(part))).toBe(words);
    });

    it('starts today at the midnight of the reader', () => {
        const now = new Date(2026, 11, 24, 14, 3);
        expect(toTraceFilter(view({ since: 'today' }), now)).toEqual({ startDate: new Date(2026, 11, 24).toISOString() });
    });

    it('allows a delete of everything that matches only with a filter that a delete compares in the same way', () => {
        expect(whyNotDeleteMatching(NO_FILTER)).toBe('Set a filter first');
        expect(whyNotDeleteMatching(view({ search: 'Store', exceptions: true }))).toContain('Only this plugin');
        expect(whyNotDeleteMatching(view({ exceptions: true }))).toBeUndefined();
    });
});
