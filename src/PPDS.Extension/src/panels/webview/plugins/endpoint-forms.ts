/** The webhook and Service Bus endpoint forms. The rules are in shared/service-endpoint-form.ts. */
import type { ServiceEndpointDetail } from '../../../types.js';
import type { PluginDetailTarget, RecordRead, ServiceBusContract } from '../shared/plugin-messages.js';
import type { FormSource } from '../shared/plugin-form-session.js';
import {
    SERVICE_BUS_CONTRACTS, serviceBusChanges, serviceBusFieldAccess, serviceBusRegistration, serviceBusSelects,
    serviceEndpointForm, webhookAuthSelect, webhookChanges, webhookRegistration, webhookSecretFields,
    type ServiceBusFormValues, type WebhookFormValues,
} from '../shared/service-endpoint-form.js';

import { button, field, lock, note, passwordInput, select, textInput } from './form-controls.js';
import type { FormDefinition } from './plugin-forms.js';

function editSource({ nodeId, seq, target }: RecordRead): FormSource {
    return { target, editing: { nodeId, seq } };
}

export function registerWebhookForm(target: PluginDetailTarget): FormDefinition {
    return {
        title: 'Register Webhook',
        submitLabel: 'Register',
        source: { target },
        fill: content => {
            const values = webhookFields(content);
            return () => ({ command: 'registerServiceEndpoint', endpoint: webhookRegistration(values()) });
        },
    };
}

export function registerServiceBusForm(target: PluginDetailTarget): FormDefinition {
    return {
        title: 'Register Service Endpoint',
        submitLabel: 'Register',
        source: { target },
        fill: content => {
            const kinds = Object.keys(SERVICE_BUS_CONTRACTS) as ServiceBusContract[];
            const kindSelect = select(kinds.map(value => ({ value, label: SERVICE_BUS_CONTRACTS[value].label })), 'queue');
            const chosen = (): ServiceBusContract => kinds.find(kind => kind === kindSelect.value) ?? 'queue';
            const fields = document.createElement('div');
            content.append(field('Type', kindSelect), fields);
            let values = serviceBusFields(fields, chosen());
            kindSelect.addEventListener('change', () => {
                // The fields differ by type. What was typed is carried over, except a choice the new type lacks.
                const typed = values();
                fields.replaceChildren();
                values = serviceBusFields(fields, chosen(), undefined, typed);
            });
            return () => ({ command: 'registerServiceEndpoint', endpoint: serviceBusRegistration(chosen(), values()) });
        },
    };
}

/** The edit form for an endpoint, or undefined when the panel has none for its kind. */
export function updateEndpointForm(read: RecordRead, endpoint: ServiceEndpointDetail): FormDefinition | undefined {
    const form = serviceEndpointForm(endpoint);
    if (!form) return undefined;
    if (form.kind === 'webhook') {
        return {
            title: 'Update Webhook',
            submitLabel: 'Update',
            source: editSource(read),
            fill: content => {
                const values = webhookFields(content, endpoint);
                return () => ({
                    command: 'updateServiceEndpoint', id: endpoint.id, currentName: endpoint.name,
                    changes: webhookChanges(values(), endpoint.authType),
                });
            },
        };
    }
    const { kind } = form;
    return {
        title: `Update ${SERVICE_BUS_CONTRACTS[kind].label} Endpoint`,
        submitLabel: 'Update',
        source: editSource(read),
        fill: content => {
            content.appendChild(note('Only the name and description can be changed after registration.'));
            const values = serviceBusFields(content, kind, endpoint);
            return () => ({
                command: 'updateServiceEndpoint', id: endpoint.id, currentName: endpoint.name,
                changes: serviceBusChanges(kind, values()),
            });
        },
    };
}

/** Adds the webhook fields and returns how to read them. */
function webhookFields(content: HTMLElement, existing?: ServiceEndpointDetail): () => WebhookFormValues {
    const name = textInput(existing?.name);
    const url = textInput(existing?.url ?? '');
    const authType = select(...webhookAuthSelect(existing));
    const webhookKey = passwordInput();
    const keyField = field('Key', webhookKey);

    const pairs: { key: HTMLInputElement; value: HTMLInputElement }[] = [];
    const pairList = document.createElement('div');
    const pairHint = note('');
    const pairFields = document.createElement('div');
    pairFields.className = 'form-field';
    const addPair = button('Add Pair', 'secondary', () => {
        const pair = { key: textInput(), value: passwordInput() };
        pair.key.placeholder = 'Key';
        pair.key.setAttribute('aria-label', 'Key');
        pair.value.placeholder = 'Value';
        pair.value.setAttribute('aria-label', 'Value');
        const row = document.createElement('div');
        row.className = 'kv-row';
        const remove = button('\u00D7', 'secondary', () => {
            pairs.splice(pairs.indexOf(pair), 1);
            row.remove();
        });
        remove.setAttribute('aria-label', 'Remove this pair');
        row.append(pair.key, pair.value, remove);
        pairs.push(pair);
        pairList.appendChild(row);
        pair.key.focus();
    });
    pairFields.append(pairHint, pairList, addPair);
    content.append(field('Name *', name), field('URL *', url), field('Auth Type', authType), keyField, pairFields);

    const showSecretFields = (): void => {
        const fields = webhookSecretFields(authType.value, existing?.authType);
        keyField.hidden = !fields.showKey;
        webhookKey.placeholder = fields.keyPlaceholder;
        pairFields.hidden = !fields.showPairs;
        pairHint.textContent = fields.pairHint;
        pairHint.hidden = !fields.pairHint;
    };
    authType.addEventListener('change', showSecretFields);
    showSecretFields();

    return () => ({
        name: name.value,
        url: url.value,
        authType: authType.value,
        webhookKey: webhookKey.value,
        pairs: pairs.map(({ key, value }) => ({ key: key.value, value: value.value })),
    });
}

/**
 * Adds the Service Bus fields and returns how to read them. A field registration cannot save is left
 * off that form; one an update cannot save is shown on the edit form, locked.
 */
function serviceBusFields(
    content: HTMLElement, contract: ServiceBusContract, existing?: ServiceEndpointDetail, typed?: ServiceBusFormValues,
): () => ServiceBusFormValues {
    const access = (name: keyof ServiceBusFormValues) => serviceBusFieldAccess(name, !!existing);
    const add = <T extends HTMLInputElement | HTMLSelectElement>(name: keyof ServiceBusFormValues, label: string, input: T): [T, HTMLElement] => {
        const readOnly = access(name) === 'readOnly';
        const element = field(readOnly ? `${label.replace(/ \*$/, '')} (read-only)` : label, input);
        if (readOnly) lock(input);
        if (access(name) !== 'hidden') content.appendChild(element);
        return [input, element];
    };
    /** Never filled in from the record: the service does not return it. */
    const addStored = (name: 'sasKeyName' | 'sasKey' | 'sasToken', label: string) => {
        const input = name === 'sasKeyName' ? textInput() : passwordInput();
        input.value = typed?.[name] ?? '';
        if (existing) input.placeholder = 'Stored; not shown';
        return add(name, label, input);
    };
    const selects = serviceBusSelects(contract, existing);
    const addSelect = (name: 'authType' | 'messageFormat' | 'userClaim', label: string) => {
        const [options, selected] = selects[name];
        const kept = options.find(option => option.value === typed?.[name])?.value;
        return add(name, label, select(options, kept ?? selected));
    };

    const [name] = add('name', 'Name *', textInput(typed?.name ?? existing?.name));
    const [namespaceAddress] = add('namespaceAddress', 'Namespace Address *', textInput(typed?.namespaceAddress ?? existing?.namespaceAddress ?? ''));
    namespaceAddress.placeholder = 'sb://...';
    const [path] = add('path', `${SERVICE_BUS_CONTRACTS[contract].label} Name *`, textInput(typed?.path ?? existing?.path ?? ''));
    const [authType] = addSelect('authType', 'Auth Type');
    const [sasKeyName, sasKeyNameField] = addStored('sasKeyName', 'SAS Key Name');
    const [sasKey, sasKeyField] = addStored('sasKey', 'SAS Key');
    const [sasToken, sasTokenField] = addStored('sasToken', 'SAS Token');
    const [messageFormat] = addSelect('messageFormat', 'Message Format');
    const [userClaim] = addSelect('userClaim', 'User Claim');
    const [description] = add('description', 'Description', textInput(existing?.description ?? ''));

    const showSecretFields = (): void => {
        sasKeyNameField.hidden = sasKeyField.hidden = authType.value !== 'SASKey';
        sasTokenField.hidden = authType.value !== 'SASToken';
    };
    authType.addEventListener('change', showSecretFields);
    showSecretFields();

    return () => ({
        name: name.value,
        namespaceAddress: namespaceAddress.value,
        path: path.value,
        authType: authType.value,
        sasKeyName: sasKeyName.value,
        sasKey: sasKey.value,
        sasToken: sasToken.value,
        messageFormat: messageFormat.value,
        userClaim: userClaim.value,
        description: description.value,
    });
}
