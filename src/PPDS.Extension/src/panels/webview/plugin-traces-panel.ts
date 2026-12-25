// plugin-traces-panel.ts
// The page of the Plugin Traces screen. Built by esbuild as IIFE for the browser, loaded via <script src="...">.
//
// This file holds the screen's state and connects its parts, which are in plugin-traces/: the columns of the list, the
// filter row, the detail and what stands in place of the list. The rules, which the tests call directly, are in
// shared/trace-*.ts and shared/exception-text.ts.

import type { PluginTraceInfoDto } from '../../types.js';

import { assertNever } from './shared/assert-never.js';
import { button, byId, icon } from './shared/elements.js';
import { showEnvironment } from './shared/environment-button.js';
import { installErrorHandler } from './shared/error-handler.js';
import { GridList } from './shared/grid-list.js';
import { closeMenu, openMenu, type MenuItem } from './shared/menu.js';
import type { PluginTracesPanelHostToWebview, PluginTracesPanelWebviewToHost } from './shared/message-types.js';
import { describeFilter, NO_FILTER, whyNotDeleteMatching, type TraceFilterView } from './shared/trace-filter.js';
import {
    canLoadMore, dayText, durationText, eventText, fullTypeName, MAX_TRACES, MORE_TRACES, newestFirst, splitTypeName, startedAt, stageText,
    tableOf, timeText, traceCountText, type TraceCount,
} from './shared/trace-text.js';
import { getVsCodeApi, onHostMessage } from './shared/vscode-api.js';
import { FilterRow } from './plugin-traces/filter-row.js';
import { showListState, type ListState } from './plugin-traces/list-state.js';
import { TraceDetail } from './plugin-traces/trace-detail.js';
import { traceColumns } from './plugin-traces/trace-columns.js';

const vscode = getVsCodeApi<PluginTracesPanelWebviewToHost>();
installErrorHandler(msg => vscode.postMessage(msg));

/** How long a load runs before the page offers to stop it. */
const CANCEL_AFTER_MS = 3000;
/** How long the list waits for the next key before it opens the trace the keyboard is on. */
const OPEN_DELAY_MS = 150;
/** The least height of the list and of the detail, in pixels. */
const MIN_PART = 110;

const LEVELS = [
    ['Off', 'Off'], ['Exception', 'Exception: plugins that fail'], ['All', 'All: every run'],
] as const;
const REFRESH_INTERVALS: readonly (readonly [string, number | null])[] = [
    ['Off', null], ['Every 5 seconds', 5], ['Every 15 seconds', 15], ['Every 30 seconds', 30], ['Every minute', 60], ['Every 5 minutes', 300],
];

// ── State ────────────────────────────────────────────────────────────────────

let filter: TraceFilterView = NO_FILTER;
let count: TraceCount | undefined;
let openId: string | undefined;
let isLoadingMore = false;
let refreshSeconds: number | null = null;
/** Whether traces are being deleted in the environment. The host refuses a second delete until that has ended. */
let isDeleting = false;
let loadTimer: ReturnType<typeof setInterval> | undefined;
let openTimer: ReturnType<typeof setTimeout> | undefined;
let noticeTimer: ReturnType<typeof setTimeout> | undefined;
const state: ListState = { environment: 'the environment', hasRows: false, loadedAt: '', isFiltered: false };
const saved = (vscode.getState() ?? {}) as { detailHeight?: number };

const statusText = byId('status-text');
const detailPane = byId('detail');
const splitter = byId('splitter');
const copy = (text: string): void => {
    vscode.postMessage({ command: 'copyToClipboard', text });
    showNotice('Copied.');
};

// ── List ─────────────────────────────────────────────────────────────────────

const aboutList = { longest: 0, stepsRead: true };
const columns = traceColumns(aboutList);
const list = new GridList<PluginTraceInfoDto>(byId('trace-list'), {
    label: 'Plugin traces',
    columns,
    idOf: t => t.id,
    describe: t => [
        t.hasException ? 'Failed' : 'Succeeded', timeText(startedAt(t)), splitTypeName(t.typeName).className, eventText(t),
        stageText(t.stepStage) ?? 'stage not known', t.mode, `depth ${t.depth}`, durationText(t.durationMs),
    ].filter(Boolean).join(', '),
    rowClass: t => t.hasException ? 'failed' : '',
    rowTitle: t => `${fullTypeName(t.typeName)}\nStarted ${timeText(startedAt(t), !!t.executionStartTime)}, written ${timeText(t.createdOn)}`,
    headingOf: t => dayText(startedAt(t)),
    onSelect: (trace, how) => {
        // The keyboard moves through the list without opening the detail, and with an open one the detail follows.
        if (how === 'mouse') openTrace(trace);
        else if (openId) {
            clearTimeout(openTimer);
            openTimer = setTimeout(() => openTrace(trace), OPEN_DELAY_MS);
        }
    },
    onOpen: openTrace,
    onMenu: showRowMenu,
    onSort: showSort,
});

function openTrace(trace: PluginTraceInfoDto): void {
    clearTimeout(openTimer);
    if (trace.id === openId) return;
    openDetail(trace.id, splitTypeName(trace.typeName).className);
}

function openDetail(id: string, name: string): void {
    openId = id;
    showDetailPane(true);
    detail.showLoading(name);
    vscode.postMessage({ command: 'selectTrace', id });
    // The detail takes a part of the list, which must not be the part with the trace.
    list.reveal(id);
}

function showRowMenu(trace: PluginTraceInfoDto, at: { x: number; y: number }): void {
    const table = tableOf(trace);
    const { className } = splitTypeName(trace.typeName);
    const selected = list.selectedItems;
    const items: (MenuItem | false | undefined | null | '')[] = [
        { label: `Only the plugin ${className}`, icon: 'filter', run: () => setFilter({ plugin: trace.typeName, search: '' }) },
        table && { label: `Only the table ${table}`, icon: 'filter', run: () => setFilter({ table }) },
        trace.messageName && { label: `Only the message ${trace.messageName}`, icon: 'filter', run: () => setFilter({ message: trace.messageName! }) },
        trace.correlationId && { label: 'Whole operation', icon: 'list-tree', run: () => showOperation(trace.correlationId!) },
        'separator',
        trace.pluginStepId && { label: 'Open the step', icon: 'go-to-file', run: () => openStep(trace.pluginStepId!) },
        table && { label: 'Open the table', icon: 'table', run: () => openTable(table) },
        'separator',
        { label: 'Copy the plugin name', icon: 'copy', run: () => copy(fullTypeName(trace.typeName)) },
        { label: selected.length > 1 ? `Delete ${selected.length} traces…` : 'Delete…', icon: 'trash', disabled: whyNotDelete(), run: deleteSelected },
    ];
    openMenu(at, 'Trace', items.filter((item): item is MenuItem => !!item));
}

const whyNotDelete = (): string | undefined => isDeleting ? 'A delete is running' : undefined;
const openStep = (stepId: string): void => vscode.postMessage({ command: 'openStep', stepId });
const openTable = (table: string): void => vscode.postMessage({ command: 'openTable', table });

function deleteSelected(): void {
    const ids = list.selectedItems.map(t => t.id);
    if (ids.length > 0) vscode.postMessage({ command: 'deleteTraces', ids });
}

// ── Sorting ──────────────────────────────────────────────────────────────────

const sortButton = byId('sort-btn');
const SORT_CHOICES = [
    { label: 'newest first', sort: null },
    { label: 'oldest first', sort: { column: 'time', descending: false } },
    { label: 'slowest first', sort: { column: 'duration', descending: true } },
    { label: 'by plugin', sort: { column: 'plugin', descending: false } },
    { label: 'by table', sort: { column: 'table', descending: false } },
] as const;
let sortChoice = 'newest first';

function showSort(sort: { column: string; descending: boolean } | null): void {
    const known = SORT_CHOICES.find(c => c.sort?.column === sort?.column && c.sort?.descending === sort?.descending);
    sortChoice = known?.label ?? `by ${columns.find(c => c.id === sort?.column)?.label.toLowerCase()}${sort?.descending ? ', descending' : ''}`;
    sortButton.textContent = `Sorted ${sortChoice}`;
}

sortButton.addEventListener('click', () => openMenu(sortButton, 'Sort the loaded traces', SORT_CHOICES.map(({ label, sort }) => ({
    label: label[0].toUpperCase() + label.slice(1), checked: label === sortChoice, run: () => list.setSort(sort),
}))));

// ── Detail ───────────────────────────────────────────────────────────────────

const detail = new TraceDetail(detailPane, {
    copy, openStep, openTable,
    onlyPlugin: typeName => setFilter({ plugin: typeName, search: '' }),
    wholeOperation: showOperation,
    selectTrace: id => {
        if (id === openId) return;
        if (!list.show(id)) list.clearSelection();
        openDetail(id, 'the operation');
    },
    close: closeDetail,
});

function showDetailPane(isOpen: boolean): void {
    detailPane.hidden = !isOpen;
    splitter.hidden = !isOpen;
    if (isOpen) sizeDetail(saved.detailHeight);
}

function closeDetail(): void {
    if (openId === undefined) return;
    clearTimeout(openTimer);
    openId = undefined;
    showDetailPane(false);
    detail.clear();
    byId('trace-list').focus({ preventScroll: true });
}

/** Gives the detail this height, or a bit more than half of the space, and leaves room for the list. */
function sizeDetail(height: number | undefined): void {
    const space = detailPane.parentElement!.clientHeight;
    const most = Math.max(MIN_PART, space - MIN_PART);
    const size = Math.round(Math.max(MIN_PART, Math.min(most, height ?? space * 0.58)));
    detailPane.style.height = `${size}px`;
    for (const [name, value] of [['valuemin', MIN_PART], ['valuemax', most], ['valuenow', size]] as const) splitter.setAttribute(`aria-${name}`, String(value));
}

function resizeDetail(height: number): void {
    sizeDetail(height);
    saved.detailHeight = detailPane.offsetHeight;
    vscode.setState(saved);
}

splitter.addEventListener('pointerdown', start => {
    splitter.setPointerCapture(start.pointerId);
    const height = detailPane.offsetHeight;
    const move = (event: PointerEvent): void => resizeDetail(height + start.clientY - event.clientY);
    splitter.addEventListener('pointermove', move);
    splitter.addEventListener('lostpointercapture', () => splitter.removeEventListener('pointermove', move), { once: true });
});
splitter.addEventListener('keydown', event => {
    const by = event.key === 'ArrowUp' ? 20 : event.key === 'ArrowDown' ? -20 : 0;
    if (!by) return;
    event.preventDefault();
    resizeDetail(detailPane.offsetHeight + by);
});
window.addEventListener('resize', () => { if (!detailPane.hidden) sizeDetail(saved.detailHeight); });

// ── Filter ───────────────────────────────────────────────────────────────────

const filterRow = new FilterRow(filter, changed => {
    filter = changed;
    vscode.postMessage({ command: 'setFilter', filter });
});

function setFilter(part: Partial<TraceFilterView>, from = filter): void {
    filter = { ...from, ...part };
    filterRow.show(filter);
    vscode.postMessage({ command: 'setFilter', filter });
}

/** Every trace of an operation counts, also those that the filter leaves out. */
function showOperation(correlationId: string): void {
    setFilter({ operation: correlationId }, NO_FILTER);
}

// ── What stands in place of the list, and the status line ────────────────────

function showState(): void {
    state.isFiltered = describeFilter(filter) !== '';
    showListState(state, {
        copy,
        reload: () => vscode.postMessage({ command: 'refresh' }),
        signIn: () => vscode.postMessage({ command: 'signInAgain' }),
        showLog: () => vscode.postMessage({ command: 'showLog' }),
        cancel: () => vscode.postMessage({ command: 'cancelLoad' }),
        clearFilter: () => setFilter({}, NO_FILTER),
        chooseLevel: showLevelMenu,
    });
}

function showStatus(): void {
    if (!count) {
        statusText.replaceChildren(state.loading ? 'Loading…' : 'Nothing loaded');
        byId('loaded-at').textContent = '';
        return;
    }
    const { amount, rest } = traceCountText(count);
    const bold = document.createElement('b');
    bold.textContent = amount;
    const more = Math.min(MORE_TRACES, MAX_TRACES - count.limit);
    statusText.replaceChildren(bold, `${rest} `,
        ...(canLoadMore(count) ? [isLoadingMore ? 'Loading more…' : button(`Load ${more} more`, loadMore, { class: 'link', attributes: { id: 'load-more' } }), ' '] : []),
        '· ', ...(state.isFiltered ? [button('Clear the filter', () => setFilter({}, NO_FILTER), { class: 'link' })] : ['No filter set']));
    const refreshes = REFRESH_INTERVALS.find(([, seconds]) => seconds === refreshSeconds)![0].toLowerCase();
    byId('loaded-at').textContent = `${refreshSeconds ? `Refreshes ${refreshes} · ` : ''}Loaded ${state.loadedAt}`;
}

function loadMore(): void {
    vscode.postMessage({ command: 'loadMore' });
    isLoadingMore = true;
    showStatus();
}

/** Says how something ended. A failure stays until it is read. */
function showNotice(text: string, failed = false): void {
    clearTimeout(noticeTimer);
    const notice = byId('notice');
    const dismiss = (): void => notice.replaceChildren();
    notice.classList.toggle('failed', failed);
    notice.replaceChildren(icon(failed ? 'error' : 'pass'), text, button('', dismiss, { class: 'button ghost', icon: 'close', label: 'Dismiss' }));
    if (!failed) noticeTimer = setTimeout(dismiss, 6000);
}

/** Stays until the delete has ended: Dataverse deletes traces one by one, so many of them take a while. */
function showDeleting(what: string | null): void {
    isDeleting = what !== null;
    byId('deleting').replaceChildren(...(isDeleting ? [icon('loading', 'codicon-modifier-spin'), `Deleting ${what}…`] : []));
}

function startLoading(keepRows: boolean): void {
    clearInterval(loadTimer);
    byId('refresh-btn').classList.add('busy');
    if (keepRows) return;
    count = undefined;
    state.hasRows = false;
    state.failure = undefined;
    list.setItems([]);
    const since = Date.now();
    const tick = (): void => {
        state.loading = { since, canCancel: Date.now() - since >= CANCEL_AFTER_MS };
        showState();
    };
    loadTimer = setInterval(tick, 1000);
    tick();
    showStatus();
}

function endLoading(): void {
    clearInterval(loadTimer);
    state.loading = undefined;
    isLoadingMore = false;
    byId('refresh-btn').classList.remove('busy');
}

function showTraces(msg: Extract<PluginTracesPanelHostToWebview, { command: 'tracesLoaded' }>): void {
    endLoading();
    const { traces } = msg;
    aboutList.longest = Math.max(0, ...traces.map(t => t.durationMs ?? 0));
    aboutList.stepsRead = msg.stepsRead;
    count = {
        loaded: traces.length, total: msg.totalCount, totalIsUnknown: msg.totalIsUnknown, limit: msg.limit,
        failed: traces.filter(t => t.hasException).length, kept: describeFilter(filter),
    };
    Object.assign(state, {
        hasRows: traces.length > 0, failure: undefined, stoppedAt: undefined, restartedAt: undefined, loadedAt: timeText(new Date().toISOString()),
    } satisfies Partial<ListState>);
    showState(); // Before the rows: a hidden list has no height, and draws none.
    list.setItems(newestFirst(traces));
    showStatus();
}

// ── Toolbar ──────────────────────────────────────────────────────────────────

const refresh = (): void => vscode.postMessage({ command: 'refresh' });
const levelButton = byId('trace-level-btn');
const moreButton = byId('more-btn');

byId('refresh-btn').addEventListener('click', refresh);
byId('env-picker-btn').addEventListener('click', () => vscode.postMessage({ command: 'requestEnvironmentList' }));
levelButton.addEventListener('click', showLevelMenu);

function showLevelMenu(): void {
    openMenu(levelButton, 'What plugins write traces', LEVELS.map(([level, label]) => ({
        label, checked: state.level === level,
        // Dataverse can have been changed since the button was filled in, so the current choice can be made again.
        run: () => vscode.postMessage({ command: 'setTraceLevel', level }),
    })));
}

function showLevel(level: string | null): void {
    state.level = level;
    byId('trace-level').textContent = level ?? 'not known';
    levelButton.title = level === null ? 'The setting could not be read. You may not be allowed to read the organization\'s settings.'
        : level === 'All' ? 'Every run of a plugin writes a trace. This uses storage and slows the environment a little. Turn it off when you are done.'
            : 'Which plugins write traces';
    showState();
}

moreButton.addEventListener('click', () => {
    const selected = list.selectedItems.length;
    const noRows = list.size === 0 ? 'No traces are loaded' : undefined;
    const total = count && !count.totalIsUnknown ? ` (${count.total.toLocaleString()})` : '';
    openMenu(moreButton, 'More actions', [
        {
            label: `Refresh automatically: ${REFRESH_INTERVALS.find(([, s]) => s === refreshSeconds)![0].toLowerCase()}…`, icon: 'sync',
            run: () => openMenu(moreButton, 'Refresh automatically', REFRESH_INTERVALS.map(([label, seconds]) => ({
                label, checked: seconds === refreshSeconds,
                run: () => {
                    refreshSeconds = seconds;
                    vscode.postMessage({ command: 'setAutoRefresh', intervalSeconds: seconds });
                    showStatus();
                },
            }))),
        },
        { label: 'Open in the Maker Portal', icon: 'link-external', run: () => vscode.postMessage({ command: 'openInMaker' }) },
        'separator',
        ...([['csv', 'Export the loaded traces as CSV…'], ['json', 'Export the loaded traces as JSON…'], ['clipboard', 'Copy the loaded traces as CSV']] as const)
            .map(([format, label]) => ({
                label, icon: format === 'clipboard' ? 'copy' : 'export', disabled: noRows, run: () => vscode.postMessage({ command: 'exportTraces', format }),
            })),
        'separator',
        { label: `Delete selected (${selected})…`, icon: 'trash', disabled: whyNotDelete() ?? (selected ? undefined : 'Select a trace first'), run: deleteSelected },
        { label: 'Delete older than…', icon: 'trash', disabled: whyNotDelete(), run: () => vscode.postMessage({ command: 'deleteOlder' }) },
        {
            label: `Delete all that match the filter${state.isFiltered ? total : ''}…`, icon: 'trash',
            disabled: whyNotDelete() ?? whyNotDeleteMatching(filter) ?? noRows, run: () => vscode.postMessage({ command: 'deleteMatching' }),
        },
    ]);
});

document.addEventListener('keydown', event => {
    if (event.key === 'Escape') closeDetail();
    else if (event.key === 'F5') {
        event.preventDefault();
        refresh();
    } else if (event.key === 'Delete' && event.target === byId('trace-list')) deleteSelected();
});

// ── Host messages ────────────────────────────────────────────────────────────

onHostMessage<PluginTracesPanelHostToWebview>(msg => {
    switch (msg.command) {
        case 'updateEnvironment':
            state.environment = msg.name;
            showEnvironment(msg);
            showState();
            return;
        case 'loading':
            if (msg.environmentChanged) {
                closeMenu();
                closeDetail();
                filter = NO_FILTER;
                filterRow.show(filter);
                byId('trace-level').textContent = '…';
                byId('notice').replaceChildren();
                showDeleting(null); // The host says so when one runs in the new environment.
                Object.assign(state, { level: undefined, stoppedAt: undefined, restartedAt: undefined } satisfies Partial<ListState>);
            }
            return startLoading(msg.keepRows ?? false);
        case 'tracesLoaded':
            return showTraces(msg);
        case 'loadFailed':
            endLoading();
            state.failure = msg.failure;
            showState();
            showStatus();
            return;
        case 'traceDetailLoaded':
            if (msg.trace.id === openId) detail.show(msg.trace);
            return;
        case 'traceDetailFailed':
            if (msg.id === openId) detail.showError(msg.message);
            return;
        case 'operationLoaded':
            return detail.showOperation(msg.id, { nodes: msg.nodes });
        case 'operationFailed':
            return detail.showOperation(msg.id, { error: msg.message });
        case 'traceLevelLoaded':
            return showLevel(msg.level);
        case 'notice':
            return showNotice(msg.text, msg.failed);
        case 'deleting':
            return showDeleting(msg.what);
        case 'daemonStopped':
            state.stoppedAt ??= timeText(new Date().toISOString());
            state.restartedAt = undefined;
            showState();
            return;
        case 'daemonReconnected':
            if (!state.stoppedAt || state.restartedAt) return;
            state.restartedAt = timeText(new Date().toISOString());
            showState();
            return;
        default:
            assertNever(msg);
    }
});

showSort(null);
vscode.postMessage({ command: 'ready' });
