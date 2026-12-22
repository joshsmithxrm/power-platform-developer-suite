import { describe, expect, it } from 'vitest';

import type { ServiceBusContract } from '../../panels/webview/shared/plugin-messages.js';
import {
    serviceBusChanges, serviceBusFieldAccess, serviceBusMessageFormatOptions, serviceBusRegistration, serviceBusSelects, serviceEndpointForm,
    serviceEndpointRegisterParams, serviceEndpointUpdateParams, webhookAuthSelect, webhookChanges, webhookRegistration, webhookSecretFields,
    type ServiceBusFormValues, type WebhookFormValues,
} from '../../panels/webview/shared/service-endpoint-form.js';
import type { ServiceEndpointDetail } from '../../types.js';

// #1860: what each webhook and Service Bus form sends to serviceEndpoints/register and update.

const WEBHOOK: WebhookFormValues = { name: ' hook ', url: ' https://example.test/hook ', authType: 'WebhookKey', webhookKey: 'k3y', pairs: [] };
const PAIRS = [{ key: ' x-api-key ', value: ' a"b<c>&d ' }, { key: '', value: '' }, { key: 'x-two', value: '2' }];
const SETTINGS = '<settings><setting name="x-api-key" value="a&quot;b&lt;c&gt;&amp;d" /><setting name="x-two" value="2" /></settings>';

const registerWebhook = (values: Partial<WebhookFormValues>) => serviceEndpointRegisterParams(webhookRegistration({ ...WEBHOOK, ...values }));
const updateWebhook = (values: Partial<WebhookFormValues>, stored: string) => serviceEndpointUpdateParams(webhookChanges({ ...WEBHOOK, ...values }, stored));

describe('webhook forms', () => {
    it('registers a key, or its pairs as an escaped settings document', () => {
        const common = { name: 'hook', contractType: 'Webhook', url: 'https://example.test/hook' };
        expect(registerWebhook({})).toEqual({ ...common, authType: 'WebhookKey', authValue: 'k3y' });
        for (const authType of ['HttpHeader', 'HttpQueryString']) {
            expect(registerWebhook({ authType, pairs: PAIRS })).toEqual({ ...common, authType, authValue: SETTINGS });
        }
    });

    it('changes the stored secret only when a new one was typed', () => {
        const kept = { name: 'hook', url: 'https://example.test/hook' };
        expect(updateWebhook({ webhookKey: ' ' }, 'WebhookKey')).toEqual(kept);
        expect(updateWebhook({ authType: 'HttpHeader' }, 'HttpHeader')).toEqual(kept);
        expect(updateWebhook({}, 'WebhookKey')).toEqual({ ...kept, authType: 'WebhookKey', authValue: 'k3y' });
        expect(updateWebhook({ authType: 'HttpHeader', pairs: PAIRS }, 'WebhookKey')).toEqual({ ...kept, authType: 'HttpHeader', authValue: SETTINGS });
    });

    it.each(['WebhookKey', 'HttpHeader', 'HttpQueryString'])('requires a secret when changing to %s', authType => {
        expect(() => webhookChanges({ ...WEBHOOK, webhookKey: ' ', authType }, 'NotSpecified')).toThrow('Enter a secret for the new auth type.');
    });

    it.each(['HttpHeader', 'HttpQueryString'])('refuses half a %s pair, even next to a complete one', authType => {
        for (const half of [{ key: ' ', value: 'v' }, { key: 'k', value: ' ' }]) {
            const values = { ...WEBHOOK, authType, pairs: [{ key: 'one', value: '1' }, half] };
            expect(() => webhookRegistration(values)).toThrow('Enter a key and a value for each pair.');
            expect(() => webhookChanges(values, authType)).toThrow('Enter a key and a value for each pair.');
        }
    });

    it('keeps an auth type it has no option for on a rename', () => {
        const [options, selected] = webhookAuthSelect({ authType: 'NotSpecified' });
        expect(options).toContainEqual({ value: 'NotSpecified', label: 'NotSpecified' });
        expect(updateWebhook({ authType: selected, webhookKey: '' }, 'NotSpecified')).toEqual({ name: 'hook', url: 'https://example.test/hook' });
    });

    it('says that a stored secret can be kept only for the auth type it belongs to', () => {
        expect(webhookSecretFields('WebhookKey', 'WebhookKey').keyPlaceholder).toMatch(/keep the stored key/);
        expect(webhookSecretFields('WebhookKey', 'HttpHeader').keyPlaceholder).toBe('');
        expect(webhookSecretFields('HttpHeader', 'HttpHeader').pairHint).toMatch(/not shown.*empty.*replace them all/i);
        expect(webhookSecretFields('HttpHeader', 'WebhookKey').pairHint).toBe('');
    });
});

describe('Service Bus forms', () => {
    const values = (contract: ServiceBusContract, changes: Partial<ServiceBusFormValues> = {}): ServiceBusFormValues => ({
        name: ' n ', namespaceAddress: ' sb://x.servicebus.windows.net/ ', path: ' p ', authType: 'SASKey', sasKeyName: ' Root ', sasKey: ' key ',
        sasToken: ' token ', messageFormat: serviceBusMessageFormatOptions(contract)[0].value, userClaim: 'UserId', description: ' about it ', ...changes,
    });

    it.each([
        ['queue', 'Queue', 'BinaryXML'], ['topic', 'Topic', 'BinaryXML'], ['eventhub', 'EventHub', 'TextXML'],
    ] as const)('registers and updates a %s', (contract, contractType, messageFormat) => {
        const common = { name: 'n', contractType, namespaceAddress: 'sb://x.servicebus.windows.net/', path: 'p', messageFormat, userClaim: 'UserId' };
        // Only the credentials of the chosen type are sent, and never the description, which register does not take.
        expect(serviceEndpointRegisterParams(serviceBusRegistration(contract, values(contract))))
            .toEqual({ ...common, authType: 'SASKey', sasKeyName: 'Root', sasKey: 'key' });
        expect(serviceEndpointRegisterParams(serviceBusRegistration(contract, values(contract, { authType: 'SASToken' }))))
            .toEqual({ ...common, authType: 'SASToken', sasToken: 'token' });
        // Update can change nothing else.
        expect(serviceEndpointUpdateParams(serviceBusChanges(contract, values(contract)))).toEqual({ name: 'n', description: 'about it' });
        expect(serviceEndpointUpdateParams(serviceBusChanges(contract, values(contract, { description: '' })))).toEqual({ name: 'n', description: '' });
    });

    it('shows, hides and locks the fields each request can save', () => {
        const fields = Object.keys(values('queue')) as (keyof ServiceBusFormValues)[];
        expect(fields.filter(f => serviceBusFieldAccess(f, false) !== 'editable')).toEqual(['description']);
        expect(fields.filter(f => serviceBusFieldAccess(f, true) === 'editable')).toEqual(['name', 'description']);
    });

    it('offers no .NET Binary format for an event hub', () => {
        expect(serviceBusMessageFormatOptions('queue').map(o => o.value)).toEqual(['BinaryXML', 'TextXML', 'Json']);
        expect(serviceBusMessageFormatOptions('eventhub').map(o => o.value)).toEqual(['TextXML', 'Json']);
    });

    it.each([
        ['userClaim', 'UserInfo'], ['authType', 'ACS'], ['messageFormat', 'BinaryXML'], ['messageFormat', undefined],
    ] as const)('shows %s as it is stored (%s), also when it has no option for it', (field, stored) => {
        const [options, selected] = serviceBusSelects('eventhub', { [field]: stored })[field];
        expect(selected).toBe(stored ?? '');
        expect(options.find(option => option.value === selected)?.label).toBe(stored ?? 'Not set');
    });
});

it('opens a form only for the kinds of endpoint the panel has one for', () => {
    const form = (contractType: string) =>
        serviceEndpointForm({ id: 'x', name: 'n', contractType, isWebhook: contractType === 'Webhook', authType: 'SASKey', isManaged: false } as ServiceEndpointDetail);
    expect(['Webhook', 'Queue', 'Topic', 'EventHub'].map(c => form(c)?.kind)).toEqual(['webhook', 'queue', 'topic', 'eventhub']);
    expect(['OneWay', 'TwoWay', 'Rest'].map(form)).toEqual([undefined, undefined, undefined]);
});
