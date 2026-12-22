/** The text to run, or why Top N and DISTINCT from the menu cannot be applied to it. */
export type ModifiedQuery = { sql: string } | { problem: string };

/** White space, comments, quoted text, a word, or any other character. */
const TOKEN = /\s+|--[^\n]*|\/\*[\s\S]*?(?:\*\/|$)|'(?:[^']|'')*'?|"(?:[^"]|"")*"?|\[(?:[^\]]|\]\])*\]?|[\w@#$]+|[\s\S]/g;

/** True when a set operator outside parentheses joins several SELECTs. */
function combinesSelects(sql: string): boolean {
    let depth = 0;
    for (const [token] of sql.matchAll(TOKEN)) {
        if (token === '(') depth++;
        else if (token === ')') depth--;
        else if (depth === 0 && /^(?:UNION|EXCEPT|INTERSECT)$/i.test(token)) return true;
    }
    return false;
}

/**
 * Applies Top N and DISTINCT from the Data Explorer menu. Without them the text is sent as typed. Top N replaces the
 * number in the text's own TOP; everything else the user typed is kept. Text where they would not cover the whole
 * result is refused, so a setting that is switched on is never dropped or half applied.
 */
export function applyQueryModifiers(sql: string, modifiers: { topN: number | null; distinct: boolean }): ModifiedQuery {
    const topN = modifiers.topN !== null && modifiers.topN > 0 ? modifiers.topN : null;
    if (topN === null && !modifiers.distinct) return { sql };

    const settings = [topN !== null ? `Top N (${topN})` : '', modifiers.distinct ? 'DISTINCT' : ''].filter(Boolean).join(' and ');
    const refuse = (reason: string): ModifiedQuery =>
        ({ problem: `${settings} in the menu cannot be applied: ${reason} Switch it off in the menu and write it in the query instead.` });

    const start = /^((?:\s+|--[^\n]*(?:\n|$)|\/\*(?:(?!\/\*)[\s\S])*?\*\/)*SELECT\b\s*)(?:(DISTINCT|ALL)\b\s*)?(TOP\b\s*(?:\d+(?!\d)|\(\s*\d+\s*\))(?!\s*(?:PERCENT|WITH\s+TIES)\b)\s*)?/i.exec(sql);
    if (!start) return refuse('the query does not start with SELECT.');
    if (combinesSelects(sql)) return refuse('the query combines several SELECTs, and it would change only the first.');

    const [matched, select = '', quantifier, typedTop] = start;
    const rest = sql.slice(matched.length);
    if (topN !== null && /^TOP\b/i.test(rest)) return refuse('the query has a TOP that is not a plain number of rows.');

    const distinct = modifiers.distinct ? 'DISTINCT ' : quantifier ? `${quantifier} ` : '';
    const top = topN !== null ? `TOP ${topN} ` : typedTop ? `${typedTop.trimEnd()} ` : '';
    return { sql: `${select.trimEnd()} ${distinct}${top}${rest}` };
}
