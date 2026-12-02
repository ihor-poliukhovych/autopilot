import { get, post, put as putJson, del } from './api.js';
import { openSettingsDialog, saveSession } from './pooleditor.js';
import { h, clear, put, toast, emptyState, ask, liveIndicator } from './dom.js';
import { statusDot } from './ui.js';
import { pipelineHref, pipelineTaskHref } from './pipelinelink.js';
import * as unattended from './poolunattended.js';
import { modelPanel } from './modelpanel.js';
import { selfCheckLine, selfCheckBanner } from './poolselfcheck.js';
import { runPoolButton } from './poolrun.js';
import { signInButton } from './claudeaccount.js';
import { finalPrControl, mergedTasks } from './poolintegration.js';
import { poolBanner } from './settingsautopilot.js';
import {
  statePill, subChips, progressSegments, rowPill, queueWindow, eventView, eventWindow,
  readinessCounts, waitingPlace, estimateAgentRuns, startedAt, EVENT_CAP, workingSlots, doneCounts,
  interruptedText, agentFailureText, queueRowView, poolIsEmpty, putBack, summarySentence, waitChips, waitLine, waitOf, estimateLines, slotSteps, elapsedText,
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
const dotsIcon = () => svg({ fill: 'currentColor' }, ['circle', { cx: 8, cy: 3, r: 1.4 }], ['circle', { cx: 8, cy: 8, r: 1.4 }], ['circle', { cx: 8, cy: 13, r: 1.4 }]);
const clockIcon = () => svg({ viewBox: '0 0 28 28', width: 28, height: 28, fill: 'none', stroke: 'currentColor', 'stroke-width': 1.6 }, ['circle', { cx: 14, cy: 14, r: 11 }], ['path', { d: 'M14 8v6l4 2.5' }]);

const hhmm = iso => new Date(iso).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
const hhmmss = iso => new Date(iso).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false });
const plural = (n, one, many) => `${n} ${n === 1 ? one : many ?? one + 's'}`;
// "1h 16m", "50m": the short time of the board's slot rows.
const short = minutes => (minutes < 60 ? `${minutes}m` : `${Math.floor(minutes / 60)}h ${minutes % 60}m`);
// Pill tones of poolstatus.js as states of the shared status dot.
const DOT_OF = { run: 'now', ok: 'ok', need: 'human', warn: 'wait', bad: 'wait', idle: '' };
const CHIP_OF = { run: 'chip run', ok: 'chip ok', need: 'chip warn', warn: 'chip warn', bad: 'chip bad', idle: 'chip' };

// ---- the "..." menu: one open at a time, arrow keys move, Escape closes and gives the focus back ----
let menuOpen = false;
let afterMenu = null;

function kebab(label, entries, { upward = false, id = null } = {}) {
  const button = h('button', { type: 'button', class: 'pool-kebab', 'aria-label': label, 'aria-haspopup': 'menu', 'aria-expanded': 'false', 'data-id': id }, dotsIcon());
  const wrap = h('span', { class: 'pool-menu-wrap' }, button);
  let menu = null;
  const outside = ev => { if (!wrap.contains(ev.target)) close(false); };
  const close = refocus => {
    if (!menu) return;
    menu.remove();
    menu = null;
    button.setAttribute('aria-expanded', 'false');
    document.removeEventListener('pointerdown', outside, true);
    menuOpen = false;
    if (refocus) button.focus();
    const later = afterMenu;
    afterMenu = null;
    later?.();
  };
  const open = () => {
    menu = h('div', { class: 'pool-menu' + (upward ? ' up' : ''), role: 'menu', 'aria-label': label },
      entries.map(e => e === '-' ? h('hr', { role: 'separator' }) : h('button', {
        type: 'button', role: 'menuitem', tabindex: '-1', disabled: e.disabled, class: 'pool-menu-item' + (e.danger ? ' danger' : ''),
        onclick: () => { close(false); e.run(); },
      }, e.label)));
    const items = () => [...menu.querySelectorAll('[role="menuitem"]:not(:disabled)')];
    menu.addEventListener('keydown', ev => {
      const list = items();
      const at = list.indexOf(document.activeElement);
      const go = i => { ev.preventDefault(); list[(i + list.length) % list.length]?.focus(); };
      if (ev.key === 'ArrowDown') go(at + 1);
      else if (ev.key === 'ArrowUp') go(at - 1);
      else if (ev.key === 'Home') go(0);
      else if (ev.key === 'End') go(list.length - 1);
      else if (ev.key === 'Escape') { ev.preventDefault(); ev.stopPropagation(); close(true); }
      else if (ev.key === 'Tab') close(false);
    });
    wrap.append(menu);
    button.setAttribute('aria-expanded', 'true');
    menuOpen = true;
    document.addEventListener('pointerdown', outside, true);
    items()[0]?.focus();
  };
  button.addEventListener('click', () => { if (menu) close(true); else open(); });
  return wrap;
}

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

/** The small stepper of one running task: Implement, Review, Gate, Merge, and the stage name. */
function slotStepper(slot) {
  const s = slotSteps(slot.stage);
  const full = s.label + (slot.attempt > 1 ? `, attempt ${slot.attempt}` : '');
  return h('div', { class: 'pool-subs', role: 'img', 'aria-label': `Stage: ${full}`, title: full },
    s.dots.map((d, i) => [i > 0 ? h('b', { class: i <= s.at ? 'ok' : '' }) : null, statusDot(d)]),
    h('span', { class: 'lab' }, s.label, slot.attempt > 1 ? h('i', {}, ` ×${slot.attempt}`) : null));
}

export async function render({ view, key, rest = [] }) {
  const holder = h('div', { class: 'pool-page' });
  const top = h('div', { class: 'pool-top', 'data-part': 'pool-status' });
  const notices = h('div', { class: 'pool-notices' });
  const selfCheck = h('div');
  const tiles = h('div', { class: 'pool-tiles', 'data-part': 'pool-tiles' });
  const progress = h('section', { class: 'panel pool-progress', 'data-part': 'pool-progress', 'aria-label': 'Progress' });
  const slotsPanel = h('section', { class: 'panel pool-slots', 'data-part': 'pool-slots', 'aria-label': 'Running now' });
  const queue = h('section', { class: 'panel pool-queue', 'data-part': 'pool-queue', 'aria-label': 'Queue' });
  const events = h('section', { class: 'panel pool-events', 'data-part': 'pool-events', 'aria-label': 'Pool events' });
  const facts = h('section', { class: 'panel pool-facts', 'data-part': 'pool-facts', 'aria-label': 'Settings in effect' });
  const live = liveIndicator({ every: EVERY_S, onRefresh: () => refresh() });
  view.append(holder);
  let stopped = false;
  let items = [];
  let status = null;
  let counts = null;
  let showAllRows = false;
  let showAllEvents = false;
  let focusAfter = null;
  let drawn = null;
  // #624: the page of a project that never ran shows one sentence in place of the counters, the progress and the slots.
  const nothing = h('section', { class: 'panel pool-nothing', 'data-part': 'pool-nothing', 'aria-label': 'Nothing has run' });

  const redraw = () => { topView(); tilesView(); progressView(); slotsView(); queueView(); eventsView(); factsView(); nothingView(); };

  function nothingView() {
    const empty = poolIsEmpty(status, items);
    nothing.hidden = !empty;
    for (const part of [tiles, progress, slotsPanel]) part.hidden = empty;
    clear(nothing);
    if (empty) put(nothing, h('h2', {}, 'Nothing has run in this project yet'), h('p', { class: 'pool-none' }, '0 done · queue empty · no events'));
  }

  // ----- the state bar: title, state chip, started, slots and branch; the live indicator and the one action -----
  function topView() {
    clear(top);
    const p = statePill(status, status?.busy);
    const { chips } = subChips(status);
    const started = startedAt(status);
    const i = status?.integration;
    const branch = i?.enabled ? (i.branch ?? `new branch from ${i.baseBranch}`) : `no integration branch, PRs go to ${i?.baseBranch ?? 'the base branch'}`;
    const finalPr = finalPrControl(key, i, () => refresh(true));
    const merged = mergedTasks(i);
    const run = runPoolButton(items.length, status?.pause);
    // While a run works, "Pause pool" stops new tasks and lets the started ones finish; "Pause now" stops those too.
    // Resume is in the pause block.
    const pause = h('button', { type: 'button', onclick: async () => { try { await post(`${base(key)}/pool/pause`); await refresh(true); } catch (e) { toast(e.message, true); } } }, 'Pause pool');
    const pauseNow = h('button', { type: 'button', title: 'Stops the running agents at once. Their work is saved and the next run goes on from it.', onclick: async () => { try { await post(`${base(key)}/pool/pause`, { now: true }); await refresh(true); } catch (e) { toast(e.message, true); } } }, 'Pause now');
    const action = status?.busy
      ? [status?.pause ? null : pause, status?.pause?.stopsRunning ? null : pauseNow]
      : [run.hint ? h('span', { class: 'hint pool-run-hint', id: run.hint.id }, run.hint.text) : null,
        h('button', { ...run.attrs, onclick: () => runPool(run.resume) }, run.label)];
    const sub = p.tone === 'run' && chips[0] ? ` · ${chips[0].text}` : '';
    const total = (status?.queue ?? items).length;
    put(top,
      h('div', { class: 'pool-state' },
        h('h1', {}, 'Pool'),
        h('span', { class: CHIP_OF[p.tone] ?? 'chip', title: summarySentence(status) }, h('span', { class: 'dot', 'aria-hidden': 'true' }), p.text + sub),
        // #633: one line of separate items; it wraps between items, never inside one. The separators are drawn by CSS.
        h('ul', { class: 'pool-meta', 'data-part': 'pool-meta' }, [
          h('li', {}, started ? `started ${hhmm(started)}` : plural(total, 'task') + ' in the pool'),
          h('li', {}, plural(status?.settings?.concurrency ?? 1, 'slot')),
          h('li', {}, h('code', { class: 'pool-branch' }, branch)),
          finalPr ? h('li', {}, finalPr) : null,
          merged ? h('li', {}, merged) : null].filter(Boolean))),
      h('div', { class: 'pool-actions' }, live, action,
        kebab('More pool actions', [
          { label: 'Add tasks', run: () => { location.hash = `#/p/${encodeURIComponent(key)}/tasks`; } },
          { label: 'Open the Pipeline', run: () => { location.hash = pipelineHref(key, !!status?.busy); } },
        ])));

    clear(notices);
    const problem = selfCheckBanner(status);
    const failureText = status?.busy ? null : agentFailureText(status);
    put(notices,
      failureText ? h('div', { class: 'pool-agent-failed', role: 'alert', 'data-part': 'pool-agent-failed' },
        h('p', {}, failureText),
        status.agentFailure.signIn ? h('a', { class: 'btn outline sm', href: `#/p/${encodeURIComponent(key)}/settings` }, 'Settings → Claude Code account') : null,
        status.agentFailure.signIn ? signInButton('sm') : null) : null,
      status?.pause && !status.pause.accountProblem ? h('div', { class: 'pool-pause', role: 'status' },
        h('p', {}, h('b', {}, 'Paused. '), status.pause.reason, status.pause.retryAt ? (status.pause.restartScheduled
          ? ` A start is scheduled after ${new Date(status.pause.retryAt).toLocaleString()}.`
          : ` It can start again after ${new Date(status.pause.retryAt).toLocaleString()}.`) : ''),
        h('button', { type: 'button', class: 'sm', onclick: async () => { try { await post(`${base(key)}/pool/resume`); await refresh(true); } catch (e) { toast(e.message, true); } } }, 'Resume now')) : null,
      problem ? h('div', { class: 'pool-selfcheck-problem', role: 'alert', 'data-part': 'pool-selfcheck-problem' },
        h('p', {}, h('b', {}, 'Self-check found a problem. '), problem.reason),
        problem.action ? h('p', { class: 'small' }, h('b', {}, 'Suggested: '), problem.action) : null) : null);
    notices.hidden = notices.childElementCount === 0;
    // A problem shows once, as the banner; the line is for the other states.
    const check = problem ? null : selfCheckLine(status, new Date());
    clear(selfCheck);
    if (check) put(selfCheck, h('p', { class: 'pool-selfcheck', 'data-part': 'pool-selfcheck', 'data-verdict': status.selfCheck.last?.verdict ?? 'none' }, check));
  }

  // ----- six number tiles -----
  function tilesView() {
    clear(tiles);
    const s = status?.settings ?? {};
    const w = status?.waitCounts;
    const est = estimateLines(status);
    const you = status?.waiting?.filter(x => x.group === 'you') ?? [];
    const tile = (k, v, sub, extraClass = '') => h('div', { class: 'tile' + extraClass }, h('div', { class: 'k' }, k), h('div', { class: 'v' }, v), h('div', { class: 's' }, sub));
    const youSub = you.length
      ? [you.slice(0, 3).map(x => '#' + x.id).join(', ') + (you.length > 3 ? ' …' : ''), ', ', h('a', { href: `#/p/${encodeURIComponent(key)}/inbox` }, 'in the Inbox')]
      : 'nothing needs you';
    put(tiles,
      tile('Running', `${workingSlots(status).length} / ${s.concurrency ?? 1}`, 'slots busy'),
      tile('This run', counts ? `${counts.thisRunMerged} / ${counts.thisRunPlanned}` : `${doneCounts(status).inRun} / ${status?.progress?.total ?? 0}`, 'done'),
      tile('Done', est?.percent ?? '–', est ? (est.range ? [est.main, h('br'), h('span', { class: 'muted' }, est.range)] : est.main) : `${doneCounts(status).total} merged`, ' pct'),
      tile('Queue', String(w ? w.slot : readinessCounts(status?.queue).ready), 'waiting for a slot'),
      tile('Waiting for you', String(w ? w.you : status?.parked?.length ?? 0), youSub, (w ? w.you : status?.parked?.length) ? ' red' : ''),
      tile('Agent runs today', String(status?.agentRunsToday ?? 0), s.maxAgentRuns ? `of ${s.maxAgentRuns} allowed` : 'no daily limit'));
  }

  // ----- progress: percent and time left, chips next to Running, one bar segment per group, the waiting line and the estimate -----
  function progressView() {
    clear(progress);
    const seg = progressSegments(status);
    const est = estimateLines(status);
    const { lead, chips } = subChips(status);
    const bar = (n, group) => n > 0 ? h('span', { class: 'pool-seg-' + group, style: `flex:${n}` }) : null;
    const empty = seg.total === 0;
    const done = doneCounts(status);
    const line = waitLine(status);
    put(progress,
      panelHead('Progress', null, null),
      h('div', { class: 'pool-progress-body' },
        // Owner, 30 Nov: the percent and the time left are in the Done tile only; the panel does not repeat them.
        h('div', { class: 'pool-chips' }, h('span', { class: 'pool-lead' }, lead),
          // The waiting chips of #523 replace the run's own "waiting for a slot" count.
          chips.filter(c => !(status?.waitCounts && c.text.endsWith('waiting for a slot'))).map(c => h('span', { class: (CHIP_OF[c.tone] ?? 'chip') + ' sm', title: c.title ?? null }, c.tone === 'run' ? h('span', { class: 'dot', 'aria-hidden': 'true' }) : null, c.text)),
          waitChips(status).map(c => h('span', { class: 'chip sm wait-' + c.group }, c.text))),
        h('div', { class: 'pool-bar', role: 'img', 'aria-label': `${seg.done} done, ${seg.running} running${line ? ', ' + line.replaceAll(' · ', ', ') : ''}` },
          empty ? h('span', { class: 'pool-seg-slot', style: 'flex:1' })
            : [bar(seg.done, 'done'), bar(seg.running, 'running'), bar(seg.you, 'you'), bar(seg.other, 'other'), bar(seg.slot, 'slot'), bar(seg.pool, 'pool')]),
        h('div', { class: 'pool-stat' },
          h('span', {}, h('b', {}, `${done.total} done`), ` (${done.inRun} in this run)`, line ? ` · ${line}` : ''),
          est?.excluded ? h('span', { class: 'pool-estimate' }, est.excluded) : null),
        est?.budget || est?.rate ? h('p', { class: 'pool-budget' }, [est.rate, est.budget].filter(Boolean).join(' · ')) : null));
  }

  // ----- running now: one row per working slot with its small stepper -----
  function slotsView() {
    clear(slotsPanel);
    const running = workingSlots(status);
    const started = startedAt(status);
    put(slotsPanel, panelHead('Running now', running.length, started ? `since ${hhmm(started)}` : null));
    if (!running.length) { put(slotsPanel, h('p', { class: 'pool-none' }, 'No task is running right now.')); return; }
    const now = new Date();
    put(slotsPanel, running.map((s, i) => h('div', { class: 'pool-slot', 'data-id': s.id },
      h('span', { class: 'k' }, `slot ${i + 1}`),
      h('div', { class: 't' }, h('a', { class: 'id', href: pipelineTaskHref(key, s.id) }, '#' + s.id), h('span', { class: 'ttl', title: s.title }, s.title)),
      slotStepper(s),
      h('span', { class: 'num', title: s.since ? `On this task for ${elapsedText(Math.max(0, Math.floor((now - new Date(s.since)) / 60000)))}` : null }, s.since ? short(Math.max(0, Math.floor((now - new Date(s.since)) / 60000))) : ''))));
  }

  // ----- the queue: rows in the pool's order, each says what it waits for -----
  const slotOf = id => (status?.slots ?? []).find(s => s.id === id);
  const position = id => items.findIndex(x => x.id === id);

  async function move(id, to) {
    focusAfter = id;
    try { await post(`${base(key)}/pool/${encodeURIComponent(id)}/move`, { position: to }); await refresh(true); }
    catch (e) { toast(e.message, true); }
  }

  function rowMenu(row, rank, total) {
    const at = position(row.id);
    const inPool = at >= 0;
    return kebab(`Actions for #${row.id}`, [
      { label: 'Move to top', disabled: !inPool || at === 0, run: () => move(row.id, items[0].position) },
      { label: 'Move up', disabled: !inPool || at === 0, run: () => move(row.id, items[at - 1].position) },
      { label: 'Move down', disabled: !inPool || at === items.length - 1, run: () => move(row.id, items[at + 1].position) },
      '-',
      { label: 'Open task', run: () => { location.hash = `#/p/${encodeURIComponent(key)}/tasks/${encodeURIComponent(row.id)}`; } },
      { label: 'Remove from pool', danger: true, disabled: !inPool, run: async () => {
        focusAfter = '';
        try { await del(`${base(key)}/pool/${encodeURIComponent(row.id)}`); await refresh(true); } catch (e) { toast(e.message, true); }
      } },
    ], { upward: total > 3 && rank >= total - 2, id: row.id });
  }

  // The existing triage call (the Tasks page and Needs a person use it too); the job runs on its own, the page refreshes.
  async function triageAgain(id, button) {
    button.disabled = true;
    try { await post(`${base(key)}/tasks/${encodeURIComponent(id)}/triage`); toast(`Triage of #${id} started.`); await refresh(true); }
    catch (e) { toast(e.message, true); button.disabled = false; }
  }

  function queueView() {
    clear(queue);
    const all = status?.queue ?? [];
    const rows = all.filter(r => slotOf(r.id)?.state !== 'running');
    put(queue, panelHead('Queue', rows.length, 'in the order the pool takes them',
      h('a', { class: 'btn sm', href: `#/p/${encodeURIComponent(key)}/tasks` }, 'Add tasks')));
    if (!all.length) {
      put(queue, emptyState('The pool is the queue the agent works through. Add triaged tasks to it from the Tasks page.', { label: 'Pick tasks', href: `#/p/${encodeURIComponent(key)}/tasks` }, 'The pool is empty'));
      return;
    }
    if (!rows.length) { put(queue, h('p', { class: 'pool-none' }, 'Every task in the pool is running.')); return; }
    const win = queueWindow(rows, showAllRows);
    put(queue, h('ul', { class: 'pool-q-list' }, win.visible.map((row, rank) => {
      const slot = slotOf(row.id);
      const interrupted = slot?.state === 'interrupted';
      const v = queueRowView(row, slot, waitOf(status, row.id));
      const reason = interrupted ? interruptedText(slot) : v.reason;
      return h('li', { class: 'pool-q' + (interrupted ? ' interrupted' : ''), 'data-id': row.id },
        h('span', { class: 'p' }, String(all.indexOf(row) + 1)),
        h('a', { class: 'id', href: pipelineTaskHref(key, row.id) }, '#' + row.id),
        h('div', { class: 'pool-q-main' },
          h('span', { class: 'pool-q-title', title: slot?.detail ? `${row.title}
${slot.detail}` : row.title }, row.title),
          reason ? h('span', { class: 'pool-q-reason', 'data-part': 'pool-q-reason' }, withTaskLink(key, reason, v.waitsFor)) : null),
        h('span', { class: (CHIP_OF[v.tone] ?? 'chip') + ' sm pool-q-chip', 'data-part': 'pool-q-chip' }, v.chip),
        v.action === 'putback' ? h('button', { type: 'button', class: 'sm pool-putback', 'data-part': 'pool-q-action', onclick: () => putBack(key, row.id, { post, toast, reload: () => refresh(true) }) }, 'Put back')
          : v.action === 'triage' ? h('button', { type: 'button', class: 'sm pool-triage', 'data-part': 'pool-q-action', onclick: ev => triageAgain(row.id, ev.currentTarget) }, v.again ? 'Triage again' : 'Triage') : null,
        rowMenu(row, rank, win.visible.length));
    })));
    if (win.hidden) put(queue, h('div', { class: 'pool-more' }, h('button', { type: 'button', class: 'link', onclick: () => { showAllRows = true; queueView(); } }, `Show all ${rows.length}`)));
    else if (win.canCollapse) put(queue, h('div', { class: 'pool-more' }, h('button', { type: 'button', class: 'link', onclick: () => { showAllRows = false; queueView(); } }, 'Show fewer')));
    if (focusAfter) { queue.querySelector(`.pool-kebab[data-id="${CSS.escape(focusAfter)}"]`)?.focus(); }
    focusAfter = null;
  }

  // ----- events: time, event, text; newest first -----
  function eventsView() {
    clear(events);
    const win = eventWindow(status?.timeline, showAllEvents);
    put(events, panelHead('Events', null,
      (status?.timeline?.length ?? 0) > EVENT_CAP
        ? h('button', { type: 'button', class: 'link', onclick: () => { showAllEvents = !showAllEvents; eventsView(); } }, showAllEvents ? 'Fewer events' : `All events (${status.timeline.length})`)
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
    const change = h('button', { type: 'button', class: 'link', 'data-part': 'pool-change', 'aria-haspopup': 'dialog', onclick: openEditor }, 'Change');
    const row = (k, v) => [h('dt', {}, k), h('dd', {}, v)];
    const overlap = { off: 'never wait', 'serial-list': 'hot files only', strict: 'any shared path' }[s.overlap ?? 'off'] ?? s.overlap;
    put(facts, panelHead('Settings in effect', null, change),
      h('dl', { class: 'facts' },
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
        get(`${base(key)}/pool${loud ? '?fresh=true' : ''}`), get(`${base(key)}/pool/status`), get(`${base(key)}/pool/tasks`).catch(() => null)]);
      if (stopped) return; // the page was left (another project, another tab) while this read was out
      live.beat(true);
      // Draw again only when something changed: a redraw drops the focus from the button a person tabbed to.
      const signature = JSON.stringify([next, nextStatus, nextTasks?.counts]);
      if (signature === drawn) { if (!stopped) slotsView(); return; }
      drawn = signature;
      items = next;
      status = nextStatus;
      counts = nextTasks?.counts ?? null;
      if (menuOpen) afterMenu = redraw; // never pull an open menu away from under the pointer
      else redraw();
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
    const ok = await ask({
      title: 'Run this pool?', confirm: 'Confirm and run',
      body: [
        h('p', { class: 'muted' }, 'Nothing starts until you confirm.'),
        h('dl', { class: 'pool-sum' },
          row('Tasks', h('b', {}, `${total} in order.`), ` ${words}.`, c.needsAnswer || c.parked ? ' Those that need an answer will wait for you.' : null),
          row('Agent runs', `About `, h('b', {}, String(estimate)), s.maxAgentRuns ? ` of the ${s.maxAgentRuns} allowed per day` : '. No daily limit is set',
            used ? `; ${used} already used in the last 24 hours.` : '.', s.maxAgentRuns && estimate + used > s.maxAgentRuns ? ' The pool stops starting tasks at the limit.' : null),
          row('Integration branch', i.enabled
            ? [h('code', {}, i.branch ?? `new branch from ${i.baseBranch}`), h('br'), h('span', { class: 'muted' }, `One final draft PR into ${i.baseBranch}. A person merges it.`)]
            : [`None. Each task PR goes straight to ${i.baseBranch}.`, h('br'), h('span', { class: 'muted' }, 'A person merges every one.')]),
          row('Settings used', h('span', { class: 'pool-chips-plain' },
            chip(`${s.concurrency} ${s.concurrency === 1 ? 'agent' : 'agents'} at once`), chip(`Without a person: ${s.unattended ? 'on' : 'off'}`),
            chip(`Stop at ${s.stopAtUsagePercent}% of the limit`), chip(s.maxAgentRuns ? `Up to ${s.maxAgentRuns} agent runs per day` : 'No daily limit'))),
          row('Most tasks', limit, h('span', { class: 'hint' }, ' Leave empty to try all.')),
          row('Starts', 'Now.')),
      ],
    });
    if (!ok) return;
    try {
      await post(`${base(key)}/pool/run`, { limit: limit.value ? Number(limit.value) : null, resume });
      toast(resume ? 'Pause lifted and pool run started. Follow it on the Pipeline page.' : 'Pool run started. Follow it on the Pipeline page.');
      await load();
    } catch (e) { toast(e.message, true); }
  }

  async function load() {
    const [nextItems, nextStatus, nextTasks] = await Promise.all([get(`${base(key)}/pool`), get(`${base(key)}/pool/status`), get(`${base(key)}/pool/tasks`).catch(() => null)]);
    items = nextItems;
    status = nextStatus;
    counts = nextTasks?.counts ?? null;
    drawn = JSON.stringify([items, status, counts]);
    clear(holder);
    live.beat(true);
    redraw();
    holder.append(top, notices, poolBanner(), selfCheck, nothing, tiles, progress,
      h('div', { class: 'pool-cols' },
        h('div', { class: 'pool-col' }, slotsPanel, queue),
        h('div', { class: 'pool-col' }, events, facts)));
  }

  await load();
  // #/p/<key>/pool/run (the Pipeline tab's "Run pool") opens the confirm dialog at once, unless the Run button is disabled.
  if (rest[0] === 'run') {
    const run = runPoolButton(items.length, status?.pause);
    if (!run.attrs.disabled) runPool(run.resume).catch(e => toast(e.message, true));
  }
  live.start();
  return () => { stopped = true; live.stop(); menuOpen = false; afterMenu = null; if (dialog) { const d = dialog; dialog = null; d.discard(); } };
}
