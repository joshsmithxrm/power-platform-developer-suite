import { describe, expect, it } from 'vitest';

import { applyQueryModifiers } from '../../panels/webview/shared/query-modifiers.js';

describe('Data Explorer Top N and DISTINCT', () => {
    it.each([
        'SELECT TOP 5 name FROM account',
        'SELECT DISTINCT name FROM account',
        'select distinct top 5 name from account',
        'SELECT name FROM contact UNION ALL SELECT name FROM account',
        'SELECT TOP 5 /* x */ PERCENT name FROM account',
        'DELETE FROM account',
    ])('sends %s as typed when neither is switched on', sql => {
        expect(applyQueryModifiers(sql, { topN: null, distinct: false })).toEqual({ sql });
    });

    it.each([
        ['SELECT name FROM account', 10, false, 'SELECT TOP 10 name FROM account'],
        ['SELECT TOP 5 name FROM account', 10, false, 'SELECT TOP 10 name FROM account'],
        ['SELECT TOP (5) name FROM account', 10, false, 'SELECT TOP 10 name FROM account'],
        ['SELECT TOP(5)name FROM account', 10, false, 'SELECT TOP 10 name FROM account'],
        ['SELECT * FROM account', 10, false, 'SELECT TOP 10 * FROM account'],
        ['SELECT[name] FROM account', 10, false, 'SELECT TOP 10 [name] FROM account'],
        ['SELECT topic, allday, withdrawn FROM account', 10, false, 'SELECT TOP 10 topic, allday, withdrawn FROM account'],
        ['SELECT DISTINCT name FROM account', 10, false, 'SELECT DISTINCT TOP 10 name FROM account'],
        ['SELECT ALL name FROM account', 10, true, 'SELECT DISTINCT TOP 10 name FROM account'],
        ['SELECT TOP 5 name FROM account', null, true, 'SELECT DISTINCT TOP 5 name FROM account'],
        ['SELECT name FROM account', 10, true, 'SELECT DISTINCT TOP 10 name FROM account'],
        ['-- note\nSELECT name FROM account', 10, true, '-- note\nSELECT DISTINCT TOP 10 name FROM account'],
        ['/* a */ /* b */ SELECT name /* c */ FROM account', 10, false, '/* a */ /* b */ SELECT TOP 10 name /* c */ FROM account'],
    ])('changes %s only as the menu asks (top %s, distinct %s)', (sql, topN, distinct, expected) => {
        expect(applyQueryModifiers(sql, { topN, distinct })).toEqual({ sql: expected });
    });

    it.each([
        // Several SELECTs, or perhaps: only the first would change.
        'SELECT name FROM contact UNION ALL SELECT name FROM account',
        'SELECT name FROM contact\nunion\nSELECT name FROM account',
        'SELECT name FROM contact EXCEPT SELECT name FROM account',
        'SELECT name FROM contact INTERSECT SELECT name FROM account',
        'SELECT name FROM contact WHERE a = 1UNION SELECT name FROM account',
        'SELECT name FROM contact WHERE a = 0xUNION SELECT name FROM account',
        'SELECT unionid FROM account',
        // TOP that is not a plain number of rows.
        'SELECT TOP 5 PERCENT name FROM account',
        'SELECT TOP 5 /* x */ PERCENT name FROM account',
        'SELECT TOP (5) -- x\n PERCENT name FROM account',
        'SELECT TOP 5 WITH TIES name FROM account ORDER BY name',
        'SELECT TOP 5 /* x */ WITH TIES name FROM account ORDER BY name',
        'SELECT TOP 5e1 name FROM account',
        'SELECT TOP 5.5 PERCENT name FROM account',
        'SELECT TOP (2 + 3) name FROM account',
        'SELECT /* x */ TOP 5 name FROM account',
        'SELECT DISTINCT/* x */TOP 5 name FROM account',
        // Not a SELECT at the start.
        '(SELECT name FROM account)',
        '/* a /* b */ */ SELECT name FROM account',
        'WITH a AS (SELECT name FROM account) SELECT name FROM a',
    ])('does not guess at %s: it is not run, and the message says why', sql => {
        expect(applyQueryModifiers(sql, { topN: 10, distinct: false }))
            .toEqual({ problem: expect.stringMatching(/^Top N \(10\) in the menu cannot be applied to this query, because /) });
        expect(applyQueryModifiers(sql, { topN: null, distinct: true }))
            .toEqual({ problem: expect.stringMatching(/^DISTINCT in the menu cannot be applied to this query, because /) });
    });

    it('refuses Top N, but not DISTINCT, for a query with OFFSET', () => {
        const sql = 'SELECT name FROM account ORDER BY name OFFSET 5 ROWS FETCH NEXT 5 ROWS ONLY';

        expect(applyQueryModifiers(sql, { topN: 10, distinct: false })).toEqual({ problem: expect.stringContaining('it contains OFFSET') });
        expect(applyQueryModifiers(sql, { topN: null, distinct: true })).toEqual({ sql: sql.replace('SELECT', 'SELECT DISTINCT') });
    });
});
