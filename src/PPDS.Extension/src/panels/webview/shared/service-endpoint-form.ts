/**
 * One source of truth for the Plugins panel's service endpoint forms: the entity type each form
 * posts, the message it builds, and how the host turns that message into the daemon's
 * `serviceEndpoints/register` and `serviceEndpoints/update` named parameters.
 *
 * The webview and the host both import this module, so the discriminator cannot drift apart again.
 */
import type { PluginsPanelWebviewToHost } from './message-types.js';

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

type EntityMessage = Extract<PluginsPanelWebviewToHost, { command: 'registerEntity' | 'updateEntity' }>;

function entityMessage(entityType: ServiceEndpointEntityType, fields: Record<string, unknown>, existingId?: string): EntityMessage {
    return existingId !== undefined
        ? { command: 'updateEntity', entityType, id: existingId, fields }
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

/** Builds the message the webhook form posts on submit. */
export function webhookFormMessage(values: WebhookFormValues, existingId?: string): EntityMessage {
    const fields: Record<string, unknown> = {
        name: values.name.trim(),
        url: values.url.trim(),
        authType: values.authType,
    };
    if (values.authType === 'WebhookKey') {
        fields['value'] = values.webhookKey;
    } else {
        fields['keyValuePairs'] = values.pairs
            .map(p => ({ key: p.key.trim(), value: p.value.trim() }))
            .filter(p => p.key);
    }
    return entityMessage(SERVICE_ENDPOINT_KINDS.webhook.entityType, fields, existingId);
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

/** Builds the message the Service Bus (queue, topic or event hub) form posts on submit. */
export function serviceBusFormMessage(
    contract: ServiceBusContract,
    values: ServiceBusFormValues,
    existingId?: string,
): EntityMessage {
    const fields: Record<string, unknown> = {
        name: values.name.trim(),
        namespaceAddress: values.namespaceAddress.trim(),
        path: values.path.trim(),
        authType: values.authType,
        messageFormat: values.messageFormat,
        userClaim: values.userClaim,
        description: values.description.trim(),
    };
    if (values.authType === 'SASKey') {
        fields['sasKeyName'] = values.sasKeyName.trim();
        fields['sasKey'] = values.sasKey.trim();
    } else {
        fields['sasToken'] = values.sasToken.trim();
    }
    return entityMessage(SERVICE_ENDPOINT_KINDS[contract].entityType, fields, existingId);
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
    if (fields['authType'] === 'WebhookKey') {
        const key = typeof fields['value'] === 'string' ? fields['value'] : '';
        return key === '' ? undefined : key;
    }
    const pairs = Array.isArray(fields['keyValuePairs'])
        ? (fields['keyValuePairs'] as { key: string; value: string }[])
        : [];
    if (pairs.length === 0) return undefined;
    const settings = pairs
        .map(p => `<setting name="${escapeXmlAttribute(String(p.key))}" value="${escapeXmlAttribute(String(p.value ?? ''))}" />`)
        .join('');
    return `<settings>${settings}</settings>`;
}

function setIfPresent(target: Record<string, unknown>, key: string, value: unknown): void {
    if (typeof value === 'string' && value !== '') target[key] = value;
}

/**
 * Adapts a service endpoint form's fields to the named parameters of the daemon's
 * `serviceEndpoints/register` (isUpdate false) or `serviceEndpoints/update` (isUpdate true).
 * Only parameters the daemon method declares are returned: the daemon rejects a request that
 * carries any other name.
 */
export function serviceEndpointRpcFields(
    entityType: ServiceEndpointEntityType,
    fields: Record<string, unknown>,
    isUpdate: boolean,
): Record<string, unknown> {
    const result: Record<string, unknown> = {};
    const isWebhook = entityType === SERVICE_ENDPOINT_KINDS.webhook.entityType;

    setIfPresent(result, 'name', fields['name']);

    if (isWebhook) {
        if (!isUpdate) result['contractType'] = SERVICE_ENDPOINT_KINDS.webhook.contractType;
        setIfPresent(result, 'url', fields['url']);
        setIfPresent(result, 'authType', fields['authType']);
        setIfPresent(result, 'authValue', webhookAuthValue(fields));
        return result;
    }

    if (isUpdate) {
        // serviceEndpoints/update accepts name, description, url, authType and authValue only;
        // a Service Bus endpoint's namespace, path, SAS values, format and claim are not updatable there.
        // The form is preloaded with the current description, so a blank one is sent: it clears it.
        if (typeof fields['description'] === 'string') result['description'] = fields['description'];
        return result;
    }

    result['contractType'] = CONTRACT_TYPE_BY_ENTITY_TYPE.get(entityType);
    for (const key of ['namespaceAddress', 'path', 'authType', 'messageFormat', 'userClaim']) {
        setIfPresent(result, key, fields[key]);
    }
    if (fields['authType'] === 'SASKey') {
        setIfPresent(result, 'sasKeyName', fields['sasKeyName']);
        setIfPresent(result, 'sasKey', fields['sasKey']);
    } else {
        setIfPresent(result, 'sasToken', fields['sasToken']);
    }
    return result;
}
