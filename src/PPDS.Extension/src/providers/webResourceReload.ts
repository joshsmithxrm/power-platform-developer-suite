import * as vscode from 'vscode';

import {
    discardRefusedError,
    reloadFailedError,
    reloadUnconfirmedError,
    serverVersionLoadedError,
} from './webResourceSaveDialogs.js';
import { isExactUtf8, usesOnlyLineEnding, type EditableContent } from './webResourceServerData.js';

/**
 * Guarded reloads of web resource text into the editor: the server version chosen in a
 * conflict (reloadServerVersion) and drafts read while the document was dirty, as
 * File: Revert File does (RevertCandidates). Internal to WebResourceFileSystemProvider.
 */

/** The open document being saved, as it was when the save started. */
interface SavingDocument {
    document: vscode.TextDocument;
    version: number;
}

/**
 * Draft bytes read while the document was dirty (e.g. File: Revert File, which reads
 * before the editor is marked clean). They become the baseline only if the document
 * later turns clean holding exactly these bytes, with no save started in between.
 */
interface BaselineCandidate {
    uri: string;
    content: Uint8Array;
    modifiedOn: string;
    generation: number;
}

/** A save's request to load the server version instead of writing its own bytes. */
interface ServerVersionReload {
    uri: vscode.Uri;
    filename: string;
    /** The bytes the save submitted. */
    content: Uint8Array;
    /** The document being saved, as it was when the save started. */
    saving: SavingDocument | undefined;
    /** Fetches the server draft. */
    fetchServer(): Promise<EditableContent>;
    /** False once another save of the resource has started. */
    isCurrent(): boolean;
    /** Adopts the fetched draft as the baseline. */
    adopt(server: EditableContent): void;
}

const decoder = new TextDecoder();

/** The open document with exactly this URI; never chosen by focus. */
function findOpenDocument(uri: vscode.Uri): vscode.TextDocument | undefined {
    const target = uri.toString();
    return vscode.workspace.textDocuments.find(doc => !doc.isClosed && doc.uri.toString() === target);
}

function isDirtyInEditor(uri: vscode.Uri): boolean {
    const target = uri.toString();
    return vscode.workspace.textDocuments.some(doc => doc.isDirty && doc.uri.toString() === target);
}

/** The open document being saved, as it is now; discarding requires it unchanged. */
export function captureSavingDocument(uri: vscode.Uri): SavingDocument | undefined {
    const opened = findOpenDocument(uri);
    return opened ? { document: opened, version: opened.version } : undefined;
}

/**
 * Discard My Work / Use Server Version. Always throws, so VS Code never marks the
 * discarded local text as saved, and never uploads anything.
 *
 * 1. Fetches the draft first; on failure nothing is discarded and the baseline stays.
 * 2. Requires the document being saved to be the same open document, at the same
 *    version, still holding exactly the submitted bytes (BOM aside), and the server
 *    text to use the document's line ending (an edit would otherwise rewrite it).
 * 3. Replaces that document's text (by URI only) and checks the edit was applied and
 *    the document now holds exactly the server text.
 * 4. Only then adopts the fetched draft as the baseline, so saving the reloaded text
 *    is a clean no-op.
 */
export async function reloadServerVersion(reload: ServerVersionReload): Promise<never> {
    let server: EditableContent;
    try {
        server = await reload.fetchServer();
    } catch (error) {
        throw reloadFailedError(reload.filename, error);
    }
    const serverText = decoder.decode(server.content);

    const saving = requireUnchangedDocument(reload, serverText);
    const applied = await replaceText(saving.document, serverText);
    confirmReplaced(reload, saving, serverText, applied);

    reload.adopt(server);
    throw serverVersionLoadedError(reload.filename);
}

/** Step 2: the document being saved, only if nothing changed since the save started. */
function requireUnchangedDocument(reload: ServerVersionReload, serverText: string): SavingDocument {
    const { filename, saving } = reload;
    const document = findOpenDocument(reload.uri);
    if (!saving || !document || document !== saving.document) {
        throw discardRefusedError(filename, 'the document is no longer open in the editor');
    }
    if (document.version !== saving.version || !isExactUtf8(reload.content, document.getText())) {
        throw discardRefusedError(filename, 'the editor no longer holds the text that was being saved');
    }
    if (!usesOnlyLineEnding(serverText, document.eol === vscode.EndOfLine.CRLF ? '\r\n' : '\n')) {
        throw discardRefusedError(filename, 'the server version uses different line endings from the editor');
    }
    if (!reload.isCurrent()) {
        throw discardRefusedError(filename, 'the file changed while the server version was loading');
    }
    return saving;
}

/** Step 3: replaces the whole text of the document; false if the editor did not apply it. */
async function replaceText(document: vscode.TextDocument, text: string): Promise<boolean> {
    const edit = new vscode.WorkspaceEdit();
    const whole = new vscode.Range(document.positionAt(0), document.positionAt(document.getText().length));
    edit.replace(document.uri, whole, text);
    try {
        return await vscode.workspace.applyEdit(edit);
    } catch {
        return false;
    }
}

/** Step 3: throws unless the document now holds exactly the server text and no save started. */
function confirmReplaced(reload: ServerVersionReload, saving: SavingDocument, serverText: string, applied: boolean): void {
    const { document } = saving;
    const untouched = !document.isClosed && document.version === saving.version;
    if (!applied && untouched) {
        throw discardRefusedError(reload.filename, 'the editor did not accept the server version');
    }
    if (!applied || document.isClosed || document.getText() !== serverText || !reload.isCurrent()) {
        throw reloadUnconfirmedError(reload.filename);
    }
}

/**
 * Reads delivered to a dirty document, awaiting that document turning clean
 * (keyed by "envId:resourceId").
 */
export class RevertCandidates {
    private readonly candidates = new Map<string, BaselineCandidate>();

    /**
     * If a dirty editor holds this document, its text is not (yet) based on the
     * delivered bytes: they are kept as a candidate and true is returned.
     */
    holdIfDirty(key: string, uri: vscode.Uri, delivered: EditableContent, generation: number): boolean {
        if (!isDirtyInEditor(uri)) return false;
        this.candidates.set(key, {
            uri: uri.toString(),
            content: delivered.content,
            modifiedOn: delivered.modifiedOn,
            generation,
        });
        return true;
    }

    delete(key: string): void {
        this.candidates.delete(key);
    }

    clear(): void {
        this.candidates.clear();
    }

    /**
     * Once the document is clean, removes its candidates and returns those whose text it
     * holds exactly; the others are dropped. A dirty document leaves them waiting.
     */
    takeConfirmed(document: vscode.TextDocument): Array<[string, BaselineCandidate]> {
        const confirmed: Array<[string, BaselineCandidate]> = [];
        if (this.candidates.size === 0 || document.isDirty || document.isClosed) return confirmed;
        const target = document.uri.toString();
        for (const [key, candidate] of this.candidates) {
            if (candidate.uri !== target) continue;
            this.candidates.delete(key);
            if (document.getText() !== decoder.decode(candidate.content)) continue;
            confirmed.push([key, candidate]);
        }
        return confirmed;
    }
}
