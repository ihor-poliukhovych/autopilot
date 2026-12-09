import { get, post } from './api.js';
import { h, clear, toast, busy, badge } from './dom.js';

// The Claude Code sign-in of this computer: every agent run of every project uses it (decision D-040).
// "Signed in" here means the server ran a real minimal claude call the way the agents run it, not that a profile exists.

const LOGIN_POLL_MS = 3000;
const LOGIN_WAIT_MS = 5 * 60 * 1000;

/** True when the text of an agent failure says Claude Code is not signed in. */
export function isNotSignedInText(text) {
  return /not logged in|\/login|not signed in|could not authenticate/i.test(text || '');
}

const DONE_STATE = /^(done|passed|merged|answered|created|succeeded|ok)$/i;

/**
 * The not-signed-in message of a task's LATEST failure, or null. Only the newest problem line counts, and only when no
 * line after it succeeded, so a task that failed before the person signed in again does not keep the banner.
 * With no log lines at all the stored note is used.
 */
export function signInMessageFor(groups, note) {
  const lines = [];
  for (const g of groups || []) for (const l of g.lines || []) lines.push(l);
  if (!lines.length) return isNotSignedInText(note) ? note : null;
  let last = -1;
  lines.forEach((l, i) => { if (l.problem) last = i; });
  if (last < 0 || !isNotSignedInText(lines[last].message)) return null;
  if (lines.slice(last + 1).some(l => DONE_STATE.test(l.state || ''))) return null;
  return lines[last].message;
}

/** The not-signed-in message of the pool's last agent failure (pool status), or null. */
export function poolSignInProblem(status) {
  const f = status && status.agentFailure;
  return f && (f.signIn || isNotSignedInText(f.reason)) ? (f.reason || 'Not logged in') : null;
}

/** How long a "signed in" answer is reused: the check is a real Claude call and takes several seconds. */
export const ACCOUNT_CACHE_MS = 10 * 60 * 1000;
const accountCache = { at: 0, account: null, inflight: null };

/**
 * The answer of GET /claude/account, read in the background and kept for ACCOUNT_CACHE_MS when it says signed in.
 * Calls that arrive while a read runs share it. `force` (the "Check again" button) always reads again.
 * Only a signed-in answer is kept: a person who signs in must not wait ten minutes to be believed.
 */
export function cachedAccount({ force = false, fetcher = () => get('/claude/account'), now = Date.now } = {}) {
  if (!force && accountCache.account && now() - accountCache.at < ACCOUNT_CACHE_MS) return Promise.resolve(accountCache.account);
  if (!force && accountCache.inflight) return accountCache.inflight;
  const read = (async () => {
    try {
      const account = await fetcher();
      if (account && account.loggedIn === true) { accountCache.account = account; accountCache.at = now(); } else accountCache.account = null;
      return account;
    } finally { if (accountCache.inflight === read) accountCache.inflight = null; }
  })();
  accountCache.inflight = read;
  return read;
}

/** Forgets the kept answer (tests, and after a sign-in from this page). */
export function forgetAccount() { accountCache.account = null; accountCache.at = 0; accountCache.inflight = null; }

/** The command to run by hand, in a box with a Copy button. */
export function commandBox(command) {
  return h('div', { class: 'row' }, h('code', { class: 'copy-box' }, command), ' ',
    h('button', { type: 'button', class: 'sm', onclick: () => navigator.clipboard && navigator.clipboard.writeText(command) }, 'Copy command'));
}

/** What to do next after "Sign in again": the sign-in page, the hint, or the exact command to run by hand. */
export function signInGuide(start) {
  const guide = h('div', { class: 'stack', role: 'status' });
  if (start.started) {
    if (start.url) guide.append(h('p', {}, h('a', { href: start.url, target: '_blank', rel: 'noopener', class: 'button primary' }, 'Open the sign-in page')));
    guide.append(h('p', { class: 'muted' }, start.hint || 'Sign in, then press Check again.'));
  } else {
    guide.append(h('div', { class: 'banner warn' }, start.problem || 'The sign-in could not be started here.'),
      h('p', {}, 'Run this in a terminal on this computer, sign in, then press Check again:'), commandBox(start.command || 'claude auth login'));
  }
  return guide;
}

/** Starts the sign-in the way the platform allows. Returns the server's answer; shows a toast either way. */
export async function startSignIn() {
  const start = await post('/claude/login');
  if (start.started) toast(start.hint || 'The sign-in started. Sign in, then press Check again.');
  else toast(`${start.problem || 'The sign-in could not be started.'} Run "${start.command}" in a terminal, then press Check again.`, true);
  return start;
}

/**
 * "Add a sign-in" (ADR 0074, task 850): the server makes a new config folder, adds the sign-in and opens the login in that
 * folder. The other sign-ins stay as they are. Returns the login start of the new sign-in, with its name in `signIn`.
 */
export async function startAddSignIn() {
  const added = await post('/claude/sign-ins', {});
  const start = { ...added.login, signIn: added.signIn };
  if (start.started) toast(start.hint || `The sign-in "${added.signIn.name}" was added. Sign in, then press Check.`);
  else toast(`${start.problem || 'The sign-in could not be started.'} Run "${start.command}" in a terminal, then press Check.`, true);
  return start;
}

/** A button that starts the given sign-in start and shows the guide (the pause banner and the Inbox use it). */
export function signInButton(className = '', label = 'Sign in with another account', onStart = null, action = null, starter = startSignIn) {
  const button = h('button', { type: 'button', class: className }, label);
  if (action) button.setAttribute('data-action', action);
  button.addEventListener('click', () => busy(button, async () => {
    try { const start = await starter(); if (onStart) onStart(start); } catch (e) { toast(e.message, true); }
  }));
  return button;
}

/** "Add a sign-in": adds one more sign-in with its own folder and opens its login. It never replaces the current login. */
export const addSignInButton = (className = '', label = 'Add a sign-in', onStart = null) => signInButton(className, label, onStart, null, startAddSignIn);

/** A banner for an agent failure that says Claude Code is not signed in, with the way to sign in again. */
export function notSignedInBanner(message) {
  const guide = h('div');
  const button = signInButton('primary sm', 'Sign in again', start => { clear(guide); guide.append(signInGuide(start)); });
  return h('div', { class: 'banner bad', role: 'alert' }, h('b', {}, 'Claude Code is not signed in. '), message || '', ' ', button, guide);
}

/**
 * What the agents use, for a person whose sign-in is not seen: the program, the config folder and, while not signed
 * in, the command that signs in for that folder.
 */
export function agentSetup(account) {
  const setup = h('div', { class: 'stack', 'data-part': 'claude-setup' });
  if (!account.configFolder) return setup;
  const from = account.configFolderVariable ? `set by ${account.configFolderVariable} where Autopilot runs` : 'the default';
  setup.append(h('p', { class: 'muted' }, `The agents start ${account.executable || 'claude (not found on PATH)'} and read the config folder ${account.configFolder} (${from}).`));
  if (!account.loggedIn && account.signInCommand) {
    setup.append(h('p', {}, 'Signed in and still see this? The sign-in may have gone to another program or config folder. Run this in a terminal on this computer, sign in, then press Check again:'),
      commandBox(account.signInCommand));
  }
  return setup;
}

/**
 * The Settings block: the account, "Sign in again" and "Check again". Check again makes a real call the way the
 * agents do, so "signed in" is shown only when that works. After "Sign in again" it checks every few seconds.
 */
export function claudeAccountBlock(projectKey) {
  const failure = h('div', { 'aria-live': 'polite' });
  if (projectKey) get(`/projects/${encodeURIComponent(projectKey)}/pool/status`).then(s => {
    const problem = poolSignInProblem(s);
    if (problem) failure.append(notSignedInBanner(`An agent run failed: ${problem}`));
  }).catch(() => { /* no pool status: the account line below still checks */ });
  const status = h('div', { 'aria-live': 'polite' }, h('p', { class: 'muted' }, 'Checking that an agent can run...'));
  const guide = h('div', { 'aria-live': 'polite' });
  const show = account => {
    clear(status);
    status.append(account.loggedIn
      ? h('p', {}, badge('signed in', 'ok'), ' ', h('b', {}, account.email || 'unknown email'), account.plan || account.subscription ? ` (${account.plan || account.subscription})` : '')
      : h('p', {}, badge('not signed in', 'bad'), ' ', account.problem || 'Claude Code is not signed in on this computer.'));
    status.append(agentSetup(account));
    // The setup above already has the exact command; without it the general one is shown.
    if (!account.loggedIn && !account.signInCommand && !guide.firstChild) guide.append(signInGuide({ started: false, command: 'claude auth login', problem: 'Sign in again with the button above, or run the command by hand.' }));
    if (account.loggedIn) clear(guide);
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
    clear(guide); guide.append(signInGuide(start));
    if (!start.started) return;
    const until = Date.now() + LOGIN_WAIT_MS;
    while (Date.now() < until) {
      await new Promise(resolve => setTimeout(resolve, LOGIN_POLL_MS));
      const now = await load();
      if (now && now.loggedIn && (!before || !before.loggedIn || now.email !== before.email)) { toast(`Signed in as ${now.email}.`); clear(guide); return; }
    }
  }));

  load();
  return h('section', { class: 'card stack' },
    h('div', { class: 'purpose' }, 'The Claude Code account of this computer. Every agent run of every project uses it, so when it hits a usage limit the pool stops. "Signed in" means a real Claude Code call worked here, the way the agents run it. Add more sign-ins below; each has its own login. The password is entered only in the browser.'),
    failure, status, h('div', { class: 'row' }, login, check), guide);
}
