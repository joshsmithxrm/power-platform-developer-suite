import * as fs from 'fs';
import * as path from 'path';

import { DAEMON_PROTOCOL_VERSION } from '../src/daemonProtocol.js';

/**
 * Deterministic local JSON-RPC peer for the E2E tests that need a daemon.
 *
 * It stands in for `ppds serve`: the production DaemonClient spawns it as `ppds` from PATH (peer-fixtures.ts
 * turns on `ppds.daemon.allowPathFallback`), it answers the `daemon/hello` handshake, and the client
 * talks to it with the real vscode-jsonrpc stream transport (Content-Length framing over stdio),
 * the same transport a real daemon uses. It never contacts Dataverse; every answer comes from the control file
 * the test writes.
 *
 * This module has no side effects on import. peer-fixtures.ts bundles it and starts it through a shim
 * script that calls `runPeer(stateDir)`.
 */

const PEER_CONTROL_FILE = 'control.json';

export interface PeerControl {
    readonly profileName: string;
    readonly profileIdentity: string;
    readonly environmentUrl: string;
    /** Display name the daemon reports for the environment (Data Explorer and notebook target name). */
    readonly environmentName: string;
    readonly environmentType: string;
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
    environmentUrl: 'https://e2e.crm.dynamics.com',
    environmentName: 'E2E Development',
    environmentType: 'Development',
};

/** The one import job the peer lists. Its name holds characters that HTML escapes. */
export const IMPORT_JOB = {
    id: '00000000-0000-0000-0000-00000000e2e2', solutionName: 'R&D <Core> "A"', status: 'Succeeded', progress: 100,
    createdBy: 'E2E', createdOn: '2026-01-02T03:04:05Z', startedOn: null, completedOn: null, duration: null, operationContext: null,
};

const METHOD_NOT_FOUND = -32601;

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

/**
 * Runs the peer on this process's stdin/stdout until stdin closes.
 * @public peer-fixtures.ts calls it by name from the script it starts, which knip cannot see.
 */
export function runPeer(stateDir: string): void {
    const send = (message: Record<string, unknown>): void => {
        const json = JSON.stringify({ jsonrpc: '2.0', ...message });
        process.stdout.write(`Content-Length: ${Buffer.byteLength(json, 'utf8')}\r\n\r\n${json}`);
    };
    const respond = (id: number | string, result: unknown): void => {
        send({ id, result });
    };
    const fail = (id: number | string, error: { code: number; message: string }): void => {
        send({ id, error });
    };

    const handleRequest = (id: number | string, method: string): void => {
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
            case 'importJobs/list':
                respond(id, { jobs: [IMPORT_JOB], totalCount: 1 });
                return;
            default:
                fail(id, { code: METHOD_NOT_FOUND, message: `E2E peer does not implement ${method}` });
        }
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
            // A notification has no id and gets no answer.
            if (message.method && message.id !== undefined && message.id !== null) handleRequest(message.id, message.method);
        }
    });
    process.stdin.on('end', () => process.exit(0));
}
