import * as vscode from 'vscode';

import type { DaemonClient } from '../daemonClient.js';
import type { EnvironmentTreeItem } from '../views/profileTreeView.js';
import { showErrorWithReport } from '../utils/errorNotify.js';
import { selectorLabel, selects } from '../utils/profileSelector.js';

type EnvironmentNode = Pick<EnvironmentTreeItem, 'envUrl' | 'envDisplayName' | 'profileName'>;

async function showDetails(lines: string[]): Promise<void> {
    const selection = await vscode.window.showInformationMessage(
        lines.join('\n'),
        { modal: true },
        'Copy to Clipboard',
    );
    if (selection === 'Copy to Clipboard') {
        void vscode.env.clipboard.writeText(lines.join('\n'));
    }
}

/**
 * Whether the live connection (env/who, which always uses the active profile and its
 * environment) describes the node: same environment, and the node belongs to the active
 * profile. A node of another profile is never described with the active profile's identity.
 */
async function isActiveConnection(daemonClient: DaemonClient, item: EnvironmentNode | undefined, targetUrl: string, liveUrl: string): Promise<boolean> {
    const normalise = (u: string): string => u.replace(/\/+$/, '').toLowerCase();
    if (normalise(liveUrl) !== normalise(targetUrl)) return false;
    if (!item?.profileName) return true;
    const list = await daemonClient.authList();
    const active = list.profiles.find(p => p.isActive);
    return active !== undefined && selects(item.profileName, active);
}

/**
 * Registers the environment details command.
 *
 * Shows WhoAmI-based environment details (URL, version, org ID, user ID,
 * connected as) via an information message. Accepts an optional
 * EnvironmentTreeItem from the tree context menu, falling back to the
 * active profile's environment.
 */
export function registerEnvironmentDetailsCommand(
    context: vscode.ExtensionContext,
    daemonClient: DaemonClient,
): void {
    context.subscriptions.push(
        vscode.commands.registerCommand('ppds.environmentDetails', async (item?: EnvironmentNode) => {
            try {
                // Determine the target environment URL
                let targetUrl: string;
                if (item?.envUrl) {
                    targetUrl = item.envUrl;
                } else {
                    const who = await daemonClient.authWho();
                    if (!who.environment?.url) {
                        vscode.window.showInformationMessage('No environment selected.');
                        return;
                    }
                    targetUrl = who.environment.url;
                }

                // envWho() queries the live Dataverse connection, which is always the active
                // profile's environment. Verify it is the node's environment and profile.
                const activeEnv = await daemonClient.envWho();

                if (!await isActiveConnection(daemonClient, item, targetUrl, activeEnv.url)) {
                    // Another environment or another profile: show what we know from the tree item
                    await showDetails([
                        `Environment: ${item?.envDisplayName ?? targetUrl}`,
                        `URL: ${targetUrl}`,
                        ...(item?.profileName ? [`Profile: ${selectorLabel(item.profileName)}`] : []),
                        '',
                        'Full details (version, org ID, user) are only available for the active profile\'s environment.',
                    ]);
                    return;
                }

                const lines = [
                    `Environment: ${activeEnv.organizationName} (${activeEnv.url})`,
                    `Unique Name: ${activeEnv.uniqueName}`,
                    `Version: ${activeEnv.version}`,
                    `Organization ID: ${activeEnv.organizationId}`,
                    `User ID: ${activeEnv.userId}`,
                    `Business Unit ID: ${activeEnv.businessUnitId}`,
                    `Connected As: ${activeEnv.connectedAs}`,
                ];

                if (activeEnv.environmentType) {
                    lines.push(`Type: ${activeEnv.environmentType}`);
                }

                await showDetails(lines);
            } catch (error) {
                const message = error instanceof Error ? error.message : String(error);
                void showErrorWithReport(`Failed to get environment details: ${message}`);
            }
        }),
    );
}
