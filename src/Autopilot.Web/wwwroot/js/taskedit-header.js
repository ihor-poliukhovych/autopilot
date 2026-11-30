import { h, ask } from './dom.js';

const STATES = { open: 'Open', closed: 'Closed', draft: 'Draft' };

/** Text of the unsaved indicator for a store. */
export function indicatorText(store) {
  const list = store.changedLabels();
  return list.length ? `Unsaved: ${list.join(', ')}` : 'All changes saved';
}

/** True when a title has text other than spaces. */
export function hasTitle(value) {
  return typeof value === 'string' && value.trim().length > 0;
}

/** The question asked before a task is closed. There is no reason field. */
export const CLOSE_QUESTION = {
  title: 'Close this task?',
  body: 'The task leaves the open list. You can reopen it at any time.',
  confirm: 'Close task',
  cancel: 'Cancel',
};

/**
 * Header of the task edit page: number, title input, state pill, unsaved indicator, Triage, Add to pool,
 * Close (or Reopen), Discard and Save. The work is done by callbacks the caller supplies (no network here).
 * New-task mode (`isNew`): the number shows 'New', the pill 'Draft', Save waits for a title and calls
 * `onCreate`; Triage, Add to pool and Close stay disabled until the first save succeeds. `onCreate` returns
 * the saved task ({ number }); the header then shows that number and the pill Open, and calls `onCreated`.
 * A failed save keeps the values and shows the error. Close asks `confirm` first; Reopen does not.
 * Without a handler a button never changes state: Save (new mode) and Close / Reopen are disabled, and
 * Triage / Add to pool are hidden.
 * With a `saver` (taskedit-save.js) Save of an existing task runs `saver.run()`: while it runs the button shows a
 * spinner and 'Saving...' and the title is read only; after a failure the indicator says 'Not saved' and Save
 * reads 'Try again'. A save request while one is running is ignored.
 * Returns the element with `refresh()`, `setState(state)`, `requestSave()` and `mode` ({ isNew, number, state }).
 */
export function editHeader({ store, number, state = 'open', readOnly = false, onSave, isNew = false, onCreate,
  onCreated, onTriage, onAddToPool, onClose, onReopen, confirm = ask, saver = null, externalUrl = null,
  openLink = url => globalThis.open?.(url, '_blank', 'noopener,noreferrer') } = {}) {
  const mode = { isNew: !!isNew, number, state: isNew ? 'draft' : state };
  const pill = h('span', { class: 'te-pill', 'data-part': 'te-state' });
  const title = h('input', { class: 'te-title', type: 'text', 'aria-label': 'Title', 'data-part': 'te-title', value: store.get('title') ?? '' });
  if (readOnly) { title.readOnly = true; title.setAttribute('readonly', ''); }
  // Tracker projects: a lock marks the read only title.
  const lock = readOnly ? h('span', { class: 'te-lock', 'data-part': 'te-title-lock', title: 'Edited in the tracker', 'aria-hidden': 'true' }) : null;
  // Tracker projects: the primary action is a link to the task in the tracker.
  const tracker = readOnly && externalUrl
    ? h('a', { class: 'primary te-open-tracker', 'data-part': 'te-open-tracker', href: externalUrl, target: '_blank', rel: 'noopener noreferrer' }, 'Open in tracker')
    : null;
  const numberEl = h('span', { class: 'te-number', 'data-part': 'te-number' });
  const note = h('span', { class: 'te-unsaved', 'data-part': 'te-unsaved', role: 'status' });
  const error = h('span', { class: 'te-error', 'data-part': 'te-error', role: 'alert' });
  const showError = e => { error.textContent = e ? (e.message || String(e)) : ''; error.hidden = !e; };
  error.hidden = true;
  const act = async work => {
    try { await work(); showError(null); return true; } catch (e) { showError(e); return false; }
  };

  const triage = h('button', { type: 'button', class: 'te-triage-btn', 'data-part': 'te-triage', onclick: () => { if (onTriage) act(() => onTriage()); } }, 'Triage');
  const pool = h('button', { type: 'button', class: 'te-pool-btn', 'data-part': 'te-add-pool', onclick: () => { if (onAddToPool) act(() => onAddToPool()); } }, 'Add to pool');
  // Triage and Add to pool are hidden when the caller gives no handler, so no button does nothing.
  triage.hidden = !onTriage;
  pool.hidden = !onAddToPool;
  const close = h('button', { type: 'button', class: 'te-close', 'data-part': 'te-close', onclick: async () => {
    if (mode.isNew) return;
    // Tracker projects: closing happens in the tracker, so open it; no request here and no question.
    if (readOnly) { if (externalUrl) openLink(externalUrl); return; }
    if (mode.state === 'closed') {
      if (!onReopen) return;
      if (await act(() => onReopen(mode.number))) el.setState('open');
      return;
    }
    if (!onClose) return;
    if (!(await confirm(CLOSE_QUESTION))) return;
    if (await act(() => onClose(mode.number))) el.setState('closed');
  } }, 'Close');
  const discard = h('button', { type: 'button', class: 'te-discard', 'data-part': 'te-discard', onclick: () => store.discard() }, 'Discard');
  let pending = false;
  const requestSave = async () => {
    // One save at a time: a click or Ctrl+S while a save runs sends nothing.
    if (pending || saver?.isBusy()) return;
    if (!mode.isNew && saver) { await saver.run(); return; }
    if (mode.isNew && !hasTitle(store.get('title'))) return;
    const creating = mode.isNew;
    if (creating && !onCreate) return;
    let result;
    pending = true;
    try { result = await (creating ? onCreate : onSave)?.(); } catch (e) { showError(e); return; } finally { pending = false; }
    showError(null);
    if (creating) {
      mode.isNew = false;
      if (result && result.number !== undefined && result.number !== null) mode.number = result.number;
      if (saver && result && Number.isInteger(result.version)) saver.setVersion(result.version);
    }
    store.markSaved();
    if (creating) { el.setState('open'); onCreated?.(result); }
  };
  const save = h('button', { type: 'button', class: 'primary te-save', 'data-part': 'te-save', onclick: requestSave }, 'Save');
  title.addEventListener('input', () => { if (!readOnly) store.set('title', title.value); });

  const el = h('div', { class: 'te-head-row' },
    numberEl, title, lock, pill, note,
    // Tracker projects have no Save and no Discard; paths still save with the page (Ctrl+S).
    h('span', { class: 'te-actions' }, triage, pool, close, ...(readOnly ? [tracker] : [discard, save])), error);

  el.mode = mode;
  el.setState = s => {
    const key = String(s || 'open').toLowerCase();
    mode.state = STATES[key] ? key : 'open';
    pill.textContent = STATES[mode.state];
    pill.className = 'te-pill te-pill-' + mode.state;
    el.refresh?.();
  };
  el.requestSave = requestSave;
  el.titleInput = title;
  el.refresh = () => {
    const dirty = store.isDirty();
    const closed = mode.state === 'closed';
    const busy = !!saver?.isBusy();
    const failed = !mode.isNew && !!saver?.error();
    save.disabled = busy || (mode.isNew ? !(onCreate && hasTitle(store.get('title'))) : !(dirty || failed));
    discard.disabled = busy || !dirty;
    if (busy) save.replaceChildren(h('span', { class: 'te-spinner', 'data-part': 'te-spinner', 'aria-hidden': 'true' }), h('span', {}, 'Saving...'));
    else save.textContent = failed ? 'Try again' : 'Save';
    save.setAttribute('aria-busy', String(busy));
    // Tracker projects keep the title read only; while saving every field is read only.
    title.readOnly = readOnly || busy;
    triage.disabled = mode.isNew || !onTriage;
    pool.disabled = mode.isNew || !onAddToPool;
    if (readOnly) {
      close.disabled = mode.isNew || !externalUrl;
      close.textContent = 'Close in tracker';
      close.className = 'te-close';
    } else {
      close.disabled = mode.isNew || !(closed ? onReopen : onClose);
      close.textContent = closed ? 'Reopen' : 'Close';
      close.className = closed ? 'primary te-close' : 'te-close';
    }
    save.className = closed ? 'te-save' : 'primary te-save';
    numberEl.textContent = mode.isNew ? 'New' : (mode.number === undefined || mode.number === null ? '' : `#${mode.number}`);
    title.setAttribute('placeholder', mode.isNew ? 'Title of the new task' : 'Title');
    note.textContent = failed ? 'Not saved' : indicatorText(store);
    note.className = 'te-unsaved' + (failed ? ' is-failed' : dirty ? ' is-dirty' : '');
    const t = store.get('title') ?? '';
    if (title.value !== t) title.value = t;
  };
  el.setState(mode.state);
  store.subscribe(el.refresh);
  saver?.subscribe(el.refresh);
  return el;
}
