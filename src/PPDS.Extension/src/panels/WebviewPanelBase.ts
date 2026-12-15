import * as vscode from 'vscode';

import type { DaemonClient } from '../daemonClient.js';
import { profileSelector } from '../utils/profileSelector.js';
import { showErrorWithReport } from '../utils/errorNotify.js';

import { type ContextPickerResult, showContextPicker } from './environmentPicker.js';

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

    // ── Shared environment state ──────────────────────────────────────
    protected environmentUrl: string | undefined;
    protected environmentDisplayName: string | undefined;
    protected environmentType: string | null = null;
    protected environmentColor: string | null = null;
    protected environmentId: string | null = null;
    protected profileName: string | undefined;
    private _profilePreset = false;

    protected get isProfilePreset(): boolean {
        return this._profilePreset;
    }

    /** Keep the user's explicit choice when the webview sends ready again. */
    protected presetProfile(profileName: string): void {
        this.profileName = profileName;
        this._profilePreset = true;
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
     * Capture the current environment and return a check that is false once it has changed
     * (or the panel is disposed). Use it before a write to tell afterwards whether the
     * follow-up refresh still belongs to this panel's environment; never to gate the write's outcome.
     */
    protected captureEnvironment(): () => boolean {
        const epoch = this._environmentEpoch;
        return () => !this._disposed && epoch === this._environmentEpoch;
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
            panel.webview.onDidReceiveMessage((msg: TIncoming) => {
                try {
                    const result = this.handleMessage(msg);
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
            }),
            panel.onDidDispose(() => this.dispose()),
        );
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
                this.onDaemonReconnected();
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
     * Used for Maker Portal deep links. Maps via `daemon.envList()`.
     */
    protected async resolveEnvironmentId(daemon: DaemonClient): Promise<string | null> {
        if (!this.environmentUrl) return null;
        try {
            const normalise = (u: string): string => u.replace(/\/+$/, '').toLowerCase();
            const targetUrl = normalise(this.environmentUrl);
            const envResult = await daemon.envList(undefined, undefined, this.profileName);
            const match = envResult.environments.find(
                e => normalise(e.apiUrl) === targetUrl || (e.url && normalise(e.url) === targetUrl)
            );
            return match?.environmentId ?? null;
        } catch {
            return null;
        }
    }

    /**
     * Single source of truth for panel titles. Do not override — all panels use this format.
     *
     * Produces: `profileName · envName — PanelLabel` (or `PanelLabel #N` for multi-instance panels).
     *
     * @param panelId Numeric instance ID for multi-panel suffix
     * @param multipleInstances Whether to show the ` #N` suffix
     */
    protected updatePanelTitle(panelId: number, multipleInstances: boolean): void {
        if (!this.panel) return;
        const ctx = [this.profileName, this.environmentDisplayName].filter(Boolean).join(' \u00B7 ');
        const suffix = multipleInstances ? ` ${panelId}` : '';
        this.panel.title = ctx ? `${ctx} \u2014 ${this.panelLabel}${suffix}` : `${this.panelLabel}${suffix}`;
    }

    private async resolveInitialTarget(daemon: DaemonClient, current: () => boolean): Promise<void> {
        const list = await daemon.authList();
        if (!current()) return;
        const active = list.profiles.find(p => p.isActive);
        this.profileName = active ? profileSelector(active) : list.activeProfile ?? undefined;
        const env = active?.environment ?? null;
        if (!this.environmentUrl && env?.url) {
            this.environmentUrl = env.url;
            this.environmentDisplayName = env.displayName || env.url;
        }
        this.environmentType = null;
        if (env?.environmentId) {
            this.environmentId = env.environmentId;
        } else {
            const id = await this.resolveEnvironmentId(daemon);
            if (!current()) return;
            this.environmentId = id;
        }
    }

    /**
     * Standard initialization flow: auth → env resolution → config → title → data load.
     * Called from subclass `handleMessage` when receiving the 'ready' message.
     */
    protected async initializePanel(daemon: DaemonClient, panelId: number, multipleInstances: boolean): Promise<void> {
        const current = this.beginRequest('initialize');
        try {
            if (!this.isProfilePreset) {
                await this.resolveInitialTarget(daemon, current);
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
            this.updatePanelTitle(panelId, multipleInstances);
            this.postMessage({
                command: 'updateEnvironment',
                name: this.environmentDisplayName ?? 'No environment',
                profileName: this.profileName,
                envType: this.environmentType,
                envColor: this.environmentColor,
            } as unknown as TOutgoing);
            await this.onInitialized();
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
     * Standard environment picker flow: pick → update state → config → title → data reload.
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
        this.presetProfile(result.profileName);
        this.environmentUrl = result.url;
        this.environmentDisplayName = result.displayName;
        this.environmentType = result.type;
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
        this.updatePanelTitle(panelId, multipleInstances);
        this.postMessage({
            command: 'updateEnvironment',
            name: result.displayName,
            profileName: this.profileName,
            envType: this.environmentType,
            envColor: this.environmentColor,
        } as unknown as TOutgoing);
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
