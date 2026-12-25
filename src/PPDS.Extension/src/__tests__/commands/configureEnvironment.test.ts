import { beforeEach, describe, expect, it, vi } from 'vitest';

const host = vi.hoisted(() => ({ run: undefined as undefined | ((item: unknown) => Promise<void>), input: vi.fn(), pick: vi.fn(), info: vi.fn() }));
vi.mock('vscode', () => ({
    window: { showInputBox: host.input, showQuickPick: host.pick, showInformationMessage: host.info, showWarningMessage: vi.fn(), showErrorMessage: vi.fn() },
    commands: { registerCommand: (_id: string, fn: (item: unknown) => Promise<void>) => { host.run = fn; return { dispose: vi.fn() }; } },
}));

import { registerEnvironmentConfigCommand } from '../../commands/environmentConfigCommand.js';

const URL = 'https://org.crm.dynamics.com';

/** Runs Configure Environment with these answers and returns what the daemon is asked to save. */
async function configure(saved: { label?: string; color?: string }, label: string, color: string): Promise<unknown> {
    const daemon = {
        envConfigGet: vi.fn(async () => ({ label: null, color: null, type: 'Sandbox', ...saved })),
        envConfigSet: vi.fn(async (_request: unknown) => ({ saved: true })),
    };
    registerEnvironmentConfigCommand({ subscriptions: [] } as never, daemon as never, vi.fn());
    host.input.mockResolvedValue(label);
    host.pick.mockResolvedValueOnce({ label: 'Sandbox' })
        .mockImplementationOnce(async (items: { label: string }[]) => items.find(i => i.label.endsWith(color)));

    await host.run!({ envUrl: URL });

    expect(host.info).toHaveBeenCalledWith('Environment configuration saved successfully.');
    expect(daemon.envConfigSet).toHaveBeenCalledOnce();
    return JSON.parse(JSON.stringify(daemon.envConfigSet.mock.calls[0][0])) as unknown;
}

describe('Configure Environment', () => {
    beforeEach(() => vi.clearAllMocks());

    it('asks the daemon to remove the saved label and color when the user clears them', async () => {
        await expect(configure({ label: 'Old name', color: 'Red' }, '', '(Use type default)'))
            .resolves.toEqual({ environmentUrl: URL, type: 'Sandbox', label: '', clearColor: true });
    });

    it('sends no label or color when none was saved and none is given', async () => {
        await expect(configure({}, '', '(Use type default)')).resolves.toEqual({ environmentUrl: URL, type: 'Sandbox' });
    });

    it('sends the label and color that the user gives', async () => {
        await expect(configure({ label: 'Old name', color: 'Red' }, 'New name', ' Blue'))
            .resolves.toEqual({ environmentUrl: URL, type: 'Sandbox', label: 'New name', color: 'Blue' });
    });
});
