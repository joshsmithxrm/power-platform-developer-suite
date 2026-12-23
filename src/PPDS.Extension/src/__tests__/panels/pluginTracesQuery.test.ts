import { describe, it, expect } from 'vitest';

import { convertAdvancedQuery } from '../../panels/pluginTracesQuery.js';
import { TRACE_FILTER_FIELDS } from '../../panels/webview/shared/trace-filters.js';
import type {
    AdvancedQueryViewDto,
    QueryConditionViewDto,
} from '../../panels/webview/shared/message-types.js';

function cond(overrides: Partial<QueryConditionViewDto>): QueryConditionViewDto {
    return {
        id: 'c1',
        enabled: true,
        field: '',
        operator: TRACE_FILTER_FIELDS[overrides.field ?? '']?.operators[0] ?? '',
        value: '',
        ...overrides,
    };
}

function query(overrides: Partial<AdvancedQueryViewDto>): AdvancedQueryViewDto {
    return { quickFilterIds: [], conditions: [], ...overrides };
}

describe('convertAdvancedQuery', () => {
    describe('quick filters', () => {
        it('exceptions quick filter sets hasException=true', () => {
            expect(convertAdvancedQuery(query({ quickFilterIds: ['exceptions'] })).hasException).toBe(true);
        });

        it('success quick filter sets hasException=false', () => {
            expect(convertAdvancedQuery(query({ quickFilterIds: ['success'] })).hasException).toBe(false);
        });

        it('async quick filter sets mode=Async', () => {
            expect(convertAdvancedQuery(query({ quickFilterIds: ['async'] })).mode).toBe('Async');
        });

        it('sync quick filter sets mode=Sync', () => {
            expect(convertAdvancedQuery(query({ quickFilterIds: ['sync'] })).mode).toBe('Sync');
        });

        it('last-hour quick filter sets startDate roughly one hour ago', () => {
            const before = Date.now();
            const filter = convertAdvancedQuery(query({ quickFilterIds: ['last-hour'] }));
            const after = Date.now();
            const startMs = new Date(filter.startDate!).getTime();
            expect(startMs).toBeGreaterThanOrEqual(before - 3600000 - 1000);
            expect(startMs).toBeLessThanOrEqual(after - 3600000 + 1000);
        });

        it('refuses a quick filter it cannot apply', () => {
            expect(() => convertAdvancedQuery(query({ quickFilterIds: ['recursive'] }))).toThrow('"recursive" cannot be applied');
        });
    });

    describe('Status condition (regression for #1006)', () => {
        it('Status Equals Exception sets hasException=true', () => {
            const filter = convertAdvancedQuery(query({
                conditions: [cond({ field: 'Status', operator: 'Equals', value: 'Exception' })],
            }));
            expect(filter.hasException).toBe(true);
        });

        it('Status Equals Success sets hasException=false', () => {
            const filter = convertAdvancedQuery(query({
                conditions: [cond({ field: 'Status', operator: 'Equals', value: 'Success' })],
            }));
            expect(filter.hasException).toBe(false);
        });

        it('Status Not Equals Exception sets hasException=false', () => {
            const filter = convertAdvancedQuery(query({
                conditions: [cond({ field: 'Status', operator: 'Not Equals', value: 'Exception' })],
            }));
            expect(filter.hasException).toBe(false);
        });

        it('Status Not Equals Success sets hasException=true', () => {
            const filter = convertAdvancedQuery(query({
                conditions: [cond({ field: 'Status', operator: 'Not Equals', value: 'Success' })],
            }));
            expect(filter.hasException).toBe(true);
        });

        it('disabled Status condition is ignored', () => {
            const filter = convertAdvancedQuery(query({
                conditions: [cond({ enabled: false, field: 'Status', operator: 'Equals', value: 'Exception' })],
            }));
            expect(filter.hasException).toBeUndefined();
        });
    });

    describe('other conditions', () => {
        it('maps Plugin Name to typeName', () => {
            const filter = convertAdvancedQuery(query({
                conditions: [cond({ field: 'Plugin Name', value: 'MyPlugin' })],
            }));
            expect(filter.typeName).toBe('MyPlugin');
        });

        it('maps Entity to primaryEntity', () => {
            const filter = convertAdvancedQuery(query({
                conditions: [cond({ field: 'Entity', value: 'account' })],
            }));
            expect(filter.primaryEntity).toBe('account');
        });

        it('maps Message to messageName', () => {
            const filter = convertAdvancedQuery(query({
                conditions: [cond({ field: 'Message', value: 'Update' })],
            }));
            expect(filter.messageName).toBe('Update');
        });

        it('maps Duration to minDurationMs as integer', () => {
            const filter = convertAdvancedQuery(query({
                conditions: [cond({ field: 'Duration', value: '500' })],
            }));
            expect(filter.minDurationMs).toBe(500);
        });

        it('maps Mode to mode', () => {
            const filter = convertAdvancedQuery(query({
                conditions: [cond({ field: 'Mode', value: 'Async' })],
            }));
            expect(filter.mode).toBe('Async');
        });

        it('leaves out a Mode or Created On condition without a value', () => {
            const conditions = [cond({ field: 'Mode', value: '' }), cond({ field: 'Created On', value: '' })];
            expect(convertAdvancedQuery(query({ conditions }))).toEqual({});
            expect(convertAdvancedQuery(query({ quickFilterIds: ['async'], conditions }))).toEqual({ mode: 'Async' });
        });

        // The daemon refuses a date in any other form.
        it.each(['last-hour', 'last-24h', 'today'])('writes the date of %s in the form the daemon reads', id => {
            expect(convertAdvancedQuery(query({ quickFilterIds: [id] })).startDate).toMatch(/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$/);
        });

        it('writes a chosen date in the form the daemon reads', () => {
            const filter = convertAdvancedQuery(query({ conditions: [cond({ field: 'Created On', value: '2026-11-25T09:30' })] }));
            expect(filter.startDate).toMatch(/^2026-11-2\d{1}T\d{2}:\d{2}:00\.000Z$/);
        });
    });

    /** Every operator that the panel offers, with a value and the filter that means exactly that. */
    const OFFERED: [string, string, string, object][] = [
        ['Plugin Name', 'Contains', 'My', { typeName: 'My' }],
        ['Entity', 'Contains', 'account', { primaryEntity: 'account' }],
        ['Message', 'Contains', 'Update', { messageName: 'Update' }],
        ['Status', 'Equals', 'Exception', { hasException: true }],
        ['Status', 'Not Equals', 'Exception', { hasException: false }],
        ['Created On', 'Greater Than or Equal', '2026-11-25T09:30', { startDate: new Date('2026-11-25T09:30').toISOString() }],
        ['Created On', 'Less Than', '2026-11-25T09:30', { endDate: new Date('2026-11-25T09:30').toISOString() }],
        ['Duration', 'Greater Than or Equal', '500', { minDurationMs: 500 }],
        ['Mode', 'Equals', 'Sync', { mode: 'Sync' }],
        ['Mode', 'Not Equals', 'Sync', { mode: 'Async' }],
    ];

    it('is tested with every operator of every field that the panel offers', () => {
        const offered = Object.entries(TRACE_FILTER_FIELDS).flatMap(([field, { operators }]) => operators.map(operator => `${field} ${operator}`));
        expect(OFFERED.map(([field, operator]) => `${field} ${operator}`).sort()).toEqual(offered.sort());
    });

    it.each(OFFERED)('applies %s %s %s', (field, operator, value, filter) => {
        expect(convertAdvancedQuery(query({ conditions: [cond({ field, operator, value })] }))).toEqual(filter);
    });

    it('applies all conditions together, and of several limits the narrowest', () => {
        const on = (operator: string, value: string) => cond({ field: 'Created On', operator, value });
        const conditions = [
            on('Greater Than or Equal', '2026-11-25T09:30'), on('Greater Than or Equal', '2026-11-20T09:30'),
            on('Less Than', '2026-11-28T09:30'), on('Less Than', '2026-11-29T09:30'),
            cond({ field: 'Duration', value: '500' }), cond({ field: 'Duration', value: '99.5' }), cond({ field: 'Entity', value: 'account' }),
        ];
        expect(convertAdvancedQuery(query({ quickFilterIds: ['exceptions'], conditions }))).toEqual({
            hasException: true, primaryEntity: 'account', minDurationMs: 500,
            startDate: new Date('2026-11-25T09:30').toISOString(), endDate: new Date('2026-11-28T09:30').toISOString(),
        });
        const start = convertAdvancedQuery(query({ quickFilterIds: ['last-hour', 'last-24h', 'today'] })).startDate!;
        expect(Date.now() - new Date(start).getTime()).toBeLessThan(3600000 + 1000);
    });

    it.each([
        ['Status', [], ['Success', 'Exception']],
        ['Status', ['exceptions'], ['Success']],
        ['Mode', ['async'], ['Sync']],
        ['Plugin Name', [], ['A', 'B']],
    ])('refuses two different values for %s instead of dropping one', (field, quickFilterIds, values) => {
        const conditions = values.map(value => cond({ field, value }));
        expect(() => convertAdvancedQuery(query({ quickFilterIds, conditions }))).toThrow(`two different values for ${field}`);
        // One of them switched off, or the same value twice, is no conflict.
        expect(() => convertAdvancedQuery(query({ quickFilterIds, conditions: conditions.map(c => ({ ...c, enabled: false })) }))).not.toThrow();
        expect(() => convertAdvancedQuery(query({ conditions: [conditions[0], conditions[0]] }))).not.toThrow();
    });

    it('refuses a condition or a date it cannot apply', () => {
        expect(() => convertAdvancedQuery(query({ conditions: [cond({ field: 'Stage', operator: 'Equals', value: 'Plugin' })] }))).toThrow('"Stage Equals" cannot be applied');
        expect(() => convertAdvancedQuery(query({ conditions: [cond({ field: 'Created On', value: '12026-01-01T00:00' })] }))).toThrow('is not a date');
    });
});
