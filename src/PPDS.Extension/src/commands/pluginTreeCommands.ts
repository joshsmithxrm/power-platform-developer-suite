import * as vscode from 'vscode';

import { PluginsPanel, type PluginTreeAction, type PluginTreeNodeContext } from '../panels/PluginsPanel.js';

/** Context-menu commands on a node of the Plugin Registration tree, and the action each runs. */
export const PLUGIN_TREE_COMMANDS: Readonly<Record<string, PluginTreeAction>> = {
    'ppds.pluginTreeRegisterStep': 'registerStep',
    'ppds.pluginTreeRegisterImage': 'registerImage',
    'ppds.pluginTreeUpdate': 'update',
    'ppds.pluginTreeEnableStep': 'enableStep',
    'ppds.pluginTreeDisableStep': 'disableStep',
    'ppds.pluginTreeUnregister': 'unregister',
    'ppds.pluginTreeDownload': 'download',
};

/**
 * Registers the plugin tree's `webview/context` commands. Each runs in the Plugin Registration
 * panel that was right-clicked, against that panel's profile and environment. Register and
 * Update open a form there; every write asks for a confirmation that names the environment first.
 */
export function registerPluginTreeCommands(context: vscode.ExtensionContext): void {
    for (const [command, action] of Object.entries(PLUGIN_TREE_COMMANDS)) {
        context.subscriptions.push(
            vscode.commands.registerCommand(command, (node?: PluginTreeNodeContext) => PluginsPanel.runTreeCommand(action, node)),
        );
    }
}
