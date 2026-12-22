/** The toolbar's Register menu. Each item is available only for the nodes it applies to. */
import type { RegisterAction } from '../shared/plugin-nodes.js';

const ITEMS: readonly { action: RegisterAction; label: string; hint: string }[] = [
    { action: 'assembly', label: 'Register Assembly\u2026', hint: 'Choose an environment first' },
    { action: 'package', label: 'Register Package\u2026', hint: 'Choose an environment first' },
    { action: 'step', label: 'Register Step\u2026', hint: 'Select a plug-in type, webhook or service endpoint first' },
    { action: 'image', label: 'Register Image\u2026', hint: 'Select a step first' },
    { action: 'assemblyContent', label: 'Update Assembly Binary\u2026', hint: 'Select an assembly first' },
    { action: 'packageContent', label: 'Update Package Binary\u2026', hint: 'Select a package first' },
    { action: 'webhook', label: 'Register Webhook\u2026', hint: 'Choose an environment first' },
    { action: 'serviceEndpoint', label: 'Register Service Endpoint\u2026', hint: 'Choose an environment first' },
];

export function buildRegisterMenu(toolbar: Element, applies: (action: RegisterAction) => boolean, run: (action: RegisterAction) => void): void {
    const wrapper = document.createElement('div');
    wrapper.className = 'register-dropdown';
    const opener = document.createElement('vscode-button');
    opener.setAttribute('appearance', 'secondary');
    opener.className = 'register-dropdown-btn';
    opener.textContent = 'Register \u25BE';
    opener.setAttribute('aria-haspopup', 'true');
    const menu = document.createElement('div');
    menu.className = 'register-dropdown-menu';

    const items = ITEMS.map(({ action, label, hint }) => {
        const element = document.createElement('button');
        element.type = 'button';
        element.className = 'register-dropdown-item';
        element.textContent = label;
        element.addEventListener('click', () => {
            setOpen(false);
            run(action);
        });
        menu.appendChild(element);
        return { action, hint, element };
    });

    const setOpen = (open: boolean): void => {
        if (open) {
            for (const { action, hint, element } of items) {
                element.disabled = !applies(action);
                element.title = element.disabled ? hint : '';
            }
        }
        menu.classList.toggle('hidden', !open);
        opener.setAttribute('aria-expanded', String(open));
    };
    setOpen(false);
    opener.addEventListener('click', event => {
        event.stopPropagation();
        setOpen(menu.classList.contains('hidden'));
    });
    document.addEventListener('click', () => setOpen(false));
    document.addEventListener('keydown', event => { if (event.key === 'Escape') setOpen(false); });

    wrapper.append(opener, menu);
    toolbar.appendChild(wrapper);
}
