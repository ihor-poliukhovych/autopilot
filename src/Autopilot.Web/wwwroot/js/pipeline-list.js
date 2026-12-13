// The Pipeline table of the GoOps look (#571, D-055): rows, the compact list beside the panel, the mini stepper and its
// label, the stats, the filter options and the column sorting. Pure builders: pipeline.js draws the page with them.
import { h, ago } from './dom.js';
import { statusDot } from './ui.js';
import { taskCard, lastTime, ageText, ACTION_TEXT, shortWhen as dayShort, lastOf } from './task-row.js';
import { stepDots, visibleDots, isTriageQuestion } from './stepdots.js';
import { stepIdOf, stepName, stepNames, currentName } from './stepnames.js';

/** The step names in order: the first card that has dots gives them (the server's own), else the registry the page loaded. */
export const stageNamesOf = stepNames;

/**
 * The pool's slot stage as the stepper's step name and sub-step ("triage" → Triage, which has no sub-step). The step comes from the server's
 * alias map (a stage with a tail, such as "review round 2", reads by its first word); an unknown stage stays in Build.
 */
export function poolStep(stage) {
  const s = String(stage || '');
  const id = stepIdOf(s) || 'build';
  const round = /^review round (\d+)$/.exec(s);
  const chip = round ? `Review ${round[1]}`
    : s === 'triage' ? ''
      : s === 'spec' ? 'Spec'
        : s === 'build' ? 'Implementer 1'
          : s === 'approve' ? 'Gate'
            : s === 'waiting to merge' ? 'Waiting to merge'
              : s === 'merging' ? 'Merge into pool branch'
                : s || 'running';
  return [stepName(id), chip];
}

const dotsOf = visibleDots;
const lastDot = c => { const d = dotsOf(c); return d.length ? d[d.length - 1] : null; };
const isDone = c => { const d = lastDot(c); return !!d && d.id === 'done' && d.state === 'done'; };

/** A task closed with no known merge: every step is skipped. It is over, so it stands at Done without claiming it passed. */
const isClosedUnmerged = c => { const d = dotsOf(c); return d.length > 0 && d.every(x => x.state === 'skipped'); };

/** The dot a task stands at: the one with a problem, else a paused one, else the current one; null when none. */
const standingDot = c => { const d = dotsOf(c); return d.find(x => x.state === 'problem') || d.find(x => x.state === 'paused') || d.find(x => x.state === 'current') || null; };

/** The id of the step a task stands at: the step with a problem, else the current one, else the last step when done, else the first. */
export function stageIdOf(c) {
  if (isDone(c) || isClosedUnmerged(c)) return 'done';
  const at = standingDot(c);
  return at ? at.id : (dotsOf(c)[0] || {}).id || null;
}

/** The step a task stands at, by name: the step with a problem, else the current one, else the last when done, else the first. */
export function stageOf(c) {
  const d = dotsOf(c);
  if (isDone(c) || isClosedUnmerged(c)) return d[d.length - 1].step;
  const at = standingDot(c);
  return at ? at.step : d.length ? d[0].step : stepName('intake');
}

/** The words under the dots and their tone: now (the agent works), wait (needs you), done, idle. */
export function stepLabel(c, running) {
  if (running) {
    const [name, step] = poolStep(running.stage);
    // The card's own dot names the step also before the registry has arrived.
    const id = stepIdOf(running.stage) || 'build';
    const stage = (dotsOf(c).find(d => d.id === id) || {}).step || name;
    return { text: step ? `${stage} · ${step}` : stage, cls: 'now' };
  }
  if (isDone(c)) return { text: 'Done', cls: 'done' };
  if (isClosedUnmerged(c)) return { text: 'Closed', cls: 'idle' };
  const stage = stageOf(c);
  const problem = dotsOf(c).some(x => x.state === 'problem' && !isTriageQuestion(c, x));
  const status = c && c.status;
  // Merged by the pool is done work (green); a parked task says why instead of a step it does not stand at.
  if (status && status.pill === 'Merged') return { text: 'Merged', cls: 'done' };
  if (status && /^Parked/.test(status.text) && !problem) return { text: status.text, cls: 'idle' };
  if (problem || (c && c.actionDue)) {
    const action = (c && c.actionLabel) ? (ACTION_TEXT[c.actionLabel] || c.actionLabel) : 'needs you';
    // Red is a failure; a draft or a question that waits for a person is amber.
    return { text: `${stage} · ${action}`, cls: problem ? 'wait' : 'hold' };
  }
  if (dotsOf(c).some(x => x.state === 'paused')) return { text: `${stage} · paused: usage limit`, cls: 'hold' };
  if (c && c.outsideAutopilot) return { text: 'Not started', cls: 'idle' };
  return { text: stage, cls: 'idle' };
}

/**
 * The mini stepper: nine 12px dots (the base's status dots, one per step the server sends) joined by 20px lines, green up to
 * the furthest stage reached. The current dot pulses only while the pool or a job runs the task; a stage that waits for a person is red.
 */
const WORD = { pending: 'waiting', current: 'running', done: 'passed', problem: 'failed', paused: 'paused: usage limit' };

export function miniSteps(dots, running = null, c = null) {
  const d = dots || [];
  const waits = c && c.actionDue;
  const stateOf = x => x.state === 'done' ? 'ok'
    : x.state === 'paused' ? (running ? 'now' : 'paused')
    // A new run over a failed stage: the agent works there again, so the dot pulses instead of staying red.
    : x.state === 'problem' ? (running ? 'now' : 'wait')
      : x.state === 'current' ? (running ? 'now' : waits ? 'human' : '') : '';
  return h('span', { class: 'ap', role: 'img', 'aria-label': d.map(x => `${x.step} · ${WORD[x.state] || x.state}`).join(', ') },
    d.flatMap((x, i) => [i ? h('b', { class: x.state !== 'pending' ? 'ok' : '' }) : null, statusDot(stateOf(x))]));
}

export { lastTime, ageText };

/** The NEXT column's value: Running, the card's action label, or None. */
export function nextOf(c, running) {
  if (running) return 'Running';
  return c && c.actionDue && c.actionLabel ? c.actionLabel : 'None';
}

const slotText = running => {
  const s = String((running && running.slot) || '').trim();
  return s ? s[0].toUpperCase() + s.slice(1) : 'Running';
};

const rowAttrs = (item, base, { selected, running, moved, onSelect }) => ({
  class: `${base}${running ? ' is-running' : ''}${moved ? ' moved' : ''}${selected ? ' cur' : ''}`,
  'data-id': String(item.id), tabindex: '0', role: 'row', 'aria-current': selected ? 'true' : null,
  onclick: () => { if (onSelect) onSelect(); },
  onkeydown: ev => { if ((ev.key === 'Enter' || ev.key === ' ') && onSelect) { if (ev.preventDefault) ev.preventDefault(); onSelect(); } },
});

/**
 * One wide row (task 646, frame 8): Task (#id and the title on one line), the shared Autopilot step dots and Updated.
 * The same 52px row as the Tasks list, without the Triage column. The reason a step waits is the dots' tooltip.
 */
export function tableRow(key, item, c, opts = {}) {
  const { running = null } = opts;
  const meta = [item.assignedTo || null, ...((item.labels || c.labels || []).slice(0, 4))].filter(Boolean).join(' · ');
  return h('div', rowAttrs(item, 'prow g', opts),
    h('span', { class: 'wi' },
      h('span', { class: 't' }, h('span', { class: 'id' }, `#${item.id}`), h('span', { class: 'ttl', title: meta ? `${item.title}
${meta}` : item.title }, item.title))),
    h('span', { class: 'steps' }, dotsOf(c).length ? stepDots(c, running) : null,
      // A closed row says how it ended under the dots; open rows are unchanged (#439).
      item.state === 'closed' && c.status && c.status.text
        ? h('div', { class: `stg ${c.status.text === 'Done · merged' ? 'done' : 'idle'}`, 'data-part': 'closed-status' }, c.status.text) : null),
    h('span', { class: 'num' }, running ? 'running' : dayShort(lastOf(item))));
}

/** One card of the compact list beside the panel (task 646): the shared task card of the Tasks list. */
export function listItem(key, item, c, opts = {}) {
  const { running = null, selected = false, onSelect } = opts;
  const attrs = rowAttrs(item, 'it', opts);
  return taskCard({
    id: item.id, title: item.title, selected, selectedClass: 'cur', extra: 'it', card: c, running, item, age: ageText(item, opts.now || new Date()),
    onclick: attrs.onclick, onkeydown: attrs.onkeydown,
  });
}

/** The counts of the bar. "Needs you" is the Inbox count when it is known, so the bar and the Inbox badge agree. */
export function statsOf(items, cards, running, inboxCount = null, gate = null, draftPr = true) {
  const card = i => (cards && cards[i.id]) || {};
  const drafts = items.filter(i => { const c = card(i); return c.actionDue && stageIdOf(c) === 'merge'; }).length;
  return [
    { label: 'Work items', n: items.length },
    { label: 'Running', n: items.filter(i => running.has(String(i.id))).length },
    { label: 'Needs you', n: Number.isInteger(inboxCount) ? inboxCount : items.filter(i => card(i).actionDue).length, hot: true },
    // Shown only when a real draft waits: a count of 0 is noise, and a count with no draft behind it is wrong.
    ...(drafts > 0 ? [{ label: draftPr === false ? 'PRs to review' : 'Drafts to review', n: drafts }] : []),
    { label: 'Not started', n: items.filter(i => card(i).outsideAutopilot).length },
    { label: 'Stale triage', n: items.filter(i => i.triage && i.triage.stale).length },
    // Task 681: regression links after a merge (an incident proxy). Shown always; it changes no trust level.
    ...(gate ? [{ label: 'Regressions', n: gate.regressions || 0,
      title: 'Merges undone, failed checks after a merge, reopened tasks and bug tasks that point back to a task merged within 14 days' }] : []),
    // How often a person's decision matched the gate's verdict, from the Runs page that is gone (D-056).
    ...(gate && gate.decided > 0 ? [{ label: 'Person agrees with gate', n: `${Math.round(100 * gate.agreementRate)}%`,
      title: `${gate.agreed} of ${gate.decided} decisions matched the gate's verdict` }] : []),
  ];
}

/**
 * The State options: "open" (every state but closed, the default view) first, the tracker's own states, then "closed". "closed" is
 * always offered: the closed items are read only when it is chosen or when nothing is (All), so it has no count before that.
 */
const stateOptions = items => {
  const counts = countBy(items, i => [i.state || 'open']);
  const open = items.filter(i => (i.state || 'open') !== 'closed').length;
  const others = [...counts].filter(([k]) => k !== 'open' && k !== 'closed').map(([value, count]) => ({ value, text: value, count }));
  return [{ value: 'open', text: 'open', count: open }, ...others, ...(counts.has('closed') ? [{ value: 'closed', text: 'closed', count: counts.get('closed') }] : [{ value: 'closed', text: 'closed' }])];
};

/** A closed task needs nothing from a person: its list card shows no "needs you" mark and no action button (task 930). */
export const quietCard = c => (c && (c.actionDue || c.actionLabel) ? { ...c, actionDue: false, actionLabel: null } : c);

const NOBODY = 'Nobody';
const countBy = (items, keyOf) => {
  const counts = new Map();
  for (const i of items) for (const k of keyOf(i)) counts.set(k, (counts.get(k) || 0) + 1);
  return counts;
};

/** The values each filter chip offers, with their counts: STATE, STEP, NEXT, LABEL and OWNER. */
export function filterOptions(items, cards, running) {
  const card = i => (cards && cards[i.id]) || {};
  const opt = counts => [...counts].map(([value, count]) => ({ value, text: value, count }));
  const steps = countBy(items, i => [stageOf(card(i))]);
  const next = countBy(items, i => [nextOf(card(i), running.get(String(i.id)))]);
  const ordered = (counts, first, last) => [...(first ? [[first, counts.get(first) || 0]] : []),
    ...[...counts].filter(([k]) => k !== first && k !== last), ...(last && counts.has(last) ? [[last, counts.get(last)]] : [])];
  return {
    state: stateOptions(items),
    step: stageNamesOf(cards).map(s => ({ value: s, text: s, count: steps.get(s) || 0 })),
    next: ordered(next, 'Running', 'None').map(([value, count]) => ({ value, text: value, count })),
    label: opt(countBy(items, i => i.labels || card(i).labels || [])).sort((a, b) => b.count - a.count || a.text.localeCompare(b.text)),
    owner: ordered(countBy(items, i => [i.assignedTo || NOBODY]), null, NOBODY).map(([value, count]) => ({ value, text: value, count })),
  };
}

/** "open" stands for every state but closed (a tracker has more than one open state); nothing chosen is All: open and closed. */
const stateMatches = (list, state) => !list || !list.length || list.map(String).includes(String(state)) || (list.includes('open') && state !== 'closed');

/** True when the task passes every chosen filter (an empty choice passes all) and the search text. */
export function matchesFilters(item, c, f, running) {
  const pick = (list, value) => !list || !list.length || list.map(String).includes(String(value));
  const any = (list, values) => !list || !list.length || values.some(v => list.includes(v));
  const run = running && running.get(String(item.id));
  const q = String(f.q || '').trim().toLowerCase();
  const words = q.replace(/^#/, '');
  return (!f.running || !!run)
    && stateMatches(f.state, item.state || 'open')
    // A saved filter or an address that holds an old step name (Qualify, Implement...) selects the step it is now.
    && pick((f.step || []).map(currentName), stageOf(c))
    && pick(f.next, nextOf(c, run))
    && any(f.label, item.labels || c.labels || [])
    && pick(f.owner, item.assignedTo || NOBODY)
    && (!words || String(item.id) === words || String(item.title || '').toLowerCase().includes(words));
}

/** Sorts by a column: item (number), next, steps (stage), cost, last (time). Ties keep the given order. */
export function sortRows(items, sort, cards, running) {
  const card = i => (cards && cards[i.id]) || {};
  const money = c => { const n = Number(String(c.cost || '').replace(/[^0-9.]/g, '')); return c.cost ? n : null; };
  const nextRank = i => { const n = nextOf(card(i), running.get(String(i.id))); return n === 'Running' ? '0' : n === 'None' ? '2' : `1${n}`; };
  const keyOf = {
    item: i => Number(i.id) || 0,
    next: nextRank,
    steps: i => stageNamesOf(cards).indexOf(stageOf(card(i))),
    cost: i => money(card(i)),
    last: i => lastTime(i),
  }[sort && sort.key];
  if (!keyOf) return [...items];
  const dir = sort.dir === 'desc' ? -1 : 1;
  return items.map((i, n) => ({ i, n, k: keyOf(i) })).sort((a, b) => {
    if (a.k === null && b.k === null) return a.n - b.n;
    if (a.k === null) return 1; // empty values go last both ways
    if (b.k === null) return -1;
    const d = a.k < b.k ? -1 : a.k > b.k ? 1 : 0;
    return d ? d * dir : a.n - b.n;
  }).map(x => x.i);
}

export { ago };
