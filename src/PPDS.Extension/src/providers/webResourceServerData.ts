import * as vscode from 'vscode';

/**
 * Validation of daemon results for web resources. A missing or malformed field
 * is reported as an error or as an uncertain outcome, never read as empty
 * content or as success.
 */

/** Editable draft from the server: its exact text and the server's modifiedOn. */
export interface EditableContent {
    content: Uint8Array;
    modifiedOn: string;
}

/** Structural view of webResources/get results. */
type WebResourceGetResult =
    | { resource?: { content?: string | null; modifiedOn?: string | null } | null }
    | null
    | undefined;

/**
 * What a webResources/update result says about the write:
 * - confirmed: `success === true`
 * - rejected: `success === false`, the server did not apply it
 * - uncertain: anything else; it may or may not have been applied
 */
type UpdateStatus = 'confirmed' | 'rejected' | 'uncertain';

const encoder = new TextEncoder();
const decoder = new TextDecoder();

/** Null resource: FileNotFound. Missing content: Unavailable. Empty string: valid. */
export function requireText(result: WebResourceGetResult, uri: vscode.Uri, filename: string): string {
    const resource = result?.resource;
    if (resource === null) {
        throw vscode.FileSystemError.FileNotFound(uri);
    }
    if (resource === undefined || typeof resource.content !== 'string') {
        throw vscode.FileSystemError.Unavailable(`The content of "${filename}" is not available from the server.`);
    }
    return resource.content;
}

/** As requireText, and the server's modifiedOn must also be present (needed for conflict detection). */
export function requireEditable(result: WebResourceGetResult, uri: vscode.Uri, filename: string): EditableContent {
    const text = requireText(result, uri, filename);
    const modifiedOn = result?.resource?.modifiedOn;
    if (typeof modifiedOn !== 'string' || modifiedOn === '') {
        throw vscode.FileSystemError.Unavailable(
            `The server did not report when "${filename}" was last modified, so it cannot be edited safely.`,
        );
    }
    return { content: encoder.encode(text), modifiedOn };
}

/** Published text if there is one; undefined when never published or not readable. */
export function optionalText(result: WebResourceGetResult): string | undefined {
    const content = result?.resource?.content;
    return typeof content === 'string' ? content : undefined;
}

/** Only an explicit boolean `success` is trusted; a missing or invalid result is uncertain. */
export function classifyUpdate(result: unknown): UpdateStatus {
    const success = typeof result === 'object' && result !== null
        ? (result as { success?: unknown }).success
        : undefined;
    if (success === true) return 'confirmed';
    if (success === false) return 'rejected';
    return 'uncertain';
}

/** Compares as text: what is sent to and received from the server is decoded text. */
export function sameText(a: Uint8Array, b: Uint8Array): boolean {
    return decoder.decode(a) === decoder.decode(b);
}

/**
 * True when `bytes` are exactly `text` encoded as UTF-8, optionally preceded by a
 * UTF-8 BOM: the same characters and the same line endings, byte for byte.
 */
export function isExactUtf8(bytes: Uint8Array, text: string): boolean {
    const hasBom = bytes.length >= 3 && bytes[0] === 0xef && bytes[1] === 0xbb && bytes[2] === 0xbf;
    const body = hasBom ? bytes.subarray(3) : bytes;
    const expected = encoder.encode(text);
    return body.length === expected.length && body.every((byte, index) => byte === expected[index]);
}

/** True when every line break in `text` is already `eol`, so an editor using `eol` keeps the text unchanged. */
export function usesOnlyLineEnding(text: string, eol: '\n' | '\r\n'): boolean {
    return text.replace(/\r\n|\r|\n/g, eol) === text;
}
