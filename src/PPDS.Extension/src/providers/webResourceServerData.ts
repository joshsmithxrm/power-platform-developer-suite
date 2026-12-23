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

/** A missing resource serializes as {}. A missing response or absent content is a failed read. */
export function optionalText(result: WebResourceGetResult, filename: string): string | undefined {
    if (result && typeof result === 'object' && !Array.isArray(result)
        && (result.resource === null || Object.keys(result).length === 0)) {
        return undefined;
    }
    if (typeof result?.resource?.content !== 'string') {
        throw vscode.FileSystemError.Unavailable(`The content of "${filename}" is not available from the server.`);
    }
    return result.resource.content;
}

/** Why a web resource without a draft cannot be opened. */
export function notFoundText(filename: string): string {
    return `"${filename}" no longer exists in this environment. Refresh the list of web resources.`;
}

/** The text; `missing` is the reason shown when there is none. Given an address instead, VS Code would show that (#2097). */
export function requireText(result: WebResourceGetResult, missing: string, filename: string): string {
    const text = optionalText(result, filename);
    if (text === undefined) throw vscode.FileSystemError.FileNotFound(missing);
    return text;
}

/** As requireText, and the server's modifiedOn must also be present (needed for conflict detection). */
export function requireEditable(result: WebResourceGetResult, filename: string): EditableContent {
    const text = requireText(result, notFoundText(filename), filename);
    const modifiedOn = result?.resource?.modifiedOn;
    if (typeof modifiedOn !== 'string' || modifiedOn === '') {
        throw vscode.FileSystemError.Unavailable(
            `The server did not report when "${filename}" was last modified, so it cannot be edited safely.`,
        );
    }
    return { content: encoder.encode(text), modifiedOn };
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
