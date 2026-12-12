import { EventEmitter } from 'events';
import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';
import { PassThrough } from 'stream';

import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

// What DaemonClient does with its requests when the output of the daemon ends (#2099). The process is a fake with
// in-memory streams, and vscode-jsonrpc is the real one, because its delayed decoding and dispatch matter here.

vi.mock('vscode', () => ({
    window: { showErrorMessage: vi.fn() },
    workspace: { getConfiguration: () => ({ get: (_key: string, fallback: unknown) => fallback }) },
    EventEmitter: class { event = vi.fn(); fire = vi.fn(); dispose = vi.fn(); },
}));

vi.mock('child_process', () => ({ spawn: vi.fn() }));

import { spawn } from 'child_process';
import { DaemonClient } from '../daemonClient.js';
import { DAEMON_PROTOCOL_VERSION, DaemonDisposedError, DaemonIncompatibleError } from '../daemonProtocol.js';

const log = {
    trace: vi.fn(), debug: vi.fn(), info: vi.fn(), warn: vi.fn(), error: vi.fn(),
    append: vi.fn(), appendLine: vi.fn(), clear: vi.fn(), show: vi.fn(), hide: vi.fn(), dispose: vi.fn(), replace: vi.fn(),
};

/** The code vscode-jsonrpc gives a request whose connection was disposed before a reply came. */
const PENDING_RESPONSE_REJECTED = -32097;

const WHO = { index: 0, name: 'Zoë' };
const LIST = { profiles: [] };
const DEVICE_CODE = { userCode: 'ABC', verificationUrl: 'https://example.test', message: 'Sign in' };

function frame(message: object): string {
    const body = JSON.stringify({ jsonrpc: '2.0', ...message });
    return `Content-Length: ${Buffer.byteLength(body)}\r\n\r\n${body}`;
}

const deviceCode = (): string => frame({ method: 'auth/deviceCode', params: DEVICE_CODE });

class FakeDaemon extends EventEmitter {
    readonly stdout = new PassThrough();
    readonly stdin = new PassThrough();
    readonly stderr = new PassThrough();
    readonly kill = vi.fn(() => true);
    private written = '';

    constructor() {
        super();
        this.stdin.on('data', (chunk: Buffer) => { this.written += chunk.toString(); });
    }

    /** Every request written to this daemon so far, in order. */
    requests(): Array<{ id: number; method: string }> {
        return this.written.split(/Content-Length: \d+\r\n\r\n/).filter(body => body)
            .map(body => JSON.parse(body) as { id: number; method: string });
    }

    methods(): string[] { return this.requests().map(request => request.method); }

    /** The framed reply to the one request for `method`. */
    reply(method: string, result: unknown): string {
        const request = this.requests().find(candidate => candidate.method === method);
        if (!request) throw new Error(`No request for ${method}`);
        return frame({ id: request.id, result });
    }
}

const turn = (): Promise<void> => new Promise(resolve => { setImmediate(resolve); });

/** Runs event loop turns until `condition` holds, and fails when it does not after very many. */
async function until(condition: () => boolean): Promise<void> {
    for (let i = 0; i < 2_000; i++) {
        if (condition()) return;
        await turn();
    }
    throw new Error('The expected state was not reached');
}

/** Runs many more turns than the messages of a test need, to show that nothing else happens. */
async function settle(): Promise<void> {
    for (let i = 0; i < 100; i++) await turn();
}

interface Tracked { settled: boolean; value?: unknown; error?: unknown }

function track(promise: Promise<unknown>): Tracked {
    const tracked: Tracked = { settled: false };
    promise.then(
        (value) => { tracked.settled = true; tracked.value = value; },
        (error: unknown) => { tracked.settled = true; tracked.error = error; });
    return tracked;
}

describe('DaemonClient requests when the daemon output ends (#2099)', () => {
    let extensionDir: string;
    let client: DaemonClient;
    let daemons: FakeDaemon[];

    beforeEach(() => {
        vi.clearAllMocks();
        extensionDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ppds-close-'));
        fs.mkdirSync(path.join(extensionDir, 'bin'));
        const binary = path.join(extensionDir, 'bin', `ppds${process.platform === 'win32' ? '.exe' : ''}`);
        fs.writeFileSync(binary, '');
        fs.chmodSync(binary, 0o755);
        daemons = [];
        vi.mocked(spawn).mockImplementation(() => {
            const daemon = new FakeDaemon();
            daemons.push(daemon);
            return daemon as never;
        });
        client = new DaemonClient(extensionDir, log as never);
    });

    afterEach(() => {
        client.dispose();
        fs.rmSync(extensionDir, { recursive: true, force: true });
    });

    /** Answers the daemon/hello of a daemon that was just started. */
    async function accept(daemon: FakeDaemon): Promise<void> {
        await until(() => daemon.requests().length === 1);
        daemon.stdout.write(daemon.reply('daemon/hello', {
            protocolVersion: DAEMON_PROTOCOL_VERSION, capabilities: [], daemonVersion: '9.9.9-test',
        }));
        await until(() => client.state === 'ready');
    }

    async function connect(): Promise<FakeDaemon> {
        const started = client.start();
        await accept(daemons[0]);
        await started;
        return daemons[0];
    }

    /** Connects and sends three requests, none of them answered yet. */
    async function connectWithRequests(): Promise<{ daemon: FakeDaemon; list: Tracked; who: Tracked; envWho: Tracked }> {
        const daemon = await connect();
        const list = track(client.authList());
        const who = track(client.authWho());
        const envWho = track(client.envWho());
        await until(() => daemon.requests().length === 4);
        return { daemon, list, who, envWho };
    }

    const lost = { settled: true, error: { code: PENDING_RESPONSE_REJECTED } };

    const SENT = ['daemon/hello', 'auth/list', 'auth/who', 'env/who'];

    describe.each([{ exit: 'before' }, { exit: 'after' }])('process exit $exit the output ends', ({ exit }) => {
        /** Writes the last output of the daemon and ends it, with the exit of the process on one side of that. */
        async function crash(daemon: FakeDaemon, output: string): Promise<void> {
            if (exit === 'before') daemon.emit('exit', 1, null);
            daemon.stdout.end(output);
            if (exit === 'after') {
                await until(() => client.state === 'error');
                daemon.emit('exit', 1, null);
            }
        }

        it('delivers every buffered reply and rejects only the request without one', async () => {
            const onDeviceCode = vi.fn();
            const { daemon, list, who, envWho } = await connectWithRequests();
            client.onDeviceCode(onDeviceCode);

            await crash(daemon, [
                deviceCode(), deviceCode(), daemon.reply('auth/list', LIST), deviceCode(), daemon.reply('auth/who', WHO), deviceCode(),
            ].join(''));
            await until(() => envWho.settled);

            expect(list).toEqual({ settled: true, value: LIST });
            expect(who).toEqual({ settled: true, value: WHO });
            expect(envWho).toMatchObject(lost);
            expect(onDeviceCode.mock.calls).toEqual(Array(4).fill([DEVICE_CODE]));

            await settle();
            expect(daemon.methods()).toEqual(SENT); // nothing was sent again
            expect(daemons).toHaveLength(1); // and no daemon was started without a request
            expect(client.state).toBe('error');
            expect(client.isReady()).toBe(false);
        });

        it('rejects every request when nothing was buffered', async () => {
            const { daemon, list, who, envWho } = await connectWithRequests();

            await crash(daemon, '');
            await until(() => list.settled && who.settled && envWho.settled);

            for (const request of [list, who, envWho]) expect(request).toMatchObject(lost);
            await settle();
            expect(daemon.methods()).toEqual(SENT);
            expect(daemons).toHaveLength(1);
        });

        it('rejects the request whose reply was cut short', async () => {
            const { daemon, list, who, envWho } = await connectWithRequests();

            await crash(daemon, daemon.reply('auth/list', LIST) + daemon.reply('auth/who', WHO).slice(0, -5));
            await until(() => list.settled && who.settled && envWho.settled);

            expect(list).toEqual({ settled: true, value: LIST });
            expect(who).toMatchObject(lost);
            expect(envWho).toMatchObject(lost);
        });

        it('does not wait for more because of duplicate, unknown or unreadable messages', async () => {
            const { daemon, list, who, envWho } = await connectWithRequests();
            const reply = daemon.reply('auth/list', LIST);

            await crash(daemon, [
                reply, reply, frame({ id: 9_999, result: {} }), frame({ id: null, result: {} }),
                'X-Noise: 1\r\n\r\n', 'Content-Length: 3\r\n\r\n{,}', reply, daemon.reply('auth/who', WHO), 'Content-Le',
            ].join(''));
            await until(() => envWho.settled);

            expect(list).toEqual({ settled: true, value: LIST });
            expect(who).toEqual({ settled: true, value: WHO });
            expect(envWho).toMatchObject(lost);
        });
    });

    it('reads a reply that arrives one byte at a time', async () => {
        const daemon = await connect();
        const who = track(client.authWho());
        await until(() => daemon.requests().length === 2);

        for (const byte of Buffer.from(daemon.reply('auth/who', WHO))) daemon.stdout.write(Buffer.from([byte]));
        await until(() => who.settled);

        expect(who).toEqual({ settled: true, value: WHO });
        expect(client.state).toBe('ready');
    });

    it('keeps waiting for replies after the exit until the output ends', async () => {
        const { daemon, list, who, envWho } = await connectWithRequests();

        daemon.emit('exit', 1, null);
        await settle();
        expect([list.settled, who.settled, envWho.settled]).toEqual([false, false, false]);

        daemon.stdout.end(daemon.reply('env/who', { connectedAs: 'someone' }));
        await until(() => list.settled && who.settled && envWho.settled);
        expect(envWho).toEqual({ settled: true, value: { connectedAs: 'someone' } });
        expect(list).toMatchObject(lost);
        expect(who).toMatchObject(lost);
    });

    it('leaves a newer connection alone when the output of the old daemon ends late', async () => {
        const first = await connect();
        const old = track(client.envWho());
        await until(() => first.requests().length === 2);
        first.emit('exit', 1, null);

        const next = track(client.authList());
        await until(() => daemons.length === 2);
        const second = daemons[1];
        await accept(second);
        await until(() => second.requests().length === 2);

        first.stdout.end();
        await until(() => old.settled);
        await settle();

        expect(old).toMatchObject(lost);
        expect(next.settled).toBe(false);
        expect(client.state).toBe('ready');
        second.stdout.write(second.reply('auth/list', LIST));
        await until(() => next.settled);
        expect(next).toEqual({ settled: true, value: LIST });
        expect(second.methods()).toEqual(['daemon/hello', 'auth/list']); // the lost request was not sent to it
        expect(second.kill).not.toHaveBeenCalled();
        expect(daemons).toHaveLength(2);
    });

    it('replaces a daemon that closed its output without exiting on the next request only', async () => {
        const first = await connect();
        first.stdout.end();
        await until(() => client.state === 'error');
        await settle();
        expect(daemons).toHaveLength(1);
        expect(first.kill).not.toHaveBeenCalled();

        const next = track(client.authList());
        await until(() => daemons.length === 2);
        expect(first.kill).toHaveBeenCalledTimes(1);
        await accept(daemons[1]);
        first.emit('exit', null, 'SIGTERM');
        await until(() => daemons[1].requests().length === 2);
        daemons[1].stdout.write(daemons[1].reply('auth/list', LIST));
        await until(() => next.settled);

        expect(next).toEqual({ settled: true, value: LIST });
        expect(client.state).toBe('ready');
        expect(daemons).toHaveLength(2);
    });

    it('still reports the exit when the output ends during the start-up', async () => {
        const started = track(client.start());
        await until(() => daemons[0].requests().length === 1);

        daemons[0].stdout.end();
        await settle();
        expect(started.settled).toBe(false);

        daemons[0].emit('exit', 1, null);
        await until(() => started.settled);
        expect((started.error as Error).message).toBe('Daemon exited during startup with code 1');
        expect(client.state).toBe('error');
    });

    it('does not accept a daemon whose output ended before its hello was read', async () => {
        const started = track(client.start());
        const list = track(client.authList());
        await until(() => daemons[0].requests().length === 1);

        daemons[0].stdout.end(daemons[0].reply('daemon/hello', {
            protocolVersion: DAEMON_PROTOCOL_VERSION, capabilities: [], daemonVersion: '9.9.9-test',
        }));
        await settle();
        expect([started.settled, list.settled]).toEqual([false, false]);
        expect(client.isReady()).toBe(false);

        daemons[0].emit('exit', 1, null);
        await until(() => started.settled && list.settled);
        expect((started.error as Error).message).toBe('Daemon exited during startup with code 1');
        expect(list.error).toBe(started.error);
        expect(daemons[0].methods()).toEqual(['daemon/hello']);
        expect(daemons).toHaveLength(1);
    });

    it('still refuses a daemon whose output ended right after an incompatible hello', async () => {
        const started = track(client.start());
        await until(() => daemons[0].requests().length === 1);

        daemons[0].stdout.end(daemons[0].reply('daemon/hello', {
            protocolVersion: DAEMON_PROTOCOL_VERSION - 1, capabilities: [], daemonVersion: '9.9.9-test',
        }));
        await until(() => started.settled);

        expect(started.error).toBeInstanceOf(DaemonIncompatibleError);
        expect(client.state).toBe('error');
    });

    it('takes a daemon out of use as soon as its output closes, before its last reply is delivered', async () => {
        const daemon = await connect();
        const who = track(client.authWho());
        await until(() => daemon.requests().length === 2);
        const seen: unknown[] = [];
        daemon.stdout.on('close', () => { seen.push(client.isReady(), client.state, who.settled); });

        daemon.stdout.end(daemon.reply('auth/who', WHO));
        await until(() => who.settled);

        expect(seen).toEqual([false, 'error', false]);
        expect(who).toEqual({ settled: true, value: WHO });
    });

    it('sends a call chained to a buffered reply to the replacement when the output closes without an exit', async () => {
        const first = await connect();
        const unanswered = track(client.authList());
        const who = client.authWho();
        const chained = track(who.then(() => client.envWho()));
        await until(() => first.requests().length === 3);

        first.stdout.end(first.reply('auth/who', WHO));
        await until(() => daemons.length === 2 || chained.settled);
        expect(chained.settled).toBe(false);
        const second = daemons[1];
        await accept(second);
        await until(() => second.requests().length === 2);
        second.stdout.write(second.reply('env/who', { connectedAs: 'someone' }));
        await until(() => chained.settled && unanswered.settled);

        await expect(who).resolves.toEqual(WHO);
        expect(chained).toEqual({ settled: true, value: { connectedAs: 'someone' } });
        expect(unanswered).toMatchObject(lost);
        expect(first.methods()).toEqual(['daemon/hello', 'auth/list', 'auth/who']);
        expect(second.methods()).toEqual(['daemon/hello', 'env/who']); // the lost request was not sent to it
        expect(client.state).toBe('ready');
        expect(daemons).toHaveLength(2);
    });

    it.each([
        { when: 'its output closed', die: (daemon: FakeDaemon) => { daemon.stdout.end(); } },
        { when: 'its exit with the output still open', die: (daemon: FakeDaemon) => { daemon.emit('exit', 1, null); } },
    ])('ends the requests of a dead daemon when the client is disposed after $when', async ({ die }) => {
        const daemon = await connect();
        const who = track(client.authWho());
        await until(() => daemon.requests().length === 2);
        // The exit is reported at once and the close a little later, and the client is disposed right after either.
        daemon.once('exit', () => { client.dispose(); });
        daemon.stdout.once('close', () => { client.dispose(); });

        die(daemon);
        await until(() => who.settled);
        await settle();

        expect(who).toMatchObject(lost);
        expect(client.state).toBe('stopped');
        await expect(client.envWho()).rejects.toBeInstanceOf(DaemonDisposedError);
        expect(daemons).toHaveLength(1);
    });

    describe('heartbeat', () => {
        const HEARTBEAT_MS = 30_000;

        // Only the heartbeat runs on the fake clock. The streams and vscode-jsonrpc keep the real one.
        beforeEach(() => { vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] }); });

        afterEach(() => {
            client.dispose();
            vi.useRealTimers();
        });

        it('sends nothing to a daemon whose output closed while its last reply is delivered', async () => {
            const daemon = await connect();
            const beat = track(client.authWho().then(() => { vi.advanceTimersByTime(HEARTBEAT_MS); }));
            await until(() => daemon.requests().length === 2);

            daemon.stdout.end(daemon.reply('auth/who', WHO));
            await until(() => beat.settled);
            await settle();

            expect(beat).toEqual({ settled: true, value: undefined });
            expect(vi.getTimerCount()).toBe(0);
            expect(daemon.methods()).toEqual(['daemon/hello', 'auth/who']);
            expect(daemons).toHaveLength(1);
        });

        it('keeps the requests and the heartbeat of the replacement when the old daemon exits late', async () => {
            const first = await connect();
            first.stdout.end();
            await until(() => client.state === 'error');
            const next = track(client.envWho());
            await until(() => daemons.length === 2);
            const second = daemons[1];
            await accept(second);
            await until(() => second.requests().length === 2);

            first.emit('exit', 1, null);
            await settle();
            expect(client.state).toBe('ready');
            expect(next.settled).toBe(false);

            vi.advanceTimersByTime(HEARTBEAT_MS);
            await until(() => second.requests().length === 3);
            expect(second.methods()).toEqual(['daemon/hello', 'env/who', 'auth/list']);
            expect(first.methods()).toEqual(['daemon/hello']);

            second.stdout.write(second.reply('env/who', { connectedAs: 'someone' }));
            await until(() => next.settled);
            expect(next).toEqual({ settled: true, value: { connectedAs: 'someone' } });
        });
    });
});
