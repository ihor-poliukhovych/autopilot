// The Pipeline table of the GoOps look (#571, D-055): rows, the compact list beside the panel, the mini stepper and its
// label, the stats, the filter options and the column sorting. Pure builders: pipeline.js draws the page with them.
import { h, ago } from './dom.js';
import { statusDot } from './ui.js';
import { taskCard, lastTime, ageText, ACTION_TEXT, shortWhen as dayShort, lastOf } from './task-row.js';
import { stepDots } from './stepdots.js';

/** The step names the lists know when no card has loaded yet; the lists use the names of the cards' own dots (PipelineSteps.Steps on the server). */
export const STAGE_NAMES = ['Start', 'Qualify', 'Implement', 'Merge', 'Verify dev', 'Verify prod', 'Done'];

/** The step names in order, from the first card that has dots, else STAGE_NAMES. */
export function stageNamesOf(cards) {
  for (const c of Object.values(cards || {})) if (c && c.dots && c.dots.length) return c.dots.map(d => d.step);
  return STAGE_NAMES;
}



/** The pool's slot stage as the stepper's stage and sub-step ("gate" → Implement · Gate). */
export function poolStep(stage) {
  const s = String(stage || '');
  if (s === 'triage') return ['Qualify', 'Triage'];
  if (s === 'implementer') return ['Implement', 'Implementer 1'];
  if (s === 'gate') return ['Implement', 'Gate'];
  if (s === 'waiting to merge') return ['Merge', 'Waiting to merge'];
  if (s === 'merging') return ['Merge', 'Merge into pool branch'];
  const round = /^reviewer round (\d+)$/.exec(s);
  if (round) return ['Implement', `Review ${round[1]}`];
  return ['Implement', s || 'running'];
}

const dotsOf = c => (c && c.dots) || [];
const isDone = c => { const d = dotsOf(c); return d.length > 0 && d[d.length - 1].state === 'done'; };

/** The stage a task stands at: the stage with a problem, else the current one, else Done or Start. */
export function stageOf(c) {
  const d = dotsOf(c);
  if (isDone(c)) return 'Done';
  const at = d.find(x => x.state === 'problem') || d.find(x => x.state === 'paused') || d.find(x => x.state === 'current');
  return at ? at.step : 'Start';
}

/** The words under the dots and their tone: now (the agent works), wait (needs you), done, idle. */
export function stepLabel(c, running) {
  if (running) { const [stage, step] = poolStep(running.stage); return { text: `${stage} · ${step}`, cls: 'now' }; }
  if (isDone(c)) return { text: 'Done', cls: 'done' };
  const stage = stageOf(c);
  const problem = dotsOf(c).some(x => x.state === 'problem');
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
  if (stage === 'Start' || (c && c.outsideAutopilot)) return { text: 'Not started', cls: 'idle' };
  return { text: stage, cls: 'idle' };
}

/**
 * The mini stepper: seven 12px dots (the base's status dots) joined by 20px lines, green up to the furthest stage
 * reached. The current dot pulses only while the pool or a job runs the task; a stage that waits for a person is red.
 */
export function miniSteps(dots, running = null, c = null) {
  const d = dots || [];
  const waits = c && c.actionDue;
  const stateOf = x => x.state === 'done' ? 'ok'
    : x.state === 'paused' ? (running ? 'now' : 'paused')
    // A new run over a failed stage: the agent works there again, so the dot pulses instead of staying red.
    : x.state === 'problem' ? (running ? 'now' : 'wait')
      : x.state === 'current' ? (running ? 'now' : waits ? 'human' : '') : '';
  return h('span', { class: 'ap', role: 'img', 'aria-label': d.map(x => `${x.step}: ${x.state}`).join(', ') },
    d.flatMap((x, i) => [i ? h('b', { class: x.state !== 'pending' ? 'ok' : '' }) : null, statusDot(stateOf(x), '', x.step)]));
}

/** What each of the seven step circles means: the legend on the Pipeline page. */
export const STEP_LEGEND = [
  ['Start', 'the task is created'],
  ['Qualify', 'triage decides if the agent can do it'],
  ['Implement', 'the agent writes the change, then review and gate'],
  ['Merge', 'a draft pull request waits for a person'],
  ['Verify dev', 'check the change on dev'],
  ['Verify prod', 'check the change in production'],
  ['Done', 'finished'],
];

export function stepLegend() {
  return h('p', { class: 'step-legend', 'data-part': 'step-legend' }, 'Steps: ',
    STEP_LEGEND.flatMap(([n, t], i) => [i ? ' · ' : null, h('b', {}, n), ` ${t}`]));
}

export { lastTime, ageText };

/** The one word of a card's action: the short form when the action text is long (a park reason, a run's problem). */
const actionWord = c => (c && (c.actionShort || c.actionLabel)) || null;

/** The NEXT column's value: Running, the card's action word, or None. */
export function nextOf(c, running) {
  if (running) return 'Running';
  return c && c.actionDue && actionWord(c) ? actionWord(c) : 'None';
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
    h('span', { class: 'steps' }, dotsOf(c).length ? stepDots(c, running) : null),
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

/** The counts of the bar. "Needs you" counts the rows with an action due; a draft is such a row whose Merge is current. */
export function statsOf(items, cards, running, gate = null) {
  const card = i => (cards && cards[i.id]) || {};
  // Not every row at Merge is a draft: a draft the person rejected is a problem there.
  const drafts = items.filter(i => { const c = card(i); return c.actionDue && dotsOf(c).some(d => d.step === 'Merge' && d.state === 'current'); }).length;
  return [
    { label: 'Work items', n: items.length },
    { label: 'Running', n: items.filter(i => running.has(String(i.id))).length },
    { label: 'Needs you', n: items.filter(i => card(i).actionDue).length, hot: true },
    // Shown only when a real draft waits: a count of 0 is noise, and a count with no draft behind it is wrong.
    ...(drafts > 0 ? [{ label: 'Drafts to review', n: drafts }] : []),
    { label: 'Not started', n: items.filter(i => card(i).outsideAutopilot).length },
    { label: 'Stale triage', n: items.filter(i => i.triage && i.triage.stale).length },
    // How often a person's decision matched the gate's verdict, from the Runs page that is gone (D-056).
    ...(gate && gate.decided > 0 ? [{ label: 'Person agrees with gate', n: `${Math.round(100 * gate.agreementRate)}%`,
      title: `${gate.agreed} of ${gate.decided} decisions matched the gate's verdict` }] : []),
  ];
}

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
    state: opt(countBy(items, i => [i.state || 'open'])),
    step: stageNamesOf(cards).map(s => ({ value: s, text: s, count: steps.get(s) || 0 })),
    next: ordered(next, 'Running', 'None').map(([value, count]) => ({ value, text: value, count })),
    label: opt(countBy(items, i => i.labels || card(i).labels || [])).sort((a, b) => b.count - a.count || a.text.localeCompare(b.text)),
    owner: ordered(countBy(items, i => [i.assignedTo || NOBODY]), null, NOBODY).map(([value, count]) => ({ value, text: value, count })),
  };
}

/** True when the task passes every chosen filter (an empty choice passes all) and the search text. */
export function matchesFilters(item, c, f, running) {
  const pick = (list, value) => !list || !list.length || list.map(String).includes(String(value));
  const any = (list, values) => !list || !list.length || values.some(v => list.includes(v));
  const run = running && running.get(String(item.id));
  const q = String(f.q || '').trim().toLowerCase();
  const words = q.replace(/^#/, '');
  return (!f.running || !!run)
    && pick(f.state, item.state || 'open')
    && pick(f.step, stageOf(c))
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
