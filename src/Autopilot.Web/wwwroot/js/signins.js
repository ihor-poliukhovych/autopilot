import { get, post, put, api } from './api.js';
import { h, clear, toast, busy, badge, ask, ago } from './dom.js';
import { btn } from './buttons.js';
import { addSignInButton, signInGuide } from './claudeaccount.js';
import { usageText, usageWhy } from './poolstatus.js';

// The Claude Code sign-ins of the workspace (ADR 0074): one row each with its name, its state (ready, at its
// limit until HH:mm, signed out) and its last use. "Add a sign-in" makes a new config folder and opens the login there;
// it never replaces the login that is already there. A sign-in can be signed in again, checked and removed.

const WATCH_MS = 3000;
const WATCH_FOR_MS = 5 * 60 * 1000;
const two = n => String(n).padStart(2, '0');

/** HH:mm in the local time of the page. */
export function clockTime(at) {
  const d = new Date(at);
  return `${two(d.getHours())}:${two(d.getMinutes())}`;
}

/** The state of a row as words: "ready", "at limit until 19:00", "plan ended or a payment is due", "signed out". */
export function stateText(row) {
  if (row.state === 'limit') return row.until ? `at limit until ${clockTime(row.until)}` : 'at limit';
  if (row.state === 'plan-ended') return 'plan ended or a payment is due';
  return row.state === 'signed-out' ? 'signed out' : 'ready';
}

/** The last use of a row as words: "5 min ago", or "never used". */
export function lastUseText(row) { return row.lastUse ? (ago(row.lastUse) || 'just now') : 'never used'; }

/** The sentence the remove dialog shows: what is removed and what happens to the folder. */
export function removeText(row) {
  return row.deletesFolder
    ? `The sign-in "${row.name}" and its login are removed, and its config folder ${row.configFolder} is deleted. The other sign-ins are not touched.`
    : `The sign-in "${row.name}" is removed from the list. Its config folder ${row.configFolder} and the login in it are left as they are. The other sign-ins are not touched.`;
}

/**
 * The usage of a row (ADR 0331): "5 h 19 % (resets 01:20) · week 7 % (resets Jan 4 21:00)" and, when the sign-in gets no new runs,
 * why. Without a current reading it says so; an old reading is never shown. Built from the same words as the Pool page.
 */
export function usageSpan(row) {
  const text = usageText(row);
  const why = usageWhy(row);
  return h('span', { class: 'row', 'data-part': 'usage' },
    h('span', { class: 'muted' }, text ? `usage: ${text}` : 'usage: no current reading, the sign-ins take turns'),
    why ? h('span', { class: 'badge warn', 'data-part': 'usage-why' }, why) : null);
}

/** The Settings block with the list of sign-ins and the "Add a sign-in" button. */
export function signInsBlock({ getJson = get, postJson = post, putJson = put, remove = path => api('DELETE', path), watchMs = WATCH_MS, watchFor = WATCH_FOR_MS } = {}) {
  const list = h('div', { class: 'stack', 'data-part': 'sign-ins', 'aria-live': 'polite' }, h('p', { class: 'muted' }, 'Loading the sign-ins...'));
  const guide = h('div', { 'aria-live': 'polite' });
  let watching = 0;

  const load = async () => {
    try { render(await getJson('/claude/sign-ins')); }
    catch (e) { clear(list); list.append(h('div', { class: 'banner bad' }, e.message)); }
  };
  const path = (row, tail = '') => `/claude/sign-ins/${encodeURIComponent(row.name)}${tail}`;

  // After a login was opened, check the sign-in every few seconds until it works (or five minutes passed).
  const watch = async row => {
    const mine = ++watching;
    const until = Date.now() + watchFor;
    while (mine === watching && Date.now() < until) {
      await new Promise(resolve => setTimeout(resolve, watchMs));
      if (mine !== watching) return;
      try {
        const checked = await postJson(path(row, '/check'));
        if (checked.signIn.state === 'ready') { toast(`The sign-in "${row.name}" is signed in as ${checked.account.email || 'an account'}.`); clear(guide); await load(); return; }
      } catch { /* try again */ }
    }
  };

  const showStart = (row, start) => { clear(guide); guide.append(signInGuide(start)); if (start.started) watch(row); };

  const rowEl = row => {
    const actions = h('span', { class: 'row' });
    actions.append(
      btn({ label: 'Sign in again', attrs: { 'data-action': 'sign-in-again' }, onclick: e => busy(e.currentTarget, async () => {
        try { showStart(row, await postJson(path(row, '/login'))); } catch (err) { toast(err.message, true); }
      }) }),
      btn({ label: 'Check', attrs: { 'data-action': 'check' }, onclick: e => busy(e.currentTarget, async () => {
        try {
          const checked = await postJson(path(row, '/check'));
          toast(checked.account.loggedIn ? `"${row.name}" is signed in as ${checked.account.email || 'an account'}.` : checked.account.planEnded ? `"${row.name}": its plan ended or a payment is due. Pay or renew it, then press Check.` : `"${row.name}" is not signed in. ${checked.account.problem || ''}`.trim(), !checked.account.loggedIn);
          await load();
        } catch (err) { toast(err.message, true); }
      }) }));
    if (row.canRemove) {
      actions.append(btn({ label: 'Remove', kind: 'danger', attrs: { 'data-action': 'remove' }, onclick: async () => {
        if (!await ask({ title: `Remove the sign-in ${row.name}?`, body: removeText(row), confirm: 'Remove', danger: true })) return;
        try {
          const done = await remove(path(row));
          toast(done.folderDeleted ? `Removed "${row.name}" and deleted its folder.` : `Removed "${row.name}". Its folder was left as it is.`);
          await load();
        } catch (err) { toast(err.message, true); }
      } }));
    }
    const kind = row.state === 'ready' ? 'ok' : row.state === 'limit' ? 'warn' : 'bad';
    return h('div', { class: 'row', 'data-sign-in': row.name },
      h('b', {}, row.name), row.isDefault ? h('span', { class: 'muted' }, '(the Claude Code login of this computer)') : null,
      badge(stateText(row), kind), h('span', { class: 'muted', 'data-part': 'last-use' }, `last use: ${lastUseText(row)}`),
      usageSpan(row), actions);
  };

  function render(rows) {
    clear(list);
    for (const row of rows) list.append(rowEl(row));
  }

  const add = addSignInButton('bt p', 'Add a sign-in', start => { showStart(start.signIn, start); load(); });

  // The usage limit (ADR 0331): at or above it a sign-in gets no new run while another has room.
  const limitInput = h('input', { type: 'number', min: '1', max: '100', step: '1', 'data-part': 'usage-limit', 'aria-label': 'Usage limit in percent' });
  const limitSave = btn({ label: 'Save', attrs: { 'data-action': 'save-usage-limit' }, onclick: e => busy(e.currentTarget, async () => {
    try {
      const saved = await putJson('/claude/usage-limit', { percent: Number(limitInput.value) });
      limitInput.value = saved.percent;
      toast(`Usage limit: ${saved.percent} %.`);
      await load();
    } catch (err) { toast(err.message, true); }
  }) });
  (async () => { try { limitInput.value = (await getJson('/claude/usage-limit')).percent; } catch { /* the field stays empty */ } })();
  load();
  return h('section', { class: 'card stack', 'data-part': 'sign-ins-block' },
    h('h3', {}, 'Sign-ins'),
    h('div', { class: 'purpose' }, 'Every agent run takes the next sign-in that is ready, so several subscriptions are used together. When one reaches its usage limit the pool goes on with the others. Add a sign-in gives a new login its own folder and never replaces the one you have.'),
    list, h('div', { class: 'row' }, add),
    h('div', { class: 'row' }, h('label', { class: 'muted' }, 'Usage limit (%): no new run while another sign-in has room ', limitInput), limitSave), guide);
}
