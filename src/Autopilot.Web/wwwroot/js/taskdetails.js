import { h, clear, put } from './dom.js';

// The Details window of the task panel. The line under the title says the main facts; this window holds the
// rest: the triage reason, state, labels, parent, depends on, created and updated, the branch, budget and agent runs,
// the active time, events, last activity, the models and the history. The Task tab (tasks.js) fills the slots, the panel
// (pipeline.js) draws them on every tab.

/** The elements the Task tab fills, kept on its container so that the panel of any tab can show them. */
export function detailSlots(container) {
  if (!container.detailSlots) {
    container.detailSlots = { group: h('span', { class: 'pdl-group', hidden: true }), updated: h('span', { class: 'pdl-updated', hidden: true }), body: h('div', { class: 'details-facts stack', 'data-part': 'details-facts' }) };
  }
  return container.detailSlots;
}

let detailsNow = null; // { id, dialog, link }: the window that is open now, moved to the body while it is open

export const detailsOpenFor = id => !!detailsNow && detailsNow.id === String(id);

/** The panel of this task that is in the page now, or null: the panel may have been drawn again, or show another task. */
function panelOf(id) {
  const panels = globalThis.document && typeof document.querySelectorAll === 'function' ? [...document.querySelectorAll('.pdetail')] : [];
  return panels.find(p => p.getAttribute('data-task') === id) || null;
}

// Back to the list on a phone stops the hashchange before it gets here (listNavigation), so popstate is listened to as well.
const MOVES = ['popstate', 'hashchange'];

/** Closes the open window, for a move to another task or page. */
export function closeDetails() {
  if (detailsNow && detailsNow.dialog.open) detailsNow.dialog.close();
}

const detailsContent = (meta, body) => [meta.length ? h('div', { class: 'meta details-meta', 'data-part': 'details-meta' }, meta) : null, body];

/**
 * The window of a panel that is being drawn: a closed dialog with a title and ✕, then the body (`meta` facts of the panel,
 * then the Task tab's slot). It reuses the modal classes of the pool settings window (.pool-dlg), whose body already
 * scrolls inside the fixed dialog. When the window of this task is open, it stays the one window: it gets the new facts
 * and null is returned. A window open for another task is closed.
 */
export function detailsDialog(id, { meta = [], body = null } = {}) {
  if (detailsOpenFor(id)) {
    // Only what changed is replaced, so the focus and an open History inside the window stay.
    const holder = detailsNow.dialog.detailsBody;
    const [facts, own] = detailsContent(meta, body);
    holder.querySelector('[data-part="details-meta"]')?.remove();
    if (own && own.parentNode !== holder) put(clear(holder), own);
    if (facts) holder.prepend(facts);
    return null;
  }
  closeDetails();
  const titleId = `details-title-${id}`;
  const dialog = h('dialog', { class: 'pool-dlg details-dlg pdetail-meta', 'data-part': 'details-dialog', role: 'dialog', 'aria-modal': 'true', 'aria-labelledby': titleId });
  const close = () => { if (dialog.open) dialog.close(); };
  dialog.detailsBody = h('div', { class: 'pool-dlg-body' }, detailsContent(meta, body));
  dialog.append(
    h('div', { class: 'pool-dlg-head' }, h('h2', { id: titleId }, 'Details'),
      h('button', { type: 'button', class: 'bt i pico', 'data-part': 'close-details', 'aria-label': 'Close', title: 'Close', onclick: close }, '✕')),
    dialog.detailsBody);
  // Escape makes the browser close a modal dialog itself; a click on the backdrop is a click on the dialog element.
  dialog.addEventListener('click', ev => { if (ev.target === dialog) close(); });
  dialog.addEventListener('close', () => {
    const state = detailsNow;
    if (!state || state.dialog !== dialog) return;
    detailsNow = null;
    for (const move of MOVES) globalThis.removeEventListener?.(move, closeDetails);
    dialog.remove?.();
    // Back into the panel of this task, so its link opens the window again. When the page shows something else, it is dropped.
    const panel = panelOf(state.id);
    if (!panel) {
      const next = state.link.isConnected !== false ? state.link : document.querySelector('.pdetail [data-part="open-details"]');
      next?.focus?.();
      return;
    }
    panel.append(dialog);
    panel.querySelector('[data-part="open-details"]')?.focus();
  });
  return dialog;
}

/** Opens the window over the page. It moves to the body, so a redraw of the panel does not close it; a move to another address does. */
export function openDetails(id, dialog, link) {
  if (dialog.open) return;
  detailsNow = { id: String(id), dialog, link };
  if (globalThis.document && document.body) document.body.append(dialog);
  for (const move of MOVES) globalThis.addEventListener?.(move, closeDetails);
  dialog.showModal();
  dialog.querySelector?.('[data-part="close-details"]')?.focus?.();
}
