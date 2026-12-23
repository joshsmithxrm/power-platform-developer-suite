import type { TraceFilterDto } from '../types.js';

import type { AdvancedQueryViewDto } from './webview/shared/message-types.js';

/**
 * Convert the state of the filter panel to a TraceFilterDto for the daemon. All conditions apply together.
 * A condition without a value is not complete yet and is left out. Throws, with a message for the user, when a
 * condition cannot be applied: leaving it out would show other traces than the panel says.
 * Pure function, so unit tests can import it without the vscode module.
 */
export function convertAdvancedQuery(query: AdvancedQueryViewDto): TraceFilterDto {
    const filter: TraceFilterDto = {};

    /** Sets a value that can be given once; the same value again changes nothing. */
    function set<K extends 'typeName' | 'primaryEntity' | 'messageName' | 'mode' | 'hasException'>(key: K, value: TraceFilterDto[K], field: string): void {
        if (filter[key] !== undefined && filter[key] !== value) {
            throw new Error(`The filter has two different values for ${field}, and only one can apply. Remove or switch off the other.`);
        }
        filter[key] = value;
    }
    // Several limits together: the narrowest one holds for all. Dates in this form sort as text.
    const from = (date: Date): void => {
        const text = date.toISOString();
        if (filter.startDate === undefined || text > filter.startDate) filter.startDate = text;
    };
    const before = (date: Date): void => {
        const text = date.toISOString();
        if (filter.endDate === undefined || text < filter.endDate) filter.endDate = text;
    };

    for (const id of query.quickFilterIds) {
        switch (id) {
            case 'exceptions': set('hasException', true, 'Status'); break;
            case 'success': set('hasException', false, 'Status'); break;
            case 'last-hour': from(new Date(Date.now() - 3600000)); break;
            case 'last-24h': from(new Date(Date.now() - 86400000)); break;
            case 'today': from(new Date(new Date().setHours(0, 0, 0, 0))); break;
            case 'async': set('mode', 'Async', 'Mode'); break;
            case 'sync': set('mode', 'Sync', 'Mode'); break;
            default: throw new Error(`The filter "${id}" cannot be applied.`);
        }
    }

    for (const { enabled, field, operator, value } of query.conditions) {
        if (!enabled || !value) continue;
        switch (`${field} ${operator}`) {
            case 'Plugin Name Contains': set('typeName', value, field); break;
            case 'Entity Contains': set('primaryEntity', value, field); break;
            case 'Message Contains': set('messageName', value, field); break;
            case 'Status Equals': set('hasException', value === 'Exception', field); break;
            case 'Status Not Equals': set('hasException', value !== 'Exception', field); break;
            case 'Mode Equals': set('mode', value, field); break;
            case 'Mode Not Equals': set('mode', value === 'Sync' ? 'Async' : 'Sync', field); break;
            case 'Created On Greater Than or Equal': from(readDate(value)); break;
            case 'Created On Less Than': before(readDate(value)); break;
            // Durations are whole milliseconds.
            case 'Duration Greater Than or Equal': filter.minDurationMs = Math.max(filter.minDurationMs ?? 0, Math.ceil(Number(value))); break;
            default: throw new Error(`The condition "${field} ${operator}" cannot be applied.`);
        }
    }

    return filter;
}

function readDate(value: string): Date {
    const date = new Date(value);
    if (isNaN(date.getTime())) throw new Error(`"${value}" in Created On is not a date that can be read.`);
    return date;
}
