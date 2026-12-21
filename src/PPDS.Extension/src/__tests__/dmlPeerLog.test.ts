import { beforeEach, expect, it, vi } from 'vitest';
import { readFileSync } from 'fs';
import { readPeerLog } from '../../e2e/dml-confirmation-host.js';

vi.mock('fs', () => ({ existsSync: () => true, readFileSync: vi.fn() }));

beforeEach(() => { vi.resetAllMocks(); });

const first = { seq: 1, at: 100, direction: 'in', method: 'query/sql' };
const second = { ...first, seq: 2, params: { dmlSafety: { isConfirmed: true } } };
const complete = [first, second].map(entry => JSON.stringify(entry) + '\n').join('');
const partial = complete.slice(0, complete.indexOf('Confirmed'));

it('rereads a peer log caught mid-append without losing the confirmed request', () => {
    vi.mocked(readFileSync).mockReturnValueOnce(partial).mockReturnValueOnce(complete);
    expect(readPeerLog('state')).toEqual([first, second]);
});

it('fails on a persistently truncated peer log', () => {
    vi.mocked(readFileSync).mockReturnValue(partial);
    expect(() => readPeerLog('state')).toThrow(SyntaxError);
});

it('fails on a malformed completed line even when a later read would succeed', () => {
    vi.mocked(readFileSync).mockReturnValueOnce(partial + '\n').mockReturnValue(complete);
    expect(() => readPeerLog('state')).toThrow(SyntaxError);
});
