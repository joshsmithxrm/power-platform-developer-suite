import type { PluginTraceDetailDto, TimelineNodeDto } from '../../../types.js';
import { button, el, icon } from '../shared/elements.js';
import { foldPlatformFrames, parseException, type StackLine } from '../shared/exception-text.js';
import { formatDateTimeSeconds } from '../shared/format-date.js';
import {
    durationText, eventText, fullTypeName, isAsync, isTraceLogFull, splitTypeName, stageText, startedAt, tableOf, timeText,
} from '../shared/trace-text.js';

import { durationClass, statusIcon } from './trace-columns.js';

export interface TraceDetailActions {
    copy: (text: string) => void;
    openStep: (stepId: string) => void;
    openTable: (table: string) => void;
    onlyPlugin: (typeName: string) => void;
    wholeOperation: (correlationId: string) => void;
    selectTrace: (id: string) => void;
    close: () => void;
}

type Operation = { nodes: TimelineNodeDto[] } | { error: string } | undefined;
type TabId = 'exception' | 'log' | 'operation' | 'details';

const LAST_LOG_LINES = 8;
/** The most traces the daemon reads for one operation. */
const OPERATION_LIMIT = 1000;

const heading = (text: string): HTMLElement => el('h3', { class: 'section-heading' }, text);

/** The lower half of the screen: one trace, with its exception, its log, its operation and its fields. */
export class TraceDetail {
    private trace: PluginTraceDetailDto | undefined;
    private operation: Operation;
    /** The tab the user chose, which stays for the next trace. A failed trace opens on its exception. */
    private tab: TabId = 'exception';
    private showsSecure = false;
    private operationLink: HTMLElement | undefined;
    private panel: HTMLElement | undefined;
    private waiting: ReturnType<typeof setTimeout> | undefined;

    constructor(private readonly host: HTMLElement, private readonly actions: TraceDetailActions) {}

    /** The trace before stays, dimmed, for a moment, so that moving through the list does not flicker. */
    showLoading(name: string): void {
        this.stopWaiting();
        this.host.classList.add('stale');
        this.waiting = setTimeout(() => {
            this.host.classList.remove('stale');
            this.host.replaceChildren(this.bar(el('span', { class: 'dim' }, `Loading the trace of ${name}…`)));
        }, this.trace ? 400 : 0);
    }

    private stopWaiting(): void {
        clearTimeout(this.waiting);
        this.host.classList.remove('stale');
    }

    showError(message: string): void {
        this.stopWaiting();
        this.trace = undefined;
        this.host.replaceChildren(
            this.bar(el('b', {}, 'The trace could not be loaded')),
            el('p', { class: 'detail-text' }, `${message} It may have been deleted since the list was loaded.`),
        );
    }

    show(trace: PluginTraceDetailDto): void {
        this.stopWaiting();
        const isSame = trace.id === this.trace?.id;
        // Another trace of the same operation: the traces of the operation are the same ones.
        if (!isSame && trace.correlationId !== this.trace?.correlationId) this.operation = undefined;
        this.trace = trace;
        if (!isSame) this.showsSecure = false;
        const tabs = this.tabs();
        if (!tabs.some(([id]) => id === this.tab)) this.tab = 'log';
        else if (!isSame && trace.hasException && this.tab === 'log') this.tab = 'exception';
        this.draw(tabs);
    }

    showOperation(id: string, operation: Operation): void {
        if (id !== this.trace?.id) return;
        this.operation = operation;
        this.nameOperationLink();
        if (this.tab === 'operation') this.drawTab();
    }

    clear(): void {
        this.stopWaiting();
        this.trace = undefined;
        this.operation = undefined;
        this.host.replaceChildren();
    }

    private tabs(): (readonly [TabId, string])[] {
        return [
            ...(this.trace?.exceptionDetails ? [['exception', 'Exception'] as const] : []),
            ['log', 'Trace log'], ['operation', 'Operation'], ['details', 'Details'],
        ];
    }

    private bar(...content: Node[]): HTMLElement {
        return el('div', { class: 'detail-bar' }, ...content, el('span', { class: 'toolbar-spacer' }),
            button('', this.actions.close, { class: 'button ghost', icon: 'close', label: 'Close the details' }));
    }

    private draw(tabs: (readonly [TabId, string])[]): void {
        const trace = this.trace!;
        const { copy, openStep, openTable, onlyPlugin, wholeOperation } = this.actions;
        const { className, namespace } = splitTypeName(trace.typeName);
        const table = tableOf(trace);
        const link = (text: string, name: string, title: string, run: () => void): HTMLElement => button(text, run, { class: 'link', icon: name, title });

        this.operationLink = trace.correlationId
            ? link('Whole operation', 'list-tree', 'Show only the traces of this operation in the list', () => wholeOperation(trace.correlationId!))
            : undefined;
        const event = eventText(trace);
        const facts: Node[] = [
            ...(trace.messageName ? [el('span', {}, trace.messageName, table && ' of ', table && el('span', { class: 'mono' }, table))] : [el('span', {}, event || 'No message')]),
            el('span', {}, isAsync(trace) ? 'Asynchronous' : 'Synchronous'),
            el('span', {}, `depth ${trace.depth}`),
            el('span', { class: durationClass(trace.durationMs) }, durationText(trace.durationMs)),
            el('span', { title: `Written to the log at ${formatDateTimeSeconds(trace.createdOn)}` }, formatDateTimeSeconds(startedAt(trace))),
        ];
        const tabList = el('div', { class: 'tabs', attributes: { role: 'tablist', 'aria-label': 'Parts of the trace' } }, ...tabs.map(([id, label]) => el('button', {
            class: 'tab',
            attributes: { type: 'button', role: 'tab', id: `tab-${id}`, 'data-tab': id, 'aria-controls': 'tab-panel' },
            onClick: () => this.choose(id),
        }, label)));
        tabList.addEventListener('keydown', e => {
            const step = e.key === 'ArrowRight' ? 1 : e.key === 'ArrowLeft' ? -1 : 0;
            if (!step) return;
            const next = tabs[(tabs.findIndex(([id]) => id === this.tab) + step + tabs.length) % tabs.length][0];
            this.choose(next);
            this.host.querySelector<HTMLElement>(`#tab-${next}`)?.focus();
        });
        this.panel = el('div', { class: 'tab-panel', attributes: { role: 'tabpanel', id: 'tab-panel', tabindex: '0' } });

        this.host.replaceChildren(
            el('div', { class: 'detail-bar' },
                statusIcon(trace),
                el('h2', { title: trace.typeName }, className),
                namespace && el('span', { class: 'mono dim namespace' }, namespace),
                button('', () => copy(fullTypeName(trace.typeName)), { class: 'button ghost', icon: 'copy', label: 'Copy the full name' }),
                el('span', { class: 'toolbar-spacer' }),
                el('span', { class: 'links' },
                    trace.pluginStepId && trace.stepFound !== false && link('Step', 'go-to-file', 'Open the step in Plugin Registration', () => openStep(trace.pluginStepId!)),
                    table && link('Table', 'table', `Open ${table} in the Metadata Browser`, () => openTable(table)),
                    this.operationLink,
                    link('Only this plugin', 'filter', `Show only the traces of ${className} in the list`, () => onlyPlugin(trace.typeName))),
                button('', this.actions.close, { class: 'button ghost', icon: 'close', label: 'Close the details' })),
            el('p', { class: 'facts' }, ...facts),
            this.stepLine(),
            tabList,
            this.panel,
        );
        this.nameOperationLink();
        this.drawTab();
    }

    private stepLine(): HTMLElement {
        const { pluginStepId, stepFound, stepStage, stepOrder } = this.trace!;
        const line = (text: string, note?: string): HTMLElement => el('p', { class: 'facts dim' }, text, note && ` (${note})`);
        if (!pluginStepId) return line('The trace names no step');
        if (stepFound === false) return line('The step is no longer registered, so its stage is not known');
        if (!stepFound) return line('The step could not be read, so its stage is not known');
        const order = stepOrder === null || stepOrder === undefined ? '' : `, order ${stepOrder}`;
        return line(`Step today: ${stageText(stepStage) ?? 'stage not known'}${order}`, 'from the current registration, not recorded in the trace');
    }

    private nameOperationLink(): void {
        const operation = this.operation;
        const text = this.operationLink?.lastChild;
        if (text) text.textContent = operation && 'nodes' in operation ? `Whole operation (${flatten(operation.nodes).length.toLocaleString()})` : 'Whole operation';
    }

    private choose(tab: TabId): void {
        this.tab = tab;
        this.drawTab();
    }

    private drawTab(): void {
        for (const tab of this.host.querySelectorAll<HTMLElement>('[role=tab]')) {
            const isOn = tab.dataset.tab === this.tab;
            tab.setAttribute('aria-selected', String(isOn));
            tab.tabIndex = isOn ? 0 : -1;
        }
        this.panel?.setAttribute('aria-labelledby', `tab-${this.tab}`);
        this.panel?.replaceChildren(...{
            exception: () => this.exception(), log: () => this.log(), operation: () => this.operationTab(), details: () => this.details(),
        }[this.tab]());
        if (this.panel) this.panel.scrollTop = 0;
    }

    // ── Exception ────────────────────────────────────────────────────────────

    private exception(): Node[] {
        const text = this.trace!.exceptionDetails!;
        const { type, fullType, message, stack } = parseException(text);
        const hasOwn = stack.some(line => line.kind === 'own');
        const lines = (this.trace!.messageBlock ?? '').split(/\r?\n/).filter(line => line.trim());
        const lastLines = lines.slice(-LAST_LOG_LINES);
        return [
            el('div', { class: 'exception' },
                el('div', { class: 'selectable' }, el('b', { title: fullType }, type ?? 'Exception'), el('div', { class: 'exception-message' }, message || 'It has no message.')),
                button('Copy', () => this.actions.copy(text), { icon: 'copy', class: 'button ghost', title: 'Copy the whole exception with its stack trace' })),
            el('div', { class: 'columns' },
                el('div', {},
                    heading(hasOwn ? 'Stack trace · your code in bold' : 'Stack trace · only platform code'),
                    stack.length ? this.stack(stack) : el('p', { class: 'dim' }, 'The exception has no stack trace.')),
                el('div', {},
                    heading('Last lines of the trace log'),
                    lines.length ? el('pre', { class: 'code' }, lastLines.join('\n')) : this.noLog(),
                    lines.length > lastLines.length && button(`Show all ${lines.length} lines`, () => {
                        this.choose('log');
                        this.host.querySelector<HTMLElement>('#tab-log')?.focus();
                    }, { class: 'link' }))),
        ];
    }

    private stack(stack: readonly StackLine[]): HTMLElement {
        const line = ({ text, kind }: StackLine): HTMLElement => el('div', { class: `stack-${kind}` }, text);
        return el('div', { class: 'code mono' }, ...foldPlatformFrames(stack).map(part => {
            if ('line' in part) return line(part.line);
            const folded = el('div', { class: 'stack-platform' }, `… ${part.folded.length} more platform frames `,
                button('Show', () => folded.replaceWith(...part.folded.map(line)), { class: 'link' }));
            return folded;
        }));
    }

    private noLog(): HTMLElement {
        return el('p', { class: 'dim' }, 'The plugin wrote no trace text.');
    }

    // ── Trace log ────────────────────────────────────────────────────────────

    private log(): Node[] {
        const text = (this.trace!.messageBlock ?? '').replace(/\r\n?/g, '\n');
        if (!text.trim()) return [this.noLog()];
        const pre = el('pre', { class: 'code' }, text);
        const found = el('span', { class: 'dim', attributes: { role: 'status' } });
        const input = el('input', { attributes: { type: 'text', placeholder: 'Find in this log', 'aria-label': 'Find in this log', spellcheck: 'false' } });
        input.addEventListener('input', () => {
            const parts = splitAt(text, input.value);
            pre.replaceChildren(...parts.map((part, i) => i % 2 ? el('mark', {}, part) : part));
            const n = (parts.length - 1) / 2;
            found.textContent = input.value ? `${n} found` : '';
            pre.querySelector('mark')?.scrollIntoView({ block: 'nearest' });
        });
        const parts: (HTMLElement | false)[] = [
            el('div', { class: 'log-bar' },
                el('span', { class: 'search-box' }, icon('search'), input), found, el('span', { class: 'toolbar-spacer' }),
                button('Copy', () => this.actions.copy(text), { icon: 'copy', class: 'button ghost', title: 'Copy the whole log' })),
            isTraceLogFull(text) && el('p', { class: 'dim' }, 'Dataverse keeps about 10 KB of a trace\'s text and drops the oldest lines, so the beginning may be missing.'),
            pre,
        ];
        return parts.filter(part => part !== false);
    }

    // ── Operation ────────────────────────────────────────────────────────────

    private operationTab(): Node[] {
        const { correlationId, id } = this.trace!;
        const { operation } = this;
        if (!correlationId) return [el('p', { class: 'dim' }, 'The trace has no correlation ID, so the rest of its operation can\'t be found.')];
        if (!operation) return [el('p', { class: 'dim' }, 'Loading the traces of this operation…')];
        if ('error' in operation) return [el('p', {}, `The traces of this operation could not be loaded. ${operation.error}`)];
        const nodes = flatten(operation.nodes);
        const longest = Math.max(1, ...nodes.map(n => n.durationMs ?? 0));
        const isExact = nodes.every(n => n.executionStartTime);
        return [
            el('p', { class: 'dim' }, `${nodes.length.toLocaleString()}${nodes.length >= OPERATION_LIMIT ? ' traces or more, of which the first are shown,' : nodes.length === 1 ? ' trace' : ' traces'} with the correlation ID `,
                this.copyable(correlationId),
                `in the order in which the plugins started, indented by depth. The bars compare how long each one took${isExact ? '.' : ', not when it ran: some traces have no exact start.'}`),
            el('div', { class: 'operation', attributes: { role: 'list' } }, ...nodes.map(node => {
                const row = el('button', {
                    class: node.traceId === id ? 'operation-row current' : 'operation-row',
                    attributes: { type: 'button', 'aria-current': node.traceId === id ? 'true' : undefined },
                    onClick: () => this.actions.selectTrace(node.traceId),
                },
                el('span', { class: 'operation-name' }, statusIcon(node), el('b', { title: node.typeName }, splitTypeName(node.typeName).className),
                    el('span', { class: 'dim' }, ` ${[eventText(node), `depth ${node.depth}`].filter(Boolean).join(' · ')}`)),
                el('span', { class: 'operation-track' }, bar(node, longest)),
                el('span', { class: 'mono right' }, durationText(node.durationMs)),
                el('span', { class: 'mono dim right' }, timeText(startedAt(node), isExact)));
                row.style.setProperty('--indent', `${Math.min(8, Math.max(0, node.hierarchyDepth)) * 18}px`);
                return el('div', { attributes: { role: 'listitem' } }, row);
            })),
        ];
    }

    // ── Details ──────────────────────────────────────────────────────────────

    private details(): Node[] {
        const t = this.trace!;
        const notSet = (): HTMLElement => el('span', { class: 'dim' }, 'Not set');
        const text = (value: string | null | undefined): Node => value ? el('span', { class: 'selectable' }, value) : notSet();
        const code = (value: string | null | undefined): Node => value ? el('pre', { class: 'code' }, value) : notSet();
        const id = (value: string | null | undefined): Node => value ? this.copyable(value) : notSet();
        const time = (value: string | null | undefined): Node => value ? text(`${formatDateTimeSeconds(value)} (${timeText(value, true)})`) : notSet();
        const user = (name: string | null | undefined, userId: string | null | undefined): Node => name || !userId ? text(name) : id(userId);
        const fields = (...rows: [string, Node][]): HTMLElement =>
            el('dl', { class: 'fields' }, ...rows.flatMap(([label, value]) => [el('dt', {}, label), el('dd', {}, value)]));

        const step = t.pluginStepId && t.stepFound
            ? button(t.stepName || 'The step has no name', () => this.actions.openStep(t.pluginStepId!), { class: 'link', title: 'Open the step in Plugin Registration' })
            : el('span', { class: 'dim' }, !t.pluginStepId ? 'The trace names no step' : t.stepFound === false ? 'No longer registered' : 'Could not be read');
        const platform = el('details', {}, el('summary', {}, '5 more fields that Dataverse sets for itself'), fields(
            ['Written by the system', text(t.isSystemCreated ? 'Yes' : 'No')],
            ['Created by', user(t.createdByName, t.createdById)],
            ['Persistence key', id(t.persistenceKey)],
            ['Organization ID', id(t.organizationId)],
            ['Profile', code(t.profile)],
        ));
        return [
            heading('Step'), fields(
                ['Step', step],
                ['Type', el('span', { class: 'mono selectable' }, t.typeName)],
                ['Kind', text(t.operationType === 'WorkflowActivity' ? 'Workflow activity' : t.operationType)],
                ['Configuration', code(t.configuration)],
                ['Secure configuration', !t.secureConfiguration ? notSet() : this.showsSecure ? code(t.secureConfiguration)
                    : el('span', {}, 'Hidden ', button('Show', () => {
                        this.showsSecure = true;
                        this.drawTab();
                    }, { class: 'link', label: 'Show the secure configuration' }))]),
            heading('Time'), fields(
                ['Started', time(t.executionStartTime)],
                ['Took', text(durationText(t.durationMs))],
                ['Constructor started', time(t.constructorStartTime)],
                ['Constructor took', text(durationText(t.constructorDurationMs))],
                ['Written to the log', text(formatDateTimeSeconds(t.createdOn))]),
            heading('Identifiers'), fields(
                ['Trace', id(t.id)], ['Correlation', id(t.correlationId)], ['Request', id(t.requestId)], ['Step', id(t.pluginStepId)],
                ...(t.createdOnBehalfById ? [['On behalf of', user(t.createdOnBehalfByName, t.createdOnBehalfById)] as [string, Node]] : [])),
            platform,
        ];
    }

    private copyable(value: string): HTMLElement {
        return el('span', { class: 'mono selectable' }, value,
            button('', () => this.actions.copy(value), { class: 'button ghost small', icon: 'copy', label: `Copy ${value}` }));
    }
}

function bar(node: TimelineNodeDto, longest: number): HTMLElement {
    const element = el('span', { class: node.hasException ? 'bar failed' : 'bar', attributes: { 'aria-hidden': 'true' } });
    element.style.width = `max(2px, ${(node.durationMs ?? 0) / longest * 100}%)`;
    return element;
}

function flatten(nodes: readonly TimelineNodeDto[]): TimelineNodeDto[] {
    return nodes.flatMap(node => [node, ...flatten(node.children)]);
}

/** The text around and in each match, whatever the case: every second part is a match. */
function splitAt(text: string, search: string): string[] {
    if (!search) return [text];
    return text.split(new RegExp(`(${search.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')})`, 'gi'));
}
