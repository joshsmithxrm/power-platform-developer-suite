/** The inputs the Plugins panel's forms are built from. */
import type { SelectOption } from '../shared/plugin-form-fields.js';

export function textInput(value = ''): HTMLInputElement {
    const input = document.createElement('input');
    input.type = 'text';
    input.className = 'form-input';
    input.value = value;
    return input;
}

/** For a secret: never filled in from a record. */
export function passwordInput(): HTMLInputElement {
    const input = textInput();
    input.type = 'password';
    return input;
}

export function numberInput(value: string): HTMLInputElement {
    const input = textInput();
    input.type = 'number';
    input.min = '1';
    input.value = value;
    return input;
}

export function textArea(value = ''): HTMLTextAreaElement {
    const area = document.createElement('textarea');
    area.className = 'form-textarea';
    area.value = value;
    return area;
}

export function select(options: readonly SelectOption[], selected: string): HTMLSelectElement {
    const element = document.createElement('select');
    element.className = 'form-select';
    for (const option of options) {
        const el = document.createElement('option');
        el.value = option.value;
        el.textContent = option.label;
        el.selected = option.value === selected;
        element.appendChild(el);
    }
    return element;
}

export function checkbox(checked: boolean): HTMLInputElement {
    const input = document.createElement('input');
    input.type = 'checkbox';
    input.className = 'form-checkbox';
    input.checked = checked;
    return input;
}

export function button(label: string, kind: 'primary' | 'secondary', onClick: () => void): HTMLButtonElement {
    const element = document.createElement('button');
    element.type = 'button';
    element.className = `form-btn form-btn-${kind}`;
    element.textContent = label;
    element.addEventListener('click', onClick);
    return element;
}

export function note(text: string): HTMLParagraphElement {
    const element = document.createElement('p');
    element.className = 'form-note';
    element.textContent = text;
    return element;
}

let nextFieldId = 0;

function labelled(label: string, input: HTMLElement): HTMLLabelElement {
    input.id ||= `plugin-field-${++nextFieldId}`;
    const element = document.createElement('label');
    element.htmlFor = input.id;
    element.textContent = label;
    return element;
}

export function field(label: string, input: HTMLElement): HTMLDivElement {
    const element = document.createElement('div');
    element.className = 'form-field';
    element.append(labelled(label, input), input);
    return element;
}

/** Checkboxes with their labels beside them, on one line where they fit. */
export function checkboxRow(...boxes: [label: string, input: HTMLInputElement][]): HTMLDivElement {
    const row = document.createElement('div');
    row.className = 'form-checkbox-row';
    for (const [label, input] of boxes) {
        const pair = document.createElement('span');
        pair.className = 'form-checkbox-pair';
        pair.append(input, labelled(label, input));
        row.appendChild(pair);
    }
    return row;
}

/** A field that is shown but cannot be changed here. */
export function lock(input: HTMLInputElement | HTMLSelectElement): void {
    input.disabled = true;
    input.classList.add('form-input-readonly');
}
