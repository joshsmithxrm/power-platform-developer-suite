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

/** Size and modification time by absolute path. While set, it answers the client's file checks instead of the disk. */
const fakeFiles = vi.hoisted((): { current: Map<string, { size: number; mtimeMs: number }> | undefined } => ({ current: undefined }));

vi.mock('fs', async (importOriginal) => {
    const actual = await importOriginal<typeof fs>();
    const lookUp = (file: fs.PathLike): { size: number; mtimeMs: number } => {
        const found = fakeFiles.current?.get(path.resolve(String(file)));
        if (!found) throw new Error(`ENOENT ${String(file)}`);
        return found;
    };
    return {
        ...actual,
        accessSync: (file: fs.PathLike, mode?: number) => { if (fakeFiles.current) lookUp(file); else actual.accessSync(file, mode); },
        statSync: (file: fs.PathLike) => (fakeFiles.current ? lookUp(file) : actual.statSync(file)),
    };
});

import * as vscode from 'vscode';
import { spawn } from 'child_process';
import { createMessageConnection } from 'vscode-jsonrpc/node';
import { DaemonClient, RpcTimeoutError } from '../daemonClient.js';
import {
    DAEMON_PROTOCOL_VERSION, DaemonDisposedError, DaemonIncompatibleError, DaemonStartupRefusedError,
    claimStartFailureReport, daemonStartFailureMessage, findOnPath,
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

/** One fake daemon for each spawn, with its own process, connection and daemon/hello answer. */
interface FakeStartup {
    proc: EventEmitter & { stdout: unknown; stdin: unknown; stderr: unknown; kill: ReturnType<typeof vi.fn> };
    hello: ReturnType<typeof deferred<unknown>>;
    /** The methods written to this connection, in order. */
    written: string[];
    /** Answers every request after daemon/hello, heartbeats included. */
    answer: () => Promise<unknown>;
    dispose: ReturnType<typeof vi.fn>;
}

describe('DaemonClient hands the callers of a replaced start-up to the replacement (#2099)', () => {
    let extensionDir: string;
    let client: DaemonClient;
    let startups: FakeStartup[];

    beforeEach(() => {
        vi.clearAllMocks();
        vi.useFakeTimers();
        extensionDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ppds-handoff-'));
        fs.mkdirSync(path.join(extensionDir, 'bin'));
        makeExecutable(path.join(extensionDir, 'bin'));
        fake.allowPathFallback = undefined;
        startups = [];
        vi.mocked(spawn).mockImplementation(() => {
            // These processes stay silent when killed, so every exit and error comes from the test.
            const proc = Object.assign(new EventEmitter(), {
                stdout: { on: vi.fn() }, stdin: { on: vi.fn() }, stderr: { on: vi.fn() }, kill: vi.fn(() => true),
            });
            startups.push({
                proc, hello: deferred<unknown>(), written: [], answer: () => Promise.resolve({ profiles: [] }), dispose: vi.fn(),
            });
            return proc as never;
        });
        vi.mocked(createMessageConnection).mockImplementation(() => {
            const startup = startups[startups.length - 1];
            return {
                listen: vi.fn(),
                onNotification: vi.fn(),
                dispose: startup.dispose,
                sendRequest: (method: string) => {
                    startup.written.push(method);
                    return method === 'daemon/hello' ? startup.hello.promise : startup.answer();
                },
            } as never;
        });
        client = new DaemonClient(extensionDir, log as never);
    });

    afterEach(() => {
        client.dispose();
        vi.mocked(spawn).mockImplementation(() => daemonProcess as never);
        vi.mocked(createMessageConnection).mockImplementation(() => connection as never);
        vi.useRealTimers();
        fs.rmSync(extensionDir, { recursive: true, force: true });
    });

    /** Runs the promise callbacks and timers that are due now. */
    const flush = async (): Promise<void> => { await vi.advanceTimersByTimeAsync(0); };

    it('gives every caller the replacement\'s acceptance while the dropped daemon stays silent', async () => {
        const activation = client.start();
        expect(client.start()).toBe(activation); // concurrent callers hold one promise
        const call = client.authList();

        const restart = client.restart();

        // All of this happened inside the restart call, before any callback could run.
        expect(startups).toHaveLength(2);
        expect(startups[0].dispose).toHaveBeenCalledTimes(1);
        expect(startups[0].proc.kill).toHaveBeenCalledTimes(1);
        expect(client.start()).toBe(restart);
        const callDuringRestart = client.authList();
        await flush();
        expect(startups.map(startup => startup.written)).toEqual([['daemon/hello'], ['daemon/hello']]);

        startups[1].hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION));
        await Promise.all([activation, restart]);
        await expect(call).resolves.toEqual({ profiles: [] });
        await expect(callDuringRestart).resolves.toEqual({ profiles: [] });

        expect(startups.map(startup => startup.written)).toEqual([['daemon/hello'], ['daemon/hello', 'auth/list', 'auth/list']]);
        expect(client.state).toBe('ready');
        expect(vi.getTimerCount()).toBe(1); // the heartbeat only, so the dropped start-up's timeout is gone
        expect(startups).toHaveLength(2);
        expect(startups[0].dispose).toHaveBeenCalledTimes(1);
        expect(startups[1].dispose).not.toHaveBeenCalled();
        expect(vscode.window.showErrorMessage).not.toHaveBeenCalled();
    });

    it.each([
        { outcome: 'a refusal', notifications: 1, answer: (b: FakeStartup) => b.hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION - 1)) },
        { outcome: 'a failed handshake', notifications: 0, answer: (b: FakeStartup) => b.hello.reject(new Error('boom')) },
        { outcome: 'an early exit', notifications: 0, answer: (b: FakeStartup) => b.proc.emit('exit', 1) },
    ])('gives every caller the replacement\'s failure ($outcome)', async ({ notifications, answer }) => {
        const activation = client.start().catch((e: unknown) => e);
        const call = client.authList().catch((e: unknown) => e);
        const restart = client.restart().catch((e: unknown) => e);

        answer(startups[1]);
        const failure = await restart;

        expect(failure).toBeInstanceOf(Error);
        expect(await activation).toBe(failure);
        expect(await call).toBe(failure);
        startups[0].proc.emit('exit', null);
        await flush();

        expect(client.state).toBe('error');
        expect(startups.map(startup => startup.written)).toEqual([['daemon/hello'], ['daemon/hello']]);
        expect(startups.map(startup => startup.dispose.mock.calls.length)).toEqual([1, 1]);
        expect(vi.getTimerCount()).toBe(0);
        expect(vscode.window.showErrorMessage).toHaveBeenCalledTimes(notifications);
    });

    it.each(['before', 'after'])('ignores what the dropped daemon reports %s the replacement is accepted', async (when) => {
        const lateEvents = async (): Promise<void> => {
            startups[0].proc.emit('error', new Error('late error'));
            startups[0].proc.emit('exit', null);
            startups[0].hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION - 1));
            await flush();
        };
        const activation = client.start();
        const restart = client.restart();

        if (when === 'before') {
            await lateEvents();
            expect(client.state).toBe('starting');
        }
        startups[1].hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION));
        await Promise.all([activation, restart]);
        if (when === 'after') await lateEvents();

        expect(client.state).toBe('ready');
        expect(startups).toHaveLength(2);
        expect(startups[0].dispose).toHaveBeenCalledTimes(1);
        expect(startups[1].proc.kill).not.toHaveBeenCalled();
        expect(log.error).not.toHaveBeenCalled();
        expect(vscode.window.showErrorMessage).not.toHaveBeenCalled();
    });

    it('follows a chain of restarts to the last start-up', async () => {
        const activation = client.start();
        const firstRestart = client.restart();
        const secondRestart = client.restart();

        startups[2].hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION));
        await Promise.all([activation, firstRestart, secondRestart]);

        expect(client.state).toBe('ready');
        expect(startups.map(startup => startup.dispose.mock.calls.length)).toEqual([1, 1, 0]);
    });

    it('starts another daemon only on the next request after the accepted replacement crashes', async () => {
        const activation = client.start();
        const restart = client.restart();
        startups[1].hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION));
        await Promise.all([activation, restart]);

        startups[1].proc.emit('error', new Error('kill EPERM'));
        startups[1].proc.emit('exit', 1);
        await flush();
        expect(client.state).toBe('error');
        expect(startups).toHaveLength(2);

        const call = client.authList();
        await flush();
        expect(startups).toHaveLength(3);
        expect(startups[2].written).toEqual(['daemon/hello']);

        startups[2].hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION));
        await expect(call).resolves.toEqual({ profiles: [] });
        expect(startups[2].written).toEqual(['daemon/hello', 'auth/list']);
        // The crash of the accepted daemon was shown once, and nothing after it was.
        expect(vi.mocked(vscode.window.showErrorMessage).mock.calls).toEqual([['PPDS daemon error: kill EPERM']]);
    });

    it('shows the errors of one accepted daemon process once and logs each of them', async () => {
        const started = client.start();
        startups[0].hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION));
        await started;

        startups[0].proc.emit('error', new Error('write EPIPE'));
        startups[0].proc.emit('error', new Error('kill EPERM'));
        await flush();

        expect(vi.mocked(vscode.window.showErrorMessage).mock.calls).toEqual([['PPDS daemon error: write EPIPE']]);
        expect(log.error.mock.calls).toEqual([['Daemon error: write EPIPE'], ['Daemon error: kill EPERM']]);
    });

    it.each(['accepted', 'pending'])('ignores an error that killing the %s daemon reports at once', async (phase) => {
        const started = client.start();
        if (phase === 'accepted') {
            startups[0].hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION));
            await started;
        }
        startups[0].proc.kill.mockImplementation(() => startups[0].proc.emit('error', new Error('kill EPERM')));

        const restart = client.restart();
        startups[1].hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION));
        await Promise.all([started, restart]);

        expect(startups[0].proc.kill).toHaveBeenCalledTimes(1);
        expect(client.state).toBe('ready');
        expect(vscode.window.showErrorMessage).not.toHaveBeenCalled();
    });

    it('does not count late heartbeat answers of the replaced daemon for the fresh one', async () => {
        const started = client.start();
        const latePings: Array<ReturnType<typeof deferred<unknown>>> = [];
        startups[0].answer = () => {
            const ping = deferred<unknown>();
            latePings.push(ping);
            return ping.promise;
        };
        startups[0].hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION));
        await started;
        await vi.advanceTimersByTimeAsync(4 * 30_000);
        expect(latePings).toHaveLength(4);

        const restart = client.restart();
        startups[1].answer = () => Promise.reject(new Error('no answer'));
        startups[1].hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION));
        await restart;

        // Three late failures would have been enough to kill the fresh daemon.
        for (const ping of latePings.slice(0, 3)) ping.reject(new Error('late'));
        await flush();
        expect(client.state).toBe('ready');
        expect(log.warn).not.toHaveBeenCalled();
        expect(startups[1].proc.kill).not.toHaveBeenCalled();

        // A late success must not reset the fresh daemon's own failures either.
        await vi.advanceTimersByTimeAsync(2 * 30_000);
        latePings[3].resolve({ profiles: [] });
        await flush();
        expect(client.state).toBe('ready');
        await vi.advanceTimersByTimeAsync(30_000);
        expect(log.warn).toHaveBeenCalledWith(expect.stringContaining('Heartbeat failed (3/3)'));
        expect(client.state).toBe('error');
        expect(startups[1].proc.kill).toHaveBeenCalledTimes(1);
    });

    it('counts a heartbeat that a closed connection refuses at once as failed', async () => {
        const started = client.start();
        startups[0].answer = () => { throw new Error('Connection is closed.'); };
        startups[0].hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION));
        await started;

        await vi.advanceTimersByTimeAsync(30_000);
        expect(log.warn).toHaveBeenCalledWith(expect.stringContaining('Heartbeat failed (1/3)'));
        expect(client.state).toBe('ready');

        await vi.advanceTimersByTimeAsync(2 * 30_000);
        expect(client.state).toBe('error');
        expect(startups[0].proc.kill).toHaveBeenCalledTimes(1);
        expect(vi.getTimerCount()).toBe(0);
    });

    it('ends a start-up once when its connection fails at once and its process then reports an error and exits', async () => {
        vi.mocked(createMessageConnection).mockImplementationOnce(() => { throw new Error('write failed'); });

        const failure = await client.start().catch((e: unknown) => e);
        startups[0].proc.emit('error', new Error('late error'));
        startups[0].proc.emit('exit', 1);
        await flush();

        expect((failure as Error).message).toBe('write failed');
        expect(client.state).toBe('error');
        expect(log.error).not.toHaveBeenCalled();
        expect(vscode.window.showErrorMessage).not.toHaveBeenCalled();
        expect(startups).toHaveLength(1);
        expect(vi.getTimerCount()).toBe(0);
    });

    it('ends a pending start-up silently for every caller when the client is disposed', async () => {
        const activation = client.start().catch((e: unknown) => e);
        const call = client.authList().catch((e: unknown) => e);

        client.dispose();

        const ended = await activation;
        expect(ended).toBeInstanceOf(DaemonDisposedError);
        expect(await call).toBe(ended);
        expect(daemonStartFailureMessage(ended)).toBeUndefined();
        expect(claimStartFailureReport(ended)).toBe(false);
        await flush();
        expect(vi.getTimerCount()).toBe(0);
        expect(startups[0].dispose).toHaveBeenCalledTimes(1);
        expect(startups[0].proc.kill).toHaveBeenCalledTimes(1);

        startups[0].proc.emit('error', new Error('late error'));
        startups[0].proc.emit('exit', null);
        startups[0].hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION - 1));
        await vi.advanceTimersByTimeAsync(30_000);

        expect(client.state).toBe('stopped');
        expect(log.error).not.toHaveBeenCalled();
        expect(vscode.window.showErrorMessage).not.toHaveBeenCalled();

        await expect(client.start()).rejects.toBeInstanceOf(DaemonDisposedError);
        expect(client.state).toBe('stopped');
        expect(startups).toHaveLength(1);
    });

    it('ends the callers of a replaced start-up too when the client is disposed during the restart', async () => {
        const activation = client.start().catch((e: unknown) => e);
        const restart = client.restart().catch((e: unknown) => e);

        client.dispose();

        const ended = await restart;
        expect(ended).toBeInstanceOf(DaemonDisposedError);
        expect(await activation).toBe(ended);
        expect(startups.map(startup => startup.dispose.mock.calls.length)).toEqual([1, 1]);
        expect(vi.getTimerCount()).toBe(0);
        expect(vscode.window.showErrorMessage).not.toHaveBeenCalled();
    });

    /** What a promise has come to so far, readable at any point of the fake clock. */
    interface Tracked { state: 'pending' | 'resolved' | 'rejected'; value: unknown }

    function track(promise: Promise<unknown>): Tracked {
        const tracked: Tracked = { state: 'pending', value: undefined };
        promise.then(
            (value) => { tracked.state = 'resolved'; tracked.value = value; },
            (err: unknown) => { tracked.state = 'rejected'; tracked.value = err; });
        return tracked;
    }

    const states = (...all: Tracked[]): string[] => all.map(tracked => tracked.state);

    const written = (): string[][] => startups.map(startup => startup.written);

    describe.each(['request', 'activation'])('time limit of a waiting call, first start-up begun by the %s', (lead) => {
        const unhandled = vi.fn();

        beforeEach(() => {
            unhandled.mockClear();
            process.on('unhandledRejection', unhandled);
        });

        afterEach(async () => {
            await flush();
            process.off('unhandledRejection', unhandled);
            expect(unhandled).not.toHaveBeenCalled();
        });

        /** Makes the call and the activation start() at 0s. The one named by `lead` begins the start-up and the other joins it. */
        function begin(): { activation: Tracked; call: Tracked } {
            if (lead === 'request') {
                const call = track(client.authList());
                return { call, activation: track(client.start()) };
            }
            const activation = track(client.start());
            return { activation, call: track(client.authList()) };
        }

        it('adopts a replacement accepted after the call\'s own 15s', async () => {
            const { activation, call } = begin();
            await vi.advanceTimersByTimeAsync(14_000);
            const restart = track(client.restart());

            await vi.advanceTimersByTimeAsync(1_000);
            expect(states(activation, call, restart)).toEqual(['pending', 'pending', 'pending']);
            expect(vi.getTimerCount()).toBe(1); // the replacement's start-up timeout

            await vi.advanceTimersByTimeAsync(1_000);
            expect(written()).toEqual([['daemon/hello'], ['daemon/hello']]);
            startups[1].hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION));
            await flush();

            expect(states(activation, call, restart)).toEqual(['resolved', 'resolved', 'resolved']);
            expect(call.value).toEqual({ profiles: [] });
            expect(written()).toEqual([['daemon/hello'], ['daemon/hello', 'auth/list']]);
            expect(spawn).toHaveBeenCalledTimes(2);
            expect(vi.getTimerCount()).toBe(1); // the heartbeat
            client.dispose();
            expect(vi.getTimerCount()).toBe(0);
        });

        it('adopts a replacement refused after the call\'s own 15s', async () => {
            const { activation, call } = begin();
            await vi.advanceTimersByTimeAsync(14_000);
            const restart = track(client.restart());

            await vi.advanceTimersByTimeAsync(2_000);
            expect(states(activation, call, restart)).toEqual(['pending', 'pending', 'pending']);
            startups[1].hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION - 1));
            await flush();

            expect(states(activation, call, restart)).toEqual(['rejected', 'rejected', 'rejected']);
            expect(restart.value).toBeInstanceOf(DaemonIncompatibleError);
            expect(activation.value).toBe(restart.value);
            expect(call.value).toBe(restart.value);
            expect(written()).toEqual([['daemon/hello'], ['daemon/hello']]);
            expect(spawn).toHaveBeenCalledTimes(2);
            expect(vi.getTimerCount()).toBe(0);
        });

        it('ends with the start-up timeout of a silent replacement, 30s after the restart', async () => {
            const { activation, call } = begin();
            await vi.advanceTimersByTimeAsync(14_000);
            const restart = track(client.restart());

            for (const step of [1_000, 15_000, 13_999]) { // to 15s, 30s and 43.999s
                await vi.advanceTimersByTimeAsync(step);
                expect(states(activation, call, restart)).toEqual(['pending', 'pending', 'pending']);
            }
            await vi.advanceTimersByTimeAsync(1);

            expect(states(activation, call, restart)).toEqual(['rejected', 'rejected', 'rejected']);
            expect((restart.value as Error).message).toBe('Daemon startup timed out after 30s');
            expect(activation.value).toBe(restart.value);
            expect(call.value).toBe(restart.value);
            expect(written()).toEqual([['daemon/hello'], ['daemon/hello']]);
            expect(spawn).toHaveBeenCalledTimes(2);
            expect(vi.getTimerCount()).toBe(0);
        });

        it('lifts the limit inside a restart at 14,999ms', async () => {
            const { activation, call } = begin();
            await vi.advanceTimersByTimeAsync(14_999);
            expect(vi.getTimerCount()).toBe(2); // the start-up timeout and the call's limit

            const restart = track(client.restart());
            expect(vi.getTimerCount()).toBe(1); // the replacement's start-up timeout

            await vi.advanceTimersByTimeAsync(1);
            expect(states(activation, call, restart)).toEqual(['pending', 'pending', 'pending']);
            startups[1].hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION));
            await flush();

            expect(states(activation, call, restart)).toEqual(['resolved', 'resolved', 'resolved']);
            expect(written()).toEqual([['daemon/hello'], ['daemon/hello', 'auth/list']]);
            expect(spawn).toHaveBeenCalledTimes(2);
        });

        it('lifts the limit again for every restart, also for a call that joined the replacement', async () => {
            const { activation, call } = begin();
            await vi.advanceTimersByTimeAsync(14_000);
            const firstRestart = track(client.restart());
            const later = track(client.authList());
            await vi.advanceTimersByTimeAsync(14_000);
            const secondRestart = track(client.restart());

            await vi.advanceTimersByTimeAsync(16_000); // to 44s, when the first replacement would have timed out
            expect(states(activation, call, firstRestart, later, secondRestart)).toEqual(Array(5).fill('pending'));
            startups[2].hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION));
            await flush();

            expect(states(activation, call, firstRestart, later, secondRestart)).toEqual(Array(5).fill('resolved'));
            expect(written()).toEqual([['daemon/hello'], ['daemon/hello'], ['daemon/hello', 'auth/list', 'auth/list']]);
            expect(spawn).toHaveBeenCalledTimes(3);
            expect(vi.getTimerCount()).toBe(1); // the heartbeat
        });

        it('leaves no timer when the client is disposed after the call\'s own 15s', async () => {
            const { activation, call } = begin();
            await vi.advanceTimersByTimeAsync(14_000);
            const restart = track(client.restart());
            const later = track(client.authList());
            await vi.advanceTimersByTimeAsync(2_000);
            expect(states(activation, call, restart, later)).toEqual(Array(4).fill('pending'));

            client.dispose();
            await flush();

            expect(vi.getTimerCount()).toBe(0);
            expect(states(activation, call, restart, later)).toEqual(Array(4).fill('rejected'));
            expect(restart.value).toBeInstanceOf(DaemonDisposedError);
            for (const other of [activation, call, later]) expect(other.value).toBe(restart.value);
            expect(written()).toEqual([['daemon/hello'], ['daemon/hello']]);
            expect(spawn).toHaveBeenCalledTimes(2);
            expect(client.state).toBe('stopped');
        });

        it('keeps the 15s limit without a restart', async () => {
            const { activation, call } = begin();
            await vi.advanceTimersByTimeAsync(14_999);
            expect(call.state).toBe('pending');
            await vi.advanceTimersByTimeAsync(1);

            expect(call.state).toBe('rejected');
            expect(call.value).toBeInstanceOf(RpcTimeoutError);
            expect((call.value as Error).message).toBe('ensureConnected timed out after 15000ms');
            expect(activation.state).toBe('pending');
            expect(vi.getTimerCount()).toBe(1); // the start-up timeout

            await vi.advanceTimersByTimeAsync(15_000);
            expect(activation.state).toBe('rejected');
            expect((activation.value as Error).message).toBe('Daemon startup timed out after 30s');
            expect(written()).toEqual([['daemon/hello']]);
            expect(spawn).toHaveBeenCalledTimes(1);
            expect(vi.getTimerCount()).toBe(0);
        });

        it('keeps a timeout that came before the restart', async () => {
            const { activation, call } = begin();
            await vi.advanceTimersByTimeAsync(15_000);
            const restart = track(client.restart());
            startups[1].hello.resolve(helloResult(DAEMON_PROTOCOL_VERSION));
            await flush();

            expect(call.state).toBe('rejected');
            expect(call.value).toBeInstanceOf(RpcTimeoutError);
            expect(states(activation, restart)).toEqual(['resolved', 'resolved']);
            expect(written()).toEqual([['daemon/hello'], ['daemon/hello']]); // the call that timed out is never sent
            expect(spawn).toHaveBeenCalledTimes(2);
            expect(vi.getTimerCount()).toBe(1); // the heartbeat
        });

        it('gives a call made after the restart its own 15s limit', async () => {
            const { activation } = begin();
            await vi.advanceTimersByTimeAsync(14_000);
            const restart = track(client.restart());
            const later = track(client.authList());

            await vi.advanceTimersByTimeAsync(14_999);
            expect(later.state).toBe('pending');
            await vi.advanceTimersByTimeAsync(1);

            expect(later.state).toBe('rejected');
            expect(later.value).toBeInstanceOf(RpcTimeoutError);
            expect(states(activation, restart)).toEqual(['pending', 'pending']);
            expect(vi.getTimerCount()).toBe(1); // the replacement's start-up timeout

            await vi.advanceTimersByTimeAsync(15_000);
            expect(states(activation, restart)).toEqual(['rejected', 'rejected']);
            expect(written()).toEqual([['daemon/hello'], ['daemon/hello']]);
            expect(spawn).toHaveBeenCalledTimes(2);
            expect(vi.getTimerCount()).toBe(0);
        });
    });
});

describe('DaemonClient remembers the refusal of a ppds from a relative PATH entry (#2099)', () => {
    const selected = path.join('tools', `ppds${EXT}`);
    const assembly = path.resolve('tools', 'ppds.dll');
    let files: Map<string, { size: number; mtimeMs: number }>;
    let client: DaemonClient;

    beforeEach(() => {
        vi.clearAllMocks();
        files = new Map([
            [path.resolve(selected), { size: 10, mtimeMs: 1 }],
            [assembly, { size: 20, mtimeMs: 1 }],
        ]);
        fakeFiles.current = files;
        vi.stubEnv('PATH', 'tools');
        fake.allowPathFallback = true;
        fake.hello = () => Promise.resolve(helloResult(DAEMON_PROTOCOL_VERSION - 1));
        client = new DaemonClient(path.resolve('ext-without-binary'), log as never);
    });

    afterEach(() => {
        client.dispose();
        fakeFiles.current = undefined;
        vi.unstubAllEnvs();
    });

    it('keeps the refusal while the files are unchanged', async () => {
        const refusal = await client.start().catch((e: unknown) => e);

        expect(refusal).toBeInstanceOf(DaemonIncompatibleError);
        expect(await client.authList().catch((e: unknown) => e)).toBe(refusal);
        expect(spawn).toHaveBeenCalledTimes(1);
    });

    it.each([
        { change: 'is rebuilt', apply: () => { files.set(assembly, { size: 20, mtimeMs: 2 }); } },
        { change: 'is removed', apply: () => { files.delete(assembly); } },
    ])('tries the same executable again when the ppds.dll beside it $change', async ({ apply }) => {
        await client.start().catch(() => undefined);
        apply();
        fake.hello = () => Promise.resolve(helloResult(DAEMON_PROTOCOL_VERSION));

        await client.authList();

        expect(client.state).toBe('ready');
        // The executable is still started by the path the PATH entry gave, not by the resolved one.
        expect(vi.mocked(spawn).mock.calls.map(call => call[0])).toEqual([selected, selected]);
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

describe('DaemonClient ties a refusal to the selected binary only (#2099)', () => {
    /** The places a ppds can be, in the order the extension looks at them. The last three are on PATH. */
    const PLACES = ['bundle', 'debug', 'earlier', 'match', 'later'] as const;
    type Place = typeof PLACES[number];

    let scratch: string;
    let tempRoot: string;
    let dirs: Record<Place, string>;
    let client: DaemonClient;

    beforeEach(() => {
        vi.clearAllMocks();
        scratch = fs.mkdtempSync(path.join(os.tmpdir(), 'ppds-selected-'));
        dirs = {
            bundle: path.join(scratch, 'ext', 'bin'),
            debug: path.join(scratch, 'PPDS.Cli', 'bin', 'Debug', 'net8.0'),
            earlier: path.join(scratch, 'path-earlier'),
            match: path.join(scratch, 'path-match'),
            later: path.join(scratch, 'path-later'),
        };
        for (const place of PLACES) fs.mkdirSync(dirs[place], { recursive: true });
        // The copies of a debug build go to a directory of this test's own.
        tempRoot = path.join(scratch, 'temp');
        fs.mkdirSync(tempRoot);
        for (const name of ['TEMP', 'TMP', 'TMPDIR']) vi.stubEnv(name, tempRoot);
        vi.stubEnv('PATH', [dirs.earlier, dirs.match, dirs.later].join(path.delimiter));
        fake.allowPathFallback = true;
        fake.hello = () => Promise.resolve(helloResult(DAEMON_PROTOCOL_VERSION - 1));
        client = new DaemonClient(path.join(scratch, 'ext'), log as never);
    });

    afterEach(() => {
        client.dispose();
        fakeFiles.current = undefined;
        vi.unstubAllEnvs();
        fs.rmSync(scratch, { recursive: true, force: true });
    });

    const executable = (place: Place): string => path.join(dirs[place], `ppds${EXT}`);
    const assembly = (place: Place): string => path.join(dirs[place], 'ppds.dll');

    function install(...places: Place[]): void {
        for (const place of places) {
            makeExecutable(dirs[place]);
            fs.writeFileSync(assembly(place), 'dll');
        }
    }

    const attempt = (): Promise<unknown> => client.authList().catch((e: unknown) => e);

    it.each<{ selected: Place; present: Place[] }>([
        { selected: 'bundle', present: ['bundle', 'debug', 'match', 'later'] },
        { selected: 'debug', present: ['debug', 'match', 'later'] },
        { selected: 'match', present: ['match', 'later'] },
    ])('keeps the refusal of the $selected binary while only other files change', async ({ selected, present }) => {
        install(...present);
        const refusal = await attempt();
        expect(refusal).toBeInstanceOf(DaemonIncompatibleError);

        for (const other of PLACES.filter(place => place !== selected)) {
            // Where no executable is present, this is a ppds.dll on its own, which nothing could start.
            fs.writeFileSync(assembly(other), `a rebuilt ppds.dll in ${other}`);
            if (present.includes(other)) fs.writeFileSync(executable(other), 'a newer build');
            expect(await attempt()).toBe(refusal);
        }
        expect(spawn).toHaveBeenCalledTimes(1);
        expect(vscode.window.showErrorMessage).toHaveBeenCalledTimes(1);

        fs.writeFileSync(assembly(selected), 'the rebuilt ppds.dll of the selected binary');
        fake.hello = () => Promise.resolve(helloResult(DAEMON_PROTOCOL_VERSION));
        await client.authList();
        expect(spawn).toHaveBeenCalledTimes(2);
        expect(client.state).toBe('ready');
    });

    it.each<{ change: string; present: Place[]; apply: () => void }>([
        { change: 'the bundled binary appears before a match on PATH', present: ['match'], apply: () => { install('bundle'); } },
        { change: 'a debug build appears before a match on PATH', present: ['match'], apply: () => { install('debug'); } },
        { change: 'an earlier match on PATH appears', present: ['match'], apply: () => { install('earlier'); } },
        { change: 'the bundled binary appears before a debug build', present: ['debug'], apply: () => { install('bundle'); } },
        { change: 'a match on PATH appears where there was none', present: [], apply: () => { install('match'); } },
        { change: 'the bundled binary is removed', present: ['bundle', 'match'], apply: () => { fs.rmSync(executable('bundle')); } },
        { change: 'the bundled binary has another time', present: ['bundle'], apply: () => { fs.utimesSync(executable('bundle'), 1, 1); } },
        { change: 'the setting is turned off', present: ['bundle'], apply: () => { fake.allowPathFallback = false; } },
    ])('tries again exactly once when $change', async ({ present, apply }) => {
        install(...present);
        const refusal = await attempt();
        expect(await attempt()).toBe(refusal);
        expect(spawn).toHaveBeenCalledTimes(1);

        apply();
        const next = await attempt();
        expect(next).toBeInstanceOf(DaemonIncompatibleError);
        expect(next).not.toBe(refusal);
        expect(await attempt()).toBe(next);
        expect(spawn).toHaveBeenCalledTimes(2);
    });

    it.each([
        { next: 'the ppds on PATH is refused', allow: true, launches: 1 },
        { next: 'the PATH fallback is off', allow: false, launches: 0 },
    ])('does not copy an unchanged debug build again after the copy failed and $next', async ({ allow, launches }) => {
        // The client sees a debug build whose directory is not on the disk, so every copy of it fails.
        const debugDir = path.join(scratch, 'missing', 'PPDS.Cli', 'bin', 'Debug', 'net8.0');
        const files = new Map([
            [path.join(debugDir, `ppds${EXT}`), { size: 10, mtimeMs: 1 }],
            [path.join(debugDir, 'ppds.dll'), { size: 20, mtimeMs: 1 }],
            [executable('match'), { size: 10, mtimeMs: 1 }],
            [assembly('match'), { size: 20, mtimeMs: 1 }],
        ]);
        fakeFiles.current = files;
        fake.allowPathFallback = allow;
        client.dispose();
        client = new DaemonClient(path.join(scratch, 'missing', 'ext'), log as never);
        /** Returns the number of copies begun since the last call. */
        const copies = (): number => {
            const found = fs.readdirSync(tempRoot);
            for (const name of found) fs.rmSync(path.join(tempRoot, name), { recursive: true, force: true });
            return found.length;
        };

        const refusal = await attempt();
        expect(refusal).toBeInstanceOf(DaemonStartupRefusedError);
        expect(copies()).toBe(1);
        for (let i = 0; i < 3; i++) expect(await attempt()).toBe(refusal);
        expect(copies()).toBe(0);
        expect(spawn).toHaveBeenCalledTimes(launches);

        files.set(path.join(debugDir, 'ppds.dll'), { size: 20, mtimeMs: 2 });
        const next = await attempt();
        expect(next).toBeInstanceOf(DaemonStartupRefusedError);
        expect(next).not.toBe(refusal);
        expect(copies()).toBe(1);
        expect(await attempt()).toBe(next);
        expect(copies()).toBe(0);
        expect(spawn).toHaveBeenCalledTimes(2 * launches);
    });

    it.each([
        { refused: 'the ppds on PATH', allow: true, launches: 1 },
        { refused: 'a start without the PATH fallback', allow: false, launches: 0 },
    ])('keeps the refusal of $refused while a debug build that could not be copied is removed and comes back unchanged', async ({ allow, launches }) => {
        // As above, the debug build exists only in the fake file checks, so every copy of it fails.
        const debugDir = path.join(scratch, 'missing', 'PPDS.Cli', 'bin', 'Debug', 'net8.0');
        const debugBuild: Array<[string, { size: number; mtimeMs: number }]> = [
            [path.join(debugDir, `ppds${EXT}`), { size: 10, mtimeMs: 1 }],
            [path.join(debugDir, 'ppds.dll'), { size: 20, mtimeMs: 1 }],
        ];
        const files = new Map<string, { size: number; mtimeMs: number }>([
            ...debugBuild,
            [executable('match'), { size: 10, mtimeMs: 1 }],
            [assembly('match'), { size: 20, mtimeMs: 1 }],
        ]);
        fakeFiles.current = files;
        fake.allowPathFallback = allow;
        client.dispose();
        client = new DaemonClient(path.join(scratch, 'missing', 'ext'), log as never);
        /** The directories of the copies begun. A failed copy stays until the next start-up. */
        const copyDirs = (): string[] => fs.readdirSync(tempRoot);

        const refusal = await attempt();
        expect(refusal).toBeInstanceOf(DaemonStartupRefusedError);
        // The one failed copy is removed here, so any directory found later is a new copy.
        expect(copyDirs()).toHaveLength(1);
        for (const name of copyDirs()) fs.rmSync(path.join(tempRoot, name), { recursive: true, force: true });

        for (let round = 0; round < 2; round++) {
            for (const [file] of debugBuild) files.delete(file);
            expect(await attempt()).toBe(refusal);
            expect(copyDirs()).toEqual([]);

            for (const [file, stat] of debugBuild) files.set(file, stat);
            expect(await attempt()).toBe(refusal);
            expect(copyDirs()).toEqual([]);
        }
        expect(spawn).toHaveBeenCalledTimes(launches);
        expect(vscode.window.showErrorMessage).toHaveBeenCalledTimes(1);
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
        fakeFiles.current = undefined;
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

    it.each([
        { entry: 'tools', selected: path.join('tools', `ppds${EXT}`) },
        { entry: '.', selected: `ppds${EXT}` }, // on Unix the same name as the fallback for no match
    ])('logs the full path of a ppds found through the relative PATH entry "$entry"', async ({ entry, selected }) => {
        fakeFiles.current = new Map([[path.resolve(selected), { size: 10, mtimeMs: 1 }]]);
        vi.stubEnv('PATH', entry);
        fake.allowPathFallback = true;
        client = new DaemonClient(path.join(scratch, 'ext-without-binary'), log as never);

        await client.start();

        expect(spawn).toHaveBeenCalledWith(selected, ['serve'], expect.anything());
        expect(loggedInfo()).toContain(`Starting ppds serve daemon from the PATH binary: ${path.resolve(selected)}`);
        expect(loggedInfo().some(line => line.includes('no ppds was found in any PATH directory'))).toBe(false);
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
