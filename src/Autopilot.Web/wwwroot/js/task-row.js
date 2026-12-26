import { h, append } from './dom.js';
import { stepDots, visibleDots, isTriageQuestion } from './stepdots.js';

/**
 * The compact list of Tasks and Pipeline (task 646, frames 5 and 6): a tree of small cards.
 * A group is a node (chevron, #id, name, bar, "26/29"); its children hang off a thin guide line with an elbow.
 * A card is #id (and a "needs you" tag) with the age on line 1, the bold title up to two lines, the shared step dots
 * (about 150px, not a column) and the next action as a pill on the right. The selected card has a blue bar on the left.
 */

/** What a person does at a stage, from the card's action label ("Answer" → "Answer the question"). */
export const ACTION_TEXT = { 'Answer': 'Answer the question', 'Review draft': 'Review the draft', 'Review PR': 'Review the pull request', 'Review': 'Review the failure', 'Verify on dev': 'Verify on dev', 'Verify in prod': 'Verify in production' };

const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
const pad2 = n => String(n).padStart(2, '0');
/** "13:02" for today, "27 Nov" for an earlier day (the Updated column of the wide lists). */
export function shortWhen(iso, now = new Date()) {
  if (!iso) return '';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return '';
  return d.toDateString() === now.toDateString() ? `${pad2(d.getHours())}:${pad2(d.getMinutes())}` : `${d.getDate()} ${MONTHS[d.getMonth()]}`;
}

/** When the task last moved: its last run, else its triage. */
export function lastOf(item) {
  const r = item && item.lastRun;
  return (r && (r.finishedAt || r.startedAt)) || (item && item.triage && item.triage.triagedAt) || null;
}

/** The time since the task last moved: its run's end, else its triage. Null when it never moved. */
export function lastTime(item) {
  const r = item && item.lastRun;
  const t = (r && (r.finishedAt || r.startedAt)) || (item && item.triage && item.triage.triagedAt);
  const ms = t ? new Date(t).getTime() : NaN;
  return Number.isFinite(ms) ? ms : null;
}

/** "1h 26m", "3h 2m", "5d 1h", "12m": the age as the lists write it. */
export function ageText(item, now = new Date()) {
  const t = lastTime(item);
  if (t === null) return '';
  const m = Math.max(0, Math.floor((now.getTime() - t) / 60000));
  if (m < 60) return `${m}m`;
  const hours = Math.floor(m / 60);
  if (hours < 24) return `${hours}h ${m % 60}m`;
  return `${Math.floor(hours / 24)}d ${hours % 24}h`;
}

/**
 * The next action of a card as { text, tone }: Running, what a person does (red when a step failed, blue otherwise),
 * why it is parked (amber), or In the queue. Null when nothing is due. No new data: the card's own fields.
 */
export function nextPill(card, running = null, item = null, waitsFor = null) {
  if (running) return { text: 'Running', tone: 'mu' };
  const dots = visibleDots(card);
  // A triage question is not a failure: the pill stays amber.
  const problem = dots.some(d => d.state === 'problem' && !isTriageQuestion(card, d));
  const question = dots.some(d => isTriageQuestion(card, d));
  const status = card && card.status;
  // A closed task says in words how it ended ("Done · merged", "Closed", ...), never a pending step (#439).
  if (item && item.state === 'closed' && status && status.text) return { text: status.text, tone: 'mu' };
  if (card && card.actionDue) {
    const label = card.actionLabel ? (ACTION_TEXT[card.actionLabel] || card.actionLabel) : 'Needs you';
    return { text: label, tone: problem ? 'rd' : question ? 'am' : '' };
  }
  if (problem) return { text: 'Review the failure', tone: 'rd' };
  if (waitsFor) return { text: waitsFor, tone: 'am' };
  if (status && /^Parked/.test(status.text || '')) return { text: status.text, tone: 'am' };
  if (item && item.inPool) return { text: 'In the queue', tone: 'mu' };
  return null;
}

/** The chevron button of a group row, or the gap of a task row. */
export function chevronEl(id, group) {
  return group
    ? h('button', {
      type: 'button', class: 'tt-twist', 'aria-expanded': String(group.open), 'aria-label': `${group.open ? 'Collapse' : 'Expand'} #${id}`,
      onclick: ev => { ev.stopPropagation(); group.onToggle?.(); },
    }, h('span', { class: 'tt-chev', 'aria-hidden': 'true' }, group.open ? '▾' : '▸'))
    : h('span', { class: 'tt-twist-gap', 'aria-hidden': 'true' });
}

/** The small red "needs you" chip of a group, or null. */
export function needChipEl(group) {
  return group && group.needsYou ? h('span', { class: 'tt-need pill warn', title: `${group.needsYou} need${group.needsYou === 1 ? 's' : ''} you` }, 'needs you') : null;
}

/**
 * A task card. `o`: id, title, age, needsYou (the tag), card (the pipeline card for the dots), running, item, waitsFor,
 * selected (with `selectedClass`, default "selected"), extra (class names), closed, attrs (more attributes), onclick, onkeydown.
 */
export function taskCard(o) {
  const { id, title, age = '', card = null, running = null, item = null, waitsFor = null } = o;
  const pill = nextPill(card, running, item, waitsFor);
  const hasDots = !!(card && card.dots && card.dots.length);
  return h('div', {
    class: `cc tt-item${o.extra ? ' ' + o.extra : ''}${o.selected ? ' ' + (o.selectedClass || 'selected') : ''}${o.closed ? ' tt-closed' : ''}${running ? ' is-running' : ''}`,
    role: 'row', tabindex: '0', 'data-id': String(id), 'aria-current': o.selected ? 'true' : null, title,
    ...(o.attrs || {}), onclick: o.onclick, onkeydown: o.onkeydown,
  },
    h('div', { class: 'cc-meta' }, h('span', { class: 'cc-n' }, `#${id}`), card && card.actionDue ? h('span', { class: 'cc-tag' }, 'needs you') : null),
    h('div', { class: 'cc-when' }, running ? 'now' : age),
    h('div', { class: 'cc-title' }, title),
    h('div', { class: 'cc-steps' }, hasDots ? stepDots(card, running, { waitsFor }) : null),
    pill ? h('span', { class: `cc-act${pill.tone ? ' ' + pill.tone : ''}`, 'data-part': 'next-action' }, pill.text || 'Unknown') : null);
}

/**
 * A group node of the tree. `o`: id, title, group ({ open, done, total, needsYou, onToggle }), depth (a nested group is smaller),
 * selected, attrs, onclick, onkeydown.
 */
export function groupNode(o) {
  const { id, title, group, depth = 0 } = o;
  const pct = group.total ? Math.round(100 * group.done / group.total) : 0;
  return h('div', {
    class: `cg tt-item${depth ? ' sub' : ''}${group.open ? '' : ' closed'}${o.selected ? ' selected' : ''}`,
    role: 'row', tabindex: '0', 'data-id': String(id), title, ...(o.attrs || {}), onclick: o.onclick, onkeydown: o.onkeydown,
  },
    chevronEl(id, group),
    h('span', { class: 'cg-name' }, h('span', { class: 'cc-n' }, `#${id}`), ' ', title, needChipEl(group)),
    // Task 838: the bar is as wide as the step dots of a card; "1 of 3 done" is its tooltip and aria-valuetext, not text.
    h('span', { class: 'cg-sum', 'data-part': 'group-sum' },
      h('span', { class: 'tt-prog', role: 'progressbar', title: `${group.done} of ${group.total} done`, 'aria-valuetext': `${group.done} of ${group.total} done`,
        'aria-valuemin': '0', 'aria-valuemax': String(group.total), 'aria-valuenow': String(group.done) },
        h('s', {}, h('span', { style: `width:${pct}%` })))));
}

/** The container of a group's children: the thin guide line and the elbows are drawn by CSS on it. */
export const kidsEl = () => h('div', { class: 'cc-kids', role: 'group' });

export { append };
