import { describe, expect, it, vi } from 'vitest';

import {
    ChoiceLoader, choiceMatches, columnNames, hasColumn, tableOf, withColumn,
} from '../../panels/webview/shared/plugin-choices.js';
import type { ChoiceRequest, PluginDetailTarget } from '../../panels/webview/shared/plugin-messages.js';

const DEV: PluginDetailTarget = { environmentUrl: 'https://a.crm.dynamics.com', profileName: 'dev' };
const TEST: PluginDetailTarget = { environmentUrl: 'https://b.crm.dynamics.com', profileName: 'dev' };

function loader() {
    const post = vi.fn<(request: ChoiceRequest) => void>();
    const choices = new ChoiceLoader(post);
    return { choices, post, request: (index: number) => post.mock.calls[index][0] };
}

describe('reading a list', () => {
    it('gives each answer to the request it belongs to, in any order', async () => {
        const { choices, request } = loader();
        const messages = choices.load(DEV, { list: 'messages' });
        const columns = choices.load(DEV, { list: 'columns', table: 'account' });
        choices.settle({ requestId: request(1).requestId, choices: [{ value: 'name' }] });
        choices.settle({ requestId: request(0).requestId, choices: [{ value: 'Update' }] });
        expect(await messages).toEqual([{ value: 'Update' }]);
        expect(await columns).toEqual([{ value: 'name' }]);
        expect(request(1)).toMatchObject({ target: DEV, query: { list: 'columns', table: 'account' } });
    });

    it('reads a list once, and each table\'s columns separately', () => {
        const { choices, post } = loader();
        void choices.load(DEV, { list: 'columns', table: 'account' });
        void choices.load(DEV, { list: 'columns', table: 'account' });
        expect(post).toHaveBeenCalledTimes(1);
        void choices.load(DEV, { list: 'columns', table: 'contact' });
        expect(post).toHaveBeenCalledTimes(2);
    });

    it('never offers one environment\'s list in another', () => {
        const { choices, post, request } = loader();
        void choices.load(DEV, { list: 'tables' });
        void choices.load(TEST, { list: 'tables' });
        expect(post).toHaveBeenCalledTimes(2);
        expect(request(1).target).toEqual(TEST);
    });

    it('reads again after a failure, and after the tree was read again', async () => {
        const { choices, post, request } = loader();
        const failed = choices.load(DEV, { list: 'tables' });
        choices.settle({ requestId: request(0).requestId, error: 'No access.' });
        await expect(failed).rejects.toThrow('No access.');
        void choices.load(DEV, { list: 'tables' });
        expect(post).toHaveBeenCalledTimes(2);
        choices.clear();
        void choices.load(DEV, { list: 'tables' });
        expect(post).toHaveBeenCalledTimes(3);
    });
});

describe('the columns field', () => {
    it('adds and removes a column, and leaves the others and their order alone', () => {
        expect(withColumn('', 'name', true)).toBe('name');
        expect(withColumn('name,typed_by_hand', 'revenue', true)).toBe('name,typed_by_hand,revenue');
        expect(withColumn('name, typed_by_hand ,revenue', 'name', false)).toBe('typed_by_hand,revenue');
        expect(withColumn('name', 'name', false)).toBe('');
    });

    it('returns to the stored text when a column is ticked and unticked again', () => {
        expect(withColumn(withColumn('name,revenue', 'fax', true), 'fax', false)).toBe('name,revenue');
    });

    it('does not add a column twice, whatever its letter case', () => {
        expect(hasColumn('Name, revenue', 'name')).toBe(true);
        expect(withColumn('Name, revenue', 'name', true)).toBe('Name, revenue');
        expect(hasColumn('fullname', 'name')).toBe(false);
    });

    it('ignores empty entries', () => {
        expect(columnNames(' name,, revenue ,')).toEqual(['name', 'revenue']);
    });
});

describe('choosing', () => {
    it('has no table to choose columns from when a step runs for every table', () => {
        expect([tableOf(undefined), tableOf('  '), tableOf('none')]).toEqual([undefined, undefined, undefined]);
        expect(tableOf(' Account ')).toBe('account');
    });

    it('finds a column by its name or its display name', () => {
        const choice = { value: 'telephone1', label: 'Main Phone' };
        expect([choiceMatches(choice, 'PHONE1'), choiceMatches(choice, 'main'), choiceMatches(choice, ''), choiceMatches(choice, 'fax')])
            .toEqual([true, true, true, false]);
        expect(choiceMatches({ value: 'name' }, 'main')).toBe(false);
    });
});
