import type { ProfileInfo } from '../types.js';

/**
 * The `profileName` to send to the daemon for exactly this profile.
 *
 * The daemon resolves a profile with `ProfileCollection.GetByNameOrIndex`: text starting with "["
 * as "[N]" (index N), an integer as an index, anything else as a name. A name is sent as it is
 * unless the daemon would read it as an index; a profile without such a name is sent as "[N]",
 * which the daemon reads as its index and never as another profile's name.
 */
export function profileSelector(profile: Pick<ProfileInfo, 'name' | 'index'>): string {
    const name = profile.name?.trim() ? profile.name : undefined;
    if (name !== undefined && !name.startsWith('[') && !/^\s*[+-]?\d+\s*$/.test(name)) return name;
    return `[${profile.index}]`;
}
