import * as vscode from 'vscode';

import type { DaemonClient, AuthWhoResponse } from '../daemonClient.js';
import type { ProfileCreateResponse, ProfileInfo } from '../types.js';
import { acceptEnvironmentUrl } from '../utils/environmentAddress.js';
import { showErrorWithReport } from '../utils/errorNotify.js';
import { isCancelled } from '../utils/errorUtils.js';
import { profileSelector } from '../utils/profileSelector.js';

/** What a command needs of the profile the user chose in the tree. */
type ShownProfile = Pick<ProfileInfo, 'index' | 'name' | 'profileIdentity'>;

/**
 * Registers all profile management commands and returns the disposables.
 *
 * Commands registered:
 * - ppds.selectProfile   — switch the active profile (tree context menu / quick pick)
 * - ppds.listProfiles    — quick-pick list of profiles (command palette)
 * - ppds.profileDetails  — read-only detail view for the clicked profile, or the active one
 * - ppds.createProfile   — multi-step wizard for creating a new auth profile
 * - ppds.deleteProfile   — delete a profile with confirmation
 * - ppds.renameProfile   — rename a profile via input box
 * - ppds.refreshProfiles — refresh the profiles tree view
 */
export function registerProfileCommands(
    context: vscode.ExtensionContext,
    daemonClient: DaemonClient,
    refreshProfiles: () => void,
): void {

    // ── Device Code Handler (registered once, not per createProfile call) ─
    daemonClient.onDeviceCode(({ userCode, verificationUrl, message, profileName }) => {
        void (async (): Promise<void> => {
            const baseMessage = message || `Enter code: ${userCode}`;
            const display = profileName
                ? `Profile "${profileName}" needs re-authentication. ${baseMessage}`
                : baseMessage;
            const action = await vscode.window.showInformationMessage(
                display,
                { modal: false },
                'Open Browser', 'Copy Code'
            );
            if (action === 'Open Browser') {
                await vscode.env.openExternal(vscode.Uri.parse(verificationUrl));
            } else if (action === 'Copy Code') {
                await vscode.env.clipboard.writeText(userCode);
            }
        })();
    });

    // ── Refresh Profiles ────────────────────────────────────────────────
    context.subscriptions.push(
        vscode.commands.registerCommand('ppds.refreshProfiles', () => {
            refreshProfiles();
        }),
    );

    // ── Select Profile (tree context menu / inline button) ──────────────
    context.subscriptions.push(
        vscode.commands.registerCommand('ppds.selectProfile', async (item: unknown) => {
            const profileItem = item as { profile?: ShownProfile } | undefined;
            if (!profileItem?.profile) {
                return;
            }
            try {
                const { index, name } = profileItem.profile;
                await daemonClient.authSelect({ name: profileSelector(profileItem.profile) });
                refreshProfiles();
                vscode.window.showInformationMessage(`Switched to profile: ${name ?? `Profile ${index}`}`);
            } catch (error) {
                const message = error instanceof Error ? error.message : String(error);
                void showErrorWithReport(`Failed to select profile: ${message}`);
            }
        }),
    );

    // ── List Profiles (command palette quick pick) ──────────────────────

    interface ProfileQuickPickItem extends vscode.QuickPickItem {
        profile: ProfileInfo;
    }

    context.subscriptions.push(
        vscode.commands.registerCommand('ppds.listProfiles', async () => {
            try {
                const result = await daemonClient.authList();

                if (result.profiles.length === 0) {
                    vscode.window.showInformationMessage(
                        'No authentication profiles found. Use "ppds auth create" to create one.',
                    );
                    return;
                }

                const items: ProfileQuickPickItem[] = result.profiles.map(p => {
                    const baseName = p.name ?? `Profile ${p.index}`;
                    return {
                        label: p.isActive ? `$(check) ${baseName}` : baseName,
                        description: p.environment?.displayName ?? undefined,
                        detail: p.identity
                            ? `${p.identity} · ${p.authMethod}`
                            : p.authMethod,
                        profile: p,
                    };
                });

                const selected = await vscode.window.showQuickPick(items, {
                    title: 'Authentication Profiles',
                    placeHolder: 'Select a profile to switch',
                    ignoreFocusOut: true,
                });

                if (selected) {
                    try {
                        const p = selected.profile;
                        await daemonClient.authSelect({ name: profileSelector(p) });
                        refreshProfiles();
                        const switchedTo = p.name ?? `Profile ${p.index}`;
                        vscode.window.showInformationMessage(`Switched to profile: ${switchedTo}`);
                    } catch (error) {
                        const message = error instanceof Error ? error.message : String(error);
                        void showErrorWithReport(`Failed to switch profile: ${message}`);
                    }
                }
            } catch (error) {
                const message = error instanceof Error ? error.message : String(error);
                void showErrorWithReport(`Failed to list profiles: ${message}`);
            }
        }),
    );

    // ── Profile Details ─────────────────────────────────────────────────
    context.subscriptions.push(
        vscode.commands.registerCommand('ppds.profileDetails', async (item?: unknown) => {
            const clicked = (item as { profile?: ProfileInfo } | undefined)?.profile;
            try {
                // The daemon has the full details of the active profile only.
                if (clicked && !clicked.isActive) return await showProfileDetails(savedDetails(clicked), false);
                const who = await daemonClient.authWho();
                // Another profile can have become the active one since the tree was drawn.
                if (clicked && clicked.profileIdentity !== who.profileIdentity) return await showProfileDetails(savedDetails(clicked), false);
                await showProfileDetails(who, true);
            } catch (error) {
                const message = error instanceof Error ? error.message : String(error);
                void showErrorWithReport(`Failed to get profile details: ${message}`);
            }
        }),
    );

    // ── Create Profile ──────────────────────────────────────────────────
    context.subscriptions.push(
        vscode.commands.registerCommand('ppds.createProfile', async () => {
            try {
                await runCreateProfileWizard(daemonClient, refreshProfiles);
            } catch (error) {
                const message = error instanceof Error ? error.message : String(error);
                void showErrorWithReport(`Failed to create profile: ${message}`);
            }
        }),
    );

    // ── Delete Profile ──────────────────────────────────────────────────
    context.subscriptions.push(
        vscode.commands.registerCommand('ppds.deleteProfile', async (item: unknown) => {
            try {
                await runDeleteProfile(item, daemonClient, refreshProfiles);
            } catch (error) {
                const message = error instanceof Error ? error.message : String(error);
                void showErrorWithReport(`Failed to delete profile: ${message}`);
            }
        }),
    );

    // ── Rename Profile ──────────────────────────────────────────────────
    context.subscriptions.push(
        vscode.commands.registerCommand('ppds.renameProfile', async (item: unknown) => {
            try {
                await runRenameProfile(item, daemonClient, refreshProfiles);
            } catch (error) {
                const message = error instanceof Error ? error.message : String(error);
                void showErrorWithReport(`Failed to rename profile: ${message}`);
            }
        }),
    );

    // ── Invalidate Profile Tokens ──────────────────────────────────────
    context.subscriptions.push(
        vscode.commands.registerCommand('ppds.invalidateProfile', async (item: unknown) => {
            try {
                const profileItem = item as { profile?: ShownProfile } | undefined;
                if (!profileItem?.profile) {
                    vscode.window.showWarningMessage('No profile selected.');
                    return;
                }

                const { name, index } = profileItem.profile;
                const displayName = name ?? `Profile ${index}`;

                const confirm = await vscode.window.showWarningMessage(
                    `Invalidate cached tokens for "${displayName}"? You will need to re-authenticate.`,
                    { modal: true },
                    'Invalidate',
                );

                if (confirm !== 'Invalidate') {
                    return;
                }

                await daemonClient.profilesInvalidate(profileSelector(profileItem.profile));
                refreshProfiles();
                vscode.window.showInformationMessage(`Tokens invalidated for "${displayName}".`);
            } catch (error) {
                const message = error instanceof Error ? error.message : String(error);
                void showErrorWithReport(`Failed to invalidate tokens: ${message}`);
            }
        }),
    );
}

// ── Profile Details ─────────────────────────────────────────────────────────

/** What the list of profiles tells about one of them. */
function savedDetails(profile: ProfileInfo): AuthWhoResponse {
    const { environment } = profile;
    return {
        index: profile.index, name: profile.name, authMethod: profile.authMethod, cloud: profile.cloud,
        username: profile.identity, applicationId: null, tenantId: null, objectId: null, tokenExpiresOn: null, tokenStatus: null,
        environment: environment && { ...environment, uniqueName: null, organizationId: null, type: null, region: null },
        createdAt: profile.createdAt, lastUsedAt: profile.lastUsedAt,
    };
}

/**
 * Shows a read-only QuickPick detail view with all profile information
 * organized into logical sections.
 */
async function showProfileDetails(who: AuthWhoResponse, isActive: boolean): Promise<void> {
    const items: vscode.QuickPickItem[] = [];

    // ── Identity Section ────────────────────────────────────────────
    items.push({ label: 'Identity', kind: vscode.QuickPickItemKind.Separator });
    items.push({
        label: `$(person) ${who.name ?? '(unnamed)'}`,
        detail: who.username ?? who.applicationId ?? '(unknown)',
        description: 'Name',
    });
    items.push({
        label: `$(key) ${who.authMethod}`,
        description: 'Auth Method',
    });
    items.push({
        label: `$(cloud) ${who.cloud}`,
        description: 'Cloud',
    });
    if (who.tenantId) {
        items.push({
            label: `$(organization) ${who.tenantId}`,
            description: 'Tenant ID',
        });
    }
    if (who.objectId) {
        items.push({
            label: `$(tag) ${who.objectId}`,
            description: 'Object ID',
        });
    }

    // ── Token Section ───────────────────────────────────────────────
    items.push({ label: 'Token', kind: vscode.QuickPickItemKind.Separator });
    items.push(isActive
        ? { label: `${getTokenStatusIcon(who.tokenStatus)} ${who.tokenStatus ?? 'Unknown'}`, description: 'Token Status' }
        : { label: '$(info) Shown for the active profile only', description: 'Token Status and Tenant ID' });
    if (who.tokenExpiresOn) {
        const countdown = formatCountdown(who.tokenExpiresOn);
        items.push({
            label: `$(clock) ${formatDateTime(who.tokenExpiresOn)}`,
            description: countdown ? `Expires (${countdown})` : 'Expires',
        });
    }

    // ── Environment Section ─────────────────────────────────────────
    if (who.environment) {
        items.push({ label: 'Environment', kind: vscode.QuickPickItemKind.Separator });
        items.push({
            label: `$(globe) ${who.environment.displayName}`,
            description: 'Display Name',
        });
        items.push({
            label: `$(link) ${who.environment.url}`,
            description: 'URL',
        });
        if (who.environment.type) {
            items.push({
                label: `$(server) ${who.environment.type}`,
                description: 'Type',
            });
        }
        if (who.environment.region) {
            items.push({
                label: `$(location) ${who.environment.region}`,
                description: 'Region',
            });
        }
    }

    // ── Usage Section ───────────────────────────────────────────────
    items.push({ label: 'Usage', kind: vscode.QuickPickItemKind.Separator });
    if (who.createdAt) {
        items.push({
            label: `$(calendar) ${formatDateTime(who.createdAt)}`,
            description: 'Created',
        });
    }
    if (who.lastUsedAt) {
        items.push({
            label: `$(history) ${formatDateTime(who.lastUsedAt)}`,
            description: 'Last Used',
        });
    }

    await vscode.window.showQuickPick(items, {
        title: `Profile Details: ${who.name ?? `Profile ${who.index}`}`,
        placeHolder: 'Profile information (read-only)',
        canPickMany: false,
        ignoreFocusOut: true,
    });
}

function getTokenStatusIcon(status: string | null): string {
    switch (status?.toLowerCase()) {
        case 'valid':
        case 'active':
            return '$(pass-filled)';
        case 'expired':
        case 'invalid':
            return '$(error)';
        default:
            return '$(circle-outline)';
    }
}

function formatDateTime(iso: string): string {
    try {
        const date = new Date(iso);
        return date.toLocaleString();
    } catch {
        return iso;
    }
}

function formatCountdown(iso: string): string | null {
    try {
        const expiresAt = new Date(iso).getTime();
        const now = Date.now();
        const diffMs = expiresAt - now;
        if (diffMs <= 0) { return 'expired'; }
        const totalMinutes = Math.floor(diffMs / 60000);
        const hours = Math.floor(totalMinutes / 60);
        const minutes = totalMinutes % 60;
        if (hours > 0) { return `${hours}h ${minutes}m`; }
        return `${minutes}m`;
    } catch {
        return null;
    }
}

// ── Create Profile Wizard ───────────────────────────────────────────────────

interface AuthMethodOption extends vscode.QuickPickItem {
    authMethodId: string;
}

async function runCreateProfileWizard(
    daemonClient: DaemonClient,
    refreshProfiles: () => void,
): Promise<void> {
    // Step 1: Choose auth method
    const authMethods: AuthMethodOption[] = [
        {
            label: '$(browser) Device Code',
            description: 'Authenticate via a code shown in a notification',
            authMethodId: 'DeviceCode',
        },
        {
            label: '$(globe) Interactive Browser',
            description: 'Opens a browser window for authentication',
            authMethodId: 'InteractiveBrowser',
        },
        {
            label: '$(lock) Client Secret',
            description: 'Service principal with client secret',
            authMethodId: 'ClientSecret',
        },
        {
            label: '$(file) Certificate File',
            description: 'Service principal with certificate file (.pfx)',
            authMethodId: 'CertificateFile',
        },
        // Certificate Store is only available on Windows
        ...(process.platform === 'win32' ? [{
            label: '$(shield) Certificate Store',
            description: 'Service principal with certificate from Windows certificate store',
            authMethodId: 'CertificateStore',
        }] : []),
        {
            label: '$(account) Username & Password',
            description: 'Resource owner password credentials (legacy)',
            authMethodId: 'UsernamePassword',
        },
    ];

    const selectedMethod = await vscode.window.showQuickPick(authMethods, {
        title: 'Create Profile (Step 1/3): Authentication Method',
        placeHolder: 'Select an authentication method',
        ignoreFocusOut: true,
    });

    if (!selectedMethod) {
        return; // User cancelled
    }

    // Step 2: Profile name
    const isSPN = ['ClientSecret', 'CertificateFile', 'CertificateStore'].includes(
        selectedMethod.authMethodId,
    );

    const profileName = await vscode.window.showInputBox({
        title: 'Create Profile (Step 2/3): Profile Name',
        prompt: isSPN ? 'Enter a name for this profile (required for service principals)' : 'Enter a name for this profile (optional)',
        placeHolder: 'e.g., Dev Environment, Production SPN',
        ignoreFocusOut: true,
        validateInput: (value) => {
            if (isSPN && !value.trim()) {
                return 'Profile name is required for service principal authentication';
            }
            return undefined;
        },
    });

    if (profileName === undefined) {
        return; // User cancelled
    }

    // Step 3: Method-specific parameters
    const params = await collectAuthMethodParams(selectedMethod.authMethodId);
    if (!params) {
        return; // User cancelled during param collection
    }

    // A browser sign-in has its own notification with Cancel (registerBrowserSignInNotice), so this one is in the
    // status bar. A device code can be waited for here. The other methods wait for nobody.
    const usesBrowser = selectedMethod.authMethodId === 'InteractiveBrowser';
    const usesDeviceCode = selectedMethod.authMethodId === 'DeviceCode';
    let created: ProfileCreateResponse;
    try {
        created = await vscode.window.withProgress(
            {
                location: usesBrowser ? vscode.ProgressLocation.Window : vscode.ProgressLocation.Notification,
                title: 'Creating authentication profile...',
                cancellable: usesDeviceCode,
            },
            async (_progress, token) => {
                return daemonClient.profilesCreate({
                    name: profileName.trim() || undefined,
                    authMethod: selectedMethod.authMethodId,
                    ...params,
                }, usesDeviceCode ? token : undefined);
            },
        );
    } catch (error) {
        if (!isCancelled(error)) throw error;
        vscode.window.showInformationMessage('Sign-in cancelled. No profile was created.');
        return;
    }

    refreshProfiles();
    vscode.window.showInformationMessage(
        `Profile created successfully (${selectedMethod.authMethodId})`,
    );

    // For user-based auth, discover environments and let user pick inline
    const isUserBased = selectedMethod.authMethodId === 'DeviceCode'
        || selectedMethod.authMethodId === 'InteractiveBrowser';

    if (isUserBased) {
        try {
            const envResult = await vscode.window.withProgress(
                {
                    location: vscode.ProgressLocation.Notification,
                    title: 'Discovering environments...',
                    cancellable: false,
                },
                () => daemonClient.envList(undefined, undefined, profileSelector(created)),
            );

            if (envResult.environments.length > 0) {
                const envItems = envResult.environments.map(env => ({
                    label: env.friendlyName,
                    description: env.type ? `[${env.type}]` : undefined,
                    detail: env.apiUrl,
                    apiUrl: env.apiUrl,
                }));

                const selectedEnv = await vscode.window.showQuickPick(envItems, {
                    title: 'Select Default Environment',
                    placeHolder: 'Choose a Dataverse environment for this profile',
                    ignoreFocusOut: true,
                });

                if (selectedEnv) {
                    await daemonClient.envSelect(selectedEnv.apiUrl, profileSelector(created));
                    refreshProfiles();
                }
            }
        } catch {
            // Environment discovery failed — not critical, user can select later
        }
    }
}

interface AuthParams {
    environmentUrl?: string;
    applicationId?: string;
    clientSecret?: string;
    tenantId?: string;
    certificatePath?: string;
    certificatePassword?: string;
    certificateThumbprint?: string;
    username?: string;
    password?: string;
}

async function collectAuthMethodParams(authMethodId: string): Promise<AuthParams | null> {
    const params: AuthParams = {};

    const isUserBased = authMethodId === 'DeviceCode' || authMethodId === 'InteractiveBrowser';

    // User-based flows discover environments after authentication.
    // SPNs require the URL upfront to scope the token.
    if (!isUserBased) {
        const envUrl = await vscode.window.showInputBox({
            title: 'Create Profile: Environment URL',
            prompt: 'Enter the Dataverse environment URL',
            placeHolder: 'https://org.crm.dynamics.com',
            ignoreFocusOut: true,
            validateInput: (value) => {
                if (!value.trim()) {
                    return 'Environment URL is required for service principal authentication';
                }
                try {
                    new URL(value);
                } catch {
                    return 'Enter a valid URL (e.g., https://org.crm.dynamics.com)';
                }
                return undefined;
            },
        });

        if (envUrl === undefined) {
            return null;
        }
        params.environmentUrl = acceptEnvironmentUrl(envUrl.trim(), vscode.window);
    }

    switch (authMethodId) {
        case 'DeviceCode':
        case 'InteractiveBrowser':
            // No additional params needed for user-based auth
            break;

        case 'ClientSecret': {
            const appId = await vscode.window.showInputBox({
                title: 'Create Profile: Application (Client) ID',
                prompt: 'Enter the Azure AD application (client) ID',
                placeHolder: 'xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx',
                ignoreFocusOut: true,
                validateInput: (value) => value.trim() ? undefined : 'Application ID is required',
            });
            if (appId === undefined) { return null; }
            params.applicationId = appId;

            const secret = await vscode.window.showInputBox({
                title: 'Create Profile: Client Secret',
                prompt: 'Enter the client secret',
                password: true,
                ignoreFocusOut: true,
                validateInput: (value) => value.trim() ? undefined : 'Client secret is required',
            });
            if (secret === undefined) { return null; }
            params.clientSecret = secret;

            const tenantId = await vscode.window.showInputBox({
                title: 'Create Profile: Tenant ID',
                prompt: 'Enter the Azure AD tenant ID',
                placeHolder: 'xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx',
                ignoreFocusOut: true,
                validateInput: (value) => value.trim() ? undefined : 'Tenant ID is required for service principal authentication',
            });
            if (tenantId === undefined) { return null; }
            params.tenantId = tenantId;
            break;
        }

        case 'CertificateFile': {
            const appId = await vscode.window.showInputBox({
                title: 'Create Profile: Application (Client) ID',
                prompt: 'Enter the Azure AD application (client) ID',
                placeHolder: 'xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx',
                ignoreFocusOut: true,
                validateInput: (value) => value.trim() ? undefined : 'Application ID is required',
            });
            if (appId === undefined) { return null; }
            params.applicationId = appId;

            const certPath = await vscode.window.showInputBox({
                title: 'Create Profile: Certificate File Path',
                prompt: 'Enter the path to the certificate file (.pfx)',
                placeHolder: '/path/to/certificate.pfx',
                ignoreFocusOut: true,
                validateInput: (value) => value.trim() ? undefined : 'Certificate path is required',
            });
            if (certPath === undefined) { return null; }
            params.certificatePath = certPath;

            const certPassword = await vscode.window.showInputBox({
                title: 'Create Profile: Certificate Password',
                prompt: 'Enter the certificate password (leave empty if none)',
                password: true,
                ignoreFocusOut: true,
            });
            if (certPassword === undefined) { return null; }
            if (certPassword) {
                params.certificatePassword = certPassword;
            }

            const tenantId = await vscode.window.showInputBox({
                title: 'Create Profile: Tenant ID',
                prompt: 'Enter the Azure AD tenant ID',
                placeHolder: 'xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx',
                ignoreFocusOut: true,
                validateInput: (value) => value.trim() ? undefined : 'Tenant ID is required for service principal authentication',
            });
            if (tenantId === undefined) { return null; }
            params.tenantId = tenantId;
            break;
        }

        case 'CertificateStore': {
            const appId = await vscode.window.showInputBox({
                title: 'Create Profile: Application (Client) ID',
                prompt: 'Enter the Azure AD application (client) ID',
                placeHolder: 'xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx',
                ignoreFocusOut: true,
                validateInput: (value) => value.trim() ? undefined : 'Application ID is required',
            });
            if (appId === undefined) { return null; }
            params.applicationId = appId;

            const thumbprint = await vscode.window.showInputBox({
                title: 'Create Profile: Certificate Thumbprint',
                prompt: 'Enter the certificate thumbprint from the Windows certificate store',
                placeHolder: 'A1B2C3D4E5F6...',
                ignoreFocusOut: true,
                validateInput: (value) => value.trim() ? undefined : 'Certificate thumbprint is required',
            });
            if (thumbprint === undefined) { return null; }
            params.certificateThumbprint = thumbprint;

            const tenantId = await vscode.window.showInputBox({
                title: 'Create Profile: Tenant ID',
                prompt: 'Enter the Azure AD tenant ID',
                placeHolder: 'xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx',
                ignoreFocusOut: true,
                validateInput: (value) => value.trim() ? undefined : 'Tenant ID is required for service principal authentication',
            });
            if (tenantId === undefined) { return null; }
            params.tenantId = tenantId;
            break;
        }

        case 'UsernamePassword': {
            const username = await vscode.window.showInputBox({
                title: 'Create Profile: Username',
                prompt: 'Enter the username (email)',
                placeHolder: 'user@org.onmicrosoft.com',
                ignoreFocusOut: true,
                validateInput: (value) => value.trim() ? undefined : 'Username is required',
            });
            if (username === undefined) { return null; }
            params.username = username;

            const password = await vscode.window.showInputBox({
                title: 'Create Profile: Password',
                prompt: 'Enter the password',
                password: true,
                ignoreFocusOut: true,
                validateInput: (value) => value.trim() ? undefined : 'Password is required',
            });
            if (password === undefined) { return null; }
            params.password = password;
            break;
        }
    }

    return params;
}

// ── Delete Profile ──────────────────────────────────────────────────────────

async function runDeleteProfile(
    item: unknown,
    daemonClient: DaemonClient,
    refreshProfiles: () => void,
): Promise<void> {
    const profileItem = item as { profile?: ShownProfile & { isActive?: boolean } } | undefined;
    if (!profileItem?.profile) {
        vscode.window.showWarningMessage('No profile selected. Use the context menu on a profile to delete it.');
        return;
    }

    const { name, index, isActive } = profileItem.profile;
    const displayName = name ?? `Profile ${index}`;

    const warningMessage = isActive
        ? `This is your active profile. Deleting "${displayName}" will sign you out. This cannot be undone.`
        : `Are you sure you want to delete profile "${displayName}"? This cannot be undone.`;

    const confirm = await vscode.window.showWarningMessage(
        warningMessage,
        { modal: true },
        'Delete',
    );

    if (confirm !== 'Delete') {
        return;
    }

    await daemonClient.profilesDelete({ name: profileSelector(profileItem.profile) });
    refreshProfiles();

    vscode.window.showInformationMessage(`Profile "${displayName}" deleted.`);
}

// ── Rename Profile ──────────────────────────────────────────────────────────

async function runRenameProfile(
    item: unknown,
    daemonClient: DaemonClient,
    refreshProfiles: () => void,
): Promise<void> {
    const profileItem = item as { profile?: ShownProfile } | undefined;
    if (!profileItem?.profile) {
        vscode.window.showWarningMessage('No profile selected. Use the context menu on a profile to rename it.');
        return;
    }

    const { name, index } = profileItem.profile;
    const displayName = name ?? `Profile ${index}`;

    const newName = await vscode.window.showInputBox({
        title: `Rename Profile: ${displayName}`,
        prompt: 'Enter a new name for this profile',
        value: name ?? '',
        placeHolder: 'New profile name',
        ignoreFocusOut: true,
        validateInput: (value) => {
            if (!value.trim()) {
                return 'Profile name cannot be empty';
            }
            if (value.trim() === name) {
                return 'New name must be different from the current name';
            }
            return undefined;
        },
    });

    if (newName === undefined) {
        return; // User cancelled
    }

    await daemonClient.profilesRename(profileSelector(profileItem.profile), newName.trim());
    refreshProfiles();

    vscode.window.showInformationMessage(`Profile renamed: "${displayName}" -> "${newName.trim()}"`);
}
