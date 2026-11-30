import { h } from './dom.js';
import { createChangeStore } from './taskedit-store.js';
import { editHeader } from './taskedit-header.js';
import { tabsStrip } from './taskedit-tabs.js';
import { TextEditor } from './taskedit-editor.js';
import { sidePanel } from './taskedit-panel.js';
import { createSaveFlow } from './taskedit-save.js';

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

/** True for Ctrl+S (or Cmd+S on a Mac). */
export function isSaveKey(ev) {
  return !!ev && (ev.ctrlKey || ev.metaKey) && !ev.altKey && String(ev.key || '').toLowerCase() === 's';
}

/** The sync line of the tracker banner: 'Last synced 2026-11-30 14:05' (local time), or 'Not synced yet' without a time. */
export function syncText(at) {
  const d = at ? new Date(at) : null;
  if (!d || Number.isNaN(d.getTime())) return 'Not synced yet';
  const p = n => String(n).padStart(2, '0');
  return `Last synced ${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())} ${p(d.getHours())}:${p(d.getMinutes())}`;
}

/** True for a task that comes from a tracker (ExternalId or ExternalUrl set); the edit page is read only for its title, text and labels. */
export function isTrackerTask(task) {
  return !!task && !!(task.externalId || task.externalUrl);
}

/**
 * Shell of the task edit page: header, text editor, side panel and History / Comments strip. No network:
 * `actions` ({ create, save, close, reopen }, see taskedit-actions.js) does the requests.
 * `isNew` opens the empty new-task mode; the first save calls `actions.create` with the entered values and,
 * on success, switches the page to the saved task. `onCreated(task)` is told about the new task.
 * Saving an existing task uses `actions.save` only when the caller gives a `store` loaded with the task (so empty
 * defaults are never saved over a real task) and sends the loaded `version`. While it runs the page is aria-busy,
 * a progress line shows and the fields are read only; a failure shows a banner (role=alert) with the reason and
 * Try again / Copy my text / Reload and compare. `clipboard` ({ writeText }) and `onReload()` are injectable.
 */
export function renderShell(id, { store, state = 'open', readOnly = false, onSave, history = [], comments = [], project, postComment,
  isNew = false, actions = {}, onCreated, onTriage, onAddToPool, confirm, version = null, onReload,
  clipboard = globalThis.navigator?.clipboard, externalUrl = null, lastSyncedAt = null, openLink } = {}) {
  const changes = store || createChangeStore({ title: { label: 'Title', value: '' }, text: { label: 'Text', value: '' } });
  // Tracker projects: labels show as chips only (no remove button, no add input).
  const panel = sidePanel(readOnly && Array.isArray(changes.get('labels'))
    ? { isNew, readOnly, labels: changes.get('labels') }
    : { isNew });
  const page = h('div', { class: 'te-page', 'data-part': 'task-edit', 'data-task': isNew ? 'new' : String(id), 'aria-busy': 'false' });
  let head = null;
  const saver = store && actions.save
    ? createSaveFlow({ store: changes, readOnly, version, getState: () => head?.mode.state, send: body => actions.save(head.mode.number, body) })
    : null;
  head = editHeader({
    store: changes, number: isNew ? null : id, state, readOnly, onSave, isNew, onTriage, onAddToPool, confirm, saver, externalUrl, openLink,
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
  // The side-panel chips (or the store lists while the panel has none) are what the 'Read from the text' strip compares with.
  const list = (chips, get, name) => (chips ? chips[get]() : Array.isArray(changes.get(name)) ? changes.get(name) : undefined);
  const editor = TextEditor({ store: changes, readOnly, helper: {
    getPanel: () => {
      const paths = list(panel.pathChips, 'getPaths', 'paths');
      const labels = list(panel.labelChips, 'getLabels', 'labels');
      return paths || labels ? { paths, labels } : null;
    },
    onFocusPaths: () => {
      panel.sections.Paths.toggle(true);
      panel.sections.Paths.querySelector?.('.te-path-input')?.focus?.();
    },
  } });
  const header = h('header', { class: 'te-header', 'data-part': 'te-header' }, head);
  const progress = h('div', { class: 'te-progress', 'data-part': 'te-progress', 'aria-hidden': 'true' });
  progress.hidden = true;
  const reason = h('span', { class: 'te-banner-text', 'data-part': 'te-banner-text' });
  const copied = h('span', { class: 'te-banner-note', 'data-part': 'te-banner-note', role: 'status' });
  copied.hidden = true;
  const copyText = async () => {
    try {
      await clipboard.writeText(String(changes.get('text') ?? ''));
      copied.textContent = 'Text copied.';
    } catch { copied.textContent = 'Could not copy the text.'; }
    copied.hidden = false;
  };
  const reload = h('button', { type: 'button', class: 'te-banner-btn', 'data-part': 'te-banner-reload', onclick: () => onReload?.() }, 'Reload and compare');
  reload.disabled = !onReload;
  const banner = h('div', { class: 'te-banner', 'data-part': 'te-banner', role: 'alert' },
    h('strong', { class: 'te-banner-title' }, 'Not saved. '), reason,
    h('span', { class: 'te-banner-actions' },
      h('button', { type: 'button', class: 'te-banner-btn', 'data-part': 'te-banner-retry', onclick: () => head.requestSave() }, 'Try again'),
      h('button', { type: 'button', class: 'te-banner-btn', 'data-part': 'te-banner-copy', onclick: copyText }, 'Copy my text'),
      reload),
    copied);
  banner.hidden = true;
  if (readOnly) editor.textarea.className += ' te-locked';
  const columns = h('div', { class: 'te-columns', 'data-part': 'te-columns' },
    h('div', { class: 'te-text', 'data-part': 'te-text' }, editor,
      readOnly ? h('span', { class: 'te-lock', 'data-part': 'te-text-lock', title: 'Edited in the tracker', 'aria-hidden': 'true' }) : null),
    h('aside', { class: 'te-side', 'data-part': 'te-side' }, panel));
  const tracker = readOnly
    ? h('div', { class: 'te-tracker-banner', 'data-part': 'te-tracker-banner', role: 'note' },
      'Title, text and labels are edited in the tracker. ',
      h('span', { class: 'te-tracker-sync', 'data-part': 'te-tracker-sync' }, syncText(lastSyncedAt)))
    : null;
  page.append(
    header,
    ...(tracker ? [tracker] : []),
    progress,
    banner,
    columns,
    h('footer', { class: 'te-strip', 'data-part': 'te-strip' },
      tabsStrip({ history, comments, project, number: id, postComment })));
  page.addEventListener('keydown', ev => {
    if (!isSaveKey(ev)) return;
    ev.preventDefault?.();
    head.requestSave();
  });
  const showSave = () => {
    const busy = saver.isBusy();
    const error = saver.error();
    page.setAttribute('aria-busy', String(busy));
    page.className = 'te-page' + (busy ? ' is-saving' : '');
    progress.hidden = !busy;
    // Read only while saving; tracker projects stay read only for the text afterwards.
    editor.textarea.readOnly = readOnly || busy;
    panel.inert = busy;
    reason.textContent = error || '';
    if (!error) { copied.textContent = ''; copied.hidden = true; }
    banner.hidden = !error;
  };
  if (saver) saver.subscribe(showSave);
  page.header = head;
  page.panel = panel;
  page.editor = editor;
  page.saver = saver;
  return page;
}
