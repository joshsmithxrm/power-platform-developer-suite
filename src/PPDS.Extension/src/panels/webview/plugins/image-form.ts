/** The Register Image and Update Image forms. The rules are in shared/plugin-form-fields.ts. */
import type { PluginImageDetail } from '../../../types.js';
import type { PluginDetailTarget, RecordRead } from '../shared/plugin-messages.js';
import { imageChanges, imageFormValues, imageRegistration, type ImageFormValues } from '../shared/plugin-form-fields.js';
import { tableOf, type LoadChoices } from '../shared/plugin-choices.js';

import { checkbox, checkboxRow, field, note, textArea, textInput } from './form-controls.js';
import { columnPicker } from './pickers.js';
import type { FormDefinition } from './plugin-forms.js';

export interface ImageFormContext {
    /** The table of the image's step, as the tree shows it. */
    table: string | undefined;
    load: LoadChoices;
}

export function registerImageForm(
    stepId: string, stepName: string, target: PluginDetailTarget, context: ImageFormContext,
): FormDefinition {
    return {
        title: 'Register Image',
        submitLabel: 'Register',
        source: { target },
        fill: content => {
            content.appendChild(note(`On step ${stepName}.`));
            const values = imageFields(content, undefined, context);
            return () => ({ command: 'registerImage', stepId, image: imageRegistration(values()) });
        },
    };
}

export function updateImageForm(
    { nodeId, seq, target }: RecordRead, image: PluginImageDetail, context: ImageFormContext,
): FormDefinition {
    return {
        title: 'Update Image',
        submitLabel: 'Update',
        source: { target, editing: { nodeId, seq } },
        fill: content => {
            const values = imageFields(content, image, context);
            return () => ({ command: 'updateImage', id: image.id, currentName: image.name, changes: imageChanges(values(), image) });
        },
    };
}

/** Adds the image fields and returns how to read them. */
function imageFields(content: HTMLElement, image: PluginImageDetail | undefined, { table, load }: ImageFormContext): () => ImageFormValues {
    const initial = imageFormValues(image);
    const pre = checkbox(initial.pre);
    const post = checkbox(initial.post);
    const name = textInput(initial.name);
    const entityAlias = textInput(initial.entityAlias);
    const attributes = textArea(initial.attributes);
    const columns = columnPicker(
        'Columns (comma-separated; blank for all)', attributes,
        () => tableOf(table), 'The step has no table', name => load({ list: 'columns', table: name }),
    );
    columns.refresh();
    const description = textInput(initial.description);
    const messagePropertyName = textInput(initial.messagePropertyName);

    // On a new image the alias follows the name until the person types one.
    let aliasFollowsName = !image;
    name.addEventListener('input', () => { if (aliasFollowsName) entityAlias.value = name.value; });
    entityAlias.addEventListener('input', () => { aliasFollowsName = false; });

    content.append(
        checkboxRow(['Pre image', pre], ['Post image', post]),
        field('Name *', name),
        field(image ? 'Entity Alias *' : 'Entity Alias (blank for the name)', entityAlias),
        columns.element,
        field('Description', description),
        field(image ? 'Message Property Name' : 'Message Property Name (blank to choose it from the message)', messagePropertyName),
    );
    return () => ({
        pre: pre.checked,
        post: post.checked,
        name: name.value,
        entityAlias: entityAlias.value,
        attributes: attributes.value,
        description: description.value,
        messagePropertyName: messagePropertyName.value,
    });
}
