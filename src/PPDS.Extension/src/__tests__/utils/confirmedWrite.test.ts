import { beforeEach, describe, expect, it, vi } from 'vitest';
import { ResponseError } from 'vscode-jsonrpc/node';

import type { WriteTarget } from '../../utils/confirmedWrite.js';

// The daemon refuses a write to a protected environment that the request does not confirm (#1722). What the user is asked then.

const { ask } = vi.hoisted(() => ({ ask: vi.fn() }));
vi.mock('vscode', () => ({ window: { showWarningMessage: ask } }));

const A = 'https://a.crm.dynamics.com';
const TARGET: WriteTarget = { environmentUrl: A, profileName: `p#${'0'.repeat(64)}`, environmentName: 'Env A' };

/** A write to an environment that is saved with `type`; the daemon does it only when the request confirms the address. */
const write = (type: () => string | null = () => 'Production', url = A) => vi.fn(async (confirmEnvironment?: string) => {
    if (confirmEnvironment === url) return { done: true };
    throw new ResponseError(-32000, 'refused', { code: 'Environment.ConfirmationRequired', protectedEnvironment: { url, type: type() } });
});

let sendWrite: typeof import('../../utils/confirmedWrite.js').sendWrite;
let askToWrite: typeof import('../../utils/confirmedWrite.js').askToWrite;
beforeEach(async () => {
    vi.resetModules(); // A new window: nothing is confirmed yet.
    ({ sendWrite, askToWrite } = await import('../../utils/confirmedWrite.js'));
    ask.mockReset().mockImplementation(async (_question: string, _options: unknown, button: string) => button);
});

const save = (send: (confirm?: string) => Promise<{ done: boolean }>, target = TARGET, everyTime = false) =>
    sendWrite(target, 'Save x?', 'Save', send, { everyTime });

describe('askToWrite', () => {
    it.each([
        ['the saved type', async () => ({ type: 'Production', resolvedType: 'Sandbox' }), 'Production'],
        ['that none is saved', async () => ({ resolvedType: 'Development' }), 'no saved type'],
        ['that the saved one says nothing', async () => ({ type: 'Unknown', resolvedType: 'Unknown' }), 'no saved type'],
        ['that it could not be read', async () => { throw new Error('damaged file'); }, 'saved type unknown'],
    ])('shows %s, not the type that is worked out', async (_what, read, shown) => {
        const envConfigGet = vi.fn(read);
        expect(await askToWrite({ envConfigGet } as never, TARGET, 'Delete x?', 'Delete')).toBe(true);
        expect(envConfigGet).toHaveBeenCalledExactlyOnceWith(A);
        expect(ask).toHaveBeenCalledExactlyOnceWith('Delete x?', { modal: true, detail: `Environment: Env A (${shown})\nProfile: p` }, 'Delete');
    });
});

describe('sendWrite', () => {
    it('asks nothing when the daemon does the write', async () => {
        const send = vi.fn(async () => ({ done: true }));
        expect(await save(send)).toEqual({ done: true });
        expect(send.mock.calls).toEqual([[]]);
        expect(ask).not.toHaveBeenCalled();
    });

    it('names the environment, the type the daemon read and the profile, then sends the address with the write', async () => {
        const send = write();
        expect(await save(send)).toEqual({ done: true });
        expect(send.mock.calls).toEqual([[], [A]]);
        expect(ask.mock.calls).toEqual([['Save x?', {
            modal: true, detail: 'Environment: Env A (Production)\nProfile: p\n\nYou are asked once for this environment in this window.',
        }, 'Save']]);
    });

    it('says so when the environment has no saved type', async () => {
        await save(write(() => null));
        expect(ask.mock.calls[0][1].detail).toContain('Environment: Env A (no saved type)');
    });

    it('writes nothing when the user does not confirm, and asks again the next time', async () => {
        ask.mockResolvedValueOnce(undefined);
        const send = write();
        expect(await save(send)).toBe('cancelled');
        expect(send.mock.calls).toEqual([[]]);
        expect(await save(send)).toEqual({ done: true });
        expect(ask).toHaveBeenCalledTimes(2);
    });

    it('asks once for an environment and profile, also when two writes start together', async () => {
        const send = write();
        await Promise.all([save(send), save(send)]);
        await save(send);
        expect(ask).toHaveBeenCalledTimes(1);
        expect(send.mock.calls.filter(call => call[0] === A)).toHaveLength(3);
    });

    it('asks again for another profile, another environment and another saved type', async () => {
        await save(write());
        await save(write(), { ...TARGET, profileName: `p#${'1'.repeat(64)}` });
        await save(write(undefined, 'https://b.crm.dynamics.com'), { ...TARGET, environmentUrl: 'https://b.crm.dynamics.com' });
        expect(ask).toHaveBeenCalledTimes(3);
        await save(write(() => null));
        expect(ask).toHaveBeenCalledTimes(4);
        await save(write(() => 'Production'));
        expect(ask).toHaveBeenCalledTimes(5);
    });

    it('asks each time where that is wanted, and does not count that answer for other writes', async () => {
        const send = write();
        await save(send, TARGET, true);
        await save(send, TARGET, true);
        await save(send);
        expect(ask).toHaveBeenCalledTimes(3);
        expect(ask.mock.calls[0][1].detail).toBe('Environment: Env A (Production)\nProfile: p');
    });

    it.each([
        ['another refusal', new ResponseError(-32000, 'no', { code: 'Environment.ConfirmationTargetMismatch', protectedEnvironment: { url: A, type: null } })],
        ['a refusal that names no environment', new ResponseError(-32000, 'no', { code: 'Environment.ConfirmationRequired' })],
        ['a lost connection', new Error('lost')],
    ])('passes on %s without asking or sending again', async (_what, error) => {
        const send = vi.fn(async () => { throw error; });
        await expect(save(send)).rejects.toBe(error);
        expect(send).toHaveBeenCalledTimes(1);
        expect(ask).not.toHaveBeenCalled();
    });

    it('passes on a failure of the confirmed write, and does not send it a third time', async () => {
        const send = write(() => 'Production');
        send.mockImplementationOnce(send.getMockImplementation()!).mockRejectedValueOnce(new Error('lost'));
        await expect(save(send)).rejects.toThrow('lost');
        expect(send).toHaveBeenCalledTimes(2);
    });
});
