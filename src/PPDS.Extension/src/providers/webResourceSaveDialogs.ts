import * as vscode from 'vscode';

import type { DaemonClient } from '../daemonClient.js';
import { describeWriteError } from '../utils/confirmedWrite.js';

import { createWebResourceUri, type ParsedWebResourceUri } from './webResourceUri.js';

/**
 * User-facing parts of saving a web resource: the conflict prompt, the
 * notification after a save, and the errors that stop a save. Throwing one of
 * these errors from writeFile keeps the document dirty, so no edit is lost.
 */

/** Result of reading the draft back after a confirmed update. */
export type VerificationOutcome = 'verified' | 'unverified' | 'diverged';

/** overwrite: write the local version. use-server / cancel: do not write. */
type ConflictChoice = 'overwrite' | 'use-server' | 'cancel';

/**
 * Asks how to resolve a conflict. "Compare First" opens a diff of the server
 * draft against the local-pending content, which the caller keeps readable
 * while this runs.
 */
export async function askConflictResolution(parsed: ParsedWebResourceUri): Promise<ConflictChoice> {
    const choice = await vscode.window.showWarningMessage(
        `"${parsed.filename}" was modified on the server since you opened it.`,
        { modal: true },
        'Compare First',
        'Overwrite',
        'Discard My Work',
    );
    if (choice === 'Overwrite') return 'overwrite';
    if (choice === 'Discard My Work') return 'use-server';
    if (choice !== 'Compare First') return 'cancel'; // Dismissed (X / Escape)

    const uriFor = (mode: 'server-current' | 'local-pending'): vscode.Uri =>
        createWebResourceUri(parsed.environmentId, parsed.webResourceId, parsed.filename, mode);
    await vscode.commands.executeCommand(
        'vscode.diff',
        uriFor('server-current'),
        uriFor('local-pending'),
        `Server ↔ Local: ${parsed.filename}`,
    );

    const resolution = await vscode.window.showWarningMessage(
        'How would you like to resolve this conflict?',
        { modal: true },
        'Save My Version',
        'Use Server Version',
    );
    if (resolution === 'Save My Version') return 'overwrite';
    if (resolution === 'Use Server Version') return 'use-server';
    return 'cancel'; // VS Code adds a Cancel button to every modal message
}

/**
 * Reports a completed save and offers to publish. Runs detached from the save:
 * its outcome must never turn a confirmed save into a failed one.
 */
export async function announceSave(
    daemon: Pick<DaemonClient, 'webResourcesPublish'>,
    parsed: ParsedWebResourceUri,
    envUrl: string,
    outcome: VerificationOutcome,
    profileName: string | undefined,
    onPublished: () => void,
): Promise<void> {
    try {
        if (outcome === 'unverified') {
            await vscode.window.showWarningMessage(
                `Saved: ${parsed.filename}, but the result could not be verified (saved, verification pending). ` +
                'It will be checked against the server before the next save.',
            );
            return;
        }
        if (outcome === 'diverged') {
            await vscode.window.showWarningMessage(
                `Saved: ${parsed.filename}, but the server now holds different content; someone else may have changed it. ` +
                'You will be asked before your next save overwrites it.',
            );
            return;
        }

        const action = await vscode.window.showInformationMessage(`Saved: ${parsed.filename} in ${new URL(envUrl).host}`, 'Publish');
        if (action !== 'Publish') return;

        try {
            await daemon.webResourcesPublish([parsed.webResourceId], envUrl, profileName, envUrl);
        } catch (error) {
            void vscode.window.showErrorMessage(
                `Saved "${parsed.filename}", but publishing failed: ${describeWriteError(error)}`,
            );
            return;
        }
        onPublished();
        void vscode.window.showInformationMessage(`Published: ${parsed.filename}`);
    } catch {
        // A notification failure must not surface as an unhandled rejection.
    }
}

// ── Save errors ─────────────────────────────────────────────────────────

export function noBaselineError(filename: string): Error {
    return vscode.FileSystemError.Unavailable(
        `Cannot save "${filename}": PPDS has no verified server copy of it to check for conflicts. ` +
        'Your changes were not saved. Copy them, run "File: Revert File" to load the server version, then paste and save again.',
    );
}

export function stateLostError(filename: string): Error {
    return vscode.FileSystemError.Unavailable(`Cannot save "${filename}": its server state was lost.`);
}

export function pendingCheckFailedError(filename: string, error: unknown): Error {
    return vscode.FileSystemError.Unavailable(
        `Cannot save "${filename}" yet: an earlier save could not be verified, and checking the server copy failed ` +
        `(${describeError(error)}). Your changes were not saved; try again.`,
    );
}

export function unknownModifiedOnError(filename: string): Error {
    return vscode.FileSystemError.Unavailable(
        `Cannot save "${filename}": the server did not report when it was last modified, ` +
        'so a conflicting change cannot be ruled out. Your changes were not saved.',
    );
}

export function unknownVersionError(filename: string): Error {
    return vscode.FileSystemError.Unavailable(
        `Cannot save "${filename}": the server did not report its version, ` +
        'so a change made during the save could be overwritten. Your changes were not saved.',
    );
}

export function notAcceptedError(filename: string): Error {
    return vscode.FileSystemError.Unavailable(
        `The server did not accept the save of "${filename}". Your changes were not saved.`,
    );
}

export function unconfirmedWriteError(filename: string, cause: unknown): Error {
    return vscode.FileSystemError.Unavailable(
        `The save of "${filename}" was not confirmed (${describeError(cause)}); the server may or may not have applied it. ` +
        'Your changes are still in the editor and are not marked as saved. Saving again first checks the server copy ' +
        'and asks before overwriting a different version.',
    );
}

// ── Discard My Work / Use Server Version ────────────────────────────────
// Every outcome fails the save: the local text was not written, so it must not be marked saved.

/** The server version could not be fetched; nothing was discarded. */
export function reloadFailedError(filename: string, cause: unknown): Error {
    return vscode.FileSystemError.Unavailable(
        `Could not load the server version of "${filename}" (${describeError(cause)}). ` +
        'Nothing was discarded: your changes are still in the editor and were not saved.',
    );
}

/** A guard stopped the reload before the editor was changed. */
export function discardRefusedError(filename: string, reason: string): Error {
    return vscode.FileSystemError.Unavailable(
        `Your changes to "${filename}" were not discarded because ${reason}. ` +
        'They are still in the editor and were not saved. To load the server version, run "File: Revert File".',
    );
}

/** The editor accepted an edit, but it does not hold exactly the server version afterwards. */
export function reloadUnconfirmedError(filename: string): Error {
    return vscode.FileSystemError.Unavailable(
        `PPDS could not confirm that the server version of "${filename}" was loaded into the editor. ` +
        'Nothing was saved or uploaded. Use Undo to get your changes back, or run "File: Revert File" to load the server version.',
    );
}

/** The server version is in the editor; the discarded text is not reported as saved. */
export function serverVersionLoadedError(filename: string): Error {
    return vscode.FileSystemError.Unavailable(
        `Your changes to "${filename}" were discarded and the server version is now in the editor. ` +
        'Nothing was uploaded, and the file is not marked as saved. Saving it again without further changes ' +
        'writes nothing to the server; Undo brings your changes back.',
    );
}

export function cancelledError(filename: string): Error {
    return vscode.FileSystemError.Unavailable(
        `Save of "${filename}" was cancelled. Your changes were not saved.`,
    );
}

function describeError(error: unknown): string {
    return error instanceof Error ? error.message : String(error);
}
