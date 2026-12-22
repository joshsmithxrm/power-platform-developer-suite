/** The forms that upload a file: Register Assembly, Register Package, Update Assembly Binary and Update Package Binary. */
import type { LoadChoices } from '../shared/plugin-choices.js';
import type { PluginDetailTarget, PluginWrite } from '../shared/plugin-messages.js';

import { field, note, textInput } from './form-controls.js';
import { suggestingField } from './pickers.js';
import type { FormDefinition } from './plugin-forms.js';

export function registerAssemblyForm(target: PluginDetailTarget): FormDefinition {
    return fileForm(
        { title: 'Register Assembly', submitLabel: 'Register', source: { target } }, '.dll',
        'Choose the .dll file. Every plug-in class in it is registered too. Register their steps afterwards. '
            + 'An assembly that is not signed has to be in a plug-in package: use Register Package instead.',
        file => ({ command: 'registerAssembly', ...file }));
}

export function registerPackageForm(target: PluginDetailTarget, load: LoadChoices): FormDefinition {
    const solution = textInput();
    return fileForm(
        { title: 'Register Package', submitLabel: 'Register', source: { target } }, '.nupkg',
        'Choose the .nupkg file and an unmanaged solution. Every plug-in class in the package is registered too. '
            + 'The package\'s name starts with the prefix of the solution\'s publisher and cannot be changed later. '
            + 'Steps that you register in this panel are not added to a solution. Add them to it before you export it.',
        file => {
            const solutionName = solution.value.trim();
            if (!solutionName) throw new Error('Choose a solution.');
            return { command: 'registerPackage', ...file, solutionName };
        },
        () => suggestingField('Solution *', solution, () => load({ list: 'solutions' })));
}

export function binaryUpdateForm(type: 'assembly' | 'package', id: string, name: string, target: PluginDetailTarget): FormDefinition {
    const extension = type === 'assembly' ? '.dll' : '.nupkg';
    return fileForm(
        { title: `Update ${type === 'assembly' ? 'Assembly' : 'Package'} Binary`, submitLabel: 'Upload', source: { target } }, extension,
        `Choose the new ${extension} file for ${name}.`,
        file => ({ command: type === 'assembly' ? 'updateAssemblyContent' : 'updatePackageContent', id, ...file }));
}

function fileForm(
    form: Omit<FormDefinition, 'fill'>, extension: string, hint: string,
    toWrite: (file: { fileName: string; content: string }) => PluginWrite, otherField?: () => HTMLElement,
): FormDefinition {
    return {
        ...form,
        fill: content => {
            const input = document.createElement('input');
            input.type = 'file';
            input.accept = extension;
            content.append(note(hint), field('File *', input));
            if (otherField) content.append(otherField());
            return async () => {
                const file = input.files?.[0];
                if (!file) throw new Error('Choose a file.');
                return toWrite({ fileName: file.name, content: await readBase64(file) });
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
