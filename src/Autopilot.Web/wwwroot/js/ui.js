// Shared components of the new look (D-050): filter chips, the sortable table header and status dots.
// The classes are styled in app.css; docs/knowledge/ui/look-base.md lists them. Pages build with these, not their own copies.
import { h, append } from './dom.js';

let openChip = null;
const closeOpen = () => { if (openChip) openChip.close(); };
if (typeof globalThis.document?.addEventListener === 'function') {
  document.addEventListener('click', ev => { if (openChip && !openChip.contains(ev.target)) closeOpen(); });
  document.addEventListener('keydown', ev => { if (ev.key === 'Escape' && openChip) { const btn = openChip.button; closeOpen(); btn.focus(); } });
}

/**
 * A filter chip: a 28px button with a small uppercase label and the chosen value ("All", one value's text or "3 of 5"),
 * and a 230px menu of checkboxes, each with its count; the first box is "all" (nothing chosen). A chip that narrows the
 * list gets .set (blue border, --sel tint).
 * options: [{ value, text, count }]; selected: the chosen values; onChange(values) after each tick.
 * Returns the element with value(), choose(values) and update(options) (new counts, same choice).
 */
export function filterChip({ key, label, options = [], selected = [], allText = 'All', onChange } = {}) {
  let chosen = new Set(selected.map(String));
  let list = options;
  const valueText = h('span', { class: 'dd-value' });
  const button = h('button', { type: 'button', class: 'dd-btn', 'aria-haspopup': 'true', 'aria-expanded': 'false' },
    h('span', { class: 'dd-label' }, label), valueText);
  const menu = h('div', { class: 'dd-menu', role: 'group', 'aria-label': label, hidden: true });
  const el = h('div', { class: 'dd', 'data-filter': key }, button, menu);
  el.button = button;

  const paint = () => {
    const picked = list.filter(o => chosen.has(String(o.value)));
    valueText.textContent = !picked.length || picked.length === list.length ? 'All'
      : picked.length === 1 ? picked[0].text : `${picked.length} of ${list.length}`;
    button.classList.toggle('set', picked.length > 0 && picked.length < list.length);
  };
  const tick = () => { paint(); if (onChange) onChange([...chosen]); };
  const draw = () => {
    const total = list.reduce((n, o) => n + (Number(o.count) || 0), 0);
    const all = h('input', { type: 'checkbox', checked: chosen.size === 0 });
    all.addEventListener('change', () => { if (all.checked) { chosen.clear(); draw(); tick(); } else all.checked = true; });
    const rows = list.map(o => {
      const box = h('input', { type: 'checkbox', value: String(o.value), checked: chosen.has(String(o.value)) });
      box.addEventListener('change', () => {
        if (box.checked) chosen.add(String(o.value)); else chosen.delete(String(o.value));
        all.checked = chosen.size === 0;
        tick();
      });
      return h('label', {}, box, o.text, o.count === undefined ? null : h('span', { class: 'n' }, String(o.count)));
    });
    menu.replaceChildren(h('label', { class: 'all' }, all, allText, h('span', { class: 'n' }, String(total))), ...rows);
  };

  el.close = () => { menu.hidden = true; button.setAttribute('aria-expanded', 'false'); if (openChip === el) openChip = null; };
  button.addEventListener('click', ev => {
    if (ev && ev.stopPropagation) ev.stopPropagation();
    if (!menu.hidden) { el.close(); return; }
    closeOpen();
    menu.hidden = false; button.setAttribute('aria-expanded', 'true'); openChip = el;
  });
  el.value = () => [...chosen];
  el.choose = values => { chosen = new Set((values || []).map(String)); draw(); paint(); };
  el.update = next => { list = next; draw(); paint(); };
  draw(); paint();
  return el;
}

/**
 * The sortable table header: one cell per column (role=columnheader with aria-sort), a button in each sortable one.
 * A click on the sorted column flips the direction; another column sorts ascending. The arrow marks the sorted column.
 * columns: [{ key, text, align: 'end', sortable: false, cls: 'extra classes' }]; sort: { key, dir: 'asc' | 'desc' }; onSort({ key, dir }).
 * The page sets grid-template-columns on .sort-head to match its rows. Returns the element with setSort(sort).
 */
export function sortHeader({ columns = [], sort = { key: null, dir: 'asc' }, onSort } = {}) {
  let state = { ...sort };
  const el = h('div', { class: 'sort-head', role: 'row' });
  const cells = columns.map(c => {
    const arrow = h('span', { class: 'sort-arrow', 'aria-hidden': 'true' });
    const cell = h('span', { role: 'columnheader', class: [c.align === 'end' ? 'end' : null, c.cls].filter(Boolean).join(' ') || null });
    if (c.sortable === false) append(cell, [c.text]);
    else {
      const btn = h('button', { type: 'button', 'data-sort': c.key }, c.text, arrow);
      btn.addEventListener('click', () => {
        state = state.key === c.key ? { key: c.key, dir: state.dir === 'asc' ? 'desc' : 'asc' } : { key: c.key, dir: 'asc' };
        paint();
        if (onSort) onSort({ ...state });
      });
      cell.append(btn);
    }
    return { c, cell, arrow };
  });
  const paint = () => {
    for (const { c, cell, arrow } of cells) {
      const on = state.key === c.key;
      cell.setAttribute('aria-sort', on ? (state.dir === 'desc' ? 'descending' : 'ascending') : 'none');
      arrow.textContent = on ? (state.dir === 'desc' ? '▼' : '▲') : '';
    }
  };
  el.append(...cells.map(x => x.cell));
  el.setSort = next => { state = { ...next }; paint(); };
  paint();
  return el;
}

/** Dot states: ok = done, now = the agent works (pulses), wait = waits for you or failed, human = asks a person, paused = a usage limit, skip, '' = not reached. */
export const DOT_STATES = ['ok', 'now', 'wait', 'human', 'paused', 'skip'];

/** A 12px status dot with an accessible label. */
export function statusDot(state = '', label = '', title = null) {
  const el = h('span', { class: state ? `dot ${state}` : 'dot', 'data-state': state, title, role: label ? 'img' : null, 'aria-label': label || null, 'aria-hidden': label ? null : 'true' });
  if (el.dataset) el.dataset.state = state;
  return el;
}

/** Moves a dot to a new state; only a real change flashes it once (the .flash class ends after the animation). */
export function setDot(el, state = '', label) {
  const before = el.dataset.state ?? '';
  if (label !== undefined) el.setAttribute('aria-label', label);
  if (before === state) return el;
  for (const s of DOT_STATES) el.classList.remove(s);
  el.classList.remove('flash');
  if (state) el.classList.add(state);
  el.dataset.state = state;
  void el.offsetWidth; // restart the flash if it is still running
  el.classList.add('flash');
  if (typeof el.addEventListener === 'function') el.addEventListener('animationend', () => el.classList.remove('flash'), { once: true });
  return el;
}
