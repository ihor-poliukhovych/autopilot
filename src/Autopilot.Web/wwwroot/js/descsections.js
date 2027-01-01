import { h } from './dom.js';

/**
 * A task's description in parts: the text before the first "##" heading, the sections that hold a picture,
 * a mockup or a repository-file preview, and the acceptance tests stay open; every other "##" section is one folded
 * row under "Full text for the agent", with the criteria from triage as the last row. A text without "##" headings is shown whole.
 */
const H2 = /^\s{0,3}##\s+(\S.*?)\s*#*\s*$/;
const FENCE = /^\s{0,3}(```|~~~)/;
const ITEM = /^\s*(?:[-*+]|\d+[.)])\s+\S/;
const ROW = /^\s*\|/;
const SEPARATOR = /^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?\s*$/;
// A picture of the project, or a relative link to a file the page can draw (a mockup, an html or image file).
const PREVIEW = /attachment:[0-9a-f]{32}\.(?:png|jpg|gif|webp)|\]\((?!https?:|\/|#)[^)\s:]+\.(?:html|png|jpg|gif|webp)\)/i;

/** The number of list items, or else of table rows (without the header), of a section body. */
export function countOf(body) {
  let items = 0, rows = 0, fenced = false, inTable = false;
  for (const line of String(body ?? '').split('\n')) {
    if (FENCE.test(line)) { fenced = !fenced; continue; }
    if (fenced) continue;
    if (ITEM.test(line)) items++;
    if (ROW.test(line)) {
      if (!inTable) { inTable = true; continue; } // the header row
      if (!SEPARATOR.test(line)) rows++;
    } else inTable = false;
  }
  return items ? { n: items, unit: 'item' } : rows ? { n: rows, unit: 'row' } : { n: 0, unit: '' };
}

const plural = ({ n, unit }) => unit ? `${n} ${unit}${n === 1 ? '' : 's'}` : '';

/** Splits a text into { intro, sections: [{ title, body, count, open }] } at its second-level headings. */
export function splitSections(text) {
  const lines = String(text ?? '').replace(/\r\n/g, '\n').split('\n');
  const intro = [];
  const sections = [];
  let current = null, fenced = false;
  for (const line of lines) {
    if (FENCE.test(line)) fenced = !fenced;
    const m = !fenced && H2.exec(line);
    if (m) { current = { title: m[1], lines: [] }; sections.push(current); }
    else (current ? current.lines : intro).push(line);
  }
  return {
    intro: intro.join('\n').trim(),
    sections: sections.map(s => {
      const body = s.lines.join('\n').trim();
      return { title: s.title, body, count: countOf(body), open: PREVIEW.test(body) };
    }),
  };
}

/** One line over the acceptance tests: how many passed, failed or are not checked yet (`states[i]` is { state } or null). */
export function testsSummary(total, states = []) {
  const all = Array.from({ length: total }, (_, i) => states[i] && states[i].state);
  const passed = all.filter(s => s === 'passed').length;
  const failed = all.map((s, i) => (s === 'failed' ? i + 1 : 0)).filter(Boolean);
  if (!passed && !failed.length) return `none of ${total} checked yet`;
  const parts = [`${passed} of ${total} passed`];
  if (failed.length) parts.push(`${failed.length} failed (test ${failed.join(', ')})`);
  const open = total - passed - failed.length;
  if (open) parts.push(`${open} not checked yet`);
  return parts.join(', ');
}

const setOpen = (row, on) => {
  row.head.setAttribute('aria-expanded', String(on));
  row.box.classList.toggle('open', on);
  if (on) row.body.removeAttribute('hidden'); else row.body.setAttribute('hidden', 'until-found');
};

/**
 * { open, fold } for a description: `open` are the nodes shown open (the text before the first heading and the open
 * sections), `fold` is the "Full text for the agent" block or null (no headings: `whole` is true and `open` holds all).
 * opts: render(text) -> nodes, opened (a Set that keeps what a person opened over a redraw), criteria ({ node, count }).
 */
export function descriptionParts(text, { render, opened = new Set(), criteria = null } = {}) {
  const { intro, sections } = splitSections(text);
  const open = [];
  if (!sections.length) return { open: intro ? render(intro) : [], fold: null, whole: true };
  if (intro) open.push(...render(intro));
  const rows = [];
  sections.forEach((s, i) => {
    if (s.open) { open.push(h('section', { class: 'desc-sec', 'data-part': 'desc-open' }, h('h3', { class: 'task-sec sec' }, s.title), ...render(s.body))); return; }
    rows.push({ key: `${i}:${s.title}`, title: s.title, meta: plural(s.count), nodes: render(s.body) });
  });
  if (criteria && criteria.count) rows.push({ key: 'criteria', title: 'Criteria from triage', meta: `${criteria.count} items`, nodes: [criteria.node] });
  if (!rows.length) return { open, fold: null, whole: false };

  const built = rows.map(r => {
    const head = h('button', { type: 'button', class: 'bt desc-fold-head', 'data-action': 'fold-row', 'aria-expanded': 'false' },
      h('span', { class: 'desc-fold-chev', 'aria-hidden': 'true' }, '\u203a'), h('span', { class: 'desc-fold-title' }, r.title), h('span', { class: 'desc-fold-meta muted' }, r.meta));
    const body = h('div', { class: 'desc-fold-body md desc-md', 'data-part': 'desc-fold-body' }, ...r.nodes);
    const box = h('div', { class: 'desc-fold-row', 'data-part': 'desc-fold-row' }, head, body);
    const row = { key: r.key, head, body, box };
    const flip = on => { if (on) opened.add(r.key); else opened.delete(r.key); setOpen(row, on); sync(); };
    head.addEventListener('click', () => flip(!opened.has(r.key)));
    body.addEventListener('beforematch', () => flip(true)); // the browser's search found text in a folded row
    setOpen(row, opened.has(r.key));
    return row;
  });
  const all = h('button', { type: 'button', class: 'bt g', 'data-action': 'fold-all' }, 'Open all');
  const sync = () => { all.textContent = built.every(r => opened.has(r.key)) ? 'Fold all' : 'Open all'; };
  all.addEventListener('click', () => {
    const on = !built.every(r => opened.has(r.key));
    for (const r of built) { if (on) opened.add(r.key); else opened.delete(r.key); setOpen(r, on); }
    sync();
  });
  sync();
  const fold = h('section', { class: 'desc-fold', 'data-part': 'desc-fold' },
    h('div', { class: 'desc-fold-top' }, h('h3', { class: 'task-sec sec' }, 'Full text for the agent'), all),
    h('div', { class: 'desc-fold-rows' }, built.map(r => r.box)));
  return { open, fold, whole: false };
}
