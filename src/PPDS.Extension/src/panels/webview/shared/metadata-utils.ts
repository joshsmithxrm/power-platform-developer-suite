import type { MetadataAttributeDto } from '../../../types.js';

/**
 * #1368: auxiliary attributes carry AttributeOf — the logical name of the attribute
 * they extend (lookup `…idname`/`…yominame` companions, image/virtual pairs).
 * Per "mark, don't mask" they are shown by default and visually marked; consumers
 * may offer a user-initiated hide. Absent field (bundled CLI older than the RPC
 * widening) ⇒ treated as a real attribute, matching pre-widening behavior.
 */
export function isAuxiliaryAttribute(a: MetadataAttributeDto): boolean {
    return typeof a.attributeOf === 'string' && a.attributeOf.length > 0;
}

/** The Max Length cell. The daemon leaves the field out for a column without a length. */
export function maxLengthText(a: MetadataAttributeDto): string {
    return String(a.maxLength ?? '\u2014');
}

/** Yes or No; a dash when the daemon did not send the value. */
export function yesNo(value: boolean | null | undefined): string {
    return value == null ? '\u2014' : value ? 'Yes' : 'No';
}

const REQUIRED_LEVELS: Readonly<Record<string, string>> = {
    None: 'Optional',
    Recommended: 'Business recommended',
    ApplicationRequired: 'Business required',
    SystemRequired: 'System required',
};

/** The required level in the words of the maker portal; a level without such words as Dataverse names it. */
export function requiredLevelText(level: string | null | undefined): string {
    return level ? REQUIRED_LEVELS[level] ?? level : '\u2014';
}

/** The tables a lookup points to. */
export function lookupTargetText(a: MetadataAttributeDto): string {
    return a.targets?.length ? a.targets.join(', ') : '\u2014';
}
