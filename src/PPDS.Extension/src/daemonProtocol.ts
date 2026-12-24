import * as path from 'path';

/**
 * The daemon RPC protocol version this extension speaks. It must equal `RpcMethodHandler.DaemonProtocolVersion`
 * in `src/PPDS.Cli/Commands/Serve/Handlers/RpcMethodHandler.Hello.cs`; raise both together. The rule is in
 * `docs/design/daemon-protocol.md`, "Protocol version and handshake".
 */
export const DAEMON_PROTOCOL_VERSION = 4;

/**
 * Setting (under `ppds.`) that lets the extension start a `ppds` found on PATH when neither the bundled binary nor
 * a development build is present. Off by default: an unknown `ppds` on PATH may be any version.
 */
export const ALLOW_PATH_FALLBACK_SETTING = 'daemon.allowPathFallback';

/** JSON-RPC "method not found": a daemon that predates `daemon/hello`. */
const METHOD_NOT_FOUND = -32601;

/** The daemon's error code when it refuses this extension's protocol version. */
const PROTOCOL_MISMATCH_CODE = 'Operation.ProtocolMismatch';

/** Where the daemon binary came from; logged at start-up so the log names the binary that was started. */
export type DaemonBinarySource = 'bundled' | 'debug build' | 'PATH';

export interface DaemonBinary {
    readonly path: string;
    readonly source: DaemonBinarySource;
    /** True when no PATH directory has a ppds, so `path` is only a name. A match under the PATH entry `.` can be that same name. */
    readonly notFound?: boolean;
}

/** What a compatible daemon reported in `daemon/hello`. */
export interface DaemonHello {
    readonly protocolVersion: number;
    readonly capabilities: readonly string[];
    readonly daemonVersion: string;
}

/**
 * The extension refused to start or use a daemon: no usable binary, or one on another protocol version. The
 * daemon client has already shown the message, and it remembers the refusal until the binary or the setting
 * changes or the daemon is restarted by command.
 */
export class DaemonStartupRefusedError extends Error {
    constructor(message: string) {
        super(message);
        this.name = 'DaemonStartupRefusedError';
    }
}

/** The daemon cannot be used with this extension; the message says what to update. */
export class DaemonIncompatibleError extends DaemonStartupRefusedError {
    constructor(message: string) {
        super(message);
        this.name = 'DaemonIncompatibleError';
    }
}

/** The daemon client was disposed, which also ends a start-up still in flight. This is never shown as a failure. */
export class DaemonDisposedError extends Error {
    constructor() {
        super('DaemonClient is disposed');
        this.name = 'DaemonDisposedError';
    }
}

/**
 * The notification to show when starting the daemon at activation fails, or `undefined` when the failure is a
 * refusal the daemon client has already shown, so the user sees one notification, not two. A start-up ended by
 * disposal has no message either.
 */
export function daemonStartFailureMessage(err: unknown): string | undefined {
    if (err instanceof DaemonStartupRefusedError || err instanceof DaemonDisposedError) return undefined;
    return `PPDS daemon failed to start: ${err instanceof Error ? err.message : String(err)}`;
}

/** The start-up failures already shown. Every caller of a start-up gets the same error object, so it identifies the start-up. */
const reportedStartFailures = new WeakSet<object>();

/**
 * Claims the one notification of a failed start-up for the caller. Returns false when the daemon client,
 * activation or the restart command has already shown this failure, or when the start-up ended by disposal.
 */
export function claimStartFailureReport(err: unknown): boolean {
    if (err instanceof DaemonDisposedError) return false;
    if (typeof err !== 'object' || err === null) return true;
    if (reportedStartFailures.has(err)) return false;
    reportedStartFailures.add(err);
    return true;
}

/**
 * The protocol rule, kept in one place: the daemon is accepted only when it reports exactly this extension's
 * protocol version. A lower, higher or missing version refuses the whole connection.
 */
function isDaemonProtocolAccepted(protocolVersion: unknown): protocolVersion is number {
    return protocolVersion === DAEMON_PROTOCOL_VERSION;
}

/**
 * Checks a `daemon/hello` result. Returns the hello when the protocol is accepted; otherwise throws
 * {@link DaemonIncompatibleError} with a message that says which side to update.
 */
export function checkDaemonHello(result: unknown, binary: DaemonBinary): DaemonHello {
    const hello = (result && typeof result === 'object' ? result : {}) as Partial<Record<keyof DaemonHello, unknown>>;
    const daemonVersion = typeof hello.daemonVersion === 'string' ? hello.daemonVersion : 'unknown version';
    const protocolVersion = hello.protocolVersion;

    if (isDaemonProtocolAccepted(protocolVersion)) {
        return {
            protocolVersion,
            capabilities: Array.isArray(hello.capabilities) ? hello.capabilities.filter((c): c is string => typeof c === 'string') : [],
            daemonVersion,
        };
    }

    if (typeof protocolVersion !== 'number') {
        throw new DaemonIncompatibleError(missingProtocolMessage(binary));
    }

    const where = describeBinary(binary);
    throw new DaemonIncompatibleError(protocolVersion < DAEMON_PROTOCOL_VERSION
        ? `The PPDS daemon ${where} (${daemonVersion}) speaks protocol ${protocolVersion}, older than the protocol ${DAEMON_PROTOCOL_VERSION} this extension needs. Update the daemon to the version that ships with this extension.`
        : `The PPDS daemon ${where} (${daemonVersion}) speaks protocol ${protocolVersion}, newer than the protocol ${DAEMON_PROTOCOL_VERSION} this extension speaks. Update the PPDS extension.`);
}

/**
 * Turns a failed `daemon/hello` request into {@link DaemonIncompatibleError} when it means the protocols differ:
 * the daemon has no such method (it predates the handshake) or it refused this extension's version. Any other
 * failure is returned unchanged.
 */
export function classifyDaemonHelloError(err: unknown, binary: DaemonBinary): unknown {
    const error = err as { code?: unknown; data?: unknown; message?: unknown } | null;
    if (error?.code === METHOD_NOT_FOUND) {
        return new DaemonIncompatibleError(missingProtocolMessage(binary));
    }
    const data = error?.data as { code?: unknown; message?: unknown } | undefined;
    if (data?.code === PROTOCOL_MISMATCH_CODE) {
        const daemonMessage = typeof data.message === 'string' ? data.message : String(error?.message ?? '');
        return new DaemonIncompatibleError(`The PPDS daemon ${describeBinary(binary)} refused this extension: ${daemonMessage}`);
    }
    return err;
}

function missingProtocolMessage(binary: DaemonBinary): string {
    return `The PPDS daemon ${describeBinary(binary)} does not report a protocol version, so it is older than this extension. Update the daemon to the version that ships with this extension.`;
}

function describeBinary(binary: DaemonBinary): string {
    return `(${binary.source}: ${binary.path})`;
}

/**
 * Finds `binaryName` in the directories of `envPath`, returning the first executable match or `undefined`.
 * Used only when {@link ALLOW_PATH_FALLBACK_SETTING} is on, so the log can name the binary actually started.
 */
export function findOnPath(
    binaryName: string,
    envPath: string | undefined,
    isExecutable: (candidate: string) => boolean,
): string | undefined {
    for (const dir of (envPath ?? '').split(path.delimiter)) {
        if (!dir) continue;
        const candidate = path.join(dir, binaryName);
        if (isExecutable(candidate)) return candidate;
    }
    return undefined;
}

const HEADER_END = '\r\n\r\n';
const CONTENT_LENGTH = /(?:^|\r\n)content-length:[ \t]*(\d+)[ \t]*(?:\r\n|$)/i;

/** Encodes one JSON-RPC message as it goes over the daemon's stdio. */
export function encodeFrame(message: object): Buffer {
    const body = Buffer.from(JSON.stringify(message));
    return Buffer.concat([Buffer.from(`Content-Length: ${body.length}${HEADER_END}`), body]);
}

/**
 * Cuts daemon output into whole frames, each passed on only when its last byte is there. A frame that a crash cut
 * short is never passed on, so it cannot swallow what is written after it. A header block without a length is
 * skipped.
 */
export class FrameSplitter {
    private header: Buffer = Buffer.alloc(0);
    private frame: Buffer[] = [];
    /** The number of body bytes still to come, or `undefined` while a header is read. */
    private missing: number | undefined;

    /** Takes the next bytes and returns the bytes of every frame they complete, in order. */
    push(chunk: Buffer): Buffer[] {
        const complete: Buffer[] = [];
        let rest = chunk;
        while (rest.length > 0) {
            if (this.missing === undefined) {
                const text: Buffer = this.header.length > 0 ? Buffer.concat([this.header, rest]) : rest;
                const end = text.indexOf(HEADER_END);
                if (end === -1) {
                    this.header = text;
                    break;
                }
                this.header = Buffer.alloc(0);
                rest = text.subarray(end + HEADER_END.length);
                const length = CONTENT_LENGTH.exec(text.toString('latin1', 0, end))?.[1];
                if (length === undefined) continue;
                this.missing = Number(length);
                this.frame = [Buffer.from(`Content-Length: ${length}${HEADER_END}`)];
            }
            const part = rest.subarray(0, this.missing);
            this.frame.push(part);
            this.missing -= part.length;
            rest = rest.subarray(part.length);
            if (this.missing === 0) {
                for (const piece of this.frame) complete.push(piece);
                this.frame = [];
                this.missing = undefined;
            }
        }
        return complete;
    }
}
