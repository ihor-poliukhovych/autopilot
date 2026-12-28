// The next-step bar of the task panel (D-087). One bar under the title, the same on the Task, Pipeline and System
// diff tabs: a dot, a bold sentence (where the task is), a muted line (why, or what happens next), then at its right end the
// links, at most one outlined button, at most one blue button, and ⋯ with every other action that is valid now.
// The contract is docs/design/button-design/task-pipeline.html: one row per state, 21 of them.
//
// `decide` is pure: it names the state from the same facts as the steps (the card's status and dots from StatusOf and
// ActionDue on the server, the pool state, the jobs, the triage). `barModel` turns a state into the sentence and the
// buttons. `nextBar` draws it and runs the actions.
import * as api from './api.js';
import { h, toast, undoToast, busy, ask } from './dom.js';

/** The toast after a pause is lifted (also by Undo of a pause). */
export const RESUMED = 'Pause lifted. If no pool run is working, start it with Run pool.';

// The Undo toast lives in dom.js; the group panel of tasks.js imports it from here.
export { undoToast };

// A namespace import: the tests' small api.js fakes do not all have every call.
const get = (...a) => api.get(...a);
const post = (...a) => api.post(...a);
const del = (...a) => api.del(...a);

const base = key => `/projects/${encodeURIComponent(key)}`;
const taskUrl = (key, id, path = '') => `${base(key)}/tasks/${encodeURIComponent(id)}${path}`;

/** Every state of the bar, in the order of the mockup's table. */
export const STATES = ['not-triaged', 'triaging', 'triage-failed', 'question', 'answered', 'stale', 'ready', 'queued', 'queued-paused',
  'running', 'paused', 'failed', 'parked', 'draft', 'comments', 'pool-wait', 'pool-merged', 'rejected', 'verify-dev', 'verify-prod', 'done', 'closed'];

/** The ⋯ order (the mockup's "The ⋯ menu" section): qualify, queue, implement, merge, corrections, then Close task. */
const MENU_ORDER = ['triage-again', 'add-to-pool', 'remove-from-pool', 'implement', 'retry', 'implement-again', 'send-back', 'decide-merged', 'decide-rejected', 'change-answer', 'close-task'];

// The card statuses that name a last run that did not publish (PipelineSteps.StatusOf on the server).
const FAILED_STATUS = /^(Failed|Rejected by the (gate|harness))/;

const lower = v => String(v || '').toLowerCase();
// A dot is found by its step id (the Core registry's), never by its display name.
const dotOf = (dots, id) => ((dots || []).find(d => d.id === id) || {}).state || null;
const firstLine = t => String(t || '').split('\n').map(s => s.trim()).find(Boolean) || '';
const clip = (t, n = 90) => (t.length > n ? `${t.slice(0, n - 1).trimEnd()}…` : t);
const timeOf = t => {
  const d = t ? new Date(t) : null;
  return d && !Number.isNaN(d.getTime()) ? `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}` : '';
};
const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
const dayOf = t => {
  const d = t ? new Date(t) : null;
  return d && !Number.isNaN(d.getTime()) ? `${d.getDate()} ${MONTHS[d.getMonth()]}` : '';
};
/** 1st, 2nd, 3rd, 4th … 11th, 12th, 13th, 21st. */
export const ordinal = n => {
  const t = n % 100;
  const s = t >= 11 && t <= 13 ? 'th' : ({ 1: 'st', 2: 'nd', 3: 'rd' })[n % 10] || 'th';
  return `${n}${s}`;
};

/** The place of a task in the pool queue: "12th of 37" from the list's pool positions; null when it is not queued. */
export function queuePlace(items, id) {
  const queued = (items || []).filter(i => i && i.inPool).sort((a, b) => (a.poolPosition ?? 0) - (b.poolPosition ?? 0) || Number(a.id) - Number(b.id));
  const at = queued.findIndex(i => String(i.id) === String(id));
  return at < 0 ? { place: null, size: queued.length } : { place: at + 1, size: queued.length };
}

/**
 * True when a running triage job has already decided. The job saves its verdict, then writes it to the tracker and
 * removes its worktree before it ends, which can take many seconds; in that time the task already shows the verdict
 * (Needs you, the Triage dot). The page counts the job as ended once a verdict newer than the job's start is stored, so
 * the bar, the row and the Running counter agree with the verdict on the same poll. A question triage sends on to an
 * investigation (kind "investigate") still runs: the investigation is part of the same job.
 */
export function triageSettled(item, job) {
  const tr = item && item.triage;
  if (!tr || !job || lower(job.kind) !== 'triage' || lower(tr.kind) === 'investigate') return false;
  const decided = new Date(tr.triagedAt || 0).getTime();
  const began = new Date(job.startedAt || job.createdAt || 0).getTime();
  return Number.isFinite(decided) && Number.isFinite(began) && began > 0 && decided >= began;
}

/** The newest job of a kind on the task, from the /runs list. */
function newestJob(jobs, id, pick) {
  return (jobs || []).map(e => e && e.job).filter(j => j && String(j.workItemId) === String(id) && pick(j))
    .sort((a, b) => new Date(b.createdAt || 0) - new Date(a.createdAt || 0))[0] || null;
}

/**
 * The facts the bar is decided from, gathered once per paint. ctx: { pool ('running'|'paused'|'stopped'|null), running (the
 * pool slot or job from runningOf), failure (implementFailure of the steps), questions (the stored questions), pending (line
 * comments not sent), place ({ place, size } in the pool queue), tab }.
 */
export function barFacts(item, card, jobs, ctx = {}) {
  const c = card || {};
  const id = item && item.id;
  const job = newestJob(jobs, id, j => j.isActive && lower(j.kind) !== 'triage');
  const newest = newestJob(jobs, id, j => lower(j.kind) === 'triage');
  const triageJob = newest && newest.isActive && triageSettled(item, newest) ? { ...newest, isActive: false } : newest;
  const slot = ctx.running && ctx.running.pool ? ctx.running : null;
  return {
    id, item: item || {}, card: c, job, triageJob, slot, failure: ctx.failure || null, questions: ctx.questions || [],
    pool: ctx.pool || null, pending: ctx.pending || 0, place: ctx.place || null, tab: ctx.tab || null, current: ctx.current || null,
    status: (c.status && c.status.text) || '', labels: (item && item.labels) || c.labels || [],
  };
}

const isClosed = item => !!(item && (item.closed || lower(item.state) === 'closed' || lower(item.state) === 'done'));

/** The state the task is in: one of STATES. Pure, from barFacts. */
export function decide(f) {
  const item = f.item || {};
  const tr = item.triage || null;
  const run = item.lastRun || null;
  const dots = f.card.dots || [];
  const labels = f.labels || [];
  const merged = dotOf(dots, 'merge') === 'done' || (run && run.humanDecision === 'merged') || /^merged/i.test(f.status);
  if (labels.includes('verified:prod')) return 'done';
  if (isClosed(item)) return merged ? 'done' : 'closed';
  const slotPaused = f.slot && /paus|limit/i.test(f.slot.stage || '');
  if (f.job || f.slot) return slotPaused ? 'paused' : 'running';
  if (f.triageJob && f.triageJob.isActive) return 'triaging';
  if (f.pending > 0) return 'comments';
  // A running Verify asks for dev until verified:dev is on the labels, then for prod (the card's action label says the same).
  if (f.card.actionLabel === 'Verify on dev') return 'verify-dev';
  if (f.card.actionLabel === 'Verify in prod') return 'verify-prod';
  if (dotOf(dots, 'verify') === 'current') return labels.includes('verified:dev') ? 'verify-prod' : 'verify-dev';
  if (merged) return f.card.byPool ? 'pool-merged' : 'done';
  if ((run && run.humanDecision === 'rejected') || dotOf(dots, 'merge') === 'problem') return 'rejected';
  if (/^Parked/.test(f.status)) return 'parked';
  if (/^Paused: usage limit/.test(f.status) || dotOf(dots, 'build') === 'paused') return 'paused';
  const willRetry = /Will retry\.?$/.test(f.status);
  if ((FAILED_STATUS.test(f.status) && !willRetry) || f.failure) return 'failed';
  if (run && !run.humanDecision && lower(run.gateVerdict) === 'passed') return f.card.byPool || item.inPool ? 'pool-wait' : 'draft';
  if (dotOf(dots, 'merge') === 'current') return f.card.byPool ? 'pool-wait' : 'draft';
  const tj = f.triageJob;
  if (tj && /fail/i.test(String(tj.status)) && (!tr || new Date(tj.createdAt) > new Date(tr.triagedAt))) return 'triage-failed';
  if (!tr) return item.inPool ? (f.pool === 'paused' || f.pool === 'stopped' ? 'queued-paused' : 'queued') : 'not-triaged';
  if (tr.label !== 'agent-ready') return answered(f) ? 'answered' : 'question';
  if (tr.stale) return 'stale';
  if (item.inPool) return f.pool === 'paused' || f.pool === 'stopped' ? 'queued-paused' : 'queued';
  return 'ready';
}

/** A needs-human task whose question has an answer that triage has not read yet. */
function answered(f) {
  const qs = f.questions || [];
  const last = qs.length ? qs[qs.length - 1] : null;
  if (last) return !!last.answer;
  return !!(f.item.triage && f.item.triage.stale);
}

const lastAnswer = f => { const a = (f.questions || []).filter(q => q.answer); return a.length ? a[a.length - 1].answer : ''; };

/** The first URL of a pull request in the panel's log lines, newest last; null when none is known. */
export function prUrlOf(log) {
  let url = null;
  for (const g of log || []) for (const l of g.lines || []) if (l.href && /pull|pullrequest|merge_requests/i.test(l.href)) url = l.href;
  return url;
}
/** The tracker a pull request link belongs to, by its address; null when the address does not say. */
export function trackerOf(url) {
  const u = String(url || '');
  if (/\/\/dev\.azure\.com\/|\.visualstudio\.com\/|\/_git\/[^?#]*pullrequest\//i.test(u)) return 'Azure DevOps';
  return /\/\/github\.com\/|\/pull\/\d+/i.test(u) ? 'GitHub' : null;
}
const mergeWhere = tracker => (tracker === 'GitHub' ? 'Merge the PR on GitHub' : tracker ? `Merge the PR in ${tracker}` : 'Merge the draft');

/**
 * The step a running task is on, and when that step began (never when the run began): the running chip of the steps, else the pool
 * slot's stage, else the job's progress word (a progress sentence is not a step name), else the step the chips are in.
 */
function runningStep(f) {
  const now = f.current || null;
  const slotStage = f.slot && f.slot.stage !== 'running' ? f.slot.stage : null;
  const said = f.job && f.job.step;
  const jobStep = said && !said.includes(':') && said.length <= 40 ? said : null;
  const name = String((now && now.chip && now.name) || slotStage || jobStep || (now && now.name) || 'starting');
  const since = (now && now.since) || (f.job && f.job.stepStartedAt) || (f.slot && (f.slot.stepSince || f.slot.since)) || null;
  return { name: name.charAt(0).toLowerCase() + name.slice(1), since };
}
const prNumber = url => { const m = /(\d+)\/?$/.exec(url || ''); return m ? m[1] : null; };

const item = (action, label, hint = null) => ({ action, label, hint });
const sortMenu = list => list.filter(Boolean).sort((a, b) => MENU_ORDER.indexOf(a.action) - MENU_ORDER.indexOf(b.action));

// Actions whose server route is built separately: a 404 hides the button for the rest of the session.
const missing = new Set();
/** For the tests: forget which routes answered 404. */
export const resetMissing = () => missing.clear();

/**
 * The bar of one state: { state, dot, say, line, links, second, primary, stop, menu, form }. links: [{ action, label, href? }];
 * second and primary: { action, label } or null; stop: 'job' | 'slot' | null; menu: [{ action, label, hint }] in the ⋯ order,
 * Close task last; form: 'question' when the answer card sits under the bar (then there is no blue button on the bar).
 */
export function barModel(f, state = decide(f)) {
  const it = f.item || {};
  const tr = it.triage || {};
  const run = it.lastRun || null;
  const close = item('close-task', 'Close task');
  const inPool = !!it.inPool;
  const m = { state, dot: 'grey', say: '', line: '', links: [], second: null, primary: null, stop: null, menu: [], form: null };
  const pr = f.prUrl || null;
  switch (state) {
    case 'not-triaged':
      Object.assign(m, { dot: 'grey', say: 'Not triaged yet', line: 'Triage reads the task and decides whether an agent can do it alone. About 2 minutes.',
        primary: item('triage', 'Triage'),
        menu: [item('add-to-pool', 'Add to the pool', 'triage runs there first'), item('implement', 'Implement now', 'without triage'), close] });
      break;
    case 'triaging': {
      const since = timeOf(f.triageJob && (f.triageJob.startedAt || f.triageJob.createdAt));
      Object.assign(m, { dot: 'blue', say: `Triaging${since ? ` · since ${since}` : ''} · nothing to press`, line: 'The bar changes when triage has decided.' });
      break;
    }
    case 'triage-failed': {
      const why = clip(firstLine(f.triageJob && f.triageJob.message));
      Object.assign(m, { dot: 'amber', say: `Triage failed${why ? `: ${why}` : ''}`, line: 'Nothing in the task changed. Try again; if it fails twice, read the log.',
        links: f.triageJob ? [{ action: 'open-log', label: 'Open log' }] : [], primary: item('triage-again', 'Triage again'),
        menu: [item('implement', 'Implement now', 'without triage'), close] });
      break;
    }
    case 'question':
      Object.assign(m, { dot: 'amber', say: 'The agent asks you one thing before it can go on',
        line: 'Pick an answer. With "Save and continue" the task goes back to triage and on by itself.', form: 'question',
        menu: [item('triage-again', 'Triage again'), close] });
      break;
    case 'answered': {
      const answer = clip(firstLine(lastAnswer(f)), 60);
      Object.assign(m, { dot: 'amber', say: 'You answered · triage again to go on',
        line: `${answer ? `Your answer: "${answer}". ` : ''}Triage reads it and decides the next step.`,
        second: item('change-answer', 'Change the answer'), primary: item('triage-again', 'Triage again'), menu: [close] });
      break;
    }
    case 'stale':
      Object.assign(m, { dot: 'amber', say: tr.rulesChanged ? 'The triage rules changed after triage' : 'The task text changed after triage',
        line: `Triage again before an agent takes it. By the old triage it is ${tr.label || 'agent-ready'}.`, primary: item('triage-again', 'Triage again'),
        menu: [inPool ? item('remove-from-pool', 'Remove from the pool') : item('add-to-pool', 'Add to the pool anyway', 'queue'), item('implement', 'Implement now anyway', 'run alone'), close] });
      break;
    case 'ready': {
      const size = f.place && f.place.size;
      Object.assign(m, { dot: 'amber', say: 'Ready for an agent · not in the pool',
        line: `The pool runs it with the others${size ? `: ${size} queued` : ''}. "Implement now" runs it alone, right now.`,
        second: item('implement', 'Implement now'), primary: item('add-to-pool', 'Add to the pool'), menu: [item('triage-again', 'Triage again'), close] });
      break;
    }
    case 'queued': {
      const at = f.place && f.place.place ? ` · ${ordinal(f.place.place)} of ${f.place.size}` : '';
      Object.assign(m, { dot: 'violet', say: `In the pool queue${at} · nothing to press`,
        line: 'An agent takes it when a slot is free. You get a notice in the Inbox if it needs you.',
        menu: [item('remove-from-pool', 'Remove from the pool'), item('implement', 'Implement now', 'skips the queue'), it.triage ? item('triage-again', 'Triage again') : item('triage-again', 'Triage'), close] });
      break;
    }
    case 'queued-paused':
      Object.assign(m, { dot: 'violet', say: `In the pool, but the pool is ${f.pool === 'stopped' ? 'stopped' : 'paused'}`,
        line: 'Nothing runs until the pool runs again.', primary: item('run-pool', 'Run pool'),
        menu: [item('remove-from-pool', 'Remove from the pool'), item('implement', 'Implement now', 'skips the queue'), close] });
      break;
    case 'running': {
      const step = runningStep(f);
      const attempt = f.slot && f.slot.attempt > 1 ? `, attempt ${f.slot.attempt}` : '';
      const since = timeOf(step.since);
      const stoppable = f.job ? 'job' : missing.has('slot-stop') ? null : 'slot';
      Object.assign(m, { dot: 'blue', say: `Running: ${step.name}${attempt}${since ? ` · since ${since}` : ''} · nothing to press`,
        line: 'You get a notice in the Inbox if it needs you.', links: [{ action: 'live-log', label: 'Live log' }], stop: stoppable });
      break;
    }
    case 'paused': {
      const stoppable = f.job ? 'job' : f.slot && !missing.has('slot-stop') ? 'slot' : null;
      Object.assign(m, { dot: 'violet', say: 'Paused · usage limit · nothing to press', line: 'It goes on by itself where it stopped.', stop: stoppable });
      break;
    }
    case 'failed': {
      const gate = run && lower(run.gateVerdict) === 'rejected';
      const status = firstLine(f.status).replace(/\.$/, '');
      const plain = /^Failed/.test(status) ? status.split(':')[0] : '';
      const detail = plain ? status.slice(plain.length).replace(/^:\s*/, '') : status.replace(/^Rejected by the (gate|harness)(:\s*)?/, '');
      const say = f.failure ? `Failed at ${lower(f.failure.at)}${f.failure.attempts > 1 ? ` after ${f.failure.attempts} attempts` : ''}`
        : gate || /^Rejected by the gate/.test(status) ? 'Failed: the gate rejected the run'
          : /^Rejected by the harness/.test(status) ? 'Failed: the harness rejected the run' : plain || 'Failed';
      Object.assign(m, { dot: 'amber', say,
        line: `${detail ? `${clip(detail, 110).replace(/[\s:;,.]+$/, '')}. ` : ''}${gate ? 'Read the gate report' : 'Read the log'}, then retry, or send it back with line comments on the System diff.`,
        links: gate ? [{ action: 'gate-report', label: 'Gate report ↓' }] : [{ action: 'live-log', label: 'Open log' }],
        primary: item('retry', 'Retry'),
        menu: [it.triage ? item('triage-again', 'Triage again') : null, inPool ? item('remove-from-pool', 'Remove from the pool') : null,
          run ? item('send-back', 'Send back with comments', 'opens System diff') : null, close] });
      break;
    }
    case 'parked':
      Object.assign(m, { dot: 'amber', say: clip(firstLine(f.status).replace(/\.$/, ''), 110) || 'Parked by the pool',
        line: 'Retry puts it back in the queue; the agent starts from where it stopped.', links: [{ action: 'why', label: 'Why ↓' }],
        primary: item('unpark', 'Retry'),
        menu: [it.triage ? item('triage-again', 'Triage again') : null, inPool ? item('remove-from-pool', 'Remove from the pool') : null, close] });
      break;
    case 'draft': {
      const n = prNumber(pr);
      const word = f.draftPr === false ? 'PR' : 'Draft PR';
      Object.assign(m, { dot: 'amber', say: `${word}${n ? ` !${n}` : ''} waits for your review`,
        line: `Read the change on System diff. ${mergeWhere(trackerOf(pr || (run && run.pullRequest)))}, then say so here. A comment on a line sends it back instead.`,
        links: pr ? [{ action: 'open-pr', label: `${word} ↗`, href: pr }] : [],
        second: f.tab === 'diff' ? null : item('review', 'Review the change'), primary: item('decide-merged', 'I merged it'),
        menu: [item('decide-rejected', 'I rejected it'), close] });
      break;
    }
    case 'comments':
      Object.assign(m, { dot: 'amber', say: `${f.pending} line comment${f.pending === 1 ? '' : 's'} not sent`,
        line: 'They go to the agent as one rework round. The PR waits until it is done.',
        second: item('discard-comments', 'Discard'), primary: item('start-rework', 'Start rework') });
      break;
    case 'pool-wait':
      Object.assign(m, { dot: 'violet', say: 'Waiting to merge into the pool branch · nothing to press', line: 'Gate passed. The pool merges it.',
        menu: [inPool ? item('remove-from-pool', 'Remove from the pool') : null, item('implement-again', 'Implement again')] });
      break;
    case 'pool-merged':
      Object.assign(m, { dot: 'violet', say: 'In the integration branch · nothing to press', line: 'A person merges the final PR; then the task goes to Verify.',
        links: pr ? [{ action: 'open-pr', label: 'Final PR ↗', href: pr }] : [] });
      break;
    case 'rejected': {
      const on = dayOf(run && run.humanDecidedAt);
      Object.assign(m, { dot: 'amber', say: `You rejected the draft${on ? ` on ${on}` : ''}`,
        line: 'Close the task, or implement it again; write in the task what to change first.',
        second: item('implement-again', 'Implement again'), primary: close,
        menu: [it.triage ? item('triage-again', 'Triage again') : null, run ? item('decide-merged', 'I merged it after all') : null] });
      break;
    }
    case 'verify-dev':
    case 'verify-prod': {
      const stage = state === 'verify-dev' ? 'dev' : 'prod';
      Object.assign(m, { dot: 'amber', say: stage === 'dev' ? 'Merged · check it on dev' : 'Works on dev · check it on prod',
        line: `Try the acceptance tests on ${stage}. "Found a problem" makes a follow-up task linked to this one.`,
        links: [{ action: 'acceptance', label: 'Acceptance tests ↓' }], second: item('follow-up', 'Found a problem'),
        primary: missing.has('verify') ? null : item(`verify-${stage}`, `Works on ${stage}`) });
      // The project's check failed (verify-failed:<env>): Check again runs it again; marking it verified by hand stays possible.
      if ((f.labels || []).includes(`verify-failed:${stage}`) && !missing.has('verify')) {
        Object.assign(m, { dot: 'red', say: `The ${stage} check failed`, line: 'Fix it, then run the check again.',
          primary: item(`check-again-${stage}`, 'Check again'), menu: [item(`verify-${stage}`, `Works on ${stage}`)] });
      }
      break;
    }
    case 'done': {
      const verified = (f.labels || []).includes('verified:prod');
      const n = prNumber(pr);
      Object.assign(m, { dot: 'green', say: `Done${verified ? ' · verified on prod' : ''}`, line: `Merged${n ? ` in PR !${n}` : ''}.`,
        links: pr ? [{ action: 'open-pr', label: 'PR ↗', href: pr }] : [] });
      if (isClosed(it)) m.second = item('reopen', 'Reopen'); else m.primary = close;
      break;
    }
    case 'closed':
      Object.assign(m, { dot: 'grey', say: 'Closed', line: 'Nothing runs on a closed task.', second: item('reopen', 'Reopen') });
      break;
    default:
      break;
  }
  // An item never repeats a visible button, and the ⋯ order is the same everywhere.
  const shown = new Set([m.primary, m.second].filter(Boolean).map(x => x.action));
  m.menu = sortMenu(m.menu).filter(x => !shown.has(x.action));
  return m;
}

/** The short reason under the first step of the stepper, for the states that have one (the old banner's `reason`). */
export function stepReason(model) {
  switch (model.state) {
    case 'not-triaged': return 'Waiting for triage';
    case 'ready': return 'Not in the pool';
    case 'queued-paused': return model.say.includes('stopped') ? 'The pool is stopped' : 'The pool is paused';
    case 'failed': return model.say;
    default: return null;
  }
}

// ---- drawing ----

/** A POST that answers 404 marks its route missing (the server may not build it yet): the button is hidden from then on. */
async function optionalPost(name, url, body) {
  try { return await post(url, body); } catch (e) {
    if (e && e.status === 404) { missing.add(name); return null; }
    throw e;
  }
}

/** The follow-up form of "Found a problem": a new task titled "Follow-up of #id", with this task as its parent. */
async function followUp(ctx) {
  const id = ctx.item.id;
  const title = h('input', { type: 'text', maxlength: 300, 'aria-label': 'Title', value: `Follow-up of #${id}: ` });
  const body = h('textarea', { rows: 5, 'aria-label': 'What is wrong', placeholder: 'What did you try, and what went wrong?' });
  const ok = await ask({ title: `New task: follow-up of #${id}`, confirm: 'Add task',
    body: [h('label', { class: 'stack' }, h('span', {}, 'Title'), title), h('label', { class: 'stack' }, h('span', {}, 'Description'), body),
      h('p', { class: 'muted small' }, `Parent: #${id} ${ctx.item.title || ''}`)] });
  if (!ok) return;
  const created = await post(`${base(ctx.key)}/tasks`, { title: title.value.trim() || `Follow-up of #${id}`, body: body.value, labels: [] });
  const number = created && (created.number ?? created.id);
  // Setting the parent is best effort: the task itself was created, and the parent can be set again from its panel.
  if (number !== undefined && number !== null) await post(taskUrl(ctx.key, number, '/parent'), { parentId: Number(id) }).catch(() => {});
  toast(`Task ${number !== undefined && number !== null ? `#${number} ` : ''}added, linked to #${id}.`);
}

/** The pending line comments of the task's last run, for the comments bar (rework-state on the server). */
export async function readPending(key, item) {
  if (!item || !item.lastRun) return [];
  const state = await get(`${taskUrl(key, item.id, '/rework-state')}?runId=${encodeURIComponent(item.lastRun.id)}`);
  return ((state && state.comments) || []).filter(c => !c.reworkJobId);
}

/** Runs one bar action. ctx: { key, item, reload, choose(tab), edit(), job, slot, triageJob, pending, onChangeAnswer() }. */
export async function runAction(action, button, ctx) {
  const { key, item } = ctx;
  const id = item.id;
  const done = async message => { if (message) toast(message); if (ctx.reload) await ctx.reload(); };
  const call = async work => {
    try { await (button ? busy(button, work) : work()); } catch (e) { toast(e.message, true); }
  };
  switch (action) {
    case 'triage': case 'triage-again':
      // The bar shows "Triaging" at once, then the result when the job ends (the job is followed here, as the task list does).
      return call(async () => {
        let job = await post(taskUrl(key, id, '/triage'));
        await done('Triage is running. This takes a minute or two.');
        for (let n = 0; job && job.isActive && job.id && n < 450; n++) {
          await new Promise(r => setTimeout(r, 2000));
          job = (await get(`${base(key)}/jobs/${encodeURIComponent(job.id)}`)).job;
        }
        if (job && job.id) await done(job.status === 'succeeded' ? 'Triage done.' : null);
        if (job && job.id && job.status !== 'succeeded') toast(`Triage failed: ${job.message || 'see the job log'}`, true);
      });
    case 'implement': case 'retry': case 'implement-again':
      return call(async () => { await post(taskUrl(key, id, '/start')); await done('Started. The bar follows it.'); });
    case 'add-to-pool':
      return call(async () => { await post(`${base(key)}/pool`, { id: String(id) }); await done(`Task ${id} is in the pool.`); });
    case 'remove-from-pool':
      return call(async () => { await del(`${base(key)}/pool/${encodeURIComponent(id)}`); await done(`Task ${id} is out of the pool.`); });
    case 'unpark':
      return call(async () => { await post(`${base(key)}/pool/parked/${encodeURIComponent(id)}/unpark`); await done('Back in the pool queue.'); });
    case 'run-pool':
      // The Pool page's confirm dialog runs it, as before (pool.js reads the /run address).
      if (globalThis.location) globalThis.location.hash = `#/p/${encodeURIComponent(key)}/pool/run`;
      return undefined;
    case 'decide-merged': case 'decide-rejected': {
      const decision = action === 'decide-merged' ? 'merged' : 'rejected';
      return call(async () => { await post(`${base(key)}/runs/${item.lastRun.id}/decision`, { decision }); await done('Recorded.'); });
    }
    case 'close-task':
      return call(async () => {
        await post(taskUrl(key, id, '/close'));
        if (ctx.reload) await ctx.reload();
        undoToast(`Task #${id} closed.`, () => post(taskUrl(key, id, '/reopen')), { done: 'Task reopened.', after: ctx.reload });
      });
    case 'reopen':
      return call(async () => { await post(taskUrl(key, id, '/reopen')); await done('Task reopened.'); });
    case 'stop-job': case 'stop': {
      const slot = !ctx.job;
      const ok = await ask({ title: `Stop task #${id}?`, danger: true, confirm: 'Stop',
        body: [h('p', {}, slot ? `This stops the pool slot working on task #${id}. The other slots and the pool go on.` : `This stops only the run of task #${id}. Other jobs and the pool are not touched.`)] });
      if (!ok) return undefined;
      return call(async () => {
        if (!slot) { await post(`${base(key)}/jobs/${encodeURIComponent(ctx.job.id)}/stop`); await done('Stopped.'); return; }
        const r = await optionalPost('slot-stop', `${base(key)}/pool/slots/${encodeURIComponent(id)}/stop`);
        if (r === null) { toast('Stopping a pool slot is not available in this version.', true); if (ctx.repaint) ctx.repaint(); return; }
        await done(r.stopped === false ? 'The slot had already ended.' : 'Stopped.');
      });
    }
    case 'verify-dev': case 'verify-prod': {
      const stage = action === 'verify-dev' ? 'dev' : 'prod';
      return call(async () => {
        const r = await optionalPost('verify', taskUrl(key, id, '/verify'), { stage });
        if (r === null) { toast('Marking a task verified is not available in this version.', true); if (ctx.repaint) ctx.repaint(); return; }
        await done(`Marked verified:${stage}.`);
      });
    }
    case 'check-again-dev': case 'check-again-prod': {
      const stage = action === 'check-again-dev' ? 'dev' : 'prod';
      return call(async () => {
        const r = await post(taskUrl(key, id, '/check-again'), { stage });
        await done(r && r.passed ? `The ${stage} check passed.` : `The ${stage} check failed.`);
      });
    }
    case 'follow-up':
      return call(() => followUp(ctx));
    case 'start-rework': {
      const list = ctx.pendingList || [];
      if (!list.length) return undefined;
      const { reworkDialog } = await import('./linecomments.js');
      const job = await reworkDialog({ key, taskId: id, list, trigger: button });
      if (!job) return undefined;
      notifyPending(id, []);
      return done(`Rework run ${job.id ? job.id + ' ' : ''}started.`);
    }
    case 'discard-comments': {
      const list = ctx.pendingList || [];
      const ok = await ask({ title: `Discard ${list.length} line comment${list.length === 1 ? '' : 's'}?`, danger: true, confirm: 'Discard',
        body: [h('p', {}, 'The comments are deleted and not sent to the agent.')] });
      if (!ok) return undefined;
      return call(async () => {
        for (const c of list) await del(`${base(key)}/line-comments/${encodeURIComponent(c.id)}`);
        notifyPending(id, 0);
        await done('Comments discarded.');
      });
    }
    case 'review': case 'send-back':
      return ctx.choose && ctx.choose('diff');
    case 'change-answer':
      return ctx.onChangeAnswer && ctx.onChangeAnswer();
    case 'gate-report': case 'why': case 'live-log': case 'acceptance':
      return ctx.reveal && ctx.reveal(action);
    case 'open-log':
      return ctx.openLog && ctx.openLog();
    default:
      return undefined;
  }
}

// ---- Edit from the bar: the Task tab opens its form when it draws ----

const editRequests = new Set();
/** Asks the Task tab of a task to open its edit form (it may not be drawn yet). */
export const requestEdit = id => { editRequests.add(String(id)); };
/** True once when an edit was asked for the task; the Task tab calls it when it draws. */
export const takeEditRequest = id => editRequests.delete(String(id));

// ---- pending line comments: the count every bar of the task shows ----

const pendingByTask = new Map();
const listeners = new Set();
/** The pending comments known for a task (from the last read or the Changed lines section). */
export const knownPending = id => pendingByTask.get(String(id)) || [];
/** Tells every bar of the task that its pending comments changed (linecomments.js calls it after each change). */
export function notifyPending(id, list) {
  const value = Array.isArray(list) ? list : [];
  const before = pendingByTask.get(String(id)) || [];
  pendingByTask.set(String(id), value);
  if (before.length !== value.length) for (const f of [...listeners]) f(String(id));
}

const menuOpen = (button, menu, open) => {
  button.setAttribute('aria-expanded', String(open));
  if (open) menu.removeAttribute('hidden'); else menu.setAttribute('hidden', '');
};

/**
 * The ⋯ button and its menu (D-087), shared by the next-step bar, the group panel and the Select bar. list: [{ action,
 * label, hint, danger }] in the order to show; a danger item is red, after a separator. act(action, button) runs an item.
 */
export function moreMenu(list, act, { part = 'next-menu', title = 'More actions' } = {}) {
  const menu = h('div', { class: 'nb-menu', role: 'menu', 'data-part': part, hidden: true },
    list.map((x, i) => [
      x.danger && i > 0 ? h('div', { class: 'nb-sep', role: 'separator' }) : null,
      h('button', { type: 'button', role: 'menuitem', class: `bt g nb-mi${x.danger ? ' nb-red' : ''}`, 'data-action': x.action,
        onclick: ev => { menuOpen(toggle, menu, false); return act(x.action, ev && ev.currentTarget); } },
        h('span', { class: 'nb-mi-label' }, x.label), x.hint ? h('span', { class: 'nb-hint muted' }, x.hint) : null)]));
  const toggle = h('button', { type: 'button', class: 'bt i nb-more', 'data-action': 'more', title, 'aria-label': title, 'aria-haspopup': 'menu', 'aria-expanded': 'false',
    onclick: () => menuOpen(toggle, menu, toggle.getAttribute('aria-expanded') !== 'true') }, '⋯');
  menu.addEventListener('keydown', ev => { if (ev.key === 'Escape') { menuOpen(toggle, menu, false); toggle.focus(); } });
  return h('span', { class: 'nb-more-wrap' }, toggle, menu);
}

/** The bar element of a model. act(action, button) runs an action. */
export function barElement(model, act) {
  const b = (x, cls) => h('button', { type: 'button', class: cls, 'data-action': x.action, onclick: ev => act(x.action, ev && ev.currentTarget) }, x.label);
  const links = model.links.map(l => l.href
    ? h('a', { class: 'bt g nb-link', href: l.href, target: '_blank', rel: 'noopener', 'data-action': l.action }, l.label)
    : h('button', { type: 'button', class: 'bt g nb-link', 'data-action': l.action, onclick: ev => act(l.action, ev && ev.currentTarget) }, l.label));
  const more = model.menu.length
    ? moreMenu(model.menu.map(x => (x.action === 'close-task' ? { ...x, danger: true, hint: x.hint || 'Undo for 10 s' } : x)), act)
    : null;
  return h('div', { class: `nbar nb-${model.state}`, 'data-part': 'next-bar', 'data-state': model.state, role: 'status' },
    h('span', { class: `nb-dot ${model.dot}`, 'aria-hidden': 'true' }),
    h('div', { class: 'nb-text' }, h('b', { class: 'nb-say', 'data-part': 'next-say' }, model.say), model.line ? h('span', { class: 'nb-line muted', 'data-part': 'next-line' }, model.line) : null),
    h('div', { class: 'nb-acts' },
      links,
      model.second ? b(model.second, model.second.action === 'close-task' ? 'bt dz' : 'bt') : null,
      model.primary ? b(model.primary, 'bt p') : null,
      model.stop ? b({ action: 'stop', label: 'Stop' }, 'bt dz') : null,
      more));
}

/** "Change the answer": a small form under the bar that saves through the answer endpoint. */
function changeAnswerForm(ctx, previous, onDone) {
  const text = h('textarea', { rows: 3, 'aria-label': 'Your new answer' });
  text.value = previous || '';
  const save = h('button', { type: 'button', class: 'bt p', 'data-action': 'save-new-answer', onclick: () => busy(save, async () => {
    const value = text.value.trim();
    if (!value) { toast('Write an answer first.', true); return; }
    try { await post(taskUrl(ctx.key, ctx.item.id, '/answer'), { text: value }); toast('Answer saved. Triage the task again to check it.'); onDone(); if (ctx.reload) await ctx.reload(); }
    catch (e) { toast(e.message, true); }
  }) }, 'Save answer');
  return h('div', { class: 'nb-form stack', 'data-part': 'next-form' }, text, h('div', { class: 'row' }, save, h('button', { type: 'button', class: 'bt', onclick: onDone }, 'Cancel')));
}

/**
 * The bar with what hangs under it: the question card (a needs-human task) or the change-the-answer form. It draws itself
 * again when the task's pending line comments change. ctx: { key, item, card, jobs, pool, running, failure, questions, place,
 * tab, prUrl, question (the needs.js card element), reload, choose, edit, reveal, openLog }.
 */
export function nextStep(ctx) {
  const root = h('div', { class: 'nstep', 'data-part': 'next-step' });
  let answering = false;
  const paint = () => {
    const pendingList = knownPending(ctx.item.id);
    const f = { ...barFacts(ctx.item, ctx.card, ctx.jobs, { ...ctx, pending: pendingList.length }), prUrl: ctx.prUrl || null, draftPr: ctx.draftPr };
    const model = barModel(f);
    // A tracker task's question card has no buttons: the bar must not name them.
    if (model.state === 'question' && ctx.question && ctx.question.querySelector && ctx.question.querySelector('[data-part="tracker-note"]')) {
      model.line = 'Answer in a comment in the tracker. Triage reads it there on its next run.';
    }
    const actx = { ...ctx, job: f.job, slot: f.slot, triageJob: f.triageJob, pendingList, repaint: paint,
      onChangeAnswer: () => { answering = !answering; paint(); } };
    const form = model.form === 'question' ? (ctx.question ? h('div', { class: 'nb-form nb-question', 'data-part': 'next-form' }, ctx.question) : null)
      : answering && model.state === 'answered' ? changeAnswerForm(ctx, lastAnswer(f), () => { answering = false; paint(); }) : null;
    root.replaceChildren(barElement(model, (action, button) => runAction(action, button, actx)), ...(form ? [form] : []));
    root.model = model;
  };
  paint();
  // "Change the task text instead ✎" in the question card (needs.js) opens the Task tab's form.
  root.addEventListener('click', ev => {
    const t = ev.target && ev.target.closest ? ev.target.closest('[data-action="edit-task-text"]') : null;
    if (t && ctx.edit) { ev.preventDefault(); ctx.edit(); }
  });
  // A pending comment written on System diff shows on every tab; the bar listens while it is on the page.
  const listener = id => {
    if (root.isConnected === false) { listeners.delete(listener); return; }
    if (id === String(ctx.item.id)) paint();
  };
  listeners.add(listener);
  // The pending list only adds a hint to the bar: a failed read leaves the bar as drawn.
  if (ctx.item.lastRun && !isClosed(ctx.item) && ctx.key) readPending(ctx.key, ctx.item).then(list => notifyPending(ctx.item.id, list)).catch(() => {});
  return root;
}
