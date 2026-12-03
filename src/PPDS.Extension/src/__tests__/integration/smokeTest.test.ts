import { describe, it, expect, vi, beforeEach } from 'vitest';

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
vi.mock('vscode-jsonrpc/node', () => ({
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

    it('exports activate and deactivate functions', async () => {
        const ext = await import('../../extension.js');
        expect(typeof ext.activate).toBe('function');
        expect(typeof ext.deactivate).toBe('function');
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
        const query = vi.spyOn(DaemonClient.prototype, 'querySql').mockResolvedValue({ records: [{ name: 'org' }], executionTimeMs: 1 } as never);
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
