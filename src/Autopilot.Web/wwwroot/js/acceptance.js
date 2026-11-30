import { h } from './dom.js';

/**
 * Acceptance tests (AT) of a task: the "## Acceptance tests" section of the body, one bullet per AT. Mirrors
 * AcceptanceTestsSection in Core. No status or result is known here (that belongs to another item).
 */
const HEADING = /^\s{0,3}##\s+acceptance\s+tests\s*#*\s*$/i;
const ANY_HEADING = /^\s{0,3}#{1,6}\s+\S/;
const BULLET = /^\s*(?:[-*+]|\d+[.)])\s+(.*)$/;

export const AT_HINT = 'given X, when Y, then Z';

/** Splits a body into the story (without the section) and the ordered AT. */
export function parseAcceptance(body) {
  const text = String(body ?? '');
  if (!text) return { story: '', items: [] };
  const lines = text.replace(/\r\n/g, '\n').split('\n');
  const start = lines.findIndex(l => HEADING.test(l));
  if (start < 0) return { story: text, items: [] };
  const items = [];
  let end = start + 1;
  for (; end < lines.length; end++) {
    const line = lines[end];
    const m = BULLET.exec(line);
    if (ANY_HEADING.test(line) && !m) break;
    if (m) { const t = m[1].trim(); if (t) items.push(t); }
    else if (line.trim() && items.length && /^\s/.test(line)) items[items.length - 1] += ' ' + line.trim();
  }
  const before = lines.slice(0, start).join('\n').trimEnd();
  const after = lines.slice(end).join('\n').trim();
  const story = before && after ? before + '\n\n' + after : before + after;
  return { story: story.trim(), items };
}

/** The textarea text (one AT per line) to the list: trimmed, blank lines dropped. */
export function linesToItems(text) {
  return String(text ?? '').split(/\r?\n/).map(l => l.trim()).filter(Boolean);
}

/** The body to save: the story and, only when there are AT, the section. An empty field gives no section. */
export function composeBody(story, itemsOrText) {
  const items = Array.isArray(itemsOrText) ? itemsOrText : linesToItems(itemsOrText);
  const base = String(story ?? '');
  if (!items.length) return base;
  const section = '## Acceptance tests\n\n' + items.map(i => '- ' + i).join('\n');
  return base.trim() ? base.trimEnd() + '\n\n' + section : section;
}

/** The optional form field: one AT per line. Returns { label, input } (label is the field element). */
export function acceptanceField(items = []) {
  const input = h('textarea', { rows: 4, placeholder: AT_HINT, 'data-part': 'at-input' });
  input.value = items.join('\n');
  const label = h('label', { class: 'field at-field', 'data-part': 'at-field' },
    h('span', { class: 'lbl' }, 'Acceptance tests (optional)'), input,
    h('p', { class: 'hint' }, `One per line, like "${AT_HINT}".`));
  return { label, input };
}

/** The two lists under the user story: the AT (one row each), and the criteria from triage marked "from triage". */
export function acceptanceBlock(items, criteria) {
  const at = items && items.length
    ? h('ol', { class: 'at-list', 'data-part': 'at-list' }, items.map(t => h('li', { class: 'at-row' }, t)))
    : h('p', { class: 'muted at-empty', 'data-part': 'at-empty' }, 'No acceptance tests yet. Add them with Edit, one per line.');
  const tri = criteria && criteria.length
    ? h('ul', { class: 'at-list at-triage', 'data-part': 'triage-criteria' },
      criteria.map(t => h('li', { class: 'at-row' }, t, h('span', { class: 'at-tag' }, 'from triage'))))
    : null;
  return h('section', { class: 'at-block', 'data-part': 'at-block' },
    h('h3', { class: 'task-sec' }, `Acceptance tests · ${items ? items.length : 0}`), at,
    tri ? h('h3', { class: 'task-sec' }, `Criteria · ${criteria.length}`) : null, tri);
}
