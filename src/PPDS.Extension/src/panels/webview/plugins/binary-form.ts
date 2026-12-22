/** Update Assembly Binary and Update Package Binary: uploads a new build to the selected record. */
import type { PluginDetailTarget } from '../shared/plugin-messages.js';

import { field, note } from './form-controls.js';
import type { FormDefinition } from './plugin-forms.js';

export function binaryUpdateForm(type: 'assembly' | 'package', id: string, name: string, target: PluginDetailTarget): FormDefinition {
    const extension = type === 'assembly' ? '.dll' : '.nupkg';
    return {
        title: `Update ${type === 'assembly' ? 'Assembly' : 'Package'} Binary`,
        submitLabel: 'Upload',
        source: { target },
        fill: content => {
            const input = document.createElement('input');
            input.type = 'file';
            input.accept = extension;
            content.append(note(`Choose the new ${extension} file for ${name}.`), field('File *', input));
            return async () => {
                const file = input.files?.[0];
                if (!file) throw new Error('Choose a file.');
                return {
                    command: type === 'assembly' ? 'updateAssemblyContent' : 'updatePackageContent',
                    id, fileName: file.name, content: await readBase64(file),
                };
            };
        },
    };
}

/** Reads the file when it is uploaded. The browser refuses a file rebuilt since it was chosen. */
function readBase64(file: File): Promise<string> {
    return new Promise((resolve, reject) => {
        const reader = new FileReader();
        // A data URL: "data:<type>;base64,<content>".
        reader.onload = () => resolve(typeof reader.result === 'string' ? reader.result.split(',')[1] ?? '' : '');
        reader.onerror = () => reject(new Error('The file could not be read. If it was rebuilt since you chose it, choose it again.'));
        reader.readAsDataURL(file);
    });
}
