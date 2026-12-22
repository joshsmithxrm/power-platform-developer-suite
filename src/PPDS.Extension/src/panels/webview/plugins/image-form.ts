/** The Register Image and Update Image forms. The rules are in shared/plugin-form-fields.ts. */
import type { PluginImageDetail } from '../../../types.js';
import type { PluginDetailTarget, RecordRead } from '../shared/plugin-messages.js';
import { imageChanges, imageFormValues, imageRegistration, type ImageFormValues } from '../shared/plugin-form-fields.js';

import { checkbox, checkboxRow, field, note, textArea, textInput } from './form-controls.js';
import type { FormDefinition } from './plugin-forms.js';

export function registerImageForm(stepId: string, stepName: string, target: PluginDetailTarget): FormDefinition {
    return {
        title: 'Register Image',
        submitLabel: 'Register',
        source: { target },
        fill: content => {
            content.appendChild(note(`On step ${stepName}.`));
            const values = imageFields(content);
            return () => ({ command: 'registerImage', stepId, image: imageRegistration(values()) });
        },
    };
}

export function updateImageForm({ nodeId, seq, target }: RecordRead, image: PluginImageDetail): FormDefinition {
    return {
        title: 'Update Image',
        submitLabel: 'Update',
        source: { target, editing: { nodeId, seq } },
        fill: content => {
            const values = imageFields(content, image);
            return () => ({ command: 'updateImage', id: image.id, currentName: image.name, changes: imageChanges(values(), image) });
        },
    };
}

/** Adds the image fields and returns how to read them. */
function imageFields(content: HTMLElement, image?: PluginImageDetail): () => ImageFormValues {
    const initial = imageFormValues(image);
    const pre = checkbox(initial.pre);
    const post = checkbox(initial.post);
    const name = textInput(initial.name);
    const entityAlias = textInput(initial.entityAlias);
    const attributes = textArea(initial.attributes);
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
        field('Columns (comma-separated; blank for all)', attributes),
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
