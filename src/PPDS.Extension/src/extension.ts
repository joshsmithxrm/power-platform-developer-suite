import * as vscode from 'vscode';

import { DaemonClient } from './daemonClient.js';
import { claimStartFailureReport, daemonStartFailureMessage } from './daemonProtocol.js';
import type { ProfileInfo } from './types.js';
import { type EnvironmentTreeItem, ProfileTreeDataProvider, ProfileTreeItem, getProfileId } from './views/profileTreeView.js';
import { ToolsTreeDataProvider } from './views/toolsTreeView.js';
import { registerProfileCommands } from './commands/profileCommands.js';
import { registerEnvironmentConfigCommand } from './commands/environmentConfigCommand.js';
import { registerDefaultEnvironmentCommands } from './commands/defaultEnvironmentCommands.js';
import { registerBrowserCommands } from './commands/browserCommands.js';
import { registerEnvironmentDetailsCommand } from './commands/environmentDetailsCommand.js';
import { ExplainDocumentProvider } from './providers/explainDocumentProvider.js';
import { WebResourceFileSystemProvider } from './providers/WebResourceFileSystemProvider.js';
import { WEB_RESOURCE_SCHEME } from './providers/webResourceUri.js';
import { DataverseNotebookSerializer } from './notebooks/DataverseNotebookSerializer.js';
import { DataverseNotebookController } from './notebooks/DataverseNotebookController.js';
import {
    createNewNotebook, toggleCellLanguage, openCellInDataExplorer,
    exportCellResults, openQueryInNotebook,
} from './commands/notebookCommands.js';
import { DataverseCompletionProvider } from './providers/completionProvider.js';
import { QueryPanel } from './panels/QueryPanel.js';
import { SolutionsPanel } from './panels/SolutionsPanel.js';
import { ImportJobsPanel } from './panels/ImportJobsPanel.js';
import { PluginTracesPanel } from './panels/PluginTracesPanel.js';
import { MetadataBrowserPanel } from './panels/MetadataBrowserPanel.js';
import { ConnectionReferencesPanel } from './panels/ConnectionReferencesPanel.js';
import { EnvironmentVariablesPanel } from './panels/EnvironmentVariablesPanel.js';
import { WebResourcesPanel } from './panels/WebResourcesPanel.js';
import { PluginsPanel } from './panels/PluginsPanel.js';
import { migrateLegacyState } from './migration/legacyState.js';
import { registerDebugCommands } from './commands/debugCommands.js';
import { PpdsStatusBar } from './ppdsStatusBar.js';
import { showErrorWithReport } from './utils/errorNotify.js';
import { logCommand, newClientCorrelationId } from './utils/structuredLog.js';

let daemonClient: DaemonClient | undefined;
let logChannel: vscode.LogOutputChannel | undefined;
let notebookControllerInstance: DataverseNotebookController | undefined;
/** Closes the PPDS log of the current activation; see createLogCloser. */
let closeLog: (() => Promise<void>) | undefined;

/**
 * An environment node of the Profiles tree, as the "for environment" commands receive it. Its
 * `profileName` is the profile it is listed under; panels opened from it use that profile (#1727).
 */
type EnvironmentNode = Pick<EnvironmentTreeItem, 'envUrl' | 'envDisplayName' | 'profileName'>;

/**
 * Wraps a command handler with structured start/end/error logging.
 * All unhandled exceptions from command callbacks are logged to the PPDS
 * output channel so they appear in user-submitted log files, not just the
 * dev console.
 *
 * Emits three kinds of lines via {@link logCommand} so `ppds logs dump` can
 * reconstruct the command lifecycle:
 *   - `command.start` when the handler is invoked.
 *   - `command.end`   when it returns normally.
 *   - `command.error` when it throws.
 *
 * @param commandName Stable identifier written into every log line. When
 *     omitted, the handler name (if any) or the literal `anonymous` is used.
 * @param shouldNotify Decides whether a failure is also shown to the user. It
 *     is always logged. When omitted, every failure is shown.
 */
function cmd(
    // eslint-disable-next-line @typescript-eslint/no-explicit-any -- generic command wrapper accepts arbitrary args
    handler: (...args: any[]) => any,
    commandName?: string,
    shouldNotify: (err: unknown) => boolean = () => true,
    // eslint-disable-next-line @typescript-eslint/no-explicit-any -- generic command wrapper accepts arbitrary args
): (...args: any[]) => Promise<void> {
    const resolvedName = commandName ?? handler.name ?? 'anonymous';
    // eslint-disable-next-line @typescript-eslint/no-explicit-any -- generic command wrapper accepts arbitrary args
    return async (...args: any[]) => {
        const correlationId = newClientCorrelationId();
        const start = Date.now();
        logCommand(logChannel, {
            event: 'command.start',
            command: resolvedName,
            correlationId,
        });
        try {
            // eslint-disable-next-line @typescript-eslint/no-unsafe-argument -- forwarding opaque command args
            await handler(...args);
            logCommand(logChannel, {
                event: 'command.end',
                command: resolvedName,
                correlationId,
                durationMs: Date.now() - start,
                outcome: 'success',
            });
        } catch (err) {
            const msg = err instanceof Error ? err.message : String(err);
            const stack = err instanceof Error ? err.stack : undefined;
            logCommand(logChannel, {
                event: 'command.error',
                command: resolvedName,
                correlationId,
                durationMs: Date.now() - start,
                outcome: 'failure',
                errorMessage: msg,
            });
            if (stack) logChannel?.debug(stack);
            if (shouldNotify(err)) void showErrorWithReport(`PPDS: ${msg}`);
        }
    };
}

/**
 * Registers commands for opening panel-based views (Data Explorer, Solutions, etc.).
 * Add new panel commands here when adding panels.
 */
function registerPanelCommands(
    context: vscode.ExtensionContext,
    client: DaemonClient,
    fsp: WebResourceFileSystemProvider,
): void {
    context.subscriptions.push(
        vscode.commands.registerCommand('ppds.dataExplorer', () => {
            QueryPanel.show(context.extensionUri, client);
        }),
        vscode.commands.registerCommand('ppds.openSolutions', () => {
            SolutionsPanel.show(context.extensionUri, client);
        }),
        vscode.commands.registerCommand('ppds.openImportJobs', () => {
            ImportJobsPanel.show(context.extensionUri, client);
        }),
        vscode.commands.registerCommand('ppds.openPluginTraces', () => {
            PluginTracesPanel.show(context.extensionUri, client);
        }),
        vscode.commands.registerCommand('ppds.openMetadataBrowser', () => {
            MetadataBrowserPanel.show(context.extensionUri, client);
        }),
        vscode.commands.registerCommand('ppds.openConnectionReferences', () => {
            ConnectionReferencesPanel.show(context.extensionUri, client);
        }),
        vscode.commands.registerCommand('ppds.openEnvironmentVariables', () => {
            EnvironmentVariablesPanel.show(context.extensionUri, client, context);
        }),
        vscode.commands.registerCommand('ppds.openWebResources', () => {
            WebResourcesPanel.show(context.extensionUri, client, context, undefined, undefined, fsp);
        }),
        vscode.commands.registerCommand('ppds.openPlugins', () => {
            PluginsPanel.show(context.extensionUri, client);
        }),
        vscode.commands.registerCommand('ppds.pluginTreeEnableStep', () => {
            // Context menu command — the active PluginsPanel handles this via data-vscode-context nodeId
            vscode.window.showInformationMessage('Use the plugin tree to enable a step (right-click a step node).');
        }),
        vscode.commands.registerCommand('ppds.pluginTreeDisableStep', () => {
            vscode.window.showInformationMessage('Use the plugin tree to disable a step (right-click a step node).');
        }),
        vscode.commands.registerCommand('ppds.pluginTreeUnregister', () => {
            vscode.window.showInformationMessage('Use the plugin tree to unregister (right-click a node).');
        }),
        vscode.commands.registerCommand('ppds.pluginTreeDownload', () => {
            vscode.window.showInformationMessage('Use the plugin tree to download a binary (right-click an assembly or package).');
        }),
        vscode.commands.registerCommand('ppds.openQueryInNotebook', (sql?: string) => {
            void openQueryInNotebook(sql ?? '');
        }),
        vscode.commands.registerCommand('ppds.openNotebooks', () => {
            void createNewNotebook();
        }),
        vscode.commands.registerCommand('ppds.showLogs', () => {
            logChannel?.show();
        }),
    );
}

export function activate(context: vscode.ExtensionContext): void {
    // eslint-disable-next-line no-console -- startup diagnostic before LogOutputChannel exists
    console.log('Power Platform Developer Suite is now active');

    // ── Gate debug commands — only visible when running in dev mode (F5) ──
    const isDevelopment = context.extensionMode === vscode.ExtensionMode.Development;
    void vscode.commands.executeCommand('setContext', 'ppds.isDevelopment', isDevelopment);

    // ── Legacy State Migration ────────────────────────────────────────
    migrateLegacyState(context);

    // Read extension settings
    const config = vscode.workspace.getConfiguration('ppds');

    // Create structured log channel
    logChannel = vscode.window.createOutputChannel('PPDS', { log: true });
    // VS Code disposes the subscriptions right after it calls deactivate, without awaiting it. The log is
    // therefore not registered itself: what is registered closes it after the last waiting answer is written.
    notebookControllerInstance = undefined;
    const closeThisLog = createLogCloser(logChannel);
    closeLog = closeThisLog;
    context.subscriptions.push({ dispose: () => { void closeThisLog(); } });

    // Global unhandled rejection logging — catches async errors that escape
    // individual command handlers so they appear in the PPDS log for diagnostics
    const rejectionHandler = (reason: unknown): void => {
        const msg = reason instanceof Error ? reason.message : String(reason);
        const stack = reason instanceof Error ? reason.stack : undefined;
        logChannel?.error(`Unhandled rejection: ${msg}`);
        if (stack) logChannel?.debug(stack);
    };
    process.on('unhandledRejection', rejectionHandler);
    context.subscriptions.push({ dispose: () => process.removeListener('unhandledRejection', rejectionHandler) });

    void vscode.commands.executeCommand('setContext', 'ppds.daemonState', 'starting');
    void vscode.commands.executeCommand('setContext', 'ppds.profileCount', 0);

    // Create the daemon client
    daemonClient = new DaemonClient(context.extensionPath, logChannel);
    const client = daemonClient; // Local const for type narrowing in closures
    context.subscriptions.push(client);

    // ── Unified PPDS Status Bar ──────────────────────────────────────
    const statusBar = new PpdsStatusBar(client);
    context.subscriptions.push(statusBar);

    // ── Virtual Document Provider (EXPLAIN output) ────────────────────
    const explainProvider = new ExplainDocumentProvider();
    context.subscriptions.push(
        vscode.workspace.registerTextDocumentContentProvider(ExplainDocumentProvider.scheme, explainProvider),
        explainProvider,
    );

    // ── Web Resource FileSystemProvider ─────────────────────────────
    const webResourceFsp = new WebResourceFileSystemProvider(client);
    context.subscriptions.push(
        vscode.workspace.registerFileSystemProvider(WEB_RESOURCE_SCHEME, webResourceFsp, { isCaseSensitive: true }),
        webResourceFsp,
    );

    // ── Restart Daemon Command ───────────────────────────────────────
    // Activation may be waiting for the same start-up, and the client shows a refusal itself, so the command
    // shows a failed start-up only when nobody has shown it yet.
    context.subscriptions.push(
        vscode.commands.registerCommand('ppds.restartDaemon', cmd(async () => {
            await client.restart();
            vscode.window.showInformationMessage('PPDS daemon restarted.');
        }, 'ppds.restartDaemon', claimStartFailureReport))
    );

    // Auto-start daemon if configured (default: true)
    if (config.get<boolean>('autoStartDaemon', true)) {
        void client.start().catch(err => {
            // A refused start-up (no usable binary, or another protocol version) was already shown by the client.
            // A failed restart that replaced this start-up was already shown by the restart command.
            const message = daemonStartFailureMessage(err);
            if (message && claimStartFailureReport(err)) void showErrorWithReport(message);
        });
    }

    // ── Shared State Tracker (mutable, updated by tree provider) ────────
    const extensionState = { daemonState: 'starting', profileCount: 0 };

    // ── Profile Tree View ────────────────────────────────────────────────
    const profileTreeProvider = new ProfileTreeDataProvider(client, logChannel, context.globalState, extensionState);
    const profileTreeView = vscode.window.createTreeView('ppds.profiles', {
        treeDataProvider: profileTreeProvider,
        showCollapseAll: false,
    });
    context.subscriptions.push(profileTreeView, profileTreeProvider);

    // ── Profile expansion persistence ────────────────────────────────────
    context.subscriptions.push(
        profileTreeView.onDidExpandElement(e => {
            if (e.element instanceof ProfileTreeItem && e.element.id) {
                const ids = new Set(context.globalState.get<string[]>('ppds.profiles.expandedIds') ?? []);
                ids.add(e.element.id);
                void context.globalState.update('ppds.profiles.expandedIds', [...ids]);
            }
        }),
        profileTreeView.onDidCollapseElement(e => {
            if (e.element instanceof ProfileTreeItem && e.element.id) {
                const ids = new Set(context.globalState.get<string[]>('ppds.profiles.expandedIds') ?? []);
                ids.delete(e.element.id);
                void context.globalState.update('ppds.profiles.expandedIds', [...ids]);
            }
        }),
    );

    // ── Profile Move Commands ────────────────────────────────────────────
    context.subscriptions.push(
        vscode.commands.registerCommand('ppds.moveProfileUp', cmd(async (item: { profile: ProfileInfo }) => {
            if (!item?.profile) return;
            const profileId = getProfileId(item.profile);
            await profileTreeProvider.moveProfile(profileId, 'up');
        })),
        vscode.commands.registerCommand('ppds.moveProfileDown', cmd(async (item: { profile: ProfileInfo }) => {
            if (!item?.profile) return;
            const profileId = getProfileId(item.profile);
            await profileTreeProvider.moveProfile(profileId, 'down');
        })),
    );

    // ── Tools Tree View ──────────────────────────────────────────────────
    const toolsTreeProvider = new ToolsTreeDataProvider();
    const toolsTreeView = vscode.window.createTreeView('ppds.tools', {
        treeDataProvider: toolsTreeProvider,
        showCollapseAll: false,
    });
    context.subscriptions.push(toolsTreeView, toolsTreeProvider);

    // Sync tools tree disabled state with profile availability
    const refreshToolsState = (): void => {
        void client.authList().then(result => {
            toolsTreeProvider.setHasActiveProfile(
                result.activeProfile !== null || result.activeProfileIndex !== null);
        }).catch((err: unknown) => {
            logChannel?.warn(`Failed to refresh tools state: ${err instanceof Error ? err.message : String(err)}`);
            toolsTreeProvider.setHasActiveProfile(false);
        });
    };

    // Refresh tools state when daemon becomes ready (fixes startup race where
    // the initial call fires before the daemon is connected)
    context.subscriptions.push(
        client.onDidChangeState(state => {
            if (state === 'ready') {
                refreshToolsState();
                profileTreeProvider.refresh();
            }
        }),
    );

    // ── Profile Commands ────────────────────────────────────────────────
    registerProfileCommands(context, client, () => { profileTreeProvider.refresh(); refreshToolsState(); statusBar.refresh(); });

    // ── Default Environment Commands (confirmed, never a tree click) ────
    registerDefaultEnvironmentCommands(context, client, () => { profileTreeProvider.refresh(); refreshToolsState(); });

    // ── Environment Commands (tree context menu) ────────────────────────
    context.subscriptions.push(
        // Open Data Explorer targeting this environment
        vscode.commands.registerCommand('ppds.openDataExplorerForEnv', cmd((item: EnvironmentNode) => {
            if (!item?.envUrl) return;
            QueryPanel.show(context.extensionUri, client, undefined, item.envUrl, item.envDisplayName, item.profileName ? { profileName: item.profileName } : undefined);
        })),

        // Open Solutions targeting this environment
        vscode.commands.registerCommand('ppds.openSolutionsForEnv', cmd((item: EnvironmentNode) => {
            if (!item?.envUrl) return;
            SolutionsPanel.show(context.extensionUri, client, item.envUrl, item.envDisplayName, item.profileName);
        })),

        // Open Import Jobs targeting this environment
        vscode.commands.registerCommand('ppds.openImportJobsForEnv', cmd((item: EnvironmentNode) => {
            if (!item?.envUrl) return;
            ImportJobsPanel.show(context.extensionUri, client, item.envUrl, item.envDisplayName, item.profileName);
        })),

        // Open Plugin Traces targeting this environment
        vscode.commands.registerCommand('ppds.openPluginTracesForEnv', cmd((item: EnvironmentNode) => {
            if (!item?.envUrl) return;
            PluginTracesPanel.show(context.extensionUri, client, item.envUrl, item.envDisplayName, item.profileName);
        })),

        // Open Connection References targeting this environment
        vscode.commands.registerCommand('ppds.openConnectionReferencesForEnv', cmd((item: EnvironmentNode) => {
            if (!item?.envUrl) return;
            ConnectionReferencesPanel.show(context.extensionUri, client, item.envUrl, item.envDisplayName, item.profileName);
        })),

        // Open Environment Variables targeting this environment
        vscode.commands.registerCommand('ppds.openEnvironmentVariablesForEnv', cmd((item: EnvironmentNode) => {
            if (!item?.envUrl) return;
            EnvironmentVariablesPanel.show(context.extensionUri, client, context, item.envUrl, item.envDisplayName, item.profileName);
        })),

        // Open Web Resources targeting this environment
        vscode.commands.registerCommand('ppds.openWebResourcesForEnv', cmd((item: EnvironmentNode) => {
            if (!item?.envUrl) return;
            WebResourcesPanel.show(context.extensionUri, client, context, item.envUrl, item.envDisplayName, webResourceFsp, item.profileName);
        })),

        // Open Plugins targeting this environment
        vscode.commands.registerCommand('ppds.openPluginsForEnv', cmd((item: EnvironmentNode) => {
            if (!item?.envUrl) return;
            PluginsPanel.show(context.extensionUri, client, item.envUrl, item.envDisplayName, item.profileName);
        })),

        // Open Metadata Browser targeting this environment
        vscode.commands.registerCommand('ppds.openMetadataBrowserForEnv', cmd((item: EnvironmentNode) => {
            if (!item?.envUrl) return;
            MetadataBrowserPanel.show(context.extensionUri, client, item.envUrl, item.envDisplayName, item.profileName);
        })),

        // Copy environment URL to clipboard
        vscode.commands.registerCommand('ppds.copyEnvironmentUrl', async (item: { envUrl: string }) => {
            if (!item?.envUrl) return;
            await vscode.env.clipboard.writeText(item.envUrl);
            vscode.window.showInformationMessage('Environment URL copied to clipboard');
        }),

        // Test connection to environment (uses a lightweight query against the target env)
        vscode.commands.registerCommand('ppds.testConnection', async (item: EnvironmentNode) => {
            if (!item?.envUrl) return;
            await vscode.window.withProgress(
                { location: vscode.ProgressLocation.Notification, title: `Testing connection to ${item.envDisplayName}\u2026` },
                async () => {
                    try {
                        const result = await client.querySql({
                            sql: 'SELECT TOP 1 name FROM organization',
                            top: 1,
                            environmentUrl: item.envUrl,
                            profileName: item.profileName,
                        });
                        const orgName = String(result.records[0]?.['name'] ?? 'unknown');
                        vscode.window.showInformationMessage(
                            `Connection successful \u2014 ${orgName} (${result.executionTimeMs}ms)`,
                        );
                    } catch (err) {
                        const msg = err instanceof Error ? err.message : String(err);
                        void showErrorWithReport(`Connection failed: ${msg}`);
                    }
                },
            );
        }),

        // Remove configured environment from environments.json
        vscode.commands.registerCommand('ppds.removeEnvironment', async (item: { envUrl: string; envDisplayName: string; source: string }) => {
            if (!item?.envUrl) return;
            const confirm = await vscode.window.showWarningMessage(
                `Remove "${item.envDisplayName}" from saved environments?`,
                { modal: true },
                'Remove',
            );
            if (confirm !== 'Remove') return;
            try {
                await client.envConfigRemove(item.envUrl);
                profileTreeProvider.refresh();
            } catch (err) {
                const msg = err instanceof Error ? err.message : String(err);
                void showErrorWithReport(`Failed to remove environment: ${msg}`);
            }
        }),
    );

    // ── Notebook Serializer ───────────────────────────────────────────
    context.subscriptions.push(
        vscode.workspace.registerNotebookSerializer('ppdsnb', new DataverseNotebookSerializer(), {
            transientOutputs: true  // Don't persist cell outputs — re-execute to get results
        })
    );

    // ── Notebook Controller ───────────────────────────────────────────
    const notebookController = new DataverseNotebookController(client, logChannel);
    notebookControllerInstance = notebookController;
    context.subscriptions.push(notebookController);

    // ── Environment Config Command ────────────────────────────────────
    registerEnvironmentConfigCommand(context, client, () => profileTreeProvider.refresh());

    // ── Browser Commands ──────────────────────────────────────────────
    registerBrowserCommands(context, client);

    // ── Environment Details Command ─────────────────────────────────
    registerEnvironmentDetailsCommand(context, client);

    // ── Debug / Diagnostic Commands ──────────────────────────────────
    registerDebugCommands(context, client, profileTreeProvider, extensionState, {
        queryPanels: () => QueryPanel.instanceCount,
        solutionsPanels: () => SolutionsPanel.instanceCount,
        importJobsPanels: () => ImportJobsPanel.instanceCount,
        pluginTracesPanels: () => PluginTracesPanel.instanceCount,
        metadataBrowserPanels: () => MetadataBrowserPanel.instanceCount,
        connectionReferencesPanels: () => ConnectionReferencesPanel.instanceCount,
        environmentVariablesPanels: () => EnvironmentVariablesPanel.instanceCount,
        webResourcesPanels: () => WebResourcesPanel.instanceCount,
        pluginsPanels: () => PluginsPanel.instanceCount,
    });

    // Register environment selection command for notebooks
    context.subscriptions.push(
        vscode.commands.registerCommand('ppds.selectNotebookEnvironment', () => notebookController.selectEnvironment())
    );

    // ── Notebook Commands ─────────────────────────────────────────────
    context.subscriptions.push(
        vscode.commands.registerCommand('ppds.newNotebook', createNewNotebook),
        vscode.commands.registerCommand('ppds.toggleNotebookCellLanguage', () => toggleCellLanguage(client, notebookController)),
        vscode.commands.registerCommand('ppds.openCellInDataExplorer', () => {
            return openCellInDataExplorer(notebookController, (sql, target) => {
                QueryPanel.show(context.extensionUri, client, sql, target.environmentUrl, target.environmentName, target);
            });
        }),
        vscode.commands.registerCommand('ppds.exportCellResultsCsv', () => exportCellResults(notebookController, 'csv')),
        vscode.commands.registerCommand('ppds.exportCellResultsJson', () => exportCellResults(notebookController, 'json')),
    );

    // ── IntelliSense Completion Provider ──────────────────────────────
    const completionProvider = new DataverseCompletionProvider(client, async document => {
        if (document.uri.scheme !== 'vscode-notebook-cell') return undefined;
        const notebook = vscode.workspace.notebookDocuments.find(candidate =>
            candidate.notebookType === 'ppdsnb' && candidate.getCells().some(cell => cell.document.uri.toString() === document.uri.toString()));
        if (!notebook) throw new Error('Notebook is no longer open.');
        return notebookController.getNotebookQueryContext(notebook);
    });
    context.subscriptions.push(
        vscode.languages.registerCompletionItemProvider({ language: 'sql' }, completionProvider, ' ', ',', '.'),
        vscode.languages.registerCompletionItemProvider({ language: 'fetchxml' }, completionProvider, ' ', '<', '"'),
    );

    // ── Panel Commands ───────────────────────────────────────────────
    registerPanelCommands(context, client, webResourceFsp);
}

/**
 * Returns a function that starts shutdown and closes `channel` exactly once, however often and from
 * wherever it is called (deactivate, or the registered subscription when activation failed).
 *
 * The confirmed notebook statements still waiting are logged synchronously. The channel closes only
 * after each of them has settled and its answer is logged, and never before the subscriptions that VS Code
 * disposes in the same turn. No timeout is needed: one of those subscriptions is the daemon client, and
 * closing its connection rejects every request still pending.
 */
function createLogCloser(channel: vscode.LogOutputChannel): () => Promise<void> {
    let closing: Promise<void> | undefined;
    const close = async (): Promise<void> => {
        try {
            await notebookControllerInstance?.logWaitingConfirmedRequests();
        } finally {
            channel.dispose();
        }
    };
    return () => {
        closing ??= close();
        return closing;
    };
}

export function deactivate(): Promise<void> | undefined {
    // Other cleanup is handled by disposables. VS Code awaits this result after it has disposed them, so
    // an answer that has already reached the extension is logged before the process ends.
    return closeLog?.();
}
