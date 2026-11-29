import { h } from './dom.js';

const STATES = { open: 'Open', closed: 'Closed', draft: 'Draft' };

/** Text of the unsaved indicator for a store. */
export function indicatorText(store) {
  const list = store.changedLabels();
  return list.length ? `Unsaved: ${list.join(', ')}` : 'All changes saved';
}

/**
 * Header of the task edit page: number, title input, state pill, unsaved indicator, Discard and Save.
 * `onSave` does the work (supplied by the caller); on success the store is marked saved.
 * Returns the element with `refresh()` and `setState(state)`.
 */
export function editHeader({ store, number, state = 'open', readOnly = false, onSave } = {}) {
  const pill = h('span', { class: 'te-pill', 'data-part': 'te-state' });
  const title = h('input', { class: 'te-title', type: 'text', 'aria-label': 'Title', 'data-part': 'te-title', value: store.get('title') ?? '' });
  if (readOnly) { title.readOnly = true; title.setAttribute('readonly', ''); }
  const note = h('span', { class: 'te-unsaved', 'data-part': 'te-unsaved', role: 'status' });
  const discard = h('button', { type: 'button', class: 'te-discard', 'data-part': 'te-discard', onclick: () => store.discard() }, 'Discard');
  const save = h('button', { type: 'button', class: 'primary te-save', 'data-part': 'te-save', onclick: async () => {
    try { await onSave?.(); } catch { return; }
    store.markSaved();
  } }, 'Save');
  title.addEventListener('input', () => { if (!readOnly) store.set('title', title.value); });

  const el = h('div', { class: 'te-head-row' },
    h('span', { class: 'te-number', 'data-part': 'te-number' }, number === undefined || number === null ? '' : `#${number}`),
    title, pill, note, h('span', { class: 'te-actions' }, discard, save));

  el.setState = s => {
    const key = String(s || 'open').toLowerCase();
    pill.textContent = STATES[key] || STATES.open;
    pill.className = 'te-pill te-pill-' + (STATES[key] ? key : 'open');
  };
  el.refresh = () => {
    const dirty = store.isDirty();
    save.disabled = !dirty;
    discard.disabled = !dirty;
    note.textContent = indicatorText(store);
    note.className = 'te-unsaved' + (dirty ? ' is-dirty' : '');
    const t = store.get('title') ?? '';
    if (title.value !== t) title.value = t;
  };
  el.setState(state);
  el.refresh();
  store.subscribe(el.refresh);
  return el;
}
