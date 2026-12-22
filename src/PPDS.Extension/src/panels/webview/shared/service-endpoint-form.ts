/**
 * One source of truth for the Plugins panel's service endpoint forms: which form a record opens, which
 * fields each form shows, hides or locks, what it saves, and how the host turns that into the named
 * parameters of the daemon's `serviceEndpoints/register` and `serviceEndpoints/update`.
 *
 * The webview and the host both import this module, so the form and the RPC mapping cannot drift apart.
 */
import type {
    ServiceBusAuthType, ServiceBusContractType, ServiceBusMessageFormat, ServiceBusRegisterParams, ServiceBusUserClaim,
    ServiceEndpointDetail, ServiceEndpointsUpdateParams, WebhookAuthType, WebhookRegisterParams,
} from '../../../types.js';
import type { SelectOption } from './plugin-form-fields.js';
import { withStored } from './plugin-form-fields.js';
import type { EndpointChanges, EndpointRegistration, KeyValuePair, ServiceBusContract, WebhookSecret } from './plugin-messages.js';

/** Each Service Bus form, the daemon's contract type for it, and its name on screen. */
export const SERVICE_BUS_CONTRACTS: Readonly<Record<ServiceBusContract, { contractType: ServiceBusContractType; label: string }>> = {
    queue: { contractType: 'Queue', label: 'Queue' },
    topic: { contractType: 'Topic', label: 'Topic' },
    eventhub: { contractType: 'EventHub', label: 'Event Hub' },
};

/**
 * Which form a service endpoint record opens. Contracts the panel has no form for (OneWay, TwoWay,
 * Rest) get none.
 */
export function serviceEndpointForm(
    detail: ServiceEndpointDetail | undefined,
): { kind: 'webhook' } | { kind: ServiceBusContract } | undefined {
    if (!detail?.id) return undefined;
    if (detail.isWebhook || detail.contractType === 'Webhook') return { kind: 'webhook' };
    const contract = (Object.keys(SERVICE_BUS_CONTRACTS) as ServiceBusContract[])
        .find(kind => SERVICE_BUS_CONTRACTS[kind].contractType === detail.contractType);
    return contract && { kind: contract };
}

// ── Field access: what the Service Bus form shows, hides or locks ───────────

/**
 * editable: shown and saved. hidden: not shown on a create form, because register cannot save it.
 * readOnly: shown with its existing value on an edit form but never saved, because update cannot save
 * it (or, for the auth type, cannot save the SAS key or token that must go with it).
 */
export type FieldAccess = 'editable' | 'readOnly' | 'hidden';

export function serviceBusFieldAccess(field: keyof ServiceBusFormValues, isUpdate: boolean): FieldAccess {
    if (isUpdate) return field === 'name' || field === 'description' ? 'editable' : 'readOnly';
    return field === 'description' ? 'hidden' : 'editable';
}

const WEBHOOK_AUTH_TYPES: readonly SelectOption<WebhookAuthType>[] = [
    { value: 'HttpHeader', label: 'HTTP Header' },
    { value: 'WebhookKey', label: 'Webhook Key' },
    { value: 'HttpQueryString', label: 'HTTP Query String' },
];
const SERVICE_BUS_AUTH_TYPES: readonly SelectOption<ServiceBusAuthType>[] = [
    { value: 'SASKey', label: 'SAS Key' },
    { value: 'SASToken', label: 'SAS Token' },
];
const USER_CLAIMS: readonly SelectOption<ServiceBusUserClaim>[] = [
    { value: 'None', label: 'None' },
    { value: 'UserId', label: 'User ID' },
];

/** Message format options, valued with the names the daemon maps (BinaryXML, TextXML, Json). */
export function serviceBusMessageFormatOptions(contract: ServiceBusContract): SelectOption<ServiceBusMessageFormat>[] {
    const formats: SelectOption<ServiceBusMessageFormat>[] = [
        { value: 'BinaryXML', label: '.NET Binary' },
        { value: 'TextXML', label: 'XML' },
        { value: 'Json', label: 'JSON' },
    ];
    // Event Hub does not support .NET Binary.
    return contract === 'eventhub' ? formats.slice(1) : formats;
}

/** Create forms use the default. Edit forms always show the record's actual value. */
function endpointSelect(
    options: readonly SelectOption[], existing: boolean, stored: string | null | undefined, defaultValue: string,
): [SelectOption[], string] {
    const selected = existing ? stored ?? '' : defaultValue;
    return [withStored(options, selected), selected];
}

export function webhookAuthSelect(existing?: Pick<ServiceEndpointDetail, 'authType'>) {
    return endpointSelect(WEBHOOK_AUTH_TYPES, !!existing, existing?.authType, 'HttpHeader');
}

export function serviceBusSelects(
    contract: ServiceBusContract, existing?: Partial<Pick<ServiceEndpointDetail, 'authType' | 'messageFormat' | 'userClaim'>>,
) {
    return {
        authType: endpointSelect(SERVICE_BUS_AUTH_TYPES, !!existing, existing?.authType, 'SASKey'),
        messageFormat: endpointSelect(serviceBusMessageFormatOptions(contract), !!existing, existing?.messageFormat,
            contract === 'eventhub' ? 'Json' : 'BinaryXML'),
        userClaim: endpointSelect(USER_CLAIMS, !!existing, existing?.userClaim, 'None'),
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

function choice<T extends string>(options: readonly SelectOption<T>[], value: string, what: string): T {
    const option = options.find(o => o.value === value);
    if (!option) throw new Error(`Choose ${what}.`);
    return option.value;
}

function required(value: string, what: string): string {
    const text = value.trim();
    if (!text) throw new Error(`Enter ${what}.`);
    return text;
}

// ── What the forms save ─────────────────────────────────────────────────────

/** Raw values read from the webhook form's inputs. */
export interface WebhookFormValues {
    name: string;
    url: string;
    authType: string;
    /** The WebhookKey value input. */
    webhookKey: string;
    /** The key and value inputs of each HttpHeader / HttpQueryString row. */
    pairs: KeyValuePair[];
}

/** The rows with a key and a value, trimmed. A blank row is skipped; half a row is an error. */
function completePairs(pairs: readonly KeyValuePair[]): KeyValuePair[] {
    const complete: KeyValuePair[] = [];
    for (const pair of pairs) {
        const key = pair.key.trim();
        const value = pair.value.trim();
        if (!key && !value) continue;
        if (!key || !value) throw new Error('Enter a key and a value for each pair.');
        complete.push({ key, value });
    }
    return complete;
}

/** The credentials typed in the form for the chosen auth type; undefined when none were typed. */
function typedSecret(values: WebhookFormValues): WebhookSecret | undefined {
    const authType = WEBHOOK_AUTH_TYPES.find(o => o.value === values.authType)?.value;
    if (!authType) return undefined;
    if (authType === 'WebhookKey') return values.webhookKey.trim() ? { authType, key: values.webhookKey } : undefined;
    const pairs = completePairs(values.pairs);
    return pairs.length > 0 ? { authType, pairs } : undefined;
}

/** The webhook to register. Throws, with what to correct, when the form is not complete. */
export function webhookRegistration(values: WebhookFormValues): EndpointRegistration {
    const name = required(values.name, 'a name');
    const url = required(values.url, 'a URL');
    const authType = choice(WEBHOOK_AUTH_TYPES, values.authType, 'an auth type');
    const secret = typedSecret(values) ?? (authType === 'WebhookKey' ? { authType, key: '' } : { authType, pairs: [] });
    return { kind: 'webhook', name, url, secret };
}

/** What the webhook edit form saves. No credentials typed: the stored ones are kept, with their auth type. */
export function webhookChanges(values: WebhookFormValues, storedAuthType: string): EndpointChanges {
    const secret = typedSecret(values);
    if (values.authType !== storedAuthType && !secret) throw new Error('Enter a secret for the new auth type.');
    const changes = { kind: 'webhook', name: required(values.name, 'a name'), url: required(values.url, 'a URL') } as const;
    return secret ? { ...changes, secret } : changes;
}

/** Raw values read from the Service Bus form's inputs. */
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

/** The queue, topic or event hub to register. Throws, with what to correct, when the form is not complete. */
export function serviceBusRegistration(contract: ServiceBusContract, values: ServiceBusFormValues): EndpointRegistration {
    const authType = choice(SERVICE_BUS_AUTH_TYPES, values.authType, 'an auth type');
    return {
        kind: contract,
        name: required(values.name, 'a name'),
        namespaceAddress: required(values.namespaceAddress, 'a namespace address'),
        path: required(values.path, `the ${SERVICE_BUS_CONTRACTS[contract].label.toLowerCase()} name`),
        // Only the values that belong to the chosen auth type are sent.
        secret: authType === 'SASKey'
            ? { authType, sasKeyName: values.sasKeyName.trim(), sasKey: values.sasKey.trim() }
            : { authType, sasToken: values.sasToken.trim() },
        messageFormat: choice(serviceBusMessageFormatOptions(contract), values.messageFormat, 'a message format'),
        userClaim: choice(USER_CLAIMS, values.userClaim, 'a user claim'),
    };
}

/** What a Service Bus edit form saves: the only values the service can change. A blank description clears it. */
export function serviceBusChanges(contract: ServiceBusContract, values: ServiceBusFormValues): EndpointChanges {
    return { kind: contract, name: required(values.name, 'a name'), description: values.description.trim() };
}

// ── Host side: what a form saves to daemon parameters ───────────────────────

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
 * Undefined when there is none, so it is left out and a stored secret is never cleared by accident.
 */
function webhookAuthValue(secret: WebhookSecret): string | undefined {
    if (secret.authType === 'WebhookKey') return secret.key.trim() ? secret.key : undefined;
    const settings = completePairs(secret.pairs)
        .map(p => `<setting name="${escapeXmlAttribute(p.key)}" value="${escapeXmlAttribute(p.value)}" />`)
        .join('');
    return settings ? `<settings>${settings}</settings>` : undefined;
}

export function serviceEndpointRegisterParams(endpoint: EndpointRegistration): WebhookRegisterParams | ServiceBusRegisterParams {
    if (endpoint.kind === 'webhook') {
        const params: WebhookRegisterParams = {
            contractType: 'Webhook', name: endpoint.name, url: endpoint.url, authType: endpoint.secret.authType,
        };
        const authValue = webhookAuthValue(endpoint.secret);
        if (authValue !== undefined) params.authValue = authValue;
        return params;
    }
    const params: ServiceBusRegisterParams = {
        contractType: SERVICE_BUS_CONTRACTS[endpoint.kind].contractType,
        name: endpoint.name,
        namespaceAddress: endpoint.namespaceAddress,
        path: endpoint.path,
        authType: endpoint.secret.authType,
        messageFormat: endpoint.messageFormat,
        userClaim: endpoint.userClaim,
    };
    if (endpoint.secret.authType === 'SASKey') {
        if (endpoint.secret.sasKeyName) params.sasKeyName = endpoint.secret.sasKeyName;
        if (endpoint.secret.sasKey) params.sasKey = endpoint.secret.sasKey;
    } else if (endpoint.secret.sasToken) {
        params.sasToken = endpoint.secret.sasToken;
    }
    return params;
}

export function serviceEndpointUpdateParams(changes: EndpointChanges): ServiceEndpointsUpdateParams {
    if (changes.kind !== 'webhook') return { name: changes.name, description: changes.description };
    const params: ServiceEndpointsUpdateParams = { name: changes.name, url: changes.url };
    if (changes.secret) {
        const authValue = webhookAuthValue(changes.secret);
        if (authValue === undefined) throw new Error('Enter a secret for the new auth type.');
        params.authType = changes.secret.authType;
        params.authValue = authValue;
    }
    return params;
}
