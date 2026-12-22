import { describe, expect, it } from 'vitest';

import { applyQueryModifiers } from '../../panels/webview/shared/query-modifiers.js';

describe('Data Explorer Top N and DISTINCT', () => {
    it.each([
        'SELECT TOP 5 name FROM account',
        'SELECT DISTINCT name FROM account',
        'select distinct top 5 name from account',
        'SELECT name FROM contact UNION ALL SELECT name FROM account',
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
        ['SELECT DISTINCT name FROM account', 10, false, 'SELECT DISTINCT TOP 10 name FROM account'],
        ['SELECT ALL name FROM account', 10, true, 'SELECT DISTINCT TOP 10 name FROM account'],
        ['SELECT TOP 5 name FROM account', null, true, 'SELECT DISTINCT TOP 5 name FROM account'],
        ['SELECT TOP 5 PERCENT name FROM account', null, true, 'SELECT DISTINCT TOP 5 PERCENT name FROM account'],
        ['SELECT name FROM account', 10, true, 'SELECT DISTINCT TOP 10 name FROM account'],
        ['-- note\nSELECT name FROM account', 10, true, '-- note\nSELECT DISTINCT TOP 10 name FROM account'],
        ['/* a */ /* b */ SELECT name FROM account', 10, false, '/* a */ /* b */ SELECT TOP 10 name FROM account'],
    ])('changes %s only as the menu asks (top %s, distinct %s)', (sql, topN, distinct, expected) => {
        expect(applyQueryModifiers(sql, { topN, distinct })).toEqual({ sql: expected });
    });

    it.each([
        'SELECT name FROM contact UNION ALL SELECT name FROM account',
        'SELECT name FROM contact\nunion\nSELECT name FROM account',
        'SELECT name FROM contact EXCEPT SELECT name FROM account',
        'SELECT name FROM contact INTERSECT SELECT name FROM account',
        "SELECT 'it''s (' AS x FROM contact UNION SELECT name FROM account",
        'SELECT name FROM contact/* ( */UNION SELECT name FROM account',
    ])('refuses %s, where only the first SELECT would change', sql => {
        expect(applyQueryModifiers(sql, { topN: 10, distinct: false })).toEqual({ problem: expect.stringContaining('several SELECTs') });
        expect(applyQueryModifiers(sql, { topN: null, distinct: true })).toEqual({ problem: expect.stringContaining('several SELECTs') });
    });

    it.each([
        'SELECT name FROM (SELECT name FROM contact UNION SELECT name FROM account) x',
        "SELECT name FROM account WHERE name = 'a UNION b'",
        'SELECT name AS [union] FROM account -- UNION',
        'SELECT unionid FROM account /* EXCEPT */',
    ])('applies to the whole of %s', sql => {
        expect(applyQueryModifiers(sql, { topN: 10, distinct: false })).toEqual({ sql: sql.replace('SELECT', 'SELECT TOP 10') });
    });

    it.each([
        '(SELECT name FROM account)',
        'SELECT TOP 5 PERCENT name FROM account',
        'SELECT TOP 5 WITH TIES name FROM account ORDER BY name',
        'SELECT TOP (2 + 3) name FROM account',
    ])('says why Top N is not applied to %s', sql => {
        expect(applyQueryModifiers(sql, { topN: 10, distinct: false })).toEqual({ problem: expect.stringContaining('Top N (10) in the menu cannot be applied') });
    });
});
