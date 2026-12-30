import { get, post, put as putJson, del } from './api.js';
import { releaseUrl, releaseName, runReleaseControl, releaseBranch } from './release.js';
import { ensureStepRegistry } from './stepnames.js';
import { openSettingsDialog, saveSession } from './pooleditor.js';
import { RESUMED } from './nextbar.js';
import { h, clear, put, toast, undoToast, emptyState, ask, busy, liveIndicator, mountLive, ratingText } from './dom.js';
import { statusDot } from './ui.js';
import { pipelineHref, pipelineTaskHref, pipelineLogHref } from './pipelinelink.js';
import * as unattended from './poolunattended.js';
import { modelPanel } from './modelpanel.js';
import { signalLinkText, selfCheckRow, ageText, selfCheckBanner, selfCheckWarning, selfCheckAction, selfCheckHidden, hiddenCheckAt, hideCheck } from './poolselfcheck.js';
import { runPoolButton } from './poolrun.js';
import { signInButton, signInGuide, cachedAccount } from './claudeaccount.js';
import { btn } from './buttons.js';
import { finalPrControl, releaseFinalPrButton, mergedTasks, openFinalPr } from './poolintegration.js';
import { poolBanner } from './settingsautopilot.js';
import { insightsPanel } from './poolinsights.js';
import { attachDrag, keyTarget } from './pooldrag.js';
import {
  statePill, subChips, settingsChangedNote, progressSegments, rowPill, queueWindow, eventView, eventWindow,
  readinessCounts, estimateAgentRuns, startedAt, projectBranchRole, EVENT_CAP, workingSlots, gateSlots, doneCounts, minutesLeft, duration, WAIT_GROUPS,
  interruptedText, agentFailureText, queueRowView, poolIsEmpty, putBack, summarySentence, waitLine, waitOf, estimateLines, slotSteps, finishedSteps, elapsedText,
  poolStateLine, poolAccountLine, signInLines, signInSettingsHref,
} from './poolstatus.js';

// The Pool page in the panel look (D-054): the state bar with the live indicator and Pause pool, the Autopilot
// mode banner, six number tiles, the progress with honest waiting counts and the estimate, the running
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
const DOT_OF = { run: 'now', ok: 'ok', need: 'human', warn: 'wait', bad: 'wait', idle: '' };
const CHIP_OF = { run: 'chip pill run', ok: 'chip pill ok', need: 'chip pill warn', warn: 'chip pill warn', bad: 'chip pill bad', idle: 'chip pill' };

// ---- small shared pieces ----

/**
 * A quiet ⋯ with a menu (the markup of the task panel's next-step bar, nextbar.js). items: [{ action, label, hint, red, href }];
 * act(action, button) runs one. `open` and `onToggle` keep a menu open across the page's live redraws.
 */
function moreMenu(items, act, { label = 'More actions', open = false, onToggle = null, part = 'pool-more-menu' } = {}) {
  const panel = h('div', { class: 'nb-menu', role: 'menu', 'data-part': part, hidden: true },
    items.map((x, i) => [
      x.red && i > 0 ? h('div', { class: 'nb-sep', role: 'separator' }) : null,
      x.href
        ? h('a', { role: 'menuitem', class: 'bt nb-mi', href: x.href, 'data-action': x.action, onclick: () => show(false) }, h('span', { class: 'nb-mi-label' }, x.label))
        : h('button', { type: 'button', role: 'menuitem', class: `bt nb-mi${x.red ? ' nb-red' : ''}`, 'data-action': x.action,
          onclick: ev => { show(false); return act(x.action, ev && ev.currentTarget); } },
          h('span', { class: 'nb-mi-label' }, x.label), x.hint ? h('span', { class: 'nb-hint muted' }, x.hint) : null)]));
  const toggle = h('button', { type: 'button', class: 'bt i nb-more', 'data-action': 'more', title: label, 'aria-label': label, 'aria-haspopup': 'menu', 'aria-expanded': 'false',
    onclick: () => show(toggle.getAttribute('aria-expanded') !== 'true') }, '⋯');
  const wrap = h('span', { class: 'nb-more-wrap' }, toggle, panel);
  // A click anywhere else closes it; so does Escape, from the ⋯ or from an item.
  // A menu the live redraw replaced only lets go of the page: the new one holds the open state.
  const outside = ev => {
    if (!wrap.isConnected) { document.removeEventListener('click', outside, true); return; }
    if (!wrap.contains(ev.target)) show(false);
  };
  function show(on) {
    toggle.setAttribute('aria-expanded', String(on));
    if (on) panel.removeAttribute('hidden'); else panel.setAttribute('hidden', '');
    if (on) document.addEventListener('click', outside, true); else document.removeEventListener('click', outside, true);
    if (onToggle) onToggle(on);
  }
  wrap.addEventListener('keydown', ev => { if (ev.key === 'Escape' && toggle.getAttribute('aria-expanded') === 'true') { show(false); toggle.focus(); } });
  if (open) show(true);
  return wrap;
}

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
 * The small stepper of one running task (Build, Review, Approve, Merge; Research, Proposals, Report for research) and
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
  ensureStepRegistry(get); // the step names of the running tasks' stepper come from the server (Core registry)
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
  get(`${base(key)}/pipelines`).then(c => { pipelineName = c.currentName || ''; if (status) factsView(); },() => { /* Settings in effect shows no pipeline */ });
  let counts = null;
  let showAllRows = false;
  let showAllEvents = false;
  let focusAfter = null;
  let waitFilter = null; // the legend narrows the queue to one waiting group
  let whyOpen = false;
  let stopDrag = null;
  let drawn = null;
  // The page of a project that never ran shows one sentence in place of the counters, the progress and the slots.
  const nothing = h('section', { class: 'panel pool-nothing', 'data-part': 'pool-nothing', 'aria-label': 'Nothing has run' });

  const redraw = () => { topView(); dashView(); slotsView(); queueView(); eventsView(); factsView(); nothingView(); };

  function nothingView() {
    const empty = poolIsEmpty(status, items);
    nothing.hidden = !empty;
    for (const part of [dash, slotsPanel]) part.hidden = empty;
    clear(nothing);
    if (empty) put(nothing, h('h2', {}, 'Nothing has run in this project yet'), h('p', { class: 'pool-none' }, '0 done · queue empty · no events'));
  }

  // ----- the state bar: title, state chip, one sentence and the one step; Pause and a quiet ⋯ while a run works -----
  // The sign-in guide stays open across redraws in every state, until Check again finds the account or Close.
  const guide = h('div', { class: 'pool-signin-guide', 'data-part': 'pool-signin-guide', hidden: true });
  let headMenuOpen = false;

  // The account line. The button is made once, so a redraw during its request keeps it disabled. It only starts
  // the sign-in: no pool request, running agents are left alone. The account name is read on open and on Check again.
  let account = null;
  let lineState = '';
  const accountLine = h('div', { class: 'pool-account', 'data-part': 'pool-account' });
  cachedAccount().then(a => { account = a; if (status) accountView(); }, () => { /* the line names no account */ });

  // The sign-ins in turn (GET /claude/sign-ins). Read on open, when the state bar's state changes, at most once
  // per minute while status updates come in (also the ones that change nothing else), and after a check. A failed read
  // keeps the last list. The line is rebuilt only when what it says changed, so a quiet page keeps focus.
  const SIGN_INS_EVERY_MS = 60000;
  let signIns = null;
  let signInsAt = 0;
  let signInsReading = null;
  const pendingAgain = new Set();
  let accountDrawn = null;
  function readSignIns() {
    signInsAt = Date.now();
    signInsReading ??= (async () => {
      try { const rows = await get('/claude/sign-ins'); if (Array.isArray(rows)) signIns = rows; }
      catch { /* the last list stays */ }
      finally { signInsReading = null; }
      if (!stopped && status) accountView();
    })();
    return signInsReading;
  }

  /** The selector of the control of the account line that has the focus, or null. */
  function accountFocus() {
    const el = document.activeElement;
    if (!el || !accountLine.contains(el)) return null;
    const name = el.getAttribute('data-sign-in');
    return name ? `[data-sign-in="${name}"]` : `[data-action="${el.getAttribute('data-action')}"]`;
  }

  /** At most one read of the sign-ins a minute; the relative times are redrawn on every status update. */
  function accountTick(changed = false) {
    if (changed || Date.now() - signInsAt >= SIGN_INS_EVERY_MS) readSignIns();
    accountView();
  }

  function accountView(focused = accountFocus()) {
    const a = poolAccountLine(lineState, account, signIns, Date.now());
    const next = JSON.stringify([a, [...pendingAgain]]);
    if (next !== accountDrawn) { accountDrawn = next; drawAccount(a); }
    if (focused) accountLine.querySelector(focused)?.focus();
    drawSignInsRow();
  }

  // The row "Claude sign-ins" of Settings in effect. Its dd is kept and drawn again only when its lines changed,
  // so the link keeps the focus; factsView makes a fresh dd and draws it.
  let signInsDd = null;
  let signInsRowDrawn = null;
  function drawSignInsRow() {
    if (!signInsDd) return;
    const lines = signInLines(lineState, account, signIns, Date.now());
    const sig = JSON.stringify(lines);
    if (sig === signInsRowDrawn) return;
    signInsRowDrawn = sig;
    const focused = document.activeElement && signInsDd.contains(document.activeElement);
    clear(signInsDd);
    put(signInsDd,
      lines.map(l => l.warn ? h('span', { class: 'fx-line fx-warn' }, l.warn)
        : h('span', { class: 'fx-line', 'data-part': 'sign-in-usage' }, l.name, l.age ? [' ', h('span', { class: 'fx-quiet' }, l.age)] : null,
          l.usage ? [' ', h('span', { class: 'fx-quiet' }, l.usage)] : null,
          l.why ? [' ', h('span', { class: 'fx-warn' }, l.why)] : null)),
      h('a', { class: 'fx-more', href: signInSettingsHref(key), 'data-action': 'open-sign-in-settings' }, 'Open sign-in settings'));
    if (focused) signInsDd.querySelector('a')?.focus();
  }

  function drawAccount(a) {
    const warn = a.tone === 'warn';
    accountLine.setAttribute('class', warn ? 'pool-account warn' : 'pool-account');
    // While every sign-in is fine the line takes no space; the row in Settings in effect says the same.
    accountLine.hidden = !warn;
    if (!warn) { if (accountLine.getAttribute('role')) accountLine.removeAttribute('role'); clear(accountLine); return; }
    accountLine.setAttribute('role', 'status');
    const names = list => list.map((n, i) => [i > 0 ? ', ' : null, n]);
    const readyOf = x => [h('b', {}, x.name), ` (${x.lastUse}${x.usage ? `, ${x.usage}` : ''})`];
    const at = a.who.indexOf(': ');
    const lead = a.who === 'Sign-ins:' ? 'Sign-ins: ' : null;
    const who = lead
      ? [lead,
        names(a.out.map(x => h('span', { class: 'pool-account-out' }, h('b', {}, x.name), ' ', x.text))),
        a.out.length && a.ready.length ? ' · ready: ' : null,
        names(a.ready.map(readyOf))]
      : at < 0 ? a.who
      : [a.who.slice(0, at + 2), warn ? h('span', { class: 'pool-account-out' }, h('b', {}, a.who.slice(at + 2))) : h('b', {}, a.who.slice(at + 2))];
    const buttons = a.again.map(name => {
      const b = btn({ label: a.again.length > 1 ? `Sign in again: ${name}` : 'Sign in again',
        attrs: { 'data-action': 'sign-in-again', 'data-sign-in': name, ...(a.again.length > 1 ? {} : { 'aria-label': `Sign in again: ${name}` }) },
        onclick: ev => signInAgain(name, ev.currentTarget) });
      if (pendingAgain.has(name)) b.disabled = true;
      return b;
    });
    clear(accountLine);
    put(accountLine,
      warn ? h('span', { class: 'pool-account-dot', 'aria-hidden': 'true' }) : null,
      h('span', { class: 'pool-account-who' }, who),
      buttons,
      h('a', { href: signInSettingsHref(key), 'data-action': 'open-sign-in-settings' }, 'Open sign-in settings'));
  }

  const signInPath = (name, tail) => `/claude/sign-ins/${encodeURIComponent(name)}${tail}`;
  async function signInAgain(name, button) {
    pendingAgain.add(name);
    try {
      await busy(button, async () => {
        try { openGuide(await post(signInPath(name, '/login')), name); }
        catch (e) { toast(e.message, true); }
      });
    } finally { pendingAgain.delete(name); }
    accountView();
    // A disabled button loses the focus; give it back once it is enabled again.
    setTimeout(() => { if (!document.activeElement || document.activeElement === document.body) accountLine.querySelector(`[data-sign-in="${name}"]`)?.focus(); }, 0);
  }

  function openGuide(start, name = null) {
    const check = h('button', { type: 'button', class: 'bt', 'data-action': 'check-again' }, 'Check again');
    check.addEventListener('click', () => busy(check, async () => {
      if (name) {
        let checked;
        try { checked = await post(signInPath(name, '/check')); }
        catch (e) { toast(e.message, true); return; }
        await readSignIns();
        const row = signIns?.find(r => r.name === name);
        // The default sign-in is the account of this computer: the check just made a newer answer about it.
        if (row?.isDefault && checked?.account) { account = checked.account; accountView(); }
        if (row?.state !== 'ready') { toast(`"${name}" is not signed in yet.`, true); return; }
        toast(`The sign-in "${name}" is signed in.`);
        closeGuide();
        return;
      }
      try { account = await cachedAccount({ force: true }); }
      catch (e) { toast(e.message, true); return; }
      readSignIns();
      accountView();
      if (account?.loggedIn !== true) { toast(account?.problem || 'Claude Code is not signed in yet.', true); return; }
      toast(`Signed in as ${account.email || 'unknown email'}.`);
      closeGuide();
    }));
    const close = h('button', { type: 'button', class: 'bt g', 'data-action': 'close-guide', onclick: () => closeGuide() }, 'Close');
    clear(guide);
    put(guide, signInGuide(start), h('div', { class: 'pool-signin-acts' }, check, close));
    guide.hidden = false;
    noticesView();
  }

  function closeGuide() {
    guide.hidden = true;
    clear(guide);
    noticesView();
    (top.querySelector('[data-action="sign-in"]') ?? accountLine.querySelector('[data-action="sign-in-again"]') ?? accountLine.querySelector('a'))?.focus();
  }

  function noticesView() {
    const focused = document.activeElement && guide.contains(document.activeElement) ? document.activeElement : null;
    clear(notices);
    const failureText = status?.busy ? null : agentFailureText(status);
    // The failure says what broke; its Sign in is the state line's (one Sign in on the page).
    put(notices,
      failureText ? h('div', { class: 'pool-agent-failed', role: 'alert', 'data-part': 'pool-agent-failed' }, h('p', {}, failureText)) : null,
      guide.hidden ? null : guide);
    notices.hidden = notices.childElementCount === 0;
    focused?.focus();
  }

  // A pause has a way back: Undo calls POST pool/resume. The toast shows only after the pause request succeeded.
  const pauseUndo = text => undoToast(text, () => post(`${base(key)}/pool/resume`), { done: RESUMED, after: () => refresh(true) });

  async function pauseNow() {
    const ok = await ask({ title: 'Pause now?', confirm: 'Pause now', danger: true, body: [
      h('p', {}, 'Stops the running agents at once. Their work is saved and Resume goes on from it.')] });
    if (!ok) return;
    try { await post(`${base(key)}/pool/pause`, { now: true }); pauseUndo('The pool is pausing.'); await refresh(true); } catch (e) { toast(e.message, true); }
  }

  async function headAction(action) {
    if (action === 'pause') { try { await post(`${base(key)}/pool/pause`); pauseUndo('The pool is paused. Running tasks finish.'); await refresh(true); } catch (e) { toast(e.message, true); } }
    else if (action === 'pause-now') await pauseNow();
    else if (action === 'resume') await resumeNow();
    else if (action === 'run') await runPool(runPoolButton(items.length, status?.pause).resume);
    else if (action === 'open-final-pr') await openFinalPr(key, status.integration, () => refresh(true));
  }

  function topView() {
    // Read before clear(top): it takes the account line out of the page, and the focus with it.
    const focused = accountFocus();
    clear(top);
    const p = statePill(status, status?.busy);
    const { chips } = subChips(status);
    const line = poolStateLine(status, { queued: items.length, signInFailure: !status?.busy && !!status?.agentFailure?.signIn });
    const sub = p.tone === 'run' && chips[0] ? ` · ${chips[0].text}` : '';
    const linkOf = x => x.action === 'account-settings'
      ? h('a', { href: signInSettingsHref(key), 'data-action': x.action }, x.label)
      : h('a', { href: x.href, target: '_blank', rel: 'noopener noreferrer', 'data-action': x.action }, x.label);
    const stepOf = x => {
      const cls = x.kind === 'p' ? 'bt p' : 'bt';
      if (x.action === 'pick-tasks') return h('a', { class: cls, href: `#/p/${encodeURIComponent(key)}/tasks`, 'data-action': x.action }, x.label);
      if (x.action === 'inbox') return h('a', { class: cls, href: inboxHref(), 'data-action': x.action }, x.label);
      if (x.action === 'sign-in') return signInButton(cls, x.label, openGuide, x.action);
      return h('button', { type: 'button', class: cls, 'data-action': x.action, onclick: ev => busyRun(ev.currentTarget, () => headAction(x.action)) }, x.label);
    };
    const quiet = line.state === 'running';
    top.classList.toggle('quiet', quiet);
    put(top,
      h('div', { class: 'pool-state', 'data-state': line.state },
        h('h1', {}, 'Pool'),
        quiet ? null : h('span', { class: CHIP_OF[p.tone] ?? 'chip pill', title: summarySentence(status) }, h('span', { class: 'dot', 'aria-hidden': 'true' }), (p.text || 'Unknown') + sub),
        quiet ? null : h('span', { class: 'pool-say', 'data-part': 'pool-say', 'data-state': line.state }, line.text)),
      h('div', { class: 'pool-actions', 'data-part': 'pool-actions' },
        line.links.map(linkOf),
        line.pause ? h('button', { type: 'button', class: 'bt', 'data-action': 'pause', title: 'Started tasks finish; no new ones start',
          onclick: ev => busyRun(ev.currentTarget, () => headAction('pause')) }, 'Pause') : null,
        line.step ? stepOf(line.step) : null,
        line.menu.length ? moreMenu(line.menu, a => headAction(a), { open: headMenuOpen, onToggle: on => { headMenuOpen = on; }, part: 'pool-head-menu' }) : null),
      settingsChangedNote(status) ? h('div', { class: 'pool-settings-note', 'data-part': 'settings-changed-note', role: 'note' }, settingsChangedNote(status)) : null,
      accountLine);
    const changed = line.state !== lineState;
    lineState = line.state;
    accountTick(changed);
    if (focused) accountLine.querySelector(focused)?.focus();
    noticesView();
  }

  /** Disables the button while its action runs, so a second click does not post twice. */
  async function busyRun(button, run) {
    if (button) button.disabled = true;
    try { await run(); } finally { if (button && button.isConnected !== false) button.disabled = false; }
  }

  // ----- the dashboard card: the warning strip on a problem, one progress, four tiles, then rows only when there is something to do -----
  const inboxHref = () => `#/p/${encodeURIComponent(key)}/inbox`;

  // A person can hide the strip of the latest check; the next check shows again. The row "Last self-check" always shows it.
  function checkState() {
    const now = new Date(Date.now());
    const hidden = selfCheckHidden(status, hiddenCheckAt(globalThis.localStorage, key));
    const problem = hidden ? null : selfCheckBanner(status);
    // A warning with an action is a strip at the top too; a warning without a known target stays in the row, in amber.
    const warning = hidden ? null : selfCheckWarning(status, key);
    const row = selfCheckRow(status, { now, stripped: !!(problem || warning), runStart: startedAt(status) });
    return { hidden, problem, warning, row };
  }

  // The ages of the self-check change every minute while the answer of the server does not. Only their own text is
  // drawn again then: a full redraw would close an open list and drop the focus.
  const stripText = at => `Self-check ${ageText(Date.now() - new Date(at))}: `;
  let stripAge = null;
  let checkDd = null;
  let checkDrawn = null;
  function drawCheckRow(row) {
    if (!checkDd || !row) return;
    const sig = JSON.stringify(row);
    if (sig === checkDrawn) return;
    checkDrawn = sig;
    checkDd.setAttribute('class', row.tone === 'warn' ? 'fx-warn' : '');
    checkDd.setAttribute('data-verdict', row.verdict);
    clear(checkDd);
    put(checkDd, row.next ? [row.text.slice(0, -row.next.length), h('span', { class: 'fx-quiet' }, row.next)] : row.text);
  }
  function ageTick() {
    drawCheckRow(checkState().row);
    if (stripAge) stripAge.element.textContent = stripText(stripAge.at);
  }

  // Branch names wrap after "/" and "-" (a <wbr> there); they are plain text, not a code box.
  const wrapName = name => String(name).split(/(?<=[/-])/).flatMap((part, at) => (at ? [h('wbr'), part] : [part]));

  function dashView() {
    clear(dash);
    const seg = progressSegments(status);
    const est = estimateLines(status);
    const s = status?.settings ?? {};
    const w = status?.waitCounts;
    const started = startedAt(status);
    const { problem, warning } = checkState();
    const done = doneCounts(status);
    const percent = seg.total ? Math.round((seg.done / seg.total) * 100) : 0;
    const left = est ? est.main : (minutesLeft(status) ? `about ${duration(minutesLeft(status))} left` : '');
    const you = status?.waiting?.filter(x => x.group === 'you') ?? [];
    const youCount = w ? w.you : status?.parked?.length ?? 0;
    const pub = status?.publisher;
    // The rows under the tiles: only what a person can act on or decide, each with its button at the right.
    const todo = (part, title, sub, button) => h('div', { class: 'pool-todo', 'data-part': part },
      h('div', { class: 'what' }, h('b', {}, title), h('span', { class: 'sub' }, sub)), button);
    const joined = (nodes, sep) => nodes.flatMap((x, at) => (at ? [sep, x] : [x]));
    const releaseRows = (status?.releaseIntegrations ?? []).map(r => {
      const button = releaseFinalPrButton(key, r.integration, () => refresh(true), r.release);
      const n = (r.integration.merges ?? []).length;
      return button ? todo('pool-todo-final-pr', `Release ${r.release} has no final PR yet`, `${plural(n, 'task')} merged into its branch`, button) : null;
    });
    const drafts = pub?.localDrafts ?? [];
    const draftsRow = drafts.length === 0 ? null : todo('pool-local-drafts',
      `${drafts.length} draft${drafts.length === 1 ? '' : 's'} ${drafts.length === 1 ? 'waits' : 'wait'} to be published`,
      [joined(drafts.slice(0, 5).map(d => h('span', { title: d.text }, `#${d.id}`)), ', '), drafts.length > 5 ? ' …' : ''],
      pub.canPublish ? btn({ label: 'Publish waiting drafts', title: 'Push each branch and open its pull request with the current publisher', attrs: { 'data-part': 'pool-publish-drafts' },
        onclick: async ev => busyRun(ev.currentTarget, async () => {
          try {
            const r = await post(`${base(key)}/pool/publish-drafts`);
            toast(`Published ${r?.published ?? 0} of ${r?.results?.length ?? 0} drafts.` + (r?.results?.some(x => x.status === 'failed' || x.status === 'refused') ? ' ' + r.results.find(x => x.status === 'failed' || x.status === 'refused').message : ''));
            await refresh(true);
          } catch (e) { toast(e.message, true); }
        }) }) : null);
    // ADR 0246: waiting published pull requests, high win and low shipping risk first (the server sorts them).
    const rated = status?.ratings ?? [];
    const ratedRow = rated.length === 0 ? null : todo('pool-ratings',
      `${rated.length} pull request${rated.length === 1 ? '' : 's'} ${rated.length === 1 ? 'waits' : 'wait'} for a merge decision`,
      [joined(rated.slice(0, 8).map(r => h('span', { title: `Win: ${ratingText(r.win)}. Shipping risk: ${ratingText(r.shippingRisk)}` },
        `#${r.id} win ${r.win?.level ?? '?'}, risk ${r.shippingRisk?.level ?? '?'}`)), ' · '), rated.length > 8 ? ' …' : ''], null);
    const actionLink = target => target ? h('a', { class: 'sc-action', href: target.href, 'data-part': 'pool-selfcheck-action' }, target.label) : null;
    // Task signals (ADR 0054) are read in the Inbox: the second part of the text of the tile "Waiting for you".
    const signalLink = signalLinkText(status);
    const hideButton = () => h('button', { type: 'button', class: 'bt g', 'data-part': 'pool-selfcheck-hide', title: 'Hide until the next self-check',
      onclick: () => { hideCheck(globalThis.localStorage, key, status.selfCheck.last.at); dashView(); factsView(); } }, 'Hide');
    const stripHead = at => {
      const element = h('b', {}, stripText(at));
      stripAge = { element, at };
      return element;
    };
    stripAge = null;
    const rate = est?.rate ?? null;
    const eta = [left, rate].filter(Boolean).join(' · ');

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
    // The tile is a link while something waits for a person or a task signal is in the Inbox (also at count 0).
    const ids = you.length ? you.slice(0, 3).map(x => '#' + x.id).join(', ') + (you.length > 3 ? ' …' : '') : 'tasks and decisions';
    const youTile = youCount > 0
      ? h('a', { class: 'tile att', href: inboxHref(), title: 'Open the Inbox', 'data-part': 'pool-tile-you' },
        tile('Waiting for you', String(youCount), signalLink ? `${ids}, ${signalLink}` : ids))
      : signalLink ? h('a', { class: 'tile', href: inboxHref(), title: 'Open the Inbox', 'data-part': 'pool-tile-you' }, tile('Waiting for you', '0', signalLink))
      : h('div', { class: 'tile', 'data-part': 'pool-tile-you' }, tile('Waiting for you', '0', 'nothing needs you'));

    put(dash,
      problem ? h('div', { class: 'warn', role: 'alert', 'data-part': 'pool-selfcheck-problem' },
        h('span', { class: 'warn-text' }, stripHead(problem.at), problem.reason),
        actionLink(selfCheckAction(key, problem.target)),
        problem.action ? h('button', { type: 'button', class: 'bt g why', 'aria-expanded': String(whyOpen), onclick: () => { whyOpen = !whyOpen; dashView(); } }, 'Why?') : null,
        hideButton()) : null,
      warning ? h('div', { class: 'warn', role: 'status', 'data-part': 'pool-selfcheck-warning' }, h('span', { class: 'warn-text' },
        stripHead(warning.at), warning.reason),
        actionLink(warning.action), hideButton()) : null,
      problem?.action && whyOpen ? h('p', { class: 'warn-why' }, h('b', {}, 'Suggested: '), problem.action) : null,
      h('div', { class: 'prog', 'data-part': 'pool-progress', role: 'group', 'aria-label': 'Progress' },
        h('div', { class: 'ptop' },
          h('span', { class: 'big' }, `${percent}%`),
          h('span', { class: 'of' }, `${seg.done} of ${seg.total} tasks done`),
          eta ? h('span', { class: 'eta' }, eta) : null),
        h('div', { class: 'pool-bar', role: 'img', 'aria-label': `${seg.done} done, ${seg.running} running${line ? ', ' + line.replaceAll(' · ', ', ') : ''}` },
          seg.total === 0 ? h('span', { class: 'pool-seg-slot', style: 'flex:1' })
            : [bar(seg.done, 'done'), bar(seg.running, 'running'), bar(seg.you, 'you'), bar(seg.other, 'other'), bar(seg.slot, 'slot'), bar(seg.pool, 'pool')]),
        h('div', { class: 'leg' }, legend.map(legendItem))),
      h('div', { class: 'tiles', 'data-part': 'pool-tiles' },
        h('div', { class: 'tile' }, tile('Slots', `${workingSlots(status).length} / ${s.concurrency ?? 1}`, 'busy now')),
        h('div', { class: 'tile' }, tile('This run', counts ? `${counts.thisRunMerged} / ${counts.thisRunPlanned}` : `${done.inRun} / ${status?.progress?.total ?? 0}`, started ? `merged since ${hhmm(started)}` : 'merged')),
        youTile,
        h('div', { class: 'tile' }, tile('Agent runs today', String(status?.agentRunsToday ?? 0), s.maxAgentRuns ? `of ${s.maxAgentRuns} allowed` : 'no daily limit'))),
      // Only when there is something to do: with nothing due the card ends with the tiles.
      ...releaseRows.filter(Boolean), draftsRow, ratedRow);
  }

  // ----- running now: one 34px row per working slot: slot, #id and title, step dots, time, a quiet ⋯ -----
  let rowMenuOpen = null; // the row whose ⋯ is open, kept across the live redraws: 'slot:<id>' or 'queue:<id>'
  const rowMenu = (where, id, list, act) => moreMenu(list, act, { label: `More actions for #${id}`, open: rowMenuOpen === `${where}:${id}`,
    onToggle: on => { rowMenuOpen = on ? `${where}:${id}` : rowMenuOpen === `${where}:${id}` ? null : rowMenuOpen; }, part: `pool-${where}-menu` });

  // Stop this task: asks first, then the pool run stops that agent at its next turn and parks the task.
  async function stopSlot(id) {
    const ok = await ask({ title: `Stop task #${id}?`, confirm: 'Stop this task', danger: true, body: [
      h('p', {}, 'The agent stops within a few seconds. The task is parked as interrupted; its work is saved and Put back queues it again.')] });
    if (!ok) return;
    try {
      const r = await post(`${base(key)}/pool/slots/${encodeURIComponent(id)}/stop`);
      toast(r?.stopped === false ? `#${id} had already left its slot.` : `Stopping #${id}…`);
      await refresh(true);
    } catch (e) { toast(e.message, true); }
  }

  function slotsView() {
    clear(slotsPanel);
    const running = workingSlots(status);
    // A task that ended a moment ago stays as a done row for two minutes, so its end is seen (status.finished).
    // pool.maxTasksInFlight: a task in the merge gate holds no slot, so it is listed apart (status.slots[].inGate).
    const inGate = gateSlots(status);
    const finished = (status?.finished ?? []).filter(f => !running.some(s => s.id === f.id) && !inGate.some(s => s.id === f.id));
    put(slotsPanel, panelHead('Running now', `${running.length} / ${status?.settings?.concurrency ?? running.length}`));
    if (!running.length && !finished.length && !inGate.length) { put(slotsPanel, h('p', { class: 'pool-none' }, 'No task is running right now.')); return; }
    const now = new Date();
    const title = s => h('div', { class: 't', title: s.title }, h('a', { class: 'id', href: pipelineTaskHref(key, s.id) }, '#' + s.id), h('span', { class: 'ttl' }, s.title), s.stepText ? h('span', { class: 'step-note', 'data-part': 'step-text' }, s.stepText) : null);
    put(slotsPanel, running.map((s, i) => h('div', { class: 'pool-slot', 'data-id': s.id },
      h('span', { class: 'k' }, `slot ${i + 1}`),
      title(s),
      slotStepper(s),
      h('span', { class: 'num', title: s.since ? `On this task for ${elapsedText(Math.max(0, Math.floor((now - new Date(s.since)) / 60000)))}` : null }, s.since ? short(Math.max(0, Math.floor((now - new Date(s.since)) / 60000))) : ''),
      rowMenu('slot', s.id, [
        { action: 'open', label: 'Open in Pipeline', href: pipelineTaskHref(key, s.id) },
        { action: 'live-log', label: 'Live log', href: pipelineLogHref(key, s.id) },
        { action: 'stop', label: 'Stop this task', hint: 'asks first', red: true }], () => stopSlot(s.id)))));
    if (inGate.length) {
      put(slotsPanel, h('div', { class: 'panel-sub', 'data-part': 'pool-gate' }, `In the gate, no slot: ${inGate.length}`));
      put(slotsPanel, inGate.map(s => h('div', { class: 'pool-slot gate', 'data-id': s.id },
        h('span', { class: 'k' }, 'gate'),
        title(s),
        slotStepper(s),
        h('span', { class: 'num' }, s.stepText ?? ''),
        h('span'))));
    }
    put(slotsPanel, finished.map(f => h('div', { class: 'pool-slot done', 'data-id': f.id, 'data-part': 'pool-finished' },
      h('span', { class: 'k' }, 'done'),
      title(f),
      slotStepper(f, finishedSteps(f.outcome)),
      h('span', { class: 'num', title: `Ended at ${new Date(f.at).toLocaleTimeString()}` }, 'now'),
      h('span'))));
  }

  // ----- the queue: rows in the order the pool runs them (started tasks first), each says what it waits for -----
  const slotOf = id => (status?.slots ?? []).find(s => s.id === id);
  const position = id => items.findIndex(x => x.id === id);

  // The order is saved through the existing move endpoint: the row takes the place (position) of the row it lands on.
  // The list shows the new order at once; on an error the row goes back and a toast says why.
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

  // Move to the top: the row takes the place of the first row of the pool.
  async function moveToTop(id) {
    const first = items[0];
    if (first && first.id !== id) await moveTo(id, first.id);
  }

  // Remove from the pool, with Undo for 10 s: Undo adds it again and moves it back to its place.
  async function removeFromPool(id) {
    const place = items.find(x => x.id === id)?.position ?? null;
    try {
      await del(`${base(key)}/pool/${encodeURIComponent(id)}`);
      await refresh(true);
      undoToast(`#${id} removed from the pool.`, async () => {
        try {
          await post(`${base(key)}/pool`, { id });
          if (place != null) await post(`${base(key)}/pool/${encodeURIComponent(id)}/move`, { position: place });
          await refresh(true);
        } catch (e) { toast(e.message, true); }
      });
    } catch (e) { toast(e.message, true); }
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
    // pool.overlap strict (ADR 0237): the planned waves and why a task waits.
    const plan = status?.plan;
    if (plan?.waves?.length) {
      put(queue, h('div', { class: 'pool-plan', 'data-part': 'pool-plan' },
        h('p', {}, 'Plan (strict overlap): ', plan.waves.map((w, i) => `wave ${i + 1}: ${w.map(id => '#' + id).join(', ')}`).join(' · ')),
        h('ul', {}, plan.tasks.filter(t => t.reason).map(t => h('li', { 'data-id': t.id }, `#${t.id} ${t.reason}`)))));
    }
    if (!all.length) {
      // The one "Pick tasks" is the state line's step; the header keeps its "Add tasks" link.
      put(queue, emptyState('The pool is the queue the agent works through. Add triaged tasks to it from the Tasks page.', null, 'The pool is empty'));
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
      h('span', { class: 'pool-q-title' }, h('a', { class: 'id', href: pipelineTaskHref(key, row.id) }, '#' + row.id),
        // ADR 0075: a task whose pipeline has started runs before the tasks that have not, whatever its place in the list.
        row.urgent ? h('span', { class: 'pool-q-started', 'data-part': 'pool-q-urgent', title: 'Labelled urgent: it goes to the front of the waiting tasks (a person can still move it)' }, 'urgent') : null,
        row.started ? h('span', { class: 'pool-q-started', 'data-part': 'pool-q-started', title: 'Its pipeline has started, so the pool finishes it before tasks that have not started' }, 'started') : null,
        h('span', { class: 'ttl', title: row.title }, row.title)),
      // A parked dependent names the task it waits on, as a link to it.
      h('span', { class: 'pool-q-note pool-q-chip pill ' + v.tone, 'data-part': 'pool-q-chip' },
        v.waitsFor && note === `Waits for #${v.waitsFor}`
          ? ['Waits for ', h('a', { class: 'id', 'data-part': 'pool-q-waits-link', href: pipelineTaskHref(key, v.waitsFor) }, '#' + v.waitsFor)]
          : note),
      v.action === 'putback' ? h('button', { type: 'button', class: 'bt pool-putback', 'data-part': 'pool-q-action', onclick: () => putBack(key, row.id, { post, toast, reload: () => refresh(true) }) }, 'Put back')
        : v.action === 'triage' ? h('button', { type: 'button', class: 'bt pool-triage', 'data-part': 'pool-q-action', onclick: ev => triageAgain(row.id, ev.currentTarget) }, v.again ? 'Re-triage' : 'Triage')
          : v.action === 'answer' ? h('a', { class: 'pool-answer', 'data-part': 'pool-q-action', href: inboxHref(), title: 'Answer it in the Inbox' }, 'Answer ↗') : h('span'),
      rowMenu('queue', row.id, [
        movable && position(row.id) > 0 ? { action: 'top', label: 'Move to the top' } : null,
        { action: 'open', label: 'Open in Pipeline', href: pipelineTaskHref(key, row.id) },
        { action: 'remove', label: 'Remove from the pool', hint: 'Undo for 10 s', red: true }].filter(Boolean),
        a => (a === 'top' ? moveToTop(row.id) : a === 'remove' ? removeFromPool(row.id) : null)));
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
      // A parked task that waits for another task or is held by the pool does not "need you".
      const wait = e.event === 'TaskParked' && e.taskId ? waitOf(status, e.taskId) : null;
      const text = wait && wait.group !== 'you' ? `#${e.taskId} parked: ${wait.text}` : v.text === e.event && e.detail ? e.detail : v.text;
      return h('li', { class: 'pool-ev ' + (wait && wait.group !== 'you' ? 'idle' : v.tone) }, h('time', { datetime: e.time }, hhmmss(e.time)), h('b', {}, e.event), h('span', { title: text }, text));
    })));
  }

  // ----- the settings in effect; Change opens the settings in a modal dialog -----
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

  // A redraw makes the panel again: an open merged list and the focus on a link or a list stay where they were.
  function keepFacts() {
    const rowOf = x => x.closest('dd')?.getAttribute('data-row');
    const open = [...facts.querySelectorAll('details')].filter(d => d.open).map(rowOf);
    const at = document.activeElement;
    const focused = at && facts.contains(at) && rowOf(at) ? { row: rowOf(at), tag: at.tagName.toLowerCase() } : null;
    return () => {
      for (const dd of facts.querySelectorAll('dd')) {
        const name = dd.getAttribute('data-row');
        if (!name) continue;
        const list = dd.querySelector('details');
        if (list && open.includes(name)) list.open = true;
        if (focused?.row === name) dd.querySelector(focused.tag)?.focus();
      }
    };
  }

  function factsView() {
    const restore = keepFacts();
    checkDd = null;
    clear(facts);
    const s = status?.settings;
    if (!s) return;
    const change = h('button', { type: 'button', class: 'bt g', 'data-part': 'pool-change', 'aria-haspopup': 'dialog', onclick: openEditor }, 'Change');
    const row = (k, v) => [h('dt', {}, k), h('dd', {}, v)];
    const overlap = { off: 'never wait', 'serial-list': 'hot files only', strict: 'any shared path' }[s.overlap ?? 'off'] ?? s.overlap;
    // The calm facts that were loose lines on the card. A row whose condition is false is not drawn.
    const plainRow = (k, v, part) => [h('dt', {}, k), h('dd', { 'data-part': part }, v)];
    const lines = items => items.map(x => h('span', { class: 'fx-line', title: x.title ?? null }, x.text));
    const i = status.integration;
    const pub = status.publisher;
    const role = projectBranchRole(status);
    // The branch as plain text with its merged tasks and the link of the final PR; null without a real branch.
    const branchRow = (label, integration, part) => {
      const link = finalPrControl(key, integration);
      return [h('dt', {}, label), h('dd', { class: 'fx-branch', 'data-part': part, 'data-row': label },
        wrapName(integration.branch ?? `new branch from ${integration.baseBranch}`), mergedTasks(integration), link ? h('span', { class: 'fx-more' }, link) : null)];
    };
    const releaseBranches = (status.releaseIntegrations ?? []).map(r => branchRow(`Release ${r.release} branch`, r.integration, 'release-integration'));
    const integrationRow = role === 'current' && i?.enabled ? branchRow('Integration branch', i, 'pool-integration-branch') : null;
    const earlierRow = role === 'earlier' && i?.enabled && i.branch ? branchRow('Earlier branch', i, 'earlier-branch') : null;
    // "PRs go to main" is true only when the publisher pushes; a local publisher keeps each draft as a local branch.
    const publisherRow = !pub ? null : plainRow('Publisher', pub.pushes === false ? 'local, nothing is pushed'
      : `${pub.type}${i?.enabled ? '' : `, pull requests go to ${i?.baseBranch ?? 'the base branch'}`}`, 'pool-publisher');
    // ADR 0235: each published pull request says "on" or "off" with the reason.
    // A switch-off that failed (ADR 0289) comes last, so the five lines shown always keep it.
    const autoMerge = [...status.autoMerge ?? []].sort((a, b) => !!a.switchOffFailed - !!b.switchOffFailed).slice(-5);
    const autoMergeRow = autoMerge.length === 0 ? null : plainRow('Auto-merge',
      lines(autoMerge.map(a => ({ title: a.reason, text: a.switchOffFailed ? `#${a.id} still on, ${a.reason}` : a.on ? `#${a.id} on` : `#${a.id} off, ${a.reason}` }))), 'pool-auto-merge');
    signInsDd = h('dd', { 'data-part': 'pool-signins', 'data-row': 'sign-ins' });
    signInsRowDrawn = null;
    const check = checkState().row;
    checkDd = check ? h('dd', { 'data-part': 'pool-selfcheck' }) : null;
    checkDrawn = null;
    const checkRow = checkDd ? [h('dt', {}, 'Last self-check'), checkDd] : null;
    put(facts, panelHead('Settings in effect', null, change),
      h('dl', { class: 'facts' },
        status.release ? row('Release of the run', releaseName(status.release)) : null,
        pipelineName ? [h('dt', {}, 'Pipeline'), h('dd', { class: 'pool-pipeline', 'data-part': 'pool-pipeline', title: 'The pipeline of this project' }, pipelineName)] : null,
        row('Slots', `${s.concurrency} of ${s.maxConcurrency}`),
        row('Retries', String(s.retries ?? 0)),
        row('File overlap', [overlap, s.overlap === 'serial-list' && s.serialPaths?.length ? ` · ${s.serialPaths.join(', ')}` : ''].join('')),
        row('Without a person', s.unattended ? `on${s.masterEnabled ? ', the pool master answers' : ''}` : 'off'),
        row('Always a person', (s.alwaysAsk ?? []).join(' · ') || 'nothing'),
        row('Agent runs a day', s.maxAgentRuns ? String(s.maxAgentRuns) : 'no limit'),
        row('Stop at usage', `${s.stopAtUsagePercent} % (not active: no usage source)`),
        h('div', { class: 'fx-rule', role: 'separator' }),
        releaseBranches, integrationRow, earlierRow, publisherRow, autoMergeRow,
        [h('dt', {}, 'Claude sign-ins'), signInsDd],
        checkRow));
    drawSignInsRow();
    drawCheckRow(check);
    restore();
  }

  /**
   * What the page is drawn from. Whether a self-check strip stands on the card is part of it, how old the check is is not:
   * ageTick writes the ages in place, so they never stand still and nothing else is redrawn.
   */
  function signatureOf(nextItems, nextStatus, nextCounts) {
    const now = new Date(Date.now());
    return JSON.stringify([nextItems, nextStatus, nextCounts ?? null, !!selfCheckBanner(nextStatus, now), !!selfCheckWarning(nextStatus, key, now)]);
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
      const signature = signatureOf(next, nextStatus, nextTasks?.counts);
      if (signature === drawn) { if (!stopped) { slotsView(); accountTick(); ageTick(); } return; }
      drawn = signature;
      items = next;
      status = nextStatus;
      counts = nextTasks?.counts ?? null;
      redraw();
    } catch (e) { live.beat(false); if (loud) toast(e.message, true); }
  }

  // Resume now: the server lifts the pause, drops a scheduled start and starts a run when none is active; the toast says which.
  async function resumeNow() {
    try {
      const r = await post(`${base(key)}/pool/resume`);
      toast(r?.message || 'Pause lifted.');
      await refresh(true);
    } catch (e) { toast(e.message, true); }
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
    const chip = text => h('span', { class: 'pool-chip pill' }, text || 'Unknown');
    // The branch the run would use follows the release picked in the dialog.
    const branchCell = h('div', { 'data-part': 'run-branch' });
    let runRelease = null;
    const drawBranch = () => {
      const picked = runRelease?.value();
      const from = picked ? releaseBranch(key, picked) : null;
      const target = from ?? i.baseBranch;
      const branch = from ? status.releaseIntegrations?.find(r => r.release === picked)?.integration.branch : i.branch;
      put(clear(branchCell), i.enabled
        ? [h('code', {}, branch ?? `new branch from ${target}`), h('br'), h('span', { class: 'muted' }, `One final ${i.draft === false ? '' : 'draft '}PR into ${target}. A person merges it.`)]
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
            chip(`Usage stop ${s.stopAtUsagePercent}%: not active`), chip(s.maxAgentRuns ? `Up to ${s.maxAgentRuns} agent runs per day` : 'No daily limit'))),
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

  let loadGeneration = 0;
  async function load() {
    const mine = ++loadGeneration;
    // The insights take over a second; the page is drawn without them and the panel is added when they arrive.
    const insightsRead = get(releaseUrl(key, `${base(key)}/insights`)).catch(() => null);
    const [nextItems, nextStatus, nextTasks] = await Promise.all([get(releaseUrl(key, `${base(key)}/pool`)), get(`${base(key)}/pool/status`), get(releaseUrl(key, `${base(key)}/pool/tasks`)).catch(() => null)]);
    items = nextItems;
    status = nextStatus;
    counts = nextTasks?.counts ?? null;
    drawn = signatureOf(items, status, counts);
    clear(holder);
    live.beat(true);
    redraw();
    holder.append(top, notices, poolBanner(), nothing, dash,
      h('div', { class: 'pool-cols' },
        h('div', { class: 'pool-col' }, slotsPanel, queue),
        h('div', { class: 'pool-col' }, events, facts)));
    // Not awaited: load() returns when the page is drawn. Nothing is added when the page was left or a newer load redrew the holder.
    insightsRead.then(nextInsights => {
      if (!nextInsights || stopped || mine !== loadGeneration) return;
      holder.append(insightsPanel(nextInsights, { key, load: async weeks => (await get(releaseUrl(key, `${base(key)}/insights?weeks=${weeks}`))).funnel }));
    }).catch(() => {});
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
