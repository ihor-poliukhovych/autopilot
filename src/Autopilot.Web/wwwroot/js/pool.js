import { get, post, put as putJson } from './api.js';
import { releaseUrl, releaseName, runReleaseControl, releaseBranch } from './release.js';
import { openSettingsDialog, saveSession } from './pooleditor.js';
import { RESUMED } from './nextbar.js';
import { h, clear, put, toast, undoToast, emptyState, ask, liveIndicator, mountLive } from './dom.js';
import { statusDot } from './ui.js';
import { pipelineHref, pipelineTaskHref } from './pipelinelink.js';
import * as unattended from './poolunattended.js';
import { modelPanel } from './modelpanel.js';
import { taskSignalLines, selfCheckLine, selfCheckBanner, selfCheckHidden, hiddenCheckAt, hideCheck } from './poolselfcheck.js';
import { runPoolButton } from './poolrun.js';
import { signInButton } from './claudeaccount.js';
import { finalPrControl, mergedTasks } from './poolintegration.js';
import { poolBanner } from './settingsautopilot.js';
import { insightsPanel } from './poolinsights.js';
import { attachDrag, keyTarget } from './pooldrag.js';
import {
  statePill, subChips, progressSegments, rowPill, queueWindow, eventView, eventWindow,
  readinessCounts, estimateAgentRuns, startedAt, EVENT_CAP, workingSlots, doneCounts, minutesLeft, duration, WAIT_GROUPS,
  interruptedText, agentFailureText, queueRowView, poolIsEmpty, putBack, summarySentence, waitLine, waitOf, estimateLines, slotSteps, finishedSteps, elapsedText,
} from './poolstatus.js';

// The Pool page in the GoOps look (#574, D-054): the state bar with the live indicator and Pause pool, the Autopilot
// mode banner, six number tiles, the progress with honest waiting counts (#523) and the estimate (#525), the running
// slots each with a small stepper, the queue, the events and the settings in effect. It reads everything again every 10 s.

const base = key => `/projects/${encodeURIComponent(key)}`;
const EVERY_S = 10;


const SVG = 'http://www.w3.org/2000/svg';
function svg(attrs, ...shapes) {
  const el = document.createElementNS(SVG, 'svg');
  for (const [k, v] of Object.entries({ viewBox: '0 0 16 16', width: 16, height: 16, 'aria-hidden': 'true', ...attrs })) el.setAttribute(k, v);
  for (const [tag, a] of shapes) {
    const shape = document.createElementNS(SVG, tag);
    for (const [k, v] of Object.entries(a)) shape.setAttribute(k, v);
    el.append(shape);
  }
  return el;
}
const clockIcon = () => svg({ viewBox: '0 0 28 28', width: 28, height: 28, fill: 'none', stroke: 'currentColor', 'stroke-width': 1.6 }, ['circle', { cx: 14, cy: 14, r: 11 }], ['path', { d: 'M14 8v6l4 2.5' }]);

const hhmm = iso => new Date(iso).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
const hhmmss = iso => new Date(iso).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false });
const plural = (n, one, many) => `${n} ${n === 1 ? one : many ?? one + 's'}`;
// "1h 16m", "50m": the short time of the board's slot rows.
const short = minutes => (minutes < 60 ? `${minutes}m` : `${Math.floor(minutes / 60)}h ${minutes % 60}m`);
// Pill tones of poolstatus.js as states of the shared status dot.
const SUB_PAUSE_TEXT = { PausedInfrastructure: 'A tool or the network failed.', PausedBudget: 'The usage limit was reached.' };
const DOT_OF = { run: 'now', ok: 'ok', need: 'human', warn: 'wait', bad: 'wait', idle: '' };
const CHIP_OF = { run: 'chip run', ok: 'chip ok', need: 'chip warn', warn: 'chip warn', bad: 'chip bad', idle: 'chip' };

// ---- small shared pieces ----

const panelHead = (title, count, ...right) => h('div', { class: 'w-head' }, h('h2', {}, title),
  count != null ? h('span', { class: 'n' }, String(count)) : null, h('span', { class: 'sub' }, right));

/** Text with "#N" turned into a link to that task in the Pipeline panel. */
function withTaskLink(key, text, id) {
  if (!id) return text;
  const mark = `#${id}`;
  const at = text.indexOf(mark);
  if (at < 0) return [text, ' ', h('a', { href: pipelineTaskHref(key, id) }, mark)];
  return [text.slice(0, at), h('a', { href: pipelineTaskHref(key, id) }, mark), text.slice(at + mark.length)];
}

/**
 * The small stepper of one running task (Implement, Review, Gate, Merge; Research, Proposals, Report for research) and
 * the stage name. A task that just ended (status.finished) passes its finished steps: every dot done.
 */
function slotStepper(slot, steps = null) {
  const s = steps ?? slotSteps(slot.stage);
  const full = s.label + (slot.attempt > 1 ? `, attempt ${slot.attempt}` : '');
  return h('div', { class: 'pool-subs', role: 'img', 'aria-label': `Stage: ${full}`, title: full },
    s.dots.map((d, i) => [i > 0 ? h('b', { class: i <= s.at ? 'ok' : '' }) : null, statusDot(d)]),
    h('span', { class: 'lab' }, s.label, slot.attempt > 1 ? h('i', {}, ` ×${slot.attempt}`) : null));
}

export async function render({ view, key, rest = [] }) {
  const holder = h('div', { class: 'pool-page' });
  const top = h('div', { class: 'pool-top', 'data-part': 'pool-status' });
  const notices = h('div', { class: 'pool-notices' });
  const dash = h('section', { class: 'dash pool-dash', 'data-part': 'pool-dash', 'aria-label': 'Pool dashboard' });
  const slotsPanel = h('section', { class: 'panel pool-slots', 'data-part': 'pool-slots', 'aria-label': 'Running now' });
  const queue = h('section', { class: 'panel pool-queue', 'data-part': 'pool-queue', 'aria-label': 'Queue' });
  const events = h('section', { class: 'panel pool-events', 'data-part': 'pool-events', 'aria-label': 'Pool events' });
  const facts = h('section', { class: 'panel pool-facts', 'data-part': 'pool-facts', 'aria-label': 'Settings in effect' });
  const live = liveIndicator({ every: EVERY_S, onRefresh: () => refresh() });
  view.append(holder);
  let stopped = false;
  let items = [];
  let status = null;
  let pipelineName = '';
  get(`${base(key)}/pipelines`).then(c => { pipelineName = c.currentName || ''; if (status) dashView(); },() => { /* the meta line shows no pipeline */ });
  let counts = null;
  let showAllRows = false;
  let showAllEvents = false;
  let focusAfter = null;
  let waitFilter = null; // the legend narrows the queue to one waiting group
  let whyOpen = false;
  let stopDrag = null;
  let drawn = null;
  // #624: the page of a project that never ran shows one sentence in place of the counters, the progress and the slots.
  const nothing = h('section', { class: 'panel pool-nothing', 'data-part': 'pool-nothing', 'aria-label': 'Nothing has run' });

  const redraw = () => { topView(); dashView(); slotsView(); queueView(); eventsView(); factsView(); nothingView(); };

  function nothingView() {
    const empty = poolIsEmpty(status, items);
    nothing.hidden = !empty;
    for (const part of [dash, slotsPanel]) part.hidden = empty;
    clear(nothing);
    if (empty) put(nothing, h('h2', {}, 'Nothing has run in this project yet'), h('p', { class: 'pool-none' }, '0 done · queue empty · no events'));
  }

  // ----- the state bar: title, state chip, started, slots and branch; the live indicator and the one action -----
  function topView() {
    clear(top);
    const p = statePill(status, status?.busy);
    const { chips } = subChips(status);
    const run = runPoolButton(items.length, status?.pause);
    // One primary per view: while a Resume now button is shown, the header run button is secondary.
    const resumeShown = !!(status?.pause && !status.pause.accountProblem) || status?.subStatus === 'PausedInfrastructure' || status?.subStatus === 'PausedBudget';
    // While a run works, "Pause pool" stops new tasks and lets the started ones finish; "Pause now" stops those too.
    // Resume is in the pause block.
    // A pause has a way back (task 674): Undo calls POST pool/resume. The toast shows only after the pause request succeeded.
    const pauseUndo = text => undoToast(text, () => post(`${base(key)}/pool/resume`), { done: RESUMED, after: () => refresh(true) });
    const pause = h('button', { type: 'button', onclick: async () => { try { await post(`${base(key)}/pool/pause`); pauseUndo('The pool is paused. Running tasks finish.'); await refresh(true); } catch (e) { toast(e.message, true); } } }, 'Pause pool');
    const pauseNow = h('button', { type: 'button', title: 'Stops the running agents at once. Their work is saved and the next run goes on from it.', onclick: async () => { try { await post(`${base(key)}/pool/pause`, { now: true }); pauseUndo('The pool is pausing.'); await refresh(true); } catch (e) { toast(e.message, true); } } }, 'Pause now');
    const action = status?.busy
      ? [status?.pause ? null : pause, status?.pause?.stopsRunning ? null : pauseNow]
      : [run.hint ? h('span', { class: 'hint pool-run-hint', id: run.hint.id }, run.hint.text) : null,
        h('button', { ...run.attrs, class: resumeShown ? 'bt' : 'bt p', onclick: () => runPool(run.resume) }, run.label)];
    const sub = p.tone === 'run' && chips[0] ? ` · ${chips[0].text}` : '';
    // #648: the header is the name, the state, Updated and the one action; the rest lives in the dashboard card.
    put(top,
      h('div', { class: 'pool-state' },
        h('h1', {}, 'Pool'),
        h('span', { class: CHIP_OF[p.tone] ?? 'chip', title: summarySentence(status) }, h('span', { class: 'dot', 'aria-hidden': 'true' }), p.text + sub)),
      h('div', { class: 'pool-actions' }, action));

    clear(notices);
    const failureText = status?.busy ? null : agentFailureText(status);
    put(notices,
      failureText ? h('div', { class: 'pool-agent-failed', role: 'alert', 'data-part': 'pool-agent-failed' },
        h('p', {}, failureText),
        status.agentFailure.signIn ? h('a', { href: `#/p/${encodeURIComponent(key)}/settings` }, 'Settings → Claude Code account') : null,
        status.agentFailure.signIn ? signInButton('bt') : null) : null,
      status?.pause && !status.pause.accountProblem ? h('div', { class: 'pool-pause', role: 'status' },
        h('p', {}, h('b', {}, 'Paused. '), status.pause.reason, status.pause.retryAt ? (status.pause.restartScheduled
          ? ` A start is scheduled after ${new Date(status.pause.retryAt).toLocaleString()}.`
          : ` It can start again after ${new Date(status.pause.retryAt).toLocaleString()}.`) : ''),
        h('button', { type: 'button', class: 'bt p', onclick: async () => { try { await post(`${base(key)}/pool/resume`); await refresh(true); } catch (e) { toast(e.message, true); } } }, 'Resume now'))
        // A run still in a paused sub-status with no pause record left (#664): the run leaves it on its next look; Resume now is offered all the same.
        : (!status?.pause && (status?.subStatus === 'PausedInfrastructure' || status?.subStatus === 'PausedBudget')) ? h('div', { class: 'pool-pause', role: 'status', 'data-part': 'pool-resume-sub' },
          h('p', {}, h('b', {}, 'Paused. '), SUB_PAUSE_TEXT[status.subStatus]),
          h('button', { type: 'button', class: 'bt p', onclick: async () => { try { await post(`${base(key)}/pool/resume`); await refresh(true); } catch (e) { toast(e.message, true); } } }, 'Resume now')) : null,
      null);
    notices.hidden = notices.childElementCount === 0;
  }

  // ----- the dashboard card (#648): the warning strip on a problem, one progress, four tiles, one quiet meta line -----
  const inboxHref = () => `#/p/${encodeURIComponent(key)}/inbox`;

  function dashView() {
    clear(dash);
    const seg = progressSegments(status);
    const est = estimateLines(status);
    const s = status?.settings ?? {};
    const w = status?.waitCounts;
    const started = startedAt(status);
    // A person can hide the strip of the latest check; the next check shows again.
    const hidden = selfCheckHidden(status, hiddenCheckAt(globalThis.localStorage, key));
    const problem = hidden ? null : selfCheckBanner(status);
    const done = doneCounts(status);
    const percent = seg.total ? Math.round((seg.done / seg.total) * 100) : 0;
    const left = est ? est.main : (minutesLeft(status) ? `about ${duration(minutesLeft(status))} left` : '');
    const you = status?.waiting?.filter(x => x.group === 'you') ?? [];
    const youCount = w ? w.you : status?.parked?.length ?? 0;
    const i = status?.integration;
    const branch = i?.enabled ? (i.branch ?? `new branch from ${i.baseBranch}`) : `no integration branch, PRs go to ${i?.baseBranch ?? 'the base branch'}`;
    const finalPr = finalPrControl(key, i, () => refresh(true));
    const merged = mergedTasks(i);
    // A problem shows once, as the strip; the quiet line in the meta row is for the other states.
    const checkLine = problem ? null : selfCheckLine(status, new Date());
    // A warning of the self-check is a strip at the top too, not a line at the bottom; only an ok or a pending check stays quiet in the meta row.
    const warning = !hidden && checkLine && status.selfCheck.last?.verdict === 'warning' ? checkLine : null;
    const check = warning || hidden ? null : checkLine;
    // Task signals (ADR 0054) sit under the self-check line; they show with Autopilot mode off too.
    const signals = taskSignalLines(status, new Date());
    const hideButton = () => h('button', { type: 'button', class: 'bt g', 'data-part': 'pool-selfcheck-hide', title: 'Hide until the next self-check',
      onclick: () => { hideCheck(globalThis.localStorage, key, status.selfCheck.last.at); dashView(); } }, 'Hide');

    // The legend is the only list of counts. Done, running and "wait for you" open their lists; the waiting groups filter the queue below.
    const legend = [
      { n: seg.done, words: 'done', css: 'done', href: pipelineHref(key, false) },
      { n: seg.running, words: 'running', css: 'running', href: pipelineHref(key, true) },
      { n: seg.you, words: 'wait for you', css: 'you', href: inboxHref() },
      { n: seg.other, words: 'wait for another task', css: 'other', group: 'otherTask' },
      { n: seg.slot, words: 'wait for a slot', css: 'slot', group: 'slot' },
      { n: seg.pool, words: 'held by the pool', css: 'pool', group: 'pool' },
    ].filter((x, at) => at < 2 || x.n > 0);
    const legendItem = x => {
      const body = [h('i', { class: 'pool-seg-' + x.css, 'aria-hidden': 'true' }), h('span', { class: 'n' }, String(x.n)), ' ' + x.words];
      if (x.href) return h('a', { href: x.href, 'data-part': 'pool-legend' }, body);
      const on = waitFilter === x.group;
      return h('button', { type: 'button', class: (on ? 'on' : ''), 'aria-pressed': String(on), title: on ? 'Show the whole queue' : 'Show only these in the queue',
        'data-part': 'pool-legend', onclick: () => { waitFilter = on ? null : x.group; queueView(); dashView(); } }, body);
    };
    const bar = (n, group) => n > 0 ? h('span', { class: 'pool-seg-' + group, style: `flex:${n}` }) : null;
    const line = waitLine(status);

    const tile = (k, v, sub) => [h('div', { class: 'k' }, k), h('div', { class: 'v' }, v), h('div', { class: 's' }, sub)];
    const youTile = youCount > 0
      ? h('a', { class: 'tile att', href: inboxHref(), title: 'Open the Inbox', 'data-part': 'pool-tile-you' },
        tile('Waiting for you', String(youCount), you.length ? you.slice(0, 3).map(x => '#' + x.id).join(', ') + (you.length > 3 ? ' …' : '') : 'tasks and decisions'))
      : h('div', { class: 'tile', 'data-part': 'pool-tile-you' }, tile('Waiting for you', '0', 'nothing needs you'));

    put(dash,
      problem ? h('div', { class: 'warn', role: 'alert', 'data-part': 'pool-selfcheck-problem' },
        h('span', { class: 'warn-text' }, h('b', {}, `Self-check ${Math.max(0, Math.round((Date.now() - new Date(problem.at)) / 60000))} min ago: `), problem.reason),
        problem.action ? h('button', { type: 'button', class: 'bt g why', 'aria-expanded': String(whyOpen), onclick: () => { whyOpen = !whyOpen; dashView(); } }, 'Why?') : null,
        hideButton()) : null,
      warning ? h('div', { class: 'warn', role: 'status', 'data-part': 'pool-selfcheck-warning' }, h('span', { class: 'warn-text' }, warning), hideButton()) : null,
      problem?.action && whyOpen ? h('p', { class: 'warn-why' }, h('b', {}, 'Suggested: '), problem.action) : null,
      h('div', { class: 'prog', 'data-part': 'pool-progress', role: 'group', 'aria-label': 'Progress' },
        h('div', { class: 'ptop' },
          h('span', { class: 'big' }, `${percent}%`),
          h('span', { class: 'of' }, `${seg.done} of ${seg.total} tasks done`),
          left ? h('span', { class: 'eta' }, left) : null),
        h('div', { class: 'pool-bar', role: 'img', 'aria-label': `${seg.done} done, ${seg.running} running${line ? ', ' + line.replaceAll(' · ', ', ') : ''}` },
          seg.total === 0 ? h('span', { class: 'pool-seg-slot', style: 'flex:1' })
            : [bar(seg.done, 'done'), bar(seg.running, 'running'), bar(seg.you, 'you'), bar(seg.other, 'other'), bar(seg.slot, 'slot'), bar(seg.pool, 'pool')]),
        h('div', { class: 'leg' }, legend.map(legendItem))),
      h('div', { class: 'tiles', 'data-part': 'pool-tiles' },
        h('div', { class: 'tile' }, tile('Slots', `${workingSlots(status).length} / ${s.concurrency ?? 1}`, 'busy now')),
        h('div', { class: 'tile' }, tile('This run', counts ? `${counts.thisRunMerged} / ${counts.thisRunPlanned}` : `${done.inRun} / ${status?.progress?.total ?? 0}`, started ? `merged since ${hhmm(started)}` : 'merged')),
        youTile,
        h('div', { class: 'tile' }, tile('Agent runs today', String(status?.agentRunsToday ?? 0), s.maxAgentRuns ? `of ${s.maxAgentRuns} allowed` : 'no daily limit'))),
      // #633: one quiet line of separate items; it wraps between items, never inside one. The separators are drawn by CSS.
      h('ul', { class: 'pool-meta meta', 'data-part': 'pool-meta' }, [
        started ? h('li', {}, `Started ${hhmm(started)}`) : null,
        h('li', {}, h('code', { class: 'pool-branch' }, branch)),
        pipelineName ? h('li', { class: 'pool-pipeline', 'data-part': 'pool-pipeline', title: 'The pipeline of this project' }, `Pipeline: ${pipelineName}`) : null,
        finalPr ? h('li', {}, finalPr) : null,
        merged ? h('li', {}, merged) : null,
        // Task 804: each release with an integration branch has its own final PR.
        ...(status?.releaseIntegrations ?? []).map(r => h('li', { 'data-part': 'release-integration' },
          `Release ${r.release}: `, h('code', { class: 'pool-branch' }, r.integration.branch), ' ',
          finalPrControl(key, r.integration, () => refresh(true), r.release), mergedTasks(r.integration))),
        est?.rate ? h('li', {}, est.rate) : null,
        check ? h('li', { class: 'pool-selfcheck', 'data-part': 'pool-selfcheck', 'data-verdict': status.selfCheck.last?.verdict ?? 'none' }, check) : null].filter(Boolean)),
      signals.length ? h('ul', { class: 'pool-signals', 'data-part': 'pool-task-signals', 'aria-label': 'Task signals of the last 24 hours' },
        signals.map(x => h('li', { class: 'pool-selfcheck', 'data-verdict': x.verdict, title: x.title }, x.text))) : null);
  }

  // ----- running now: one 34px row per working slot: slot, #id and title, step dots, time -----
  function slotsView() {
    clear(slotsPanel);
    const running = workingSlots(status);
    // A task that ended a moment ago stays as a done row for two minutes, so its end is seen (status.finished).
    const finished = (status?.finished ?? []).filter(f => !running.some(s => s.id === f.id));
    put(slotsPanel, panelHead('Running now', `${running.length} / ${status?.settings?.concurrency ?? running.length}`));
    if (!running.length && !finished.length) { put(slotsPanel, h('p', { class: 'pool-none' }, 'No task is running right now.')); return; }
    const now = new Date();
    const title = s => h('div', { class: 't', title: s.title }, h('a', { class: 'id', href: pipelineTaskHref(key, s.id) }, '#' + s.id), h('span', { class: 'ttl' }, s.title));
    put(slotsPanel, running.map((s, i) => h('div', { class: 'pool-slot', 'data-id': s.id },
      h('span', { class: 'k' }, `slot ${i + 1}`),
      title(s),
      slotStepper(s),
      h('span', { class: 'num', title: s.since ? `On this task for ${elapsedText(Math.max(0, Math.floor((now - new Date(s.since)) / 60000)))}` : null }, s.since ? short(Math.max(0, Math.floor((now - new Date(s.since)) / 60000))) : ''))));
    put(slotsPanel, finished.map(f => h('div', { class: 'pool-slot done', 'data-id': f.id, 'data-part': 'pool-finished' },
      h('span', { class: 'k' }, 'done'),
      title(f),
      slotStepper(f, finishedSteps(f.outcome)),
      h('span', { class: 'num', title: `Ended at ${new Date(f.at).toLocaleTimeString()}` }, 'now'))));
  }

  // ----- the queue: rows in the pool's order, each says what it waits for -----
  const slotOf = id => (status?.slots ?? []).find(s => s.id === id);
  const position = id => items.findIndex(x => x.id === id);

  // The order is saved through the existing move endpoint: the row takes the place (position) of the row it lands on.
  // The list shows the new order at once; on an error the row goes back and a toast says why (#648).
  async function moveTo(id, targetId) {
    const target = items[position(targetId)];
    const queueBefore = status?.queue;
    if (!target || position(id) < 0 || !queueBefore || id === targetId) return;
    const order = [...queueBefore];
    const from = order.findIndex(r => r.id === id);
    const to = order.findIndex(r => r.id === targetId);
    if (from < 0 || to < 0) return;
    order.splice(to, 0, ...order.splice(from, 1));
    focusAfter = id;
    status = { ...status, queue: order };
    queueView();
    try {
      await post(`${base(key)}/pool/${encodeURIComponent(id)}/move`, { position: target.position });
      await refresh(true);
      queue.querySelector(`.pool-q[data-id="${CSS.escape(id)}"]`)?.focus(); // the page redraws from the server's order; the row keeps the focus
    }
    catch (e) { status = { ...status, queue: queueBefore }; focusAfter = id; queueView(); toast(e.message, true); }
  }

  /** The rows the queue shows: waiting rows (not the running ones), narrowed by the legend filter. */
  const queueRows = () => (status?.queue ?? []).filter(r => slotOf(r.id)?.state !== 'running'
    && (!waitFilter || (waitOf(status, r.id)?.group ?? 'slot') === waitFilter));
  let visibleIds = [];

  // The keyboard way: focus a row, Alt+Up or Alt+Down moves it one place, Alt+Home to the top.
  function onRowKey(ev) {
    if (!ev.altKey) return;
    const row = ev.target.closest?.('.pool-q');
    if (!row || ev.target !== row) return;
    const id = row.getAttribute('data-id');
    const at = visibleIds.indexOf(id);
    const to = keyTarget(ev.key, at, visibleIds.length);
    if (at < 0) return;
    ev.preventDefault();
    if (to !== null) moveTo(id, visibleIds[to]);
  }

  // The existing triage call (the Tasks page and Needs a person use it too); the job runs on its own, the page refreshes.
  async function triageAgain(id, button) {
    button.disabled = true;
    try { await post(`${base(key)}/tasks/${encodeURIComponent(id)}/triage`); toast(`Triage of #${id} started.`); await refresh(true); }
    catch (e) { toast(e.message, true); button.disabled = false; }
  }

  const GROUP_WORDS = Object.fromEntries(WAIT_GROUPS.map(([k, , words]) => [k, words]));

  function queueView() {
    clear(queue);
    const all = status?.queue ?? [];
    const rows = queueRows();
    const filterChip = waitFilter ? h('button', { type: 'button', class: 'chip pool-q-filter', 'data-part': 'pool-q-filter', title: 'Show the whole queue', onclick: () => { waitFilter = null; queueView(); dashView(); } }, GROUP_WORDS[waitFilter] ?? waitFilter, ' ×') : null;
    put(queue, panelHead('Queue', rows.length, filterChip, h('span', { class: 'pool-q-hint' }, 'drag a row to reorder · Alt+↑/↓ with the keyboard'),
      h('a', { href: `#/p/${encodeURIComponent(key)}/tasks` }, 'Add tasks')));
    visibleIds = [];
    if (!all.length) {
      put(queue, emptyState('The pool is the queue the agent works through. Add triaged tasks to it from the Tasks page.', { label: 'Pick tasks', href: `#/p/${encodeURIComponent(key)}/tasks` }, 'The pool is empty'));
      return;
    }
    if (!rows.length) { put(queue, h('p', { class: 'pool-none' }, waitFilter ? 'No task in the queue is in this group.' : 'Every task in the pool is running.')); return; }
    const win = queueWindow(rows, showAllRows);
    visibleIds = win.visible.map(r => r.id);
    const list = h('ul', { class: 'pool-q-list', role: 'list' }, win.visible.map(row => {
      const slot = slotOf(row.id);
      const interrupted = slot?.state === 'interrupted';
      const v = queueRowView(row, slot, waitOf(status, row.id));
      const reason = interrupted ? interruptedText(slot) : v.reason;
      // One short note: what it waits for. A task that is simply ready says nothing.
      const note = v.chip === 'Ready' ? '' : v.chip;
      const movable = position(row.id) >= 0;
      return h('li', { class: 'pool-q' + (interrupted ? ' interrupted' : ''), 'data-id': row.id, 'data-drag': movable ? 'on' : 'off', tabindex: '0',
        'aria-keyshortcuts': 'Alt+ArrowUp Alt+ArrowDown Alt+Home', title: [reason, slot?.detail].filter(Boolean).join('\n') || null },
      h('span', { class: 'pool-q-handle', 'aria-hidden': 'true', title: 'Drag to reorder' }, '⋮⋮'),
      h('span', { class: 'p' }, String(all.indexOf(row) + 1)),
      h('span', { class: 'pool-q-title' }, h('a', { class: 'id', href: pipelineTaskHref(key, row.id) }, '#' + row.id), h('span', { class: 'ttl', title: row.title }, row.title)),
      h('span', { class: 'pool-q-note pool-q-chip ' + v.tone, 'data-part': 'pool-q-chip' }, note),
      v.action === 'putback' ? h('button', { type: 'button', class: 'bt pool-putback', 'data-part': 'pool-q-action', onclick: () => putBack(key, row.id, { post, toast, reload: () => refresh(true) }) }, 'Put back')
        : v.action === 'triage' ? h('button', { type: 'button', class: 'bt pool-triage', 'data-part': 'pool-q-action', onclick: ev => triageAgain(row.id, ev.currentTarget) }, v.again ? 'Re-triage' : 'Triage') : h('span'));
    }));
    list.addEventListener('keydown', onRowKey);
    stopDrag?.();
    stopDrag = attachDrag(list, { onDrop: (id, to) => moveTo(id, visibleIds[to]) });
    put(queue, list);
    if (win.hidden) put(queue, h('div', { class: 'pool-more' }, h('button', { type: 'button', class: 'bt g', onclick: () => { showAllRows = true; queueView(); } }, `Show all ${rows.length}`)));
    else if (win.canCollapse) put(queue, h('div', { class: 'pool-more' }, h('button', { type: 'button', class: 'bt g', onclick: () => { showAllRows = false; queueView(); } }, 'Show fewer')));
    if (focusAfter) { queue.querySelector(`.pool-q[data-id="${CSS.escape(focusAfter)}"]`)?.focus(); }
    focusAfter = null;
  }

  // ----- events: time, event, text; newest first -----
  function eventsView() {
    clear(events);
    const win = eventWindow(status?.timeline, showAllEvents);
    put(events, panelHead('Events', null,
      (status?.timeline?.length ?? 0) > EVENT_CAP
        ? h('button', { type: 'button', class: 'bt g', onclick: () => { showAllEvents = !showAllEvents; eventsView(); } }, showAllEvents ? 'Fewer events' : `All events (${status.timeline.length})`)
        : 'newest first'));
    if (!win.rows.length) {
      put(events, h('div', { class: 'pool-empty' }, clockIcon(), h('b', {}, 'Nothing has run yet'),
        h('span', {}, 'Starts, merges and questions for you will show up here as the pool works.')));
      return;
    }
    put(events, h('ol', { class: 'pool-ev-list' }, win.rows.map(e => {
      const v = eventView(e);
      // A parked task that waits for another task or is held by the pool does not "need you" (#523).
      const wait = e.event === 'TaskParked' && e.taskId ? waitOf(status, e.taskId) : null;
      const text = wait && wait.group !== 'you' ? `#${e.taskId} parked: ${wait.text}` : v.text === e.event && e.detail ? e.detail : v.text;
      return h('li', { class: 'pool-ev ' + (wait && wait.group !== 'you' ? 'idle' : v.tone) }, h('time', { datetime: e.time }, hhmmss(e.time)), h('b', {}, e.event), h('span', { title: text }, text));
    })));
  }

  // ----- the settings in effect; Change opens the settings in a modal dialog (#618) -----
  let dialog = null;
  const reloadBehind = () => refresh(true);
  async function openEditor() {
    if (dialog) return;
    let session = null;
    try {
      const extra = await unattended.render({ key, reload: reloadBehind, onSubmit: () => dialog?.submit() });
      session = extra;
      dialog = openSettingsDialog({
        // The dialog is gone: draw the card behind from the newest read (live refreshes redraw it behind the dialog; this makes sure it shows the state after the last save or schedule action).
        onClose: async () => { dialog = null; drawn = null; await refresh(true); },
        content: [extra.element, modelPanel({ url: `${base(key)}/pool/models`, level: 'pool' })],
        isDirty: () => session.dirty(),
        returnFocus: () => facts.querySelector('[data-part="pool-change"]'),
        save: async () => {
          const problems = await saveSession(session, change => putJson(`${base(key)}/settings`, change));
          if (!problems.length) toast('Pool settings saved.');
          return problems;
        },
      });
    } catch (e) { dialog = null; toast(e.message, true); }
  }

  function factsView() {
    clear(facts);
    const s = status?.settings;
    if (!s) return;
    const change = h('button', { type: 'button', class: 'bt g', 'data-part': 'pool-change', 'aria-haspopup': 'dialog', onclick: openEditor }, 'Change');
    const row = (k, v) => [h('dt', {}, k), h('dd', {}, v)];
    const overlap = { off: 'never wait', 'serial-list': 'hot files only', strict: 'any shared path' }[s.overlap ?? 'off'] ?? s.overlap;
    put(facts, panelHead('Settings in effect', null, change),
      h('dl', { class: 'facts' },
        status.release ? row('Release of the run', releaseName(status.release)) : null,
        row('Slots', `${s.concurrency} of ${s.maxConcurrency}`),
        row('Retries', String(s.retries ?? 0)),
        row('File overlap', [overlap, s.overlap === 'serial-list' && s.serialPaths?.length ? ` · ${s.serialPaths.join(', ')}` : ''].join('')),
        row('Without a person', s.unattended ? `on${s.masterEnabled ? ', the pool master answers' : ''}` : 'off'),
        row('Always a person', (s.alwaysAsk ?? []).join(' · ') || 'nothing'),
        row('Agent runs a day', s.maxAgentRuns ? String(s.maxAgentRuns) : 'no limit'),
        row('Stop at usage', `${s.stopAtUsagePercent} %`)));
  }

  /** Reads the real queue and the live parts of the page again. The settings fields are left alone. */
  async function refresh(loud = false) {
    try {
      // One status request feeds both this page and the unattended panel.
      const [next, nextStatus, nextTasks] = await Promise.all([
        get(releaseUrl(key, `${base(key)}/pool${loud ? '?fresh=true' : ''}`)), get(`${base(key)}/pool/status`), get(releaseUrl(key, `${base(key)}/pool/tasks`)).catch(() => null)]);
      if (stopped) return; // the page was left (another project, another tab) while this read was out
      live.beat(true);
      // Draw again only when something changed: a redraw drops the focus from the button a person tabbed to.
      const signature = JSON.stringify([next, nextStatus, nextTasks?.counts]);
      if (signature === drawn) { if (!stopped) slotsView(); return; }
      drawn = signature;
      items = next;
      status = nextStatus;
      counts = nextTasks?.counts ?? null;
      redraw();
    } catch (e) { live.beat(false); if (loud) toast(e.message, true); }
  }

  // ----- the run confirmation -----
  async function runPool(resume = false) {
    await refresh(true);
    if (!items.length) { toast('The pool is empty. Add tasks to it first.', true); return; }
    const s = status.settings;
    const c = readinessCounts(status?.queue);
    const total = status.queue.length;
    const estimate = estimateAgentRuns(total);
    const used = status.agentRunsToday ?? 0;
    const i = status.integration;
    const limit = h('input', { type: 'number', min: 1, step: 1, placeholder: 'all', class: 'pool-num', 'aria-label': 'Most tasks to try, empty for all' });
    const words = waitLine(status) || [c.ready && `${c.ready} ready`, c.waits && `${c.waits} wait${c.waits === 1 ? 's' : ''} for another`, c.notTriaged && `${c.notTriaged} not triaged`, c.needsAnswer && `${c.needsAnswer} ${c.needsAnswer === 1 ? 'needs' : 'need'} an answer`, c.parked && `${c.parked} waiting for you`].filter(Boolean).join(', ');
    const row = (label, ...content) => [h('dt', {}, label), h('dd', {}, ...content)];
    const chip = text => h('span', { class: 'pool-chip' }, text);
    // The branch the run would use follows the release picked in the dialog.
    const branchCell = h('div', { 'data-part': 'run-branch' });
    let runRelease = null;
    const drawBranch = () => {
      const picked = runRelease?.value();
      const from = picked ? releaseBranch(key, picked) : null;
      const target = from ?? i.baseBranch;
      const branch = from ? status.releaseIntegrations?.find(r => r.release === picked)?.integration.branch : i.branch;
      put(clear(branchCell), i.enabled
        ? [h('code', {}, branch ?? `new branch from ${target}`), h('br'), h('span', { class: 'muted' }, `One final draft PR into ${target}. A person merges it.`)]
        : [`None. Each task PR goes straight to ${target}.`, h('br'), h('span', { class: 'muted' }, 'A person merges every one.')]);
    };
    runRelease = runReleaseControl(key, drawBranch);
    drawBranch();
    const ok = await ask({
      title: 'Run this pool?', confirm: 'Confirm and run',
      body: [
        h('p', { class: 'muted' }, 'Nothing starts until you confirm.'),
        h('dl', { class: 'pool-sum' },
          row('Tasks', h('b', {}, `${total} in order.`), ` ${words}.`, c.needsAnswer || c.parked ? ' Those that need an answer will wait for you.' : null),
          row('Agent runs', `About `, h('b', {}, String(estimate)), s.maxAgentRuns ? ` of the ${s.maxAgentRuns} allowed per day` : '. No daily limit is set',
            used ? `; ${used} already used in the last 24 hours.` : '.', s.maxAgentRuns && estimate + used > s.maxAgentRuns ? ' The pool stops starting tasks at the limit.' : null),
          runRelease ? row('Release', runRelease.element) : null,
          row('Integration branch', branchCell),
          row('Settings used', h('span', { class: 'pool-chips-plain' },
            chip(`${s.concurrency} ${s.concurrency === 1 ? 'agent' : 'agents'} at once`), chip(`Without a person: ${s.unattended ? 'on' : 'off'}`),
            chip(`Stop at ${s.stopAtUsagePercent}% of the limit`), chip(s.maxAgentRuns ? `Up to ${s.maxAgentRuns} agent runs per day` : 'No daily limit'))),
          row('Most tasks', limit, h('span', { class: 'hint' }, ' Leave empty to try all.')),
          row('Starts', 'Now.')),
      ],
    });
    if (!ok) return;
    try {
      await post(`${base(key)}/pool/run`, { limit: limit.value ? Number(limit.value) : null, resume, ...(runRelease ? { release: runRelease.value() } : {}) });
      toast(resume ? 'Pause lifted and pool run started. Follow it on the Pipeline page.' : 'Pool run started. Follow it on the Pipeline page.');
      await load();
    } catch (e) { toast(e.message, true); }
  }

  async function load() {
    const [nextItems, nextStatus, nextTasks, nextInsights] = await Promise.all([get(releaseUrl(key, `${base(key)}/pool`)), get(`${base(key)}/pool/status`), get(releaseUrl(key, `${base(key)}/pool/tasks`)).catch(() => null), get(releaseUrl(key, `${base(key)}/insights`)).catch(() => null)]);
    items = nextItems;
    status = nextStatus;
    counts = nextTasks?.counts ?? null;
    drawn = JSON.stringify([items, status, counts]);
    clear(holder);
    live.beat(true);
    redraw();
    holder.append(top, notices, poolBanner(), nothing, dash,
      h('div', { class: 'pool-cols' },
        h('div', { class: 'pool-col' }, slotsPanel, queue),
        h('div', { class: 'pool-col' }, events, facts)),
      ...(nextInsights ? [insightsPanel(nextInsights)] : []));
  }

  await load();
  // #/p/<key>/pool/run (the Pipeline tab's "Run pool") opens the confirm dialog at once, unless the Run button is disabled.
  if (rest[0] === 'run') {
    const run = runPoolButton(items.length, status?.pause);
    if (!run.attrs.disabled) runPool(run.resume).catch(e => toast(e.message, true));
  }
  mountLive(live);
  live.start();
  return () => { stopped = true; live.stop(); stopDrag?.(); if (dialog) { const d = dialog; dialog = null; d.discard(); } };
}
