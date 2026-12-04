import { EventEmitter } from 'events';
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
import {
    DAEMON_PROTOCOL_VERSION, DaemonIncompatibleError, DaemonStartupRefusedError, daemonStartFailureMessage, findOnPath,
} from '../daemonProtocol.js';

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
        expect(log.error).toHaveBeenCalledTimes(1);
    });

    it('activation adds no second notification for a refused start-up (one notification in all)', async () => {
        fake.hello = () => Promise.resolve(helloResult(DAEMON_PROTOCOL_VERSION - 1));

        // What extension.ts does with the rejection of the activation start().
        const activationMessage = await client.start().then(() => 'started', (err: unknown) => daemonStartFailureMessage(err));

        expect(activationMessage).toBeUndefined();
        expect(vscode.window.showErrorMessage).toHaveBeenCalledTimes(1);
        // Any other start-up failure is still reported at activation.
        expect(daemonStartFailureMessage(new Error('boom'))).toBe('PPDS daemon failed to start: boom');
    });
});

function deferred<T>(): { promise: Promise<T>; resolve: (value: T) => void; reject: (err: unknown) => void } {
    let resolve!: (value: T) => void;
    let reject!: (err: unknown) => void;
    const promise = new Promise<T>((res, rej) => { resolve = res; reject = rej; });
    return { promise, resolve, reject };
}

function sentMethods(): string[] {
    return connection.sendRequest.mock.calls.map(call => String(call[0]));
}

/** Lets pending promise callbacks run, so a request that would be sent early is sent. */
async function settle(): Promise<void> {
    for (let i = 0; i < 5; i++) await Promise.resolve();
    await new Promise(resolve => setTimeout(resolve, 0));
}

describe('DaemonClient requests during the handshake', () => {
    let extensionDir: string;
    let client: DaemonClient;

    beforeEach(() => {
        vi.clearAllMocks();
        extensionDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ppds-window-'));
        fs.mkdirSync(path.join(extensionDir, 'bin'));
        makeExecutable(path.join(extensionDir, 'bin'));
        fake.allowPathFallback = undefined;
        client = new DaemonClient(extensionDir, log as never);
    });

    afterEach(() => {
        client.dispose();
        fs.rmSync(extensionDir, { recursive: true, force: true });
    });

    it('sends nothing but daemon/hello before the verdict, and fails waiting calls with the refusal', async () => {
        const hello = deferred<unknown>();
        fake.hello = () => hello.promise;

        const activation = client.start().catch((e: unknown) => e);
        const call = client.authList().catch((e: unknown) => e);
        const secondStart = client.start().catch((e: unknown) => e);
        await settle();

        expect(sentMethods()).toEqual(['daemon/hello']);

        hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION - 1));
        const [first, waiting, second] = await Promise.all([activation, call, secondStart]);

        expect(first).toBeInstanceOf(DaemonIncompatibleError);
        expect(waiting).toBe(first);
        expect(second).toBe(first);
        expect(sentMethods()).toEqual(['daemon/hello']);
        expect(spawn).toHaveBeenCalledTimes(1);
    });

    it('sends a waiting call after the daemon is accepted', async () => {
        const hello = deferred<unknown>();
        fake.hello = () => hello.promise;

        const activation = client.start();
        const call = client.authList();
        await settle();
        expect(sentMethods()).toEqual(['daemon/hello']);

        hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION));
        await activation;
        await expect(call).resolves.toEqual({ profiles: [] });

        expect(sentMethods()).toEqual(['daemon/hello', 'auth/list']);
        expect(spawn).toHaveBeenCalledTimes(1);
    });

    it('holds calls during the handshake of a restart', async () => {
        fake.hello = () => Promise.resolve(helloResult(DAEMON_PROTOCOL_VERSION));
        await client.start();
        connection.sendRequest.mockClear();

        const hello = deferred<unknown>();
        fake.hello = () => hello.promise;
        const restart = client.restart().catch((e: unknown) => e);
        const call = client.authList().catch((e: unknown) => e);
        await settle();
        expect(sentMethods()).toEqual(['daemon/hello']);

        hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION + 1));
        expect(await restart).toBeInstanceOf(DaemonIncompatibleError);
        expect(await call).toBeInstanceOf(DaemonIncompatibleError);
        expect(sentMethods()).toEqual(['daemon/hello']);
    });

    it('holds calls during the handshake of a reconnect after the daemon exited', async () => {
        fake.hello = () => Promise.resolve(helloResult(DAEMON_PROTOCOL_VERSION));
        await client.start();
        const exitHandlers = daemonProcess.on.mock.calls.filter(call => call[0] === 'exit');
        (exitHandlers[exitHandlers.length - 1][1] as (code: number) => void)(1); // the daemon crashed
        connection.sendRequest.mockClear();

        const hello = deferred<unknown>();
        fake.hello = () => hello.promise;
        const first = client.authList().catch((e: unknown) => e);
        const second = client.authWho().catch((e: unknown) => e);
        await settle();
        expect(sentMethods()).toEqual(['daemon/hello']);

        hello.reject(Object.assign(new Error('Unhandled method daemon/hello'), { code: -32601 }));
        expect(await first).toBeInstanceOf(DaemonIncompatibleError);
        expect(await second).toBeInstanceOf(DaemonIncompatibleError);
        expect(sentMethods()).toEqual(['daemon/hello']);
    });

    it('a client re-created after dispose also waits for the handshake', async () => {
        client.dispose();
        client = new DaemonClient(extensionDir, log as never);
        const hello = deferred<unknown>();
        fake.hello = () => hello.promise;

        const call = client.authList().catch((e: unknown) => e);
        await settle();
        expect(sentMethods()).toEqual(['daemon/hello']);

        hello.resolve(helloResult(undefined));
        expect(await call).toBeInstanceOf(DaemonIncompatibleError);
        expect(sentMethods()).toEqual(['daemon/hello']);
    });
});

/** A fake daemon process that, like a real one, emits 'exit' (code null) shortly after it is killed. */
function killableProcess(): EventEmitter & { stdout: unknown; stdin: unknown; stderr: unknown; kill: ReturnType<typeof vi.fn> } {
    const proc = Object.assign(new EventEmitter(), {
        stdout: { on: vi.fn() }, stdin: { on: vi.fn() }, stderr: { on: vi.fn() },
        kill: vi.fn(() => { setTimeout(() => proc.emit('exit', null), 0); return true; }),
    });
    return proc;
}

describe('DaemonClient restart during a pending start-up (#2099)', () => {
    let extensionDir: string;
    let client: DaemonClient;
    let processes: Array<ReturnType<typeof killableProcess>>;
    let hellos: Array<ReturnType<typeof deferred<unknown>>>;

    beforeEach(() => {
        vi.clearAllMocks();
        extensionDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ppds-restart-'));
        fs.mkdirSync(path.join(extensionDir, 'bin'));
        makeExecutable(path.join(extensionDir, 'bin'));
        fake.allowPathFallback = undefined;
        processes = [];
        hellos = [];
        vi.mocked(spawn).mockImplementation(() => {
            const proc = killableProcess();
            processes.push(proc);
            return proc as never;
        });
        fake.hello = () => {
            const hello = deferred<unknown>();
            hellos.push(hello);
            return hello.promise;
        };
        client = new DaemonClient(extensionDir, log as never);
    });

    afterEach(() => {
        client.dispose();
        vi.mocked(spawn).mockImplementation(() => daemonProcess as never);
        fs.rmSync(extensionDir, { recursive: true, force: true });
    });

    it('drops the pending start-up and ends with a fresh daemon that passed the handshake', async () => {
        const activation = client.start().then(() => 'started', (e: unknown) => e);
        await settle();
        expect(hellos).toHaveLength(1); // the first start-up waits for daemon/hello

        const restart = client.restart().then(() => 'restarted', (e: unknown) => e);
        await settle();
        expect(processes[0].kill).toHaveBeenCalled();
        expect(spawn).toHaveBeenCalledTimes(2);

        hellos[1].resolve(helloResult(DAEMON_PROTOCOL_VERSION));

        expect(await restart).toBe('restarted');
        expect(await activation).toBe('started'); // the activation start() follows the restart
        expect(client.state).toBe('ready');
        expect(processes[1].kill).not.toHaveBeenCalled();
        expect(vscode.window.showErrorMessage).not.toHaveBeenCalled();
    });

    it('ends with the refusal when the fresh daemon is refused', async () => {
        const activation = client.start().catch((e: unknown) => e);
        await settle();

        const restart = client.restart().catch((e: unknown) => e);
        await settle();
        hellos[1].resolve(helloResult(DAEMON_PROTOCOL_VERSION - 1));

        const refusal = await restart;
        expect(refusal).toBeInstanceOf(DaemonIncompatibleError);
        expect(await activation).toBe(refusal);
        expect(client.state).toBe('error');
        expect(vscode.window.showErrorMessage).toHaveBeenCalledTimes(1);
    });

    it('a late answer and late exit of the dropped daemon leave the fresh daemon connected', async () => {
        const activation = client.start().then(() => 'started', (e: unknown) => e);
        await settle();
        processes[0].kill.mockImplementation(() => true); // this one exits only when the test says so

        const restart = client.restart();
        await settle();
        hellos[1].resolve(helloResult(DAEMON_PROTOCOL_VERSION));
        await restart;
        expect(client.state).toBe('ready');

        hellos[0].resolve(helloResult(DAEMON_PROTOCOL_VERSION)); // the dropped start-up's hello answers late
        expect(await activation).toBe('started');
        processes[0].emit('exit', null);
        await settle();

        expect(client.state).toBe('ready');
        await expect(client.authList()).resolves.toEqual({ profiles: [] });
        expect(spawn).toHaveBeenCalledTimes(2);
        expect(vscode.window.showErrorMessage).not.toHaveBeenCalled();
    });
});

describe('DaemonClient refusal is remembered', () => {
    let scratch: string;
    let extensionDir: string;
    let client: DaemonClient;

    beforeEach(() => {
        vi.clearAllMocks();
        scratch = fs.mkdtempSync(path.join(os.tmpdir(), 'ppds-refusal-'));
        extensionDir = path.join(scratch, 'ext');
        fs.mkdirSync(path.join(extensionDir, 'bin'), { recursive: true });
        makeExecutable(path.join(extensionDir, 'bin'));
        fake.allowPathFallback = undefined;
        fake.hello = () => Promise.resolve(helloResult(DAEMON_PROTOCOL_VERSION - 1));
        client = new DaemonClient(extensionDir, log as never);
    });

    afterEach(() => {
        client.dispose();
        vi.unstubAllEnvs();
        fs.rmSync(scratch, { recursive: true, force: true });
    });

    it('fails later calls at once with the same message without starting the daemon again', async () => {
        const refusal = await client.start().catch((e: unknown) => e);
        const later = await client.authList().catch((e: unknown) => e);

        expect(later).toBe(refusal);
        expect(spawn).toHaveBeenCalledTimes(1);
        expect(vscode.window.showErrorMessage).toHaveBeenCalledTimes(1);
        expect(client.state).toBe('error');
    });

    it('tries again when the binary changes', async () => {
        await client.start().catch(() => undefined);
        fs.writeFileSync(path.join(extensionDir, 'bin', `ppds${EXT}`), 'a newer build');
        fake.hello = () => Promise.resolve(helloResult(DAEMON_PROTOCOL_VERSION));

        await client.authList();

        expect(spawn).toHaveBeenCalledTimes(2);
        expect(client.state).toBe('ready');
    });

    it('tries again when only the ppds.dll beside the binary changes (a debug rebuild, #2099)', async () => {
        const assembly = path.join(extensionDir, 'bin', 'ppds.dll');
        fs.writeFileSync(assembly, 'the refused build');
        await client.start().catch(() => undefined);
        fs.writeFileSync(assembly, 'a rebuilt ppds.dll of another size');
        fake.hello = () => Promise.resolve(helloResult(DAEMON_PROTOCOL_VERSION));

        await client.authList();

        expect(spawn).toHaveBeenCalledTimes(2);
        expect(client.state).toBe('ready');
    });

    it('tries again on a restart by command', async () => {
        await client.start().catch(() => undefined);
        fake.hello = () => Promise.resolve(helloResult(DAEMON_PROTOCOL_VERSION));

        await client.restart();

        expect(spawn).toHaveBeenCalledTimes(2);
        expect(client.state).toBe('ready');
    });

    it('remembers a missing binary until the setting changes', async () => {
        client.dispose();
        const pathDir = path.join(scratch, 'path-bin');
        fs.mkdirSync(pathDir);
        makeExecutable(pathDir);
        vi.stubEnv('PATH', pathDir);
        client = new DaemonClient(path.join(scratch, 'ext-without-binary'), log as never);
        fake.hello = () => Promise.resolve(helloResult(DAEMON_PROTOCOL_VERSION));

        const refusal = await client.start().catch((e: unknown) => e);
        expect(refusal).toBeInstanceOf(DaemonStartupRefusedError);
        expect(daemonStartFailureMessage(refusal)).toBeUndefined();
        expect(await client.authList().catch((e: unknown) => e)).toBe(refusal);
        expect(vscode.window.showErrorMessage).toHaveBeenCalledTimes(1);

        fake.allowPathFallback = true;
        await client.authList();

        expect(spawn).toHaveBeenCalledTimes(1);
        expect(client.state).toBe('ready');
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

    it('says in the log when the fallback finds no ppds on PATH', async () => {
        vi.stubEnv('PATH', path.join(scratch, 'empty'));
        fake.allowPathFallback = true;
        client = new DaemonClient(path.join(scratch, 'ext-without-binary'), log as never);

        await client.start();

        expect(spawn).toHaveBeenCalledWith('ppds', ['serve'], expect.anything());
        expect(loggedInfo().some(line => line.includes('no ppds was found in any PATH directory'))).toBe(true);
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
