import { h } from './dom.js';

/**
 * Parses the rest of a tasks route (the parts after #/p/<project>/tasks/).
 * ['368', 'edit'] -> { id: '368', edit: true }; ['368'] -> { id: '368', edit: false }; [] -> { id: null, edit: false }.
 * Edit mode needs a task id.
 */
export function parseEditRoute(rest) {
  const parts = Array.isArray(rest) ? rest : [];
  const id = parts[0] ? String(parts[0]) : null;
  return { id, edit: id !== null && parts[1] === 'edit' };
}

/** Empty shell of the task edit page: placeholder regions that later steps fill. No behaviour, no network. */
export function renderShell(id) {
  return h('div', { class: 'te-page', 'data-part': 'task-edit', 'data-task': String(id) },
    h('header', { class: 'te-header', 'data-part': 'te-header' }),
    h('div', { class: 'te-columns' },
      h('div', { class: 'te-text', 'data-part': 'te-text' }),
      h('aside', { class: 'te-side', 'data-part': 'te-side' })),
    h('footer', { class: 'te-strip', 'data-part': 'te-strip' }));
}
