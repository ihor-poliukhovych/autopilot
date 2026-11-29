import { h } from './dom.js';
import { createChangeStore } from './taskedit-store.js';
import { editHeader } from './taskedit-header.js';
import { tabsStrip } from './taskedit-tabs.js';
import { TextEditor } from './taskedit-editor.js';
import { sidePanel } from './taskedit-panel.js';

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

/**
 * Shell of the task edit page: header, text editor, side panel and History / Comments strip. No network:
 * `actions` ({ create, close, reopen }, see taskedit-actions.js) does the requests.
 * `isNew` opens the empty new-task mode; the first save calls `actions.create` with the entered values and,
 * on success, switches the page to the saved task. `onCreated(task)` is told about the new task.
 */
export function renderShell(id, { store, state = 'open', readOnly = false, onSave, history = [], comments = [], project, postComment,
  isNew = false, actions = {}, onCreated, onTriage, onAddToPool, confirm } = {}) {
  const changes = store || createChangeStore({ title: { label: 'Title', value: '' }, text: { label: 'Text', value: '' } });
  const panel = sidePanel({ isNew });
  const page = h('div', { class: 'te-page', 'data-part': 'task-edit', 'data-task': isNew ? 'new' : String(id) });
  const head = editHeader({
    store: changes, number: isNew ? null : id, state, readOnly, onSave, isNew, onTriage, onAddToPool, confirm,
    onCreate: actions.create && (() => actions.create({ title: changes.get('title'), text: changes.get('text'), labels: changes.get('labels') })),
    onCreated: task => {
      panel.setNew(false);
      if (task && task.number !== undefined && task.number !== null) page.setAttribute('data-task', String(task.number));
      onCreated?.(task);
    },
    // Only handlers the caller really supplies reach the header; a missing one disables its button.
    onClose: actions.close && (number => actions.close(number)),
    onReopen: actions.reopen && (number => actions.reopen(number)),
  });
  const header = h('header', { class: 'te-header', 'data-part': 'te-header' }, head);
  page.append(
    header,
    h('div', { class: 'te-columns' },
      h('div', { class: 'te-text', 'data-part': 'te-text' }, TextEditor({ store: changes, readOnly })),
      h('aside', { class: 'te-side', 'data-part': 'te-side' }, panel)),
    h('footer', { class: 'te-strip', 'data-part': 'te-strip' },
      tabsStrip({ history, comments, project, number: id, postComment })));
  page.header = head;
  page.panel = panel;
  return page;
}
