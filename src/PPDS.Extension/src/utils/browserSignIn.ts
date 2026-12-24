import * as vscode from 'vscode';

import type { DaemonClient } from '../daemonClient.js';

/**
 * Says that a browser window opened for a sign-in, and lets the user stop the wait. The daemon announces every one,
 * whichever request needed it: a new profile, a list of environments or a panel's first connection.
 */
export function registerBrowserSignInNotice(client: DaemonClient): void {
    const waiting = new Map<string, () => void>();

    async function cancel(id: string): Promise<void> {
        try {
            await client.cancelBrowserSignIn(id);
        } catch {
            // The daemon is gone, and the wait with it.
        }
    }

    client.onBrowserSignInEnded(({ id }) => waiting.get(id)?.());
    // A daemon that stopped cannot say that the wait is over.
    client.onDidChangeState(state => {
        if (state !== 'ready') for (const end of [...waiting.values()]) end();
    });

    client.onBrowserSignIn(({ id, username, timeLimitMinutes }) => {
        const ended = new Promise<void>(end => { waiting.set(id, end); });
        void vscode.window.withProgress(
            {
                location: vscode.ProgressLocation.Notification,
                title: `A browser window has opened${username ? ` for ${username}` : ''} to sign in. Finish there. `
                    + `It can be behind this window or on another screen. PPDS waits up to ${timeLimitMinutes} minutes.`,
                cancellable: true,
            },
            async (_progress, token) => {
                const cancelled = token.onCancellationRequested(() => { void cancel(id); });
                try {
                    await ended;
                } finally {
                    waiting.delete(id);
                    cancelled.dispose();
                }
            },
        );
    });
}
