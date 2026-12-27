import { describe, expect, it } from 'vitest';

import {
    imageChanges, imageFormValues, imageRegistration, stepChanges, stepFormAccess, stepFormValues, stepRegistration,
} from '../../panels/webview/shared/plugin-form-fields.js';
import type { PluginImageDetail, PluginStepDetail } from '../../types.js';

const STEP: PluginStepDetail = {
    id: 's', name: 'Contoso: Update of account', message: 'Update', primaryEntity: 'account', stage: 'PostOperation', mode: 'Asynchronous',
    executionOrder: 2, filteringAttributes: 'name', configuration: ' <x/> ', description: 'why', isEnabled: true, deployment: 'ServerOnly',
    asyncAutoDelete: true, canBeBypassed: false, canUseReadOnlyConnection: false, hasSecureConfiguration: true, isManaged: false, isCustomizable: true,
};
const edit = (changes: Partial<ReturnType<typeof stepFormValues>>, step = STEP) => stepChanges({ ...stepFormValues(step), ...changes }, step);

describe('registering a step', () => {
    const blank = stepFormValues();

    it('sends the required values with Dataverse\'s defaults, and nothing that was left blank', () => {
        expect(stepRegistration({ ...blank, message: ' Create ', primaryEntity: ' account ' })).toEqual({
            message: 'Create', entity: 'account', stage: 'PreValidation', mode: 'Synchronous', executionOrder: 1, deployment: 'ServerOnly',
        });
        expect(stepRegistration({ ...blank, message: 'Publish' }).entity).toBe('none');
    });

    it('sends every value that was entered', () => {
        expect(stepRegistration({
            message: 'Update', primaryEntity: 'account', secondaryEntity: 'contact', name: ' N ', description: 'd', stage: 'PostOperation',
            mode: 'Asynchronous', executionOrder: '4', filteringAttributes: ' name ', deployment: 'Both', unsecureConfiguration: ' u ',
            secureConfiguration: ' s ', asyncAutoDelete: true, canBeBypassed: true, canUseReadOnlyConnection: true,
        })).toEqual({
            message: 'Update', entity: 'account', secondaryEntity: 'contact', name: 'N', description: 'd', stage: 'PostOperation',
            mode: 'Asynchronous', executionOrder: 4, filteringAttributes: 'name', deployment: 'Both', unsecureConfiguration: ' u ',
            secureConfiguration: ' s ', asyncAutoDelete: true, canBeBypassed: true, canUseReadOnlyConnection: true,
        });
    });

    // Dataverse stores false for a value that is left out, so the form must not show anything else.
    it.each(['asyncAutoDelete', 'canBeBypassed', 'canUseReadOnlyConnection'] as const)('%s starts off, and is sent when it is turned on', field => {
        const values = { ...blank, message: 'Create', stage: 'PostOperation', mode: 'Asynchronous' };
        expect(blank[field]).toBe(false);
        expect(stepRegistration(values)).not.toHaveProperty(field);
        expect(stepRegistration({ ...values, [field]: true })[field]).toBe(true);
    });

    it.each([
        [{ message: ' ' }, 'Enter a message.'],
        [{ mode: 'Asynchronous' }, 'An asynchronous step runs in the PostOperation stage.'],
        [{ executionOrder: '' }, /execution order of 1 or more/],
        [{ executionOrder: '1.5' }, /execution order of 1 or more/],
        [{ executionOrder: '0' }, /execution order of 1 or more/],
        [{ stage: 'MainOperation' }, 'Choose a stage.'],
    ])('says what to correct for %j', (values, message) => {
        expect(() => stepRegistration({ ...blank, message: 'Create', ...values })).toThrow(message);
    });

    it('leaves out filtering columns and job deletion where they do not apply', () => {
        const step = stepRegistration({ ...blank, message: 'Delete', filteringAttributes: 'name', asyncAutoDelete: true });
        expect(step).not.toHaveProperty('filteringAttributes');
        expect(step).not.toHaveProperty('asyncAutoDelete');
    });

    it.each(['Create', 'CreateMultiple', 'Update', 'UpdateMultiple', 'OnExternalUpdated', ' create '])('sends filtering columns for %j', message => {
        expect(stepRegistration({ ...blank, message, filteringAttributes: 'name' })).toMatchObject({ filteringAttributes: 'name' });
    });

    it.each(['Queue', 'Topic', 'EventHub'])('a step on a %s runs only asynchronously, after the operation', contract => {
        const values = stepFormValues(undefined, contract);
        expect(stepFormAccess(values, undefined, contract)).toMatchObject({ stages: ['PostOperation'], modes: ['Asynchronous'] });
        expect(stepRegistration({ ...values, message: 'Create' }, contract)).toMatchObject({ stage: 'PostOperation', mode: 'Asynchronous' });
        expect(() => stepRegistration({ ...values, message: 'Create', mode: 'Synchronous' }, contract)).toThrow(/on this endpoint/);
    });

    it('a step on a webhook can run in any stage', () => {
        expect(stepRegistration({ ...stepFormValues(undefined, 'Webhook'), message: 'Create' }, 'Webhook')).toMatchObject({ stage: 'PreValidation' });
    });
});

describe('editing a step', () => {
    it('refuses to save when nothing was changed', () => {
        expect(() => edit({})).toThrow('Nothing has been changed.');
    });

    it.each([
        [{ name: 'New' }, { name: 'New' }],
        [{ executionOrder: '9' }, { executionOrder: 9 }],
        [{ deployment: 'Both' }, { deployment: 'Both' }],
        [{ unsecureConfiguration: '<x/>' }, { unsecureConfiguration: '<x/>' }],
        [{ canBeBypassed: true }, { canBeBypassed: true }],
        [{ asyncAutoDelete: false }, { asyncAutoDelete: false }],
        [{ description: '', filteringAttributes: ' ', unsecureConfiguration: '' }, { resetFields: ['description', 'filteringAttributes', 'unsecureConfiguration'] }],
        // Dataverse deletes jobs only for an asynchronous step.
        [{ mode: 'Synchronous' }, { mode: 'Synchronous', asyncAutoDelete: false }],
    ])('sends only what was changed: %j', (values, changes) => {
        expect(edit(values)).toEqual(changes);
    });

    it('never sends the message, tables or secure configuration, which an update cannot change', () => {
        expect(edit({ message: 'Create', primaryEntity: 'contact', secureConfiguration: 'x', name: 'New', filteringAttributes: 'name' }))
            .toEqual({ name: 'New' });
    });

    it('keeps a stored value it has no option for, and does not block another change', () => {
        const odd = { ...STEP, stage: 'MainOperation', mode: 'Asynchronous' };
        expect(edit({ name: 'New' }, odd)).toEqual({ name: 'New' });
    });

    it.each([
        [{ name: '' }, 'Enter a step name.'],
        [{ stage: 'PreOperation' }, 'An asynchronous step runs in the PostOperation stage.'],
    ])('says what to correct for %j', (values, message) => {
        expect(() => edit(values)).toThrow(message);
    });

    it('locks a value the environment did not return, and never sends it', () => {
        const unknown = { ...STEP, canBeBypassed: undefined };
        expect(stepFormAccess(stepFormValues(unknown), unknown)).toMatchObject({ canBeBypassed: false, canUseReadOnlyConnection: true, identity: false });
        expect(edit({ canBeBypassed: true, name: 'New' }, unknown)).toEqual({ name: 'New' });
    });
});

describe('images', () => {
    const IMAGE: PluginImageDetail = {
        id: 'i', name: 'both', entityAlias: 'img', imageType: 'Both', attributes: 'name,telephone1', messagePropertyName: 'Target',
        description: 'why', isManaged: false, isCustomizable: true,
    };
    const editImage = (changes: Partial<ReturnType<typeof imageFormValues>>) => imageChanges({ ...imageFormValues(IMAGE), ...changes }, IMAGE);

    it('registers an image, using its name as the alias unless one was entered', () => {
        expect(imageRegistration({ ...imageFormValues(), pre: true, name: ' pre ' })).toEqual({ name: 'pre', imageType: 'PreImage', entityAlias: 'pre' });
        expect(imageRegistration({ pre: true, post: true, name: 'n', entityAlias: ' a ', attributes: ' name ', description: 'd', messagePropertyName: ' Id ' }))
            .toEqual({ name: 'n', imageType: 'Both', entityAlias: 'a', attributes: 'name', description: 'd', messagePropertyName: 'Id' });
        expect(() => imageRegistration({ ...imageFormValues(), name: 'n' })).toThrow('Choose Pre, Post or both.');
        expect(() => imageRegistration({ ...imageFormValues(), post: true })).toThrow('Enter a name.');
    });

    it.each([['PreImage', true, false], ['PostImage', false, true], ['Both', true, true]])('opens a %s with its own boxes ticked', (imageType, pre, post) => {
        expect(imageFormValues({ ...IMAGE, imageType })).toMatchObject({ pre, post });
    });

    it.each([
        [{ post: false }, { imageType: 'PreImage' }],
        [{ attributes: 'name' }, { attributes: 'name' }],
        [{ attributes: '', description: '' }, { resetFields: ['attributes', 'description'] }],
        [{ entityAlias: 'other', messagePropertyName: 'Id' }, { entityAlias: 'other', messagePropertyName: 'Id' }],
    ])('sends only what was changed: %j', (values, changes) => {
        expect(editImage(values)).toEqual(changes);
    });

    it.each([
        [{}, 'Nothing has been changed.'], [{ pre: false, post: false }, 'Choose Pre, Post or both.'], [{ entityAlias: '' }, 'Enter an entity alias.'],
    ])('says what to correct for %j', (values, message) => {
        expect(() => editImage(values)).toThrow(message);
    });
});
