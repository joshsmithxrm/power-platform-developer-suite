import { describe, it, expect, vi, beforeEach } from 'vitest';

// ── Mock: vscode ─────────────────────────────────────────────────────────────

const handlers = vi.hoisted(() => new Map<string, (...args: unknown[]) => Promise<void>>());
vi.mock('vscode', () => ({
    window: { showInformationMessage: vi.fn() },
    env: { clipboard: { writeText: vi.fn() } },
    commands: {
        registerCommand: vi.fn((id: string, handler: (...args: unknown[]) => Promise<void>) => {
            handlers.set(id, handler);
            return { dispose: vi.fn() };
        }),
    },
}));
vi.mock('../../utils/errorNotify.js', () => ({ showErrorWithReport: vi.fn() }));

// ── Import after mocks ────────────────────────────────────────────────────────

import * as vscode from 'vscode';
import type { DaemonClient } from '../../daemonClient.js';
import { registerEnvironmentDetailsCommand } from '../../commands/environmentDetailsCommand.js';

// #1727: env/who always describes the active profile's connection, so a node of another
// profile must not be shown with the active profile's user and identity.

const X = 'https://x.crm.dynamics.com';

function daemon() {
    return {
        authWho: vi.fn(),
        authList: vi.fn().mockResolvedValue({
            activeProfile: 'main',
            profiles: [
                { index: 1, name: 'main', isActive: true },
                { index: 2, name: 'test-b', isActive: false },
            ],
        }),
        envWho: vi.fn().mockResolvedValue({
            organizationName: 'X Org', url: X, uniqueName: 'x', version: '9.2', organizationId: 'org',
            userId: 'user-main', businessUnitId: 'bu', connectedAs: 'main@contoso.com', environmentType: null,
        }),
    };
}

async function run(client: ReturnType<typeof daemon>, item: unknown): Promise<string> {
    handlers.clear();
    registerEnvironmentDetailsCommand({ subscriptions: [] } as never, client as unknown as DaemonClient);
    await handlers.get('ppds.environmentDetails')!(item);
    return vi.mocked(vscode.window.showInformationMessage).mock.calls.at(-1)![0];
}

describe('ppds.environmentDetails', () => {
    beforeEach(() => vi.clearAllMocks());

    it('does not show the active profile\'s identity for another profile\'s node on the same environment', async () => {
        const text = await run(daemon(), { envUrl: X, envDisplayName: 'X Org', profileName: 'test-b' });
        expect(text).not.toContain('main@contoso.com');
        expect(text).not.toContain('user-main');
        expect(text).toContain('Profile: test-b');
    });

    it('shows full details for the active profile\'s node on the live environment', async () => {
        const text = await run(daemon(), { envUrl: `${X}/`, envDisplayName: 'X Org', profileName: 'main' });
        expect(text).toContain('Connected As: main@contoso.com');
    });

    it('shows only the node\'s own details for another environment', async () => {
        const text = await run(daemon(), { envUrl: 'https://y.crm.dynamics.com', envDisplayName: 'Y Org', profileName: 'main' });
        expect(text).not.toContain('main@contoso.com');
        expect(text).toContain('URL: https://y.crm.dynamics.com');
    });
});
