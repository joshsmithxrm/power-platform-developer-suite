/** The Progress cell. Dataverse sends fractions; an import that has not finished never reads 100%. */
export function progressText(progress: number): string {
    return `${progress >= 100 ? 100 : Math.min(99, Math.round(progress))}%`;
}

/** The Operation Context cell. Dataverse stores the word "None" for an import without one. */
export function operationContextText(context: string | null | undefined): string {
    return context && context !== 'None' ? context : '\u2014';
}
