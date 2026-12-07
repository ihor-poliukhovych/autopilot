import { h } from './dom.js';

const LINE = /^Labels:[ \t]*(.*)$/mi;

/** Suggestions: a fixed label, or a placeholder (`prefix` + a typed id) that puts the chip in edit mode. */
export const SUGGESTIONS = [
  { text: 'ui', label: 'ui' },
  { text: 'pool', label: 'pool' },
  { text: 'depends-on:<id>', prefix: 'depends-on:', hint: 'id' },
  { text: 'slice-of-N', prefix: 'slice-of-', hint: 'N' },
  { text: 'needs-human', label: 'needs-human' },
];

/** Reads the 'Labels: a, b' line of a text. Returns [] when there is none. */
export function parseLabelsLine(text) {
  const m = LINE.exec(String(text ?? ''));
  if (!m) return [];
  return normalize(m[1].split(','));
}

/** Writes the labels into the 'Labels:' line: replaces it, removes it when empty, or inserts it (below a leading heading, else on top). */
export function writeLabelsLine(text, labels) {
  const src = String(text ?? '');
  const list = normalize(labels);
  const line = `Labels: ${list.join(', ')}`;
  if (LINE.test(src)) {
    if (list.length) return src.replace(LINE, () => line);
    return src.replace(/^Labels:.*(\r?\n)?/mi, '');
  }
  if (!list.length) return src;
  const nl = src.includes('\r\n') ? '\r\n' : '\n';
  const heading = /^#[^\r\n]*/.exec(src);
  if (heading) return src.slice(0, heading[0].length) + nl + nl + line + src.slice(heading[0].length);
  return src ? line + nl + nl + src : line;
}

function normalize(list) {
  const out = [];
  for (const raw of list) {
    const l = String(raw).trim();
    if (l && !out.includes(l)) out.push(l);
  }
  return out;
}

/**
 * Label chips: a chip per label with a remove button, an add input and Add button, and dashed suggestion chips.
 * `onChange(labels)` runs on every user edit. `setLabels(list)` redraws from outside and never calls onChange,
 * so syncing with the text cannot loop. With `{ readOnly: true }` there are only the chips.
 */
export function LabelChips(labels, onChange, { readOnly = false } = {}) {
  let current = normalize(labels || []);
  let editing = null; // the suggestion being typed, or null
  const el = h('div', { class: 'te-labels' });

  const commit = next => { current = next; draw(); if (onChange) onChange(current.slice()); };
  const add = value => {
    const v = String(value ?? '').trim();
    if (!v || current.includes(v)) return false;
    commit([...current, v]);
    return true;
  };

  /** A text input where Enter calls `accept(value)` and Esc cancels and clears. */
  const entry = (cls, label, placeholder, accept, cancel) => {
    const input = h('input', { type: 'text', class: cls, 'aria-label': label, placeholder });
    input.value = '';
    input.addEventListener('keydown', ev => {
      if (ev.key === 'Enter') { if (ev.preventDefault) ev.preventDefault(); accept(input.value); }
      else if (ev.key === 'Escape') { if (ev.preventDefault) ev.preventDefault(); input.value = ''; cancel(); }
    });
    return input;
  };

  function draw() {
    el.replaceChildren();
    const chips = h('div', { class: 'te-chips', role: 'list' });
    for (const label of current) {
      chips.append(h('span', { class: 'te-chip', role: 'listitem' },
        h('span', { class: 'te-chip-text' }, label),
        readOnly ? null : h('button', { type: 'button', class: 'te-chip-x', 'aria-label': `Remove ${label}`,
          onclick: () => commit(current.filter(x => x !== label)) }, '×')));
    }
    if (!current.length) chips.append(h('span', { class: 'te-labels-empty' }, 'No labels'));
    el.append(chips);
    if (readOnly) return;

    const submit = v => { input.value = ''; add(v); };
    const input = entry('te-label-input', 'Add a label', 'Add a label', submit, () => {});
    const addButton = h('button', { type: 'button', class: 'bt te-label-add', onclick: () => submit(input.value) }, 'Add');
    el.append(h('div', { class: 'te-label-row' }, input, addButton));

    const sugg = h('div', { class: 'te-suggest' });
    for (const s of SUGGESTIONS) {
      if (s.label ? current.includes(s.label) : current.some(l => l.startsWith(s.prefix))) continue;
      if (editing === s) {
        const typed = entry('te-suggest-input', `${s.prefix}${s.hint}`, s.hint,
          v => { const id = String(v).trim(); if (id && add(s.prefix + id)) editing = null; }, () => { editing = null; draw(); });
        sugg.append(h('span', { class: 'te-suggest-chip editing' }, h('span', { class: 'te-suggest-prefix' }, s.prefix), typed));
        el._focus = typed;
      } else {
        sugg.append(h('button', { type: 'button', class: 'te-suggest-chip', onclick: () => {
          if (s.label) add(s.label); else { editing = s; draw(); }
        } }, `+ ${s.text}`));
      }
    }
    el.append(sugg);
    if (el._focus && typeof el._focus.focus === 'function') el._focus.focus();
    el._focus = null;
  }

  el.getLabels = () => current.slice();
  el.setLabels = list => {
    const next = normalize(list || []);
    if (next.join('\n') === current.join('\n')) return;
    current = next; editing = null; draw();
  };
  draw();
  return el;
}
