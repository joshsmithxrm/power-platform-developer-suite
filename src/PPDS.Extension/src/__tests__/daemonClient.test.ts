import { describe, it, expect, vi, beforeEach, beforeAll, afterAll } from 'vitest';

// ── Mock: vscode ────────────────────────────────────────────────────────────

const mockLogChannel: Record<string, ReturnType<typeof vi.fn>> = {
    trace: vi.fn(),
    debug: vi.fn(),
    info: vi.fn(),
    warn: vi.fn(),
    error: vi.fn(),
    append: vi.fn(),
    appendLine: vi.fn(),
    clear: vi.fn(),
    show: vi.fn(),
    hide: vi.fn(),
    dispose: vi.fn(),
    replace: vi.fn(),
};

// These tests start the daemon from PATH (no bundled binary under /test/extension), so the
// PATH fallback setting is on here. The handshake and fallback rules are in daemonHandshake.test.ts.
vi.mock('vscode', () => ({
    window: {
        showErrorMessage: vi.fn(),
    },
    workspace: {
        getConfiguration: () => ({
            get: (key: string, fallback: unknown) => (key === 'daemon.allowPathFallback' ? true : fallback),
        }),
    },
    EventEmitter: class {
        event = vi.fn();
        fire = vi.fn();
        dispose = vi.fn();
    },
}));

// ── Mock: vscode-jsonrpc/node ───────────────────────────────────────────────

const mockConnection = {
    listen: vi.fn(),
    sendRequest: vi.fn(),
    onNotification: vi.fn(),
    dispose: vi.fn(),
};

// The start-up handshake (daemon/hello) is answered here with a compatible daemon, so the
// per-test mocks on mockConnection.sendRequest see only the calls the tests make.
const HELLO_OK = { protocolVersion: 1, capabilities: [], daemonVersion: '2.0.0-test' };
const wireConnection = {
    ...mockConnection,
    sendRequest: (method: unknown, ...rest: unknown[]): unknown =>
        method === 'daemon/hello' ? Promise.resolve(HELLO_OK) : mockConnection.sendRequest(method, ...rest),
};

vi.mock('vscode-jsonrpc/node', () => ({
    createMessageConnection: vi.fn(() => wireConnection),
    StreamMessageReader: vi.fn(),
    StreamMessageWriter: vi.fn(),
    RequestType: class { constructor(public method: string, public paramStructures?: unknown) {} },
    ParameterStructures: { byPosition: 1, byName: 2, auto: 0 },
}));

// ── Mock: child_process ─────────────────────────────────────────────────────

const mockProcess = {
    stdout: { on: vi.fn() },
    stdin: { on: vi.fn() },
    stderr: { on: vi.fn() },
    on: vi.fn(),
    removeListener: vi.fn(),
    kill: vi.fn(),
};

vi.mock('child_process', () => ({
    spawn: vi.fn(() => mockProcess),
}));

// ── Import after mocks ─────────────────────────────────────────────────────

import { DaemonClient } from '../daemonClient.js';

// Minimal auth/list response used to satisfy the startup handshake
const HANDSHAKE_MOCK = { activeProfile: null, activeProfileIndex: null, profiles: [] };

describe('DaemonClient', () => {
    let client: DaemonClient;

    // No PATH directory holds a ppds, so the PATH fallback starts the bare name "ppds".
    beforeAll(() => { vi.stubEnv('PATH', ''); });
    afterAll(() => { vi.unstubAllEnvs(); });

    beforeEach(async () => {
        vi.clearAllMocks();
        client = new DaemonClient('/test/extension', mockLogChannel as any);
        // Pre-connect the client so individual tests don't trigger the startup
        // handshake and consume their own mocked responses.
        mockConnection.sendRequest.mockResolvedValue(HANDSHAKE_MOCK);
        await client.authList(); // triggers start() + handshake + authList RPC
        vi.clearAllMocks(); // reset call counts; connection remains live
    });

    describe('ensureConnected', () => {
        // Tests in this block need an unconnected client to observe startup behaviour
        beforeEach(() => {
            vi.clearAllMocks();
            client = new DaemonClient('/test/extension', mockLogChannel as any);
        });

        it('should start the daemon on first RPC call', async () => {
            const mockResult = {
                activeProfile: null,
                activeProfileIndex: null,
                profiles: [],
            };
            // The startup handshake (daemon/hello) is answered by wireConnection;
            // this is the actual authList RPC
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            await client.authList();

            // start() was called, which calls spawn and createMessageConnection
            const { spawn } = await import('child_process');
            expect(spawn).toHaveBeenCalledWith('ppds', ['serve'], {
                stdio: ['pipe', 'pipe', 'pipe'],
                windowsHide: true,
            });
            expect(mockConnection.listen).toHaveBeenCalled();
        });

        it('should not spawn multiple daemon processes on concurrent calls', async () => {
            const mockAuthListResult = {
                activeProfile: null,
                activeProfileIndex: null,
                profiles: [],
            };
            const mockAuthWhoResult = {
                index: 0,
                name: 'test',
                authMethod: 'DeviceCode',
                cloud: 'Public',
                tenantId: 'tenant-id',
                username: 'user@example.com',
                objectId: null,
                applicationId: null,
                tokenExpiresOn: null,
                tokenStatus: null,
                environment: null,
                createdAt: null,
                lastUsedAt: null,
            };
            // Route mock responses by RPC method name so ordering doesn't matter
            mockConnection.sendRequest.mockImplementation((method: string) => {
                if (method === 'auth/list') return Promise.resolve(mockAuthListResult);
                if (method === 'auth/who') return Promise.resolve(mockAuthWhoResult);
                return Promise.reject(new Error(`Unexpected method: ${method}`));
            });

            // Call two methods concurrently before the daemon is connected
            const [result1, result2] = await Promise.all([
                client.authList(),
                client.authWho(),
            ]);

            // Both calls should succeed
            expect(result1).toEqual(mockAuthListResult);
            expect(result2).toEqual(mockAuthWhoResult);

            // start() should only have been called once (spawn called once)
            const { spawn } = await import('child_process');
            expect(spawn).toHaveBeenCalledTimes(1);

            // Both RPC requests; the startup handshake (daemon/hello) goes through wireConnection
            expect(mockConnection.sendRequest).toHaveBeenCalledTimes(2);
        });

        it('should not restart if already connected', async () => {
            const mockResult = {
                activeProfile: null,
                activeProfileIndex: null,
                profiles: [],
            };
            mockConnection.sendRequest.mockResolvedValue(mockResult);

            // Call twice
            await client.authList();
            await client.authList();

            // spawn should only be called once
            const { spawn } = await import('child_process');
            expect(spawn).toHaveBeenCalledTimes(1);
        });
    });

    describe('authList', () => {
        it('should call auth/list and return result', async () => {
            const mockResult = {
                activeProfile: 'test-profile',
                activeProfileIndex: 0,
                profiles: [
                    {
                        index: 0,
                        name: 'test-profile',
                        identity: 'user@example.com',
                        authMethod: 'DeviceCode',
                        cloud: 'Public',
                        environment: { url: 'https://org.crm.dynamics.com', displayName: 'Test Org' },
                        isActive: true,
                        createdAt: '2026-01-01T00:00:00Z',
                        lastUsedAt: '2026-03-01T00:00:00Z',
                    },
                ],
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.authList();

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('auth/list');
            expect(result).toEqual(mockResult);
            expect(result.profiles).toHaveLength(1);
            expect(mockLogChannel.debug).toHaveBeenCalledWith('Calling auth/list...');
        });
    });

    describe('authWho', () => {
        it('should call auth/who and return result', async () => {
            const mockResult = {
                index: 0,
                name: 'test',
                authMethod: 'DeviceCode',
                cloud: 'Public',
                tenantId: 'tenant-id',
                username: 'user@example.com',
                objectId: null,
                applicationId: null,
                tokenExpiresOn: null,
                tokenStatus: null,
                environment: null,
                createdAt: null,
                lastUsedAt: null,
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.authWho();

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('auth/who');
            expect(result).toEqual(mockResult);
            expect(mockLogChannel.debug).toHaveBeenCalledWith('Calling auth/who...');
        });
    });

    describe('authSelect', () => {
        it('should call auth/select with index param', async () => {
            const mockResult = {
                index: 1,
                name: 'prod',
                identity: 'admin@example.com',
                environment: 'https://org.crm.dynamics.com',
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.authSelect({ index: 1 });

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('auth/select', { index: 1 });
            expect(result).toEqual(mockResult);
        });

        it('should call auth/select with name param', async () => {
            const mockResult = {
                index: 0,
                name: 'dev',
                identity: 'dev@example.com',
                environment: null,
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.authSelect({ name: 'dev' });

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('auth/select', { name: 'dev' });
            expect(result).toEqual(mockResult);
        });
    });

    describe('envList', () => {
        it('should call env/list without filter', async () => {
            const mockResult = {
                filter: null,
                environments: [],
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.envList();

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('env/list', {});
            expect(result).toEqual(mockResult);
        });

        it('should call env/list with filter', async () => {
            const mockResult = {
                filter: 'prod',
                environments: [
                    {
                        id: '123',
                        environmentId: 'env-123',
                        friendlyName: 'Production',
                        uniqueName: 'org_prod',
                        apiUrl: 'https://org.crm.dynamics.com/api/data/v9.2',
                        url: 'https://org.crm.dynamics.com',
                        type: 'Production',
                        state: 'Ready',
                        region: 'NA',
                        version: '9.2.0.0',
                        isActive: true,
                    },
                ],
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.envList('prod');

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('env/list', { filter: 'prod' });
            expect(result.environments).toHaveLength(1);
        });
    });

    describe('envSelect', () => {
        it('should call env/select with environment param', async () => {
            const mockResult = {
                url: 'https://org.crm.dynamics.com',
                displayName: 'Production',
                uniqueName: 'org_prod',
                environmentId: 'env-123',
                resolutionMethod: 'url',
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.envSelect('https://org.crm.dynamics.com');

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('env/select', {
                environment: 'https://org.crm.dynamics.com',
            });
            expect(result).toEqual(mockResult);
        });
    });

    describe('querySql', () => {
        it('should call query/sql with params', async () => {
            const mockResult = {
                success: true,
                entityName: 'account',
                columns: [{ logicalName: 'name', alias: null, displayName: 'Name', dataType: 'String', linkedEntityAlias: null }],
                records: [{ name: 'Contoso' }],
                count: 1,
                totalCount: null,
                moreRecords: false,
                pagingCookie: null,
                pageNumber: 1,
                isAggregate: false,
                executedFetchXml: null,
                executionTimeMs: 42,
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const params = { sql: 'SELECT name FROM account', top: 10 };
            const result = await client.querySql(params);

            expect(mockConnection.sendRequest).toHaveBeenCalledWith(expect.objectContaining({ method: 'query/sql' }), params);
            expect(result.count).toBe(1);
            expect(result.records[0]).toEqual({ name: 'Contoso' });
        });
    });

    describe('queryFetch', () => {
        it('should call query/fetch with params', async () => {
            const mockResult = {
                success: true,
                entityName: 'contact',
                columns: [],
                records: [],
                count: 0,
                totalCount: null,
                moreRecords: false,
                pagingCookie: null,
                pageNumber: 1,
                isAggregate: false,
                executedFetchXml: '<fetch><entity name="contact" /></fetch>',
                executionTimeMs: 10,
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const params = { fetchXml: '<fetch><entity name="contact" /></fetch>' };
            const result = await client.queryFetch(params);

            expect(mockConnection.sendRequest).toHaveBeenCalledWith(expect.objectContaining({ method: 'query/fetch' }), params);
            expect(result.success).toBe(true);
        });
    });

    describe('envWho', () => {
        it('should call env/who and return result', async () => {
            const mockResult = {
                connectedAs: 'user@example.com',
                organizationName: 'Test Org',
                organizationId: 'org-123',
                userId: 'user-789',
                businessUnitId: 'bu-001',
                url: 'https://org.crm.dynamics.com',
                uniqueName: 'org',
                version: '9.2.0.0',
                environmentType: null,
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.envWho();

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('env/who');
            expect(result).toEqual(mockResult);
            expect(mockLogChannel.debug).toHaveBeenCalledWith('Calling env/who...');
        });
    });

    describe('envConfigGet', () => {
        it('should call env/config/get with environmentUrl', async () => {
            const mockResult = {
                environmentUrl: 'https://org.crm.dynamics.com',
                label: 'Production',
                type: 'Production',
                color: '#FF0000',
                resolvedType: 'Production',
                resolvedColor: 'Red',
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.envConfigGet('https://org.crm.dynamics.com');

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('env/config/get', {
                environmentUrl: 'https://org.crm.dynamics.com',
            });
            expect(result).toEqual(mockResult);
        });

        it('should handle null config values', async () => {
            const mockResult = {
                environmentUrl: 'https://dev.crm.dynamics.com',
                label: null,
                type: null,
                color: null,
                resolvedType: 'Default',
                resolvedColor: 'Default',
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.envConfigGet('https://dev.crm.dynamics.com');

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('env/config/get', {
                environmentUrl: 'https://dev.crm.dynamics.com',
            });
            expect(result).toEqual(mockResult);
        });
    });

    describe('envConfigSet', () => {
        it('should call env/config/set with all params', async () => {
            const mockResult = {
                environmentUrl: 'https://org.crm.dynamics.com',
                label: 'Production',
                type: 'Production',
                color: '#FF0000',
                saved: true,
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const params = {
                environmentUrl: 'https://org.crm.dynamics.com',
                label: 'Production',
                type: 'Production',
                color: '#FF0000',
            };
            const result = await client.envConfigSet(params);

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('env/config/set', params);
            expect(result.saved).toBe(true);
        });

        it('should call env/config/set with only required params', async () => {
            const mockResult = {
                environmentUrl: 'https://org.crm.dynamics.com',
                saved: true,
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const params = {
                environmentUrl: 'https://org.crm.dynamics.com',
            };
            const result = await client.envConfigSet(params);

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('env/config/set', params);
            expect(result.saved).toBe(true);
        });
    });

    describe('queryComplete', () => {
        it('should call query/complete with sql and cursorOffset', async () => {
            const mockResult = {
                items: [
                    { label: 'account', insertText: 'account', kind: 'table', detail: null, description: null, sortOrder: 0 },
                    { label: 'accountid', insertText: 'accountid', kind: 'column', detail: null, description: null, sortOrder: 1 },
                ],
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const params = { sql: 'SELECT * FROM acc', cursorOffset: 18 };
            const result = await client.queryComplete(params);

            expect(mockConnection.sendRequest).toHaveBeenCalledWith(expect.objectContaining({ method: 'query/complete' }), params);
            expect(result.items).toHaveLength(2);
        });
    });

    describe('queryHistoryList', () => {
        it('should call query/history/list without params', async () => {
            const mockResult = {
                entries: [],
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.queryHistoryList();

            expect(mockConnection.sendRequest).toHaveBeenCalledWith(expect.objectContaining({ method: 'query/history/list' }), {});
            expect(result.entries).toHaveLength(0);
        });

        it('should call query/history/list with search and limit', async () => {
            const mockResult = {
                entries: [
                    { id: 'h-1', sql: 'SELECT name FROM account', rowCount: null, executionTimeMs: null, environmentUrl: null, executedAt: '2026-03-01T00:00:00Z' },
                ],
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.queryHistoryList('account', 10);

            expect(mockConnection.sendRequest).toHaveBeenCalledWith(expect.objectContaining({ method: 'query/history/list' }), {
                search: 'account',
                limit: 10,
            });
            expect(result.entries).toHaveLength(1);
        });

        it('should call query/history/list with only search', async () => {
            const mockResult = {
                entries: [],
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.queryHistoryList('contact');

            expect(mockConnection.sendRequest).toHaveBeenCalledWith(expect.objectContaining({ method: 'query/history/list' }), {
                search: 'contact',
            });
            expect(result.entries).toHaveLength(0);
        });
    });

    describe('queryHistoryDelete', () => {
        it('should call query/history/delete with id', async () => {
            const mockResult = {
                deleted: true,
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.queryHistoryDelete('h-123');

            expect(mockConnection.sendRequest).toHaveBeenCalledWith(expect.objectContaining({ method: 'query/history/delete' }), {
                id: 'h-123',
            });
            expect(result.deleted).toBe(true);
        });
    });

    describe('queryExport', () => {
        it('should call query/export with params', async () => {
            const mockResult = {
                content: 'name\nContoso\nAdventureWorks',
                format: 'csv',
                rowCount: 2,
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const params = { sql: 'SELECT name FROM account', format: 'csv', includeHeaders: true, top: 100 };
            const result = await client.queryExport(params);

            expect(mockConnection.sendRequest).toHaveBeenCalledWith(expect.objectContaining({ method: 'query/export' }), params);
            expect(result.rowCount).toBe(2);
            expect(result.format).toBe('csv');
        });

        it('should call query/export with only required params', async () => {
            const mockResult = {
                content: '{"records":[]}',
                format: 'json',
                rowCount: 0,
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const params = { sql: 'SELECT name FROM contact' };
            const result = await client.queryExport(params);

            expect(mockConnection.sendRequest).toHaveBeenCalledWith(expect.objectContaining({ method: 'query/export' }), params);
            expect(result.rowCount).toBe(0);
        });
    });

    describe('queryExplain', () => {
        it('should call query/explain with sql', async () => {
            const mockResult = {
                plan: '<fetch><entity name="account"><attribute name="name" /></entity></fetch>',
                format: 'fetchxml',
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.queryExplain({ sql: 'SELECT name FROM account' });

            expect(mockConnection.sendRequest).toHaveBeenCalledWith(expect.objectContaining({ method: 'query/explain' }), {
                sql: 'SELECT name FROM account',
            });
            expect(result.format).toBe('fetchxml');
        });
    });

    describe('profilesCreate', () => {
        it('should call profiles/create with params', async () => {
            const mockResult = {
                index: 1,
                name: 'new-profile',
                identity: 'admin@example.com',
                authMethod: 'ClientSecret',
                environment: 'https://org.crm.dynamics.com',
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const params = {
                name: 'new-profile',
                authMethod: 'ClientSecret',
                environmentUrl: 'https://org.crm.dynamics.com',
                applicationId: 'app-123',
                clientSecret: 'secret-456',
                tenantId: 'tenant-789',
            };
            const result = await client.profilesCreate(params);

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('profiles/create', params);
            expect(result.index).toBe(1);
            expect(result.name).toBe('new-profile');
        });

        it('should call profiles/create with minimal params', async () => {
            const mockResult = {
                index: 0,
                name: null,
                identity: 'unknown',
                authMethod: 'DeviceCode',
                environment: null,
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const params = {
                authMethod: 'DeviceCode',
            };
            const result = await client.profilesCreate(params);

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('profiles/create', params);
            expect(result.index).toBe(0);
        });
    });

    describe('profilesDelete', () => {
        it('should call profiles/delete with index', async () => {
            const mockResult = {
                deleted: true,
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.profilesDelete({ index: 1 });

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('profiles/delete', { index: 1 });
            expect(result.deleted).toBe(true);
        });

        it('should call profiles/delete with name', async () => {
            const mockResult = {
                deleted: true,
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.profilesDelete({ name: 'old-profile' });

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('profiles/delete', { name: 'old-profile' });
            expect(result.deleted).toBe(true);
        });
    });

    describe('profilesRename', () => {
        it('should call profiles/rename with currentName and newName', async () => {
            const mockResult = {
                index: 0,
                previousName: 'old-name',
                newName: 'new-name',
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.profilesRename('old-name', 'new-name');

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('profiles/rename', {
                currentName: 'old-name',
                newName: 'new-name',
            });
            expect(result.previousName).toBe('old-name');
            expect(result.newName).toBe('new-name');
        });
    });

    describe('profilesInvalidate', () => {
        it('should call profiles/invalidate with profile name', async () => {
            const mockResult = {
                profileName: 'test-profile',
                invalidated: true,
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.profilesInvalidate('test-profile');

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('profiles/invalidate', {
                profileName: 'test-profile',
            });
            expect(result.invalidated).toBe(true);
        });
    });

    describe('solutionsList', () => {
        it('should call solutions/list without params', async () => {
            const mockResult = {
                solutions: [],
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.solutionsList();

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('solutions/list', {});
            expect(result.solutions).toHaveLength(0);
        });

        it('should call solutions/list with filter and includeManaged', async () => {
            const mockResult = {
                solutions: [
                    {
                        id: 'sol-123',
                        uniqueName: 'MySolution',
                        friendlyName: 'My Solution',
                        version: '1.0.0.0',
                        isManaged: false,
                        publisherName: 'TestPublisher',
                        description: 'A test solution',
                    },
                ],
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.solutionsList('My', true);

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('solutions/list', {
                filter: 'My',
                includeManaged: true,
            });
            expect(result.solutions).toHaveLength(1);
        });
    });

    describe('metadataEntities', () => {
        it('should call metadata/entities and return result', async () => {
            const mockResult = {
                entities: [
                    { logicalName: 'account', schemaName: 'Account', displayName: 'Account', isCustomEntity: false, isManaged: false, ownershipType: 'UserOwned', objectTypeCode: 1, description: null },
                    { logicalName: 'contact', schemaName: 'Contact', displayName: 'Contact', isCustomEntity: false, isManaged: false, ownershipType: 'UserOwned', objectTypeCode: 2, description: null },
                ],
                intersectHiddenCount: 0,
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.metadataEntities();

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('metadata/entities', { includeIntersect: false });
            expect(result.entities).toHaveLength(2);
            expect(result.entities[0].logicalName).toBe('account');
        });
    });

    describe('metadataEntity', () => {
        it('should call metadata/entity with logicalName', async () => {
            const mockResult = {
                entity: {
                    logicalName: 'account',
                    schemaName: 'Account',
                    displayName: 'Account',
                    isCustomEntity: false,
                    isManaged: false,
                    ownershipType: 'UserOwned',
                    objectTypeCode: 1,
                    description: null,
                    primaryIdAttribute: 'accountid',
                    primaryNameAttribute: 'name',
                    entitySetName: 'accounts',
                    isActivity: false,
                    attributes: [],
                    oneToManyRelationships: [],
                    manyToOneRelationships: [],
                    manyToManyRelationships: [],
                    keys: [],
                    privileges: [],
                    globalOptionSets: [],
                },
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const result = await client.metadataEntity('account', true);

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('metadata/entity', {
                logicalName: 'account',
                includeGlobalOptionSets: true,
            });
            expect(result.entity.logicalName).toBe('account');
        });
    });

    describe('onDeviceCode', () => {
        it('should register notification handler on connection', async () => {
            // Must start the daemon first so connection exists
            mockConnection.sendRequest.mockResolvedValueOnce({
                activeProfile: null,
                activeProfileIndex: null,
                profiles: [],
            });
            await client.authList(); // triggers start()

            const handler = vi.fn();
            client.onDeviceCode(handler);

            expect(mockConnection.onNotification).toHaveBeenCalledWith('auth/deviceCode', handler);
        });

        it('should queue handler if called before connection is established', async () => {
            // Needs an unconnected client to test queuing behaviour
            vi.clearAllMocks();
            const unconnectedClient = new DaemonClient('/test/extension', mockLogChannel as any);
            const handler = vi.fn();

            // Should NOT throw — queues for deferred registration
            expect(() => unconnectedClient.onDeviceCode(handler)).not.toThrow();

            // Handler not yet registered (no connection)
            expect(mockConnection.onNotification).not.toHaveBeenCalled();

            // Now connect — handler should be flushed
            // The startup handshake is answered by wireConnection; this is the authList RPC
            mockConnection.sendRequest.mockResolvedValueOnce({ profiles: [] });
            await unconnectedClient.authList();

            expect(mockConnection.onNotification).toHaveBeenCalledWith('auth/deviceCode', handler);
        });
    });

    describe('dispose', () => {
        it('should clean up connection and process', async () => {
            // Start the daemon first
            mockConnection.sendRequest.mockResolvedValueOnce({
                activeProfile: null,
                activeProfileIndex: null,
                profiles: [],
            });
            await client.authList();

            client.dispose();

            expect(mockConnection.dispose).toHaveBeenCalled();
            expect(mockProcess.kill).toHaveBeenCalled();
        });

        it('should handle dispose when not connected', () => {
            // Needs a client that has never been connected
            vi.clearAllMocks();
            const unconnectedClient = new DaemonClient('/test/extension', mockLogChannel as any);

            // Should not throw
            unconnectedClient.dispose();

            expect(mockConnection.dispose).not.toHaveBeenCalled();
            expect(mockProcess.kill).not.toHaveBeenCalled();
        });
    });

    describe('restart', () => {
        // Regression test for shakedown M9:
        // TypeError: Cannot read properties of null (reading 'removeListener')
        // Cause: the process exit handler fired in the window between the startup handshake
        // completing and start() calling this.process.removeListener(), setting this.process
        // to null before the removeListener guard was added.

        it('should restart the daemon after a clean stop', async () => {
            // client is already connected (see outer beforeEach)
            mockConnection.sendRequest.mockResolvedValue({
                activeProfile: null,
                activeProfileIndex: null,
                profiles: [],
            });

            await expect(client.restart()).resolves.not.toThrow();

            // After restart, spawn should have been called a second time
            const { spawn } = await import('child_process');
            expect(spawn).toHaveBeenCalled();
        });

        it('should not throw when process is null at restart time', async () => {
            // Simulate the daemon having exited (process set to null by exit handler)
            // before restart is called — the pre-fix code would NPE on removeListener
            // because start() would set this.process = spawn(...) but if process had
            // already been null, no stale listener needed removal.
            // This test exercises the null-guarded restart path directly.
            vi.clearAllMocks();
            const freshClient = new DaemonClient('/test/extension', mockLogChannel as any);

            // Connect the client
            mockConnection.sendRequest.mockResolvedValue({
                activeProfile: null,
                activeProfileIndex: null,
                profiles: [],
            });
            await freshClient.authList();
            vi.clearAllMocks();

            // Simulate daemon process exiting and setting process to null
            // (mirrors the post-startup exit handler in start())
            (freshClient as any).process = null;
            (freshClient as any).connection = null;
            (freshClient as any)._state = 'error';

            // restart() should not throw even though process is already null
            mockConnection.sendRequest.mockResolvedValue({
                activeProfile: null,
                activeProfileIndex: null,
                profiles: [],
            });

            await expect(freshClient.restart()).resolves.not.toThrow();
        });

        it('should not throw when restart is called on a never-started client', async () => {
            vi.clearAllMocks();
            const unconnectedClient = new DaemonClient('/test/extension', mockLogChannel as any);

            mockConnection.sendRequest.mockResolvedValue({
                activeProfile: null,
                activeProfileIndex: null,
                profiles: [],
            });

            // Should not throw — process and connection are both null, null-guards protect removeListener
            await expect(unconnectedClient.restart()).resolves.not.toThrow();
        });
    });

    // AC-16, AC-17, AC-18: profileName parameter is positional and optional
    describe('environmentVariablesSyncDeploymentSettings', () => {
        it('should pass cancellation token to sendRequest when provided', async () => {
            const mockResult = {
                filePath: '/test/deployment-settings.json',
                environmentVariables: { added: 1, removed: 0, preserved: 2 },
                connectionReferences: { added: 0, removed: 0, preserved: 1 },
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            const mockToken = { isCancellationRequested: false, onCancellationRequested: vi.fn() };
            const result = await client.environmentVariablesSyncDeploymentSettings(
                'MySolution', '/test/file.json', undefined, undefined, mockToken,
            );

            expect(mockConnection.sendRequest).toHaveBeenCalledWith(
                'environmentVariables/syncDeploymentSettings',
                { solutionId: 'MySolution', filePath: '/test/file.json' },
                mockToken,
            );
            expect(result).toEqual(mockResult);
        });

        it('should not pass token when none provided', async () => {
            const mockResult = {
                filePath: '/test/deployment-settings.json',
                environmentVariables: { added: 0, removed: 0, preserved: 0 },
                connectionReferences: { added: 0, removed: 0, preserved: 0 },
            };
            mockConnection.sendRequest.mockResolvedValueOnce(mockResult);

            await client.environmentVariablesSyncDeploymentSettings('MySolution', '/test/file.json');

            expect(mockConnection.sendRequest).toHaveBeenCalledWith(
                'environmentVariables/syncDeploymentSettings',
                { solutionId: 'MySolution', filePath: '/test/file.json' },
            );
        });
    });

    // GH #2142: the daemon requires a name or an id for an assembly or package upload.
    describe('pluginsRegisterAssembly and pluginsRegisterPackage', () => {
        const ID = '0f8fad5b-d9cb-469f-a165-70867728950e';

        it('sends the selected assembly id with the content, and no name', async () => {
            mockConnection.sendRequest.mockResolvedValueOnce({ id: ID });

            const result = await client.pluginsRegisterAssembly({ id: ID }, 'TVqQ', undefined, 'https://a.crm.dynamics.com', 'dev');

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('plugins/registerAssembly', {
                id: ID, content: 'TVqQ', environmentUrl: 'https://a.crm.dynamics.com', profileName: 'dev',
            });
            expect(result).toEqual({ id: ID });
        });

        it('sends the selected package id with the content and solution, and no name', async () => {
            mockConnection.sendRequest.mockResolvedValueOnce({ id: ID });

            await client.pluginsRegisterPackage({ id: ID }, 'UEsD', 'MySolution');

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('plugins/registerPackage', {
                id: ID, content: 'UEsD', solutionName: 'MySolution',
            });
        });

        it('sends a name, and no id, when the target is a name', async () => {
            mockConnection.sendRequest.mockResolvedValueOnce({ id: ID });

            await client.pluginsRegisterAssembly({ name: 'Contoso.Plugins' }, 'TVqQ');

            expect(mockConnection.sendRequest).toHaveBeenCalledWith('plugins/registerAssembly', {
                name: 'Contoso.Plugins', content: 'TVqQ',
            });
        });
    });
});
