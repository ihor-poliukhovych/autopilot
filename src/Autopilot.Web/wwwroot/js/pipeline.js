import { get, post } from './api.js';
import { h, clear, toast, badge, ago, emptyState, loading, busy, ask, keepStickyFit, liveIndicator, svgIcon } from './dom.js';
import { filterChip, sortHeader } from './ui.js';

// The sign-in helpers load on demand: only a task whose run failed with "Not logged in" needs them.
// The one test for "not signed in" text lives in claudeaccount.js; the slot fills once it has loaded.
export function signInBannerFor(groups, note) {
  const slot = h('div', { 'data-part': 'not-signed-in' });
  const ready = import('./claudeaccount.js').then(m => {
    const message = m.signInMessageFor(groups, note);
    if (message) slot.append(m.notSignedInBanner(message));
  }).catch(() => {});
  slot.ready = ready;
  return slot;
}
import { legendEl } from './task-row.js';
import { tableRow, listItem, statsOf, filterOptions, matchesFilters, sortRows } from './pipeline-list.js';

const base = key => `/projects/${encodeURIComponent(key)}`;
const link = (key, path) => `#/p/${encodeURIComponent(key)}/${path}`;

export const STAGES = [
  ['backlog', 'Backlog'], ['triaged', 'Triaged'], ['pool', 'In pool'], ['run', 'Running'],
  ['gate', 'Gate'], ['pr', 'Draft PR'], ['person', 'Needs a person'], ['done', 'Done'],
];

/** Which lane a task is in, from its triage, pool state, last run and active job. */
export function stageOf(item, job) {
  if (job) return /gate|build|test/i.test(job.step || '') ? 'gate' : 'run';
  const r = item.lastRun;
  if (r && r.humanDecision === 'merged') return 'done';
  if (r && !r.humanDecision) {
    if (r.gateVerdict === 'passed') return 'pr';
    if (r.gateVerdict === 'rejected') return 'gate';
  }
  if ((r && r.humanDecision === 'rejected') || (item.triage && item.triage.label !== 'agent-ready')) return 'person';
  if (item.inPool) return 'pool';
  return item.triage ? 'triaged' : 'backlog';
}

export function duration(ms) {
  const s = Math.max(0, Math.round(ms / 1000));
  if (s < 60) return `${s}s`;
  const m = Math.floor(s / 60);
  if (m < 60) return `${m} min ${s % 60 ? (s % 60) + 's' : ''}`.trim();
  const hrs = Math.floor(m / 60);
  return hrs < 48 ? `${hrs} h ${m % 60} min` : `${Math.floor(hrs / 24)} d ${hrs % 24} h`;
}

const EMPTY_CARD = { dots: [], outsideAutopilot: false, release: null, actionDue: false, actionLabel: null, labels: [] };
const cardOf = (tasks, item) => (tasks.cards && tasks.cards[item.id]) || EMPTY_CARD;
const labelsOf = (item, c) => item.labels || c.labels || [];

/**
 * How far down its column the detail panel starts so a task opened from a long list shows level with the view: 16 px
 * under the top of the screen, never above the column (D-045). columnTop and scrollTop are page coordinates.
 */
export function panelOffset(columnTop, scrollTop, gap = 16) {
  return Math.max(0, Math.round(scrollTop + gap - columnTop));
}

/**
 * Places the panel of a task just opened level with the view, so the list stays where it is and the page never scrolls.
 * It is measured from its column's top, so an earlier offset does not count.
 */
export function placePanel(panel) {
  if (!panel || typeof panel.getBoundingClientRect !== 'function' || !panel.style) return;
  panel.style.marginTop = '0px';
  const y = globalThis.scrollY || 0;
  panel.style.marginTop = `${panelOffset(panel.getBoundingClientRect().top + y, y)}px`;
}

/**
 * The tasks that run now, by id: the pool's running slots (with their stage and since when) and active background jobs
 * (D-044). "Running only" and the running rows use it, so a task the pool works on counts as running.
 */
export function runningOf(tasks, jobs = []) {
  const out = new Map();
  for (const [id, r] of Object.entries((tasks && tasks.poolRunning) || {})) {
    out.set(String(id), { stage: (r && r.stage) || 'running', since: r && r.since, attempt: r && r.attempt, pool: true });
  }
  for (const e of jobs || []) {
    const j = e && e.job;
    if (j && j.isActive && !out.has(String(j.workItemId))) {
      out.set(String(j.workItemId), { stage: j.step || j.status || 'running', since: j.stepStartedAt || j.startedAt || j.createdAt, job: j });
    }
  }
  return out;
}

/** Filters only, no grouping: an item stays in the list when it matches every chosen value. */
export function matches(item, c, f) {
  return (!f.running || (f.active instanceof Set && f.active.has(String(item.id))))
    && (!f.state || item.state === f.state)
    && (!f.assignee || item.assignedTo === f.assignee)
    && (!f.release || c.release === f.release)
    && (!f.label || labelsOf(item, c).includes(f.label));
}

const runningKey = key => `autopilot.pipeline.running.${key}`;
const store = () => { try { return globalThis.localStorage || null; } catch { return null; } };

/** The saved 'Running now' choice for a project: true only for the saved value '1'; anything else, or no storage, is off. */
export function readRunning(key, storage = store()) {
  try { return !!storage && storage.getItem(runningKey(key)) === '1'; } catch { return false; }
}

export function saveRunning(key, on, storage = store()) {
  try { if (storage) storage.setItem(runningKey(key), on ? '1' : '0'); } catch { /* storage unavailable: the filter just is not remembered */ }
}

/** Initial filter state: the URL hint 'running' turns it on, otherwise the saved choice (default off). */
export function initialRunning(rest, key, storage = store()) {
  return (Array.isArray(rest) && rest[0] === 'running') || readRunning(key, storage);
}

/** The 'Running now' toggle; its state shows in aria-pressed and the on class. */
export function runningToggle(key, filters, repaint) {
  const btn = h('button', { type: 'button', class: 'toggle-pill pf-running', 'data-filter': 'running' }, h('i', { 'aria-hidden': 'true' }), 'Running only');
  const sync = () => { btn.setAttribute('aria-pressed', String(!!filters.running)); btn.classList.toggle('on', !!filters.running); };
  btn.addEventListener('click', () => { filters.running = !filters.running; saveRunning(key, filters.running); sync(); repaint(); });
  sync();
  return btn;
}

// ---- sorting ----
export const SORTS = [['activity', 'Activity'], ['newest', 'Newest'], ['number', 'Task number']];
const sortKey = key => `autopilot.pipeline.sort.${key}`;

/** The saved sort mode for a project; a missing, corrupt or unknown value gives 'activity'. */
export function readSort(key, storage = store()) {
  try {
    const v = storage && storage.getItem(sortKey(key));
    return SORTS.some(([id]) => id === v) ? v : 'activity';
  } catch { return 'activity'; }
}

export function saveSort(key, mode, storage = store()) {
  try { if (storage) storage.setItem(sortKey(key), mode); } catch { /* storage unavailable: the sort is just not remembered */ }
}

const num = v => { const n = Number(v); return Number.isFinite(n) ? n : 0; };
const time = v => { const t = v ? new Date(v).getTime() : 0; return Number.isFinite(t) ? t : 0; };
const jobTime = job => time(job.startedAt || job.createdAt);
const finishedAt = item => time(item.lastRun && (item.lastRun.finishedAt || item.lastRun.startedAt));

/** 0 running, 1 waiting for a person, 2 queued, 3 not started, 4 finished, 5 failed or parked. */
export function activityRank(item, card, job) {
  if (job) return 0;
  const r = item.lastRun;
  if (card && card.actionDue) return 1;
  if (r && r.humanDecision !== 'merged' && !r.stoppedByUsageLimit && /fail|error|cancel/i.test(String(r.outcome || ''))) return 5;
  if (/park/i.test(String(item.state || ''))) return 5;
  const stage = stageOf(item, null);
  if (stage === 'person') return 1;
  if (stage === 'pool' || item.inPool) return 2;
  if (stage === 'done') return 4;
  return 3;
}

/**
 * Pure sort. items: work items; jobs: Map of task id (string) to its active job; cards: the tasks.cards object.
 * Modes: 'activity' (default), 'newest' (highest id first), 'number' (lowest id first). Returns a new array.
 */
export function sortItems(items, mode, jobs = new Map(), cards = {}) {
  const job = i => (jobs instanceof Map ? jobs.get(String(i.id)) : null) || null;
  const card = i => (cards && cards[i.id]) || EMPTY_CARD;
  const byId = (a, b) => num(b.id) - num(a.id);
  const list = [...items];
  if (mode === 'number') return list.sort((a, b) => num(a.id) - num(b.id));
  if (mode === 'newest') return list.sort(byId);
  const rank = new Map(list.map(i => [i, activityRank(i, card(i), job(i))]));
  return list.sort((a, b) => {
    const d = rank.get(a) - rank.get(b);
    if (d) return d;
    if (rank.get(a) === 0) return jobTime(job(b)) - jobTime(job(a)) || byId(a, b);
    if (rank.get(a) >= 4) return finishedAt(b) - finishedAt(a) || byId(a, b);
    return byId(a, b);
  });
}

/** Keeps the current row order across a refresh: known ids keep their place, vanished ids drop, new ids go last (in sorted order). */
export function stableOrder(previous, sortedIds) {
  const present = new Set(sortedIds);
  const kept = (previous || []).filter(id => present.has(id));
  const known = new Set(kept);
  return [...kept, ...sortedIds.filter(id => !known.has(id))];
}

/** The line on a running row: the current step and how long the job has been in it. */
export function runningLine(job, now = Date.now()) {
  const since = job.stepStartedAt || job.startedAt || job.createdAt;
  return `${job.step || job.status} · ${duration(now - new Date(since))}`;
}




/** Minutes or seconds since an ISO time, for a chip that runs now. */
export function elapsed(since, now = Date.now()) {
  const ms = now - new Date(since).getTime();
  if (!Number.isFinite(ms)) return '';
  const s = Math.max(0, Math.round(ms / 1000));
  return s >= 60 ? `${Math.round(s / 60)} min` : `${s} s`;
}

/** The card's stages with the live chips of the selected task laid over them (a live state wins over the dot). */
export function liveStages(stages, steps) {
  const live = new Map(((steps && steps.stages) || []).map(s => [s.step, s]));
  return stages.map(s => {
    const l = live.get(s.step);
    return l ? { ...s, state: l.state || s.state, subSteps: l.subSteps || [] } : s;
  });
}

const CHIP_LABEL = { off: 'not run', current: 'running', problem: 'problem', paused: 'paused', done: 'done', pending: 'pending' };

/** A model id as people say it: "claude-opus-5-5" becomes "Opus 5.5"; other ids stay as they are, none is "default model". */
export function shortModel(id) {
  if (!id) return 'default model';
  const m = /^claude-([a-z]+)-(\d+)(?:-(\d+))?/i.exec(id);
  return m ? `${m[1][0].toUpperCase()}${m[1].slice(1)} ${m[2]}${m[3] ? '.' + m[3] : ''}` : id;
}

/** The models a stage's runs used, short and each once ("Opus 5.5" or "Sonnet 5.5 · Opus 5.5"); empty when none ran. */
export function stageModelText(models, stage) {
  return [...new Set((models || []).filter(m => m.stage === stage).map(m => shortModel(m.model)))].join(' · ');
}

/** The tooltip of the model line: each role with its full model id ("implementer: claude-sonnet-5-5 · reviewer: default"). */
export function stageModelTitle(models, stage) {
  return (models || []).filter(m => m.stage === stage).map(m => `${m.role}: ${m.model || 'default'}`).join(' · ');
}

/** The card statuses that name a last run that did not publish (the shared outcome list, PipelineSteps.StatusOf on the server). */
const LAST_RUN_PROBLEM = /^(Parked|Failed|Rejected by the (gate|harness))/;

/**
 * What the Pipeline tab says is next (#605). Slice 1 knows one state: the task was never triaged and nothing runs on it.
 * Returns { state, text, reason } or null (later slices add the other states).
 */
export function nextState(item, jobs = [], ctx = {}) {
  if (!item || item.closed || (item.state && String(item.state).toLowerCase() === 'closed')) return null;
  const running = jobsForTask(jobs, item.id).map(e => e.job).find(j => j && j.isActive);
  // An implement job or a pool slot working on the task: which step and since when; no start button.
  const pooled = ctx.running && ctx.running.pool ? ctx.running : null;
  if ((running && running.kind !== 'triage') || pooled) {
    const step = (running && (running.step || running.status)) || (pooled && pooled.stage) || 'running';
    const since = (running && (running.stepStartedAt || running.startedAt || running.createdAt)) || (pooled && pooled.since) || null;
    return { state: 'running', text: `Running now: ${step}${since ? `, since ${shortWhen(since)}` : ''}.`, reason: null, step, since };
  }
  if (!item.triage) return running ? null : { state: 'not-triaged', text: 'This task has not been triaged yet. Triage decides whether an agent can do it.', reason: 'Waiting for triage' };
  if (item.triage.label === 'needs-human') {
    const why = item.triage.reason || item.triage.question;
    return { state: 'needs-human', text: `This task needs a person before an agent can do it. ${why ? `Missing: ${why}` : 'Triage found something missing: open the task to see what.'}`, reason: null };
  }
  if (item.triage.label === 'agent-ready' && !item.inPool) {
    // Another job (triage) only disables the button. A last attempt that failed is said first, so the banner agrees with the strip.
    // The card's status comes from the same outcome list as the strip (RunOutcomes on the server), so the banner never reads "ready" for a task with a bad last run.
    const bad = ctx.status && LAST_RUN_PROBLEM.test(ctx.status.text) ? ctx.status.text.replace(/\.$/, '') : null;
    const named = ctx.failure ? `The last attempt failed at ${ctx.failure.at}${ctx.failure.attempts > 1 ? ` (${ctx.failure.attempts} attempts)` : ''}${bad && !/^Parked/.test(bad) ? `: ${bad.replace(/^[^:]+:\s*/, '')}` : ''}` : bad;
    if (named) return { state: 'agent-ready', failed: true, text: `${named}. It is not in the pool.`, reason: ctx.failure ? `Failed at ${ctx.failure.at}` : bad,
      disabled: running ? `A ${running.kind || 'background'} job is running on this task.` : null };
    return { state: 'agent-ready', text: 'This task is triaged and ready for an agent. It is not in the pool.', reason: 'Not in the pool',
      disabled: running ? `A ${running.kind || 'background'} job is running on this task.` : null };
  }
  if (item.inPool && (ctx.pool === 'stopped' || ctx.pool === 'paused')) {
    return { state: 'pool-stopped', text: ctx.pool === 'paused' ? 'The pool is paused.' : 'The pool is stopped.', reason: ctx.pool === 'paused' ? 'The pool is paused' : 'The pool is stopped' };
  }
  return null;
}

/**
 * Where the last attempt failed, from the live stages: the Implement chip whose latest state is a problem, and how many attempts
 * that chip has had. Null when nothing failed, or the stage is running or the failed step was run again and passed.
 */
export function implementFailure(steps) {
  const stage = ((steps && steps.stages) || []).find(s => s.step === IMPLEMENT_STEP);
  if (!stage) return null;
  const chips = latestSubSteps(stage.subSteps);
  if (chips.some(x => x.state === 'current')) return null;
  const bad = chips.find(x => x.state === 'problem');
  return bad ? { at: bad.base, attempts: bad.attempt || 1 } : null;
}

/** 'running', 'paused' or 'stopped' from the pool status API; null when it is unknown (no banner is guessed from nothing). */
export function poolStateOf(status) {
  if (!status) return null;
  if (status.pause) return 'paused';
  return (status.status === 'Running' || status.busy === true) ? 'running' : 'stopped';
}

/**
 * The banner above the steps, shared by the task panel and the task page (one panel, D-036): plain words for the state and
 * one primary button for the next action. Null when no state applies.
 */
export function nextBanner(key, item, jobs, reload, ctx = {}) {
  const next = nextState(item, jobs, ctx);
  if (!next) return null;
  let acts;
  let lead = next.text;
  if (next.state === 'running') {
    acts = [];
  } else if (next.state === 'needs-human') {
    acts = [h('button', { type: 'button', class: 'primary', 'data-action': 'edit-task', onclick: () => ctx.edit && ctx.edit() }, 'Edit task')];
  } else if (next.state === 'pool-stopped') {
    // "Run pool" opens the confirm dialog of the Pool page (pool.js reads the /run address).
    lead = [`${next.text} `, h('a', { class: 'btn primary', 'data-action': 'run-pool', href: link(key, 'pool/run') }, 'Run pool')];
    acts = [];
  } else if (next.state === 'agent-ready') {
    acts = [
      h('button', { type: 'button', class: 'primary', 'data-action': 'implement-now', disabled: !!next.disabled, title: next.disabled || '',
        onclick: ev => import('./tasks.js').then(m => m.startImplement(ev.currentTarget, key, item.id, reload)) }, next.failed ? 'Retry' : 'Implement now'),
      h('button', { type: 'button', class: 'link', 'data-action': 'add-to-pool',
        onclick: ev => import('./tasks.js').then(m => m.addToPool(ev.currentTarget, key, item.id, reload)) }, 'Add to the pool')];
    if (next.disabled) acts.push(h('span', { class: 'next-why muted small', 'data-part': 'disabled-reason' }, next.disabled));
  } else {
    acts = [h('button', { type: 'button', class: 'primary', 'data-action': 'triage-this',
      onclick: ev => import('./tasks.js').then(m => m.startTriage(ev.currentTarget, key, item.id, reload)) }, 'Triage this task')];
  }
  return h('div', { class: `next-banner ${next.state}`, 'data-part': 'next-banner', 'data-state': next.state, role: 'status' },
    h('p', { class: 'next-text' }, lead), acts.length ? h('div', { class: 'next-acts' }, acts) : null);
}

/** "18m 40s", "11m 05s", "45s", "1h 05m": the total time of the Implement line (the mockup's format). */
export function totalTime(seconds) {
  const s = Math.max(0, Math.round(seconds));
  if (s < 60) return `${s}s`;
  const m = Math.floor(s / 60);
  if (m >= 60) return `${Math.floor(m / 60)}h ${String(m % 60).padStart(2, '0')}m`;
  return `${m}m ${String(s % 60).padStart(2, '0')}s`;
}

const SLICE = /\s*\(slice (\d+) of (\d+)(?::[^)]*)?\)/i;

/**
 * The one line under Implement (task 621): "4 slices · attempt 2 · 18m 40s". The chips of the stage are its slices and
 * rounds; the long slice title never goes into the line (it stays in the chip's name for the opened list and the tooltip).
 * A running step reads "Slice 3 of 4 running", a failed one "Failed at slice 2"; the total counts the running step's time so far.
 * Null when nothing of the stage has started yet.
 */
export function implementSummary(subSteps, state, now = Date.now()) {
  const chips = latestSubSteps(subSteps).filter(x => (x.state || 'pending') !== 'pending' && x.state !== 'off');
  if (!chips.length) return null;
  const isImpl = x => /^Implementer\b/.test(x.base);
  const slicesOf = chips.filter(isImpl);
  const attempt = Math.max(1, ...chips.map(x => x.attempt || 1));
  let seconds = 0;
  for (const x of chips) {
    if (Number.isFinite(x.seconds)) seconds += x.seconds;
    else if (x.state === 'current' && x.since) { const ms = now - new Date(x.since).getTime(); if (Number.isFinite(ms)) seconds += Math.max(0, ms / 1000); }
  }
  const running = chips.find(x => x.state === 'current');
  const failed = chips.find(x => x.state === 'problem');
  const index = x => { const m = SLICE.exec(x.name || ''); return m ? { k: Number(m[1]), n: Number(m[2]) } : { k: slicesOf.indexOf(x) + 1, n: slicesOf.length }; };
  const where = x => isImpl(x) ? `slice ${index(x).k}` : x.base;
  let head;
  let tone = 'done';
  if (failed) { head = `Failed at ${where(failed)}`; tone = 'bad'; }
  else if (running) {
    head = isImpl(running) ? `Slice ${index(running).k} of ${Math.max(index(running).n, slicesOf.length)} running` : `${running.base} running`;
    tone = 'run';
  } else if (state === 'paused' || chips.some(x => x.state === 'paused')) { head = 'Paused: usage limit'; tone = 'hold'; }
  else head = `${slicesOf.length || chips.length} ${slicesOf.length ? 'slice' : 'step'}${(slicesOf.length || chips.length) === 1 ? '' : 's'}`;
  return { text: `${head} · attempt ${attempt} · ${totalTime(seconds)}`, tone };
}

// Which tasks have their Implement list opened: kept here so a live refresh (the panel is drawn again) keeps it opened or collapsed.
const implementOpen = new Set();
export const isImplementOpen = key => implementOpen.has(String(key));

// The stage that carries the collapsed line: the one place this page names it (renamed with the other steps, task 635).
const IMPLEMENT_STEP = 'Implement';

function stepper(stages, models, reason = null, openKey = null, repaint = null) {
  const first = reason ? stages.findIndex(s => s.state !== 'done' && s.state !== 'current' && s.state !== 'problem') : -1;
  return h('ol', { class: 'stepper', 'aria-label': 'Pipeline stages' }, stages.map((s, n) => {
    const subs = latestSubSteps(s.subSteps);
    const summary = s.step === IMPLEMENT_STEP ? implementSummary(s.subSteps, s.state) : null;
    const key = `${openKey}`;
    const opened = !!summary && openKey !== null && implementOpen.has(key);
    const list = subs.length ? h('ul', { class: 'substeps', id: summary ? `impl-${key}` : null, hidden: summary && !opened ? true : null, 'data-part': summary ? 'implement-steps' : null }, subs.map(x => {
      const state = x.state || 'pending';
      const time = x.time || (state === 'current' && x.since ? elapsed(x.since) : '');
      return h('li', { class: `sub ${state}${state === 'current' ? ' pulse' : ''}`, title: `${x.name}${time ? ' ' + time : ''}` },
        h('span', { class: 'sdot', 'aria-hidden': 'true' }),
        h('span', { class: 'sname' }, x.base, x.attempt > 1 ? h('i', { class: 'sretry' }, ` ×${x.attempt}`) : null),
        time ? h('span', { class: 'stime muted' }, ` ${time}`) : null,
        h('span', { class: 'sr-only' }, ` (${CHIP_LABEL[state] || state})`));
    })) : null;
    const toggle = summary ? h('button', { type: 'button', class: `impl-sum ${summary.tone}`, 'data-part': 'implement-summary', 'aria-expanded': String(opened), 'aria-controls': `impl-${key}`,
      title: subs.filter(x => (x.state || 'pending') !== 'pending').map(x => x.name).join('\n'),
      onclick: () => {
        if (implementOpen.has(key)) implementOpen.delete(key); else implementOpen.add(key);
        if (repaint) repaint();
      } },
      h('span', { class: 'car', 'aria-hidden': 'true' }, opened ? '▾' : '▸'), h('span', { class: 'sum-text' }, summary.text)) : null;
    return h('li', { class: `stage ${s.state}`, 'data-stage': s.step },
      h('span', { class: 'node', title: `${s.step}: ${s.state}` }, h('span', { class: 'sr-only' }, `${s.step}: ${s.state}`)),
      h('div', { class: 'stage-name' }, s.step),
      n === first ? h('div', { class: 'stage-reason muted small', 'data-part': 'stage-reason' }, reason) : null,
      stageModelText(models, s.step) ? h('div', { class: 'stage-model muted small', 'data-part': 'stage-model', title: stageModelTitle(models, s.step) }, stageModelText(models, s.step)) : null,
      toggle, list);
  }));
}

/**
 * Each sub-step once (owner, 30 Nov): "Gate", "Gate (attempt 2)" and a second "Review 1 (attempt 2)" are one chip in
 * the place of the first, with the state and time of the latest, so a retry that passed turns the red chip green.
 * The chip shows the attempt as "×2", as on the Pool page; the full name of the latest is its tooltip.
 */
export function latestSubSteps(subSteps) {
  const byBase = new Map();
  for (const x of subSteps || []) {
    const m = /^(.*?)\s*\(attempt (\d+)\)$/.exec(x.name || '');
    const base = m ? m[1] : x.name;
    const attempt = m ? Number(m[2]) : 1;
    const seen = byBase.get(base);
    byBase.set(base, { ...x, base, attempt: Math.max(attempt, seen ? seen.attempt : 1) });
  }
  return [...byBase.values()];
}

/**
 * The "Open log" link of a step: only for a step with a log folder (`line.logDir`), null otherwise (task 604). It opens
 * the viewer (logviewer.js, loaded on the first click) under the step's row; a second click closes it.
 */
export function openLogLink(line, ctx, row) {
  if (!line || !line.logDir || !ctx || !ctx.key) return null;
  let viewer = null;
  // A failed or stopped step gets a visible outline button next to its reason; the others a quiet link.
  const button = h('button', { type: 'button', class: line.problem ? 'outline sm open-log prominent' : 'link sm open-log', 'data-action': 'open-log', 'aria-expanded': 'false',
    onclick: async () => {
      if (viewer) { viewer.remove(); viewer = null; button.setAttribute('aria-expanded', 'false'); return; }
      const { logViewer } = await import('./logviewer.js');
      viewer = logViewer({ key: ctx.key, taskId: ctx.taskId, dir: line.logDir, title: `${line.actor || 'Step'}${line.step ? ' (' + line.step + ')' : ''}`, time: line.time });
      row().after(viewer);
      button.setAttribute('aria-expanded', 'true');
    } }, 'Open log');
  return button;
}

/**
 * The log by stage: one collapsible block per stage (name and time range in the summary, then monospace lines).
 * The newest stage is last and open; a block with a failed line opens too. Null when there is no data.
 */
export function logBlock(log, ctx) {
  const groups = (log || []).filter(g => g.lines && g.lines.length);
  if (!groups.length) return null;
  return h('section', { class: 'pdetail-log', 'data-part': 'log', 'aria-label': 'Log' },
    groups.map((g, n) => {
      const range = [g.from, g.to].filter(Boolean).map(dayOf).filter((x, i, a) => a.indexOf(x) === i).join(' – ');
      const problem = g.lines.some(l => l.problem);
      const paused = g.lines.some(l => l.state === 'paused');
      const last = n === groups.length - 1;
      // The track of a stage is green when it passed, red when a line failed, amber when a usage limit paused it; the newest stage that still runs stays grey.
      const track = problem ? 'wait' : paused ? 'hold' : !last || g.lines.every(l => l.state !== 'running') ? 'done' : 'now';
      return h('details', { class: `slog log-group ${track}${problem ? ' has-problem' : ''}`, 'data-stage': g.stage, open: true },
        h('summary', { class: 'log-heading' }, g.stage, range ? h('span', {}, ` ${range}`) : null),
        h('div', { class: 'log' }, g.lines.map(l => {
          const state = l.state === 'paused' ? 's-hold' : l.problem ? 's-wait' : /^(done|passed|merged|answered|created|succeeded|ok)$/i.test(l.state || '') ? 's-ok' : '';
          const cell = (x, c) => h('span', { class: c, title: x || null }, x || '');
          let row = null;
          const openLog = openLogLink(l, ctx, () => row);
          row = h('div', { class: `log-line${l.problem ? ' problem' : ''}${l.state === 'running' ? ' running' : ''}${l.state === 'paused' ? ' paused' : ''}` },
            l.problem ? h('span', { class: 'sr-only' }, 'Problem: ') : null,
            h('span', { class: 'lt', title: l.time || null }, clockOf(l.time)), ' ', cell(l.actor, 'la'), ' ', cell(l.step, 'ls'), ' ', cell(l.state, `lst ${state}`.trim()), ' ',
            h('span', { class: 'lm' }, l.message || '', l.href ? [' ', h('a', { href: l.href, target: '_blank', rel: 'noopener' }, 'link')] : null, openLog ? [' ', openLog] : null));
          return row;
        })));
    }));
}

const fmt = n => (Number(n) || 0).toLocaleString('en-US');
/** "29 Nov 11:50" for a time, or '' when there is none. */
export function shortWhen(t) {
  const d = t ? new Date(t) : null;
  return d && !Number.isNaN(d.getTime()) ? d.toLocaleString('en-GB', { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', hour12: false }).replace(',', '') : '';
}
const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
const STAMP = /^(\d{4})-(\d\d)-(\d\d)[ T](\d\d:\d\d)(:\d\d)?/;
/** A server time ("2026-11-29 15:46:23 UTC") as the clock time for a log line ("15:46:23"); other text stays. */
export const clockOf = t => { const m = STAMP.exec(t || ''); return m ? m[4] + (m[5] || '') : (t || ''); };
/** A server time as a short date ("29 Nov 15:46") for the cost rows and the stage ranges; other text stays. */
export const dayOf = t => { const m = STAMP.exec(t || ''); return m ? `${Number(m[3])} ${MONTHS[Number(m[2]) - 1]} ${m[4]}` : (t || ''); };
/** A section heading of the detail panel (D-055): small uppercase text over a thin line, with an optional count. */
export const secHead = (title, extra = null) => h('h4', { class: 'sec' }, title, extra ? [' ', extra] : null);

/** The Cost block: the total, the token sums and one row per step. Null when nothing ran yet. */
export function costBlock(cost) {
  if (!cost || !(cost.rows || []).length) return null;
  return h('section', { class: 'pdetail-cost', 'data-part': 'cost', 'aria-label': 'Cost' },
    secHead('Cost', h('span', { class: 'c' }, h('b', { class: 'mono', 'data-row': 'cost-total' }, cost.total), ' at API prices')),
    h('table', { class: 'costs' }, h('tbody', {},
      cost.rows.map(r => h('tr', { 'data-row': 'cost-run' },
        h('td', { class: 'nm' }, r.name),
        h('td', { class: 'tok' },
          `${fmt(r.inputTokens)} in · ${fmt(r.outputTokens)} out · ${fmt((r.cacheReadTokens || 0) + (r.cacheCreationTokens || 0))} cache`),
        h('td', { class: 'd', title: r.startedAt || null }, dayOf(r.startedAt), ' '), h('td', { class: 'n' }, r.amount))),
      h('tr', { class: 'tot' }, h('td', { class: 'nm' }, 'Total'), h('td', { class: 'tok' }), h('td', { class: 'd' }), h('td', { class: 'n' }, cost.total)))),
    h('p', { class: 'muted small' }, `${fmt(cost.inputTokens)} in · ${fmt(cost.outputTokens)} out · ${fmt(cost.cacheTokens)} cache tokens`,
      cost.runsWithoutCost ? ` · ${cost.runsWithoutCost} run${cost.runsWithoutCost === 1 ? '' : 's'} without a cost (n/a)` : '',
      cost.note ? ` · ${cost.note}` : ''));
}

/**
 * The empty state of the Pipeline tab: one line for a task with no step, no run, no job and no cost yet; null otherwise.
 */
export function pipelineEmpty(item, steps, jobs) {
  const hasLog = ((steps && steps.log) || []).some(g => g.lines && g.lines.length);
  const hasCost = !!(steps && steps.cost && (steps.cost.rows || []).length);
  if (hasLog || hasCost || (item && item.lastRun) || jobsForTask(jobs, item && item.id).length) return null;
  return h('p', { class: 'pdetail-empty', 'data-part': 'pipeline-empty' }, 'Run triage, or add the task to the pool');
}

/** One background job: id, step or status, start time and latest output. Only an active job gets a Stop button. */
export function jobSection(key, entry, reload) {
  const job = entry && entry.job;
  if (!job) return null;
  // Its log.txt (out/jobs/<id>) opens in the viewer once the job has written output; a failed or stopped job shows the link prominently.
  const bad = /^(failed|stopped|cancel+ed|error)$/i.test(job.status || '');
  let status = null;
  const openLog = entry.logTail
    ? openLogLink({ logDir: `jobs/${job.id}`, problem: bad, actor: 'Background job', step: String(job.id), time: job.startedAt || job.createdAt },
      { key, taskId: job.workItemId }, () => status)
    : null;
  status = h('p', {}, job.isActive ? h('span', { class: 'spinner', 'aria-hidden': 'true' }) : null, job.isActive ? ' Current step: ' : ' Status: ',
    h('b', { 'data-row': 'job-step' }, (job.isActive && job.step) || job.status), ' ',
    h('span', { class: 'muted small', 'data-row': 'job-started' }, `started ${ago(job.startedAt || job.createdAt)}`), openLog ? [' ', openLog] : null);
  return h('section', { class: 'pdetail-job', 'data-part': 'job', 'aria-label': 'Background job' },
    h('div', { class: 'row between' },
      h('h3', {}, 'Background job ', h('span', { class: 'mono small', 'data-row': 'job-id' }, String(job.id))),
      job.isActive ? h('button', { type: 'button', class: 'danger', 'data-action': 'stop-job', onclick: ev => stop(ev.currentTarget, key, job, reload) }, 'Stop') : null),
    status,
    entry.logTail ? h('pre', { class: 'logtail', 'data-row': 'job-log' }, entry.logTail) : h('p', { class: 'muted small' }, 'No output yet.'));
}

/** The entries of the /runs response that belong to the selected task (matched by workItemId). */
export function jobsForTask(jobs, id) {
  return (jobs || []).filter(e => e && e.job && String(e.job.workItemId) === String(id));
}

/** Every job of the selected task, one section each. Null when the task has no jobs. */
export function jobsSection(key, entries, reload) {
  return entries.length ? h('div', { class: 'pdetail-jobs', 'data-part': 'jobs' }, entries.map(e => jobSection(key, e, reload))) : null;
}

/** The task id a Pipeline address selects (#/p/<key>/pipeline/<id>), or null for the running hint, a job address or none. */
export const taskFromRest = rest => (Array.isArray(rest) && rest[0] && rest[0] !== 'running' && rest[0] !== 'job' ? String(rest[0]) : null);

/** Records the person's decision on a run (the call the Runs page makes), toasts, then reloads the panel. */
export async function decide(key, run, decision, reload) {
  try { await post(`${base(key)}/runs/${run.id}/decision`, { decision }); toast('Recorded.'); await reload(); }
  catch (e) { toast(e.message, true); }
}

/** The run log link and the decision action for the task's last run. Null when the task has no run. */
/**
 * The run log link and, for a single-task draft, the person's decision on it. A pool task gets no decision buttons:
 * the pool merges it into the integration branch and a person merges the final PR (D-051).
 */
export function runSection(key, item, reload, byPool = false) {
  const r = item.lastRun;
  if (!r) return null;
  const decided = r.humanDecision;
  // The gate report of the run, read when the person opens it; it replaces the Runs page (D-056).
  const log = gateSection(key, r);
  if (byPool || item.inPool) {
    return h('section', { class: 'pdetail-run', 'data-part': 'run', 'aria-label': 'Last run' }, log,
      h('p', { class: 'muted small', 'data-row': 'pool-merge' }, 'The pool merges this task into the integration branch; a person merges the final PR.'));
  }
  return h('section', { class: 'pdetail-run', 'data-part': 'run', 'aria-label': 'Last run' },
    log,
    h('div', { 'data-part': 'decision' },
      decided ? h('p', { 'data-row': 'decision' }, decided === 'merged' ? 'Decision: merged by a person' : 'Decision: rejected by a person') : null,
      h('div', { class: 'row' },
        h('button', { type: 'button', class: decided ? '' : 'primary', 'data-action': 'decide-merged', onclick: () => decide(key, r, 'merged', reload) }, 'I merged it'),
        h('button', { type: 'button', 'data-action': 'decide-rejected', onclick: () => decide(key, r, 'rejected', reload) }, 'I rejected it'))));
}

/** "main <full commit>" as "main (0123456789ab)". */
function baseText(text) {
  const [branch, commit] = String(text).split(/\s+/);
  return commit ? `${branch} (${commit.slice(0, 12)})` : text;
}

/**
 * The gate report of one run (D-056, from the Runs page that is gone): the verdict, build and tests, the size of the
 * change, the findings, then folded: the draft text or why it was rejected, the files, the end of the build and test log.
 * `detail` is the GET /runs/<id> response.
 */
export function gateReport(detail) {
  const r = (detail && detail.run) || {};
  const g = detail && detail.gate;
  const fold = (title, body) => h('details', { class: 'gate-fold' }, h('summary', {}, title), body);
  if (!g) {
    return h('div', { class: 'gate-report', 'data-part': 'gate' },
      h('p', { class: 'muted small' }, r.gateVerdict ? `The gate said ${r.gateVerdict}; the detailed report is not stored for this run.` : 'This run did not reach the gate.'),
      detail && detail.report ? fold('Draft description', h('pre', {}, detail.report)) : null);
  }
  const yes = ok => h('b', { class: ok ? 's-ok' : 's-wait' }, ok ? 'passed' : 'failed');
  const passed = String(g.outcome).toLowerCase().includes('pass');
  return h('div', { class: 'gate-report', 'data-part': 'gate' },
    h('dl', { class: 'facts' },
      h('dt', {}, 'Verdict'), h('dd', {}, h('b', { class: passed ? 's-ok' : 's-wait' }, g.outcome), g.highRisk ? ' · high risk: needs a person' : ''),
      h('dt', {}, 'Build and tests'), h('dd', {}, 'build ', yes(g.buildSucceeded), ', tests ', yes(g.testsSucceeded),
        g.testCountsKnown ? ` · tests ${g.testCountBefore} before, ${g.testCountAfter} after` : '', g.skipsAdded ? ` · ${g.skipsAdded} skips added` : ''),
      h('dt', {}, 'Change'), h('dd', {}, `${g.filesChanged} files, ${g.sourceLinesChanged} source lines, ${g.testLinesChanged} test lines`),
      detail.base ? [h('dt', {}, 'Base'), h('dd', { class: 'mono' }, baseText(detail.base))] : null),
    (g.findings || []).length
      ? h('ul', { class: 'gate-findings' }, g.findings.map(f => h('li', { class: 'finding' }, h('code', {}, f.ruleId || f.rule || 'rule'), ' ', f.message || '')))
      : h('p', { class: 'muted small' }, 'No findings.'),
    detail.report ? fold(r.gateVerdict === 'rejected' ? 'Why it was rejected' : 'Draft description', h('pre', {}, detail.report)) : null,
    (g.files || []).length ? fold(`Files (${g.files.length})`, h('ul', { class: 'gate-files mono' },
      g.files.map(f => h('li', {}, `${f.path} (+${f.added} -${f.removed}${f.test ? ', test' : ''})`)))) : null,
    detail.gateLog ? fold('Build and test log (end)', h('pre', {}, detail.gateLog)) : null);
}

/** The gate report of the last run, folded; it is read from the server the first time the person opens it. */
export function gateSection(key, run) {
  const body = h('div', {}, h('p', { class: 'muted small' }, 'Loading the gate report…'));
  let loaded = false;
  const box = h('details', { class: 'gate-box', 'data-action': 'gate-report' },
    h('summary', {}, `Gate report of run #${run.id}`, run.gateVerdict ? ` · ${run.gateVerdict}` : ''), body);
  box.addEventListener('toggle', () => {
    if (!box.open || loaded) return;
    loaded = true;
    get(`${base(key)}/runs/${encodeURIComponent(run.id)}`)
      .then(detail => body.replaceChildren(gateReport(detail)))
      .catch(e => { loaded = false; body.replaceChildren(h('p', { class: 'banner bad' }, e.message)); });
  });
  return box;
}

// ---- system diff tab ----
/** True when a generated diff page exists for the task's last run (the server says so on the card). */
export const hasDiff = (item, c) => !!(c && c.hasSystemDiff && item && item.lastRun);

/** The tab a Pipeline address asks for (#/p/<key>/pipeline/<id>/diff): 'diff', or null when it asks for nothing. */
export const tabFromRest = rest => (Array.isArray(rest) && (rest[1] === 'diff' || rest[1] === 'task') ? rest[1] : null);

/** The task waits for a person at the Merge step. */
export const waitsAtMerge = c => !!(c && (c.dots || []).some(d => d.step === 'Merge' && d.state === 'current'));

/** The tab that shows: no page means Progress; an explicit choice wins; otherwise System diff while waiting at Merge. */
/** The panel's tab names: the ids stay as in the address (progress is the Pipeline tab). */
export const TAB_LABELS = { task: 'Task', progress: 'Pipeline', diff: 'System diff' };

/**
 * True when the task went through the pipeline: it has a run, its card says it is not outside the tool (a triage, a
 * pool entry or a job), or stored steps exist or run now. Only then does the panel offer the Pipeline tab (D-036).
 */
export function hasPipeline(item, c, steps, jobs = []) {
  if (item && item.lastRun) return true;
  if (item && jobsForTask(jobs, item.id).length) return true;
  if (c && c.outsideAutopilot === false) return true;
  return !!(steps && (steps.live || ((steps.cost && steps.cost.rows) || []).length));
}

/** The tabs of the shared panel, in order: Task always, Pipeline for a pipeline task, System diff when a page exists. */
export function panelTabs(item, c, steps, jobs = []) {
  return ['task', ...(hasPipeline(item, c, steps, jobs) ? ['progress'] : []), ...(hasDiff(item, c) ? ['diff'] : [])];
}

/**
 * The tab that shows. An explicit choice wins when the tab exists. From the Tasks page the panel opens on Task. From the
 * Pipeline page it opens on Pipeline (System diff while the draft waits at Merge), or on Task for a task with no run.
 */
export function resolveTab(item, c, requested, from = 'pipeline', steps = null, jobs = []) {
  const tabs = panelTabs(item, c, steps, jobs);
  if (requested && tabs.includes(requested)) return requested;
  if (from === 'tasks' || !tabs.includes('progress')) return 'task';
  return tabs.includes('diff') && waitsAtMerge(c) ? 'diff' : 'progress';
}

/** The address of a task in the panel, with the tab kept in it: #/p/<key>/pipeline/<id>[/diff]. */
export const taskHash = (key, id, tab) => link(key, `pipeline/${encodeURIComponent(id)}${tab === 'diff' ? '/diff' : tab === 'task' ? '/task' : ''}`);

/** The diff page of a run, served by the system-diff endpoint. */
export const diffUrl = (key, runId) => `/api${base(key)}/runs/${encodeURIComponent(runId)}/system-diff`;

/** Changes the address bar to the given hash without a route change (so nothing is redrawn). */
export function replaceHash(hash) {
  try { if (globalThis.history && globalThis.location && globalThis.location.hash !== hash) globalThis.history.replaceState(null, '', hash); } catch { /* the address just is not updated */ }
}

export const THEME_MESSAGE = 'autopilot-diff-theme';
export const HEIGHT_MESSAGE = 'autopilot-diff-height';
export const themeMessage = theme => ({ type: THEME_MESSAGE, theme: theme === 'dark' || theme === 'light' ? theme : null });

/** The pixel height a page reported, or null when the message is something else. */
export function heightOf(data) {
  if (!data || data.type !== HEIGHT_MESSAGE || !Number.isFinite(data.height) || data.height < 0) return null;
  return Math.min(Math.ceil(data.height), 200000);
}

const currentTheme = () => (globalThis.document && document.documentElement && document.documentElement.dataset && document.documentElement.dataset.theme) || null;
const frames = new Set();
let wired = false;

function postTheme(frame) {
  const w = frame.contentWindow;
  if (w) w.postMessage(themeMessage(currentTheme()), '*'); // the sandboxed page has an opaque origin, so '*' is the only target
}

function wireFrames() {
  if (wired || typeof globalThis.addEventListener !== 'function') return;
  wired = true;
  globalThis.addEventListener('message', ev => {
    const px = heightOf(ev.data);
    if (px === null) return;
    for (const f of frames) { if (f.contentWindow && f.contentWindow === ev.source) f.style.height = `${px}px`; }
  });
  if (typeof MutationObserver === 'function') {
    new MutationObserver(() => { for (const f of [...frames]) { if (f.isConnected === false) frames.delete(f); else postTheme(f); } })
      .observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme'] });
  }
}

/** The sandboxed frame: scripts only, no same-origin access. Theme goes in on load and on every switch; height comes back. */
export function diffFrame(src) {
  const frame = h('iframe', { class: 'diff-frame', 'data-part': 'diff-frame', src, sandbox: 'allow-scripts', title: 'System diff', onload: () => postTheme(frame) });
  frames.add(frame);
  wireFrames();
  return frame;
}

export function diffTab(key, run) {
  const src = diffUrl(key, run.id);
  return h('div', { class: 'pdetail-diff', 'data-part': 'diff' },
    h('p', { class: 'small' }, h('a', { href: src, target: '_blank', rel: 'noopener', 'data-action': 'diff-new-tab' }, 'Open in a new tab')),
    diffFrame(src));
}

/**
 * The log of the panel: the stored steps of the task when there are any (with the person's decision kept at the end),
 * otherwise the short log the card has from the last run.
 */
export function panelLog(steps, cardLog) {
  const stored = (steps && steps.log) || [];
  if (!stored.length) return cardLog || [];
  return [...stored, ...(cardLog || []).filter(g => g.stage === 'Merge' && (g.lines || []).some(l => l.actor === 'person'))];
}

/** True when the task waits for a person's answer: triage marked it needs-human, or its Qualify dot is a problem. */
export function needsAnswer(item, c) {
  if (item && item.triage && item.triage.label === 'needs-human') return true;
  return !!(c && (c.dots || []).some(d => d.step === 'Qualify' && d.state === 'problem'));
}

/**
 * The open question of a task as the Inbox draws it (needs.js): picking an option only selects it, Save saves it.
 * The element is kept across refreshes, so a picked option and typed text stay. `stop` ends its background work.
 */
/**
 * The task's questions, one line each: the question, then the answer it got (D-046). Only the open question is expanded,
 * highlighted, with its answer card (`card`, from questionBlock). Null when there is neither a question nor a card.
 */
export function questionsBlock(questions, card) {
  const list = questions || [];
  const open = list.length && !list[list.length - 1].answer ? list[list.length - 1] : null;
  // With a known history the card shows only for an open question; without one (a tracker task) the card decides.
  const showCard = list.length ? !!open : !!card;
  if (!list.length && !card) return null;
  const answered = list.filter(q => q.answer);
  const line = q => h('li', { class: 'pq answered' },
    h('span', { class: 'chk', 'aria-label': 'Answered', role: 'img' }, svgIcon('M2.5 6.5l2.5 2.5 4.5-5', 10, 12)),
    h('span', { class: 'pq-q', title: q.question }, q.question), ' ', h('span', { class: 'pq-a', title: q.answer }, `→ ${q.answer}`),
    h('span', { class: 'w' }, shortWhen(q.answeredAt || q.askedAt)));
  const count = [answered.length + (showCard ? 1 : 0) ? String(answered.length + (showCard ? 1 : 0)) : null, showCard ? h('b', {}, '1 open') : null].filter(Boolean);
  return h('section', { class: 'pdetail-questions', 'data-part': 'questions', 'aria-label': 'Questions' },
    secHead('Questions', count.length ? h('span', { class: 'c' }, count.flatMap((x, i) => i ? [' · ', x] : [x])) : null),
    answered.length ? h('ol', { class: 'pq-list qa' }, answered.map(line)) : null,
    showCard ? h('div', { class: 'pq open qopen' }, card || h('p', { class: 'pq-q qt' }, open.question)) : null);
}

export async function questionBlock(key, item, onAnswered) {
  const holder = h('div', { class: 'pdetail-question-card' });
  const element = h('section', { class: 'pdetail-question', 'data-part': 'question', 'aria-label': 'Question for you' }, holder);
  const needs = await import('./needs.js'); // loaded only when a task has a question
  const stop = await needs.render({ view: holder, key, only: String(item.id), quiet: true, openOnly: true,
    onChange: current => { if (!current.length) onAnswered(); } });
  return { element, stop: typeof stop === 'function' ? stop : () => {} };
}

/**
 * The one detail panel of the Tasks and the Pipeline page (D-036): the task number and title, the meta line, then the
 * tabs Task, Pipeline and System diff. `opts.from` ('pipeline' or 'tasks') picks the first tab; `opts.taskTab` is the
 * Task tab's content, made by the page and kept across refreshes; `opts.hash` writes the tab into the address (the
 * Pipeline page's own by default, null for none). The meta line, Result and Note come from the server
 * (PipelineSteps.DetailOf), which leaves out fields with no data.
 */
export function detailPanel(key, item, c, tabState, repaint, jobs, reload, steps, question, opts = {}) {
  const from = opts.from || 'pipeline';
  const hashOf = opts.hash === undefined ? (id, tab) => taskHash(key, id, tab) : opts.hash;
  c = c || { dots: [], stages: [] };
  const d = c.detail || { meta: [], result: '–', note: '–' };
  const meta = d.meta.map(p => h('span', {}, p.href ? h('a', { href: p.href, target: '_blank', rel: 'noopener' }, p.text) : p.text));
  // The task's own branch, on every tab of the panel (Tasks page and Pipeline page).
  const taskBranch = item.lastRun && item.lastRun.branch;
  if (taskBranch) meta.push(h('span', { 'data-row': 'task-branch', title: 'The branch of this task' }, 'Branch ', h('code', {}, taskBranch)));
  const { result, note } = d;
  const tabs = panelTabs(item, c, steps, jobs);
  const active = resolveTab(item, c, tabState.tab, from, steps, jobs);
  const choose = id => { tabState.tab = id; if (hashOf) replaceHash(hashOf(item.id, id)); repaint(); };
  const tab = id => h('button', { type: 'button', role: 'tab', class: `ptab${active === id ? ' active on' : ''}`, 'aria-selected': String(active === id), 'data-tab': id,
    onclick: () => choose(id) }, TAB_LABELS[id]);
  const stages = liveStages(c.stages && c.stages.length ? c.stages : (c.dots || []).map(d => ({ step: d.step, state: d.state, subSteps: [] })), steps);
  const triageAgain = h('button', { type: 'button', class: 'sm', 'data-action': 'triage-again',
    onclick: ev => import('./tasks.js').then(m => m.startTriage(ev.currentTarget, key, item.id, reload)) }, 'Triage again');
  let body;
  if (active === 'diff') body = diffTab(key, item.lastRun);
  else if (active === 'task') body = h('div', { class: 'pdetail-task', 'data-part': 'task-tab' }, opts.taskTab || h('p', { class: 'muted' }, 'Loading the task…'));
  // The tabs come first, then the head (D-055): the big task number, the title, and the actions on the right.
  return h('section', { class: 'panel rp pdetail', 'aria-label': `Task ${item.id}`, 'data-from': from },
    h('div', { class: 'tabs ptabs', role: 'tablist', 'aria-label': 'Task panel' }, tabs.map(tab),
      h('div', { class: 'end' },
        h('a', { href: hashOf ? hashOf(item.id, active) : taskHash(key, item.id, active), target: '_blank', rel: 'noopener', 'data-action': 'open-new-tab' }, 'Open in a new tab ↗'),
        opts.onClose ? h('button', { type: 'button', class: 'xbtn', 'aria-label': 'Close the panel', 'data-action': 'close-panel', onclick: opts.onClose },
          svgIcon('M3 3l6 6M9 3l-6 6', 14, 12)) : null)),
    h('div', { class: 'rp-head pdetail-head' },
      h('h2', {}, h('a', { class: 'train pdetail-id', href: taskHash(key, item.id, null) }, `#${item.id}`),
        h('span', { class: 'title pdetail-title', title: item.title }, item.title)),
      // The Task tab has its own Edit and Triage again (D-053), so the head offers them only on the other tabs.
      active !== 'task' ? h('div', { class: 'acts' },
        h('button', { type: 'button', class: 'link', 'data-action': 'edit-task', onclick: () => choose('task') }, 'Edit task'), triageAgain) : null),
    meta.length ? h('div', { class: 'meta pdetail-meta' }, meta) : null,
    body || h('div', { class: 'pdetail-pipeline' },
      signInBannerFor(panelLog(steps, d.log), note),
      nextBanner(key, item, jobs, reload, { pool: opts.pool, running: opts.running, failure: implementFailure(steps), status: c.status, edit: () => choose('task') }),
      stepper(stages, steps && steps.models, (nextState(item, jobs, { pool: opts.pool, running: opts.running, failure: implementFailure(steps), status: c.status }) || {}).reason, item.id, repaint),
      pipelineEmpty(item, steps, jobs),
      questionsBlock(steps && steps.questions, question),
      jobsSection(key, jobsForTask(jobs, item.id), reload),
      runSection(key, item, reload, !!(c && c.byPool)),
      secHead('Result and notes'),
      h('dl', { class: 'facts pdetail-rows' }, h('dt', {}, 'Result'), h('dd', { 'data-row': 'result' }, result), h('dt', {}, 'Note'), h('dd', { 'data-row': 'note' }, note)),
      costBlock(steps && steps.cost),
      (() => { const log = logBlock(panelLog(steps, d.log), { key, taskId: item.id }); return log ? [secHead('Log'), log] : null; })()));
}

export async function render({ view, key, rest, go }) {
  if (rest[0] === 'job' && rest[1]) return renderJob({ view, key, go }, rest[1]);
  const holder = h('div', {}, loading());
  view.append(holder);
  // #/p/<key>/pipeline/running turns the filter on; with no hint the saved choice (default off) applies.
  const filters = { state: '', assignee: '', release: '', label: '', running: initialRunning(rest, key), active: new Set() };
  let selected = taskFromRest(rest);
  const tabState = { tab: tabFromRest(rest) }; // null means "the default for the task"
  let ui = null; // the page elements that survive a refresh, so an open diff frame is never recreated
  let shown = null; // what the detail panel shows now: task id and tab
  let jobs = [];
  const steps = new Map(); // task id -> the stored steps (log, cost, live chips), loaded for the selected task only
  let question = null; // { id, element, stop } of the selected task's open question
  let taskTab = null; // { id, element } of the selected task's Task tab, kept across refreshes
  const dropQuestion = () => { if (question) { question.stop(); question = null; } };
  const loadSteps = async id => {
    try { steps.set(String(id), await get(`${base(key)}/tasks/${encodeURIComponent(id)}/steps`)); return true; }
    catch { return false; }
  };
  const sort = { mode: readSort(key) };
  let colSort = readColumnSort(key); // { key, dir } from a column header, or null for the activity order
  let order = null; // row order; null means "sort on the next load" (page load or a column header)
  const picks = { state: [], step: [], next: [], label: [], owner: [] };
  let query = '';

  const live = liveIndicator({ every: 10, onRefresh: () => load().then(() => live.beat(true), e => { live.beat(false); throw e; }) });
  async function load() {
    const [tasks, runs, inbox, poolStatus] = await Promise.all([get(`${base(key)}/tasks`), get(`${base(key)}/runs`),
      get(`${base(key)}/inbox`).catch(() => null), get(`${base(key)}/pool/status`).catch(() => null), selected ? loadSteps(selected) : null]);
    const poolState = poolStateOf(poolStatus);
    jobs = runs.jobs;
    const running = runningOf(tasks, runs.jobs);
    filters.active = new Set(running.keys());
    // Running rows come first in the activity order: a pool task counts as running, with its slot's stage as the step.
    const activeJobs = new Map();
    for (const e of runs.jobs) {
      const j = e.job;
      if (j.isActive && (!activeJobs.has(String(j.workItemId)) || jobTime(j) > jobTime(activeJobs.get(String(j.workItemId))))) activeJobs.set(String(j.workItemId), j);
    }
    for (const [id, r] of running) if (!activeJobs.has(id)) activeJobs.set(id, { isActive: true, step: r.stage, startedAt: r.since, stepStartedAt: r.since });
    const sortedIds = (colSort ? sortRows(tasks.items, colSort, tasks.cards, running) : sortItems(tasks.items, sort.mode, activeJobs, tasks.cards)).map(i => i.id);
    order = stableOrder(order, sortedIds);
    const resort = () => { order = null; load().catch(e => toast(e.message, true)); };

    if (!tasks.items.length) {
      ui = null; shown = null;
      clear(holder);
      holder.append(h('div', { class: 'bar' }, h('div', { class: 'stats' }), live), h('div', { class: 'card' }, emptyState(
        tasks.localTasks ? 'Add a task and it appears here. Triage it, put it in the pool, and the agent turns it into a draft pull request.' : 'No open work items were found in the tracker.',
        tasks.localTasks ? { label: 'Add your first task', href: link(key, 'tasks') } : { label: 'Check the task source', href: link(key, 'settings') },
        'Nothing in the pipeline yet')));
      return runs;
    }

    const first = !ui;
    const options = filterOptions(tasks.items, tasks.cards, running);
    if (first) {
      const chip = (name, label) => filterChip({ key: name, label, options: options[name], selected: picks[name], onChange: v => { picks[name] = v; paintList(); } });
      const search = h('input', { type: 'search', placeholder: '#id or words in the title', 'aria-label': 'Search the tasks' });
      search.addEventListener('input', () => { query = search.value; paintList(); });
      ui = {
        list: h('div', { class: 'plist', 'data-part': 'pipeline-list' }), detail: h('div', { class: 'stack', 'data-part': 'pipeline-detail' }),
        stats: h('div', { class: 'stats', 'data-part': 'pipeline-stats' }), shown: h('span', { class: 'shown' }), search,
        chips: { state: chip('state', 'State'), step: chip('step', 'Step'), next: chip('next', 'Next'), label: chip('label', 'Label'), owner: chip('owner', 'Owner') },
        head: sortHeader({ columns: TABLE_COLUMNS, sort: colSort || { key: null, dir: 'asc' },
          onSort: next => { colSort = next; saveColumnSort(key, next); resort(); } }),
        layout: null, compact: null,
      };
    } else {
      for (const name of Object.keys(ui.chips)) ui.chips[name].update(options[name]);
    }
    const { list, detail } = ui;
    ui.stats.replaceChildren(...statsOf(tasks.items, tasks.cards, running, Array.isArray(inbox) ? inbox.length : null, runs.stats)
      .map(s => h('span', { class: s.hot && s.n ? 'hot' : null, title: s.title || null }, s.label, h('b', {}, String(s.n)))));
    const close = () => { selected = null; tabState.tab = null; replaceHash(link(key, 'pipeline')); paintList(); paintDetail(true); };
    // force: a person's action. A refresh (not forced) leaves an open diff frame alone, so it keeps its scroll.
    const paintDetail = (force = false) => {
      const sel = selected && tasks.items.find(i => String(i.id) === String(selected));
      const c = sel ? cardOf(tasks, sel) : null;
      if (ui.layout) ui.layout.className = `app-layout ${sel ? 'pipe-split' : 'pipe-wide'}`;
      const tab = sel ? resolveTab(sel, c, tabState.tab, 'pipeline', steps.get(String(sel.id)), jobs) : null;
      if (sel) replaceHash(taskHash(key, sel.id, tab));
      if (!force && tab === 'diff' && shown && shown.id === String(sel.id) && shown.tab === 'diff' && shown.run === sel.lastRun.id) return;
      // The Task tab holds a form: a refresh leaves it alone, so typing and focus stay.
      if (!force && tab === 'task' && shown && shown.id === String(sel.id) && shown.tab === 'task') return;
      shown = sel ? { id: String(sel.id), tab, run: tab === 'diff' ? sel.lastRun.id : null } : null;
      clear(detail);
      requestAnimationFrame(() => keepStickyFit(detail));
      if (sel && !needsAnswer(sel, c)) dropQuestion();
      if (sel && needsAnswer(sel, c) && (!question || question.id !== String(sel.id))) {
        dropQuestion();
        const id = String(sel.id);
        question = { id, element: null, stop: () => {} };
        questionBlock(key, sel, () => load().catch(e => toast(e.message, true))).then(q => {
          if (question && question.id === id) { question = { id, ...q }; paintDetail(true); } else q.stop();
        }).catch(e => toast(e.message, true));
      }
      if (sel && tab === 'task' && (!taskTab || taskTab.id !== String(sel.id))) {
        const id = String(sel.id);
        const holder = h('div', { class: 'stack' }, h('p', { class: 'muted' }, 'Loading the task…'));
        taskTab = { id, element: holder };
        // The Task tab is the Tasks page's own detail (one panel for both pages, D-036).
        import('./tasks.js').then(m => m.renderDetail({ view: clear(holder), key }, id, () => load().catch(() => {}), { inPanel: true }))
          .catch(e => { clear(holder).append(h('div', { class: 'banner bad' }, e.message)); });
      }
      if (sel) detail.append(detailPanel(key, sel, c, tabState, () => paintDetail(true), jobs, load, steps.get(String(sel.id)),
        question && question.id === String(sel.id) ? question.element : null,
        { from: 'pipeline', pool: poolState, running: running.get(String(sel.id)) || null, taskTab: taskTab && taskTab.id === String(sel.id) ? taskTab.element : null, onClose: close }));
      else detail.append(h('p', { class: 'muted pipeline-hint', 'data-part': 'pipeline-hint' }, 'Select a task'));
    };
    const markSelected = () => {
      for (const row of list.kids ? rowsOf(list) : [...list.querySelectorAll('[data-id]')]) {
        const on = String((row.dataset && row.dataset.id) || (row.attrs && row.attrs['data-id'])) === String(selected);
        row.classList.toggle('cur', on);
        row.setAttribute('aria-current', on ? 'true' : 'false');
      }
    };
    const select = item => {
      const id = String(item.id);
      const wasCompact = ui.compact;
      // From the wide table the list turns compact: the clicked task stays where it was on the screen (D-045, D-055).
      const before = rowTop(list, id);
      selected = item.id; tabState.tab = null;
      if (wasCompact) markSelected(); else paintList();
      paintDetail(true);
      requestAnimationFrame(() => {
        const after = rowTop(list, id);
        if (!wasCompact && before !== null && after !== null && typeof globalThis.scrollBy === 'function') globalThis.scrollBy(0, after - before);
        keepStickyFit(detail); placePanel(detail);
      });
      loadSteps(item.id).then(ok => { if (ok && String(selected) === id) paintDetail(true); });
    };
    const paintList = () => {
      const compact = !!selected;
      ui.compact = compact;
      const byId = new Map(tasks.items.map(i => [i.id, i]));
      const f = { ...picks, running: filters.running, q: query };
      const rows = order.map(id => byId.get(id)).filter(i => i && matchesFilters(i, cardOf(tasks, i), f, running));
      ui.shown.textContent = `${rows.length} of ${tasks.items.length}`;
      const now = new Date();
      const built = rows.map(item => {
        const id = String(item.id);
        const opts = { running: running.get(id), selected: String(selected) === id, now, onSelect: () => select(item) };
        return compact ? listItem(key, item, cardOf(tasks, item), opts) : tableRow(key, item, cardOf(tasks, item), opts);
      });
      const empty = rows.length ? null : emptyState(filters.running ? 'Nothing runs right now.' : 'No work item matches these filters.', null, 'Nothing to show');
      list.className = compact ? 'plist panel compact' : 'plist panel';
      clear(list);
      list.append(compact ? h('div', { class: 'list-head' }, h('span', {}, 'Work item'), h('span', {}, 'Last')) : ui.head, ...(compact ? [legendEl(tasks.items.map(i => cardOf(tasks, i)).find(c => c.dots.length)?.dots.map(d => d.step) || [])] : []), ...built, ...(empty ? [empty] : []));
    };
    const clearAll = () => {
      for (const name of Object.keys(picks)) { picks[name] = []; ui.chips[name].choose([]); }
      query = ''; ui.search.value = '';
      if (filters.running) { filters.running = false; saveRunning(key, false); }
      paintList();
      ui.filterBar.replaceWith(ui.filterBar = filtersRow());
    };
    const filtersRow = () => h('div', { class: 'filters pipeline-filters', role: 'group', 'aria-label': 'Filters' },
      ui.chips.state, ui.chips.step, ui.chips.next, ui.chips.label, ui.chips.owner,
      runningToggle(key, filters, paintList),
      h('button', { type: 'button', class: 'link', 'data-action': 'clear-filters', onclick: clearAll }, 'Clear'),
      h('label', { class: 'search' }, svgIcon('M11 11l3 3M7 12A5 5 0 1 0 7 2a5 5 0 0 0 0 10z', 13, 16), ui.search), ui.shown);
    paintList();
    paintDetail();
    if (first) {
      const filterBar = filtersRow();
      ui.filterBar = filterBar;
      ui.layout = h('div', { class: 'app-layout', 'data-page': 'pipeline' },
        h('div', { class: 'app-left' }, list), h('div', { class: 'app-right open' }, detail));
      ui.layout.className = `app-layout ${selected ? 'pipe-split' : 'pipe-wide'}`;
      clear(holder);
      holder.append(h('div', { class: 'bar', 'data-part': 'pipeline-bar' }, ui.stats, live),
        h('div', { class: 'pipeline-page' }, filterBar, ui.layout));
    }
    keepStickyFit(detail);
    return runs;
  }

  // One read now, then every 10 s while the tab is visible; the selection, the open tab and the scroll stay.
  await load().then(() => live.beat(true), e => { live.beat(false); throw e; });
  live.start();
  return () => { live.stop(); dropQuestion(); };
}

/** The table's columns (D-055): the design's widths are set in app.css on .plist rows and the header. */
export const TABLE_COLUMNS = [
  { key: 'item', text: 'Work item' }, { key: 'next', text: 'Next' }, { key: 'steps', text: 'Autopilot steps' },
  { key: 'cost', text: 'Cost', align: 'end' }, { key: 'last', text: 'Last', align: 'end' },
];

const colSortKey = key => `autopilot.pipeline.columns.${key}`;
/** The column sort a person chose last for the project, or null (the activity order). A bad value gives null. */
export function readColumnSort(key, storage = store()) {
  try {
    const v = JSON.parse((storage && storage.getItem(colSortKey(key))) || 'null');
    return v && TABLE_COLUMNS.some(c => c.key === v.key) && (v.dir === 'asc' || v.dir === 'desc') ? { key: v.key, dir: v.dir } : null;
  } catch { return null; }
}
export function saveColumnSort(key, value, storage = store()) {
  try { if (storage) storage.setItem(colSortKey(key), JSON.stringify(value)); } catch { /* not remembered */ }
}

const rowsOf = list => (list.kids || []).filter(k => k && k.attrs && k.attrs['data-id'] !== undefined);
function rowTop(list, id) {
  const row = list.querySelector ? list.querySelector(`[data-id="${globalThis.CSS && globalThis.CSS.escape ? globalThis.CSS.escape(id) : id}"]`) : null;
  return row && typeof row.getBoundingClientRect === 'function' ? row.getBoundingClientRect().top : null;
}

/** True when a job's message says the account hit its usage limit (the phrases of UsageLimit in the core). */
export const isUsageLimitText = text => /usage limit|limit will reset|hit your\s+(?:[\w-]+\s+){0,2}limit/i.test(text || '');

// ---- one job, live ----
async function renderJob({ view, key }, id) {
  const holder = h('div', {}, loading());
  view.append(holder);
  let timer = null;
  async function load() {
    const data = await get(`${base(key)}/jobs/${encodeURIComponent(id)}`);
    const job = data.job;
    clear(holder);
    const steps = [
      ['Picked up', 'done', job.startedAt ? `started ${ago(job.startedAt)}` : 'queued'],
      ['Implement', job.isActive && !/gate|build|test|pr/i.test(job.step || '') ? 'active' : 'done', job.step || job.status],
      ['Build, tests and gate', /gate|build|test/i.test(job.step || '') ? 'active' : (job.isActive ? 'pending' : 'done'), ''],
      ['Draft PR', job.status === 'succeeded' ? 'done' : 'pending', ''],
    ];
    if (job.status === 'failed' && isUsageLimitText(job.message)) steps.push(['Paused: usage limit', 'wait', job.message]);
    else if (job.status === 'failed' || job.status === 'cancelled') steps.push([job.status === 'failed' ? 'Failed' : 'Cancelled', 'fail', job.message || '']);
    holder.append(
      h('p', { class: 'crumbs' }, h('a', { href: link(key, 'pipeline') }, 'Pipeline'), ' / task #', job.workItemId),
      h('div', { class: 'page-head' }, h('div', {}, h('h1', {}, `Task #${job.workItemId}`),
        h('p', {}, `Job ${job.id}, ${job.isActive ? 'running for ' + duration(Date.now() - new Date(job.startedAt || job.createdAt)) : String(job.status).toLowerCase()}`)),
      job.isActive ? h('button', { type: 'button', class: 'danger', onclick: ev => stop(ev.currentTarget, key, job, load) }, 'Stop') : null),
      h('div', { class: 'split' },
        h('section', { class: 'card' }, h('h2', {}, 'Steps'), timeline(steps)),
        h('section', { class: 'card' }, h('h2', {}, 'Latest output'), data.logTail ? h('pre', { class: 'logtail' }, data.logTail) : h('p', { class: 'muted' }, 'No output yet.'))));
    return job;
  }
  let job;
  try { job = await load(); } catch (e) { clear(holder).append(h('div', { class: 'banner bad' }, e.message)); return; }
  if (job.isActive) timer = setInterval(() => load().catch(() => {}), 3000);
  return () => { if (timer) clearInterval(timer); };
}

export async function stop(button, key, job, reload) {
  const ok = await ask({ title: `Stop job ${job.id}?`, danger: true, confirm: 'Stop this job',
    body: [h('p', {}, `This stops only the run for task #${job.workItemId}. Other jobs and the pool are not touched.`)] });
  if (!ok) return;
  await busy(button, async () => {
    try { await post(`${base(key)}/jobs/${encodeURIComponent(job.id)}/stop`); toast('Stopped.'); await reload(); } catch (e) { toast(e.message, true); }
  });
}

const ICON = { done: '✓', fail: '✕', active: '●', wait: '!', pending: '' };
/** steps: [name, status (done|fail|active|wait|pending), detail, duration text?] */
export function timeline(steps) {
  return h('ol', { class: 'timeline' }, steps.map(([name, status, detail, dur]) =>
    h('li', { class: `tl ${status}` }, h('span', { class: 'ico', 'aria-hidden': 'true' }, ICON[status] || ''),
      h('div', {}, h('div', { class: 'name' }, name, dur ? h('span', { class: 'dur' }, dur) : null, h('span', { class: 'sr-only' }, ` (${status})`)),
        detail ? h('div', { class: 'detail' }, detail) : null))));
}
