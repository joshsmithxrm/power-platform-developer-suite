/** The Top N of the Data Explorer menu when a query was sent, and that query's language. */
export interface SentTopN {
    topN: number;
    language: string;
}

/** Says what the menu's Top N did to a result; empty when it was off. */
export function topNNote(sent: SentTopN | undefined, rows: number): string {
    if (!sent) return '';
    if (sent.language === 'xml') return 'Top N applies only to SQL';
    return rows >= sent.topN ? `limited by Top N: ${sent.topN}` : `Top N: ${sent.topN}`;
}

/** The row count in the status line, with every reason why the query may have more rows. */
export function rowCountText(rows: number, moreRecords: boolean, sent: SentTopN | undefined): string {
    const notes = [moreRecords ? 'more available' : '', topNNote(sent, rows)].filter(Boolean).join('; ');
    return `${rows} row${rows !== 1 ? 's' : ''}${notes ? ` (${notes})` : ''}`;
}
