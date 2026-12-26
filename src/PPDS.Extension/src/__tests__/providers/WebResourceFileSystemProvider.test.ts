import { describe, it, expect, vi, beforeEach } from 'vitest';
import { ResponseError } from 'vscode-jsonrpc/node';

// ── Hoisted mocks (required for vi.mock factory) ────────────────────────────

const {
    mockFireOnDidChangeFile,
    mockFireOnDidSaveWebResource,
    mockShowInformationMessage,
    mockShowWarningMessage,
    mockShowErrorMessage,
    mockShowQuickPick,
    mockOpenTextDocument,
    mockShowTextDocument,
    mockSetTextDocumentLanguage,
    mockExecuteCommand,
    emitterState,
    editorState,
} = vi.hoisted(() => ({
    mockFireOnDidChangeFile: vi.fn(),
    mockFireOnDidSaveWebResource: vi.fn(),
    mockShowInformationMessage: vi.fn(),
    mockShowWarningMessage: vi.fn(),
    mockShowErrorMessage: vi.fn(),
    mockShowQuickPick: vi.fn(),
    mockOpenTextDocument: vi.fn(),
    mockShowTextDocument: vi.fn(),
    mockSetTextDocumentLanguage: vi.fn(),
    mockExecuteCommand: vi.fn(),
    emitterState: { index: 0 },
    editorState: {
        textDocuments: [] as DocumentLike[],
        changeListeners: [] as Array<(event: { document: DocumentLike }) => void>,
        /** Implementation of workspace.applyEdit; reset before each test. */
        applyEdit: async (_edit: EditLike): Promise<boolean> => false,
    },
}));

/** What the provider reads from an open document. Plain objects in older tests set only uri/isDirty. */
interface DocumentLike {
    uri: { toString(): string };
    isDirty: boolean;
    isClosed?: boolean;
    version?: number;
    eol?: number;
    getText?(): string;
    positionAt?(offset: number): { offset: number };
}

interface EditLike {
    edits: Array<{ uri: { toString(): string }; range: { start: { offset: number }; end: { offset: number } }; text: string }>;
}

// ── Mock: vscode ────────────────────────────────────────────────────────────

vi.mock('vscode', () => ({
    Uri: {
        from(components: { scheme: string; path: string; query: string }) {
            return {
                scheme: components.scheme,
                path: components.path,
                query: components.query,
                toString() {
                    const q = this.query ? `?${this.query}` : '';
                    return `${this.scheme}://${this.path}${q}`;
                },
            };
        },
    },
    FileType: { File: 1, Directory: 2 },
    FilePermission: { Readonly: 1 },
    FileChangeType: { Changed: 2 },
    EndOfLine: { LF: 1, CRLF: 2 },
    Range: class {
        constructor(public start: unknown, public end: unknown) {}
    },
    WorkspaceEdit: class {
        edits: EditLike['edits'] = [];
        replace(uri: any, range: any, text: string) { this.edits.push({ uri, range, text }); }
    },
    EventEmitter: class {
        event = vi.fn();
        fire: ReturnType<typeof vi.fn>;
        dispose = vi.fn();
        constructor() {
            // First emitter = onDidChangeFile, second = onDidSaveWebResource
            this.fire = emitterState.index++ === 0
                ? mockFireOnDidChangeFile
                : mockFireOnDidSaveWebResource;
        }
    },
    Disposable: class {
        _dispose: () => void;
        constructor(dispose: () => void) { this._dispose = dispose; }
        dispose() { this._dispose(); }
    },
    FileSystemError: {
        NoPermissions: (uri?: any) => new Error(`NoPermissions: ${uri?.toString?.() ?? ''}`),
        FileNotFound: (uri?: any) => new Error(`FileNotFound: ${uri?.toString?.() ?? ''}`),
        Unavailable: (messageOrUri?: any) => new Error(
            `Unavailable: ${typeof messageOrUri === 'string' ? messageOrUri : messageOrUri?.toString?.() ?? ''}`,
        ),
    },
    window: {
        showInformationMessage: mockShowInformationMessage,
        showWarningMessage: mockShowWarningMessage,
        showErrorMessage: mockShowErrorMessage,
        showQuickPick: mockShowQuickPick,
        showTextDocument: mockShowTextDocument,
    },
    workspace: {
        openTextDocument: mockOpenTextDocument,
        get textDocuments() { return editorState.textDocuments; },
        onDidChangeTextDocument(listener: (event: { document: DocumentLike }) => void) {
            editorState.changeListeners.push(listener);
            return { dispose() {} };
        },
        applyEdit(edit: EditLike) { return editorState.applyEdit(edit); },
    },
    languages: {
        setTextDocumentLanguage: mockSetTextDocumentLanguage,
    },
    commands: {
        executeCommand: mockExecuteCommand,
    },
}));

// ── Import after mocks ──────────────────────────────────────────────────────

import type { FileSystemProvider } from 'vscode';
import { WebResourceFileSystemProvider } from '../../providers/WebResourceFileSystemProvider.js';

// ── Helpers ─────────────────────────────────────────────────────────────────

const ENV_URL = 'https://org.crm.dynamics.com';

function makeDaemon() {
    return {
        webResourcesGet: vi.fn(),
        webResourcesUpdate: vi.fn(),
        webResourcesGetModifiedOn: vi.fn(),
        webResourcesPublish: vi.fn(),
    };
}

function makeUri(path: string, query = '') {
    return {
        scheme: 'ppds-webresource',
        path,
        query,
        toString() {
            const q = this.query ? `?${this.query}` : '';
            return `${this.scheme}://${this.path}${q}`;
        },
    };
}

const FILE = makeUri('/env-1~/wr-1/file.js');
const PUBLISHED_FILE = makeUri('/env-1~/wr-1/file.js', 'mode=published');
const SERVER_CURRENT_FILE = makeUri('/env-1~/wr-1/file.js', 'mode=server-current');
const LOCAL_PENDING_FILE = makeUri('/env-1~/wr-1/file.js', 'mode=local-pending');

const enc = (text: string) => new TextEncoder().encode(text);
const dec = (bytes: Uint8Array) => new TextDecoder().decode(bytes);
/** Lets detached work (save notification, publish) run. */
const flush = () => new Promise<void>(resolve => setTimeout(resolve, 0));

interface Layer { content?: string | null; modifiedOn?: string | null }

/**
 * In-memory web resource with separate draft (unpublished) and published layers.
 * Each daemon method is a vi.fn over the real behaviour so a test can inject a
 * single failure with mockRejectedValueOnce / mockImplementationOnce.
 */
class FakeWebResourceService {
    draft: Layer | null = { content: 'v1', modifiedOn: 'T1' };
    published: Layer | null = { content: 'v1', modifiedOn: 'T1' };
    private stamp = 1;
    private gate: Promise<void> | undefined;

    readonly webResourcesGet = vi.fn(async (_id: string, published: boolean, _url?: string, _profile?: string): Promise<{ resource?: Layer | null }> => {
        // The server answers with the state at request time; delivery may be held.
        const layer = published ? this.published : this.draft;
        const snapshot = layer === null ? null : { ...layer };
        if (this.gate) {
            const gate = this.gate;
            this.gate = undefined;
            await gate;
        }
        return snapshot === null ? {} : { resource: snapshot };
    });

    /** Dataverse refuses an update that names another row version than the current one. */
    readonly webResourcesUpdate = vi.fn(async (_id: string, content: string, _url?: string, _profile?: string, _confirm?: string, expected?: string) => {
        if (expected !== undefined && expected !== this.rowVersion) {
            throw new ResponseError(-32000, 'changed by someone else', { code: 'WebResource.Conflict', message: 'changed by someone else' });
        }
        this.draft = { content, modifiedOn: this.nextStamp() };
        return { success: true };
    });

    readonly webResourcesGetModifiedOn = vi.fn(async (_id: string, _url?: string, _profile?: string) => ({
        modifiedOn: this.draft?.modifiedOn ?? null,
        rowVersion: this.rowVersion,
    }));

    get rowVersion(): string { return `V${this.stamp}`; }

    readonly webResourcesPublish = vi.fn(async (_ids: string[], _url?: string, _profile?: string) => {
        this.published = this.draft ? { ...this.draft } : null;
        return { publishedCount: 1 };
    });

    /** Another user saves the draft. */
    externalWrite(content: string): void {
        this.draft = { content, modifiedOn: this.nextStamp() };
    }

    /** Another user saves the draft right after the next conflict check has been answered. */
    externalWriteAfterNextCheck(content: string, sameSecond = false): void {
        this.webResourcesGetModifiedOn.mockImplementationOnce(async () => {
            const answer = { modifiedOn: this.draft?.modifiedOn ?? null, rowVersion: this.rowVersion };
            this.externalWrite(content);
            if (sameSecond) this.draft!.modifiedOn = answer.modifiedOn;
            return answer;
        });
    }

    /** Holds the response of the next webResourcesGet until the returned function is called. */
    holdNextGet(): () => void {
        let release!: () => void;
        this.gate = new Promise<void>(resolve => { release = resolve; });
        return release;
    }

    private nextStamp(): string {
        this.stamp += 1;
        return `T${this.stamp}`;
    }
}

function setup(fake = new FakeWebResourceService()) {
    const fsp = new WebResourceFileSystemProvider(fake as any);
    fsp.registerEnvironment('env-1', ENV_URL);
    return { fake, fsp };
}

/** The editor loads the draft (establishes the baseline). */
async function load(fsp: WebResourceFileSystemProvider): Promise<string> {
    return dec(await fsp.readFile(FILE as any));
}

function conflictModalCount(): number {
    return mockShowWarningMessage.mock.calls.filter(
        call => typeof call[0] === 'string' && call[0].includes('was modified on the server'),
    ).length;
}

/** An open text document, as the extension host sees it. */
class FakeDocument implements DocumentLike {
    version = 1;
    isDirty = false;
    isClosed = false;
    constructor(public uri: { toString(): string }, public text: string, public eol = 1) {}
    getText(): string { return this.text; }
    positionAt(offset: number): { offset: number } { return { offset }; }

    /** The user edits the document. */
    type(text: string): void {
        this.text = text;
        this.version += 1;
        this.isDirty = true;
        notifyChange(this);
    }
}

function notifyChange(document: DocumentLike): void {
    for (const listener of editorState.changeListeners) listener({ document });
}

/** Opens FILE in the editor with `text`, not dirty. */
function openDocument(text: string, eol = 1): FakeDocument {
    const doc = new FakeDocument(FILE, text, eol);
    editorState.textDocuments = [doc];
    return doc;
}

/** workspace.applyEdit: applies every replace to the open document with that URI, atomically. */
async function applyEditToOpenDocuments(edit: EditLike): Promise<boolean> {
    const targets = edit.edits.map(e => editorState.textDocuments.find(
        d => d.uri.toString() === e.uri.toString() && !d.isClosed,
    ));
    if (targets.some(t => !(t instanceof FakeDocument))) return false;
    edit.edits.forEach((e, i) => {
        const doc = targets[i] as FakeDocument;
        doc.text = doc.text.slice(0, e.range.start.offset) + e.text + doc.text.slice(e.range.end.offset);
        doc.version += 1;
        doc.isDirty = true;
        notifyChange(doc);
    });
    return true;
}

/**
 * File: Revert File on a document: VS Code reads the file while the document is
 * still dirty, then replaces its text and marks it clean.
 */
async function revert(fsp: WebResourceFileSystemProvider, doc: FakeDocument): Promise<void> {
    const bytes = await fsp.readFile(doc.uri as any);
    doc.text = dec(bytes);
    doc.version += 1;
    doc.isDirty = false;
    notifyChange(doc);
}

// ── Tests ───────────────────────────────────────────────────────────────────

describe('WebResourceFileSystemProvider', () => {
    beforeEach(() => {
        vi.resetAllMocks();
        emitterState.index = 0;
        editorState.textDocuments = [];
        editorState.changeListeners = [];
        editorState.applyEdit = applyEditToOpenDocuments;
    });

    // ── watch ───────────────────────────────────────────────────────────

    describe('watch', () => {
        it('returns a disposable', () => {
            const daemon = makeDaemon();
            const fsp: FileSystemProvider = new WebResourceFileSystemProvider(daemon as any);
            const disposable = fsp.watch(makeUri('/e/w/f.js') as any, { recursive: false, excludes: [] });
            expect(disposable).toBeDefined();
            expect(typeof disposable.dispose).toBe('function');
        });
    });

    // ── stat ────────────────────────────────────────────────────────────

    describe('stat', () => {
        it('returns a File type', () => {
            const daemon = makeDaemon();
            const fsp = new WebResourceFileSystemProvider(daemon as any);
            const stat = fsp.stat(makeUri('/env/wr/file.js') as any);
            expect(stat.type).toBe(1); // FileType.File
        });

        it('returns no permissions for unpublished mode', () => {
            const daemon = makeDaemon();
            const fsp = new WebResourceFileSystemProvider(daemon as any);
            const stat = fsp.stat(makeUri('/env/wr/file.js') as any);
            expect(stat.permissions).toBeUndefined();
        });

        it('returns Readonly for published mode', () => {
            const daemon = makeDaemon();
            const fsp = new WebResourceFileSystemProvider(daemon as any);
            const stat = fsp.stat(makeUri('/env/wr/file.js', 'mode=published') as any);
            expect(stat.permissions).toBe(1); // FilePermission.Readonly
        });

        it('returns Readonly for server-current mode', () => {
            const daemon = makeDaemon();
            const fsp = new WebResourceFileSystemProvider(daemon as any);
            const stat = fsp.stat(makeUri('/env/wr/file.js', 'mode=server-current') as any);
            expect(stat.permissions).toBe(1);
        });

        it('returns Readonly for local-pending mode', () => {
            const daemon = makeDaemon();
            const fsp = new WebResourceFileSystemProvider(daemon as any);
            const stat = fsp.stat(makeUri('/env/wr/file.js', 'mode=local-pending') as any);
            expect(stat.permissions).toBe(1);
        });
    });

    // ── readDirectory ───────────────────────────────────────────────────

    describe('readDirectory', () => {
        it('returns empty array', () => {
            const daemon = makeDaemon();
            const fsp: FileSystemProvider = new WebResourceFileSystemProvider(daemon as any);
            expect(fsp.readDirectory(makeUri('/') as any)).toEqual([]);
        });
    });

    // ── readFile ────────────────────────────────────────────────────────

    describe('readFile', () => {
        it('fetches unpublished content from daemon', async () => {
            const daemon = makeDaemon();
            daemon.webResourcesGet.mockResolvedValue({
                resource: { content: 'console.log("hi");', modifiedOn: '2026-01-01' },
            });
            const fsp = new WebResourceFileSystemProvider(daemon as any);
            fsp.registerEnvironment('env-1', ENV_URL);

            const result = await fsp.readFile(FILE as any);

            expect(daemon.webResourcesGet).toHaveBeenCalledWith('wr-1', false, ENV_URL, undefined);
            expect(dec(result)).toBe('console.log("hi");');
        });

        it('fetches published content from daemon', async () => {
            const daemon = makeDaemon();
            daemon.webResourcesGet.mockResolvedValue({
                resource: { content: 'published content' },
            });
            const fsp = new WebResourceFileSystemProvider(daemon as any);
            fsp.registerEnvironment('env-1', ENV_URL);

            const result = await fsp.readFile(PUBLISHED_FILE as any);

            expect(daemon.webResourcesGet).toHaveBeenCalledWith('wr-1', true, ENV_URL, undefined);
            expect(dec(result)).toBe('published content');
        });

        it('fetches server-current content bypassing cache', async () => {
            const daemon = makeDaemon();
            daemon.webResourcesGet.mockResolvedValue({
                resource: { content: 'server content' },
            });
            const fsp = new WebResourceFileSystemProvider(daemon as any);
            fsp.registerEnvironment('env-1', ENV_URL);

            const result = await fsp.readFile(SERVER_CURRENT_FILE as any);

            expect(daemon.webResourcesGet).toHaveBeenCalledWith('wr-1', false, ENV_URL, undefined);
            expect(dec(result)).toBe('server content');
        });

        it.each([
            ['unpublished', FILE, 'no longer exists'],
            ['published', PUBLISHED_FILE, 'has no published version'],
            ['server-current', SERVER_CURRENT_FILE, 'no longer exists'],
        ])('throws FileNotFound (not empty text) when the %s resource is null', async (_mode, uri, reason) => {
            const fake = new FakeWebResourceService();
            fake.draft = null;
            fake.published = null;
            const { fsp } = setup(fake);

            await expect(fsp.readFile(uri as any)).rejects.toThrow(new RegExp(`FileNotFound.*${reason}`));
        });

        it.each([
            ['missing', { modifiedOn: 'T1' }],
            ['null', { content: null, modifiedOn: 'T1' }],
        ])('throws Unavailable when content is %s', async (_label, layer) => {
            const fake = new FakeWebResourceService();
            fake.draft = layer;
            fake.published = layer;
            const { fsp } = setup(fake);

            await expect(fsp.readFile(FILE as any)).rejects.toThrow('Unavailable');
            await expect(fsp.readFile(PUBLISHED_FILE as any)).rejects.toThrow('Unavailable');
            await expect(fsp.readFile(SERVER_CURRENT_FILE as any)).rejects.toThrow('Unavailable');
        });

        it('returns valid empty text for an empty resource, and it can be edited and saved', async () => {
            const fake = new FakeWebResourceService();
            fake.draft = { content: '', modifiedOn: 'T1' };
            const { fsp } = setup(fake);

            expect(await load(fsp)).toBe('');

            // Saving the empty text again is a no-change save
            await fsp.writeFile(FILE as any, enc(''));
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();

            await fsp.writeFile(FILE as any, enc('first line'));
            expect(fake.webResourcesUpdate).toHaveBeenCalledWith('wr-1', 'first line', ENV_URL, undefined, undefined, expect.any(String));
        });

        it('refuses an editable read without modifiedOn, and the document cannot then be saved', async () => {
            const fake = new FakeWebResourceService();
            fake.draft = { content: 'v1', modifiedOn: null };
            const { fsp } = setup(fake);

            await expect(fsp.readFile(FILE as any)).rejects.toThrow(/Unavailable.*last modified/);
            await expect(fsp.writeFile(FILE as any, enc('edit'))).rejects.toThrow('Unavailable');
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
        });

        it('does not need modifiedOn for read-only published content', async () => {
            const fake = new FakeWebResourceService();
            fake.published = { content: 'pub' };
            const { fsp } = setup(fake);

            expect(dec(await fsp.readFile(PUBLISHED_FILE as any))).toBe('pub');
        });

        it('refuses to read from an unregistered environment instead of using the daemon default', async () => {
            const fake = new FakeWebResourceService();
            const fsp = new WebResourceFileSystemProvider(fake as any);

            await expect(fsp.readFile(FILE as any)).rejects.toThrow(/Unavailable.*not connected/);
            await expect(fsp.readFile(PUBLISHED_FILE as any)).rejects.toThrow('Unavailable');
            await expect(fsp.readFile(SERVER_CURRENT_FILE as any)).rejects.toThrow('Unavailable');
            expect(fake.webResourcesGet).not.toHaveBeenCalled();
        });

        it('throws for local-pending mode when no pending content', async () => {
            const daemon = makeDaemon();
            const fsp = new WebResourceFileSystemProvider(daemon as any);

            await expect(fsp.readFile(LOCAL_PENDING_FILE as any)).rejects.toThrow('FileNotFound');
        });

        it('deduplicates concurrent unpublished fetches for the same resource', async () => {
            const daemon = makeDaemon();
            daemon.webResourcesGet.mockResolvedValue({
                resource: { content: 'content', modifiedOn: '2026-01-01' },
            });
            const fsp = new WebResourceFileSystemProvider(daemon as any);
            fsp.registerEnvironment('env-1', ENV_URL);

            const [result1, result2] = await Promise.all([
                fsp.readFile(FILE as any),
                fsp.readFile(FILE as any),
            ]);

            // Only one fetch to daemon despite two concurrent reads
            expect(daemon.webResourcesGet).toHaveBeenCalledTimes(1);
            expect(dec(result1)).toBe('content');
            expect(dec(result2)).toBe('content');
        });

        it('a slow read that finishes after a save does not roll back the baseline', async () => {
            const { fake, fsp } = setup();
            await load(fsp); // baseline v1/T1

            const release = fake.holdNextGet();
            const slowRead = fsp.readFile(FILE as any); // server answers v1/T1, delivery held
            await flush();

            await fsp.writeFile(FILE as any, enc('v2')); // T2, verified
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);

            release();
            // The stale answer is discarded and the read retried
            expect(dec(await slowRead)).toBe('v2');

            // Baseline is still v2/T2: same text is a no-op, a new edit saves without a conflict prompt
            await fsp.writeFile(FILE as any, enc('v2'));
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);
            await fsp.writeFile(FILE as any, enc('v3'));
            expect(conflictModalCount()).toBe(0);
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(2);
        });

        it('server-current reads never advance the baseline', async () => {
            const { fake, fsp } = setup();
            await load(fsp);
            fake.externalWrite('theirs');

            expect(dec(await fsp.readFile(SERVER_CURRENT_FILE as any))).toBe('theirs');

            await expect(fsp.writeFile(FILE as any, enc('mine'))).rejects.toThrow(/cancelled/);
            expect(conflictModalCount()).toBe(1);
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
        });

        it('a read while the editor is dirty does not advance the baseline', async () => {
            const { fake, fsp } = setup();
            await load(fsp); // v1/T1
            fake.externalWrite('theirs'); // T2
            editorState.textDocuments = [{ uri: FILE, isDirty: true }];

            // e.g. "Compare with Saved" reads the file while the buffer is dirty
            expect(await load(fsp)).toBe('theirs');

            await expect(fsp.writeFile(FILE as any, enc('mine'))).rejects.toThrow(/cancelled/);
            expect(conflictModalCount()).toBe(1);
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
        });
    });

    // ── writeFile ───────────────────────────────────────────────────────

    describe('writeFile', () => {
        it('throws NoPermissions for published mode', async () => {
            const daemon = makeDaemon();
            const fsp = new WebResourceFileSystemProvider(daemon as any);

            await expect(fsp.writeFile(PUBLISHED_FILE as any, enc('new content'))).rejects.toThrow('NoPermissions');
        });

        it('saves content via daemon for unpublished mode', async () => {
            const { fake, fsp } = setup();
            await load(fsp);

            await fsp.writeFile(FILE as any, enc('new content'));

            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);
            expect(fake.webResourcesUpdate).toHaveBeenCalledWith('wr-1', 'new content', ENV_URL, undefined, undefined, expect.any(String));
            expect(mockShowInformationMessage).toHaveBeenCalledWith('Saved: file.js in org.crm.dynamics.com', 'Publish');
        });

        it('fires change and save events after successful write', async () => {
            const { fsp } = setup();
            await load(fsp);

            await fsp.writeFile(FILE as any, enc('new content'));

            expect(mockFireOnDidChangeFile).toHaveBeenCalled();
            expect(mockFireOnDidSaveWebResource).toHaveBeenCalledWith({
                environmentId: 'env-1~',
                webResourceId: 'wr-1',
            });
        });

        it('skips save when content is identical to last known', async () => {
            const { fake, fsp } = setup();
            await load(fsp);

            await fsp.writeFile(FILE as any, enc('v1'));

            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
        });

        it('treats a UTF-8 BOM as the same text (no write)', async () => {
            const { fake, fsp } = setup();
            await load(fsp);

            await fsp.writeFile(FILE as any, new Uint8Array([0xef, 0xbb, 0xbf, ...enc('v1')]));

            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
        });

        it('advances the baseline after a verified save (repeat save is a no-op)', async () => {
            const { fake, fsp } = setup();
            await load(fsp);

            await fsp.writeFile(FILE as any, enc('v2'));
            await fsp.writeFile(FILE as any, enc('v2'));

            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);
        });

        it('refuses to save without a prior read (no baseline)', async () => {
            const { fake, fsp } = setup();

            await expect(fsp.writeFile(FILE as any, enc('new content'))).rejects.toThrow(/no verified server copy/);

            expect(fake.webResourcesGetModifiedOn).not.toHaveBeenCalled();
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
        });

        it('refuses to save to an unregistered environment', async () => {
            const fake = new FakeWebResourceService();
            const fsp = new WebResourceFileSystemProvider(fake as any);

            await expect(fsp.writeFile(FILE as any, enc('x'))).rejects.toThrow(/not connected/);
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
        });

        it('refuses to save when the current server timestamp is unavailable', async () => {
            const { fake, fsp } = setup();
            await load(fsp);
            fake.webResourcesGetModifiedOn.mockResolvedValueOnce({ modifiedOn: null, rowVersion: 'V1' });

            await expect(fsp.writeFile(FILE as any, enc('edit'))).rejects.toThrow(/did not report when it was last modified/);

            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
        });

        it('rejects when the server reports the update as unsuccessful', async () => {
            const { fake, fsp } = setup();
            await load(fsp);
            fake.webResourcesUpdate.mockResolvedValueOnce({ success: false });

            await expect(fsp.writeFile(FILE as any, enc('edit'))).rejects.toThrow(/did not accept/);
            expect(mockFireOnDidSaveWebResource).not.toHaveBeenCalled();
            expect(mockShowInformationMessage).not.toHaveBeenCalled();

            // A definite rejection leaves nothing to reconcile: the retry is an ordinary save
            const getsBefore = fake.webResourcesGet.mock.calls.length;
            await fsp.writeFile(FILE as any, enc('edit'));
            expect(fake.webResourcesGet).toHaveBeenCalledTimes(getsBefore + 1); // verification only
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(2);
            expect(conflictModalCount()).toBe(0);
        });

        it('serializes concurrent saves of the same content into one write', async () => {
            const { fake, fsp } = setup();
            await load(fsp);

            await Promise.all([
                fsp.writeFile(FILE as any, enc('v2')),
                fsp.writeFile(FILE as any, enc('v2')),
            ]);

            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);
        });

        it('supports a draft-only resource (never published): open and save', async () => {
            const fake = new FakeWebResourceService();
            fake.published = null;
            fake.draft = { content: 'draft', modifiedOn: 'T1' };
            const { fsp } = setup(fake);

            await fsp.openWebResource('env-1', ENV_URL, 'wr-1', 'file.js', 3);

            expect(mockShowQuickPick).not.toHaveBeenCalled();
            expect(mockOpenTextDocument).toHaveBeenCalledWith(expect.objectContaining({ path: '/env-1~/wr-1/file.js', query: '' }));
            expect(await load(fsp)).toBe('draft'); // served from prefetch
            expect(fake.webResourcesGet).toHaveBeenCalledTimes(2);

            await fsp.writeFile(FILE as any, enc('draft 2'));
            expect(fake.webResourcesUpdate).toHaveBeenCalledWith('wr-1', 'draft 2', ENV_URL, undefined, undefined, expect.any(String));
        });

        // ── Publish prompt ──────────────────────────────────────────────

        it('publishes when user clicks Publish in notification', async () => {
            const { fake, fsp } = setup();
            await load(fsp);
            mockShowInformationMessage.mockResolvedValueOnce('Publish');

            await fsp.writeFile(FILE as any, enc('new content'));
            await flush();

            expect(fake.webResourcesPublish).toHaveBeenCalledWith(['wr-1'], ENV_URL, undefined, ENV_URL);
            expect(mockShowInformationMessage).toHaveBeenCalledWith('Published: file.js');
            // Once for the save and once for the publish: the Web Resources panel reads its list again on each.
            expect(mockFireOnDidSaveWebResource).toHaveBeenCalledTimes(2);
        });

        it('does not wait for the publish prompt to complete the save', async () => {
            const { fsp } = setup();
            await load(fsp);
            mockShowInformationMessage.mockReturnValueOnce(new Promise(() => {})); // never answered

            await expect(fsp.writeFile(FILE as any, enc('new content'))).resolves.toBeUndefined();
        });

        it('a publish failure does not reject the confirmed save', async () => {
            const { fake, fsp } = setup();
            await load(fsp);
            mockShowInformationMessage.mockResolvedValueOnce('Publish');
            fake.webResourcesPublish.mockRejectedValueOnce(new Error('publish down'));

            await expect(fsp.writeFile(FILE as any, enc('new content'))).resolves.toBeUndefined();
            await flush();

            expect(mockShowErrorMessage).toHaveBeenCalledWith(expect.stringContaining('publishing failed: publish down'));
            expect(fake.draft?.content).toBe('new content');
        });
    });

    // ── Pending (confirmed but unverified) writes ───────────────────────

    describe('pending write reconciliation', () => {
        /**
         * Saves `text` with no write pending: the save makes exactly one
         * webResourcesGet (verification, after the update), which fails.
         */
        async function saveUnverified(fake: FakeWebResourceService, fsp: WebResourceFileSystemProvider, text: string) {
            fake.webResourcesGet.mockRejectedValueOnce(new Error('network'));
            await fsp.writeFile(FILE as any, enc(text));
            expect(fake.draft?.content).toBe(text); // the update itself went through
        }

        it('reports "saved, verification pending" and does not throw', async () => {
            const { fake, fsp } = setup();
            await load(fsp);

            await saveUnverified(fake, fsp, 'v2');
            await flush();

            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);
            expect(mockShowWarningMessage).toHaveBeenCalledWith(expect.stringContaining('verification pending'));
            expect(mockShowInformationMessage).not.toHaveBeenCalledWith('Saved: file.js in org.crm.dynamics.com', 'Publish');
            expect(mockFireOnDidSaveWebResource).toHaveBeenCalled();
        });

        it('does not write again when the server already holds the pending content', async () => {
            const { fake, fsp } = setup();
            await load(fsp);
            await saveUnverified(fake, fsp, 'v2');

            await fsp.writeFile(FILE as any, enc('v2'));
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);

            // A new edit is written exactly once, with no conflict prompt
            await fsp.writeFile(FILE as any, enc('v3'));
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(2);
            expect(conflictModalCount()).toBe(0);
        });

        it('refuses further writes while reconciliation fails, then recovers', async () => {
            const { fake, fsp } = setup();
            await load(fsp);
            await saveUnverified(fake, fsp, 'v2');

            fake.webResourcesGet.mockRejectedValueOnce(new Error('still down'));
            await expect(fsp.writeFile(FILE as any, enc('v2'))).rejects.toThrow(/earlier save could not be verified/);
            fake.webResourcesGet.mockRejectedValueOnce(new Error('still down'));
            await expect(fsp.writeFile(FILE as any, enc('v3'))).rejects.toThrow(/could not be verified/);
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);

            // Refresh works again: unchanged content needs no write, a new edit exactly one
            await fsp.writeFile(FILE as any, enc('v2'));
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);
            await fsp.writeFile(FILE as any, enc('v3'));
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(2);
        });

        it('uploads when the editor is reverted to the old baseline text while a write is pending', async () => {
            const { fake, fsp } = setup();
            await load(fsp); // v1
            await saveUnverified(fake, fsp, 'v2'); // server now v2

            await fsp.writeFile(FILE as any, enc('v1'));

            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(2);
            expect(fake.webResourcesUpdate).toHaveBeenLastCalledWith('wr-1', 'v1', ENV_URL, undefined, undefined, expect.any(String));
            expect(fake.draft?.content).toBe('v1');
        });

        it('treats another write between update and verification as a conflict', async () => {
            const { fake, fsp } = setup();
            await load(fsp);
            fake.webResourcesUpdate.mockImplementationOnce(async (_id: string, content: string) => {
                fake.draft = { content, modifiedOn: 'T2' };
                fake.externalWrite('theirs'); // lands before our verification read
                return { success: true };
            });

            await fsp.writeFile(FILE as any, enc('mine'));
            await flush();
            expect(mockShowWarningMessage).toHaveBeenCalledWith(expect.stringContaining('someone else may have changed it'));
            expect(mockShowInformationMessage).not.toHaveBeenCalledWith('Saved: file.js in org.crm.dynamics.com', 'Publish');

            // Saving the same text again must not be skipped as "no change", nor written silently
            mockShowWarningMessage.mockResolvedValueOnce(undefined);
            await expect(fsp.writeFile(FILE as any, enc('mine'))).rejects.toThrow(/cancelled/);
            expect(conflictModalCount()).toBe(1);
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);
            expect(fake.draft?.content).toBe('theirs');

            // Explicit Overwrite writes once
            mockShowWarningMessage.mockResolvedValueOnce('Overwrite');
            await fsp.writeFile(FILE as any, enc('mine'));
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(2);
            expect(fake.draft?.content).toBe('mine');
        });
    });

    // ── Unconfirmed update results ──────────────────────────────────────

    describe('unconfirmed update results', () => {
        /** The update is applied on the server but returns `result`. */
        function landWithResult(fake: FakeWebResourceService, result: unknown) {
            fake.webResourcesUpdate.mockImplementationOnce(async (_id: string, content: string) => {
                fake.externalWrite(content);
                return result as any;
            });
        }

        it.each([
            ['undefined', undefined],
            ['null', null],
            ['an empty object', {}],
            ['a string success', { success: 'true' }],
            ['a numeric success', { success: 1 }],
            ['a non-object', true],
        ])('fails the save when the result is %s: no saved notice, no events, no repeat', async (_label, result) => {
            const { fake, fsp } = setup();
            await load(fsp);
            landWithResult(fake, result);

            await expect(fsp.writeFile(FILE as any, enc('v2'))).rejects.toThrow(/not confirmed.*may or may not/);
            await flush();

            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);
            expect(mockShowInformationMessage).not.toHaveBeenCalled();
            expect(mockShowWarningMessage).not.toHaveBeenCalled();
            expect(mockFireOnDidChangeFile).not.toHaveBeenCalled();
            expect(mockFireOnDidSaveWebResource).not.toHaveBeenCalled();
        });

        it('a failed update request is unconfirmed too, and is not repeated', async () => {
            const { fake, fsp } = setup();
            await load(fsp);
            fake.webResourcesUpdate.mockRejectedValueOnce(new Error('connection lost'));

            await expect(fsp.writeFile(FILE as any, enc('v2'))).rejects.toThrow(/not confirmed \(connection lost\)/);
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);
            expect(mockFireOnDidSaveWebResource).not.toHaveBeenCalled();
        });

        it('next save is marked saved without writing when the server holds the content', async () => {
            const { fake, fsp } = setup();
            await load(fsp);
            landWithResult(fake, undefined);
            await expect(fsp.writeFile(FILE as any, enc('v2'))).rejects.toThrow(/not confirmed/);

            await fsp.writeFile(FILE as any, enc('v2'));
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);
            expect(conflictModalCount()).toBe(0);

            // Baseline is now v2: a new edit writes once without a prompt
            await fsp.writeFile(FILE as any, enc('v3'));
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(2);
            expect(conflictModalCount()).toBe(0);
        });

        it('next save writes normally when the unconfirmed write never landed', async () => {
            const { fake, fsp } = setup();
            await load(fsp);
            fake.webResourcesUpdate.mockResolvedValueOnce(undefined as any); // nothing written

            await expect(fsp.writeFile(FILE as any, enc('v2'))).rejects.toThrow(/not confirmed/);
            expect(fake.draft?.content).toBe('v1');

            await fsp.writeFile(FILE as any, enc('v2'));
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(2);
            expect(fake.draft?.content).toBe('v2');
            expect(conflictModalCount()).toBe(0);
            expect(mockShowInformationMessage).toHaveBeenCalledWith('Saved: file.js in org.crm.dynamics.com', 'Publish');
        });

        it('next save asks before overwriting when the server changed after an unconfirmed write', async () => {
            const { fake, fsp } = setup();
            await load(fsp);
            fake.webResourcesUpdate.mockResolvedValueOnce(undefined as any);
            await expect(fsp.writeFile(FILE as any, enc('v2'))).rejects.toThrow(/not confirmed/);
            fake.externalWrite('theirs');

            mockShowWarningMessage.mockResolvedValueOnce(undefined);
            await expect(fsp.writeFile(FILE as any, enc('v2'))).rejects.toThrow(/cancelled/);
            expect(conflictModalCount()).toBe(1);
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);
            expect(fake.draft?.content).toBe('theirs');
        });

        it('next save is refused while the unconfirmed write cannot be checked', async () => {
            const { fake, fsp } = setup();
            await load(fsp);
            landWithResult(fake, {});
            await expect(fsp.writeFile(FILE as any, enc('v2'))).rejects.toThrow(/not confirmed/);

            fake.webResourcesGet.mockRejectedValueOnce(new Error('offline'));
            await expect(fsp.writeFile(FILE as any, enc('v2'))).rejects.toThrow(/could not be verified.*\(offline\)/);
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);
        });

        it('reloading the document clears the unconfirmed write', async () => {
            const { fake, fsp } = setup();
            await load(fsp);
            landWithResult(fake, undefined);
            await expect(fsp.writeFile(FILE as any, enc('v2'))).rejects.toThrow(/not confirmed/);

            expect(await load(fsp)).toBe('v2'); // e.g. File: Revert File
            const getsBefore = fake.webResourcesGet.mock.calls.length;
            await fsp.writeFile(FILE as any, enc('v3'));
            expect(fake.webResourcesGet).toHaveBeenCalledTimes(getsBefore + 1); // verification only
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(2);
        });
    });

    // ── Conflict handling ───────────────────────────────────────────────

    describe('conflicts', () => {
        /** Editor loaded v1/T1 and holds unsaved "mine"; someone else saved "theirs" (T2). */
        async function setupConflict() {
            const ctx = setup();
            await load(ctx.fsp); // v1/T1
            const doc = openDocument('v1');
            doc.type('mine'); // version 2, dirty
            ctx.fake.externalWrite('theirs'); // T2
            return { ...ctx, doc };
        }

        /** The next save of "mine" still finds the conflict: the baseline was not moved. */
        async function expectBaselineUnchanged(fsp: WebResourceFileSystemProvider, modalsBefore: number) {
            mockShowWarningMessage.mockResolvedValueOnce(undefined);
            await expect(fsp.writeFile(FILE as any, enc('mine'))).rejects.toThrow(/cancelled/);
            expect(conflictModalCount()).toBe(modalsBefore + 1);
        }

        it('Overwrite writes the local version once', async () => {
            const { fake, fsp } = await setupConflict();
            mockShowWarningMessage.mockResolvedValueOnce('Overwrite');

            await fsp.writeFile(FILE as any, enc('mine'));

            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);
            expect(fake.draft?.content).toBe('mine');
        });

        it('dismissing the conflict dialog rejects the save and reloads nothing', async () => {
            const { fake, fsp, doc } = await setupConflict();
            mockShowWarningMessage.mockResolvedValueOnce(undefined);
            const getsBefore = fake.webResourcesGet.mock.calls.length;

            await expect(fsp.writeFile(FILE as any, enc('mine'))).rejects.toThrow(/cancelled/);

            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
            expect(fake.webResourcesGet).toHaveBeenCalledTimes(getsBefore);
            expect(doc.text).toBe('mine');
            expect(doc.version).toBe(2);
            await expectBaselineUnchanged(fsp, 1);
        });

        // ── A change made after the conflict check (#2278) ───────────────

        /** Editor holds unsaved "mine"; someone else saves "theirs" between the conflict check and the upload. */
        async function setupLateConflict(sameSecond = false) {
            const ctx = setup();
            await load(ctx.fsp);
            const doc = openDocument('v1');
            doc.type('mine');
            ctx.fake.externalWriteAfterNextCheck('theirs', sameSecond);
            return { ...ctx, doc };
        }

        it('a save sends the row version that the conflict check read', async () => {
            const { fake, fsp } = setup();
            await load(fsp);

            await fsp.writeFile(FILE as any, enc('mine'));

            expect(fake.webResourcesUpdate).toHaveBeenCalledExactlyOnceWith('wr-1', 'mine', ENV_URL, undefined, undefined, 'V1');
        });

        it.each([[false], [true]])('a save refused by Dataverse asks, and Cancel leaves the other change (same second: %s)', async sameSecond => {
            const { fake, fsp, doc } = await setupLateConflict(sameSecond);
            mockShowWarningMessage.mockResolvedValueOnce(undefined);

            await expect(fsp.writeFile(FILE as any, enc('mine'))).rejects.toThrow(/cancelled/);

            expect(conflictModalCount()).toBe(1);
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1); // the refused one
            expect(fake.draft?.content).toBe('theirs');
            expect(doc.text).toBe('mine');
            expect(mockFireOnDidSaveWebResource).not.toHaveBeenCalled();

            // The next save asks again, before it sends anything
            await expectBaselineUnchanged(fsp, 1);
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);
            expect(fake.draft?.content).toBe('theirs');
        });

        it('Overwrite after a refused save writes over the version the question was about', async () => {
            const { fake, fsp } = await setupLateConflict();
            mockShowWarningMessage.mockResolvedValueOnce('Overwrite');

            await fsp.writeFile(FILE as any, enc('mine'));

            expect(fake.webResourcesUpdate.mock.calls.map(call => call[5])).toEqual(['V1', 'V2']);
            expect(fake.draft?.content).toBe('mine');

            // The conflict is settled: the next edit saves without a question
            await fsp.writeFile(FILE as any, enc('mine 2'));
            expect(conflictModalCount()).toBe(1);
            expect(fake.draft?.content).toBe('mine 2');
        });

        it('Discard My Work after a refused save loads the other change', async () => {
            const { fake, fsp, doc } = await setupLateConflict();
            mockShowWarningMessage.mockResolvedValueOnce('Discard My Work');

            await expect(fsp.writeFile(FILE as any, enc('mine'))).rejects.toThrow(/discarded/);

            expect(doc.text).toBe('theirs');
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);
            expect(fake.draft?.content).toBe('theirs');
        });

        it('asks again when another change arrives while the question is open', async () => {
            const { fake, fsp } = await setupConflict();
            mockShowWarningMessage
                .mockImplementationOnce(async () => { fake.externalWrite('theirs again'); return 'Overwrite'; })
                .mockResolvedValueOnce(undefined);

            await expect(fsp.writeFile(FILE as any, enc('mine'))).rejects.toThrow(/cancelled/);

            expect(conflictModalCount()).toBe(2);
            expect(fake.draft?.content).toBe('theirs again');
        });

        it('writes nothing when the server does not report a row version', async () => {
            const { fake, fsp } = setup();
            await load(fsp);
            fake.webResourcesGetModifiedOn.mockResolvedValueOnce({ modifiedOn: 'T1' } as any);

            await expect(fsp.writeFile(FILE as any, enc('mine'))).rejects.toThrow(/did not report its version/);

            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
        });

        // ── Discard My Work / Use Server Version ────────────────────────

        it.each([
            ['Discard My Work', ['Discard My Work']],
            ['Compare First then Use Server Version', ['Compare First', 'Use Server Version']],
        ])('%s fetches the draft and loads it into the open document, uploading nothing', async (_label, answers) => {
            const { fake, fsp, doc } = await setupConflict();
            for (const answer of answers) mockShowWarningMessage.mockResolvedValueOnce(answer);
            const getsBefore = fake.webResourcesGet.mock.calls.length;

            // The save fails, so VS Code never marks the discarded "mine" as saved
            await expect(fsp.writeFile(FILE as any, enc('mine'))).rejects.toThrow(
                /discarded and the server version is now in the editor.*Nothing was uploaded/,
            );

            expect(fake.webResourcesGet).toHaveBeenCalledTimes(getsBefore + 1); // fresh draft
            expect(doc.text).toBe('theirs');
            expect(doc.isDirty).toBe(true);
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
            expect(fake.draft).toEqual({ content: 'theirs', modifiedOn: 'T2' });
            expect(mockFireOnDidChangeFile).not.toHaveBeenCalled();
            expect(mockFireOnDidSaveWebResource).not.toHaveBeenCalled();
            expect(mockShowInformationMessage).not.toHaveBeenCalled();
            await expect(fsp.readFile(LOCAL_PENDING_FILE as any)).rejects.toThrow('FileNotFound');

            // Saving the reloaded text is a clean no-op
            await expect(fsp.writeFile(FILE as any, enc('theirs'))).resolves.toBeUndefined();
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();

            // The baseline is theirs/T2: a new edit saves once, without a prompt
            await fsp.writeFile(FILE as any, enc('theirs + mine'));
            expect(conflictModalCount()).toBe(1);
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);
        });

        it('Discard My Work accepts submitted bytes with a BOM and CRLF that match the document', async () => {
            const fake = new FakeWebResourceService();
            fake.draft = { content: 'a\r\nb', modifiedOn: 'T1' };
            const { fsp } = setup(fake);
            await load(fsp);
            const doc = openDocument('a\r\nb', 2); // CRLF
            doc.type('a\r\nmine');
            fake.externalWrite('a\r\ntheirs');
            mockShowWarningMessage.mockResolvedValueOnce('Discard My Work');
            const withBom = (text: string) => new Uint8Array([0xef, 0xbb, 0xbf, ...enc(text)]);

            await expect(fsp.writeFile(FILE as any, withBom('a\r\nmine'))).rejects.toThrow(/server version is now in the editor/);
            expect(doc.text).toBe('a\r\ntheirs');

            await fsp.writeFile(FILE as any, withBom('a\r\ntheirs'));
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
        });

        it.each([
            ['the request fails', (fake: FakeWebResourceService) => {
                fake.webResourcesGet.mockRejectedValueOnce(new Error('offline'));
            }, /Could not load the server version.*\(offline\).*Nothing was discarded/],
            ['the draft no longer exists', (fake: FakeWebResourceService) => {
                fake.draft = null;
            }, /Could not load the server version.*FileNotFound.*Nothing was discarded/],
            ['the server returns no content', (fake: FakeWebResourceService) => {
                fake.draft = { modifiedOn: 'T2' };
            }, /Could not load the server version.*not available.*Nothing was discarded/],
            ['the server omits modifiedOn', (fake: FakeWebResourceService) => {
                fake.draft = { content: 'theirs', modifiedOn: null };
            }, /Could not load the server version.*last modified.*Nothing was discarded/],
        ])('when %s, Discard My Work keeps the edits and the baseline', async (_label, breakFetch, message) => {
            const { fake, fsp, doc } = await setupConflict();
            mockShowWarningMessage.mockImplementationOnce(async () => {
                breakFetch(fake);
                return 'Discard My Work';
            });

            await expect(fsp.writeFile(FILE as any, enc('mine'))).rejects.toThrow(message);

            expect(doc.text).toBe('mine');
            expect(doc.version).toBe(2);
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
            expect(mockFireOnDidSaveWebResource).not.toHaveBeenCalled();

            fake.draft = { content: 'theirs', modifiedOn: 'T2' };
            await expectBaselineUnchanged(fsp, 1);
        });

        it.each([
            {
                label: 'the document is not open in an editor',
                arrange: () => { editorState.textDocuments = []; },
                duringPrompt: () => {},
                submitted: 'mine',
                reason: /no longer open in the editor/,
            },
            {
                label: 'the document was closed during the prompt',
                arrange: () => {},
                duringPrompt: (doc: FakeDocument) => { doc.isClosed = true; editorState.textDocuments = []; },
                submitted: 'mine',
                reason: /no longer open in the editor/,
            },
            {
                label: 'the document was closed and reopened during the prompt',
                arrange: () => {},
                duringPrompt: (doc: FakeDocument) => {
                    doc.isClosed = true;
                    const reopened = new FakeDocument(FILE, 'mine');
                    reopened.isDirty = true;
                    editorState.textDocuments = [reopened];
                },
                submitted: 'mine',
                reason: /no longer open in the editor/,
            },
            {
                label: 'the document was edited during the prompt',
                arrange: () => {},
                duringPrompt: (doc: FakeDocument) => doc.type('mine, edited'),
                submitted: 'mine',
                reason: /no longer holds the text that was being saved/,
            },
            {
                label: 'the submitted bytes are not the document text',
                arrange: () => {},
                duringPrompt: () => {},
                submitted: 'mine\r\n', // the document holds "mine"
                reason: /no longer holds the text that was being saved/,
            },
            {
                label: 'the server version uses other line endings than the editor',
                arrange: (fake: FakeWebResourceService) => fake.externalWrite('theirs\r\nmore'),
                duringPrompt: () => {},
                submitted: 'mine',
                reason: /different line endings/,
            },
            {
                label: 'the editor does not apply the edit',
                arrange: () => { editorState.applyEdit = async () => false; },
                duringPrompt: () => {},
                submitted: 'mine',
                reason: /did not accept the server version/,
            },
            {
                label: 'applying the edit throws',
                arrange: () => { editorState.applyEdit = async () => { throw new Error('host error'); }; },
                duringPrompt: () => {},
                submitted: 'mine',
                reason: /did not accept the server version/,
            },
        ])('refuses to discard and keeps the edits when $label', async ({ arrange, duringPrompt, submitted, reason }) => {
            const { fake, fsp, doc } = await setupConflict();
            arrange(fake);
            let textAfterPrompt: string | undefined;
            let versionAfterPrompt: number | undefined;
            mockShowWarningMessage.mockImplementationOnce(async () => {
                duringPrompt(doc);
                textAfterPrompt = doc.text;
                versionAfterPrompt = doc.version;
                return 'Discard My Work';
            });
            const draftBefore = { ...fake.draft };

            await expect(fsp.writeFile(FILE as any, enc(submitted))).rejects.toThrow(
                new RegExp(`were not discarded because .*${reason.source}.*still in the editor`),
            );

            expect(doc.text).toBe(textAfterPrompt);
            expect(doc.version).toBe(versionAfterPrompt);
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
            expect(fake.draft).toEqual(draftBefore);
            expect(mockFireOnDidSaveWebResource).not.toHaveBeenCalled();

            editorState.applyEdit = applyEditToOpenDocuments;
            await expectBaselineUnchanged(fsp, 1);
        });

        it('does not adopt the server version when the editor ends up holding other text', async () => {
            const { fake, fsp, doc } = await setupConflict();
            mockShowWarningMessage.mockResolvedValueOnce('Discard My Work');
            editorState.applyEdit = async edit => {
                await applyEditToOpenDocuments(edit);
                doc.type('theirs + typed meanwhile');
                return true;
            };

            await expect(fsp.writeFile(FILE as any, enc('mine'))).rejects.toThrow(/could not confirm.*Nothing was saved or uploaded/);
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();

            // Not adopted: even the server text is checked for a conflict on the next save
            mockShowWarningMessage.mockResolvedValueOnce(undefined);
            await expect(fsp.writeFile(FILE as any, enc('theirs'))).rejects.toThrow(/cancelled/);
            expect(conflictModalCount()).toBe(2);
        });

        it('never edits another open document', async () => {
            const { fake, fsp, doc } = await setupConflict();
            const other = new FakeDocument(makeUri('/env-1~/wr-2/other.js'), 'other');
            editorState.textDocuments = [other, doc];
            mockShowWarningMessage.mockResolvedValueOnce('Discard My Work');

            await expect(fsp.writeFile(FILE as any, enc('mine'))).rejects.toThrow(/server version is now in the editor/);

            expect(other.text).toBe('other');
            expect(other.version).toBe(1);
            expect(doc.text).toBe('theirs');
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
        });

        it('Compare First shows the diff with local content and Cancel rejects the save', async () => {
            const { fake, fsp } = await setupConflict();
            let localDuringDiff: string | undefined;
            mockExecuteCommand.mockImplementationOnce(async () => {
                localDuringDiff = dec(await fsp.readFile(LOCAL_PENDING_FILE as any));
            });
            mockShowWarningMessage
                .mockResolvedValueOnce('Compare First')
                .mockResolvedValueOnce(undefined);

            await expect(fsp.writeFile(FILE as any, enc('mine'))).rejects.toThrow(/cancelled/);

            expect(mockExecuteCommand).toHaveBeenCalledWith(
                'vscode.diff',
                expect.objectContaining({ query: 'mode=server-current' }),
                expect.objectContaining({ query: 'mode=local-pending' }),
                expect.stringContaining('file.js'),
            );
            expect(localDuringDiff).toBe('mine');
            // VS Code adds the Cancel button itself
            expect(mockShowWarningMessage).toHaveBeenLastCalledWith(
                expect.any(String), { modal: true }, 'Save My Version', 'Use Server Version');
            await expect(fsp.readFile(LOCAL_PENDING_FILE as any)).rejects.toThrow('FileNotFound');
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
        });

        it('Compare First then Save My Version writes exactly once', async () => {
            const { fake, fsp } = await setupConflict();
            mockShowWarningMessage
                .mockResolvedValueOnce('Compare First')
                .mockResolvedValueOnce('Save My Version');

            await fsp.writeFile(FILE as any, enc('mine'));

            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);
            expect(fake.draft?.content).toBe('mine');
            expect(mockFireOnDidSaveWebResource).toHaveBeenCalledTimes(1);
        });

        it('Compare First then Cancel reloads nothing', async () => {
            const { fake, fsp, doc } = await setupConflict();
            mockShowWarningMessage
                .mockResolvedValueOnce('Compare First')
                .mockResolvedValueOnce(undefined);
            const getsBefore = fake.webResourcesGet.mock.calls.length;

            await expect(fsp.writeFile(FILE as any, enc('mine'))).rejects.toThrow(/cancelled/);

            expect(fake.webResourcesGet).toHaveBeenCalledTimes(getsBefore);
            expect(doc.text).toBe('mine');
            expect(doc.version).toBe(2);
            await expectBaselineUnchanged(fsp, 1);
        });
    });

    // ── File: Revert File on a dirty document ───────────────────────────

    describe('revert of a dirty document', () => {
        it('adopts the reverted server version once the document is clean with it', async () => {
            const { fake, fsp } = setup();
            await load(fsp); // v1/T1
            const doc = openDocument('v1');
            doc.type('mine');
            fake.externalWrite('theirs'); // T2

            await revert(fsp, doc);
            expect(doc.text).toBe('theirs');

            // Saving the reverted text writes nothing; a new edit saves without a prompt
            await fsp.writeFile(FILE as any, enc('theirs'));
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
            await fsp.writeFile(FILE as any, enc('theirs + edit'));
            expect(conflictModalCount()).toBe(0);
            expect(fake.webResourcesUpdate).toHaveBeenCalledTimes(1);
        });

        it('a save refused for lack of a baseline works after a revert', async () => {
            const { fake, fsp } = setup();
            const doc = openDocument('v1'); // opened without PPDS having read it
            doc.type('mine');

            await expect(fsp.writeFile(FILE as any, enc('mine'))).rejects.toThrow(/no verified server copy/);
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();

            await revert(fsp, doc);
            await fsp.writeFile(FILE as any, enc('v1 + mine'));
            expect(fake.webResourcesUpdate).toHaveBeenCalledWith('wr-1', 'v1 + mine', ENV_URL, undefined, undefined, expect.any(String));
            expect(conflictModalCount()).toBe(0);
        });

        it('does not adopt a dirty read when the document turns clean with other text', async () => {
            const { fake, fsp } = setup();
            await load(fsp); // v1/T1
            const doc = openDocument('v1');
            doc.type('mine');
            fake.externalWrite('theirs'); // T2

            expect(await load(fsp)).toBe('theirs'); // e.g. Compare with Saved, while dirty
            doc.type('mine, more'); // still dirty: nothing happens

            // Undo back to the saved text: clean, but not the bytes that were read
            doc.text = 'v1';
            doc.version += 1;
            doc.isDirty = false;
            notifyChange(doc);
            // The candidate is gone; a later clean state with its text is not promoted either
            doc.text = 'theirs';
            notifyChange(doc);

            mockShowWarningMessage.mockResolvedValueOnce(undefined);
            await expect(fsp.writeFile(FILE as any, enc('mine'))).rejects.toThrow(/cancelled/);
            expect(conflictModalCount()).toBe(1);
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
        });

        it('does not adopt a read made stale by a save that started after it', async () => {
            const { fake, fsp } = setup();
            await load(fsp); // v1/T1
            const doc = openDocument('v1');
            doc.type('mine');
            fake.externalWrite('theirs'); // T2

            expect(await load(fsp)).toBe('theirs'); // read while dirty
            mockShowWarningMessage.mockResolvedValueOnce(undefined);
            await expect(fsp.writeFile(FILE as any, enc('mine'))).rejects.toThrow(/cancelled/);

            // The document turns clean with exactly the read text, but a save started since
            doc.text = 'theirs';
            doc.version += 1;
            doc.isDirty = false;
            notifyChange(doc);

            mockShowWarningMessage.mockResolvedValueOnce(undefined);
            await expect(fsp.writeFile(FILE as any, enc('theirs + mine'))).rejects.toThrow(/cancelled/);
            expect(conflictModalCount()).toBe(2);
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
        });
    });

    // ── createDirectory / delete / rename ───────────────────────────────

    describe('unsupported operations', () => {
        it('createDirectory throws NoPermissions', () => {
            const daemon = makeDaemon();
            const fsp: FileSystemProvider = new WebResourceFileSystemProvider(daemon as any);
            expect(() => fsp.createDirectory(makeUri('/foo') as any)).toThrow('NoPermissions');
        });

        it('delete throws NoPermissions', () => {
            const daemon = makeDaemon();
            const fsp: FileSystemProvider = new WebResourceFileSystemProvider(daemon as any);
            expect(() => fsp.delete(makeUri('/foo') as any, { recursive: false })).toThrow('NoPermissions');
        });

        it('rename throws NoPermissions', () => {
            const daemon = makeDaemon();
            const fsp: FileSystemProvider = new WebResourceFileSystemProvider(daemon as any);
            expect(() => fsp.rename(makeUri('/old') as any, makeUri('/new') as any, { overwrite: false })).toThrow('NoPermissions');
        });
    });

    // ── openWebResource ─────────────────────────────────────────────────

    describe('openWebResource', () => {
        it('shows info message for binary types', async () => {
            const daemon = makeDaemon();
            const fsp = new WebResourceFileSystemProvider(daemon as any);

            await fsp.openWebResource('env-1', ENV_URL, 'wr-1', 'image.png', 5);

            expect(mockShowInformationMessage).toHaveBeenCalledWith(
                expect.stringContaining('binary web resource'),
            );
            expect(daemon.webResourcesGet).not.toHaveBeenCalled();
        });

        it('opens editor for text resources when published equals unpublished', async () => {
            const daemon = makeDaemon();
            daemon.webResourcesGet.mockResolvedValue({
                resource: { content: 'same content', modifiedOn: '2026-01-01' },
            });
            const mockDoc = { uri: makeUri('/env-1~/wr-1/script.js') };
            mockOpenTextDocument.mockResolvedValue(mockDoc);
            const fsp = new WebResourceFileSystemProvider(daemon as any);

            await fsp.openWebResource('env-1', ENV_URL, 'wr-1', 'script.js', 3);

            // Both published and unpublished fetched
            expect(daemon.webResourcesGet).toHaveBeenCalledTimes(2);
            // No quick pick since content is the same
            expect(mockShowQuickPick).not.toHaveBeenCalled();
            // Document opened
            expect(mockOpenTextDocument).toHaveBeenCalled();
            expect(mockShowTextDocument).toHaveBeenCalledWith(mockDoc, { preview: false });
            // Language set to javascript for type 3
            expect(mockSetTextDocumentLanguage).toHaveBeenCalledWith(mockDoc, 'javascript');
        });

        it('shows quick pick when published differs from unpublished', async () => {
            const daemon = makeDaemon();
            daemon.webResourcesGet
                .mockResolvedValueOnce({ resource: { content: 'published v1' } })   // published
                .mockResolvedValueOnce({ resource: { content: 'unpublished v2', modifiedOn: '2026-01-01' } }); // unpublished
            mockShowQuickPick.mockResolvedValue({ mode: 'unpublished' });
            const mockDoc = { uri: makeUri('/env-1~/wr-1/script.js') };
            mockOpenTextDocument.mockResolvedValue(mockDoc);
            const fsp = new WebResourceFileSystemProvider(daemon as any);

            await fsp.openWebResource('env-1', ENV_URL, 'wr-1', 'script.js', 3);

            expect(mockShowQuickPick).toHaveBeenCalled();
            expect(mockOpenTextDocument).toHaveBeenCalled();
        });

        it('does nothing when user cancels quick pick', async () => {
            const daemon = makeDaemon();
            daemon.webResourcesGet
                .mockResolvedValueOnce({ resource: { content: 'published v1' } })
                .mockResolvedValueOnce({ resource: { content: 'unpublished v2', modifiedOn: '2026-01-01' } });
            mockShowQuickPick.mockResolvedValue(undefined); // user cancelled
            const fsp = new WebResourceFileSystemProvider(daemon as any);

            await fsp.openWebResource('env-1', ENV_URL, 'wr-1', 'script.js', 3);

            expect(mockOpenTextDocument).not.toHaveBeenCalled();
        });

        it('does not set language for types without a languageId', async () => {
            const daemon = makeDaemon();
            daemon.webResourcesGet.mockResolvedValue({
                resource: { content: '<xsl:stylesheet/>', modifiedOn: '2026-01-01' },
            });
            const mockDoc = { uri: makeUri('/env-1~/wr-1/transform.xslt') };
            mockOpenTextDocument.mockResolvedValue(mockDoc);
            const fsp = new WebResourceFileSystemProvider(daemon as any);

            // Type 9 = XSL, has languageId 'xsl'
            await fsp.openWebResource('env-1', ENV_URL, 'wr-1', 'transform.xslt', 9);
            expect(mockSetTextDocumentLanguage).toHaveBeenCalledWith(mockDoc, 'xsl');
        });

        it('throws FileNotFound and opens nothing when the draft does not exist', async () => {
            const fake = new FakeWebResourceService();
            fake.draft = null;
            fake.published = null;
            const fsp = new WebResourceFileSystemProvider(fake as any);

            await expect(fsp.openWebResource('env-1', ENV_URL, 'wr-1', 'file.js', 3)).rejects.toThrow('FileNotFound');
            expect(mockOpenTextDocument).not.toHaveBeenCalled();
        });

        // #2534
        it('opens a good draft when the published version is not UTF-8', async () => {
            const daemon = makeDaemon();
            daemon.webResourcesGet
                .mockRejectedValueOnce(new ResponseError(-32000, 'not valid UTF-8 text', { code: 'WebResource.NotEditable' }))
                .mockResolvedValueOnce({ resource: { content: 'repaired', modifiedOn: '2026-01-01' } });
            mockOpenTextDocument.mockResolvedValue({ uri: makeUri('/env-1~/wr-1/script.js') });
            const fsp = new WebResourceFileSystemProvider(daemon as any);

            await fsp.openWebResource('env-1', ENV_URL, 'wr-1', 'script.js', 3);

            expect(mockShowQuickPick).not.toHaveBeenCalled();
            expect(mockOpenTextDocument).toHaveBeenCalled();
        });

        it.each([
            ['the draft is not UTF-8', false, 'WebResource.NotEditable'],
            ['the published version could not be read for another reason', true, 'Connection.Throttled'],
        ])('opens nothing and passes the reason on when %s', async (_, failsPublished, code) => {
            const daemon = makeDaemon();
            daemon.webResourcesGet.mockImplementation(async (_id: string, published: boolean) => {
                if (published === failsPublished) throw new ResponseError(-32000, 'the reason', { code });
                return { resource: { content: 'text', modifiedOn: '2026-01-01' } };
            });
            const fsp = new WebResourceFileSystemProvider(daemon as any);

            await expect(fsp.openWebResource('env-1', ENV_URL, 'wr-1', 'script.js', 3)).rejects.toThrow('the reason');
            expect(mockOpenTextDocument).not.toHaveBeenCalled();
        });

        it('rejects a published reply without content before opening the healthy draft', async () => {
            const { fake, fsp } = setup();
            fake.published = { modifiedOn: 'T1' };

            await expect(fsp.openWebResource('env-1', ENV_URL, 'wr-1', 'file.js', 3)).rejects.toThrow('Unavailable');
            expect(mockOpenTextDocument).not.toHaveBeenCalled();
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
        });

        it('does not set the save baseline by itself', async () => {
            const fake = new FakeWebResourceService();
            const fsp = new WebResourceFileSystemProvider(fake as any);

            await fsp.openWebResource('env-1', ENV_URL, 'wr-1', 'file.js', 3);
            // The mocked openTextDocument never calls readFile, like an already-open document

            await expect(fsp.writeFile(FILE as any, enc('edit'))).rejects.toThrow(/no verified server copy/);
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
        });

        it('reopening while a dirty editor shows older text does not hide a conflict', async () => {
            const { fake, fsp } = setup();
            await load(fsp); // v1/T1 in the editor
            fake.externalWrite('theirs'); // T2
            mockShowQuickPick.mockResolvedValue({ mode: 'unpublished' });

            await fsp.openWebResource('env-1', ENV_URL, 'wr-1', 'file.js', 3); // document already open: no read

            mockShowWarningMessage.mockResolvedValueOnce(undefined);
            await expect(fsp.writeFile(FILE as any, enc('mine'))).rejects.toThrow(/cancelled/);
            expect(conflictModalCount()).toBe(1);
            expect(fake.webResourcesUpdate).not.toHaveBeenCalled();
        });

        it('never serves a published prefetch as the editable draft', async () => {
            const fake = new FakeWebResourceService();
            fake.published = { content: 'pub', modifiedOn: 'T0' };
            fake.draft = { content: 'draft', modifiedOn: 'T1' };
            const { fsp } = setup(fake);
            mockShowQuickPick.mockResolvedValue({ mode: 'published' });

            await fsp.openWebResource('env-1', ENV_URL, 'wr-1', 'file.js', 3);
            expect(mockOpenTextDocument).toHaveBeenCalledWith(expect.objectContaining({ query: 'mode=published' }));

            expect(await load(fsp)).toBe('draft');
            expect(fake.webResourcesGet).toHaveBeenCalledTimes(3); // the draft was fetched, not taken from the prefetch
            expect(dec(await fsp.readFile(PUBLISHED_FILE as any))).toBe('pub');
            expect(fake.webResourcesGet).toHaveBeenCalledTimes(3); // published served from its prefetch
        });

        it('discards a prefetch made stale by a later save', async () => {
            const { fake, fsp } = setup();
            await load(fsp); // v1/T1
            await fsp.openWebResource('env-1', ENV_URL, 'wr-1', 'file.js', 3); // prefetch v1/T1, not consumed

            await fsp.writeFile(FILE as any, enc('v2'));

            expect(await load(fsp)).toBe('v2');
        });

        it('discards a prefetch older than its time limit', async () => {
            const { fake, fsp } = setup();
            await fsp.openWebResource('env-1', ENV_URL, 'wr-1', 'file.js', 3);
            fake.externalWrite('newer');

            const now = Date.now();
            const spy = vi.spyOn(Date, 'now').mockReturnValue(now + 31_000);
            try {
                expect(await load(fsp)).toBe('newer');
            } finally {
                spy.mockRestore();
            }
        });
    });

    // ── registerEnvironment ─────────────────────────────────────────────

    describe('a save to an environment that the daemon wants confirmed', () => {
        /** The daemon has `url` saved as Production: it refuses, before it writes, what does not confirm the address. */
        function protectedSetup(url: string) {
            const { fake, fsp } = setup();
            fsp.registerEnvironment('env-1', url);
            const write = fake.webResourcesUpdate.getMockImplementation()!;
            fake.webResourcesUpdate.mockImplementation(async (id: string, content: string, _url?: string, _profile?: string, confirm?: string, expected?: string) => {
                if (confirm === url) return write(id, content, undefined, undefined, undefined, expected);
                throw new ResponseError(-32000, 'refused', { code: 'Environment.ConfirmationRequired', protectedEnvironment: { url, type: null } });
            });
            return { fake, fsp };
        }

        it('asks once, naming it, and saves', async () => {
            const { fake, fsp } = protectedSetup('https://yes.crm.dynamics.com');
            mockShowWarningMessage.mockResolvedValueOnce('Save');
            await load(fsp);
            await fsp.writeFile(FILE as any, enc('v2'));
            await fsp.writeFile(FILE as any, enc('v3'));

            expect(fake.draft?.content).toBe('v3');
            expect(mockShowWarningMessage.mock.calls).toEqual([
                ['Save file.js?', { modal: true, detail: expect.stringContaining('Environment: yes.crm.dynamics.com (no saved type)') }, 'Save'],
            ]);
        });

        it('fails the save without a yes: nothing was written, and the next save asks again and saves', async () => {
            const { fake, fsp } = protectedSetup('https://no.crm.dynamics.com');
            mockShowWarningMessage.mockResolvedValueOnce(undefined).mockResolvedValueOnce('Save');
            await load(fsp);
            await expect(fsp.writeFile(FILE as any, enc('v2'))).rejects.toThrow(/cancelled.*not saved/);
            expect(fake.draft?.content).toBe('v1');

            const reads = fake.webResourcesGet.mock.calls.length;
            await fsp.writeFile(FILE as any, enc('v2'));
            expect(fake.draft?.content).toBe('v2');
            // One read, after the save. A save whose outcome is unknown would have been looked up first.
            expect(fake.webResourcesGet.mock.calls.length - reads).toBe(1);
        });
    });

    describe('registerEnvironment', () => {
        it('stores environment URL for use in readFile', async () => {
            const daemon = makeDaemon();
            daemon.webResourcesGet.mockResolvedValue({
                resource: { content: 'content', modifiedOn: '2026-01-01' },
            });
            const fsp = new WebResourceFileSystemProvider(daemon as any);

            fsp.registerEnvironment('env-xyz', 'https://xyz.crm.dynamics.com');

            await fsp.readFile(makeUri('/env-xyz~/wr-1/file.js') as any);

            expect(daemon.webResourcesGet).toHaveBeenCalledWith('wr-1', false, 'https://xyz.crm.dynamics.com', undefined);
        });

        it('keeps two panels apart: a document of one is saved to its own URL and profile after the other registers (#1826, #1727)', async () => {
            const daemon = makeDaemon();
            daemon.webResourcesUpdate.mockResolvedValue({ success: true });
            daemon.webResourcesGetModifiedOn.mockResolvedValue({ modifiedOn: '2026-01-02', rowVersion: '7' });
            mockShowInformationMessage.mockResolvedValue(undefined);
            const fsp = new WebResourceFileSystemProvider(daemon as any);
            // Panel for X under profile A, then a second panel for Y under profile B;
            // the same solution-deployed resource id exists in both.
            fsp.registerEnvironment('env-x', 'https://x.crm.dynamics.com', 'A');
            fsp.registerEnvironment('env-y', 'https://y.crm.dynamics.com', 'B');

            daemon.webResourcesGet.mockResolvedValue({ resource: { content: 'server', modifiedOn: '2026-01-02' } });
            await fsp.readFile(makeUri('/env-x~A/wr-1/file.js') as any);
            await fsp.readFile(makeUri('/env-y~B/wr-1/file.js') as any);
            await fsp.writeFile(makeUri('/env-x~A/wr-1/file.js') as any, new TextEncoder().encode('for x'));
            await fsp.writeFile(makeUri('/env-y~B/wr-1/file.js') as any, new TextEncoder().encode('for y'));

            expect(daemon.webResourcesUpdate.mock.calls).toEqual([
                ['wr-1', 'for x', 'https://x.crm.dynamics.com', 'A', undefined, '7'],
                ['wr-1', 'for y', 'https://y.crm.dynamics.com', 'B', undefined, '7'],
            ]);
        });

        it('sends the panel profile on every read, conflict check, save and publish (#1727)', async () => {
            const daemon = new FakeWebResourceService();
            const fsp = new WebResourceFileSystemProvider(daemon as any);
            const uri = makeUri('/env-1~Dev/wr-1/file.js');
            fsp.registerEnvironment('env-1', ENV_URL, 'Dev');
            await fsp.readFile(uri as any);
            await fsp.readFile(makeUri(uri.path, 'mode=published') as any);
            await fsp.readFile(makeUri(uri.path, 'mode=server-current') as any);

            daemon.webResourcesUpdate.mockRejectedValueOnce(new Error('connection lost'));
            await expect(fsp.writeFile(uri as any, enc('mine'))).rejects.toThrow(/confirm/i);
            mockShowInformationMessage.mockResolvedValueOnce('Publish');
            await fsp.writeFile(uri as any, enc('mine'));
            await flush();

            const doc = new FakeDocument(uri, 'mine');
            editorState.textDocuments = [doc];
            doc.type('local edit');
            daemon.externalWrite('new draft');
            mockShowWarningMessage.mockResolvedValueOnce('Discard My Work');
            await expect(fsp.writeFile(uri as any, enc(doc.text))).rejects.toThrow(/discarded/);
            expect(doc.text).toBe('new draft');
            daemon.externalWrite('later draft');
            await revert(fsp, doc);
            expect(doc.text).toBe('later draft');
            await fsp.writeFile(uri as any, enc(doc.text));

            const draft = ['wr-1', false, ENV_URL, 'Dev'];
            expect(daemon.webResourcesGet.mock.calls).toEqual([
                draft, ['wr-1', true, ENV_URL, 'Dev'], draft, // read and compare
                draft, draft, // reconcile the failed request, then verify the retry
                draft, draft, // discard and revert
            ]);
            const check = ['wr-1', ENV_URL, 'Dev'];
            expect(daemon.webResourcesGetModifiedOn.mock.calls).toEqual([check, check, check]);
            const update = ['wr-1', 'mine', ENV_URL, 'Dev', undefined, 'V1'];
            expect(daemon.webResourcesUpdate.mock.calls).toEqual([update, update]);
            expect(daemon.webResourcesPublish.mock.calls).toEqual([[['wr-1'], ENV_URL, 'Dev', ENV_URL]]);
        });

        it('sends the panel profile when the save goes through the conflict resolution (#1727)', async () => {
            const daemon = makeDaemon();
            daemon.webResourcesGet.mockResolvedValue({
                resource: { content: 'server', modifiedOn: '2026-01-01' },
            });
            daemon.webResourcesGetModifiedOn.mockResolvedValue({ modifiedOn: '2026-01-05', rowVersion: '7' });
            daemon.webResourcesUpdate.mockResolvedValue({ success: true });
            mockShowWarningMessage.mockResolvedValueOnce('Compare First').mockResolvedValueOnce('Save My Version');
            mockExecuteCommand.mockResolvedValue(undefined);
            mockShowInformationMessage.mockResolvedValue(undefined);
            const fsp = new WebResourceFileSystemProvider(daemon as any);
            fsp.registerEnvironment('env-1', 'https://org.crm.dynamics.com', 'Dev');

            await fsp.readFile(makeUri('/env-1~Dev/wr-1/file.js') as any);
            await fsp.writeFile(makeUri('/env-1~Dev/wr-1/file.js') as any, new TextEncoder().encode('mine'));

            expect(daemon.webResourcesUpdate.mock.calls).toEqual([
                ['wr-1', 'mine', 'https://org.crm.dynamics.com', 'Dev', undefined, '7'],
            ]);
            expect(daemon.webResourcesGetModifiedOn.mock.calls).toEqual([
                ['wr-1', 'https://org.crm.dynamics.com', 'Dev'],
            ]);
        });

        it('opens a resource with the panel profile on both fetches (#1727)', async () => {
            const daemon = makeDaemon();
            daemon.webResourcesGet.mockResolvedValue({
                resource: { content: 'same', modifiedOn: '2026-01-01' },
            });
            mockOpenTextDocument.mockResolvedValue({ uri: makeUri('/env-1/wr-1/script.js') });
            mockShowTextDocument.mockResolvedValue(undefined);
            mockSetTextDocumentLanguage.mockResolvedValue(undefined);
            const fsp = new WebResourceFileSystemProvider(daemon as any);

            await fsp.openWebResource('env-1', 'https://org.crm.dynamics.com', 'wr-1', 'script.js', 3, 'Dev');
            await fsp.readFile(makeUri('/env-1~Dev/wr-1/script.js', 'mode=published') as any);

            expect(daemon.webResourcesGet.mock.calls).toEqual([
                ['wr-1', true, 'https://org.crm.dynamics.com', 'Dev'],
                ['wr-1', false, 'https://org.crm.dynamics.com', 'Dev'],
                ['wr-1', true, 'https://org.crm.dynamics.com', 'Dev'],
            ]);
        });

        for (const order of [['A', 'B'], ['B', 'A']]) {
            it(`two panels on one environment under profiles ${order.join(' then ')}: each document reads, saves and publishes under its own panel's profile (#1727)`, async () => {
                const daemon = new FakeWebResourceService();
                mockShowInformationMessage.mockImplementation(async (message: string) => (message.startsWith('Saved') ? 'Publish' : undefined));
                const fsp = new WebResourceFileSystemProvider(daemon as any);
                for (const profile of order) fsp.registerEnvironment('env-1', 'https://org.crm.dynamics.com', profile);

                for (const profile of ['A', 'B']) {
                    await fsp.readFile(makeUri(`/env-1~${profile}/wr-1/file.js`) as any);
                    await fsp.readFile(makeUri(`/env-1~${profile}/wr-1/file.js`, 'mode=published') as any);
                    await fsp.writeFile(makeUri(`/env-1~${profile}/wr-1/file.js`) as any, new TextEncoder().encode(`by ${profile}`));
                }
                mockShowInformationMessage.mockReset();

                const profiles = (calls: unknown[][]) => calls.map(call => call[call.length - 1]);
                expect(profiles(daemon.webResourcesGet.mock.calls)).toEqual(['A', 'A', 'A', 'B', 'B', 'B']);
                expect(daemon.webResourcesUpdate.mock.calls).toEqual([
                    ['wr-1', 'by A', 'https://org.crm.dynamics.com', 'A', undefined, 'V1'],
                    ['wr-1', 'by B', 'https://org.crm.dynamics.com', 'B', undefined, 'V2'],
                ]);
                expect(profiles(daemon.webResourcesGetModifiedOn.mock.calls)).toEqual(['A', 'B']);
                expect(daemon.webResourcesPublish.mock.calls.map(call => call[2])).toEqual(['A', 'B']);
            });

            it(`opening one resource from two panels on one environment (${order.join(' then ')}) gives two documents, each saved under its own profile (#1727)`, async () => {
                const daemon = makeDaemon();
                daemon.webResourcesGet.mockResolvedValue({ resource: { content: 'same', modifiedOn: '2026-01-01' } });
                daemon.webResourcesGetModifiedOn.mockResolvedValue({ modifiedOn: '2026-01-01', rowVersion: '7' });
                daemon.webResourcesUpdate.mockResolvedValue({ success: true });
                mockOpenTextDocument.mockImplementation(async (uri: unknown) => ({ uri }));
                mockShowTextDocument.mockResolvedValue(undefined);
                mockSetTextDocumentLanguage.mockResolvedValue(undefined);
                mockShowInformationMessage.mockResolvedValue(undefined);
                const fsp = new WebResourceFileSystemProvider(daemon as any);

                for (const profile of order) {
                    await fsp.openWebResource('env-1', 'https://org.crm.dynamics.com', 'wr-1', 'script.js', 3, profile);
                }
                const opened = mockOpenTextDocument.mock.calls.map(call => call[0]);
                expect(opened.map((uri: any) => uri.path)).toEqual(order.map(profile => `/env-1~${profile}/wr-1/script.js`));
                for (const uri of opened) {
                    await fsp.readFile(uri);
                    await fsp.writeFile(uri, new TextEncoder().encode(`edit ${uri.path}`));
                }
                expect(daemon.webResourcesUpdate.mock.calls.map(call => [call[1], call[3]])).toEqual(
                    order.map(profile => [`edit /env-1~${profile}/wr-1/script.js`, profile]),
                );
            });
        }

        it('refuses a document address from before the profile was part of it, instead of guessing a profile (#1727)', async () => {
            const daemon = makeDaemon();
            daemon.webResourcesGet.mockResolvedValue({ resource: { content: 'x', modifiedOn: '2026-01-01' } });
            const fsp = new WebResourceFileSystemProvider(daemon as any);
            fsp.registerEnvironment('env-1', 'https://org.crm.dynamics.com', 'A');

            await expect(fsp.readFile(makeUri('/env-1/wr-1/file.js') as any))
                .rejects.toThrow(/Unavailable: .*not connected/);
            await expect(fsp.writeFile(makeUri('/env-1/wr-1/file.js') as any, new TextEncoder().encode('mine')))
                .rejects.toThrow(/Unavailable: .*not connected/);
            expect(daemon.webResourcesGet).not.toHaveBeenCalled();
            expect(daemon.webResourcesUpdate).not.toHaveBeenCalled();
        });

    });

    // ── dispose ─────────────────────────────────────────────────────────

    describe('dispose', () => {
        it('does not throw', () => {
            const daemon = makeDaemon();
            const fsp = new WebResourceFileSystemProvider(daemon as any);
            expect(() => fsp.dispose()).not.toThrow();
        });
    });
});
