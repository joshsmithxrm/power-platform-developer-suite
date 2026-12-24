// import-jobs-panel.ts
// External webview script for the Import Jobs panel.
// Built by esbuild as IIFE for browser, loaded via <script src="...">.

import { escapeAttr, escapeHtml, formatDateTime } from './shared/dom-utils.js';
import type { ImportJobsPanelWebviewToHost, ImportJobsPanelHostToWebview, ImportJobViewDto } from './shared/message-types.js';
import { assertNever } from './shared/assert-never.js';
import { getVsCodeApi, onHostMessage } from './shared/vscode-api.js';
import { installErrorHandler } from './shared/error-handler.js';
import { DataTable, formatStatusCount } from './shared/data-table.js';
import { operationContextText, progressText } from './shared/import-job-text.js';

const vscode = getVsCodeApi<ImportJobsPanelWebviewToHost>();
installErrorHandler((msg) => vscode.postMessage(msg));
const content = document.getElementById('content') as HTMLElement;
const statusText = document.getElementById('status-text') as HTMLElement;
const refreshBtn = document.getElementById('refresh-btn') as HTMLElement;
const makerBtn = document.getElementById('maker-btn') as HTMLElement;
const searchInput = document.getElementById('search-input') as HTMLInputElement;

// ── Environment picker ──
const envPickerBtn = document.getElementById('env-picker-btn') as HTMLElement;
const envPickerName = document.getElementById('env-picker-name') as HTMLElement;
envPickerBtn.addEventListener('click', () => {
    vscode.postMessage({ command: 'requestEnvironmentList' });
});
function updateEnvironmentDisplay(profileName: string | undefined, name: string | null): void {
    const env = name || 'No environment';
    envPickerName.textContent = profileName ? `${profileName} · ${env}` : env;
}

// ── Search + total count state ──
/** `null` until the environment's jobs have arrived. */
let allJobs: ImportJobViewDto[] | null = null;
let totalCount = 0;
let searchTerm = '';
/** What the import's own result says, for the jobs that were opened. The list knows only their progress. */
const results = new Map<string, { status: string; reason: string | null }>();
const statusOf = (j: ImportJobViewDto): string => results.get(j.id)?.status ?? j.status;

// ── Status badge helper ──
// The list says "Completed", "Ended early" or "In Progress"; an opened job "Succeeded", "Failed" or "Unknown".
// Badge classes defined for all known + historical statuses (IJ-15).
function statusBadgeHtml(status: string, reason?: string | null): string {
    const lower = status.toLowerCase();
    let cls = 'status-badge';
    if (lower === 'succeeded') cls += ' status-succeeded';
    else if (lower === 'failed') cls += ' status-failed';
    else if (lower === 'in progress' || lower === 'inprogress' || lower === 'processing') cls += ' status-inprogress';
    else if (lower === 'cancelled' || lower === 'canceled') cls += ' status-cancelled';
    else if (lower === 'queued') cls += ' status-queued';
    else if (lower === 'completed with errors') cls += ' status-completed-errors';
    else if (lower === 'ended early') cls += ' status-ended-early';
    else if (lower === 'completed' || lower === 'unknown') cls += ' status-neutral';
    const title = reason ?? (lower === 'completed' || lower === 'ended early' ? 'Open the job to see whether the import succeeded' : '');
    return '<span class="' + cls + '"' + (title ? ' title="' + escapeAttr(title) + '"' : '') + '>' + escapeHtml(status) + '</span>';
}

// ── DataTable setup ──
const table = new DataTable<ImportJobViewDto>({
    container: content,
    columns: [
        {
            key: 'solutionName',
            label: 'Solution',
            render: (j) => {
                const name = escapeHtml(j.solutionName ?? '\u2014');
                // IJ-01: Solution name is a clickable link to open the import log.
                return '<a href="#" class="solution-link" data-id="' + escapeHtml(j.id) + '" title="Open import log">' + name + '</a>';
            },
        },
        {
            key: 'status',
            label: 'Status',
            render: (j) => statusBadgeHtml(statusOf(j), results.get(j.id)?.reason),
            sortValue: statusOf,
        },
        {
            key: 'progress',
            label: 'Progress',
            render: (j) => escapeHtml(progressText(j.progress)),
            sortValue: (j) => j.progress,
            className: '80px',
        },
        {
            key: 'createdBy',
            label: 'Created By',
            render: (j) => escapeHtml(j.createdBy ?? '\u2014'),
        },
        {
            key: 'createdOn',
            label: 'Created On',
            render: (j) => escapeHtml(formatDateTime(j.createdOn)),
            sortValue: (j) => j.createdOn ?? '',
        },
        {
            key: 'duration',
            label: 'Duration',
            render: (j) => escapeHtml(j.duration ?? '\u2014'),
            className: '90px',
        },
        {
            key: 'operationContext',
            label: 'Operation Context',
            render: (j) => escapeHtml(operationContextText(j.operationContext)),
        },
    ],
    getRowId: (j) => j.id,
    onRowClick: (j) => {
        // IJ-02: Row click opens the import log XML in a VS Code editor tab.
        vscode.postMessage({ command: 'viewImportLog', id: j.id });
    },
    defaultSortKey: 'createdOn',
    defaultSortDirection: 'desc',
    statusEl: statusText,
    formatStatus: (items) => {
        // IJ-45 / P2-IJ-01: Use formatStatusCount for "X of Y" pattern (Constitution I4).
        const parts = [formatStatusCount(items.length, totalCount, 'import job')];
        for (const status of ['Completed', 'Succeeded', 'Ended early', 'Failed', 'Unknown', 'In Progress']) {
            const count = items.filter(j => statusOf(j) === status).length;
            if (count > 0) parts.push(count + ' ' + status.toLowerCase());
        }
        return parts.join(' \u2014 ');
    },
    emptyMessage: 'No import jobs found',
});

// ── Solution link default prevention (IJ-01) ──
// Row click (onRowClick) already sends viewImportLog; this handler only
// prevents the browser from following the anchor's href="#".
content.addEventListener('click', (e) => {
    const link = (e.target as HTMLElement).closest<HTMLElement>('a.solution-link');
    if (link) e.preventDefault();
});

// ── Button handlers ──
refreshBtn.addEventListener('click', () => {
    (refreshBtn as HTMLButtonElement).disabled = true;
    refreshBtn.textContent = 'Loading...';
    vscode.postMessage({ command: 'refresh' });
});

makerBtn.addEventListener('click', () => {
    vscode.postMessage({ command: 'openInMaker' });
});

// ── Search filter ──
function applySearchFilter(): void {
    if (!allJobs) return;
    const term = searchTerm.toLowerCase();
    const filtered = term.length === 0
        ? allJobs
        : allJobs.filter(j =>
            (j.solutionName ?? '').toLowerCase().includes(term)
            || (j.createdBy ?? '').toLowerCase().includes(term)
            || (j.operationContext ?? '').toLowerCase().includes(term)
            || statusOf(j).toLowerCase().includes(term)
        );
    table.setItems(filtered);
}

let searchDebounceTimer: ReturnType<typeof setTimeout> | null = null;
searchInput.addEventListener('input', () => {
    if (searchDebounceTimer !== null) clearTimeout(searchDebounceTimer);
    searchDebounceTimer = setTimeout(() => {
        searchTerm = searchInput.value.trim();
        applySearchFilter();
    }, 300);
});

document.getElementById('reconnect-refresh')!.addEventListener('click', (e) => {
    e.preventDefault();
    document.getElementById('reconnect-banner')!.style.display = 'none';
    vscode.postMessage({ command: 'refresh' });
});

// ── Environment change ──
/** Drops everything the page holds of the previous environment. */
function forgetEnvironment(): void {
    allJobs = null;
    totalCount = 0;
    results.clear();
    table.forget();
}

// ── Message handling ──
onHostMessage<ImportJobsPanelHostToWebview>(msg => {
    switch (msg.command) {
        case 'updateEnvironment':
            updateEnvironmentDisplay(msg.profileName, msg.name);
            {
                const toolbar = document.querySelector('.toolbar');
                if (toolbar) {
                    if (msg.envType) {
                        toolbar.setAttribute('data-env-type', msg.envType.toLowerCase());
                    } else {
                        toolbar.removeAttribute('data-env-type');
                    }
                    if (msg.envColor) {
                        toolbar.setAttribute('data-env-color', msg.envColor.toLowerCase());
                    } else {
                        toolbar.removeAttribute('data-env-color');
                    }
                }
            }
            break;
        case 'importJobsLoaded':
            (refreshBtn as HTMLButtonElement).disabled = false;
            refreshBtn.textContent = 'Refresh';
            allJobs = msg.jobs;
            totalCount = msg.totalCount;
            applySearchFilter();
            {
                const reconnectBanner = document.getElementById('reconnect-banner');
                if (reconnectBanner) reconnectBanner.style.display = 'none';
            }
            break;
        case 'importJobResult': {
            if (msg.status === 'In Progress') break; // No result yet.
            results.set(msg.id, { status: msg.status, reason: msg.reason });
            if (!content.querySelector('.data-table-scroll')) break; // Loading, or an error: the next list shows it.
            const scrolled = content.querySelector('.data-table-scroll')?.scrollTop ?? 0;
            const selected = table.getSelectedId();
            applySearchFilter();
            const list = content.querySelector('.data-table-scroll');
            if (list) list.scrollTop = scrolled;
            if (selected) table.select(selected);
            break;
        }
        case 'loading':
            if (msg.environmentChanged) forgetEnvironment();
            content.innerHTML = '<div class="loading-state"><div class="spinner"></div><div>Loading import jobs...</div></div>';
            statusText.textContent = 'Loading...';
            break;
        case 'error':
            (refreshBtn as HTMLButtonElement).disabled = false;
            refreshBtn.textContent = 'Refresh';
            content.innerHTML = '<div class="error-state">' + escapeHtml(msg.message) + '</div>';
            statusText.textContent = 'Error';
            break;
        case 'daemonReconnected':
            document.getElementById('reconnect-banner')!.style.display = '';
            break;
        default:
            assertNever(msg);
    }
});

// Signal ready
vscode.postMessage({ command: 'ready' });
