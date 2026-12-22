import * as fs from 'fs';
import * as path from 'path';

import { DAEMON_PROTOCOL_VERSION } from '../src/daemonProtocol.js';

/**
 * Deterministic local JSON-RPC peer for the DML confirmation E2E tests.
 *
 * It stands in for `ppds serve`: the production DaemonClient spawns it as `ppds` from PATH (the spec
 * turns on `ppds.daemon.allowPathFallback`), it answers the `daemon/hello` handshake, and the client
 * talks to it with the real vscode-jsonrpc stream transport (Content-Length framing over stdio),
 * so requests, `$/cancelRequest` notifications and error responses all cross the same client
 * transport a real daemon uses. It never contacts Dataverse; every answer comes from the control
 * file the test writes, and every message in either direction is appended to a log the test reads.
 *
 * This module has no side effects on import. The spec bundles it and starts it through a shim
 * script that calls `runPeer(stateDir)`.
 */

const PEER_CONTROL_FILE = 'control.json';
const PEER_LOG_FILE = 'peer-log.jsonl';

/** How the peer answers one kind of `query/sql` request. */
export type SqlAnswer =
    /** Answer at once: unconfirmed DML gets Query.DmlConfirmationRequired, a confirmed request a one-row summary. */
    | { readonly kind: 'immediate' }
    /**
     * Hold the request without answering. When `$/cancelRequest` for it arrives, wait `delayMs`,
     * then answer that request id with the structured error below (not RequestCancelled).
     */
    | { readonly kind: 'holdUntilCancelThenError'; readonly delayMs: number; readonly errorCode: string; readonly confirmationRequired: boolean };

export interface PeerControl {
    readonly profileName: string;
    readonly profileIdentity: string;
    readonly environmentUrl: string;
    /** Display name the daemon reports for the environment (Data Explorer and notebook target name). */
    readonly environmentName: string;
    readonly environmentType: string;
    /** The single query-history entry offered to the Data Explorer history picker. */
    readonly historySql: string;
    readonly unconfirmed: SqlAnswer;
    readonly confirmed: SqlAnswer;
}

export interface PeerLogEntry {
    readonly seq: number;
    readonly at: number;
    readonly direction: 'in' | 'out';
    readonly method?: string;
    readonly id?: number | string | null;
    readonly params?: unknown;
    readonly result?: unknown;
    readonly error?: { code: number; message: string; data?: unknown };
    readonly note?: string;
}

interface JsonRpcMessage {
    jsonrpc?: string;
    id?: number | string | null;
    method?: string;
    params?: unknown;
}

const DEFAULT_CONTROL: PeerControl = {
    profileName: 'e2e-profile',
    profileIdentity: 'e2e-profile-identity',
    environmentUrl: 'https://e2e-dml.crm.dynamics.com',
    environmentName: 'E2E Development',
    environmentType: 'Development',
    historySql: 'SELECT name FROM account',
    unconfirmed: { kind: 'immediate' },
    confirmed: { kind: 'immediate' },
};

/** The one import job the peer lists. Its name holds characters that HTML escapes. */
export const IMPORT_JOB = {
    id: '00000000-0000-0000-0000-00000000e2e2', solutionName: 'R&D <Core> "A"', status: 'Succeeded', progress: 100,
    createdBy: 'E2E', createdOn: '2026-01-02T03:04:05Z', startedOn: null, completedOn: null, duration: null, operationContext: null,
};

/** StreamJsonRpc's error code for an exception thrown by a server method (LocalRpcException default). */
const INVOCATION_ERROR = -32000;
const METHOD_NOT_FOUND = -32601;

/** First argument of a by-position request (the DTO), or the params object itself. */
export function requestDto(params: unknown): Record<string, unknown> {
    const value = Array.isArray(params) ? params[0] : params;
    return value && typeof value === 'object' ? value as Record<string, unknown> : {};
}

/** True for a `query/sql` request the extension sent with `dmlSafety.isConfirmed: true`. */
export function isConfirmedSql(entry: PeerLogEntry): boolean {
    if (entry.direction !== 'in' || entry.method !== 'query/sql') return false;
    const safety = requestDto(entry.params).dmlSafety as { isConfirmed?: unknown } | undefined;
    return safety?.isConfirmed === true;
}

export function readPeerLog(stateDir: string): PeerLogEntry[] {
    const file = path.join(stateDir, PEER_LOG_FILE);
    if (!fs.existsSync(file)) return [];
    // The peer appends newline-terminated JSON in another process. If the snapshot
    // ends mid-append, read it again. Never drop a request or swallow a parse error.
    let log = fs.readFileSync(file, 'utf8');
    if (log && !log.endsWith('\n')) log = fs.readFileSync(file, 'utf8');
    return log.split('\n').filter(line => line.trim()).map(line => JSON.parse(line) as PeerLogEntry);
}

export function writePeerControl(stateDir: string, control: Partial<PeerControl>): PeerControl {
    const full = { ...DEFAULT_CONTROL, ...control };
    fs.writeFileSync(path.join(stateDir, PEER_CONTROL_FILE), JSON.stringify(full, null, 2));
    return full;
}

export function readControl(stateDir: string): PeerControl {
    try {
        return { ...DEFAULT_CONTROL, ...JSON.parse(fs.readFileSync(path.join(stateDir, PEER_CONTROL_FILE), 'utf8')) as Partial<PeerControl> };
    } catch {
        return DEFAULT_CONTROL;
    }
}

function isReadOnly(sql: string): boolean {
    return /^\s*(select|with)\b/i.test(sql);
}

function queryResult(records: Record<string, unknown>[], columns: string[]): Record<string, unknown> {
    return {
        success: true, entityName: 'account',
        columns: columns.map(logicalName => ({ logicalName, alias: null, displayName: logicalName, dataType: 'string', linkedEntityAlias: null })),
        records, count: records.length, totalCount: records.length, moreRecords: false, pagingCookie: null, pageNumber: 1,
        isAggregate: false, executedFetchXml: null, executionTimeMs: 1, queryMode: 'dataverse',
    };
}

/**
 * Runs the peer on this process's stdin/stdout until stdin closes.
 * @public peer-fixtures.ts calls it by name from the script it starts, which knip cannot see.
 */
export function runPeer(stateDir: string): void {
    const logFile = path.join(stateDir, PEER_LOG_FILE);
    let seq = 0;
    const log = (entry: Omit<PeerLogEntry, 'seq' | 'at'>): void => {
        fs.appendFileSync(logFile, `${JSON.stringify({ seq: ++seq, at: Date.now(), ...entry })}\n`);
    };
    const send = (message: Record<string, unknown>): void => {
        const json = JSON.stringify({ jsonrpc: '2.0', ...message });
        process.stdout.write(`Content-Length: ${Buffer.byteLength(json, 'utf8')}\r\n\r\n${json}`);
    };
    const respond = (id: number | string, result: unknown): void => {
        send({ id, result });
        log({ direction: 'out', id, result });
    };
    const fail = (id: number | string, error: { code: number; message: string; data?: unknown }, note?: string): void => {
        send({ id, error });
        log({ direction: 'out', id, error, note });
    };

    /** Requests held until the client cancels them. */
    const held = new Map<string, { id: number | string; answer: Extract<SqlAnswer, { kind: 'holdUntilCancelThenError' }> }>();

    const structuredError = (answer: Extract<SqlAnswer, { kind: 'holdUntilCancelThenError' }>): { code: number; message: string; data: Record<string, unknown> } => {
        const message = answer.confirmationRequired
            ? 'This statement changes data. Confirm it to run it.'
            : 'E2E peer: the statement failed while the request was being cancelled.';
        return {
            code: INVOCATION_ERROR, message,
            data: { code: answer.errorCode, message, ...(answer.confirmationRequired ? { dmlConfirmationRequired: true, dmlBlocked: false } : {}) },
        };
    };

    const handleSql = (id: number | string, params: unknown): void => {
        const control = readControl(stateDir);
        const dto = requestDto(params);
        const sql = typeof dto.sql === 'string' ? dto.sql : '';
        const safety = dto.dmlSafety as { isConfirmed?: unknown } | undefined;
        const confirmed = safety?.isConfirmed === true;
        if (!confirmed && isReadOnly(sql)) {
            respond(id, queryResult([{ name: 'E2E read' }], ['name']));
            return;
        }
        const answer = confirmed ? control.confirmed : control.unconfirmed;
        if (answer.kind === 'holdUntilCancelThenError') {
            held.set(String(id), { id, answer });
            log({ direction: 'out', id, note: 'held until $/cancelRequest' });
            return;
        }
        if (confirmed) {
            respond(id, queryResult([{ affected_rows: 1, failed_rows: 0 }], ['affected_rows', 'failed_rows']));
            return;
        }
        const message = 'This statement changes data. Confirm it to run it.';
        fail(id, {
            code: INVOCATION_ERROR, message,
            data: { code: 'Query.DmlConfirmationRequired', message, dmlConfirmationRequired: true, dmlBlocked: false },
        });
    };

    const handleRequest = (id: number | string, method: string, params: unknown): void => {
        const control = readControl(stateDir);
        const environment = { url: control.environmentUrl, displayName: control.environmentName, environmentId: null };
        switch (method) {
            case 'daemon/hello':
                respond(id, { protocolVersion: DAEMON_PROTOCOL_VERSION, capabilities: [], daemonVersion: 'e2e-peer' });
                return;
            case 'auth/list':
                respond(id, {
                    activeProfile: control.profileName, activeProfileIndex: 1,
                    profiles: [{
                        index: 1, name: control.profileName, identity: 'e2e@example.invalid', authMethod: 'DeviceCode', cloud: 'Public',
                        environment, isActive: true, createdAt: null, lastUsedAt: null,
                    }],
                });
                return;
            case 'auth/who':
                respond(id, {
                    profileIdentity: control.profileIdentity, index: 1, name: control.profileName, authMethod: 'DeviceCode', cloud: 'Public',
                    tenantId: null, username: 'e2e@example.invalid', objectId: null, applicationId: null, tokenExpiresOn: null, tokenStatus: null,
                    environment: { ...environment, uniqueName: 'e2e', type: control.environmentType }, createdAt: null, lastUsedAt: null,
                });
                return;
            case 'env/list':
                respond(id, {
                    filter: null,
                    environments: [{
                        id: 'e2e-env', environmentId: null, friendlyName: control.environmentName, uniqueName: 'e2e', apiUrl: control.environmentUrl,
                        url: control.environmentUrl, type: control.environmentType, state: 'Enabled', region: null, version: null, isActive: true, source: 'configured',
                    }],
                });
                return;
            case 'env/config/get':
                respond(id, {
                    environmentUrl: control.environmentUrl, label: control.environmentName, type: control.environmentType,
                    resolvedType: control.environmentType, resolvedColor: null,
                });
                return;
            case 'query/history/list':
                respond(id, {
                    entries: [{ id: 'e2e-history', sql: control.historySql, rowCount: null, executionTimeMs: null, environmentUrl: control.environmentUrl, executedAt: new Date().toISOString() }],
                });
                return;
            case 'query/validate':
                respond(id, { diagnostics: [] });
                return;
            case 'query/complete':
                respond(id, { items: [] });
                return;
            case 'query/sql':
                handleSql(id, params);
                return;
            case 'importJobs/list':
                respond(id, { jobs: [IMPORT_JOB], totalCount: 1 });
                return;
            default:
                fail(id, { code: METHOD_NOT_FOUND, message: `E2E peer does not implement ${method}` });
        }
    };

    const handleNotification = (method: string, params: unknown): void => {
        if (method !== '$/cancelRequest') return;
        const target = (params as { id?: number | string } | undefined)?.id;
        const entry = target === undefined ? undefined : held.get(String(target));
        if (!entry) return;
        held.delete(String(target));
        setTimeout(() => fail(entry.id, structuredError(entry.answer), 'structured error sent after $/cancelRequest'), entry.answer.delayMs);
    };

    let buffer = Buffer.alloc(0);
    process.stdin.on('data', (chunk: Buffer) => {
        buffer = Buffer.concat([buffer, chunk]);
        for (;;) {
            const headerEnd = buffer.indexOf('\r\n\r\n');
            if (headerEnd < 0) return;
            const header = buffer.subarray(0, headerEnd).toString('ascii');
            const match = /Content-Length:\s*(\d+)/i.exec(header);
            if (!match) {
                buffer = buffer.subarray(headerEnd + 4);
                continue;
            }
            const length = Number(match[1]);
            if (buffer.length < headerEnd + 4 + length) return;
            const body = buffer.subarray(headerEnd + 4, headerEnd + 4 + length).toString('utf8');
            buffer = buffer.subarray(headerEnd + 4 + length);
            const message = JSON.parse(body) as JsonRpcMessage;
            log({ direction: 'in', method: message.method, id: message.id, params: message.params });
            if (!message.method) continue;
            if (message.id === undefined || message.id === null) handleNotification(message.method, message.params);
            else handleRequest(message.id, message.method, message.params);
        }
    });
    process.stdin.on('end', () => process.exit(0));
}
