// metadata-browser-panel.ts
// External webview script for the Metadata Browser panel.
// Built by esbuild as IIFE for browser, loaded via <script src="...">.

import { escapeHtml } from './shared/dom-utils.js';
import type {
    MetadataBrowserPanelWebviewToHost,
    MetadataBrowserPanelHostToWebview,
    MetadataEntityViewDto,
} from './shared/message-types.js';
import type {
    MetadataEntityDetailDto,
    MetadataAttributeDto,
    MetadataRelationshipDto,
    MetadataGlobalChoiceSummaryDto,
    MetadataOptionSetDto,
} from '../../types.js';
import { assertNever } from './shared/assert-never.js';
import { showBackLink } from './shared/back-link.js';
import { getVsCodeApi, onHostMessage } from './shared/vscode-api.js';
import { installErrorHandler } from './shared/error-handler.js';
import { DataTable } from './shared/data-table.js';
import { isAuxiliaryAttribute, lookupTargetText, maxLengthText, requiredLevelText, yesNo } from './shared/metadata-utils.js';

const vscode = getVsCodeApi<MetadataBrowserPanelWebviewToHost>();
installErrorHandler((msg) => vscode.postMessage(msg));

// ── DOM elements ──
const entityListEl = document.getElementById('entity-list') as HTMLElement;
const entitySearchEl = document.getElementById('entity-search') as HTMLInputElement;
const tabBar = document.getElementById('tab-bar') as HTMLElement;
const tabContent = document.getElementById('tab-content') as HTMLElement;
const statusText = document.getElementById('status-text') as HTMLElement;
const filterCount = document.getElementById('filter-count') as HTMLElement;
const refreshBtn = document.getElementById('refresh-btn') as HTMLElement;
const makerBtn = document.getElementById('maker-btn') as HTMLElement;
const hideSystemToggle = document.getElementById('hide-system-toggle') as HTMLInputElement;
const includeIntersectToggle = document.getElementById('include-intersect-toggle') as HTMLInputElement;
const entityBreadcrumb = document.getElementById('entity-breadcrumb') as HTMLElement;

// ── State ──
/** False until the environment's tables or choices have arrived. Until then there is nothing to filter. */
let listLoaded = false;
let allEntities: MetadataEntityViewDto[] = [];
let filteredEntities: MetadataEntityViewDto[] = [];
let allGlobalChoices: MetadataGlobalChoiceSummaryDto[] = [];
let filteredGlobalChoices: MetadataGlobalChoiceSummaryDto[] = [];
/** Why the global choices could not be read. */
let globalChoicesError: string | undefined;
let selectedEntityName: string | null = null;
let selectedChoiceName: string | null = null;
let currentEntity: MetadataEntityDetailDto | null = null;
let currentGlobalChoice: MetadataOptionSetDto | null = null;
let activeTab = 'config';
/** The right side shows that the list is loading, or an error, in place of what is selected. */
let detailReplaced = false;
let hideSystem = false;
let intersectHiddenCount = 0;
// #1368: auxiliary attributes (attributeOf != null) are hidden by default because
// they are dense API plumbing, but this is a *disclosed* reduction, not a silent one:
// the toggle shows the hidden count and restores them in one click (same contract as
// the "Include Intersect" entity filter). When shown they are visually marked.
let hideAuxiliaryAttributes = true;

// Per-tab search state
const tabSearchTerms: Record<string, string> = {};

// Section collapse state
let entitiesSectionCollapsed = false;
let choicesSectionCollapsed = false;

type TabId = 'attributes' | 'config' | '1n' | 'n1' | 'nn' | 'keys' | 'privileges' | 'choices' | 'choice-detail';

// #1370: Configuration first — it describes the entity itself; Attributes is a drill-down.
const ENTITY_TAB_DEFS: { id: TabId; label: string }[] = [
    { id: 'config', label: 'Configuration' },
    { id: 'attributes', label: 'Attributes' },
    { id: '1n', label: '1:N' },
    { id: 'n1', label: 'N:1' },
    { id: 'nn', label: 'N:N' },
    { id: 'keys', label: 'Keys' },
    { id: 'privileges', label: 'Privileges' },
    { id: 'choices', label: 'Choices' },
];

const CHOICE_TAB_DEFS: { id: TabId; label: string }[] = [
    { id: 'choice-detail', label: 'Values' },
];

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

// ── Button handlers ──
refreshBtn.addEventListener('click', () => {
    (refreshBtn as HTMLButtonElement).disabled = true;
    refreshBtn.textContent = 'Loading...';
    vscode.postMessage({ command: 'refresh' });
});

makerBtn.addEventListener('click', () => {
    vscode.postMessage({ command: 'openInMaker', entityLogicalName: selectedEntityName ?? undefined });
});

const newTableBtn = document.getElementById('new-table-btn') as HTMLElement;
const newColumnBtn = document.getElementById('new-column-btn') as HTMLElement;

newTableBtn.addEventListener('click', () => {
    vscode.postMessage({ command: 'createTable' });
});

newColumnBtn.addEventListener('click', () => {
    if (!selectedEntityName) return;
    vscode.postMessage({ command: 'createColumn', entityLogicalName: selectedEntityName });
});

document.getElementById('reconnect-refresh')!.addEventListener('click', (e) => {
    e.preventDefault();
    document.getElementById('reconnect-banner')!.style.display = 'none';
    vscode.postMessage({ command: 'refresh' });
});

hideSystemToggle.addEventListener('change', () => {
    hideSystem = hideSystemToggle.checked;
    applyFilter();
});

includeIntersectToggle.addEventListener('change', () => {
    vscode.postMessage({ command: 'setIncludeIntersect', includeIntersect: includeIntersectToggle.checked });
});

// ── Entity list rendering ──
function renderEntityList(): void {
    entityListEl.innerHTML = '';

    // ── ENTITIES section ──
    const entitiesHeader = buildSectionHeader(
        'entities-header',
        `\uD83D\uDCCB ENTITIES (${filteredEntities.length})`,
        entitiesSectionCollapsed,
        () => {
            entitiesSectionCollapsed = !entitiesSectionCollapsed;
            renderEntityList();
        },
        filteredEntities.length !== allEntities.length
            ? `${filteredEntities.length} of ${allEntities.length}`
            : undefined,
    );
    entityListEl.appendChild(entitiesHeader);

    if (!entitiesSectionCollapsed) {
        for (const e of filteredEntities) {
            entityListEl.appendChild(buildEntityRow(e));
        }
    }

    // ── CHOICES section ──
    const choicesHeader = buildSectionHeader(
        'choices-header',
        `\uD83D\uDD3D CHOICES (${globalChoicesError === undefined ? filteredGlobalChoices.length : 'could not be read'})`,
        choicesSectionCollapsed,
        () => {
            choicesSectionCollapsed = !choicesSectionCollapsed;
            renderEntityList();
        },
        filteredGlobalChoices.length !== allGlobalChoices.length
            ? `${filteredGlobalChoices.length} of ${allGlobalChoices.length}`
            : undefined,
    );
    entityListEl.appendChild(choicesHeader);

    if (!choicesSectionCollapsed) {
        if (globalChoicesError !== undefined) {
            const errorRow = document.createElement('div');
            errorRow.className = 'section-error';
            errorRow.textContent = `The global choices could not be read: ${globalChoicesError}`;
            entityListEl.appendChild(errorRow);
        }
        for (const c of filteredGlobalChoices) {
            entityListEl.appendChild(buildChoiceRow(c));
        }
    }
}

function buildSectionHeader(
    id: string,
    label: string,
    collapsed: boolean,
    onToggle: () => void,
    badgeText?: string,
): HTMLElement {
    const header = document.createElement('div');
    header.className = 'section-header';
    header.id = id;

    const arrow = document.createElement('span');
    arrow.className = 'section-arrow';
    arrow.textContent = collapsed ? '\u25B6' : '\u25BC';
    header.appendChild(arrow);

    const labelSpan = document.createElement('span');
    labelSpan.className = 'section-label';
    labelSpan.textContent = label;
    header.appendChild(labelSpan);

    if (badgeText) {
        const badge = document.createElement('span');
        badge.className = 'section-badge';
        badge.textContent = badgeText;
        header.appendChild(badge);
    }

    header.addEventListener('click', onToggle);
    return header;
}

function buildEntityRow(e: MetadataEntityViewDto): HTMLElement {
    const row = document.createElement('div');
    row.className = 'entity-row';
    if (e.logicalName === selectedEntityName) {
        row.classList.add('selected');
    }
    row.setAttribute('data-name', e.logicalName);
    row.setAttribute('data-schema', e.schemaName);

    const icon = document.createElement('span');
    icon.className = 'entity-icon';
    // MB-07: match legacy emojis — 🏷️ custom, 📋 system
    icon.textContent = e.isCustomEntity ? '\uD83C\uDFF7\uFE0F' : '\uD83D\uDCCB';
    row.appendChild(icon);

    const displayName = document.createElement('span');
    displayName.className = 'entity-display-name';
    displayName.textContent = e.displayName || e.logicalName;
    row.appendChild(displayName);

    const logicalName = document.createElement('span');
    logicalName.className = 'entity-logical-name';
    logicalName.textContent = e.logicalName;
    row.appendChild(logicalName);

    row.addEventListener('click', () => {
        selectedEntityName = e.logicalName;
        selectedChoiceName = null;
        currentGlobalChoice = null;
        // Update selection visually
        entityListEl.querySelectorAll<HTMLElement>('.entity-row.selected, .choice-row.selected')
            .forEach(r => r.classList.remove('selected'));
        row.classList.add('selected');
        vscode.postMessage({ command: 'selectEntity', logicalName: e.logicalName });
    });

    // MB-22: Right-click "Copy Schema Name"
    row.addEventListener('contextmenu', (evt) => {
        evt.preventDefault();
        showContextMenu(evt.clientX, evt.clientY, [
            {
                label: 'Copy Schema Name',
                action: () => vscode.postMessage({ command: 'copyToClipboard', text: e.schemaName }),
            },
            {
                label: 'Copy Logical Name',
                action: () => vscode.postMessage({ command: 'copyToClipboard', text: e.logicalName }),
            },
        ]);
    });

    return row;
}

function buildChoiceRow(c: MetadataGlobalChoiceSummaryDto): HTMLElement {
    const row = document.createElement('div');
    row.className = 'choice-row';
    if (c.name === selectedChoiceName) {
        row.classList.add('selected');
    }
    row.setAttribute('data-name', c.name);

    const icon = document.createElement('span');
    icon.className = 'entity-icon';
    // MB-07: 🔽 for option sets
    icon.textContent = '\uD83D\uDD3D';
    row.appendChild(icon);

    const displayName = document.createElement('span');
    displayName.className = 'entity-display-name';
    displayName.textContent = c.displayName || c.name;
    row.appendChild(displayName);

    const name = document.createElement('span');
    name.className = 'entity-logical-name';
    name.textContent = c.name;
    row.appendChild(name);

    row.addEventListener('click', () => {
        selectedChoiceName = c.name;
        selectedEntityName = null;
        currentEntity = null;
        entityListEl.querySelectorAll<HTMLElement>('.entity-row.selected, .choice-row.selected')
            .forEach(r => r.classList.remove('selected'));
        row.classList.add('selected');
        vscode.postMessage({ command: 'selectGlobalChoice', name: c.name });
    });

    row.addEventListener('contextmenu', (evt) => {
        evt.preventDefault();
        showContextMenu(evt.clientX, evt.clientY, [
            {
                label: 'Copy Name',
                action: () => vscode.postMessage({ command: 'copyToClipboard', text: c.name }),
            },
        ]);
    });

    return row;
}

// ── Context menu ──
function showContextMenu(x: number, y: number, items: { label: string; action: () => void }[]): void {
    // Remove any existing menu
    document.querySelector('.context-menu')?.remove();

    const menu = document.createElement('div');
    menu.className = 'context-menu';
    menu.style.left = `${x}px`;
    menu.style.top = `${y}px`;

    for (const item of items) {
        const menuItem = document.createElement('div');
        menuItem.className = 'context-menu-item';
        menuItem.textContent = item.label;
        menuItem.addEventListener('click', () => {
            item.action();
            menu.remove();
        });
        menu.appendChild(menuItem);
    }

    document.body.appendChild(menu);

    // Close on next click anywhere
    const closeMenu = (): void => {
        menu.remove();
        document.removeEventListener('click', closeMenu);
    };
    setTimeout(() => document.addEventListener('click', closeMenu), 0);
}

// ── Entity search / filter ──
let filterTimer: ReturnType<typeof setTimeout> | null = null;

entitySearchEl.addEventListener('input', () => {
    if (filterTimer) clearTimeout(filterTimer);
    filterTimer = setTimeout(() => {
        applyFilter();
    }, 150);
});

function applyFilter(): void {
    if (!listLoaded) return;
    const term = entitySearchEl.value.toLowerCase().trim();

    // Filter entities
    let entityBase = allEntities;
    if (hideSystem) {
        entityBase = entityBase.filter(e => e.isCustomEntity);
    }
    if (!term) {
        filteredEntities = entityBase;
    } else {
        filteredEntities = entityBase.filter(e =>
            e.displayName.toLowerCase().includes(term) ||
            e.logicalName.toLowerCase().includes(term) ||
            e.schemaName.toLowerCase().includes(term)
        );
    }

    // Filter global choices
    if (!term) {
        filteredGlobalChoices = allGlobalChoices;
    } else {
        filteredGlobalChoices = allGlobalChoices.filter(c =>
            c.displayName.toLowerCase().includes(term) ||
            c.name.toLowerCase().includes(term)
        );
    }

    const totalShown = filteredEntities.length + filteredGlobalChoices.length;
    const totalAll = allEntities.length + allGlobalChoices.length;
    if (totalShown !== totalAll) {
        filterCount.textContent = `${totalShown} of ${totalAll} entities and choices`;
    } else {
        filterCount.textContent = '';
    }

    renderEntityList();
    updateStatusText();
}

function updateStatusText(): void {
    const total = allEntities.length;
    const custom = allEntities.filter(e => e.isCustomEntity).length;
    const system = total - custom;

    let text: string;
    if (filteredEntities.length !== total) {
        text = `${filteredEntities.length} of ${total} entities (${custom} custom, ${system} system)`;
    } else {
        text = `${total} entities (${custom} custom, ${system} system)`;
    }

    if (intersectHiddenCount > 0) {
        text += ` \u2014 ${intersectHiddenCount} intersection hidden`;
    }

    statusText.textContent = text;
}

// ── Breadcrumb (MB-06) ──
function updateBreadcrumb(): void {
    if (currentEntity) {
        entityBreadcrumb.style.display = '';
        entityBreadcrumb.textContent = '';
        const displayPart = document.createElement('span');
        displayPart.className = 'breadcrumb-display';
        displayPart.textContent = currentEntity.displayName || currentEntity.logicalName;
        entityBreadcrumb.appendChild(displayPart);

        const sep = document.createTextNode(' \u2014 ');
        entityBreadcrumb.appendChild(sep);

        const logicalPart = document.createElement('span');
        logicalPart.className = 'breadcrumb-logical';
        logicalPart.textContent = currentEntity.logicalName;
        entityBreadcrumb.appendChild(logicalPart);
    } else if (currentGlobalChoice) {
        entityBreadcrumb.style.display = '';
        entityBreadcrumb.textContent = '';
        const icon = document.createElement('span');
        icon.textContent = '\uD83D\uDD3D ';
        entityBreadcrumb.appendChild(icon);
        const namePart = document.createElement('span');
        namePart.className = 'breadcrumb-display';
        namePart.textContent = currentGlobalChoice.displayName || currentGlobalChoice.name;
        entityBreadcrumb.appendChild(namePart);

        const sep = document.createTextNode(' \u2014 ');
        entityBreadcrumb.appendChild(sep);

        const logicalPart = document.createElement('span');
        logicalPart.className = 'breadcrumb-logical';
        logicalPart.textContent = currentGlobalChoice.name;
        entityBreadcrumb.appendChild(logicalPart);
    } else {
        entityBreadcrumb.style.display = 'none';
        entityBreadcrumb.textContent = '';
    }
}

// ── Tab bar rendering ──
function renderTabBar(): void {
    tabBar.innerHTML = '';

    const tabDefs = currentGlobalChoice ? CHOICE_TAB_DEFS : ENTITY_TAB_DEFS;

    for (const tab of tabDefs) {
        const btn = document.createElement('button');
        btn.className = 'tab-button';
        if (tab.id === activeTab) btn.classList.add('active');

        // Label with tab-specific search indicator
        const searchTerm = tabSearchTerms[tab.id];
        btn.textContent = searchTerm ? `${tab.label} \uD83D\uDD0D` : tab.label;

        btn.addEventListener('click', () => {
            activeTab = tab.id;
            tabBar.querySelectorAll<HTMLElement>('.tab-button').forEach(b => b.classList.remove('active'));
            btn.classList.add('active');
            renderTabContent();
        });
        tabBar.appendChild(btn);
    }
}

// ── Tab content rendering ──
function renderTabContent(): void {
    if (!currentEntity && !currentGlobalChoice) {
        tabContent.innerHTML = '';
        const empty = document.createElement('div');
        empty.className = 'empty-state';
        empty.textContent = 'Select an entity to view details';
        tabContent.appendChild(empty);
        return;
    }

    if (currentGlobalChoice) {
        renderGlobalChoiceDetailTab();
        return;
    }

    switch (activeTab as TabId) {
        case 'attributes':
            renderAttributesTab();
            break;
        case 'config':
            renderConfigTab();
            break;
        case '1n':
            renderOneToManyTab();
            break;
        case 'n1':
            renderManyToOneTab();
            break;
        case 'nn':
            renderManyToManyTab();
            break;
        case 'keys':
            renderKeysTab();
            break;
        case 'privileges':
            renderPrivilegesTab();
            break;
        case 'choices':
            renderChoicesTab();
            break;
        case 'choice-detail':
            renderGlobalChoiceDetailTab();
            break;
    }
}

// ── Per-tab search bar ──
function buildTabSearchBar(tabId: TabId, placeholder: string, onSearch: (term: string) => void): HTMLElement {
    const container = document.createElement('div');
    container.className = 'tab-search-container';

    const input = document.createElement('input');
    input.type = 'text';
    input.className = 'tab-search-input';
    input.placeholder = placeholder;
    input.value = tabSearchTerms[tabId] ?? '';

    let searchTimer: ReturnType<typeof setTimeout> | null = null;
    input.addEventListener('input', () => {
        tabSearchTerms[tabId] = input.value;
        if (searchTimer) clearTimeout(searchTimer);
        searchTimer = setTimeout(() => {
            if (!input.isConnected) return; // Another tab or table is on the page now.
            onSearch(input.value.toLowerCase().trim());
            // Update tab label to show search indicator
            renderTabBar();
        }, 150);
    });
    // Stop Ctrl+A from selecting the whole page
    input.addEventListener('keydown', (e) => e.stopPropagation());

    container.appendChild(input);
    return container;
}

// ── Attributes tab (MB-10 — displayName first) ──
function renderAttributesTab(): void {
    if (!currentEntity) return;
    tabContent.innerHTML = '';

    const searchBar = buildTabSearchBar('attributes', 'Search attributes...', () => {
        renderAttributeTable(tabContent, currentEntity!.attributes);
    });

    // #1368: hidden by default, but disclosed — the label carries the hidden count so
    // the reduction is visible, and one click restores them (the intersect-filter contract).
    const auxCount = currentEntity.attributes.filter(isAuxiliaryAttribute).length;
    if (auxCount > 0) {
        const auxToggle = document.createElement('label');
        auxToggle.className = 'toolbar-checkbox';
        const auxCheckbox = document.createElement('input');
        auxCheckbox.type = 'checkbox';
        auxCheckbox.checked = hideAuxiliaryAttributes;
        auxCheckbox.addEventListener('change', () => {
            hideAuxiliaryAttributes = auxCheckbox.checked;
            renderAttributeTable(tabContent, currentEntity!.attributes);
        });
        auxToggle.appendChild(auxCheckbox);
        auxToggle.appendChild(document.createTextNode(` Hide auxiliary (${auxCount})`));
        auxToggle.title = 'Auxiliary attributes are lookup name/yomi companions (marked with AttributeOf). '
            + 'Hidden by default; uncheck to show them (marked in the list).';
        searchBar.appendChild(auxToggle);
    }

    tabContent.appendChild(searchBar);

    renderAttributeTable(tabContent, currentEntity.attributes);
}

function getFilteredAttributes(attrs: MetadataAttributeDto[]): MetadataAttributeDto[] {
    let result = attrs;
    if (hideAuxiliaryAttributes) {
        result = result.filter(a => !isAuxiliaryAttribute(a));
    }
    const term = (tabSearchTerms['attributes'] ?? '').toLowerCase().trim();
    if (!term) return result;
    return result.filter(a =>
        (a.displayName ?? '').toLowerCase().includes(term) ||
        a.logicalName.toLowerCase().includes(term) ||
        a.attributeType.toLowerCase().includes(term) ||
        (a.targets ?? []).some(target => target.toLowerCase().includes(term))
    );
}

function renderAttributeTable(container: HTMLElement, attrs: MetadataAttributeDto[]): void {
    // Remove existing table if any
    container.querySelector('.attr-table-wrapper')?.remove();

    const wrapper = document.createElement('div');
    wrapper.className = 'attr-table-wrapper';
    container.appendChild(wrapper);

    const filtered = getFilteredAttributes(attrs);

    const table = new DataTable<MetadataAttributeDto>({
        container: wrapper,
        columns: [
            // MB-10: displayName first. Auxiliary attributes have no display name of
            // their own \u2014 show what they are instead of a blank cell (#1368).
            {
                key: 'displayName', label: 'Display Name',
                render: (a) => isAuxiliaryAttribute(a) && !a.displayName
                    ? '<span class="attr-aux-label">aux of ' + escapeHtml(a.attributeOf ?? '') + '</span>'
                    : escapeHtml(a.displayName ?? '\u2014'),
                // Mirror render()'s branch exactly (empty-string displayName included)
                // so the sort key matches what's shown.
                sortValue: (a) => isAuxiliaryAttribute(a) && !a.displayName
                    ? 'aux of ' + (a.attributeOf ?? '')
                    : (a.displayName ?? ''),
            },
            { key: 'logicalName', label: 'Logical Name', render: (a) => escapeHtml(a.logicalName) },
            { key: 'attributeType', label: 'Type', render: (a) => escapeHtml(a.attributeType) },
            { key: 'targets', label: 'Lookup Target', render: (a) => escapeHtml(lookupTargetText(a)) },
            { key: 'requiredLevel', label: 'Required', render: (a) => escapeHtml(requiredLevelText(a.requiredLevel)) },
            { key: 'isCustomAttribute', label: 'Custom', render: (a) => yesNo(a.isCustomAttribute) },
            { key: 'maxLength', label: 'Max Length', render: (a) => escapeHtml(maxLengthText(a)) },
            { key: 'description', label: 'Description', render: (a) => escapeHtml(a.description ?? '\u2014') },
        ],
        getRowId: (a) => a.logicalName,
        defaultSortKey: 'displayName',
        defaultSortDirection: 'asc',
        emptyMessage: 'No attributes',
        tableClass: 'data-table attribute-table',
        // MB-05: click to show properties panel
        onRowClick: (a) => showAttributePropertiesPanel(a, wrapper),
        // #1368: mark auxiliary rows so they read as plumbing, not broken fields
        rowClassName: (a) => isAuxiliaryAttribute(a) ? 'attr-aux' : null,
    });
    table.setItems(filtered);

    // MB-22: right-click context menu on attribute rows
    wrapper.addEventListener('contextmenu', (evt) => {
        const row = (evt.target as HTMLElement).closest<HTMLElement>('.data-table-row');
        if (!row) return;
        evt.preventDefault();
        const logicalName = row.dataset['id'] ?? '';
        const attr = filtered.find(a => a.logicalName === logicalName);
        if (!attr) return;
        showContextMenu(evt.clientX, evt.clientY, [
            {
                label: 'Copy Schema Name',
                action: () => vscode.postMessage({ command: 'copyToClipboard', text: attr.schemaName ?? attr.logicalName }),
            },
            {
                label: 'Copy Logical Name',
                action: () => vscode.postMessage({ command: 'copyToClipboard', text: attr.logicalName }),
            },
        ]);
    });
}

// ── MB-05: Properties detail panel ──
function showAttributePropertiesPanel(attr: MetadataAttributeDto, container: HTMLElement): void {
    container.querySelector('.attr-properties-panel')?.remove();

    const panel = document.createElement('div');
    panel.className = 'attr-properties-panel';

    const title = document.createElement('div');
    title.className = 'prop-panel-title';
    title.textContent = attr.displayName || attr.logicalName;
    panel.appendChild(title);

    const closeBtn = document.createElement('button');
    closeBtn.className = 'prop-panel-close';
    closeBtn.textContent = '\u00D7';
    closeBtn.title = 'Close';
    closeBtn.addEventListener('click', () => panel.remove());
    title.appendChild(closeBtn);

    // #1369: render the complete attribute metadata, grouped for readability.
    // Booleans render Yes/No including false (false is information); null/undefined
    // rows are omitted (not applicable, or a bundled CLI older than the RPC widening).
    const fmt = (v: string | number | boolean | null | undefined): string | null => {
        if (v === null || v === undefined) return null;
        if (typeof v === 'boolean') return v ? 'Yes' : 'No';
        const s = String(v);
        return s.length > 0 ? s : null;
    };
    const fmtDate = (v: string | null | undefined): string | null => {
        if (!v) return null;
        const d = new Date(v);
        return isNaN(d.getTime()) ? v : d.toLocaleString();
    };
    const SOURCE_TYPE_LABELS: Record<number, string> = { 0: '0 (Simple)', 1: '1 (Calculated)', 2: '2 (Rollup)' };
    const sourceType = attr.sourceType !== null && attr.sourceType !== undefined
        ? (SOURCE_TYPE_LABELS[attr.sourceType] ?? String(attr.sourceType))
        : null;

    const sections: [string, [string, string | null][]][] = [
        ['General', [
            ['Display Name', fmt(attr.displayName)],
            ['Logical Name', fmt(attr.logicalName)],
            ['Schema Name', fmt(attr.schemaName)],
            ['Attribute Of', fmt(attr.attributeOf)],
            ['Type', fmt(attr.attributeType)],
            ['Type Name', fmt(attr.attributeTypeName)],
            ['Required Level', attr.requiredLevel ? requiredLevelText(attr.requiredLevel) : null],
            ['Source Type', sourceType],
            ['Description', fmt(attr.description)],
        ]],
        ['Flags', [
            ['Is Custom', fmt(attr.isCustomAttribute)],
            ['Is Managed', fmt(attr.isManaged)],
            ['Is Primary Id', fmt(attr.isPrimaryId)],
            ['Is Primary Name', fmt(attr.isPrimaryName)],
            ['Is Logical', fmt(attr.isLogical)],
            ['Is Audit Enabled', fmt(attr.isAuditEnabled)],
            ['Is Customizable', fmt(attr.isCustomizable)],
            ['Is Renameable', fmt(attr.isRenameable)],
        ]],
        ['Behavior', [
            ['Valid For Create', fmt(attr.isValidForCreate)],
            ['Valid For Update', fmt(attr.isValidForUpdate)],
            ['Valid For Read', fmt(attr.isValidForRead)],
            ['Valid For Form', fmt(attr.isValidForForm)],
            ['Valid For Grid', fmt(attr.isValidForGrid)],
            ['Valid For Advanced Find', fmt(attr.isValidForAdvancedFind)],
            ['Searchable', fmt(attr.isSearchable)],
            ['Filterable', fmt(attr.isFilterable)],
            ['Sortable', fmt(attr.isSortable)],
            ['Retrievable', fmt(attr.isRetrievable)],
        ]],
        ['Security', [
            ['Is Secured', fmt(attr.isSecured)],
            ['Can Be Secured For Read', fmt(attr.canBeSecuredForRead)],
            ['Can Be Secured For Create', fmt(attr.canBeSecuredForCreate)],
            ['Can Be Secured For Update', fmt(attr.canBeSecuredForUpdate)],
        ]],
        ['Type Details', [
            ['Max Length', fmt(attr.maxLength)],
            ['Precision', fmt(attr.precision)],
            ['Min Value', fmt(attr.minValue)],
            ['Max Value', fmt(attr.maxValue)],
            ['Format', fmt(attr.format)],
            ['Date/Time Behavior', fmt(attr.dateTimeBehavior)],
            ['Auto Number Format', fmt(attr.autoNumberFormat)],
            ['Formula Definition', fmt(attr.formulaDefinition)],
            ['Targets', attr.targets && attr.targets.length > 0 ? attr.targets.join(', ') : null],
            ['Option Set Name', fmt(attr.optionSetName)],
            ['Is Global Option Set', attr.optionSetName ? fmt(attr.isGlobalOptionSet) : null],
            // Show an explicit 0 for a present-but-empty option set (real metadata);
            // only omit when options is absent entirely (non-choice attribute).
            ['Option Count', attr.options ? String(attr.options.length) : null],
        ]],
        ['System', [
            ['Metadata Id', fmt(attr.metadataId)],
            ['Column Number', fmt(attr.columnNumber)],
            ['External Name', fmt(attr.externalName)],
            ['Introduced Version', fmt(attr.introducedVersion)],
            ['Deprecated Version', fmt(attr.deprecatedVersion)],
            ['Created On', fmtDate(attr.createdOn)],
            ['Modified On', fmtDate(attr.modifiedOn)],
        ]],
    ];

    for (const [sectionTitle, rows] of sections) {
        const visible = rows.filter((r): r is [string, string] => r[1] !== null);
        if (visible.length === 0) continue;

        const header = document.createElement('div');
        header.className = 'prop-section-header';
        header.textContent = sectionTitle;
        panel.appendChild(header);

        const table = document.createElement('table');
        table.className = 'prop-panel-table';
        for (const [label, value] of visible) {
            const tr = document.createElement('tr');
            const labelTd = document.createElement('td');
            labelTd.className = 'prop-label';
            labelTd.textContent = label;
            tr.appendChild(labelTd);

            const valueTd = document.createElement('td');
            valueTd.className = 'prop-value';
            valueTd.textContent = value;
            tr.appendChild(valueTd);

            table.appendChild(tr);
        }
        panel.appendChild(table);
    }

    // Show options table if present
    if (attr.options && attr.options.length > 0) {
        const optHeader = document.createElement('div');
        optHeader.className = 'prop-section-header';
        optHeader.textContent = 'Options';
        panel.appendChild(optHeader);

        const optTable = document.createElement('table');
        optTable.className = 'prop-panel-table';

        const headerRow = document.createElement('tr');
        for (const h of ['Value', 'Label', 'Color']) {
            const th = document.createElement('th');
            th.textContent = h;
            headerRow.appendChild(th);
        }
        optTable.appendChild(headerRow);

        for (const opt of attr.options) {
            const row = document.createElement('tr');

            const valTd = document.createElement('td');
            valTd.textContent = String(opt.value);
            row.appendChild(valTd);

            const labelTd2 = document.createElement('td');
            labelTd2.textContent = opt.label;
            row.appendChild(labelTd2);

            const colorTd = document.createElement('td');
            if (opt.color && /^#[0-9a-fA-F]{3,8}$/.test(opt.color)) {
                const swatch = document.createElement('span');
                swatch.className = 'color-swatch';
                swatch.style.backgroundColor = opt.color;
                colorTd.appendChild(swatch);
                colorTd.appendChild(document.createTextNode(opt.color));
            } else {
                colorTd.textContent = '\u2014';
            }
            row.appendChild(colorTd);

            optTable.appendChild(row);
        }
        panel.appendChild(optTable);
    }

    container.appendChild(panel);
}

// ── Configuration tab ──
function renderConfigTab(): void {
    if (!currentEntity) return;
    tabContent.innerHTML = '';

    const wrapper = document.createElement('div');
    wrapper.className = 'config-grid-wrapper';

    const sections: { title: string; rows: [string, string][] }[] = [
        {
            title: 'Identity',
            rows: [
                ['Schema Name', currentEntity.schemaName || '\u2014'],
                ['Primary Id Column', currentEntity.primaryIdAttribute ?? '\u2014'],
                ['Primary Name Column', currentEntity.primaryNameAttribute ?? '\u2014'],
                ['Entity Set Name', currentEntity.entitySetName ?? '\u2014'],
                ['Ownership', currentEntity.ownershipType ?? '\u2014'],
                ['Object Type Code', String(currentEntity.objectTypeCode ?? '\u2014')],
                ['Plural Name', currentEntity.pluralName ?? '\u2014'],
                ['Logical Collection Name', currentEntity.logicalCollectionName ?? '\u2014'],
                ['Primary Image Attribute', currentEntity.primaryImageAttribute ?? '\u2014'],
            ],
        },
        {
            title: 'Features',
            rows: [
                ['Quick Create Enabled', yesNo(currentEntity.isQuickCreateEnabled)],
                ['Duplicate Detection Enabled', yesNo(currentEntity.isDuplicateDetectionEnabled)],
                ['Valid for Queue', yesNo(currentEntity.isValidForQueue)],
                ['Valid for Advanced Find', yesNo(currentEntity.isValidForAdvancedFind)],
                ['Business Process Enabled', yesNo(currentEntity.isBusinessProcessEnabled)],
            ],
        },
        {
            title: 'Auditing & Tracking',
            rows: [
                ['Audit Enabled', yesNo(currentEntity.isAuditEnabled)],
                ['Change Tracking Enabled', yesNo(currentEntity.changeTrackingEnabled)],
            ],
        },
        {
            title: 'Relationships',
            rows: [
                ['Has Notes', yesNo(currentEntity.hasNotes)],
                ['Has Activities', yesNo(currentEntity.hasActivities)],
                ['Is Activity Party', yesNo(currentEntity.isActivityParty)],
                ['Is Intersect', yesNo(currentEntity.isIntersect)],
            ],
        },
    ];

    for (const section of sections) {
        const header = document.createElement('div');
        header.className = 'prop-section-header';
        header.textContent = section.title;
        wrapper.appendChild(header);

        const table = document.createElement('table');
        table.className = 'prop-panel-table';
        for (const [label, value] of section.rows) {
            const tr = document.createElement('tr');
            const labelTd = document.createElement('td');
            labelTd.className = 'prop-label';
            labelTd.textContent = label;
            tr.appendChild(labelTd);
            const valueTd = document.createElement('td');
            valueTd.className = 'prop-value';
            valueTd.textContent = value;
            tr.appendChild(valueTd);
            table.appendChild(tr);
        }
        wrapper.appendChild(table);
    }

    tabContent.appendChild(wrapper);
}

// ── Cascade rules, for 1:N and N:1 ──
type CascadeRules = Pick<MetadataRelationshipDto,
    'cascadeDelete' | 'cascadeAssign' | 'cascadeShare' | 'cascadeUnshare' | 'cascadeReparent' | 'cascadeMerge'>;

const CASCADE_COLUMNS = (['Delete', 'Assign', 'Share', 'Unshare', 'Reparent', 'Merge'] as const).map(action => ({
    key: `cascade${action}`,
    label: `Cascade ${action}`,
    render: (row: { cascade: CascadeRules }) => escapeHtml(row.cascade[`cascade${action}`] ?? '\u2014'),
    className: '120px',
}));

// ── 1:N Relationships tab ──
function renderOneToManyTab(): void {
    if (!currentEntity) return;
    tabContent.innerHTML = '';

    const searchBar = buildTabSearchBar('1n', 'Search 1:N relationships...', () => {
        renderOneToManyTable(tabContent);
    });
    tabContent.appendChild(searchBar);
    renderOneToManyTable(tabContent);
}

interface OneToManyRow {
    schemaName: string;
    referencingEntity: string;
    referencingAttribute: string;
    cascade: CascadeRules;
}

function getFiltered1N(): OneToManyRow[] {
    if (!currentEntity) return [];
    const rows: OneToManyRow[] = currentEntity.oneToManyRelationships.map(rel => ({
        schemaName: rel.schemaName,
        referencingEntity: rel.referencingEntity ?? '\u2014',
        referencingAttribute: rel.referencingAttribute ?? '\u2014',
        cascade: rel,
    }));

    const term = (tabSearchTerms['1n'] ?? '').toLowerCase().trim();
    if (!term) return rows;
    return rows.filter(r =>
        r.schemaName.toLowerCase().includes(term) ||
        r.referencingEntity.toLowerCase().includes(term) ||
        r.referencingAttribute.toLowerCase().includes(term)
    );
}

function renderOneToManyTable(container: HTMLElement): void {
    container.querySelector('.rel-table-wrapper')?.remove();
    const wrapper = document.createElement('div');
    wrapper.className = 'rel-table-wrapper';
    container.appendChild(wrapper);

    const rows = getFiltered1N();
    const table = new DataTable<OneToManyRow>({
        container: wrapper,
        columns: [
            { key: 'schemaName', label: 'Schema Name', render: (r) => escapeHtml(r.schemaName) },
            {
                key: 'referencingEntity', label: 'Related Entity',
                // MB-09: clickable related entity
                render: (r) => r.referencingEntity !== '\u2014'
                    ? `<span class="entity-link" data-entity="${escapeHtml(r.referencingEntity)}">${escapeHtml(r.referencingEntity)}</span>`
                    : '\u2014',
            },
            { key: 'referencingAttribute', label: 'Referencing Attribute', render: (r) => escapeHtml(r.referencingAttribute) },
            ...CASCADE_COLUMNS,
        ],
        tableClass: 'data-table cascade-table',
        getRowId: (r) => r.schemaName,
        defaultSortKey: 'schemaName',
        defaultSortDirection: 'asc',
        emptyMessage: 'No 1:N relationships',
    });
    table.setItems(rows);

    // Wire entity link clicks (MB-09)
    wireRelationshipEntityLinks(wrapper);
}

// ── N:1 Relationships tab ──
function renderManyToOneTab(): void {
    if (!currentEntity) return;
    tabContent.innerHTML = '';

    const searchBar = buildTabSearchBar('n1', 'Search N:1 relationships...', () => {
        renderManyToOneTable(tabContent);
    });
    tabContent.appendChild(searchBar);
    renderManyToOneTable(tabContent);
}

interface ManyToOneRow {
    schemaName: string;
    referencedEntity: string;
    referencingAttribute: string;
    cascade: CascadeRules;
}

function getFilteredN1(): ManyToOneRow[] {
    if (!currentEntity) return [];
    const rows: ManyToOneRow[] = currentEntity.manyToOneRelationships.map(rel => ({
        schemaName: rel.schemaName,
        referencedEntity: rel.referencedEntity ?? '\u2014',
        referencingAttribute: rel.referencingAttribute ?? '\u2014',
        cascade: rel,
    }));

    const term = (tabSearchTerms['n1'] ?? '').toLowerCase().trim();
    if (!term) return rows;
    return rows.filter(r =>
        r.schemaName.toLowerCase().includes(term) ||
        r.referencedEntity.toLowerCase().includes(term) ||
        r.referencingAttribute.toLowerCase().includes(term)
    );
}

function renderManyToOneTable(container: HTMLElement): void {
    container.querySelector('.rel-table-wrapper')?.remove();
    const wrapper = document.createElement('div');
    wrapper.className = 'rel-table-wrapper';
    container.appendChild(wrapper);

    const rows = getFilteredN1();
    const table = new DataTable<ManyToOneRow>({
        container: wrapper,
        columns: [
            { key: 'schemaName', label: 'Schema Name', render: (r) => escapeHtml(r.schemaName) },
            {
                key: 'referencedEntity', label: 'Referenced Entity',
                render: (r) => r.referencedEntity !== '\u2014'
                    ? `<span class="entity-link" data-entity="${escapeHtml(r.referencedEntity)}">${escapeHtml(r.referencedEntity)}</span>`
                    : '\u2014',
            },
            { key: 'referencingAttribute', label: 'Referencing Attribute', render: (r) => escapeHtml(r.referencingAttribute) },
            ...CASCADE_COLUMNS,
        ],
        tableClass: 'data-table cascade-table',
        getRowId: (r) => r.schemaName,
        defaultSortKey: 'schemaName',
        defaultSortDirection: 'asc',
        emptyMessage: 'No N:1 relationships',
    });
    table.setItems(rows);

    wireRelationshipEntityLinks(wrapper);
}

// ── N:N Relationships tab ──
function renderManyToManyTab(): void {
    if (!currentEntity) return;
    tabContent.innerHTML = '';

    const searchBar = buildTabSearchBar('nn', 'Search N:N relationships...', () => {
        renderManyToManyTable(tabContent);
    });
    tabContent.appendChild(searchBar);
    renderManyToManyTable(tabContent);
}

interface ManyToManyRow {
    schemaName: string;
    relatedEntity: string;
    intersectEntity: string;
    entity1Attribute: string;
    entity2Attribute: string;
}

function getFilteredNN(): ManyToManyRow[] {
    if (!currentEntity) return [];
    const rows: ManyToManyRow[] = currentEntity.manyToManyRelationships.map(rel => {
        const related = rel.entity1LogicalName === currentEntity!.logicalName
            ? rel.entity2LogicalName
            : rel.entity1LogicalName;
        return {
            schemaName: rel.schemaName,
            relatedEntity: related ?? '\u2014',
            intersectEntity: rel.intersectEntityName ?? '\u2014',
            entity1Attribute: rel.entity1IntersectAttribute ?? '\u2014',
            entity2Attribute: rel.entity2IntersectAttribute ?? '\u2014',
        };
    });

    const term = (tabSearchTerms['nn'] ?? '').toLowerCase().trim();
    if (!term) return rows;
    return rows.filter(r =>
        r.schemaName.toLowerCase().includes(term) ||
        r.relatedEntity.toLowerCase().includes(term) ||
        r.intersectEntity.toLowerCase().includes(term)
    );
}

function renderManyToManyTable(container: HTMLElement): void {
    container.querySelector('.rel-table-wrapper')?.remove();
    const wrapper = document.createElement('div');
    wrapper.className = 'rel-table-wrapper';
    container.appendChild(wrapper);

    const rows = getFilteredNN();
    const table = new DataTable<ManyToManyRow>({
        container: wrapper,
        columns: [
            { key: 'schemaName', label: 'Schema Name', render: (r) => escapeHtml(r.schemaName) },
            {
                key: 'relatedEntity', label: 'Related Entity',
                render: (r) => r.relatedEntity !== '\u2014'
                    ? `<span class="entity-link" data-entity="${escapeHtml(r.relatedEntity)}">${escapeHtml(r.relatedEntity)}</span>`
                    : '\u2014',
            },
            { key: 'intersectEntity', label: 'Intersect Entity', render: (r) => escapeHtml(r.intersectEntity) },
            { key: 'entity1Attribute', label: 'Entity1 Attribute', render: (r) => escapeHtml(r.entity1Attribute) },
            { key: 'entity2Attribute', label: 'Entity2 Attribute', render: (r) => escapeHtml(r.entity2Attribute) },
        ],
        getRowId: (r) => r.schemaName,
        defaultSortKey: 'schemaName',
        defaultSortDirection: 'asc',
        emptyMessage: 'No N:N relationships',
    });
    table.setItems(rows);

    wireRelationshipEntityLinks(wrapper);
}

// MB-09: wire clicks on entity-link spans to navigate to the entity
function wireRelationshipEntityLinks(container: HTMLElement): void {
    container.addEventListener('click', (evt) => {
        const target = evt.target as HTMLElement;
        if (target.classList.contains('entity-link')) {
            const entityName = target.getAttribute('data-entity');
            if (entityName) {
                // Select the entity in the list and load its detail
                selectEntityByName(entityName);
            }
        }
    });
}

/** Selects a table that another panel asked for. A search or filter that hides it is taken away. */
function showTable(logicalName: string): void {
    if (!allEntities.some(e => e.logicalName === logicalName)) {
        // A many-to-many table is not in the list by default, but its details can be read all the same.
        vscode.postMessage({ command: 'selectEntity', logicalName });
        return;
    }
    if (!filteredEntities.some(e => e.logicalName === logicalName)) {
        entitySearchEl.value = '';
        hideSystem = hideSystemToggle.checked = false;
        applyFilter();
    }
    selectEntityByName(logicalName);
}

function selectEntityByName(logicalName: string): void {
    const entity = allEntities.find(e => e.logicalName === logicalName);
    if (!entity) return;

    selectedEntityName = logicalName;
    selectedChoiceName = null;
    currentGlobalChoice = null;

    // Update selection in list
    entityListEl.querySelectorAll<HTMLElement>('.entity-row.selected, .choice-row.selected')
        .forEach(r => r.classList.remove('selected'));
    const row = entityListEl.querySelector<HTMLElement>(`.entity-row[data-name="${CSS.escape(logicalName)}"]`);
    if (row) {
        row.classList.add('selected');
        row.scrollIntoView({ block: 'nearest' });
    }

    vscode.postMessage({ command: 'selectEntity', logicalName });
}

// ── Keys tab ──
interface KeyRow {
    displayName: string;
    schemaName: string;
    keyAttributes: string;
    indexStatus: string;
}

function renderKeysTab(): void {
    if (!currentEntity) return;
    tabContent.innerHTML = '';

    const searchBar = buildTabSearchBar('keys', 'Search keys...', () => {
        renderKeysTable(tabContent);
    });
    tabContent.appendChild(searchBar);
    renderKeysTable(tabContent);
}

function renderKeysTable(container: HTMLElement): void {
    container.querySelector('.keys-table-wrapper')?.remove();
    const wrapper = document.createElement('div');
    wrapper.className = 'keys-table-wrapper';
    container.appendChild(wrapper);

    const term = (tabSearchTerms['keys'] ?? '').toLowerCase().trim();
    let rows: KeyRow[] = currentEntity!.keys.map(k => ({
        displayName: k.displayName ?? '\u2014',
        schemaName: k.schemaName,
        keyAttributes: k.keyAttributes.join(', '),
        indexStatus: k.entityKeyIndexStatus ?? '\u2014',
    }));

    if (term) {
        rows = rows.filter(r =>
            r.displayName.toLowerCase().includes(term) ||
            r.schemaName.toLowerCase().includes(term) ||
            r.keyAttributes.toLowerCase().includes(term)
        );
    }

    const table = new DataTable<KeyRow>({
        container: wrapper,
        columns: [
            { key: 'displayName', label: 'Display Name', render: (k) => escapeHtml(k.displayName) },
            { key: 'schemaName', label: 'Schema Name', render: (k) => escapeHtml(k.schemaName) },
            { key: 'keyAttributes', label: 'Key Attributes', render: (k) => escapeHtml(k.keyAttributes) },
            { key: 'indexStatus', label: 'Index Status', render: (k) => escapeHtml(k.indexStatus) },
        ],
        getRowId: (k) => k.schemaName,
        defaultSortKey: 'schemaName',
        defaultSortDirection: 'asc',
        emptyMessage: 'No alternate keys',
    });
    table.setItems(rows);
}

// ── Privileges tab ──
interface PrivilegeRow {
    name: string;
    privilegeType: string;
    canBeLocal: boolean;
    canBeDeep: boolean;
    canBeGlobal: boolean;
    canBeBasic: boolean;
}

function renderPrivilegesTab(): void {
    if (!currentEntity) return;
    tabContent.innerHTML = '';

    const searchBar = buildTabSearchBar('privileges', 'Search privileges...', () => {
        renderPrivilegesTable(tabContent);
    });
    tabContent.appendChild(searchBar);
    renderPrivilegesTable(tabContent);
}

function renderPrivilegesTable(container: HTMLElement): void {
    container.querySelector('.priv-table-wrapper')?.remove();
    const wrapper = document.createElement('div');
    wrapper.className = 'priv-table-wrapper';
    container.appendChild(wrapper);

    const term = (tabSearchTerms['privileges'] ?? '').toLowerCase().trim();
    let rows: PrivilegeRow[] = currentEntity!.privileges.map(p => ({
        name: p.name,
        privilegeType: p.privilegeType,
        canBeLocal: p.canBeLocal,
        canBeDeep: p.canBeDeep,
        canBeGlobal: p.canBeGlobal,
        canBeBasic: p.canBeBasic,
    }));

    if (term) {
        rows = rows.filter(r =>
            r.name.toLowerCase().includes(term) ||
            r.privilegeType.toLowerCase().includes(term)
        );
    }

    const table = new DataTable<PrivilegeRow>({
        container: wrapper,
        columns: [
            { key: 'name', label: 'Name', render: (p) => escapeHtml(p.name) },
            { key: 'privilegeType', label: 'Type', render: (p) => escapeHtml(p.privilegeType) },
            { key: 'canBeLocal', label: 'Local', render: (p) => yesNo(p.canBeLocal) },
            { key: 'canBeDeep', label: 'Deep', render: (p) => yesNo(p.canBeDeep) },
            { key: 'canBeGlobal', label: 'Global', render: (p) => yesNo(p.canBeGlobal) },
            { key: 'canBeBasic', label: 'Basic', render: (p) => yesNo(p.canBeBasic) },
        ],
        getRowId: (p) => p.name,
        defaultSortKey: 'name',
        defaultSortDirection: 'asc',
        emptyMessage: 'No privileges',
    });
    table.setItems(rows);
}

// ── Choices tab (entity-level) ──
function renderChoicesTab(): void {
    if (!currentEntity) return;
    tabContent.innerHTML = '';

    const searchBar = buildTabSearchBar('choices', 'Search choices...', () => {
        renderChoicesContent(tabContent);
    });
    tabContent.appendChild(searchBar);
    renderChoicesContent(tabContent);
}

function renderChoicesContent(container: HTMLElement): void {
    container.querySelector('.choices-content')?.remove();
    const wrapper = document.createElement('div');
    wrapper.className = 'choices-content';
    container.appendChild(wrapper);

    const term = (tabSearchTerms['choices'] ?? '').toLowerCase().trim();

    // Entity Choices: attributes with local option sets
    let entityChoiceAttrs = currentEntity!.attributes.filter(
        a => a.options && a.options.length > 0 && !a.isGlobalOptionSet
    );
    if (term) {
        entityChoiceAttrs = entityChoiceAttrs.filter(a =>
            a.logicalName.toLowerCase().includes(term) ||
            (a.optionSetName ?? '').toLowerCase().includes(term)
        );
    }

    // Global Option Sets
    let globalOptionSets = currentEntity!.globalOptionSets ?? [];
    if (term) {
        globalOptionSets = globalOptionSets.filter(os =>
            os.name.toLowerCase().includes(term) ||
            (os.displayName ?? '').toLowerCase().includes(term)
        );
    }

    // -- Entity Choices section --
    const entitySection = document.createElement('div');
    entitySection.className = 'choices-section';

    const entityHeader = document.createElement('div');
    entityHeader.className = 'choices-section-header';
    entityHeader.textContent = 'Entity Choices';
    entitySection.appendChild(entityHeader);

    // Attach the section before populating its table: DataTable measures its
    // viewport at setItems() time, and a detached container measures 0 (#1367).
    wrapper.appendChild(entitySection);

    if (entityChoiceAttrs.length === 0) {
        const empty = document.createElement('div');
        empty.className = 'empty-state';
        empty.textContent = 'No entity-level choice attributes';
        entitySection.appendChild(empty);
    } else {
        const tableContainer = document.createElement('div');
        entitySection.appendChild(tableContainer);

        const table = new DataTable<MetadataAttributeDto>({
            container: tableContainer,
            columns: [
                { key: 'logicalName', label: 'Attribute', render: (a) => escapeHtml(a.logicalName) },
                { key: 'optionSetName', label: 'Option Set Name', render: (a) => escapeHtml(a.optionSetName ?? '\u2014') },
                { key: 'optionsCount', label: 'Values Count', render: (a) => escapeHtml(String(a.options?.length ?? 0)) },
            ],
            getRowId: (a) => a.logicalName,
            onRowClick: (a) => toggleOptionValues(a.logicalName, a.options ?? [], tableContainer),
            defaultSortKey: 'logicalName',
            defaultSortDirection: 'asc',
            emptyMessage: 'No entity choices',
            // Short list inside the tab's outer scroll page, and rows inject
            // expansion sub-tables \u2014 both rule out virtualization (#1367).
            virtualize: false,
        });
        table.setItems(entityChoiceAttrs);
    }

    // -- Global Option Sets section --
    const globalSection = document.createElement('div');
    globalSection.className = 'choices-section';

    const globalHeader = document.createElement('div');
    globalHeader.className = 'choices-section-header';
    globalHeader.textContent = 'Global Option Sets';
    globalSection.appendChild(globalHeader);

    // Attach before populating (see entity section note, #1367).
    wrapper.appendChild(globalSection);

    if (globalOptionSets.length === 0) {
        const empty = document.createElement('div');
        empty.className = 'empty-state';
        empty.textContent = 'No global option sets';
        globalSection.appendChild(empty);
    } else {
        interface GlobalOptionSetRow {
            name: string;
            displayName: string;
            optionSetType: string;
            valuesCount: number;
            options: { value: number; label: string; color: string | null; description: string | null }[];
        }

        const globalRows: GlobalOptionSetRow[] = globalOptionSets.map(os => ({
            name: os.name,
            displayName: os.displayName ?? '\u2014',
            optionSetType: os.optionSetType,
            valuesCount: os.options.length,
            options: os.options,
        }));

        const globalTableContainer = document.createElement('div');
        globalSection.appendChild(globalTableContainer);

        const globalTable = new DataTable<GlobalOptionSetRow>({
            container: globalTableContainer,
            columns: [
                { key: 'name', label: 'Name', render: (o) => escapeHtml(o.name) },
                { key: 'displayName', label: 'Display Name', render: (o) => escapeHtml(o.displayName) },
                { key: 'optionSetType', label: 'Type', render: (o) => escapeHtml(o.optionSetType) },
                { key: 'valuesCount', label: 'Values Count', render: (o) => escapeHtml(String(o.valuesCount)) },
            ],
            getRowId: (o) => o.name,
            onRowClick: (o) => toggleOptionValues(o.name, o.options, globalTableContainer),
            defaultSortKey: 'name',
            defaultSortDirection: 'asc',
            emptyMessage: 'No global option sets',
            virtualize: false,
        });
        globalTable.setItems(globalRows);
    }
}

/** Toggle visibility of option values sub-table for a choice row. */
function toggleOptionValues(
    key: string,
    options: { value: number; label: string; color: string | null; description: string | null }[],
    container: HTMLElement,
): void {
    const existingId = 'option-values-' + CSS.escape(key);
    const existing = container.querySelector<HTMLElement>('#' + existingId);
    if (existing) {
        existing.classList.toggle('expanded');
        return;
    }

    // Find the clicked row to insert the sub-table after it
    const selectedRow = container.querySelector<HTMLElement>('.data-table-row.selected');
    if (!selectedRow) return;

    const tr = document.createElement('tr');
    tr.id = 'option-values-' + key;
    tr.className = 'option-values-row expanded';
    const td = document.createElement('td');
    // Span exactly the parent table's column count. Under table-layout:fixed an
    // oversized colspan (the old 99) inflates the layout to that many columns,
    // collapsing the real ones to slivers (#1367). Use the parent table's own
    // <thead> only — a container-wide `thead th` query would also count headers
    // from already-expanded option sub-tables and re-inflate the span.
    const parentTable = selectedRow.closest('table');
    td.colSpan = Math.max(1, parentTable?.tHead?.querySelectorAll('th').length ?? 1);

    if (options.length === 0) {
        td.textContent = 'No option values';
    } else {
        const subTable = document.createElement('table');
        subTable.className = 'data-table option-values-table';

        const thead = document.createElement('thead');
        const headerRow = document.createElement('tr');
        for (const label of ['Value', 'Label', 'Color', 'Description']) {
            const th = document.createElement('th');
            th.textContent = label;
            headerRow.appendChild(th);
        }
        thead.appendChild(headerRow);
        subTable.appendChild(thead);

        const tbody = document.createElement('tbody');
        for (const opt of options) {
            const row = document.createElement('tr');

            const valTd = document.createElement('td');
            valTd.textContent = String(opt.value);
            row.appendChild(valTd);

            const labelTd = document.createElement('td');
            labelTd.textContent = opt.label;
            row.appendChild(labelTd);

            const colorTd = document.createElement('td');
            if (opt.color && /^#[0-9a-fA-F]{3,8}$/.test(opt.color)) {
                const swatch = document.createElement('span');
                swatch.className = 'color-swatch';
                swatch.style.backgroundColor = opt.color;
                colorTd.appendChild(swatch);
                const colorText = document.createTextNode(opt.color);
                colorTd.appendChild(colorText);
            } else {
                colorTd.textContent = '\u2014';
            }
            row.appendChild(colorTd);

            const descTd = document.createElement('td');
            descTd.textContent = opt.description ?? '\u2014';
            row.appendChild(descTd);

            tbody.appendChild(row);
        }
        subTable.appendChild(tbody);
        td.appendChild(subTable);
    }

    tr.appendChild(td);
    // Insert after the selected row in the table body
    if (selectedRow.nextSibling) {
        selectedRow.parentNode!.insertBefore(tr, selectedRow.nextSibling);
    } else {
        selectedRow.parentNode!.appendChild(tr);
    }
}

// ── Global Choice detail tab ──
function renderGlobalChoiceDetailTab(): void {
    if (!currentGlobalChoice) return;
    tabContent.innerHTML = '';

    const searchBar = buildTabSearchBar('choice-detail', 'Search options...', () => {
        renderGlobalChoiceOptionsTable(tabContent);
    });
    tabContent.appendChild(searchBar);
    renderGlobalChoiceOptionsTable(tabContent);
}

interface OptionValueRow {
    value: number;
    label: string;
    color: string;
    description: string;
}

function renderGlobalChoiceOptionsTable(container: HTMLElement): void {
    container.querySelector('.choice-detail-wrapper')?.remove();

    const wrapper = document.createElement('div');
    wrapper.className = 'choice-detail-wrapper';

    // Summary info
    const summary = document.createElement('div');
    summary.className = 'choice-summary';
    const props: [string, string][] = [
        ['Display Name', currentGlobalChoice!.displayName || '\u2014'],
        ['Name', currentGlobalChoice!.name],
        ['Type', currentGlobalChoice!.optionSetType],
        ['Description', currentGlobalChoice!.description || '\u2014'],
        ['Options', String(currentGlobalChoice!.options.length)],
        ['Is Global', 'Yes'],
        ['Is Custom', currentGlobalChoice!.isCustomOptionSet ? 'Yes' : 'No'],
        ['Is Managed', currentGlobalChoice!.isManaged ? 'Yes' : 'No'],
    ];
    for (const [label, value] of props) {
        const row = document.createElement('div');
        row.className = 'choice-summary-row';
        const lbl = document.createElement('span');
        lbl.className = 'choice-summary-label';
        lbl.textContent = label + ': ';
        const val = document.createElement('span');
        val.textContent = value;
        row.appendChild(lbl);
        row.appendChild(val);
        summary.appendChild(row);
    }
    wrapper.appendChild(summary);

    const term = (tabSearchTerms['choice-detail'] ?? '').toLowerCase().trim();
    let rows: OptionValueRow[] = currentGlobalChoice!.options.map(o => ({
        value: o.value,
        label: o.label,
        color: o.color ?? '\u2014',
        description: o.description ?? '\u2014',
    }));

    if (term) {
        rows = rows.filter(r =>
            String(r.value).includes(term) ||
            r.label.toLowerCase().includes(term)
        );
    }

    const tableContainer = document.createElement('div');
    tableContainer.className = 'choice-table-container';
    wrapper.appendChild(tableContainer);

    const table = new DataTable<OptionValueRow>({
        container: tableContainer,
        columns: [
            { key: 'value', label: 'Value', render: (o) => escapeHtml(String(o.value)) },
            { key: 'label', label: 'Label', render: (o) => escapeHtml(o.label) },
            {
                key: 'color', label: 'Color',
                render: (o) => {
                    if (o.color !== '\u2014' && /^#[0-9a-fA-F]{3,8}$/.test(o.color)) {
                        return `<span class="color-swatch" style="background-color:${escapeHtml(o.color)}"></span>${escapeHtml(o.color)}`;
                    }
                    return '\u2014';
                },
            },
            { key: 'description', label: 'Description', render: (o) => escapeHtml(o.description) },
        ],
        getRowId: (o) => String(o.value),
        defaultSortKey: 'value',
        defaultSortDirection: 'asc',
        emptyMessage: 'No options',
    });
    table.setItems(rows);

    container.appendChild(wrapper);
}

// ── Environment change ──
/** Drops everything the page holds of the previous environment. */
function forgetEnvironment(): void {
    listLoaded = false;
    allEntities = [];
    filteredEntities = [];
    allGlobalChoices = [];
    filteredGlobalChoices = [];
    globalChoicesError = undefined;
    intersectHiddenCount = 0;
    filterCount.textContent = '';
    selectedEntityName = null;
    selectedChoiceName = null;
    currentEntity = null;
    currentGlobalChoice = null;
    activeTab = 'config';
    for (const tab of Object.keys(tabSearchTerms)) delete tabSearchTerms[tab];
    tabBar.innerHTML = '';
    updateBreadcrumb();
    document.querySelector('.context-menu')?.remove();
}

/** After the list was loaded again: gets what is selected again too, or lets go of a table that is gone. */
function reloadSelection(): void {
    detailReplaced = false;
    if (selectedChoiceName) {
        vscode.postMessage({ command: 'selectGlobalChoice', name: selectedChoiceName });
    } else if (selectedEntityName && allEntities.some(e => e.logicalName === selectedEntityName)) {
        vscode.postMessage({ command: 'selectEntity', logicalName: selectedEntityName });
    } else {
        selectedEntityName = null;
        currentEntity = null;
        currentGlobalChoice = null;
        tabBar.innerHTML = '';
        updateBreadcrumb();
        renderTabContent();
    }
}

// ── Message handling ──
onHostMessage<MetadataBrowserPanelHostToWebview>(msg => {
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
        case 'entitiesLoaded':
            (refreshBtn as HTMLButtonElement).disabled = false;
            refreshBtn.textContent = 'Refresh';
            listLoaded = true;
            allEntities = msg.entities;
            intersectHiddenCount = msg.intersectHiddenCount;
            entitySearchEl.value = '';
            applyFilter();
            if (detailReplaced) reloadSelection();
            {
                const reconnectBanner = document.getElementById('reconnect-banner');
                if (reconnectBanner) reconnectBanner.style.display = 'none';
            }
            break;
        case 'openedFrom':
            showBackLink(msg.label, () => vscode.postMessage({ command: 'goBack' }));
            break;
        case 'showTable':
            showTable(msg.logicalName);
            break;
        case 'globalChoicesLoaded':
            listLoaded = true;
            allGlobalChoices = msg.choices;
            globalChoicesError = msg.error;
            applyFilter();
            break;
        case 'entityDetailLoading':
            detailReplaced = false;
            tabContent.innerHTML = '';
            {
                const loadingDiv = document.createElement('div');
                loadingDiv.className = 'loading-state';
                const spinner = document.createElement('div');
                spinner.className = 'spinner';
                const loadingText = document.createElement('div');
                loadingText.textContent = 'Loading ' + msg.logicalName + '...';
                loadingDiv.appendChild(spinner);
                loadingDiv.appendChild(loadingText);
                tabContent.appendChild(loadingDiv);
            }
            break;
        case 'globalChoiceDetailLoading':
            detailReplaced = false;
            tabContent.innerHTML = '';
            {
                const loadingDiv = document.createElement('div');
                loadingDiv.className = 'loading-state';
                const spinner = document.createElement('div');
                spinner.className = 'spinner';
                const loadingText = document.createElement('div');
                loadingText.textContent = 'Loading ' + msg.name + '...';
                loadingDiv.appendChild(spinner);
                loadingDiv.appendChild(loadingText);
                tabContent.appendChild(loadingDiv);
            }
            break;
        case 'entityDetailLoaded':
            detailReplaced = false;
            // The same table again, after a refresh or a change to a column: its tab stays open.
            if (currentEntity?.logicalName !== msg.entity.logicalName) activeTab = 'config';
            currentEntity = msg.entity;
            currentGlobalChoice = null;
            updateBreadcrumb();
            renderTabBar();
            renderTabContent();
            break;
        case 'globalChoiceDetailLoaded':
            detailReplaced = false;
            currentGlobalChoice = msg.choice;
            currentEntity = null;
            activeTab = 'choice-detail';
            updateBreadcrumb();
            renderTabBar();
            renderTabContent();
            break;
        case 'authoringResult':
            {
                const result = msg.result;
                if (!result.success && result.error) {
                    const errorDiv = document.createElement('div');
                    errorDiv.className = 'error-state';
                    errorDiv.textContent = result.error;
                    tabContent.innerHTML = '';
                    tabContent.appendChild(errorDiv);
                }
            }
            break;
        case 'deleteResult':
            {
                const result = msg.result;
                if (!result.success && result.error) {
                    const errorDiv = document.createElement('div');
                    errorDiv.className = 'error-state';
                    errorDiv.textContent = result.error;
                    tabContent.innerHTML = '';
                    tabContent.appendChild(errorDiv);
                }
            }
            break;
        case 'loading':
            if (msg.environmentChanged) forgetEnvironment();
            detailReplaced = true;
            entityListEl.innerHTML = '';
            tabContent.innerHTML = '';
            {
                const loadingDiv = document.createElement('div');
                loadingDiv.className = 'loading-state';
                const spinner = document.createElement('div');
                spinner.className = 'spinner';
                const loadingText = document.createElement('div');
                loadingText.textContent = 'Loading entities...';
                loadingDiv.appendChild(spinner);
                loadingDiv.appendChild(loadingText);
                tabContent.appendChild(loadingDiv);
            }
            statusText.textContent = 'Loading...';
            entityBreadcrumb.style.display = 'none';
            break;
        case 'error':
            (refreshBtn as HTMLButtonElement).disabled = false;
            refreshBtn.textContent = 'Refresh';
            detailReplaced = true;
            tabContent.innerHTML = '';
            {
                const errorDiv = document.createElement('div');
                errorDiv.className = 'error-state';
                errorDiv.textContent = msg.message;
                tabContent.appendChild(errorDiv);
            }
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
