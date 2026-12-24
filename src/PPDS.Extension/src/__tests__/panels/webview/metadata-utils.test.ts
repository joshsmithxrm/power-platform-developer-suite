import { describe, it, expect } from 'vitest';

import { isAuxiliaryAttribute, lookupTargetText, maxLengthText, requiredLevelText, yesNo } from '../../../panels/webview/shared/metadata-utils.js';
import type { MetadataAttributeDto } from '../../../types.js';

/**
 * #1368/#1369 contract tests.
 *
 * - isAuxiliaryAttribute: AttributeOf is the deterministic marker for auxiliary
 *   attributes (lookup name/yomi companions), used to MARK rows (and power the
 *   user-initiated hide toggle) per "mark, don't mask". Missing field (older
 *   bundled CLI) must degrade to "real attribute" — pre-widening behavior.
 * - The fully-populated literal locks the widened DTO shape at compile time: if a
 *   full-fidelity field is dropped from types.ts, this file stops compiling.
 */

function makeAttr(overrides: Partial<MetadataAttributeDto> = {}): MetadataAttributeDto {
    return {
        logicalName: 'name',
        displayName: 'Account Name',
        schemaName: 'Name',
        attributeType: 'String',
        attributeTypeName: 'StringType',
        isPrimaryId: false,
        isPrimaryName: true,
        isCustomAttribute: false,
        requiredLevel: 'ApplicationRequired',
        maxLength: 160,
        minValue: null,
        maxValue: null,
        precision: null,
        targets: null,
        optionSetName: null,
        isGlobalOptionSet: false,
        options: null,
        format: 'Text',
        dateTimeBehavior: null,
        sourceType: 0,
        isSecured: false,
        description: 'Type the company or business name.',
        autoNumberFormat: null,
        ...overrides,
    };
}

describe('isAuxiliaryAttribute (#1368)', () => {
    it('flags attributes carrying attributeOf', () => {
        expect(isAuxiliaryAttribute(makeAttr({
            logicalName: 'primarycontactidname',
            displayName: null,
            attributeOf: 'primarycontactid',
        }))).toBe(true);
    });

    it('treats null attributeOf as a real attribute', () => {
        expect(isAuxiliaryAttribute(makeAttr({ attributeOf: null }))).toBe(false);
    });

    it('treats a missing attributeOf field (older bundled CLI) as a real attribute', () => {
        expect(isAuxiliaryAttribute(makeAttr())).toBe(false);
    });

    it('treats an empty-string attributeOf as a real attribute', () => {
        expect(isAuxiliaryAttribute(makeAttr({ attributeOf: '' }))).toBe(false);
    });
});

describe('MetadataAttributeDto full-fidelity shape (#1369)', () => {
    it('accepts every widened wire field', () => {
        // Required<> forces every optional field to be present — a compile-time
        // exhaustiveness lock on the widened contract.
        const full: Required<MetadataAttributeDto> = {
            ...makeAttr(),
            metadataId: '11111111-2222-3333-4444-555555555555',
            isManaged: true,
            attributeOf: 'primarycontactid',
            isLogical: true,
            isValidForCreate: true,
            isValidForUpdate: false,
            isValidForRead: true,
            isValidForForm: true,
            isValidForGrid: false,
            isValidForAdvancedFind: true,
            isSearchable: true,
            isFilterable: true,
            isSortable: true,
            isRetrievable: true,
            canBeSecuredForRead: true,
            canBeSecuredForCreate: false,
            canBeSecuredForUpdate: true,
            isAuditEnabled: true,
            isCustomizable: false,
            isRenameable: true,
            formulaDefinition: '<formula/>',
            introducedVersion: '5.0.0.0',
            deprecatedVersion: '9.0.0.0',
            externalName: 'ext_name',
            columnNumber: 42,
            createdOn: '2024-01-02T03:04:05Z',
            modifiedOn: '2025-06-07T08:09:10Z',
        };
        expect(full.attributeOf).toBe('primarycontactid');
        expect(full.isAuditEnabled).toBe(true);
    });
});

describe('maxLengthText', () => {
    it('shows the length', () => {
        expect(maxLengthText(makeAttr({ maxLength: 160 }))).toBe('160');
    });

    it('shows a dash for a column without a length, which the daemon sends without the field', () => {
        const fromDaemon = JSON.parse('{"logicalName":"createdon","attributeType":"DateTime"}') as MetadataAttributeDto;
        expect(maxLengthText(fromDaemon)).toBe('\u2014');
        expect(maxLengthText(makeAttr({ maxLength: null }))).toBe('\u2014');
    });
});

describe('the words of the Metadata Browser', () => {
    it('are No for false, and a dash only for a value that was not sent', () => {
        expect([true, false, null, undefined].map(yesNo)).toEqual(['Yes', 'No', '\u2014', '\u2014']);
    });

    it('name the required level as the maker portal does', () => {
        expect(['None', 'Recommended', 'ApplicationRequired', 'SystemRequired', 'Later', null].map(requiredLevelText))
            .toEqual(['Optional', 'Business recommended', 'Business required', 'System required', 'Later', '\u2014']);
    });

    it('name every table a lookup points to', () => {
        expect(lookupTargetText(makeAttr({ targets: ['account', 'contact'] }))).toBe('account, contact');
        expect([null, [], undefined].map(targets => lookupTargetText(makeAttr({ targets: targets as null })))).toEqual(['\u2014', '\u2014', '\u2014']);
    });
});
