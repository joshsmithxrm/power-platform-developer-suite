/** The Top N of the Data Explorer menu when a query was sent, and that query's language. */
export interface SentTopN {
    topN: number;
    language: string;
}

/** The part of a result that says whether there are more rows and how to read them. */
export interface PagingState {
    moreRecords?: boolean;
    queryMode?: string | null;
    pagingCookie?: string | null;
    executedFetchXml?: string | null;
}

/** Dataverse sends no paging cookie for distinct and grouped FetchXML. Without an order, their pages repeat rows and miss others. */
function needsOrder(data: PagingState): boolean {
    if (data.pagingCookie) return false;
    const xml = data.executedFetchXml ?? '';
    // Comments are matched too, so that an order inside one doesn't count.
    return !(xml.match(/<!--[\s\S]*?-->|<order[\s/>]/gi) ?? []).some(match => !match.startsWith('<!--'));
}

/** True when Load More can read the next page. Only FetchXML has pages. */
export function hasNextPage(data: PagingState): boolean {
    return data.moreRecords === true && data.queryMode === 'dataverse' && !needsOrder(data);
}

function moreNote(data: PagingState): string {
    if (!data.moreRecords) return '';
    return data.queryMode === 'dataverse' && needsOrder(data)
        ? 'more available; add an order to the query to load more'
        : 'more available';
}

/** Says what the menu's Top N did to a result; empty when it was off. */
export function topNNote(sent: SentTopN | undefined, rows: number): string {
    if (!sent) return '';
    if (sent.language === 'xml') return 'Top N applies only to SQL';
    return rows >= sent.topN ? `limited by Top N: ${sent.topN}` : `Top N: ${sent.topN}`;
}

/** The row count in the status line, with every reason why the query may have more rows. */
export function rowCountText(rows: number, paging: PagingState, sent: SentTopN | undefined): string {
    const notes = [moreNote(paging), topNNote(sent, rows)].filter(Boolean).join('; ');
    return `${rows} row${rows !== 1 ? 's' : ''}${notes ? ` (${notes})` : ''}`;
}
