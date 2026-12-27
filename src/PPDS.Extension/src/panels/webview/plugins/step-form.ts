/** The Register Step and Update Step forms. The rules are in shared/plugin-form-fields.ts. */
import type { PluginDetailTarget, RecordRead, StepHandler } from '../shared/plugin-messages.js';
import {
    STEP_DEPLOYMENTS, STEP_MODES, STEP_STAGES, isAsyncOnly, stepChanges, stepFormAccess, stepFormValues, stepRegistration,
    withStored, type StepFormValues,
} from '../shared/plugin-form-fields.js';
import { tableOf, type LoadChoices } from '../shared/plugin-choices.js';
import type { PluginStepDetail } from '../../../types.js';

import { checkbox, checkboxRow, field, note, numberInput, select, textArea, textInput } from './form-controls.js';
import { columnPicker, suggestingField } from './pickers.js';
import type { FormDefinition, ReadForm } from './plugin-forms.js';

export interface StepFormContext {
    /** The contract of the endpoint the step runs, when it runs one. */
    contractType?: string;
    load: LoadChoices;
}

export function registerStepForm(
    handler: StepHandler, handlerName: string, target: PluginDetailTarget, context: StepFormContext,
): FormDefinition {
    return {
        title: 'Register Step',
        submitLabel: 'Register',
        source: { target },
        fill: content => {
            content.appendChild(note(`Runs ${handlerName}.`));
            const values = stepFields(content, undefined, context);
            return () => ({ command: 'registerStep', handler, step: stepRegistration(values(), context.contractType) });
        },
    };
}

export function updateStepForm(
    { nodeId, seq, target }: RecordRead, step: PluginStepDetail, context: StepFormContext,
): FormDefinition {
    return {
        title: 'Update Step',
        submitLabel: 'Update',
        source: { target, editing: { nodeId, seq } },
        fill: (content): ReadForm => {
            const values = stepFields(content, step, context);
            return () => ({ command: 'updateStep', id: step.id, currentName: step.name, changes: stepChanges(values(), step) });
        },
    };
}

/** Adds the step fields and returns how to read them. */
function stepFields(content: HTMLElement, step: PluginStepDetail | undefined, { contractType, load }: StepFormContext): () => StepFormValues {
    const initial = stepFormValues(step, contractType);
    const message = textInput(initial.message);
    const primaryEntity = textInput(initial.primaryEntity);
    primaryEntity.placeholder = 'Blank for every table';
    const secondaryEntity = textInput(initial.secondaryEntity);
    const name = textInput(initial.name);
    const description = textInput(initial.description);
    const stage = select(withStored(STEP_STAGES, initial.stage), initial.stage);
    const mode = select(withStored(STEP_MODES, initial.mode), initial.mode);
    const order = numberInput(initial.executionOrder);
    const filteringAttributes = textArea(initial.filteringAttributes);
    const columns = columnPicker(
        'Filtering Columns (comma-separated; Create and Update messages only)', filteringAttributes,
        () => tableOf(primaryEntity.value), 'Enter a table first', table => load({ list: 'columns', table }),
    );
    const deployment = select(withStored(STEP_DEPLOYMENTS, initial.deployment), initial.deployment);
    const unsecureConfiguration = textArea(initial.unsecureConfiguration);
    const secureConfiguration = textArea();
    const asyncAutoDelete = checkbox(initial.asyncAutoDelete);
    const canBeBypassed = checkbox(initial.canBeBypassed);
    const canUseReadOnlyConnection = checkbox(initial.canUseReadOnlyConnection);

    if (isAsyncOnly(contractType)) content.appendChild(note('Steps on this endpoint run asynchronously, after the operation.'));
    content.append(
        // Only registration sets the message and the table, so only it needs suggestions.
        step ? field('Message (read-only)', message) : suggestingField('Message *', message, () => load({ list: 'messages' })),
        step ? field('Table (read-only)', primaryEntity) : suggestingField('Table', primaryEntity, () => load({ list: 'tables' })),
        field(step ? 'Secondary Table (read-only)' : 'Secondary Table', secondaryEntity),
        field(step ? 'Step Name *' : 'Step Name (blank for an automatic name)', name),
        field('Description', description),
        field('Stage *', stage),
        field('Mode *', mode),
        field('Execution Order *', order),
        columns.element,
        field('Deployment', deployment),
        field('Unsecure Configuration', unsecureConfiguration),
    );
    if (!step) content.appendChild(field('Secure Configuration', secureConfiguration));
    else if (step.hasSecureConfiguration) content.appendChild(note('A secure configuration is stored. It is not shown, and saving this form keeps it.'));
    content.appendChild(checkboxRow(
        ['Delete the job when it succeeds', asyncAutoDelete],
        ['Can be bypassed', canBeBypassed],
        ['Can use a read-only connection', canUseReadOnlyConnection],
    ));

    const read = (): StepFormValues => ({
        message: message.value,
        primaryEntity: primaryEntity.value,
        secondaryEntity: secondaryEntity.value,
        name: name.value,
        description: description.value,
        stage: stage.value,
        mode: mode.value,
        executionOrder: order.value,
        filteringAttributes: filteringAttributes.value,
        deployment: deployment.value,
        unsecureConfiguration: unsecureConfiguration.value,
        secureConfiguration: secureConfiguration.value,
        asyncAutoDelete: asyncAutoDelete.checked,
        canBeBypassed: canBeBypassed.checked,
        canUseReadOnlyConnection: canUseReadOnlyConnection.checked,
    });

    /** Allows only what the choices so far leave open. The stored value stays available on an edit form. */
    const restrict = (element: HTMLSelectElement, allowed: readonly string[], stored: string | undefined): void => {
        for (const option of element.options) option.disabled = !allowed.includes(option.value) && option.value !== stored;
    };
    const applyAccess = (): void => {
        const access = stepFormAccess(read(), step, contractType);
        for (const input of [message, primaryEntity, secondaryEntity]) input.disabled = !access.identity;
        restrict(stage, access.stages, step?.stage);
        restrict(mode, access.modes, undefined);
        filteringAttributes.disabled = !access.filteringAttributes;
        columns.refresh();
        asyncAutoDelete.disabled = !access.asyncAutoDelete;
        canBeBypassed.disabled = !access.canBeBypassed;
        canUseReadOnlyConnection.disabled = !access.canUseReadOnlyConnection;
    };
    stage.addEventListener('change', () => {
        // Only a stage the person picks changes the mode: opening the form changes nothing.
        const { modes } = stepFormAccess(read(), step, contractType);
        if (!modes.some(allowed => allowed === mode.value)) mode.value = modes[0];
        applyAccess();
    });
    mode.addEventListener('change', applyAccess);
    message.addEventListener('input', applyAccess);
    primaryEntity.addEventListener('input', applyAccess);
    applyAccess();
    return read;
}
