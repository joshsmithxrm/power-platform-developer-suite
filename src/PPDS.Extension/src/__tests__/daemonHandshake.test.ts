import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';

import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

// Start-up handshake and binary resolution of DaemonClient (#1729), against a fake daemon:
// spawn and the JSON-RPC connection are mocked, and daemon/hello answers whatever a test sets.

interface FakeDaemon {
    allowPathFallback: boolean | undefined;
    hello: (params: unknown) => Promise<unknown>;
}

const fake = vi.hoisted((): FakeDaemon => ({
    allowPathFallback: undefined,
    hello: () => Promise.resolve({}),
}));

const log: Record<string, ReturnType<typeof vi.fn>> = {
    trace: vi.fn(), debug: vi.fn(), info: vi.fn(), warn: vi.fn(), error: vi.fn(),
    append: vi.fn(), appendLine: vi.fn(), clear: vi.fn(), show: vi.fn(), hide: vi.fn(), dispose: vi.fn(), replace: vi.fn(),
};

vi.mock('vscode', () => ({
    window: { showErrorMessage: vi.fn() },
    workspace: {
        getConfiguration: () => ({
            get: (key: string, fallback: unknown) =>
                key === 'daemon.allowPathFallback' && fake.allowPathFallback !== undefined ? fake.allowPathFallback : fallback,
        }),
    },
    EventEmitter: class { event = vi.fn(); fire = vi.fn(); dispose = vi.fn(); },
}));

const connection = {
    listen: vi.fn(),
    onNotification: vi.fn(),
    dispose: vi.fn(),
    sendRequest: vi.fn((method: string, params?: unknown) =>
        method === 'daemon/hello' ? fake.hello(params) : Promise.resolve({ profiles: [] })),
};

vi.mock('vscode-jsonrpc/node', () => ({
    createMessageConnection: vi.fn(() => connection),
    StreamMessageReader: vi.fn(),
    StreamMessageWriter: vi.fn(),
    RequestType: class { constructor(public method: string, public paramStructures?: unknown) {} },
    ParameterStructures: { byPosition: 1, byName: 2, auto: 0 },
}));

const daemonProcess = {
    stdout: { on: vi.fn() }, stdin: { on: vi.fn() }, stderr: { on: vi.fn() },
    on: vi.fn(), removeListener: vi.fn(), kill: vi.fn(),
};

vi.mock('child_process', () => ({ spawn: vi.fn(() => daemonProcess) }));

import * as vscode from 'vscode';
import { spawn } from 'child_process';
import { DaemonClient } from '../daemonClient.js';
import { DAEMON_PROTOCOL_VERSION, DaemonIncompatibleError, findOnPath } from '../daemonProtocol.js';

const EXT = process.platform === 'win32' ? '.exe' : '';

function makeExecutable(dir: string): string {
    const file = path.join(dir, `ppds${EXT}`);
    fs.writeFileSync(file, '');
    fs.chmodSync(file, 0o755);
    return file;
}

function helloResult(protocolVersion?: number): Record<string, unknown> {
    const result: Record<string, unknown> = { capabilities: ['query.dmlSafety'], daemonVersion: '9.9.9-test' };
    if (protocolVersion !== undefined) result.protocolVersion = protocolVersion;
    return result;
}

function loggedInfo(): string[] {
    return log.info.mock.calls.map(call => String(call[0]));
}

describe('DaemonClient start-up handshake (daemon/hello)', () => {
    let extensionDir: string;
    let client: DaemonClient;

    beforeEach(() => {
        vi.clearAllMocks();
        // A bundled binary, so these tests exercise only the handshake.
        extensionDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ppds-hello-'));
        fs.mkdirSync(path.join(extensionDir, 'bin'));
        makeExecutable(path.join(extensionDir, 'bin'));
        fake.allowPathFallback = undefined;
        client = new DaemonClient(extensionDir, log as never);
    });

    afterEach(() => {
        client.dispose();
        fs.rmSync(extensionDir, { recursive: true, force: true });
    });

    it('states its protocol version and connects to a daemon on the same version', async () => {
        fake.hello = () => Promise.resolve(helloResult(DAEMON_PROTOCOL_VERSION));

        await client.start();

        expect(connection.sendRequest).toHaveBeenCalledWith('daemon/hello', { protocolVersion: DAEMON_PROTOCOL_VERSION });
        expect(client.state).toBe('ready');
        expect(loggedInfo()).toContain(`Daemon connection established (9.9.9-test, protocol ${DAEMON_PROTOCOL_VERSION})`);
        expect(daemonProcess.kill).not.toHaveBeenCalled();
        expect(vscode.window.showErrorMessage).not.toHaveBeenCalled();
    });

    it('refuses a daemon on a lower protocol and says to update the daemon', async () => {
        fake.hello = () => Promise.resolve(helloResult(DAEMON_PROTOCOL_VERSION - 1));

        const err = await client.start().catch((e: unknown) => e);

        expect(err).toBeInstanceOf(DaemonIncompatibleError);
        expect((err as Error).message).toContain('Update the daemon');
        expect((err as Error).message).toContain('9.9.9-test');
        expect(client.state).toBe('error');
        expect(daemonProcess.kill).toHaveBeenCalled();
        expect(vscode.window.showErrorMessage).toHaveBeenCalledWith((err as Error).message);
        expect(connection.sendRequest).toHaveBeenCalledTimes(1); // nothing after the refused handshake
    });

    it('refuses a daemon on a higher protocol and says to update the extension', async () => {
        fake.hello = () => Promise.resolve(helloResult(DAEMON_PROTOCOL_VERSION + 1));

        const err = await client.start().catch((e: unknown) => e);

        expect(err).toBeInstanceOf(DaemonIncompatibleError);
        expect((err as Error).message).toContain('Update the PPDS extension');
        expect(client.state).toBe('error');
    });

    it('refuses a hello that has no protocol version', async () => {
        fake.hello = () => Promise.resolve(helloResult(undefined));

        const err = await client.start().catch((e: unknown) => e);

        expect(err).toBeInstanceOf(DaemonIncompatibleError);
        expect((err as Error).message).toContain('does not report a protocol version');
        expect(daemonProcess.kill).toHaveBeenCalled();
    });

    it('refuses a daemon that predates daemon/hello (method not found)', async () => {
        fake.hello = () => Promise.reject(Object.assign(new Error('Unhandled method daemon/hello'), { code: -32601 }));

        const err = await client.start().catch((e: unknown) => e);

        expect(err).toBeInstanceOf(DaemonIncompatibleError);
        expect((err as Error).message).toContain('does not report a protocol version');
        expect((err as Error).message).toContain(`bundled: ${path.join(extensionDir, 'bin', `ppds${EXT}`)}`);
        expect(client.state).toBe('error');
    });

    it('passes on the daemon\'s own refusal of this extension\'s protocol', async () => {
        fake.hello = () => Promise.reject(Object.assign(new Error('mismatch'), {
            code: -32000,
            data: { code: 'Operation.ProtocolMismatch', message: 'The client speaks RPC protocol 1, newer than this daemon\'s protocol 0.' },
        }));

        const err = await client.start().catch((e: unknown) => e);

        expect(err).toBeInstanceOf(DaemonIncompatibleError);
        expect((err as Error).message).toContain('newer than this daemon\'s protocol 0');
    });

    it('passes any other handshake failure through unchanged', async () => {
        const failure = Object.assign(new Error('boom'), { code: -32000, data: { code: 'Operation.Internal' } });
        fake.hello = () => Promise.reject(failure);

        const err = await client.start().catch((e: unknown) => e);

        expect(err).toBe(failure);
        expect(client.state).toBe('error');
        expect(vscode.window.showErrorMessage).not.toHaveBeenCalled();
    });

    it('shows a refusal once, not on every reconnect attempt', async () => {
        fake.hello = () => Promise.resolve(helloResult(DAEMON_PROTOCOL_VERSION - 1));

        await client.start().catch(() => undefined);
        await client.start().catch(() => undefined);

        expect(vscode.window.showErrorMessage).toHaveBeenCalledTimes(1);
        expect(log.error).toHaveBeenCalledTimes(2);
    });
});

describe('DaemonClient binary resolution', () => {
    let scratch: string;
    let client: DaemonClient | undefined;

    beforeEach(() => {
        vi.clearAllMocks();
        scratch = fs.mkdtempSync(path.join(os.tmpdir(), 'ppds-binary-'));
        fake.allowPathFallback = undefined;
        fake.hello = () => Promise.resolve(helloResult(DAEMON_PROTOCOL_VERSION));
        client = undefined;
    });

    afterEach(() => {
        client?.dispose();
        vi.unstubAllEnvs();
        fs.rmSync(scratch, { recursive: true, force: true });
    });

    it('starts the bundled binary and logs which one it started', async () => {
        const extensionDir = path.join(scratch, 'ext');
        fs.mkdirSync(path.join(extensionDir, 'bin'), { recursive: true });
        const bundled = makeExecutable(path.join(extensionDir, 'bin'));
        client = new DaemonClient(extensionDir, log as never);

        await client.start();

        expect(spawn).toHaveBeenCalledWith(bundled, ['serve'], expect.anything());
        expect(loggedInfo()).toContain(`Starting ppds serve daemon from the bundled binary: ${bundled}`);
    });

    it('does not fall back to PATH unless the setting is on', async () => {
        const pathDir = path.join(scratch, 'path-bin');
        fs.mkdirSync(pathDir);
        makeExecutable(pathDir);
        vi.stubEnv('PATH', pathDir);
        client = new DaemonClient(path.join(scratch, 'ext-without-binary'), log as never);

        const err = await client.start().catch((e: unknown) => e);

        expect((err as Error).message).toContain('"ppds.daemon.allowPathFallback": true');
        expect(spawn).not.toHaveBeenCalled();
        expect(client.state).toBe('error');
        expect(vscode.window.showErrorMessage).toHaveBeenCalledWith((err as Error).message);
    });

    it('starts the ppds on PATH when the setting is on, and logs its full path', async () => {
        const pathDir = path.join(scratch, 'path-bin');
        fs.mkdirSync(pathDir);
        const onPath = makeExecutable(pathDir);
        vi.stubEnv('PATH', pathDir);
        fake.allowPathFallback = true;
        client = new DaemonClient(path.join(scratch, 'ext-without-binary'), log as never);

        await client.start();

        expect(spawn).toHaveBeenCalledWith(onPath, ['serve'], expect.anything());
        expect(loggedInfo()).toContain(`Starting ppds serve daemon from the PATH binary: ${onPath}`);
    });

    it('still refuses a ppds on PATH that speaks another protocol', async () => {
        const pathDir = path.join(scratch, 'path-bin');
        fs.mkdirSync(pathDir);
        makeExecutable(pathDir);
        vi.stubEnv('PATH', pathDir);
        fake.allowPathFallback = true;
        fake.hello = () => Promise.reject(Object.assign(new Error('Unhandled method daemon/hello'), { code: -32601 }));
        client = new DaemonClient(path.join(scratch, 'ext-without-binary'), log as never);

        const err = await client.start().catch((e: unknown) => e);

        expect(err).toBeInstanceOf(DaemonIncompatibleError);
        expect((err as Error).message).toContain('(PATH: ');
    });
});

describe('findOnPath', () => {
    it('returns the first executable match in PATH order', () => {
        const dirs = ['/a', '/b', '/c'];
        const found = findOnPath('ppds', dirs.join(path.delimiter), candidate => candidate !== path.join('/a', 'ppds'));
        expect(found).toBe(path.join('/b', 'ppds'));
    });

    it('returns undefined for an empty or missing PATH', () => {
        expect(findOnPath('ppds', '', () => true)).toBeUndefined();
        expect(findOnPath('ppds', undefined, () => true)).toBeUndefined();
    });
});
