export interface TraceFilterField {
    type: 'text' | 'enum' | 'date' | 'number';
    operators: string[];
    /** The values to choose from, for an enum. */
    options?: string[];
}

/**
 * The conditions that the filter of the Plugin Traces panel offers. `convertAdvancedQuery` applies every one of them
 * exactly, so an operator that the daemon's filter cannot express is not offered.
 */
export const TRACE_FILTER_FIELDS: Record<string, TraceFilterField> = {
    'Plugin Name': { type: 'text', operators: ['Contains'] },
    'Entity': { type: 'text', operators: ['Contains'] },
    'Message': { type: 'text', operators: ['Contains'] },
    'Status': { type: 'enum', operators: ['Equals', 'Not Equals'], options: ['Success', 'Exception'] },
    'Created On': { type: 'date', operators: ['Greater Than or Equal', 'Less Than'] },
    'Duration': { type: 'number', operators: ['Greater Than or Equal'] },
    'Mode': { type: 'enum', operators: ['Equals', 'Not Equals'], options: ['Sync', 'Async'] },
};
