import { beforeEach, describe, expect, it, vi } from 'vitest';
import type * as vscodeTypes from 'vscode';
import { ResponseError } from 'vscode-jsonrpc/node';

const host = vi.hoisted(() => ({ handlers: new Map<string, (item?: unknown) => Promise<void>>(), token: { isCancellationRequested: false } }));
vi.mock('vscode', () => ({
    commands: {
        registerCommand: vi.fn((id: string, run: (item?: unknown) => Promise<void>) => {
            host.handlers.set(id, run);
            return { dispose: vi.fn() };
        }),
    },
    window: {
        showWarningMessage: vi.fn(), showInformationMessage: vi.fn(), showErrorMessage: vi.fn(),
        showInputBox: vi.fn(), showQuickPick: vi.fn(),
        withProgress: vi.fn((_options: unknown, run: (progress: unknown, token: unknown) => Promise<unknown>) => run({}, host.token)),
    },
    QuickPickItemKind: { Separator: -1 },
    ProgressLocation: { Window: 10, Notification: 15 },
}));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));

import * as vscode from 'vscode';

import { registerProfileCommands } from '../../commands/profileCommands.js';
import type { DaemonClient } from '../../daemonClient.js';
import { showErrorWithReport } from '../../utils/errorNotify.js';

// #2156: the user chose one profile; another account may have its name or number by the time the daemon acts.
const IDENTITY = 'a1'.repeat(32);

describe.each([
    ['a named profile', { index: 2, name: 'dev', profileIdentity: IDENTITY }, `dev#${IDENTITY}`],
    ['a profile without a name', { index: 2, name: null, profileIdentity: IDENTITY }, `[2]#${IDENTITY}`],
    ['a profile whose name is a number', { index: 2, name: '5', profileIdentity: IDENTITY }, `[2]#${IDENTITY}`],
])('the profile commands for %s', (_what, profile, sent) => {
    const daemon = {
        onDeviceCode: vi.fn(), authList: vi.fn(), authSelect: vi.fn(), profilesDelete: vi.fn(), profilesRename: vi.fn(), profilesInvalidate: vi.fn(),
    };

    beforeEach(() => {
        vi.clearAllMocks();
        registerProfileCommands({ subscriptions: [] } as unknown as vscodeTypes.ExtensionContext, daemon as unknown as DaemonClient, vi.fn());
    });

    it('select it', async () => {
        await host.handlers.get('ppds.selectProfile')!({ profile });
        expect(daemon.authSelect).toHaveBeenCalledExactlyOnceWith({ name: sent });
    });

    it('select it from the list', async () => {
        daemon.authList.mockResolvedValue({ profiles: [profile] });
        vi.mocked(vscode.window.showQuickPick).mockImplementation(async (items: any) => items[0]);
        await host.handlers.get('ppds.listProfiles')!();
        expect(daemon.authSelect).toHaveBeenCalledExactlyOnceWith({ name: sent });
    });

    it('delete it', async () => {
        vi.mocked(vscode.window.showWarningMessage).mockResolvedValue('Delete' as never);
        await host.handlers.get('ppds.deleteProfile')!({ profile });
        expect(daemon.profilesDelete).toHaveBeenCalledExactlyOnceWith({ name: sent });
    });

    it('rename it', async () => {
        vi.mocked(vscode.window.showInputBox).mockResolvedValue('production');
        await host.handlers.get('ppds.renameProfile')!({ profile });
        expect(daemon.profilesRename).toHaveBeenCalledExactlyOnceWith(sent, 'production');
    });

    it('invalidate it', async () => {
        vi.mocked(vscode.window.showWarningMessage).mockResolvedValue('Invalidate' as never);
        await host.handlers.get('ppds.invalidateProfile')!({ profile });
        expect(daemon.profilesInvalidate).toHaveBeenCalledExactlyOnceWith(sent);
    });
});

describe('Profile Details', () => {
    const profile = (name: string, isActive: boolean) => ({ index: 1, name, isActive, profileIdentity: `id-${name}`, identity: `${name}@contoso.com`,
        authMethod: 'DeviceCode', cloud: 'Public', environment: null, createdAt: null, lastUsedAt: null });
    const who = { ...profile('active', true), username: 'active@contoso.com', tokenStatus: 'valid' };

    async function details(item?: unknown) {
        vi.clearAllMocks();
        const daemon = { onDeviceCode: vi.fn(), authWho: vi.fn().mockResolvedValue(who) };
        registerProfileCommands({ subscriptions: [] } as unknown as vscodeTypes.ExtensionContext, daemon as unknown as DaemonClient, vi.fn());
        vi.mocked(vscode.window.showQuickPick).mockResolvedValue(undefined);
        await host.handlers.get('ppds.profileDetails')!(item);
        const [items, options] = vi.mocked(vscode.window.showQuickPick).mock.calls[0] as unknown as [{ label: string; detail?: string }[], { title: string }];
        return { title: options.title, text: JSON.stringify(items) };
    }

    it.each([
        ['the active profile without a clicked one', undefined],
        ['the active profile when it was clicked', { profile: profile('active', true) }],
    ])('show %s, with its token', async (_what, item) => {
        const { title, text } = await details(item);
        expect(title).toBe('Profile Details: active');
        expect(text).toContain('valid');
    });

    it.each([
        ['an inactive profile', false],
        ['a profile that was active when the tree was drawn', true],
    ])('show %s that was clicked, not the active one', async (_what, isActive) => {
        const { title, text } = await details({ profile: profile('other', isActive) });
        expect(title).toBe('Profile Details: other');
        expect(text).toContain('other@contoso.com');
        expect(text).toContain('Shown for the active profile only');
        expect(text).not.toContain('active@contoso.com');
    });
});

describe('creating a profile', () => {
    it('lists the environments of the new profile and saves the chosen one in it, whichever profile is active by then', async () => {
        vi.clearAllMocks();
        const url = 'https://a.crm.dynamics.com';
        const daemon = {
            onDeviceCode: vi.fn(),
            profilesCreate: vi.fn().mockResolvedValue({ index: 3, name: 'new', identity: 'u', profileIdentity: IDENTITY, authMethod: 'DeviceCode', environment: null }),
            envList: vi.fn().mockResolvedValue({ environments: [{ friendlyName: 'A', apiUrl: url }] }),
            envSelect: vi.fn(),
        };
        registerProfileCommands({ subscriptions: [] } as unknown as vscodeTypes.ExtensionContext, daemon as unknown as DaemonClient, vi.fn());
        vi.mocked(vscode.window.showInputBox).mockResolvedValue('new');
        vi.mocked(vscode.window.showQuickPick).mockImplementation(async (items: any) =>
            items.find((item: any) => item.authMethodId === 'DeviceCode') ?? items[0]);

        await host.handlers.get('ppds.createProfile')!();

        expect(daemon.envList).toHaveBeenCalledExactlyOnceWith(undefined, undefined, `new#${IDENTITY}`);
        expect(daemon.envSelect).toHaveBeenCalledExactlyOnceWith(url, `new#${IDENTITY}`);
    });

    it('takes spaces in the optional name field as no name', async () => {
        vi.clearAllMocks();
        const daemon = { onDeviceCode: vi.fn(), profilesCreate: vi.fn().mockRejectedValue(new Error('stop here')) };
        registerProfileCommands({ subscriptions: [] } as unknown as vscodeTypes.ExtensionContext, daemon as unknown as DaemonClient, vi.fn());
        vi.mocked(vscode.window.showInputBox).mockResolvedValue('  ');
        vi.mocked(vscode.window.showQuickPick).mockImplementation(async (items: any) =>
            items.find((item: any) => item.authMethodId === 'DeviceCode') ?? items[0]);

        await host.handlers.get('ppds.createProfile')!();

        expect(daemon.profilesCreate).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ name: undefined }), host.token);
    });
});

describe('waiting for the sign-in of a new profile', () => {
    async function create(authMethod: string, failure: Error) {
        vi.clearAllMocks();
        const daemon = { onDeviceCode: vi.fn(), profilesCreate: vi.fn().mockRejectedValue(failure), envList: vi.fn() };
        registerProfileCommands({ subscriptions: [] } as unknown as vscodeTypes.ExtensionContext, daemon as unknown as DaemonClient, vi.fn());
        vi.mocked(vscode.window.showInputBox).mockResolvedValue('new');
        vi.mocked(vscode.window.showQuickPick).mockImplementation(async (items: any) => items.find((item: any) => item.authMethodId === authMethod));
        await host.handlers.get('ppds.createProfile')!();
        return { daemon, options: vi.mocked(vscode.window.withProgress).mock.calls[0][0] };
    }

    it('with a device code can be cancelled', async () => {
        const { daemon, options } = await create('DeviceCode', new ResponseError(-32800, 'The request was cancelled.'));
        expect(options.cancellable).toBe(true);
        expect(daemon.profilesCreate.mock.calls[0][1]).toBe(host.token);
        expect(vscode.window.showInformationMessage).toHaveBeenCalledExactlyOnceWith('Sign-in cancelled. No profile was created.');
        expect(showErrorWithReport).not.toHaveBeenCalled();
    });

    it('in the browser is cancelled in its own notification, which is no error', async () => {
        const { options } = await create('InteractiveBrowser', new ResponseError(-32000, 'The sign-in was cancelled.', { code: 'Operation.Cancelled' }));
        expect(options.location).toBe(vscode.ProgressLocation.Window);
        expect(vscode.window.showInformationMessage).toHaveBeenCalledExactlyOnceWith('Sign-in cancelled. No profile was created.');
        expect(showErrorWithReport).not.toHaveBeenCalled();
    });

    it('says when it took too long', async () => {
        const message = 'Authentication failed: The sign-in was not finished within 5 minutes';
        await create('InteractiveBrowser', new ResponseError(-32000, message, { code: 'Auth.SignInTimedOut' }));
        expect(showErrorWithReport).toHaveBeenCalledExactlyOnceWith(`Failed to create profile: ${message}`);
        expect(vscode.window.showInformationMessage).not.toHaveBeenCalled();
    });
});
