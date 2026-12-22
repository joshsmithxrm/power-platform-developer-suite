import { EventEmitter } from 'events';
import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';

import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

// Loaded statically so the slow first (cold) load happens during collection, not within a test's timeout.
// Vitest hoists the vi.mock calls below above this import, so the entry point still gets the mocks.
import * as extensionEntry from '../../extension.js';

// Mock vscode module
vi.mock('vscode', () => {
    const disposable = { dispose: vi.fn() };
    const _subscriptions: any[] = [];
    return {
        ExtensionMode: { Development: 1, Production: 2 },
        commands: {
            registerCommand: vi.fn(() => disposable),
            executeCommand: vi.fn(),
        },
        window: {
            createTreeView: vi.fn(() => ({
                ...disposable,
                onDidChangeVisibility: vi.fn(),
                onDidExpandElement: vi.fn(() => disposable),
                onDidCollapseElement: vi.fn(() => disposable),
            })),
            createOutputChannel: vi.fn(() => ({
                appendLine: vi.fn(),
                trace: vi.fn(),
                debug: vi.fn(),
                info: vi.fn(),
                warn: vi.fn(),
                error: vi.fn(),
                append: vi.fn(),
                clear: vi.fn(),
                show: vi.fn(),
                hide: vi.fn(),
                dispose: vi.fn(),
                replace: vi.fn(),
            })),
            createStatusBarItem: vi.fn(() => ({
                show: vi.fn(),
                hide: vi.fn(),
                dispose: vi.fn(),
                text: '',
                tooltip: '',
                command: '',
            })),
            createWebviewPanel: vi.fn(() => ({
                webview: {
                    html: '',
                    asWebviewUri: vi.fn((uri: any) => uri),
                    onDidReceiveMessage: vi.fn(),
                    postMessage: vi.fn(),
                    cspSource: 'https://test.csp',
                },
                onDidDispose: vi.fn(),
                dispose: vi.fn(),
            })),
            showInformationMessage: vi.fn(),
            showErrorMessage: vi.fn(),
            showWarningMessage: vi.fn(),
            showQuickPick: vi.fn(),
            showInputBox: vi.fn(),
            showSaveDialog: vi.fn(),
            showTextDocument: vi.fn(),
            showNotebookDocument: vi.fn(),
            withProgress: vi.fn((_options: unknown, task: () => unknown) => task()),
            activeNotebookEditor: undefined,
            onDidChangeActiveNotebookEditor: vi.fn(() => disposable),
        },
        workspace: {
            registerTextDocumentContentProvider: vi.fn(() => disposable),
            registerFileSystemProvider: vi.fn(() => disposable),
            registerNotebookSerializer: vi.fn(() => disposable),
            openNotebookDocument: vi.fn(() => Promise.resolve({ notebookType: 'ppdsnb', metadata: {} })),
            openTextDocument: vi.fn(() => Promise.resolve({})),
            onDidOpenNotebookDocument: vi.fn(() => disposable),
            onDidChangeNotebookDocument: vi.fn(() => disposable),
            onDidCloseNotebookDocument: vi.fn(() => disposable),
            onDidCloseTextDocument: vi.fn(() => disposable),
            onDidChangeTextDocument: vi.fn(() => disposable),
            getConfiguration: vi.fn(() => ({
                get: vi.fn((key: string, defaultVal: any) => defaultVal),
            })),
            notebookDocuments: [],
            applyEdit: vi.fn(() => Promise.resolve(true)),
            fs: {
                writeFile: vi.fn(() => Promise.resolve()),
            },
        },
        languages: {
            registerCompletionItemProvider: vi.fn(() => disposable),
            setTextDocumentLanguage: vi.fn(),
        },
        notebooks: {
            createNotebookController: vi.fn(() => ({
                supportedLanguages: [],
                supportsExecutionOrder: false,
                executeHandler: null,
                interruptHandler: null,
                createNotebookCellExecution: vi.fn(() => ({
                    executionOrder: 0,
                    start: vi.fn(),
                    end: vi.fn(),
                    replaceOutput: vi.fn(),
                })),
                dispose: vi.fn(),
            })),
        },
        StatusBarAlignment: { Left: 1, Right: 2 },
        ViewColumn: { One: 1, Beside: 2 },
        TreeItem: class { constructor(_label: string, _collapsibleState?: number) {} },
        TreeItemCollapsibleState: { None: 0, Collapsed: 1, Expanded: 2 },
        ThemeIcon: class { constructor(_id: string) {} },
        EventEmitter: class {
            event = vi.fn();
            fire = vi.fn();
            dispose = vi.fn();
        },
        NotebookCellKind: { Code: 2, Markup: 1 },
        NotebookCellData: class {
            kind: number;
            value: string;
            languageId: string;
            constructor(kind: number, value: string, languageId: string) {
                this.kind = kind;
                this.value = value;
                this.languageId = languageId;
            }
        },
        NotebookData: class {
            cells: any[];
            metadata: any;
            constructor(cells: any[]) {
                this.cells = cells;
                this.metadata = {};
            }
        },
        NotebookCellOutput: class {
            items: any[];
            constructor(items: any[]) { this.items = items; }
        },
        NotebookCellOutputItem: {
            text: (value: string, mime?: string) => ({ data: value, mime: mime ?? 'text/plain' }),
            error: (err: Error) => ({ data: err.message, mime: 'application/vnd.code.notebook.error' }),
        },
        NotebookEdit: {
            updateNotebookMetadata: vi.fn((metadata: any) => metadata),
        },
        WorkspaceEdit: class {
            set = vi.fn();
            replace = vi.fn();
        },
        Range: class {
            constructor(public start: any, public end: any) {}
        },
        Uri: {
            file: (path: string) => ({ fsPath: path, scheme: 'file' }),
            joinPath: (...args: any[]) => ({ fsPath: args.map((a: any) => a.fsPath ?? a).join('/') }),
            parse: (str: string) => ({ fsPath: str, scheme: 'https' }),
        },
        env: {
            openExternal: vi.fn(),
            clipboard: { writeText: vi.fn() },
        },
        ProgressLocation: { Notification: 15 },
        CompletionItem: class {
            label: string;
            kind: number;
            insertText?: string;
            detail?: string;
            documentation?: string;
            sortText?: string;
            constructor(label: string, kind: number) {
                this.label = label;
                this.kind = kind;
            }
        },
        CompletionItemKind: { Class: 7, Field: 5, Keyword: 14 },
        QuickPickItemKind: { Separator: -1 },
    };
});

// Mock child_process and vscode-jsonrpc for DaemonClient
vi.mock('child_process', () => ({
    spawn: vi.fn(() => ({
        stdout: { on: vi.fn() },
        stdin: {},
        stderr: { on: vi.fn() },
        on: vi.fn(),
        removeListener: vi.fn(),
        kill: vi.fn(),
    })),
}));
vi.mock('vscode-jsonrpc/node', async () => ({
    // Real values: the notebook controller cancels with one and reads daemon errors of the other.
    CancellationTokenSource: (await vi.importActual<typeof import('vscode-jsonrpc/node')>('vscode-jsonrpc/node')).CancellationTokenSource,
    ResponseError: (await vi.importActual<typeof import('vscode-jsonrpc/node')>('vscode-jsonrpc/node')).ResponseError,
    createMessageConnection: vi.fn(() => ({
        listen: vi.fn(),
        sendRequest: vi.fn(),
        onNotification: vi.fn(),
        dispose: vi.fn(),
    })),
    StreamMessageReader: vi.fn(),
    StreamMessageWriter: vi.fn(),
    RequestType: class { constructor(public method: string, public paramStructures?: unknown) {} },
    ParameterStructures: { byPosition: 1, byName: 2, auto: 0 },
}));

describe('Extension Smoke Tests', () => {
    beforeEach(() => {
        vi.clearAllMocks();
        vi.resetModules();
    });

    it('exports activate and deactivate functions', () => {
        expect(typeof extensionEntry.activate).toBe('function');
        expect(typeof extensionEntry.deactivate).toBe('function');
    });

    it('activate registers expected commands', async () => {
        const vscode = await import('vscode');
        const ext = await import('../../extension.js');

        const context = {
            subscriptions: [],
            extensionUri: { fsPath: '/test', scheme: 'file' },
            extensionPath: '/test',
            extensionMode: 1, // ExtensionMode.Development
            globalState: { get: vi.fn(), update: vi.fn() },
            workspaceState: { get: vi.fn(), update: vi.fn() },
        } as any;

        ext.activate(context);

        // Check that registerCommand was called for key commands
        const registerCommand = vscode.commands.registerCommand as any;
        const registeredCommands = registerCommand.mock.calls.map((c: any[]) => c[0]);

        expect(registeredCommands).toContain('ppds.dataExplorer');
        expect(registeredCommands).toContain('ppds.selectProfile');
        expect(registeredCommands).toContain('ppds.refreshProfiles');
        expect(registeredCommands).toContain('ppds.newNotebook');
        expect(registeredCommands).toContain('ppds.openSolutions');
    });

    it('activate registers notebook serializer', async () => {
        const vscode = await import('vscode');
        const ext = await import('../../extension.js');

        const context = {
            subscriptions: [],
            extensionUri: { fsPath: '/test', scheme: 'file' },
            extensionPath: '/test',
            extensionMode: 1, // ExtensionMode.Development
            globalState: { get: vi.fn(), update: vi.fn() },
            workspaceState: { get: vi.fn(), update: vi.fn() },
        } as any;

        ext.activate(context);

        expect(vscode.workspace.registerNotebookSerializer).toHaveBeenCalledWith(
            'ppdsnb',
            expect.any(Object),
            expect.objectContaining({ transientOutputs: true })
        );
    });

    it('activate registers completion providers', async () => {
        const vscode = await import('vscode');
        const ext = await import('../../extension.js');

        const context = {
            subscriptions: [],
            extensionUri: { fsPath: '/test', scheme: 'file' },
            extensionPath: '/test',
            extensionMode: 1, // ExtensionMode.Development
            globalState: { get: vi.fn(), update: vi.fn() },
            workspaceState: { get: vi.fn(), update: vi.fn() },
        } as any;

        ext.activate(context);

        // Should register for both SQL and FetchXML
        const calls = (vscode.languages.registerCompletionItemProvider as any).mock.calls;
        const languages = calls.map((c: any[]) => c[0]?.language);
        expect(languages).toContain('sql');
        expect(languages).toContain('fetchxml');
    });

    describe('activation start-up failure notifications (#2099)', () => {
        let extensionDir: string;

        beforeEach(() => {
            extensionDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ppds-activate-'));
        });

        afterEach(() => {
            vi.useRealTimers();
            fs.rmSync(extensionDir, { recursive: true, force: true });
        });

        function addBundledBinary(): void {
            fs.mkdirSync(path.join(extensionDir, 'bin'));
            const binary = path.join(extensionDir, 'bin', `ppds${process.platform === 'win32' ? '.exe' : ''}`);
            fs.writeFileSync(binary, '');
            fs.chmodSync(binary, 0o755);
        }

        /** Activates the extension under fake timers, and gives access to the outcome and the notifications. */
        async function activateExtension() {
            const vscode = await import('vscode');
            const { DaemonClient } = await import('../../daemonClient.js');
            const ext = await import('../../extension.js');
            const start = vi.spyOn(DaemonClient.prototype, 'start');
            const context = {
                subscriptions: [] as { dispose(): unknown }[],
                extensionUri: { fsPath: extensionDir, scheme: 'file' },
                extensionPath: extensionDir,
                extensionMode: 2, // ExtensionMode.Production
                globalState: { get: vi.fn(), update: vi.fn() },
                workspaceState: { get: vi.fn(), update: vi.fn() },
            } as any;
            vi.useFakeTimers();
            ext.activate(context);
            const flush = async (): Promise<void> => { await vi.advanceTimersByTimeAsync(0); };
            return {
                flush,
                /** Waits for the start-up that activation waits for, then runs the callbacks that are due. */
                outcome: async (): Promise<void> => {
                    await Promise.allSettled([start.mock.results[0].value]);
                    await flush();
                },
                /** Every error notification shown so far, unfiltered. */
                errors: (): string[] => (vscode.window.showErrorMessage as any).mock.calls.map((call: any[]) => String(call[0])),
                runCommand: (name: string, ...args: unknown[]): Promise<void> =>
                    (vscode.commands.registerCommand as any).mock.calls.find((call: any[]) => call[0] === name)[1](...args),
                dispose: (): void => {
                    // Best effort: some mocked disposables are incomplete, but the daemon client and the rejection handler dispose.
                    for (const subscription of context.subscriptions) {
                        try { subscription.dispose(); } catch { /* mocked disposable */ }
                    }
                },
            };
        }

        async function activateAndCollectErrors(): Promise<string[]> {
            const extension = await activateExtension();
            await extension.outcome();
            extension.dispose();
            return extension.errors();
        }

        interface FakeDaemon {
            proc: EventEmitter;
            answerHello: (result: unknown) => void;
            failHello: (err: Error) => void;
        }

        /** Runs `body` with a separate fake daemon for each spawn, none of which does anything by itself. */
        async function withFakeDaemons(body: (daemons: FakeDaemon[]) => Promise<void>): Promise<void> {
            addBundledBinary();
            const childProcess = await import('child_process');
            const jsonrpc = await import('vscode-jsonrpc/node');
            const originalSpawn = (childProcess.spawn as any).getMockImplementation();
            const originalConnection = (jsonrpc.createMessageConnection as any).getMockImplementation();
            const daemons: FakeDaemon[] = [];
            let hello: Promise<unknown>;
            (childProcess.spawn as any).mockImplementation(() => {
                const proc = Object.assign(new EventEmitter(), {
                    stdout: { on: vi.fn() }, stdin: {}, stderr: { on: vi.fn() }, kill: vi.fn(),
                });
                hello = new Promise((answerHello, failHello) => { daemons.push({ proc, answerHello, failHello }); });
                return proc;
            });
            (jsonrpc.createMessageConnection as any).mockImplementation(() => {
                const answer = hello;
                return {
                    listen: vi.fn(),
                    sendRequest: vi.fn((method: string) => (method === 'daemon/hello'
                        ? answer
                        : Promise.resolve({ profiles: [], activeProfile: null, activeProfileIndex: null }))),
                    onNotification: vi.fn(),
                    dispose: vi.fn(),
                };
            });
            try {
                await body(daemons);
            } finally {
                (childProcess.spawn as any).mockImplementation(originalSpawn);
                (jsonrpc.createMessageConnection as any).mockImplementation(originalConnection);
            }
        }

        it('shows a refused start-up (no bundled binary) in exactly one notification', async () => {
            const errors = await activateAndCollectErrors();

            expect(errors).toHaveLength(1);
            expect(errors[0]).toContain('The bundled PPDS daemon was not found');
        });

        it('shows any other start-up failure in one "PPDS daemon failed to start" notification', async () => {
            addBundledBinary();
            const jsonrpc = await import('vscode-jsonrpc/node');
            (jsonrpc.createMessageConnection as any).mockImplementation(() => ({
                listen: vi.fn(),
                sendRequest: vi.fn(() => Promise.reject(new Error('boom'))),
                onNotification: vi.fn(),
                dispose: vi.fn(),
            }));

            let errors: string[];
            try {
                errors = await activateAndCollectErrors();
            } finally {
                (jsonrpc.createMessageConnection as any).mockImplementation(() => ({
                    listen: vi.fn(), sendRequest: vi.fn(), onNotification: vi.fn(), dispose: vi.fn(),
                }));
            }

            expect(errors).toEqual(['PPDS daemon failed to start: boom']);
        });

        it.each([
            {
                order: 'a process error, then the rejected handshake',
                first: (daemon: FakeDaemon) => { daemon.proc.emit('error', new Error('spawn EACCES')); },
                second: (daemon: FakeDaemon) => { daemon.failHello(new Error('boom')); },
                shown: 'spawn EACCES',
            },
            {
                order: 'the rejected handshake, then a process error',
                first: (daemon: FakeDaemon) => { daemon.failHello(new Error('boom')); },
                second: (daemon: FakeDaemon) => { daemon.proc.emit('error', new Error('spawn EACCES')); },
                shown: 'boom',
            },
            {
                order: 'an early exit, then the rejected handshake',
                first: (daemon: FakeDaemon) => { daemon.proc.emit('exit', 1); },
                second: (daemon: FakeDaemon) => { daemon.failHello(new Error('boom')); },
                shown: 'Daemon exited during startup with code 1',
            },
            {
                order: 'the start-up timeout, then the exit',
                first: () => { vi.advanceTimersByTime(30_000); },
                second: (daemon: FakeDaemon) => { daemon.proc.emit('exit', null); },
                shown: 'Daemon startup timed out after 30s',
            },
        ])('shows only the first failure of a start-up ($order)', async ({ first, second, shown }) => {
            await withFakeDaemons(async (daemons) => {
                const extension = await activateExtension();

                first(daemons[0]);
                await extension.outcome();
                second(daemons[0]);
                await extension.flush();
                extension.dispose();

                expect(extension.errors()).toEqual([`PPDS daemon failed to start: ${shown}`]);
            });
        });

        it('shows nothing for a start-up replaced by a restart that succeeds', async () => {
            await withFakeDaemons(async (daemons) => {
                const extension = await activateExtension();

                const restart = extension.runCommand('ppds.restartDaemon');
                expect(daemons).toHaveLength(2);
                daemons[0].proc.emit('error', new Error('early error of the replaced daemon'));
                daemons[1].answerHello({ protocolVersion: 2, capabilities: [], daemonVersion: '9.9.9-test' });
                await restart;
                await extension.outcome();
                daemons[0].proc.emit('error', new Error('late error of the replaced daemon'));
                daemons[0].proc.emit('exit', null);
                daemons[0].failHello(new Error('boom'));
                await extension.flush();
                extension.dispose();

                expect(extension.errors()).toEqual([]);
                expect(daemons).toHaveLength(2);
            });
        });

        const HELLO_OK = { protocolVersion: 2, capabilities: [], daemonVersion: '9.9.9-test' };
        const restartFailures = [
            {
                failure: 'a failed handshake',
                fail: (daemon: FakeDaemon) => { daemon.failHello(new Error('boom')); },
                shown: 'PPDS: boom',
            },
            {
                failure: 'a process error',
                fail: (daemon: FakeDaemon) => { daemon.proc.emit('error', new Error('spawn EACCES')); },
                shown: 'PPDS: spawn EACCES',
            },
            {
                failure: 'an early exit',
                fail: (daemon: FakeDaemon) => { daemon.proc.emit('exit', 1); },
                shown: 'PPDS: Daemon exited during startup with code 1',
            },
            {
                failure: 'a refusal',
                fail: (daemon: FakeDaemon) => { daemon.answerHello({ ...HELLO_OK, protocolVersion: 0 }); },
                shown: expect.stringMatching(/^The PPDS daemon .*Update the daemon/),
            },
        ];

        it.each(restartFailures)('shows a failed restart once while activation waits for it too ($failure)', async ({ fail, shown }) => {
            await withFakeDaemons(async (daemons) => {
                const extension = await activateExtension();

                const restart = extension.runCommand('ppds.restartDaemon');
                fail(daemons[1]);
                await restart;
                await extension.outcome();
                extension.dispose();

                expect(extension.errors()).toEqual([shown]);
            });
        });

        it.each(restartFailures)('shows a failed restart of an accepted daemon once ($failure)', async ({ fail, shown }) => {
            await withFakeDaemons(async (daemons) => {
                const extension = await activateExtension();
                daemons[0].answerHello(HELLO_OK);
                await extension.outcome();

                const restart = extension.runCommand('ppds.restartDaemon');
                fail(daemons[1]);
                await restart;
                await extension.flush();
                extension.dispose();

                expect(extension.errors()).toEqual([shown]);
            });
        });

        it('shows one failure for two restarts that end with the same start-up', async () => {
            await withFakeDaemons(async (daemons) => {
                const extension = await activateExtension();

                const restarts = [extension.runCommand('ppds.restartDaemon'), extension.runCommand('ppds.restartDaemon')];
                daemons[2].failHello(new Error('boom'));
                await Promise.all(restarts);
                await extension.outcome();
                extension.dispose();

                expect(extension.errors()).toEqual(['PPDS: boom']);
            });
        });

        it('still shows each later failure, of a restart or of another command', async () => {
            await withFakeDaemons(async (daemons) => {
                const extension = await activateExtension();
                const boom = new Error('boom');
                const firstRestart = extension.runCommand('ppds.restartDaemon');
                daemons[1].failHello(boom);
                await firstRestart;
                await extension.outcome();

                // Another command shows its failure even when it is the very error the restart already showed.
                await extension.runCommand('ppds.openSolutionsForEnv', { get envUrl(): string { throw boom; } });
                const secondRestart = extension.runCommand('ppds.restartDaemon');
                daemons[2].failHello(new Error('boom again'));
                await secondRestart;
                await extension.flush();
                extension.dispose();

                expect(extension.errors()).toEqual(['PPDS: boom', 'PPDS: boom', 'PPDS: boom again']);
            });
        });

        it('shows a process error after the daemon was accepted once', async () => {
            await withFakeDaemons(async (daemons) => {
                const extension = await activateExtension();
                daemons[0].answerHello(HELLO_OK);
                await extension.outcome();

                daemons[0].proc.emit('error', new Error('write EPIPE'));
                daemons[0].proc.emit('exit', 1);
                await extension.flush();
                extension.dispose();

                expect(extension.errors()).toEqual(['PPDS daemon error: write EPIPE']);
            });
        });

        it.each([{ restarting: false }, { restarting: true }])('shows nothing when the extension closes during a start-up (restarting $restarting)', async ({ restarting }) => {
            await withFakeDaemons(async (daemons) => {
                const extension = await activateExtension();
                const restart = restarting ? extension.runCommand('ppds.restartDaemon') : undefined;

                extension.dispose();
                await restart;
                await extension.outcome();
                for (const daemon of daemons) daemon.proc.emit('exit', null);
                await extension.flush();

                expect(daemons).toHaveLength(restarting ? 2 : 1);
                expect(extension.errors()).toEqual([]);
            });
        });
    });

    it('passes the PPDS log to the notebook controller and logs waiting confirmed requests on deactivate (#2026)', async () => {
        const created: { args: unknown[]; logWaitingConfirmedRequests: ReturnType<typeof vi.fn> }[] = [];
        vi.doMock('../../notebooks/DataverseNotebookController.js', () => ({
            DataverseNotebookController: class {
                logWaitingConfirmedRequests = vi.fn();
                constructor(...args: unknown[]) { created.push({ args, logWaitingConfirmedRequests: this.logWaitingConfirmedRequests }); }
                dispose = vi.fn();
                selectEnvironment = vi.fn();
                getNotebookQueryContext = vi.fn();
            },
        }));
        try {
            const vscode = await import('vscode');
            const ext = await import('../../extension.js');
            const context = {
                subscriptions: [],
                extensionUri: { fsPath: '/test', scheme: 'file' },
                extensionPath: '/test',
                extensionMode: 1,
                globalState: { get: vi.fn(), update: vi.fn() },
                workspaceState: { get: vi.fn(), update: vi.fn() },
            } as any;
            ext.activate(context);
            expect(created).toHaveLength(1);
            const createOutputChannel = vscode.window.createOutputChannel as any;
            const index = createOutputChannel.mock.calls.findIndex((call: any[]) => call[0] === 'PPDS');
            const logChannel = createOutputChannel.mock.results[index].value;
            expect(created[0].args[1]).toBe(logChannel);
            expect(created[0].logWaitingConfirmedRequests).not.toHaveBeenCalled();
            void ext.deactivate();
            expect(created[0].logWaitingConfirmedRequests).toHaveBeenCalledTimes(1);
        } finally {
            vi.doUnmock('../../notebooks/DataverseNotebookController.js');
        }
    });

    describe('PPDS log during shutdown (#2026)', () => {
        const ENV = 'https://a.crm.dynamics.com';

        afterEach(() => {
            vi.doUnmock('../../utils/dmlSafety.js');
        });

        /** Loads the real extension with a PPDS log that, like VS Code's, throws on a write after it is closed. */
        async function load() {
            vi.doMock('../../utils/dmlSafety.js', async () => ({
                ...await vi.importActual<typeof import('../../utils/dmlSafety.js')>('../../utils/dmlSafety.js'),
                confirmDmlExecution: vi.fn(async () => ({ kind: 'confirmed' })),
            }));
            const vscode = await import('vscode') as any;
            const { DaemonClient } = await import('../../daemonClient.js');
            const ext = await import('../../extension.js');
            const written: string[] = [];
            let closed = false;
            const channel = {
                appendLine: vi.fn(), append: vi.fn(), replace: vi.fn(), clear: vi.fn(), show: vi.fn(), hide: vi.fn(),
                trace: vi.fn(), debug: vi.fn(), info: vi.fn(), error: vi.fn(),
                warn: vi.fn((line: string) => {
                    if (closed) throw new Error('Channel has been closed');
                    written.push(String(line));
                }),
                dispose: vi.fn(() => { closed = true; }),
            };
            vscode.window.createOutputChannel.mockImplementationOnce(() => channel);
            const context = {
                subscriptions: [] as any[],
                extensionUri: { fsPath: '/test', scheme: 'file' },
                extensionPath: '/test',
                extensionMode: 1,
                globalState: { get: vi.fn(), update: vi.fn() },
                workspaceState: { get: vi.fn(), update: vi.fn() },
            } as any;
            return {
                vscode, ext, context, channel, DaemonClient,
                lines: (): string[] => written.filter(line => line.startsWith('PPDS notebook ')),
                notifications: (): string[] => vscode.window.showWarningMessage.mock.calls
                    .map((call: any[]) => String(call[0])).filter((text: string) => text.startsWith('PPDS notebook ')),
                /** As VS Code does: every registered subscription, in order, in one synchronous turn. */
                disposeSubscriptions: (): void => {
                    for (const subscription of context.subscriptions) {
                        try {
                            subscription.dispose();
                        } catch {
                            // VS Code disposes the remaining subscriptions when one throws.
                        }
                    }
                },
            };
        }

        /** Activates the extension and runs a notebook cell until its confirmed request waits for the daemon. */
        async function activateWithWaitingStatement(replaceOutput: () => Promise<void> = async () => undefined) {
            const loaded = await load();
            const { vscode, ext, context, DaemonClient } = loaded;
            const { ResponseError } = await import('vscode-jsonrpc/node');
            ext.activate(context);
            expect(vscode.window.createOutputChannel.mock.calls[0][0]).toBe('PPDS');

            let held: { resolve: (value: unknown) => void; reject: (error: unknown) => void } | undefined;
            const client = context.subscriptions.find((subscription: any) => subscription instanceof DaemonClient);
            const disposeClient = client.dispose.bind(client);
            Object.assign(client, {
                authWho: vi.fn(async () => ({ index: 1, name: 'dev', profileIdentity: 'identity-dev', environment: null })),
                envList: vi.fn(async () => ({ environments: [{ apiUrl: ENV, friendlyName: 'Dev', type: 'Development', id: '1', environmentId: '1' }] })),
                envConfigGet: vi.fn(async () => ({ resolvedType: 'Development' })),
                querySql: vi.fn((params: any) => params.dmlSafety?.isConfirmed === true
                    ? new Promise((resolve, reject) => { held = { resolve, reject }; })
                    : Promise.reject(new ResponseError(-32000, 'confirm', { code: 'Query.DmlConfirmationRequired', dmlConfirmationRequired: true }))),
                dispose: () => {
                    // Closing the connection rejects whatever is pending; an answer already received stands.
                    held?.reject(new Error('Pending response rejected since connection got disposed'));
                    disposeClient();
                },
            });

            const native = vscode.notebooks.createNotebookController.mock.results.at(-1).value;
            native.createNotebookCellExecution = vi.fn(() => ({
                executionOrder: 0, start: vi.fn(), end: vi.fn(), replaceOutput: vi.fn(replaceOutput),
                token: { onCancellationRequested: vi.fn(() => ({ dispose: vi.fn() })) },
            }));
            const notebook: any = {
                uri: { path: '/closing.ppdsnb', toString: () => 'file:///closing.ppdsnb' },
                notebookType: 'ppdsnb', isClosed: false, metadata: { environmentUrl: ENV, environmentName: 'Dev' },
            };
            const cell = {
                notebook, kind: 2,
                document: {
                    uri: { scheme: 'vscode-notebook-cell', toString: () => 'vscode-notebook-cell:/closing/0' },
                    languageId: 'sql', getText: () => 'UPDATE account SET name = name WHERE statecode = 0',
                },
            };
            notebook.getCells = () => [cell];
            const running = native.executeHandler([cell], notebook, native) as Promise<void>;
            await vi.waitFor(() => expect(held).toBeDefined());
            return {
                ...loaded, running,
                answer: (affected: number): void => held!.resolve({
                    success: true, entityName: 'account', columns: [], records: [{ affected_rows: affected, failed_rows: 0 }],
                    count: 1, totalCount: 1, moreRecords: false, pagingCookie: null, pageNumber: 1, isAggregate: false,
                    executedFetchXml: null, executionTimeMs: 1, queryMode: null,
                }),
                closeNotebook: (): void => {
                    notebook.isClosed = true;
                    for (const [listener] of vscode.workspace.onDidCloseNotebookDocument.mock.calls) listener(notebook);
                },
            };
        }

        it.each([
            ['an answer already queued', true, 'The confirmed statement completed: 5 row(s) affected.'],
            ['the closed daemon connection', false, 'Cancelled after the confirmed statement was submitted: records may already have been changed.'],
        ])('keeps the PPDS log open through subscription disposal until %s is logged, then closes it once', async (_label, queued, expected) => {
            const host = await activateWithWaitingStatement();
            if (queued) host.answer(5);
            const closing = host.ext.deactivate();
            expect(host.lines()).toHaveLength(1);
            expect(host.lines()[0]).toContain(`a confirmed statement sent to Dev (${ENV}) was still waiting for the daemon`);
            host.disposeSubscriptions();
            expect(host.channel.dispose).not.toHaveBeenCalled();
            await closing;
            expect(host.lines()).toHaveLength(2);
            expect(host.lines()[1]).toContain(expected);
            expect(host.lines()[1]).toContain('the extension shut down');
            expect(host.channel.dispose).toHaveBeenCalledTimes(1);
            await host.running;
            expect(host.notifications()).toHaveLength(0);

            await host.ext.deactivate();
            host.disposeSubscriptions();
            expect(host.lines()).toHaveLength(2);
            expect(host.channel.dispose).toHaveBeenCalledTimes(1);
        });

        it.each([
            ['just before', true],
            ['just after', false],
        ])('logs the answer without a notification when the notebook closes %s deactivation', async (_label, closeFirst) => {
            const host = await activateWithWaitingStatement();
            if (closeFirst) host.closeNotebook();
            host.answer(7);
            const closing = host.ext.deactivate();
            if (!closeFirst) host.closeNotebook();
            host.disposeSubscriptions();
            await closing;
            await host.running;
            expect(host.lines()).toHaveLength(2);
            expect(host.lines()[1]).toContain('The confirmed statement completed: 7 row(s) affected.');
            expect(host.notifications()).toHaveLength(0);
            expect(host.channel.dispose).toHaveBeenCalledTimes(1);
        });

        it.each(['fails', 'succeeds'])('logs a known answer and closes the PPDS log once without waiting for a cell write that later %s', async outcome => {
            const writes: { resolve: () => void; reject: (error: Error) => void }[] = [];
            let holding = false;
            const host = await activateWithWaitingStatement(() => holding
                ? new Promise<void>((resolve, reject) => { writes.push({ resolve, reject }); })
                : Promise.resolve());
            holding = true;
            host.answer(5);
            await vi.waitFor(() => expect(writes).toHaveLength(1));
            const closing = host.ext.deactivate();
            expect(host.lines()).toHaveLength(1);
            expect(host.lines()[0]).toContain('The confirmed statement completed: 5 row(s) affected.');
            expect(host.lines()[0]).not.toContain('still waiting');
            host.disposeSubscriptions();
            await closing;
            expect(host.channel.dispose).toHaveBeenCalledTimes(1);

            const warnings = host.channel.warn.mock.calls.length;
            if (outcome === 'fails') writes[0].reject(new Error('The notebook editor is gone'));
            else writes[0].resolve();
            await host.running;
            expect(host.channel.warn).toHaveBeenCalledTimes(warnings);
            expect(host.notifications()).toHaveLength(0);
            expect(host.channel.dispose).toHaveBeenCalledTimes(1);
        });

        it('closes the PPDS log once, after the subscriptions, when no confirmed request waits', async () => {
            const host = await load();
            host.ext.activate(host.context);
            const closing = host.ext.deactivate();
            host.disposeSubscriptions();
            expect(host.channel.dispose).not.toHaveBeenCalled();
            await closing;
            expect(host.lines()).toHaveLength(0);
            expect(host.channel.dispose).toHaveBeenCalledTimes(1);
        });

        it('closes the PPDS log once when activation failed before the notebook controller existed', async () => {
            const host = await load();
            host.vscode.notebooks.createNotebookController.mockImplementationOnce(() => { throw new Error('activation failed'); });
            expect(() => host.ext.activate(host.context)).toThrow('activation failed');
            host.disposeSubscriptions();
            await host.ext.deactivate();
            expect(host.lines()).toHaveLength(0);
            expect(host.channel.dispose).toHaveBeenCalledTimes(1);
        });
    });

    it('every "for environment" command opens its panel for the profile of the node that was clicked (#1727)', async () => {
        const vscode = await import('vscode');
        const ext = await import('../../extension.js');
        const panels = {
            query: (await import('../../panels/QueryPanel.js')).QueryPanel,
            solutions: (await import('../../panels/SolutionsPanel.js')).SolutionsPanel,
            importJobs: (await import('../../panels/ImportJobsPanel.js')).ImportJobsPanel,
            pluginTraces: (await import('../../panels/PluginTracesPanel.js')).PluginTracesPanel,
            connectionReferences: (await import('../../panels/ConnectionReferencesPanel.js')).ConnectionReferencesPanel,
            environmentVariables: (await import('../../panels/EnvironmentVariablesPanel.js')).EnvironmentVariablesPanel,
            webResources: (await import('../../panels/WebResourcesPanel.js')).WebResourcesPanel,
            plugins: (await import('../../panels/PluginsPanel.js')).PluginsPanel,
            metadataBrowser: (await import('../../panels/MetadataBrowserPanel.js')).MetadataBrowserPanel,
        };
        const shows = Object.fromEntries(Object.entries(panels).map(([key, panel]) => [key, vi.spyOn(panel, 'show').mockReturnValue({} as never)]));
        const context = {
            subscriptions: [],
            extensionUri: { fsPath: '/test', scheme: 'file' },
            extensionPath: '/test',
            extensionMode: 1,
            globalState: { get: vi.fn(), update: vi.fn() },
            workspaceState: { get: vi.fn(), update: vi.fn() },
        } as any;
        ext.activate(context);
        const handlers = new Map<string, (...args: unknown[]) => unknown>(
            (vscode.commands.registerCommand as any).mock.calls.map((call: any[]) => [call[0], call[1]]));
        const node = { envUrl: 'https://b.crm.dynamics.com', envDisplayName: 'B Env', profileName: 'Profile B' };
        const cases: [string, keyof typeof panels, (args: unknown[]) => unknown][] = [
            ['ppds.openDataExplorerForEnv', 'query', args => (args[5] as { profileName?: string } | undefined)?.profileName],
            ['ppds.openSolutionsForEnv', 'solutions', args => args[4]],
            ['ppds.openImportJobsForEnv', 'importJobs', args => args[4]],
            ['ppds.openPluginTracesForEnv', 'pluginTraces', args => args[4]],
            ['ppds.openConnectionReferencesForEnv', 'connectionReferences', args => args[4]],
            ['ppds.openEnvironmentVariablesForEnv', 'environmentVariables', args => args[5]],
            ['ppds.openWebResourcesForEnv', 'webResources', args => args[6]],
            ['ppds.openPluginsForEnv', 'plugins', args => args[4]],
            ['ppds.openMetadataBrowserForEnv', 'metadataBrowser', args => args[4]],
        ];
        for (const [command, key, profileOf] of cases) {
            await handlers.get(command)!(node);
            const args = shows[key].mock.calls.at(-1)!;
            expect(args, command).toContain('https://b.crm.dynamics.com');
            expect(profileOf(args), command).toBe('Profile B');
        }

        // Test Connection reads with the node's profile too.
        const { DaemonClient } = await import('../../daemonClient.js');
        const query = vi.spyOn(DaemonClient.prototype, 'queryFetch').mockResolvedValue({ records: [{ name: 'org' }], executionTimeMs: 1 } as never);
        await handlers.get('ppds.testConnection')!(node);
        expect(query.mock.calls.at(-1)![0]).toMatchObject({ environmentUrl: 'https://b.crm.dynamics.com', profileName: 'Profile B' });
    });

    it('DaemonClient class can be imported', async () => {
        const { DaemonClient } = await import('../../daemonClient.js');
        expect(DaemonClient).toBeDefined();
        expect(typeof DaemonClient).toBe('function');
    });

    it('types module exports expected interfaces', async () => {
        // This just verifies the module loads without error
        const types = await import('../../types.js');
        expect(types).toBeDefined();
    });
});
