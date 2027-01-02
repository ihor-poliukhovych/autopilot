import { get, post } from './api.js';
import { releaseUrl } from './release.js';
import { ensureStepRegistry, stepIdOf } from './stepnames.js';
import { h, clear, toast, badge, ago, emptyState, loading, busy, ask, keepStickyFit, liveIndicator, mountLive, svgIcon, ratingsLine, stopRoute } from './dom.js';
import { closeDetails, detailSlots, detailsDialog, openDetails } from './taskdetails.js';
import { filterChip, sortHeader } from './ui.js';

// The sign-in helpers load on demand: only a task whose run failed with "Not logged in" needs them.
// The one test for "not signed in" text lives in claudeaccount.js; the slot fills once it has loaded.
export function signInBannerFor(groups, note) {
  const slot = h('div', { 'data-part': 'not-signed-in' });
  const ready = import('./claudeaccount.js').then(m => {
    const message = m.signInMessageFor(groups, note);
    if (message) slot.append(m.notSignedInBanner(message));
    // The banner is a hint only: if the helper module does not load, the slot stays empty and the run error is still shown.
  }).catch(() => {});
  slot.ready = ready;
  return slot;
}
import { questionsSection, gateRow, gateChecks, resultRows } from './taskquestions.js';
import { nextStep, barFacts, barModel, prUrlOf, requestEdit, queuePlace, triageSettled } from './nextbar.js';
import { tableRow, listItem, statsOf, filterOptions, matchesFilters, sortRows, quietCard } from './pipeline-list.js';

const base = key => `/projects/${encodeURIComponent(key)}`;
const link = (key, path) => `#/p/${encodeURIComponent(key)}/${path}`;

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
 * A panel just opened shows at the top of its column (D-083). When that top is above the screen (a task picked far down
 * a long list), the page scrolls up so the panel is seen from its first line; otherwise nothing moves.
 */
export function revealPanel(panel, gap = 16) {
  if (!panel || typeof panel.getBoundingClientRect !== 'function' || typeof globalThis.scrollBy !== 'function') return;
  const top = panel.getBoundingClientRect().top;
  if (top < 0) globalThis.scrollBy(0, Math.round(top - gap));
}

/**
 * The tasks that run now, by id: the pool's running slots (with their stage and since when) and active background jobs
 * (D-044). "Running only" and the running rows use it, so a task the pool works on counts as running.
 */
export function runningOf(tasks, jobs = []) {
  const out = new Map();
  const items = new Map(((tasks && tasks.items) || []).map(i => [String(i.id), i]));
  for (const [id, r] of Object.entries((tasks && tasks.poolRunning) || {})) {
    out.set(String(id), { stage: (r && r.stage) || 'running', since: r && r.since, stepSince: r && r.stageSince, attempt: r && r.attempt, pool: true });
  }
  for (const e of jobs || []) {
    const j = e && e.job;
    // A triage job whose verdict is already stored no longer runs for the page (it only writes to the tracker and cleans up).
    if (j && j.isActive && !out.has(String(j.workItemId)) && !triageSettled(items.get(String(j.workItemId)), j)) {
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
  const btn = h('button', { type: 'button', class: 'bt pf-running', 'data-filter': 'running' }, 'Running only');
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

// ---- the State filter ----
const stateKey = key => `autopilot.pipeline.state.${key}`;

/** The State choice saved for a project; none, or a broken value, gives the default: open. An empty list is All. */
export function readState(key, storage = store()) {
  try {
    const v = JSON.parse((storage && storage.getItem(stateKey(key))) || 'null');
    return Array.isArray(v) && v.every(x => typeof x === 'string') ? v : ['open'];
  } catch { return ['open']; }
}

export function saveState(key, value, storage = store()) {
  try { if (storage) storage.setItem(stateKey(key), JSON.stringify(value)); } catch { /* storage unavailable: the choice is just not remembered */ }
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

const CLOSED = 'closed';
const NO_OPEN_TASKS = 'No open tasks. Choose State closed or All to see finished ones.';

/** The open read with the closed items of the State filter after it; the open cards win over a closed one of the same id. */
export function withClosed(open, closed) {
  if (!closed || !closed.items.length) return open;
  const known = new Set(open.items.map(i => String(i.id)));
  const extra = closed.items.filter(i => !known.has(String(i.id)));
  return { ...open, items: [...open.items, ...extra], cards: { ...(closed.cards || {}), ...(open.cards || {}) } };
}

/**
 * The closed tasks read so far for one search term ('' is the plain list). The server gives them a page at a time, most
 * recently closed first; an item once read stays, so a task that closes later does not push one off the page.
 */
export const closedStore = (q = '') => ({ q, page: 1, size: 0, total: 0, items: new Map(), cards: {} });

export function addClosed(store, read) {
  store.total = read.total || 0;
  store.size = read.pageSize || store.size;
  for (const i of read.items) store.items.set(String(i.id), i);
  Object.assign(store.cards, read.cards || {});
  return store;
}

export const hasMoreClosed = store => store.page * store.size < store.total;

/** A closed task has no Task tab (its form edits the task): the panel opens on Pipeline instead. */
export const readOnlyTab = (readOnly, tab) => (readOnly && tab === 'task' ? 'progress' : tab);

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
  const live = new Map(((steps && steps.stages) || []).map(s => [s.id || stepIdOf(s.step), s]));
  return stages.map(s => {
    const l = live.get(s.id || stepIdOf(s.step));
    return l ? { ...s, state: l.state || s.state, subSteps: l.subSteps || [], by: l.by || null, model: l.model || null, runFailed: !!l.runFailed, mcp: l.mcp || null } : s;
  });
}

/** Each stage and chip with its state: two reads with the same text draw the same step line. */
export function stepsSignature(steps) {
  return JSON.stringify(((steps && steps.stages) || []).map(s => [s.id || s.step, s.state, s.by || null, s.model || null, !!s.runFailed, (s.mcp || []).map(m => m.text), (s.subSteps || []).map(c => [c.name, c.state, c.round, c.group, c.verdict, c.label, c.model, c.by, c.href, (c.mcp || []).map(m => m.text)])]));
}

/**
 * A Triage step that asked a person a question waits for that person; nothing failed. Its node is the amber "needs a
 * person" one, not the red problem one. A triage that failed to run (the step says runFailed, or a chip of it is a problem) stays red.
 */
export function triageWaitStages(stages, item, c) {
  if (!needsAnswer(item, c)) return stages;
  return stages.map(s => (s.id === 'intake' && s.state === 'problem' && !s.runFailed && !(s.subSteps || []).some(x => x.state === 'problem') ? { ...s, person: true } : s));
}

const CHIP_LABEL = { off: 'not run', waiting: 'waits for a person', current: 'running', problem: 'problem', paused: 'paused', done: 'done', pending: 'pending', skipped: 'skipped', stopped: 'stopped' };

/** The five status words of a step (the strip uses the same ones); a usage-limit pause keeps its own text. */
const STAGE_WORD = { done: 'passed', current: 'running', pending: 'waiting', skipped: 'skipped', problem: 'failed', paused: 'paused: usage limit', stopped: 'stopped' };
const stageWord = s => (s.person ? 'needs a person' : STAGE_WORD[s.state] || s.state);

/** A model id as people say it: "claude-opus-5-5" becomes "Opus 5.5"; other ids stay as they are, none is "default model". */
export function shortModel(id) {
  if (!id) return 'default model';
  const m = /^claude-([a-z]+)-(\d+)(?:-(\d+))?/i.exec(id);
  return m ? `${m[1][0].toUpperCase()}${m[1].slice(1)} ${m[2]}${m[3] ? '.' + m[3] : ''}` : id;
}

/**
 * What a chip says: its label when the server gives one ("Review: 2 findings"), else its name without the attempt suffix.
 * Who did it is the badge, not words (ADR 0158).
 */
export function chipText(x) {
  return x.label || x.base || baseName(x.name);
}

// The badge of a sub-step: who did it. A model family has its own colour; code is grey and a person amber.
const BADGE_CLASSES = ['opus', 'sonnet', 'code', 'human'];

/** The outlined badge at the right end of a chip ("OPUS", "CODE", "HUMAN"), or null when the stored run does not say who. */
export function whoBadge(by, model = null) {
  if (!by) return null;
  const kind = BADGE_CLASSES.includes(by) ? by : 'other';
  const title = by === 'code' ? 'Done by code' : by === 'human' ? 'Done by a person' : `Model ${model ? shortModel(model) : by}`;
  return h('span', { class: `who ${kind}`, 'data-part': 'who', title }, by.toUpperCase());
}

/**
 * The icons of the project MCP servers a step called (ADR 0283): the server's image, or the first letter of its title in a round.
 * The tooltip and the screen-reader text are the server's `text`: title, allowed calls, denied calls and tool names. Null when none.
 */
export function mcpBadges(list) {
  if (!Array.isArray(list) || !list.length) return null;
  return h('span', { class: 'mcp-badges', 'data-part': 'mcp' }, list.map(m => h('span', { class: 'mcp-badge', 'data-server': m.server, title: m.text, role: 'img', 'aria-label': m.text },
    m.iconUrl ? h('img', { src: m.iconUrl, alt: '', 'aria-hidden': 'true', loading: 'lazy' }) : h('span', { class: 'mcp-letter', 'aria-hidden': 'true' }, m.letter),
    h('span', { class: 'mcp-count', 'aria-hidden': 'true' }, String(m.calls)))));
}

// The step whose sub-steps are grouped by attempt, by id: the ids are the Core registry's.
const BUILD_ID = 'build';
// The steps whose chips can fail an attempt: Build, then the Gate (id approve), each on its own chips.
const ATTEMPT_IDS = [BUILD_ID, 'approve'];

/**
 * What runs now, from the live stages: { name, since, chip }. The running chip with its own start time, else the step that is
 * current (no time is known then); null when no step is current. Verify waits for a person.
 */
export function currentStep(steps) {
  const stages = ((steps && steps.stages) || []).filter(s => s.id !== 'verify');
  for (const s of stages) {
    const x = (s.subSteps || []).find(c => c.state === 'current');
    if (x) return { name: x.name === 'Draft PR' && x.label === 'PR' ? 'PR' : baseName(x.name), since: x.since || null, chip: true };
  }
  const stage = stages.find(s => s.state === 'current');
  return stage ? { name: stage.step, since: null, chip: false } : null;
}

/**
 * Where the last attempt failed, from the live stages: the Build or Gate chip whose latest state is a problem, and how
 * many attempts Build has had. Null when nothing failed, or a step is running or the failed step was run again and passed.
 */
export function implementFailure(steps) {
  const stages = (steps && steps.stages) || [];
  if (!stages.some(s => s.id === BUILD_ID)) return null;
  // Only the last attempt counts: an earlier one was followed by a new attempt, and a timed-out gate is paused, not a problem.
  const groupsOf = id => attemptGroups((stages.find(s => s.id === id) || {}).subSteps);
  const build = groupsOf(BUILD_ID);
  const current = build.length ? build[build.length - 1].attempt : 1;
  // A step an earlier attempt reached but the last one has not yet does not count.
  const lastChips = id => { const g = groupsOf(id); return g.length && g[g.length - 1].attempt >= current ? g[g.length - 1].chips : []; };
  const chips = ATTEMPT_IDS.flatMap(lastChips);
  if (chips.some(x => x.state === 'current')) return null;
  const bad = chips.find(x => x.state === 'problem');
  return bad ? { at: bad.base, attempts: build.length } : null;
}

/** 'running', 'paused' or 'stopped' from the pool status API; null when it is unknown (no banner is guessed from nothing). */
export function poolStateOf(status) {
  if (!status) return null;
  if (status.pause) return 'paused';
  return (status.status === 'Running' || status.busy === true) ? 'running' : 'stopped';
}

/**
 * The pipeline of the task page (design frame 7): step names above, big circles on one line, and under each step an
 * always-open list of its sub-steps as small pills: done is bold with a green dot, not run grey and hollow, running a
 * green pill, failed a red pill, paused (usage limit, gate timeout) amber. The times are only in the tooltips. A stage
 * that ran more than one attempt groups its pills under a small header per attempt; only the last one is open.
 */
/**
 * A stage's sub-steps as drawn: a skipped pill next to a pill of the same name that ran is dropped, and a stage whose sub-steps
 * all ran (done, none pending, running or failed) is done even when its data still says pending.
 */
export function tidyStage(s) {
  const subs = s.subSteps || [];
  const ran = new Set(subs.filter(x => x.state !== 'off').map(x => baseName(x.name)));
  const kept = subs.filter(x => x.state !== 'off' || !ran.has(baseName(x.name)));
  const shown = kept.filter(x => x.state !== 'off');
  const allDone = shown.length > 0 && shown.every(x => x.state === 'done');
  return { ...s, subSteps: kept, state: allDone && s.state === 'pending' ? 'done' : s.state };
}

function stepper(allStages, ctx = null, visible = null) {
  // Only the stages the project's pipeline runs are drawn: the server's visible list when it sends one, else every stage that is not marked hidden.
  const stages = allStages.map(tidyStage).filter(s => !s.hidden && (!Array.isArray(visible) || !s.id || visible.includes(s.id)));
  let viewer = null;
  let openChip = null;
  // A sub-step with a log folder opens the log viewer under the stepper; a second click closes it.
  const toggleLog = async (x, li) => {
    const was = openChip;
    if (viewer) { viewer.remove(); viewer = null; openChip.setAttribute('aria-expanded', 'false'); openChip = null; }
    if (was === li) return;
    const { logViewer } = await import('./logviewer.js');
    viewer = logViewer({ key: ctx.key, taskId: ctx.taskId, dir: x.logDir, title: x.base, time: x.time });
    ol.after(viewer);
    openChip = li;
    li.setAttribute('aria-expanded', 'true');
  };
  const ol = h('ol', { class: 'stepper', 'data-mid': Math.min(Math.max(stages.length - 2, 1), 7), 'aria-label': 'Pipeline stages' }, stages.map(s => {
    // Build is grouped by attempt (owner, 6 Dec); the Gate shows the last attempt's chips as one plain list, the other steps
    // their chips as they are. Within an attempt, a review that ran more than once is grouped by round (ADR 0158).
    const groups = s.id === BUILD_ID ? attemptGroups(s.subSteps)
      : ATTEMPT_IDS.includes(s.id) ? attemptGroups(s.subSteps).slice(-1).map(g => ({ ...g, attempt: 1 }))
        : [{ attempt: 1, chips: (s.subSteps || []).map(x => ({ ...x, base: baseName(x.name) })) }];
    const chip = x => {
      const state = x.state || 'pending';
      const time = x.time || (state === 'current' && x.since ? elapsed(x.since) : '');
      const shown = chipText(x);
      const said = x.hint
        ? `${shown}: ${x.hint}${/[.!?]$/.test(x.hint) ? '' : '.'}${time ? ' ' + time : ''}`
        : `${x.label || x.name}${time ? ' ' + time : ''}${x.note ? ' · ' + x.note : ''}`;
      // A check of the Gate lists the rules of docs/GATE.md it covers.
      const title = said + (x.model ? ` (${x.model})` : '') + (x.rules ? `\nRules: ${x.rules}` : '');
      // A chip that waits for a person is amber and says so in words.
      const canOpen = !!(x.logDir && ctx && ctx.key);
      const words = x.hint && x.note ? `${shown} · ${x.note}` : shown;
      const li = h('li', { class: `sub ${state}${state === 'current' ? ' pulse' : ''}${canOpen ? ' has-log' : ''}`, title,
          'data-attempt': groups.length > 1 ? x.attempt : null,
          role: canOpen ? 'button' : null, tabindex: canOpen ? '0' : null, 'aria-expanded': canOpen ? 'false' : null,
          onclick: canOpen ? () => toggleLog(x, li) : null,
          onkeydown: canOpen ? e => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); toggleLog(x, li); } } : null },
        h('span', { class: 'sdot', 'aria-hidden': 'true' }),
        h('span', { class: 'sname' }, x.href
          ? h('a', { href: x.href, target: '_blank', rel: 'noopener', 'data-action': 'open-pr', onclick: e => e.stopPropagation() }, words)
          : words, state === 'stopped' ? ' · Stopped' : null),
        whoBadge(x.by, x.model),
        mcpBadges(x.mcp),
        h('span', { class: 'sr-only' }, ` (${x.person ? 'needs a person' : CHIP_LABEL[state] || state})`));
      return li;
    };
    // A group of chips under a head that folds it: the arrow in the place of the dot, the colour of how it ended. Only the
    // latest group of a list is open; an older one is one line that a click opens.
    const fold = (part, text, state, title, folded, pills) => {
      const chevron = h('span', { class: 'attempt-chevron', 'aria-hidden': 'true' }, folded ? '▸' : '▾');
      const body = h('ul', { class: 'substeps-group', hidden: folded }, pills);
      const head = h('button', { type: 'button', class: `attempt-head ${state}`, 'aria-expanded': String(!folded), title,
        onclick: () => {
          const open = head.getAttribute('aria-expanded') !== 'true';
          head.setAttribute('aria-expanded', String(open));
          chevron.textContent = open ? '▾' : '▸';
          if (open) body.removeAttribute('hidden'); else body.setAttribute('hidden', '');
        } },
        chevron, h('span', { class: 'attempt-text' }, text),
        h('span', { class: 'sr-only' }, ` (${CHIP_LABEL[state] || state})`));
      return h('li', { class: 'attempt', 'data-part': part }, head, body);
    };
    const withRounds = chips => roundParts(chips).map((p, i, all) => {
      if (p.round === null) return p.chips.map(chip);
      const latest = !all.slice(i + 1).some(q => q.round !== null);
      return fold('round', p.verdict && !latest ? `Round ${p.round} · ${p.verdict}` : `Round ${p.round}`,
        p.state, p.verdict, !latest, p.chips.map(chip));
    }).flat();
    const items = groups.length > 1
      ? groups.map((g, i) => fold('attempt', `Attempt ${g.attempt}`, g.state, g.reason || null, i < groups.length - 1, withRounds(g.chips)))
      : (groups[0] ? withRounds(groups[0].chips) : []);
    const list = items.length ? h('ul', { class: 'substeps', 'data-part': 'sub-steps' }, items) : null;
    // The node is "Step · status" with one of the five words. A step that waits for a person is the amber node, unless a
    // sub-step already says who it waits for (the amber ring of "PR review"): the node then stays the current one.
    const word = stageWord(s);
    const ringed = (s.subSteps || []).some(x => x.state === 'waiting');
    return h('li', { class: `stage ${s.person && !ringed ? 'paused' : s.state}`, 'data-stage': s.step, 'data-id': s.id || null },
      h('span', { class: 'node', title: `${s.step} · ${word}` }, h('span', { class: 'sr-only' }, `${s.step} · ${word}`)),
      h('div', { class: 'stage-name' }, s.step, whoBadge(s.by, s.model), mcpBadges(s.mcp)),
      // No text between the step and its sub-steps: it would push them out of line with the other steps. The bar above says the reason.
      list);
  }));
  return ol;
}

/**
 * The chips of one attempt cut into the parts the page draws: the chips of a review round (the server gives them a `group`,
 * only when the review ran more than once) as one part with its verdict and how it ended, the rest as plain parts, in order.
 */
export function roundParts(chips) {
  const parts = [];
  for (const x of chips || []) {
    const round = Number.isInteger(x.group) ? x.group : null;
    let part = parts[parts.length - 1];
    if (!part || part.round !== round) parts.push(part = { round, chips: [], verdict: null, state: 'done' });
    part.chips.push(x);
    if (x.verdict) part.verdict = x.verdict;
  }
  for (const p of parts) {
    const has = state => p.chips.some(x => x.state === state);
    p.state = has('current') ? 'current' : has('problem') ? 'problem' : has('paused') ? 'paused' : has('stopped') ? 'stopped' : 'done';
  }
  return parts;
}

const ATTEMPT_SUFFIX = /^(.*?)\s*\(attempt (\d+)\)$/;
/** A chip name without its attempt suffix: "Gate" for "Gate (attempt 2)". */
const baseName = name => { const m = ATTEMPT_SUFFIX.exec(name || ''); return m ? m[1] : name; };

/**
 * The sub-steps of Build by attempt (owner, 6 Dec): one group per attempt, in order. The server numbers each Build
 * chip's attempt (`attempt`: a new pool run or a new attempt within one); without it the name says ("Gate
 * (attempt 2)"), and a chip with neither belongs to the attempt before it. Within an attempt the chips keep the order
 * they ran in and each sub-step is one chip in the place of the first, with the state and time of the latest, so a
 * retry that passed turns the red chip green; pending chips come last. A group that is not the last says in a few words
 * why it ended: the note of its last failed or paused chip (a gate timeout), or which chip failed or paused.
 */
export function attemptGroups(subSteps) {
  const groups = [];
  let current = 1;
  for (const x of subSteps || []) {
    const m = ATTEMPT_SUFFIX.exec(x.name || '');
    const base = m ? m[1] : x.name;
    const at = Number.isInteger(x.attempt) ? x.attempt : m ? Number(m[2]) : null;
    if (at !== null) current = Math.max(current, at);
    let g = groups[groups.length - 1];
    if (!g || g.attempt !== current) groups.push(g = { attempt: current, byBase: new Map() });
    // A chip with a label of its own (a fix round) or of another review round is a sub-step of its own, not a repeat.
    g.byBase.set([base, x.label || '', Number.isInteger(x.group) ? x.group : ''].join('\u0000'), { ...x, base, attempt: current });
  }
  return groups.map((g, i) => {
    const all = [...g.byBase.values()];
    const chips = [...all.filter(x => x.state !== 'pending'), ...all.filter(x => x.state === 'pending')];
    const stop = i < groups.length - 1 ? [...chips].reverse().find(x => x.state === 'problem' || x.state === 'paused') : null;
    const what = stop ? stop.base.toLowerCase() : '';
    const reason = !stop ? null : stop.note || (stop.state === 'paused' ? `${what} paused by a usage limit` : `${what} failed`);
    const last = i === groups.length - 1;
    const fail = [...chips].reverse().find(x => x.state === 'problem' || x.state === 'paused');
    const state = last && chips.some(x => x.state === 'current') ? 'current' : stop ? stop.state
      : last && fail ? fail.state : last && chips.some(x => x.state === 'stopped') ? 'stopped' : chips.every(x => x.state === 'pending') ? 'pending' : 'done';
    return { attempt: g.attempt, chips, reason, state };
  });
}

/**
 * The "Open log" link of a step: only for a step with a log folder (`line.logDir`), null otherwise. It opens
 * the viewer (logviewer.js, loaded on the first click) under the step's row; a second click closes it.
 */
export function openLogLink(line, ctx, row) {
  if (!line || !line.logDir || !ctx || !ctx.key) return null;
  let viewer = null;
  // A failed or stopped step gets a visible red-outlined button next to its reason; the others a quiet text button.
  const button = h('button', { type: 'button', class: line.problem ? 'bt dz open-log prominent' : 'bt g open-log', 'data-action': 'open-log', 'aria-expanded': 'false',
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
 * The log by step (design frame 9): one block per step, always open: the step name and its time span, a bar on the left
 * and a dark monospace block with one line per event (time, who, step, event, detail). Null when there is no data.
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
      return h('section', { class: `slog log-group ${track}${problem ? ' has-problem' : ''}`, 'data-stage': g.stage },
        h('h5', { class: 'log-heading' }, g.stage, range ? h('span', {}, ` ${range}`) : null),
        h('div', { class: 'log' }, foldPassed(g.lines).map(part => (part.fold ? foldRow(part.fold, drawLine) : drawLine(part.line)))));
    }));

  function drawLine(l) {
    const state = l.state === 'paused' ? 's-hold' : l.problem ? 's-wait' : PASSED.test(l.state || '') ? 's-ok' : '';
    const cell = (x, c) => h('span', { class: c, title: x || null }, x || '');
    let row = null;
    const openLog = openLogLink(l, ctx, () => row);
    row = h('div', { class: `log-line${l.problem ? ' problem' : ''}${l.state === 'running' ? ' running' : ''}${l.state === 'paused' ? ' paused' : ''}` },
      l.problem ? h('span', { class: 'sr-only' }, 'Problem: ') : null,
      h('span', { class: 'lt', title: l.time || null }, clockOf(l.time)), ' ', cell(l.actor, 'la'), ' ', cell(l.step, 'ls'), ' ', cell(l.state, `lst ${state}`.trim() + (l.state ? ` pill ${state === 's-ok' ? 'ok' : state === 's-wait' ? 'bad' : state === 's-hold' ? 'warn' : ''}`.trimEnd() : '')), ' ',
      h('span', { class: 'lm' }, l.message || '', l.href ? [' ', h('a', { href: l.href, target: '_blank', rel: 'noopener' }, 'link ↗')] : null, openLog ? [' ', openLog] : null));
    return row;
  }
}

/** A success state of a log line (the same words as the green `s-ok` state cell). Anything else is never folded. */
const PASSED = /^(done|passed|merged|answered|created|succeeded|ok)$/i;

/**
 * Splits the lines of one stage into parts, in time order: each run of consecutive lines with a success state
 * is one `{ fold: [lines] }`; every other line (failed, denied, paused, question, running, no state, unknown state) is a
 * `{ line }` of its own, so it is never hidden and it ends the run before it.
 */
export function foldPassed(lines) {
  const parts = [];
  for (const l of lines) {
    const passed = !l.problem && PASSED.test(l.state || '');
    const lastPart = parts[parts.length - 1];
    if (passed && lastPart && lastPart.fold) lastPart.fold.push(l);
    else parts.push(passed ? { fold: [l] } : { line: l });
  }
  return parts;
}

/**
 * The fold row of a run of passed lines: a real button, "▸ N passed · steps" with the time span; pressing it shows the lines
 * under it ("▾ Hide N passed"), pressing again folds them. The choice is not stored: each render starts folded.
 */
function foldRow(lines, drawLine) {
  const n = lines.length;
  const names = [...new Set(lines.map(l => l.actor).filter(Boolean))].join(', ');
  const from = clockOf(lines[0].time);
  const to = clockOf(lines[n - 1].time);
  const span = from && to && from !== to ? `${from} – ${to}` : from || to;
  const body = h('div', { class: 'log-fold-body', hidden: true }, lines.map(drawLine));
  const chev = h('span', { class: 'chev', 'aria-hidden': 'true' }, '▸');
  const closed = h('span', {}, h('span', { class: 'ok' }, `${n} passed`), names ? ` · ${names}` : null);
  const opened = h('span', { hidden: true }, `Hide ${n} passed`);
  const button = h('button', { type: 'button', class: 'log-fold', 'aria-expanded': 'false', 'data-action': 'log-fold' }, chev, closed, opened, span ? h('span', { class: 'span' }, span) : null);
  const show = (el, on) => { if (on) el.removeAttribute('hidden'); else el.setAttribute('hidden', ''); };
  button.addEventListener('click', () => {
    const open = button.getAttribute('aria-expanded') !== 'true';
    button.setAttribute('aria-expanded', String(open));
    chev.textContent = open ? '▾' : '▸';
    show(body, open); show(opened, open); show(closed, !open);
  });
  return h('div', { class: 'log-fold-group' }, button, body);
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

/**
 * The Cost block (design frame 9): the total in the title ("Cost $1.47 at API prices") and one row per run: name, when, price
 * on the right. The token sums are one muted line under the rows. Null when nothing ran yet.
 */
export function costBlock(cost) {
  if (!cost || !(cost.rows || []).length) return null;
  return h('section', { class: 'pdetail-cost', 'data-part': 'cost', 'aria-label': 'Cost' },
    secHead('Cost', h('span', { class: 'c' }, h('b', { class: 'mono', 'data-row': 'cost-total' }, cost.total), ' at API prices')),
    h('div', { class: 'costs' }, cost.rows.map(r => h('div', { class: 'crow', 'data-row': 'cost-run',
      title: `${fmt(r.inputTokens)} in · ${fmt(r.outputTokens)} out · ${fmt((r.cacheReadTokens || 0) + (r.cacheCreationTokens || 0))} cache` },
      h('span', { class: 'nm' }, r.name),
      h('span', { class: 'd mono', title: r.startedAt || null }, dayOf(r.startedAt)),
      h('span', { class: 'n mono' }, r.amount)))),
    h('p', { class: 'muted small' }, `${fmt(cost.inputTokens)} in · ${fmt(cost.outputTokens)} out · ${fmt(cost.cacheTokens)} cache tokens`,
      cost.runsWithoutCost ? ` · ${cost.runsWithoutCost} run${cost.runsWithoutCost === 1 ? '' : 's'} without a cost (n/a)` : '',
      cost.note ? ` · ${cost.note}` : ''),
    tokensBlock(cost));
}

/**
 * Gate steps that took over twice the median of the project's earlier runs: the step, its time against the
 * median, and the machine's load at that moment on hover. Null when there is none.
 */
export function slowStepsBlock(slow) {
  if (!slow || !slow.length) return null;
  return h('section', { class: 'pdetail-slow', 'data-part': 'slow-steps', 'aria-label': 'Slow gate steps' },
    secHead('Slow gate steps'),
    h('ul', { class: 'slow-steps' }, slow.map(s => h('li', { 'data-row': 'slow-step', title: s.machine || null },
      `${s.step}: ${s.time} (median ${s.median})`))));
}

/**
 * The token total of the task and of each slice of its plan. A step that reported no usage reads "unknown" and adds
 * nothing; a total that misses such a step says "incomplete". Context is the size the agent CLI reported, else "unknown".
 */
function tokensBlock(cost) {
  if (!cost.tokens) return null;
  const slices = cost.slices || [];
  return h('div', { class: 'muted small', 'data-part': 'tokens' },
    h('p', { 'data-row': 'tokens-total' }, `Tokens (task total): ${cost.tokens}`),
    slices.map(s => h('p', { 'data-row': 'tokens-slice' }, `${s.label}: ${s.tokens} · context ${s.context}`)),
    (cost.rows || []).some(r => r.tokens)
      ? h('ul', { class: 'tokens-steps' }, cost.rows.filter(r => r.tokens).map(r =>
        h('li', { 'data-row': 'tokens-step' }, `${r.name}${r.slice ? ` (slice ${r.slice})` : ''}: ${r.tokens} · context ${r.context || 'unknown'}`)))
      : null);
}

/**
 * The empty state of the Pipeline tab: one line for a task with no step, no run, no job and no cost yet; null otherwise.
 */
export function pipelineEmpty(item, steps, jobs, closed = false) {
  const hasLog = ((steps && steps.log) || []).some(g => g.lines && g.lines.length);
  const hasCost = !!(steps && steps.cost && (steps.cost.rows || []).length);
  if (hasLog || hasCost || (item && item.lastRun) || jobsForTask(jobs, item && item.id).length) return null;
  return h('p', { class: 'pdetail-empty', 'data-part': 'pipeline-empty' }, closed ? NO_RUN_CLOSED : NO_PIPELINE);
}

const NO_PIPELINE = 'No run yet. Triage this task or add it to the pool to start one.';
const NO_DIFF = 'No run yet, so there is no change to show.';
const NO_RUN_CLOSED = 'This task was closed without a pool run.';
const NO_DIFF_CLOSED = 'This task was closed without a pool run, so there is no change to show.';
const NOT_HERE = 'This work item has not been triaged or run here yet.';

/** The whole body of an empty tab: one sentence that says why there is nothing to show. */
const emptyTab = (part, sentence) => h('p', { class: 'pdetail-empty tab-empty', 'data-part': part }, sentence);

/** One background job: id, step or status, start time and latest output. Stop is on the next-step bar. */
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
    // Stop is on the next-step bar (D-087), not here.
    h('div', { class: 'row between' },
      h('h3', {}, 'Background job ', h('span', { class: 'mono small', 'data-row': 'job-id' }, String(job.id)))),
    status,
    entry.logTail ? h('pre', { class: 'logtail', 'data-row': 'job-log' }, entry.logTail) : h('p', { class: 'muted small' }, 'No output yet.'));
}

/** The entries of the /runs response that belong to the selected task (matched by workItemId). */
export function jobsForTask(jobs, id) {
  return (jobs || []).filter(e => e && e.job && String(e.job.workItemId) === String(id));
}

/**
 * The jobs the panel shows under a task's steps: a finished job that ended before the last run began (the triage that
 * started the task, an older attempt) is not that run's and is left out. Active jobs and tasks with no run keep theirs.
 */
export function runJobs(entries, item) {
  const began = item && item.lastRun && Date.parse(item.lastRun.startedAt);
  if (!Number.isFinite(began)) return entries;
  return entries.filter(e => {
    const job = e.job;
    if (!job || job.isActive) return true;
    const ended = Date.parse(job.finishedAt || job.startedAt || job.createdAt);
    return !(Number.isFinite(ended) && ended < began);
  });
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

/**
 * The gate report of the task's last run and, once a person decided, what they decided. The decision itself ("I merged
 * it", "I rejected it") is on the next-step bar, only while a draft waits. A pool task gets the pool's line: the
 * pool merges it into the integration branch and a person merges the final PR (D-051).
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
    decided ? h('div', { 'data-part': 'decision' },
      h('p', { 'data-row': 'decision' }, decided === 'merged' ? 'Decision: merged by a person' : 'Decision: rejected by a person')) : null);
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
export function gateReport(detail, ctx = null) {
  const r = (detail && detail.run) || {};
  const g = detail && detail.gate;
  const fold = (title, body) => h('details', { class: 'gate-fold' }, h('summary', {}, title), body);
  if (!g) {
    return h('div', { class: 'gate-report', 'data-part': 'gate' },
      h('p', { class: 'muted small' }, r.gateVerdict ? `The gate said ${r.gateVerdict}; the detailed report is not stored for this run.` : 'This run did not reach the gate.'),
      detail && detail.report ? fold('Draft description', h('pre', {}, detail.report)) : null);
  }
  return h('div', { class: 'gate-report', 'data-part': 'gate' },
    gateChecks(detail, baseText),
    detail.report ? fold(r.gateVerdict === 'rejected' ? 'Why it was rejected' : 'Draft description', h('pre', {}, detail.report)) : null,
    (g.files || []).length ? fold(`Files (${g.files.length})`, h('ul', { class: 'gate-files mono' },
      g.files.map(f => h('li', {}, `${f.path} (+${f.added} -${f.removed}${f.test ? ', test' : ''})`)))) : null,
    detail.gateLog ? fold('Build and test log (end)', h('pre', {}, detail.gateLog)) : null,
    ctx && ctx.key && r.id !== undefined ? h('div', { class: 'row' }, h('a', { href: diffUrl(ctx.key, r.id), target: '_blank', rel: 'noopener', 'data-action': 'open-gate-diff' }, 'Open the diff ↗')) : null);
}

/** The gate report of the last run as one row (taskquestions.js); it is read from the server when the row is drawn. */
export function gateSection(key, run) {
  return gateRow({ run, load: () => get(`${base(key)}/runs/${encodeURIComponent(run.id)}`), draw: detail => gateReport(detail, { key }) });
}

// ---- system diff tab ----
/** True when a generated diff page exists for the task's last run (the server says so on the card). */
export const hasDiffPage = (item, c) => !!(c && c.hasSystemDiff && item && item.lastRun);

/** The System diff tab has content for every task with a run: the raw diff by scope needs no explainer page. */
export const hasDiff = item => !!(item && item.lastRun);

/** The tab a Pipeline address asks for (#/p/<key>/pipeline/<id>/diff): 'diff', or null when it asks for nothing. */
/** True for the address of a task's live log: #/p/<key>/pipeline/<id>/log. */
export const logFromRest = rest => Array.isArray(rest) && !!rest[0] && rest[0] !== 'running' && rest[0] !== 'job' && rest[1] === 'log';

export const tabFromRest = rest => (Array.isArray(rest) && (rest[1] === 'diff' || rest[1] === 'task') ? rest[1] : null);

/** The task waits for a person at the Merge step. */
export const waitsAtMerge = c => !!(c && (c.dots || []).some(d => d.id === 'merge' && d.state === 'current'));

/** The tab that shows: no page means Progress; an explicit choice wins; otherwise System diff while waiting at Merge. */
/** The panel's tab names: the ids stay as in the address (progress is the Pipeline tab). */
export const TAB_LABELS = { task: 'Task', progress: 'Pipeline', diff: 'System diff' };

/**
 * True when the task went through the pipeline: it has a run, its card says it is not outside the tool (a triage, a
 * pool entry or a job), or stored steps exist or run now. Otherwise the Pipeline tab is empty (D-123).
 */
export function hasPipeline(item, c, steps, jobs = []) {
  if (item && item.lastRun) return true;
  if (item && jobsForTask(jobs, item.id).length) return true;
  if (c && c.outsideAutopilot === false) return true;
  return !!(steps && (steps.live || ((steps.cost && steps.cost.rows) || []).length));
}

/** The tabs of the shared panel, in order. All three always show; an empty one says why (D-123). */
export function panelTabs(item, c, steps, jobs = []) {
  return ['task', 'progress', 'diff'];
}

/**
 * The tab that shows. An explicit choice wins. From the Tasks page the panel opens on Task. From the Pipeline page it
 * opens on Pipeline (System diff while the draft waits at Merge), or on Task for a task that has no pipeline.
 */
export function resolveTab(item, c, requested, from = 'pipeline', steps = null, jobs = []) {
  if (requested && panelTabs(item, c, steps, jobs).includes(requested)) return requested;
  if (from === 'tasks' || !hasPipeline(item, c, steps, jobs)) return 'task';
  return hasDiffPage(item, c) && waitsAtMerge(c) ? 'diff' : 'progress';
}

/** The address of a task in the panel, with the tab kept in it: #/p/<key>/pipeline/<id>[/diff]. */
export const taskHash = (key, id, tab) => link(key, `pipeline/${encodeURIComponent(id)}${tab === 'diff' ? '/diff' : tab === 'task' ? '/task' : ''}`);

/** The diff page of a run, served by the system-diff endpoint. */
export const diffUrl = (key, runId) => `/api${base(key)}/runs/${encodeURIComponent(runId)}/system-diff`;

/** Changes the address bar to the given hash without a route change (so nothing is redrawn). */
export function replaceHash(hash) {
  try { if (globalThis.history && globalThis.location && globalThis.location.hash !== hash) globalThis.history.replaceState(null, '', hash); } catch { /* the address just is not updated */ }
}

/** True up to 900px: an open task replaces the list there (tasks-page.md). */
export const narrowWidth = () => !!(globalThis.matchMedia && globalThis.matchMedia('(max-width: 900px)').matches);

/**
 * Up to 900px an open task is a history entry of its own, so the browser's back button (and the "All tasks" link) show
 * the list again with the page still drawn: the filters stay and the scroll goes back to where the list was left.
 * Above 900px it does nothing: the address is replaced as before.
 */
export function listNavigation({ listHash, onList }) {
  let pushed = false;
  let leaving = false; // back was asked for and the address has not changed yet
  let scroll = null;
  let opened = null;
  const onHash = ev => {
    if (!pushed || globalThis.location.hash !== listHash) return;
    stopRoute(ev);
    onList();
  };
  const listen = on => globalThis[on ? 'addEventListener' : 'removeEventListener']?.('hashchange', onHash, true);
  return {
    /** The address of a task that was just opened (or moved to another task). */
    open(hash, id) {
      opened = String(id);
      // Only from the list: after a direct link the entry behind is not the list, so back() closes the task itself.
      if (!narrowWidth() || pushed || globalThis.location.hash !== listHash || !globalThis.history?.pushState) { replaceHash(hash); return; }
      scroll = globalThis.scrollY ?? 0;
      try { globalThis.history.pushState(null, '', hash); pushed = true; listen(true); } catch { replaceHash(hash); }
    },
    /** The task is drawn and its row is hidden: the keyboard goes on at the "All tasks" link above the panel. */
    shown(column) { if (narrowWidth()) column?.querySelector?.('.back-to-list')?.focus({ preventScroll: true }); },
    /** Every way to close the task: back in history when it was pushed (once, also after a double tap), else directly. */
    back() {
      if (leaving) return;
      if (pushed && globalThis.history?.back) { leaving = true; globalThis.history.back(); } else onList();
    },
    /** The list is shown again: forget the entry, put the page back where it was and the focus on the task's row. */
    closed(rows) {
      if (pushed) listen(false);
      pushed = leaving = false;
      const to = scroll;
      const id = opened;
      scroll = opened = null;
      if (narrowWidth()) {
        const put = () => {
          if (to !== null && typeof globalThis.scrollTo === 'function') globalThis.scrollTo(0, to);
          if (id !== null) [...rows()].find(r => r.dataset?.id === id)?.focus({ preventScroll: true });
        };
        if (typeof globalThis.requestAnimationFrame === 'function') globalThis.requestAnimationFrame(put); else put();
      }
    },
    stop() { if (pushed) listen(false); },
  };
}

/** The "All tasks" link above an open panel; only shown up to 900px (CSS). */
export function allTasksLink(listHash, onClick) {
  return h('a', { class: 'back-to-list', href: listHash, 'data-action': 'all-tasks', onclick: ev => { ev.preventDefault(); onClick(); } }, '← All tasks');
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

/** The address of a run's raw diff for one scope (whole, redtest, implement, selfreview), served by the diff endpoint. */
export const rawDiffUrl = (key, runId, scope) => `${base(key)}/runs/${encodeURIComponent(runId)}/diff${scope ? `?scope=${encodeURIComponent(scope)}` : ''}`;

/**
 * The raw diff with its scope selector, one segmented filter (whole branch, Red Test, Implement/Fix, Self-review).
 * The server lists the scopes this run has.
 */
export function rawDiff(key, run) {
  const bar = h('div', { class: 'bt-seg', role: 'group', 'aria-label': 'Diff scope', 'data-part': 'diff-scopes', hidden: true });
  const body = h('pre', { class: 'raw-diff', 'data-part': 'raw-diff' }, 'Loading the diff…');
  const note = h('p', { class: 'small muted', 'data-part': 'raw-diff-note' });
  const block = h('div', { class: 'raw-diff-block' }, bar, body, note);
  let latest = 0;
  let scopes = [];
  let shown = null; // the drawn change: it knows whether a comment holds text that is not saved
  const SWITCH = 'choose the diff scope again';
  const holds = then => shown?.keepsUnsaved?.(then) === true;
  const drawScopes = current => {
    bar.replaceChildren(...scopes.map(s => h('button', { type: 'button', class: 'bt-seg-item', 'data-scope': s.id,
      'aria-pressed': String(s.id === current), onclick: () => { if (!holds(SWITCH)) show(s.id); } }, s.label)));
    bar.hidden = !scopes.length;
  };
  const change = async options => (await import('./linecomments.js')).changedLines(key, run, { layout: 'change', ...options });
  // The server returns the parsed files of every scope; they are drawn as one coloured change with a list of files. The raw
  // text is the fallback for an answer without files, or when the drawing cannot load. Every line of the whole branch can be
  // commented, so a whole branch that is cut is drawn from the diff-lines read, which has no size limit. So is one without
  // files: that read says why there is nothing to draw.
  const drawn = async (r, scope) => {
    const whole = scope === 'whole';
    const reload = () => show(scope, 'reload the change');
    if (!Array.isArray(r.files)) return null;
    // Without `head` the diff read found no local branch: diff-lines also takes a remote one, but the read of unchanged lines
    // does not and would answer 409 on every click, so those rows are not offered. An empty `files` does not say that: it is
    // empty too when the first file alone is over the size limit.
    if (whole && (r.truncated || !r.files.length)) return change({ reload, unchanged: !!r.head });
    return r.files.length ? change({ data: { files: r.files, large: r.large === true, head: r.head }, canComment: whole, scope, reload }) : null;
  };
  const cutNote = n => (n ? `The diff is cut here: ${n} ${n === 1 ? 'file is' : 'files are'} left out. Open the branch for the rest.` : 'The diff is cut here; open the branch for the rest.');
  // A person can type a comment while the answer is on its way, so the question is asked again just before the drawing is
  // replaced. When text is kept, the old drawing and the pressed button stay as they are.
  const show = (scope, then = SWITCH) => {
    const mine = ++latest;
    return get(rawDiffUrl(key, run.id, scope)).then(async r => {
      if (mine !== latest) return;
      const current = r.scope || 'whole';
      let view = null;
      try { view = await drawn(r, current); } catch { view = null; }
      if (mine !== latest || holds(then)) return;
      scopes = r.scopes || [];
      drawScopes(r.scope);
      note.replaceChildren(r.truncated && !(view && current === 'whole') ? cutNote(r.omittedFiles) : '');
      if (!view) body.replaceChildren(r.diff || 'No changes in this scope.');
      shown = view;
      block.replaceChildren(bar, view || body, note);
    }).catch(async e => {
      // Without a base commit that can be read there are no scopes, but the diff-lines read falls back to the base branch.
      // The read of unchanged lines needs that base commit too, so they are not offered.
      let view = null;
      if (mine === latest && (scope || 'whole') === 'whole') {
        try { view = await change({ unchanged: false }); } catch { /* the drawing cannot load: the reason is shown as text below */ }
      }
      if (mine !== latest || holds(then)) return;
      if (view) drawScopes('whole');
      note.replaceChildren(view ? `Only the whole branch can be shown here: ${e.message}` : '');
      shown = view;
      body.replaceChildren(`The diff could not be read: ${e.message}`);
      block.replaceChildren(bar, view || body, note);
    });
  };
  show(null);
  return block;
}

/** The System diff tab: the change by scope (one coloured change, a list of files); the explainer page (frame and link) when one was generated. */
export function diffTab(key, run, hasPage = false) {
  const src = diffUrl(key, run.id);
  return h('div', { class: 'pdetail-diff', 'data-part': 'diff' },
    rawDiff(key, run),
    hasPage ? h('p', { class: 'small' }, h('a', { href: src, target: '_blank', rel: 'noopener', 'data-action': 'diff-new-tab' }, 'Open in a new tab')) : null,
    hasPage ? diffFrame(src) : null);
}

/**
 * The log of the panel: the stored steps of the task when there are any (with the person's decision kept at the end),
 * otherwise the short log the card has from the last run.
 */
export function panelLog(steps, cardLog) {
  const stored = (steps && steps.log) || [];
  if (!stored.length) return cardLog || [];
  return [...stored, ...(cardLog || []).filter(g => String(g.stage).toLowerCase() === 'merge' &&(g.lines || []).some(l => l.actor === 'person'))];
}

/**
 * What the panel of a task is drawn from, as one string. Two refreshes with the same string draw the same bar, head
 * and Task tab facts; a change (a triage verdict, a job that ended, a new run) draws them again.
 */
export function panelSignature(item, c, running, jobs) {
  const tr = item && item.triage;
  const run = item && item.lastRun;
  const own = (jobs || []).map(e => e && e.job).filter(j => j && String(j.workItemId) === String(item && item.id))
    .map(j => [j.id, !!j.isActive && !triageSettled(item, j), /fail/i.test(String(j.status || ''))]);
  return JSON.stringify([item && item.state, !!(item && item.closed), item && item.inPool,
    tr ? [tr.label, tr.triagedAt, !!tr.stale, tr.kind || null, (tr.acceptanceCriteria || []).length] : null,
    run ? [run.id, run.outcome || null, run.humanDecision || null, run.gateVerdict || null] : null,
    c && c.status ? c.status.text : null, c ? c.actionLabel || null : null, ((c && c.dots) || []).map(d => d.state),
    running ? running.stage || 'running' : null, own]);
}

/** True while a person types in a field inside the element: a refresh must not take the focus away. */
export function typingIn(el) {
  const a = globalThis.document && document.activeElement;
  if (!a || !el || typeof el.contains !== 'function' || !el.contains(a)) return false;
  return /^(INPUT|TEXTAREA|SELECT)$/.test(a.tagName || '') || !!a.isContentEditable;
}

/** Asks the Task tab inside the holder to read its task again; false when it cannot now (being edited, or not drawn yet). */
function refreshTaskTab(holder) {
  const tab = holder && holder.querySelector ? holder.querySelector('.task-tab') : null;
  return !!(tab && typeof tab.refresh === 'function' && tab.refresh());
}

/** True when the task waits for a person's answer: triage marked it needs-human, or its Triage dot is a problem. */
export function needsAnswer(item, c) {
  if (item && item.triage && item.triage.label === 'needs-human') return true;
  return !!(c && (c.dots || []).some(d => d.id === 'triage' && d.state === 'problem'));
}

/**
 * The open question of a task as the Inbox draws it (needs.js): picking an option only selects it, Save saves it.
 * The element is kept across refreshes, so a picked option and typed text stay. `stop` ends its background work.
 */
/**
 * The task's questions, one line each: the question, then the answer it got (D-046). Only the open question is expanded,
 * highlighted, with its answer card (`card`, from questionBlock). Null when there is neither a question nor a card.
 */
export function questionsBlock(questions, card, ctx = null) {
  return questionsSection(questions, card, secHead, ctx);
}

export async function questionBlock(key, item, onAnswered) {
  const holder = h('div', { class: 'pdetail-question-card' });
  const element = h('section', { class: 'pdetail-question', 'data-part': 'question', 'aria-label': 'Question for you' }, holder);
  const needs = await import('./needs.js'); // loaded only when a task has a question
  const stop = await needs.render({ view: holder, key, only: String(item.id), quiet: true, openOnly: true, inBar: true,
    onChange: current => { if (!current.length) onAnswered(); } });
  return { element, stop: typeof stop === 'function' ? stop : () => {} };
}

/** The bar of a closed task: how it ended, in words, with no button. */
function closedNote(item, c, jobs, facts) {
  const model = barModel(barFacts(item, c, jobs, facts));
  const root = h('div', { class: 'nstep', 'data-part': 'next-step' },
    h('div', { class: 'nb-text', 'data-part': 'closed-note' }, h('b', {}, model.say || 'Closed'), model.line ? h('span', { class: 'muted' }, ` ${model.line}`) : null));
  root.model = model;
  return root;
}

/**
 * The one detail panel of the Tasks and the Pipeline page (D-036): the task number and title, the meta line, then the
 * tabs Task, Pipeline and System diff. `opts.from` ('pipeline' or 'tasks') picks the first tab; `opts.taskTab` is the
 * Task tab's content, made by the page and kept across refreshes; `opts.hash` writes the tab into the address (the
 * Pipeline page's own by default, null for none); `opts.tracker` says the project's tasks are tracker work items, which
 * changes what an empty tab says. The meta line, Result and Note come from the server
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
  const readOnly = !!opts.readOnly; // a closed task: nothing to run, answer or edit
  const tabs = panelTabs(item, c, steps, jobs).filter(t => !(readOnly && t === 'task'));
  const active = readOnlyTab(readOnly, resolveTab(item, c, tabState.tab, from, steps, jobs));
  const choose = id => { tabState.tab = id; if (hashOf) replaceHash(hashOf(item.id, id)); repaint(); };
  const inPipeline = hasPipeline(item, c, steps, jobs);
  const empty = { progress: !inPipeline, diff: !hasDiff(item) };
  // A tracker item that was triaged or queued here is no longer "not here": it gets the same words as a local task.
  const outside = !!opts.tracker && !inPipeline;
  const tab = id => h('button', { type: 'button', role: 'tab', class: `ptab${empty[id] ? ' empty' : ''}${active === id ? ' active on' : ''}`, 'aria-selected': String(active === id), 'data-tab': id,
    title: empty[id] ? (readOnly ? 'Closed without a pool run' : outside ? 'Not triaged or run here yet' : 'No run yet') : null, onclick: () => choose(id) },
    TAB_LABELS[id], empty[id] ? h('span', { class: 'sr-only' }, ' (empty)') : null);
  const stages = triageWaitStages(liveStages(c.stages && c.stages.length ? c.stages : (c.dots || []).map(d => ({ step: d.step, id: d.id, state: d.state, subSteps: [] })), steps), item, c);
  const log = panelLog(steps, d.log);
  // Edit opens the Task tab's form; the tab reads the request when it draws (it may not be drawn yet).
  const edit = () => {
    requestEdit(item.id);
    choose('task');
    const tabEl = opts.taskTab && opts.taskTab.querySelector ? opts.taskTab.querySelector('.task-tab') : null;
    if (tabEl && typeof tabEl.openEdit === 'function') tabEl.openEdit();
  };
  // The bar's "↓" links open the place on the Pipeline or Task tab that says more.
  const reveal = what => {
    const target = what === 'acceptance' ? 'task' : 'progress';
    if (active !== target) choose(target);
    const part = { 'gate-report': 'gate-row', why: 'log', 'live-log': 'jobs', 'open-log': 'jobs', acceptance: 'acceptance' }[what];
    const show = () => {
      const el = globalThis.document && document.querySelector ? document.querySelector(`.pdetail [data-part="${part}"]`) || document.querySelector('.pdetail [data-part="log"]') : null;
      if (!el) return;
      if (el.tagName === 'DETAILS') el.open = true;
      if (typeof el.scrollIntoView === 'function') el.scrollIntoView({ behavior: 'smooth', block: 'start' });
    };
    if (typeof requestAnimationFrame === 'function') requestAnimationFrame(show); else show();
  };
  const facts = { pool: opts.pool, running: opts.running, failure: implementFailure(steps), current: currentStep(steps), questions: steps && steps.questions, place: opts.place || null, tab: active };
  // A group has its own panel and actions (the group panel of panel-actions.md): the task bar is not drawn for it.
  const isGroup = labelsOf(item, c).includes('group');
  const bar = isGroup ? null : readOnly ? closedNote(item, c, jobs, facts) : nextStep({ key, item, card: c, jobs, ...facts, draftPr: opts.draftPr, prUrl: prUrlOf(log), question, reload, choose, edit, reveal, openLog: () => reveal('open-log') });
  const model = (bar && bar.model) || barModel(barFacts(item, c, jobs, facts));
  const working = model.state === 'running' || model.state === 'triaging';
  let body;
  if (active === 'diff') body = empty.diff ? emptyTab('diff-empty', readOnly ? NO_DIFF_CLOSED : outside ? NOT_HERE : NO_DIFF) : diffTab(key, item.lastRun, hasDiffPage(item, c));
  else if (active === 'task') body = h('div', { class: 'pdetail-task', 'data-part': 'task-tab' },
    // ADR 0235: the auto-merge decision of the task's pull request, with its reason.
    opts.autoMerge ? h('p', { class: 'muted', 'data-part': 'auto-merge' }, `${opts.autoMerge.on ? 'Auto-merge on' : 'Auto-merge off'}: ${opts.autoMerge.reason}`) : null,
    ratingsLine(opts.ratings),
    // ADR 0247: a required second opinion that did not run, with the reason.
    opts.secondOpinionNotRun ? h('p', { 'data-part': 'second-opinion-not-run' }, `Second opinion: not run: ${opts.secondOpinionNotRun.reason}`) : null,
    opts.taskTab || h('p', { class: 'muted' }, 'Loading the task…'));
  else if (empty.progress) body = emptyTab('pipeline-empty', readOnly ? NO_RUN_CLOSED : outside ? NOT_HERE : NO_PIPELINE);
  // The line under the title says the main facts; the rest is in the Details window (taskdetails.js).
  const slots = opts.taskTab ? detailSlots(opts.taskTab) : null;
  const tri = item.triage;
  const pill = !tri ? { text: 'Not triaged', cls: 'none' } : tri.label === 'agent-ready' ? { text: 'Agent-ready', cls: 'ready' } : { text: 'Needs a person', cls: 'human' };
  const risk = tri && tri.risk;
  const after = labelsOf(item, c).map(l => /^depends-on[:-](\S+)$/i.exec(l)).filter(Boolean).map(m => m[1]);
  const detailsLink = h('a', { class: 'pdetail-details', href: taskHash(key, item.id, active), role: 'button', 'data-part': 'open-details', 'aria-haspopup': 'dialog' }, 'Details');
  // Null when the window is open already (the panel is drawn again behind it): it comes back to this panel when it closes.
  const detailsWindow = detailsDialog(item.id, { meta, body: slots ? slots.body : null });
  const showDetails = ev => {
    ev?.preventDefault?.();
    const own = detailsWindow || detailsLink.closest?.('.pdetail')?.querySelector('[data-part="details-dialog"]');
    if (own) openDetails(item.id, own, detailsLink);
  };
  detailsLink.addEventListener('click', showDetails);
  // It is a button for a screen reader: Space works like on a button, on the way up, so it does not press ✕ in the window.
  detailsLink.addEventListener('keydown', ev => { if (ev.key === ' ') ev.preventDefault(); });
  detailsLink.addEventListener('keyup', ev => { if (ev.key === ' ') showDetails(ev); });
  const headLine = h('div', { class: 'pdetail-line', 'data-part': 'head-line' },
    h('a', { class: 'train pdetail-id', href: taskHash(key, item.id, null) }, `#${item.id}`),
    h('span', { class: `tt-tri ${pill.cls}`, 'data-part': 'triage-pill' }, h('i', { 'aria-hidden': 'true' }), pill.text),
    risk ? h('span', { 'data-part': 'risk' }, `${risk} risk`) : null,
    slots ? slots.group : null,
    after.map(d => h('span', { 'data-part': 'after' }, 'after ', h('a', { href: taskHash(key, d, null), onclick: opts.open ? ev => { ev.preventDefault(); opts.open(String(d)); } : null }, `#${d}`))),
    slots ? slots.updated : null,
    isGroup && !meta.length ? null : detailsLink); // a group shows its facts in its own panel
  // The tabs come first, then the head (D-055): the title and ✎; the line of main facts; then the next-step bar, the
  // same on every tab. The run actions are only on the bar.
  return h('section', { class: 'panel rp pdetail', 'aria-label': `Task ${item.id}`, 'data-task': String(item.id), 'data-from': from },
    h('div', { class: 'tabs ptabs', role: 'tablist', 'aria-label': 'Task panel' }, tabs.map(tab),
      // The head has only icon buttons (rule 6 of panel-actions.md): ↗ opens the task in a new tab, ✕ closes the panel.
      h('div', { class: 'end' },
        h('a', { class: 'bt i pico', href: hashOf ? hashOf(item.id, active) : taskHash(key, item.id, active), target: '_blank', rel: 'noopener', 'data-action': 'open-new-tab', title: 'Open in a new tab', 'aria-label': 'Open in a new tab' }, '↗'),
        opts.onClose ? h('button', { type: 'button', class: 'bt i pico', title: 'Close the panel', 'aria-label': 'Close the panel', 'data-action': 'close-panel', onclick: opts.onClose }, '✕') : null)),
    h('div', { class: 'rp-head pdetail-head' },
      h('h2', {}, h('span', { class: 'title pdetail-title', title: item.title }, item.title)),
      // ✎ by the title on every tab opens the Task tab's edit form. Nothing to edit under a running agent, and a group has its own panel.
      !working && !isGroup && !readOnly ? h('div', { class: 'acts' },
        h('button', { type: 'button', class: 'bt i pico', 'data-action': 'edit-task', title: 'Edit the task', 'aria-label': 'Edit the task', onclick: edit }, '✎')) : null),
    headLine,
    detailsWindow,
    bar,
    body || h('div', { class: 'pdetail-pipeline' },
      signInBannerFor(log, note),
      stepper(stages, { key, taskId: item.id }, steps && steps.visibleStages),
      pipelineEmpty(item, steps, jobs, readOnly),
      questionsBlock(steps && steps.questions, null, { key, taskId: item.id, onChanged: reload, openInBar: !!question || needsAnswer(item, c) }),
      jobsSection(key, runJobs(jobsForTask(jobs, item.id), item), reload),
      runSection(key, item, reload, !!(c && c.byPool)),
      secHead('Result and notes'),
      resultRows({ result, note }),
      // Regression links recorded after the merge of this task; 0 when there are none.
      h('div', { class: 'meta', 'data-row': 'regressions', title: 'A merge undone, a failed check, a reopen or a bug task that names this task within 14 days of its merge' },
        `Regressions after merge: ${(steps && steps.regressions) || 0}`),
      slowStepsBlock(steps && steps.slowSteps),
      costBlock(steps && steps.cost),
      (() => { const block = logBlock(log, { key, taskId: item.id }); return block ? [secHead('Log'), block] : null; })()));
}

export async function render({ view, key, rest, go }) {
  ensureStepRegistry(get); // the step names and aliases come from the server (Core registry)
  if (rest[0] === 'job' && rest[1]) return renderJob({ view, key, go }, rest[1]);
  const holder = h('div', {}, loading());
  view.append(holder);
  // #/p/<key>/pipeline/running turns the filter on; with no hint the saved choice (default off) applies.
  const filters = { state: '', assignee: '', release: '', label: '', running: initialRunning(rest, key), active: new Set() };
  let selected = taskFromRest(rest);
  const tabState = { tab: tabFromRest(rest) }; // null means "the default for the task"
  // #/p/<key>/pipeline/<id>/log (the Pool row's "Live log"): the panel opens on its jobs and log, once.
  let revealLog = logFromRest(rest);
  let ui = null; // the page elements that survive a refresh, so an open diff frame is never recreated
  let shown = null; // what the detail panel shows now: task id and tab
  let jobs = [];
  const steps = new Map(); // task id -> the stored steps (log, cost, live chips), loaded for the selected task only
  let question = null; // { id, element, stop } of the selected task's open question
  let taskTab = null; // { id, element } of the selected task's Task tab, kept across refreshes
  const dropQuestion = () => { if (question) { question.stop(); question = null; } };
  let closeTask = () => {}; // set once the page is drawn
  const nav = listNavigation({ listHash: link(key, 'pipeline'), onList: () => closeTask() });
  const loadSteps = async id => {
    try { steps.set(String(id), await get(`${base(key)}/tasks/${encodeURIComponent(id)}/steps`)); return true; }
    catch { return false; }
  };
  const sort = { mode: readSort(key) };
  let colSort = readColumnSort(key); // { key, dir } from a column header, or null for the activity order
  let order = null; // row order; null means "sort on the next load" (page load or a column header)
  const picks = { state: readState(key), step: [], next: [], label: [], owner: [] };
  let query = '';
  // Closed items are read when State is closed or All (nothing chosen); with the default, open, only their number is read.
  const wantsClosed = () => !picks.state.length || picks.state.includes(CLOSED);
  const closedUrl = (q, rest = '') => `${base(key)}/tasks?state=closed${q ? `&q=${encodeURIComponent(q)}` : ''}${rest}`;
  const browse = closedStore();
  let found = null; // the closed tasks of the search, read by the server: it looks at all of them, not only the pages read
  const searchTerm = () => (wantsClosed() ? query.trim() : '');
  const listed = () => (searchTerm() && found && found.q === searchTerm() ? found : browse);
  let latestLoad = 0; // the latest load: an older one that answers late paints nothing
  let searchTimer = null;
  let readingMore = false;
  // The list painter of the latest read: the chips, the search and the toggle live on past the read that made them, so they call this one.
  let repaint = () => {};
  let closedIds = new Set(); // the closed tasks on the page now: their panel is read only

  const live = liveIndicator({ every: 10, onRefresh: () => load().then(() => live.beat(true), e => { live.beat(false); throw e; }) });
  async function load() {
    // Closed work items are read when the State filter asks for them: All and closed. Otherwise one row is read,
    // for the "of N" count and to tell a project with finished work from an empty one.
    const seq = ++latestLoad;
    const all = wantsClosed();
    const term = searchTerm();
    const [open, runs, inbox, poolStatus, closedRead, searchRead] = await Promise.all([get(releaseUrl(key, `${base(key)}/tasks`)), get(`${base(key)}/runs`),
      get(releaseUrl(key, `${base(key)}/inbox`)).catch(() => null), get(`${base(key)}/pool/status`).catch(() => null),
      get(closedUrl('', all ? '' : '&pageSize=1')), term ? get(closedUrl(term)) : null, selected ? loadSteps(selected) : null]);
    const openIds = new Set(open.items.map(i => String(i.id)));
    const closedTotal = (closedRead && closedRead.total) || 0;
    if (all) {
      addClosed(browse, closedRead);
      if (term) {
        if (!found || found.q !== term) found = closedStore(term);
        addClosed(found, searchRead);
      }
    }
    const store = listed();
    for (const id of openIds) { store.items.delete(id); }
    const items = all ? [...store.items.values()] : [];
    let cards = all ? store.cards : {};
    // An address (or a group's task list) can name a closed task that is not read: the server finds it for the panel.
    const wanted = selected ? String(selected) : '';
    if (wanted && !openIds.has(wanted) && !items.some(i => String(i.id) === wanted)) {
      const read = await get(closedUrl(wanted, '&pageSize=200'));
      const one = read.items.find(i => String(i.id) === wanted);
      if (one) { items.push(one); cards = { ...cards, [one.id]: (read.cards || {})[one.id] }; }
    }
    if (seq !== latestLoad) return runs;
    const closed = { items, cards };
    const noTasks = !open.items.length && !closedTotal;
    const tasks = withClosed(open, closed);
    closedIds = new Set(items.map(i => String(i.id)).filter(id => !openIds.has(id)));
    const poolState = poolStateOf(poolStatus);
    jobs = runs.jobs;
    const running = runningOf(tasks, runs.jobs);
    filters.active = new Set(running.keys());
    // Running rows come first in the activity order: a pool task counts as running, with its slot's stage as the step.
    const activeJobs = new Map();
    const byId = new Map(tasks.items.map(i => [String(i.id), i]));
    for (const e of runs.jobs) {
      const j = e.job;
      if (j.isActive && !triageSettled(byId.get(String(j.workItemId)), j) && (!activeJobs.has(String(j.workItemId)) || jobTime(j) > jobTime(activeJobs.get(String(j.workItemId))))) activeJobs.set(String(j.workItemId), j);
    }
    for (const [id, r] of running) if (!activeJobs.has(id)) activeJobs.set(id, { isActive: true, step: r.stage, startedAt: r.since, stepStartedAt: r.since });
    const sortedIds = (colSort ? sortRows(tasks.items, colSort, tasks.cards, running) : sortItems(tasks.items, sort.mode, activeJobs, tasks.cards)).map(i => i.id);
    order = stableOrder(order, sortedIds);
    const resort = () => { order = null; load().catch(e => toast(e.message, true)); };

    if (noTasks) {
      ui = null; shown = null;
      clear(holder);
      holder.append(h('div', { class: 'bar' }, h('div', { class: 'stats' })), h('div', { class: 'card' }, emptyState(
        tasks.localTasks ? 'Add a task and it appears here. Triage it, put it in the pool, and the agent turns it into a draft pull request.' : 'No open work items were found in the tracker.',
        tasks.localTasks ? { label: 'Add your first task', href: link(key, 'tasks') } : { label: 'Check the task source', href: link(key, 'settings') },
        'Nothing in the pipeline yet')));
      return runs;
    }

    const first = !ui;
    const options = filterOptions(tasks.items, tasks.cards, running);
    options.state = options.state.map(o => (o.value === CLOSED ? { ...o, count: closedTotal } : o));
    const openItems = tasks.items.filter(i => !closedIds.has(String(i.id)));
    if (first) {
      const chip = (name, label) => filterChip({ key: name, label, options: options[name], selected: picks[name], onChange: v => {
        const before = wantsClosed();
        picks[name] = v;
        if (name === 'state') saveState(key, v);
        // Choosing or leaving the closed state changes what is read: the closed items come with the next load.
        if (before !== wantsClosed()) { order = null; load().catch(e => toast(e.message, true)); } else repaint();
      } });
      const search = h('input', { type: 'search', placeholder: '#id or words in the title', 'aria-label': 'Search the tasks' });
      search.addEventListener('input', () => {
        query = search.value;
        repaint();
        clearTimeout(searchTimer);
        // Closed tasks not read yet can match too: the server searches them all.
        if (wantsClosed()) searchTimer = setTimeout(() => load().catch(e => toast(e.message, true)), 300);
      });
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
    ui.stats.replaceChildren(...statsOf(openItems, tasks.cards, running, Array.isArray(inbox) ? inbox.length : null, runs.stats, tasks.draftPr)
      .map(s => h('span', { class: s.hot && s.n ? 'hot' : null, title: s.title || null }, s.label, h('b', {}, String(s.n)))));
    const close = () => { selected = null; tabState.tab = null; replaceHash(link(key, 'pipeline')); paintList(); paintDetail(true); nav.closed(() => list.querySelectorAll('[data-id]')); };
    closeTask = close;
    // force: a person's action. A refresh (not forced) leaves an open diff frame alone, so it keeps its scroll.
    const paintDetail = (force = false) => {
      const sel = selected && tasks.items.find(i => String(i.id) === String(selected));
      const c = sel ? cardOf(tasks, sel) : null;
      if (ui.layout) ui.layout.className = `app-layout ${sel ? 'pipe-split' : 'pipe-wide'}`;
      if (ui.page) ui.page.className = `pipeline-page${sel ? ' pipe-open' : ''}`;
      const readOnly = !!sel && closedIds.has(String(sel.id));
      const tab = sel ? readOnlyTab(readOnly, resolveTab(sel, c, tabState.tab, 'pipeline', steps.get(String(sel.id)), jobs)) : null;
      if (sel) replaceHash(taskHash(key, sel.id, tab));
      if (!force && tab === 'diff' && sel.lastRun && shown && shown.id === String(sel.id) && shown.tab === 'diff' && shown.run === sel.lastRun.id) return;
      const sig = sel ? panelSignature(sel, c, running.get(String(sel.id)), jobs) : null;
      // The Task tab holds a form: a refresh leaves it alone while nothing about the task changed, or while a person types in it.
      // Once the task changed (a triage ended), the bar, the head and the tab's facts are drawn again on that refresh.
      if (!force && tab === 'task' && shown && shown.id === String(sel.id) && shown.tab === 'task'
        && ((shown.sig === sig && (!taskTab || taskTab.sig === sig)) || typingIn(detail))) return;
      shown = sel ? { id: String(sel.id), tab, run: tab === 'diff' && sel.lastRun ? sel.lastRun.id : null, sig } : null;
      clear(detail);
      requestAnimationFrame(() => keepStickyFit(detail));
      if (sel && (readOnly || !needsAnswer(sel, c))) dropQuestion();
      if (sel && !readOnly && needsAnswer(sel, c) && (!question || question.id !== String(sel.id))) {
        dropQuestion();
        const id = String(sel.id);
        question = { id, element: null, stop: () => {} };
        questionBlock(key, sel, () => load().catch(e => toast(e.message, true))).then(q => {
          if (question && question.id === id) { question = { id, ...q }; paintDetail(true); } else q.stop();
        }).catch(e => toast(e.message, true));
      }
      if (sel && (tab === 'task' || !readOnly) && (!taskTab || taskTab.id !== String(sel.id))) {
        const id = String(sel.id);
        const holder = h('div', { class: 'stack' }, h('p', { class: 'muted' }, 'Loading the task…'));
        taskTab = { id, element: holder, sig };
        // The Task tab is the Tasks page's own (one panel for both pages, D-036): a group shows its tasks, a click opens one here.
        const open = to => {
          const it = tasks.items.find(i => String(i.id) === String(to));
          if (it) { select(it); return; }
          // A closed task of the group is not read while State shows open ones: the next load reads it for the panel.
          selected = String(to); tabState.tab = null; order = null;
          load().catch(e => toast(e.message, true));
        };
        // A failed reload is ignored: the live refresh reads again, and the tab keeps what it shows.
        import('./tasks.js').then(m => m.renderTaskTab({ view: clear(holder), key }, id, () => load().catch(() => {}), { open }))
          .catch(e => { clear(holder).append(h('div', { class: 'banner bad' }, e.message)); });
      } else if (sel && taskTab && taskTab.id === String(sel.id) && taskTab.sig !== sig && refreshTaskTab(taskTab.element)) {
        // The tab was drawn before the task changed: its facts (triage verdict, acceptance tests, state) are read again.
        taskTab.sig = sig;
      }
      if (sel) detail.append(detailPanel(key, sel, c, tabState, () => paintDetail(true), jobs, load, steps.get(String(sel.id)),
        question && question.id === String(sel.id) ? question.element : null,
        { from: 'pipeline', pool: poolState, running: running.get(String(sel.id)) || null, place: queuePlace(tasks.items, sel.id), taskTab: taskTab && taskTab.id === String(sel.id) ? taskTab.element : null, onClose: () => nav.back(),
          tracker: tasks.localTasks === false, draftPr: tasks.draftPr, readOnly }));
      else { closeDetails(); detail.append(h('p', { class: 'muted pipeline-hint', 'data-part': 'pipeline-hint' }, 'Select a task')); }
      if (sel && revealLog) {
        revealLog = false;
        requestAnimationFrame(() => {
          const el = detail.querySelector('[data-part="jobs"]') || detail.querySelector('[data-part="log"]');
          if (el && el.tagName === 'DETAILS') el.open = true;
          if (el && typeof el.scrollIntoView === 'function') el.scrollIntoView({ behavior: 'smooth', block: 'start' });
        });
      }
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
      nav.open(taskHash(key, item.id, null), id);
      if (wasCompact) markSelected(); else paintList();
      paintDetail(true);
      requestAnimationFrame(() => {
        const after = rowTop(list, id);
        if (!wasCompact && !narrowWidth() && before !== null && after !== null && typeof globalThis.scrollBy === 'function') globalThis.scrollBy(0, after - before);
        keepStickyFit(detail); revealPanel(narrowWidth() ? ui.right : detail);
        nav.shown(ui.right);
      });
      loadSteps(item.id).then(ok => { if (ok && String(selected) === id) paintDetail(true); });
    };
    const paintList = () => {
      const compact = !!selected || phoneWidth();
      ui.compact = compact;
      const byId = new Map(tasks.items.map(i => [i.id, i]));
      const f = { ...picks, running: filters.running, q: query };
      const rows = order.map(id => byId.get(id)).filter(i => i && matchesFilters(i, cardOf(tasks, i), f, running));
      const shownClosed = rows.filter(i => closedIds.has(String(i.id))).length;
      const openPicked = !picks.state.length || picks.state.some(x => x !== CLOSED);
      const store = listed();
      ui.shown.textContent = wantsClosed()
        ? `${openPicked ? `${rows.length - shownClosed} open · ` : ''}${shownClosed} of ${store.total} closed shown`
        : `${rows.length} of ${open.items.length + closedTotal}`;
      const more = wantsClosed() && hasMoreClosed(store)
        ? h('button', { type: 'button', class: 'bt g', 'data-action': 'show-more-closed', disabled: readingMore, onclick: () => showMore(store) },
          `Show more closed (${store.total - store.items.size} not loaded)`)
        : null;
      const now = new Date();
      const built = rows.map(item => {
        const id = String(item.id);
        const opts = { running: running.get(id), selected: String(selected) === id, now, onSelect: () => select(item) };
        const card = closedIds.has(id) ? quietCard(cardOf(tasks, item)) : cardOf(tasks, item);
        return compact ? listItem(key, item, card, opts) : tableRow(key, item, card, opts);
      });
      const empty = rows.length ? null : emptyState(!openItems.length && !wantsClosed() && !query && !filters.running ? NO_OPEN_TASKS : filters.running ? 'Nothing runs right now.' : 'No work item matches these filters.', null, 'Nothing to show');
      list.className = compact ? 'plist panel compact' : 'plist panel';
      clear(list);
      list.append(compact ? h('div', { class: 'list-head' }, h('span', {}, 'Task'), h('span', {}, 'Updated')) : ui.head, ...built, ...(empty ? [empty] : []), ...(more ? [more] : []));
    };
    const showMore = async store => {
      if (readingMore) return;
      readingMore = true;
      paintList();
      try {
        addClosed(store, await get(closedUrl(store.q, `&page=${store.page + 1}`)));
        store.page += 1;
      } catch (e) { toast(e.message, true); }
      readingMore = false;
      await load().catch(e => toast(e.message, true));
    };
    const clearAll = () => {
      const wasClosed = wantsClosed();
      // Clear goes back to the default view, as on the Tasks page: open tasks, nothing else chosen.
      for (const name of Object.keys(picks)) { picks[name] = name === 'state' ? ['open'] : []; ui.chips[name].choose(picks[name]); }
      saveState(key, picks.state);
      query = ''; ui.search.value = '';
      if (filters.running) { filters.running = false; saveRunning(key, false); }
      if (wasClosed !== wantsClosed()) { order = null; load().catch(e => toast(e.message, true)); } else repaint();
      ui.filterBar.replaceWith(ui.filterBar = filtersRow());
    };
    const filtersRow = () => h('div', { class: 'filters pipeline-filters', role: 'group', 'aria-label': 'Filters' },
      ui.chips.state, ui.chips.step, ui.chips.next, ui.chips.label, ui.chips.owner,
      runningToggle(key, filters, () => repaint()),
      h('button', { type: 'button', class: 'bt g', 'data-action': 'clear-filters', onclick: clearAll }, 'Clear'),
      h('label', { class: 'search' }, svgIcon('M11 11l3 3M7 12A5 5 0 1 0 7 2a5 5 0 0 0 0 10z', 13, 16), ui.search), ui.shown);
    repaint = paintList;
    paintList();
    paintDetail();
    if (first) {
      const filterBar = filtersRow();
      ui.filterBar = filterBar;
      ui.right = h('div', { class: 'app-right open' }, allTasksLink(link(key, 'pipeline'), () => nav.back()), detail);
      ui.layout = h('div', { class: 'app-layout', 'data-page': 'pipeline' },
        h('div', { class: 'app-left' }, list), ui.right);
      ui.layout.className = `app-layout ${selected ? 'pipe-split' : 'pipe-wide'}`;
      ui.page = h('div', { class: `pipeline-page${selected ? ' pipe-open' : ''}` }, filterBar, ui.layout);
      clear(holder);
      holder.append(h('div', { class: 'bar', 'data-part': 'pipeline-bar' }, ui.stats), ui.page);
    }
    keepStickyFit(detail);
    return runs;
  }

  // One read now, then every 10 s while the tab is visible; the selection, the open tab and the scroll stay.
  await load().then(() => live.beat(true), e => { live.beat(false); throw e; });
  mountLive(live);
  live.start();
  // A step can start and end between two 10 s reads, so it was never seen running. While the open task runs, its
  // steps are read every 2 s, and the page is read again only when a stage or a chip changed its state.
  const watch = setInterval(async () => {
    if ((globalThis.document && document.hidden) || !selected || !filters.active.has(String(selected))) return;
    const id = String(selected);
    const before = stepsSignature(steps.get(id));
    // A failed refresh is ignored: the next live tick tries again.
    if (await loadSteps(id) && stepsSignature(steps.get(id)) !== before) live.refresh().catch(() => {});
  }, 2000);
  if (watch && typeof watch.unref === 'function') watch.unref();
  return () => { nav.stop(); clearInterval(watch); clearTimeout(searchTimer); live.stop(); dropQuestion(); };
}

/** The table's columns (D-055): the design's widths are set in app.css on .plist rows and the header. */
/** True on a phone width: the compact cards replace the wide rows there (design frame 6). */
export const phoneWidth = () => !!(globalThis.matchMedia && globalThis.matchMedia('(max-width: 640px)').matches);

export const TABLE_COLUMNS = [
  { key: 'item', text: 'Task' }, { key: 'steps', text: 'Autopilot steps' }, { key: 'last', text: 'Updated', align: 'end' },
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
      ['Agent run', job.isActive&& !/gate|build|test|pr/i.test(job.step || '') ? 'active' : 'done', job.step || job.status],
      ['Build, tests and gate', /gate|build|test/i.test(job.step || '') ? 'active' : (job.isActive ? 'pending' : 'done'), ''],
      [data.draftPr === false ? 'PR' : 'Draft PR', job.status === 'succeeded' ? 'done' : 'pending', ''],
    ];
    if (job.status === 'failed' && isUsageLimitText(job.message)) steps.push(['Paused: usage limit', 'wait', job.message]);
    else if (job.status === 'failed' || job.status === 'cancelled') steps.push([job.status === 'failed' ? 'Failed' : 'Cancelled', 'fail', job.message || '']);
    holder.append(
      h('p', { class: 'crumbs' }, h('a', { href: link(key, 'pipeline') }, 'Pipeline'), ' / task #', job.workItemId),
      h('div', { class: 'page-head' }, h('div', {}, h('h1', {}, `Task #${job.workItemId}`),
        h('p', {}, `Job ${job.id}, ${job.isActive ? 'running for ' + duration(Date.now() - new Date(job.startedAt || job.createdAt)) : String(job.status).toLowerCase()}`)),
      job.isActive ? h('button', { type: 'button', class: 'bt dz', onclick: ev => stop(ev.currentTarget, key, job, load) }, 'Stop') : null),
      h('div', { class: 'split' },
        h('section', { class: 'card' }, h('h2', {}, 'Steps'), timeline(steps)),
        h('section', { class: 'card' }, h('h2', {}, 'Latest output'), data.logTail ? h('pre', { class: 'logtail' }, data.logTail) : h('p', { class: 'muted' }, 'No output yet.'))));
    return job;
  }
  let job;
  try { job = await load(); } catch (e) { clear(holder).append(h('div', { class: 'banner bad' }, e.message)); return; }
  // A failed poll is ignored: the next tick reads the log again.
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
