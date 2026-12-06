import { h } from './dom.js';

const LINE = /^Paths[ \t]*:[ \t]*(.*)$/mi;
const ALL_LINES = /^Paths[ \t]*:.*(\r?\n)?/gmi;

/** Trims, drops empty and duplicate paths, keeps the order. */
export function normalizePaths(list) {
  const out = [];
  for (const raw of list || []) {
    const p = String(raw ?? '').trim().replace(/^`+|`+$/g, '').trim();
    if (p && !out.includes(p)) out.push(p);
  }
  return out;
}

/** Reads the 'Paths: a, b' line(s) of a text. Returns [] when there is none. */
export function parsePathsLine(text) {
  const found = [];
  for (const m of String(text ?? '').matchAll(new RegExp(LINE.source, 'gmi'))) found.push(...m[1].split(/[,;]/));
  return normalizePaths(found);
}

/** Writes the paths into the 'Paths:' line: replaces the first one, removes it when empty, or appends it at the end. */
export function writePathsLine(text, paths) {
  const src = String(text ?? '');
  const list = normalizePaths(paths);
  const line = `Paths: ${list.join(', ')}`;
  if (LINE.test(src)) {
    let first = true;
    return src.replace(ALL_LINES, (m, nl) => {
      if (first && list.length) { first = false; return line + (nl || ''); }
      first = false;
      return '';
    });
  }
  if (!list.length) return src;
  const nl = src.includes('\r\n') ? '\r\n' : '\n';
  if (!src.trim()) return line;
  return src.replace(/(\r?\n)*$/, '') + nl + nl + line;
}

/**
 * Path chips: a mono chip per path with a remove button and an add input. Enter or comma adds, empty and
 * duplicate paths are ignored. `onChange(paths)` runs on every user edit; `setPaths(list)` redraws from
 * outside and never calls onChange, so syncing with the text cannot loop. Stays editable in tracker projects.
 */
export function PathChips(paths, onChange) {
  let current = normalizePaths(paths);
  const el = h('div', { class: 'te-paths' });

  const commit = next => { current = next; draw(); if (onChange) onChange(current.slice()); };
  const add = value => {
    const fresh = normalizePaths(String(value ?? '').split(',')).filter(p => !current.includes(p));
    if (!fresh.length) return false;
    commit([...current, ...fresh]);
    return true;
  };

  function draw() {
    el.replaceChildren();
    const chips = h('div', { class: 'te-chips', role: 'list' });
    for (const p of current) {
      chips.append(h('span', { class: 'te-chip te-path-chip', role: 'listitem' },
        h('span', { class: 'te-chip-text te-path-text' }, p),
        h('button', { type: 'button', class: 'te-chip-x te-path-x', 'aria-label': `Remove ${p}`,
          onclick: () => commit(current.filter(x => x !== p)) }, '×')));
    }
    if (!current.length) chips.append(h('span', { class: 'te-labels-empty' }, 'No paths'));
    el.append(chips);

    const input = h('input', { type: 'text', class: 'te-path-input mono', 'aria-label': 'Add a path', placeholder: 'src/Billing/**' });
    input.value = '';
    const submit = () => { const v = input.value; input.value = ''; add(v); };
    input.addEventListener('keydown', ev => {
      if (ev.key === 'Enter' || ev.key === ',') { if (ev.preventDefault) ev.preventDefault(); submit(); }
      else if (ev.key === 'Escape') { if (ev.preventDefault) ev.preventDefault(); input.value = ''; }
    });
    el.append(h('div', { class: 'te-label-row' }, input,
      h('button', { type: 'button', class: 'bt te-path-add', onclick: submit }, 'Add')));
  }

  el.getPaths = () => current.slice();
  el.setPaths = list => {
    const next = normalizePaths(list);
    if (next.join('\n') === current.join('\n')) return;
    current = next; draw();
  };
  draw();
  return el;
}
