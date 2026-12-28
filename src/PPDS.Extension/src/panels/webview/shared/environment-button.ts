import { byId } from './elements.js';

/** Fills in the environment button: the name, then type and profile, and a bar in the environment's colour. */
export function showEnvironment(environment: { name: string; profileName?: string; envType: string | null; envColor: string | null }): void {
    const { name, profileName, envType, envColor } = environment;
    const about = [envType && envType !== 'Unknown' ? envType : 'type not set', profileName].filter(Boolean).join(' · ');
    byId('env-picker-name').textContent = name;
    byId('env-picker-about').textContent = about;
    const button = byId('env-picker-btn');
    button.title = `${name} · ${about}\nChoose another environment or profile`;
    // A colour the user chose for the environment comes before that of its type.
    button.dataset.envColor = envColor?.toLowerCase() ?? '';
    button.dataset.envType = envType?.toLowerCase() ?? '';
}
