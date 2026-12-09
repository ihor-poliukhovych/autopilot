import { h } from './dom.js';
import { createChangeStore } from './taskedit-store.js';
import { editHeader } from './taskedit-header.js';
import { tabsStrip, historyPanel, commentsPanel, commentPoster } from './taskedit-tabs.js';
import { specPanel } from './taskedit-spec.js';
import { investigationPanel } from './taskedit-investigation.js';
import { TextEditor } from './taskedit-editor.js';
import { sidePanel, SECTION_NAMES } from './taskedit-panel.js';
import { createSaveFlow } from './taskedit-save.js';
import { isPhoneLayout, phoneLayout } from './taskedit-phone.js';
import { lockIcon, trackerBannerText, trackerProps, shellOptions } from './taskedit-lock.js';

export { trackerProps, trackerBannerText, shellOptions };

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
  isNew = false, actions = {}, onCreated, version = null, onReload,
  clipboard = globalThis.navigator?.clipboard, phone = isPhoneLayout(), tracker = readOnly, trackerUrl = null, onBack,
  markers = {}, imageProject = project, lastSyncedAt = null, openTracker, spec = null, issue = null, investigation = null } = {}) {
  // The Spec tab (and, on the phone, the Spec section) shows when the task detail carried a spec summary.
  const specEl = spec && !isNew ? specPanel({ spec, projectKey: project ?? imageProject, id }) : null;
  const investigationEl = investigation && !isNew ? investigationPanel({ investigation, projectKey: project ?? imageProject, id: investigation.workItemId ?? id }) : null;
  const changes = store || createChangeStore({ title: { label: 'Title', value: '' }, text: { label: 'Text', value: '' } });
  const labelList = changes.get('labels');
  const panel = sidePanel({ isNew, readOnly,
    ...(Array.isArray(labelList) ? { labels: labelList, onLabels: list => changes.set('labels', list) } : {}) });
  // Tracker projects: an info banner says where title, text and labels are edited, and when the tracker was last read.
  const info = readOnly
    ? h('div', { class: 'te-info', 'data-part': 'te-tracker-banner', role: 'status' }, lockIcon('te-info-lock'),
      h('span', { class: 'te-info-text', 'data-part': 'te-tracker-banner-text' }, trackerBannerText(lastSyncedAt)))
    : null;
  const page = h('div', { class: 'te-page', 'data-part': 'task-edit', 'data-task': isNew ? 'new' : String(id), 'aria-busy': 'false' });
  let head = null;
  const saver = store && actions.save
    ? createSaveFlow({ store: changes, readOnly, version, getState: () => head?.mode.state, send: body => actions.save(head.mode.number, body) })
    : null;
  head = editHeader({
    store: changes, number: isNew ? null : id, state, readOnly, onSave, isNew, saver, multiline: phone,
    trackerUrl, issue, ...(openTracker ? { openTracker } : {}),
    onCreate: actions.create && (() => actions.create({ title: changes.get('title'), text: changes.get('text'), labels: changes.get('labels') })),
    onCreated: task => {
      panel.setNew(false);
      if (task && task.number !== undefined && task.number !== null) page.setAttribute('data-task', String(task.number));
      onCreated?.(task);
    },
  });
  // The side-panel chips (or the store lists while the panel has none) are what the 'Read from the text' strip compares with.
  const list = (chips, get, name) => (chips ? chips[get]() : Array.isArray(changes.get(name)) ? changes.get(name) : undefined);
  const editor = TextEditor({ store: changes, readOnly, project: imageProject, helper: {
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
  let phoneView = null;
  if (phone) {
    // Phone: one column. Task bar, title, the two accordions, then the sticky bottom bar and the More sheet.
    phoneView = phoneLayout({ head, store: changes, editor, panel, tracker, trackerUrl, onBack, markers,
      history: historyPanel(history), spec: specEl, investigation: investigationEl,
      comments: commentsPanel({ comments, postComment: commentPoster({ project, number: id, postComment }) }) });
    page.className = 'te-page is-phone';
    page.append(
      h('header', { class: 'te-header te-header-phone', 'data-part': 'te-header' }, phoneView.top),
      progress,
      ...(info ? [info] : []),
      banner,
      phoneView.body,
      phoneView.bar,
      phoneView.sheet);
  } else {
    const columns = h('div', { class: 'te-columns', 'data-part': 'te-columns' },
      h('div', { class: 'te-text', 'data-part': 'te-text' }, editor),
      h('aside', { class: 'te-side', 'data-part': 'te-side' }, panel));
    page.append(
      header,
      progress,
      ...(info ? [info] : []),
      banner,
      columns,
      h('footer', { class: 'te-strip', 'data-part': 'te-strip' },
        tabsStrip({ history, comments, project, number: id, postComment, spec: specEl, investigation: investigationEl })));
  }
  page.addEventListener('keydown', ev => {
    if (!isSaveKey(ev)) return;
    ev.preventDefault?.();
    // Same rule as the Save button: nothing to save (or nothing editable) means Ctrl+S does nothing.
    if (head.parts.save.disabled) return;
    head.requestSave();
  });
  const showSave = () => {
    const busy = saver.isBusy();
    const error = saver.error();
    page.setAttribute('aria-busy', String(busy));
    page.className = 'te-page' + (phone ? ' is-phone' : '') + (busy ? ' is-saving' : '');
    progress.hidden = !busy;
    // Read only while saving; tracker projects stay read only for the text afterwards.
    editor.textarea.readOnly = readOnly || busy;
    panel.inert = busy;
    for (const name of SECTION_NAMES) if (phoneView) phoneView.sections[name].inert = busy;
    reason.textContent = error || '';
    if (!error) { copied.textContent = ''; copied.hidden = true; }
    banner.hidden = !error;
  };
  if (saver) saver.subscribe(showSave);
  page.header = head;
  page.panel = panel;
  page.editor = editor;
  page.saver = saver;
  page.phone = phoneView;
  return page;
}
