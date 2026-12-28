import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';

import { describe, it, expect, vi, beforeEach } from 'vitest';
import type { ProfileInfo } from '../../types.js';

// ── Mock: vscode ─────────────────────────────────────────────────────────────

const mockFireFn = vi.fn();

vi.mock('vscode', () => ({
    TreeItem: class TreeItem {
        label: string;
        collapsibleState: number;
        id?: string;
        description?: string;
        tooltip?: string;
        contextValue?: string;
        iconPath?: unknown;
        constructor(label: string, collapsibleState: number) {
            this.label = label;
            this.collapsibleState = collapsibleState;
        }
    },
    TreeItemCollapsibleState: { None: 0, Collapsed: 1, Expanded: 2 },
    ThemeIcon: class ThemeIcon {
        id: string;
        constructor(id: string) { this.id = id; }
    },
    EventEmitter: class EventEmitter {
        event = vi.fn();
        fire = mockFireFn;
        dispose = vi.fn();
    },
    commands: {
        executeCommand: vi.fn(),
    },
}));

// ── Import after mocks ────────────────────────────────────────────────────────

import {
    ProfileTreeItem,
    ProfileTreeDataProvider,
    EnvironmentTreeItem,
    ManualUrlTreeItem,
    ErrorTreeItem,
    getProfileId,
} from '../../views/profileTreeView.js';

// ── Helpers ───────────────────────────────────────────────────────────────────

function makeProfile(overrides: Partial<ProfileInfo> = {}): ProfileInfo {
    return {
        index: 0,
        name: 'dev',
        identity: 'user@example.com',
        authMethod: 'DeviceCode',
        cloud: 'Public',
        environment: { url: 'https://dev.crm.dynamics.com', displayName: 'Dev Org', environmentId: null },
        isActive: false,
        createdAt: '2026-01-01T00:00:00Z',
        lastUsedAt: '2026-03-01T00:00:00Z',
        ...overrides,
    };
}

function makeDaemonClient(profiles: ProfileInfo[] = []) {
    return {
        authList: vi.fn().mockResolvedValue({ activeProfile: null, activeProfileIndex: null, profiles }),
    };
}

function makeLogChannel() {
    return { trace: vi.fn(), debug: vi.fn(), info: vi.fn(), warn: vi.fn(), error: vi.fn() };
}

// ── getProfileId tests ───────────────────────────────────────────────────────

describe('getProfileId', () => {
    it('names the account, the index and the saved profile', () => {
        const profile = makeProfile({ index: 2, profileIdentity: 'id-dev', identity: 'user@example.com', authMethod: 'DeviceCode', cloud: 'Public' });
        expect(getProfileId(profile)).toBe('profile://user@example.com//DeviceCode//Public//2//id-dev');
    });

    it('matches ProfileTreeItem.id for the same profile', () => {
        const profile = makeProfile();
        const item = new ProfileTreeItem(profile);
        expect(getProfileId(profile)).toBe(item.id);
    });
});

// ── ProfileTreeItem tests ─────────────────────────────────────────────────────

describe('ProfileTreeItem', () => {
    it('uses profile name as label', () => {
        const profile = makeProfile({ name: 'production' });
        const item = new ProfileTreeItem(profile);
        expect(item.label).toBe('production');
    });

    it('falls back to index-based label when name is null', () => {
        const profile = makeProfile({ name: null, index: 3 });
        const item = new ProfileTreeItem(profile);
        expect(item.label).toBe('Profile 3');
    });

    it('sets description to environment displayName', () => {
        const profile = makeProfile({ environment: { url: 'https://dev.crm.dynamics.com', displayName: 'Dev Org', environmentId: null } });
        const item = new ProfileTreeItem(profile);
        expect(item.description).toBe('Dev Org');
    });

    it('sets description to "(no environment)" when environment is null', () => {
        const profile = makeProfile({ environment: null });
        const item = new ProfileTreeItem(profile);
        expect(item.description).toBe('(no environment)');
    });

    it('offers Select Profile on inactive profiles only, and every other profile action on both', () => {
        const { menus } = JSON.parse(readFileSync(resolve(__dirname, '../../../package.json'), 'utf8')).contributes;
        const offered = (isActive: boolean) => {
            const { contextValue } = new ProfileTreeItem(makeProfile({ isActive }));
            return menus['view/item/context'].filter(({ when }: { when: string }) => {
                const [, equal, pattern] = /viewItem (?:== (\w+)|=~ \/(.+)\/)$/.exec(when) ?? [];
                return equal ? equal === contextValue : pattern && new RegExp(pattern).test(contextValue ?? '');
            }).map(({ command }: { command: string }) => command);
        };
        const others = ['profileDetails', 'renameProfile', 'deleteProfile', 'invalidateProfile', 'moveProfileUp', 'moveProfileDown'].map(c => `ppds.${c}`);
        expect(offered(true)).toEqual(others);
        expect(offered(false)).toEqual(['ppds.selectProfile', ...others]);
    });

    it('active profile gets pass-filled icon', () => {
        const profile = makeProfile({ isActive: true });
        const item = new ProfileTreeItem(profile);
        expect((item.iconPath as any).id).toBe('pass-filled');
    });

    it('inactive profile gets account icon', () => {
        const profile = makeProfile({ isActive: false });
        const item = new ProfileTreeItem(profile);
        expect((item.iconPath as any).id).toBe('account');
    });

    it('tooltip contains all profile fields', () => {
        const profile = makeProfile({
            name: 'dev',
            identity: 'dev@example.com',
            authMethod: 'ClientSecret',
            cloud: 'Public',
            environment: { url: 'https://dev.crm.dynamics.com', displayName: 'Dev Org', environmentId: null },
            isActive: true,
        });
        const item = new ProfileTreeItem(profile);
        expect(item.tooltip).toContain('dev');
        expect(item.tooltip).toContain('dev@example.com');
        expect(item.tooltip).toContain('ClientSecret');
        expect(item.tooltip).toContain('Public');
        expect(item.tooltip).toContain('Dev Org');
        expect(item.tooltip).toContain('Active');
    });

    it('tooltip handles null environment', () => {
        const profile = makeProfile({ environment: null });
        const item = new ProfileTreeItem(profile);
        // Should not throw; environment section simply omitted
        expect(item.tooltip).toBeTruthy();
        expect(item.tooltip).not.toContain('Environment:');
    });

    it('tooltip handles null name', () => {
        const profile = makeProfile({ name: null });
        const item = new ProfileTreeItem(profile);
        expect(item.tooltip).toContain('(unnamed)');
    });

    it('keeps its id when the profile is renamed, selected or given another environment', () => {
        const before = new ProfileTreeItem(makeProfile({ profileIdentity: 'id-dev' }));
        const after = new ProfileTreeItem(makeProfile({ profileIdentity: 'id-dev', name: 'renamed', isActive: true, environment: null }));
        expect(after.id).toBe(before.id);
    });

    it('produces consistent id across multiple instantiations', () => {
        const profile = makeProfile();
        const item1 = new ProfileTreeItem(profile);
        const item2 = new ProfileTreeItem(profile);
        expect(item1.id).toBe(item2.id);
    });

    it('produces different ids for different auth methods', () => {
        const p1 = makeProfile({ authMethod: 'DeviceCode' });
        const p2 = makeProfile({ authMethod: 'ClientSecret' });
        expect(new ProfileTreeItem(p1).id).not.toBe(new ProfileTreeItem(p2).id);
    });
});

// ── ProfileTreeDataProvider tests ─────────────────────────────────────────────

describe('ProfileTreeDataProvider', () => {
    beforeEach(() => {
        vi.clearAllMocks();
    });

    it('getTreeItem returns the element unchanged', async () => {
        const daemon = makeDaemonClient();
        const provider = new ProfileTreeDataProvider(daemon as any, makeLogChannel() as any);
        const profile = makeProfile();
        const item = new ProfileTreeItem(profile);
        expect(provider.getTreeItem(item)).toBe(item);
    });

    it('getChildren returns environment children for a profile node', async () => {
        const daemon = makeDaemonClient();
        const provider = new ProfileTreeDataProvider(daemon as any, makeLogChannel() as any);
        const profile = makeProfile(); // non-active, has environment
        const item = new ProfileTreeItem(profile);
        const children = await provider.getChildren(item);

        // Non-active profile with an environment: EnvironmentTreeItem + ManualUrlTreeItem
        expect(children).toHaveLength(2);
        expect(children[0]).toBeInstanceOf(EnvironmentTreeItem);
        expect(children[1]).toBeInstanceOf(ManualUrlTreeItem);
    });

    it('environment nodes have no click command, default or not (#1726)', () => {
        const nonDefault = new EnvironmentTreeItem('https://prod.crm.dynamics.com', 'Prod Org', null, false, 'discovered');
        const isDefault = new EnvironmentTreeItem('https://dev.crm.dynamics.com', 'Dev Org', null, true, 'saved');
        expect((nonDefault as { command?: unknown }).command).toBeUndefined();
        expect((isDefault as { command?: unknown }).command).toBeUndefined();
        expect(new ManualUrlTreeItem().label).toBe('Set Default Environment by URL...');
    });

    it('getChildren returns empty array for a leaf element', async () => {
        const daemon = makeDaemonClient();
        const provider = new ProfileTreeDataProvider(daemon as any, makeLogChannel() as any);
        const leaf = new EnvironmentTreeItem('https://dev.crm.dynamics.com', 'Dev Org', null, false, 'saved');
        const children = await provider.getChildren(leaf);
        expect(children).toEqual([]);
    });

    it('getChildren returns ProfileTreeItems for each profile', async () => {
        const profiles = [
            makeProfile({ index: 0, name: 'dev', isActive: false }),
            makeProfile({ index: 1, name: 'prod', isActive: true }),
        ];
        const daemon = makeDaemonClient(profiles);
        const provider = new ProfileTreeDataProvider(daemon as any, makeLogChannel() as any);

        const children = await provider.getChildren();

        expect(daemon.authList).toHaveBeenCalledOnce();
        expect(children).toHaveLength(2);
        expect(children[0]).toBeInstanceOf(ProfileTreeItem);
        expect(children[0].label).toBe('dev');
        expect(children[1].label).toBe('prod');
    });

    it('getChildren returns empty array when no profiles', async () => {
        const daemon = makeDaemonClient([]);
        const provider = new ProfileTreeDataProvider(daemon as any, makeLogChannel() as any);

        const children = await provider.getChildren();

        expect(children).toEqual([]);
    });

    it('getChildren returns ErrorTreeItem when daemon throws', async () => {
        const daemon = { authList: vi.fn().mockRejectedValue(new Error('daemon not available')) };
        const provider = new ProfileTreeDataProvider(daemon as any, makeLogChannel() as any);

        const children = await provider.getChildren();

        expect(children).toHaveLength(1);
        expect(children[0]).toBeInstanceOf(ErrorTreeItem);
        expect(children[0].label).toBe('Failed to load profiles — click to retry');
    });

    it('getChildren returns timeout ErrorTreeItem when authList hangs', async () => {
        vi.useFakeTimers();
        const daemon = { authList: vi.fn().mockReturnValue(new Promise(() => {})) };
        const provider = new ProfileTreeDataProvider(daemon as any, makeLogChannel() as any);

        const childrenPromise = provider.getChildren();
        await vi.advanceTimersByTimeAsync(10_000);
        const children = await childrenPromise;

        expect(children).toHaveLength(1);
        expect(children[0]).toBeInstanceOf(ErrorTreeItem);
        expect(children[0].label).toBe('Daemon not responding — click to retry');
        vi.useRealTimers();
    });

    it('refresh fires onDidChangeTreeData event', () => {
        const daemon = makeDaemonClient();
        const provider = new ProfileTreeDataProvider(daemon as any, makeLogChannel() as any);

        provider.refresh();

        expect(mockFireFn).toHaveBeenCalledOnce();
    });

    it('dispose cleans up the event emitter', () => {
        const daemon = makeDaemonClient();
        const provider = new ProfileTreeDataProvider(daemon as any, makeLogChannel() as any);

        // Should not throw
        expect(() => provider.dispose()).not.toThrow();
    });

    describe('two profiles of one account', () => {
        const dev = makeProfile({ index: 1, name: 'dev', profileIdentity: 'id-dev', isActive: true });
        const test = makeProfile({ index: 2, name: 'test', profileIdentity: 'id-test' });

        it.each([
            ['with identities', [dev, test]],
            ['from a daemon that sends no identity', [dev, test].map(p => ({ ...p, profileIdentity: undefined }))],
        ])('have different tree ids, so a command gets the clicked row: %s', async (_what, profiles) => {
            const provider = new ProfileTreeDataProvider(makeDaemonClient(profiles) as any, makeLogChannel() as any);
            const items = await provider.getChildren() as ProfileTreeItem[];
            expect(items.map(i => i.profile.name)).toEqual(['dev', 'test']);
            // VS Code looks the item for a command up by its id; with a repeated id the later row wins.
            const byId = new Map(items.map(i => [i.id, i]));
            expect(items.map(i => byId.get(i.id)?.profile.name)).toEqual(['dev', 'test']);
        });

        it('Move Up moves the clicked one', async () => {
            const state = new Map<string, unknown>();
            const globalState = { get: (key: string) => state.get(key), update: async (key: string, value: unknown) => { state.set(key, value); } };
            const provider = new ProfileTreeDataProvider(makeDaemonClient([dev, test]) as any, makeLogChannel() as any, globalState as any);

            await provider.moveProfile(getProfileId(test), 'up');

            expect((await provider.getChildren()).map(i => i.label)).toEqual(['test', 'dev']);
        });
    });

    describe('profile ordering', () => {
        it('applies a sort order from globalState that was saved by account', async () => {
            const profiles = [
                makeProfile({ index: 0, name: 'alpha', identity: 'a@x.com', authMethod: 'DeviceCode', cloud: 'Public' }),
                makeProfile({ index: 1, name: 'beta', identity: 'b@x.com', authMethod: 'DeviceCode', cloud: 'Public' }),
                makeProfile({ index: 2, name: 'gamma', identity: 'c@x.com', authMethod: 'DeviceCode', cloud: 'Public' }),
            ];
            const daemon = makeDaemonClient(profiles);
            const sortOrder: Record<string, number> = {
                'profile://c@x.com//DeviceCode//Public': 0,
                'profile://a@x.com//DeviceCode//Public': 1,
                'profile://b@x.com//DeviceCode//Public': 2,
            };
            const globalState = {
                get: vi.fn().mockImplementation((key: string) => key === 'ppds.profiles.sortOrder' ? sortOrder : undefined),
                update: vi.fn(),
            };
            const provider = new ProfileTreeDataProvider(daemon as any, makeLogChannel() as any, globalState as any);

            const children = await provider.getChildren();

            expect(children).toHaveLength(3);
            expect(children[0].label).toBe('gamma');
            expect(children[1].label).toBe('alpha');
            expect(children[2].label).toBe('beta');
        });

        it('uses default order when no sort order in globalState', async () => {
            const profiles = [
                makeProfile({ index: 0, name: 'alpha' }),
                makeProfile({ index: 1, name: 'beta' }),
            ];
            const daemon = makeDaemonClient(profiles);
            const globalState = { get: vi.fn().mockReturnValue(undefined), update: vi.fn() };
            const provider = new ProfileTreeDataProvider(daemon as any, makeLogChannel() as any, globalState as any);

            const children = await provider.getChildren();

            expect(children).toHaveLength(2);
            expect(children[0].label).toBe('alpha');
            expect(children[1].label).toBe('beta');
        });
    });

    describe('the profile an environment node belongs to (#1727)', () => {
        it('a non-active profile\'s environment node carries that profile, not the active one', async () => {
            const daemon = { envList: vi.fn() };
            const provider = new ProfileTreeDataProvider(daemon as any, makeLogChannel() as any);
            const other = new ProfileTreeItem(makeProfile({ index: 2, name: 'test-b', isActive: false,
                environment: { url: 'https://b.crm.dynamics.com', displayName: 'B Org', environmentId: 'id-b' } }));
            const [node] = await provider.getChildren(other) as EnvironmentTreeItem[];
            expect(node).toBeInstanceOf(EnvironmentTreeItem);
            expect(node.envUrl).toBe('https://b.crm.dynamics.com');
            expect(node.profileName).toBe('test-b');
            expect(daemon.envList).not.toHaveBeenCalled();
        });

        it('an unnamed profile\'s node carries its index in the form the daemon reads as an index', async () => {
            const provider = new ProfileTreeDataProvider({ envList: vi.fn() } as any, makeLogChannel() as any);
            const unnamed = new ProfileTreeItem(makeProfile({ index: 3, name: null, isActive: false }));
            const [node] = await provider.getChildren(unnamed) as EnvironmentTreeItem[];
            expect(node.profileName).toBe('[3]');
        });

        it('the active profile\'s discovered and saved nodes carry the active profile', async () => {
            const daemon = { envList: vi.fn().mockResolvedValue({ environments: [
                { apiUrl: 'https://a.crm.dynamics.com', friendlyName: 'A', environmentId: 'id-a', source: 'discovered' },
            ] }) };
            const provider = new ProfileTreeDataProvider(daemon as any, makeLogChannel() as any);
            const active = new ProfileTreeItem(makeProfile({ index: 1, name: 'main', isActive: true,
                environment: { url: 'https://saved.crm.dynamics.com', displayName: 'Saved', environmentId: null } }));
            const nodes = (await provider.getChildren(active)).filter((c): c is EnvironmentTreeItem => c instanceof EnvironmentTreeItem);
            expect(nodes.map(n => [n.envUrl, n.profileName])).toEqual([
                ['https://saved.crm.dynamics.com', 'main'],
                ['https://a.crm.dynamics.com', 'main'],
            ]);
        });
    });
});
