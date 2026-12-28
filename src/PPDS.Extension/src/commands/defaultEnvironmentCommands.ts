import * as vscode from 'vscode';

import type { DaemonClient } from '../daemonClient.js';
import { acceptEnvironmentUrl, secureEnvironmentUrl } from '../utils/environmentAddress.js';
import { showErrorWithReport } from '../utils/errorNotify.js';
import { profileSelector } from '../utils/profileSelector.js';

/**
 * Changing the default environment (#1726).
 *
 * The default environment is the active profile's saved environment in the shared profile store; the
 * PPDS CLI and MCP server use it whenever no environment is given. The extension changes it only
 * through the two commands registered here, and only after a modal confirmation that names the profile,
 * the current default and the new one. Selecting an environment in the Profiles tree never changes it.
 */

/** The modal's confirming button. Anything else, including dismissing the modal, cancels. */
export const CHANGE_DEFAULT_BUTTON = 'Change Default';

/** An environment the user asked to make the default. */
export interface DefaultEnvironmentTarget {
    envUrl: string;
    envDisplayName: string;
}

export type SetDefaultOutcome = 'changed' | 'cancelled' | 'unchanged' | 'no-active-profile';

type DefaultEnvironmentClient = Pick<DaemonClient, 'authList' | 'envSelect'>;

/** Asks the user; resolves true only when they chose {@link CHANGE_DEFAULT_BUTTON}. */
export type ConfirmChange = (message: string, detail: string) => Promise<boolean>;

function normalizeUrl(url: string): string {
    return secureEnvironmentUrl(url.trim()).replace(/\/+$/, '').toLowerCase();
}

function describeEnvironment(displayName: string | null | undefined, url: string): string {
    return displayName && normalizeUrl(displayName) !== normalizeUrl(url)
        ? `${displayName} (${url})`
        : url;
}

/** Shows the modal warning used by both commands. */
async function confirmDefaultChange(message: string, detail: string): Promise<boolean> {
    const choice = await vscode.window.showWarningMessage(message, { modal: true, detail }, CHANGE_DEFAULT_BUTTON);
    return choice === CHANGE_DEFAULT_BUTTON;
}

/**
 * Changes the active profile's default environment to {@link target} after the user confirms a modal
 * that names the profile, the current default and the new one. Sends `env/select` only on that yes,
 * and tells the user what changed.
 */
export async function setDefaultEnvironment(
    daemonClient: DefaultEnvironmentClient,
    target: DefaultEnvironmentTarget,
    confirm: ConfirmChange = confirmDefaultChange,
    beforeSelect?: () => Promise<void>,
): Promise<SetDefaultOutcome> {
    const list = await daemonClient.authList();
    const active = list.profiles.find(p => p.isActive);
    if (!active) {
        void vscode.window.showWarningMessage(
            'No active profile. Select a profile before setting a default environment.');
        return 'no-active-profile';
    }

    const profileName = active.name ?? `Profile ${active.index}`;
    const newLabel = describeEnvironment(target.envDisplayName, target.envUrl);
    const current = active.environment;

    if (current && normalizeUrl(current.url) === normalizeUrl(target.envUrl)) {
        void vscode.window.showInformationMessage(
            `${newLabel} is already the default environment for profile "${profileName}".`);
        return 'unchanged';
    }

    const currentLabel = current ? describeEnvironment(current.displayName, current.url) : '(none)';
    const confirmed = await confirm(
        `Change the default environment for profile "${profileName}" from ${currentLabel} to ${newLabel}?`,
        'The PPDS CLI and MCP server use the default environment for every command that does not name '
        + 'an environment.',
    );
    if (!confirmed) {
        return 'cancelled';
    }

    await beforeSelect?.();
    const result = await daemonClient.envSelect(target.envUrl, profileSelector(active));
    const resultLabel = describeEnvironment(result.displayName, result.url);
    void vscode.window.showInformationMessage(
        `Default environment for profile "${profileName}" changed from ${currentLabel} to ${resultLabel}.`);
    return 'changed';
}

/**
 * Registers `ppds.setDefaultEnvironment` (the "Set as Default" context-menu action on an environment)
 * and `ppds.switchProfileEnvironmentManual` (the "Set Default Environment by URL..." tree node).
 */
export function registerDefaultEnvironmentCommands(
    context: vscode.ExtensionContext,
    daemonClient: DaemonClient,
    onChanged: () => void,
): void {
    context.subscriptions.push(
        vscode.commands.registerCommand('ppds.setDefaultEnvironment', async (item?: DefaultEnvironmentTarget) => {
            if (!item?.envUrl) return;
            try {
                const outcome = await setDefaultEnvironment(daemonClient, item);
                if (outcome === 'changed') onChanged();
            } catch (err) {
                const msg = err instanceof Error ? err.message : String(err);
                void showErrorWithReport(`Failed to set default environment: ${msg}`);
            }
        }),

        vscode.commands.registerCommand('ppds.switchProfileEnvironmentManual', async () => {
            const url = await vscode.window.showInputBox({
                title: 'Set Default Environment by URL',
                prompt: 'Enter the full URL (e.g., https://myorg.crm.dynamics.com). You will be asked to confirm the change of default.',
                placeHolder: 'https://myorg.crm.dynamics.com',
                ignoreFocusOut: true,
                validateInput: (value) => {
                    if (!value.trim()) return 'URL is required';
                    try { new URL(value.trim()); return undefined; }
                    catch { return 'Enter a valid URL'; }
                },
            });
            if (!url) return;
            const trimmedUrl = acceptEnvironmentUrl(url.trim(), vscode.window);
            try {
                // Saved to environments.json only once the change of default is confirmed.
                const outcome = await setDefaultEnvironment(
                    daemonClient,
                    { envUrl: trimmedUrl, envDisplayName: trimmedUrl },
                    confirmDefaultChange,
                    async () => { await daemonClient.envConfigSet({ environmentUrl: trimmedUrl }); },
                );
                if (outcome === 'changed') onChanged();
            } catch (err) {
                const msg = err instanceof Error ? err.message : String(err);
                void showErrorWithReport(`Failed to set default environment: ${msg}`);
            }
        }),
    );
}
