import { h } from './dom.js';
import { parsePathsLine } from './taskedit-paths.js';
import { parseLabelsLine } from './taskedit-labels.js';

// Same line shapes as taskedit-paths.js and taskedit-labels.js read, so the parser and the helper agree.
const PATHS_LINE = /^Paths[ \t]*:[ \t]*(.*)$/mi;
const LABELS_LINE = /^Labels:[ \t]*(.*)$/mi;

/**
 * Reads the special lines of a task text. Returns { paths, labels, pathsBad, labelsBad }: the lists come from
 * parsePathsLine and parseLabelsLine (trimmed, no empty entries, no duplicates, CRLF safe); a flag is true only
 * when its line is present but cannot be read (Paths: no path at all; Labels: no label, or a label with a space
 * or one that is only a prefix such as 'depends-on:' or 'slice-of-'). An absent line gives [] and false.
 */
export function readSpecialLines(text) {
  const src = String(text ?? '');
  const paths = parsePathsLine(src);
  const labels = parseLabelsLine(src);
  const pathsBad = PATHS_LINE.test(src) && paths.length === 0;
  const labelsBad = LABELS_LINE.test(src) && (labels.length === 0 || labels.some(l => /\s/.test(l) || /[:-]$/.test(l)));
  return { paths, labels, pathsBad, labelsBad };
}

const sameSet = (a, b) => a.length === b.length && [...a].sort().join('\n') === [...b].sort().join('\n');

/**
 * Compares what the text says with the side-panel chips ({ paths?, labels? }; a missing list is not compared).
 * Returns 'bad' when a line cannot be read, 'differ' when a list is not the same set as its chips, else 'match'.
 * Returns null when there is no panel to compare with.
 */
export function compareWithPanel(read, panel) {
  if (read.pathsBad || read.labelsBad) return 'bad';
  if (!panel) return null;
  if (Array.isArray(panel.paths) && !sameSet(read.paths, panel.paths)) return 'differ';
  if (Array.isArray(panel.labels) && !sameSet(read.labels, panel.labels)) return 'differ';
  return 'match';
}

const newline = src => (src.includes('\r\n') ? '\r\n' : '\n');

/** Puts `line` on its own line at the cursor (line breaks are added only where needed). */
function placeLine(src, cursor, line) {
  let at = Math.max(0, Math.min(src.length, Number.isInteger(cursor) ? cursor : src.length));
  if (src[at - 1] === '\r' && src[at] === '\n') at++;
  const nl = newline(src);
  const before = src.slice(0, at);
  const after = src.slice(at);
  const lead = before && !before.endsWith('\n') ? nl : '';
  const trail = after && !/^\r?\n/.test(after) ? nl : '';
  return { text: before + lead + line + trail + after, cursor: before.length + lead.length + line.length };
}

/**
 * The '+ Paths line' helper: inserts 'Paths: ' at the cursor, or completes the existing Paths line (adds ', '
 * after the last path so the next one can be typed). Never adds a second line or a second separator.
 * Returns { text, cursor } with the cursor where the next path goes.
 */
export function addPathsLine(text, cursor) {
  const src = String(text ?? '');
  const m = PATHS_LINE.exec(src);
  if (!m) return placeLine(src, cursor, 'Paths: ');
  const end = m.index + m[0].length;
  const body = m[1];
  if (!body.trim()) {
    const head = m[0].replace(/[ \t]+$/, '');
    const line = head + ' ';
    return { text: src.slice(0, m.index) + line + src.slice(end), cursor: m.index + line.length };
  }
  if (/[,;][ \t]*$/.test(body)) return { text: src, cursor: end };
  const line = m[0].replace(/[ \t]+$/, '') + ', ';
  return { text: src.slice(0, m.index) + line + src.slice(end), cursor: m.index + line.length };
}

/**
 * The '+ depends-on' and '+ slice-of' helpers: adds the label `prefix` to the Labels line (cursor after it, so
 * the id can be typed), or inserts 'Labels: <prefix>' at the cursor when there is no Labels line. Finished labels
 * with that prefix (such as 'depends-on:370') do not block a new one, so a task can have several. Only when a
 * bare, unfinished prefix label is already there does the text stay the same; the cursor then goes after it.
 */
export function addLabelPrefix(text, cursor, prefix) {
  const src = String(text ?? '');
  const m = LABELS_LINE.exec(src);
  if (!m) return placeLine(src, cursor, `Labels: ${prefix}`);
  const end = m.index + m[0].length;
  const bodyStart = end - m[1].length;
  if (parseLabelsLine(src).includes(prefix)) {
    // A bare, unfinished prefix label is already there: move the cursor right after it, add nothing.
    let pos = 0;
    for (const part of m[1].split(',')) {
      const lead = part.length - part.trimStart().length;
      if (part.trim() === prefix) return { text: src, cursor: bodyStart + pos + lead + prefix.length };
      pos += part.length + 1;
    }
  }
  const kept = m[1].replace(/[\s,]+$/, '');
  const line = src.slice(m.index, m.index + 'Labels:'.length) + ' ' + (kept ? `${kept}, ` : '') + prefix;
  return { text: src.slice(0, m.index) + line + src.slice(end), cursor: m.index + line.length };
}

/** The helper buttons, in display order. */
export const HELPERS = [
  { id: 'paths', text: '+ Paths line', run: (t, c) => addPathsLine(t, c) },
  { id: 'depends-on', text: '+ depends-on', run: (t, c) => addLabelPrefix(t, c, 'depends-on:') },
  { id: 'slice-of', text: '+ slice-of', run: (t, c) => addLabelPrefix(t, c, 'slice-of-') },
];

/**
 * Helper bar above the text. `getText()`, `getCursor()` and `apply(text, cursor)` connect it to the textarea.
 * In read-only mode (tracker projects) it never changes the text: depends-on and slice-of are disabled, and
 * '+ Paths line' calls `onFocusPaths()` so the paths are edited in the side panel instead.
 */
export function HelperBar({ getText, getCursor, apply, readOnly = false, onFocusPaths } = {}) {
  const el = h('div', { class: 'te-helper', role: 'toolbar', 'aria-label': 'Insert a special line' });
  el.buttons = {};
  for (const helper of HELPERS) {
    const button = h('button', { type: 'button', class: 'te-helper-btn mono', 'data-helper': helper.id, onclick: () => {
      if (readOnly) { if (helper.id === 'paths') onFocusPaths?.(); return; }
      const src = String(getText?.() ?? '');
      const out = helper.run(src, getCursor?.());
      apply?.(out.text, out.cursor, out.text !== src);
    } }, helper.text);
    if (readOnly && helper.id !== 'paths') button.disabled = true;
    el.buttons[helper.id] = button;
    el.append(button);
  }
  return el;
}

/**
 * The 'Read from the text' strip: 'Paths n', the labels, and 'match the side panel' or a warning when the lists
 * differ from the side-panel chips or a line cannot be read. `getPanel()` returns { paths?, labels? } or null.
 * Call `update(text)` after each change.
 */
export function ReadStrip({ getPanel } = {}) {
  // The spans are made once and only their text changes, so the strip never rebuilds while the user types.
  const paths = h('span', { class: 'te-read-paths' });
  const labels = h('span', { class: 'te-read-labels' });
  const note = h('span', { class: 'te-read-note' });
  const el = h('div', { class: 'te-read', 'data-part': 'te-read', role: 'status' },
    h('span', { class: 'te-read-title' }, 'Read from the text'), paths, labels, note);
  el.update = text => {
    const read = readSpecialLines(text);
    const verdict = compareWithPanel(read, getPanel?.() ?? null);
    paths.textContent = `Paths ${read.paths.length}`;
    labels.textContent = read.labels.length ? `Labels ${read.labels.join(', ')}` : 'No labels';
    const which = [read.pathsBad && 'Paths', read.labelsBad && 'Labels'].filter(Boolean).join(' and ');
    const message = { match: 'match the side panel', differ: 'differ from the side panel', bad: `cannot read the ${which} line` }[verdict];
    note.className = 'te-read-note' + (verdict === 'match' ? ' te-read-ok' : verdict ? ' te-read-warn' : '');
    note.textContent = message || '';
    note.hidden = !message;
    el.verdict = verdict;
    el.read = read;
  };
  return el;
}
