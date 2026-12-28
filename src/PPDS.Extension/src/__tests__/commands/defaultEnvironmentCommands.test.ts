import { describe, it, expect, vi, beforeEach } from 'vitest';
import type { ProfileInfo } from '../../types.js';

// ── Mock: vscode ─────────────────────────────────────────────────────────────

const handlers = new Map<string, (...args: unknown[]) => unknown>();

vi.mock('vscode', () => ({
    TreeItem: class TreeItem {
        label: string;
        collapsibleState: number;
        command?: { command: string; title: string; arguments?: unknown[] };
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
        fire = vi.fn();
        dispose = vi.fn();
    },
    window: {
        showWarningMessage: vi.fn(),
        showInformationMessage: vi.fn(),
        showErrorMessage: vi.fn(),
        showInputBox: vi.fn(),
    },
    commands: {
        executeCommand: vi.fn(),
        registerCommand: vi.fn((id: string, fn: (...args: unknown[]) => unknown) => {
            handlers.set(id, fn);
            return { dispose: vi.fn() };
        }),
    },
}));

// ── Import after mocks ────────────────────────────────────────────────────────

import * as vscode from 'vscode';
import {
    CHANGE_DEFAULT_BUTTON,
    registerDefaultEnvironmentCommands,
    setDefaultEnvironment,
} from '../../commands/defaultEnvironmentCommands.js';
import {
    EnvironmentTreeItem,
    ProfileTreeDataProvider,
    ProfileTreeItem,
} from '../../views/profileTreeView.js';

// ── Fake daemon ───────────────────────────────────────────────────────────────

const DEV = { url: 'https://dev.crm.dynamics.com', displayName: 'Dev Org', environmentId: null };
const PROD = { url: 'https://prod.crm.dynamics.com', displayName: 'Prod Org', environmentId: null };

const IDENTITY = 'a1'.repeat(32);
/** The profile that the confirmation names, as the daemon gets it (#2156). */
const SHOWN = `work#${IDENTITY}`;

function activeProfile(overrides: Partial<ProfileInfo> = {}): ProfileInfo {
    return {
        index: 0,
        name: 'work',
        identity: 'user@example.com',
        profileIdentity: IDENTITY,
        authMethod: 'DeviceCode',
        cloud: 'Public',
        environment: DEV,
        isActive: true,
        createdAt: null,
        lastUsedAt: null,
        ...overrides,
    };
}

function fakeDaemon(profile: ProfileInfo | null = activeProfile()) {
    return {
        authList: vi.fn().mockResolvedValue({
            activeProfile: profile?.name ?? null,
            activeProfileIndex: profile?.index ?? null,
            profiles: profile ? [profile] : [],
        }),
        envList: vi.fn().mockResolvedValue({
            filter: null,
            environments: [DEV, PROD].map(e => ({
                id: e.url, environmentId: null, friendlyName: e.displayName, uniqueName: '',
                apiUrl: e.url, url: e.url, type: null, state: 'Enabled', region: null,
                version: null, isActive: e === DEV, source: 'discovered',
            })),
        }),
        envSelect: vi.fn().mockImplementation(async (url: string) => ({
            url, displayName: url === PROD.url ? PROD.displayName : url,
            uniqueName: null, environmentId: null, resolutionMethod: 'Url',
        })),
        envConfigSet: vi.fn().mockResolvedValue({ saved: true }),
        authSelect: vi.fn(),
    };
}

function makeContext() {
    return { subscriptions: [] as unknown[] } as unknown as import('vscode').ExtensionContext;
}

const log = { trace: vi.fn(), debug: vi.fn(), info: vi.fn(), warn: vi.fn(), error: vi.fn() };

beforeEach(() => {
    vi.clearAllMocks();
    handlers.clear();
});

// ── A click on an environment node ────────────────────────────────────────────

describe('clicking an environment in the Profiles tree (#1726)', () => {
    it('changes nothing: no node runs a command that reaches env/select or auth/select', async () => {
        const daemon = fakeDaemon();
        const onChanged = vi.fn();
        registerDefaultEnvironmentCommands(makeContext(), daemon as never, onChanged);
        // Even if every confirmation were accepted, a click must not reach the change.
        vi.mocked(vscode.window.showWarningMessage).mockResolvedValue(CHANGE_DEFAULT_BUTTON as never);

        const provider = new ProfileTreeDataProvider(daemon as never, log as never);
        const children = await provider.getChildren(new ProfileTreeItem(activeProfile()));
        const envNodes = children.filter((c): c is EnvironmentTreeItem => c instanceof EnvironmentTreeItem);
        expect(envNodes.map(n => n.envUrl)).toEqual([DEV.url, PROD.url]);

        for (const node of envNodes) {
            // VS Code runs TreeItem.command on a single click.
            expect(node.command).toBeUndefined();
            const cmd = node.command as { command: string; arguments?: unknown[] } | undefined;
            if (cmd) await handlers.get(cmd.command)?.(...(cmd.arguments ?? []));
        }

        expect(daemon.envSelect).not.toHaveBeenCalled();
        expect(daemon.authSelect).not.toHaveBeenCalled();
        expect(daemon.envConfigSet).not.toHaveBeenCalled();
        expect(onChanged).not.toHaveBeenCalled();
    });
});

// ── Set as Default (context menu) ─────────────────────────────────────────────

describe('ppds.setDefaultEnvironment', () => {
    it('asks for confirmation naming the profile, the current default and the new one, then changes it and says so', async () => {
        const daemon = fakeDaemon();
        const onChanged = vi.fn();
        registerDefaultEnvironmentCommands(makeContext(), daemon as never, onChanged);
        vi.mocked(vscode.window.showWarningMessage).mockResolvedValue(CHANGE_DEFAULT_BUTTON as never);

        await handlers.get('ppds.setDefaultEnvironment')!(
            new EnvironmentTreeItem(PROD.url, PROD.displayName, null, false, 'discovered'));

        const [message, options, button] = vi.mocked(vscode.window.showWarningMessage).mock.calls[0] as unknown as
            [string, { modal: boolean; detail: string }, string];
        expect(message).toBe(
            'Change the default environment for profile "work" from Dev Org (https://dev.crm.dynamics.com) '
            + 'to Prod Org (https://prod.crm.dynamics.com)?');
        expect(options.modal).toBe(true);
        expect(options.detail).toContain('CLI and MCP server');
        expect(button).toBe(CHANGE_DEFAULT_BUTTON);

        expect(daemon.envSelect).toHaveBeenCalledExactlyOnceWith(PROD.url, SHOWN);
        expect(onChanged).toHaveBeenCalledOnce();
        expect(vscode.window.showInformationMessage).toHaveBeenCalledWith(
            'Default environment for profile "work" changed from Dev Org (https://dev.crm.dynamics.com) '
            + 'to Prod Org (https://prod.crm.dynamics.com).');
    });

    it('shows an error, no success message and refreshes nothing when the confirmed env/select fails', async () => {
        const daemon = fakeDaemon();
        daemon.envSelect.mockRejectedValue(new Error('Environment not found'));
        const onChanged = vi.fn();
        registerDefaultEnvironmentCommands(makeContext(), daemon as never, onChanged);
        vi.mocked(vscode.window.showWarningMessage).mockResolvedValue(CHANGE_DEFAULT_BUTTON as never);

        await handlers.get('ppds.setDefaultEnvironment')!(
            new EnvironmentTreeItem(PROD.url, PROD.displayName, null, false, 'discovered'));

        expect(daemon.envSelect).toHaveBeenCalledExactlyOnceWith(PROD.url, SHOWN);
        expect(vscode.window.showErrorMessage).toHaveBeenCalledOnce();
        expect(vi.mocked(vscode.window.showErrorMessage).mock.calls[0][0]).toBe(
            'Failed to set default environment: Environment not found');
        expect(vscode.window.showInformationMessage).not.toHaveBeenCalled();
        expect(onChanged).not.toHaveBeenCalled();
    });

    it('sends nothing when the user cancels or dismisses the confirmation', async () => {
        const daemon = fakeDaemon();
        vi.mocked(vscode.window.showWarningMessage).mockResolvedValue(undefined);

        const outcome = await setDefaultEnvironment(daemon, { envUrl: PROD.url, envDisplayName: PROD.displayName });

        expect(outcome).toBe('cancelled');
        expect(daemon.envSelect).not.toHaveBeenCalled();
    });

    it('does not ask or send when the environment is already the default', async () => {
        const daemon = fakeDaemon();
        const confirm = vi.fn();

        const outcome = await setDefaultEnvironment(
            daemon, { envUrl: `${DEV.url}/`, envDisplayName: DEV.displayName }, confirm);

        expect(outcome).toBe('unchanged');
        expect(confirm).not.toHaveBeenCalled();
        expect(daemon.envSelect).not.toHaveBeenCalled();
    });

    it('names "(none)" when the profile has no default yet', async () => {
        const daemon = fakeDaemon(activeProfile({ environment: null }));
        const confirm = vi.fn().mockResolvedValue(true);

        await setDefaultEnvironment(daemon, { envUrl: PROD.url, envDisplayName: PROD.displayName }, confirm);

        expect(confirm.mock.calls[0][0]).toBe(
            'Change the default environment for profile "work" from (none) to Prod Org (https://prod.crm.dynamics.com)?');
        expect(daemon.envSelect).toHaveBeenCalledExactlyOnceWith(PROD.url, SHOWN);
    });

    it('refuses without sending when there is no active profile', async () => {
        const daemon = fakeDaemon(null);
        const confirm = vi.fn();

        const outcome = await setDefaultEnvironment(daemon, { envUrl: PROD.url, envDisplayName: PROD.displayName }, confirm);

        expect(outcome).toBe('no-active-profile');
        expect(confirm).not.toHaveBeenCalled();
        expect(daemon.envSelect).not.toHaveBeenCalled();
    });
});

// ── Set Default Environment by URL ────────────────────────────────────────────

describe('ppds.switchProfileEnvironmentManual', () => {
    const NEW_URL = 'https://other.crm.dynamics.com';

    it('confirms naming both environments before saving the URL and changing the default', async () => {
        const daemon = fakeDaemon();
        const onChanged = vi.fn();
        registerDefaultEnvironmentCommands(makeContext(), daemon as never, onChanged);
        vi.mocked(vscode.window.showInputBox).mockResolvedValue(` ${NEW_URL} `);
        vi.mocked(vscode.window.showWarningMessage).mockResolvedValue(CHANGE_DEFAULT_BUTTON as never);

        await handlers.get('ppds.switchProfileEnvironmentManual')!();

        expect(vi.mocked(vscode.window.showWarningMessage).mock.calls[0][0]).toBe(
            `Change the default environment for profile "work" from Dev Org (https://dev.crm.dynamics.com) to ${NEW_URL}?`);
        expect(daemon.envConfigSet).toHaveBeenCalledExactlyOnceWith({ environmentUrl: NEW_URL });
        expect(daemon.envSelect).toHaveBeenCalledExactlyOnceWith(NEW_URL, SHOWN);
        expect(onChanged).toHaveBeenCalledOnce();
    });

    it('saves and selects the https address when an http address is typed, and says so', async () => {
        const daemon = fakeDaemon();
        registerDefaultEnvironmentCommands(makeContext(), daemon as never, vi.fn());
        vi.mocked(vscode.window.showInputBox).mockResolvedValue('http://other.crm.dynamics.com');
        vi.mocked(vscode.window.showWarningMessage).mockResolvedValue(CHANGE_DEFAULT_BUTTON as never);

        await handlers.get('ppds.switchProfileEnvironmentManual')!();

        expect(vscode.window.showInformationMessage).toHaveBeenCalledWith(expect.stringContaining(`PPDS uses ${NEW_URL}`));
        expect(daemon.envConfigSet).toHaveBeenCalledExactlyOnceWith({ environmentUrl: NEW_URL });
        expect(daemon.envSelect).toHaveBeenCalledExactlyOnceWith(NEW_URL, SHOWN);
    });

    it('writes nothing when the user declines the confirmation', async () => {
        const daemon = fakeDaemon();
        registerDefaultEnvironmentCommands(makeContext(), daemon as never, vi.fn());
        vi.mocked(vscode.window.showInputBox).mockResolvedValue(NEW_URL);
        vi.mocked(vscode.window.showWarningMessage).mockResolvedValue(undefined);

        await handlers.get('ppds.switchProfileEnvironmentManual')!();

        expect(daemon.envConfigSet).not.toHaveBeenCalled();
        expect(daemon.envSelect).not.toHaveBeenCalled();
    });
});
