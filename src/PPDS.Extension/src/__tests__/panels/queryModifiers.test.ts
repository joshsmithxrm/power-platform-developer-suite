import { describe, expect, it } from 'vitest';

import { applyQueryModifiers } from '../../panels/webview/shared/query-modifiers.js';

describe('Data Explorer Top N and DISTINCT', () => {
    it.each([
        'SELECT TOP 5 name FROM account',
        'SELECT DISTINCT name FROM account',
        'select distinct top 5 name from account',
    ])('sends %s as typed when neither is switched on', sql => {
        expect(applyQueryModifiers(sql, { topN: null, distinct: false })).toBe(sql);
    });

    it.each([
        ['SELECT name FROM account', 10, false, 'SELECT TOP 10 name FROM account'],
        ['SELECT TOP 5 name FROM account', 10, false, 'SELECT TOP 10 name FROM account'],
        ['SELECT TOP (5) name FROM account', 10, false, 'SELECT TOP 10 name FROM account'],
        ['SELECT DISTINCT name FROM account', 10, false, 'SELECT DISTINCT TOP 10 name FROM account'],
        ['SELECT TOP 5 name FROM account', null, true, 'SELECT DISTINCT TOP 5 name FROM account'],
        ['SELECT name FROM account', 10, true, 'SELECT DISTINCT TOP 10 name FROM account'],
        ['-- note\nSELECT name FROM account', 10, true, '-- note\nSELECT name FROM account'],
    ])('changes %s only as the menu asks (top %s, distinct %s)', (sql, topN, distinct, expected) => {
        expect(applyQueryModifiers(sql, { topN, distinct })).toBe(expected);
    });
});
