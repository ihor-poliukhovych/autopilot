import { h, clear, put, ask } from './dom.js';

/** Tab and Shift+Tab stay inside the dialog (the same rule as the confirm dialogs). */
export function trapTab(dialog, ev) {
  if (ev.key !== 'Tab') return;
  const items = [...dialog.querySelectorAll('button, a[href], input, select, textarea, summary, [tabindex]:not([tabindex="-1"])')].filter(el => !el.disabled && !el.hidden && !el.closest('[hidden]'));
  if (!items.length) return;
  const first = items[0];
  const last = items[items.length - 1];
  if (ev.shiftKey && (document.activeElement === first || !dialog.contains(document.activeElement))) { ev.preventDefault(); last.focus(); }
  else if (!ev.shiftKey && document.activeElement === last) { ev.preventDefault(); first.focus(); }
}

/**
 * The pool settings dialog (#618). It is a native modal dialog of its own, outside the page body that the live refresh
 * redraws, so a refresh never touches it or the values typed in it.
 *
 * - `content`: the settings (an element); `isDirty()`: whether there are unsaved values;
 * - `save()`: resolves to a list of error sentences (the dialog stays open and shows them) or to [] when saved.
 * - `returnFocus()`: the element to focus on close (looked up late: the card behind may have been redrawn).
 * Returns { close, element, setError }.
 */
export function openSettingsDialog({ content, isDirty, save, returnFocus, onClose, discard = confirmDiscard }) {
  const errors = h('div', { class: 'pool-dlg-errors', role: 'alert', id: 'pool-dlg-errors', hidden: true });
  const dialog = h('dialog', { class: 'pool-dlg', id: 'pool-settings-dialog', role: 'dialog', 'aria-modal': 'true', 'aria-labelledby': 'pool-dlg-title' });
  let closed = false;
  let saving = false;

  const finish = async (silent = false) => {
    if (closed) return;
    closed = true;
    if (dialog.open) dialog.close();
    dialog.remove();
    if (silent) return;
    // The card behind is drawn again first; then the new Change button gets the focus.
    try { await onClose?.(); } finally { returnFocus?.()?.focus(); }
  };
  const setError = list => {
    clear(errors);
    errors.hidden = !list.length;
    put(errors, list.map(text => h('p', {}, text)));
  };
  const submit = async () => {
    if (saving) return;
    saving = true;
    saveButton.disabled = true;
    try {
      const problems = await save();
      if (problems.length) setError(problems);
      else { setError([]); await finish(); }
    } finally { saving = false; saveButton.disabled = false; }
  };
  const requestClose = async () => {
    if (closed) return;
    if (isDirty() && !(await discard())) return;
    finish();
  };

  const saveButton = h('button', { type: 'button', class: 'primary', 'data-part': 'pool-dlg-save', onclick: submit }, 'Save');
  const closeButton = h('button', { type: 'button', 'data-part': 'pool-dlg-close', onclick: requestClose }, 'Close');
  put(dialog,
    h('div', { class: 'pool-dlg-head' }, h('h2', { id: 'pool-dlg-title' }, 'Pool settings'),
      h('button', { type: 'button', class: 'pool-dlg-x', 'aria-label': 'Close', onclick: requestClose }, '×')),
    h('div', { class: 'pool-dlg-body' }, content),
    errors,
    h('div', { class: 'pool-dlg-foot' }, closeButton, saveButton));
  // Escape asks first when there is something unsaved; the browser's own close is held back.
  dialog.addEventListener('cancel', ev => { ev.preventDefault(); requestClose(); });
  dialog.addEventListener('keydown', ev => trapTab(dialog, ev));
  document.body.append(dialog);
  dialog.showModal();
  dialog.querySelector('input, select, textarea, button')?.focus();
  return { close: finish, discard: () => finish(true), element: dialog, setError, submit, requestClose };
}

/**
 * What Save does: checks the draft, sends the fields that changed in one request (`send(change)`), and returns the
 * sentences to show in the dialog, or [] when it is saved (or nothing changed). The dialog stays open on any sentence.
 */
export async function saveSession(session, send) {
  const { change, errors } = session.collect();
  if (errors.length) return errors;
  if (!Object.keys(change).length) return [];
  try { await send(change); } catch (e) { return [e.message]; }
  return [];
}

/** "Discard your changes?" The answer is true to close and lose them. */
export function confirmDiscard() {
  return ask({ title: 'Discard unsaved changes?', confirm: 'Discard', cancel: 'Keep editing', danger: true,
    body: h('p', {}, 'The settings you changed have not been saved.') });
}
