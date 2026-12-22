/**
 * What the forms' pickers offer: messages, tables and columns, read through the host. The pickers only
 * help fill a field in. The field's text is what is saved, so a name no list has can still be typed.
 */
import type { Choice, ChoiceQuery, ChoiceRequest, ChoiceResult, PluginDetailTarget } from './plugin-messages.js';
import { sameTarget } from './plugin-nodes.js';

/** Reads a list from the environment and profile the form was opened for. */
export type LoadChoices = (query: ChoiceQuery) => Promise<readonly Choice[]>;

/** Pairs each request with its answer and keeps the lists of one environment until `clear`. */
export class ChoiceLoader {
    // A reloaded page starts from a later id, so it never takes an answer meant for the old page.
    private lastRequestId = Date.now();
    private readonly waiting = new Map<number, { resolve: (choices: readonly Choice[]) => void; reject: (error: Error) => void }>();
    private readonly lists = new Map<string, Promise<readonly Choice[]>>();
    private listsOf: PluginDetailTarget | null = null;

    constructor(private readonly post: (request: ChoiceRequest) => void) {}

    load(target: PluginDetailTarget, query: ChoiceQuery): Promise<readonly Choice[]> {
        if (!sameTarget(this.listsOf, target)) this.clear();
        this.listsOf = target;
        const key = JSON.stringify(query);
        const known = this.lists.get(key);
        if (known) return known;

        const requestId = ++this.lastRequestId;
        const list = new Promise<readonly Choice[]>((resolve, reject) => this.waiting.set(requestId, { resolve, reject }));
        this.lists.set(key, list);
        // A list that failed is read again the next time it is needed.
        list.catch(() => { if (this.lists.get(key) === list) this.lists.delete(key); });
        this.post({ requestId, target, query });
        return list;
    }

    settle(result: ChoiceResult): void {
        const waiting = this.waiting.get(result.requestId);
        this.waiting.delete(result.requestId);
        if ('choices' in result) waiting?.resolve(result.choices);
        else waiting?.reject(new Error(result.error));
    }

    /** Forgets the lists, so the next form reads them again. */
    clear(): void {
        this.lists.clear();
        this.listsOf = null;
    }
}

/** The table a field names; undefined for none, which has no columns to choose from. */
export function tableOf(text: string | undefined): string | undefined {
    const table = text?.trim().toLowerCase();
    return table && table !== 'none' ? table : undefined;
}

/** The columns in a comma-separated field. */
export function columnNames(text: string): string[] {
    return text.split(',').map(name => name.trim()).filter(name => name !== '');
}

/** Whether a comma-separated field names the column. */
export function hasColumn(text: string, column: string): boolean {
    return columnNames(text).some(name => name.toLowerCase() === column.toLowerCase());
}

/** The field with the column added at the end or taken out. The other columns stay as they are. */
export function withColumn(text: string, column: string, chosen: boolean): string {
    if (hasColumn(text, column) === chosen) return text;
    const others = columnNames(text).filter(name => name.toLowerCase() !== column.toLowerCase());
    return (chosen ? [...others, column] : others).join(',');
}

/** Whether a search finds the choice, by its name or its label. */
export function choiceMatches(choice: Choice, search: string): boolean {
    const wanted = search.trim().toLowerCase();
    return choice.value.toLowerCase().includes(wanted) || (choice.label?.toLowerCase().includes(wanted) ?? false);
}
