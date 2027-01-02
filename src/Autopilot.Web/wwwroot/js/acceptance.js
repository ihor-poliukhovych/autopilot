import { h } from './dom.js';
import { renderInlineNodes } from './markdown.js';
import { testsSummary } from './descsections.js';

/**
 * Acceptance tests (AT) of a task: the "## Acceptance tests" section of the body, one bullet per AT. Mirrors
 * AcceptanceTestsSection in Core. No status or result is known here (that belongs to another item).
 */
const HEADING = /^\s{0,3}##\s+acceptance\s+tests\s*#*\s*$/i;
const ANY_HEADING = /^\s{0,3}#{1,6}\s+\S/;
const BULLET = /^\s*(?:[-*+]|\d+[.)])\s+(.*)$/;

const NOTE_PREFIX = 'Notes for the next attempt (pool master):';

export const AT_HINT = 'given X, when Y, then Z';

/** Splits a body into the story (without the section) and the ordered AT. */
export function parseAcceptance(body) {
  const text = String(body ?? '');
  if (!text) return { story: '', items: [] };
  const lines = text.replace(/\r\n/g, '\n').split('\n');
  const start = lines.findIndex(l => HEADING.test(l));
  if (start < 0) return { story: text, items: [] };
  const items = [];
  const answers = [];
  let inAnswer = false;
  let inNote = false;
  let end = start + 1;
  for (; end < lines.length; end++) {
    const line = lines[end];
    const m = BULLET.exec(line);
    if (ANY_HEADING.test(line) && !m) break;
    // Like Core: the master's note (with every line after it) and an answer block are story, not tests.
    if (line.startsWith(NOTE_PREFIX)) { inNote = true; inAnswer = false; answers.push(line); continue; }
    if (inNote) { answers.push(line); continue; }
    if (line.startsWith('Assumed (pool master):') || (line.startsWith('Answer:') && line.includes('(pool master)'))) { inAnswer = true; answers.push(line); continue; }
    if (inAnswer && (line.startsWith('Reason:') || line.startsWith('Decided (pool master):'))) { answers.push(line); continue; }
    inAnswer = false;
    if (m) { const t = m[1].trim(); if (t) items.push(t); }
    else if (line.trim() && items.length && /^\s/.test(line)) items[items.length - 1] += ' ' + line.trim();
  }
  const before = lines.slice(0, start).join('\n').trimEnd();
  const rest = lines.slice(end).join('\n').trim();
  const after = answers.length ? (answers.join('\n') + (rest ? '\n\n' + rest : '')).trim() : rest;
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

const LONG_ROW = 170;
const FIRST_CRITERIA = 5;
// What a row says for a result of the last gate: its word and the tone of its pill.
const RESULTS = {
  passed: { tone: 'ok', label: () => 'passed' },
  failed: { tone: 'bad', label: st => `failed${st.run ? ` in run #${st.run}` : ''}` },
  manual: { tone: 'warn', label: () => 'check by hand' },
  'not-covered': { tone: 'none', label: () => 'not covered by a test' },
};
const UNCHECKED = { tone: 'unchecked', label: () => 'not checked yet' };
const circle = (state, n) => h('span', { class: `num${state === 'passed' ? ' ok' : state === 'failed' ? ' bad' : ''}`, 'aria-hidden': 'true' }, state === 'passed' ? '\u2713' : state === 'failed' ? '\u2715' : String(n));

/** A row text cut to two lines when it is long, with a "Show more" button that opens it (and "Show less" that cuts it again). */
function clampedText(text, long = LONG_ROW) {
  const body = h('span', { class: text.length > long ? 'clamp' : '' }, ...renderInlineNodes(text)); // one row: inline markdown only, "2. x" is no list
  if (text.length <= long) return body;
  const more = h('button', { type: 'button', class: 'bt g more', 'data-action': 'show-more', 'aria-expanded': 'false', onclick: () => {
    const open = body.classList.contains('clamp');
    body.classList.toggle('clamp', !open);
    more.setAttribute('aria-expanded', String(open));
    more.textContent = open ? 'Show less' : 'Show more';
  } }, 'Show more');
  return h('span', { class: 'clamped' }, body, more);
}

const utcTime = at => `${new Date(at).toISOString().slice(0, 16).replace('T', ' ')} UTC`;

/**
 * Which run the results are from: the tooltip, and the suffix that marks a refused run. `run` is { at, published } from the task
 * detail; null when unknown. `when` writes its time; the page gives the local time of its other dates.
 */
export function resultsSource(run, when = utcTime) {
  if (!run || !run.at) return { suffix: '', title: 'Results of the last run' };
  const time = when(run.at);
  if (run.published) return { suffix: '', title: `Results of the run published ${time}` };
  // A publish that was cancelled or failed for another reason than the results was not refused.
  if (run.notPublished) return { suffix: ' (last run, not published)', title: `Results of the run of ${time}, which was not published` };
  return { suffix: ' (last run, refused)', title: `Results of the run of ${time}, which was refused and not published` };
}

/** The numbered criteria from triage (long rows cut, 5 first), or null when there are none. */
export function criteriaList(criteria) {
  if (!criteria || !criteria.length) return null;
  const rows = criteria.map((t, i) => h('li', { class: 'at-row' }, circle(null, i + 1), clampedText(t), h('span', {})));
  const list2 = h('ol', { class: 'at-list at-triage ol', 'data-part': 'triage-criteria' }, rows.slice(0, FIRST_CRITERIA));
  if (rows.length > FIRST_CRITERIA) {
    const rest = rows.length - FIRST_CRITERIA;
    const more = h('button', { type: 'button', class: 'bt g more', 'data-action': 'show-criteria', onclick: () => { more.parentElement.remove(); list2.append(...rows.slice(FIRST_CRITERIA)); } }, `Show ${rest} more`);
    list2.append(h('li', { class: 'at-row at-more' }, h('span', {}), more, h('span', {})));
  }
  return list2;
}

/**
 * The two sections under the user story. `opts.compact` (Task tab) adds a summary line and hides "not checked yet" on
 * the rows; `opts.criteriaFolded` leaves the criteria to the folded part of the description. Acceptance tests: a numbered checklist, the circle from the last gate (`states[i]`
 * is { state: 'passed' | 'failed' | 'manual' | 'not-covered', run, detail } when the gate knows the item; only passed and failed
 * change the grey number; detail is the test or the reason, in the tooltip); empty: a dashed box with one
 * button. Criteria: numbered, the source named once in the title, long rows cut to two lines, 5 rows first.
 * `opts.onEdit` opens the task's edit form.
 */
export function acceptanceBlock(items, criteria, opts = {}) {
  const list = items || [];
  const states = opts.states || [];
  const source = resultsSource(opts.run, opts.when);
  // Said in the text and not only in the tooltip, which a keyboard or a screen reader does not reach.
  const from = source.suffix || (opts.run?.published ? ' (published run)' : '');
  // Edit is the same ✎ as the panel head: it opens the task's edit form.
  const edit = opts.onEdit ? h('button', { type: 'button', class: 'bt i pico act', 'data-action': 'edit-at', title: 'Edit the acceptance tests', 'aria-label': 'Edit the acceptance tests', onclick: opts.onEdit }, '✎') : null;
  const at = list.length
    ? h('ol', { class: 'at-list ol', 'data-part': 'at-list' }, list.map((t, i) => {
      const st = states[i] || null;
      const result = (st && RESULTS[st.state]) || UNCHECKED;
      return h('li', { class: 'at-row' }, circle(st && st.state, i + 1), h('span', {}, t), h('span', { class: `st pill ${result.tone}`, title: (st && st.detail) || null }, result.label(st)));
    }))
    : h('div', { class: 'at-empty empty', 'data-part': 'at-empty' }, 'No acceptance tests yet.',
      opts.onEdit ? h('button', { type: 'button', class: 'bt', 'data-action': 'add-at', onclick: opts.onEdit }, 'Add acceptance tests') : null);
  const tri = opts.criteriaFolded ? null : criteriaList(criteria);
  // compact: CSS hides "not checked yet" on a row (the summary line says it once); every row with a result keeps its state
  return h('section', { class: opts.compact ? 'at-block at-compact' : 'at-block', 'data-part': 'at-block' },
    h('div', { class: 'sec-top' }, h('h3', { class: 'task-sec sec' }, `Acceptance tests \u00b7 ${list.length}`),
      list.length ? h('div', { class: 'sec-side' },
        opts.compact ? h('p', { class: 'at-summary muted', 'data-part': 'at-summary', title: source.title }, testsSummary(list.length, states) + from) : null, edit) : null), at,
    tri ? h('h3', { class: 'task-sec sec' }, `Criteria \u00b7 ${criteria.length}`, h('span', { class: 'at-tag src' }, 'from triage')) : null, tri);
}
