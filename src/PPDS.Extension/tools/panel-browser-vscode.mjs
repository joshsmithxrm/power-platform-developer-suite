import { writeFile } from 'node:fs/promises';
import path from 'node:path';

/** Where the stand-in says the extension's files live. Like VS Code, not the address of the page itself. */
export const FILES_ORIGIN = 'https://files.test';

const slashes = p => p.replace(/\\/g, '/');
const nothing = () => ({ dispose() {} });

class EventEmitter {
    #listeners = new Set();
    event = listener => {
        this.#listeners.add(listener);
        return { dispose: () => this.#listeners.delete(listener) };
    };
    fire(value) {
        for (const listener of [...this.#listeners]) listener(value);
    }
    dispose() {
        this.#listeners.clear();
    }
}

class CancellationTokenSource {
    #cancelled = new EventEmitter();
    token = { isCancellationRequested: false, onCancellationRequested: this.#cancelled.event };
    cancel() {
        this.token.isCancellationRequested = true;
        this.#cancelled.fire();
    }
    dispose() {
        this.#cancelled.dispose();
    }
}

class ThemeIcon {
    constructor(id) {
        this.id = id;
    }
}

const fileUri = p => ({ fsPath: p, path: slashes(p), scheme: 'file', toString: () => `file:///${slashes(p)}` });

/**
 * The part of the VS Code API that the panels and the daemon client use, without VS Code.
 *
 * Nothing is shown. Each message, question and picker is added to `dialogs`, and gets its answer from
 * `answer(dialog)`; the default answer is `undefined`, the same as a person closing it. Calls outside this part
 * of the API throw, so a check cannot pass on something that did not happen.
 *
 * @param {string} root The extension folder, which webview files are served from.
 */
export function createVsCode(root) {
    const state = { dialogs: [], panels: [], opened: [], clipboard: '', answer: () => undefined };

    const ask = async dialog => {
        dialog.answer = await state.answer(dialog);
        state.dialogs.push(dialog);
        return dialog.answer;
    };
    const message = kind => (text, ...rest) => {
        const options = rest[0] && typeof rest[0] === 'object' && 'modal' in rest[0] ? rest.shift() : undefined;
        return ask({ kind, message: text, detail: options?.detail, modal: options?.modal === true, items: rest });
    };
    const picker = kind => async options => {
        const answer = await ask({ kind, message: options?.title, suggested: options?.defaultUri?.fsPath });
        return answer === undefined ? undefined : fileUri(answer);
    };
    const unavailable = name => () => {
        throw new Error(`vscode.${name} is not available in the windowless panel check`);
    };

    function createWebviewPanel(viewType, title) {
        const received = new EventEmitter();
        const disposed = new EventEmitter();
        const panel = {
            viewType,
            title,
            webview: {
                html: '',
                cspSource: FILES_ORIGIN,
                asWebviewUri: uri => ({ toString: () => `${FILES_ORIGIN}/${slashes(path.relative(root, uri.fsPath))}` }),
                onDidReceiveMessage: received.event,
                postMessage: async sent => {
                    await panel.deliver?.(sent);
                    return true;
                },
            },
            onDidDispose: disposed.event,
            onDidChangeViewState: nothing,
            reveal() {},
            dispose: () => disposed.fire(),
            /** Hands the panel code a message from the page. */
            receive: sent => received.fire(sent),
            /** Set by the browser: hands the page a message from the panel code. */
            deliver: undefined,
        };
        state.panels.push(panel);
        return panel;
    }

    const api = {
        EventEmitter,
        CancellationTokenSource,
        ThemeIcon,
        Uri: {
            file: fileUri,
            joinPath: (uri, ...parts) => fileUri(path.join(uri.fsPath, ...parts)),
            parse: text => ({ toString: () => text }),
        },
        ViewColumn: { Beside: -2, Active: -1, One: 1 },
        ProgressLocation: { SourceControl: 1, Window: 10, Notification: 15 },
        QuickPickItemKind: { Separator: -1, Default: 0 },
        ConfigurationTarget: { Global: 1, Workspace: 2, WorkspaceFolder: 3 },
        workspace: {
            workspaceFolders: undefined,
            getConfiguration: () => ({ get: (_key, fallback) => fallback, inspect: () => undefined }),
            fs: { writeFile: (uri, content) => writeFile(uri.fsPath, content) },
            openTextDocument: unavailable('workspace.openTextDocument'),
        },
        window: {
            createWebviewPanel,
            showInformationMessage: message('information'),
            showWarningMessage: message('warning'),
            showErrorMessage: message('error'),
            showSaveDialog: picker('save'),
            showOpenDialog: async options => {
                const chosen = await picker('open')(options);
                return chosen && [chosen];
            },
            showQuickPick: async (items, options) => ask({ kind: 'pick', message: options?.title, items: await items }),
            showInputBox: options => ask({ kind: 'input', message: options?.prompt ?? options?.title }),
            showTextDocument: unavailable('window.showTextDocument'),
            withProgress: (_options, task) => task({ report() {} }, new CancellationTokenSource().token),
        },
        env: {
            openExternal: async uri => {
                state.opened.push(String(uri));
                return true;
            },
            clipboard: {
                writeText: async text => {
                    state.clipboard = text;
                },
            },
        },
        commands: { executeCommand: unavailable('commands.executeCommand') },
    };
    return { api, state };
}
