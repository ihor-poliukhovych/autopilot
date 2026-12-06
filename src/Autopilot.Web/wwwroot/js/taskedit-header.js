import { h, ask } from './dom.js';
import { lockIcon } from './taskedit-lock.js';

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

/** A title on one line: every run of line breaks (\n, \r\n, \r) becomes one space. Other text is kept. */
export function oneLineTitle(value) {
  return typeof value === 'string' ? value.replace(/[\r\n]+/g, ' ') : value;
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
 * `multiline` (phone layout) makes the title a 2-line textarea instead of an input; it takes no line breaks
 * (Enter is ignored and pasted line breaks become spaces), so the saved title stays on one line.
 * Returns the element with `refresh()`, `setState(state)`, `requestSave()`, `mode` ({ isNew, number, state }) and
 * `parts` (the number, pill, unsaved note, title, error and button elements, so the phone layout can place them).
 */
export function editHeader({ store, number, state = 'open', readOnly = false, onSave, isNew = false, onCreate,
  onCreated, onTriage, onAddToPool, onClose, onReopen, confirm = ask, saver = null, multiline = false,
  trackerUrl = null, issue = null, openTracker = url => globalThis.open?.(url, '_blank', 'noopener,noreferrer') } = {}) {
  const mode = { isNew: !!isNew, number, state: isNew ? 'draft' : state };
  const pill = h('span', { class: 'te-pill', 'data-part': 'te-state' });
  const title = multiline
    ? h('textarea', { class: 'te-title te-title-multi', rows: '2', 'aria-label': 'Title', 'data-part': 'te-title', value: store.get('title') ?? '' })
    : h('input', { class: 'te-title', type: 'text', 'aria-label': 'Title', 'data-part': 'te-title', value: store.get('title') ?? '' });
  if (readOnly) { title.readOnly = true; title.setAttribute('readonly', ''); title.className += ' is-locked'; }
  const lock = readOnly ? lockIcon('te-title-lock') : null;
  const numberEl = h('span', { class: 'te-number', 'data-part': 'te-number' });
  const note = h('span', { class: 'te-unsaved', 'data-part': 'te-unsaved', role: 'status' });
  const error = h('span', { class: 'te-error', 'data-part': 'te-error', role: 'alert' });
  const showError = e => { error.textContent = e ? (e.message || String(e)) : ''; error.hidden = !e; };
  error.hidden = true;
  const act = async work => {
    try { await work(); showError(null); return true; } catch (e) { showError(e); return false; }
  };

  const triage = h('button', { type: 'button', class: 'bt te-triage-btn', 'data-part': 'te-triage', onclick: () => { if (onTriage) act(() => onTriage()); } }, 'Triage');
  const pool = h('button', { type: 'button', class: 'bt te-pool-btn', 'data-part': 'te-add-pool', onclick: () => { if (onAddToPool) act(() => onAddToPool()); } }, 'Add to pool');
  // Triage and Add to pool are hidden when the caller gives no handler, so no button does nothing.
  triage.hidden = !onTriage;
  pool.hidden = !onAddToPool;
  const close = h('button', { type: 'button', class: 'bt te-close', 'data-part': 'te-close', onclick: async () => {
    if (mode.isNew) return;
    // Tracker projects close in the tracker: open its link, no confirm and no request of ours.
    if (readOnly) { if (trackerUrl) openTracker(trackerUrl); return; }
    if (mode.state === 'closed') {
      if (!onReopen) return;
      if (await act(() => onReopen(mode.number))) el.setState('open');
      return;
    }
    if (!onClose) return;
    if (!(await confirm(CLOSE_QUESTION))) return;
    if (await act(() => onClose(mode.number))) el.setState('closed');
  } }, 'Close');
  const discard = h('button', { type: 'button', class: 'bt te-discard', 'data-part': 'te-discard', onclick: () => store.discard() }, 'Discard');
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
  const save = h('button', { type: 'button', class: 'bt p te-save', 'data-part': 'te-save', onclick: requestSave }, 'Save');
  // Tracker projects: the primary action is a link to the tracker, and there is nothing to save or discard.
  const tracker = h('a', { class: 'bt p te-tracker-link', 'data-part': 'te-open-tracker', href: trackerUrl || undefined,
    target: '_blank', rel: 'noopener noreferrer' }, 'Open in tracker');
  if (!trackerUrl) tracker.setAttribute('aria-disabled', 'true');
  tracker.hidden = !readOnly;
  if (readOnly) { save.hidden = true; discard.hidden = true; }
  if (multiline) {
    // The 2-line textarea only wraps: Enter adds no line break, and pasted line breaks become spaces.
    title.addEventListener('keydown', ev => { if (ev?.key === 'Enter') ev.preventDefault?.(); });
  }
  title.addEventListener('input', () => {
    if (readOnly) return;
    if (multiline) { const flat = oneLineTitle(title.value); if (flat !== title.value) title.value = flat; }
    store.set('title', title.value);
  });

  // A task taken in from a GitHub issue links to it (task 625).
  const issueLink = issue ? h('a', { class: 'chip te-issue-link', 'data-part': 'te-github', href: issue.url, target: '_blank', rel: 'noopener noreferrer' }, issue.text + ' ↗') : null;
  const el = h('div', { class: 'te-head-row' },
    numberEl, title, lock, pill, note, issueLink,
    h('span', { class: 'te-actions' }, triage, pool, close, discard, save, tracker), error);

  el.mode = mode;
  el.parts = { number: numberEl, pill, note, title, error, triage, pool, close, discard, save, tracker };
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
    close.disabled = mode.isNew || (readOnly ? !trackerUrl : !(closed ? onReopen : onClose));
    close.textContent = readOnly ? 'Close in tracker' : closed ? 'Reopen' : 'Close';
    close.className = closed && !readOnly ? 'bt p te-close' : 'bt te-close';
    save.className = closed ? 'bt te-save' : 'bt p te-save';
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
