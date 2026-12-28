import * as vscode from 'vscode';

import type { DaemonClient } from '../daemonClient.js';
import { sendWrite } from '../utils/confirmedWrite.js';
import { daemonErrorCode } from '../utils/errorUtils.js';

import { captureSavingDocument, reloadServerVersion, RevertCandidates } from './webResourceReload.js';
import {
    announceSave,
    askConflictResolution,
    cancelledError,
    noBaselineError,
    notAcceptedError,
    pendingCheckFailedError,
    stateLostError,
    unconfirmedWriteError,
    unknownModifiedOnError,
    unknownVersionError,
    type VerificationOutcome,
} from './webResourceSaveDialogs.js';
import {
    classifyUpdate,
    notFoundText,
    optionalText,
    requireEditable,
    requireText,
    sameText,
    type EditableContent,
} from './webResourceServerData.js';
import {
    parseWebResourceUri,
    createWebResourceUri,
    getLanguageId,
    isBinaryType,
    webResourceDocumentKey,
    type ParsedWebResourceUri,
    type WebResourceContentMode,
} from './webResourceUri.js';

/** Where a document's calls go: the panel's environment URL and profile. */
interface EnvironmentTarget {
    url: string;
    profileName?: string;
}

/**
 * Last verified server state for an editable document: the server's modifiedOn
 * together with the exact text the editor was given (or saved) at that time.
 */
interface ServerState {
    modifiedOn: string;
    lastKnownContent: Uint8Array;
}

/**
 * A write sent with webResources/update whose server state is not verified.
 * It is reconciled against the server content before any further write.
 */
interface PendingWrite {
    content: Uint8Array;
    /** true: the update returned success === true. false: its outcome is unknown. */
    confirmed: boolean;
}

/** Content fetched by openWebResource for instant delivery to the next readFile of that mode. */
interface PrefetchedContent {
    content: Uint8Array;
    /** Present for editable (unpublished) prefetches; required to establish a baseline. */
    modifiedOn: string | undefined;
    /** Save generation when the fetch started; a save in between makes the prefetch stale. */
    generation: number;
    fetchedAt: number;
}

type Reconciliation = 'none' | 'matched' | 'diverged';

/** Prefetched content older than this is ignored and fetched again. */
const PREFETCH_TTL_MS = 30_000;
/** A read that keeps racing with saves gives up after this many attempts. */
const MAX_READ_ATTEMPTS = 3;

/**
 * VS Code FileSystemProvider for Dataverse web resources.
 *
 * URI scheme: ppds-webresource:///{documentKey}/{webResourceId}/{filename}?mode=...
 *
 * Content modes:
 * - unpublished (default) — latest saved content, editable
 * - published — currently published content, read-only (for diff)
 * - server-current — fresh fetch bypassing cache (for conflict diff)
 * - local-pending — pending save content stored locally (for conflict diff)
 *
 * Save safety:
 * - A save needs a registered environment URL and a baseline (server modifiedOn
 *   plus the text the editor received). The baseline is set only when readFile
 *   delivers bytes to a document that is not dirty, or when a save is verified.
 * - writeFile succeeds only when webResources/update returns success === true.
 *   A missing or invalid result, or a failed request, fails the save (the editor
 *   stays dirty) and is never repeated automatically.
 * - Any write that is not verified stays pending and is reconciled by comparing
 *   the server content before any further write.
 * - Choosing the server version in a conflict fetches the draft first, then
 *   replaces the text of the open document being saved (found by URI, never by
 *   focus) only if it is unchanged since the save started. The save still fails,
 *   so the discarded text is never marked saved, and nothing is uploaded; the
 *   fetched draft becomes the baseline, so saving the reloaded text is a no-op.
 * - A read while the document is dirty (File: Revert File) becomes the baseline
 *   only once the document is clean with exactly those bytes and no save started.
 * - The update carries the row version read with the conflict check. When someone
 *   else saved after that check, Dataverse refuses the update, nothing is written,
 *   and the user gets the same conflict choice as for a change the check found.
 */
export class WebResourceFileSystemProvider implements vscode.FileSystemProvider, vscode.Disposable {
    // FSP event emitters (required by interface)
    private readonly _onDidChangeFile = new vscode.EventEmitter<vscode.FileChangeEvent[]>();
    readonly onDidChangeFile = this._onDidChangeFile.event;

    // Custom event for panel auto-refresh
    /** Fires after a save, and again after the save was published from its message. */
    private readonly _onDidSaveWebResource = new vscode.EventEmitter<{ environmentId: string; webResourceId: string }>();
    readonly onDidSaveWebResource = this._onDidSaveWebResource.event;

    // State maps (keyed by "documentKey:resourceId")
    private readonly serverState = new Map<string, ServerState>();
    private readonly pendingWrites = new Map<string, PendingWrite>();
    private readonly pendingFetches = new Map<string, Promise<EditableContent>>();
    /** Keyed by "mode:documentKey:resourceId" so a published prefetch is never served as the draft. */
    private readonly preFetchedContent = new Map<string, PrefetchedContent>();
    private readonly pendingSaveContent = new Map<string, Uint8Array>();
    /**
     * Resources whose last update Dataverse refused because someone else had changed them. The next save asks,
     * even if modifiedOn, which counts whole seconds, still equals the baseline.
     */
    private readonly refusedSaves = new Set<string>();
    /** Incremented at the start of every save; reads that span a save are discarded. */
    private readonly generations = new Map<string, number>();
    /** Per-resource save serialization. */
    private readonly saveLocks = new Map<string, Promise<void>>();
    /** Reads delivered to a dirty document, awaiting that document turning clean. */
    private readonly baselineCandidates = new RevertCandidates();

    private readonly environments = new Map<string, EnvironmentTarget>();

    private readonly encoder = new TextEncoder();
    private readonly decoder = new TextDecoder();
    private readonly subscriptions: vscode.Disposable[] = [];

    constructor(private readonly daemon: DaemonClient) {
        // Fires for content changes and for dirty-state changes (e.g. after a revert).
        this.subscriptions.push(
            vscode.workspace.onDidChangeTextDocument(event => this.promoteCandidate(event.document)),
        );
    }

    dispose(): void {
        for (const subscription of this.subscriptions) {
            subscription.dispose();
        }
        this.subscriptions.length = 0;
        this._onDidChangeFile.dispose();
        this._onDidSaveWebResource.dispose();
        this.baselineCandidates.clear();
        this.serverState.clear();
        this.pendingWrites.clear();
        this.pendingFetches.clear();
        this.preFetchedContent.clear();
        this.pendingSaveContent.clear();
        this.refusedSaves.clear();
        this.generations.clear();
        this.saveLocks.clear();
        this.environments.clear();
    }

    // ── Public API ────────────────────────────────────────────────────────

    /**
     * Maps a document key to the opening panel's URL and profile.
     * Called by WebResourcesPanel when the panel opens or the environment changes.
     */
    registerEnvironment(environmentId: string, environmentUrl: string, profileName?: string): void {
        this.environments.set(webResourceDocumentKey(environmentId, profileName), { url: environmentUrl, profileName });
    }

    // ── FileSystemProvider interface ──────────────────────────────────────

    watch(): vscode.Disposable {
        // No-op — we don't watch for external changes
        return new vscode.Disposable(() => {});
    }

    stat(uri: vscode.Uri): vscode.FileStat {
        const parsed = parseWebResourceUri(uri);
        const now = Date.now();

        // Determine permissions: read-only for non-unpublished modes (published, server-current, local-pending)
        const isReadOnly = parsed.mode === 'published'
            || parsed.mode === 'server-current'
            || parsed.mode === 'local-pending';

        return {
            type: vscode.FileType.File,
            size: 0,
            ctime: now,
            mtime: now,
            permissions: isReadOnly ? vscode.FilePermission.Readonly : undefined,
        };
    }

    readDirectory(): [string, vscode.FileType][] {
        return [];
    }

    async readFile(uri: vscode.Uri): Promise<Uint8Array> {
        const parsed = parseWebResourceUri(uri);
        const key = this.keyOf(parsed);
        const mode = parsed.mode;

        if (mode === 'local-pending') {
            return this.readLocalPending(key, uri);
        }

        // Never fall back to the daemon's default environment.
        const target = this.targetFor(parsed);

        switch (mode) {
            case 'unpublished':
                return this.readUnpublished(uri, parsed, key, target);
            case 'published':
                return this.readPublished(parsed, key, target);
            case 'server-current':
                return this.readServerCurrent(parsed, target);
        }
    }

    async writeFile(uri: vscode.Uri, content: Uint8Array): Promise<void> {
        const parsed = parseWebResourceUri(uri);

        // Only unpublished mode is writable
        if (parsed.mode !== 'unpublished') {
            throw vscode.FileSystemError.NoPermissions(uri);
        }

        // Never fall back to the daemon's default environment.
        const target = this.targetFor(parsed);
        const key = this.keyOf(parsed);

        await this.withSaveLock(key, () => this.save(uri, parsed, key, target, content));
    }

    createDirectory(): void {
        throw vscode.FileSystemError.NoPermissions();
    }

    delete(): void {
        throw vscode.FileSystemError.NoPermissions();
    }

    rename(): void {
        throw vscode.FileSystemError.NoPermissions();
    }

    // ── Opening flow (called from panel) ─────────────────────────────────

    /**
     * Opens a web resource in a VS Code text editor.
     *
     * For text resources, fetches both published and unpublished content.
     * If they differ, offers a quick pick to choose which version to view.
     * A resource that has never been published opens its draft directly.
     *
     * Opening does not change the save baseline: it is set only when the
     * editor actually receives the bytes through readFile.
     */
    async openWebResource(
        environmentId: string,
        environmentUrl: string,
        webResourceId: string,
        name: string,
        webResourceType: number,
        profileName?: string,
    ): Promise<void> {
        // Register the environment mapping
        this.registerEnvironment(environmentId, environmentUrl, profileName);
        const documentKey = webResourceDocumentKey(environmentId, profileName);

        if (isBinaryType(webResourceType)) {
            vscode.window.showInformationMessage(
                `"${name}" is a binary web resource and cannot be edited in VS Code.`,
            );
            return;
        }

        const key = `${documentKey}:${webResourceId}`;
        const generation = this.generationOf(key);

        // Fetch published + unpublished in parallel
        const [publishedResult, unpublishedResult] = await Promise.all([
            this.daemon.webResourcesGet(webResourceId, true, environmentUrl, profileName).catch((error: unknown) => {
                // A published version that is not UTF-8 is no reason to keep its repaired draft closed (#2534).
                if (daemonErrorCode(error) === 'WebResource.NotEditable') return { resource: null };
                throw error;
            }),
            this.daemon.webResourcesGet(webResourceId, false, environmentUrl, profileName),
        ]);

        // The draft must exist and be editable; a missing published version is fine.
        const draft = requireEditable(unpublishedResult, name);
        const draftText = this.decoder.decode(draft.content);
        const publishedText = optionalText(publishedResult, name);

        let mode: WebResourceContentMode = 'unpublished';

        if (publishedText !== undefined && publishedText !== draftText) {
            const choice = await vscode.window.showQuickPick(
                [
                    { label: 'Edit Unpublished', description: 'Latest saved version (editable)', picked: true, mode: 'unpublished' as const },
                    { label: 'View Published (read-only)', description: 'Currently published version', mode: 'published' as const },
                ],
                { title: `"${name}" has unpublished changes`, placeHolder: 'Which version do you want to open?' },
            );
            if (!choice) return; // User cancelled
            mode = choice.mode;
        }

        // Pre-fetch content for instant delivery, tagged with its mode and timestamp
        const fetchedAt = Date.now();
        if (mode === 'published' && publishedText !== undefined) {
            this.preFetchedContent.set(this.prefetchKey('published', key), {
                content: this.encoder.encode(publishedText),
                modifiedOn: undefined,
                generation,
                fetchedAt,
            });
        } else {
            this.preFetchedContent.set(this.prefetchKey('unpublished', key), {
                content: draft.content,
                modifiedOn: draft.modifiedOn,
                generation,
                fetchedAt,
            });
        }

        const uri = createWebResourceUri(documentKey, webResourceId, name, mode);
        const doc = await vscode.workspace.openTextDocument(uri);
        await vscode.window.showTextDocument(doc, { preview: false });

        // Set language mode from web resource type
        const languageId = getLanguageId(webResourceType);
        if (languageId) {
            await vscode.languages.setTextDocumentLanguage(doc, languageId);
        }
    }

    // ── Reads ────────────────────────────────────────────────────────────

    private async readUnpublished(
        uri: vscode.Uri,
        parsed: ParsedWebResourceUri,
        key: string,
        target: EnvironmentTarget,
    ): Promise<Uint8Array> {
        for (let attempt = 0; attempt < MAX_READ_ATTEMPTS; attempt++) {
            // A read must not interleave with a save of the same resource.
            await this.waitForSave(key);
            const generation = this.generationOf(key);

            // Pre-fetched draft (set by openWebResource) for instant delivery
            const preFetched = this.takePrefetch('unpublished', key, generation);
            if (preFetched?.modifiedOn) {
                const delivered = { content: preFetched.content, modifiedOn: preFetched.modifiedOn };
                this.adoptBaseline(uri, key, delivered, generation);
                return delivered.content;
            }

            const fetched = await this.fetchEditable(parsed, key, target, generation);
            if (this.generationOf(key) !== generation) {
                // A save started while this read was in flight; its bytes may be older
                // than the save. Read again rather than roll back the baseline.
                continue;
            }
            this.adoptBaseline(uri, key, fetched, generation);
            return fetched.content;
        }

        throw vscode.FileSystemError.Unavailable(
            `"${parsed.filename}" kept changing while it was being read. Try again.`,
        );
    }

    /** Fetches the editable draft; concurrent reads in the same save generation share one request. */
    private fetchEditable(
        parsed: ParsedWebResourceUri,
        key: string,
        target: EnvironmentTarget,
        generation: number,
    ): Promise<EditableContent> {
        const pendingKey = `unpublished:${key}#${generation}`;
        const pending = this.pendingFetches.get(pendingKey);
        if (pending) {
            return pending;
        }

        const fetchPromise = (async (): Promise<EditableContent> => {
            try {
                return await this.getEditable(parsed, target);
            } finally {
                this.pendingFetches.delete(pendingKey);
            }
        })();

        this.pendingFetches.set(pendingKey, fetchPromise);
        return fetchPromise;
    }

    private async readPublished(
        parsed: ParsedWebResourceUri,
        key: string,
        target: EnvironmentTarget,
    ): Promise<Uint8Array> {
        const preFetched = this.takePrefetch('published', key, this.generationOf(key));
        if (preFetched) {
            return preFetched.content;
        }
        const result = await this.daemon.webResourcesGet(parsed.webResourceId, true, target.url, target.profileName);
        return this.encoder.encode(requireText(result, `"${parsed.filename}" has no published version in this environment.`, parsed.filename));
    }

    private async readServerCurrent(
        parsed: ParsedWebResourceUri,
        target: EnvironmentTarget,
    ): Promise<Uint8Array> {
        // Fresh fetch — no caching, bypasses everything, never touches the baseline
        const result = await this.daemon.webResourcesGet(parsed.webResourceId, false, target.url, target.profileName);
        return this.encoder.encode(requireText(result, notFoundText(parsed.filename), parsed.filename));
    }

    private readLocalPending(key: string, uri: vscode.Uri): Uint8Array {
        const content = this.pendingSaveContent.get(key);
        if (content === undefined) {
            throw vscode.FileSystemError.FileNotFound(uri);
        }
        return content;
    }

    /**
     * Records the bytes just delivered to the editor as the baseline — unless a save
     * started meanwhile. If a dirty editor holds this document, its text is not (yet)
     * based on these bytes and advancing the baseline would hide a conflict; the bytes
     * are kept as a candidate that promoteCandidate adopts only if the document turns
     * clean with exactly this content (as File: Revert File does).
     */
    private adoptBaseline(uri: vscode.Uri, key: string, delivered: EditableContent, generation: number): void {
        if (this.generationOf(key) !== generation) return;
        if (this.baselineCandidates.holdIfDirty(key, uri, delivered, generation)) return;
        this.setBaseline(key, delivered);
    }

    /** The editor holds exactly `server`: it becomes the baseline and nothing is left to reconcile. */
    private setBaseline(key: string, server: EditableContent): void {
        this.serverState.set(key, { modifiedOn: server.modifiedOn, lastKnownContent: server.content });
        this.pendingWrites.delete(key);
        this.refusedSaves.delete(key);
        this.baselineCandidates.delete(key);
    }

    /**
     * Adopts a candidate once its document is clean and holds exactly the candidate's
     * text, and no save started since it was read. A clean document with any other
     * text drops the candidate; a dirty one leaves it waiting.
     */
    private promoteCandidate(document: vscode.TextDocument): void {
        for (const [key, candidate] of this.baselineCandidates.takeConfirmed(document)) {
            if (this.generationOf(key) !== candidate.generation) continue;
            this.setBaseline(key, { content: candidate.content, modifiedOn: candidate.modifiedOn });
        }
    }

    // ── Save ─────────────────────────────────────────────────────────────

    private async save(
        uri: vscode.Uri,
        parsed: ParsedWebResourceUri,
        key: string,
        target: EnvironmentTarget,
        content: Uint8Array,
    ): Promise<void> {
        // Any read, prefetch or baseline candidate from before this point is now stale.
        this.bumpGeneration(key);
        const generation = this.generationOf(key);
        this.baselineCandidates.delete(key);

        // The document being saved, as it is now; discarding requires it unchanged.
        const saving = captureSavingDocument(uri);

        if (!this.serverState.has(key)) {
            throw noBaselineError(parsed.filename);
        }

        const textContent = this.decoder.decode(content);

        // 1. Reconcile an earlier write that was not verified.
        const reconciliation = await this.reconcilePendingWrite(parsed, key, target);

        const baseline = this.serverState.get(key);
        if (!baseline) {
            throw stateLostError(parsed.filename);
        }

        // 2. No-change detection (not when the server diverged from our last write).
        if (reconciliation !== 'diverged' && textContent === this.decoder.decode(baseline.lastKnownContent)) {
            return;
        }

        let written = false;
        while (!written) {
            // 3. Conflict detection; throws on cancel or when the save must not write.
            const mustAsk = reconciliation === 'diverged' || this.refusedSaves.has(key);
            const resolution = await this.resolveConflicts(parsed, key, target, content, baseline, mustAsk);
            if (resolution === 'use-server') {
                // Always throws: the local text was not written, so the save must not succeed.
                return reloadServerVersion({
                    uri,
                    filename: parsed.filename,
                    content,
                    saving,
                    fetchServer: () => this.getEditable(parsed, target),
                    isCurrent: () => this.generationOf(key) === generation,
                    adopt: server => this.setBaseline(key, server),
                });
            }

            // 4. Update, mark pending, verify. An update refused because of a newer change goes back to the question.
            written = await this.updateAndVerify(uri, parsed, key, target, content, textContent, resolution.rowVersion);
        }
    }

    /**
     * If an earlier write was not verified, compare the server's draft with what was
     * written. A match becomes the new baseline. An unconfirmed write that never landed
     * (server still at the baseline) is dropped. Anything else means the server changed,
     * so the next write must go through the conflict prompt.
     */
    private async reconcilePendingWrite(
        parsed: ParsedWebResourceUri,
        key: string,
        target: EnvironmentTarget,
    ): Promise<Reconciliation> {
        const pending = this.pendingWrites.get(key);
        if (!pending) return 'none';

        let server: EditableContent;
        try {
            server = await this.getEditable(parsed, target);
        } catch (error) {
            throw pendingCheckFailedError(parsed.filename, error);
        }

        if (sameText(server.content, pending.content)) {
            this.setBaseline(key, { content: pending.content, modifiedOn: server.modifiedOn });
            return 'matched';
        }

        const baseline = this.serverState.get(key);
        if (!pending.confirmed && baseline
            && server.modifiedOn === baseline.modifiedOn
            && sameText(server.content, baseline.lastKnownContent)) {
            this.pendingWrites.delete(key);
            return 'none';
        }
        return 'diverged';
    }

    /**
     * Returns the row version that the update may replace, or 'use-server' when the user
     * chose the server version. The version is read before the user is asked, so a change
     * made while the question is open is refused too. Throws on cancel or an unknown server
     * timestamp or version so VS Code keeps the document dirty.
     */
    private async resolveConflicts(
        parsed: ParsedWebResourceUri,
        key: string,
        target: EnvironmentTarget,
        content: Uint8Array,
        baseline: ServerState,
        mustAsk: boolean,
    ): Promise<{ rowVersion: string } | 'use-server'> {
        const { modifiedOn, rowVersion } = await this.daemon.webResourcesGetModifiedOn(parsed.webResourceId, target.url, target.profileName);
        if (!modifiedOn) {
            throw unknownModifiedOnError(parsed.filename);
        }
        if (!rowVersion) {
            throw unknownVersionError(parsed.filename);
        }
        if (!mustAsk && modifiedOn === baseline.modifiedOn) {
            return { rowVersion }; // No conflict
        }

        // The local side of the "Compare First" diff is readable only while the prompt is open.
        this.pendingSaveContent.set(key, content);
        const choice = await askConflictResolution(parsed).finally(() => {
            this.pendingSaveContent.delete(key);
        });

        if (choice === 'overwrite') {
            return { rowVersion };
        }
        if (choice === 'use-server') {
            return 'use-server';
        }
        throw cancelledError(parsed.filename);
    }

    /** False when Dataverse refused the update because the resource no longer has `rowVersion`: nothing was written. */
    private async updateAndVerify(
        uri: vscode.Uri,
        parsed: ParsedWebResourceUri,
        key: string,
        target: EnvironmentTarget,
        content: Uint8Array,
        textContent: string,
        rowVersion: string,
    ): Promise<boolean> {
        let result: unknown;
        try {
            result = await sendWrite(
                { environmentUrl: target.url, profileName: target.profileName, environmentName: new URL(target.url).host },
                `Save ${parsed.filename}?`, 'Save',
                confirm => this.daemon.webResourcesUpdate(parsed.webResourceId, textContent, target.url, target.profileName, confirm, rowVersion),
            );
        } catch (error) {
            if (daemonErrorCode(error) === 'WebResource.Conflict') {
                this.refusedSaves.add(key);
                return false;
            }
            // The request may have reached the server before it failed.
            throw this.unconfirmedWrite(key, content, parsed.filename, error);
        }
        if (result === 'cancelled') throw cancelledError(parsed.filename);

        const status = classifyUpdate(result);
        if (status === 'rejected') {
            throw notAcceptedError(parsed.filename);
        }
        if (status === 'uncertain') {
            throw this.unconfirmedWrite(key, content, parsed.filename, 'no valid result was returned');
        }

        // The write is confirmed. Until verified, it must be reconciled before any further write.
        this.pendingWrites.set(key, { content, confirmed: true });

        const outcome = await this.verifyWrite(parsed, key, target, content);

        // Fire events
        this._onDidChangeFile.fire([{ type: vscode.FileChangeType.Changed, uri }]);
        const { environmentId, webResourceId } = parsed;
        const changed = (): void => this._onDidSaveWebResource.fire({ environmentId, webResourceId });
        changed();

        // Detached: its outcome must never turn a confirmed save into a failed one.
        void announceSave(this.daemon, parsed, target.url, outcome, target.profileName, changed);
        return true;
    }

    /**
     * Records a write whose outcome is unknown and returns the error that fails the
     * save (the editor stays dirty). It is not repeated; the next save reconciles it.
     */
    private unconfirmedWrite(key: string, content: Uint8Array, filename: string, cause: unknown): Error {
        this.pendingWrites.set(key, { content, confirmed: false });
        return unconfirmedWriteError(filename, cause);
    }

    private async verifyWrite(
        parsed: ParsedWebResourceUri,
        key: string,
        target: EnvironmentTarget,
        content: Uint8Array,
    ): Promise<VerificationOutcome> {
        let server: EditableContent;
        try {
            server = await this.getEditable(parsed, target);
        } catch {
            return 'unverified';
        }

        if (!sameText(server.content, content)) {
            // Someone else wrote after our update; keep it pending so the next save prompts.
            return 'diverged';
        }

        this.setBaseline(key, { content, modifiedOn: server.modifiedOn });
        return 'verified';
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private async getEditable(parsed: ParsedWebResourceUri, target: EnvironmentTarget): Promise<EditableContent> {
        const result = await this.daemon.webResourcesGet(parsed.webResourceId, false, target.url, target.profileName);
        return requireEditable(result, parsed.filename);
    }

    private keyOf(parsed: ParsedWebResourceUri): string {
        return `${parsed.environmentId}:${parsed.webResourceId}`;
    }

    private prefetchKey(mode: WebResourceContentMode, key: string): string {
        return `${mode}:${key}`;
    }

    private targetFor(parsed: ParsedWebResourceUri): EnvironmentTarget {
        const target = this.environments.get(parsed.environmentId);
        if (!target?.url) {
            throw vscode.FileSystemError.Unavailable(
                `The environment of "${parsed.filename}" is not connected. Open the PPDS Web Resources panel for that environment, then try again.`,
            );
        }
        return target;
    }

    /** Removes the prefetch for this mode and returns it only if still valid. */
    private takePrefetch(mode: WebResourceContentMode, key: string, generation: number): PrefetchedContent | undefined {
        const prefetchKey = this.prefetchKey(mode, key);
        const entry = this.preFetchedContent.get(prefetchKey);
        if (!entry) return undefined;
        this.preFetchedContent.delete(prefetchKey);
        if (entry.generation !== generation) return undefined;
        if (Date.now() - entry.fetchedAt > PREFETCH_TTL_MS) return undefined;
        return entry;
    }

    private generationOf(key: string): number {
        return this.generations.get(key) ?? 0;
    }

    private bumpGeneration(key: string): void {
        this.generations.set(key, this.generationOf(key) + 1);
    }

    private async withSaveLock<T>(key: string, work: () => Promise<T>): Promise<T> {
        const previous = this.saveLocks.get(key) ?? Promise.resolve();
        let release!: () => void;
        const done = new Promise<void>(resolve => { release = resolve; });
        const tail = previous.then(() => done);
        this.saveLocks.set(key, tail);
        try {
            await previous;
            return await work();
        } finally {
            release();
            if (this.saveLocks.get(key) === tail) {
                this.saveLocks.delete(key);
            }
        }
    }

    private async waitForSave(key: string): Promise<void> {
        for (let lock = this.saveLocks.get(key); lock; lock = this.saveLocks.get(key)) {
            await lock;
        }
    }
}
