/**
 * One source of truth for the Plugins panel's service endpoint forms: the entity type each form
 * posts, which fields each form shows, hides or locks, the message it builds on save, and how the
 * host turns that message into the daemon's `serviceEndpoints/register` and `serviceEndpoints/update`
 * named parameters.
 *
 * The webview and the host both import this module, so the form and the RPC mapping cannot drift apart.
 */
import type { PluginDetailTarget, PluginsPanelWebviewToHost } from './message-types.js';

export type ServiceBusContract = 'queue' | 'topic' | 'eventhub';

/** Reads a Service Bus contract from a message; anything unrecognised opens the queue form. */
export function toServiceBusContract(value: string | undefined): ServiceBusContract {
    return value === 'topic' || value === 'eventhub' ? value : 'queue';
}

/** Entity type posted for each service endpoint form, and the daemon's contract type for it. */
export const SERVICE_ENDPOINT_KINDS = {
    webhook: { entityType: 'webhook', contractType: 'Webhook' },
    queue: { entityType: 'serviceendpoint_queue', contractType: 'Queue' },
    topic: { entityType: 'serviceendpoint_topic', contractType: 'Topic' },
    eventhub: { entityType: 'serviceendpoint_eventhub', contractType: 'EventHub' },
} as const;

export type ServiceEndpointEntityType =
    (typeof SERVICE_ENDPOINT_KINDS)[keyof typeof SERVICE_ENDPOINT_KINDS]['entityType'];

const CONTRACT_TYPE_BY_ENTITY_TYPE: ReadonlyMap<string, string> = new Map(
    Object.values(SERVICE_ENDPOINT_KINDS).map(k => [k.entityType, k.contractType]),
);

export function isServiceEndpointEntityType(entityType: string): entityType is ServiceEndpointEntityType {
    return CONTRACT_TYPE_BY_ENTITY_TYPE.has(entityType);
}

/** The Plugins tree's node id for a service endpoint or webhook (the daemon's id is a bare GUID). */
export function serviceEndpointNodeId(endpointId: string): string {
    return `serviceendpoint:${endpointId}`;
}

/**
 * Which update form the panel's Update action opens for a service endpoint detail
 * (the `serviceEndpoints/get` DTO). Contracts the panel has no form for (OneWay, TwoWay, Rest) get none.
 */
export function serviceEndpointEditTarget(
    detail: Record<string, unknown> | null | undefined,
): { form: 'webhook' } | { form: 'serviceBus'; contract: ServiceBusContract } | undefined {
    if (!detail || typeof detail['id'] !== 'string' || detail['id'] === '') return undefined;
    if (detail['isWebhook'] === true || detail['contractType'] === 'Webhook') return { form: 'webhook' };
    switch (detail['contractType']) {
        case 'Queue': return { form: 'serviceBus', contract: 'queue' };
        case 'Topic': return { form: 'serviceBus', contract: 'topic' };
        case 'EventHub': return { form: 'serviceBus', contract: 'eventhub' };
        default: return undefined;
    }
}

// ── Field access: what each form shows, hides or locks ──────────────────────

/**
 * Parameters the daemon's methods can save (RpcMethodHandler.ServiceEndpoints.cs; the extension's
 * tests read that file and fail if these drift). environmentUrl and profileName are added by the client.
 */
export const REGISTER_PARAMETERS: readonly string[] = [
    'name', 'contractType', 'url', 'namespaceAddress', 'path', 'authType', 'authValue',
    'sasKeyName', 'sasKey', 'sasToken', 'messageFormat', 'userClaim',
];
export const UPDATE_PARAMETERS: readonly string[] = ['name', 'description', 'url', 'authType', 'authValue'];

/** Each webhook form field and the daemon parameter it is saved as. */
export const WEBHOOK_FORM_FIELDS = {
    name: 'name',
    url: 'url',
    authType: 'authType',
    value: 'authValue',
    keyValuePairs: 'authValue',
} as const;
export type WebhookFormField = keyof typeof WEBHOOK_FORM_FIELDS;

/** Each Service Bus form field and the daemon parameter it is saved as. */
export const SERVICE_BUS_FORM_FIELDS = {
    name: 'name',
    namespaceAddress: 'namespaceAddress',
    path: 'path',
    authType: 'authType',
    sasKeyName: 'sasKeyName',
    sasKey: 'sasKey',
    sasToken: 'sasToken',
    messageFormat: 'messageFormat',
    userClaim: 'userClaim',
    description: 'description',
} as const;
export type ServiceBusFormField = keyof typeof SERVICE_BUS_FORM_FIELDS;

/**
 * editable: shown and saved. hidden: not shown on a create form, because register cannot save it.
 * readOnly: shown with its existing value on an edit form but never saved, because update cannot save it.
 */
export type FieldAccess = 'editable' | 'readOnly' | 'hidden';

function accessFor(parameter: string, isUpdate: boolean): FieldAccess {
    if (isUpdate) return UPDATE_PARAMETERS.includes(parameter) ? 'editable' : 'readOnly';
    return REGISTER_PARAMETERS.includes(parameter) ? 'editable' : 'hidden';
}

export function webhookFieldAccess(field: WebhookFormField, isUpdate: boolean): FieldAccess {
    return accessFor(WEBHOOK_FORM_FIELDS[field], isUpdate);
}

export function serviceBusFieldAccess(field: ServiceBusFormField, isUpdate: boolean): FieldAccess {
    // update accepts authType, but not the SAS key or token that must go with it, so changing a
    // Service Bus endpoint's auth type there would leave it without credentials: locked with them.
    if (isUpdate && field === 'authType') return 'readOnly';
    return accessFor(SERVICE_BUS_FORM_FIELDS[field], isUpdate);
}

/** Message format options, valued with the names the daemon maps (BinaryXML, TextXML, Json). */
export function serviceBusMessageFormatOptions(contract: ServiceBusContract): { value: string; label: string }[] {
    const formats = [
        { value: 'BinaryXML', label: '.NET Binary' },
        { value: 'TextXML', label: 'XML' },
        { value: 'Json', label: 'JSON' },
    ];
    // Event Hub does not support .NET Binary.
    return contract === 'eventhub' ? formats.slice(1) : formats;
}

type SelectOption = { value: string; label: string };

/** Create forms use the default. Edit forms always show the record's actual value. */
function endpointSelect(
    options: SelectOption[], existing: Record<string, unknown> | undefined, field: string, defaultValue: string,
): [SelectOption[], string] {
    const selected = existing ? String(existing[field] ?? '') : defaultValue;
    if (options.some(option => option.value === selected)) return [options, selected];
    return [[...options, { value: selected, label: selected || 'Not set' }], selected];
}

export function webhookAuthSelect(existing?: Record<string, unknown>) {
    return endpointSelect([
        { value: 'HttpHeader', label: 'HTTP Header' },
        { value: 'WebhookKey', label: 'Webhook Key' },
        { value: 'HttpQueryString', label: 'HTTP Query String' },
    ], existing, 'authType', 'HttpHeader');
}

export function serviceBusSelects(contract: ServiceBusContract, existing?: Record<string, unknown>) {
    return {
        authType: endpointSelect([
            { value: 'SASKey', label: 'SAS Key' },
            { value: 'SASToken', label: 'SAS Token' },
        ], existing, 'authType', 'SASKey'),
        messageFormat: endpointSelect(serviceBusMessageFormatOptions(contract), existing, 'messageFormat',
            contract === 'eventhub' ? 'Json' : 'BinaryXML'),
        userClaim: endpointSelect([
            { value: 'None', label: 'None' },
            { value: 'UserId', label: 'User ID' },
        ], existing, 'userClaim', 'None'),
    };
}

export function webhookSecretFields(selected: string, stored: string | undefined) {
    const showPairs = selected === 'HttpHeader' || selected === 'HttpQueryString';
    return {
        showKey: selected === 'WebhookKey',
        showPairs,
        keyPlaceholder: selected === 'WebhookKey' && selected === stored ? 'Leave blank to keep the stored key' : '',
        pairHint: showPairs && selected === stored
            ? 'Stored pairs are not shown. Leave the list empty to keep them, or add a pair to replace them all.'
            : '',
    };
}

// ── Messages the forms post on save ─────────────────────────────────────────

type EntityMessage = Extract<PluginsPanelWebviewToHost, { command: 'registerEntity' | 'updateEntity' }>;

interface EndpointEdit {
    id: string;
    target: PluginDetailTarget;
}

function entityMessage(entityType: ServiceEndpointEntityType, fields: Record<string, unknown>, edit?: EndpointEdit): EntityMessage {
    return edit
        ? { command: 'updateEntity', entityType, id: edit.id, target: edit.target, fields }
        : { command: 'registerEntity', entityType, fields };
}

/** Raw values read from the webhook form's inputs. */
export interface WebhookFormValues {
    name: string;
    url: string;
    authType: string;
    /** The WebhookKey value input. */
    webhookKey: string;
    /** The key and value inputs of each HttpHeader / HttpQueryString row. */
    pairs: { key: string; value: string }[];
}

function completePairs(pairs: WebhookFormValues['pairs']): WebhookFormValues['pairs'] {
    const complete = [];
    for (const pair of pairs) {
        if (!pair || typeof pair.key !== 'string' || typeof pair.value !== 'string') {
            throw new Error('Enter a key and a value for each pair.');
        }
        const key = pair.key.trim();
        const value = pair.value.trim();
        if (!key && !value) continue;
        if (!key || !value) throw new Error('Enter a key and a value for each pair.');
        complete.push({ key, value });
    }
    return complete;
}

/** Builds the message the webhook form posts on save. */
export function webhookFormMessage(values: WebhookFormValues, edit?: EndpointEdit & { storedAuthType: string }): EntityMessage {
    const isUpdate = !!edit;
    const { showKey, showPairs } = webhookSecretFields(values.authType, edit?.storedAuthType);
    const changed = isUpdate && values.authType !== edit.storedAuthType;
    const pairs = showPairs ? completePairs(values.pairs) : [];
    const hasSecret = showKey ? !!values.webhookKey.trim() : pairs.length > 0;
    if (changed && !hasSecret) {
        throw new Error('Enter a secret for the new auth type.');
    }
    const all: Partial<Record<WebhookFormField, unknown>> = {
        name: values.name.trim(),
        url: values.url.trim(),
        authType: values.authType,
        value: values.webhookKey,
        keyValuePairs: pairs,
    };
    // Only the secret input that belongs to the chosen auth type is sent.
    if (!showPairs) delete all.keyValuePairs;
    if (!showKey) delete all.value;
    if (isUpdate && !hasSecret) delete all.authType;

    const fields: Record<string, unknown> = {};
    for (const [field, value] of Object.entries(all)) {
        if (webhookFieldAccess(field as WebhookFormField, isUpdate) === 'editable') fields[field] = value;
    }
    return entityMessage(SERVICE_ENDPOINT_KINDS.webhook.entityType, fields, edit);
}

/** Raw values read from the Service Bus form's inputs (locked inputs included; they are dropped here). */
export interface ServiceBusFormValues {
    name: string;
    namespaceAddress: string;
    path: string;
    authType: string;
    sasKeyName: string;
    sasKey: string;
    sasToken: string;
    messageFormat: string;
    userClaim: string;
    description: string;
}

/** Builds the message the Service Bus (queue, topic or event hub) form posts on save. */
export function serviceBusFormMessage(
    contract: ServiceBusContract,
    values: ServiceBusFormValues,
    edit?: EndpointEdit,
): EntityMessage {
    const isUpdate = !!edit;
    const all: Partial<Record<ServiceBusFormField, string>> = {
        name: values.name.trim(),
        namespaceAddress: values.namespaceAddress.trim(),
        path: values.path.trim(),
        authType: values.authType,
        messageFormat: values.messageFormat,
        userClaim: values.userClaim,
        description: values.description.trim(),
    };
    if (values.authType === 'SASKey') {
        all.sasKeyName = values.sasKeyName.trim();
        all.sasKey = values.sasKey.trim();
    } else {
        all.sasToken = values.sasToken.trim();
    }

    const fields: Record<string, unknown> = {};
    for (const [field, value] of Object.entries(all)) {
        if (serviceBusFieldAccess(field as ServiceBusFormField, isUpdate) === 'editable') fields[field] = value;
    }
    return entityMessage(SERVICE_ENDPOINT_KINDS[contract].entityType, fields, edit);
}

// ── Host side: message fields to daemon parameters ──────────────────────────

export function requireEndpointUpdateTarget(
    target: PluginDetailTarget | undefined, environmentUrl: string | undefined, profileName: string | undefined,
): asserts target is PluginDetailTarget {
    if (!target?.environmentUrl || target.environmentUrl !== environmentUrl || target.profileName !== profileName) {
        throw new Error('The panel has moved to another environment or profile since the form was opened. Nothing was changed. Select the endpoint again.');
    }
}

function escapeXmlAttribute(value: string): string {
    return value
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;')
        .replace(/'/g, '&apos;');
}

/**
 * The webhook auth value the daemon stores: the key for WebhookKey, or the
 * `<settings><setting name="X" value="Y" /></settings>` document for HttpHeader / HttpQueryString.
 * A blank value is omitted, so an update never clears the stored secret by accident.
 */
function webhookAuthValue(fields: Record<string, unknown>): string | undefined {
    if (fields['authType'] === 'WebhookKey' || (fields['authType'] === undefined && 'value' in fields)) {
        const key = typeof fields['value'] === 'string' ? fields['value'] : '';
        return key.trim() ? key : undefined;
    }
    const pairs = Array.isArray(fields['keyValuePairs'])
        ? (fields['keyValuePairs'] as { key: string; value: string }[])
        : [];
    const keyedPairs = completePairs(pairs);
    if (keyedPairs.length === 0) return undefined;
    const settings = keyedPairs
        .map(p => `<setting name="${escapeXmlAttribute(p.key)}" value="${escapeXmlAttribute(p.value)}" />`)
        .join('');
    return `<settings>${settings}</settings>`;
}

function setIfPresent(target: Record<string, unknown>, key: string, value: unknown): void {
    if (typeof value === 'string' && value !== '') target[key] = value;
}

/**
 * Adapts a service endpoint form's fields to the named parameters of the daemon's
 * `serviceEndpoints/register` (isUpdate false) or `serviceEndpoints/update` (isUpdate true).
 * A field the form hides or locks in that mode is never passed on, whatever the message carries,
 * and only parameters the daemon method declares are returned (it rejects a request with any other name).
 */
export function serviceEndpointRpcFields(
    entityType: ServiceEndpointEntityType,
    fields: Record<string, unknown>,
    isUpdate: boolean,
): Record<string, unknown> {
    const result: Record<string, unknown> = {};

    if (entityType === SERVICE_ENDPOINT_KINDS.webhook.entityType) {
        const editable = (field: WebhookFormField) => webhookFieldAccess(field, isUpdate) === 'editable';
        if (!isUpdate) result['contractType'] = SERVICE_ENDPOINT_KINDS.webhook.contractType;
        for (const field of ['name', 'url', 'authType'] as const) {
            if (editable(field)) setIfPresent(result, WEBHOOK_FORM_FIELDS[field], fields[field]);
        }
        if (editable('value') && editable('keyValuePairs')) setIfPresent(result, 'authValue', webhookAuthValue(fields));
        if (isUpdate && result['authValue'] && !result['authType']) {
            throw new Error('Select the auth type for the new secret.');
        }
        if (isUpdate && 'authType' in fields && !result['authValue']) {
            throw new Error('Enter a secret for the new auth type.');
        }
        return result;
    }

    if (!isUpdate) result['contractType'] = CONTRACT_TYPE_BY_ENTITY_TYPE.get(entityType);
    const authType = fields['authType'];
    for (const field of Object.keys(SERVICE_BUS_FORM_FIELDS) as ServiceBusFormField[]) {
        if (serviceBusFieldAccess(field, isUpdate) !== 'editable') continue;
        // Only the SAS values that belong to the chosen auth type are sent.
        if ((field === 'sasKeyName' || field === 'sasKey') && authType !== 'SASKey') continue;
        if (field === 'sasToken' && authType === 'SASKey') continue;
        const parameter = SERVICE_BUS_FORM_FIELDS[field];
        if (field === 'description') {
            // The edit form is preloaded with the current description, so a blank one is sent: it clears it.
            if (typeof fields[field] === 'string') result[parameter] = fields[field];
        } else {
            setIfPresent(result, parameter, fields[field]);
        }
    }
    return result;
}
