import { describe, expect, it } from 'vitest';

import { FetchXmlToSqlTranspiler } from '../../utils/fetchXmlToSql.js';

function convert(xml: string): { where: string; sql: string; warnings: string[] } {
    const result = new FetchXmlToSqlTranspiler().transpile(xml);
    expect(result.error).toBeUndefined();
    const sql = result.sql.replace(/\s+/g, ' ');
    return { sql, where: / WHERE (.*?)(?: ORDER BY .*)?$/.exec(sql)?.[1] ?? '', warnings: result.warnings.map(w => w.feature) };
}
const account = (inner: string): string => `<fetch><entity name="account"><attribute name="name"/>${inner}</entity></fetch>`;
const eq = (attribute: string, value: string): string => `<condition attribute="${attribute}" operator="eq" value="${value}"/>`;

describe('FetchXML to SQL: filters', () => {
    it.each([
        ['one filter', `<filter type="or">${eq('a', '1')}${eq('b', '2')}</filter>`, 'a = 1 OR b = 2'],
        ['an OR group inside an AND filter, as Advanced Find writes it',
            `<filter type="and">${eq('statecode', '0')}<filter type="or">${eq('city', 'Oslo')}${eq('city', 'Bergen')}</filter></filter>`,
            "statecode = 0 AND (city = 'Oslo' OR city = 'Bergen')"],
        ['an AND group inside an OR filter', `<filter type="or"><filter type="and">${eq('a', '1')}${eq('b', '2')}</filter>${eq('c', '3')}</filter>`,
            '(a = 1 AND b = 2) OR c = 3'],
        ['a condition after a nested filter', `<filter><filter type="or">${eq('a', '1')}</filter>${eq('b', '2')}</filter>`, 'a = 1 AND b = 2'],
        ['two filters beside each other', `<filter>${eq('a', '1')}</filter><filter type="or">${eq('b', '2')}${eq('c', '3')}</filter>`,
            'a = 1 AND (b = 2 OR c = 3)'],
        ['three levels, single quotes and an empty filter',
            `<filter type='or'>${eq('a', '1')}<filter/><filter type='and'>${eq('b', '2')}<filter type='or'>${eq('c', '3')}${eq('d', '4')}</filter></filter><filter></filter></filter>`,
            'a = 1 OR (b = 2 AND (c = 3 OR d = 4))'],
        ['a list of values inside a nested filter',
            `<filter>${eq('a', '1')}<filter type="or"><condition attribute="b" operator="in"><value>2</value><value>x &amp; y</value></condition><condition attribute="c" operator="null"/></filter></filter>`,
            "a = 1 AND (b IN (2, 'x & y') OR c IS NULL)"],
        ['a condition on a joined table in the main filter', '<filter><condition entityname="c" attribute="statecode" operator="eq" value="0"/></filter>',
            'c.statecode = 0'],
    ])('converts %s', (_name, filter, expected) => {
        expect(convert(account(filter))).toMatchObject({ where: expected, warnings: [] });
    });

    it('keeps comments of a nested filter outside its parentheses', () => {
        const { sql } = new FetchXmlToSqlTranspiler().transpile(account(
            `<filter>${eq('a', '1')}<!-- first --><filter type="or">${eq('b', '2')}<!-- second -->${eq('c', '3')}</filter>${eq('d', '4')}</filter>`));
        expect(sql).toContain('WHERE a = 1 -- first\n  AND (b = 2 OR c = 3) -- second\n  AND d = 4');
    });

    it('does not read a condition that is commented out', () => {
        expect(convert(account(`<filter><!-- ${eq('a', '1')} -->${eq('b', '2')}</filter>`)).where).toBe('b = 2');
    });

    it('decodes character references and keeps > inside a value', () => {
        expect(convert(account(`<filter>${eq('a', 'A &amp; B')}${eq('b', 'x > &#39;y&#x27;')}${eq('c', '&amp;lt;')}</filter>`)).where)
            .toBe("a = 'A & B' AND b = 'x > ''y''' AND c = '&lt;'");
    });
});

describe('FetchXML to SQL: what it cannot convert, it says', () => {
    const link = (inner: string, attributes = 'name="contact" from="parentcustomerid" to="accountid" alias="c"'): string =>
        `<link-entity ${attributes}><attribute name="fullname"/>${inner}</link-entity>`;

    it('leaves a filter on a joined table out with a warning, and keeps the main filter', () => {
        const result = convert(account(`${link(`<filter>${eq('statecode', '1')}</filter>`)}<filter>${eq('city', 'Oslo')}</filter>`));
        expect(result).toMatchObject({ where: "city = 'Oslo'", warnings: ['link-entity-filter'] });
        expect(result.sql).toContain('JOIN contact c ON c.parentcustomerid = account.accountid');
    });

    it.each([
        ['a join inside a join', link('<link-entity name="lead" from="leadid" to="originatingleadid" alias="l"><attribute name="subject"/></link-entity>'), ['nested-link-entity']],
        ['a sort order inside a join', link('<order attribute="fullname"/>'), ['link-entity-order']],
        ['a join without its columns', link('', 'name="contact" alias="c"'), ['link-entity-columns']],
        ['a join type without a SQL form', link('', 'name="contact" from="a" to="b" alias="c" link-type="not any"'), ['link-type']],
        ['an operator without a SQL form', '<filter><filter><condition attribute="createdon" operator="last-x-days" value="7"/></filter></filter>', ['condition']],
        ['a comparison of two columns', '<filter><condition attribute="a" operator="eq" valueof="b"/></filter>', ['condition']],
    ])('warns about %s', (_name, inner, warnings) => {
        const result = convert(account(inner));
        expect(result.warnings).toEqual(warnings);
        expect(result.sql).not.toContain('subject');
        expect(result.sql).not.toContain('ORDER BY');
    });

    it('does not warn about a plain join, and keeps what comes after it', () => {
        const xml = `<fetch><entity name="account"><attribute name="name"/>
            <link-entity name="contact" from="parentcustomerid" to="accountid" alias="c" link-type="outer"/>
            <link-entity name="lead" from="a" to="b" alias="l"><attribute name="subject"/></link-entity>
            <attribute name="city"/><order attribute="name"/></entity></fetch>`;
        expect(convert(xml)).toMatchObject({
            sql: 'SELECT name, city, c.*, l.subject FROM account LEFT JOIN contact c ON c.parentcustomerid = account.accountid '
                + 'JOIN lead l ON l.a = account.b ORDER BY name ASC',
            warnings: [],
        });
    });

    it('turns count into TOP, as its warning says', () => {
        const fetch = (attributes: string): string => `<fetch ${attributes}><entity name="account"><attribute name="name"/></entity></fetch>`;
        const count = new FetchXmlToSqlTranspiler().transpile(fetch('count="10"'));
        expect(count.sql).toMatch(/^SELECT TOP 10\n/);
        expect(count.warnings).toEqual([{ message: 'Count attribute will be converted to TOP.', feature: 'count' }]);
        const both = new FetchXmlToSqlTranspiler().transpile(fetch('count="10" top="5"'));
        expect(both.sql).toMatch(/^SELECT TOP 5\n/);
        expect(both.warnings[0]?.message).toContain('count attribute is left out');
    });
});
