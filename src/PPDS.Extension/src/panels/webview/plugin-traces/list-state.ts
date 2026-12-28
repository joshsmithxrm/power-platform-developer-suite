import { button, byId, el, icon } from '../shared/elements.js';
import type { TraceLoadFailure } from '../shared/message-types.js';

/** What the screen says in place of rows, or above them. Everything about it is in one place, so that no two states mix. */
export interface ListState {
    environment: string;
    hasRows: boolean;
    /** When the rows were read, as the status line says it. */
    loadedAt: string;
    loading?: { since: number; canCancel: boolean };
    failure?: TraceLoadFailure;
    /** When the daemon ended, and when it ran again. */
    stoppedAt?: string;
    restartedAt?: string;
    /** 'Off', 'Exception' or 'All'; null when it could not be read. */
    level?: string | null;
    isFiltered: boolean;
}

export interface ListStateActions {
    reload: () => void;
    signIn: () => void;
    showLog: () => void;
    cancel: () => void;
    clearFilter: () => void;
    chooseLevel: () => void;
    copy: (text: string) => void;
}

const PLACEHOLDER_ROWS = 8;

export function showListState(state: ListState, actions: ListStateActions): void {
    const banner = byId('banner');
    const content = bannerOf(state, actions);
    // Not drawn again without need: a screen reader would read it again, and the button would lose the focus.
    if (content?.outerHTML !== banner.firstElementChild?.outerHTML) banner.replaceChildren(...(content ? [content] : []));
    banner.hidden = !content;

    const place = byId('list-state');
    const body = state.hasRows ? undefined : bodyOf(state, actions);
    if (body?.outerHTML !== place.firstElementChild?.outerHTML) place.replaceChildren(...(body ? [body] : []));
    place.hidden = !body;
    byId('trace-list').hidden = !state.hasRows;
    // Rows that are older than what was asked for stay readable, and say by their look that they are.
    byId('trace-list').classList.toggle('stale', state.hasRows && !!content);
}

function bannerOf(state: ListState, actions: ListStateActions): HTMLElement | undefined {
    const { failure, environment, hasRows, stoppedAt, restartedAt, loadedAt } = state;
    const old = hasRows ? ` The list below is from ${loadedAt}.` : '';
    const reload = (text: string): HTMLElement => button(text, actions.reload, { class: 'button primary' });
    const strip = (kind: 'error' | 'warning', name: string, text: (Node | string)[], ...buttons: HTMLElement[]): HTMLElement =>
        el('div', { class: `banner ${kind}`, attributes: { role: 'alert' } },
            icon(name), el('span', { class: 'banner-text selectable' }, ...text), ...buttons);

    if (state.loading) return undefined;
    if (stoppedAt && hasRows) {
        return strip('error', 'debug-disconnect', [
            el('b', {}, 'PPDS stopped working'), ` at ${stoppedAt}${restartedAt ? ` and was restarted at ${restartedAt}` : ''}. `,
            'If you had just changed something, it may not have finished. Reload to check.',
        ], reload('Reload this screen'), button('Show the log', actions.showLog));
    }
    if (failure?.kind === 'signIn') {
        return strip('warning', 'key', [
            ...(failure.expired ? ['Your sign-in to ', el('b', {}, environment), ' expired.'] : ['PPDS could not sign in to ', el('b', {}, environment), `. ${failure.message}`]), old,
        ], button('Sign in again', actions.signIn, { class: 'button primary' }), button('Copy details', () => actions.copy(failure.message)));
    }
    if (failure?.kind === 'failed' || (failure?.kind === 'daemon' && hasRows)) {
        return strip('error', 'error', [el('b', {}, `Could not load traces from ${environment}.`), ` ${failure.message}`, old],
            reload('Try again'), button('Copy details', () => actions.copy(failure.message)));
    }
    return undefined;
}

function bodyOf(state: ListState, actions: ListStateActions): HTMLElement {
    const { failure, environment, loading, level } = state;
    const message = (name: string, title: string, text: string, ...buttons: HTMLElement[]): HTMLElement =>
        el('div', { class: 'message' }, icon(name), el('b', {}, title), text && el('p', { class: 'dim selectable' }, text), el('div', { class: 'message-buttons' }, ...buttons));

    if (loading) {
        const seconds = Math.floor((Date.now() - loading.since) / 1000);
        return el('div', { class: 'loading-state' },
            ...Array.from({ length: PLACEHOLDER_ROWS }, () => el('div', { class: 'placeholder-row' }, ...Array.from({ length: 6 }, () => el('span')))),
            el('p', { class: 'dim' }, `Loading traces from ${environment}…${seconds > 0 ? ` ${seconds} s` : ''} `,
                loading.canCancel && button('Cancel', actions.cancel)));
    }
    switch (failure?.kind) {
        case 'daemon': {
            const failed = message('error', 'PPDS could not start its background process', failure.message,
                button('Try again', actions.reload, { class: 'button primary' }), button('Show the log', actions.showLog));
            failed.setAttribute('role', 'alert');
            return failed;
        }
        case 'cancelled':
            return message('circle-slash', 'Loading was cancelled', '', button('Load the traces', actions.reload, { class: 'button primary' }));
        case 'signIn':
        case 'failed':
            return el('div', { class: 'message' }, el('p', { class: 'dim' }, 'Nothing is shown, because nothing was loaded.'));
    }
    if (state.isFiltered) {
        return message('filter', 'No traces match the filter', level === 'Off' ? `Tracing is off in ${environment}, so no new ones are written.` : '',
            button('Clear the filter', actions.clearFilter, { class: 'button primary' }));
    }
    const deleted = 'A daily job in Dataverse also deletes traces that are older than 24 hours.';
    if (level === 'Off') {
        return message('circle-slash', `No traces, because tracing is off in ${environment}`, deleted,
            button('Turn tracing on…', actions.chooseLevel, { class: 'button primary' }));
    }
    const soon = 'A trace can appear half a minute after the plugin ran.';
    return level === 'Exception'
        ? message('pass', `No plugin has failed in ${environment}`, `Tracing is set to 'Exception', so only a plugin that fails writes a trace. ${soon} ${deleted}`,
            button('Change what is traced…', actions.chooseLevel), button('Refresh', actions.reload, { class: 'button primary' }))
        : message('pass', `No plugin has written a trace in ${environment}`, `${soon} ${deleted}`, button('Refresh', actions.reload, { class: 'button primary' }));
}
