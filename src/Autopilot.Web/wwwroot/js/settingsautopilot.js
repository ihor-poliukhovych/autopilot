import { get, put } from './api.js';
import { h, clear, toast } from './dom.js';
import { SWITCH_LABEL, BADGE_TEXT, visibleParts, switchedOn, onSwitchedOn } from './settingsautopilotrule.js';
import { warp } from './warp.js';

// Autopilot mode in the page: one switch for the whole workspace in the site header, the confirmation, and the
// state with Back to normal on the Pool page.
const URL = '/autopilot-mode';

onSwitchedOn(() => { try { warp(); } catch { /* the animation is decoration; the mode is already on */ } });

// Everything that shows the mode listens here, so one change updates the switch and both badges.
const listeners = new Set();
let current = { enabled: false, stayHuman: ['secrets', 'stored-data', 'contracts', 'paid', 'settings', 'rules'] };
function publish(view) {
  current = { enabled: !!view.enabled, stayHuman: view.stayHuman || current.stayHuman,
    stayHumanWhenOn: view.stayHumanWhenOn || view.stayHuman || current.stayHumanWhenOn };
  for (const fn of [...listeners]) {
    // An element that was on the page and was removed (the page was redrawn) stops listening.
    if (fn.el.isConnected) fn.attached = true;
    if (fn.attached && !fn.el.isConnected) listeners.delete(fn); else fn(current.enabled);
  }
}
function follow(el, fn) { fn.el = el; listeners.add(fn); fn(current.enabled); }

async function save(enabled) {
  const view = await put(URL, { enabled });
  publish(view);
  return view.enabled;
}

/** Back to normal: off at once, no confirmation. */
export async function backToNormal() {
  try { await save(false); toast('Back to normal. Questions for you wait for you again, in every project.'); }
  catch (e) { toast(e.message, true); }
}

const STAY_LABELS = { secrets: 'Secrets, passwords and keys', paid: 'Anything that costs money',
  'stored-data': 'Stored data', contracts: 'Contracts other code relies on', settings: 'Settings', rules: 'Rules' };

/** The confirmation. Resolves true after one click on the confirm button; Cancel and Esc resolve false. */
export function confirmAutopilot(stayHuman = current.stayHumanWhenOn || current.stayHuman) {
  const dialog = document.getElementById('dialog');
  return new Promise(resolve => {
    let settled = false;
    const done = value => { if (settled) return; settled = true; dialog.close(); resolve(value); };
    const enable = h('button', { type: 'button', class: 'primary' }, 'Turn on Autopilot mode');
    enable.addEventListener('click', () => done(true));
    const stays = [...stayHuman.map(c => STAY_LABELS[c] || c), 'Merging into main: a person reviews and merges every result'];
    clear(dialog);
    dialog.append(
      h('h2', {}, 'Turn on Autopilot mode?'),
      h('div', { class: 'stack autopilot-confirm' },
        h('p', {}, 'In every project, the pool master will answer the questions that now wait for you, so tasks keep moving while you are away.'),
        h('div', {}, h('b', {}, 'What the agent decides'),
          h('ul', {}, ['Which option to take when a task asks a question', 'Other choices that normally wait for you, except the categories listed below'].map(t => h('li', {}, t)))),
        h('div', {}, h('b', {}, 'What stays with a person'), h('ul', {}, stays.map(t => h('li', {}, t)))),
        h('p', {}, h('b', {}, 'Every answer can be undone. '), 'Each one is listed in the Inbox under "Answered by the master" with an Undo button.')),
      h('div', { class: 'row end' }, h('button', { type: 'button', onclick: () => done(false) }, 'Cancel'), enable));
    dialog.addEventListener('cancel', () => { if (!settled) { settled = true; resolve(false); } }, { once: true });
    dialog.showModal();
    enable.focus();
  });
}

/** Turns the mode on after the confirmation. Leaves it off (and returns false) on a cancel. */
export async function enableWithConfirmation() {
  if (!await confirmAutopilot()) return false;
  try { await save(true); } catch (e) { toast(e.message, true); return false; }
  switchedOn(); // starts the warp
  return true;
}

/** The switch in the site header. Off: asks first, then turns the mode on. On: Back to normal at once. */
export function headerSwitch() {
  const btn = document.getElementById('autopilot-toggle');
  if (!btn) return null;
  btn.addEventListener('click', async () => {
    if (btn.disabled) return;
    btn.disabled = true;
    try { if (current.enabled) await backToNormal(); else await enableWithConfirmation(); }
    finally { btn.disabled = false; }
  });
  follow(btn, on => {
    btn.setAttribute('aria-checked', on ? 'true' : 'false');
    btn.title = on
      ? 'Autopilot mode is on: the agent answers questions for you in every project. Click for Back to normal.'
      : `${SWITCH_LABEL} (every project)`;
  });
  return btn;
}

/** The state on the Pool page: no banner while on (the header switch shows it), one quiet line while off. */
export function poolBanner() {
  const off = h('p', { class: 'autopilot-off', 'data-part': 'autopilot-pool-off' }, 'Autopilot mode is off. Questions wait for you; switch it on in the header.');
  const box = h('div', {}, off);
  follow(box, isOn => { off.hidden = !!isOn; });
  return box;
}

/** Reads the saved mode of the workspace; every part that shows it follows. */
export async function refreshMode() {
  try { publish(await get(URL)); } catch { /* keep what is shown */ }
}
