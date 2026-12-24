import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';

import { beforeEach, describe, expect, it, vi } from 'vitest';

const host = vi.hoisted(() => ({ notices: [] as { options: any; closed: boolean; cancel: () => void }[] }));
vi.mock('vscode', () => ({
    ProgressLocation: { Notification: 15 },
    window: {
        withProgress: async (options: any, run: (progress: unknown, token: unknown) => Promise<void>) => {
            const notice = { options, closed: false, cancel: () => { /* set below */ } };
            host.notices.push(notice);
            await run({}, { onCancellationRequested: (listener: () => void) => { notice.cancel = listener; return { dispose: vi.fn() }; } });
            notice.closed = true;
        },
    },
}));

import type { DaemonClient } from '../../daemonClient.js';
import { registerBrowserSignInNotice } from '../../utils/browserSignIn.js';

it('is registered when the extension starts', () => {
    const start = readFileSync(resolve(__dirname, '../../extension.ts'), 'utf8');
    expect(start).toMatch(/^\s*registerBrowserSignInNotice\(client\);/m);
});

describe('the notice of a browser sign-in', () => {
    let started: (params: { id: string; username?: string; timeLimitMinutes: number }) => void;
    let ended: (params: { id: string }) => void;
    let state: (state: string) => void;
    const cancelBrowserSignIn = vi.fn(async () => undefined);

    beforeEach(() => {
        host.notices.length = 0;
        cancelBrowserSignIn.mockClear();
        registerBrowserSignInNotice({
            onBrowserSignIn: (handler: typeof started) => { started = handler; },
            onBrowserSignInEnded: (handler: typeof ended) => { ended = handler; },
            onDidChangeState: (handler: typeof state) => { state = handler; },
            cancelBrowserSignIn,
        } as unknown as DaemonClient);
    });

    it('says that a browser opened, for whom and for how long', () => {
        started({ id: 'a', username: 'pat@example.test', timeLimitMinutes: 5 });
        const { options } = host.notices[0];
        expect(options.title).toMatch(/A browser window has opened for pat@example\.test.*another screen.*5 minutes/);
        expect(options.cancellable).toBe(true);
    });

    it('stops that sign-in on Cancel', () => {
        started({ id: 'a', timeLimitMinutes: 5 });
        started({ id: 'b', timeLimitMinutes: 5 });
        host.notices[1].cancel();
        expect(cancelBrowserSignIn).toHaveBeenCalledExactlyOnceWith('b');
    });

    it('closes when that sign-in is over', async () => {
        started({ id: 'a', timeLimitMinutes: 5 });
        started({ id: 'b', timeLimitMinutes: 5 });
        ended({ id: 'a' });
        await vi.waitFor(() => expect(host.notices[0].closed).toBe(true));
        expect(host.notices[1].closed).toBe(false);
    });

    it('closes when the daemon stops', async () => {
        started({ id: 'a', timeLimitMinutes: 5 });
        state('reconnecting');
        await vi.waitFor(() => expect(host.notices[0].closed).toBe(true));
    });
});
