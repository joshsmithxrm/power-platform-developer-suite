/**
 * The SQL text to run: as typed, unless Top N or DISTINCT is switched on in the Data Explorer menu.
 * Top N replaces the number in the text's own TOP; everything else the user typed is kept.
 */
export function applyQueryModifiers(sql: string, modifiers: { topN: number | null; distinct: boolean }): string {
    const topN = modifiers.topN !== null && modifiers.topN > 0 ? modifiers.topN : null;
    if (topN === null && !modifiers.distinct) return sql;

    const start = /^SELECT\s+(DISTINCT\s+)?(TOP\s*(?:\d+|\(\s*\d+\s*\))\s+(?!PERCENT\b|WITH\s+TIES\b))?/i.exec(sql);
    if (!start) return sql;

    const distinct = modifiers.distinct ? 'DISTINCT ' : start[1] ?? '';
    const top = topN !== null ? `TOP ${topN} ` : start[2] ?? '';
    return `SELECT ${distinct}${top}${sql.slice(start[0].length)}`;
}
