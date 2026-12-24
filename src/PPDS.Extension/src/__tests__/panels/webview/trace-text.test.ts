import { describe, expect, it } from 'vitest';

import { canLoadMore, splitTypeName, traceCountText } from '../../../panels/webview/shared/trace-text.js';

const count = (loaded: number, total: number, limit = 100, filtered = false) => ({ loaded, total, limit, filtered });
const n = (value: number) => value.toLocaleString();

describe('the trace count', () => {
    it.each([
        ['every trace', count(42, 42), '42 traces', false],
        ['one trace', count(1, 1), '1 trace', false],
        ['no trace', count(0, 0), 'No plugin traces found', false],
        ['the newest of more', count(100, 1374), `Newest 100 of ${n(1374)} traces`, true],
        ['every match of a filter', count(3, 3, 100, true), '3 traces that match the filter', false],
        ['no match of a filter', count(0, 0, 100, true), 'No traces match the filter', false],
        ['the newest matches of a filter', count(100, 250, 100, true), 'Newest 100 of 250 traces that match the filter', true],
        // The daemon gives the number of rows as the total when Dataverse could not count.
        ['a full list without a total', count(100, 100), 'Newest 100 traces, there may be more', true],
    ])('says it shows %s', (_what, given, text, more) => {
        expect(traceCountText(given)).toBe(text);
        expect(canLoadMore(given)).toBe(more);
    });

    it('says that a search looks only in the traces that were read', () => {
        expect(traceCountText(count(100, 1374), 12)).toBe(`12 found in the newest 100 of ${n(1374)} traces`);
        expect(traceCountText(count(42, 42), 0)).toBe('0 found in 42 traces');
    });

    it('stops at the most rows Dataverse returns, and says so', () => {
        const full = count(5000, 60000, 5000);
        expect(canLoadMore(full)).toBe(false);
        expect(traceCountText(full)).toContain('use the filter to see older ones');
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
