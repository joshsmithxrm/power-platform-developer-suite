/**
 * Splits the exception text of a trace into what to read first and the rest. Dataverse stores free text, and its form
 * has changed before, so whatever is not recognised stays visible as a line of its own. Nothing is left out.
 */

export interface StackLine {
    text: string;
    /** 'own': a frame of someone's plugin. 'platform': one of Microsoft's. 'text': any other line. */
    kind: 'own' | 'platform' | 'text';
}

export interface ExceptionParts {
    /** The type without its namespace and type arguments, or undefined when the text does not start with one. */
    type?: string;
    fullType?: string;
    message: string;
    stack: StackLine[];
}

const FRAME = /^\s*at\s+\S/;
const PLATFORM = /^\s*at\s+(?:Microsoft|System)\./;
/** "System.ServiceModel.FaultException`1[Some.Detail]: Text" or "Contoso.StoreException: Text" */
const TYPE = /^\s*((?:[\w`+]+\.)*([\w+]*(?:Exception|Fault|Error)))(`\d+)?(\[[^:]*\])?\s*:\s*/;

export function parseException(text: string): ExceptionParts {
    const lines = text.replace(/\r\n?/g, '\n').split('\n');
    const firstFrame = lines.findIndex(line => FRAME.test(line));
    const head = (firstFrame < 0 ? lines : lines.slice(0, firstFrame)).join('\n').trim();
    const stack = (firstFrame < 0 ? [] : lines.slice(firstFrame)).filter(line => line.trim())
        .map((line): StackLine => ({
            text: line.trim(),
            kind: !FRAME.test(line) ? 'text' : PLATFORM.test(line) ? 'platform' : 'own',
        }));
    const type = TYPE.exec(head);
    if (!type) return { message: head, stack };
    return { type: type[2], fullType: type[1] + (type[3] ?? '') + (type[4] ?? ''), message: head.slice(type[0].length).trim(), stack };
}

/** A line of the stack, or a run of platform frames that is shown folded. */
export type StackPart = { line: StackLine } | { folded: StackLine[] };

/** Leaves the first frame of each run of platform frames visible and folds the others, in their order. */
export function foldPlatformFrames(stack: readonly StackLine[]): StackPart[] {
    const parts: StackPart[] = [];
    for (let i = 0; i < stack.length; i++) {
        parts.push({ line: stack[i] });
        if (stack[i].kind !== 'platform') continue;
        const run: StackLine[] = [];
        while (stack[i + 1]?.kind === 'platform') run.push(stack[++i]);
        // Folding a single line would hide it behind a line.
        if (run.length === 1) parts.push({ line: run[0] });
        else if (run.length > 1) parts.push({ folded: run });
    }
    return parts;
}
