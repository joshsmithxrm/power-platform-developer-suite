import { describe, expect, it } from 'vitest';

import { profileSelector } from '../../utils/profileSelector.js';

describe('profileSelector', () => {
    it('sends a name the daemon resolves as a name unchanged', () => {
        expect(profileSelector({ name: 'dev', index: 4 })).toBe('dev');
        expect(profileSelector({ name: 'Profile 2', index: 4 })).toBe('Profile 2');
    });

    it('sends "[index]" for a profile without a name', () => {
        expect(profileSelector({ name: null, index: 4 })).toBe('[4]');
        expect(profileSelector({ name: '  ', index: 4 })).toBe('[4]');
    });

    it('sends "[index]" when the daemon would read the name as another profile\'s index', () => {
        expect(profileSelector({ name: '2', index: 4 })).toBe('[4]');
        expect(profileSelector({ name: ' -1 ', index: 4 })).toBe('[4]');
        expect(profileSelector({ name: '[2] dev', index: 4 })).toBe('[4]');
    });
});
