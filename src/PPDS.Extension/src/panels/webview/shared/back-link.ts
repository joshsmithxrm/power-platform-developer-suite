import { button } from './elements.js';

/** Puts "Back to Plugin Traces" first in the toolbar when another panel opened this one, and removes it when that panel closes. */
export function showBackLink(label: string | null, goBack: () => void): void {
    document.getElementById('back-link')?.remove();
    if (!label) return;
    const link = button(`← Back to ${label}`, goBack, { class: 'back-link', attributes: { id: 'back-link' } });
    document.querySelector('.toolbar')?.prepend(link);
}
