// What the Pool page says about a pool run, worked out from the pool status the API sends.
// Pure functions: no DOM, no network, no clock unless one is passed in. The page and the tests share them.
import { isPersonPause } from './poolrun.js';
import { stepIdOf, stepName } from './stepnames.js';
import { ageText } from './poolselfcheck.js';

/** Rows the queue shows before "Show N more". */
export const QUEUE_CAP = 5;

/** Rows the event list shows before "All events". */
export const EVENT_CAP = 6;

/** A rough guess for the estimate: implement attempts plus a master call or a retry per task. */
export const AGENT_RUNS_PER_TASK = 2;

// The words for each backend run status (the lead of the chips line). Queued is still planning; the review of the whole run
// (verify, attack, judge, fix) is the Final PR step; a run that needs a person waits for you.
const STEP_OF = {
  Planned: 'Planned', Queued: 'Planned',
  // A person pause keeps the run on the Running step: tasks that started finish, nothing new starts.
  Running: 'Running', Paused: 'Running',
  NeedsPerson: 'Waiting for you',
  Reviewing: 'Final PR', ReadyForPerson: 'Final PR',
  Done: 'Done',
};

const SUB_TEXT = {
  Working: 'working',
  WaitingForSlot: 'waiting for a slot',
  PausedInfrastructure: 'paused: a tool or the network failed',
  PausedBudget: 'paused: usage limit reached',
  ParkedTasksWaiting: 'tasks are waiting for you',
  PrVerify: 'checking the final PR',
  Attack: 'attack review',
  Judge: 'judging',
  Fixing: 'fixing what was found',
  ReVerify: 'checking again',
};

const plural = (n, one, many) => `${n} ${n === 1 ? one : many ?? one + 's'}`;

/**
 * True when the run is paused because the Claude subscription's usage limit was reached: the run records that as an
 * infrastructure pause, and only the detail of its newest pause event (or the pause record) names the usage limit.
 */
export function usageLimitPause(status) {
  if (/usage limit/i.test(status?.pause?.reason ?? '')) return true;
  if (status?.subStatus !== 'PausedInfrastructure') return false;
  const last = [...(status?.timeline ?? [])].reverse().find(e => e.event === 'PauseInfrastructure');
  return /usage limit/i.test(last?.detail ?? '');
}

/** The queue rows (status.queue) that wait for the person, counted by readiness word. */
export function readinessCounts(queue) {
  const counts = { ready: 0, waits: 0, notTriaged: 0, needsAnswer: 0, parked: 0 };
  for (const q of queue ?? []) {
    const word = q.readiness ?? '';
    if (word === 'ready') counts.ready++;
    else if (word.startsWith('waits for')) counts.waits++;
    else if (word === 'not triaged') counts.notTriaged++;
    else if (word === 'needs an answer') counts.needsAnswer++;
    else if (word === 'parked') counts.parked++;
  }
  return counts;
}

/**
 * The one state every part of the card reads (pill, stepper, sentence, chips, counts): the backend status,
 * except that a run with no events yet (a run started from the CLI: Planned) is Running while the project
 * is busy or a slot works. `busy` defaults to status.busy.
 */
export function effectiveStatus(status, busy = status?.busy === true) {
  const name = status?.status ?? 'Planned';
  return name === 'Planned' && (busy || runningTaskCount(status) > 0) ? 'Running' : name;
}

/**
 * How many tasks wait for the person. With the classification of the status API only the "you" group counts;
 * without it, the parked tasks. The run itself counts when it needs a person.
 */
export function waitingCount(status) {
  const parked = status?.waitCounts ? status.waitCounts.you : status?.parked?.length ?? 0;
  return effectiveStatus(status) === 'NeedsPerson' ? Math.max(1, parked) : parked;
}

/**
 * Tasks done: `inRun` is what the latest run finished; `total` adds the tasks merged into the integration
 * branches since their last final PR (status.integration.merges and every release's, so the count does not drop
 * when the next run starts for another branch), the tasks merged into the base branch when
 * there is no integration branch (status.mergedTaskIds) and the merged ones in the run timeline, each task
 * counted once. Never below the run's own count, so finished work shows without an active run.
 * `ids` lists the merged task ids.
 */
export function doneCounts(status) {
  const inRun = status?.progress?.done ?? 0;
  const ids = new Set();
  const branches = [status?.integration, ...(status?.releaseIntegrations ?? []).map(r => r?.integration)];
  for (const b of branches) for (const m of b?.merges ?? []) if (m?.workItemId) ids.add(String(m.workItemId));
  for (const id of status?.mergedTaskIds ?? []) if (id) ids.add(String(id));
  for (const e of status?.timeline ?? []) if (e?.event === 'TaskMerged' && e.taskId) ids.add(String(e.taskId));
  return { inRun, total: Math.max(inRun, ids.size), ids: [...ids] };
}

/** Where the tasks that wait for the person are, in words. Empty when nothing waits. */
export function waitingPlace(status) {
  // With the classification of the status API only the tasks that need a person count.
  const parked = status?.waitCounts ? status.waitCounts.you : status?.parked?.length ?? 0;
  const run = effectiveStatus(status) === 'NeedsPerson';
  if (parked && run) return `${plural(parked, 'task')} parked in the queue below; the run also needs your decision`;
  if (parked) return `${plural(parked, 'task')} parked in the queue below`;
  if (run) return 'the run needs your decision';
  return '';
}

/** Tasks the agent works on right now and tasks that wait for a slot, from status.slots. */
export function slotCounts(status) {
  const slots = status?.slots ?? [];
  return {
    working: slots.filter(s => s.state === 'running').length,
    waiting: slots.filter(s => s.state !== 'running' && s.state !== 'interrupted').length,
    interrupted: slots.filter(s => s.state === 'interrupted').length,
  };
}

/** How long ago a slot was last seen alive, in words ("no sign of life 5 min ago"); the slot's detail when it has no usable time. */
export function interruptedText(slot, now = new Date()) {
  const since = slot?.since ? new Date(slot.since).getTime() : NaN;
  const end = new Date(now).getTime();
  if (Number.isNaN(since) || Number.isNaN(end)) return slot?.detail ?? '';
  return `no sign of life ${elapsedText(Math.max(0, Math.floor((end - since) / 60000)))} ago`;
}

/** Puts an interrupted task back: the server drops its slot and queues it again, then the page reloads. */
export async function putBack(key, id, { post, reload, toast }) {
  try {
    await post(`/projects/${encodeURIComponent(key)}/pool/interrupted/${encodeURIComponent(id)}/put-back`);
    await reload();
  } catch (e) { toast(e.message, true); }
}

/** Whole minutes between two instants, never negative; null when either is missing or not a date. */
function minutesBetween(from, now) {
  const start = from ? new Date(from).getTime() : NaN;
  const end = new Date(now).getTime();
  if (Number.isNaN(start) || Number.isNaN(end)) return null;
  return Math.max(0, Math.floor((end - start) / 60000));
}

/** Elapsed minutes as words: "less than 1 min", "4 min", "1 h 05 min". */
export function elapsedText(minutes) {
  return minutes < 1 ? 'less than 1 min' : duration(minutes);
}

/** The slots the agent works on right now (state running). Waiting slots are not work. */
export function workingSlots(status) {
  return (status?.slots ?? []).filter(s => s.state === 'running' && !s.inGate);
}

/** Every running task: those in a slot and those in the gate. */
export function runningTaskCount(status) {
  return workingSlots(status).length + gateSlots(status).length;
}

/** Tasks in the merge gate that hold no slot (pool.maxTasksInFlight): they run, but they are listed apart from the slots. */
export function gateSlots(status) {
  return (status?.slots ?? []).filter(s => s.state === 'running' && s.inGate);
}

/**
 * One line for a running task: "#12 Title: review round 2, attempt 1, 4 min in this stage, 17 min total".
 * A missing stage reads "working"; a missing attempt or stage start leaves that part out.
 */
export function stageLine(slot, now = new Date()) {
  const stage = slot?.stage?.trim() || 'working';
  const step = slot?.step;
  const parts = [step?.name ? `${stage}: ${step.name}` : stage];
  if (slot?.attempt != null) parts.push(`attempt ${slot.attempt}`);
  const inStage = minutesBetween(slot?.stageSince, now);
  if (inStage !== null) parts.push(`${elapsedText(inStage)} in this stage`);
  const total = minutesBetween(slot?.since, now);
  if (total !== null) parts.push(`${elapsedText(total)} total`);
  return `#${slot?.id} ${slot?.title ?? ''}: ${parts.join(', ')}`.replace(/\s+:/, ':');
}

/**
 * The one sentence at the top of the Pool page, in plain words. Examples:
 * "Running: 2 tasks; 5 merged; nothing needs you right now", "Paused; 1 merged; 2 tasks need you",
 * "Idle: no task is running; none merged yet; nothing needs you right now", "Finished: 5 merged; nothing needs you right now",
 * "Pool stopped: 4 tasks left over; none merged yet; nothing needs you right now" (the pool died and left slots behind).
 */
export function summarySentence(status) {
  const name = effectiveStatus(status);
  const working = runningTaskCount(status);
  const merged = doneCounts(status).total;
  const needs = waitingCount(status);
  const mergedText = merged ? `${merged} merged` : 'none merged yet';
  const needsText = needs ? (needs === 1 ? '1 task needs you' : `${needs} tasks need you`) : 'nothing needs you right now';
  const leftOver = status?.poolAlive === false ? status?.leftOver ?? 0 : 0;
  let lead;
  if (leftOver > 0 && working === 0) lead = `Pool stopped: ${plural(leftOver, 'task')} left over`;
  else if (status?.heartbeatOld && status?.noRunLine) lead = status.noRunLine.replace(/\.$/, '');
  else if (status?.noRunLine && working === 0) lead = status.noRunLine.replace(/\.$/, '');
  else if (status?.pause || name === 'Paused') lead = 'Paused';
  else if (working > 0) lead = `Running: ${plural(working, 'task')}`;
  else if (name === 'Done' || name === 'ReadyForPerson') lead = 'Finished';
  else lead = 'Idle: no task is running';
  const middle = lead === 'Finished' && !merged ? [] : [mergedText];
  return [lead, ...middle, needsText].join('; ');
}

/** The state pill next to the title. `busy` is true while a run holds the project. */
export function statePill(status, busy) {
  const name = effectiveStatus(status, busy);
  const live = name === 'Queued' || name === 'Running' || name === 'Reviewing';
  if (live && !busy && runningTaskCount(status) === 0) return { text: 'Not running', tone: 'idle' };
  if (name === 'Planned') return { text: 'Not started', tone: 'idle' };
  if (name === 'Queued') return { text: 'Queued', tone: 'run' };
  if (name === 'Running') return status?.pause ? { text: 'Paused', tone: 'idle' } : { text: 'Running', tone: 'run' };
  if (name === 'Reviewing') return { text: 'Final PR check', tone: 'run' };
  if (name === 'ReadyForPerson') return { text: 'Ready for you', tone: 'need' };
  if (name === 'NeedsPerson') return { text: 'Needs you', tone: 'need' };
  if (name === 'Done') return { text: 'Done', tone: 'ok' };
  if (name === 'Failed') return { text: 'Failed', tone: 'bad' };
  if (name === 'Paused') return { text: 'Paused', tone: 'idle' };
  return { text: 'Cancelled', tone: 'idle' };
}

/** Plain labels for the readiness counts, each with a tooltip. "needs your answer" links to the Inbox. */
export function readinessChips(counts) {
  const out = [];
  const add = (n, label, title, extra) => { if (n) out.push({ text: `${n} ${label}`, tone: '', title, ...extra }); };
  add(counts.ready, 'ready to start', 'Triaged, and no task it depends on is still in the pool.');
  add(counts.waits, 'waiting for a dependency', 'Triaged, but a task it depends on is still in the pool and has to be done first.');
  add(counts.notTriaged, 'waiting for triage', 'Not triaged yet: the agent has not judged this task, so it cannot start.');
  add(counts.needsAnswer, 'needs your answer', 'Triage asked you a question. Answer it in the Inbox and the task becomes ready.', { link: 'inbox' });
  return out;
}

/** Shown while autopilot.json was written after the running pool started. */
export const SETTINGS_CHANGED_NOTE =
  'autopilot.json changed after this pool run started. The pool settings are read again before each task; all other changes, the gate settings included, apply from the next pool run.';

/** The note the Pool page always shows (not only as a chip) when the settings file changed after the run started, else null. */
export function settingsChangedNote(status) {
  return status?.settingsChangedAfterStart ? SETTINGS_CHANGED_NOTE : null;
}

/** The small chips under the stepper: what the current step is doing right now. */
export function subChips(status) {
  const name = effectiveStatus(status);
  const sub = status?.subStatus && status.subStatus !== 'None' ? status.subStatus : null;
  const counts = readinessCounts(status?.queue);
  const slots = slotCounts(status);
  const chips = [];
  const chip = (text, tone) => chips.push({ text, tone: tone ?? '' });
  let lead = STEP_OF[name] ?? name;
  if (name === 'Planned' || name === 'Queued') {
    const total = status?.queue?.length ?? 0;
    chip(plural(total, 'task') + ' ordered');
    if (name === 'Queued') chip('queued to start');
    for (const c of readinessChips(counts)) chips.push(c);
  } else if (name === 'Running') {
    if (sub === 'Working' || sub === null) chip(slots.working ? `${slots.working} working` : 'working', 'run');
    else chip(sub === 'PausedInfrastructure' && usageLimitPause(status) ? SUB_TEXT.PausedBudget : SUB_TEXT[sub] ?? sub);
    if (slots.waiting && sub === 'Working') chip(`${slots.waiting} waiting for a slot`);
    if (status?.pause && sub !== 'PausedInfrastructure' && sub !== 'PausedBudget') chip('paused');
  } else if (name === 'Paused') {
    chip(sub ?? 'paused, nothing is running');
  } else if (name === 'Reviewing') {
    chip(SUB_TEXT[sub] ?? 'reviewing', 'run');
  } else if (name === 'ReadyForPerson') {
    chip('the final PR is ready for you to review');
  } else if (name === 'NeedsPerson') {
    chip('a person has to decide', 'need');
  } else if (name === 'Done') {
    chip('finished');
  } else if (name === 'Failed' || name === 'Cancelled') {
    lead = name;
    chip(name === 'Failed' ? 'the run stopped with an error' : 'the run was cancelled');
  }
  if (status?.warning) chip(status.warning, 'need');
  if (status?.integrationRemote) chip(status.integrationRemote, 'need');
  return { lead, chips };
}

/**
 * How the summary shows the project's own branch. When the latest run was a release's, that branch is not the
 * run's: it is 'earlier' while it still holds merges (they wait for its final PR), else 'hidden'. Otherwise 'current'.
 */
export function projectBranchRole(status) {
  if (!status?.releaseIntegrations?.some(r => r.release === status.release)) return 'current';
  return status.integration?.branch && status.integration.merges?.length ? 'earlier' : 'hidden';
}

/**
 * Segments of the progress strip: done, running and the four waiting groups (you, other, slot, pool). They add
 * up to the tasks counted. `waiting` (= you) and `queued` (the other three) are kept for the older readers.
 */
export function progressSegments(status) {
  // A task that is merged and still listed in the queue counts as done only.
  const merged = new Set(doneCounts(status).ids);
  const queue = (status?.queue ?? []).filter(q => !merged.has(String(q?.id)));
  const done = doneCounts(status).total;
  const w = status?.waitCounts;
  if (w) {
    const waitingAll = w.you + w.otherTask + w.slot + w.pool;
    const running = Math.max(0, Math.min(slotCounts(status).working, queue.length - waitingAll));
    return { done, running, you: w.you, other: w.otherTask, slot: w.slot, pool: w.pool, waiting: w.you, queued: w.otherTask + w.slot + w.pool, total: done + running + waitingAll };
  }
  const counts = readinessCounts(queue);
  const running = Math.min(slotCounts(status).working, queue.length - counts.parked);
  const waiting = counts.parked;
  const queued = Math.max(0, queue.length - running - waiting);
  return { done, running, you: waiting, other: 0, slot: queued, pool: 0, waiting, queued, total: done + queue.length };
}

/** The waiting groups in the order the page names them: [status key, segment key, words]. */
export const WAIT_GROUPS = [
  ['you', 'you', 'waiting for you'],
  ['otherTask', 'other', 'waiting for another task'],
  ['slot', 'slot', 'waiting for a slot'],
  ['pool', 'pool', 'held by the pool'],
];

/** The groups other than "you" as small chips next to Running: { text, group }. Empty groups are left out. */
export function waitChips(status) {
  const w = status?.waitCounts;
  if (!w) return [];
  return WAIT_GROUPS.slice(1).filter(([key]) => w[key] > 0).map(([key, , words]) => ({ text: `${w[key]} ${words}`, group: key }));
}

/** The line under the bar: "12 waiting for you · 41 waiting for another task · 9 waiting for a slot". */
export function waitLine(status) {
  const w = status?.waitCounts;
  if (!w) return '';
  return WAIT_GROUPS.filter(([key]) => w[key] > 0).map(([key, , words]) => `${w[key]} ${words}`).join(' · ');
}

/** Whom the task waits for, from status.waiting: { id, group, code, waitsFor, text }, or null. */
export function waitOf(status, id) {
  return (status?.waiting ?? []).find(w => String(w.id) === String(id)) ?? null;
}

const roundMinutes = m => Math.max(5, Math.round(m / 5) * 5);
const hhmm = d => `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`;
const perHourText = n => String(Math.round(n * 10) / 10);

/**
 * The words of the estimate from status.estimate: percent, the main line, the range, the rate, what is left
 * out and the budget line. Null without an estimate.
 */
export function estimateLines(status) {
  const e = status?.estimate;
  if (!e) return null;
  const main = {
    'estimate': () => `about ${duration(roundMinutes(e.minutes))} left, around ${hhmm(new Date(e.finishAt))}`,
    'not-enough-data': () => 'not enough data yet',
    'all-done': () => 'every planned task is merged',
    'nothing-left': () => 'nothing left for the agent',
  }[e.state]?.() ?? '';
  const range = e.state === 'estimate' && e.lowMinutes != null && e.highMinutes != null && e.lowMinutes !== e.highMinutes
    ? `range ${duration(roundMinutes(e.lowMinutes))} to ${duration(roundMinutes(e.highMinutes))}` : null;
  const rate = e.state === 'estimate' && e.perHour ? `${perHourText(e.perHour)} merged an hour over the last 3 h` : null;
  const out = [e.waitingForYou && `${e.waitingForYou} waiting for you`, e.heldByPool && `${e.heldByPool} held by the pool`].filter(Boolean);
  const excluded = out.length ? `plus ${out.join(' and ')}, not in the estimate` : null;
  const b = e.budget;
  let budget = null;
  if (b) {
    if (!b.max) budget = `Agent runs ${b.used} in 24 h, no daily limit`;
    else if (b.minutesToLimit === 0) budget = `Agent runs ${b.used} of ${b.max} in 24 h; the budget is reached`;
    else if (b.minutesToLimit) budget = `Agent runs ${b.used} of ${b.max} in 24 h; at ${perHourText(b.perHour)} an hour the budget is reached in about ${duration(roundMinutes(b.minutesToLimit))}`;
    else budget = `Agent runs ${b.used} of ${b.max} in 24 h`;
  }
  return { percent: `${e.percent} %`, main, range, rate, excluded, budget };
}

/** The ids of the four steps of a running task's small stepper; their names are the server's (the Core registry). */
const SLOT_IDS = ['build', 'review', 'approve', 'merge'];
// Review is a sub-step of Build since ADR 0158, so the registry has no step of that id; the slot stepper still shows it.
const slotNames = () => SLOT_IDS.map(id => (id === 'review' ? 'Review' : stepName(id)));

/** The steps of a research task: the agent reads and searches, its proposals become tasks, the report is ready. */
export const RESEARCH_STEPS = ['Research', 'Proposals', 'Report'];

const dotsAt = (steps, at) => steps.map((_, i) => (i < at ? 'ok' : i === at ? 'now' : ''));

/** Where a running task's stage sits on its small stepper: { at, label, steps, dots: ['ok' | 'now' | ''] }. */
export function slotSteps(stage) {
  const word = (stage ?? '').trim().toLowerCase();
  if (word.startsWith('research')) {
    const at = word.includes('proposals') ? 1 : 0;
    return { at, label: RESEARCH_STEPS[at], steps: RESEARCH_STEPS, dots: dotsAt(RESEARCH_STEPS, at) };
  }
  const round = /^review round (\d+)/.exec(word);
  // The step comes from the server's alias map (a stage such as "implementer, slice 1 of 3" reads by its first word).
  const id = stepIdOf(word);
  // Triage is a step of its own and a review round a sub-step of Build (ADR 0158, 0167): the slot stepper still has its own dots for them.
  const at = round ? SLOT_IDS.indexOf('review') : Math.max(0, SLOT_IDS.indexOf(id));
  let label = 'Working';
  if (word.startsWith('triage')) label = 'Triage';
  else if (id === 'spec' || id === 'build') label = round ? `Review ${round[1]}` : stepName(id);
  else if (round) label = `Review ${round[1]}`;
  else if (word === 'approve') label = 'Gate';
  else if (word === 'waiting to merge') label = 'Waiting to merge';
  else if (word === 'merging') label = stepName('merge');
  const steps = slotNames();
  return { at, label, steps, dots: dotsAt(steps, at) };
}

/** The stepper of a task that just ended (status.finished): every step done and how it ended. */
export function finishedSteps(outcome) {
  const steps = outcome === 'report' ? RESEARCH_STEPS : slotNames();
  return { at: steps.length - 1, label: outcome === 'report' ? 'Report ready' : 'Merged', steps, dots: steps.map(() => 'ok') };
}

/** When the latest run started (its first Start event), or null. */
export function startedAt(status) {
  const start = (status?.timeline ?? []).find(e => e.event === 'Start');
  return start ? new Date(start.time) : null;
}

/** About how many minutes are left, from the pace so far. Null until a task has finished. */
export function minutesLeft(status, now = new Date()) {
  const start = startedAt(status);
  const seg = progressSegments(status);
  if (!start || seg.done < 1) return null;
  const remaining = seg.running + seg.queued;
  if (remaining === 0) return null;
  const minutes = Math.round(((now - start) / 60000 / seg.done) * remaining);
  return minutes > 0 ? minutes : null;
}

export function duration(minutes) {
  return minutes < 60 ? `${minutes} min` : `${Math.floor(minutes / 60)} h ${String(minutes % 60).padStart(2, '0')} min`;
}

/** Rough count of agent runs a pool of this size needs. */
export function estimateAgentRuns(taskCount) {
  return taskCount * AGENT_RUNS_PER_TASK;
}

/** The one stat line under the strip: tasks done of the total, agent runs, and time left or the idle estimate. */
export function statLine(status, now = new Date()) {
  const seg = progressSegments(status);
  const max = status?.settings?.maxAgentRuns ?? null;
  const used = status?.agentRunsToday ?? 0;
  const active = !['Planned', 'Queued'].includes(effectiveStatus(status));
  const left = minutesLeft(status, now);
  const waitingNow = waitingCount(status);
  const tasks = [`${seg.done} done`, ` (${doneCounts(status).inRun} in this run)`, waitingNow ? ` · ${waitingNow} waiting for you: ${waitingPlace(status)}` : ''];
  let right;
  if (active || used > 0) {
    right = [`agent runs used: ${max ? `${used} of ${max} (run budget)` : used}`, left ? ` · about ${duration(left)} left` : ''];
  } else {
    right = ['Estimate: about ', `${estimateAgentRuns(seg.total)}`, ' agent runs'];
  }
  const titles = {
    tasks: 'Done: tasks finished in this run plus tasks merged since the last final PR. The number in brackets is this run only.',
    right: 'Agent runs the pool started in the last 24 hours, counted against the run budget in the pool settings.',
  };
  return { tasks, right, titles };
}

/**
 * One word and a tone for a queue row. A task the agent works on shows its run state; a waiting one says what it waits
 * for (`wait`, from waitOf); the rest show readiness.
 */
export function rowPill(row, slot, wait = null) {
  if (slot?.state === 'interrupted') return { text: 'Interrupted', tone: 'warn' };
  if (slot?.state === 'running') return { text: 'Running', tone: 'run' };
  if (wait && wait.code !== 'queued') return { text: wait.text, tone: wait.group === 'you' ? 'need' : wait.group === 'pool' ? 'warn' : 'idle', waitsFor: wait.waitsFor ?? null };
  if (slot) return { text: 'Waiting for a slot', tone: 'idle' };
  const word = row?.readiness ?? '';
  if (word === 'ready') return { text: 'Ready', tone: 'ok' };
  if (word === 'needs an answer') return { text: 'Needs an answer', tone: 'need' };
  if (word === 'parked') return { text: 'Waiting for you', tone: 'need' };
  if (word === 'not triaged') return { text: 'Not triaged', tone: 'idle' };
  if (word.startsWith('waits for')) return { text: 'Waits for #' + word.slice('waits for'.length).trim(), tone: 'idle' };
  return { text: word || 'Unknown', tone: 'idle' };
}

const sentence = text => { const t = String(text ?? '').trim(); return t ? t.charAt(0).toUpperCase() + t.slice(1) + (/[.!?]$/.test(t) ? '' : '.') : ''; };
// Bare words of a triage state must never stand alone in a row: they become a sentence.
const LOOSE_WORDS = { stale: 'The earlier verdict is out of date.', 'triage failed': 'Triage failed; the earlier verdict is out of date.', 'stale triage': 'The earlier verdict is out of date.' };

/**
 * One queue row as three things: one status chip, one grey reason sentence and one action.
 * `action` is 'triage' (the existing triage call), 'putback', 'answer' (a person must answer it in the Inbox) or null. No data beyond what rowPill and waitOf have.
 */
export function queueRowView(row, slot, wait = null) {
  const pill = rowPill(row, slot, wait);
  const word = String(row?.readiness ?? '').toLowerCase();
  const loose = LOOSE_WORDS[pill.text.trim().toLowerCase()] ?? LOOSE_WORDS[word];
  let chip = pill.text;
  let reason = '';
  let action = null;
  if (slot?.state === 'interrupted') { action = 'putback'; }
  else if (slot?.state === 'running') { /* the chip says it all */ }
  else if (wait && wait.code !== 'queued') {
    chip = wait.group === 'you' ? 'Needs a person' : wait.group === 'pool' ? 'Held' : wait.waitsFor ? `Waits for #${wait.waitsFor}` : 'Waiting';
    reason = sentence(wait.text);
    if (wait.code === 'not-triaged') { chip = 'Not triaged'; action = 'triage'; }
    else if (wait.group === 'you') action = 'answer'; // "Answer ↗" goes to the Inbox
  } else if (loose) { chip = 'Needs a person'; reason = loose; action = 'triage'; }
  else if (word === 'not triaged') { reason = 'The pool triages it when its turn comes.'; action = 'triage'; }
  return { chip, tone: pill.tone, reason, action, waitsFor: pill.waitsFor ?? null, again: !!loose };
}

/** The queue rows: all of them, or the first `cap` with the count that stays hidden. */
export function queueWindow(rows, expanded, cap = QUEUE_CAP) {
  const all = rows ?? [];
  if (expanded || all.length <= cap) return { visible: all, hidden: 0, canCollapse: expanded && all.length > cap };
  return { visible: all.slice(0, cap), hidden: all.length - cap, canCollapse: false };
}

const EVENT_TEXT = {
  Enqueue: () => ['The run was queued', 'run'],
  Start: () => ['The run started', 'run'],
  SlotUnavailable: () => ['Waiting for a free slot', 'idle'],
  SlotGranted: t => [`${t} started`, 'run'],
  PauseInfrastructure: (t, detail) => {
    if (!/usage limit/i.test(detail ?? '')) return ['Paused: a tool or the network failed', 'idle'];
    const length = /Paused (until [^.]+)\.$/.exec(detail);
    return [length ? `Paused: usage limit, ${length[1]}` : 'Paused: usage limit', 'need'];
  },
  PauseBudget: () => ['Paused: the usage limit was reached', 'idle'],
  Resume: () => ['Resumed', 'run'],
  ParkTasks: () => ['Tasks are waiting for you', 'need'],
  ParkedTasksResolved: () => ['Waiting tasks were resolved', 'ok'],
  WorkFinished: () => ['All tasks were worked; checking the final PR', 'run'],
  VerifyPassed: () => ['Final PR checks passed', 'ok'],
  VerifyFailed: () => ['Final PR checks failed', 'bad'],
  AttackPassed: () => ['Attack review found nothing', 'ok'],
  AttackFoundIssues: () => ['Attack review found issues', 'bad'],
  JudgePassed: () => ['The judge approved', 'ok'],
  JudgeFoundIssues: () => ['The judge found issues', 'bad'],
  FixDone: () => ['Fixes are done', 'ok'],
  ReVerifyPassed: () => ['Checks passed again', 'ok'],
  ReVerifyFailed: () => ['Checks failed again', 'bad'],
  NeedPerson: () => ['The run needs you', 'need'],
  PersonAnswered: () => ['You answered', 'ok'],
  PersonApproved: () => ['You approved the run', 'ok'],
  PersonRejected: () => ['You sent the run back', 'run'],
  Fail: () => ['The run failed', 'bad'],
  AgentFailed: t => [`${t}: the agent failed`, 'bad'],
  Cancel: () => ['The run was cancelled', 'idle'],
  Retry: () => ['The run was retried', 'run'],
  TaskMerged: t => [`${t} merged into the integration branch`, 'ok'],
  TaskParked: t => [`${t} needs you`, 'need'],
  RunFinished: () => ['The run finished', 'ok'],
  AppContainerWarning: () => ['Started inside an app container: builds may fail', 'bad'],
  FetchWarning: (_t, detail) => [detail ? `Warning: ${detail}` : 'Warning: the base branch could not be fetched', 'need'],
  DeltaAttempt: (t, detail) => [detail ? `${t}: ${detail}` : `${t} goes on with an attempt on top of its earlier work`, 'run'],
};

/** Text and dot tone of one timeline entry. `taskId` names the task when the event is about one. */
export function eventView(entry) {
  const task = entry?.taskId ? '#' + entry.taskId : 'A task';
  const [text, tone] = (EVENT_TEXT[entry?.event] ?? (() => [entry?.event ?? '', 'idle']))(task, entry?.detail);
  const detail = entry?.detail && entry.detail !== 'merged' ? entry.detail : '';
  return { text: detail && (entry.event === 'TaskParked' || entry.event === 'TaskMerged' || entry.event === 'SlotGranted' || entry.event === 'AgentFailed' || entry.event === 'Fail') ? `${text}: ${detail}` : text, tone };
}

/** The event list: newest first, capped unless `all`. Returns the rows and how many are left out. */
export function eventWindow(timeline, all, cap = EVENT_CAP) {
  const rows = [...(timeline ?? [])].reverse();
  return all || rows.length <= cap ? { rows, hidden: 0 } : { rows: rows.slice(0, cap), hidden: rows.length - cap };
}

/**
 * The settings a pool changed from the project default. The API sends `settings.defaults` only when the
 * project stores such defaults; without it nothing is marked.
 */
export function overrides(settings) {
  const defaults = settings?.defaults;
  if (!defaults) return {};
  const changed = {};
  for (const [key, value] of Object.entries(defaults)) {
    if (settings[key] !== undefined && settings[key] !== value) changed[key] = value;
  }
  return changed;
}

/** The red banner text when the agent could not run: "The agent could not start: <reason>. Fix it and Run pool again". Null when it could. */
export function agentFailureText(status) {
  const f = status?.agentFailure;
  if (!f) return null;
  const reason = String(f.reason || 'the agent ended with an error').trim().replace(/[.\s]+$/, '');
  return `The agent could not start: ${reason}. Fix it and Run pool again`;
}

const clock = iso => { const d = new Date(iso); return Number.isNaN(d.getTime()) ? '' : hhmm(d); };

/**
 * The state line next to the Pool chip (docs/design/button-design/page-pool.html): one sentence and the one step.
 * Pure. Returns { state, text, step, links, menu, pause }:
 * - step: { action, label, kind: 'p' | 'bt' } or null when there is nothing to press;
 * - links: quiet links before the step ({ action, label, href? });
 * - menu: the ⋯ items ({ action, label, hint, red });
 * - pause: true when the header shows the plain Pause button (a run works and nothing paused it).
 * ctx: { queued (tasks in the pool), now, signInFailure (the agent failed because Claude is signed out) }.
 */
export function poolStateLine(status, ctx = {}) {
  const now = ctx.now ?? new Date();
  const queued = ctx.queued ?? (status?.queue?.length ?? 0);
  const name = effectiveStatus(status);
  const pause = status?.pause ?? null;
  const working = runningTaskCount(status);
  const live = statePill(status, status?.busy).tone === 'run';
  const merged = doneCounts(status).total;
  const i = status?.integration;
  const prUrl = i?.enabled ? i.finalPrUrl ?? null : null;
  const canOpenPr = !!(i?.enabled && i.branch && !prUrl && (i.merges ?? []).length);
  const openPr = { action: 'open-final-pr', label: 'Open the final PR (draft)', hint: 'pushes the branch' };
  const pauseNow = { action: 'pause-now', label: 'Pause now', hint: 'stops the agents', red: true };
  const m = { state: '', text: '', step: null, links: [], menu: [], pause: false };
  const join = (...parts) => parts.filter(Boolean).join(' · ');
  const resume = { action: 'resume', label: 'Resume', kind: 'p' };
  const limit = pause?.isUsageLimit === true || (!!pause && /usage limit/i.test(pause.reason ?? '')) || (!pause && usageLimitPause(status));

  if (limit) {
    const until = pause?.retryAt ? new Date(pause.retryAt) : null;
    const left = until && until > now ? Math.ceil((until - now) / 60000) : 0;
    const scheduled = pause?.restartScheduled === true;
    m.state = 'usage-limit';
    m.text = left
      ? join(`Paused until ${hhmm(until)}`, 'usage limit', scheduled ? 'nothing to press' : null,
        scheduled ? `it resumes by itself in ${duration(left)}` : `no start is scheduled for ${hhmm(until)}`)
      : join('Paused', 'usage limit', 'the limit may have reset');
    m.step = { action: 'resume', label: 'Resume now', kind: left && scheduled ? 'bt' : 'p' };
    return m;
  }
  if (pause?.isPlanEnded) {
    // ADR 0349: no sign-in has a working plan. Signing in again does not help; a payment or another sign-in does.
    const until = pause.retryAt ? new Date(pause.retryAt) : null;
    const scheduled = pause.restartScheduled === true && until && until > now;
    m.state = 'plan-ended';
    m.text = join('Paused', 'the plan of the Claude sign-in ended or a payment is due', scheduled ? `tried again by itself at ${hhmm(until)}` : 'pay or renew it, then resume');
    m.links = [{ action: 'account-settings', label: 'Settings → account' }];
    m.step = { action: 'resume', label: 'Resume now', kind: scheduled ? 'bt' : 'p' };
    return m;
  }
  if ((pause && pause.accountProblem) || (!live && ctx.signInFailure)) {
    m.state = 'signed-out';
    m.text = join('Paused', 'Claude is signed out', 'sign in and the pool goes on');
    m.links = [{ action: 'account-settings', label: 'Settings → account' }];
    m.step = { action: 'sign-in', label: 'Sign in', kind: 'p' };
    return m;
  }
  if (isPersonPause(pause)) {
    const at = clock(pause.createdAt);
    if (working > 0) {
      m.state = 'pausing';
      m.text = join(`Pausing · ${plural(working, 'task')} ${working === 1 ? 'finishes' : 'finish'}, no new ones start`, at ? `paused by you at ${at}` : 'paused by you');
      if (!pause.stopsRunning) m.menu.push(pauseNow);
    } else {
      m.state = 'paused';
      m.text = join(at ? `Paused by you at ${at}` : 'Paused by you', queued ? `${plural(queued, 'task')} queued` : null, 'started work is saved');
    }
    m.step = resume;
    return m;
  }
  if (pause || status?.subStatus === 'PausedInfrastructure' || status?.subStatus === 'PausedBudget') {
    const why = String(pause?.reason ?? (status?.subStatus === 'PausedBudget' ? 'the usage limit was reached' : 'a tool or the network failed')).trim().replace(/[.\s]+$/, '');
    m.state = 'infrastructure';
    m.text = join('Paused', why.charAt(0).toLowerCase() + why.slice(1), 'check it, then resume');
    m.step = resume;
    return m;
  }
  if (name === 'ReadyForPerson' && !live) {
    m.state = 'ready';
    m.text = join('The run is done', merged ? `${merged} tasks merged` : null, prUrl ? 'read and merge the final PR on GitHub; nothing else to press here' : 'the final PR waits for you');
    if (prUrl) m.links = [{ action: 'final-pr', label: 'Final PR ↗', href: prUrl }];
    else if (canOpenPr) m.step = { action: 'open-final-pr', label: 'Open the final PR (draft)', kind: 'p' };
    return m;
  }
  if (name === 'NeedsPerson' && !live) {
    const n = waitingCount(status);
    m.state = 'needs';
    m.text = join(`The run waits: ${n === 1 ? '1 task needs' : `${n} tasks need`} you`, 'answer them in the Inbox; the run goes on by itself');
    m.step = { action: 'inbox', label: `Open the Inbox (${n})`, kind: 'p' };
    return m;
  }
  if (live) {
    m.state = 'running';
    m.text = '';
    m.pause = true;
    m.menu.push(pauseNow);
    if (canOpenPr) m.menu.push(openPr);
    return m;
  }
  if (name === 'Done') {
    const end = [...(status?.timeline ?? [])].reverse().find(e => e.event === 'RunFinished');
    m.state = 'done';
    m.text = join(end ? `Run finished at ${clock(end.time)}` : 'Run finished', merged ? `${merged} merged` : null, queued ? `${plural(queued, 'task')} queued` : null);
    if (prUrl) m.links = [{ action: 'final-pr', label: 'Final PR ↗', href: prUrl }];
    if (queued) m.step = { action: 'run', label: 'Run pool', kind: 'bt' };
    if (canOpenPr) m.menu.push(openPr);
    return m;
  }
  if (!queued) {
    m.state = 'empty';
    m.text = poolIsEmpty(status, []) ? join('Nothing has run in this project yet', 'add tasks on the Tasks page') : join('Nothing in the queue', 'add triaged tasks on the Tasks page');
    m.step = { action: 'pick-tasks', label: 'Pick tasks', kind: 'p' };
    if (canOpenPr) m.menu.push(openPr);
    return m;
  }
  const leftOver = status?.poolAlive === false ? status?.leftOver ?? 0 : 0;
  const slots = status?.settings?.concurrency ?? 1;
  m.state = 'idle';
  m.text = join('Not running', `${plural(queued, 'task')} queued`,
    leftOver ? `${plural(leftOver, 'task')} ${leftOver === 1 ? 'was' : 'were'} interrupted; Run pool puts them back first` : `runs them in ${plural(slots, 'slot')}`);
  m.step = { action: 'run', label: 'Run pool', kind: 'p' };
  if (canOpenPr) m.menu.push(openPr);
  return m;
}

/** The Settings page opened on its "Claude sign-in" section (settings.js reads the section from the address). */
export const signInSettingsHref = key => `#/p/${encodeURIComponent(key)}/settings/signin`;

const two = n => String(n).padStart(2, '0');
const clockOf = at => { const d = new Date(at); return `${two(d.getHours())}:${two(d.getMinutes())}`; };
// The words of signins.js lastUseText ("2 min ago", "just now", "never used"), measured against the given now.
export function lastUseOf(row, now) {
  if (!row.lastUse) return 'never used';
  return ageText(now - new Date(row.lastUse).getTime());
}
const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
const percentOf = n => `${Math.round(n)} %`;
const resetOf = (at, now) => {
  const d = new Date(at);
  const same = new Date(now).toDateString() === d.toDateString();
  return same ? clockOf(at) : `${MONTHS[d.getMonth()]} ${d.getDate()} ${clockOf(at)}`;
};

/**
 * The usage of a sign-in as one line: "5 h 19 % (resets 01:20) · week 7 % (resets Jan 4 21:00)". Null without a current
 * reading (the server sends none for an old one), so an old reading is never shown.
 */
export function usageText(row, now = Date.now()) {
  const u = row?.usage;
  if (!u) return null;
  const part = (label, percent, resets) => (percent == null ? null : `${label} ${percentOf(percent)}${resets ? ` (resets ${resetOf(resets, now)})` : ''}`);
  const parts = [part('5 h', u.sessionPercent, u.sessionResetsAt), part('week', u.weekPercent, u.weekResetsAt)].filter(Boolean);
  return parts.length ? parts.join(' · ') : null;
}

/** Why a sign-in gets no new runs while another has room, or null. */
export function usageWhy(row, now = Date.now()) {
  const u = row?.usage;
  if (!u?.blocked) return null;
  const week = u.blocked === 'week';
  const percent = week ? u.weekPercent : u.sessionPercent;
  const resets = week ? u.weekResetsAt : u.sessionResetsAt;
  return `no new runs: ${week ? 'week' : '5 h'} at ${percentOf(percent)} (limit ${u.limitPercent} %)${resets ? `, until ${resetOf(resets, now)}` : ''}`;
}

// The usage fields of a line; none at all without a current reading.
const extras = (row, now) => ({ ...(usageText(row, now) ? { usage: usageText(row, now) } : {}), ...(usageWhy(row, now) ? { why: usageWhy(row, now) } : {}) });
const planText = 'has a plan that ended or a payment that is due';
const outText = row => row.state === 'signed-out' ? 'is signed out'
  : row.state === 'plan-ended' ? planText
  : row.state === 'limit' ? (row.until ? `is at its usage limit until ${clockOf(row.until)}` : 'is at its usage limit') : 'is ready';

/**
 * The account line under the state bar. Pure: lineState is poolStateLine(...).state, account the answer of
 * GET /claude/account or null, signIns the rows of GET /claude/sign-ins in turn order (null before the first read).
 * Quiet while no sign-in needs anything; a warning when one is signed out, at its limit or has an ended plan, or the single default one failed
 * the account check. again: the signed-out names that get Sign in again; none while the state bar says signed-out, its Sign
 * in is then the page's one.
 */
export function poolAccountLine(lineState, account, signIns, now = Date.now()) {
  const rows = Array.isArray(signIns) ? signIns : [];
  const offer = names => (lineState === 'signed-out' ? [] : names);
  const signedOut = list => list.filter(r => r.state === 'signed-out').map(r => r.name);
  const warn = (who, out = [], ready = [], again = []) => ({ tone: 'warn', who, out, ready, again });
  const single = rows.length <= 1 && (rows.length === 0 || rows[0].isDefault);
  if (single) {
    const row = rows[0];
    if (lineState === 'signed-out') return warn('Claude Code: signed out');
    if (row && row.state !== 'ready') return warn('Sign-ins:', [{ name: row.name, text: outText(row) }], [], signedOut(rows));
    // The account check is a real call: it can fail while the pool still counts the sign-in as ready.
    if (account?.planEnded === true || (!row && lineState === 'plan-ended')) {
      return row ? warn('Sign-ins:', [{ name: row.name, text: planText }]) : warn('Claude Code: the plan ended or a payment is due');
    }
    if (account?.loggedIn === false) {
      return row ? warn('Sign-ins:', [{ name: row.name, text: 'is signed out' }], [], [row.name]) : warn('Claude Code: signed out');
    }
    if (!row && lineState === 'usage-limit') return warn('Claude Code: at its usage limit');
    const email = account?.loggedIn === true ? account.email : null;
    const base = email ? `Claude Code: ${email}` : 'Claude Code account';
    return { tone: 'quiet', who: row?.lastUse ? `${base} (${lastUseOf(row, now)})` : base, out: [], ready: [], again: [] };
  }
  const ready = rows.filter(r => r.state === 'ready').map(r => ({ name: r.name, lastUse: lastUseOf(r, now), ...extras(r, now) }));
  const bad = rows.filter(r => r.state !== 'ready');
  if (!bad.length) return { tone: 'quiet', who: 'Sign-ins:', out: [], ready, again: [] };
  return warn('Sign-ins:', bad.map(r => ({ name: r.name, text: outText(r) })), ready, offer(signedOut(bad)));
}

/**
 * The lines of the row "Claude sign-ins" in Settings in effect: [{ name, age }] for a sign-in that is fine
 * (age null when none is known) and [{ warn }] for one that is signed out or at its limit. One default sign-in is the
 * account of this computer: its e-mail (or "Claude Code account") with its age. Same facts as poolAccountLine.
 */
export function signInLines(lineState, account, signIns, now = Date.now()) {
  const rows = Array.isArray(signIns) ? signIns : [];
  const single = rows.length <= 1 && (rows.length === 0 || rows[0].isDefault);
  if (!single) return rows.map(r => (r.state === 'ready' ? { name: r.name, age: lastUseOf(r, now), ...extras(r, now) } : { warn: `${r.name} ${outText(r)}` }));
  const a = poolAccountLine(lineState, account, signIns, now);
  if (a.tone === 'warn') return a.out.length ? a.out.map(x => ({ warn: `${x.name} ${x.text}` })) : [{ warn: a.who.replace(': ', ' is ') }];
  const row = rows[0];
  return [{ name: account?.loggedIn === true && account.email ? account.email : 'Claude Code account', age: row?.lastUse ? lastUseOf(row, now) : null }];
}

/**
 * True when nothing has ever run in this project's pool: no queue, no events, nothing merged or running, no
 * agent runs. The page then says so in one sentence instead of showing a row of zeros.
 */
export function poolIsEmpty(status, items = []) {
  if (!status) return false;
  const merged = (status.integration?.merges ?? []).length;
  return (status.queue ?? items ?? []).length === 0 && (status.timeline ?? []).length === 0 && !status.busy
    && runningTaskCount(status) === 0 && doneCounts(status).total === 0 && (status.agentRunsToday ?? 0) === 0 && merged === 0;
}
