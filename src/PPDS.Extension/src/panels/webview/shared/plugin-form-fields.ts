/**
 * The step and image forms: what each may contain, and the exact registration or changes it saves.
 * An edit sends only what differs from the record the form opened with, so saving one field never
 * rewrites another, and a stored value the form has no option for is kept.
 *
 * The webview and the tests both call these functions.
 */
import type {
    PluginImageDetail, PluginImageType, PluginStepDeployment, PluginStepDetail, PluginStepMode, PluginStepStage,
} from '../../../types.js';
import type { ImageChanges, ImageRegistration, StepChanges, StepRegistration } from './plugin-messages.js';

export interface SelectOption<T extends string = string> { value: T; label: string }

export const STEP_STAGES: readonly SelectOption<PluginStepStage>[] = [
    { value: 'PreValidation', label: 'PreValidation (10)' },
    { value: 'PreOperation', label: 'PreOperation (20)' },
    { value: 'PostOperation', label: 'PostOperation (40)' },
];
export const STEP_MODES: readonly SelectOption<PluginStepMode>[] = [
    { value: 'Synchronous', label: 'Synchronous' },
    { value: 'Asynchronous', label: 'Asynchronous' },
];
export const STEP_DEPLOYMENTS: readonly SelectOption<PluginStepDeployment>[] = [
    { value: 'ServerOnly', label: 'Server Only' },
    { value: 'Offline', label: 'Offline' },
    { value: 'Both', label: 'Both' },
];

/** A select's options with the stored value added as it is when it is not one of them. */
export function withStored(options: readonly SelectOption[], stored: string): SelectOption[] {
    return options.some(option => option.value === stored) ? [...options] : [...options, { value: stored, label: stored || 'Not set' }];
}

function optionValue<T extends string>(options: readonly SelectOption<T>[], value: string, what: string): T {
    const option = options.find(o => o.value === value);
    if (!option) throw new Error(`Choose ${what}.`);
    return option.value;
}

// ── Steps ────────────────────────────────────────────────────────────────────

/** The step form's inputs, as they are on screen. */
export interface StepFormValues {
    message: string;
    primaryEntity: string;
    secondaryEntity: string;
    name: string;
    description: string;
    stage: string;
    mode: string;
    executionOrder: string;
    filteringAttributes: string;
    deployment: string;
    unsecureConfiguration: string;
    secureConfiguration: string;
    asyncAutoDelete: boolean;
    canBeBypassed: boolean;
    canUseReadOnlyConnection: boolean;
}

/** Contracts whose steps Dataverse only runs asynchronously, after the operation. */
const ASYNC_ONLY_CONTRACTS: ReadonlySet<string> = new Set(['Queue', 'Topic', 'EventHub']);

export function isAsyncOnly(contractType: string | undefined): boolean {
    return contractType !== undefined && ASYNC_ONLY_CONTRACTS.has(contractType);
}

/** What the step form starts with: the record on an edit form, else Dataverse's own defaults. */
export function stepFormValues(step?: PluginStepDetail, contractType?: string): StepFormValues {
    const asyncOnly = !step && isAsyncOnly(contractType);
    return {
        message: step?.message ?? '',
        primaryEntity: step && step.primaryEntity !== 'none' ? step.primaryEntity : '',
        secondaryEntity: step?.secondaryEntity && step.secondaryEntity !== 'none' ? step.secondaryEntity : '',
        name: step?.name ?? '',
        description: step?.description ?? '',
        stage: step?.stage ?? (asyncOnly ? 'PostOperation' : 'PreValidation'),
        mode: step?.mode ?? (asyncOnly ? 'Asynchronous' : 'Synchronous'),
        executionOrder: String(step?.executionOrder ?? 1),
        filteringAttributes: step?.filteringAttributes ?? '',
        deployment: step?.deployment ?? 'ServerOnly',
        unsecureConfiguration: step?.configuration ?? '',
        secureConfiguration: '',
        asyncAutoDelete: step?.asyncAutoDelete ?? false,
        canBeBypassed: step?.canBeBypassed ?? false,
        canUseReadOnlyConnection: step?.canUseReadOnlyConnection ?? false,
    };
}

export interface StepFormAccess {
    /** Message and tables: a step's identity, which only registration sets. */
    identity: boolean;
    stages: readonly PluginStepStage[];
    modes: readonly PluginStepMode[];
    filteringAttributes: boolean;
    asyncAutoDelete: boolean;
    canBeBypassed: boolean;
    canUseReadOnlyConnection: boolean;
}

// The CLI has the same list (PluginRegistrationNormalizer): on other messages Dataverse ignores a filter.
const FILTERING_MESSAGES: ReadonlySet<string> = new Set(['create', 'createmultiple', 'update', 'updatemultiple', 'onexternalupdated']);

/** Which of the step form's inputs and options can be used, for what is chosen in it now. */
export function stepFormAccess(
    values: Pick<StepFormValues, 'message' | 'stage' | 'mode'>, step?: PluginStepDetail, contractType?: string,
): StepFormAccess {
    const asyncOnly = isAsyncOnly(contractType);
    return {
        identity: !step,
        stages: asyncOnly ? ['PostOperation'] : STEP_STAGES.map(o => o.value),
        // Dataverse runs a step asynchronously only after the operation.
        modes: asyncOnly ? ['Asynchronous'] : values.stage === 'PostOperation' ? STEP_MODES.map(o => o.value) : ['Synchronous'],
        filteringAttributes: FILTERING_MESSAGES.has(values.message.trim().toLowerCase()),
        asyncAutoDelete: values.mode === 'Asynchronous',
        // A value the environment did not return cannot be edited: the form does not know what it is.
        canBeBypassed: !step || step.canBeBypassed !== undefined,
        canUseReadOnlyConnection: !step || step.canUseReadOnlyConnection !== undefined,
    };
}

function executionOrder(value: string): number {
    const order = Number(value);
    if (value.trim() === '' || !Number.isInteger(order) || order < 1 || order > 2147483647) {
        throw new Error('Enter an execution order of 1 or more, as a whole number.');
    }
    return order;
}

/** The step to register. Throws, with what to correct, when the form is not complete. */
export function stepRegistration(values: StepFormValues, contractType?: string): StepRegistration {
    const access = stepFormAccess(values, undefined, contractType);
    const defaults = stepFormValues(undefined, contractType);
    const message = values.message.trim();
    if (!message) throw new Error('Enter a message.');
    const stage = optionValue(STEP_STAGES, values.stage, 'a stage');
    const mode = optionValue(STEP_MODES, values.mode, 'a mode');
    if (!access.stages.includes(stage) || !access.modes.includes(mode)) {
        throw new Error(isAsyncOnly(contractType)
            ? 'A step on this endpoint runs asynchronously, in the PostOperation stage.'
            : 'An asynchronous step runs in the PostOperation stage.');
    }
    const step: StepRegistration = {
        message,
        entity: values.primaryEntity.trim() || 'none',
        stage,
        mode,
        executionOrder: executionOrder(values.executionOrder),
        deployment: optionValue(STEP_DEPLOYMENTS, values.deployment, 'a deployment'),
    };
    if (values.secondaryEntity.trim()) step.secondaryEntity = values.secondaryEntity.trim();
    if (values.name.trim()) step.name = values.name.trim();
    if (values.description) step.description = values.description;
    if (access.filteringAttributes && values.filteringAttributes.trim()) step.filteringAttributes = values.filteringAttributes.trim();
    if (values.unsecureConfiguration) step.unsecureConfiguration = values.unsecureConfiguration;
    if (values.secureConfiguration) step.secureConfiguration = values.secureConfiguration;
    // Left out unless changed: not every environment lets a registration set these.
    if (access.asyncAutoDelete && values.asyncAutoDelete !== defaults.asyncAutoDelete) step.asyncAutoDelete = values.asyncAutoDelete;
    if (values.canBeBypassed !== defaults.canBeBypassed) step.canBeBypassed = values.canBeBypassed;
    if (values.canUseReadOnlyConnection !== defaults.canUseReadOnlyConnection) step.canUseReadOnlyConnection = values.canUseReadOnlyConnection;
    return step;
}

/** What the person changed on a step. Throws, with what to correct, when a value cannot be saved. */
export function stepChanges(values: StepFormValues, step: PluginStepDetail): StepChanges {
    const stored = stepFormValues(step);
    const access = stepFormAccess(values, step);
    const changes: StepChanges = {};
    const name = values.name.trim();
    if (name !== stored.name.trim()) {
        if (!name) throw new Error('Enter a step name.');
        changes.name = name;
    }
    if (values.stage !== stored.stage) changes.stage = optionValue(STEP_STAGES, values.stage, 'a stage');
    if (values.mode !== stored.mode) changes.mode = optionValue(STEP_MODES, values.mode, 'a mode');
    if ((changes.stage || changes.mode) && values.mode === 'Asynchronous' && values.stage !== 'PostOperation') {
        throw new Error('An asynchronous step runs in the PostOperation stage.');
    }
    if (values.executionOrder.trim() !== stored.executionOrder) changes.executionOrder = executionOrder(values.executionOrder);
    if (values.deployment !== stored.deployment) changes.deployment = optionValue(STEP_DEPLOYMENTS, values.deployment, 'a deployment');

    const resetFields: NonNullable<StepChanges['resetFields']> = [];
    for (const field of ['description', 'filteringAttributes', 'unsecureConfiguration'] as const) {
        if (field === 'filteringAttributes' && !access.filteringAttributes) continue;
        const exact = (text: string) => field === 'filteringAttributes' ? text.trim() : text;
        const value = exact(values[field]);
        if (value === exact(stored[field])) continue;
        if (value) changes[field] = value;
        else resetFields.push(field);
    }
    if (resetFields.length > 0) changes.resetFields = resetFields;

    // Dataverse deletes a finished job only for an asynchronous step, so leaving that mode turns it off.
    const asyncAutoDelete = access.asyncAutoDelete ? values.asyncAutoDelete : changes.mode ? false : stored.asyncAutoDelete;
    if (asyncAutoDelete !== stored.asyncAutoDelete) changes.asyncAutoDelete = asyncAutoDelete;
    if (access.canBeBypassed && values.canBeBypassed !== stored.canBeBypassed) changes.canBeBypassed = values.canBeBypassed;
    if (access.canUseReadOnlyConnection && values.canUseReadOnlyConnection !== stored.canUseReadOnlyConnection) {
        changes.canUseReadOnlyConnection = values.canUseReadOnlyConnection;
    }
    if (Object.keys(changes).length === 0) throw new Error('Nothing has been changed.');
    return changes;
}

// ── Images ───────────────────────────────────────────────────────────────────

/** The image form's inputs, as they are on screen. */
export interface ImageFormValues {
    pre: boolean;
    post: boolean;
    name: string;
    entityAlias: string;
    attributes: string;
    description: string;
    messagePropertyName: string;
}

/** What the image form starts with: the record on an edit form, else blank. */
export function imageFormValues(image?: PluginImageDetail): ImageFormValues {
    const type = image?.imageType.toLowerCase();
    return {
        pre: image ? type === 'preimage' || type === 'both' : false,
        post: image ? type === 'postimage' || type === 'both' : false,
        name: image?.name ?? '',
        entityAlias: image?.entityAlias ?? '',
        attributes: image?.attributes ?? '',
        description: image?.description ?? '',
        messagePropertyName: image?.messagePropertyName ?? '',
    };
}

function imageType(values: ImageFormValues): PluginImageType {
    if (values.pre && values.post) return 'Both';
    if (values.pre) return 'PreImage';
    if (values.post) return 'PostImage';
    throw new Error('Choose Pre, Post or both.');
}

/** The image to register. Throws, with what to correct, when the form is not complete. */
export function imageRegistration(values: ImageFormValues): ImageRegistration {
    const type = imageType(values);
    const name = values.name.trim();
    if (!name) throw new Error('Enter a name.');
    const image: ImageRegistration = { name, imageType: type, entityAlias: values.entityAlias.trim() || name };
    if (values.attributes.trim()) image.attributes = values.attributes.trim();
    if (values.description) image.description = values.description;
    if (values.messagePropertyName.trim()) image.messagePropertyName = values.messagePropertyName.trim();
    return image;
}

/** What the person changed on an image. Throws, with what to correct, when a value cannot be saved. */
export function imageChanges(values: ImageFormValues, image: PluginImageDetail): ImageChanges {
    const stored = imageFormValues(image);
    const changes: ImageChanges = {};
    if (values.pre !== stored.pre || values.post !== stored.post) changes.imageType = imageType(values);
    for (const [field, label] of [
        ['name', 'a name'], ['entityAlias', 'an entity alias'], ['messagePropertyName', 'a message property name'],
    ] as const) {
        const value = values[field].trim();
        if (value === stored[field].trim()) continue;
        if (!value) throw new Error(`Enter ${label}.`);
        changes[field] = value;
    }
    const resetFields: NonNullable<ImageChanges['resetFields']> = [];
    const attributes = values.attributes.trim();
    if (attributes !== stored.attributes.trim()) {
        if (attributes) changes.attributes = attributes;
        else resetFields.push('attributes');
    }
    if (values.description !== stored.description) {
        if (values.description) changes.description = values.description;
        else resetFields.push('description');
    }
    if (resetFields.length > 0) changes.resetFields = resetFields;
    if (Object.keys(changes).length === 0) throw new Error('Nothing has been changed.');
    return changes;
}
