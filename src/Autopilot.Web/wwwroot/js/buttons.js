import { h, svgIcon } from './dom.js';

/**
 * The one button system (task 646, frame 0). Builders for the .bt family in app.css; the markup is plain buttons,
 * so a page may also write the classes by hand. A 14px icon sits on the left; icon-only buttons need a title.
 */

/** Path data (16 x 16 box) of the icons the toolbars use. */
export const ICONS = {
  plus: 'M8 3v10M3 8h10',
  columns: 'M2 3h12M2 8h12M2 13h12',
  select: 'M3.5 2h9a1.5 1.5 0 0 1 1.5 1.5v9a1.5 1.5 0 0 1-1.5 1.5h-9A1.5 1.5 0 0 1 2 12.5v-9A1.5 1.5 0 0 1 3.5 2zM5 8l2 2 4-4',
  refresh: 'M13 8a5 5 0 1 1-1.5-3.5M13 2v3h-3',
};

export const icon = name => ICONS[name] ? svgIcon(ICONS[name], 14, 16) : null;

/**
 * One button. kind: 'secondary' (default), 'primary', 'text', 'danger'; iconOnly needs `title`.
 * pressed: true or false makes it a toggle (aria-pressed, the label never changes). disabled with `title` gives the reason.
 */
export function btn({ label, kind = 'secondary', icon: name = null, iconOnly = false, pressed = null, title = null, disabled = false, attrs = {}, onclick = null } = {}) {
  const cls = `bt${kind === 'primary' ? ' p' : kind === 'text' ? ' g' : kind === 'danger' ? ' dz' : ''}${iconOnly ? ' i' : ''}${attrs.class ? ' ' + attrs.class : ''}`;
  const { class: _drop, ...rest } = attrs;
  const b = h('button', { type: 'button', ...rest, class: cls, title, disabled, 'aria-pressed': pressed === null ? null : String(!!pressed), 'aria-label': iconOnly ? (rest['aria-label'] || title || label) : rest['aria-label'], onclick },
    name ? icon(name) : null, iconOnly ? null : label);
  return b;
}

/** Sets the pressed state of a toggle button (aria-pressed only; the label stays). */
export const setPressed = (button, on) => button.setAttribute('aria-pressed', String(!!on));

/**
 * The segmented filter: one of several, counts in muted text. items: [{ value, label, count, hot, on }]; onPick(value).
 * Returns the group element; `update(items)` redraws it.
 */
export function segmented({ items, onPick, label = 'Filter', attrs = {} }) {
  const root = h('div', { class: 'bt-seg', role: 'group', 'aria-label': label, ...attrs });
  const draw = list => {
    root.replaceChildren();
    for (const it of list) {
      root.append(h('button', { type: 'button', class: `bt-seg-item${it.hot ? ' hot' : ''}`, 'aria-pressed': String(!!it.on), 'data-value': it.value, title: it.title ?? null, onclick: () => onPick(it.value) },
        it.label, it.count === undefined || it.count === null ? null
          : h('span', { class: 'bt-c' }, String(it.count), it.of === undefined || it.of === null ? null : h('span', { class: 'bt-of' }, ` of ${it.of}`))));
    }
  };
  draw(items);
  root.update = draw;
  return root;
}
