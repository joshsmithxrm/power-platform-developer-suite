import { describe, expect, it } from 'vitest';

import { profileSelector, selectorIdentity, selectorLabel, selects } from '../../utils/profileSelector.js';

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

    // #2156: another account can take over the name or the index.
    const identity = 'a1'.repeat(32);

    it('adds the identity, so that the daemon can tell the profile from a later one', () => {
        expect(profileSelector({ name: 'dev', index: 4, profileIdentity: identity })).toBe(`dev#${identity}`);
        expect(profileSelector({ name: null, index: 4, profileIdentity: identity })).toBe(`[4]#${identity}`);
    });

    it('shows the user the name without the identity', () => {
        expect(selectorLabel(`dev#${identity}`)).toBe('dev');
        expect(selectorLabel('[4]')).toBe('[4]');
        expect(selectorLabel(undefined)).toBeUndefined();
        expect(selectorIdentity(`[4]#${identity}`)).toBe(identity);
        expect(selectorIdentity('dev')).toBeUndefined();
    });

    it('finds the profile again after a rename, and no other profile with its name', () => {
        expect(selects(`dev#${identity}`, { name: 'production', index: 4, profileIdentity: identity })).toBe(true);
        expect(selects(`dev#${identity}`, { name: 'dev', index: 4, profileIdentity: 'b2'.repeat(32) })).toBe(false);
        expect(selects('dev', { name: 'dev', index: 4, profileIdentity: identity })).toBe(true);
        expect(selects(undefined, { name: 'dev', index: 4, profileIdentity: identity })).toBe(false);
    });
});
