import * as vscode from 'vscode';
import { ErrorCodes, ResponseError } from 'vscode-jsonrpc/node';

import type { DaemonClient } from '../daemonClient.js';

import { selectorLabel } from './profileSelector.js';

/**
 * Writes to an environment that is saved as Production need the user's confirmation. Without a saved type, the type that
 * Dataverse reports counts: a sandbox, developer or trial environment needs none, any other does. The daemon has the
 * rule and refuses such a write before it writes anything; here is how the user is asked (#1722, #1728).
 */

/** Where a write goes. Taken once, before the user is asked, so that the answer and the write are about the same place. */
export interface WriteTarget {
    readonly environmentUrl: string | undefined;
    readonly profileName: string | undefined;
    readonly environmentName: string | undefined;
}

/** `type` is the saved type, or else the one Dataverse reports; null when neither is known. */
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

const NO_SAVED_TYPE = 'no saved type';

/**
 * The type an environment is saved with, in words for a question. The daemon goes by this type first.
 * The type a panel shows can be another one: it may come from discovery or from the address.
 */
export async function savedTypeOf(daemon: Pick<DaemonClient, 'envConfigGet'>, environmentUrl: string | undefined): Promise<string> {
    if (!environmentUrl) return 'saved type unknown';
    try {
        const { type } = await daemon.envConfigGet(environmentUrl);
        return type && type !== 'Unknown' ? type : NO_SAVED_TYPE;
    } catch {
        return 'saved type unknown';
    }
}

/** Asks about a write that always has a question, with the environment, its saved type and the profile under it. */
export async function askToWrite(
    daemon: Pick<DaemonClient, 'envConfigGet'>, target: WriteTarget, question: string, button: string,
): Promise<boolean> {
    return ask(target, await savedTypeOf(daemon, target.environmentUrl), question, button);
}

async function ask(target: WriteTarget, savedType: string, question: string, button: string, note?: string): Promise<boolean> {
    const name = target.environmentName ?? target.environmentUrl ?? 'the profile\'s environment';
    const lines = [`Environment: ${name} (${savedType})`];
    if (target.profileName) lines.push(`Profile: ${selectorLabel(target.profileName)}`);
    if (note) lines.push('', note);
    return await vscode.window.showWarningMessage(question, { modal: true, detail: lines.join('\n') }, button) === button;
}

/** The type that each environment and profile had when the user confirmed it in this window. */
const confirmed = new Map<string, string | null>();
/** The last question about an environment and profile, so that writes at the same time do not all ask. */
const questions = new Map<string, Promise<unknown>>();

async function isConfirmed(target: WriteTarget, asked: ProtectedEnvironment, question: string, button: string, everyTime: boolean): Promise<boolean> {
    const about = { ...target, environmentName: target.environmentName ?? asked.url };
    const savedType = asked.type ?? NO_SAVED_TYPE;
    if (everyTime) return ask(about, savedType, question, button);

    const key = `${asked.url}\n${target.profileName ?? ''}`;
    const previous = questions.get(key);
    const answer = (async (): Promise<boolean> => {
        await previous;
        if (confirmed.has(key) && confirmed.get(key) === asked.type) return true;
        const yes = await ask(about, savedType, question, button, 'You are asked once for this environment in this window.');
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
 * One yes covers later writes with the same profile in this window, until the type of the environment changes.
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
