import { ResponseError } from 'vscode-jsonrpc/node';
import * as vscode from 'vscode';

import type { DaemonClient } from '../daemonClient.js';

/**
 * Structured error codes from the daemon RPC layer.
 * These mirror ErrorCodes in PPDS.Cli.Infrastructure.Errors.ErrorCodes (C#).
 * The daemon sends errors as RpcErrorData in the ResponseError.data property.
 * Auth.InsufficientPermissions is left out: signing in again does not give a missing permission.
 */
const AUTH_ERROR_CODES = new Set([
    'Auth.NoActiveProfile',
    'Auth.ProfileNotFound',
    'Auth.Expired',
    'Auth.InvalidCredentials',
    'Auth.CertificateError',
]);

/** What the daemon answers to a request that the client cancelled. */
const REQUEST_CANCELLED = -32800;

/**
 * Type guard for RPC error data payload sent by the daemon.
 * The daemon's RpcException stores a RpcErrorData object in ErrorData,
 * which arrives as the `data` property of a vscode-jsonrpc ResponseError.
 */
interface RpcErrorData {
    code: string;
    message: string;
    details?: string;
    target?: string;
}

function isRpcErrorData(value: unknown): value is RpcErrorData {
    return (
        typeof value === 'object' &&
        value !== null &&
        'code' in value &&
        typeof (value as RpcErrorData).code === 'string'
    );
}

/** The structured code of a failure that the daemon reported. */
export function daemonErrorCode(error: unknown): string | undefined {
    const data: unknown = error instanceof ResponseError ? error.data : undefined;
    return isRpcErrorData(data) ? data.code : undefined;
}

/** Whether the user stopped the request, by its own Cancel or by that of the sign-in it waited for. */
export function isCancelled(error: unknown): boolean {
    return daemonErrorCode(error) === 'Operation.Cancelled'
        || (error instanceof ResponseError && error.code === REQUEST_CANCELLED);
}

/**
 * Detect authentication errors from daemon RPC responses.
 *
 * Prefers structured error codes from the daemon's RpcErrorData payload,
 * falling back to message heuristics for non-RPC errors (e.g., network
 * failures or errors from other sources).
 */
export function isAuthError(error: unknown): boolean {
    // Prefer structured error codes from daemon RPC
    const code = daemonErrorCode(error);
    if (code !== undefined) return AUTH_ERROR_CODES.has(code);

    // Fallback for non-RPC errors (network errors, SDK exceptions, etc.)
    const msg = error instanceof Error ? error.message : String(error);
    const lower = msg.toLowerCase();
    return (
        lower.includes('unauthorized') ||
        /\b401\b/.test(lower) ||
        lower.includes('authentication failed') ||
        lower.includes('token expired') ||
        lower.includes('token has expired') ||
        lower.includes('invalid_grant') ||
        lower.includes('aadsts')
    );
}

/**
 * Shared auth-error retry handler for panels.
 * Shows a re-authentication prompt when an auth error is detected,
 * invalidates the cached tokens of the profile the failed request used,
 * and retries the operation once.
 *
 * Note: DataverseNotebookController has different auth-error semantics
 * (no retry, shows "re-execute" message) and does NOT use this helper.
 *
 * @param profileName The profile the panel sent with the failed request (the panel's
 *          own profile, which need not be the active one). Its tokens are the ones
 *          invalidated. Pass `undefined` only when the request named no profile, so
 *          the daemon used the active profile; the active profile is then invalidated.
 * @returns true if the retry succeeded (caller should return early),
 *          false otherwise (caller should show error to user)
 */
export async function handleAuthError(
    daemon: DaemonClient,
    error: unknown,
    isRetry: boolean,
    retry: () => Promise<void>,
    profileName: string | undefined,
): Promise<boolean> {
    if (!isAuthError(error) || isRetry) return false;

    const action = await vscode.window.showErrorMessage(
        'Session expired. Re-authenticate?',
        'Re-authenticate', 'Cancel',
    );
    if (action !== 'Re-authenticate') return false;

    try {
        let profileId = profileName;
        if (!profileId) {
            const who = await daemon.authWho();
            profileId = who.name ?? String(who.index);
        }
        await daemon.profilesInvalidate(profileId);
    } catch {
        // If invalidation fails, proceed with retry anyway
    }

    try {
        await retry();
        return true;
    } catch {
        return false;
    }
}
