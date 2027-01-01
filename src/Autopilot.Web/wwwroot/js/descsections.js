import { h } from './dom.js';
import { drawsPicture, joinImages } from './imagerefs.js';
import { FENCE, renderInlineNodes } from './markdown.js';

/**
 * A task's description in parts: the text before the first "##" heading, the sections that hold a picture,
 * a mockup or a repository-file preview, and the acceptance tests stay open; every other "##" section is one folded
 * row under "Full text for the agent", with the criteria from triage as the last row. A text without "##" headings is shown whole.
 */
const H2 = /^\s{0,3}##\s+(\S.*?)\s*#*\s*$/;
const ITEM = /^\s*(?:[-*+]|\d+[.)])\s+\S/;
const ROW = /^\s*\|/;
const SEPARATOR = /^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?\s*$/;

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

// A heading keeps its inline code; a link in it would sit inside the button of a folded row, so only its text is shown.
const titleNodes = title => renderInlineNodes(title, { links: false });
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
      return { title: s.title, body, count: countOf(body), open: drawsPicture(body) };
    }),
  };
}

/**
 * The stored results of the last run in the order of the tests shown, or null where there is none. They are matched by the
 * text, so a result of an older wording is never shown for a changed test.
 */
export function statesOf(items, results) {
  const key = text => String(text ?? '').split(/\s+/).filter(Boolean).join(' ');
  const left = [...(results || [])];
  return items.map(item => {
    const at = left.findIndex(r => key(r.text) === key(item));
    if (at < 0) return null;
    const [found] = left.splice(at, 1); // the same text twice: each test takes its own result
    return { state: found.status, detail: found.detail };
  });
}

/**
 * One line over the acceptance tests: how many passed, failed, are left to a person, have no test or are not checked yet
 * (`states[i]` is { state } or null).
 */
export function testsSummary(total, states = []) {
  const all = Array.from({ length: total }, (_, i) => states[i] && states[i].state);
  if (!all.some(Boolean)) return `none of ${total} checked yet`;
  const count = state => all.filter(s => s === state).length;
  const failed = all.map((s, i) => (s === 'failed' ? i + 1 : 0)).filter(Boolean);
  const parts = [`${count('passed')} of ${total} passed`];
  if (failed.length) parts.push(`${failed.length} failed (test ${failed.join(', ')})`);
  if (count('manual')) parts.push(`${count('manual')} to check by hand`);
  if (count('not-covered')) parts.push(`${count('not-covered')} not covered by a test`);
  const open = all.filter(s => !s).length;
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
  const drawn = [];
  const draw = part => { const nodes = render(part); drawn.push(...nodes); return nodes; };
  if (!sections.length) return { open: intro ? render(intro) : [], fold: null, whole: true };
  if (intro) open.push(...draw(intro));
  const rows = [];
  sections.forEach((s, i) => {
    if (s.open) { open.push(h('section', { class: 'desc-sec', 'data-part': 'desc-open' }, h('h3', { class: 'task-sec sec' }, h('span', {}, titleNodes(s.title))), ...draw(s.body))); return; }
    rows.push({ key: `${i}:${s.title}`, title: s.title, meta: plural(s.count), nodes: draw(s.body) });
  });
  joinImages(drawn);
  if (criteria && criteria.count) rows.push({ key: 'criteria', title: 'Criteria from triage', meta: plural({ n: criteria.count, unit: 'item' }), nodes: [criteria.node] });
  if (!rows.length) return { open, fold: null, whole: false };

  const built = rows.map(r => {
    const head = h('button', { type: 'button', class: 'bt desc-fold-head', 'data-action': 'fold-row', 'aria-expanded': 'false' },
      h('span', { class: 'desc-fold-chev', 'aria-hidden': 'true' }, '\u203a'), h('span', { class: 'desc-fold-title' }, titleNodes(r.title)), h('span', { class: 'desc-fold-meta muted' }, r.meta));
    const body = h('div', { class: 'desc-fold-body', 'data-part': 'desc-fold-body' }, h('div', { class: 'desc-fold-in' }, ...r.nodes));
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
    h('div', { class: 'sec-top' }, h('h3', { class: 'task-sec sec' }, 'Full text for the agent'), all),
    h('div', { class: 'desc-fold-rows' }, built.map(r => r.box)));
  return { open, fold, whole: false };
}
