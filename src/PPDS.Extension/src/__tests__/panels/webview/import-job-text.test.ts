import { expect, it } from 'vitest';

import { operationContextText, progressText } from '../../../panels/webview/shared/import-job-text.js';

it.each([[0, '0%'], [61.53846153846154, '62%'], [99.7, '99%'], [100, '100%']])('shows progress %s as %s', (progress, text) => {
    expect(progressText(progress)).toBe(text);
});

it('shows no "None" as the operation context', () => {
    expect(['None', null, undefined, '', 'Import'].map(operationContextText)).toEqual(['\u2014', '\u2014', '\u2014', '\u2014', 'Import']);
});
