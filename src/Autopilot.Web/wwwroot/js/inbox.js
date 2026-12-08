import { get, post } from './api.js';
import { releaseUrl } from './release.js';
import { h, clear, put, toast, undoToast, ask, emptyState, liveIndicator, mountLive, clock } from './dom.js';
import { answerText, readDraft, writeDraft, triageAndWait } from './needs.js';
import { signInButton } from './claudeaccount.js';
import { pipelineTaskHref } from './pipelinelink.js';

// The Inbox (#573, GoOps look): "Waits for you" (a pool pause, parked tasks and questions, oldest first) next to
// "Answered by the master" (the answers of the pool master, newest first, older days too, each with Undo). The oldest question is open and
// highlighted; "Answer" opens another one. Picking an option only selects it; Save answer saves it.

const base = key => `/projects/${encodeURIComponent(key)}`;
const letter = index => String.fromCharCode(65 + index);

/** Keeps the count badge on the Inbox tab equal to the list; no badge when nothing waits. */
function setBadge(key, count) {
  const link = globalThis.document?.querySelector?.(`#tabs a[href="#/p/${encodeURIComponent(key)}/inbox"]`);
  if (!link) return;
  link.querySelector('.count')?.remove();
  if (count > 0) link.append(h('span', { class: 'count' }, String(count)));
}

/** "4h 12m", "12m", "2d 3h": how long an item has waited. */
/** "Master ×2" (", stopped" once it stopped answering): the task was answered by the pool master and is still here. */
function masterChip(m) {
  if (!m) return null;
  return h('span', { class: 'kind mst', 'data-part': 'master-chip', title: `The pool master answered this task ${times(m.answers)}.` },
    `Master ×${m.answers}${m.stopped ? ', stopped' : ''}`);
}

function times(n) { return n === 1 ? 'once' : `${n} times`; }

/** One grey line in a closed row: why the answer did not unblock it and what you do; the whole text is the tooltip. */
function masterLine(m) {
  if (!m) return null;
  const text = `${m.why} · You: ${m.personMust}`;
  return h('div', { class: 'w-why mdiag', 'data-part': 'master-diag', title: `Last answer of the master: ${m.lastAnswer}\n${text}` }, text);
}

/** The open question: how often the master answered, its last answer, why it is still here and what you do. */
function masterBox(m) {
  if (!m) return null;
  const at = m.lastAnswerAt ? new Date(m.lastAnswerAt).toLocaleString() : '';
  return h('div', { class: 'mdiag-box', 'data-part': 'master-diag' },
    h('p', {}, h('b', {}, `The master answered ${times(m.answers)}${m.stopped ? ' and stopped' : ''}`), ` (last ${at}): ${m.lastAnswer}`),
    h('p', {}, h('b', {}, 'Why it is still here: '), m.why),
    h('p', {}, h('b', {}, 'You: '), m.personMust));
}

export function waited(iso, now = Date.now()) {
  if (!iso) return '';
  const minutes = Math.max(0, Math.floor((now - new Date(iso).getTime()) / 60000));
  if (minutes < 60) return `${minutes}m`;
  const hours = Math.floor(minutes / 60);
  if (hours < 24) return `${hours}h ${minutes % 60}m`;
  return `${Math.floor(hours / 24)}d ${hours % 24}h`;
}

/** The clock time of a decision made today; the day and month for an older one (the column is 48px wide). */
export function whenText(iso, now = new Date()) {
  const at = new Date(iso);
  if (at.toDateString() === now.toDateString()) return clock(at).slice(0, 5);
  return `${at.getDate()}.${String(at.getMonth() + 1).padStart(2, '0')}`;
}

/** The one open ⋯ menu of the page (only one at a time); a click anywhere else closes it. */
let openMenu = null;
globalThis.document?.addEventListener?.('click', () => openMenu?.close());

/**
 * The ⋯ menu of a card: a `.bt.i` button and a `.w-menu` with the less used actions. `entries` are
 * `{ label, action, title, close, run(button) }` or 'sep'. A `close` entry ends in "…" (a dialog follows) and is red.
 */
function moreMenu(id, entries, busy = false) {
  const label = `More actions for #${id}`;
  const button = h('button', { type: 'button', class: 'bt i', 'aria-haspopup': 'menu', 'aria-expanded': 'false', 'aria-label': label,
    title: busy ? 'Working on it…' : 'More actions', disabled: busy }, '⋯');
  const buttons = [];
  const api = {};
  const menu = h('div', { class: 'w-menu', role: 'menu', 'aria-label': label, hidden: true });
  menu.hidden = true;
  for (const entry of entries) {
    if (entry === 'sep') { menu.append(h('div', { role: 'separator' })); continue; }
    const item = h('button', { type: 'button', role: 'menuitem', class: entry.close ? 'close' : null, 'data-action': entry.action, title: entry.title,
      onclick: () => { api.close(); return entry.run(button); } }, entry.close ? `${entry.label}…` : entry.label);
    buttons.push(item);
    menu.append(item);
  }
  api.close = refocus => {
    menu.hidden = true; button.setAttribute('aria-expanded', 'false');
    if (openMenu === api) openMenu = null;
    if (refocus) button.focus();
  };
  const open = focusFirst => {
    if (openMenu && openMenu !== api) openMenu.close();
    menu.hidden = false; button.setAttribute('aria-expanded', 'true'); openMenu = api;
    if (focusFirst) buttons[0]?.focus();
  };
  // Enter and Space reach here as a click with detail 0: they open the menu on its first item.
  button.addEventListener('click', ev => {
    ev?.stopPropagation?.();
    if (!menu.hidden) api.close(); else open(!ev || ev.detail === 0);
  });
  button.addEventListener('keydown', ev => {
    if (ev?.key !== 'ArrowDown') return;
    ev.preventDefault?.();
    open(true);
  });
  menu.addEventListener('keydown', ev => {
    const at = buttons.indexOf(globalThis.document?.activeElement);
    const go = to => { ev.preventDefault?.(); buttons[(to + buttons.length) % buttons.length]?.focus(); };
    if (ev?.key === 'ArrowDown') go(at + 1);
    else if (ev?.key === 'ArrowUp') go(at < 0 ? -1 : at - 1);
    else if (ev?.key === 'Home') go(0);
    else if (ev?.key === 'End') go(-1);
    else if (ev?.key === 'Escape') { ev.preventDefault?.(); api.close(true); }
    else if (ev?.key === 'Tab') api.close();
  });
  return { button, el: h('div', { class: 'w-more' }, button, menu) };
}

/** A close action asks first (danger dialog). Cancel sends nothing and puts the focus back on the ⋯ button. */
const confirmClose = ({ title, body, confirm }, run) => async button => {
  const ok = await ask({ title, body: h('p', {}, body), confirm, danger: true });
  if (!ok) { button?.focus?.(); return undefined; }
  return run();
};

const firstLine = text => String(text || '').split(/\r?\n/).find(l => l.trim()) || '';

export async function render({ view, key }) {
  let items = [];
  let answered = [];
  let openId = null;          // the question that is expanded; the oldest one unless a person opened another
  let stopped = false;
  let showAllAnswered = false;
  const expandedAnswers = new Set();
  const chosen = new Map();   // question id -> picked option index
  const noteShown = new Set();
  const notes = new Map();    // question id -> its textarea, kept so typed text and focus survive a refresh
  const working = new Set();
  const rows = new Map();     // row key -> { sig, el, age }
  let signals = [];           // task signals (#830): something to look at, not counted in "Waits for you"
  let shownSignals = [];
  const dismissing = new Set();
  const signalsCount = h('span', { class: 'n' });
  const signalsList = h('ul', { class: 'w-list' });
  const signalsPanel = h('section', { class: 'panel', 'data-part': 'signals', 'aria-label': 'Task signals' },
    h('div', { class: 'w-head' }, h('h3', {}, 'Task signals'), signalsCount, h('span', { class: 'sub' }, 'newest first')),
    signalsList);
  let signalsShown = false;
  let leftColumn = null;

  const stats = h('div', { class: 'inbox-stats', role: 'group', 'aria-label': 'Counts' });
  const waitsCount = h('span', { class: 'n' });
  const waitsList = h('ul', { class: 'w-list' });
  const waitsBody = h('div', {}, waitsList);
  let listShown = true;
  let shown = [];             // the rows the list shows now, in order
  const answeredCount = h('span', { class: 'n' });
  const answeredBody = h('div', { class: 'dec-list' });
  const live = liveIndicator({ every: 10, onRefresh: async () => {
    try { await load(); live.beat(true); } catch (e) { live.beat(false); throw e; }
  } });

  const questions = () => items.filter(i => i.kind === 'question');

  async function load() {
    const [nextItems, nextAnswered, nextSignals] = await Promise.all([get(releaseUrl(key, `${base(key)}/inbox`)), get(`${base(key)}/inbox/answered?all=true`).catch(() => answered),
      get(releaseUrl(key, `${base(key)}/inbox/signals`)).catch(() => signals)]);
    if (stopped) return;
    items = nextItems || [];
    answered = nextAnswered || [];
    signals = Array.isArray(nextSignals) ? nextSignals : [];
    if (!questions().some(q => q.id === openId)) openId = questions()[0]?.id ?? null;
    paint();
  }

  function paintStats() {
    const stat = (label, value, hot) => h('span', { class: hot ? 'hot' : null }, label, h('b', {}, String(value)));
    put(clear(stats),
      stat('Waits for you', items.length, items.length > 0),
      stat('Parked', items.filter(i => i.kind === 'parked' || i.kind === 'done' || (i.kind === 'question' && i.parkReason)).length),
      stat('Open questions', questions().length),
      signals.length ? stat('Signals', signals.length) : null,
      stat('Answered by the master', answered.length));
  }

  function paint() {
    setBadge(key, items.length);
    paintStats();
    waitsCount.textContent = String(items.length);
    paintWaits();
    paintSignals();
    paintAnswered();
  }

  // ----- task signals: their own panel under "Waits for you", drawn only when there is one -----
  function paintSignals() {
    const now = Date.now();
    const next = signals.map(item => {
      const rowKey = `signal:${item.id}`;
      const sig = JSON.stringify([item, dismissing.has(item.id)]);
      let row = rows.get(rowKey);
      if (!row || row.sig !== sig) {
        row = makeSignalRow(item);
        row.sig = sig;
        rows.set(rowKey, row);
      }
      row.age.textContent = waited(item.createdAt, now);
      return row.el;
    });
    for (const k of [...rows.keys()]) if (k.startsWith('signal:') && !signals.some(i => `signal:${i.id}` === k)) rows.delete(k);
    signalsCount.textContent = String(signals.length);
    // As in the list above: moving an unchanged row would take the focus out of it.
    if (shownSignals.length !== next.length || next.some((el, i) => shownSignals[i] !== el)) { signalsList.replaceChildren(...next); shownSignals = next; }
    placeSignals();
  }

  function placeSignals() {
    if (!leftColumn || signalsShown === signals.length > 0) return;
    signalsShown = signals.length > 0;
    if (signalsShown) leftColumn.append(signalsPanel); else signalsPanel.remove();
  }

  function makeSignalRow(item) {
    const s = item.signal || {};
    const problem = s.verdict === 'problem';
    const busy = dismissing.has(item.id);
    const facts = s.facts || [];
    const detail = [...facts, ...(s.evidence || []).map(p => 'Evidence: ' + p)].join('\n');
    const age = h('span', { class: 'age ' + (problem ? 'red' : 'amber'), title: item.createdAt ? new Date(item.createdAt).toLocaleString() : null });
    const button = h('button', { type: 'button', class: 'bt', 'data-action': 'dismiss-signal', 'aria-label': `Dismiss the signal of #${item.id}`,
      disabled: busy, onclick: () => dismiss(item) }, busy ? 'Dismissing…' : 'Dismiss');
    const li = h('li', { class: 'w-row' + (busy ? ' busy' : ''), 'data-kind': 'signal', 'data-id': item.id, 'aria-busy': busy ? 'true' : null },
      h('div', { class: 'w-line' }, h('span', { class: 'ring' + (problem ? '' : ' q'), 'aria-hidden': 'true' }),
        h('span', { class: 'kind ' + (problem ? 'problem' : 'warning') }, problem ? 'Problem' : 'Warning'),
        h('span', { class: 'w-title', title: detail }, item.title),
        h('span', { class: 'w-end' }, age, h('a', { href: pipelineTaskHref(key, item.id) }, 'Open task'), button)),
      facts.length ? h('div', { class: 'w-why', title: detail }, facts[0]) : null);
    return { el: li, age, button };
  }

  /** Hides the signal that is shown: its kind and head go along, so a newer one that arrived meanwhile stays. */
  async function dismiss(item) {
    const id = item.id;
    if (dismissing.has(id)) return;
    const at = signals.findIndex(i => i.id === id);
    dismissing.add(id); paint();
    try {
      await post(`${base(key)}/inbox/signals/${encodeURIComponent(id)}/dismiss`, { kind: item.signal?.kind, head: item.signal?.head ?? null });
    } catch (e) {
      dismissing.delete(id); paint();
      rows.get(`signal:${id}`)?.button.focus?.();
      toast(e.message, true);
      return;
    }
    toast(`The signal of #${id} is dismissed.`);
    try { await load(); } catch { signals = signals.filter(i => i.id !== id); }
    dismissing.delete(id); paint();
    // The focus goes to the next signal's Dismiss, else to the first thing to act on in the page's list.
    const following = signals[Math.min(Math.max(at, 0), signals.length - 1)];
    const focusable = 'a[href], button, input, textarea, [tabindex="0"]';
    const target = following ? rows.get(`signal:${following.id}`)?.button
      : waitsBody.querySelector?.(focusable) ?? answeredBody.querySelector?.(focusable);
    target?.focus?.();
  }

  function paintWaits() {
    if (!items.length) {
      for (const k of [...rows.keys()]) if (!k.startsWith('signal:')) rows.delete(k);
      shown = []; listShown = false;
      clear(waitsBody).append(emptyState('Questions for you and tasks the pool parked show up here.', null, 'Nothing waits for you'));
      return;
    }
    if (!listShown) { clear(waitsBody).append(waitsList); listShown = true; }
    const now = Date.now();
    const next = items.map(item => {
      const rowKey = `${item.kind}:${item.id}`;
      const open = item.kind === 'question' && item.id === openId;
      const sig = JSON.stringify([item, open, chosen.get(item.id) ?? null, noteShown.has(item.id), working.has(item.id)]);
      let row = rows.get(rowKey);
      if (!row || row.sig !== sig) {
        row = makeRow(item, open);
        row.sig = sig;
        rows.set(rowKey, row);
      }
      row.age.textContent = waited(item.createdAt, now);
      return row.el;
    });
    for (const k of [...rows.keys()]) if (!k.startsWith('signal:') && !items.some(i => `${i.kind}:${i.id}` === k)) rows.delete(k);
    // Only re-order the list when it really changed: moving a row would take the focus out of its note.
    if (shown.length !== next.length || next.some((el, i) => shown[i] !== el)) { waitsList.replaceChildren(...next); shown = next; }
  }

  function makeRow(item, open) {
    const age = h('span', { class: 'age ' + (item.kind === 'question' ? 'amber' : 'red'), title: item.createdAt ? new Date(item.createdAt).toLocaleString() : null });
    const ring = h('span', { class: 'ring' + (item.kind === 'question' ? ' q' : ''), 'aria-hidden': 'true' });
    const idLink = item.kind === 'paused' || item.kind === 'schedule' || item.kind === 'sync' ? null : h('a', { class: 'w-id', href: pipelineTaskHref(key, item.id) }, `#${item.id}`);
    const title = h('span', { class: 'w-title', title: item.title }, item.title);
    const li = h('li', { class: 'w-row' + (open ? ' open' : ''), 'data-kind': item.kind, 'data-id': item.id });

    if (item.kind === 'paused') {
      const pause = item.pause || {};
      put(li, 
        h('div', { class: 'w-line' }, ring, h('span', { class: 'kind act' }, 'Paused'), title,
          h('span', { class: 'w-end' }, age, h('a', { href: `#/p/${encodeURIComponent(key)}/pool` }, 'Open pool'))),
        h('div', { class: 'w-why' }, item.parkReason || ''),
        pause.retryAt ? h('div', { class: 'w-why' }, pause.restartScheduled
          ? `A start is scheduled after ${new Date(pause.retryAt).toLocaleString()}. The tasks stay in the queue.`
          : `It can start again after ${new Date(pause.retryAt).toLocaleString()}. If no pool run is working then, start it with Run pool. The tasks stay in the queue.`) : null,
        h('div', { class: 'w-acts' },
          pause.accountProblem ? signInButton('bt p', 'Sign in again') : null,
          h('button', { type: 'button', class: pause.accountProblem ? 'bt' : 'bt p', onclick: async () => {
            try { await post(`${base(key)}/pool/resume`); toast('Pause lifted. If no pool run is working, start it with Run pool.'); await load(); } catch (e) { toast(e.message, true); }
          } }, 'Resume now')));
      return { el: li, age };
    }

    if (item.kind === 'schedule') {
      put(li,
        h('div', { class: 'w-line' }, ring, h('span', { class: 'kind act' }, 'Schedule'), title,
          h('span', { class: 'w-end' }, age,
            h('a', { href: `#/p/${encodeURIComponent(key)}/automations` }, 'Open Automations'))),
        h('div', { class: 'w-why', title: item.parkReason || '' }, firstLine(item.parkReason) || ''));
      return { el: li, age };
    }

    if (item.kind === 'sync') {
      // One entry for the project while the sync command fails (#588); it goes away by itself after a delivery succeeds.
      put(li,
        h('div', { class: 'w-line' }, ring, h('span', { class: 'kind act' }, 'Sync'), title, h('span', { class: 'w-end' }, age)),
        h('div', { class: 'w-why' }, item.parkReason || ''),
        h('div', { class: 'w-why' }, 'Failed deliveries stay in the outbox and are tried again. The pool keeps running.'));
      return { el: li, age };
    }

    if (item.kind === 'parked') {
      // Every parked card has an ending (D-069): one click each, no other page.
      const pid = encodeURIComponent(item.id);
      const note = h('input', { type: 'text', class: 'w-note', 'data-part': 'retry-note', placeholder: 'Note for the retry', 'aria-label': `Note for the retry of #${item.id}` });
      // `undo: true` gives the toast an Undo button that reopens the task (a close, task 674); shown only after the request succeeded.
      const end = (path, body, message, undo) => async () => {
        try {
          await post(`${base(key)}/pool/parked/${pid}/${path}`, body);
          if (undo) reopenToast(item.id, message); else toast(message);
          await load();
        } catch (e) { toast(e.message, true); }
      };
      put(li,
        h('div', { class: 'w-line' }, ring, h('span', { class: 'kind act' }, 'Parked'), masterChip(item.master), idLink, title,
          h('span', { class: 'w-end' }, age, h('a', { href: pipelineTaskHref(key, item.id) }, 'Open in Pipeline'))),
        h('div', { class: 'w-why', 'data-part': 'leftover', title: item.parkReason || '' }, item.leftover || item.parkReason || ''),
        masterLine(item.master),
        item.approval ? h('div', { class: 'w-why muted small', 'data-part': 'approval', title: 'Advice only: it blocks nothing and a person still merges.' }, 'Approval: ' + item.approval) : null,
        h('div', { class: 'w-acts' }, note,
          h('button', { type: 'button', class: 'bt p', 'data-action': 'retry-with-note', onclick: () => {
            const text = (note.value || '').trim();
            if (!text) { toast('Write the note first.', true); return undefined; }
            return end('retry', { text }, `#${item.id} is back in the pool with your note.`)();
          } }, 'Retry with a note'),
          moreMenu(item.id, [
            { label: 'Take it myself', action: 'take-it', title: 'Remove it from the pool and label it person', run: end('take', undefined, `#${item.id} is yours: it left the pool and has the label person.`) },
            'sep',
            { label: 'Close as done', action: 'close-done', close: true, run: confirmClose({ title: `Close #${item.id} as done?`, body: 'The task is closed as done and leaves the pool.', confirm: 'Close as done' },
              end('close-done', undefined, `#${item.id} is closed as done.`, true)) },
            { label: 'Close (not needed)', action: 'close-not-needed', close: true, run: confirmClose({ title: `Close #${item.id}? (not needed)`, body: 'The task is closed because it is not needed and leaves the pool.', confirm: 'Close (not needed)' },
              end('close-not-needed', undefined, `#${item.id} is closed.`, true)) },
          ]).el));
      return { el: li, age };
    }

    if (item.kind === 'done') {
      const local = item.question?.canAnswer !== false;
      const busy = working.has(item.id);
      put(li,
        h('div', { class: 'w-line' }, ring, h('span', { class: 'kind act' }, item.proven ? 'Done: proven' : 'Done?'), idLink, title,
          h('span', { class: 'w-end' }, age, h('a', { href: pipelineTaskHref(key, item.id) }, 'Open in Pipeline'))),
        h('div', { class: 'w-why wrap done-evidence' }, String(item.parkReason || '').split('\n').map(line => h('div', {}, line))),
        local
          ? h('div', { class: 'w-acts' },
            h('button', { type: 'button', class: 'bt p', disabled: busy, title: busy ? 'Working on it…' : null, onclick: () => buildAnyway(item) }, 'Not done, build it'),
            moreMenu(item.id, [
              { label: 'Close task', action: 'close-task', close: true, run: confirmClose({ title: `Close #${item.id}?`, body: 'The task is closed. Reopen it on the Tasks page if that was wrong.', confirm: 'Close task' },
                () => closeDone(item)) },
            ], busy).el)
          : h('p', { class: 'qfoot' }, 'This task lives in the tracker. Close it there, or say in a comment what is missing.'));
      return { el: li, age };
    }

    // A question.
    const q = item.question || {};
    const parkedChip = item.parkReason ? h('span', { class: 'kind act', title: item.parkReason }, 'Parked') : null;
    if (!open) {
      put(li, 
        h('div', { class: 'w-line' }, ring, h('span', { class: 'kind q' }, 'Question'), parkedChip, masterChip(item.master), idLink, title,
          h('span', { class: 'w-end' }, age,
            h('button', { type: 'button', class: 'bt p', onclick: () => { openId = item.id; paint(); } }, 'Answer'))),
        h('div', { class: 'w-why', title: q.question || '' }, firstLine(q.question) || item.parkReason || ''),
        masterLine(item.master));
      return { el: li, age };
    }

    put(li, 
      h('div', { class: 'w-line' }, ring, h('span', { class: 'kind q' }, 'Question'), parkedChip, masterChip(item.master), idLink, title,
        h('span', { class: 'w-end' }, age, h('a', { href: pipelineTaskHref(key, item.id) }, 'Open in Pipeline'))),
      h('p', { class: 'qt' }, q.question || ''),
      masterBox(item.master),
      item.parkReason ? h('p', { class: 'w-why wrap' }, `Parked: ${item.parkReason}`) : null,
      q.canAnswer === false
        ? h('p', { class: 'qfoot' }, 'This task lives in the tracker. Answer in a comment there.')
        : q.askedAgain ? askedAgainCard(item, q) : answerForm(item, q));
    return { el: li, age };
  }

  async function act(item, work) {
    const id = item.id;
    if (working.has(id)) return;
    working.add(id); paint();
    try { await work(); } catch (e) { toast(e.message, true); }
    working.delete(id);
    await load().catch(() => paint());
  }

  const closeDone = item => act(item, async () => {
    await post(`${base(key)}/tasks/${encodeURIComponent(item.id)}/close`);
    reopenToast(item.id, `#${item.id} is closed. Reopen it on the Tasks page if that was wrong.`);
  });

  /** The close toast with Undo: Undo calls POST tasks/{id}/reopen and then reloads the list (task 674). */
  function reopenToast(id, message) {
    undoToast(message, () => post(`${base(key)}/tasks/${encodeURIComponent(id)}/reopen`), { done: `#${id} is open again.`, after: () => load() });
  }

  const buildAnyway = item => act(item, async () => {
    const result = await post(`${base(key)}/tasks/${encodeURIComponent(item.id)}/answer-and-continue`,
      { text: 'This is not done yet. Check each acceptance criterion and build what is missing.' });
    toast(`#${item.id} is in the pool and triage runs again.`);
    if (result && result.note) {
      toast(result.note, true);
      triageAndWait(key, item.id, () => stopped, () => {}).then(() => load()).catch(e => toast(e.message, true));
    }
  });


  /** A question a person answered in the last 7 days, asked again (D-069): the earlier answer and three ways to end it. */
  function askedAgainCard(item, q) {
    const id = item.id;
    const busy = working.has(id);
    const note = noteFor(id);
    const again = q.askedAgain;
    const run = async (fn, message) => {
      if (working.has(id)) return;
      working.add(id); paint();
      try { await fn(); toast(message); } catch (e) { toast(e.message, true); }
      working.delete(id);
      await load().catch(() => paint());
    };
    return [
      h('p', { class: 'w-why wrap', 'data-part': 'asked-again' }, `Asked again after your answer at ${new Date(again.answeredAt).toLocaleString()}`),
      h('p', { class: 'qt', 'data-part': 'earlier-answer' }, again.answer || ''),
      note,
      h('div', { class: 'qfoot' },
        moreMenu(id, [
          { label: 'Back to the pool with a note', action: 'back-with-note', run: () => {
            const text = note.value.trim();
            if (!text) { noteShown.add(id); toast('Write the note first.', true); paint(); return undefined; }
            return run(async () => { await post(`${base(key)}/tasks/${encodeURIComponent(id)}/answer-and-continue`, { text }); writeDraft(key, id, ''); note.value = ''; notes.delete(id); },
              `The note is saved. #${id} is back in the pool.`);
          } },
          'sep',
          { label: 'Close task', action: 'close-task', close: true, run: confirmClose({ title: `Close #${id}?`, body: 'The task is closed and leaves the pool.', confirm: 'Close task' },
            () => run(() => post(`${base(key)}/tasks/${encodeURIComponent(id)}/close`), `#${id} is closed.`)) },
        ], busy).el,
        h('a', { 'data-action': 'edit-task', href: `#/p/${encodeURIComponent(key)}/tasks/${encodeURIComponent(id)}` }, 'Edit the task')),
    ];
  }

  function noteFor(id) {
    let note = notes.get(id);
    if (!note) {
      note = h('textarea', { rows: 3, class: 'q-note', placeholder: 'Or write your own answer, or add a note to the option you pick', 'aria-label': 'Your answer or note', oninput: () => writeDraft(key, id, note.value) });
      note.value = readDraft(key, id);
      if (note.value) noteShown.add(id);
      notes.set(id, note);
    }
    return note;
  }

  function answerForm(item, q) {
    const id = item.id;
    const busy = working.has(id);
    const note = noteFor(id);
    const options = q.options || [];
    const picked = chosen.get(id) ?? null;
    return [
      options.length ? h('div', { class: 'opts', role: 'group', 'aria-label': 'Answers' }, options.map((text, index) =>
        h('button', { type: 'button', class: 'opt', disabled: busy, 'aria-pressed': picked === index ? 'true' : 'false', 'data-option': letter(index),
          onclick: () => { if (picked === index) chosen.delete(id); else chosen.set(id, index); paint(); } },
          h('span', { class: 'qn', 'aria-hidden': 'true' }, String(index + 1)),
          h('span', { class: 'opt-text' }, text),
          index === q.recommended ? h('span', { class: 'rec' }, 'Recommended') : h('span', {})))) : null,
      noteShown.has(id) ? note : null,
      h('div', { class: 'qfoot' },
        noteShown.has(id) ? null : h('button', { type: 'button', class: 'bt g', onclick: () => { noteShown.add(id); paint(); note.focus(); } }, options.length ? 'Add a note' : 'Write an answer'),
        h('span', {}, 'The answer goes to the task as a comment, then triage runs again.'),
        h('button', { type: 'button', class: 'bt p sp', disabled: busy, title: busy ? 'Saving the answer…' : null, onclick: () => save(item, q) }, busy ? 'Saving…' : 'Save answer')),
    ];
  }

  async function save(item, q) {
    const id = item.id;
    if (working.has(id)) return;
    const index = chosen.get(id) ?? null;
    const note = noteFor(id);
    const text = answerText(index, index === null ? '' : (q.options || [])[index], note.value);
    if (!text) { toast('Pick an option or write an answer first.', true); return; }
    working.add(id); paint();
    try {
      const result = await post(`${base(key)}/tasks/${encodeURIComponent(id)}/answer-and-continue`, index === null ? { text } : { text, option: index + 1 });
      writeDraft(key, id, ''); note.value = ''; chosen.delete(id); noteShown.delete(id); notes.delete(id);
      toast(`Answer saved. #${id} is in the pool and triage runs again.`);
      if (result && result.note) {
        toast(result.note, true);
        // Another triage was running: triage this one as soon as that ends.
        triageAndWait(key, id, () => stopped, () => {}).then(() => load()).catch(e => toast(e.message, true));
      }
    } catch (e) { toast(e.message, true); }
    working.delete(id);
    await load().catch(() => paint());
  }

  /** One answer: a single line (time, task, question, short answer, Undo); click, Enter or Space shows it in full. */
  function answeredRow(d) {
    const id = String(d.id);
    const detail = h('div', { class: 'dec-full' },
      h('p', { class: 'dec-q' }, d.question),
      h('p', { class: 'dec-a' }, d.answer),
      d.reason ? h('p', { class: 'dec-r' }, d.reason) : null);
    const row = h('div', { class: 'dec', 'data-id': id, role: 'button', tabindex: '0', 'aria-expanded': 'false' },
      h('div', { class: 'dec-line' },
        h('span', { class: 't', title: new Date(d.createdAt).toLocaleString() }, whenText(d.createdAt)),
        h('a', { class: 'w-id', href: pipelineTaskHref(key, d.workItemId), title: d.title, onclick: e => e?.stopPropagation?.() }, `#${d.workItemId}`),
        h('span', { class: 'w', title: d.question }, firstLine(d.question)),
        h('span', { class: 'a', title: d.reason || '' }, d.answer),
        h('button', { type: 'button', class: 'bt g undo', onclick: async e => {
          e?.stopPropagation?.();
          const putBack = d.kind === 'put-back';
          const ok = await ask(putBack
            ? { title: 'Undo this put-back?', confirm: 'Undo', body: h('p', {}, `Task #${d.workItemId} leaves the pool and is parked again. The pool does not put it back until you do.`) }
            : d.kind === 'task-signal'
            ? { title: 'Undo this task signal decision?', confirm: 'Undo', body: h('p', {}, `What the master did about the task signal of task #${d.workItemId} is taken back: a parked task goes back in the pool, and the note of one more attempt is removed.`) }
            : d.kind === 'budget-end'
            ? { title: 'Undo this final outcome?', confirm: 'Undo', body: h('p', {}, `Task #${d.workItemId} is restored as it was (its text, or reopened; subtasks of a split are closed) and goes back in the pool with a fresh budget.`) }
            : { title: 'Undo this answer?', confirm: 'Undo', body: h('p', {}, `The master's answer leaves task #${d.workItemId}, which goes back in the pool. A question meant for you opens here again.`) });
          if (!ok) return;
          try {
            const result = await post(`${base(key)}/pool/decisions/${d.id}/revert`);
            if (result && result.reverted === false) toast(putBack ? `Not undone. #${d.workItemId} may be running: pause the pool first.` : 'Not undone.', true);
            else toast('Undone.');
            await load();
          } catch (err) { toast(err.message, true); }
        } }, 'Undo')),
      detail);
    const show = open => {
      row.setAttribute('aria-expanded', open ? 'true' : 'false');
      row.classList.toggle('open', open);
      detail.hidden = !open;
      if (open) expandedAnswers.add(id); else expandedAnswers.delete(id);
    };
    show(expandedAnswers.has(id));
    const toggle = () => show(row.getAttribute('aria-expanded') !== 'true');
    row.addEventListener('click', toggle);
    row.addEventListener('keydown', e => {
      if (e.target !== row || (e.key !== 'Enter' && e.key !== ' ')) return;
      e.preventDefault?.();
      toggle();
    });
    return row;
  }

  function paintAnswered() {
    answeredCount.textContent = String(answered.length);
    if (!answered.length) {
      clear(answeredBody).append(h('p', { class: 'dec-empty' }, 'Nothing answered or put back by the master today.'));
      return;
    }
    // Many answers on a busy day: the newest 20 first, the rest behind "Show all".
    const visible = showAllAnswered ? answered : answered.slice(0, 20);
    clear(answeredBody).append(...visible.map(answeredRow));
    if (visible.length < answered.length) {
      answeredBody.append(h('div', { class: 'dec-more' }, h('button', { type: 'button', class: 'bt g', onclick: () => { showAllAnswered = true; paintAnswered(); } }, `Show all ${answered.length}`)));
    }
  }

  await load();
  live.beat(true);
  mountLive(live);
  live.start();
  leftColumn = h('div', { class: 'inbox-left' },
    h('section', { class: 'panel', 'data-part': 'waits', 'aria-label': 'Waits for you' },
      h('div', { class: 'w-head' }, h('h3', {}, 'Waits for you'), waitsCount, h('span', { class: 'sub' }, 'oldest first')),
      waitsBody));
  placeSignals();
  view.append(h('div', { class: 'inbox', 'data-page': 'inbox' },
    h('div', { class: 'inbox-bar' }, stats),
    h('div', { class: 'inbox-cols' },
      leftColumn,
      h('section', { class: 'panel', 'data-part': 'answered', 'aria-label': 'Answered by the master' },
        h('div', { class: 'w-head' }, h('h3', {}, 'Answered by the master'), answeredCount, h('span', { class: 'sub' }, 'newest first')),
        answeredBody))));
  return () => { stopped = true; live.stop(); };
}
