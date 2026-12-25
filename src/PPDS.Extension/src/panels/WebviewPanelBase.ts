import * as vscode from 'vscode';

import type { DaemonClient } from '../daemonClient.js';
import type { ProfileInfo } from '../types.js';
import type { WriteTarget } from '../utils/confirmedWrite.js';
import { secureEnvironmentUrl } from '../utils/environmentAddress.js';
import { showErrorWithReport } from '../utils/errorNotify.js';
import { profileSelector, sameProfile, selectorLabel, selects } from '../utils/profileSelector.js';

import { type ContextPickerResult, showContextPicker } from './environmentPicker.js';

export function organizationUrlKey(value: string | undefined): string | undefined {
    if (!value) return undefined;
    try {
        const url = new URL(secureEnvironmentUrl(value));
        if ((url.protocol !== 'https:' && url.protocol !== 'http:') || url.username || url.password || url.search || url.hash) return undefined;
        return url.origin + url.pathname.replace(/\/+$/, '');
    } catch {
        return undefined;
    }
}

/** Messages that reach no environment, choose one, or only help to write a query. All others need the panel's profile and environment. */
const NEEDS_NO_TARGET: ReadonlySet<string> = new Set([
    'ready', 'goBack', 'showLog', 'webviewError', 'copyToClipboard', 'requestClipboard', 'requestEnvironmentList', 'openHelp', 'persistState',
    'cancelQuery', 'clearResults', 'saveQuery', 'loadQueryFromFile', 'openInNotebook', 'showHistory', 'openRecordUrl',
    'convertQuery', 'requestCompletions', 'requestValidation',
]);

/**
 * Base class for webview panels with safe messaging, lifecycle management,
 * and shared environment state.
 *
 * Subclasses create their `WebviewPanel` and call `initPanel(panel)` to wire:
 * - `onDidReceiveMessage` → `handleMessage()` (abstract, subclass implements)
 * - `onDidDispose` → `dispose()`
 *
 * Environment lifecycle is handled by `initializePanel()` and
 * `handleEnvironmentPickerClick()` — subclasses implement `onInitialized()`
 * and `onEnvironmentChanged()` hooks for panel-specific data loading.
 */
export abstract class WebviewPanelBase<
    TIncoming extends { command: string } = { command: string },
    TOutgoing extends { command: string } = { command: string; [key: string]: unknown },
> implements vscode.Disposable {
    protected panel: vscode.WebviewPanel | undefined;
    protected disposables: vscode.Disposable[] = [];
    private _disposed = false;
    private readonly _abortController = new AbortController();
    private readonly _requestGenerations = new Map<string, number>();
    private _environmentEpoch = 0;
    private _acceptedPicks = 0;
    private _start: (() => Promise<void>) | undefined;
    private _starting: Promise<void> | undefined;
    private _restarting = false;
    /** The panel this one was opened from, which its page offers to go back to. */
    private _openedFrom: { label: string; panel: vscode.WebviewPanel } | undefined;
    /** Messages the page sent by itself before the panel started. A start that finds the target passes them on. */
    private _early: (() => void)[] = [];

    // ── Shared environment state ──────────────────────────────────────
    protected environmentUrl: string | undefined;
    protected environmentDisplayName: string | undefined;
    protected environmentType: string | null = null;
    protected environmentColor: string | null = null;
    protected environmentId: string | null = null;
    protected profileName: string | undefined;
    /** True when the panel was opened for a given profile (a tree node's), which initialization keeps. */
    private _profileSource: 'active' | 'preset' | 'picked' = 'active';

    /**
     * Opens the panel for `profileName` (as the daemon resolves it, see `profileSelector`) instead
     * of the active profile. Call from the constructor; `initializePanel` keeps it (#1727).
     */
    protected presetProfile(profileName: string | undefined): void {
        if (!profileName) return;
        this.profileName = profileName;
        this._profileSource = 'preset';
    }

    /** The panel's own profile as requests name it (see `profileSelector`). */
    protected get profileSelector(): string | undefined {
        return this.profileName;
    }

    /** True when the panel was opened for a given profile rather than the active one. */
    protected get isProfilePreset(): boolean {
        return this._profileSource !== 'active';
    }

    /** Human-readable panel label for the title bar (e.g., "Import Jobs"). */
    protected abstract readonly panelLabel: string;

    /** Fires when the panel is disposed. Pass to async operations so they can bail out early. */
    protected get abortSignal(): AbortSignal {
        return this._abortController.signal;
    }

    /**
     * Start a load and return a check that says whether its response is still wanted.
     *
     * Call before the daemon request and test the returned function after every `await`
     * before posting the result or touching panel state. It returns `false` once the same
     * `scope` has started a newer load, the panel's environment has changed, or the panel
     * is disposed, so a slow response for an old environment cannot overwrite the list
     * for the new one. Use one `scope` per kind of load (for example `'list'`, or
     * `'detail'` for the selected item's detail); loads in different scopes do not
     * invalidate each other, but an environment change invalidates all of them.
     */
    protected beginRequest(scope = 'default'): () => boolean {
        const generation = (this._requestGenerations.get(scope) ?? 0) + 1;
        this._requestGenerations.set(scope, generation);
        const epoch = this._environmentEpoch;
        return () => !this._disposed
            && epoch === this._environmentEpoch
            && this._requestGenerations.get(scope) === generation;
    }

    /**
     * For a `show` that finds every allowed panel of its kind open. Brings forward the panel that is on
     * the requested environment and profile. Without one it says so and brings nothing forward, because
     * a panel on another environment could be taken for the requested one (#2034).
     */
    protected static showOpenPanel<T extends WebviewPanelBase<never, never>>(
        open: readonly T[],
        environmentUrl: string | undefined,
        environmentName: string | undefined,
        profileName: string | undefined,
    ): T | undefined {
        const match = WebviewPanelBase.findOpenPanel(open, environmentUrl, profileName);
        if (match) {
            match.panel?.reveal();
            return match;
        }
        const requested = environmentUrl
            ? `, and none is on ${environmentName ?? environmentUrl}${profileName ? ` with profile "${selectorLabel(profileName)}"` : ''}`
            : '';
        void vscode.window.showWarningMessage(
            `${open.length} ${open[0].panelLabel} panels are open, which is the most at once${requested}. Close one of them, then try again.`,
        );
        return undefined;
    }

    /** The open panel that is on this environment with this profile, or undefined. */
    protected static findOpenPanel<T extends WebviewPanelBase<never, never>>(
        open: readonly T[], environmentUrl: string | undefined, profileName: string | undefined,
    ): T | undefined {
        const url = organizationUrlKey(environmentUrl);
        return url && profileName
            ? open.find(p => organizationUrlKey(p.environmentUrl) === url && sameProfile(p.profileSelector, profileName))
            : undefined;
    }

    /** Brings this panel forward and lets its page go back to the panel that asked for it. */
    protected showOpenedFrom(label: string, panel: vscode.WebviewPanel): void {
        this._openedFrom = { label, panel };
        this.disposables.push(panel.onDidDispose(() => {
            if (this._openedFrom?.panel !== panel) return;
            this._openedFrom = undefined;
            this.postOpenedFrom();
        }));
        this.postOpenedFrom();
        this.panel?.reveal();
    }

    private postOpenedFrom(): void {
        this.postMessage({ command: 'openedFrom', label: this._openedFrom?.label ?? null } as unknown as TOutgoing);
    }

    /** For the page's link back. The panel it leads to keeps what it showed. */
    protected goBack(): void {
        this._openedFrom?.panel.reveal();
    }

    /**
     * Capture the current environment and return a check that is false once it has changed
     * (or the panel is disposed). Use it before a write to tell afterwards whether the
     * follow-up refresh still belongs to this panel's environment; never to gate the write's outcome.
     */
    protected captureEnvironment(): () => boolean {
        const epoch = this._environmentEpoch;
        return () => !this._disposed && epoch === this._environmentEpoch;
    }

    /** Where a write started now goes. Take it before asking the user, and send the write exactly there. */
    protected writeTarget(): WriteTarget {
        return {
            environmentUrl: this.environmentUrl,
            profileName: this.profileName,
            environmentName: this.environmentDisplayName ?? this.environmentUrl,
        };
    }

    /**
     * Tells how a write ended when the panel has moved to another environment since: its page then shows other
     * data, and a text on it would read as if it were about that. Returns whether it has moved.
     */
    protected movedFrom(target: WriteTarget, outcome: string, failed = false): boolean {
        if (this.environmentUrl === target.environmentUrl && sameProfile(this.profileName, target.profileName)) return false;
        this.notifyAbout(target, outcome, failed);
        return true;
    }

    /** Tells how a write ended when no page can: the panel has moved to another environment, or was closed. */
    protected notifyAbout(target: WriteTarget, outcome: string, failed: boolean): void {
        const text = `${outcome} (environment: ${target.environmentName})`;
        if (failed) void showErrorWithReport(text);
        else void vscode.window.showInformationMessage(text);
    }

    /**
     * Invalidate every in-flight request. Called whenever the panel's environment changes;
     * a panel with its own environment picker (`QueryPanel`) calls it when its target changes.
     */
    protected invalidateRequests(): void {
        this._environmentEpoch++;
    }

    /**
     * Wire lifecycle listeners on a newly-created webview panel.
     * Call this from the subclass constructor after creating the panel
     * and setting its HTML content.
     */
    protected initPanel(panel: vscode.WebviewPanel): void {
        this.panel = panel;
        this.disposables.push(
            panel.webview.onDidReceiveMessage((msg: TIncoming) => this.receive(msg)),
            panel.onDidDispose(() => this.dispose()),
        );
    }

    private receive(msg: TIncoming): void {
        try {
            const result = this.hasTarget || NEEDS_NO_TARGET.has(msg.command)
                ? this.handleMessage(msg)
                : this.handleWithoutTarget(msg);
            if (result instanceof Promise) {
                result.catch((err: unknown) => {
                    const errMsg = err instanceof Error ? err.message : String(err);
                    // eslint-disable-next-line no-console -- unhandled message handler error
                    console.error(`[PPDS] Unhandled message error: ${errMsg}`);
                });
            }
        } catch (err) {
            const errMsg = err instanceof Error ? err.message : String(err);
            // eslint-disable-next-line no-console -- unhandled message handler error
            console.error(`[PPDS] Unhandled message error: ${errMsg}`);
        }
    }

    /** Whether the panel knows which profile and environment it acts on. */
    protected get hasTarget(): boolean {
        return !!this.profileName && !!this.environmentUrl;
    }

    /** Runs the panel's start, and keeps it so that a panel whose start failed can run it again. */
    protected initialize(start: () => Promise<void>): Promise<void> {
        this._start = start;
        const running = start().finally(() => {
            if (this._starting === running) this._starting = undefined;
        });
        this._starting = running;
        return running;
    }

    /**
     * A message for a panel that does not know its profile or environment. Sent on, the daemon would
     * act on whichever profile is active by then, which the panel never showed (#2156). A message sent
     * while the panel starts waits for that. After a failed start the panel starts again, but the
     * message is dropped: the user has not seen the profile and environment it would act on.
     */
    private async handleWithoutTarget(message: TIncoming): Promise<void> {
        if (!this._start) {
            this._early.push(() => this.receive(message));
            return;
        }
        if (this._starting && !this._restarting) {
            await this._starting;
            if (this._disposed) return;
            if (this.hasTarget) return this.handleMessage(message);
        } else {
            this._restarting = true;
            try {
                await (this._starting ?? this.initialize(this._start));
            } finally {
                this._restarting = false;
            }
            if (this._disposed || (this.hasTarget && message.command === 'refresh')) return;
        }
        void vscode.window.showWarningMessage(this.hasTarget
            ? `Nothing was done, because this panel had not read its profile and environment. It now uses ${this.environmentDisplayName ?? this.environmentUrl} with profile "${selectorLabel(this.profileName)}". Check them, then try again.`
            : 'Nothing was done, because this panel does not know its profile and environment. Choose an environment in the panel, then try again.');
    }

    protected postMessage(message: TOutgoing): void {
        this.panel?.webview.postMessage(message);
    }

    /**
     * Subscribes to daemon reconnect events. On reconnect, posts a
     * `daemonReconnected` message to the webview (shows the stale-data
     * banner) and calls the overridable `onDaemonReconnected` hook.
     */
    protected subscribeToDaemonReconnect(client: DaemonClient): void {
        this.disposables.push(
            client.onDidReconnect(() => {
                // Cast required: `daemonReconnected` is a shared protocol command that
                // every panel's TOutgoing includes, but TypeScript can't verify that
                // structurally from the base class.
                this.postMessage({ command: 'daemonReconnected' } as unknown as TOutgoing);
                if (this.hasTarget) this.onDaemonReconnected();
                else if (this._start && !this._starting) void this.initialize(this._start);
            })
        );
    }

    /** Override in subclasses to handle reconnection (e.g., auto-refresh). */
    protected onDaemonReconnected(): void {
        // Default: no-op
    }

    /**
     * Log a webview-side error and show it to the user.
     * Call from subclass `handleMessage` when receiving a `webviewError` message.
     */
    protected logWebviewError(error: string, stack?: string): void {
        // eslint-disable-next-line no-console -- forwarding webview errors to dev console for diagnostics
        console.error(`[PPDS Webview] ${error}`);
        // eslint-disable-next-line no-console -- forwarding webview errors to dev console for diagnostics
        if (stack) console.error(`[PPDS Webview Stack] ${stack}`);
        void showErrorWithReport(`PPDS: ${error}`);
    }

    /** Copy text to the system clipboard. Call from handleMessage for 'copyToClipboard'. */
    protected handleCopyToClipboard(text: string): void {
        void vscode.env.clipboard.writeText(text);
    }

    // ── Environment lifecycle ─────────────────────────────────────────

    /**
     * Resolve the environment ID (GUID) from the current environment URL.
     * Used for Maker Portal deep links and web resource documents. Maps via `daemon.envList()`.
     * Returns null rather than guess when two listed environments share the URL with different ids.
     */
    protected async resolveEnvironmentId(daemon: DaemonClient): Promise<string | null> {
        if (!this.environmentUrl) return null;
        try {
            const targetUrl = organizationUrlKey(this.environmentUrl);
            if (!targetUrl) return null;
            const envResult = await daemon.envList(undefined, undefined, this.profileName);
            const ids = new Set(envResult.environments
                .filter(e => organizationUrlKey(e.apiUrl) === targetUrl || organizationUrlKey(e.url ?? undefined) === targetUrl)
                .map(e => e.environmentId)
                .filter((id): id is string => !!id));
            return ids.size === 1 ? [...ids][0] : null;
        } catch {
            return null;
        }
    }

    /**
     * The panel's title. `PluginTracesPanel`, the first panel of the new design, puts its name first; the others
     * follow with their own redesign (#2577).
     *
     * Produces: `profileName · envName — PanelLabel` (or `PanelLabel #N` for multi-instance panels).
     *
     * @param panelId Numeric instance ID for multi-panel suffix
     * @param multipleInstances Whether to show the ` #N` suffix
     */
    protected updatePanelTitle(panelId: number, multipleInstances: boolean): void {
        if (!this.panel) return;
        const ctx = [selectorLabel(this.profileName), this.environmentDisplayName].filter(Boolean).join(' \u00B7 ');
        const suffix = multipleInstances ? ` ${panelId}` : '';
        this.panel.title = ctx ? `${ctx} \u2014 ${this.panelLabel}${suffix}` : `${this.panelLabel}${suffix}`;
    }

    /** Names the panel's profile and environment in its title and toolbar. */
    private showTarget(panelId: number, multipleInstances: boolean): void {
        this.updatePanelTitle(panelId, multipleInstances);
        this.postMessage({
            command: 'updateEnvironment',
            name: this.environmentDisplayName ?? 'No environment',
            profileName: selectorLabel(this.profileName),
            envType: this.environmentType,
            envColor: this.environmentColor,
        } as unknown as TOutgoing);
        if (this._openedFrom) this.postOpenedFrom(); // The page may not have been there when the panel was opened.
    }

    /**
     * Shows the loading state for a new environment. The page also drops what it holds of the previous one, such as
     * its rows, selection and open details, so that no button can act here on something chosen there.
     */
    protected showLoading(): void {
        this.postMessage({ command: 'loading', environmentChanged: true } as unknown as TOutgoing);
    }

    /**
     * Standard initialization flow: auth → env resolution → config → title → data load.
     * Called from subclass `handleMessage` when receiving the 'ready' message.
     */
    protected initializePanel(daemon: DaemonClient, panelId: number, multipleInstances: boolean): Promise<void> {
        return this.initialize(() => this.startPanel(daemon, panelId, multipleInstances));
    }

    private async startPanel(daemon: DaemonClient, panelId: number, multipleInstances: boolean): Promise<void> {
        const current = this.beginRequest('initialize');
        try {
            if (this._profileSource !== 'picked') {
                await this.resolveOwnTarget(daemon, current);
                if (!current()) return;
            }
            if (this.environmentUrl) {
                try {
                    const config = await daemon.envConfigGet(this.environmentUrl);
                    if (!current()) return;
                    this.environmentColor = config.resolvedColor ?? null;
                    if (!this.environmentType) {
                        this.environmentType = config.resolvedType ?? null;
                    }
                } catch (err) {
                    if (!current()) return;
                    // eslint-disable-next-line no-console -- non-critical: color accent unavailable
                    console.warn(`[PPDS] Failed to fetch environment config: ${err instanceof Error ? err.message : String(err)}`);
                    this.environmentColor = null;
                }
            }
            this.showTarget(panelId, multipleInstances);
            if (this.hasTarget) {
                // First, so that the panel's own requests are the latest ones.
                for (const passOn of this._early.splice(0)) passOn();
                await this.onInitialized();
            } else {
                this.postMessage({ command: 'error', message: 'No environment is selected for the active profile. Choose an environment in this panel.' } as unknown as TOutgoing);
            }
        } catch (error) {
            if (!current()) return;
            const msg = error instanceof Error ? error.message : String(error);
            this.postMessage({ command: 'error', message: `Failed to initialize: ${msg}` } as unknown as TOutgoing);
        }
    }

    /**
     * Show the environment picker. Returns undefined when it was cancelled, or when the user
     * accepted another choice in this panel while this one's manual URL was being saved: the most
     * recently accepted choice wins, not the one whose save finishes last (#2076).
     */
    protected async pickContext(daemon: DaemonClient): Promise<ContextPickerResult | undefined> {
        let superseded = (): boolean => false;
        const result = await showContextPicker(daemon, this.profileName, this.environmentUrl, () => {
            const pick = ++this._acceptedPicks;
            superseded = (): boolean => pick !== this._acceptedPicks;
        });
        return superseded() ? undefined : result;
    }

    /**
     * Resolves the panel's own profile (the one it was opened for, #1727, otherwise the active one),
     * its environment when none was given, and the environment id for its own URL (#1826).
     */
    private async resolveOwnTarget(daemon: DaemonClient, current: () => boolean): Promise<void> {
        const list = await daemon.authList();
        if (!current()) return;
        let own: ProfileInfo | undefined;
        if (this.isProfilePreset) {
            own = list.profiles.find(p => selects(this.profileName, p));
        } else {
            own = list.profiles.find(p => p.isActive);
            this.profileName = own ? profileSelector(own) : list.activeProfile ?? undefined;
        }
        const env = own?.environment ?? null;
        if (!this.environmentUrl && env?.url) {
            this.environmentUrl = env.url;
            this.environmentDisplayName = env.displayName || env.url;
        }
        this.environmentType = null;
        // The profile's saved environment id is used only when it is this panel's environment;
        // otherwise the id is looked up by the panel's own URL.
        const targetUrl = organizationUrlKey(this.environmentUrl);
        if (env?.environmentId && targetUrl && organizationUrlKey(env.url) === targetUrl) {
            this.environmentId = env.environmentId;
        } else {
            const id = await this.resolveEnvironmentId(daemon);
            if (!current()) return;
            this.environmentId = id;
        }
    }

    /**
     * Standard environment picker flow: pick → update state → title and toolbar → config → toolbar → data reload.
     * Called from subclass `handleMessage` when receiving 'requestEnvironmentList'.
     */
    protected async handleEnvironmentPickerClick(daemon: DaemonClient, panelId: number, multipleInstances: boolean): Promise<void> {
        const result = await this.pickContext(daemon);
        if (!result) return;

        // Invalidate in-flight loads now: the awaits below give them time to land on the new state.
        this.invalidateRequests();
        // A later pick makes this one stale: after each await below, it stops before touching the
        // panel's state, title or toolbar, which belong to the later pick (#2076).
        const pickCurrent = this.captureEnvironment();
        this.profileName = result.profileName;
        this._profileSource = 'picked';
        this.environmentUrl = result.url;
        this.environmentDisplayName = result.displayName;
        this.environmentType = result.type;
        // From here on every action goes to the new target, so the panel names it before it waits for the
        // daemon (#2123). What belongs to the previous one goes: its rows, colour and id. With its id, a
        // Maker link or a web resource document would mix the two environments.
        this.environmentColor = null;
        this.environmentId = null;
        this.showTarget(panelId, multipleInstances);
        this.showLoading();
        const environmentId = await this.resolveEnvironmentId(daemon);
        if (!pickCurrent()) return;
        this.environmentId = environmentId;
        let config: Awaited<ReturnType<DaemonClient['envConfigGet']>> | undefined;
        try {
            config = await daemon.envConfigGet(result.url);
        } catch {
            config = undefined;
        }
        if (!pickCurrent()) return;
        this.environmentColor = config?.resolvedColor ?? null;
        if (!this.environmentType && config?.resolvedType) {
            this.environmentType = config.resolvedType;
        }
        this.showTarget(panelId, multipleInstances);
        await this.onEnvironmentChanged();
    }

    /**
     * Hook called after initializePanel() completes environment setup.
     * Subclasses load their primary data here.
     */
    protected abstract onInitialized(): Promise<void>;

    /**
     * Hook called after environment picker changes the environment.
     * Subclasses reload data for the new environment here.
     */
    protected abstract onEnvironmentChanged(): Promise<void>;

    /** Handle an incoming message from the webview. Subclasses implement their message switch here. */
    protected abstract handleMessage(message: TIncoming): Promise<void> | void;

    abstract getHtmlContent(webview: vscode.Webview): string;

    dispose(): void {
        if (this._disposed) return;
        this._disposed = true;

        this._abortController.abort();

        this.panel?.dispose();

        for (const d of this.disposables) {
            d.dispose();
        }
        this.disposables = [];
    }
}
