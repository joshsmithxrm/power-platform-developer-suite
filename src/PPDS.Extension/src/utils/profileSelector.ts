import type { ProfileInfo } from '../types.js';

/**
 * The `profileName` to send to the daemon for exactly this profile.
 *
 * The daemon resolves a profile with `ProfileCollection.GetByNameOrIndex`: text starting with "["
 * as "[N]" (index N), an integer as an index, anything else as a name. A name is sent as it is
 * unless the daemon would read it as an index; a profile without such a name is sent as "[N]",
 * which the daemon reads as its index and never as another profile's name.
 *
 * Another process can delete this profile and give its name or index to another account (#2156).
 * So "#" and the profile's identity follow, and with them the daemon acts on this profile or
 * refuses. Show `selectorLabel` to the user, never the selector.
 */
export function profileSelector(profile: Pick<ProfileInfo, 'name' | 'index' | 'profileIdentity'>): string {
    const name = profile.name?.trim() ? profile.name : undefined;
    const label = name !== undefined && !name.startsWith('[') && !/^\s*[+-]?\d+\s*$/.test(name) ? name : `[${profile.index}]`;
    return profile.profileIdentity ? `${label}#${profile.profileIdentity}` : label;
}

const IDENTITY = /#([0-9a-f]{64})$/i;

/** The name or "[N]" of a selector: the text for titles and messages. */
export function selectorLabel(selector: string): string;
export function selectorLabel(selector: string | undefined): string | undefined;
export function selectorLabel(selector: string | undefined): string | undefined {
    return selector?.replace(IDENTITY, '');
}

/** The identity in a selector, or undefined when it names the profile by name or index only. */
export function selectorIdentity(selector: string | undefined): string | undefined {
    return selector === undefined ? undefined : IDENTITY.exec(selector)?.[1];
}

/** Whether two selectors name one profile. With an identity only the identity counts; a name alone never matches one with an identity. */
export function sameProfile(a: string | undefined, b: string | undefined): boolean {
    const identity = selectorIdentity(a);
    return identity === selectorIdentity(b) && (identity !== undefined || a === b);
}

/** Whether a selector names this profile, also after the profile was renamed. */
export function selects(selector: string | undefined, profile: Pick<ProfileInfo, 'name' | 'index' | 'profileIdentity'>): boolean {
    const identity = selectorIdentity(selector);
    return identity !== undefined ? identity === profile.profileIdentity : selector === selectorLabel(profileSelector(profile));
}
