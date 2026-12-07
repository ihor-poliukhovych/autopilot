// The task page's questions, gate report and result as clear rows (task 649). Every row is a <details>: the whole summary is
// the button (click, Enter or Space), so a question opens to its full text. Only visuals live here: the data and the answer
// endpoints are the ones the task page already used (the open question card comes from needs.js).
import { post } from './api.js';
import { h, toast, busy, svgIcon } from './dom.js';

const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];

/** "1 Dec 17:45" for a time, or '' when there is none. */
export function whenOf(t) {
  const d = t ? new Date(t) : null;
  if (!d || Number.isNaN(d.getTime())) return '';
  return `${d.getDate()} ${MONTHS[d.getMonth()]} ${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`;
}

const caret = () => h('span', { class: 'car', 'aria-hidden': 'true' }, svgIcon('M4 2l4 4-4 4', 12, 12));
const mark = (cls, body) => h('span', { class: `mk ${cls}`, 'aria-hidden': 'true' }, body);

/**
 * One row: a summary line (mark, title, quiet text, time, caret) that opens to `body`.
 * `pinned` keeps the row open (the open question is always shown); `part` names the row for tests and links.
 */
export function row({ cls, part, markEl, title, sub, when, body, open = false, pinned = false }) {
  const summary = h('summary', { class: 'q-sum' }, markEl,
    h('span', { class: 'q-title' }, h('b', {}, title), sub ? [' ', h('span', { class: 'muted' }, sub)] : null),
    h('span', { class: 'when' }, when || ''), pinned ? h('span', { class: 'car' }) : caret());
  if (pinned) summary.addEventListener('click', ev => ev.preventDefault());
  return h('details', { class: `q ${cls}`, 'data-part': part, open }, summary, h('div', { class: 'q-body' }, body));
}

/** The answer of a question: a green quote with who answered and when. */
function answerQuote(q) {
  return h('blockquote', { class: 'ans', 'data-part': 'answer' },
    h('div', { class: 'who' }, `Your answer${q.answeredAt || q.askedAt ? ` · ${whenOf(q.answeredAt || q.askedAt)}` : ''}`),
    h('div', { class: 'ch prewrap' }, q.answer));
}

/** "Change the answer": opens a small form that saves through the same answer endpoint as the Inbox card. */
function changeAnswer(q, ctx) {
  const holder = h('div', { class: 'q-change' });
  const button = h('button', { type: 'button', class: 'bt g', 'data-action': 'change-answer', onclick: () => {
    const text = h('textarea', { rows: 3, 'aria-label': 'Your new answer' });
    text.value = q.answer;
    const save = h('button', { type: 'button', class: 'bt p', 'data-action': 'save-new-answer', onclick: () => busy(save, async () => {
      const value = text.value.trim();
      if (!value) { toast('Write an answer first.', true); return; }
      try {
        await post(`/projects/${encodeURIComponent(ctx.key)}/tasks/${encodeURIComponent(ctx.taskId)}/answer`, { text: value });
        toast('Answer saved. Triage the task again to check it.');
        if (ctx.onChanged) await ctx.onChanged();
      } catch (e) { toast(e.message, true); }
    }) }, 'Save answer');
    holder.replaceChildren(text, h('div', { class: 'row' }, save, h('button', { type: 'button', class: 'bt', onclick: () => holder.replaceChildren(button) }, 'Cancel')));
  } }, 'Change the answer');
  holder.append(button);
  return holder;
}

/**
 * The questions of a task, one row each. Answered: a green check, the question, the answer in grey, the time; opened: the full
 * text, the answer in a green quote and "Change the answer" (the last answer, when nothing waits). The open question is always
 * open, in the attention colour, with the answer card (`card`, from needs.js). Null when there is neither a question nor a card.
 * `ctx` is { key, taskId, onChanged } for "Change the answer"; `head` makes the section heading.
 */
export function questionsSection(questions, card, head, ctx = null) {
  const list = questions || [];
  const open = list.length && !list[list.length - 1].answer ? list[list.length - 1] : null;
  // With a known history the card shows only for an open question; without one (a tracker task) the card decides.
  // An unanswered question with no card is not waiting for anyone (the task moved on): a closed grey row, not "open".
  const showCard = list.length ? !!(open && card) : !!card;
  const stale = open && !card ? open : null;
  if (!list.length && !card) return null;
  const answered = list.filter(q => q.answer);
  const lastAnswered = !showCard && answered.length ? answered[answered.length - 1] : null;
  const rows = answered.map(q => row({
    cls: 'pq answered', part: 'question', markEl: mark('ok', svgIcon('M2.5 6.5l2.5 2.5 4.5-5', 12, 12)),
    title: q.question, sub: `→ ${q.answer}`, when: whenOf(q.answeredAt || q.askedAt),
    body: [h('div', { class: 'full prewrap' }, q.question), answerQuote(q), q === lastAnswered && ctx && ctx.key ? changeAnswer(q, ctx) : null] }));
  if (stale) {
    rows.push(row({
      cls: 'pq stale', part: 'stale-question', markEl: mark('none'),
      title: stale.question, sub: 'not answered · no longer waiting', when: whenOf(stale.askedAt),
      body: h('div', { class: 'full prewrap' }, stale.question) }));
  }
  if (showCard) {
    rows.push(row({
      cls: `pq open qopen${open ? ' has-text' : ''}`, part: 'open-question', markEl: mark('op'),
      title: open ? open.question : 'Question for you', when: open ? whenOf(open.askedAt) : '',
      body: [open ? h('div', { class: 'full prewrap' }, open.question) : null, card], open: true, pinned: true }));
  }
  const total = answered.length + (showCard || stale ? 1 : 0);
  const count = h('span', { class: 'c' }, String(total), showCard ? [' · ', h('b', { class: 'open-count' }, '1 open')] : null);
  return h('section', { class: 'pdetail-questions', 'data-part': 'questions', 'aria-label': 'Questions' }, head('Questions', count), h('div', { class: 'q-list' }, rows));
}

// ---- the gate report ----

const lineOf = (k, bad, ...text) => h('div', { class: bad ? 'bad' : '' }, h('span', { class: 'k' }, k), h('span', {}, ...text));

/** "reviewer asked for changes · tests passed · 6 files, +214 -38": the one line of facts under a collapsed gate row. */
export function gateFacts(g) {
  if (!g) return '';
  const parts = [];
  if (g.highRisk) parts.push('high risk: needs a person');
  parts.push(g.buildSucceeded === false ? 'build failed' : (g.testsSucceeded === false ? 'tests failed' : 'tests passed'));
  if (g.filesChanged !== undefined) parts.push(`${g.filesChanged} files, ${g.sourceLinesChanged || 0} source lines`);
  const n = (g.findings || []).length;
  if (n) parts.push(`${n} finding${n === 1 ? '' : 's'}`);
  return parts.join(' · ');
}

/** The checks of a gate report, one line each; the failing one is red. `detail` is the GET /runs/<id> response. */
export function gateChecks(detail, baseText) {
  const g = detail.gate;
  const findings = g.findings || [];
  const checks = [];
  const verdict = String(g.outcome || '').toLowerCase();
  const passed = verdict.includes('pass');
  checks.push(lineOf('Verdict', !passed, h('b', {}, g.outcome), g.highRisk ? ' · high risk: needs a person' : ''));
  const buildOk = g.buildSucceeded !== false;
  const testsOk = g.testsSucceeded !== false;
  checks.push(lineOf('Tests', !buildOk || !testsOk,
    !buildOk ? 'Build failed' : (testsOk ? 'Build and tests passed' : 'Tests failed'),
    g.testCountsKnown ? ` · ${g.testCountBefore} tests before, ${g.testCountAfter} after` : '', g.skipsAdded ? ` · ${g.skipsAdded} skips added` : ''));
  const sizeBad = findings.some(f => /size|file|line/i.test(f.ruleId || f.rule || ''));
  checks.push(lineOf('Size', sizeBad, `${g.filesChanged} files · ${g.sourceLinesChanged} source lines · ${g.testLinesChanged} test lines`));
  if ((g.limits || []).length) {
    checks.push(lineOf('Limits', false, h('span', { 'data-part': 'gate-limits' },
      g.limits.map(l => h('div', {}, `${l.used} of ${l.limit} ${l.name} (limit from ${l.source})`)))));
  }
  const pathBad = findings.some(f => /path|writable|forbidden/i.test(f.ruleId || f.rule || ''));
  checks.push(lineOf('Paths', pathBad, pathBad ? 'Some files are outside the writable paths' : 'All inside the writable paths'));
  if (detail.base) checks.push(lineOf('Base', false, h('code', {}, baseText(detail.base))));
  // Task 198: a pull request that does not target the branch of the task's release is flagged. Nothing is changed.
  if (detail.targetWarning) checks.push(lineOf('Target', true, detail.targetWarning));
  const items = findings.map(f => h('li', { class: 'finding' }, h('code', {}, f.ruleId || f.rule || 'rule'), ' ', f.message || ''));
  return [h('div', { class: 'fx' }, checks),
    items.length ? h('ul', { class: 'gate-findings' }, items) : h('p', { class: 'muted small' }, 'No findings.')];
}

/**
 * The gate row: collapsed = verdict and one line of facts; opened = one line per check and links. The report is read when
 * the row is drawn (`load` returns the GET /runs/<id> response), `draw` makes the opened part from it.
 */
export function gateRow({ run, load, draw }) {
  const verdict = run.gateVerdict || 'no verdict';
  const bad = /reject|fail/i.test(verdict);
  const body = h('div', { class: 'gate-body' }, h('p', { class: 'muted small' }, 'Loading the gate report…'));
  const sub = h('span', { class: 'gate-facts' });
  const el = row({ cls: 'gate', part: 'gate-row', markEl: run.gateVerdict ? mark(bad ? 'no' : 'ok', svgIcon(bad ? 'M3 3l6 6M9 3l-6 6' : 'M2.5 6.5l2.5 2.5 4.5-5', 12, 12)) : mark('none'),
    title: `Gate · run #${run.id} · ${verdict}`, sub, when: whenOf(run.finishedAt), body });
  el.setAttribute('data-action', 'gate-report');
  Promise.resolve().then(load).then(detail => {
    sub.textContent = detail && detail.gate ? `· ${gateFacts(detail.gate)}` : '';
    body.replaceChildren(draw(detail));
  }).catch(e => body.replaceChildren(h('p', { class: 'banner bad' }, e.message)));
  return el;
}

// ---- result and notes ----

const CHIP = [[/reject|fail|error|parked|blocked/i, 'bad'], [/merged|done|passed|ready|closed|accepted/i, 'ok'], [/wait|needs|paused|stopped|person/i, 'warn']];
export const chipClass = text => (CHIP.find(([re]) => re.test(text || '')) || [null, ''])[1];

/** Result and notes as rows: the result chip, the note as text, the next action as a button (`next`: { label, onclick, disabled }). */
export function resultRows({ result, note, next }) {
  const none = v => !v || v === '–' || v === '-';
  const rows = [
    h('dt', {}, 'Result'),
    h('dd', { 'data-row': 'result' }, none(result) ? h('span', { class: 'faint' }, '–') : h('span', { class: `chip ${chipClass(result)}` }, result)),
    h('dt', {}, 'Note'),
    h('dd', { 'data-row': 'note' }, none(note) ? h('span', { class: 'faint' }, '–') : note)];
  if (next) {
    rows.push(h('dt', {}, 'Next'),
      h('dd', { 'data-row': 'next' }, next.text ? [next.text, ' '] : null,
        h('button', { type: 'button', class: 'bt p', 'data-action': 'result-next', disabled: !!next.disabled, title: next.disabled || '', onclick: next.onclick }, next.label)));
  }
  return h('dl', { class: 'facts pdetail-rows result-rows' }, rows);
}
