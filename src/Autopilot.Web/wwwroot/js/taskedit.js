import { h } from './dom.js';
import { createChangeStore } from './taskedit-store.js';
import { editHeader } from './taskedit-header.js';
import { tabsStrip } from './taskedit-tabs.js';
import { TextEditor } from './taskedit-editor.js';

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

/** Shell of the task edit page: the header is filled, other regions are placeholders for later steps. No network. */
export function renderShell(id, { store, state = 'open', readOnly = false, onSave, history = [], comments = [], project, postComment } = {}) {
  const changes = store || createChangeStore({ title: { label: 'Title', value: '' }, text: { label: 'Text', value: '' } });
  const header = h('header', { class: 'te-header', 'data-part': 'te-header' },
    editHeader({ store: changes, number: id, state, readOnly, onSave }));
  return h('div', { class: 'te-page', 'data-part': 'task-edit', 'data-task': String(id) },
    header,
    h('div', { class: 'te-columns' },
      h('div', { class: 'te-text', 'data-part': 'te-text' }, TextEditor({ store: changes, readOnly })),
      h('aside', { class: 'te-side', 'data-part': 'te-side' })),
    h('footer', { class: 'te-strip', 'data-part': 'te-strip' },
      tabsStrip({ history, comments, project, number: id, postComment })));
}
