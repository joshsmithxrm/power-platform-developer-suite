import * as path from 'path';
import * as os from 'os';
import * as fs from 'fs';
import { spawn, ChildProcess } from 'child_process';
import { randomUUID } from 'crypto';
import { PassThrough, type Readable } from 'stream';

import * as vscode from 'vscode';
import {
    createMessageConnection,
    MessageConnection,
    StreamMessageReader,
    StreamMessageWriter,
    CancellationToken,
    RequestType,
    ParameterStructures,
} from 'vscode-jsonrpc/node';

import type {
    AuthListResponse,
    AuthWhoResponse,
    AuthSelectResponse,
    EnvListResponse,
    EnvSelectResponse,
    EnvConfigGetResponse,
    EnvConfigSetResponse,
    EnvConfigRemoveResponse,
    EnvWhoResponse,
    QueryResultResponse,
    QueryCompleteResponse,
    QueryValidateResponse,
    QueryHistoryListResponse,
    QueryHistoryDeleteResponse,
    QueryExportResponse,
    QueryExplainResponse,
    ProfileCreateResponse,
    ProfileDeleteResponse,
    ProfileRenameResponse,
    ProfilesInvalidateResponse,
    SolutionsListResponse,
    SolutionComponentsResponse,
    MetadataEntitiesResponse,
    MetadataEntityResponse,
    MetadataGlobalOptionSetsResponse,
    MetadataGlobalOptionSetDetailResponse,
    ImportJobsListResponse,
    ImportJobsGetResponse,
    PluginTracesListResponse,
    PluginTracesGetResponse,
    PluginTracesTimelineResponse,
    PluginTracesDeleteResponse,
    PluginTracesTraceLevelResponse,
    PluginTracesSetTraceLevelResponse,
    TraceFilterDto,
    ConnectionReferencesListResponse,
    ConnectionReferencesGetResponse,
    ConnectionReferencesAnalyzeResponse,
    ConnectionsListResponse,
    EnvironmentVariablesListResponse,
    EnvironmentVariablesGetResponse,
    EnvironmentVariablesSetResponse,
    EnvironmentVariablesSyncDeploymentSettingsResponse,
    WebResourceInfoDto,
    WebResourceDetailDto,
    MetadataAuthoringResult,
    MetadataDeleteResult,
} from './types.js';
import {
    ALLOW_PATH_FALLBACK_SETTING,
    DAEMON_PROTOCOL_VERSION,
    DaemonDisposedError,
    DaemonStartupRefusedError,
    FrameSplitter,
    checkDaemonHello,
    claimStartFailureReport,
    classifyDaemonHelloError,
    encodeFrame,
    findOnPath,
    type DaemonBinary,
    type DaemonHello,
} from './daemonProtocol.js';

// Re-export AuthWhoResponse for profileCommands.ts convenience
export type { AuthWhoResponse } from './types.js';

// ── Plugins panel response types ─────────────────────────────────────────────
// NOTE: Only types consumed outside this file are exported. The rest are internal
// DTOs used only as return types for DaemonClient methods. Per knip audit (v1.0),
// keeping them non-exported prevents drift between the RPC handler (C#) and
// never-imported copies in downstream code. See G3 DTO drift check.

interface PluginsListResponse {
    assemblies: PluginAssemblyInfoDto[];
    packages: PluginPackageInfoDto[];
    serviceEndpoints: ServiceEndpointDto[];
    customApis: CustomApiDto[];
    dataSources: DataSourceDto[];
}
interface PluginPackageInfoDto { id?: string; name: string; uniqueName?: string; version?: string; assemblies: PluginAssemblyInfoDto[] }
export interface PluginAssemblyInfoDto { id?: string; name: string; version?: string; publicKeyToken?: string; types: PluginTypeInfoDto[] }
interface PluginTypeInfoDto { id?: string; typeName: string; steps: PluginStepInfoDto[] }
interface PluginStepInfoDto { id?: string; name: string; message: string; entity: string; stage: string; mode: string; executionOrder: number; filteringAttributes?: string; isEnabled: boolean; description?: string }
interface PluginsGetResponse {
    type: string;
    assembly?: Record<string, unknown>;
    package?: Record<string, unknown>;
    pluginType?: Record<string, unknown>;
    step?: Record<string, unknown>;
    image?: Record<string, unknown>;
}
interface PluginsMessagesResponse { messages: string[] }
interface PluginsEntityAttributesResponse { attributes: AttributeInfoDto[] }
interface AttributeInfoDto { logicalName: string; displayName: string; attributeType: string }
interface PluginsToggleStepResponse { success: boolean }
interface PluginsRegisterResponse { id: string }
interface PluginsUpdateResponse { success: boolean }
interface PluginsUnregisterResponse { deletedCount: number }
interface PluginsDownloadResponse { content: string; fileName: string }

// ── Service endpoints response types ─────────────────────────────────────────

interface ServiceEndpointsListResponse { endpoints: ServiceEndpointDto[] }
interface ServiceEndpointDto {
    id: string;
    name: string;
    description?: string;
    contractType: string;
    isWebhook: boolean;
    url?: string;
    namespaceAddress?: string;
    path?: string;
    authType: string;
    messageFormat?: string;
    userClaim?: string;
    isManaged: boolean;
}
interface ServiceEndpointsGetResponse { endpoint: ServiceEndpointDto }
interface ServiceEndpointsRegisterResponse { id: string }

// ── Custom API response types ─────────────────────────────────────────────────

interface CustomApisListResponse { apis: CustomApiDto[] }
interface CustomApiDto {
    id: string;
    uniqueName: string;
    displayName: string;
    name?: string;
    description?: string;
    pluginTypeId?: string;
    pluginTypeName?: string;
    bindingType: string;
    boundEntity?: string;
    allowedProcessingStepType: string;
    isFunction: boolean;
    isPrivate: boolean;
    executePrivilegeName?: string;
    isManaged: boolean;
    requestParameters: CustomApiParameterDto[];
    responseProperties: CustomApiParameterDto[];
}
interface CustomApiParameterDto {
    id: string;
    uniqueName: string;
    displayName: string;
    name?: string;
    description?: string;
    type: string;
    logicalEntityName?: string;
    isOptional: boolean;
    isManaged: boolean;
}
interface CustomApisGetResponse { api: CustomApiDto }
interface CustomApisRegisterResponse { id: string }

// ── Data provider response types ──────────────────────────────────────────────

interface DataProvidersListResponse { providers: DataProviderDto[] }
interface DataProviderDto {
    id: string;
    name: string;
    dataSourceId?: string;
    dataSourceName?: string;
    retrievePlugin?: string;
    retrieveMultiplePlugin?: string;
    createPlugin?: string;
    updatePlugin?: string;
    deletePlugin?: string;
    isManaged: boolean;
}
interface DataSourcesListResponse { dataSources: DataSourceDto[] }
interface DataSourceDto {
    id: string;
    name: string;
}

/**
 * Which record an assembly or package upload goes to: one existing record by its id (the record the user
 * selected; the daemon never looks it up by name), or a name the daemon resolves or creates.
 */
export type PluginUploadTarget = { id: string } | { name: string };

function uploadTargetParams(target: PluginUploadTarget): Record<string, string> {
    return 'id' in target ? { id: target.id } : { name: target.name };
}

export type DaemonState = 'stopped' | 'starting' | 'ready' | 'error' | 'reconnecting';

export class RpcTimeoutError extends Error {
    constructor(label: string, timeoutMs: number) {
        super(`${label} timed out after ${timeoutMs}ms`);
        this.name = 'RpcTimeoutError';
    }
}

/** `onTimer` receives the timer, so its owner can clear it early and leave only `promise` to settle the result. */
export function withRpcTimeout<T>(
    promise: Promise<T>,
    timeoutMs: number,
    label: string,
    onTimer?: (timer: ReturnType<typeof setTimeout>) => void
): Promise<T> {
    let timer: ReturnType<typeof setTimeout>;
    const timeoutPromise = new Promise<never>((_, reject) => {
        timer = setTimeout(() => reject(new RpcTimeoutError(label, timeoutMs)), timeoutMs);
        onTimer?.(timer);
    });
    return Promise.race([promise, timeoutPromise]).finally(() => clearTimeout(timer!));
}

/**
 * Client for communicating with the ppds serve daemon via JSON-RPC.
 *
 * All RPC methods call ensureConnected() first, which starts the daemon
 * process if it is not already running. If the daemon dies, the next RPC
 * call will automatically restart it (auto-reconnect).
 */
/** Maps daemon stderr log-level tags to LogOutputChannel method names. */
const DAEMON_LOG_LEVELS: Record<string, 'trace' | 'debug' | 'info' | 'warn' | 'error'> = {
    TRC: 'trace',
    DBG: 'debug',
    INF: 'info',
    WRN: 'warn',
    ERR: 'error',
    CRT: 'error',
};

const DAEMON_LOG_LEVEL_RE = /\]\s+\[(TRC|DBG|INF|WRN|ERR|CRT)\]/;

/** Parses the log level from a daemon stderr line. Returns 'warn' for unrecognized formats. */
export function parseDaemonLogLevel(line: string): 'trace' | 'debug' | 'info' | 'warn' | 'error' {
    const match = DAEMON_LOG_LEVEL_RE.exec(line);
    return match ? DAEMON_LOG_LEVELS[match[1]] : 'warn';
}

// RequestTypes with positional parameter encoding for DTO-based RPC methods.
// StreamJsonRpc binds positional params (JSON array) to a single DTO parameter,
// but vscode-jsonrpc defaults to named params (JSON object) which StreamJsonRpc
// interprets as individual method arguments. These force positional encoding.
// RequestType<Params, Result, Error> with positional encoding for DTO-based methods
const RPC_QUERY_SQL = new RequestType<Record<string, unknown>, QueryResultResponse, void>('query/sql', ParameterStructures.byPosition);
const RPC_QUERY_FETCH = new RequestType<Record<string, unknown>, QueryResultResponse, void>('query/fetch', ParameterStructures.byPosition);
const RPC_QUERY_COMPLETE = new RequestType<Record<string, unknown>, QueryCompleteResponse, void>('query/complete', ParameterStructures.byPosition);
const RPC_QUERY_VALIDATE = new RequestType<Record<string, unknown>, QueryValidateResponse, void>('query/validate', ParameterStructures.byPosition);
const RPC_QUERY_HISTORY_LIST = new RequestType<Record<string, unknown>, QueryHistoryListResponse, void>('query/history/list', ParameterStructures.byPosition);
const RPC_QUERY_HISTORY_DELETE = new RequestType<Record<string, unknown>, QueryHistoryDeleteResponse, void>('query/history/delete', ParameterStructures.byPosition);
const RPC_QUERY_EXPORT = new RequestType<Record<string, unknown>, QueryExportResponse, void>('query/export', ParameterStructures.byPosition);
const RPC_QUERY_EXPLAIN = new RequestType<Record<string, unknown>, QueryExplainResponse, void>('query/explain', ParameterStructures.byPosition);

/** File name of the ppds CLI binary on this platform. */
const PPDS_BINARY_NAME = `ppds${process.platform === 'win32' ? '.exe' : ''}`;

/** File name of the CLI's managed assembly, which sits beside the ppds executable (apphost) in a build. */
const PPDS_ASSEMBLY_NAME = 'ppds.dll';

function isExecutableFile(candidate: string): boolean {
    try {
        fs.accessSync(candidate, fs.constants.X_OK);
        return true;
    } catch {
        return false;
    }
}

/**
 * The path, size and modification time of a ppds executable and of the `ppds.dll` beside it, also when one of them
 * is missing. A debug build can change only the DLL and leave the apphost untouched (#2099).
 */
function binaryState(executable: string): string {
    const files = [executable, path.join(path.dirname(executable), PPDS_ASSEMBLY_NAME)];
    return JSON.stringify(files.map(file => {
        try {
            const stat = fs.statSync(file);
            return [file, stat.size, stat.mtimeMs];
        } catch {
            return [file, null];
        }
    }));
}

/** The `ppds.daemon.allowPathFallback` setting (application scope: user settings only). */
function isPathFallbackAllowed(): boolean {
    return vscode.workspace.getConfiguration('ppds').get<boolean>(ALLOW_PATH_FALLBACK_SETTING, false);
}

/** The start-up log line: names the source and full path, or says no ppds was found on PATH. */
function describeStart(binary: DaemonBinary): string {
    // A relative PATH entry gives a relative match, which spawn() starts against this process's working directory.
    return binary.notFound
        ? `Starting ppds serve daemon from PATH: no ppds was found in any PATH directory, so the name "${binary.path}" is left to the operating system`
        : `Starting ppds serve daemon from the ${binary.source} binary: ${path.resolve(binary.path)}`;
}

/**
 * Relays the whole frames of a daemon's stdout and, once stdout has closed, adds a last notification named
 * `endMethod`. JSON-RPC decodes and dispatches messages in order, each some time after its bytes arrived, so that
 * notification is handled only after every reply the daemon wrote (#2099).
 */
function relayUntilClosed(stdout: Readable, endMethod: string): PassThrough {
    const relay = new PassThrough();
    const splitter = new FrameSplitter();
    stdout.on('data', (chunk: Buffer) => {
        for (const bytes of splitter.push(chunk)) relay.write(bytes);
    });
    // A read error is followed by 'close', which ends the relay.
    stdout.on('error', () => undefined);
    stdout.on('close', () => { relay.end(encodeFrame({ jsonrpc: '2.0', method: endMethod })); });
    return relay;
}

/** A temp directory this client created for one start-up of a debug build. */
interface ShadowCopy {
    readonly dir: string;
    /** True from the spawn of the process that runs from this directory until that process has exited. */
    inUse: boolean;
}

/**
 * One start-up of the daemon, a new object for each generation, with the process and connection it owns. Its
 * first result closes it, and whatever its process or handshake reports after that is ignored. A start-up that
 * {@link DaemonClient.restart} replaced is closed at once and its callers get the replacement's outcome (#2099).
 */
class StartupAttempt {
    /** The one promise that every caller of this start-up waits for. */
    readonly outcome: Promise<void>;
    process?: ChildProcess;
    connection?: MessageConnection;
    timeout?: ReturnType<typeof setTimeout>;
    /** What this start-up selected (see {@link DaemonClient.binaryFingerprint}), remembered when it is refused. */
    fingerprint = '';
    /** The state of a debug build that could not be copied, so the start-up went on without it. */
    skippedDebug?: string;
    /** The copy of the debug build made for this start-up, also when copying failed part way. */
    shadowCopy?: ShadowCopy;
    /** True once the process closed its standard output, after which no further reply can arrive. */
    outputEnded = false;
    /** True once an error of the accepted process has been shown, so one process is reported once. */
    processErrorReported = false;
    private resolveOutcome!: (replacement: Promise<void> | undefined) => void;
    private rejectOutcome!: (err: unknown) => void;
    private _open = true;
    private _superseded = false;
    /** The timers of the callers in {@link waitFor}. Clearing one that already fired or was cleared does nothing. */
    private readonly waitTimers: Array<ReturnType<typeof setTimeout>> = [];

    constructor() {
        this.outcome = new Promise<void>((resolve, reject) => {
            this.resolveOutcome = resolve;
            this.rejectOutcome = reject;
        });
    }

    /** True until the start-up is accepted, has failed, is replaced or is ended by disposal. */
    isOpen(): boolean { return this._open; }

    /** Claims the start-up's single result and stops its timer. Returns false when it was already claimed. */
    close(): boolean {
        if (!this._open) return false;
        this._open = false;
        clearTimeout(this.timeout);
        return true;
    }

    succeed(): void { this.resolveOutcome(undefined); }

    fail(err: unknown): void { this.rejectOutcome(err); }

    /**
     * Waits for the outcome, at most `timeoutMs` while this start-up is the current one. Once it is superseded
     * that limit no longer applies, and the start-up timeout of the replacement bounds the wait (#2099).
     */
    waitFor(timeoutMs: number, label: string): Promise<void> {
        if (this._superseded) return this.outcome;
        return withRpcTimeout(this.outcome, timeoutMs, label, timer => { this.waitTimers.push(timer); });
    }

    /** Marks the start-up as replaced and lifts the time limit of every caller still in {@link waitFor}. */
    supersede(): void {
        this._superseded = true;
        for (const timer of this.waitTimers) clearTimeout(timer);
    }

    /** Hands the callers on to the start-up that replaced this one. */
    follow(replacement: Promise<void>): void { this.resolveOutcome(replacement); }
}

export class DaemonClient implements vscode.Disposable {
    private static readonly STARTUP_TIMEOUT_MS = 30_000;
    private static readonly CONNECT_TIMEOUT_MS = 15_000;

    private process: ChildProcess | null = null;
    private connection: MessageConnection | null = null;
    /** The start-up in flight, if any (see {@link StartupAttempt}). */
    private startup: StartupAttempt | null = null;
    /** Connections of daemons that died, kept only to deliver the replies already written (see {@link retireConnection}). */
    private readonly draining = new Set<MessageConnection>();
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    private pendingNotificationHandlers: Array<{ method: string; handler: (...args: any[]) => void }> = [];
    private _disposed = false;
    private _state: DaemonState = 'stopped';
    private _heartbeatTimer: ReturnType<typeof setInterval> | undefined;
    private _heartbeatFailures = 0;
    private static readonly HEARTBEAT_INTERVAL_MS = 30_000;
    private static readonly HEARTBEAT_MAX_FAILURES = 3;

    private readonly _onDidChangeState = new vscode.EventEmitter<DaemonState>();
    readonly onDidChangeState = this._onDidChangeState.event;

    private readonly _onDidReconnect = new vscode.EventEmitter<void>();
    readonly onDidReconnect = this._onDidReconnect.event;

    private extensionPath: string;
    /** Every shadow copy of a debug build not yet removed (debug mode only). Nothing else is ever removed. */
    private readonly shadowCopies = new Set<ShadowCopy>();
    /** The last refused start-up and the selection it applies to (see {@link refuseStartup}). */
    private _refusal: { fingerprint: string; skippedDebug: string | undefined; error: Error } | undefined;

    constructor(extensionPath: string, private readonly log: vscode.LogOutputChannel) {
        this.extensionPath = extensionPath;
    }

    private setState(state: DaemonState): void {
        if (this._state === state) return;
        this._state = state;
        this._onDidChangeState.fire(state);
    }

    get state(): DaemonState { return this._state; }

    /**
     * Resolves the ppds CLI binary to start.
     * Resolution order:
     *   1. Bundled binary in extension/bin/ (marketplace install)
     *   2. Debug build output from src/PPDS.Cli/ (F5 development)
     *   3. `ppds` on PATH, only when `ppds.daemon.allowPathFallback` is on
     * Throws when none applies, naming the setting. A debug build that cannot be copied is passed over, and
     * `attempt` then records its state, so a refusal of what comes after it is not retried for the same build.
     */
    private resolvePpdsPath(attempt: StartupAttempt): DaemonBinary {
        // 1. Bundled binary (marketplace / bundle-cli.js output)
        const bundledPath = this.bundledBinaryPath();
        if (isExecutableFile(bundledPath)) {
            return { path: bundledPath, source: 'bundled' };
        }

        // 2. Debug build output (F5 development — extensionPath is src/PPDS.Extension/)
        //    Shadow-copy to a temp directory so dotnet build can overwrite the originals
        //    while the daemon holds locks on the copies.
        const debugDir = this.debugBuildDir();
        const debugBinary = path.join(debugDir, PPDS_BINARY_NAME);
        if (isExecutableFile(debugBinary)) {
            const debugState = binaryState(debugBinary); // read before the copy, so a later change is noticed
            try {
                const shadowDir = this.shadowCopyDebugBuild(attempt, debugDir);
                const shadowBinary = path.join(shadowDir, PPDS_BINARY_NAME);
                this.log.info(`Using shadow-copied debug build: ${shadowBinary} (source: ${debugDir})`);
                return { path: shadowBinary, source: 'debug build' };
            } catch {
                attempt.skippedDebug = debugState;
                attempt.fingerprint = this.fallbackFingerprint();
            }
        }

        // 3. PATH fallback, only when the user turned it on
        if (!isPathFallbackAllowed()) {
            throw new DaemonStartupRefusedError(
                `The bundled PPDS daemon was not found at ${bundledPath}. Reinstall the extension, or set ` +
                `"ppds.${ALLOW_PATH_FALLBACK_SETTING}": true in your user settings to start a ppds found on PATH.`);
        }
        const onPath = findOnPath(PPDS_BINARY_NAME, process.env.PATH, isExecutableFile);
        if (!onPath) {
            this.log.warn(`ppds.${ALLOW_PATH_FALLBACK_SETTING} is on but no ${PPDS_BINARY_NAME} was found in any PATH directory; leaving the name "ppds" to the operating system`);
        }
        return { path: onPath ?? 'ppds', source: 'PATH', notFound: !onPath };
    }

    private bundledBinaryPath(): string {
        return path.join(this.extensionPath, 'bin', PPDS_BINARY_NAME);
    }

    private debugBuildDir(): string {
        return path.join(this.extensionPath, '..', 'PPDS.Cli', 'bin', 'Debug', 'net8.0');
    }

    /**
     * Identifies, without side effects, what {@link resolvePpdsPath} would start, which is the PATH fallback
     * setting and the source and {@link binaryState} of the one binary it would select. A remembered refusal
     * applies only while this value is unchanged. A candidate that becomes available before the selected one
     * changes the value, and files that are not selected do not count (#2099). A debug build is identified by its
     * source files, and one still in the state `skippedDebug` is passed over, because copying it failed. That
     * state is not part of the value, so a refusal also stands while the skipped debug build is gone.
     */
    private binaryFingerprint(skippedDebug?: string): string {
        const bundled = this.bundledBinaryPath();
        if (isExecutableFile(bundled)) {
            return JSON.stringify([isPathFallbackAllowed(), 'bundled', binaryState(bundled)]);
        }
        const debugBinary = path.join(this.debugBuildDir(), PPDS_BINARY_NAME);
        if (!isExecutableFile(debugBinary)) return this.fallbackFingerprint();
        const debugState = binaryState(debugBinary);
        return debugState === skippedDebug
            ? this.fallbackFingerprint()
            : JSON.stringify([isPathFallbackAllowed(), 'debug build', debugState]);
    }

    /** The {@link binaryFingerprint} when neither the bundled binary nor a debug build can be started. */
    private fallbackFingerprint(): string {
        if (!isPathFallbackAllowed()) return JSON.stringify([false, 'none']);
        // A relative PATH entry gives a relative match. spawn() is given no cwd, so the operating system
        // starts that match against this process's working directory, the base path.resolve() uses.
        const onPath = findOnPath(PPDS_BINARY_NAME, process.env.PATH, isExecutableFile);
        return JSON.stringify([true, 'PATH', onPath ? binaryState(path.resolve(onPath)) : null]);
    }

    /**
     * Copies the debug build output to a new temp directory so the daemon runs from
     * copies while dotnet build can freely overwrite the originals. The directory of an earlier
     * daemon is left alone here, because Windows locks it until that process has exited (#2099).
     */
    private shadowCopyDebugBuild(attempt: StartupAttempt, sourceDir: string): string {
        const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ppds-daemon-'));
        // Tracked before anything is copied, so a partial copy is removed later too.
        const copy: ShadowCopy = { dir: tempDir, inUse: false };
        this.shadowCopies.add(copy);
        attempt.shadowCopy = copy;

        // Copy all files from the build output (shallow — no subdirectories needed)
        for (const entry of fs.readdirSync(sourceDir, { withFileTypes: true })) {
            if (entry.isFile()) {
                fs.copyFileSync(
                    path.join(sourceDir, entry.name),
                    path.join(tempDir, entry.name)
                );
            }
        }

        return tempDir;
    }

    /**
     * Removes a shadow copy that is still tracked. One that cannot be removed stays tracked, and the next
     * start-up or {@link dispose} tries again. Never throws, so it cannot change what a start-up selects.
     */
    private removeShadowCopy(copy: ShadowCopy): void {
        if (!this.shadowCopies.has(copy)) return;
        try {
            fs.rmSync(copy.dir, { recursive: true, force: true });
            this.shadowCopies.delete(copy);
        } catch {
            // Best-effort cleanup — still tracked
        }
    }

    /** Removes the shadow copy of a process that has exited or never started. */
    private releaseShadowCopy(copy: ShadowCopy | undefined): void {
        if (!copy) return;
        copy.inUse = false;
        this.removeShadowCopy(copy);
    }

    /**
     * Removes the shadow copies that no process runs from, at the end of the synchronous part of `attempt`. A copy
     * that failed during `attempt` itself is left for the next start-up or {@link dispose}.
     */
    private removeUnusedShadowCopies(attempt: StartupAttempt): void {
        const failedCopy = attempt.skippedDebug === undefined ? undefined : attempt.shadowCopy;
        for (const copy of this.shadowCopies) {
            if (!copy.inUse && copy !== failedCopy) this.removeShadowCopy(copy);
        }
    }

    /**
     * Starts the daemon process and establishes the JSON-RPC connection. Concurrent callers (and
     * {@link ensureConnected}) share one start-up: none of them returns before the daemon/hello handshake has
     * accepted the daemon, and no request is sent to a daemon before that. The callers of a start-up dropped by
     * {@link restart} get the outcome of the start-up that replaced it, and {@link dispose} ends a start-up in
     * flight with {@link DaemonDisposedError}.
     */
    start(): Promise<void> {
        if (this._disposed) return Promise.reject(new DaemonDisposedError());
        if (this.connection) {
            return Promise.resolve(); // Already running and accepted
        }
        return this.joinStartup().outcome;
    }

    /** Returns the start-up in flight, or begins one. Throws {@link DaemonDisposedError} once the client is disposed. */
    private joinStartup(): StartupAttempt {
        if (this._disposed) throw new DaemonDisposedError();
        if (this.startup) return this.startup;
        const attempt = new StartupAttempt();
        this.startup = attempt;
        this.runStartup(attempt);
        return attempt;
    }

    /**
     * Starts the process and sends daemon/hello. Every way a start-up can end badly (no usable binary, a process
     * error, an early exit, a refused or failed handshake, the timeout) goes to {@link failStartup}, where the
     * first one wins.
     */
    private runStartup(attempt: StartupAttempt): void {
        this.setState('starting');
        if (!attempt.isOpen()) return; // a state listener restarted the daemon or disposed the client

        const fail = (err: unknown): void => { this.failStartup(attempt, err); };
        try {
            // A daemon that closed its output without exiting is still held here, and this one takes its place.
            // It is stopped before the selection, so it does not stay when no binary can be started.
            const leftover = this.process;
            this.process = null;
            leftover?.kill();

            // A refused start-up is remembered while the binary and the setting are unchanged (S4 of #1729):
            // later calls fail at once with the same message instead of starting the same daemon again.
            this.throwIfRefusalRemembered();

            attempt.fingerprint = this.binaryFingerprint();
            const binary = this.resolvePpdsPath(attempt);
            this.log.info(describeStart(binary));
            const shadowCopy = binary.source === 'debug build' ? attempt.shadowCopy : undefined;

            // Spawn the daemon process
            const proc = spawn(binary.path, ['serve'], {
                stdio: ['pipe', 'pipe', 'pipe'],
                windowsHide: true, // ppds is a console program; without this Windows can give it a window
            });
            if (shadowCopy) shadowCopy.inUse = true;
            attempt.process = proc;
            this.process = proc;

            // A process whose start-up is over and that is no longer the client's was refused, replaced or
            // killed, so its late events are ignored and the start-up that replaced it is left alone. Only its own
            // shadow copy is removed then.
            proc.on('error', (err) => {
                // Without a pid the process never started, and no 'exit' follows.
                if (proc.pid === undefined) this.releaseShadowCopy(shadowCopy);
                if (!attempt.isOpen() && this.process !== proc) return;
                this.log.error(`Daemon error: ${err.message}`);
                if (attempt.isOpen()) {
                    fail(err);
                    return;
                }
                // The daemon was accepted, so no caller of the start-up is left to report this error.
                if (attempt.processErrorReported) return;
                attempt.processErrorReported = true;
                void vscode.window.showErrorMessage(`PPDS daemon error: ${err.message}`);
            });
            proc.on('exit', (code: number | null) => {
                this.releaseShadowCopy(shadowCopy);
                if (attempt.isOpen()) {
                    this.log.error(`Daemon exited during startup with code ${code}`);
                    fail(new Error(`Daemon exited during startup with code ${code}`));
                    return;
                }
                if (this.process !== proc) return;
                // The accepted daemon died, and the next request starts another (auto-reconnect). Its last replies
                // can still be on their way, so its connection is left to endConnection().
                this.log.warn(`Daemon exited with code ${code}`);
                this.process = null;
                this.retireConnection();
            });

            if (!proc.stdout || !proc.stdin) {
                throw new Error('Failed to create daemon process streams');
            }

            // Log stderr with parsed log levels
            proc.stderr?.on('data', (data: Buffer) => {
                const text = data.toString().trimEnd();
                for (const line of text.split('\n')) {
                    const trimmed = line.trimEnd();
                    if (!trimmed) continue;
                    const level = parseDaemonLogLevel(trimmed);
                    this.log[level](`[daemon] ${trimmed}`);
                }
            });

            // 'end' can come well before 'close', and replies are dispatched in between.
            proc.stdout.on('end', () => { this.endOutput(attempt); });
            proc.stdout.on('close', () => { this.endOutput(attempt); });

            // Create JSON-RPC connection over stdio
            // The method name is unique, so no daemon can send it.
            const endMethod = `ppds/outputClosed/${randomUUID()}`;
            const reader = new StreamMessageReader(relayUntilClosed(proc.stdout, endMethod));
            const writer = new StreamMessageWriter(proc.stdin);
            const connection = createMessageConnection(reader, writer);
            attempt.connection = connection;
            connection.onNotification(endMethod, () => { this.endConnection(attempt, connection); });

            // Guard: if dispose() was called while we were setting up, clean up and abort
            if (this._disposed) throw new DaemonDisposedError();

            // The connection stays with the attempt until daemon/hello has accepted the daemon. Every request goes
            // through this.connection, so nothing but the handshake can reach a daemon not yet accepted.
            connection.listen();

            attempt.timeout = setTimeout(
                () => { fail(new Error(`Daemon startup timed out after ${DaemonClient.STARTUP_TIMEOUT_MS / 1000}s`)); },
                DaemonClient.STARTUP_TIMEOUT_MS
            );

            // daemon/hello states this extension's protocol version and checks the daemon's. A daemon on another
            // (or no) protocol version is refused as a whole with DaemonIncompatibleError (#1729).
            connection
                .sendRequest('daemon/hello', { protocolVersion: DAEMON_PROTOCOL_VERSION })
                .then(
                    (result: unknown) => { this.acceptDaemon(attempt, connection, checkDaemonHello(result, binary)); },
                    (err: unknown) => { fail(classifyDaemonHelloError(err, binary)); })
                .catch(fail);
        } catch (err) {
            fail(err);
        } finally {
            this.removeUnusedShadowCopies(attempt);
        }
    }

    /**
     * Ends a start-up whose daemon passed the handshake, unless it already failed or was replaced. A daemon that
     * closed its output in the meantime can answer nothing more, so it is not accepted, and the exit of its
     * process or the start-up timeout ends the start-up.
     */
    private acceptDaemon(attempt: StartupAttempt, connection: MessageConnection, hello: DaemonHello): void {
        if (!attempt.isOpen() || attempt.outputEnded) return;
        if (this._disposed) throw new DaemonDisposedError();

        // Flush any notification handlers that were registered before the daemon was accepted
        for (const pending of this.pendingNotificationHandlers) {
            connection.onNotification(pending.method, pending.handler);
        }
        this.pendingNotificationHandlers = [];

        attempt.close();
        this.connection = connection;
        this.startup = null;

        this.log.info(`Daemon connection established (${hello.daemonVersion}, protocol ${hello.protocolVersion})`);
        this.setState('ready');
        // A listener of the 'ready' state may have restarted the daemon or disposed the client.
        if (this.connection === connection) this.startHeartbeat(connection);
        attempt.succeed();
    }

    /**
     * Notes that a daemon closed its output. The current daemon is taken out of use before any reply still on its
     * way is delivered, so a request made because of such a reply goes to the next daemon (#2099).
     */
    private endOutput(attempt: StartupAttempt): void {
        if (attempt.outputEnded) return;
        attempt.outputEnded = true;
        // Not accepted, already retired when its process exited, or replaced by another daemon.
        if (this.connection === null || this.connection !== attempt.connection) return;
        this.log.warn('Daemon closed its output');
        this.retireConnection();
    }

    /**
     * Takes the connection of an accepted daemon that died out of use, so no request or heartbeat goes to it. It
     * stays open for the replies already written until {@link endConnection}, or until the client is disposed.
     */
    private retireConnection(): void {
        if (this.connection) this.draining.add(this.connection);
        this.connection = null;
        this.stopHeartbeat();
        this.setState('error');
    }

    /**
     * Disposes the connection of an accepted daemon after its output closed and every reply in it was delivered.
     * That rejects the requests left without a reply, and none of them is sent again (#2099). A start-up still
     * open is ended by the exit of its process or by its timeout instead.
     */
    private endConnection(attempt: StartupAttempt, connection: MessageConnection): void {
        if (attempt.isOpen()) return;
        this.draining.delete(connection);
        connection.dispose();
    }

    /**
     * Ends a start-up with its first failure and ignores any later one. A new refusal is shown here, once, by
     * {@link refuseStartup}. Any other failure is only passed to the callers, and activation or the restart
     * command shows it once ({@link claimStartFailureReport}).
     */
    private failStartup(attempt: StartupAttempt, err: unknown): void {
        if (!this.abandonStartup(attempt)) return;
        if (err instanceof DaemonStartupRefusedError && err !== this._refusal?.error) {
            this.refuseStartup(err, attempt);
        } else {
            this.setState('error');
        }
        // Cleared only now, so a listener of the 'error' state joins this start-up instead of starting another.
        if (this.startup === attempt) this.startup = null;
        attempt.fail(err);
    }

    /** Closes a start-up that is still open and releases its connection and process. Returns false when it was over. */
    private abandonStartup(attempt: StartupAttempt): boolean {
        if (!attempt.close()) return false;
        attempt.connection?.dispose();
        // Let go of the process first, because kill() can emit 'error' synchronously and that error is stale.
        if (this.process === attempt.process) this.process = null;
        attempt.process?.kill();
        return true;
    }

    /**
     * Records a start-up the extension refused (no usable binary, or a daemon on another protocol version):
     * logs it, sets the error state, shows the message in one notification, and remembers the refusal for this
     * binary and setting ({@link binaryFingerprint}) until they change or the daemon is restarted by command.
     */
    private throwIfRefusalRemembered(): void {
        if (this._refusal && this._refusal.fingerprint === this.binaryFingerprint(this._refusal.skippedDebug)) {
            this.setState('error');
            throw this._refusal.error;
        }
        this._refusal = undefined;
    }

    private refuseStartup(err: unknown, attempt: StartupAttempt): void {
        const error = err instanceof Error ? err : new Error(String(err));
        this._refusal = { fingerprint: attempt.fingerprint, skippedDebug: attempt.skippedDebug, error };
        this.log.error(error.message);
        this.setState('error');
        if (claimStartFailureReport(error)) void vscode.window.showErrorMessage(error.message);
    }

    // ── Auth methods ────────────────────────────────────────────────────────

    /**
     * Lists all authentication profiles.
     */
    async authList(): Promise<AuthListResponse> {
        await this.ensureConnected();

        this.log.debug('Calling auth/list...');
        const result = await this.connection!.sendRequest<AuthListResponse>('auth/list');

        // Defensive: older daemon versions (pre-SystemTextJsonFormatter) return PascalCase keys
        const raw = result as unknown as Record<string, unknown>;
        if (!result.profiles && raw['Profiles']) {
            result.profiles = raw['Profiles'] as AuthListResponse['profiles'];
            result.activeProfile = (raw['ActiveProfile'] as string | undefined) ?? result.activeProfile;
            result.activeProfileIndex = (raw['ActiveProfileIndex'] as number | undefined) ?? result.activeProfileIndex;
        }

        this.log.debug(`Got ${result.profiles?.length ?? 0} profiles`);
        return result;
    }

    /**
     * Gets detailed information about the currently active profile.
     */
    async authWho(): Promise<AuthWhoResponse> {
        await this.ensureConnected();

        this.log.debug('Calling auth/who...');
        const result = await this.connection!.sendRequest<AuthWhoResponse>('auth/who');
        this.log.debug(`auth/who returned profile index ${result.index}`);

        return result;
    }

    /**
     * Selects (activates) an authentication profile by index or name.
     */
    async authSelect(params: { index?: number; name?: string }): Promise<AuthSelectResponse> {
        await this.ensureConnected();

        this.log.info(`Calling auth/select with ${params.name ? `name="${params.name}"` : `index=${params.index}`}...`);
        const result = await this.connection!.sendRequest<AuthSelectResponse>('auth/select', params);
        this.log.debug(`Selected profile: ${result.name ?? result.identity}`);

        return result;
    }

    // ── Environment methods ─────────────────────────────────────────────────

    /**
     * Lists available Dataverse environments (discovered + configured), optionally filtered.
     */
    async envList(filter?: string, forceRefresh?: boolean, profileName?: string): Promise<EnvListResponse> {
        await this.ensureConnected();

        const params: Record<string, unknown> = {};
        if (filter !== undefined) params.filter = filter;
        if (forceRefresh) params.forceRefresh = true;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.debug(`Calling env/list${filter ? ` with filter="${filter}"` : ''}${forceRefresh ? ' (force refresh)' : ''}${profileName ? ` profile="${profileName}"` : ''}...`);
        const result = await this.connection!.sendRequest<EnvListResponse>('env/list', params);
        this.log.debug(`Got ${result.environments.length} environments`);

        return result;
    }

    /**
     * Selects (activates) a Dataverse environment by URL or name.
     */
    async envSelect(environment: string): Promise<EnvSelectResponse> {
        await this.ensureConnected();

        this.log.info(`Calling env/select for "${environment}"...`);
        const result = await this.connection!.sendRequest<EnvSelectResponse>('env/select', { environment });
        this.log.debug(`Selected environment: ${result.displayName} (${result.url})`);

        return result;
    }

    /**
     * Returns WhoAmI details for the active environment connection.
     * This is separate from authWho - it queries the live Dataverse connection.
     */
    async envWho(): Promise<EnvWhoResponse> {
        await this.ensureConnected();

        this.log.debug('Calling env/who...');
        const result = await this.connection!.sendRequest<EnvWhoResponse>('env/who');
        this.log.debug(`env/who: ${result.connectedAs} @ ${result.organizationName}`);

        return result;
    }

    /**
     * Gets the configuration for a specific environment.
     */
    async envConfigGet(environmentUrl: string): Promise<EnvConfigGetResponse> {
        await this.ensureConnected();

        this.log.debug(`Calling env/config/get for "${environmentUrl}"...`);
        const result = await this.connection!.sendRequest<EnvConfigGetResponse>('env/config/get', { environmentUrl });
        this.log.debug(`Got config: label=${result.label ?? '(none)'}, type=${result.type ?? '(none)'}, color=${result.color ?? '(none)'}`);

        return result;
    }

    /**
     * Sets the configuration for a specific environment.
     */
    async envConfigSet(params: {
        environmentUrl: string;
        label?: string;
        type?: string;
        color?: string;
        profileName?: string;
        /**
         * The environment URL, sent only after the user confirmed in a modal that the change lowers
         * write protection. Without it the daemon refuses such a change with
         * `Environment.ProtectionLoweringConfirmationRequired`.
         */
        confirmLowerProtection?: string;
    }): Promise<EnvConfigSetResponse> {
        await this.ensureConnected();

        this.log.debug(`Calling env/config/set for "${params.environmentUrl}"...`);
        const result = await this.connection!.sendRequest<EnvConfigSetResponse>('env/config/set', params);
        this.log.debug(`Config saved: saved=${result.saved}`);

        return result;
    }

    /**
     * Removes a configured environment from environments.json.
     */
    async envConfigRemove(environmentUrl: string): Promise<EnvConfigRemoveResponse> {
        await this.ensureConnected();

        this.log.debug(`Calling env/config/remove for "${environmentUrl}"...`);
        const result = await this.connection!.sendRequest<EnvConfigRemoveResponse>('env/config/remove', { environmentUrl });
        this.log.debug(`Removed: ${result.removed}`);

        return result;
    }

    // ── Query methods ───────────────────────────────────────────────────────

    /**
     * Executes a SQL query against the active Dataverse environment.
     */
    async querySql(params: {
        sql: string;
        profileIdentity?: string;
        environmentUrl?: string;
        profileName?: string;
        top?: number;
        page?: number;
        pagingCookie?: string;
        count?: boolean;
        showFetchXml?: boolean;
        useTds?: boolean;
        dmlSafety?: { isConfirmed?: boolean; isDryRun?: boolean; noLimit?: boolean; rowCap?: number };
    }, token?: CancellationToken): Promise<QueryResultResponse> {
        await this.ensureConnected();

        this.log.info(`Calling query/sql: ${params.sql.substring(0, 100)}...`);
        const result = token
            ? await this.connection!.sendRequest(RPC_QUERY_SQL, params, token)
            : await this.connection!.sendRequest(RPC_QUERY_SQL, params);
        this.log.debug(`Query returned ${result.count} records in ${result.executionTimeMs}ms`);

        return result;
    }

    /**
     * Executes a FetchXML query against the active Dataverse environment.
     */
    async queryFetch(params: {
        fetchXml: string;
        profileIdentity?: string;
        environmentUrl?: string;
        profileName?: string;
        top?: number;
        page?: number;
        pagingCookie?: string;
        count?: boolean;
    }, token?: CancellationToken): Promise<QueryResultResponse> {
        await this.ensureConnected();

        this.log.info('Calling query/fetch...');
        const result = token
            ? await this.connection!.sendRequest(RPC_QUERY_FETCH, params, token)
            : await this.connection!.sendRequest(RPC_QUERY_FETCH, params);
        this.log.debug(`Query returned ${result.count} records in ${result.executionTimeMs}ms`);

        return result;
    }

    /**
     * Gets IntelliSense completion items for SQL or FetchXML.
     * Pass language='fetchxml' for FetchXML documents; omit or pass 'sql' for SQL.
     * Uses quiet (non-logging) transport to avoid flooding the output channel
     * on every keystroke.
     */
    async queryComplete(params: { sql: string; cursorOffset: number; language?: string; environmentUrl?: string; profileName?: string; profileIdentity?: string }): Promise<QueryCompleteResponse> {
        return this.sendRequestQuiet(RPC_QUERY_COMPLETE, params);
    }

    async queryValidate(params: { sql: string; language?: string }): Promise<QueryValidateResponse> {
        return this.sendRequestQuiet(RPC_QUERY_VALIDATE, params);
    }

    // ── Query History ────────────────────────────────────────────────────────

    /**
     * Lists query history entries.
     */
    async queryHistoryList(search?: string, limit?: number): Promise<QueryHistoryListResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = {};
        if (search !== undefined) params.search = search;
        if (limit !== undefined) params.limit = limit;
        this.log.debug(`Calling query/history/list...`);
        const result = await this.connection!.sendRequest(RPC_QUERY_HISTORY_LIST, params);
        this.log.debug(`Got ${result.entries.length} history entries`);
        return result;
    }

    /**
     * Deletes a query history entry.
     */
    async queryHistoryDelete(id: string): Promise<QueryHistoryDeleteResponse> {
        await this.ensureConnected();
        this.log.debug(`Calling query/history/delete for "${id}"...`);
        const result = await this.connection!.sendRequest(RPC_QUERY_HISTORY_DELETE, { id });
        this.log.debug(`Deleted: ${result.deleted}`);
        return result;
    }

    // ── Query Export & Explain ──────────────────────────────────────────────

    /**
     * Exports query results in the specified format (CSV, TSV, or JSON).
     * The daemon executes the query and formats results server-side.
     */
    async queryExport(params: {
        sql: string;
        fetchXml?: string;
        environmentUrl?: string;
        profileName?: string;
        format?: string;
        includeHeaders?: boolean;
        top?: number;
    }): Promise<QueryExportResponse> {
        await this.ensureConnected();
        this.log.info(`Calling query/export...`);
        const result = await this.connection!.sendRequest(RPC_QUERY_EXPORT, params);
        this.log.debug(`Exported ${result.rowCount} rows as ${result.format}`);
        return result;
    }

    /**
     * Returns the execution plan (FetchXML) for a SQL query.
     * Since Dataverse SQL is transpiled to FetchXML, the transpiled FetchXML
     * serves as the execution plan.
     */
    async queryExplain(params: { sql: string; environmentUrl?: string; profileName?: string; profileIdentity?: string }): Promise<QueryExplainResponse> {
        await this.ensureConnected();
        this.log.debug('Calling query/explain...');
        const result = await this.connection!.sendRequest(RPC_QUERY_EXPLAIN, params);
        this.log.debug(`Got explain plan (${result.format})`);
        return result;
    }

    // ── Profile management ──────────────────────────────────────────────────

    /**
     * Creates a new authentication profile.
     */
    async profilesCreate(params: {
        name?: string;
        authMethod: string;
        environmentUrl?: string;
        applicationId?: string;
        clientSecret?: string;
        tenantId?: string;
        certificatePath?: string;
        certificatePassword?: string;
        certificateThumbprint?: string;
        username?: string;
        password?: string;
    }): Promise<ProfileCreateResponse> {
        await this.ensureConnected();

        this.log.info(`Calling profiles/create (method=${params.authMethod})...`);
        const result = await this.connection!.sendRequest<ProfileCreateResponse>('profiles/create', params);
        this.log.debug(`Profile created: index=${result.index}, name=${result.name ?? '(auto)'}`);

        return result;
    }

    /**
     * Deletes an authentication profile by index or name.
     */
    async profilesDelete(params: { index?: number; name?: string }): Promise<ProfileDeleteResponse> {
        await this.ensureConnected();

        this.log.info(`Calling profiles/delete with ${params.name ? `name="${params.name}"` : `index=${params.index}`}...`);
        const result = await this.connection!.sendRequest<ProfileDeleteResponse>('profiles/delete', params);
        this.log.debug(`Profile deleted: ${result.deleted}`);

        return result;
    }

    /**
     * Renames an authentication profile.
     */
    async profilesRename(currentName: string, newName: string): Promise<ProfileRenameResponse> {
        await this.ensureConnected();

        this.log.info(`Calling profiles/rename: "${currentName}" -> "${newName}"...`);
        const result = await this.connection!.sendRequest<ProfileRenameResponse>(
            'profiles/rename',
            { currentName, newName }
        );
        this.log.debug(`Profile renamed: ${result.previousName} -> ${result.newName}`);

        return result;
    }

    /**
     * Invalidates (clears cached tokens for) a profile.
     */
    async profilesInvalidate(profileName: string): Promise<ProfilesInvalidateResponse> {
        await this.ensureConnected();

        this.log.info(`Calling profiles/invalidate for "${profileName}"...`);
        const result = await this.connection!.sendRequest<ProfilesInvalidateResponse>(
            'profiles/invalidate',
            { profileName }
        );
        this.log.debug(`Profile "${profileName}" invalidated: ${result.invalidated}`);

        return result;
    }

    // ── Solutions ───────────────────────────────────────────────────────────

    /**
     * Lists solutions in the active Dataverse environment.
     */
    async solutionsList(filter?: string, includeManaged?: boolean, environmentUrl?: string, includeInternal?: boolean, profileName?: string): Promise<SolutionsListResponse> {
        await this.ensureConnected();

        const params: Record<string, unknown> = {};
        if (filter !== undefined) {
            params.filter = filter;
        }
        if (includeManaged !== undefined) {
            params.includeManaged = includeManaged;
        }
        if (environmentUrl !== undefined) {
            params.environmentUrl = environmentUrl;
        }
        if (profileName !== undefined) {
            params.profileName = profileName;
        }
        if (includeInternal !== undefined) {
            params.includeInternal = includeInternal;
        }

        this.log.info(`Calling solutions/list${filter ? ` with filter="${filter}"` : ''}...`);
        const result = await this.connection!.sendRequest<SolutionsListResponse>('solutions/list', params);
        this.log.debug(`Got ${result.solutions.length} solutions`);

        return result;
    }

    /**
     * Lists components for a specific solution.
     */
    async solutionsComponents(uniqueName: string, componentType?: number, environmentUrl?: string, profileName?: string): Promise<SolutionComponentsResponse> {
        await this.ensureConnected();

        const params: Record<string, unknown> = { uniqueName };
        if (componentType !== undefined) {
            params.componentType = componentType;
        }
        if (environmentUrl !== undefined) {
            params.environmentUrl = environmentUrl;
        }
        if (profileName !== undefined) {
            params.profileName = profileName;
        }

        this.log.debug(`Calling solutions/components for "${uniqueName}"...`);
        const result = await this.connection!.sendRequest<SolutionComponentsResponse>('solutions/components', params);
        this.log.debug(`Got ${result.components.length} components`);

        return result;
    }

    // ── Import Jobs ─────────────────────────────────────────────────────────

    async importJobsList(top?: number, environmentUrl?: string, profileName?: string): Promise<ImportJobsListResponse> {
        await this.ensureConnected();

        const params: Record<string, unknown> = {};
        if (top !== undefined) params.top = top;
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;

        this.log.info('Calling importJobs/list...');
        const result = await this.connection!.sendRequest<ImportJobsListResponse>('importJobs/list', params);
        this.log.debug(`Got ${result.jobs.length} import jobs`);

        return result;
    }

    async importJobsGet(id: string, environmentUrl?: string, profileName?: string): Promise<ImportJobsGetResponse> {
        await this.ensureConnected();

        const params: Record<string, unknown> = { id };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;

        this.log.info(`Calling importJobs/get for ${id}...`);
        const result = await this.connection!.sendRequest<ImportJobsGetResponse>('importJobs/get', params);
        this.log.debug(`Got import job detail: ${result.job.solutionName}`);

        return result;
    }

    // ── Plugin Traces ─────────────────────────────────────────────────────────
    // ── Connection References ───────────────────────────────────────────────

    async connectionReferencesList(solutionId?: string, environmentUrl?: string, includeInactive = false, profileName?: string): Promise<ConnectionReferencesListResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = {};
        if (solutionId !== undefined) params.solutionId = solutionId;
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        if (includeInactive) params.includeInactive = true;
        this.log.info('Calling connectionReferences/list...');
        const result = await this.connection!.sendRequest<ConnectionReferencesListResponse>('connectionReferences/list', params);
        this.log.debug(`Got ${result.references.length} connection references`);
        return result;
    }

    async connectionReferencesGet(logicalName: string, environmentUrl?: string, profileName?: string): Promise<ConnectionReferencesGetResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { logicalName };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info(`Calling connectionReferences/get for ${logicalName}...`);
        return await this.connection!.sendRequest<ConnectionReferencesGetResponse>('connectionReferences/get', params);
    }

    async connectionReferencesAnalyze(environmentUrl?: string, profileName?: string): Promise<ConnectionReferencesAnalyzeResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = {};
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info('Calling connectionReferences/analyze...');
        return await this.connection!.sendRequest<ConnectionReferencesAnalyzeResponse>('connectionReferences/analyze', params);
    }

    async connectionReferencesBind(
        logicalName: string,
        connectionId: string | null,
        environmentUrl?: string,
        profileName?: string,
    ): Promise<ConnectionReferencesGetResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { logicalName, connectionId };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info(`Calling connectionReferences/bind for ${logicalName} -> ${connectionId ?? '(cleared)'}...`);
        return await this.connection!.sendRequest<ConnectionReferencesGetResponse>('connectionReferences/bind', params);
    }

    async connectionsList(
        connectorId?: string,
        environmentUrl?: string,
        profileName?: string,
    ): Promise<ConnectionsListResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = {};
        if (connectorId !== undefined) params.connectorId = connectorId;
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info('Calling connections/list...');
        return await this.connection!.sendRequest<ConnectionsListResponse>('connections/list', params);
    }

    // ── Environment Variables ───────────────────────────────────────────────

    async environmentVariablesList(solutionId?: string, environmentUrl?: string, includeInactive?: boolean, profileName?: string): Promise<EnvironmentVariablesListResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = {};
        if (solutionId !== undefined) params.solutionId = solutionId;
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        if (includeInactive !== undefined) params.includeInactive = includeInactive;
        this.log.info('Calling environmentVariables/list...');
        const result = await this.connection!.sendRequest<EnvironmentVariablesListResponse>('environmentVariables/list', params);
        this.log.debug(`Got ${result.variables.length} environment variables`);
        return result;
    }

    async environmentVariablesSyncDeploymentSettings(solutionId: string, filePath: string, environmentUrl?: string, profileName?: string, token?: CancellationToken): Promise<EnvironmentVariablesSyncDeploymentSettingsResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { solutionId, filePath };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info('Calling environmentVariables/syncDeploymentSettings...');
        return token
            ? await this.connection!.sendRequest<EnvironmentVariablesSyncDeploymentSettingsResponse>('environmentVariables/syncDeploymentSettings', params, token)
            : await this.connection!.sendRequest<EnvironmentVariablesSyncDeploymentSettingsResponse>('environmentVariables/syncDeploymentSettings', params);
    }

    async environmentVariablesGet(schemaName: string, environmentUrl?: string, profileName?: string): Promise<EnvironmentVariablesGetResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { schemaName };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info(`Calling environmentVariables/get for ${schemaName}...`);
        return await this.connection!.sendRequest<EnvironmentVariablesGetResponse>('environmentVariables/get', params);
    }

    async environmentVariablesSet(schemaName: string, value: string, environmentUrl?: string, profileName?: string): Promise<EnvironmentVariablesSetResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { schemaName, value };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info(`Calling environmentVariables/set for ${schemaName}...`);
        return await this.connection!.sendRequest<EnvironmentVariablesSetResponse>('environmentVariables/set', params);
    }

    // ── Web Resources ──────────────────────────────────────────────────────

    async webResourcesList(
        solutionId?: string,
        textOnly = true,
        environmentUrl?: string,
        profileName?: string,
    ): Promise<{ resources: WebResourceInfoDto[]; totalCount: number; filtersApplied?: string[] }> {
        await this.ensureConnected();

        const params: Record<string, unknown> = { textOnly };
        if (solutionId !== undefined) params.solutionId = solutionId;
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;

        this.log.info('Calling webResources/list...');
        const result = await this.connection!.sendRequest<{ resources: WebResourceInfoDto[]; totalCount: number; filtersApplied?: string[] }>('webResources/list', params);
        this.log.debug(`Got ${result.resources.length} of ${result.totalCount} web resources`);

        return result;
    }

    async webResourcesGet(
        id: string,
        published = false,
        environmentUrl?: string,
        profileName?: string,
    ): Promise<{ resource: WebResourceDetailDto | null }> {
        await this.ensureConnected();

        const params: Record<string, unknown> = { id, published };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;

        this.log.info(`Calling webResources/get for ${id}...`);
        const result = await this.connection!.sendRequest<{ resource: WebResourceDetailDto | null }>('webResources/get', params);
        this.log.debug(`Got web resource detail: ${result.resource?.name ?? 'null'}`);

        return result;
    }

    async webResourcesGetModifiedOn(
        id: string,
        environmentUrl?: string,
        profileName?: string,
    ): Promise<{ modifiedOn: string | null }> {
        await this.ensureConnected();

        const params: Record<string, unknown> = { id };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;

        this.log.info(`Calling webResources/getModifiedOn for ${id}...`);
        const result = await this.connection!.sendRequest<{ modifiedOn: string | null }>('webResources/getModifiedOn', params);
        this.log.debug(`Got modifiedOn: ${result.modifiedOn ?? 'null'}`);

        return result;
    }

    async webResourcesUpdate(
        id: string,
        content: string,
        environmentUrl?: string,
        profileName?: string,
    ): Promise<{ success: boolean }> {
        await this.ensureConnected();

        const params: Record<string, unknown> = { id, content };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;

        this.log.info(`Calling webResources/update for ${id}...`);
        const result = await this.connection!.sendRequest<{ success: boolean }>('webResources/update', params);
        this.log.debug(`Update result: ${result.success}`);

        return result;
    }

    async webResourcesPublish(
        ids: string[],
        environmentUrl?: string,
        profileName?: string,
    ): Promise<{ publishedCount: number }> {
        await this.ensureConnected();

        const params: Record<string, unknown> = { ids };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;

        this.log.info(`Calling webResources/publish for ${ids.length} resources...`);
        const result = await this.connection!.sendRequest<{ publishedCount: number }>('webResources/publish', params);
        this.log.debug(`Published ${result.publishedCount} web resources`);

        return result;
    }

    async webResourcesPublishAll(
        environmentUrl?: string,
        profileName?: string,
    ): Promise<{ success: boolean }> {
        await this.ensureConnected();

        const params: Record<string, unknown> = {};
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;

        this.log.info('Calling webResources/publishAll...');
        const result = await this.connection!.sendRequest<{ success: boolean }>('webResources/publishAll', params);
        this.log.debug(`PublishAll result: ${result.success}`);

        return result;
    }

    // ── Schema ──────────────────────────────────────────────────────────────

    async pluginTracesList(filter?: TraceFilterDto, top?: number, environmentUrl?: string, profileName?: string): Promise<PluginTracesListResponse> {
        await this.ensureConnected();

        const params: Record<string, unknown> = {};
        if (filter !== undefined) params.filter = filter;
        if (top !== undefined) params.top = top;
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;

        this.log.info('Calling pluginTraces/list...');
        const result = await this.connection!.sendRequest<PluginTracesListResponse>('pluginTraces/list', params);
        this.log.debug(`Got ${result.traces.length} plugin traces`);

        return result;
    }

    async pluginTracesGet(id: string, environmentUrl?: string, profileName?: string): Promise<PluginTracesGetResponse> {
        await this.ensureConnected();

        const params: Record<string, unknown> = { id };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;

        this.log.info(`Calling pluginTraces/get for ${id}...`);
        const result = await this.connection!.sendRequest<PluginTracesGetResponse>('pluginTraces/get', params);
        this.log.debug(`Got plugin trace detail: ${result.trace.typeName}`);

        return result;
    }

    async pluginTracesTimeline(correlationId: string, environmentUrl?: string, profileName?: string): Promise<PluginTracesTimelineResponse> {
        await this.ensureConnected();

        const params: Record<string, unknown> = { correlationId };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;

        this.log.info(`Calling pluginTraces/timeline for ${correlationId}...`);
        const result = await this.connection!.sendRequest<PluginTracesTimelineResponse>('pluginTraces/timeline', params);
        this.log.debug(`Got ${result.nodes.length} timeline nodes`);

        return result;
    }

    async pluginTracesDelete(ids?: string[], olderThanDays?: number, environmentUrl?: string, profileName?: string): Promise<PluginTracesDeleteResponse> {
        await this.ensureConnected();

        const params: Record<string, unknown> = {};
        if (ids !== undefined) params.ids = ids;
        if (olderThanDays !== undefined) params.olderThanDays = olderThanDays;
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;

        this.log.info('Calling pluginTraces/delete...');
        const result = await this.connection!.sendRequest<PluginTracesDeleteResponse>('pluginTraces/delete', params);
        this.log.debug(`Deleted ${result.deletedCount} plugin traces`);

        return result;
    }

    async pluginTracesTraceLevel(environmentUrl?: string, profileName?: string): Promise<PluginTracesTraceLevelResponse> {
        await this.ensureConnected();

        const params: Record<string, unknown> = {};
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;

        this.log.info('Calling pluginTraces/traceLevel...');
        const result = await this.connection!.sendRequest<PluginTracesTraceLevelResponse>('pluginTraces/traceLevel', params);
        this.log.debug(`Trace level: ${result.level} (${result.levelValue})`);

        return result;
    }

    async pluginTracesSetTraceLevel(level: string, environmentUrl?: string, profileName?: string): Promise<PluginTracesSetTraceLevelResponse> {
        await this.ensureConnected();

        const params: Record<string, unknown> = { level };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;

        this.log.info(`Calling pluginTraces/setTraceLevel with level=${level}...`);
        const result = await this.connection!.sendRequest<PluginTracesSetTraceLevelResponse>('pluginTraces/setTraceLevel', params);
        this.log.debug(`Set trace level success: ${result.success}`);

        return result;
    }

    // ── Metadata ────────────────────────────────────────────────────────────

    async metadataEntities(environmentUrl?: string, includeIntersect = false, profileName?: string): Promise<MetadataEntitiesResponse> {
        await this.ensureConnected();

        const params: Record<string, unknown> = { includeIntersect };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;

        this.log.debug('Calling metadata/entities...');
        const result = await this.connection!.sendRequest<MetadataEntitiesResponse>(
            'metadata/entities',
            params
        );
        this.log.debug(`Got ${result.entities.length} entities`);

        return result;
    }

    async metadataGlobalOptionSets(environmentUrl?: string, profileName?: string): Promise<MetadataGlobalOptionSetsResponse> {
        await this.ensureConnected();

        const params: Record<string, unknown> = {};
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;

        this.log.debug('Calling metadata/globalOptionSets...');
        const result = await this.connection!.sendRequest<MetadataGlobalOptionSetsResponse>(
            'metadata/globalOptionSets',
            params
        );
        this.log.debug(`Got ${result.optionSets.length} global option sets`);

        return result;
    }

    async metadataGlobalOptionSet(name: string, environmentUrl?: string, profileName?: string): Promise<MetadataGlobalOptionSetDetailResponse> {
        await this.ensureConnected();

        const params: Record<string, unknown> = { name };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;

        this.log.debug(`Calling metadata/globalOptionSet for "${name}"...`);
        const result = await this.connection!.sendRequest<MetadataGlobalOptionSetDetailResponse>(
            'metadata/globalOptionSet',
            params
        );
        this.log.debug(`Got global option set "${name}"`);

        return result;
    }

    async metadataEntity(
        logicalName: string,
        includeGlobalOptionSets = false,
        environmentUrl?: string,
        profileName?: string,
    ): Promise<MetadataEntityResponse> {
        await this.ensureConnected();

        const params: Record<string, unknown> = { logicalName, includeGlobalOptionSets };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;

        this.log.debug(`Calling metadata/entity for "${logicalName}"...`);
        const result = await this.connection!.sendRequest<MetadataEntityResponse>(
            'metadata/entity',
            params
        );
        this.log.debug(`Got entity "${logicalName}" with ${result.entity.attributes.length} attributes`);

        return result;
    }

    // ── Metadata Authoring ─────────────────────────────────────────────────

    async metadataCreateTable(params: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<MetadataAuthoringResult> {
        await this.ensureConnected();
        const rpcParams: Record<string, unknown> = { ...params };
        if (environmentUrl !== undefined) rpcParams.environmentUrl = environmentUrl;
        if (profileName !== undefined) rpcParams.profileName = profileName;
        this.log.info('Calling metadata/createTable...');
        return await this.connection!.sendRequest<MetadataAuthoringResult>('metadata/createTable', rpcParams);
    }

    async metadataUpdateTable(params: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<MetadataAuthoringResult> {
        await this.ensureConnected();
        const rpcParams: Record<string, unknown> = { ...params };
        if (environmentUrl !== undefined) rpcParams.environmentUrl = environmentUrl;
        if (profileName !== undefined) rpcParams.profileName = profileName;
        this.log.info('Calling metadata/updateTable...');
        return await this.connection!.sendRequest<MetadataAuthoringResult>('metadata/updateTable', rpcParams);
    }

    async metadataDeleteTable(params: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<MetadataDeleteResult> {
        await this.ensureConnected();
        const rpcParams: Record<string, unknown> = { ...params };
        if (environmentUrl !== undefined) rpcParams.environmentUrl = environmentUrl;
        if (profileName !== undefined) rpcParams.profileName = profileName;
        this.log.info('Calling metadata/deleteTable...');
        return await this.connection!.sendRequest<MetadataDeleteResult>('metadata/deleteTable', rpcParams);
    }

    async metadataCreateColumn(params: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<MetadataAuthoringResult> {
        await this.ensureConnected();
        const rpcParams: Record<string, unknown> = { ...params };
        if (environmentUrl !== undefined) rpcParams.environmentUrl = environmentUrl;
        if (profileName !== undefined) rpcParams.profileName = profileName;
        this.log.info('Calling metadata/createColumn...');
        return await this.connection!.sendRequest<MetadataAuthoringResult>('metadata/createColumn', rpcParams);
    }

    async metadataUpdateColumn(params: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<MetadataAuthoringResult> {
        await this.ensureConnected();
        const rpcParams: Record<string, unknown> = { ...params };
        if (environmentUrl !== undefined) rpcParams.environmentUrl = environmentUrl;
        if (profileName !== undefined) rpcParams.profileName = profileName;
        this.log.info('Calling metadata/updateColumn...');
        return await this.connection!.sendRequest<MetadataAuthoringResult>('metadata/updateColumn', rpcParams);
    }

    async metadataDeleteColumn(params: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<MetadataDeleteResult> {
        await this.ensureConnected();
        const rpcParams: Record<string, unknown> = { ...params };
        if (environmentUrl !== undefined) rpcParams.environmentUrl = environmentUrl;
        if (profileName !== undefined) rpcParams.profileName = profileName;
        this.log.info('Calling metadata/deleteColumn...');
        return await this.connection!.sendRequest<MetadataDeleteResult>('metadata/deleteColumn', rpcParams);
    }

    async metadataCreateOneToMany(params: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<MetadataAuthoringResult> {
        await this.ensureConnected();
        const rpcParams: Record<string, unknown> = { ...params };
        if (environmentUrl !== undefined) rpcParams.environmentUrl = environmentUrl;
        if (profileName !== undefined) rpcParams.profileName = profileName;
        this.log.info('Calling metadata/createOneToMany...');
        return await this.connection!.sendRequest<MetadataAuthoringResult>('metadata/createOneToMany', rpcParams);
    }

    async metadataCreateManyToMany(params: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<MetadataAuthoringResult> {
        await this.ensureConnected();
        const rpcParams: Record<string, unknown> = { ...params };
        if (environmentUrl !== undefined) rpcParams.environmentUrl = environmentUrl;
        if (profileName !== undefined) rpcParams.profileName = profileName;
        this.log.info('Calling metadata/createManyToMany...');
        return await this.connection!.sendRequest<MetadataAuthoringResult>('metadata/createManyToMany', rpcParams);
    }

    async metadataDeleteRelationship(params: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<MetadataDeleteResult> {
        await this.ensureConnected();
        const rpcParams: Record<string, unknown> = { ...params };
        if (environmentUrl !== undefined) rpcParams.environmentUrl = environmentUrl;
        if (profileName !== undefined) rpcParams.profileName = profileName;
        this.log.info('Calling metadata/deleteRelationship...');
        return await this.connection!.sendRequest<MetadataDeleteResult>('metadata/deleteRelationship', rpcParams);
    }

    async metadataCreateGlobalChoice(params: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<MetadataAuthoringResult> {
        await this.ensureConnected();
        const rpcParams: Record<string, unknown> = { ...params };
        if (environmentUrl !== undefined) rpcParams.environmentUrl = environmentUrl;
        if (profileName !== undefined) rpcParams.profileName = profileName;
        this.log.info('Calling metadata/createGlobalChoice...');
        return await this.connection!.sendRequest<MetadataAuthoringResult>('metadata/createGlobalChoice', rpcParams);
    }

    async metadataDeleteGlobalChoice(params: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<MetadataDeleteResult> {
        await this.ensureConnected();
        const rpcParams: Record<string, unknown> = { ...params };
        if (environmentUrl !== undefined) rpcParams.environmentUrl = environmentUrl;
        if (profileName !== undefined) rpcParams.profileName = profileName;
        this.log.info('Calling metadata/deleteGlobalChoice...');
        return await this.connection!.sendRequest<MetadataDeleteResult>('metadata/deleteGlobalChoice', rpcParams);
    }

    async metadataCreateKey(params: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<MetadataAuthoringResult> {
        await this.ensureConnected();
        const rpcParams: Record<string, unknown> = { ...params };
        if (environmentUrl !== undefined) rpcParams.environmentUrl = environmentUrl;
        if (profileName !== undefined) rpcParams.profileName = profileName;
        this.log.info('Calling metadata/createKey...');
        return await this.connection!.sendRequest<MetadataAuthoringResult>('metadata/createKey', rpcParams);
    }

    async metadataDeleteKey(params: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<MetadataDeleteResult> {
        await this.ensureConnected();
        const rpcParams: Record<string, unknown> = { ...params };
        if (environmentUrl !== undefined) rpcParams.environmentUrl = environmentUrl;
        if (profileName !== undefined) rpcParams.profileName = profileName;
        this.log.info('Calling metadata/deleteKey...');
        return await this.connection!.sendRequest<MetadataDeleteResult>('metadata/deleteKey', rpcParams);
    }

    // ── Plugins ─────────────────────────────────────────────────────────────

    async pluginsList(environmentUrl?: string, profileName?: string): Promise<PluginsListResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = {};
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info('Calling plugins/list...');
        return await this.connection!.sendRequest<PluginsListResponse>('plugins/list', params);
    }

    async pluginsGet(type: string, id: string, environmentUrl?: string, profileName?: string): Promise<PluginsGetResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { type, id };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info(`Calling plugins/get for ${type} ${id}...`);
        return await this.connection!.sendRequest<PluginsGetResponse>('plugins/get', params);
    }

    async pluginsMessages(filter?: string, environmentUrl?: string, profileName?: string): Promise<PluginsMessagesResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = {};
        if (filter !== undefined) params.filter = filter;
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info('Calling plugins/messages...');
        return await this.connection!.sendRequest<PluginsMessagesResponse>('plugins/messages', params);
    }

    async pluginsEntityAttributes(entityLogicalName: string, environmentUrl?: string, profileName?: string): Promise<PluginsEntityAttributesResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { entityLogicalName };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info(`Calling plugins/entityAttributes for ${entityLogicalName}...`);
        return await this.connection!.sendRequest<PluginsEntityAttributesResponse>('plugins/entityAttributes', params);
    }

    async pluginsToggleStep(id: string, enabled: boolean, environmentUrl?: string, profileName?: string): Promise<PluginsToggleStepResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { id, enabled };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info(`Calling plugins/toggleStep for ${id} enabled=${enabled}...`);
        return await this.connection!.sendRequest<PluginsToggleStepResponse>('plugins/toggleStep', params);
    }

    async pluginsRegisterAssembly(target: PluginUploadTarget, content: string, solutionName?: string, environmentUrl?: string, profileName?: string): Promise<PluginsRegisterResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { ...uploadTargetParams(target), content };
        if (solutionName !== undefined) params.solutionName = solutionName;
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info('Calling plugins/registerAssembly...');
        return await this.connection!.sendRequest<PluginsRegisterResponse>('plugins/registerAssembly', params);
    }

    async pluginsRegisterPackage(target: PluginUploadTarget, content: string, solutionName?: string, environmentUrl?: string, profileName?: string): Promise<PluginsRegisterResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { ...uploadTargetParams(target), content };
        if (solutionName !== undefined) params.solutionName = solutionName;
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info('Calling plugins/registerPackage...');
        return await this.connection!.sendRequest<PluginsRegisterResponse>('plugins/registerPackage', params);
    }

    async pluginsRegisterStep(config: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<PluginsRegisterResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { ...config };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info('Calling plugins/registerStep...');
        return await this.connection!.sendRequest<PluginsRegisterResponse>('plugins/registerStep', params);
    }

    async pluginsRegisterImage(config: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<PluginsRegisterResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { ...config };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info('Calling plugins/registerImage...');
        return await this.connection!.sendRequest<PluginsRegisterResponse>('plugins/registerImage', params);
    }

    async pluginsUpdateStep(id: string, updates: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<PluginsUpdateResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { id, ...updates };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info(`Calling plugins/updateStep for ${id}...`);
        return await this.connection!.sendRequest<PluginsUpdateResponse>('plugins/updateStep', params);
    }

    async pluginsUpdateImage(id: string, updates: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<PluginsUpdateResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { id, ...updates };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info(`Calling plugins/updateImage for ${id}...`);
        return await this.connection!.sendRequest<PluginsUpdateResponse>('plugins/updateImage', params);
    }

    async pluginsUnregister(type: string, id: string, force?: boolean, environmentUrl?: string, profileName?: string): Promise<PluginsUnregisterResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { type, id };
        if (force !== undefined) params.force = force;
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info(`Calling plugins/unregister for ${type} ${id}...`);
        return await this.connection!.sendRequest<PluginsUnregisterResponse>('plugins/unregister', params);
    }

    async pluginsDownloadBinary(type: string, id: string, environmentUrl?: string, profileName?: string): Promise<PluginsDownloadResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { type, id };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info(`Calling plugins/downloadBinary for ${type} ${id}...`);
        return await this.connection!.sendRequest<PluginsDownloadResponse>('plugins/downloadBinary', params);
    }

    // ── Service Endpoints ────────────────────────────────────────────────────

    async serviceEndpointsList(environmentUrl?: string, profileName?: string): Promise<ServiceEndpointsListResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = {};
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info('Calling serviceEndpoints/list...');
        return await this.connection!.sendRequest<ServiceEndpointsListResponse>('serviceEndpoints/list', params);
    }

    async serviceEndpointsGet(id: string, environmentUrl?: string, profileName?: string): Promise<ServiceEndpointsGetResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { id };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info(`Calling serviceEndpoints/get for ${id}...`);
        return await this.connection!.sendRequest<ServiceEndpointsGetResponse>('serviceEndpoints/get', params);
    }

    async serviceEndpointsRegister(fields: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<ServiceEndpointsRegisterResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { ...fields };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info('Calling serviceEndpoints/register...');
        return await this.connection!.sendRequest<ServiceEndpointsRegisterResponse>('serviceEndpoints/register', params);
    }

    async serviceEndpointsUpdate(id: string, fields: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<ServiceEndpointsRegisterResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { id, ...fields };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info(`Calling serviceEndpoints/update for ${id}...`);
        return await this.connection!.sendRequest<ServiceEndpointsRegisterResponse>('serviceEndpoints/update', params);
    }

    async serviceEndpointsUnregister(id: string, force?: boolean, environmentUrl?: string, profileName?: string): Promise<{ success: boolean }> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { id };
        if (force !== undefined) params.force = force;
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info(`Calling serviceEndpoints/unregister for ${id}...`);
        return await this.connection!.sendRequest<{ success: boolean }>('serviceEndpoints/unregister', params);
    }

    // ── Custom APIs ──────────────────────────────────────────────────────────

    async customApisList(environmentUrl?: string, profileName?: string): Promise<CustomApisListResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = {};
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info('Calling customApis/list...');
        return await this.connection!.sendRequest<CustomApisListResponse>('customApis/list', params);
    }

    async customApisGet(uniqueNameOrId: string, environmentUrl?: string, profileName?: string): Promise<CustomApisGetResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { uniqueNameOrId };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info(`Calling customApis/get for ${uniqueNameOrId}...`);
        return await this.connection!.sendRequest<CustomApisGetResponse>('customApis/get', params);
    }

    async customApisRegister(fields: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<CustomApisRegisterResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { ...fields };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info('Calling customApis/register...');
        return await this.connection!.sendRequest<CustomApisRegisterResponse>('customApis/register', params);
    }

    async customApisUpdate(id: string, fields: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<{ success: boolean }> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { id, ...fields };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info(`Calling customApis/update for ${id}...`);
        return await this.connection!.sendRequest<{ success: boolean }>('customApis/update', params);
    }

    async customApisUnregister(id: string, force?: boolean, environmentUrl?: string, profileName?: string): Promise<{ success: boolean }> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { id };
        if (force !== undefined) params.force = force;
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info(`Calling customApis/unregister for ${id}...`);
        return await this.connection!.sendRequest<{ success: boolean }>('customApis/unregister', params);
    }

    async customApisAddParameter(apiId: string, fields: Record<string, unknown>, environmentUrl?: string, profileName?: string): Promise<{ id: string }> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { apiId, ...fields };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info(`Calling customApis/addParameter for api ${apiId}...`);
        return await this.connection!.sendRequest<{ id: string }>('customApis/addParameter', params);
    }

    async customApisUpdateParameter(parameterId: string, displayName?: string, description?: string, environmentUrl?: string, profileName?: string): Promise<{ success: boolean }> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { parameterId };
        if (displayName !== undefined) params.displayName = displayName;
        if (description !== undefined) params.description = description;
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info(`Calling customApis/updateParameter for ${parameterId}...`);
        return await this.connection!.sendRequest<{ success: boolean }>('customApis/updateParameter', params);
    }

    async customApisRemoveParameter(parameterId: string, environmentUrl?: string, profileName?: string): Promise<{ success: boolean }> {
        await this.ensureConnected();
        const params: Record<string, unknown> = { parameterId };
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info(`Calling customApis/removeParameter for ${parameterId}...`);
        return await this.connection!.sendRequest<{ success: boolean }>('customApis/removeParameter', params);
    }

    // ── Data Providers ───────────────────────────────────────────────────────

    async dataProvidersList(dataSourceId?: string, environmentUrl?: string, profileName?: string): Promise<DataProvidersListResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = {};
        if (dataSourceId !== undefined) params.dataSourceId = dataSourceId;
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info('Calling dataProviders/list...');
        return await this.connection!.sendRequest<DataProvidersListResponse>('dataProviders/list', params);
    }

    async dataSourcesList(environmentUrl?: string, profileName?: string): Promise<DataSourcesListResponse> {
        await this.ensureConnected();
        const params: Record<string, unknown> = {};
        if (environmentUrl !== undefined) params.environmentUrl = environmentUrl;
        if (profileName !== undefined) params.profileName = profileName;
        this.log.info('Calling dataSources/list...');
        return await this.connection!.sendRequest<DataSourcesListResponse>('dataSources/list', params);
    }

    // ── Notifications ───────────────────────────────────────────────────────

    /**
     * Registers a handler for device code authentication notifications.
     * The daemon sends these when interactive browser-based auth is required.
     */
    onDeviceCode(handler: (params: { userCode: string; verificationUrl: string; message: string; profileName?: string }) => void): void {
        const method = 'auth/deviceCode';
        if (this.connection) {
            this.connection.onNotification(method, handler);
        } else {
            this.pendingNotificationHandlers.push({ method, handler });
        }
        this.log.debug('Registered auth/deviceCode notification handler');
    }

    // ── Diagnostic accessors ────────────────────────────────────────────────

    /**
     * Returns true if the daemon process is running and the JSON-RPC
     * connection is established. Used by diagnostic commands.
     */
    isReady(): boolean {
        return this.connection !== null && this.process !== null;
    }

    /**
     * Returns the PID of the daemon child process, or null if not running.
     * Used by diagnostic commands for process inspection.
     */
    getProcessId(): number | null {
        return this.process?.pid ?? null;
    }

    // ── Connection management ───────────────────────────────────────────────

    /**
     * Sends an RPC request without logging, for high-frequency calls such as
     * IntelliSense completions that would otherwise flood the output channel.
     */
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    private async sendRequestQuiet<T>(method: string | RequestType<any, T, any>, params?: unknown): Promise<T> {
        await this.ensureConnected();
        // eslint-disable-next-line @typescript-eslint/no-explicit-any, @typescript-eslint/no-unsafe-argument -- JSON-RPC accepts string | RequestType
        return this.connection!.sendRequest(method as any, params);
    }

    /**
     * Ensures the daemon is connected, starting it if necessary.
     * This provides auto-reconnect: if the daemon process dies, the next
     * RPC call will restart it since its exit or the end of its output sets connection to null.
     * The wait is limited to CONNECT_TIMEOUT_MS unless {@link restart} replaces the awaited start-up before
     * that. The call then gets the replacement's outcome and begins no start-up of its own (#2099).
     */
    private async ensureConnected(): Promise<void> {
        if (this._disposed) throw new DaemonDisposedError();
        if (this.connection) return;
        // Joins a start-up already in flight (from activation's start(), restart() or another call), so a
        // request made during the daemon/hello handshake waits for it and is never sent to a refused daemon.
        if (this.startup) {
            await this.startup.waitFor(DaemonClient.CONNECT_TIMEOUT_MS, 'ensureConnected');
            return;
        }
        const wasConnectedBefore = this._state === 'error';
        this.setState('reconnecting');
        const starting = this.joinStartup();
        if (wasConnectedBefore) {
            starting.outcome.then(() => this._onDidReconnect.fire(), () => undefined);
        }
        await starting.waitFor(DaemonClient.CONNECT_TIMEOUT_MS, 'ensureConnected');
    }

    /**
     * Pings the accepted daemon. Each start-up has its own connection, so an answer that arrives when `connection`
     * is no longer the client's belongs to an earlier daemon and is ignored (#2099).
     */
    private startHeartbeat(connection: MessageConnection): void {
        this.stopHeartbeat();
        // Being async, it also turns the error a closed connection throws at once into a failed heartbeat.
        const ping = async (): Promise<void> => { await connection.sendRequest('auth/list'); };
        this._heartbeatTimer = setInterval(() => {
            if (this.connection !== connection || this._disposed) {
                this.stopHeartbeat();
                return;
            }
            // Use auth/list as heartbeat ping
            // TODO: Consider a lightweight health/ping endpoint
            ping().then(() => {
                if (this.connection === connection) this._heartbeatFailures = 0;
            }).catch((err: unknown) => {
                if (this.connection !== connection) return;
                this._heartbeatFailures++;
                this.log.debug(`Heartbeat error: ${err instanceof Error ? err.message : String(err)}`);
                this.log.warn(`Heartbeat failed (${this._heartbeatFailures}/${DaemonClient.HEARTBEAT_MAX_FAILURES}) — daemon may be unresponsive`);
                if (this._heartbeatFailures >= DaemonClient.HEARTBEAT_MAX_FAILURES) {
                    this.log.warn('Max consecutive heartbeat failures reached — killing daemon');
                    this.releaseDaemon();
                    this.stopHeartbeat();
                    this.setState('error');
                }
            });
        }, DaemonClient.HEARTBEAT_INTERVAL_MS);
    }

    private stopHeartbeat(): void {
        if (this._heartbeatTimer) {
            clearInterval(this._heartbeatTimer);
            this._heartbeatTimer = undefined;
        }
        this._heartbeatFailures = 0;
    }

    /**
     * Disposes the accepted connection and kills its process. Both are let go first, because kill() can emit
     * 'error' synchronously and whatever a released daemon reports is ignored.
     */
    private releaseDaemon(): void {
        const { connection, process: proc } = this;
        this.connection = null;
        this.process = null;
        connection?.dispose();
        proc?.kill();
    }

    restart(): Promise<void> {
        if (this._disposed) return Promise.reject(new DaemonDisposedError());
        this.stopHeartbeat();
        // A restart by command tries again even after a refused start-up.
        this._refusal = undefined;
        // Drop a start-up still waiting for daemon/hello before the new one begins. Its connection and process
        // go now, not when its timeout or exit comes, and its callers get the outcome of the new one (#2099).
        // It is marked first, so the time limit its callers had on it cannot end their wait for the new one.
        const dropped = this.startup;
        this.startup = null;
        dropped?.supersede();
        if (dropped) this.abandonStartup(dropped);
        this.releaseDaemon();
        const replacement = this.start();
        dropped?.follow(replacement);
        return replacement;
    }

    /**
     * Stops the daemon and cleans up resources
     */
    dispose(): void {
        this.log.info('Disposing daemon client...');
        this._disposed = true;
        this.stopHeartbeat();

        // End a start-up still in flight, with its timeout, connection and process, so its callers do not wait on.
        const pending = this.startup;
        this.startup = null;
        if (pending) {
            this.abandonStartup(pending);
            pending.fail(new DaemonDisposedError());
        }
        this.releaseDaemon();
        // Requests still waiting for a daemon that died end now too.
        for (const connection of this.draining) connection.dispose();
        this.draining.clear();

        // Best effort, because a process just stopped can still lock its copy. Its exit then tries again.
        for (const copy of this.shadowCopies) this.removeShadowCopy(copy);

        // Dispose EventEmitters LAST
        this.setState('stopped');
        this._onDidChangeState.dispose();
        this._onDidReconnect.dispose();
    }
}
