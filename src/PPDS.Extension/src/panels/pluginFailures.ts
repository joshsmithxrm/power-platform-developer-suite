/** How the Plugins panel words a failure the daemon reports. */

/** Daemon error codes for an unregister refused because the record still has children (`force` is false). */
const HAS_CHILDREN_CODES = new Set(['Plugin.HasChildren', 'ServiceEndpoint.HasDependents', 'CustomApi.HasDependents']);

/** The panel's wording for that refusal, by node type: the daemon's own message tells CLI users to use --force. */
const HAS_CHILDREN_REASONS: Readonly<Record<string, string>> = {
    package: 'steps are registered on its plug-in types. Unregister those steps first.',
    assembly: 'steps are registered on its plug-in types. Unregister those steps first.',
    type: 'steps are registered on it. Unregister those steps first.',
    step: 'it has images. Unregister those images first.',
    serviceEndpoint: 'steps are registered on it. Unregister those steps first.',
    customApi: 'it has request parameters or response properties, which the panel does not delete with it.',
};

/** Daemon error codes for an unregister of a record that no longer exists. */
const NOT_FOUND_CODES = new Set(['Plugin.NotFound', 'Operation.NotFound', 'ServiceEndpoint.NotFound', 'CustomApi.NotFound']);

/** GUID-shaped text: record and correlation ids, which the panel does not show. */
const GUID_PATTERN = /[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/i;

/** The daemon's structured code for a refusal, when it sent one. */
function errorCode(error: unknown): string | undefined {
    return errorDatum(error, 'code');
}

function errorDatum(error: unknown, key: 'code' | 'target'): string | undefined {
    const data: unknown = typeof error === 'object' && error !== null ? (error as { data?: unknown }).data : undefined;
    const value = typeof data === 'object' && data !== null ? (data as Record<string, unknown>)[key] : undefined;
    return typeof value === 'string' ? value : undefined;
}

/**
 * Why a form's write failed: the service's own message, which says what to correct, without the
 * record ids it can carry.
 */
export function writeFailure(error: unknown): string {
    const message = error instanceof Error ? error.message : String(error);
    if (errorCode(error) === 'Operation.Internal') {
        return 'The daemon reported an internal error (Operation.Internal). Its log has the details.';
    }
    return message.replace(new RegExp(`\\s*['"({]*${GUID_PATTERN.source}['")}]*`, 'gi'), '');
}

/**
 * Why an unregister failed, in the panel's words. Refusals the panel knows are worded by their
 * code: the daemon's messages are written for the CLI and carry record ids and `ppds ... --force`
 * command lines. Any other message is shown as it is, unless it holds an id; then a generic
 * sentence with the code is shown instead.
 */
export function unregisterFailure(nodeType: string, error: unknown, packageName: string | undefined): string {
    const code = errorCode(error);
    const hasChildren = HAS_CHILDREN_REASONS[nodeType];
    if (code !== undefined && hasChildren !== undefined && HAS_CHILDREN_CODES.has(code)) return hasChildren;
    if (code === 'Plugin.HasHiddenSteps') {
        return `a hidden step is in the way: ${errorDatum(error, 'target') ?? 'its name is not known'}. `
            + 'Dataverse makes such a step for each custom API. Unregister that custom API first.';
    }
    const uses = errorDatum(error, 'target');
    if (code === 'Plugin.InUse' && uses !== undefined) {
        return `a data provider still uses ${nodeType === 'type' ? 'it' : 'one of its plug-in types'}: ${uses}. `
            + 'Nothing was deleted. Remove or change that data provider first.';
    }
    if (code === 'Plugin.InUse') {
        return `something else still uses it${nodeType === 'type' ? '' : ' or one of its plug-in types'}, for example a data provider. `
            + 'Nothing was deleted. Remove or change that first.';
    }
    if (code !== undefined && NOT_FOUND_CODES.has(code)) return 'it no longer exists in this environment. Refresh the tree.';
    if (code === 'Operation.NotSupported' && nodeType === 'assembly') {
        const pkg = packageName ? `plug-in package "${packageName}"` : 'a plug-in package';
        return `it belongs to ${pkg}. Update or unregister the package instead.`;
    }
    const message = error instanceof Error ? error.message : String(error);
    if (!GUID_PATTERN.test(message)) return message;
    return code === 'Operation.Internal'
        ? 'the daemon reported an internal error (Operation.Internal). Its log has the details.'
        : `the daemon refused it (${code ?? 'no error code'}).`;
}

/** What a node is called in a sentence. */
export function nodeLabel(nodeType: string): string {
    switch (nodeType) {
        case 'serviceEndpoint': return 'service endpoint';
        case 'customApi': return 'custom API';
        case 'type': return 'plug-in type';
        default: return nodeType;
    }
}
