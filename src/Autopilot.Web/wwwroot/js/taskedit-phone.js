import { h } from './dom.js';
import { section } from './taskedit-section.js';
import { SECTION_NAMES } from './taskedit-panel.js';

/** The touch / phone query of docs/ui-tokens.md: a coarse pointer or a phone width (375px is one). */
export const PHONE_QUERY = '(pointer: coarse), (max-width: 640px)';

/** The first accordion (Text, then the side panel sections) and the second one (History, Comments). */
export const ACCORDION = ['Text', ...SECTION_NAMES];
export const SECOND_ACCORDION = ['History', 'Comments'];

/** Store fields and the accordion section that shows them, for the changed marker. */
const FIELD_SECTION = { title: 'Text', text: 'Text', labels: 'Labels', paths: 'Paths', parent: 'Parent group' };

/** True when the task edit page uses the phone layout: a `.touch` root or the touch / phone query. */
export function isPhoneLayout(win = globalThis) {
  if (win?.document?.documentElement?.classList?.contains?.('touch')) return true;
  return !!win?.matchMedia?.(PHONE_QUERY)?.matches;
}

/**
 * The accordion sections open by default: Text always, plus every section with an error or a changed marker.
 * `markers` maps a section name to { error, changed }. Names not in `names` are ignored. Keeps the order of `names`.
 */
export function defaultOpen(names = ACCORDION, markers = {}) {
  return names.filter(name => name === 'Text' || !!(markers?.[name]?.error || markers?.[name]?.changed));
}

/** Changed markers per section from the store's changed fields (title and text belong to Text). */
export function changedMarkers(changedFields = []) {
  const out = {};
  for (const field of changedFields) {
    const name = FIELD_SECTION[field];
    if (name) out[name] = { ...(out[name] || {}), changed: true };
  }
  return out;
}

/**
 * Items of the More bottom sheet, in order: Add to pool, Triage again, Close task (Reopen task when closed),
 * and Open in tracker only for tracker projects. Each item is { id, label }.
 */
export function moreItems({ tracker = false, closed = false } = {}) {
  const items = [
    { id: 'add-pool', label: 'Add to pool' },
    { id: 'triage', label: 'Triage again' },
    { id: 'close', label: tracker ? 'Close in tracker' : closed ? 'Reopen task' : 'Close task' },
  ];
  if (tracker) items.push({ id: 'tracker', label: 'Open in tracker' });
  return items;
}

/**
 * Phone layout of the task edit page (single column). `head` is the header from taskedit-header.js (built with
 * `multiline`); its number, state pill, unsaved note, title, error, Discard and Save are placed here and keep working.
 * Builds a task bar (back, number, pill, unsaved), the title, the accordion (Text = `editor`, then the `panel`
 * sections), a second accordion (History, Comments), a sticky bottom bar (Discard, Triage, Save, More) and the More
 * sheet. Triage, Add to pool and Close use the header buttons, so the same rules (disabled, confirm) apply.
 * `tracker` adds Open in tracker (a link to `trackerUrl`). `markers` adds error / changed markers per section.
 * Returns { top, body, bar, sheet, sections, openSheet(), closeSheet(), sync() }.
 */
export function phoneLayout({ head, store, editor, panel, history, comments, spec = null, tracker = false, trackerUrl = null,
  onBack, markers = {} } = {}) {
  const p = head.parts;
  const back = h('button', { type: 'button', class: 'te-back', 'data-part': 'te-back', 'aria-label': 'Back to the task list',
    onclick: () => (onBack ? onBack() : globalThis.history?.back?.()) }, '‹');
  const top = h('div', { class: 'te-taskbar', 'data-part': 'te-taskbar' }, back, p.number, p.pill, p.note);
  const titleRow = h('div', { class: 'te-title-row', 'data-part': 'te-title-row' }, p.title, p.error);

  const all = { ...changedMarkers(store.changed()) };
  for (const [name, m] of Object.entries(markers || {})) all[name] = { ...(all[name] || {}), ...m };
  for (const name of SECTION_NAMES) if (panel.sections[name]?.isChanged) all[name] = { ...(all[name] || {}), changed: true };
  const open = new Set(defaultOpen(ACCORDION, all));

  const sections = { Text: section({ label: 'Text', body: editor }) };
  for (const name of SECTION_NAMES) sections[name] = panel.sections[name];
  const accordion = h('div', { class: 'te-accordion', 'data-part': 'te-accordion' });
  for (const name of ACCORDION) {
    const s = sections[name];
    if (!s.disabled) s.toggle(open.has(name));
    if (all[name]?.changed) s.setChanged(true);
    if (all[name]?.error) { if (s.classList) s.classList.add('has-error'); else s.className += ' has-error'; }
    accordion.append(s);
  }
  sections.History = section({ label: 'History', body: history });
  sections.Comments = section({ label: 'Comments', body: comments });
  if (spec) sections.Spec = section({ label: 'Spec', body: spec });
  const second = h('div', { class: 'te-accordion', 'data-part': 'te-accordion-2' }, ...(spec ? [sections.Spec] : []), sections.History, sections.Comments);
  const body = h('div', { class: 'te-phone-body' }, titleRow, accordion, second);

  const triage = h('button', { type: 'button', class: 'te-bar-triage', 'data-part': 'te-bar-triage', onclick: () => p.triage.click() }, 'Triage');
  const more = h('button', { type: 'button', class: 'te-more', 'data-part': 'te-more', 'aria-haspopup': 'dialog', 'aria-expanded': 'false' }, 'More');
  // Tracker projects have no Save or Discard: the primary action is the link to the tracker.
  const bar = h('div', { class: 'te-bottombar', 'data-part': 'te-bottombar' },
    ...(tracker ? [triage, p.tracker, more] : [p.discard, triage, p.save, more]));

  const list = h('div', { class: 'te-sheet-list' });
  const cancel = h('button', { type: 'button', class: 'te-sheet-cancel', 'data-part': 'te-sheet-cancel' }, 'Cancel');
  const panelEl = h('div', { class: 'te-sheet', 'data-part': 'te-sheet', role: 'dialog', 'aria-modal': 'true', 'aria-label': 'More actions' },
    list, cancel);
  const backdrop = h('div', { class: 'te-sheet-backdrop', 'data-part': 'te-sheet-backdrop' });
  const sheet = h('div', { class: 'te-sheet-layer', 'data-part': 'te-sheet-layer' }, backdrop, panelEl);
  sheet.hidden = true;

  const run = { 'add-pool': () => p.pool.click(), triage: () => p.triage.click(), close: () => p.close.click() };
  const source = { 'add-pool': p.pool, triage: p.triage, close: p.close };
  const closeSheet = () => { sheet.hidden = true; more.setAttribute('aria-expanded', 'false'); };
  const fill = () => {
    list.replaceChildren();
    for (const item of moreItems({ tracker, closed: head.mode.state === 'closed' })) {
      let el;
      if (item.id === 'tracker') {
        el = h('a', { class: 'te-sheet-item', 'data-part': 'te-sheet-tracker', href: trackerUrl || undefined, target: '_blank', rel: 'noopener' }, item.label);
        if (!trackerUrl) el.setAttribute('aria-disabled', 'true');
        el.addEventListener('click', () => closeSheet());
      } else {
        el = h('button', { type: 'button', class: 'te-sheet-item', 'data-part': 'te-sheet-' + item.id,
          onclick: async () => { closeSheet(); await run[item.id](); } }, item.label);
        el.disabled = !!source[item.id].disabled || !!source[item.id].hidden;
      }
      list.append(el);
    }
  };
  const openSheet = () => {
    fill(); sheet.hidden = false; more.setAttribute('aria-expanded', 'true');
    // Move focus into the sheet so Escape (handled on the layer) works.
    const first = list.firstChild;
    if (first?.focus) first.focus(); else cancel.focus?.();
  };
  more.addEventListener('click', () => (sheet.hidden ? openSheet() : closeSheet()));
  cancel.addEventListener('click', closeSheet);
  backdrop.addEventListener('click', closeSheet);
  sheet.addEventListener('keydown', ev => { if (ev?.key === 'Escape') closeSheet(); });

  const sync = () => { triage.disabled = !!p.triage.disabled || !!p.triage.hidden; };
  const setState = head.setState;
  head.setState = s => { setState(s); sync(); if (!sheet.hidden) fill(); };
  store.subscribe(sync);
  sync();
  return { top, body, bar, sheet, sections, openSheet, closeSheet, sync };
}
