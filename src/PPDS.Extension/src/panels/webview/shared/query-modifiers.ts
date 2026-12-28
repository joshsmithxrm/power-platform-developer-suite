/** The text to run, or why Top N and DISTINCT from the menu cannot be applied to it. */
export type ModifiedQuery = { sql: string } | { problem: string };

/** Comments and white space, then SELECT, then DISTINCT or ALL, then TOP with a plain number. */
const START = /^((?:\s|--[^\n]*\n|\/\*(?:(?!\/\*)[\s\S])*?\*\/)*SELECT(?=[\s[*"'(]))\s*(?:(DISTINCT|ALL)(?=[\s[*"'(])\s*)?(TOP\s*(?:\d+(?=\s)|\(\s*\d+\s*\)))?\s*/i;

/**
 * Applies Top N and DISTINCT from the Data Explorer menu. Without them the text is sent as typed. Top N replaces the
 * number in the text's own TOP; everything else the user typed is kept.
 *
 * Only a plain, single SELECT is changed. Anything else is refused, even if a closer look could tell that it is safe:
 * a wrong guess would return other rows than the user asked for, without a word.
 */
export function applyQueryModifiers(sql: string, modifiers: { topN: number | null; distinct: boolean }): ModifiedQuery {
    const topN = modifiers.topN !== null && modifiers.topN > 0 ? modifiers.topN : null;
    if (topN === null && !modifiers.distinct) return { sql };

    const settings = [topN !== null ? `Top N (${topN})` : '', modifiers.distinct ? 'DISTINCT' : ''].filter(Boolean).join(' and ');
    const refuse = (reason: string): ModifiedQuery =>
        ({ problem: `${settings} in the menu cannot be applied to this query, because ${reason}. Switch it off in the menu and write it in the query instead.` });

    const setOperator = /UNION|EXCEPT|INTERSECT/i.exec(sql);
    if (setOperator) return refuse(`it contains ${setOperator[0].toUpperCase()} and may combine several SELECTs`);

    if (topN !== null && /\bOFFSET\b/i.test(sql)) return refuse('it contains OFFSET, which cannot be combined with TOP');

    const start = START.exec(sql);
    if (!start) return refuse('it does not start with SELECT');

    const [matched, select, quantifier, typedTop] = start;
    const rest = sql.slice(matched.length);
    if (/^(?:--|\/\*|(?:DISTINCT|ALL|TOP|PERCENT|WITH)\b)/i.test(rest)) {
        return refuse('the part between SELECT and the first column is more than a plain DISTINCT and TOP');
    }

    const distinct = modifiers.distinct ? 'DISTINCT ' : quantifier ? `${quantifier} ` : '';
    const top = topN !== null ? `TOP ${topN} ` : typedTop ? `${typedTop} ` : '';
    return { sql: `${select} ${distinct}${top}${rest}` };
}
