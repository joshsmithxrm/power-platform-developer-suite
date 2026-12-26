import * as vscode from 'vscode';

import type { DaemonClient } from '../daemonClient.js';
import { RpcTimeoutError, withRpcTimeout } from '../daemonClient.js';
import type { ProfileInfo } from '../types.js';
import { profileSelector } from '../utils/profileSelector.js';

type ProfileTreeElement = ProfileTreeItem | EnvironmentTreeItem | ManualUrlTreeItem | ErrorTreeItem;

/**
 * Tree item representing a single authentication profile.
 * Expandable to show environment children.
 */
export class ProfileTreeItem extends vscode.TreeItem {
    constructor(
        public readonly profile: ProfileInfo,
        expandedIds?: ReadonlySet<string>,
    ) {
        const label = profile.name ?? `Profile ${profile.index}`;
        const stableId = getProfileId(profile);
        const isExpanded = expandedIds?.has(stableId) ?? false;
        super(label, isExpanded ? vscode.TreeItemCollapsibleState.Expanded : vscode.TreeItemCollapsibleState.Collapsed);

        // VS Code persists the expansion state by this ID, and gives a command the item that has it: no two rows may share one.
        this.id = stableId;

        if (profile.environment) {
            this.description = profile.environment.displayName;
        } else {
            this.description = '(no environment)';
        }

        this.tooltip = buildTooltip(profile);
        // "Select Profile" is offered on 'profile' only; every other profile action on both (package.json).
        this.contextValue = profile.isActive ? 'activeProfile' : 'profile';

        if (profile.isActive) {
            this.iconPath = new vscode.ThemeIcon('pass-filled');
        } else {
            this.iconPath = new vscode.ThemeIcon('account');
        }
    }
}

/**
 * Tree item representing an environment under a profile.
 * Right-click for context menu: Set as Default, Open Data Explorer, Open Maker, etc.
 * Clicking only selects the row: it has no command, because the default environment is shared with
 * the CLI and MCP server and changes only through the confirmed "Set as Default" action (#1726).
 */
export class EnvironmentTreeItem extends vscode.TreeItem {
    constructor(
        public readonly envUrl: string,
        public readonly envDisplayName: string,
        public readonly envEnvironmentId: string | null,
        public readonly isActive: boolean,
        public readonly source: string,
        /**
         * The profile this node is listed under, as the daemon resolves it (`profileSelector`).
         * Panels opened from the node use this profile, not whichever profile is active (#1727).
         */
        public readonly profileName?: string,
    ) {
        super(envDisplayName, vscode.TreeItemCollapsibleState.None);

        this.description = envUrl;
        this.tooltip = `${envDisplayName}\n${envUrl}${this.isActive ? '\n(default)' : ''}`;
        // Use 'environment' for all — package.json handles remove visibility
        this.contextValue = 'environment';

        this.iconPath = new vscode.ThemeIcon(isActive ? 'star-full' : 'circle-outline');
    }
}

/**
 * Tree item for "Set Default Environment by URL..." under a profile. Clicking it asks for a URL and
 * then for confirmation before the default changes.
 */
export class ManualUrlTreeItem extends vscode.TreeItem {
    constructor() {
        super('Set Default Environment by URL...', vscode.TreeItemCollapsibleState.None);
        this.iconPath = new vscode.ThemeIcon('link');
        this.contextValue = 'manualUrl';
        this.command = {
            command: 'ppds.switchProfileEnvironmentManual',
            title: 'Enter URL',
        };
    }
}

/**
 * Tree item shown when the daemon is unreachable or an RPC call fails.
 * Clicking it triggers a refresh to retry.
 */
export class ErrorTreeItem extends vscode.TreeItem {
    constructor(message: string) {
        super(message, vscode.TreeItemCollapsibleState.None);
        this.iconPath = new vscode.ThemeIcon('warning');
        this.contextValue = 'error';
        this.command = {
            command: 'ppds.refreshProfiles',
            title: 'Retry',
        };
    }
}

function buildTooltip(profile: ProfileInfo): string {
    const lines: string[] = [];
    lines.push(`Name: ${profile.name ?? '(unnamed)'}`);
    lines.push(`Identity: ${profile.identity}`);
    lines.push(`Auth Method: ${profile.authMethod}`);
    lines.push(`Cloud: ${profile.cloud}`);
    if (profile.environment) {
        lines.push(`Environment: ${profile.environment.displayName}`);
        lines.push(`URL: ${profile.environment.url}`);
    }
    if (profile.isActive) {
        lines.push('Status: Active');
    }
    return lines.join('\n');
}

/** The node for a profile's saved environment, owned by that profile, or undefined when it has none. */
function savedEnvironmentItem(profile: ProfileInfo, owner: string): EnvironmentTreeItem | undefined {
    if (!profile.environment) return undefined;
    return new EnvironmentTreeItem(
        profile.environment.url,
        profile.environment.displayName,
        profile.environment.environmentId ?? null,
        true,
        'saved',
        owner,
    );
}

/** The account of a profile. Several profiles can share it, for example one per environment. */
function accountId(profile: ProfileInfo): string {
    return `profile://${profile.identity}//${profile.authMethod}//${profile.cloud}`;
}

/** The tree id of a profile, which no other saved profile has. */
export function getProfileId(profile: ProfileInfo): string {
    return `${accountId(profile)}//${profile.index}//${profile.profileIdentity ?? ''}`;
}

/** The place the user gave a profile. An order saved by version 2.0 or earlier names the account only. */
function savedPlace(sortOrder: Record<string, number>, profile: ProfileInfo): number | undefined {
    return sortOrder[getProfileId(profile)] ?? sortOrder[accountId(profile)];
}

/**
 * Tree data provider for the Profiles view in the PPDS activity bar.
 *
 * Top level: authentication profiles (expandable).
 * Second level: environments — saved (starred), discovered, and configured.
 */
export class ProfileTreeDataProvider
    implements vscode.TreeDataProvider<ProfileTreeElement>, vscode.Disposable {
    private readonly _onDidChangeTreeData = new vscode.EventEmitter<ProfileTreeElement | undefined | null | void>();
    readonly onDidChangeTreeData = this._onDidChangeTreeData.event;

    /** Cached env list to avoid re-fetching on every tree expand. Cleared on refresh(). */
    private envCache: Awaited<ReturnType<DaemonClient['envList']>> | null = null;
    private envCacheTime = 0;
    /** The profile that the cached list belongs to. */
    private envCacheOwner: string | undefined;
    private static readonly ENV_CACHE_TTL_MS = 30_000; // 30 seconds
    private static readonly RPC_TIMEOUT_MS = 10_000;

    constructor(
        private readonly daemonClient: DaemonClient,
        private readonly log: vscode.LogOutputChannel,
        private readonly globalState?: vscode.Memento,
        private readonly stateTracker?: { daemonState: string; profileCount: number },
    ) {}

    refresh(): void {
        this.envCache = null;
        this._onDidChangeTreeData.fire();
    }

    private async getCachedEnvList(profileName: string): Promise<Awaited<ReturnType<DaemonClient['envList']>>> {
        const now = Date.now();
        if (this.envCache && this.envCacheOwner === profileName && (now - this.envCacheTime) < ProfileTreeDataProvider.ENV_CACHE_TTL_MS) {
            return this.envCache;
        }
        const result = await withRpcTimeout(
            this.daemonClient.envList(undefined, undefined, profileName),
            ProfileTreeDataProvider.RPC_TIMEOUT_MS,
            'envList',
        );
        this.envCache = result;
        this.envCacheOwner = profileName;
        this.envCacheTime = now;
        return result;
    }

    getTreeItem(element: ProfileTreeElement): vscode.TreeItem {
        return element;
    }

    async getChildren(element?: ProfileTreeElement): Promise<ProfileTreeElement[]> {
        if (!element) {
            return this.getProfiles();
        }

        if (element instanceof ProfileTreeItem) {
            return this.getEnvironments(element.profile);
        }

        return [];
    }

    private async getProfiles(): Promise<ProfileTreeElement[]> {
        try {
            const result = await withRpcTimeout(
                this.daemonClient.authList(),
                ProfileTreeDataProvider.RPC_TIMEOUT_MS,
                'authList',
            );
            void vscode.commands.executeCommand('setContext', 'ppds.daemonState', 'ready');
            void vscode.commands.executeCommand('setContext', 'ppds.profileCount', result.profiles.length);
            if (this.stateTracker) {
                this.stateTracker.daemonState = 'ready';
                this.stateTracker.profileCount = result.profiles.length;
            }
            if (result.profiles.length === 0) {
                return [];
            }
            const expandedIds = new Set(this.globalState?.get<string[]>('ppds.profiles.expandedIds') ?? []);
            const items = result.profiles.map(p => new ProfileTreeItem(p, expandedIds));

            // Apply user-defined sort order from globalState
            const sortOrder = this.globalState?.get<Record<string, number>>('ppds.profiles.sortOrder');
            if (sortOrder && Object.keys(sortOrder).length > 0) {
                items.sort((a, b) => {
                    const orderA = savedPlace(sortOrder, a.profile) ?? Number.MAX_SAFE_INTEGER;
                    const orderB = savedPlace(sortOrder, b.profile) ?? Number.MAX_SAFE_INTEGER;
                    return orderA - orderB;
                });
            }

            return items;
        } catch (err) {
            const msg = err instanceof Error ? err.message : String(err);
            this.log.error(`Failed to list profiles: ${msg}`);
            void vscode.commands.executeCommand('setContext', 'ppds.daemonState', 'error');
            void vscode.commands.executeCommand('setContext', 'ppds.profileCount', 0);
            if (this.stateTracker) {
                this.stateTracker.daemonState = 'error';
                this.stateTracker.profileCount = 0;
            }
            const errorMsg = err instanceof RpcTimeoutError
                ? 'Daemon not responding — click to retry'
                : 'Failed to load profiles — click to retry';
            return [new ErrorTreeItem(errorMsg)];
        }
    }

    private async getEnvironments(profile: ProfileInfo): Promise<ProfileTreeElement[]> {
        const items: ProfileTreeElement[] = [];
        const savedUrl = profile.environment?.url?.replace(/\/+$/, '').toLowerCase();
        const owner = profileSelector(profile);

        // For the active profile, env/list returns discovered + configured (merged by daemon).
        // For non-active profiles, we can only show the saved environment.
        if (profile.isActive) {
            try {
                const result = await this.getCachedEnvList(owner);
                for (const env of result.environments) {
                    // Only show discovered environments in the tree — configured-only
                    // entries from environments.json may be from other tenants/profiles
                    if (env.source === 'configured') continue;

                    const normalizedUrl = env.apiUrl.replace(/\/+$/, '').toLowerCase();
                    const isDefault = savedUrl != null && normalizedUrl === savedUrl;
                    items.push(new EnvironmentTreeItem(
                        env.apiUrl,
                        env.friendlyName,
                        env.environmentId,
                        isDefault,
                        env.source,
                        owner,
                    ));
                }

                // If the saved env wasn't in the list (shouldn't happen but defensive), add it
                const saved = savedEnvironmentItem(profile, owner);
                if (saved && !items.some(i => i instanceof EnvironmentTreeItem && i.isActive)) {
                    items.unshift(saved);
                }
            } catch (err) {
                const msg = err instanceof Error ? err.message : String(err);
                this.log.warn(`Failed to list environments: ${msg}`);

                // Fallback: show saved environment only
                const saved = savedEnvironmentItem(profile, owner);
                if (saved) items.push(saved);
            }

            items.push(new ManualUrlTreeItem());
        } else {
            // Non-active profile: show saved environment only
            const saved = savedEnvironmentItem(profile, owner);
            if (saved) items.push(saved);
            items.push(new ManualUrlTreeItem());
        }

        // Sort: active/default first, then alphabetical
        const envItems = items.filter(i => i instanceof EnvironmentTreeItem);
        const otherItems = items.filter(i => !(i instanceof EnvironmentTreeItem));
        envItems.sort((a, b) => {
            if (a.isActive && !b.isActive) return -1;
            if (!a.isActive && b.isActive) return 1;
            return a.envDisplayName.localeCompare(b.envDisplayName);
        });

        return [...envItems, ...otherItems];
    }

    /**
     * Swaps the sort position of a profile with its neighbor.
     * Consolidates the sort logic that was duplicated in extension.ts.
     */
    async moveProfile(profileId: string, direction: 'up' | 'down'): Promise<void> {
        const sortOrder = this.globalState?.get<Record<string, number>>('ppds.profiles.sortOrder') ?? {};
        const profiles = await this.daemonClient.authList();
        const sorted = profiles.profiles.map(p => ({ id: getProfileId(p), profile: p }));

        sorted.sort((a, b) => {
            const orderA = savedPlace(sortOrder, a.profile) ?? a.profile.index;
            const orderB = savedPlace(sortOrder, b.profile) ?? b.profile.index;
            return orderA - orderB;
        });

        const targetIdx = sorted.findIndex(i => i.id === profileId);
        const swapIdx = direction === 'up' ? targetIdx - 1 : targetIdx + 1;

        if (targetIdx < 0 || swapIdx < 0 || swapIdx >= sorted.length) return;

        const newOrder: Record<string, number> = {};
        sorted.forEach((it, idx) => { newOrder[it.id] = idx; });
        newOrder[sorted[targetIdx].id] = swapIdx;
        newOrder[sorted[swapIdx].id] = targetIdx;

        await this.globalState?.update('ppds.profiles.sortOrder', newOrder);
        this.refresh();
    }

    dispose(): void {
        this._onDidChangeTreeData.dispose();
    }
}
