import * as fs from 'fs';
import * as path from 'path';

import * as ts from 'typescript';
import { describe, expect, it } from 'vitest';

/**
 * Compares the parameters the extension sends with those the daemon accepts (#2284). The daemon refuses a request
 * that names a parameter it does not have, and the other tests use a mock connection that accepts anything.
 *
 * daemonContract.json lists what the daemon accepts. DaemonContractFileTests.cs keeps it true.
 * This test reads names from the source. It does not compare types or the fields of nested objects.
 */

interface DaemonMethod { oneObject: boolean; required: string[]; optional: string[] }
type Contract = Record<string, DaemonMethod>;

/** What one request sends: names that are always there, and names that depend on a condition. */
interface Sent { always: string[]; sometimes: string[] }

interface Request extends Sent {
    clientMethod: string;
    rpc: string;
    byPosition: boolean;
    /** The client method's argument whose fields are added as they are, if there is one. */
    freeFormArgument?: number;
    /** The declared type of that argument. */
    freeFormType?: ts.TypeNode;
}

interface Result { requests: Request[]; problems: string[]; unread: string[] }

const src = path.resolve(__dirname, '..');

function parse(name: string, text: string): ts.SourceFile {
    return ts.createSourceFile(name, text, ts.ScriptTarget.ES2022, true);
}

function find<T extends ts.Node>(root: ts.Node, test: (node: ts.Node) => node is T): T[] {
    const found: T[] = [];
    const visit = (node: ts.Node): void => {
        if (test(node)) found.push(node);
        ts.forEachChild(node, visit);
    };
    visit(root);
    return found;
}

function enclosingFunction(node: ts.Node): ts.Node {
    let current = node.parent;
    while (!ts.isFunctionLike(current) && !ts.isSourceFile(current)) current = current.parent;
    return current;
}

/** The names in an object literal, and the names of the variables spread into it. */
function readLiteral(literal: ts.ObjectLiteralExpression): Sent & { spreads: string[] } {
    const always: string[] = [];
    const sometimes: string[] = [];
    const spreads: string[] = [];
    for (const property of literal.properties) {
        if (ts.isSpreadAssignment(property)) {
            if (ts.isIdentifier(property.expression)) {
                spreads.push(property.expression.text);
                continue;
            }
            const returned = readReturned(property);
            always.push(...returned.always);
            sometimes.push(...returned.sometimes);
        } else if (property.name && ts.isIdentifier(property.name)) {
            always.push(property.name.text);
        } else {
            throw new Error(`Cannot read ${property.getText()}`);
        }
    }
    return { always, sometimes, spreads };
}

/** The fields of `...f(x)`, where `f` is a function in the same file that returns one of two object literals. */
function readReturned(spread: ts.SpreadAssignment): Sent {
    const unreadable = new Error(`Cannot read ${spread.getText()}`);
    const { expression } = spread;
    if (!ts.isCallExpression(expression)) throw unreadable;
    const called = find(spread.getSourceFile(), ts.isFunctionDeclaration).find(f => f.name?.text === expression.expression.getText());
    const returns = called ? find(called, ts.isReturnStatement) : [];
    const value = returns.length === 1 ? returns[0].expression : undefined;
    if (!value || !ts.isConditionalExpression(value)) throw unreadable;
    const branches = [value.whenTrue, value.whenFalse].map(branch => {
        if (!ts.isObjectLiteralExpression(branch)) throw unreadable;
        const fields = readLiteral(branch);
        if (fields.sometimes.length > 0 || fields.spreads.length > 0) throw unreadable;
        return fields.always;
    });
    const always = branches[0].filter(name => branches[1].includes(name));
    return { always, sometimes: branches.flat().filter(name => !always.includes(name)) };
}

/** A local variable that starts as an object literal, with the fields assigned to it afterwards. */
function readVariable(name: string, scope: ts.Node): (Sent & { spreads: string[] }) | undefined {
    const declaration = find(scope, ts.isVariableDeclaration).find(d => ts.isIdentifier(d.name) && d.name.text === name);
    if (!declaration?.initializer || !ts.isObjectLiteralExpression(declaration.initializer)) return undefined;
    const { always, sometimes, spreads } = readLiteral(declaration.initializer);
    for (const assignment of find(scope, ts.isBinaryExpression)) {
        const { left, operatorToken } = assignment;
        if (operatorToken.kind !== ts.SyntaxKind.EqualsToken) continue;
        if (ts.isPropertyAccessExpression(left) && left.expression.getText() === name) sometimes.push(left.name.text);
        if (ts.isElementAccessExpression(left) && left.expression.getText() === name) {
            throw new Error(`Cannot read ${assignment.getText()}`);
        }
    }
    return { always, sometimes, spreads };
}

/** The same for a variable of the function a node is in, or of one around it: a write is sent from a callback. */
function readOuterVariable(name: string, node: ts.Node): (Sent & { spreads: string[] }) | undefined {
    for (let scope = enclosingFunction(node); ts.isFunctionLike(scope); scope = enclosingFunction(scope)) {
        const variable = readVariable(name, scope);
        if (variable) return variable;
    }
    return undefined;
}

function readRequests(client: ts.SourceFile): Request[] {
    const byPosition = new Map<string, string>();
    for (const declaration of find(client, ts.isVariableDeclaration)) {
        const init = declaration.initializer;
        if (!init || !ts.isNewExpression(init) || init.expression.getText() !== 'RequestType') continue;
        const [rpc, structure] = init.arguments ?? [];
        if (!ts.isStringLiteral(rpc) || structure?.getText() !== 'ParameterStructures.byPosition') {
            throw new Error(`Cannot read ${declaration.getText()}`);
        }
        byPosition.set(declaration.name.getText(), rpc.text);
    }

    const requests: Request[] = [];
    for (const call of find(client, ts.isCallExpression)) {
        if (!ts.isPropertyAccessExpression(call.expression)) continue;
        if (!['sendRequest', 'sendRequestQuiet'].includes(call.expression.name.text)) continue;
        let scope = enclosingFunction(call);
        while (!ts.isMethodDeclaration(scope)) scope = enclosingFunction(scope);
        const clientMethod = scope.name.getText();
        if (clientMethod === 'sendRequestQuiet') continue; // It passes on the request of its caller.

        const [method, argument] = call.arguments;
        const rpc = ts.isStringLiteral(method) ? method.text : byPosition.get(method.getText());
        if (rpc === undefined) throw new Error(`Cannot read the method of ${call.getText()}`);
        requests.push({
            clientMethod, rpc, byPosition: !ts.isStringLiteral(method), ...readArgument(argument, scope, call),
        });
    }
    return requests;
}

function readArgument(
    argument: ts.Expression | undefined, scope: ts.MethodDeclaration, call: ts.CallExpression,
): Sent & Pick<Request, 'freeFormArgument' | 'freeFormType'> {
    if (!argument) return { always: [], sometimes: [] };
    const indexOf = (name: string): number => scope.parameters.findIndex(p => p.name.getText() === name);
    const withSpreads = (sent: Sent, spreads: string[]): Sent & Pick<Request, 'freeFormArgument' | 'freeFormType'> => {
        if (spreads.length === 0) return sent;
        const index = indexOf(spreads[0]);
        if (spreads.length > 1 || index < 0) throw new Error(`Cannot read ${call.getText()}`);
        return { ...sent, freeFormArgument: index, freeFormType: scope.parameters[index].type };
    };

    if (ts.isObjectLiteralExpression(argument)) {
        const { always, sometimes, spreads } = readLiteral(argument);
        return withSpreads({ always, sometimes }, spreads);
    }
    const variable = readVariable(argument.getText(), scope);
    if (variable) return withSpreads({ always: variable.always, sometimes: variable.sometimes }, variable.spreads);

    // A parameter of the client method that is sent as it is: its declared type names the fields.
    const type = scope.parameters[indexOf(argument.getText())]?.type;
    if (!type || !ts.isTypeLiteralNode(type)) throw new Error(`Cannot read ${call.getText()}`);
    return readMembers(type);
}

function readMembers(type: ts.TypeLiteralNode | ts.InterfaceDeclaration): Sent {
    const members = type.members.filter(ts.isPropertySignature);
    return {
        always: members.filter(m => !m.questionToken).map(m => m.name.getText()),
        sometimes: members.filter(m => m.questionToken).map(m => m.name.getText()),
    };
}

/** The fields of an interface, or of each interface in a union; undefined for any other type. */
function readInterfaces(type: ts.TypeNode | undefined, files: ts.SourceFile[]): Sent[] | undefined {
    if (!type) return undefined;
    const fields = (ts.isUnionTypeNode(type) ? [...type.types] : [type]).map(part => {
        const declarations = files.flatMap(file => find(file, ts.isInterfaceDeclaration)).filter(d => d.name.text === part.getText());
        // An interface that extends another, or is declared twice, has fields that are not read here.
        return declarations.length === 1 && !declarations[0].heritageClauses ? readMembers(declarations[0]) : undefined;
    });
    return fields.every(sent => sent !== undefined) ? fields : undefined;
}

/** The fields each caller passes to a free-form argument; undefined where the source does not name them. */
function readCallers(callers: ts.SourceFile[], request: Request): (Sent | undefined)[] {
    return callers
        .flatMap(file => find(file, ts.isCallExpression))
        .filter(call => ts.isPropertyAccessExpression(call.expression) && call.expression.name.text === request.clientMethod)
        .map(call => {
            const argument = call.arguments[request.freeFormArgument!];
            const sent = ts.isObjectLiteralExpression(argument)
                ? readLiteral(argument)
                : readOuterVariable(argument.getText(), call);
            return sent && sent.spreads.length === 0 ? sent : undefined;
        });
}

function compare(clientText: string, callerTexts: string[], contract: Contract): Result {
    const requests = readRequests(parse('daemonClient.ts', clientText));
    const callers = callerTexts.map((text, i) => parse(`caller${i}.ts`, text));
    const problems = new Set<string>();
    const unread = new Set<string>();
    for (const request of requests) {
        const daemon = contract[request.rpc];
        if (!daemon) {
            problems.add(`${request.rpc}: the daemon has no such method`);
            continue;
        }
        if (daemon.oneObject !== request.byPosition) {
            problems.add(`${request.rpc}: one side uses a single request object and the other uses named parameters`);
        }
        const accepted = [...daemon.required, ...daemon.optional];
        const check = (sent: Sent, complete: boolean): void => {
            for (const name of [...sent.always, ...sent.sometimes]) {
                if (!accepted.includes(name)) problems.add(`${request.rpc}: the daemon does not accept ${name}`);
            }
            for (const name of complete ? daemon.required : []) {
                if (!sent.always.includes(name)) problems.add(`${request.rpc}: ${name} is required and not always sent`);
            }
        };
        if (request.freeFormArgument === undefined) {
            check(request, true);
            continue;
        }
        const declared = readInterfaces(request.freeFormType, callers);
        for (const sent of declared ?? []) {
            check({ always: [...request.always, ...sent.always], sometimes: [...request.sometimes, ...sent.sometimes] }, true);
        }
        if (declared) continue;
        check(request, false);
        for (const caller of readCallers(callers, request)) {
            if (caller) check({ always: [...request.always, ...caller.always], sometimes: caller.sometimes }, true);
            else unread.add(request.rpc);
        }
    }
    return { requests, problems: [...problems].sort(), unread: [...unread].sort() };
}

function sourceFiles(folder: string): string[] {
    return fs.readdirSync(folder, { withFileTypes: true }).flatMap(entry => {
        if (entry.name === '__tests__' || entry.name === 'webview') return [];
        const full = path.join(folder, entry.name);
        if (entry.isDirectory()) return sourceFiles(full);
        return entry.name.endsWith('.ts') && entry.name !== 'daemonClient.ts' ? [full] : [];
    });
}

const contract = JSON.parse(fs.readFileSync(path.join(__dirname, 'daemonContract.json'), 'utf8')) as Contract;
const clientText = fs.readFileSync(path.join(src, 'daemonClient.ts'), 'utf8');
const callerTexts = sourceFiles(src).map(file => fs.readFileSync(file, 'utf8'));

describe('requests to the daemon', () => {
    const result = compare(clientText, callerTexts, contract);

    it('reads every request in daemonClient.ts', () => {
        const calls = clientText.match(/\.sendRequest(Quiet)?(<|\()/g) ?? [];
        expect(result.requests.length).toBeGreaterThan(70);
        // One more call is inside sendRequestQuiet, which passes on the request of its caller.
        expect(result.requests).toHaveLength(calls.length - 1);
    });

    it('sends only parameters the daemon accepts, and every required one', () => {
        // Known problems. Remove a line when its request is fixed.
        expect(result.problems).toEqual([
            'importJobs/list: the daemon does not accept top', // No caller passes it.
        ]);
    });

    it('can confirm the environment of every write that the daemon checks', () => {
        const checked = result.requests.filter(request => contract[request.rpc]?.optional.includes('confirmEnvironment'));
        expect(checked.length).toBeGreaterThan(20);
        expect(checked.filter(request => !request.sometimes.includes('confirmEnvironment'))).toEqual([]);
    });

    it('leaves no request unchecked', () => {
        expect(result.unread).toEqual([]);
    });
});

describe('the comparison', () => {
    const daemon: Contract = { 'things/list': { oneObject: false, required: ['id'], optional: ['filter'] } };
    const client = (body: string, parameters = 'id: string, extra?: boolean'): string =>
        `class DaemonClient { async things(${parameters}) { ${body} } }`;
    const problems = (body: string, parameters?: string, callers: string[] = []): string[] =>
        compare(client(body, parameters), callers, daemon).problems;
    const send = `this.connection!.sendRequest<X>('things/list', params);`;

    it('accepts a request the daemon accepts', () => {
        expect(problems(`const params = { id }; if (f) params.filter = f; ${send}`)).toEqual([]);
    });

    it('finds a parameter added under a condition, as in #2284', () => {
        expect(problems(`const params = { id }; if (extra !== undefined) { params.extra = extra; } ${send}`))
            .toEqual(['things/list: the daemon does not accept extra']);
    });

    it('finds one in a declared parameter type', () => {
        expect(problems(send, 'params: { id: string; extra?: boolean }'))
            .toEqual(['things/list: the daemon does not accept extra']);
    });

    it('finds one passed by a caller', () => {
        expect(problems(`const params = { ...fields }; ${send}`, 'fields: Record<string, unknown>',
            ['function f() { const p = { id: 1, extra: 2 }; daemon.things(p); }']))
            .toEqual(['things/list: the daemon does not accept extra']);
    });

    it('reads the interface, or each one of a union, that a spread argument is declared with', () => {
        const read = (type: string, ...declarations: string[]): Result =>
            compare(client(`const params = { ...fields }; ${send}`, `fields: ${type}`), [...declarations, 'daemon.things(form());'], daemon);
        const good = 'export interface Good { id: string; filter?: string }';
        expect(read('Good', good)).toMatchObject({ problems: [], unread: [] });
        expect(read('Good | Bad', good, 'export interface Bad { extra?: string }')).toMatchObject({
            problems: ['things/list: id is required and not always sent', 'things/list: the daemon does not accept extra'], unread: [],
        });
        expect(read('Longer', good, 'export interface Longer extends Good { extra?: string }').unread).toEqual(['things/list']);
    });

    it('reads the fields a function in the client returns', () => {
        const read = (branch: string): string[] => compare(
            `function pick(t: T) { return 'id' in t ? { id: t.id } : { ${branch} }; }
            ${client(`const params = { ...pick(t) }; ${send}`)}`, [], daemon).problems;
        expect(read('id: t.other')).toEqual([]);
        expect(read('extra: t.extra')).toEqual([
            'things/list: id is required and not always sent',
            'things/list: the daemon does not accept extra',
        ]);
    });

    it('finds a required parameter that is missing or sent only sometimes', () => {
        expect(problems(`const params = {}; if (id) params.id = id; ${send}`))
            .toEqual(['things/list: id is required and not always sent']);
    });

    it('finds an unknown method and a request of the wrong form', () => {
        expect(problems(`this.connection!.sendRequest<X>('things/lst', { id });`))
            .toEqual(['things/lst: the daemon has no such method']);
        expect(compare(client(`const params = { id }; ${send}`), [], { 'things/list': { ...daemon['things/list'], oneObject: true } }).problems)
            .toEqual(['things/list: one side uses a single request object and the other uses named parameters']);
    });
});
