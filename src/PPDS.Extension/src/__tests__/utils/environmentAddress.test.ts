import { describe, expect, it, vi } from 'vitest';

import { acceptEnvironmentUrl, secureEnvironmentUrl } from '../../utils/environmentAddress.js';

describe('environment addresses', () => {
    it.each([
        ['http://org.crm.dynamics.com', 'https://org.crm.dynamics.com'],
        ['HTTP://org.crm.dynamics.com/', 'https://org.crm.dynamics.com/'],
        ['http://org.crm.dynamics.com:80', 'https://org.crm.dynamics.com'],
        ['http://org.crm.dynamics.com:8080', 'https://org.crm.dynamics.com:8080'],
        ['http://localhost.example.com', 'https://localhost.example.com'],
        ['https://Org.crm.dynamics.com', 'https://Org.crm.dynamics.com'],
        ['http://localhost:5555', 'http://localhost:5555'],
        ['http://127.0.0.1', 'http://127.0.0.1'],
        ['http://[::1]:8080', 'http://[::1]:8080'],
        ['not an address', 'not an address'],
    ])('uses https except for loopback: %s', (value, expected) => {
        expect(secureEnvironmentUrl(value)).toBe(expected);
    });

    it('tells the user only when a typed address was changed', () => {
        const window = { showInformationMessage: vi.fn() };
        expect(acceptEnvironmentUrl('https://org.crm.dynamics.com', window)).toBe('https://org.crm.dynamics.com');
        expect(window.showInformationMessage).not.toHaveBeenCalled();

        expect(acceptEnvironmentUrl('http://org.crm.dynamics.com', window)).toBe('https://org.crm.dynamics.com');
        expect(window.showInformationMessage).toHaveBeenCalledWith(expect.stringContaining('PPDS uses https://org.crm.dynamics.com'));
    });
});
