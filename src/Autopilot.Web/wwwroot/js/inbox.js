import { get, post } from './api.js';
import { releaseUrl, releaseChoice, releaseName, chooseRelease } from './release.js';
import { ALL } from './releasemodel.js';
import { h, clear, put, toast, undoToast, ask, emptyState, liveIndicator, mountLive, clock, ratingsLine, mono } from './dom.js';
import { answerText, answerBody, readDraft, writeDraft, triageAndWait } from './needs.js';
import { addSignInButton } from './claudeaccount.js';
import { pipelineTaskHref } from './pipelinelink.js';
import { poolStateOf } from './pipeline.js';
import { segmented, btn } from './buttons.js';
import { renderMarkdownNodes } from './markdown.js';

// The Inbox (panel look): "Waits for you" (a pool pause, parked tasks and questions, oldest first) next to
// "Answered by the master" (the answers of the pool master, newest first, older days too, each with Undo). The oldest question is open and
// highlighted; "Answer" opens another one. Picking an option only selects it; "Save and continue" saves it.
// Layout (docs/design/button-design/page-inbox.html): the counters are a filter, and every kind of item has one blue next
// step, at most one outlined button, quiet extras and a ⋯ menu. Schedule, sync, report and update items can be dismissed.

const base = key => `/projects/${encodeURIComponent(key)}`;
const letter = index => String.fromCharCode(65 + index);

// One task can have several signals; this is what a dismissal names on the server (task, kind, head).
const signalKey = item => JSON.stringify([item.id, item.signal?.kind ?? null, item.signal?.head ?? null]);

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
 * `{ label, action, title, close, danger, run(button) }` or 'sep'. A `close` entry ends in "…" (a dialog follows) and is red;
 * a `danger` entry is red without "…" (it ends at once and its toast has Undo).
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
    const item = h('button', { type: 'button', role: 'menuitem', class: entry.close || entry.danger ? 'close' : null, 'data-action': entry.action, title: entry.title,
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


/** The filter values of the counters: which rows the page shows. */
export const FILTERS = ['waits', 'parked', 'questions', 'signals', 'answered'];

/** True when the item counts as parked (the "Parked" filter). */
const isParked = i => i.kind === 'parked' || i.kind === 'done' || (i.kind === 'question' && !!i.parkReason);

/** The kinds that tell, not ask: a person may dismiss them. */
export const DISMISSABLE = ['schedule', 'sync', 'report', 'self-update', 'base-red', 'flaky'];

const firstLine = text => String(text || '').split(/\r?\n/).find(l => l.trim()) || '';

const tasksText = n => `${n} ${n === 1 ? 'task' : 'tasks'}`;

const normal = text => String(text || '').toLowerCase().replace(/[\s.:;,!]+/g, ' ').trim();

/** True when one text says what the other says: the second one is then left out. */
export function repeats(a, b) {
  const x = normal(a), y = normal(b);
  return !!x && !!y && (x === y || x.includes(y) || y.includes(x));
}

/** Kinds that are a failure or a stop, not a decision that waits; a parked card whose reason says the same is red too. */
const RED_KINDS = ['paused', 'sign-in', 'base-red', 'sync', 'schedule', 'self-update'];
const STANDS_STILL = /research (run |agent )?failed|base is red|red base|infrastructure|timed out|cut off/i;

/** Red only for something that failed or stands still; a card that waits for a decision is amber. */
export const stopsHere = item => RED_KINDS.includes(item.kind) || (item.kind === 'parked' && STANDS_STILL.test(item.parkReason || ''));

const chipClass = item => (stopsHere(item) ? 'kind act' : 'kind q');

const plain = text => String(text || '').replace(/`/g, '');

const sentenceEnd = text => (/[.!?]$/.test(text) ? text : `${text}.`);

// Which Details a person opened, by card and place, so that a repaint of the card keeps it open.
const openDetails = new Set();
let detailsScope = null;
let detailsCount = 0;

/** The "Details" of a card: code, files and ADRs, closed until opened. Nothing when every part is empty. */
function detailsOf(...parts) {
  const some = parts.filter(Boolean);
  if (!some.length) return null;
  const id = detailsScope === null ? null : `${detailsScope}#${detailsCount++}`;
  const el = h('details', { class: 'w-details', 'data-part': 'details', open: id !== null && openDetails.has(id) }, h('summary', {}, 'Details'), ...some);
  if (id !== null) el.addEventListener('toggle', () => { if (el.open) openDetails.add(id); else openDetails.delete(id); });
  return el;
}

const SHORT_REASON_MAX = 140;

/** The first sentence of a park reason, without backticks, cut at a word end when long. */
export function shortReason(item) {
  const text = plain(firstLine(item.leftover) || firstLine(item.parkReason)).replace(/\s+/g, ' ').trim();
  if (!text) return '';
  const dep = /depends on a task that did not finish\s*\(\s*task\s+#?(\d+)/i.exec(text);
  if (dep) return `It depends on task #${dep[1]}, which did not finish.`;
  const stop = /[.!?](\s|$)/.exec(text);
  let s = stop ? text.slice(0, stop.index + 1) : text;
  if (s.length > SHORT_REASON_MAX) {
    const cut = s.slice(0, SHORT_REASON_MAX + 1);
    const at = cut.lastIndexOf(' ');
    s = `${(at > 0 ? cut.slice(0, at) : s.slice(0, SHORT_REASON_MAX)).replace(/[\s.,;:!?-]+$/, '')}…`;
  }
  return /[.!?…]$/.test(s) ? s : `${s}.`;
}

/** The one plain sentence a card starts with: what the person decides. */
export function decideLine(item) {
  if (item.kind === 'parked') {
    if (item.assertionChanges?.length) {
      return `The gate held #${item.id} because it edits existing assertions. A removed assertion counts as an edit. So does added code that can keep one from running or failing. Decide whether this change is wanted: approve it, or ${item.trackerUrl === undefined || item.trackerUrl === null ? 'send the task back with a note' : 'end the task in its tracker'}.`;
    }
    const why = shortReason(item);
    if (why) return `#${item.id}: ${why}`;
    return stopsHere(item)
      ? `#${item.id} stands still. Send it back with a note, take it yourself, or close it.`
      : `#${item.id} is parked and needs your decision: send it back with a note, take it yourself, or close it.`;
  }
  if (item.kind === 'done') return `Decide whether #${item.id} is already done: close it, or build it anyway.`;
  if (item.kind === 'at-removal') return `Decide whether these acceptance tests are removed from #${item.id}.`;
  if (item.kind === 'skipped-issue') return `Decide whether GitHub issue #${item.id} becomes a task: it has no label the intake reads, so it was not imported.`;
  if (item.kind === 'question') {
    const q = item.question || {};
    const first = sentenceEnd(plain(firstLine(q.question) || item.parkReason || '').slice(0, 220).trim() || 'This task asks a question');
    const rec = (q.options || [])[q.recommended];
    if (rec === undefined || rec === null) return first;
    const why = q.reason ? ` (${plain(firstLine(q.reason)).replace(/[.!?]+$/, '')})` : '';
    return `${first} Recommended: ${plain(rec)}${why}.`;
  }
  return null;
}

const decideP = item => {
  const text = decideLine(item);
  return text ? h('p', { class: 'w-say', 'data-part': 'decide' }, text) : null;
};

/** The same changed assertions in several tasks: one key, null for a task without held changes. */
const changeKey = item => (item.kind === 'parked' && item.assertionChanges?.length
  ? JSON.stringify(item.assertionChanges.map(c => [c.file, c.old, c.new, c.test ?? '', !!c.testGone, !!c.switchedOff, c.unidentified ?? '', !!c.changedSinceApproval]).sort()) : null);

const testNames = changes => [...new Set(changes.map(c => String(c.file || '').split(/[\\/]/).pop().replace(/\.[^.]+$/, '')))].join(', ');

/** The test of a changed assertion, as AssertionChange.Place says it in Core. */
const testOf = c => {
  if (c.test) return [' in ', h('span', { class: 'ac-test' }, c.test)];
  if (!c.unidentified) return [];
  const again = c.changedSinceApproval ? ' (the file changed since the approval)' : '';
  return [` in a test that was not identified; the approval covers only this state of the file${again}`];
};

const assertionList = changes => h('ul', { class: 'w-why wrap', 'data-part': 'assertion-changes' }, ...changes.map(c =>
  h('li', {}, `${c.file}: `, h('code', { class: 'ac-old' }, c.old), ...(c.new ? [' → ', h('code', { class: 'ac-new' }, c.new)] : [' (removed)']),
    ...testOf(c), ...(c.testGone ? [': this test method no longer exists'] : []),
    ...(c.switchedOff ? [': with the added code the assertion may no longer run or fail'] : []))));

/** What the pool is doing, from GET pool/status: the dot (none when unknown), the state's words and the count. */
function poolLineOf(status) {
  const queued = status?.queue?.length ?? 0;
  switch (poolStateOf(status)) {
    case 'running': {
      const running = (status.slots || []).filter(s => s.state === 'running').length;
      return { dot: 'dot now', state: 'The pool is running.', why: `${tasksText(running)} in progress, ${queued} queued.` };
    }
    case 'stopped':
      return { dot: 'dot', state: 'The pool is idle.', why: queued ? `${tasksText(queued)} ${queued === 1 ? 'waits' : 'wait'} in its queue.` : 'Its queue is empty.' };
    case 'paused':
      return { dot: 'dot paused', state: 'The pool is paused.', why: 'Nothing runs until it runs again.' };
    default:
      return { dot: null, state: null, why: 'The state of the pool could not be read.' };
  }
}

export async function render({ view, key, rest = [] }) {
  let items = [];
  let answered = [];
  const asked = rest[0] ? decodeURIComponent(rest[0]) : null; // #/p/<key>/inbox/<id> opens that question
  let openId = asked;         // the question that is expanded; the oldest one unless a link or a person opened another
  let stopped = false;
  let showAllAnswered = false;
  const expandedAnswers = new Set();
  const chosen = new Map();   // question id -> picked option index
  const noteShown = new Set();
  const retryOpen = new Set();   // parked task id -> "Send back with a note" was clicked and its note field is open
  const retryNotes = new Map();   // parked task id -> its note field, kept so typed text survives a refresh
  const groupRows = new Map();    // change key -> { el, els }: cards with the same changed check, shown together
  let moreWeeks = false;          // the older weeks of the master's numbers
  const posts = new Set();    // tracker question id -> the post box is ticked (off by default)
  const notes = new Map();    // question id -> its textarea, kept so typed text and focus survive a refresh
  const working = new Set();
  const rows = new Map();     // row key -> { sig, el, age }
  let signals = [];           // task signals: something to look at, not counted in "Waits for you"
  let shownSignals = [];
  const dismissing = new Set();
  const signalRows = new Map();  // signal key -> its row, apart from the rows of the lists above
  const signalsCount = h('span', { class: 'n' });
  const signalsList = h('ul', { class: 'w-list' });
  const signalsPanel = h('section', { class: 'panel', 'data-part': 'signals', 'aria-label': 'Task signals' },
    h('div', { class: 'w-head' }, h('h3', {}, 'Task signals'), signalsCount, h('span', { class: 'sub' }, 'newest first')),
    signalsList);
  let signalsShown = false;
  // Tasks labelled person (only a person can do them): listed once, apart, with no triage and no question; in no count.
  let forYou = [];
  let forYouSig = '';
  let forYouShown = false;
  const forYouCount = h('span', { class: 'n' });
  const forYouList = h('ul', { class: 'w-list' });
  const forYouPanel = h('section', { class: 'panel', 'data-part': 'for-you', 'aria-label': 'For you' },
    h('div', { class: 'w-head' }, h('h3', {}, 'For you'), forYouCount, h('span', { class: 'sub' }, 'tasks only a person can do')),
    forYouList);
  let leftColumn = null;
  let filter = 'waits';       // the counter pressed: every waiting item, parked ones, questions, or only the master's answers
  // The pool master reviews the questions of tasks outside the pool. `review` is what GET inbox/master-review says,
  // so another tab or the command line shows the same progress; `reviewText` is the result of the last review, kept until the next one.
  let review = { running: false, done: 0, total: 0, currentId: null, summary: null, masterOn: true };
  let reviewText = '';
  const reviewing = id => !!review.running && String(review.currentId) === String(id);
  const reviewOff = () => review.masterOn === false;
  const reviewBlock = () => review.running ? 'The master is reviewing. Wait until it ends.' : reviewOff() ? 'The pool master is off in the pool settings.' : null;
  const reviewStatus = h('span', { class: 'rv-status', role: 'status', 'aria-live': 'polite' });
  const reviewButton = h('button', { type: 'button', class: 'bt', 'data-action': 'master-review-all', hidden: true, onclick: () => reviewAll() });
  const reviewBar = h('div', { class: 'inbox-review' }, reviewStatus, reviewButton);

  const stats = segmented({ items: [], label: 'Show', attrs: { class: 'bt-seg inbox-stats', 'data-part': 'filter' }, onPick: value => { filter = value; paint(); } });
  // The order of "Waits for you": oldest first (the server's order) or newest first; remembered in this browser.
  const ORDER_KEY = 'autopilot.inbox.order';
  let order = 'oldest';
  try { if (globalThis.localStorage?.getItem(ORDER_KEY) === 'newest') order = 'newest'; } catch { /* no storage: oldest first */ }
  const orderToggle = segmented({ items: [], label: 'Order', attrs: { class: 'bt-seg inbox-order', 'data-part': 'order' }, onPick: value => {
    order = value === 'newest' ? 'newest' : 'oldest';
    try { globalThis.localStorage?.setItem(ORDER_KEY, order); } catch { /* not remembered */ }
    paint();
  } });
  const waitsCount = h('span', { class: 'n' });
  const waitsList = h('ul', { class: 'w-list' });
  const waitsBody = h('div', {}, waitsList);
  let listShown = true;
  let shown = [];             // the rows the list shows now, in order
  // The "Nothing waits for you" state is built once and stays in place: a refresh that re-added it, or rewrote an
  // unchanged pool line, would make a screen reader announce the line again.
  let poolStatus = null;
  let poolSig = '';
  let nothingShown = false;
  const poolLine = h('p', { class: 'inbox-pool', role: 'status', 'data-part': 'pool-state' });
  const nothingWaits = emptyState('Questions for you and tasks the pool parked show up here.', null, 'Nothing waits for you', { icon: false });
  nothingWaits.append(poolLine, h('a', { class: 'bt', href: `#/p/${encodeURIComponent(key)}/pool`, 'data-action': 'open-pool' }, 'Open pool'));
  const answeredCount = h('span', { class: 'n' });
  const answeredBody = h('div', { class: 'dec-list' });
  let waitsSection = null;
  let answeredSection = null;
  let weekly = [];            // ADR 0207: per week, answered by the master and left to you by reason; empty with Autopilot mode off
  const live = liveIndicator({ every: 10, onRefresh: async () => {
    try { await load(); live.beat(true); } catch (e) { live.beat(false); throw e; }
  } });

  const questions = () => items.filter(i => i.kind === 'question');

  // Items the release filter hides: read from the unfiltered list while a release is selected.
  let hidden = { total: 0, questions: 0, parked: 0 };
  let hiddenName = '';
  let hiddenSig = '';
  let hiddenEmptySig = '';
  let hiddenOn = false;
  const hiddenSlot = h('div', { class: 'inbox-hidden-slot' });
  const hiddenText = () => {
    const { total, questions: q, parked: p } = hidden;
    if (q === total) return q === 1 ? '1 open question waits in another release.' : `${q} open questions wait in other releases.`;
    if (p === total) return p === 1 ? '1 parked task waits in another release.' : `${p} parked tasks wait in other releases.`;
    const part = (n, one, many) => n ? `${n} ${n === 1 ? one : many}` : null;
    return `${total} wait in other releases: ${[part(q, 'open question', 'open questions'), part(p, 'parked task', 'parked tasks')].filter(Boolean).join(', ')}.`;
  };
  const hiddenLead = () => `${hiddenName === 'No release' ? 'No release' : `Release ${hiddenName}`} shows ${items.length} of ${items.length + hidden.total}.`;
  const hiddenLine = h('p', { class: 'inbox-hidden', role: 'status', 'data-part': 'release-hidden' });

  async function showAllReleases() {
    chooseRelease(key, ALL);
    try { await load(); } catch (e) { toast(e.message, true); }
    stats.querySelector?.('[data-value="waits"]')?.focus?.();
  }

  function paintHidden() {
    const on = hidden.total > 0;
    const sig = on ? JSON.stringify([hiddenName, items.length, hidden]) : '';
    if (sig !== hiddenSig) {
      hiddenSig = sig;
      if (on) {
        put(clear(hiddenLine), h('span', { class: 'lead' }, hiddenLead()), ' ', h('span', { class: 'rest' }, hiddenText()),
          btn({ label: 'Show all releases', kind: 'text', attrs: { 'data-action': 'show-all-releases' }, onclick: showAllReleases }));
      }
    }
    if (on === hiddenOn) return;
    hiddenOn = on;
    if (on) hiddenSlot.replaceChildren(hiddenLine); else hiddenSlot.replaceChildren();
  }

  async function load() {
    const filteredBy = releaseChoice(key).selection;
    const releaseSelected = filteredBy !== ALL;
    const [nextItems, nextAnswered, nextReview, nextSignals, nextForYou, nextPool, nextWeekly, unfiltered] = await Promise.all([get(releaseUrl(key, `${base(key)}/inbox`)), get(`${base(key)}/inbox/answered?all=true`).catch(() => answered),
      get(`${base(key)}/inbox/master-review`).catch(() => review),
      get(releaseUrl(key, `${base(key)}/inbox/signals`)).catch(() => signals),
      get(releaseUrl(key, `${base(key)}/inbox/for-you`)).catch(() => forYou),
      get(`${base(key)}/pool/status`).catch(() => null),
      get(`${base(key)}/inbox/master-weekly`).catch(() => weekly),
      releaseSelected ? get(`${base(key)}/inbox`).catch(() => null) : null]);
    weekly = Array.isArray(nextWeekly) ? nextWeekly : [];
    if (stopped) return;
    hidden = { total: 0, questions: 0, parked: 0 };
    if (releaseSelected && Array.isArray(unfiltered) && Array.isArray(nextItems)) {
      const seen = new Set(nextItems.map(i => `${i.kind}:${i.id}`));
      const missing = unfiltered.filter(i => !seen.has(`${i.kind}:${i.id}`));
      hidden = { total: missing.length, questions: missing.filter(i => i.kind === 'question').length, parked: missing.filter(isParked).length };
      hiddenName = releaseName(filteredBy);
    }
    poolStatus = nextPool;
    forYou = Array.isArray(nextForYou) ? nextForYou : [];
    items = nextItems || [];
    answered = nextAnswered || [];
    signals = Array.isArray(nextSignals) ? nextSignals : [];
    const wasRunning = review.running;
    review = { running: false, done: 0, total: 0, currentId: null, summary: null, masterOn: true, ...(nextReview || {}) };
    // A review that ended since the last look (also one started in another tab or from the command line): say how it went.
    if (wasRunning && !review.running && review.summary) { reviewText = review.summary; toast(review.summary); }
    if (!questions().some(q => q.id === openId)) openId = questions()[0]?.id ?? null;
    paint();
  }

  /** The bar's review group: the progress or the last result, and the button for all eligible questions (hidden at 0). */
  function paintReview() {
    const count = questions().filter(q => q.masterReviewEligible).length;
    const block = reviewBlock();
    reviewButton.hidden = count === 0;
    reviewButton.textContent = `Let the master review (${count})`;
    reviewButton.disabled = !!block;
    if (block) reviewButton.setAttribute('title', block); else reviewButton.setAttribute('title', 'The pool master answers the questions of tasks outside the pool, under the pool\'s rules. Nothing is added to the pool.');
    clear(reviewStatus);
    if (review.running) {
      put(reviewStatus, h('span', { class: 'spinner', 'aria-hidden': 'true' }), `The master reviews question ${Math.min((review.done || 0) + 1, review.total || 1)} of ${review.total || 1}`);
    } else if (reviewOff() && count > 0) {
      put(reviewStatus, 'The pool master is off in the pool settings.');
    } else if (reviewText) {
      put(reviewStatus, reviewText);
    }
  }

  /** Starts a review (all eligible questions, or one) and shows the progress from the next refresh. */
  async function startReview(id) {
    try {
      const body = id === undefined ? undefined : { id: String(id) };
      const started = await post(`${base(key)}/inbox/master-review`, body);
      reviewText = '';
      review = { ...review, running: true, done: 0, total: started?.total ?? 1, currentId: null, summary: null };
      paint();
      await load().catch(() => paint());
    } catch (e) {
      toast(/already runs/i.test(e.message) ? 'A review of this project already runs.' : `${e.message} The questions stay here.`, true);
      await load().catch(() => paint());
    }
  }

  async function reviewAll() {
    const count = questions().filter(q => q.masterReviewEligible).length;
    if (!count || reviewBlock()) return;
    const ok = await ask({
      title: `Let the master review ${count} question${count === 1 ? '' : 's'}?`,
      confirm: 'Let the master review',
      body: h('div', {},
        h('p', {}, 'The master answers only what the pool master may answer. Always-ask categories, stayHuman, security, risk paths and paid work stay with you.'),
        h('p', {}, 'Each answer is a decision with Undo, and the task is triaged again. No task is added to the pool.'),
        h('p', {}, h('b', {}, `Up to ${2 * count} agent runs.`), ' The review stops at the decision limit or the daily agent-run limit.')),
    });
    reviewButton.focus();
    if (ok) await startReview();
  }

  const reviewOne = item => startReview(item.id);

  /** One question's button, only for an eligible question (it runs without a confirm: at most 2 agent runs on the question in front of you). */
  const reviewOneButton = item => !item.masterReviewEligible ? null
    : h('button', { type: 'button', class: 'bt', 'data-action': 'master-review-one', disabled: !!reviewBlock(), title: reviewBlock() || 'The pool master answers this question under the pool\'s rules. Nothing is added to the pool.',
      onclick: () => reviewOne(item) }, 'Let the master review');

  /** Why the master left a question to you ("left-to-you") or did not look at it ("held", "not-run"): one wrapped line. */
  function reviewNote(item) {
    const n = item.masterReview;
    if (!n) return null;
    const left = n.outcome === 'left-to-you';
    return h('div', { class: 'w-why mrev' + (left ? '' : ' held'), 'data-part': 'master-review', title: n.reason },
    // "The master left this to you: The pool master left it to a person" says the same twice: the prefix alone then.
    left ? (/left (it|this) to (a person|you)/i.test(n.reason || '') ? 'The master left this to you.' : `The master left this to you: ${n.reason}`)
      : `Not reviewed: ${n.reason}`);
  }

  const reviewChip = item => reviewing(item.id) ? h('span', { class: 'kind mst', 'data-part': 'reviewing' }, 'Master reviews') : null;

  function paintStats() {
    stats.update([
      { value: 'waits', label: 'Waits for you', count: items.length, hot: items.length > 0, on: filter === 'waits',
        ...(hidden.total > 0 ? { of: items.length + hidden.total, title: `${items.length} shown in release ${hiddenName}, ${items.length + hidden.total} in all releases` } : {}) },
      { value: 'parked', label: 'Parked', count: items.filter(isParked).length, on: filter === 'parked' },
      { value: 'questions', label: 'Open questions', count: questions().length, on: filter === 'questions' },
      ...(signals.length ? [{ value: 'signals', label: 'Signals', count: signals.length, on: filter === 'signals' }] : []),
      { value: 'answered', label: 'Answered by the master', count: answered.length, on: filter === 'answered' },
    ]);
  }

  /** The waiting items the filter lets through. */
  const filtered = () => filter === 'parked' ? items.filter(isParked) : filter === 'questions' ? questions() : items;

  const REASONS = { 'always-ask': 'always-ask category', security: 'security and the gate', money: 'money and accounts', 'outside-write': 'outside write',
    'proposed-adr': 'proposed ADR', ambiguous: 'unclear intent', irreversible: 'hard to take back', 'person-only': 'only a person can', 'done-check': '"done" not proven' };

  function paintWeekly() {
    weeklyBody.hidden = weekly.length === 0;
    const line = w => {
      const left = Object.entries(w.left || {});
      const total = left.reduce((sum, [, n]) => sum + n, 0);
      return h('div', { class: 'w-why weekly', 'data-part': 'weekly' }, `Week of ${w.week}: the master answered ${w.answered}, left ${total} to you`
        + (total ? ` (${left.map(([reason, n]) => `${REASONS[reason] || reason} ${n}`).join(', ')})` : ''));
    };
    // The latest week is one line; the older weeks stay behind "Show more".
    const older = weekly.slice(1);
    const more = h('div', { class: 'dec-more' }, h('button', { type: 'button', class: 'bt quiet', 'data-action': 'weekly-more', 'aria-expanded': moreWeeks ? 'true' : 'false',
      onclick: () => { moreWeeks = !moreWeeks; paintWeekly(); } }, moreWeeks ? 'Show less' : 'Show more'));
    clear(weeklyBody).append(...weekly.slice(0, 1).map(line), ...(moreWeeks ? older.map(line) : []), ...(older.length ? [more] : []));
  }

  function paint() {
    setBadge(key, items.length);
    paintWeekly();
    paintReview();
    if (filter === 'signals' && !signals.length) filter = 'waits';
    paintStats();
    paintHidden();
    const list = order === 'newest' ? [...filtered()].reverse() : filtered();
    orderToggle.update([{ value: 'oldest', label: 'Oldest first', on: order === 'oldest' }, { value: 'newest', label: 'Newest first', on: order === 'newest' }]);
    waitsCount.textContent = String(list.length);
    if (waitsSection) waitsSection.hidden = filter === 'answered' || filter === 'signals';
    if (answeredSection) answeredSection.hidden = filter === 'parked' || filter === 'questions' || filter === 'signals';
    paintWaits(list);
    paintSignals();
    paintForYou();
    signalsPanel.hidden = filter !== 'waits' && filter !== 'signals'; // signals sit with the waiting items; "Signals" shows only them
    forYouPanel.hidden = filter !== 'waits';
    paintAnswered();
  }

  // ----- task signals: their own panel under "Waits for you", drawn only when there is one -----
  function paintSignals() {
    const now = Date.now();
    const next = signals.map(item => {
      const rowKey = signalKey(item);
      const sig = JSON.stringify([item, dismissing.has(rowKey)]);
      let row = signalRows.get(rowKey);
      if (!row || row.sig !== sig) {
        row = makeSignalRow(item);
        row.sig = sig;
        signalRows.set(rowKey, row);
      }
      row.age.textContent = waited(item.createdAt, now);
      // Set on each paint, not at the build: a sibling that comes or goes must not rebuild this row and lose the focus.
      const words = signals.filter(i => i.id === item.id).length > 1 ? `: ${item.title.replace(/^Task #[^:]*: /, '')}` : '';
      row.button.setAttribute('aria-label', `Dismiss the signal of #${item.id}${words}`);
      return row.el;
    });
    for (const k of [...signalRows.keys()]) if (!signals.some(i => signalKey(i) === k)) signalRows.delete(k);
    signalsCount.textContent = String(signals.length);
    // As in the list above: moving an unchanged row would take the focus out of it.
    if (shownSignals.length !== next.length || next.some((el, i) => shownSignals[i] !== el)) { signalsList.replaceChildren(...next); shownSignals = next; }
    placeSignals();
  }

  // ----- "For you": tasks labelled person, one row each, drawn only when there is one -----
  function paintForYou() {
    forYouCount.textContent = String(forYou.length);
    const sig = JSON.stringify(forYou);
    if (sig !== forYouSig) {
      forYouSig = sig;
      forYouList.replaceChildren(...forYou.map(item => h('li', { class: 'w-row', 'data-kind': 'for-you', 'data-id': item.id },
        h('div', { class: 'w-line' }, h('span', { class: 'ring q', 'aria-hidden': 'true' }), h('span', { class: 'kind q' }, 'Person'),
          h('a', { class: 'w-id', href: pipelineTaskHref(key, item.id) }, `#${item.id}`),
          h('span', { class: 'w-title', title: item.title }, item.title),
          h('span', { class: 'w-end' }, h('a', { href: pipelineTaskHref(key, item.id) }, 'Open task'))))));
    }
    if (!leftColumn || forYouShown === forYou.length > 0) return;
    forYouShown = forYou.length > 0;
    if (forYouShown) leftColumn.append(forYouPanel); else forYouPanel.remove();
  }

  function placeSignals() {
    if (!leftColumn || signalsShown === signals.length > 0) return;
    signalsShown = signals.length > 0;
    if (signalsShown) leftColumn.append(signalsPanel); else signalsPanel.remove();
  }

  function makeSignalRow(item) {
    const s = item.signal || {};
    const problem = s.verdict === 'problem';
    const busy = dismissing.has(signalKey(item));
    const facts = s.facts || [];
    const detail = [...facts, ...(s.evidence || []).map(p => 'Evidence: ' + p)].join('\n');
    const age = h('span', { class: 'age ' + (problem ? 'red' : 'amber'), title: item.createdAt ? new Date(item.createdAt).toLocaleString() : null });
    const button = h('button', { type: 'button', class: 'bt', 'data-action': 'dismiss-signal',
      disabled: busy, onclick: () => dismissSignal(item) }, busy ? 'Dismissing…' : 'Dismiss');
    const li = h('li', { class: 'w-row' + (busy ? ' busy' : ''), 'data-kind': 'signal', 'data-id': item.id, 'aria-busy': busy ? 'true' : null },
      h('div', { class: 'w-line' }, h('span', { class: 'ring' + (problem ? '' : ' q'), 'aria-hidden': 'true' }),
        h('span', { class: 'kind ' + (problem ? 'problem' : 'warning') }, problem ? 'Problem' : 'Warning'),
        h('span', { class: 'w-title', title: detail }, item.title),
        h('span', { class: 'w-end' }, age, h('a', { href: pipelineTaskHref(key, item.id) }, 'Open task'), button)),
      facts.length ? h('div', { class: 'w-why', title: detail }, facts[0]) : null);
    return { el: li, age, button };
  }

  /** Hides the signal that is shown: its kind and head go along, so a newer one that arrived meanwhile stays. */
  async function dismissSignal(item) {
    const id = item.id;
    const own = signalKey(item);
    if (dismissing.has(own)) return;
    const at = signals.findIndex(i => signalKey(i) === own);
    dismissing.add(own); paint();
    try {
      await post(`${base(key)}/inbox/signals/${encodeURIComponent(id)}/dismiss`, { kind: item.signal?.kind, head: item.signal?.head ?? null });
    } catch (e) {
      dismissing.delete(own); paint();
      signalRows.get(own)?.button.focus?.();
      toast(e.message, true);
      return;
    }
    toast(`The signal of #${id} is dismissed.`);
    try { await load(); } catch { signals = signals.filter(i => signalKey(i) !== own); }
    dismissing.delete(own); paint();
    // The focus goes to the next signal's Dismiss, else to the first thing to act on in the page's list.
    const following = signals[Math.min(Math.max(at, 0), signals.length - 1)];
    const focusable = 'a[href], button, input, textarea, [tabindex="0"]';
    const target = following ? signalRows.get(signalKey(following))?.button
      : waitsBody.querySelector?.(focusable) ?? answeredBody.querySelector?.(focusable);
    target?.focus?.();
  }

  function paintPoolLine() {
    const line = poolLineOf(poolStatus);
    const sig = JSON.stringify(line);
    if (sig === poolSig) return;
    poolSig = sig;
    put(clear(poolLine),
      line.dot ? h('span', { class: line.dot, 'aria-hidden': 'true' }) : null,
      line.state ? h('b', {}, line.state) : null,
      h('span', { class: 'why' }, line.why));
  }

  function paintWaits(list) {
    if (!list.length) {
      rows.clear(); shown = []; listShown = false;
      if (items.length || (hidden.total > 0 && filter !== 'waits')) {
        nothingShown = false; hiddenEmptySig = '';
        clear(waitsBody).append(emptyState(filter === 'parked' ? 'No parked task waits for you.' : 'No open question waits for you.', null, 'Nothing here'));
        return;
      }
      if (hidden.total > 0) {
        // Nothing is left in this release, but something waits in another one: the plain "Nothing waits for you" would be wrong.
        nothingShown = false;
        const sig = JSON.stringify([hiddenName, hidden]);
        if (sig !== hiddenEmptySig) {
          hiddenEmptySig = sig;
          clear(waitsBody).append(emptyState(hiddenText(), null, `Nothing waits for you in release ${hiddenName}`, { icon: false }));
        }
        return;
      }
      hiddenEmptySig = '';
      paintPoolLine();
      if (!nothingShown) { clear(waitsBody).append(nothingWaits); nothingShown = true; }
      return;
    }
    nothingShown = false; hiddenEmptySig = '';
    if (!listShown) { clear(waitsBody).append(waitsList); listShown = true; }
    const now = Date.now();
    // Tasks that changed the same check (same test, same old and new text) are shown together; each is still approved on its own.
    const sameChange = new Map();
    for (const item of list) { const k = changeKey(item); if (k) sameChange.set(k, [...(sameChange.get(k) || []), item]); }
    const groupedKey = item => { const k = changeKey(item); return k && sameChange.get(k).length > 1 ? k : null; };
    const rowEl = item => {
      const rowKey = `${item.kind}:${item.id}`;
      const open = item.kind === 'question' && item.id === openId;
      const inGroup = groupedKey(item) !== null;
      const sig = JSON.stringify([item, open, chosen.get(item.id) ?? null, noteShown.has(item.id), working.has(item.id), review.running, reviewOff(), reviewing(item.id), retryOpen.has(item.id), inGroup]);
      let row = rows.get(rowKey);
      if (!row || row.sig !== sig) {
        detailsScope = rowKey; detailsCount = 0;
        try { row = makeRow(item, open, inGroup); } finally { detailsScope = null; }
        row.sig = sig;
        rows.set(rowKey, row);
      }
      row.age.textContent = waited(item.createdAt, now);
      return row.el;
    };
    const next = [];
    const placed = new Set();
    for (const item of list) {
      const k = groupedKey(item);
      if (k === null) { next.push(rowEl(item)); continue; }
      if (placed.has(k)) continue;
      placed.add(k);
      next.push(groupEl(k, sameChange.get(k).map(rowEl), sameChange.get(k)));
    }
    for (const k of [...rows.keys()]) if (!items.some(i => `${i.kind}:${i.id}` === k)) rows.delete(k);
    for (const k of [...groupRows.keys()]) if (!placed.has(k)) groupRows.delete(k);
    // Only re-order the list when it really changed: moving a row would take the focus out of its note.
    if (shown.length !== next.length || next.some((el, i) => shown[i] !== el)) { waitsList.replaceChildren(...next); shown = next; }
  }

  /** One heading and one list of cards for the tasks that changed the same check; the old and new text are shown once. */
  function groupEl(k, els, members) {
    let group = groupRows.get(k);
    if (!group) {
      group = { els: [], list: h('ul', { class: 'w-list' }), changes: members[0].assertionChanges };
      group.el = h('li', { class: 'w-group', 'data-part': 'group' });
      groupRows.set(k, group);
    }
    const heading = `${tasksText(members.length)} changed the same check in ${testNames(group.changes)}`;
    if (group.heading !== heading) {
      group.heading = heading;
      put(clear(group.el),
        h('div', { class: 'w-line' }, h('span', { class: 'ring q', 'aria-hidden': 'true' }), h('b', { class: 'w-ghead', 'data-part': 'group-head' }, heading)),
        h('div', { class: 'w-why wrap' }, 'Each task is approved on its own.'),
        detailsOf(assertionList(group.changes)),
        group.list);
      group.els = [];
    }
    if (group.els.length !== els.length || els.some((el, i) => group.els[i] !== el)) { group.list.replaceChildren(...els); group.els = els; }
    return group.el;
  }

  function makeRow(item, open, inGroup = false) {
    const waiting = !stopsHere(item);
    const age = h('span', { class: 'age ' + (waiting ? 'amber' : 'red'), title: item.createdAt ? new Date(item.createdAt).toLocaleString() : null });
    const ring = h('span', { class: 'ring' + (waiting ? ' q' : ''), 'aria-hidden': 'true' });
    const idLink = item.kind === 'paused' || item.kind === 'skipped-issue' || item.kind === 'schedule' || item.kind === 'sync' || item.kind === 'base-red' || item.kind === 'self-update' || item.kind === 'sign-in' ? null : h('a', { class: 'w-id', href: pipelineTaskHref(key, item.id) }, `#${item.id}`);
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
        h('div', { class: 'w-acts' }, pauseStep(pause)));
      return { el: li, age };
    }

    if (item.kind === 'sign-in') {
      // A lost login (ADR 0074) or an ended plan (ADR 0349) of one sign-in: the pool runs on the others; the item ends when it works again.
      put(li,
        h('div', { class: 'w-line' }, ring, h('span', { class: 'kind act' }, 'Sign-in'), title, h('span', { class: 'w-end' }, age)),
        h('div', { class: 'w-why wrap' }, item.parkReason || ''));
      return { el: li, age };
    }

    if (DISMISSABLE.includes(item.kind)) return tellingRow(item, li, ring, idLink, title, age);

    if (item.kind === 'skipped-issue') {
      // An open GitHub issue without a label the intake reads (ADR 0279): it becomes a task only by this click.
      const choose = async verb => {
        try {
          const answer = await post(`${base(key)}/inbox/skipped-issue/${encodeURIComponent(item.id)}/${verb}`, undefined);
          // ADR 0297: Import reads the issue again; when GitHub cannot be read the stored text is used and the toast says so.
          toast(verb !== 'import' ? `Issue #${item.id} is ignored.`
            : answer && answer.usedStoredText ? `Issue #${item.id} is imported as a task. GitHub could not be read, so the stored text was used.`
            : `Issue #${item.id} is imported as a task.`);
          await load();
        } catch (e) { toast(e.message, true); }
      };
      const idText = `#${item.id}`;
      const author = item.issueAuthor ? h('span', { class: 'w-why', 'data-part': 'issue-author' }, `by ${item.issueAuthor}${item.issueAuthorIsBot ? ' (bot)' : ''}`) : null;
      const issueLink = item.issueUrl && /^https:\/\/github\.com\//i.test(item.issueUrl)
        ? h('a', { class: 'w-id', href: item.issueUrl, target: '_blank', rel: 'noopener noreferrer', 'data-action': 'open-issue', title: 'Open the issue on GitHub' }, `${idText} ↗`)
        : h('span', { class: 'w-id' }, idText);
      put(li,
        h('div', { class: 'w-line' }, ring, h('span', { class: 'kind q' }, 'GitHub issue'), issueLink, title, author, h('span', { class: 'w-end' }, age)),
        decideP(item),
        detailsOf(h('div', { class: 'w-why wrap', 'data-part': 'leftover' }, item.parkReason || ''),
          item.issueExcerpt ? h('div', { class: 'w-why wrap issue-text', 'data-part': 'issue-text' }, item.issueExcerpt) : null),
        h('div', { class: 'w-acts' },
          h('button', { type: 'button', class: 'bt', 'data-action': 'ignore-issue', title: 'Hide this issue for good', onclick: () => choose('ignore') }, 'Ignore'),
          h('button', { type: 'button', class: 'bt p', 'data-action': 'import-issue', title: 'Make this issue a task', onclick: () => choose('import') }, 'Import')));
      return { el: li, age };
    }

    if (item.kind === 'at-removal') {
      // A recorded answer proposes to remove acceptance tests (ADR 0257): the tests stay until one click confirms it.
      const confirm = async () => {
        try {
          await post(`${base(key)}/inbox/at-removal/${encodeURIComponent(item.id)}/confirm`, undefined);
          toast(`The proposed acceptance tests of #${item.id} are removed.`);
          await load();
        } catch (e) { toast(e.message, true); }
      };
      put(li,
        h('div', { class: 'w-line' }, ring, h('span', { class: 'kind q' }, 'Acceptance tests'), idLink, title,
          h('span', { class: 'w-end' }, age, h('a', { href: pipelineTaskHref(key, item.id) }, 'Open in Pipeline'))),
        decideP(item),
        h('ul', { class: 'w-why', 'data-part': 'proposed-removals' }, ...(item.proposedRemovals || []).map(r => h('li', {}, `${r.number}. ${r.text}`))),
        detailsOf(h('div', { class: 'w-why wrap', 'data-part': 'leftover' }, item.parkReason || '')),
        h('div', { class: 'w-acts' },
          h('button', { type: 'button', class: 'bt p', 'data-action': 'confirm-at-removal', title: 'Remove exactly these acceptance tests from the task',
            onclick: confirm }, 'Remove these acceptance tests')));
      return { el: li, age };
    }

    if (item.kind === 'parked') {
      // Every parked card has an ending (D-069): one click each, no other page.
      const pid = encodeURIComponent(item.id);
      // The note field stays closed until "Send back with a note" is clicked; the text is kept across refreshes.
      let note = retryNotes.get(item.id);
      if (!note) {
        note = h('input', { type: 'text', class: 'w-note', 'data-part': 'retry-note', placeholder: 'Note for the agent, e.g. "run only the Web tests"', 'aria-label': `Note for the retry of #${item.id}` });
        retryNotes.set(item.id, note);
      }
      const noteOpen = retryOpen.has(item.id);
      // A parked ending that changed nothing (the task was no longer parked) says so instead of a success.
      // `undo: true` gives the toast an Undo button that reopens the task (a close); shown only after the request succeeded.
      const end = (path, body, message, undo) => async () => {
        try {
          const r = await post(`${base(key)}/pool/parked/${pid}/${path}`, body);
          const changed = !r || Object.values(r).every(v => v !== false);
          if (!changed) toast(`Already handled: #${item.id} is no longer parked.`);
          else if (undo) reopenToast(item.id, message); else toast(message);
          await load();
        } catch (e) { toast(e.message, true); }
      };
      const tracker = item.trackerUrl !== undefined && item.trackerUrl !== null;
      // Approving allows more than the task asked for, so it is never the highlighted step: this approves this task only.
      const approve = item.assertionChanges?.length ? h('button', { type: 'button', class: 'bt', 'data-action': 'approve-assertions', title: 'Record these changes as approved for this task; the task goes back to the gate',
        onclick: end('approve-assertions', undefined, `The assertion changes of #${item.id} are approved: the task is back at the gate.`) }, 'Approve these assertion changes') : null;
      put(li,
        h('div', { class: 'w-line' }, ring, h('span', { class: chipClass(item) }, 'Parked'), masterChip(item.master), idLink, title,
          h('span', { class: 'w-end' }, age, h('a', { href: pipelineTaskHref(key, item.id) }, 'Open in Pipeline'))),
        decideP(item),
        masterLine(item.master),
        // Code, files and ADRs stay under "Details", closed. In a group the changed assertions are shown once, in the group's own Details.
        detailsOf(
          h('div', { class: 'w-why wrap', 'data-part': 'leftover', title: item.parkReason || '' }, item.leftover || item.parkReason || ''),
          item.assertionChanges?.length && !inGroup ? assertionList(item.assertionChanges) : null,
          item.approval ? h('div', { class: 'w-why wrap muted small', 'data-part': 'approval', title: 'Advice only: it blocks nothing and a person still merges.' }, 'Approval: ' + item.approval) : null,
          ratingsLine(item.ratings)),
        tracker
          ? h('div', { class: 'w-acts' }, approve, h('p', { class: 'qfoot', 'data-part': 'tracker' }, 'This task lives in its tracker. End it there.',
            item.trackerUrl ? h('a', { href: item.trackerUrl, target: '_blank', rel: 'noopener noreferrer', 'data-action': 'open-tracker' }, 'Answer in its tracker ↗') : null))
          : h('div', { class: 'w-acts' }, noteOpen ? note : null,
            h('button', { type: 'button', class: 'bt', 'data-action': 'take-it', title: 'Remove it from the pool and label it person',
              onclick: end('take', undefined, `#${item.id} is yours: it left the pool and has the label person.`) }, 'Take it myself'),
            approve,
            // The one main step. The first click opens the note field; with a note written, the next click sends it.
            h('button', { type: 'button', class: 'bt p', 'data-action': 'retry-with-note', 'aria-expanded': noteOpen ? 'true' : 'false', title: 'Puts the task back in the pool. The comments written on it since its last implementer run, and this note, are given to the agent and the reviewer.', onclick: () => {
              if (!retryOpen.has(item.id)) {
                retryOpen.add(item.id); paint();
                retryNotes.get(item.id)?.focus?.();
                return undefined;
              }
              const text = (note.value || '').trim();
              if (!text) { toast('Write the note first.', true); return undefined; }
              return end('retry', { text }, `#${item.id} is back in the pool with your note.`)().then(() => { retryOpen.delete(item.id); retryNotes.delete(item.id); });
            } }, 'Send back with a note'),
            moreMenu(item.id, [
              { label: 'Close as done', action: 'close-done', danger: true, run: end('close-done', undefined, `#${item.id} is closed as done.`, true) },
              { label: 'Close (not needed)', action: 'close-not-needed', danger: true, run: end('close-not-needed', undefined, `#${item.id} is closed.`, true) },
            ]).el));
      return { el: li, age };
    }

    if (item.kind === 'done') {
      const local = item.question?.canAnswer !== false;
      const busy = working.has(item.id);
      put(li,
        h('div', { class: 'w-line' }, ring, h('span', { class: 'kind q' }, item.proven ? 'Done: proven' : 'Done?'), idLink, title,
          h('span', { class: 'w-end' }, age, h('a', { href: pipelineTaskHref(key, item.id) }, 'Open in Pipeline'))),
        decideP(item),
        detailsOf(h('div', { class: 'w-why wrap done-evidence' }, String(item.parkReason || '').split('\n').map(line => h('div', {}, line)))),
        local
          // Proven: closing is the step and building it anyway the other way; not proven: the other way round.
          ? h('div', { class: 'w-acts' }, ...(() => {
            const build = h('button', { type: 'button', class: item.proven ? 'bt' : 'bt p', 'data-action': 'build-anyway', disabled: busy, title: busy ? 'Working on it…' : null, onclick: () => buildAnyway(item) }, 'Not done, build it');
            const close = h('button', { type: 'button', class: item.proven ? 'bt p' : 'bt', 'data-action': 'close-task', disabled: busy, title: busy ? 'Working on it…' : null, onclick: () => closeTask(item) }, 'Close task');
            return item.proven ? [build, close] : [close, build];
          })())
          : h('p', { class: 'qfoot' }, 'This task lives in the tracker. Close it there, or say in a comment what is missing.'));
      return { el: li, age };
    }

    // A question.
    const q = item.question || {};
    const parkedChip = item.parkReason ? h('span', { class: 'kind q', title: item.parkReason }, 'Parked') : null;
    if (!open) {
      put(li, 
        h('div', { class: 'w-line' }, ring, h('span', { class: 'kind q' }, 'Question'), parkedChip, masterChip(item.master), reviewChip(item), idLink, title,
          h('span', { class: 'w-end' }, age,
            q.canAnswer === false && !q.trackerAnswer
              // A tracker question is answered in the tracker: say so here too, and link to the item.
              // With options, Open shows them read-only in place, next to the link.
              ? [q.trackerUrl
                ? h('a', { class: 'q-link', href: q.trackerUrl, target: '_blank', rel: 'noopener noreferrer', 'data-action': 'open-tracker' }, 'Open in tracker ↗')
                : null,
              !q.trackerUrl || (q.options || []).length >= 2
                ? h('button', { type: 'button', class: 'bt', 'data-action': 'open-question', onclick: () => { openId = item.id; paint(); } }, 'Open')
                : null]
              : h('button', { type: 'button', class: 'bt p', disabled: reviewing(item.id), title: reviewing(item.id) ? 'The master is reviewing this question. Wait until it ends.' : null, onclick: () => { openId = item.id; paint(); } }, 'Answer'))),
        h('p', { class: 'w-say', 'data-part': 'decide', title: q.question || '' }, decideLine(item) + (q.canAnswer === false && (q.options || []).length >= 2 ? ` · ${q.options.length} options` : '')),
        masterLine(item.master),
        reviewNote(item));
      return { el: li, age };
    }

    put(li, 
      h('div', { class: 'w-line' }, ring, h('span', { class: 'kind q' }, 'Question'), parkedChip, masterChip(item.master), reviewChip(item), idLink, title,
        h('span', { class: 'w-end' }, age, h('a', { href: pipelineTaskHref(key, item.id) }, 'Open in Pipeline'))),
      decideP(item),
      // The whole question (code, paths, ADR numbers) is under "Details" when it says more than the sentence does.
      String(q.question || '').trim() === firstLine(q.question).trim() && !/`/.test(q.question || '') && firstLine(q.question).length <= 220 ? null
        : detailsOf(h('p', { class: 'qt', 'data-part': 'question-text' }, ...mono(q.question || ''))),
      q.canAnswer === false && !q.trackerAnswer ? trackerOptions(q) : null,
      masterBox(item.master),
      reviewNote(item),
      detailsOf(item.parkReason ? h('p', { class: 'w-why wrap', 'data-part': 'parked-reason' }, `Parked: ${item.parkReason}`) : null),
      q.canAnswer === false && !q.trackerAnswer
        ? h('p', { class: 'qfoot', 'data-part': 'tracker-reason' }, 'This project uses a tracker: answer it there, or dismiss it here. A comment written here (autopilot task comment) is read by triage as a local answer, but it is not posted to the tracker.',
          q.trackerUrl ? h('a', { href: q.trackerUrl, target: '_blank', rel: 'noopener noreferrer', 'data-action': 'open-tracker' }, 'Open in tracker ↗') : null)
        : q.askedAgain ? askedAgainCard(item, q) : answerForm(item, q),
      h('div', { class: 'w-acts' }, retriageButton(item), dismissButton(item)));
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

  /** Close task with Undo in the toast (no dialog): Undo reopens the task. */
  const closeTask = item => act(item, async () => {
    await post(`${base(key)}/tasks/${encodeURIComponent(item.id)}/close`);
    reopenToast(item.id, `#${item.id} is closed.`);
  });

  /** The close toast with Undo: Undo calls POST tasks/{id}/reopen and then reloads the list. */
  function reopenToast(id, message) {
    undoToast(message, () => post(`${base(key)}/tasks/${encodeURIComponent(id)}/reopen`), { done: `#${id} is open again.`, after: () => load() });
  }

  /** The one step of a pause: Add a sign-in when signed out; Resume now (quiet) when it resumes by itself; Resume otherwise. */
  function pauseStep(pause) {
    if (pause.accountProblem) return addSignInButton('bt p', 'Add a sign-in');
    const later = !!pause.retryAt && new Date(pause.retryAt).getTime() > Date.now();
    return h('button', { type: 'button', class: later ? 'bt' : 'bt p', 'data-action': 'resume', onclick: async () => {
      try { const r = await post(`${base(key)}/pool/resume`); toast(r?.message || 'Pause lifted.'); await load(); } catch (e) { toast(e.message, true); }
    } }, later ? 'Resume now' : 'Resume');
  }

  /** Dismiss an item that only tells something; the toast has Undo. */
  const dismiss = item => async () => {
    const path = `${base(key)}/inbox/${encodeURIComponent(item.kind)}/${encodeURIComponent(item.id)}`;
    try {
      await post(`${path}/dismiss`);
      undoToast('Dismissed.', () => post(`${path}/restore`), { done: 'It is back in the Inbox.', after: () => load() });
      await load();
    } catch (e) { toast(e.message, true); }
  };

  const dismissButton = (item, label = 'Dismiss', cls = 'bt quiet') =>
    h('button', { type: 'button', class: cls, 'data-action': 'dismiss', onclick: dismiss(item) }, label);

  /** Re-triage a question: the same triage as the task panel's; the new result replaces the question. */
  const retriage = item => act(item, async () => {
    toast(`Triage of #${item.id} started.`);
    const job = await triageAndWait(key, item.id, () => stopped, () => {});
    if (job && job.status !== 'succeeded') toast(`Triage of #${item.id} failed: ${job.message || 'see the job log'}`, true);
    else toast(`Triage of #${item.id} is done.`);
  });

  const retriageButton = item =>
    h('button', { type: 'button', class: 'bt quiet', 'data-action': 'retriage', title: 'Ask triage again for this item', onclick: () => retriage(item) }, 'Re-triage');

  /** "Read the report": the report's text in a dialog. */
  async function readReport(item) {
    try {
      const report = await get(`${base(key)}/inbox/report/${encodeURIComponent(item.id)}`);
      await ask({ title: item.title, body: h('div', { class: 'inbox-report desc-md' }, renderMarkdownNodes(report?.text || '')), confirm: 'Close', cancel: 'Back' });
    } catch (e) { toast(e.message, true); }
  }

  /** The kinds that tell, not ask (schedule, sync, report, self-update): their own chip and step, and Dismiss. */
  function tellingRow(item, li, ring, idLink, title, age) {
    const p = encodeURIComponent(key);
    // A body that says what the title says is left out, so the card does not say it twice.
    const why = repeats(item.title, firstLine(item.parkReason)) ? null : h('div', { class: 'w-why', title: item.parkReason || '' }, firstLine(item.parkReason) || '');
    if (item.kind === 'schedule') {
      put(li,
        h('div', { class: 'w-line' }, ring, h('span', { class: 'kind act' }, 'Schedule'), title,
          h('span', { class: 'w-end' }, age, h('a', { href: `#/p/${p}/automations` }, 'Open Automations'), dismissButton(item, 'Dismiss', 'bt p'))),
        why);
    } else if (item.kind === 'sync') {
      // One entry for the project while the sync command fails; it goes away by itself after a delivery succeeds.
      put(li,
        h('div', { class: 'w-line' }, ring, h('span', { class: 'kind act' }, 'Sync'), title, h('span', { class: 'w-end' }, age)),
        h('div', { class: 'w-why' }, item.parkReason || ''),
        h('div', { class: 'w-why' }, 'Failed deliveries stay in the outbox and are tried again. The pool keeps running.'),
        h('div', { class: 'w-acts' },
          h('a', { href: `#/p/${p}/settings`, 'data-action': 'open-log' }, 'Open log'),
          dismissButton(item),
          h('button', { type: 'button', class: 'bt p', 'data-action': 'open-settings', onclick: () => { globalThis.location.hash = `#/p/${p}/settings`; } }, 'Open Settings')));
    } else if (item.kind === 'base-red') {
      // One entry per red base commit (ADR 0162); it goes away by itself when a gate finds a green base.
      put(li,
        h('div', { class: 'w-line' }, ring, h('span', { class: 'kind act' }, 'Base'), title, h('span', { class: 'w-end' }, age)),
        h('p', { class: 'w-say', 'data-part': 'decide' }, 'The base branch is red: tests fail on it. Dismiss this when it is fixed.'),
        detailsOf(h('div', { class: 'w-why wrap' }, item.parkReason || '')),
        h('div', { class: 'w-acts' }, dismissButton(item, 'Dismiss', 'bt p')));
    } else if (item.kind === 'flaky') {
      // A gate run that passed only because tests passed on a rerun (ADR 0189); a person confirms by dismissing it.
      put(li,
        h('div', { class: 'w-line' }, ring, h('span', { class: 'kind q' }, 'Flaky'), idLink, title, h('span', { class: 'w-end' }, age)),
        h('p', { class: 'w-say', 'data-part': 'decide' }, 'Some tests passed only when run again. Dismiss this when you have seen it.'),
        detailsOf(h('div', { class: 'w-why wrap' }, item.parkReason || '')),
        h('div', { class: 'w-acts' }, dismissButton(item, 'Dismiss', 'bt p')));
    } else if (item.kind === 'report') {
      put(li,
        h('div', { class: 'w-line' }, ring, h('span', { class: 'kind q' }, 'Report'), idLink, title, h('span', { class: 'w-end' }, age)),
        why,
        h('div', { class: 'w-acts' }, dismissButton(item),
          h('button', { type: 'button', class: 'bt p', 'data-action': 'read-report', onclick: () => readReport(item) }, 'Read the report')));
    } else {
      // The self-update: "Update" is the header's Update (its popover); without one there is nothing to install now.
      const pill = () => globalThis.document?.querySelector?.('.update-pill');
      put(li,
        h('div', { class: 'w-line' }, ring, h('span', { class: 'kind act' }, 'Update'), title, h('span', { class: 'w-end' }, age)),
        h('div', { class: 'w-why wrap' }, item.parkReason || ''),
        h('div', { class: 'w-acts' }, dismissButton(item, 'Later', 'bt'),
          pill() ? h('button', { type: 'button', class: 'bt p', 'data-action': 'update', onclick: e => { e?.stopPropagation?.(); pill()?.click(); } }, 'Update') : null));
    }
    return { el: li, age };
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
        h('a', { 'data-action': 'edit-task', href: `#/p/${encodeURIComponent(key)}/tasks/${encodeURIComponent(id)}` }, 'Edit the task ✎'),
        h('button', { type: 'button', class: 'bt p sp', 'data-action': 'back-with-note', disabled: busy, title: busy ? 'Working on it…' : null, onclick: () => {
          const text = note.value.trim();
          if (!text) { noteShown.add(id); toast('Write the note first.', true); paint(); return undefined; }
          return run(async () => { await post(`${base(key)}/tasks/${encodeURIComponent(id)}/answer-and-continue`, { text }); writeDraft(key, id, ''); note.value = ''; notes.delete(id); },
            `The note is saved. #${id} is back in the pool.`);
        } }, 'Back to the pool with a note'),
        closeMenu(item, busy)),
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

  /** The options of a tracker question, read-only and numbered in the order triage gave. Nothing for fewer than two. */
  function trackerOptions(q) {
    const options = q.options || [];
    if (options.length < 2) return null;
    return h('ol', { class: 'q-ro', role: 'list', 'aria-label': 'Options triage gave', 'data-part': 'tracker-options' }, options.map((text, index) =>
      h('li', { class: index === q.recommended ? 'recommended' : null },
        h('span', { class: 'qn', 'aria-hidden': 'true' }, String(index + 1)),
        h('span', { class: 'text' }, text),
        index === q.recommended ? h('span', { class: 'rec' }, 'Recommended') : null)));
  }

  function answerForm(item, q) {
    const id = item.id;
    const busy = working.has(id) || reviewing(id);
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
      q.trackerAnswer ? trackerAnswerPart(item, q, busy) : null,
      // The same card as the task panel: the blue step first, the quiet ones after it, ⋯ at the end.
      h('div', { class: 'qfoot' },
        reviewOneButton(item),
        h('button', { type: 'button', class: 'bt p', 'data-action': 'save-continue', disabled: busy, title: reviewing(id) ? 'The master is reviewing this question. Wait until it ends.' : busy ? 'Saving the answer…' : 'Save the answer; the task goes back in the pool and triage runs again', onclick: () => save(item, q) }, busy ? 'Saving…' : 'Save and continue'),
        q.trackerAnswer ? null : h('button', { type: 'button', class: 'bt quiet', 'data-action': 'save-only', disabled: busy, title: 'Save the answer on the task; triage does not run and the task stays out of the pool', onclick: () => save(item, q, true) }, 'Only save the answer'),
        noteShown.has(id) ? null : h('button', { type: 'button', class: 'bt quiet', 'data-action': 'add-note', onclick: () => { noteShown.add(id); paint(); note.focus(); } }, options.length ? '+ Add a note' : '+ Write an answer'),
        q.trackerAnswer ? h('span', { class: 'sp' }) : h('span', { class: 'sp' }, closeMenu(item, busy))),
    ];
  }

  /** Tracker project: the answer stays in Autopilot; posting it to the tracker is a box that is off, and the card names the CLI command. */
  function trackerAnswerPart(item, q, busy) {
    const id = item.id;
    return h('div', { class: 'q-tracker', 'data-part': 'tracker-answer' },
      q.trackerPost ? h('label', { class: 'q-post' },
        h('input', { type: 'checkbox', 'data-action': 'post-to-tracker', checked: posts.has(id), disabled: busy,
          onchange: e => { if (e.target.checked) posts.add(id); else posts.delete(id); } }),
        ' Also post the answer to the tracker') : null,
      h('p', { class: 'qfoot', 'data-part': 'tracker-note' },
        'The answer stays in Autopilot and triage reads it; nothing is written to the tracker unless you tick the box. From an agent session: ',
        h('code', {}, `autopilot task answer ${id} --option N`)),
      q.trackerUrl ? h('a', { href: q.trackerUrl, target: '_blank', rel: 'noopener noreferrer', 'data-action': 'open-tracker' }, 'Open in tracker ↗') : null);
  }

  /** The ⋯ of a question: Close task (red), with Undo in the toast. */
  function closeMenu(item, busy) {
    return moreMenu(item.id, [{ label: 'Close task', action: 'close-task', danger: true, run: () => closeTask(item) }], busy).el;
  }

  async function save(item, q, only = false) {
    const id = item.id;
    if (working.has(id)) return;
    const index = chosen.get(id) ?? null;
    const note = noteFor(id);
    const text = answerText(index, index === null ? '' : (q.options || [])[index], note.value);
    if (!text) { toast('Pick an option or write an answer first.', true); return; }
    working.add(id); paint();
    try {
      if (only) {
        await post(`${base(key)}/tasks/${encodeURIComponent(id)}/answer`, answerBody(text, null, q.question));
        writeDraft(key, id, ''); note.value = ''; chosen.delete(id); noteShown.delete(id); notes.delete(id);
        toast(`Answer saved on #${id}. Triage runs again when you put it in the pool.`);
        working.delete(id);
        await load().catch(() => paint());
        return;
      }
      const body = answerBody(text, index, q.question);
      if (q.trackerAnswer && posts.has(id)) body.postToTracker = true;
      const result = await post(`${base(key)}/tasks/${encodeURIComponent(id)}/answer-and-continue`, body);
      posts.delete(id);
      writeDraft(key, id, ''); note.value = ''; chosen.delete(id); noteShown.delete(id); notes.delete(id);
      // The option ended the task (it is not in the pool): say so, with a way back.
      if (result && result.inPool === false) reopenToast(id, `Task #${id} closed.`);
      else if (q.trackerAnswer) toast(`Answer saved on #${id}. Triage runs again; ${body.postToTracker ? 'the answer is posted to the tracker' : 'nothing is written to the tracker'}.`);
      else toast(`Answer saved. #${id} is in the pool and triage runs again.`);
      if (result && result.note && q.trackerAnswer) toast(result.note, true);
      else if (result && result.note) {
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
    // The line is the master's answer, whole; the question, the reason and Undo open with a click, so a long answer takes one line.
    const undoButton = h('button', { type: 'button', class: 'bt quiet undo', onclick: async e => {
          e?.stopPropagation?.();
          const putBack = d.kind === 'put-back';
          const ok = await ask(putBack
            ? { title: 'Undo this put-back?', confirm: 'Undo', body: h('p', {}, `Task #${d.workItemId} leaves the pool and is parked again. The pool does not put it back until you do.`) }
            : d.kind === 'task-signal'
            ? { title: 'Undo this task signal decision?', confirm: 'Undo', body: h('p', {}, `What the master did about the task signal of task #${d.workItemId} is taken back: a parked task goes back in the pool, and the note of one more attempt is removed.`) }
            : d.kind === 'depends-on'
            ? { title: 'Undo this link?', confirm: 'Undo', body: h('p', {}, `The label ${d.answer} leaves task #${d.workItemId}. The task no longer waits for the other task.`) }
            : d.kind === 'budget-end'
            ? { title: 'Undo this final outcome?', confirm: 'Undo', body: h('p', {}, `Task #${d.workItemId} is restored as it was (its text, or reopened; subtasks of a split are closed) and goes back in the pool with a fresh budget.`) }
            : d.outsidePool
            ? { title: 'Undo this answer?', confirm: 'Undo', body: h('p', {}, `The master's answer leaves task #${d.workItemId}. The question opens here again. The task is not added to the pool.`) }
            : { title: 'Undo this answer?', confirm: 'Undo', body: h('p', {}, `The master's answer leaves task #${d.workItemId}, which goes back in the pool. A question meant for you opens here again.`) });
          if (!ok) return;
          try {
            const result = await post(`${base(key)}/pool/decisions/${d.id}/revert`);
            if (result && result.reverted === false) toast(putBack ? `Not undone. #${d.workItemId} may be running: pause the pool first.` : 'Not undone.', true);
            else toast('Undone.');
            await load();
          } catch (err) { toast(err.message, true); }
        } }, 'Undo');
    const detail = h('div', { class: 'dec-full' },
      h('p', { class: 'dec-q' }, d.question),
      d.reason ? h('p', { class: 'dec-r' }, d.reason) : null,
      h('p', {}, undoButton));
    const row = h('div', { class: 'dec', 'data-id': id, role: 'button', tabindex: '0', 'aria-expanded': 'false' },
      h('div', { class: 'dec-line' + (d.outsidePool ? ' has-op' : '') },
        h('span', { class: 't', title: new Date(d.createdAt).toLocaleString() }, whenText(d.createdAt)),
        h('a', { class: 'w-id', href: pipelineTaskHref(key, d.workItemId), title: d.title, onclick: e => e?.stopPropagation?.() }, `#${d.workItemId}`),
        d.outsidePool ? h('span', { class: 'op', 'data-part': 'outside-pool' }, 'outside the pool') : null,
        h('span', { class: 'a' }, d.answer)),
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
      answeredBody.append(h('div', { class: 'dec-more' }, h('button', { type: 'button', class: 'bt quiet', onclick: () => { showAllAnswered = true; paintAnswered(); } }, `Show all ${answered.length}`)));
    }
  }

  const weeklyBody = h('div', { 'data-part': 'master-weekly', hidden: true });
  await load();
  // A link to one question brings it into sight once; later refreshes leave the scroll where the person has it.
  if (asked) view.querySelector(`[data-kind="question"][data-id="${CSS.escape(asked)}"]`)?.scrollIntoView({ block: 'center' });
  live.beat(true);
  mountLive(live);
  live.start();
  waitsSection = h('section', { class: 'panel', 'data-part': 'waits', 'aria-label': 'Waits for you' },
    h('div', { class: 'w-head' }, h('h3', {}, 'Waits for you'), waitsCount, orderToggle),
    waitsBody);
  answeredSection = h('section', { class: 'panel', 'data-part': 'answered', 'aria-label': 'Answered by the master' },
    h('div', { class: 'w-head' }, h('h3', {}, 'Answered by the master'), answeredCount, h('span', { class: 'sub' }, 'newest first')),
    weeklyBody, answeredBody);
  leftColumn = h('div', { class: 'inbox-left' }, waitsSection);
  placeSignals();
  view.append(h('div', { class: 'inbox', 'data-page': 'inbox' },
    h('div', { class: 'inbox-bar' }, stats, reviewBar),
    hiddenSlot,
    h('div', { class: 'inbox-cols' }, leftColumn, answeredSection)));
  paintHidden();
  return () => { stopped = true; live.stop(); };
}
