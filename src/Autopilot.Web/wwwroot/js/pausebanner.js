import { get, post } from './api.js';
import { h, put, clear, toast, busy } from './dom.js';
import { addSignInButton, signInGuide } from './claudeaccount.js';

// The banner under the site header while a pool is paused because of the Claude Code account (D-063): the account,
// the reset time as HH:mm, a countdown, "Resume now" and "Add a sign-in". Hidden otherwise.
// A usage limit ends at a known time. A sign-in error has no countdown: it waits for a person.
// The Pool page hides it: its state line already says the pause and holds the one Resume and the one Sign in.

const REFRESH_MS = 15000;
const two = n => String(n).padStart(2, '0');

/** The clock time of a moment, HH:mm in the local time of the page. */
export function resetTime(at) {
  const d = new Date(at);
  return `${two(d.getHours())}:${two(d.getMinutes())}`;
}

/** The time left as H:MM:SS (M:SS under an hour); "0:00" once the moment has passed. */
export function countdownText(at, now) {
  const left = Math.max(0, Math.ceil((new Date(at).getTime() - new Date(now).getTime()) / 1000));
  const hours = Math.floor(left / 3600);
  const minutes = Math.floor((left % 3600) / 60);
  return hours ? `${hours}:${two(minutes)}:${two(left % 60)}` : `${minutes}:${two(left % 60)}`;
}

/** The pause to show: the open project's own, or on a page without a project the first one. Null shows nothing. */
export function pickPause(list, key) {
  const all = list ?? [];
  return (key ? all.find(p => p.key === key) : all[0]) ?? null;
}

/**
 * One banner for an entry of GET /pauses ({ key, name, pause }). `update(at)` redraws the countdown and `setEmail`
 * fills in the account once it is known. A restart is promised only when `pause.restartScheduled` is true.
 */
export function pauseBannerView({ entry, onPage = true, now = () => new Date(), onResume, onCheck }) {
  const pause = entry.pause;
  const limit = pause.isUsageLimit === true && !!pause.retryAt;
  const account = h('span', { 'data-part': 'pause-account' });
  const countdown = h('b', { 'data-part': 'pause-countdown' });
  const when = h('span', { 'data-part': 'pause-when' });
  let over = null;
  const update = at => {
    if (!limit) return;
    const isOver = new Date(pause.retryAt).getTime() <= new Date(at).getTime();
    if (!isOver) countdown.textContent = countdownText(pause.retryAt, at);
    if (isOver === over) return;
    over = isOver;
    clear(when);
    const time = h('b', { 'data-part': 'pause-reset' }, resetTime(pause.retryAt));
    if (isOver) put(when, 'The limit reset at ', time, '.');
    else put(when, 'Resets at ', time, ', in ', countdown, '.');
    put(when, ' ', pause.restartScheduled
      ? 'A pool start is scheduled for then.'
      : 'No pool start is scheduled: start it with Run pool.');
  };
  if (!limit) {
    when.textContent = pause.isPlanEnded && pause.restartScheduled && pause.retryAt
      ? `${pause.reason} It is tried again by itself at ${resetTime(pause.retryAt)}.`
      : `${pause.reason} It does not go on by itself.`;
  }
  update(now());

  const guide = h('div', { class: 'pause-guide' });
  guide.hidden = true;
  const resume = h('button', { type: 'button', class: 'sm', 'data-action': 'resume-now' }, 'Resume now');
  resume.addEventListener('click', () => busy(resume, async () => { if (onResume) await onResume(); }));
  const signIn = addSignInButton('sm bt p', 'Add a sign-in', start => {
    clear(guide);
    guide.hidden = false;
    const check = h('button', { type: 'button', class: 'sm', 'data-action': 'check-account' }, 'Check again');
    check.addEventListener('click', () => busy(check, async () => { if (onCheck) await onCheck(); }));
    guide.append(signInGuide(start), check);
  });
  const el = h('div', { class: 'pause-banner', role: 'region', 'aria-label': 'The pool is paused', 'data-part': 'pause-banner' },
    h('p', {},
      h('b', {}, limit ? 'Paused: usage limit. ' : 'Paused: the Claude Code account needs you. '),
      onPage ? null : h('a', { href: `#/p/${encodeURIComponent(entry.key)}/pool`, 'data-part': 'pause-project' }, `${entry.name}. `),
      account, when),
    h('span', { class: 'pause-actions' }, resume, signIn),
    guide);
  el.update = update;
  el.setEmail = email => { account.textContent = email ? `Account ${email}. ` : ''; };
  return el;
}

/**
 * The live banner. `setPage(key)` names the open project (null on other pages) and reads the pauses again;
 * `start()` reads them every `every` ms and ticks the countdown each second. The account is read once per pause,
 * because that read makes a real Claude Code call; the banner does not wait for it.
 */
export function pauseBanner({ host, api = { get, post }, now = () => new Date(), every = REFRESH_MS,
  setTimer = setInterval, clearTimer = clearInterval }) {
  let key = null;
  let off = false;
  let view = null;
  let shown = '';
  let email = null;
  let emailFor = null;
  let latest = 0;
  let timers = [];

  function hide() { view = null; shown = ''; clear(host); host.hidden = true; }

  async function readAccount() {
    const asked = emailFor;
    let account = null;
    try { account = await api.get('/claude/account'); } catch { /* the email is left out */ }
    if (asked !== emailFor) return;
    email = account?.email ?? null;
    if (view) view.setEmail(email);
  }

  async function refresh() {
    const mine = ++latest;
    if (off) { hide(); return; }
    let list = null;
    try { list = await api.get('/pauses'); } catch { /* signed out or the server restarts: show nothing */ }
    if (mine !== latest) return;
    const entry = off ? null : pickPause(list, key); // the page may have changed while the read was out
    if (!entry) { hide(); return; }
    const signature = JSON.stringify([entry.key, entry.pause, key === entry.key]);
    if (signature !== shown) {
      shown = signature;
      view = pauseBannerView({
        entry, onPage: key === entry.key, now,
        onResume: async () => {
          try {
            const r = await api.post(`/projects/${encodeURIComponent(entry.key)}/pool/resume`);
            toast(r?.message || 'Pause lifted.');
            await refresh();
          } catch (e) { toast(e.message, true); }
        },
        onCheck: readAccount,
      });
      view.setEmail(email);
      clear(host);
      host.append(view);
      host.hidden = false;
    }
    const pauseId = `${entry.key}|${entry.pause.createdAt}`;
    if (pauseId !== emailFor) {
      emailFor = pauseId;
      email = null;
      view.setEmail(null);
      readAccount();
    }
  }

  const tick = () => { if (view) view.update(now()); };
  return {
    refresh, tick,
    /** Names the open project (null on other pages); `hidden` keeps the banner away on this page (the Pool page). */
    setPage(next, { hidden = false } = {}) {
      key = next;
      off = hidden;
      if (off) { latest++; hide(); return Promise.resolve(); }
      return refresh();
    },
    start() { this.stop(); timers = [setTimer(tick, 1000), setTimer(refresh, every)]; },
    stop() { for (const t of timers) clearTimer(t); timers = []; },
  };
}
