import * as vscode from 'vscode';
import { ErrorCodes, ResponseError } from 'vscode-jsonrpc/node';

import { selectorLabel } from './profileSelector.js';

/**
 * Writes to an environment that is saved as Production, or has no saved type, need the user's confirmation. The
 * daemon has the rule and refuses such a write before it does anything; here is how the user is asked (#1722, #1728).
 */

/** Where a write goes. Taken once, before the user is asked, so that the answer and the write are about the same place. */
export interface WriteTarget {
    readonly environmentUrl: string | undefined;
    readonly profileName: string | undefined;
    readonly environmentName: string | undefined;
    /** The type as the panel shows it. */
    readonly environmentType?: string | null;
}

interface ProtectedEnvironment { url: string; type: string | null }

/** The environment the daemon wants confirmed, or undefined when `error` is something else. */
function confirmationNeeded(error: unknown): ProtectedEnvironment | undefined {
    if (!(error instanceof ResponseError)) return undefined;
    const data = error.data as { code?: unknown; protectedEnvironment?: { url?: unknown; type?: unknown } } | undefined;
    const url = data?.protectedEnvironment?.url;
    if (data?.code !== 'Environment.ConfirmationRequired' || typeof url !== 'string') return undefined;
    const type = data.protectedEnvironment?.type;
    return { url, type: typeof type === 'string' ? type : null };
}

/** Asks one question about a write, with the environment, its type and the profile under it. */
export async function askToWrite(target: WriteTarget, question: string, button: string, note?: string): Promise<boolean> {
    const name = target.environmentName ?? target.environmentUrl ?? 'the profile\'s environment';
    const lines = [`Environment: ${name}${target.environmentType ? ` (${target.environmentType})` : ''}`];
    if (target.profileName) lines.push(`Profile: ${selectorLabel(target.profileName)}`);
    if (note) lines.push('', note);
    return await vscode.window.showWarningMessage(question, { modal: true, detail: lines.join('\n') }, button) === button;
}

/** The saved type that each environment and profile had when the user confirmed it in this window. */
const confirmed = new Map<string, string | null>();
/** The last question about an environment and profile, so that writes at the same time do not all ask. */
const questions = new Map<string, Promise<unknown>>();

async function isConfirmed(target: WriteTarget, asked: ProtectedEnvironment, question: string, button: string, everyTime: boolean): Promise<boolean> {
    const about = { ...target, environmentName: target.environmentName ?? asked.url, environmentType: asked.type ?? 'no saved type' };
    if (everyTime) return askToWrite(about, question, button);

    const key = `${asked.url}\n${target.profileName ?? ''}`;
    const previous = questions.get(key);
    const answer = (async (): Promise<boolean> => {
        await previous;
        if (confirmed.has(key) && confirmed.get(key) === asked.type) return true;
        const yes = await askToWrite(about, question, button, 'You are asked once for this environment in this window.');
        if (yes) confirmed.set(key, asked.type);
        return yes;
    })();
    questions.set(key, answer.catch(() => undefined));
    return answer;
}

/**
 * Sends a write that has no question of its own. When the daemon wants the environment confirmed, asks the user and
 * sends it again with the confirmation. The daemon refuses before it writes, so the change is never made twice.
 *
 * One yes covers later writes with the same profile in this window, until the saved type of the environment changes.
 * `everyTime` asks each time instead. Resolves to 'cancelled' when the user does not confirm.
 */
export async function sendWrite<T>(
    target: WriteTarget,
    question: string,
    button: string,
    send: (confirmEnvironment?: string) => Promise<T>,
    { everyTime = false } = {},
): Promise<T | 'cancelled'> {
    try {
        return await send();
    } catch (error) {
        const asked = confirmationNeeded(error);
        if (!asked) throw error;
        return await isConfirmed(target, asked, question, button, everyTime) ? await send(asked.url) : 'cancelled';
    }
}

/**
 * What went wrong with a write. When the daemon ends or is restarted before it answers, nobody knows whether the
 * change was made: the text says that, because trying again could make it twice. `describe` words any other error.
 */
export function describeWriteError(
    error: unknown,
    describe: (error: unknown) => string = e => e instanceof Error ? e.message : String(e),
): string {
    return error instanceof ResponseError && error.code === ErrorCodes.PendingResponseRejected
        ? 'the PPDS daemon ended before it answered, so the change may have been made. Check it before you try again.'
        : describe(error);
}
