/** The Plugins panel's tree: draws the rows in view and reports clicks. */
import type { PluginDetailTarget, PluginNodeType, PluginTreeNode } from '../shared/plugin-messages.js';
import type { FlatNode } from '../shared/plugin-tree-view.js';

const NODE_HEIGHT = 30; // px, as in plugins-panel.css
const OVERSCAN = 10;

const ICONS: Readonly<Record<PluginNodeType, string>> = {
    package: '\uD83D\uDCE6',
    assembly: '\u2699\uFE0F',
    type: '\uD83D\uDD0C',
    step: '\u26A1',
    image: '\uD83D\uDDBC\uFE0F',
    serviceEndpoint: '\uD83D\uDCE1',
    customApi: '\uD83D\uDCE8',
    customApiParameter: '\uD83D\uDCE5',
    customApiProperty: '\uD83D\uDCE4',
    dataSource: '\uD83D\uDDC3\uFE0F',
    dataProvider: '\uD83D\uDDC4\uFE0F',
    messageGroup: '\uD83D\uDCEC',
    entityGroup: '\uD83D\uDDC2\uFE0F',
};

function span(className: string, text = ''): HTMLSpanElement {
    const element = document.createElement('span');
    element.className = className;
    element.textContent = text;
    return element;
}

export interface TreePaneEvents {
    onToggle(node: PluginTreeNode): void;
    onSelect(node: PluginTreeNode): void;
}

export class TreePane {
    private rows: readonly FlatNode[] = [];
    private selectedId: string | null = null;
    private target: PluginDetailTarget | null = null;
    private showingTree = false;
    private frame: number | undefined;

    constructor(private readonly container: HTMLElement, private readonly events: TreePaneEvents) {
        container.addEventListener('scroll', () => {
            this.frame ??= requestAnimationFrame(() => {
                this.frame = undefined;
                if (this.showingTree) this.draw();
            });
        });
    }

    show(rows: readonly FlatNode[], selectedId: string | null, target: PluginDetailTarget | null): void {
        this.rows = rows;
        this.selectedId = selectedId;
        this.target = target;
        this.showingTree = true;
        this.draw();
    }

    /** Replaces the tree with `content`, such as the loading state or a failed load. */
    showInstead(content: HTMLElement): void {
        this.showingTree = false;
        this.container.replaceChildren(content);
    }

    /** Scrolls a row into view if it is in the tree and outside it. */
    reveal(id: string): void {
        const index = this.rows.findIndex(row => row.node.id === id);
        if (index < 0) return;
        const top = index * NODE_HEIGHT;
        const { scrollTop, clientHeight } = this.container;
        if (top < scrollTop || top + NODE_HEIGHT > scrollTop + clientHeight) {
            this.container.scrollTop = Math.max(0, top - clientHeight / 2);
            this.draw();
        }
    }

    private draw(): void {
        const { scrollTop, clientHeight } = this.container;
        const first = Math.max(0, Math.floor(scrollTop / NODE_HEIGHT) - OVERSCAN);
        const end = Math.min(this.rows.length, Math.ceil((scrollTop + clientHeight) / NODE_HEIGHT) + OVERSCAN + 1);
        const list = document.createElement('div');
        list.className = 'tree-rows';
        // Padding stands in for the rows outside the view, so the scroll bar has the tree's full height.
        list.style.paddingTop = `${first * NODE_HEIGHT}px`;
        list.style.paddingBottom = `${Math.max(0, this.rows.length - end) * NODE_HEIGHT}px`;
        list.append(...this.rows.slice(first, end).map(row => this.row(row)));
        this.container.replaceChildren(list);
        this.container.scrollTop = scrollTop;
    }

    /** All text is set as textContent: names come from Dataverse. */
    private row({ node, depth, expanded }: FlatNode): HTMLElement {
        const row = document.createElement('div');
        row.className = 'tree-node';
        row.classList.toggle('selected', node.id === this.selectedId);
        row.classList.toggle('disabled', node.isEnabled === false);
        row.style.paddingLeft = `${depth * 16 + 4}px`;
        row.dataset['nodeId'] = node.id;
        row.dataset['nodeType'] = node.nodeType;

        if (node.children?.length) {
            const toggle = span('tree-toggle', expanded ? '\u25BE' : '\u25B8');
            toggle.addEventListener('click', event => {
                event.stopPropagation();
                this.events.onToggle(node);
            });
            row.appendChild(toggle);
        } else {
            row.appendChild(span('tree-toggle-spacer'));
        }
        const name = span('tree-name', node.name);
        name.title = node.name;
        row.append(span('tree-icon', ICONS[node.nodeType]), name);
        if (node.badge) row.appendChild(span('tree-badge', node.badge));
        if (node.isEnabled === false) row.appendChild(span('status-disabled', 'Disabled'));
        if (node.isManaged) row.appendChild(span('managed-label', '(managed)'));

        // What VS Code passes to a right-click command (pluginTreeCommands.ts). The panel's id makes the
        // command act in this panel, not the active one; the host refuses it when the panel has moved
        // from the environment or profile this row was read from.
        row.setAttribute('data-vscode-context', JSON.stringify({
            webviewSection: 'pluginTreeNode',
            panelId: Number(document.body.dataset['panelId']),
            environmentUrl: this.target?.environmentUrl,
            profileName: this.target?.profileName,
            nodeId: node.id,
            nodeType: node.nodeType,
            nodeName: node.name,
            preventDefaultContextMenuItems: true,
        }));
        row.addEventListener('click', () => this.events.onSelect(node));
        return row;
    }
}
