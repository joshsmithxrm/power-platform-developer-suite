// plugins-panel.ts
// External webview script for the Plugins Panel.
// Built by esbuild as IIFE for browser, loaded via <script src="...">.
//
// This file holds the panel's state and connects its parts: the tree (plugins/tree-pane.ts), the detail
// pane (plugins/detail-pane.ts), the forms (plugins/*-form.ts) and the host's messages. The rules, which
// the tests call directly, are in shared/plugin-*.ts.

import { getVsCodeApi, onHostMessage } from './shared/vscode-api.js';
import { installErrorHandler } from './shared/error-handler.js';
import { assertNever } from './shared/assert-never.js';
import { showBackLink } from './shared/back-link.js';
import { ChoiceLoader, type LoadChoices } from './shared/plugin-choices.js';
import type {
    EditableRecord, FormResult, PluginDetailTarget, PluginsPanelHostToWebview, PluginsPanelWebviewToHost,
    PluginTreeData, PluginTreeNode, RecordRead,
} from './shared/plugin-messages.js';
import { EMPTY_DETAIL_STATE, editSource, receiveDetail, writeSettled, type PluginDetailState } from './shared/plugin-detail-state.js';
import { isReadableNodeType, recordIdOf, registerActionApplies, sameTarget, stepHandlerOf, type RegisterAction } from './shared/plugin-nodes.js';
import {
    ancestorsOf, expandableIds, findNode, flattenTree, treeSummary, viewRoots, withoutNode, type PluginTreeFilter, type PluginViewMode,
} from './shared/plugin-tree-view.js';
import { button } from './plugins/form-controls.js';
import { DetailPane } from './plugins/detail-pane.js';
import { PluginForms, type FormDefinition } from './plugins/plugin-forms.js';
import { buildRegisterMenu } from './plugins/register-menu.js';
import { TreePane } from './plugins/tree-pane.js';
import { binaryUpdateForm, registerAssemblyForm, registerPackageForm } from './plugins/binary-form.js';
import { registerServiceBusForm, registerWebhookForm, updateEndpointForm } from './plugins/endpoint-forms.js';
import { registerImageForm, updateImageForm } from './plugins/image-form.js';
import { registerStepForm, updateStepForm } from './plugins/step-form.js';

const vscode = getVsCodeApi<PluginsPanelWebviewToHost>();
installErrorHandler(msg => vscode.postMessage(msg));

function byId<T extends HTMLElement>(id: string): T {
    const element = document.getElementById(id);
    if (!element) throw new Error(`The page has no #${id}.`);
    return element as T;
}

// ── State ────────────────────────────────────────────────────────────────────

let treeData: PluginTreeData | null = null;
/** The environment and profile treeData was read from. Every read and write below goes there or nowhere. */
let treeTarget: PluginDetailTarget | null = null;
let selectedId: string | null = null;
let detailState: PluginDetailState = EMPTY_DETAIL_STATE;
let viewMode: PluginViewMode = 'assembly';
const filter: PluginTreeFilter = { hideDisabled: false, hideMicrosoft: false, search: '' };
const expandedIds = new Set<string>();

const statusText = byId('status-text');
const toolbar = document.querySelector('.toolbar') as HTMLElement;
const forms = new PluginForms(message => vscode.postMessage(message));
const choices = new ChoiceLoader(request => vscode.postMessage({ command: 'loadChoices', ...request }));
const detailPane = new DetailPane(byId('detail-panel'));
const treePane = new TreePane(byId('tree-container'), {
    onToggle: node => {
        if (!expandedIds.delete(node.id)) expandedIds.add(node.id);
        renderTree();
    },
    onSelect: node => select(node.id),
});

const roots = (): PluginTreeNode[] => treeData ? viewRoots(treeData, viewMode) : [];

function renderTree(): void {
    if (!treeData) return;
    treePane.show(flattenTree(roots(), expandedIds, filter), selectedId, treeTarget);
    statusText.textContent = treeSummary(treeData, filter);
}

// ── Selection and detail ─────────────────────────────────────────────────────

function select(nodeId: string | null): void {
    selectedId = nodeId;
    detailState = { ...detailState, held: null };
    detailPane.removeActions();
    showActionError('');
    renderTree();
    const node = findNode(treeData, nodeId);
    if (!node) detailPane.clear();
    else if (isReadableNodeType(node.nodeType)) requestDetail();
    else if (node.detail) detailPane.show(node.detail);
    else detailPane.clear();
}

function requestDetail(): void {
    const node = findNode(treeData, selectedId);
    if (node && isReadableNodeType(node.nodeType)) {
        vscode.postMessage({ command: 'selectNode', nodeId: node.id, nodeType: node.nodeType });
    }
}

function handleDetailLoaded(read: RecordRead): void {
    // A record read from another environment or profile than the tree belongs to no node in it.
    if (!sameTarget(read.target, treeTarget)) return;
    const next = receiveDetail(detailState, selectedId, read);
    if (!next) return;
    detailState = next;
    const source = editSource(detailState, selectedId);
    detailPane.show(read.record.detail, source && {
        label: updateLabel(source.record),
        // What is held when it is clicked, not when it was drawn.
        run: () => {
            const current = editSource(detailState, selectedId);
            if (current) openUpdateForm(current);
        },
    });
}

function updateLabel(record: EditableRecord): string {
    switch (record.kind) {
        case 'step': return 'Update Step\u2026';
        case 'image': return 'Update Image\u2026';
        case 'serviceEndpoint': return record.detail.isWebhook ? 'Update Webhook\u2026' : 'Update Endpoint\u2026';
        default: return assertNever(record);
    }
}

// ── Forms ────────────────────────────────────────────────────────────────────

/** The contract of the endpoint a step runs, which limits its stage and mode; undefined for a plug-in type. */
function contractOfStep(stepId: string): string | undefined {
    return treeData?.serviceEndpoints.find(endpoint => endpoint.children?.some(step => step.id === stepId))?.contractType;
}

/** The table of the step an image is on. */
function tableOfImage(imageId: string): string | undefined {
    const stepId = treeData ? ancestorsOf(viewRoots(treeData, 'assembly'), imageId)?.at(-1) : undefined;
    return findNode(treeData, stepId ?? null)?.step?.entity;
}

function loadFrom(target: PluginDetailTarget): LoadChoices {
    return query => choices.load(target, query);
}

function openUpdateForm(read: RecordRead<EditableRecord>): void {
    const { record } = read;
    const load = loadFrom(read.target);
    let form: FormDefinition | undefined;
    switch (record.kind) {
        case 'step': form = updateStepForm(read, record.detail, { contractType: contractOfStep(read.nodeId), load }); break;
        case 'image': form = updateImageForm(read, record.detail, { table: tableOfImage(read.nodeId), load }); break;
        case 'serviceEndpoint': form = updateEndpointForm(read, record.detail); break;
        default: assertNever(record);
    }
    if (form) forms.show(form);
}

function openRegisterForm(action: RegisterAction, node: PluginTreeNode | undefined): void {
    if (!treeTarget || !registerActionApplies(action, node, treeTarget)) return;
    switch (action) {
        case 'assembly': return forms.show(registerAssemblyForm(treeTarget));
        case 'package': return forms.show(registerPackageForm(treeTarget, loadFrom(treeTarget)));
        case 'webhook': return forms.show(registerWebhookForm(treeTarget));
        case 'serviceEndpoint': return forms.show(registerServiceBusForm(treeTarget));
    }
    if (!node) return;
    const load = loadFrom(treeTarget);
    switch (action) {
        case 'step': {
            const handler = stepHandlerOf(node);
            if (handler) forms.show(registerStepForm(handler, node.name, treeTarget, { contractType: node.contractType, load }));
            return;
        }
        case 'image': return forms.show(registerImageForm(recordIdOf(node.id), node.name, treeTarget, { table: node.step?.entity, load }));
        case 'assemblyContent': return forms.show(binaryUpdateForm('assembly', recordIdOf(node.id), node.name, treeTarget));
        case 'packageContent': return forms.show(binaryUpdateForm('package', recordIdOf(node.id), node.name, treeTarget));
        default: assertNever(action);
    }
}

function handleFormResult(result: FormResult): void {
    // The form it belongs to may be gone, after an environment switch: say there why the write failed.
    if (!forms.settle(result) && !result.ok && result.message) showActionError(result.message);
    if (result.settledSeq === undefined) return;
    detailState = writeSettled(detailState, result.settledSeq);
    if (detailState.held) return;
    detailPane.removeActions();
    // After a success the host reloads the tree, which reads the detail again.
    if (!result.ok) requestDetail();
}

// ── Messages above the tree ──────────────────────────────────────────────────

/** A failed action, shown above the tree, which stays as it is. Empty hides it. */
function showActionError(message: string): void {
    byId('action-error-text').textContent = message;
    byId('action-error').hidden = !message;
}
byId('action-error-dismiss').addEventListener('click', () => showActionError(''));

// ── Tree loading ─────────────────────────────────────────────────────────────

function clearTree(): void {
    treeData = null;
    treeTarget = null;
    selectedId = null;
    detailState = { ...detailState, held: null };
    detailPane.clear();
}

function handleLoading(target: PluginDetailTarget | null): void {
    statusText.textContent = 'Loading\u2026';
    // The same tree is being read again: it stays usable meanwhile.
    if (treeData && sameTarget(target, treeTarget)) return;
    forms.closeUnless(target);
    clearTree();
    expandedIds.clear();
    showActionError('');
    const state = document.createElement('div');
    state.className = 'loading-state';
    const spinner = document.createElement('div');
    spinner.className = 'spinner';
    const text = document.createElement('div');
    text.textContent = 'Loading plugin registrations\u2026';
    state.append(spinner, text);
    treePane.showInstead(state);
}

function handleTreeLoaded(data: PluginTreeData, target: PluginDetailTarget | null, selectNodeId?: string, ifMissing = ''): void {
    treeData = data;
    treeTarget = target;
    choices.clear();
    const wanted = findNode(data, selectNodeId ?? null) ?? findNode(data, selectedId);
    select(wanted?.id ?? null);
    if (selectNodeId === undefined) return;
    if (wanted?.id !== selectNodeId) return showActionError(ifMissing);
    const isHidden = (): boolean => !flattenTree(roots(), expandedIds, filter).some(row => row.node.id === selectNodeId);
    reveal(selectNodeId);
    // The item just saved or asked for is never left hidden behind a search for something else, or one of the filters.
    if (filter.search && isHidden()) {
        clearSearch();
        reveal(selectNodeId);
    }
    if (isHidden()) {
        filter.hideDisabled = hideDisabledCheck.checked = false;
        filter.hideMicrosoft = hideMicrosoftCheck.checked = false;
        reveal(selectNodeId);
    }
}

/** Opens the node's parents in the current view and scrolls to it. */
function reveal(nodeId: string): void {
    for (const id of ancestorsOf(roots(), nodeId) ?? []) expandedIds.add(id);
    renderTree();
    treePane.reveal(nodeId);
}

function handleTreeError(message: string): void {
    clearTree();
    statusText.textContent = 'Error';
    const state = document.createElement('div');
    state.className = 'error-state';
    const text = document.createElement('p');
    text.textContent = message;
    state.append(text, button('Retry', 'secondary', refresh));
    treePane.showInstead(state);
}

function handleStepToggled(nodeId: string, isEnabled: boolean): void {
    const node = findNode(treeData, nodeId);
    if (!node) return;
    node.isEnabled = isEnabled;
    renderTree();
    if (selectedId === nodeId) requestDetail();
}

function handleNodeRemoved(nodeId: string): void {
    if (!treeData) return;
    treeData = withoutNode(treeData, nodeId);
    expandedIds.delete(nodeId);
    // The selected node can also be one that was below it.
    if (selectedId !== null && !findNode(treeData, selectedId)) select(null);
    else renderTree();
}

// ── Toolbar ──────────────────────────────────────────────────────────────────

function refresh(): void {
    vscode.postMessage({ command: 'ready' });
}
byId('refresh-btn').addEventListener('click', refresh);
byId('env-picker-btn').addEventListener('click', () => vscode.postMessage({ command: 'requestEnvironmentList' }));
byId('expand-all-btn').addEventListener('click', () => {
    for (const id of expandableIds(roots())) expandedIds.add(id);
    renderTree();
});
byId('collapse-all-btn').addEventListener('click', () => {
    expandedIds.clear();
    renderTree();
});

const viewButtons: Readonly<Record<PluginViewMode, HTMLElement>> = {
    assembly: byId('view-mode-assembly'),
    message: byId('view-mode-message'),
    entity: byId('view-mode-entity'),
};
for (const mode of Object.keys(viewButtons) as PluginViewMode[]) {
    viewButtons[mode].addEventListener('click', () => {
        viewMode = mode;
        for (const [name, element] of Object.entries(viewButtons)) element.classList.toggle('active', name === mode);
        renderTree();
        // The selected item is somewhere else in this view.
        if (selectedId !== null) reveal(selectedId);
    });
}

const hideDisabledCheck = byId<HTMLInputElement>('hide-disabled-check');
hideDisabledCheck.addEventListener('change', () => {
    filter.hideDisabled = hideDisabledCheck.checked;
    renderTree();
});
const hideMicrosoftCheck = byId<HTMLInputElement>('hide-microsoft-check');
hideMicrosoftCheck.addEventListener('change', () => {
    filter.hideMicrosoft = hideMicrosoftCheck.checked;
    renderTree();
});
const searchInput = byId<HTMLInputElement>('search-input');
let searchTimer: ReturnType<typeof setTimeout> | undefined;
searchInput.addEventListener('input', () => {
    clearTimeout(searchTimer);
    searchTimer = setTimeout(() => {
        filter.search = searchInput.value.trim().toLowerCase();
        renderTree();
    }, 200);
});

function clearSearch(): void {
    clearTimeout(searchTimer);
    searchInput.value = '';
    filter.search = '';
}

function updateEnvironment(msg: { name: string; profileName?: string; envType: string | null; envColor: string | null }): void {
    const name = msg.name || 'No environment';
    byId('env-picker-name').textContent = msg.profileName ? `${msg.profileName} \u00B7 ${name}` : name;
    for (const [attribute, value] of [['data-env-type', msg.envType], ['data-env-color', msg.envColor]] as const) {
        if (value) toolbar.setAttribute(attribute, value.toLowerCase());
        else toolbar.removeAttribute(attribute);
    }
}

function buildHelpButton(): void {
    const help = document.createElement('vscode-button');
    help.setAttribute('appearance', 'secondary');
    help.textContent = '?';
    help.title = 'Plugin Registration Help';
    help.setAttribute('aria-label', 'Open plugin registration documentation');
    help.addEventListener('click', () => vscode.postMessage({ command: 'openHelp' }));
    toolbar.appendChild(help);
}

// ── Host messages ────────────────────────────────────────────────────────────

onHostMessage<PluginsPanelHostToWebview>(msg => {

    switch (msg.command) {
        case 'updateEnvironment': return updateEnvironment(msg);
        case 'loading': return handleLoading(msg.target);
        case 'treeLoaded': return handleTreeLoaded(msg.data, msg.target, msg.selectNodeId, msg.ifMissing);
        case 'openedFrom': return showBackLink(msg.label, () => vscode.postMessage({ command: 'goBack' }));
        case 'error': return handleTreeError(msg.message);
        case 'actionError': return showActionError(msg.message);
        case 'formResult': return handleFormResult(msg);
        case 'choicesLoaded': return choices.settle(msg);
        case 'stepToggled': return handleStepToggled(msg.nodeId, msg.isEnabled);
        case 'nodeRemoved': return handleNodeRemoved(msg.nodeId);
        case 'detailLoaded': return handleDetailLoaded(msg);
        case 'detailError':
            if (msg.nodeId === selectedId) detailPane.showError(msg.message);
            return;
        case 'showRegisterForm': return openRegisterForm(msg.form, findNode(treeData, msg.nodeId));
        case 'showUpdateForm':
            if (sameTarget(msg.target, treeTarget)) openUpdateForm(msg);
            return;
        // The host reads the tree again itself.
        case 'daemonReconnected': return;
        default: assertNever(msg);
    }
});

document.addEventListener('keydown', event => {
    if (event.key === 'Escape') {
        if (forms.isOpen) forms.dismiss();
        else if (selectedId !== null) select(null);
    }
    if (event.key === 'F5') {
        event.preventDefault();
        if (!forms.isOpen) refresh();
    }
});

buildRegisterMenu(toolbar,
    action => registerActionApplies(action, findNode(treeData, selectedId), treeTarget),
    action => openRegisterForm(action, findNode(treeData, selectedId)));
buildHelpButton();
refresh();
