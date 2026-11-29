import { get, post } from './api.js';
import { h, clear, toast, busy, badge } from './dom.js';

// The Claude Code sign-in of this computer: every agent run of every project uses it (decision D-040).

const LOGIN_POLL_MS = 3000;
const LOGIN_WAIT_MS = 5 * 60 * 1000;

/** Opens "claude auth login" in a console window. Returns the server's answer; shows a toast either way. */
export async function startSignIn() {
  const start = await post('/claude/login');
  if (start.started) toast('A console window opened. Sign in there and in the browser it opens.');
  else toast(`${start.problem || 'The sign-in window could not be opened.'} Run "${start.command}" in a terminal.`, true);
  return start;
}

/** A button that starts the sign-in with another account (the pause banner and the Inbox use it). */
export function signInButton(className = '', label = 'Sign in with another account') {
  const button = h('button', { type: 'button', class: className }, label);
  button.addEventListener('click', () => busy(button, async () => { try { await startSignIn(); } catch (e) { toast(e.message, true); } }));
  return button;
}

/**
 * The Settings block: the account, "Sign in again" and "Check again". After "Sign in again" it reads the
 * account every few seconds until it changes.
 */
export function claudeAccountBlock() {
  const status = h('div', { 'aria-live': 'polite' }, h('p', { class: 'muted' }, 'Reading the sign-in...'));
  const show = account => {
    clear(status);
    status.append(account.loggedIn
      ? h('p', {}, badge('signed in', 'ok'), ' ', h('b', {}, account.email || 'unknown email'), account.plan || account.subscription ? ` (${account.plan || account.subscription})` : '')
      : h('p', {}, badge('not signed in', 'bad'), ' ', account.problem || 'Claude Code is not signed in on this computer.'));
  };
  const load = async () => {
    try { const account = await get('/claude/account'); show(account); return account; }
    catch (e) { clear(status); status.append(h('div', { class: 'banner bad' }, e.message)); return null; }
  };

  const check = h('button', { type: 'button' }, 'Check again');
  check.addEventListener('click', () => busy(check, load));
  const login = h('button', { type: 'button' }, 'Sign in again');
  login.addEventListener('click', () => busy(login, async () => {
    const before = await load();
    let start;
    try { start = await startSignIn(); }
    catch (e) { toast(e.message, true); return; }
    if (!start.started) return;
    const until = Date.now() + LOGIN_WAIT_MS;
    while (Date.now() < until) {
      await new Promise(resolve => setTimeout(resolve, LOGIN_POLL_MS));
      const now = await load();
      if (now && now.loggedIn && (!before || !before.loggedIn || now.email !== before.email)) { toast(`Signed in as ${now.email}.`); return; }
    }
  }));

  load();
  return h('section', { class: 'card stack' },
    h('div', { class: 'purpose' }, 'The Claude Code account of this computer. Every agent run of every project uses it, so when it hits a usage limit the pool stops. Sign in with another account here; the password is entered only in the browser.'),
    status, h('div', { class: 'row' }, login, check));
}
